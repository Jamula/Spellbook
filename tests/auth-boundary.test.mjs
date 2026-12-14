import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import {
  authorizePrivateRequest,
  assertResourceOwner,
  deriveOwnerId,
  verifyAccessToken
} from '../functions/_lib/auth-boundary.js';

const ISSUER = 'https://auth.example.test/tenant';
const AUDIENCE = 'https://spellbook-ag4.pages.dev/api';
const ORIGIN = 'https://spellbook-ag4.pages.dev';
const NOW_MS = Date.parse('2026-12-05T12:00:00Z');
const NOW_SEC = Math.floor(NOW_MS / 1000);

function toBase64Url(input) {
  const bytes = input instanceof Uint8Array ? input : new TextEncoder().encode(input);
  return Buffer.from(bytes).toString('base64url');
}

async function createRsaKeyPair(kid = 'rsa-key-1') {
  const pair = await crypto.subtle.generateKey(
    {
      name: 'RSASSA-PKCS1-v1_5',
      modulusLength: 2048,
      publicExponent: new Uint8Array([1, 0, 1]),
      hash: 'SHA-256'
    },
    true,
    ['sign', 'verify']
  );
  const publicJwk = await crypto.subtle.exportKey('jwk', pair.publicKey);
  return {
    kid,
    privateKey: pair.privateKey,
    jwk: { ...publicJwk, kid, use: 'sig', alg: 'RS256' }
  };
}

async function createEcKeyPair(kid = 'ec-key-1') {
  const pair = await crypto.subtle.generateKey(
    { name: 'ECDSA', namedCurve: 'P-256' },
    true,
    ['sign', 'verify']
  );
  const publicJwk = await crypto.subtle.exportKey('jwk', pair.publicKey);
  return {
    kid,
    privateKey: pair.privateKey,
    jwk: { ...publicJwk, kid, use: 'sig', alg: 'ES256' }
  };
}

async function signJwt(keyPair, payload, headerOverrides = {}) {
  const alg = keyPair.jwk.alg;
  const header = { alg, typ: 'JWT', kid: keyPair.kid, ...headerOverrides };
  const encodedHeader = toBase64Url(JSON.stringify(header));
  const encodedPayload = toBase64Url(JSON.stringify(payload));
  const signingInput = new TextEncoder().encode(`${encodedHeader}.${encodedPayload}`);
  const algo = alg === 'RS256'
    ? { name: 'RSASSA-PKCS1-v1_5' }
    : { name: 'ECDSA', hash: 'SHA-256' };
  const sig = new Uint8Array(await crypto.subtle.sign(algo, keyPair.privateKey, signingInput));
  return `${encodedHeader}.${encodedPayload}.${toBase64Url(sig)}`;
}

const rsaKey = await createRsaKeyPair();
const ecKey = await createEcKeyPair();
const jwks = { keys: [rsaKey.jwk, ecKey.jwk] };
const baseOptions = {
  issuer: ISSUER,
  audience: AUDIENCE,
  allowedOrigin: ORIGIN,
  nowMs: NOW_MS,
  getJwks: async () => jwks
};

