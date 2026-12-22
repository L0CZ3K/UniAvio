import { generateOAuthHeader, rfc3986Encode } from './oauth1.js';
import { createFirebaseCustomToken, sanitizeFirebaseKey } from './firebaseJwt.js';

export const UNIVERSITIES = Object.freeze({
  polsl: Object.freeze({
    code: 'polsl',
    baseUrl: 'https://usosapi.polsl.pl',
    keyEnv: 'USOS_POLSL_KEY',
    secretEnv: 'USOS_POLSL_SECRET',
  }),
});

export const ALLOWED_USOS_PREFIXES = Object.freeze([
  'services/tt/',
  'services/users/',
  'services/terms/',
  'services/courses/',
  'services/groups/',
  'services/progs/',
  'services/grades/',
  'services/cards/',
]);

const DEFAULT_SCOPES = 'offline_access|studies|grades|cards';
export const ALLOWED_USOS_SCOPES = Object.freeze(
  new Set(['offline_access', 'studies', 'grades', 'cards']),
);

const CORS_HEADERS = Object.freeze({
  'Access-Control-Allow-Methods': 'GET, POST, OPTIONS',
  'Access-Control-Allow-Headers': 'Content-Type, Authorization',
  'Access-Control-Max-Age': '86400',
});

function jsonResponse(payload, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(payload), {
    status,
    headers: {
      ...CORS_HEADERS,
      'Content-Type': 'application/json; charset=utf-8',
      'Cache-Control': 'no-store',
      ...extraHeaders,
    },
  });
}

export function buildScopedFirebaseUid(uniCode, studentNumber, usosId) {
  const trimmedStudent =
    studentNumber !== null && studentNumber !== undefined ? String(studentNumber).trim() : '';
  const trimmedUsosId =
    usosId !== null && usosId !== undefined ? String(usosId).trim() : '';
  const baseId = trimmedStudent || (trimmedUsosId ? `usos_${trimmedUsosId}` : '');
  const normalizedUni = typeof uniCode === 'string' ? uniCode.trim().toLowerCase() : '';
  if (!baseId || !normalizedUni) {
    return '';
  }

  // Zachowaj dotychczasowe UID bez prefiksu dla POLSL; izoluj kolejne uczelnie prefiksem `${uni}_`
  const scopedRawUid = normalizedUni === 'polsl' ? baseId : `${normalizedUni}_${baseId}`;
  const sanitized = sanitizeFirebaseKey(scopedRawUid);
  return sanitized === 'EMPTY' ? '' : sanitized;
}

const RATE_LIMIT_RETRY_AFTER_SECONDS = '60';

async function enforceIpRateLimit(request, env, bucketPrefix) {
  if (!env || !env.AUTH_RATE_LIMITER || typeof env.AUTH_RATE_LIMITER.limit !== 'function') {
    return null;
  }

  const cfIp = request.headers.get('CF-Connecting-IP');
  const forwardedIp = request.headers.get('X-Forwarded-For')?.split(',')[0]?.trim();
  const clientIp = cfIp?.trim() || forwardedIp || 'unknown';
  const result = await env.AUTH_RATE_LIMITER.limit({ key: `${bucketPrefix}:${clientIp}` });

  if (!result || result.success === false) {
    return jsonResponse(
      { error: 'Too Many Requests. Please try again later.' },
      429,
      { 'Retry-After': RATE_LIMIT_RETRY_AFTER_SECONDS },
    );
  }

  return null;
}

export function resolveUniversity(uni) {
  if (typeof uni !== 'string') return null;
  const normalized = uni.trim().toLowerCase();
  if (!normalized || !Object.prototype.hasOwnProperty.call(UNIVERSITIES, normalized)) {
    return null;
  }
  return UNIVERSITIES[normalized];
}

export function isValidCallbackUrl(callbackUrl) {
  if (typeof callbackUrl !== 'string') return false;
  const trimmed = callbackUrl.trim();
  if (!trimmed || trimmed.length > 512 || /[\s\x00-\x1f\x7f]/.test(trimmed)) {
    return false;
  }
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === 'uniavio:' && !parsed.username && !parsed.password;
  } catch {
    return false;
  }
}

/**
 * Waliduje relatywny endpoint USOS przed wykonaniem proxy GET (ochrona przed SSRF i path traversal).
 */
