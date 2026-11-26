const textEncoder = new TextEncoder();

/**
 * Koduje wartość zgodnie z RFC 3986 (uwzględnia także znaki ! ' ( ) *, których encodeURIComponent nie koduje).
 */
export function rfc3986Encode(value) {
  if (value === null || value === undefined || value === '') {
    return '';
  }
  return encodeURIComponent(String(value)).replace(
    /[!'()*]/g,
    (ch) => '%' + ch.charCodeAt(0).toString(16).toUpperCase(),
  );
}

/**
 * Generuje losowy 128-bitowy nonce zakodowany szesnastkowo (32 znaki).
 */
export function generateNonce() {
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
}

/**
 * Bezpiecznie konwertuje tablicę bajtów na Base64 bez ryzyka przepełnienia stosu.
 */
export function bytesToBase64(bytes) {
  let binary = '';
  const chunkSize = 0x8000;
  for (let i = 0; i < bytes.length; i += chunkSize) {
    const chunk = bytes.subarray(i, i + chunkSize);
    binary += String.fromCharCode(...chunk);
  }
  return btoa(binary);
}

function compareCodeUnits(a, b) {
  if (a < b) return -1;
  if (a > b) return 1;
  return 0;
}

/**
 * Generuje wartość nagłówka HTTP Authorization OAuth 1.0a (HMAC-SHA1, RFC 5849)
 * w pełni zgodną z Portal Studenta/Services/OAuth1Helper.cs oraz USOS API.
 */
export async function generateOAuthHeader({
  method,
  url,
  consumerKey,
  consumerSecret,
  token = null,
  tokenSecret = null,
  callback = null,
  verifier = null,
  scopes = null,
  nonce = null,
  timestamp = null,
}) {
  if (typeof method !== 'string' || !method.trim()) {
    throw new Error('HTTP method cannot be empty.');
  }
  if (typeof url !== 'string' || !url.trim()) {
    throw new Error('URL cannot be empty.');
  }
  if (typeof consumerKey !== 'string' || !consumerKey.trim()) {
    throw new Error('ConsumerKey cannot be empty.');
  }
  if (typeof consumerSecret !== 'string' || !consumerSecret.trim()) {
    throw new Error('ConsumerSecret cannot be empty.');
  }

  const parsedUrl = new URL(url);
  const baseUrl = `${parsedUrl.origin}${parsedUrl.pathname}`;
  const effectiveMethod = method.trim().toUpperCase();

  const effectiveNonce = nonce ? String(nonce) : generateNonce();
  const effectiveTimestamp =
    timestamp !== null && timestamp !== undefined
      ? String(timestamp)
      : String(Math.floor(Date.now() / 1000));

  const oauthParams = [
    ['oauth_consumer_key', consumerKey],
    ['oauth_nonce', effectiveNonce],
    ['oauth_signature_method', 'HMAC-SHA1'],
    ['oauth_timestamp', effectiveTimestamp],
    ['oauth_version', '1.0'],
  ];

  if (token) oauthParams.push(['oauth_token', String(token)]);
  if (callback) oauthParams.push(['oauth_callback', String(callback)]);
  if (verifier) oauthParams.push(['oauth_verifier', String(verifier)]);

  const signatureParams = [...oauthParams];
  const reservedKeys = new Set(oauthParams.map(([k]) => k));

  if (scopes) {
    signatureParams.push(['scopes', String(scopes)]);
    reservedKeys.add('scopes');
  }

  for (const [qKey, qValue] of parsedUrl.searchParams.entries()) {
    if (qKey && !reservedKeys.has(qKey)) {
      signatureParams.push([qKey, qValue]);
      reservedKeys.add(qKey);
    }
  }

  const encodedAndSorted = signatureParams
    .map(([k, v]) => [rfc3986Encode(k), rfc3986Encode(v)])
    .sort(([ka, va], [kb, vb]) => {
      const keyCmp = compareCodeUnits(ka, kb);
      return keyCmp !== 0 ? keyCmp : compareCodeUnits(va, vb);
    });

  const paramString = encodedAndSorted.map(([k, v]) => `${k}=${v}`).join('&');
  const baseString = `${effectiveMethod}&${rfc3986Encode(baseUrl)}&${rfc3986Encode(paramString)}`;
  const signingKey = `${rfc3986Encode(consumerSecret)}&${tokenSecret ? rfc3986Encode(tokenSecret) : ''}`;

  const cryptoKey = await crypto.subtle.importKey(
    'raw',
    textEncoder.encode(signingKey),
    { name: 'HMAC', hash: 'SHA-1' },
    false,
    ['sign'],
  );

  const signatureBuffer = await crypto.subtle.sign(
    'HMAC',
    cryptoKey,
    textEncoder.encode(baseString),
  );
  const signature = bytesToBase64(new Uint8Array(signatureBuffer));

  // scopes i parametry query są częścią podpisu, ale NIE nagłówka Authorization OAuth
  const headerParams = [...oauthParams, ['oauth_signature', signature]];
  return (
    'OAuth ' +
    headerParams.map(([k, v]) => `${rfc3986Encode(k)}="${rfc3986Encode(v)}"`).join(', ')
  );
}