test('two independent users authenticate with distinct derived owners and cannot access each other', async () => {
  const tokenA = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600, token_use: 'access', email: 'shared@example.test'
  });
  const tokenB = await signJwt(ecKey, {
    iss: ISSUER, aud: [AUDIENCE, 'other-aud'], sub: 'user-bob', exp: NOW_SEC + 600, email: 'shared@example.test'
  });

  // Even when a client supplies another user's ID in headers/query, ownership comes only from the verified token.
  const reqA = new Request(`${ORIGIN}/api/decks/1?userId=user-bob`, {
    method: 'GET',
    headers: { Authorization: `Bearer ${tokenA}`, 'X-User-Id': 'user-bob' }
  });
  const reqB = new Request(`${ORIGIN}/api/decks/1`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${tokenB}`, Origin: ORIGIN }
  });

  const authA = await authorizePrivateRequest(reqA, baseOptions);
  const authB = await authorizePrivateRequest(reqB, baseOptions);
  assert.equal(authA.ok, true);
  assert.equal(authB.ok, true);
  assert.notEqual(authA.principal.ownerId, authB.principal.ownerId);
  assert.equal(authA.principal.ownerId, await deriveOwnerId(ISSUER, 'user-alice'));
  assert.equal(authB.principal.ownerId, await deriveOwnerId(ISSUER, 'user-bob'));

  // User A owns A's resource and gets 404 (no existence disclosure) for User B's resource.
  assert.equal(assertResourceOwner(authA.principal, authA.principal.ownerId).ok, true);
  const denied = assertResourceOwner(authA.principal, authB.principal.ownerId);
  assert.equal(denied.ok, false);
  assert.equal(denied.response.status, 404);
  assert.equal(denied.response.headers.get('cache-control'), 'no-store');
  const body = await denied.response.text();
  assert.ok(!body.includes(authB.principal.ownerId));
  assert.ok(!body.includes('user-bob'));
});

test('same subject under different issuers maps to distinct owner identities', async () => {
  const owner1 = await deriveOwnerId('https://issuer-one.example/', 'same-sub');
  const owner2 = await deriveOwnerId('https://issuer-two.example', 'same-sub');
  assert.notEqual(owner1, owner2);
  assert.notEqual(owner1, await deriveOwnerId('https://issuer-one.example', 'same-sub'));
  assert.notEqual(
    await deriveOwnerId(ISSUER, 'alice'),
    await deriveOwnerId(ISSUER, ' alice ')
  );
});

test('issuer and subject identity claims remain exact and are not normalized', async () => {
  const exactSubject = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: ' alice ', exp: NOW_SEC + 600
  });
  const exactIssuer = await signJwt(rsaKey, {
    iss: `${ISSUER}/`, aud: AUDIENCE, sub: 'alice', exp: NOW_SEC + 600
  });

  const verified = await verifyAccessToken(exactSubject, baseOptions);
  assert.equal(verified.ok, true);
  assert.equal(verified.principal.subject, ' alice ');
  assert.equal(
    verified.principal.ownerId,
    await deriveOwnerId(ISSUER, ' alice ')
  );

  const issuerMismatch = await verifyAccessToken(exactIssuer, baseOptions);
  assert.equal(issuerMismatch.ok, false);
  assert.equal(issuerMismatch.status, 401);
});

test('unauthenticated, expired, tampered, wrong-issuer/audience, and algorithm-confusion tokens fail closed', async () => {
  const missingAuth = await authorizePrivateRequest(new Request(`${ORIGIN}/api/decks`), baseOptions);
  assert.equal(missingAuth.ok, false);
  assert.equal(missingAuth.response.status, 401);
  assert.equal(missingAuth.response.headers.get('cache-control'), 'no-store');

  const validPayload = { iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600 };
  const validToken = await signJwt(rsaKey, validPayload);

  // Tampered payload fails signature verification.
  const parts = validToken.split('.');
  const tamperedPayload = toBase64Url(JSON.stringify({ ...validPayload, sub: 'user-bob' }));
  const tampered = `${parts[0]}.${tamperedPayload}.${parts[2]}`;

  // Unsigned alg=none token and HS256 confusion token fail before verification.
  const algNone = `${toBase64Url(JSON.stringify({ alg: 'none', kid: rsaKey.kid }))}.${parts[1]}.sig`;
  const algHs256 = `${toBase64Url(JSON.stringify({ alg: 'HS256', kid: rsaKey.kid }))}.${parts[1]}.${parts[2]}`;
  const embeddedJwk = await signJwt(rsaKey, validPayload, { jwk: rsaKey.jwk });
  const logoutToken = await signJwt(rsaKey, validPayload, { typ: 'logout+jwt' });

  const expiredToken = await signJwt(rsaKey, { ...validPayload, exp: NOW_SEC - 120 });
  const futureNbfToken = await signJwt(rsaKey, { ...validPayload, nbf: NOW_SEC + 120 });
  const wrongIssuer = await signJwt(rsaKey, { ...validPayload, iss: 'https://evil.example' });
  const wrongAudience = await signJwt(rsaKey, { ...validPayload, aud: 'https://other-api.example' });
  const idTokenMisuse = await signJwt(rsaKey, { ...validPayload, token_use: 'id' });
  const missingSub = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, exp: NOW_SEC + 600 });
  const unknownKid = await signJwt(rsaKey, validPayload, { kid: 'rotated-unknown-kid' });

  for (const badToken of [
    'not-a-jwt',
    'a.b.c.d',
    tampered,
    algNone,
    algHs256,
    embeddedJwk,
    logoutToken,
    expiredToken,
    futureNbfToken,
    wrongIssuer,
    wrongAudience,
    idTokenMisuse,
    missingSub,
    unknownKid
  ]) {
    const result = await verifyAccessToken(badToken, baseOptions);
    assert.equal(result.ok, false, `Expected failure for token: ${badToken.slice(0, 24)}`);
    assert.equal(result.status, 401);
    assert.ok(!result.error.includes(badToken));
    assert.ok(!result.error.includes('user-alice'));
  }
});

test('missing server configuration and JWKS outages fail closed with 503', async () => {
  const token = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600 });

  const unconfigured = await authorizePrivateRequest(
    new Request(`${ORIGIN}/api/decks`, { headers: { Authorization: `Bearer ${token}` } }),
    {}
  );
  assert.equal(unconfigured.ok, false);
  assert.equal(unconfigured.response.status, 503);

  const jwksDown = await authorizePrivateRequest(
    new Request(`${ORIGIN}/api/decks`, { headers: { Authorization: `Bearer ${token}` } }),
    { ...baseOptions, getJwks: async () => { throw new Error('network outage'); } }
  );
  assert.equal(jwksDown.ok, false);
  assert.equal(jwksDown.response.status, 503);
});

test('forbidden JWT header properties fail closed even when their values are falsy', async () => {
  const payload = { iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600 };
  const forbiddenHeaders = ['jwk', 'jku', 'x5u', 'x5c', 'crit'];
  const falsyValues = [null, '', false, 0, []];

  for (const name of forbiddenHeaders) {
    for (const value of falsyValues) {
      let jwksFetched = 0;
      const token = await signJwt(rsaKey, payload, { [name]: value });
      const result = await verifyAccessToken(token, {
        ...baseOptions,
        getJwks: async () => { jwksFetched += 1; return jwks; }
      });
      assert.equal(result.ok, false, `Expected ${name}=${JSON.stringify(value)} to be rejected`);
      assert.equal(result.status, 401);
      assert.equal(jwksFetched, 0);
    }
  }
});

test('nonnumeric time settings fail closed before token verification', async () => {
  const validToken = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600
  });
  const expiredToken = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC - 600
  });
  const futureNbfToken = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', nbf: NOW_SEC + 600, exp: NOW_SEC + 1200
  });

  const invalidValues = [
    '',
    '   ',
    null,
    true,
    false,
    'abc',
    'not-a-number',
    [],
    {},
    Number.NaN,
    Number.POSITIVE_INFINITY,
    Number.NEGATIVE_INFINITY
  ];

  for (const invalidValue of invalidValues) {
    for (const optionKey of ['clockSkewSeconds', 'nowMs']) {
      for (const token of [validToken, expiredToken, futureNbfToken]) {
        let jwksFetched = 0;
        const result = await verifyAccessToken(token, {
          ...baseOptions,
          [optionKey]: invalidValue,
          getJwks: async () => { jwksFetched += 1; return jwks; }
        });
        assert.equal(result.ok, false, `Expected 503 for ${optionKey}=${String(invalidValue)}`);
        assert.equal(result.status, 503);
        assert.equal(jwksFetched, 0);
      }
    }
  }

  // Finite numeric strings still convert and enforce expiry cleanly.
  const validNumericString = await verifyAccessToken(validToken, {
    ...baseOptions,
    nowMs: String(NOW_MS),
    clockSkewSeconds: '15'
  });
  assert.equal(validNumericString.ok, true);

  const expiredWithNumericString = await verifyAccessToken(expiredToken, {
    ...baseOptions,
    nowMs: String(NOW_MS),
    clockSkewSeconds: '15'
  });
  assert.equal(expiredWithNumericString.ok, false);
  assert.equal(expiredWithNumericString.status, 401);
});

test('bearer scheme matching is case-insensitive and WWW-Authenticate challenges distinguish missing vs invalid tokens', async () => {
  const validToken = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600
  });
  const expiredToken = await signJwt(rsaKey, {
    iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC - 120
  });
  const expectedOwnerId = await deriveOwnerId(ISSUER, 'user-alice');

  for (const scheme of ['Bearer', 'bearer', 'BEARER', 'BeArEr']) {
    const req = new Request(`${ORIGIN}/api/decks`, {
      headers: { Authorization: `${scheme} ${validToken}` }
    });
    const res = await authorizePrivateRequest(req, baseOptions);
    assert.equal(res.ok, true, `Expected ${scheme} scheme to be accepted`);
    assert.equal(res.principal.ownerId, expectedOwnerId);
  }

  // Missing or non-Bearer credentials receive a bare Bearer challenge without error="invalid_token".
  for (const headers of [
    {},
    { Authorization: '' },
    { Authorization: 'Basic dXNlcjpwYXNz' },
    { Authorization: 'Bearer' },
    { Authorization: 'Bearer   ' },
    { Authorization: `Bearer ${validToken} extra` }
  ]) {
    const res = await authorizePrivateRequest(new Request(`${ORIGIN}/api/decks`, { headers }), baseOptions);
    assert.equal(res.ok, false);
    assert.equal(res.response.status, 401);
    assert.equal(res.response.headers.get('www-authenticate'), 'Bearer');
    assert.equal(res.response.headers.get('cache-control'), 'no-store');
  }

  // Tokens presented with a Bearer scheme that fail verification receive error="invalid_token".
  for (const authHeader of [
    'Bearer not-a-jwt',
    `bearer ${expiredToken}`,
    `BEARER ${expiredToken}`
  ]) {
    const res = await authorizePrivateRequest(
      new Request(`${ORIGIN}/api/decks`, { headers: { Authorization: authHeader } }),
      baseOptions
    );
    assert.equal(res.ok, false);
    assert.equal(res.response.status, 401);
    assert.equal(res.response.headers.get('www-authenticate'), 'Bearer error="invalid_token"');
    assert.equal(res.response.headers.get('cache-control'), 'no-store');
  }
});

test('cross-origin mutating requests are blocked before token verification', async () => {
  let jwksFetched = 0;
  const token = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: 'user-alice', exp: NOW_SEC + 600 });
  const req = new Request(`${ORIGIN}/api/decks/1`, {
    method: 'DELETE',
    headers: { Authorization: `Bearer ${token}`, Origin: 'https://evil.example' }
  });
  const res = await authorizePrivateRequest(req, {
    ...baseOptions,
    getJwks: async () => { jwksFetched += 1; return jwks; }
  });
  assert.equal(res.ok, false);
  assert.equal(res.response.status, 403);
  assert.equal(jwksFetched, 0);
});

test('browser auth transaction store persists single-use entries and durably invalidates prior generations on revoke', () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-transaction.js', import.meta.url), 'utf8');
  const backing = new Map();
  const localBacking = new Map();
  const sessionStorage = {
    getItem: key => (backing.has(key) ? backing.get(key) : null),
    setItem: (key, value) => backing.set(key, String(value)),
    removeItem: key => backing.delete(key)
  };
  const localStorage = {
    getItem: key => (localBacking.has(key) ? localBacking.get(key) : null),
    setItem: (key, value) => localBacking.set(key, String(value)),
    removeItem: key => localBacking.delete(key)
  };
  const context = vm.createContext({ window: {}, sessionStorage, localStorage });
  vm.runInContext(script, context);
  const store = context.window.spellbookAuthTransaction;

  const txKey = 'spellbook.pkce.transaction.v1';
  const genKey = 'spellbook.pkce.generation.v1';
  const signOutGenKey = 'spellbook.auth.session.sign-out-generation.v1';

  store.save(txKey, '{"state":"s1"}', genKey, signOutGenKey);
  assert.equal(store.take(txKey, genKey, signOutGenKey), '{"state":"s1"}');
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  // Revoking invalidates an un-cleared transaction even across reload/fresh consumer.
  store.save(txKey, '{"state":"stale"}', genKey, signOutGenKey);
  store.revoke(genKey);
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  // Fresh save under the incremented generation succeeds, and corrupt JSON fails closed.
  store.save(txKey, '{"state":"fresh"}', genKey, signOutGenKey);
  assert.equal(store.take(txKey, genKey, signOutGenKey), '{"state":"fresh"}');
  sessionStorage.setItem(txKey, '{not-json');
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  store.save(txKey, '{"state":"cleared"}', genKey, signOutGenKey);
  store.clear(txKey);
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  store.save(txKey, '{"state":"pre-sign-out"}', genKey, signOutGenKey);
  localStorage.setItem(signOutGenKey, '1');
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  store.save(txKey, '{"state":"newer-attempt"}', genKey, signOutGenKey);
  store.discard(txKey, '{"state":"stale-attempt"}');
  assert.equal(store.take(txKey, genKey, signOutGenKey), '{"state":"newer-attempt"}');
  store.save(txKey, '{"state":"stale-attempt"}', genKey, signOutGenKey);
  store.discard(txKey, '{"state":"stale-attempt"}');
  assert.equal(store.take(txKey, genKey, signOutGenKey), null);

  assert.throws(
    () => store.save(
      txKey,
      JSON.stringify({ SignOutMarker: 'older-marker' }),
      genKey,
      signOutGenKey),
    /marker changed/i);
  assert.equal(sessionStorage.getItem(txKey), null);
});

test('cross-tab auth sign-out publishes only a token-free event marker', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const tabs = [];

  function createTab() {
    const listeners = new Map();
    const tab = { listeners };
    const window = {
      addEventListener(type, listener) {
        if (!listeners.has(type)) listeners.set(type, []);
        listeners.get(type).push(listener);
      }
    };
    const localStorage = {
      getItem(key) {
        return values.has(key) ? values.get(key) : null;
      },
      setItem(key, value) {
        const next = String(value);
        values.set(key, next);
        for (const other of tabs) {
          if (other === tab) continue;
          for (const listener of other.listeners.get('storage') ?? []) {
            listener({ key, newValue: next });
          }
        }
      },
      removeItem(key) {
        values.delete(key);
        for (const other of tabs) {
          if (other === tab) continue;
          for (const listener of other.listeners.get('storage') ?? []) {
            listener({ key, newValue: null });
          }
        }
      }
    };
    const context = vm.createContext({
      window,
      localStorage,
      console,
      Date,
      Math,
      setTimeout,
      clearTimeout
    });
    vm.runInContext(script, context);
    tab.api = window.spellbookAuthSession;
    tabs.push(tab);
    return tab;
  }

  const tabA = createTab();
  const tabB = createTab();
  let signOutA = 0;
  let signOutB = 0;
  tabA.api.subscribe({ invokeMethodAsync: async () => { signOutA += 1; } });
  tabB.api.subscribe({ invokeMethodAsync: async () => { signOutB += 1; } });

  await tabA.api.publishSignOut();
  assert.equal(signOutA, 0);
  assert.equal(signOutB, 1);
  assert.equal(
    typeof values.get('spellbook.auth.session.sign-out-generation.v1'),
    'string');
  assert.ok(values.get('spellbook.auth.session.sign-out-generation.v1').length > 0);
  assert.equal(values.has('spellbook.auth.session.sign-out.v1'), false);

  for (const tab of [tabA, tabB]) {
    for (const listener of tab.listeners.get('pageshow') ?? [])
      await listener();
  }
  assert.equal(signOutA, 0);
  assert.equal(signOutB, 1);

  values.set('spellbook.auth.session.sign-out-generation.v1', 'missed-marker');
  for (const listener of tabB.listeners.get('pageshow') ?? [])
    await listener();
  assert.equal(signOutB, 2);

  const tabC = createTab();
  tabC.api.subscribe({
    invokeMethodAsync: async () => {
      throw new Error('cleanup failed');
    }
  });
  await assert.rejects(
    () => tabA.api.publishSignOut(),
    /could not complete sign-out cleanup/i);
});

test('cross-tab auth sign-out advances a rolled-back generation with cookie fallback', async () => {
  const signalScript = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const transactionScript = readFileSync(new URL('../Spellbook/wwwroot/js/auth-transaction.js', import.meta.url), 'utf8');
  const channels = [];
  const now = Date.parse('2026-01-01T00:00:00Z');
  const staleTimestamp = (now + 1000).toString(36);
  const staleStorageMarker = `${staleTimestamp}-z-before-sign-out`;
  const staleCookieMarker = `${staleTimestamp}-a-before-sign-out`;
  const lockAcquiredTimestamp = (now + 2000).toString(36);
  const lockAcquiredMarker =
    `${lockAcquiredTimestamp}-during-lock`;
  let storageMarker = staleStorageMarker;
  const cookieJar = new Map([
    ['spellbook-auth-signout-generation', staleCookieMarker]
  ]);
  class RolledBackDate extends Date {
    static now() {
      return now;
    }
  }

  class FakeBroadcastChannel {
    constructor(name) {
      this.name = name;
      this.closed = false;
      channels.push(this);
    }
    postMessage(data) {
      for (const channel of channels) {
        if (channel !== this &&
            channel.name === this.name &&
            !channel.closed) {
          channel.onmessage?.({ data });
        }
      }
    }
    close() {
      this.closed = true;
    }
  }

  function createTab() {
    const listeners = new Map();
    const sessionValues = new Map();
    const window = {
      addEventListener(type, listener) {
        if (!listeners.has(type)) listeners.set(type, []);
        listeners.get(type).push(listener);
      }
    };
    const document = {};
    Object.defineProperty(document, 'cookie', {
      get() {
        return [...cookieJar].map(([name, value]) => `${name}=${value}`).join('; ');
      },
      set(value) {
        const [pair] = value.split(';', 1);
        const [name, next] = pair.split('=');
        if (value.toLowerCase().includes('max-age=0'))
          cookieJar.delete(name);
        else
          cookieJar.set(name, next);
      }
    });
    const localStorage = {
      getItem(key) {
        return key === 'spellbook.auth.session.sign-out-generation.v1'
          ? storageMarker
          : null;
      },
      setItem() {
        throw new Error('QuotaExceededError');
      },
      removeItem() {
        throw new Error('QuotaExceededError');
      }
    };
    const sessionStorage = {
      getItem(key) {
        return sessionValues.has(key) ? sessionValues.get(key) : null;
      },
      setItem(key, value) {
        sessionValues.set(key, String(value));
      },
      removeItem(key) {
        sessionValues.delete(key);
      }
    };
    const context = vm.createContext({
      window,
      document,
      localStorage,
      sessionStorage,
      location: { protocol: 'https:' },
      navigator: {
        locks: {
          async request(_name, action) {
            storageMarker = lockAcquiredMarker;
            return action();
          }
        }
      },
      BroadcastChannel: FakeBroadcastChannel,
      console,
      Date: RolledBackDate,
      Math,
      setTimeout,
      clearTimeout
    });
    vm.runInContext(signalScript, context);
    vm.runInContext(transactionScript, context);
    return window;
  }

  const tabA = createTab();
  const tabB = createTab();
  let signOutA = 0;
  let signOutB = 0;
  tabA.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => { signOutA += 1; }
  });
  tabB.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => { signOutB += 1; }
  });

  const txKey = 'spellbook.pkce.transaction.v1';
  const pkceKey = 'spellbook.pkce.generation.v1';
  const signOutKey = 'spellbook.auth.session.sign-out-generation.v1';
  tabB.spellbookAuthTransaction.save(
    txKey,
    '{"state":"before-sign-out"}',
    pkceKey,
    signOutKey);

  await tabA.spellbookAuthSession.publishSignOut();
  assert.equal(signOutA, 0);
  assert.equal(signOutB, 1);
  assert.equal(
    typeof tabB.spellbookAuthSession.getSignOutGeneration(),
    'string');
  assert.ok(tabB.spellbookAuthSession.getSignOutGeneration().length > 0);
  assert.equal(
    tabB.spellbookAuthTransaction.take(txKey, pkceKey, signOutKey),
    null);
  const generation =
    tabA.spellbookAuthSession.getSignOutGeneration();
  assert.ok(Number.parseInt(generation.split('-')[0], 36) >
    Number.parseInt(lockAcquiredTimestamp, 36));
  assert.equal(
    cookieJar.get('spellbook-auth-signout-generation'),
    generation);
});

test('cross-tab auth sign-out falls back when BroadcastChannel publishing throws', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const cookieJar = new Map();
  const channels = [];

  class ThrowingBroadcastChannel {
    constructor(name) {
      this.name = name;
      channels.push(this);
    }
    postMessage() {
      throw new Error('BroadcastChannel unavailable');
    }
    close() {
    }
  }

  const storageListeners = [];
  const window = {
    addEventListener(type, listener) {
      if (type === 'storage') storageListeners.push(listener);
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar].map(([name, value]) => `${name}=${value}`).join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      const next = String(value);
      values.set(key, next);
      for (const listener of storageListeners) {
        listener({ key, newValue: next });
      }
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    location: { protocol: 'https:' },
    BroadcastChannel: ThrowingBroadcastChannel,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  await window.spellbookAuthSession.publishSignOut();
  assert.ok(values.get('spellbook.auth.session.sign-out-generation.v1'));
  assert.ok(cookieJar.has('spellbook-auth-signout-generation'));
});

test('cross-tab auth subscription falls back when BroadcastChannel construction throws', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  let cookie = '';
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return cookie;
    },
    set(value) {
      cookie = value.split(';', 1)[0];
    }
  });
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  class ThrowingBroadcastChannel {
    constructor() {
      throw new Error('BroadcastChannel unavailable');
    }
  }
  const context = vm.createContext({
    window,
    document,
    localStorage,
    location: { protocol: 'https:' },
    BroadcastChannel: ThrowingBroadcastChannel,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  assert.doesNotThrow(() => window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  }));
  await window.spellbookAuthSession.publishSignOut();
  assert.ok(values.get('spellbook.auth.session.sign-out-generation.v1'));
});

test('cross-tab auth subscription rejects when no event transport or durable marker is available', () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return '';
    },
    set() {
    }
  });
  const localStorage = {
    getItem() {
      return null;
    },
    setItem() {
      throw new Error('QuotaExceededError');
    },
    removeItem() {
      throw new Error('QuotaExceededError');
    }
  };
  class ThrowingBroadcastChannel {
    constructor() {
      throw new Error('BroadcastChannel unavailable');
    }
  }
  const context = vm.createContext({
    window,
    document,
    localStorage,
    BroadcastChannel: ThrowingBroadcastChannel,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  assert.throws(
    () => window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    }),
    /durable sign-out marker store/);
});

test('cross-tab auth subscription rejects cookie-only persistence without an event transport', () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  let cookie = '';
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return cookie;
    },
    set(value) {
      cookie = value.split(';', 1)[0];
    }
  });
  const localStorage = {
    getItem() {
      return null;
    },
    setItem() {
      throw new Error('QuotaExceededError');
    },
    removeItem() {
      throw new Error('QuotaExceededError');
    }
  };
  class ThrowingBroadcastChannel {
    constructor() {
      throw new Error('BroadcastChannel unavailable');
    }
  }
  const context = vm.createContext({
    window,
    document,
    localStorage,
    BroadcastChannel: ThrowingBroadcastChannel,
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);

  assert.throws(
    () => window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    }),
    /event transport/);
});

test('cross-tab auth uses cookie takeover ownership when localStorage is read-only', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const channels = [];
  const cookieJar = new Map();

  class SharedBroadcastChannel {
    constructor(name) {
      this.name = name;
      this.closed = false;
      channels.push(this);
    }
    postMessage(data) {
      for (const channel of channels) {
        if (channel !== this &&
            channel.name === this.name &&
            !channel.closed) {
          channel.onmessage?.({ data });
        }
      }
    }
    close() {
      this.closed = true;
    }
  }

  function createTab() {
    const listeners = new Map();
    const sessionValues = new Map();
    const window = {
      addEventListener(type, listener) {
        listeners.set(type, listener);
      }
    };
    const document = {};
    Object.defineProperty(document, 'cookie', {
      get() {
        return [...cookieJar]
          .map(([name, value]) => `${name}=${value}`)
          .join('; ');
      },
      set(value) {
        const [pair] = value.split(';', 1);
        const [name, next] = pair.split('=');
        if (value.toLowerCase().includes('max-age=0'))
          cookieJar.delete(name);
        else
          cookieJar.set(name, next);
      }
    });
    const localStorage = {
      getItem() {
        return null;
      },
      setItem() {
        throw new Error('QuotaExceededError');
      },
      removeItem() {
        throw new Error('QuotaExceededError');
      }
    };
    const sessionStorage = {
      getItem(key) {
        return sessionValues.get(key) ?? null;
      },
      setItem(key, value) {
        sessionValues.set(key, String(value));
      },
      removeItem(key) {
        sessionValues.delete(key);
      }
    };
    const context = vm.createContext({
      window,
      document,
      localStorage,
      sessionStorage,
      location: { protocol: 'https:' },
      navigator: { locks: { request: (_name, action) => action() } },
      BroadcastChannel: SharedBroadcastChannel,
      console,
      Date,
      Math,
      setTimeout,
      clearTimeout
    });
    vm.runInContext(script, context);
    window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    });
    return window.spellbookAuthSession;
  }

  const owner = createTab();
  const peer = createTab();
  const publication = owner.publishSignOut();
  const generation = owner.getSignOutGeneration();
  assert.ok(cookieJar.has(
    'spellbook-auth-provider-logout-takeover-claim'));
  assert.equal(
    await owner.claimPendingProviderLogout(generation),
    true);
  assert.equal(
    await peer.claimPendingProviderLogout(generation),
    false);
  await publication;
});

test('cross-tab auth falls back to localStorage when browser cookies throw', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      throw new DOMException('Cookies disabled', 'SecurityError');
    },
    set() {
      throw new DOMException('Cookies disabled', 'SecurityError');
    }
  });
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    DOMException,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  assert.doesNotThrow(() => window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  }));
  await window.spellbookAuthSession.publishSignOut();
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), true);
  assert.equal(
    await window.spellbookAuthSession.clearPendingProviderLogout(
      window.spellbookAuthSession.getSignOutGeneration()),
    true);
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), false);
});

test('cross-tab auth uses cookies when accessing localStorage itself throws', async () => {
  const script = readFileSync(new URL(
    '../Spellbook/wwwroot/js/auth-session.js',
    import.meta.url), 'utf8');
  const cookieJar = new Map();
  const channels = [];
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar]
        .map(([name, value]) => `${name}=${value}`)
        .join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  class FakeBroadcastChannel {
    constructor(name) {
      this.name = name;
      channels.push(this);
    }
    postMessage(data) {
      for (const channel of channels) {
        if (channel !== this &&
            channel.name === this.name)
          channel.onmessage?.({ data });
      }
    }
    close() {
    }
  }
  const sessionValues = new Map();
  const context = vm.createContext({
    window,
    document,
    sessionStorage: {
      getItem: key => sessionValues.get(key) ?? null,
      setItem: (key, value) => sessionValues.set(key, String(value)),
      removeItem: key => sessionValues.delete(key)
    },
    location: { protocol: 'https:' },
    navigator: { locks: { request: (_name, action) => action() } },
    BroadcastChannel: FakeBroadcastChannel,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  Object.defineProperty(context, 'localStorage', {
    configurable: true,
    get() {
      throw new DOMException(
        'localStorage access denied',
        'SecurityError');
    }
  });
  vm.runInContext(script, context);

  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });
  const marker = await window.spellbookAuthSession.publishSignOut();
  assert.equal(window.spellbookAuthSession.getSignOutGeneration(), marker);
  assert.equal(
    await window.spellbookAuthSession.claimPendingProviderLogout(marker),
    true);
  assert.ok(cookieJar.has('spellbook-auth-signout-generation'));
  assert.ok(cookieJar.has(
    'spellbook-auth-provider-logout-takeover-claim'));
});

test('interleaved storage and BroadcastChannel sign-outs are handled once per marker', () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  let storageListener;
  let channel;
  const values = new Map();
  const window = {
    addEventListener(type, listener) {
      if (type === 'storage') storageListener = listener;
    }
  };
  class FakeBroadcastChannel {
    constructor() {
      channel = this;
    }
    postMessage() {
    }
    close() {
    }
  }
  const document = { cookie: '' };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    location: { protocol: 'https:' },
    BroadcastChannel: FakeBroadcastChannel,
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);
  let handled = 0;
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => { handled += 1; }
  });

  storageListener({
    key: 'spellbook.auth.session.sign-out-generation.v1',
    newValue: 'marker-a'
  });
  storageListener({
    key: 'spellbook.auth.session.sign-out-generation.v1',
    newValue: 'marker-b'
  });
  channel.onmessage({ data: { type: 'sign-out', marker: 'marker-a' } });
  channel.onmessage({ data: { type: 'sign-out', marker: 'marker-b' } });

  assert.equal(handled, 2);
});

test('cross-tab sign-out coordinates asynchronously discovered peers', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const channels = [];
  class DelayedBroadcastChannel {
    constructor(name) {
      this.name = name;
      channels.push(this);
    }
    postMessage(data) {
      for (const channel of channels) {
        if (channel !== this &&
            channel.name === this.name &&
            !channel.closed) {
          setTimeout(() => channel.onmessage?.({ data }), 0);
        }
      }
    }
    close() {
      this.closed = true;
    }
  }

  function createTab() {
    const values = new Map();
    const window = {
      addEventListener() {
      }
    };
    const localStorage = {
      getItem(key) {
        return values.has(key) ? values.get(key) : null;
      },
      setItem(key, value) {
        values.set(key, String(value));
      },
      removeItem(key) {
        values.delete(key);
      }
    };
    const context = vm.createContext({
      window,
      document: { cookie: '' },
      localStorage,
      location: { protocol: 'https:' },
      BroadcastChannel: DelayedBroadcastChannel,
      console,
      Date,
      Math,
      setTimeout,
      clearTimeout
    });
    vm.runInContext(script, context);
    return window;
  }

  const tabA = createTab();
  const tabB = createTab();
  tabA.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });
  tabB.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {
      throw new Error('cleanup failed');
    }
  });

  await assert.rejects(
    () => tabA.spellbookAuthSession.publishSignOut(),
    /could not complete sign-out cleanup/i);
});

test('cross-tab sign-out expires stale peer presence recoverably', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.presence.v1.terminated-tab', String(Date.now() - 5000)]
  ]);
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    get length() {
      return values.size;
    },
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    },
    key(index) {
      return [...values.keys()][index] ?? null;
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });

  await window.spellbookAuthSession.publishSignOut();
  assert.equal(
    values.has('spellbook.auth.session.presence.v1.terminated-tab'),
    false);
});

test('cross-tab sign-out removes BFCache pages from live peers and restores them after reconciliation', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const listeners = new Map();
  const documentListeners = new Map();
  const window = {
    addEventListener(type, listener) {
      listeners.set(type, listener);
    }
  };
  const document = {
    cookie: '',
    visibilityState: 'visible',
    addEventListener(type, listener) {
      documentListeners.set(type, listener);
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });

  const presenceKeys = () => [...values.keys()]
    .filter(key => key.startsWith(
      'spellbook.auth.session.presence.v1.'));
  assert.equal(presenceKeys().length, 1);
  listeners.get('pagehide')({ persisted: true });
  assert.equal(presenceKeys().length, 0);
  assert.ok([...values.keys()].some(key =>
    key.startsWith('spellbook.auth.session.suspended.v1.')));
  await listeners.get('pageshow')({ persisted: true });
  assert.equal(presenceKeys().length, 1);
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);

  document.visibilityState = 'hidden';
  documentListeners.get('visibilitychange')();
  assert.ok([...values.keys()].some(key =>
    key.startsWith('spellbook.auth.session.suspended.v1.')));
  listeners.get('pagehide')({ persisted: false });
  assert.equal(presenceKeys().length, 0);
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);
});

test('cross-tab sign-out recovers an abandoned suspension marker from a discarded token-free document', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  let now = Date.now();
  const values = new Map([
    [
      'spellbook.auth.session.suspended.v1.discarded-tab',
      String(now - 5000)
    ]
  ]);
  const cookieJar = new Map([
    [
      'spellbook-auth-session-suspended-v1-discarded-tab',
      String(now - 5000)
    ]
  ]);
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar]
        .map(([name, value]) => `${name}=${value}`)
        .join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    get length() {
      return values.size;
    },
    key(index) {
      return [...values.keys()][index] ?? null;
    },
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, String(value)),
    removeItem: key => values.delete(key)
  };
  vm.runInContext(script, vm.createContext({
    window,
    document,
    localStorage,
    console,
    Date: { now: () => now },
    Math,
    setTimeout,
    clearTimeout
  }));
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });

  await window.spellbookAuthSession.publishSignOut();
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);
  assert.equal(
    [...cookieJar.keys()].some(key =>
      key.startsWith('spellbook-auth-session-suspended-v1-')),
    false);
});

test('cross-tab sign-out retires permanently unloaded suspended peers', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const channels = [];

  class SharedBroadcastChannel {
    constructor() {
      this.closed = false;
      channels.push(this);
    }
    postMessage(data) {
      for (const channel of channels) {
        if (channel !== this && !channel.closed)
          channel.onmessage?.({ data });
      }
    }
    close() {
      this.closed = true;
    }
  }

  function createTab() {
    const listeners = new Map();
    const documentListeners = new Map();
    const timers = [];
    const window = {
      addEventListener(type, listener) {
        listeners.set(type, listener);
      }
    };
    const document = {
      cookie: '',
      visibilityState: 'visible',
      addEventListener(type, listener) {
        documentListeners.set(type, listener);
      }
    };
    const localStorage = {
      get length() {
        return values.size;
      },
      key(index) {
        return [...values.keys()][index] ?? null;
      },
      getItem(key) {
        return values.get(key) ?? null;
      },
      setItem(key, value) {
        values.set(key, String(value));
      },
      removeItem(key) {
        values.delete(key);
      }
    };
    vm.runInContext(script, vm.createContext({
      window,
      document,
      localStorage,
      BroadcastChannel: SharedBroadcastChannel,
      console,
      Date,
      Math,
      setTimeout(callback) {
        timers.push(callback);
        return timers.length;
      },
      clearTimeout(timer) {
        timers[timer - 1] = null;
      }
    }));
    window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    });
    return {
      api: window.spellbookAuthSession,
      channel: channels.at(-1),
      document,
      documentListeners,
      listeners,
      timers
    };
  }

  const publisher = createTab();
  const unloaded = createTab();

  unloaded.document.visibilityState = 'hidden';
  unloaded.documentListeners.get('visibilitychange')();
  assert.ok([...values.keys()].some(key =>
    key.startsWith('spellbook.auth.session.suspended.v1.')));

  unloaded.listeners.get('pagehide')({ persisted: false });
  unloaded.channel.close();
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);

  const publication = publisher.api.publishSignOut();
  await new Promise(resolve => setImmediate(resolve));
  publisher.timers.at(-1)?.();
  await publication;
});

test('cross-tab sign-out excludes suspended documents and reconciles them after resume', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const tabs = [];

  function createTab() {
    const listeners = new Map();
    const timers = [];
    const tab = {
      listeners,
      timers,
      suspended: false
    };
    const window = {
      addEventListener(type, listener) {
        listeners.set(type, listener);
      }
    };
    const localStorage = {
      get length() {
        return values.size;
      },
      key(index) {
        return [...values.keys()][index] ?? null;
      },
      getItem(key) {
        return values.has(key) ? values.get(key) : null;
      },
      setItem(key, value) {
        const next = String(value);
        values.set(key, next);
        for (const other of tabs) {
          if (other === tab ||
              (other.suspended &&
               key ===
                 'spellbook.auth.session.sign-out-generation.v1')) {
            continue;
          }
          other.listeners.get('storage')?.({ key, newValue: next });
        }
      },
      removeItem(key) {
        values.delete(key);
        for (const other of tabs) {
          if (other !== tab)
            other.listeners.get('storage')?.({ key, newValue: null });
        }
      }
    };
    vm.runInContext(script, vm.createContext({
      window,
      document: { cookie: '' },
      localStorage,
      console,
      Date,
      Math,
      setTimeout(callback) {
        timers.push(callback);
        return timers.length;
      },
      clearTimeout(timer) {
        timers[timer - 1] = null;
      }
    }));
    tab.api = window.spellbookAuthSession;
    tabs.push(tab);
    return tab;
  }

  const publisher = createTab();
  const suspended = createTab();
  let publisherCleanups = 0;
  let suspendedCleanups = 0;
  publisher.api.subscribe({
    invokeMethodAsync: async () => { publisherCleanups += 1; }
  });
  suspended.api.subscribe({
    invokeMethodAsync: async () => { suspendedCleanups += 1; }
  });

  suspended.suspended = true;
  suspended.listeners.get('pagehide')({ persisted: true });
  assert.ok([...values.keys()].some(key =>
    key.startsWith('spellbook.auth.session.suspended.v1.')));

  const firstPublication = publisher.api.publishSignOut();
  await new Promise(resolve => setImmediate(resolve));
  publisher.timers.at(-1)?.();
  await assert.rejects(
    firstPublication,
    /did not acknowledge sign-out cleanup/i);
  assert.equal(publisher.api.hasPendingProviderLogout(), true);
  assert.equal(suspendedCleanups, 0);

  const retryWhileSuspended = publisher.api.publishSignOut();
  await new Promise(resolve => setImmediate(resolve));
  publisher.timers.at(-1)?.();
  await assert.rejects(
    retryWhileSuspended,
    /did not acknowledge sign-out cleanup/i);
  assert.equal(suspendedCleanups, 0);

  suspended.suspended = false;
  assert.equal(
    await suspended.listeners.get('pageshow')({ persisted: true }),
    true);
  assert.equal(suspendedCleanups, 1);
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);

  const resumedPublication = publisher.api.publishSignOut();
  await new Promise(resolve => setImmediate(resolve));
  publisher.timers.at(-1)?.();
  await resumedPublication;
  assert.equal(suspendedCleanups, 2);
  assert.equal(publisherCleanups, 0);
});

test('cross-tab sign-out keeps a resumed page non-public until its durable generation is reconciled', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const listeners = new Map();
  const window = {
    addEventListener(type, listener) {
      listeners.set(type, listener);
    }
  };
  const localStorage = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, String(value)),
    removeItem: key => values.delete(key)
  };
  vm.runInContext(script, vm.createContext({
    window, localStorage, document: { cookie: '' }, console, Date, Math
  }));
  let finishCleanup;
  let cleanups = 0;
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {
      cleanups += 1;
      await new Promise(resolve => {
        finishCleanup = resolve;
      });
    }
  });

  const presenceKeys = () => [...values.keys()]
    .filter(key => key.startsWith(
      'spellbook.auth.session.presence.v1.'));
  values.set(
    'spellbook.auth.session.sign-out-generation.v1',
    'durable-marker');
  listeners.get('pagehide')({ persisted: true });
  const resumed = listeners.get('pageshow')({ persisted: true });

  assert.equal(cleanups, 1);
  assert.equal(presenceKeys().length, 0);
  finishCleanup();
  assert.equal(await resumed, true);
  assert.equal(presenceKeys().length, 1);
});

test('cross-tab sign-out resumes a reauthenticated page with only the canonical durable generation', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const olderMarker = `${(Date.now() - 1000).toString(36)}-older`;
  const canonicalMarker = `${Date.now().toString(36)}-canonical`;
  const values = new Map([
    [
      'spellbook.auth.session.sign-out-generation.v1',
      olderMarker
    ]
  ]);
  const sessionValues = new Map([
    [
      'spellbook.auth.session.local-provider-logout-publication.v1',
      JSON.stringify({
        SignOutGeneration: canonicalMarker,
        Completed: true
      })
    ]
  ]);
  const listeners = new Map();
  const window = {
    addEventListener(type, listener) {
      listeners.set(type, listener);
    }
  };
  const cookieJar = new Map([
    ['spellbook-auth-signout-generation', canonicalMarker]
  ]);
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar]
        .map(([name, value]) => `${name}=${value}`)
        .join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, String(value)),
    removeItem: key => values.delete(key)
  };
  const sessionStorage = {
    getItem: key => sessionValues.get(key) ?? null,
    setItem: (key, value) => sessionValues.set(key, String(value)),
    removeItem: key => sessionValues.delete(key)
  };
  vm.runInContext(script, vm.createContext({
    window,
    document,
    localStorage,
    sessionStorage,
    console,
    Date,
    Math
  }));
  let cleanups = 0;
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {
      cleanups += 1;
    }
  });

  assert.equal(
    window.spellbookAuthSession.getSignOutGeneration(),
    canonicalMarker);
  listeners.get('pagehide')({ persisted: true });
  assert.equal(
    await listeners.get('pageshow')({ persisted: true }),
    true);
  assert.equal(cleanups, 0);
});

test('cross-tab sign-out recovers from a peer that terminates during publication', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  let now = Date.now();
  const values = new Map([
    ['spellbook.auth.session.presence.v1.terminated-tab', String(now)]
  ]);
  const timers = [];
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    get length() {
      return values.size;
    },
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    },
    key(index) {
      return [...values.keys()][index] ?? null;
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    console,
    Date: { now: () => now },
    Math,
    setTimeout(callback) {
      timers.push(callback);
      return timers.length;
    },
    clearTimeout(timer) {
      timers[timer - 1] = null;
    }
  });
  vm.runInContext(script, context);
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {}
  });

  const publication = window.spellbookAuthSession.publishSignOut();
  assert.ok(timers.length > 0);
  now += 2001;
  timers.at(-1)?.();
  await publication;
  assert.equal(
    values.has('spellbook.auth.session.presence.v1.terminated-tab'),
    false);
});

test('cross-tab sign-out acknowledgements reuse one bounded storage key', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'marker-a'],
    ['spellbook.auth.session.provider-logout-pending.v1', 'marker-a'],
    ['spellbook.auth.session.cleanup-ack.v1.legacy-one', 'old-one'],
    ['spellbook.auth.session.cleanup-ack.v1.legacy-two', 'old-two']
  ]);
  const acknowledgedKeys = () => [...values.keys()]
    .filter(key => key.startsWith(
      'spellbook.auth.session.cleanup-ack.v1.'));

  async function subscribeReturningTab() {
    const window = { addEventListener() {} };
    const localStorage = {
      get length() {
        return values.size;
      },
      getItem: key => values.get(key) ?? null,
      setItem: (key, value) => values.set(key, String(value)),
      removeItem: key => values.delete(key),
      key: index => [...values.keys()][index] ?? null
    };
    vm.runInContext(script, vm.createContext({
      window, localStorage, console, Date, Math
    }));
    window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    });
    await new Promise(resolve => setImmediate(resolve));
  }

  await subscribeReturningTab();
  values.set('spellbook.auth.session.sign-out-generation.v1', 'marker-b');
  values.set('spellbook.auth.session.provider-logout-pending.v1', 'marker-b');
  await subscribeReturningTab();

  assert.equal(acknowledgedKeys().length, 1);
  const acknowledgement = JSON.parse(
    values.get(acknowledgedKeys()[0]));
  assert.equal(acknowledgement.marker, 'marker-b');
  assert.equal(acknowledgement.succeeded, true);
});

test('cross-tab sign-out rejects overlapping publication', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  const first = window.spellbookAuthSession.publishSignOut();
  await assert.rejects(
    () => window.spellbookAuthSession.publishSignOut(),
    /already in progress/i);
  await first;
});

test('cross-tab subscription cleans a durable marker present at subscribe', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'existing-marker'],
    ['spellbook.auth.session.provider-logout-pending.v1', 'existing-marker']
  ]);
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);
  let cleanups = 0;

  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => {
      cleanups += 1;
    }
  });
  await new Promise(resolve => setTimeout(resolve, 0));

  assert.equal(cleanups, 1);
});

test('provider logout intent clear is generation-conditional', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  await window.spellbookAuthSession.publishSignOut();
  const oldMarker =
    window.spellbookAuthSession.getSignOutGeneration();
  const newerMarker =
    `${(Date.now() + 1000).toString(36)}-newer-marker`;
  values.set(
    'spellbook.auth.session.sign-out-generation.v1',
    newerMarker);
  values.set(
    'spellbook.auth.session.provider-logout-pending.v1',
    newerMarker);

  assert.equal(
    await window.spellbookAuthSession.clearPendingProviderLogout(oldMarker),
    false);
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), true);
});

test('provider logout intent clear rejects an undurable newer intent', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'old-marker'],
    ['spellbook.auth.session.provider-logout-pending.v1', 'old-marker']
  ]);
  const cookieJar = new Map([
    ['spellbook-auth-provider-logout-pending', 'newer-marker']
  ]);
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar].map(([name, value]) => `${name}=${value}`).join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);

  assert.equal(
    await window.spellbookAuthSession.clearPendingProviderLogout(
      'old-marker'),
    false);
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), true);
  assert.equal(
    values.has('spellbook.auth.session.provider-logout-pending.v1'),
    true);
  assert.equal(
    cookieJar.has('spellbook-auth-provider-logout-pending'),
    true);
});

test('provider logout takeover claim survives reload and is exclusive', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'old-marker'],
    ['spellbook.auth.session.provider-logout-pending.v1', 'old-marker']
  ]);
  const tabStorage = new Map();
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    },
    get length() {
      return values.size;
    },
    key(index) {
      return [...values.keys()][index] ?? null;
    }
  };
  const sessionStorage = {
    getItem(key) {
      return tabStorage.has(key) ? tabStorage.get(key) : null;
    },
    setItem(key, value) {
      tabStorage.set(key, String(value));
    },
    removeItem(key) {
      tabStorage.delete(key);
    }
  };
  const context = vm.createContext({
    window: { addEventListener() {} },
    document: { cookie: '' },
    localStorage,
    sessionStorage,
    navigator: { locks: { request: (_name, action) => action() } },
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);

  assert.equal(
    await context.window.spellbookAuthSession.claimPendingProviderLogout(
      'old-marker'),
    true);
  assert.equal(
    await context.window.spellbookAuthSession.claimPendingProviderLogout(
      'old-marker'),
    true);
  const claim = JSON.parse(values.get(
    'spellbook.auth.session.provider-logout-takeover-claim.v1'));
  values.set(
    `spellbook.auth.session.presence.v1.${claim.TabId}`,
    String(Date.now()));

  const secondTabStorage = new Map();
  const secondContext = vm.createContext({
    window: { addEventListener() {} },
    document: { cookie: '' },
    localStorage,
    sessionStorage: {
      getItem(key) {
        return secondTabStorage.has(key) ? secondTabStorage.get(key) : null;
      },
      setItem(key, value) {
        secondTabStorage.set(key, String(value));
      },
      removeItem(key) {
        secondTabStorage.delete(key);
      }
    },
    navigator: { locks: { request: (_name, action) => action() } },
    console,
    Date,
    Math
  });
  vm.runInContext(script, secondContext);
  assert.equal(
    await secondContext.window.spellbookAuthSession
      .claimPendingProviderLogout('old-marker'),
    false);

  const duplicatedTabStorage = new Map(tabStorage);
  const duplicatedContext = vm.createContext({
    window: { addEventListener() {} },
    document: { cookie: '' },
    localStorage,
    sessionStorage: {
      getItem(key) {
        return duplicatedTabStorage.has(key)
          ? duplicatedTabStorage.get(key)
          : null;
      },
      setItem(key, value) {
        duplicatedTabStorage.set(key, String(value));
      },
      removeItem(key) {
        duplicatedTabStorage.delete(key);
      }
    },
    navigator: { locks: { request: (_name, action) => action() } },
    console,
    Date,
    Math
  });
  vm.runInContext(script, duplicatedContext);
  assert.equal(
    await duplicatedContext.window.spellbookAuthSession
      .claimPendingProviderLogout('old-marker'),
    false,
    'an inherited session claim must not override a live owner document');

  values.delete(`spellbook.auth.session.presence.v1.${claim.TabId}`);
  values.set(
    `spellbook.auth.session.provider-logout-navigation.v1.${claim.TabId}`,
    String(Date.now()));
  assert.equal(
    await duplicatedContext.window.spellbookAuthSession
      .claimPendingProviderLogout('old-marker'),
    false,
    'an inherited session claim must not bypass publisher navigation');
});

test('provider logout accepts split durable intents and rejects unknown generations', async () => {
  const script = readFileSync(new URL(
    '../Spellbook/wwwroot/js/auth-session.js',
    import.meta.url), 'utf8');
  const timestamp = Date.now();
  const olderMarker = `${(timestamp - 1000).toString(36)}-older`;
  const canonicalMarker = `${timestamp.toString(36)}-canonical`;
  const values = new Map([
    [
      'spellbook.auth.session.sign-out-generation.v1',
      olderMarker
    ],
    [
      'spellbook.auth.session.provider-logout-pending.v1',
      olderMarker
    ]
  ]);
  const cookieJar = new Map([
    [
      'spellbook-auth-signout-generation',
      canonicalMarker
    ]
  ]);
  const sessionValues = new Map();
  const window = { addEventListener() {} };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar]
        .map(([name, value]) => `${name}=${value}`)
        .join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    get length() {
      return values.size;
    },
    key: index => [...values.keys()][index] ?? null,
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, String(value)),
    removeItem: key => values.delete(key)
  };
  const context = vm.createContext({
    window,
    document,
    localStorage,
    sessionStorage: {
      getItem: key => sessionValues.get(key) ?? null,
      setItem: (key, value) => sessionValues.set(key, String(value)),
      removeItem: key => sessionValues.delete(key)
    },
    navigator: { locks: { request: (_name, action) => action() } },
    console,
    Date,
    Math
  });
  vm.runInContext(script, context);

  assert.equal(
    await window.spellbookAuthSession.claimPendingProviderLogout(
      canonicalMarker),
    true);

  cookieJar.set(
    'spellbook-auth-provider-logout-pending',
    'unknown-marker');
  assert.equal(
    await window.spellbookAuthSession.claimPendingProviderLogout(
      canonicalMarker),
    false);
});

test('provider logout takeover preserves publisher navigation separately from suspension expiry', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  let now = Date.now();
  const marker = 'old-marker';
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', marker],
    ['spellbook.auth.session.provider-logout-pending.v1', marker]
  ]);
  const cookieJar = new Map();

  function createStorage() {
    return {
      get length() {
        return values.size;
      },
      key(index) {
        return [...values.keys()][index] ?? null;
      },
      getItem(key) {
        return values.get(key) ?? null;
      },
      setItem(key, value) {
        values.set(key, String(value));
      },
      removeItem(key) {
        values.delete(key);
      }
    };
  }

  function createTab() {
    const listeners = new Map();
    const documentListeners = new Map();
    const sessionValues = new Map();
    const document = {
      visibilityState: 'visible',
      addEventListener(type, listener) {
        documentListeners.set(type, listener);
      }
    };
    Object.defineProperty(document, 'cookie', {
      get() {
        return [...cookieJar]
          .map(([name, value]) => `${name}=${value}`)
          .join('; ');
      },
      set(value) {
        const [pair] = value.split(';', 1);
        const [name, next] = pair.split('=');
        if (value.toLowerCase().includes('max-age=0'))
          cookieJar.delete(name);
        else
          cookieJar.set(name, next);
      }
    });
    const window = {
      addEventListener(type, listener) {
        listeners.set(type, listener);
      }
    };
    const context = vm.createContext({
      window,
      document,
      localStorage: createStorage(),
      sessionStorage: {
        getItem(key) {
          return sessionValues.get(key) ?? null;
        },
        setItem(key, value) {
          sessionValues.set(key, String(value));
        },
        removeItem(key) {
          sessionValues.delete(key);
        }
      },
      navigator: { locks: { request: (_name, action) => action() } },
      console,
      Date: { now: () => now },
      Math,
      setTimeout(callback) {
        return callback;
      },
      clearTimeout() {
      }
    });
    vm.runInContext(script, context);
    context.window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    });
    return {
      api: context.window.spellbookAuthSession,
      document,
      documentListeners,
      listeners
    };
  }

  const owner = createTab();
  assert.equal(
    await owner.api.claimPendingProviderLogout(marker),
    true);
  owner.document.visibilityState = 'hidden';
  owner.documentListeners.get('visibilitychange')();

  const peer = createTab();
  assert.equal(
    await peer.api.claimPendingProviderLogout(marker),
    false);

  now += 2001;
  assert.equal(
    await peer.api.claimPendingProviderLogout(marker),
    true);
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith('spellbook.auth.session.suspended.v1.')),
    false);
  assert.equal(
    [...cookieJar.keys()].some(key =>
      key.startsWith('spellbook-auth-session-suspended-v1-')),
    false);

  peer.listeners.get('pagehide')({ persisted: false });
  now += 2001;
  const navigationCompetitor = createTab();
  assert.equal(
    await navigationCompetitor.api.claimPendingProviderLogout(marker),
    false);

  now += 5 * 60 * 1000;
  assert.equal(
    await navigationCompetitor.api.claimPendingProviderLogout(marker),
    true);
  assert.equal(
    [...values.keys()].some(key =>
      key.startsWith(
        'spellbook.auth.session.provider-logout-navigation.v1.')),
    false);
  assert.equal(
    [...cookieJar.keys()].some(key =>
      key.startsWith(
        'spellbook-auth-session-provider-logout-navigation-v1-')),
    false);
});

test('cross-tab sign-out uses one canonical marker across storage fallback', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'old-marker'],
    ['spellbook.auth.session.provider-logout-pending.v1', 'old-marker']
  ]);
  const cookieJar = new Map();
  const window = {
    addEventListener() {
    }
  };
  const document = {};
  Object.defineProperty(document, 'cookie', {
    get() {
      return [...cookieJar].map(([name, value]) => `${name}=${value}`).join('; ');
    },
    set(value) {
      const [pair] = value.split(';', 1);
      const [name, next] = pair.split('=');
      if (value.toLowerCase().includes('max-age=0'))
        cookieJar.delete(name);
      else
        cookieJar.set(name, next);
    }
  });
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem() {
      throw new Error('QuotaExceededError');
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  class FakeBroadcastChannel {
    postMessage() {
    }
    close() {
    }
  }
  const context = vm.createContext({
    window,
    document,
    localStorage,
    location: { protocol: 'https:' },
    BroadcastChannel: FakeBroadcastChannel,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  await window.spellbookAuthSession.publishSignOut();
  const generation =
    window.spellbookAuthSession.getSignOutGeneration();
  assert.notEqual(generation, 'old-marker');
  assert.equal(generation.includes('|'), false);
  assert.equal(
    await window.spellbookAuthSession.clearPendingProviderLogout(
      generation),
    true);
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), false);
});

test('browser sign-out fails closed when Web Locks are unavailable', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    navigator: {},
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  await assert.rejects(
    () => window.spellbookAuthSession.publishSignOut(),
    /requires Web Locks/i);
  assert.equal(window.spellbookAuthSession.hasPendingProviderLogout(), false);
});

test('browser auth subscription rejects before sign-in without Web Locks', () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    navigator: {},
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  assert.throws(
    () => window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => {}
    }),
    /requires Web Locks/i);
});

test('local provider logout publication state survives a retry reload', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map();
  const sessionValues = new Map();
  const window = {
    addEventListener() {
    }
  };
  const localStorage = {
    getItem(key) {
      return values.has(key) ? values.get(key) : null;
    },
    setItem(key, value) {
      values.set(key, String(value));
    },
    removeItem(key) {
      values.delete(key);
    }
  };
  const sessionStorage = {
    getItem(key) {
      return sessionValues.has(key) ? sessionValues.get(key) : null;
    },
    setItem(key, value) {
      sessionValues.set(key, String(value));
    },
    removeItem(key) {
      sessionValues.delete(key);
    }
  };
  const context = vm.createContext({
    window,
    document: { cookie: '' },
    localStorage,
    sessionStorage,
    console,
    Date,
    Math,
    setTimeout,
    clearTimeout
  });
  vm.runInContext(script, context);

  const publication =
    window.spellbookAuthSession.publishSignOut();
  const initial =
    window.spellbookAuthSession.getLocalProviderLogoutPublication();
  assert.equal(typeof initial.SignOutGeneration, 'string');
  assert.equal(initial.Completed, false);

  const generation = await publication;
  const completed =
    window.spellbookAuthSession.getLocalProviderLogoutPublication();
  assert.equal(completed.SignOutGeneration, generation);
  assert.equal(completed.Completed, true);
});

test('concurrent cross-tab publications reject without stranding the first caller', async () => {
    const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
    const values = new Map();
    const window = { addEventListener() {} };
    const localStorage = {
      getItem: key => values.get(key) ?? null,
      setItem: (key, value) => values.set(key, String(value)),
      removeItem: key => values.delete(key)
    };
    vm.runInContext(script, vm.createContext({
      window, localStorage, console, Date, Math, setTimeout, clearTimeout
    }));
    window.spellbookAuthSession.subscribe({ invokeMethodAsync: async () => {} });

    const first = window.spellbookAuthSession.publishSignOut();
    await assert.rejects(
      () => window.spellbookAuthSession.publishSignOut(),
      /already in progress/i);
    await first;
    await window.spellbookAuthSession.publishSignOut();
  });

test('a subscriber cleans up a replayed marker present at subscription', async () => {
    const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
    const values = new Map([
      ['spellbook.auth.session.sign-out-generation.v1', 'current-marker'],
      ['spellbook.auth.session.provider-logout-pending.v1', 'pending']
    ]);
    let channel;
    class FakeBroadcastChannel {
      constructor() { channel = this; }
      postMessage() {}
    }
    const window = { addEventListener() {} };
    const localStorage = {
      getItem: key => values.get(key) ?? null,
      setItem: (key, value) => values.set(key, String(value)),
      removeItem: key => values.delete(key)
    };
    vm.runInContext(script, vm.createContext({
      window, localStorage, BroadcastChannel: FakeBroadcastChannel, console, Date, Math
    }));
    let cleanups = 0;
    window.spellbookAuthSession.subscribe({
      invokeMethodAsync: async () => { cleanups += 1; }
    });
    channel.onmessage({ data: { type: 'sign-out', marker: 'current-marker' } });
    channel.onmessage({ data: { type: 'sign-out', marker: 'current-marker' } });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(cleanups, 1);
    assert.ok([...values.values()].some(value => value.includes('"succeeded":true')));
  });

test('a delayed completed logout replay does not clear a new subscriber', async () => {
  const script = readFileSync(new URL('../Spellbook/wwwroot/js/auth-session.js', import.meta.url), 'utf8');
  const values = new Map([
    ['spellbook.auth.session.sign-out-generation.v1', 'completed-marker']
  ]);
  let channel;
  class FakeBroadcastChannel {
    constructor() { channel = this; }
    postMessage() {}
  }
  const window = { addEventListener() {} };
  const localStorage = {
    getItem: key => values.get(key) ?? null,
    setItem: (key, value) => values.set(key, String(value)),
    removeItem: key => values.delete(key)
  };
  vm.runInContext(script, vm.createContext({
    window, localStorage, BroadcastChannel: FakeBroadcastChannel, console, Date, Math
  }));
  let cleanups = 0;
  window.spellbookAuthSession.subscribe({
    invokeMethodAsync: async () => { cleanups += 1; }
  });
  channel.onmessage({ data: { type: 'sign-out', marker: 'completed-marker' } });
  assert.equal(cleanups, 0);
});