export function validateUsosEndpoint(endpoint, baseUrl = 'https://usosapi.polsl.pl') {
  if (typeof endpoint !== 'string' || !endpoint.trim()) {
    return { ok: false, status: 400, error: 'Missing endpoint parameter.' };
  }

  const trimmed = endpoint.trim();
  if (trimmed.length > 2048 || /[\x00-\x1f\x7f]/.test(trimmed)) {
    return { ok: false, status: 403, error: 'Endpoint contains invalid control characters or exceeds length limit.' };
  }

  if (trimmed.includes('\\') || trimmed.includes('#')) {
    return { ok: false, status: 403, error: 'Endpoint contains forbidden characters.' };
  }

  if (/^https?:\/\//i.test(trimmed) || trimmed.startsWith('//')) {
    return { ok: false, status: 403, error: 'Full URLs are not allowed; provide a relative USOS service path.' };
  }

  const qIdx = trimmed.indexOf('?');
  const rawPath = qIdx >= 0 ? trimmed.slice(0, qIdx) : trimmed;
  const rawQuery = qIdx >= 0 ? trimmed.slice(qIdx) : '';

  if (rawPath.includes('%')) {
    return { ok: false, status: 403, error: 'Percent-encoding is not allowed in endpoint path.' };
  }

  if (rawPath.includes('://') || rawPath.includes('@') || /\s/.test(rawPath)) {
    return { ok: false, status: 403, error: 'Invalid characters in endpoint path.' };
  }

  const normalizedPath = rawPath.startsWith('/') ? rawPath.slice(1) : rawPath;
  if (!normalizedPath || normalizedPath.startsWith('/') || normalizedPath.includes('//')) {
    return { ok: false, status: 403, error: 'Invalid endpoint path structure.' };
  }

  if (!/^[a-zA-Z0-9/_-]+$/.test(normalizedPath)) {
    return { ok: false, status: 403, error: 'Endpoint path contains disallowed characters.' };
  }

  let decodedPath;
  try {
    decodedPath = decodeURIComponent(normalizedPath);
    if (decodedPath.includes('%')) {
      decodedPath = decodeURIComponent(decodedPath);
    }
  } catch {
    return { ok: false, status: 403, error: 'Malformed percent-encoding in endpoint path.' };
  }

  if (
    rawPath.includes('..') ||
    decodedPath.includes('..') ||
    decodedPath.includes('\\') ||
    decodedPath.includes('#') ||
    decodedPath.includes('@') ||
    decodedPath.includes('//') ||
    /[\x00-\x1f\x7f\s]/.test(decodedPath)
  ) {
    return { ok: false, status: 403, error: 'Path traversal or forbidden sequence detected.' };
  }

  const hasAllowedPrefix =
    ALLOWED_USOS_PREFIXES.some((prefix) => normalizedPath.startsWith(prefix)) &&
    ALLOWED_USOS_PREFIXES.some((prefix) => decodedPath.startsWith(prefix));

  if (!hasAllowedPrefix) {
    return { ok: false, status: 403, error: 'USOS endpoint prefix is not allowlisted.' };
  }

  try {
    const base = new URL(baseUrl);
    const targetUrl = new URL(`/${normalizedPath}${rawQuery}`, base);

    if (targetUrl.origin !== base.origin) {
      return { ok: false, status: 403, error: 'Target origin mismatch.' };
    }

    const finalPrefixOk = ALLOWED_USOS_PREFIXES.some((prefix) =>
      targetUrl.pathname.startsWith(`/${prefix}`),
    );
    if (!finalPrefixOk) {
      return { ok: false, status: 403, error: 'Normalized USOS path is not allowlisted.' };
    }

    return { ok: true, targetUrl };
  } catch {
    return { ok: false, status: 400, error: 'Malformed USOS endpoint URL.' };
  }
}

async function readJsonBody(request) {
  try {
    const data = await request.json();
    if (!data || typeof data !== 'object' || Array.isArray(data)) {
      return { ok: false, response: jsonResponse({ error: 'JSON body must be an object.' }, 400) };
    }
    return { ok: true, data };
  } catch {
    return { ok: false, response: jsonResponse({ error: 'Invalid JSON request body.' }, 400) };
  }
}

function getUniversitySecrets(uniConfig, env) {
  const consumerKey = env?.[uniConfig.keyEnv];
  const consumerSecret = env?.[uniConfig.secretEnv];
  if (
    typeof consumerKey !== 'string' ||
    !consumerKey.trim() ||
    typeof consumerSecret !== 'string' ||
    !consumerSecret.trim()
  ) {
    return null;
  }
  return { consumerKey: consumerKey.trim(), consumerSecret: consumerSecret.trim() };
}

