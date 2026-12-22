import test from 'node:test';
import assert from 'node:assert/strict';

import { generateOAuthHeader, rfc3986Encode, bytesToBase64 } from '../src/oauth1.js';
import {
  FIREBASE_CUSTOM_TOKEN_AUDIENCE,
  base64ToBytes,
  createFirebaseCustomToken,
  sanitizeFirebaseKey,
} from '../src/firebaseJwt.js';
import {
  buildScopedFirebaseUid,
  handleRequest,
  isValidCallbackUrl,
  resolveUniversity,
  validateUsosEndpoint,
} from '../src/index.js';

const textDecoder = new TextDecoder();
const textEncoder = new TextEncoder();

function extractOAuthParam(authHeader, paramName) {
  const regex = new RegExp(`${paramName}="([^"]*)"`);
  const match = authHeader.match(regex);
  return match ? decodeURIComponent(match[1]) : null;
}

function decodeJwtPart(b64Url) {
  const bytes = base64ToBytes(b64Url);
  return JSON.parse(textDecoder.decode(bytes));
}

async function generateTestRsaKeys() {
  const keyPair = await crypto.subtle.generateKey(
    {
      name: 'RSASSA-PKCS1-v1_5',
      modulusLength: 2048,
      publicExponent: new Uint8Array([1, 0, 1]),
      hash: 'SHA-256',
    },
    true,
    ['sign', 'verify'],
  );

  const pkcs8Buffer = await crypto.subtle.exportKey('pkcs8', keyPair.privateKey);
  const pkcs8B64 = bytesToBase64(new Uint8Array(pkcs8Buffer));
  const lines = pkcs8B64.match(/.{1,64}/g) || [];
  const multilinePem = `-----BEGIN PRIVATE KEY-----\n${lines.join('\n')}\n-----END PRIVATE KEY-----\n`;
  const escapedPem = `"-----BEGIN PRIVATE KEY-----\\n${lines.join('\\n')}\\n-----END PRIVATE KEY-----\\n"`;

  return { keyPair, multilinePem, escapedPem };
}

test('rfc3986Encode koduje poprawnie znaki zarezerwowane i UTF-8', () => {
  assert.equal(rfc3986Encode('abc-def_123.~'), 'abc-def_123.~');
  assert.equal(rfc3986Encode('hello world'), 'hello%20world');
  assert.equal(rfc3986Encode("!*()'"), '%21%2A%28%29%27');
  assert.equal(
    rfc3986Encode('ąęśćżźńłó'),
    '%C4%85%C4%99%C5%9B%C4%87%C5%BC%C5%BA%C5%84%C5%82%C3%B3',
  );
  assert.equal(rfc3986Encode(''), '');
  assert.equal(rfc3986Encode(null), '');
});

test('generateOAuthHeader generuje wektory zgodne z OAuth1Helper.cs (GET bez query)', async () => {
  const header = await generateOAuthHeader({
    method: 'GET',
    url: 'https://usosapi.polsl.pl/services/courses/user',
    consumerKey: 'key1',
    consumerSecret: 'secret1',
    token: 'token1',
    tokenSecret: 'tokenSecret1',
    nonce: 'fixed_nonce_12345',
    timestamp: 1600000000,
  });

  assert.ok(header.startsWith('OAuth '));
  assert.equal(extractOAuthParam(header, 'oauth_consumer_key'), 'key1');
  assert.equal(extractOAuthParam(header, 'oauth_nonce'), 'fixed_nonce_12345');
  assert.equal(extractOAuthParam(header, 'oauth_timestamp'), '1600000000');
  assert.equal(extractOAuthParam(header, 'oauth_token'), 'token1');
  assert.equal(extractOAuthParam(header, 'oauth_signature'), '5AjTMbQBO60/3C6rzfxOXFP5OoU=');
});

