import { bytesToBase64 } from './oauth1.js';

const textEncoder = new TextEncoder();

export const FIREBASE_CUSTOM_TOKEN_AUDIENCE =
  'https://identitytoolkit.googleapis.com/google.identity.identitytoolkit.v1.IdentityToolkit';

const MAX_CACHED_KEYS = 8;
const importedKeyCache = new Map();

/**
 * Sanityzuje identyfikator klucza Firebase zgodnie z FirebaseSecurityHelper.SanitizeKey.
 * Zastępuje znaki zabronione (., $, #, [, ], /, |, spacja) znakiem '_'.
 */
export function sanitizeFirebaseKey(key) {
  if (typeof key !== 'string') {
    return 'EMPTY';
  }
  const normalized = key.replace(/[\x00-\x1f\x7f]/g, '').trim();
  if (normalized.length === 0) {
    return 'EMPTY';
  }
  return normalized.replace(/[.$#[\]/|\s]/g, '_');
}

/**
 * Koduje bajty do formatu Base64URL (RFC 7515).
 */
export function bytesToBase64Url(bytes) {
  return bytesToBase64(bytes)
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/g, '');
}

/**
 * Dekoduje ciąg Base64 lub Base64URL do Uint8Array.
 */
export function base64ToBytes(b64) {
  const normalized = b64.replace(/-/g, '+').replace(/_/g, '/');
  const padLength = (4 - (normalized.length % 4)) % 4;
  const padded = normalized + '='.repeat(padLength);
  const binary = atob(padded);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

/**
 * Normalizuje klucz prywatny PEM z formatu JSON / Wrangler secret (obsługuje dosłowne "\n" i cudzysłowy).
 */
export function normalizePemPrivateKey(rawPem) {
  if (typeof rawPem !== 'string') return '';
  let pem = rawPem.trim();
  if (
    (pem.startsWith('"') && pem.endsWith('"')) ||
    (pem.startsWith("'") && pem.endsWith("'"))
  ) {
    pem = pem.slice(1, -1);
  }
  return pem
    .replace(/\\r\\n/g, '\n')
    .replace(/\\n/g, '\n')
    .replace(/\r\n/g, '\n')
    .trim();
}

function pemToPkcs8Bytes(pem) {
  const normalized = normalizePemPrivateKey(pem);
  if (!normalized) {
    throw new Error('FIREBASE_PRIVATE_KEY is empty.');
  }
  if (normalized.includes('BEGIN RSA PRIVATE KEY')) {
    throw new Error(
      'PKCS#1 ("BEGIN RSA PRIVATE KEY") is not supported by WebCrypto. Provide the PKCS#8 "private_key" from your Firebase service account JSON.',
    );
  }
  const base64Body = normalized
    .replace(/-----BEGIN PRIVATE KEY-----/g, '')
    .replace(/-----END PRIVATE KEY-----/g, '')
    .replace(/\s+/g, '');

  if (!base64Body) {
    throw new Error('FIREBASE_PRIVATE_KEY does not contain valid PKCS#8 data.');
  }

  return base64ToBytes(base64Body);
}

async function getSigningKey(rawPem) {
  const normalizedPem = normalizePemPrivateKey(rawPem);
  const cached = importedKeyCache.get(normalizedPem);
  if (cached) {
    return cached;
  }

  const pkcs8Bytes = pemToPkcs8Bytes(normalizedPem);
  const cryptoKey = await crypto.subtle.importKey(
    'pkcs8',
    pkcs8Bytes,
    { name: 'RSASSA-PKCS1-v1_5', hash: 'SHA-256' },
    false,
    ['sign'],
  );

  if (importedKeyCache.size >= MAX_CACHED_KEYS) {
    const firstKey = importedKeyCache.keys().next().value;
    importedKeyCache.delete(firstKey);
  }
  importedKeyCache.set(normalizedPem, cryptoKey);
  return cryptoKey;
}

function encodeJsonPart(obj) {
  return bytesToBase64Url(textEncoder.encode(JSON.stringify(obj)));
}

/**
 * Generuje podpisany RS256 JWT (Firebase Custom Token) przy użyciu czystego Web Crypto API.
 */
export async function createFirebaseCustomToken({
  clientEmail,
  privateKeyPem,
  uid,
  claims = null,
  nowSeconds = null,
}) {
  if (typeof clientEmail !== 'string' || !clientEmail.trim()) {
    throw new Error('FIREBASE_CLIENT_EMAIL cannot be empty.');
  }
  if (typeof privateKeyPem !== 'string' || !privateKeyPem.trim()) {
    throw new Error('FIREBASE_PRIVATE_KEY cannot be empty.');
  }
  if (typeof uid !== 'string' || !uid.trim()) {
    throw new Error('Firebase uid cannot be empty.');
  }
  const trimmedUid = uid.trim();
  if (trimmedUid.length > 128) {
    throw new Error('Firebase uid cannot exceed 128 characters.');
  }

  const iat =
    nowSeconds !== null && nowSeconds !== undefined
      ? Math.floor(Number(nowSeconds))
      : Math.floor(Date.now() / 1000);
  if (!Number.isFinite(iat)) {
    throw new Error('Invalid timestamp for Firebase Custom Token.');
  }

  const header = { alg: 'RS256', typ: 'JWT' };
  const payload = {
    iss: clientEmail.trim(),
    sub: clientEmail.trim(),
    aud: FIREBASE_CUSTOM_TOKEN_AUDIENCE,
    iat,
    exp: iat + 3600,
    uid: trimmedUid,
  };

  if (claims && typeof claims === 'object' && !Array.isArray(claims) && Object.keys(claims).length > 0) {
    payload.claims = claims;
  }

  const signingInput = `${encodeJsonPart(header)}.${encodeJsonPart(payload)}`;
  const signingKey = await getSigningKey(privateKeyPem);
  const signatureBuffer = await crypto.subtle.sign(
    'RSASSA-PKCS1-v1_5',
    signingKey,
    textEncoder.encode(signingInput),
  );

  return `${signingInput}.${bytesToBase64Url(new Uint8Array(signatureBuffer))}`;
}