async function handleRequestToken(request, env, fetchImpl) {
  const parsed = await readJsonBody(request);
  if (!parsed.ok) return parsed.response;

  const { uni, callbackUrl, scopes } = parsed.data;
  const uniConfig = resolveUniversity(uni);
  if (!uniConfig) {
    return jsonResponse({ error: 'Unsupported university identifier.' }, 400);
  }

  if (!isValidCallbackUrl(callbackUrl)) {
    return jsonResponse({ error: 'Invalid callbackUrl; must use the uniavio:// scheme.' }, 400);
  }

  if (scopes !== undefined && scopes !== null && typeof scopes !== 'string') {
    return jsonResponse({ error: 'Invalid scopes format.' }, 400);
  }

  const effectiveScopes =
    typeof scopes === 'string' && scopes.trim() ? scopes.trim() : DEFAULT_SCOPES;
  if (effectiveScopes.length > 256) {
    return jsonResponse({ error: 'Invalid scopes format.' }, 400);
  }

  const scopeTokens = effectiveScopes.split('|');
  if (scopeTokens.length === 0 || scopeTokens.some((scope) => !ALLOWED_USOS_SCOPES.has(scope))) {
    return jsonResponse({ error: 'Requested USOS scope is not allowlisted.' }, 400);
  }

  const creds = getUniversitySecrets(uniConfig, env);
  if (!creds) {
    return jsonResponse({ error: 'Server is missing USOS consumer credentials for this university.' }, 500);
  }

  const baseTokenUrl = `${uniConfig.baseUrl}/services/oauth/request_token`;
  const authHeader = await generateOAuthHeader({
    method: 'POST',
    url: baseTokenUrl,
    consumerKey: creds.consumerKey,
    consumerSecret: creds.consumerSecret,
    callback: callbackUrl.trim(),
    scopes: effectiveScopes,
  });

  const targetUrl = `${baseTokenUrl}?scopes=${rfc3986Encode(effectiveScopes)}`;
  const usosRes = await fetchImpl(targetUrl, {
    method: 'POST',
    headers: {
      Authorization: authHeader,
      'Content-Type': 'application/x-www-form-urlencoded',
      'User-Agent': 'UniAvio-AuthProxy/1.0',
    },
    body: '',
    redirect: 'manual',
    signal: AbortSignal.timeout(15000),
  });

  const bodyText = await usosRes.text();
  if (!usosRes.ok) {
    const status = usosRes.status >= 500 ? 502 : usosRes.status;
    return jsonResponse({ error: 'USOS request_token failed.', details: bodyText }, status);
  }

  const formParams = new URLSearchParams(bodyText);
  const oauthToken = formParams.get('oauth_token');
  const oauthTokenSecret = formParams.get('oauth_token_secret');
  if (!oauthToken || !oauthTokenSecret) {
    return jsonResponse({ error: 'USOS returned an incomplete request token payload.' }, 502);
  }

  return jsonResponse({
    oauth_token: oauthToken,
    oauth_token_secret: oauthTokenSecret,
    authorize_url: `${uniConfig.baseUrl}/services/oauth/authorize?oauth_token=${rfc3986Encode(oauthToken)}`,
  });
}