test('generateOAuthHeader uwzględnia scopes i callback w podpisie, wykluczając scopes z nagłówka', async () => {
  const header = await generateOAuthHeader({
    method: 'POST',
    url: 'https://usosapi.polsl.pl/services/oauth/request_token',
    consumerKey: 'ck_test',
    consumerSecret: 'cs_test',
    callback: 'uniavio://callback',
    scopes: 'offline_access|studies|grades|cards',
    nonce: 'nonce_abc',
    timestamp: 1700000000,
  });

  assert.ok(!header.includes('scopes='), 'scopes nie może trafić do nagłówka Authorization');
  assert.ok(header.includes('oauth_callback="uniavio%3A%2F%2Fcallback"'));
  assert.equal(extractOAuthParam(header, 'oauth_signature'), 'Kpuf1ys8OWfRRTpCia3r6IdkMt0=');
});

test('generateOAuthHeader uwzględnia query string w podpisie, wykluczając go z nagłówka', async () => {
  const header = await generateOAuthHeader({
    method: 'GET',
    url: 'https://usosapi.polsl.pl/services/tt/student?start=2026-10-01&days=7&fields=type|start_time',
    consumerKey: 'ck_test',
    consumerSecret: 'cs_test',
    token: 'tok_1',
    tokenSecret: 'sec_1',
    nonce: 'nonce_tt',
    timestamp: 1700000123,
  });

  assert.ok(!header.includes('start='));
  assert.ok(!header.includes('days='));
  assert.ok(!header.includes('fields='));
  assert.equal(extractOAuthParam(header, 'oauth_signature'), 'CrqQU8AhlaBN/Lg9EbNF4InM84w=');
});

test('validateUsosEndpoint akceptuje białą listę USOS i odrzuca próby SSRF / path traversal', () => {
  const validEndpoints = [
    'services/tt/student?start=2026-10-01&days=7',
    '/services/users/user?fields=id|student_number',
    'services/terms/terms_index',
    'services/courses/user?fields=course_editions[course_id|term_id]',
    'services/groups/user',
    'services/progs/student',
    'services/grades/terms2',
    'services/cards/cards',
  ];

  for (const endpoint of validEndpoints) {
    const res = validateUsosEndpoint(endpoint, 'https://usosapi.polsl.pl');
    assert.equal(res.ok, true, `Endpoint powinien być dozwolony: ${endpoint}`);
    assert.equal(res.targetUrl.origin, 'https://usosapi.polsl.pl');
  }

  const blockedEndpoints = [
    '',
    '   ',
    'https://evil.com/services/tt/student',
    'http://usosapi.polsl.pl/services/tt/student',
    '//evil.com/services/tt/student',
    'services/tt/../oauth/request_token',
    'services/tt/%2e%2e/oauth/request_token',
    'services/tt/%252e%252e/oauth/request_token',
    'services/tt/student%20test',
    'services/oauth/request_token',
    'services/tt/student@evil.com',
    'services/tt\\student',
    'services/tt/student#fragment',
    'services/tt//student',
  ];

  for (const endpoint of blockedEndpoints) {
    const res = validateUsosEndpoint(endpoint, 'https://usosapi.polsl.pl');
    assert.equal(res.ok, false, `Endpoint powinien być zablokowany (SSRF): ${endpoint}`);
  }
});

test('isValidCallbackUrl i resolveUniversity egzekwują schemat uniavio:// oraz dozwolone uczelnie', () => {
  assert.equal(isValidCallbackUrl('uniavio://callback'), true);
  assert.equal(isValidCallbackUrl('uniavio://oauth-callback?v=1'), true);
  assert.equal(isValidCallbackUrl('https://evil.com/callback'), false);
  assert.equal(isValidCallbackUrl('http://localhost:8080'), false);
  assert.equal(isValidCallbackUrl('javascript:alert(1)'), false);
  assert.equal(isValidCallbackUrl('uniavio://user@evil.com'), false);

  assert.equal(resolveUniversity('polsl')?.baseUrl, 'https://usosapi.polsl.pl');
  assert.equal(resolveUniversity('POLSL')?.code, 'polsl');
  assert.equal(resolveUniversity('other'), null);
  assert.equal(resolveUniversity(''), null);
});