async function handleAccessToken(request, env, fetchImpl) {
  const parsed = await readJsonBody(request);
  if (!parsed.ok) return parsed.response;

  const { uni, oauthToken, oauthTokenSecret, oauthVerifier } = parsed.data;
  const uniConfig = resolveUniversity(uni);
  if (!uniConfig) {
    return jsonResponse({ error: 'Unsupported university identifier.' }, 400);
  }

  if (
    typeof oauthToken !== 'string' ||
    !oauthToken.trim() ||
    typeof oauthTokenSecret !== 'string' ||
    !oauthTokenSecret.trim() ||
    typeof oauthVerifier !== 'string' ||
    !oauthVerifier.trim()
  ) {
    return jsonResponse({ error: 'oauthToken, oauthTokenSecret, and oauthVerifier are required.' }, 400);
  }

  const creds = getUniversitySecrets(uniConfig, env);
  if (!creds) {
    return jsonResponse({ error: 'Server is missing USOS consumer credentials for this university.' }, 500);
  }

  const accessTokenUrl = `${uniConfig.baseUrl}/services/oauth/access_token`;
  const authHeader = await generateOAuthHeader({
    method: 'POST',
    url: accessTokenUrl,
    consumerKey: creds.consumerKey,
    consumerSecret: creds.consumerSecret,
    token: oauthToken.trim(),
    tokenSecret: oauthTokenSecret.trim(),
    verifier: oauthVerifier.trim(),
  });

  const usosRes = await fetchImpl(accessTokenUrl, {
    method: 'POST',
    headers: {
      Authorization: authHeader,
      'Content-Type': 'application/x-www-form-urlencoded',
      'User-Agent': 'UniAvio-AuthProxy/1.0',
    },
    body: '',
    redirect: 'manual',
    signal: AbortSignal.timeout(15000),
  });

  const bodyText = await usosRes.text();
  if (!usosRes.ok) {
    const status = usosRes.status >= 500 ? 502 : usosRes.status;
    return jsonResponse({ error: 'USOS access_token exchange failed.', details: bodyText }, status);
  }

  const formParams = new URLSearchParams(bodyText);
  const accessToken = formParams.get('oauth_token');
  const accessSecret = formParams.get('oauth_token_secret');
  if (!accessToken || !accessSecret) {
    return jsonResponse({ error: 'USOS returned an incomplete access token payload.' }, 502);
  }

  return jsonResponse({
    oauth_token: accessToken,
    oauth_token_secret: accessSecret,
  });
}

async function handleUsosProxy(request, env, fetchImpl) {
  const parsed = await readJsonBody(request);
  if (!parsed.ok) return parsed.response;

  const { uni, endpoint, token, tokenSecret } = parsed.data;
  const uniConfig = resolveUniversity(uni);
  if (!uniConfig) {
    return jsonResponse({ error: 'Unsupported university identifier.' }, 400);
  }

  if (
    typeof token !== 'string' ||
    !token.trim() ||
    typeof tokenSecret !== 'string' ||
    !tokenSecret.trim()
  ) {
    return jsonResponse({ error: 'token and tokenSecret are required.' }, 400);
  }

  const validation = validateUsosEndpoint(endpoint, uniConfig.baseUrl);
  if (!validation.ok) {
    return jsonResponse({ error: validation.error }, validation.status || 403);
  }

  const creds = getUniversitySecrets(uniConfig, env);
  if (!creds) {
    return jsonResponse({ error: 'Server is missing USOS consumer credentials for this university.' }, 500);
  }

  const targetUrlStr = validation.targetUrl.toString();
  const authHeader = await generateOAuthHeader({
    method: 'GET',
    url: targetUrlStr,
    consumerKey: creds.consumerKey,
    consumerSecret: creds.consumerSecret,
    token: token.trim(),
    tokenSecret: tokenSecret.trim(),
  });

  const usosRes = await fetchImpl(targetUrlStr, {
    method: 'GET',
    headers: {
      Authorization: authHeader,
      'User-Agent': 'UniAvio-AuthProxy/1.0',
    },
    redirect: 'manual',
    signal: AbortSignal.timeout(15000),
  });

  const bodyBytes = await usosRes.arrayBuffer();
  return new Response(bodyBytes, {
    status: usosRes.status,
    headers: {
      ...CORS_HEADERS,
      'Content-Type': usosRes.headers.get('content-type') || 'application/json; charset=utf-8',
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
    },
  });
}