test('sanitizeFirebaseKey usuwa znaki zabronione oraz znaki sterujące ASCII w Firebase RTDB', () => {
  assert.equal(sanitizeFirebaseKey('312.456/A#1$[x]|y '), '312_456_A_1__x__y');
  assert.equal(sanitizeFirebaseKey('312\x00\n\t345\x7f'), '312345');
  assert.equal(sanitizeFirebaseKey('\x01\x1f\x7f'), 'EMPTY');
  assert.equal(sanitizeFirebaseKey(''), 'EMPTY');
  assert.equal(sanitizeFirebaseKey(null), 'EMPTY');
});

test('createFirebaseCustomToken generuje poprawny i weryfikowalny RS256 JWT (z obsługą escapowanych \\n)', async () => {
  const { keyPair, escapedPem } = await generateTestRsaKeys();
  const clientEmail = 'firebase-adminsdk-test@uniavio.iam.gserviceaccount.com';

  const token = await createFirebaseCustomToken({
    clientEmail,
    privateKeyPem: escapedPem,
    uid: '312345',
    claims: { usosId: '9988', uni: 'polsl' },
    nowSeconds: 1700000000,
  });

  const parts = token.split('.');
  assert.equal(parts.length, 3);

  const header = decodeJwtPart(parts[0]);
  const payload = decodeJwtPart(parts[1]);

  assert.deepEqual(header, { alg: 'RS256', typ: 'JWT' });
  assert.equal(payload.iss, clientEmail);
  assert.equal(payload.sub, clientEmail);
  assert.equal(payload.aud, FIREBASE_CUSTOM_TOKEN_AUDIENCE);
  assert.equal(payload.iat, 1700000000);
  assert.equal(payload.exp, 1700003600);
  assert.equal(payload.uid, '312345');
  assert.deepEqual(payload.claims, { usosId: '9988', uni: 'polsl' });

  const signingInput = `${parts[0]}.${parts[1]}`;
  const sigBytes = base64ToBytes(parts[2]);
  const verified = await crypto.subtle.verify(
    'RSASSA-PKCS1-v1_5',
    keyPair.publicKey,
    sigBytes,
    textEncoder.encode(signingInput),
  );
  assert.equal(verified, true);
});

test('Router HTTP obsługuje /health, OPTIONS CORS, walidację /oauth/request-token, /usos/proxy i /firebase/token', async () => {
  const { keyPair, multilinePem } = await generateTestRsaKeys();
  const env = {
    USOS_POLSL_KEY: 'polsl_key',
    USOS_POLSL_SECRET: 'polsl_secret',
    FIREBASE_CLIENT_EMAIL: 'sa@uniavio.iam.gserviceaccount.com',
    FIREBASE_PRIVATE_KEY: multilinePem,
  };

  // 1. GET /health (brak wildcardowego CORS)
  const healthRes = await handleRequest(new Request('https://worker.test/health'), env);
  assert.equal(healthRes.status, 200);
  assert.equal(healthRes.headers.get('Access-Control-Allow-Origin'), null);
  assert.deepEqual(await healthRes.json(), { status: 'ok' });

  // 2. OPTIONS preflight
  const optRes = await handleRequest(
    new Request('https://worker.test/usos/proxy', { method: 'OPTIONS' }),
    env,
  );
  assert.equal(optRes.status, 204);
  assert.equal(optRes.headers.get('Access-Control-Allow-Origin'), null);
  assert.equal(optRes.headers.get('Access-Control-Allow-Methods'), 'GET, POST, OPTIONS');

  // 3. POST /oauth/request-token z niedozwolonym callbackUrl oraz spoza białej listy scopes
  const badCbRes = await handleRequest(
    new Request('https://worker.test/oauth/request-token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uni: 'polsl', callbackUrl: 'https://evil.com/steal' }),
    }),
    env,
  );
  assert.equal(badCbRes.status, 400);

  const badScopeRes = await handleRequest(
    new Request('https://worker.test/oauth/request-token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        uni: 'polsl',
        callbackUrl: 'uniavio://callback',
        scopes: 'offline_access|email',
      }),
    }),
    env,
  );
  assert.equal(badScopeRes.status, 400);

  // 3b. POST /oauth/request-token przekazuje redirect: 'manual' i AbortSignal
  const okReqTokRes = await handleRequest(
    new Request('https://worker.test/oauth/request-token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        uni: 'polsl',
        callbackUrl: 'uniavio://callback',
        scopes: 'offline_access|studies',
      }),
    }),
    env,
    async (targetUrl, init) => {
      assert.equal(init.redirect, 'manual');
      assert.ok(init.signal);
      return new Response('oauth_token=rt1&oauth_token_secret=rs1', { status: 200 });
    },
  );
  assert.equal(okReqTokRes.status, 200);

  // 4. POST /usos/proxy odrzuca SSRF zanim wykona fetch oraz zwraca X-Content-Type-Options: nosniff
  let fetchCalled = false;
  const ssrfRes = await handleRequest(
    new Request('https://worker.test/usos/proxy', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        uni: 'polsl',
        endpoint: 'services/tt/../oauth/request_token',
        token: 'tok',
        tokenSecret: 'sec',
      }),
    }),
    env,
    async () => {
      fetchCalled = true;
      return new Response('{}');
    },
  );
  assert.equal(ssrfRes.status, 403);
  assert.equal(fetchCalled, false);

  const proxyOkRes = await handleRequest(
    new Request('https://worker.test/usos/proxy', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        uni: 'polsl',
        endpoint: 'services/users/user?fields=id',
        token: 'tok',
        tokenSecret: 'sec',
      }),
    }),
    env,
    async (_url, init) => {
      assert.equal(init.redirect, 'manual');
      assert.ok(init.signal);
      return new Response('{"id":"1"}', {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    },
  );
  assert.equal(proxyOkRes.status, 200);
  assert.equal(proxyOkRes.headers.get('X-Content-Type-Options'), 'nosniff');

  // 5. POST /firebase/token weryfikuje użytkownika w USOS i wystawia token z zsanityzowanym student_number
  const fbRes = await handleRequest(
    new Request('https://worker.test/firebase/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uni: 'polsl', token: 'tok_ok', tokenSecret: 'sec_ok' }),
    }),
    env,
    async (targetUrl, init) => {
      assert.equal(targetUrl, 'https://usosapi.polsl.pl/services/users/user?fields=id|student_number');
      assert.equal(init.redirect, 'manual');
      assert.ok(init.signal);
      assert.ok(init.headers.Authorization.startsWith('OAuth '));
      return new Response(JSON.stringify({ id: '88123', student_number: '312.456/A' }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    },
  );
  assert.equal(fbRes.status, 200);
  const fbJson = await fbRes.json();
  assert.equal(fbJson.uid, '312_456_A');
  assert.equal(fbJson.usosId, '88123');
  const tokenParts = fbJson.customToken.split('.');
  const verified = await crypto.subtle.verify(
    'RSASSA-PKCS1-v1_5',
    keyPair.publicKey,
    base64ToBytes(tokenParts[2]),
    textEncoder.encode(`${tokenParts[0]}.${tokenParts[1]}`),
  );
  assert.equal(verified, true);

  // 5b. POST /firebase/token bez numeru albumu dodaje prefiks usos_ (zapobieganie kolizji UID)
  const fbNoAlbumRes = await handleRequest(
    new Request('https://worker.test/firebase/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uni: 'polsl', token: 'tok_ok', tokenSecret: 'sec_ok' }),
    }),
    env,
    async () =>
      new Response(JSON.stringify({ id: '123456', student_number: null }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
  );
  assert.equal(fbNoAlbumRes.status, 200);
  const fbNoAlbumJson = await fbNoAlbumRes.json();
  assert.equal(fbNoAlbumJson.uid, 'usos_123456');

  // 6. POST /firebase/token z 401 z USOS zwraca 401
  const fbUnauthRes = await handleRequest(
    new Request('https://worker.test/firebase/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uni: 'polsl', token: 'bad', tokenSecret: 'bad' }),
    }),
    env,
    async () => new Response('Unauthorized', { status: 401 }),
  );
  assert.equal(fbUnauthRes.status, 401);

  // 7. Nieobsłużony wyjątek nie wycieka szczegółów błędu w JSON 500
  const crashRes = await handleRequest(
    new Request('https://worker.test/firebase/token', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ uni: 'polsl', token: 'tok', tokenSecret: 'sec' }),
    }),
    env,
    async () => {
      throw new Error('SECRET_INTERNAL_STACK_DETAIL');
    },
  );
  assert.equal(crashRes.status, 500);
  assert.deepEqual(await crashRes.json(), { error: 'Internal Server Error' });
});