async function handleFirebaseToken(request, env, fetchImpl) {
  const parsed = await readJsonBody(request);
  if (!parsed.ok) return parsed.response;

  const { uni, token, tokenSecret } = parsed.data;
  const uniConfig = resolveUniversity(uni);
  if (!uniConfig) {
    return jsonResponse({ error: 'Unsupported university identifier.' }, 400);
  }

  if (
    typeof token !== 'string' ||
    !token.trim() ||
    typeof tokenSecret !== 'string' ||
    !tokenSecret.trim()
  ) {
    return jsonResponse({ error: 'token and tokenSecret are required.' }, 400);
  }

  const creds = getUniversitySecrets(uniConfig, env);
  const clientEmail = env?.FIREBASE_CLIENT_EMAIL;
  const privateKeyPem = env?.FIREBASE_PRIVATE_KEY;
  if (
    !creds ||
    typeof clientEmail !== 'string' ||
    !clientEmail.trim() ||
    typeof privateKeyPem !== 'string' ||
    !privateKeyPem.trim()
  ) {
    return jsonResponse({ error: 'Server Firebase or USOS configuration is incomplete.' }, 500);
  }

  const userUrl = `${uniConfig.baseUrl}/services/users/user?fields=id|student_number`;
  const authHeader = await generateOAuthHeader({
    method: 'GET',
    url: userUrl,
    consumerKey: creds.consumerKey,
    consumerSecret: creds.consumerSecret,
    token: token.trim(),
    tokenSecret: tokenSecret.trim(),
  });

  const usosRes = await fetchImpl(userUrl, {
    method: 'GET',
    headers: {
      Authorization: authHeader,
      'User-Agent': 'UniAvio-AuthProxy/1.0',
    },
    redirect: 'manual',
    signal: AbortSignal.timeout(15000),
  });

  if (usosRes.status === 401 || usosRes.status === 403) {
    return jsonResponse({ error: 'Invalid or expired USOS credentials.' }, 401);
  }
  if (usosRes.status >= 500) {
    return jsonResponse({ error: 'USOS identity verification upstream error.' }, 502);
  }
  if (!usosRes.ok) {
    return jsonResponse({ error: 'USOS user verification failed.' }, 401);
  }

  let profile;
  try {
    profile = await usosRes.json();
  } catch {
    return jsonResponse({ error: 'USOS returned an invalid user profile response.' }, 401);
  }

  const usosId =
    profile && profile.id !== null && profile.id !== undefined ? String(profile.id).trim() : '';
  const studentNumber =
    profile && profile.student_number !== null && profile.student_number !== undefined
      ? String(profile.student_number).trim()
      : '';

  const uid = buildScopedFirebaseUid(uniConfig.code, studentNumber, usosId);
  if (!uid) {
    return jsonResponse({ error: 'USOS user profile did not include a valid identifier.' }, 401);
  }

  const effectiveUsosId = usosId || uid;
  const customToken = await createFirebaseCustomToken({
    clientEmail: clientEmail.trim(),
    privateKeyPem,
    uid,
    claims: {
      usosId: effectiveUsosId,
      uni: uniConfig.code,
    },
  });

  return jsonResponse({
    customToken,
    uid,
    usosId: effectiveUsosId,
  });
}

export async function handleRequest(request, env = {}, fetchImpl = fetch) {
  if (request.method === 'OPTIONS') {
    return new Response(null, { status: 204, headers: CORS_HEADERS });
  }

  const url = new URL(request.url);
  const path = url.pathname;

  try {
    if (path === '/health') {
      if (request.method !== 'GET') {
        return jsonResponse({ error: 'Method Not Allowed' }, 405);
      }
      return jsonResponse({ status: 'ok' }, 200);
    }

    if (path === '/oauth/request-token') {
      if (request.method !== 'POST') {
        return jsonResponse({ error: 'Method Not Allowed' }, 405);
      }
      const rateLimitResponse = await enforceIpRateLimit(request, env, 'oauth_request_token');
      if (rateLimitResponse) return rateLimitResponse;
      return await handleRequestToken(request, env, fetchImpl);
    }

    if (path === '/oauth/access-token') {
      if (request.method !== 'POST') {
        return jsonResponse({ error: 'Method Not Allowed' }, 405);
      }
      const rateLimitResponse = await enforceIpRateLimit(request, env, 'oauth_access_token');
      if (rateLimitResponse) return rateLimitResponse;
      return await handleAccessToken(request, env, fetchImpl);
    }

    if (path === '/usos/proxy') {
      if (request.method !== 'POST') {
        return jsonResponse({ error: 'Method Not Allowed' }, 405);
      }
      return await handleUsosProxy(request, env, fetchImpl);
    }

    if (path === '/firebase/token') {
      if (request.method !== 'POST') {
        return jsonResponse({ error: 'Method Not Allowed' }, 405);
      }
      const rateLimitResponse = await enforceIpRateLimit(request, env, 'firebase_token');
      if (rateLimitResponse) return rateLimitResponse;
      return await handleFirebaseToken(request, env, fetchImpl);
    }

    return jsonResponse({ error: 'Not Found' }, 404);
  } catch (err) {
    console.error('[UniAvio-AuthProxy] Unhandled error:', err);
    return jsonResponse({ error: 'Internal Server Error' }, 500);
  }
}

export default {
  fetch(request, env) {
    return handleRequest(request, env, fetch);
  },
};