test('generateOAuthHeader zachowuje duplikaty kluczy query zgodnie z RFC 5849 i sortuje po wartościach', async () => {
  const baseArgs = {
    method: 'GET',
    consumerKey: 'ck_dup',
    consumerSecret: 'cs_dup',
    token: 'tok_dup',
    tokenSecret: 'sec_dup',
    nonce: 'nonce_dup',
    timestamp: 1700000999,
  };

  const h1 = await generateOAuthHeader({
    ...baseArgs,
    url: 'https://usosapi.polsl.pl/services/courses/course_edition?tag=z&tag=a&tag=m',
  });
  const h2 = await generateOAuthHeader({
    ...baseArgs,
    url: 'https://usosapi.polsl.pl/services/courses/course_edition?tag=a&tag=m&tag=z',
  });
  const hSingle = await generateOAuthHeader({
    ...baseArgs,
    url: 'https://usosapi.polsl.pl/services/courses/course_edition?tag=z',
  });
  const hComma = await generateOAuthHeader({
    ...baseArgs,
    url: 'https://usosapi.polsl.pl/services/courses/course_edition?tag=z,a,m',
  });

  const sig1 = extractOAuthParam(h1, 'oauth_signature');
  const sig2 = extractOAuthParam(h2, 'oauth_signature');
  assert.equal(sig1, sig2);
  assert.notEqual(sig1, extractOAuthParam(hSingle, 'oauth_signature'));
  assert.notEqual(sig1, extractOAuthParam(hComma, 'oauth_signature'));
  assert.ok(!h1.includes('tag='));
});

test('buildScopedFirebaseUid izoluje UID pomiędzy uczelniami z zachowaniem wstecznej kompatybilności POLSL', () => {
  assert.equal(buildScopedFirebaseUid('polsl', '312.456/A', '88123'), '312_456_A');
  assert.equal(buildScopedFirebaseUid('POLSL', '', '88123'), 'usos_88123');
  assert.equal(buildScopedFirebaseUid('pw', '312456', '88123'), 'pw_312456');
  assert.equal(buildScopedFirebaseUid('pw', '', '88123'), 'pw_usos_88123');
  assert.equal(buildScopedFirebaseUid('uj', '312456', ''), 'uj_312456');
  assert.notEqual(
    buildScopedFirebaseUid('polsl', '312456', '1'),
    buildScopedFirebaseUid('pw', '312456', '1'),
  );
  assert.equal(buildScopedFirebaseUid('polsl', '', ''), '');
});

test('Rate limiter na IP blokuje nadmiarowe żądania do /oauth/* oraz /firebase/token kodem 429 z Retry-After', async () => {
  const seenKeys = [];
  const rateLimitedEnv = {
    AUTH_RATE_LIMITER: {
      async limit({ key }) {
        seenKeys.push(key);
        return { success: false };
      },
    },
  };

  for (const path of ['/oauth/request-token', '/oauth/access-token', '/firebase/token']) {
    const res = await handleRequest(
      new Request(`https://worker.test${path}`, {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'CF-Connecting-IP': '198.51.100.42',
        },
        body: '{}',
      }),
      rateLimitedEnv,
    );
    assert.equal(res.status, 429);
    assert.equal(res.headers.get('Retry-After'), '60');
  }

  assert.deepEqual(seenKeys, [
    'oauth_request_token:198.51.100.42',
    'oauth_access_token:198.51.100.42',
    'firebase_token:198.51.100.42',
  ]);
});
