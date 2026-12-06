import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { DatabaseSync } from "node:sqlite";

import * as authConfigRoute from "../functions/api/auth/config.js";
import * as decksIndexRoute from "../functions/api/decks/index.js";
import * as deckItemRoute from "../functions/api/decks/[id].js";
import * as accountExportRoute from "../functions/api/account/export.js";
import * as accountDataRoute from "../functions/api/account/data.js";
import {
  clearJwksCache,
  createAuth0JwksProvider,
  handleLivePrivateStorageRequest
} from "../functions/_lib/account-runtime.js";
import { deriveOwnerId } from "../functions/_lib/auth-boundary.js";
import { formatRevisionEtag } from "../functions/_lib/deck-storage-boundary.js";

const MIGRATION_SQL = readFileSync(new URL("../migrations/0001_private_decks.sql", import.meta.url), "utf8");
const ORIGIN = "https://spellbook-ag4.pages.dev";
const AUTH0_DOMAIN = "spellbook-test.us.auth0.com";
const ISSUER = `https://${AUTH0_DOMAIN}/`;
const JWKS_URI = `https://${AUTH0_DOMAIN}/.well-known/jwks.json`;
const CLIENT_ID = "spellbook_public_spa_client_id";
const AUDIENCE = "https://spellbook-ag4.pages.dev/api";

function toBase64Url(input) {
  const bytes = input instanceof Uint8Array ? input : new TextEncoder().encode(input);
  return Buffer.from(bytes).toString("base64url");
}

async function createRsaKeyPair(kid = "auth0-rsa-1") {
  const pair = await crypto.subtle.generateKey(
    {
      name: "RSASSA-PKCS1-v1_5",
      modulusLength: 2048,
      publicExponent: new Uint8Array([1, 0, 1]),
      hash: "SHA-256"
    },
    true,
    ["sign", "verify"]
  );
  const publicJwk = await crypto.subtle.exportKey("jwk", pair.publicKey);
  return { kid, privateKey: pair.privateKey, jwk: { ...publicJwk, kid, use: "sig", alg: "RS256" } };
}

async function createEcKeyPair(kid = "auth0-ec-1") {
  const pair = await crypto.subtle.generateKey(
    { name: "ECDSA", namedCurve: "P-256" },
    true,
    ["sign", "verify"]
  );
  const publicJwk = await crypto.subtle.exportKey("jwk", pair.publicKey);
  return { kid, privateKey: pair.privateKey, jwk: { ...publicJwk, kid, use: "sig", alg: "ES256" } };
}

async function signJwt(keyPair, payload, headerOverrides = {}) {
  const alg = keyPair.jwk.alg;
  const header = { alg, typ: "JWT", kid: keyPair.kid, ...headerOverrides };
  const encodedHeader = toBase64Url(JSON.stringify(header));
  const encodedPayload = toBase64Url(JSON.stringify(payload));
  const signingInput = new TextEncoder().encode(`${encodedHeader}.${encodedPayload}`);
  const algo = alg === "RS256"
    ? { name: "RSASSA-PKCS1-v1_5" }
    : { name: "ECDSA", hash: "SHA-256" };
  const sig = new Uint8Array(await crypto.subtle.sign(algo, keyPair.privateKey, signingInput));
  return `${encodedHeader}.${encodedPayload}.${toBase64Url(sig)}`;
}

function createMigratedD1() {
  const db = new DatabaseSync(":memory:");
  db.exec(MIGRATION_SQL);
  const adapter = {
    prepare(sql) {
      return {
        sql,
        params: [],
        bind(...params) { this.params = params; return this; },
        async first() { return db.prepare(sql).get(...this.params) ?? null; },
        async all() { return { results: db.prepare(sql).all(...this.params) }; },
        run() {
          const stmt = db.prepare(sql);
          if (/\bRETURNING\b/i.test(sql)) {
            const results = stmt.all(...this.params);
            return { results, meta: { changes: results.length } };
          }
          return { meta: { changes: Number(stmt.run(...this.params).changes) } };
        }
      };
    },
    async batch(statements) {
      db.exec("BEGIN");
      try {
        const results = [];
        for (const statement of statements) results.push(statement.run());
        db.exec("COMMIT");
        return results;
      } catch (error) {
        db.exec("ROLLBACK");
        throw error;
      }
    }
  };
  return { db, adapter };
}

function makeRequest(path, { method = "GET", token = null, origin = ORIGIN, body = undefined, headers = {} } = {}) {
  const reqHeaders = new Headers(headers);
  if (token) reqHeaders.set("Authorization", `Bearer ${token}`);
  if (origin !== null) reqHeaders.set("Origin", origin);
  let serialized;
  if (body !== undefined) {
    if (!reqHeaders.has("Content-Type")) reqHeaders.set("Content-Type", "application/json");
    serialized = typeof body === "string" ? body : JSON.stringify(body);
  }
  return new Request(`${ORIGIN}${path}`, { method, headers: reqHeaders, body: serialized });
}

const sampleDeck = (name = "Azorius Control") => ({
  id: "11111111-1111-4111-8111-111111111111",
  ownerId: "untrusted-client-owner",
  name,
  format: "Modern",
  cards: [
    {
      name: "Counterspell",
      quantity: 4,
      section: "Main",
      details: {
        manaValue: 2,
        manaCost: "{U}{U}",
        typeLine: "Instant",
        colors: "U",
        imageUrl: "https://cards.scryfall.io/small/front/a/b/counterspell.jpg",
        rolesReviewed: true,
        draw: false,
        ramp: false,
        removal: true
      }
    }
  ]
});

async function withMockedFetch(fetchImpl, fn) {
  const original = globalThis.fetch;
  clearJwksCache();
  globalThis.fetch = fetchImpl;
  try {
    return await fn();
  } finally {
    globalThis.fetch = original;
    clearJwksCache();
  }
}

const rsaKey = await createRsaKeyPair("auth0-rsa-1");
const rotatedRsaKey = await createRsaKeyPair("auth0-rsa-2");
const ecKey = await createEcKeyPair("auth0-ec-1");
const nowSec = () => Math.floor(Date.now() / 1000);

function createFullEnv(d1Adapter, overrides = {}) {
  return {
    AUTH0_DOMAIN,
    AUTH0_CLIENT_ID: CLIENT_ID,
    AUTH0_AUDIENCE: AUDIENCE,
    DECKS_DB: d1Adapter,
    ...overrides
  };
}

test("unconfigured and invalid env fail closed on /api/auth/config and all private routes without exposing secrets", async () => {
  const { adapter } = createMigratedD1();
  const token = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: nowSec() + 600 });

  let fetchCalls = 0;
  await withMockedFetch(async () => { fetchCalls++; throw new Error("Unexpected JWKS fetch"); }, async () => {
    const emptyConfig = await authConfigRoute.onRequestGet({ env: {} });
    assert.equal(emptyConfig.status, 200);
    assert.equal(emptyConfig.headers.get("cache-control"), "no-store");
    assert.equal(emptyConfig.headers.get("x-content-type-options"), "nosniff");
    assert.deepEqual(await emptyConfig.json(), {
      enabled: false,
      authority: null,
      clientId: null,
      audience: null,
      storageEnabled: false
    });

    // Incomplete / malformed Auth0 or origin settings fail closed even when DECKS_DB is present.
    const invalidEnvs = [
      { DECKS_DB: adapter },
      { AUTH0_DOMAIN, AUTH0_CLIENT_ID: CLIENT_ID, DECKS_DB: adapter },
      { AUTH0_DOMAIN: "http://insecure.auth0.com", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN: "https://spellbook.us.auth0.com/extra", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN: "localhost", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN: "127.0.0.1", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN: "spellbook.us.auth0.com:8443", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN: " spellbook.us.auth0.com ", AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, DECKS_DB: adapter },
      { AUTH0_DOMAIN, AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, APP_ORIGIN: "*", DECKS_DB: adapter },
      { AUTH0_DOMAIN, AUTH0_CLIENT_ID: CLIENT_ID, AUTH0_AUDIENCE: AUDIENCE, APP_ORIGIN: "https://spellbook-ag4.pages.dev/path", DECKS_DB: adapter }
    ];

    for (const badEnv of invalidEnvs) {
      const cfg = await (await authConfigRoute.onRequestGet({ env: badEnv })).json();
      assert.equal(cfg.enabled, false);
      assert.equal(cfg.storageEnabled, false);
      const decksRes = await decksIndexRoute.onRequestGet({
        request: makeRequest("/api/decks", { token }),
        env: badEnv
      });
      assert.equal(decksRes.status, 503);
      assert.equal(decksRes.headers.get("cache-control"), "no-store");
    }

    // Valid Auth0 config without DECKS_DB advertises auth enabled, storageEnabled: false, and fails storage routes closed with 503.
    const authOnlyEnv = {
      AUTH0_DOMAIN: `https://${AUTH0_DOMAIN}/`,
      AUTH0_CLIENT_ID: CLIENT_ID,
      AUTH0_AUDIENCE: AUDIENCE,
      GITHUB_FEEDBACK_TOKEN: "ghp_super_secret_should_never_leak",
      TURNSTILE_SECRET: "turnstile_secret_should_never_leak",
      AUTH0_CLIENT_SECRET: "should_not_exist_or_leak"
    };
    const cfgRes = await authConfigRoute.onRequestGet({ env: authOnlyEnv });
    const cfgText = await cfgRes.text();
    assert.equal(cfgRes.status, 200);
    assert.deepEqual(JSON.parse(cfgText), {
      enabled: true,
      authority: `https://${AUTH0_DOMAIN}`,
      clientId: CLIENT_ID,
      audience: AUDIENCE,
      storageEnabled: false
    });
    assert.ok(!cfgText.includes("ghp_super_secret"));
    assert.ok(!cfgText.includes("turnstile_secret"));
    assert.ok(!cfgText.includes("should_not_exist_or_leak"));

    for (const [fn, req] of [
      [decksIndexRoute.onRequestGet, makeRequest("/api/decks", { token })],
      [decksIndexRoute.onRequestPost, makeRequest("/api/decks", { method: "POST", token, body: sampleDeck() })],
      [deckItemRoute.onRequestGet, makeRequest("/api/decks/11111111-1111-4111-8111-111111111111", { token })],
      [deckItemRoute.onRequestPut, makeRequest("/api/decks/11111111-1111-4111-8111-111111111111", { method: "PUT", token, headers: { "If-Match": '"rev-1"' }, body: sampleDeck() })],
      [deckItemRoute.onRequestDelete, makeRequest("/api/decks/11111111-1111-4111-8111-111111111111", { method: "DELETE", token, headers: { "If-Match": '"rev-1"' } })],
      [accountExportRoute.onRequestGet, makeRequest("/api/account/export", { token })],
      [accountDataRoute.onRequestDelete, makeRequest("/api/account/data", { method: "DELETE", token, headers: { "X-Confirm-Delete": "true" } })]
    ]) {
      const res = await fn({ request: req, env: authOnlyEnv });
      assert.equal(res.status, 503);
      assert.equal(res.headers.get("cache-control"), "no-store");
    }

    // Disallowed HTTP methods return 405 with Allow and no-store.
    for (const [route, expectedAllow] of [
      [authConfigRoute, "GET"],
      [decksIndexRoute, "GET, POST"],
      [deckItemRoute, "GET, PUT, DELETE"],
      [accountExportRoute, "GET"],
      [accountDataRoute, "DELETE"]
    ]) {
      const res = await route.onRequest();
      assert.equal(res.status, 405);
      assert.equal(res.headers.get("allow"), expectedAllow);
      assert.equal(res.headers.get("cache-control"), "no-store");
    }
  });

  assert.equal(fetchCalls, 0);
});

test("live routes compose Auth0 RS256/ES256 JWKS verification + migrated D1 schema for full CRUD, CAS, isolation, export, and deletion", async () => {
  const { db, adapter } = createMigratedD1();
  const env = createFullEnv(adapter);
  const aliceToken = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: nowSec() + 600 });
  const bobToken = await signJwt(ecKey, { iss: ISSUER, aud: [AUDIENCE, "https://extra.example"], sub: "auth0|bob", exp: nowSec() + 600 });
  const expectedAliceOwner = await deriveOwnerId(ISSUER, "auth0|alice");
  const expectedBobOwner = await deriveOwnerId(ISSUER, "auth0|bob");

  let jwksFetches = 0;
  await withMockedFetch(async (url, init) => {
    assert.equal(String(url), JWKS_URI);
    assert.equal(init.redirect, "error");
    jwksFetches++;
    return Response.json({ keys: [rsaKey.jwk, ecKey.jwk] });
  }, async () => {
    // Public config reports both auth and storage enabled.
    const cfg = await (await authConfigRoute.onRequestGet({ env })).json();
    assert.deepEqual(cfg, {
      enabled: true,
      authority: `https://${AUTH0_DOMAIN}`,
      clientId: CLIENT_ID,
      audience: AUDIENCE,
      storageEnabled: true
    });

    // Unauthenticated request fails with 401 + WWW-Authenticate.
    const unauth = await decksIndexRoute.onRequestGet({ request: makeRequest("/api/decks"), env });
    assert.equal(unauth.status, 401);
    assert.equal(unauth.headers.get("www-authenticate"), "Bearer");
    assert.equal(unauth.headers.get("cache-control"), "no-store");

    // Alice creates a deck with Idempotency-Key; server assigns deckId and derives canonical ownerId.
    const create1 = await decksIndexRoute.onRequestPost({
      request: makeRequest("/api/decks", {
        method: "POST",
        token: aliceToken,
        headers: { "Idempotency-Key": "live-create-1" },
        body: sampleDeck("Alice Control")
      }),
      env
    });
    assert.equal(create1.status, 201);
    assert.equal(create1.headers.get("etag"), formatRevisionEtag(1));
    const aliceDeck = await create1.json();
    assert.equal(aliceDeck.ownerId, expectedAliceOwner);
    assert.notEqual(aliceDeck.deckId, "11111111-1111-4111-8111-111111111111");
    assert.equal(aliceDeck.revision, 1);

    // Idempotent POST replay returns identical deck without creating a second row.
    const createReplay = await decksIndexRoute.onRequestPost({
      request: makeRequest("/api/decks", {
        method: "POST",
        token: aliceToken,
        headers: { "Idempotency-Key": "live-create-1" },
        body: sampleDeck("Alice Control")
      }),
      env
    });
    assert.equal(createReplay.status, 201);
    assert.equal(createReplay.headers.get("x-idempotent-replay"), "true");
    assert.equal((await createReplay.json()).deckId, aliceDeck.deckId);

    // Bob (ES256 JWT) cannot list, read, update, delete, or export Alice's deck (404 = zero existence disclosure).
    const bobList = await (await decksIndexRoute.onRequestGet({
      request: makeRequest("/api/decks", { token: bobToken }),
      env
    })).json();
    assert.equal(bobList.totalCount, 0);
    assert.deepEqual(bobList.items, []);

    const bobGet = await deckItemRoute.onRequestGet({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, { token: bobToken }),
      env
    });
    assert.equal(bobGet.status, 404);
    const bobGetText = await bobGet.text();
    assert.ok(!bobGetText.includes(expectedAliceOwner));
    assert.ok(!bobGetText.includes("Alice Control"));

    const bobPut = await deckItemRoute.onRequestPut({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, {
        method: "PUT",
        token: bobToken,
        headers: { "If-Match": formatRevisionEtag(1) },
        body: sampleDeck("Bob Hijack")
      }),
      env
    });
    assert.equal(bobPut.status, 404);

    const bobDelete = await deckItemRoute.onRequestDelete({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, {
        method: "DELETE",
        token: bobToken,
        headers: { "If-Match": formatRevisionEtag(1) }
      }),
      env
    });
    assert.equal(bobDelete.status, 404);

    // Alice updates via PUT with If-Match CAS (missing -> 428, valid -> 200 rev-2, stale -> 409).
    const missingIfMatch = await deckItemRoute.onRequestPut({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, {
        method: "PUT",
        token: aliceToken,
        body: sampleDeck("No ETag")
      }),
      env
    });
    assert.equal(missingIfMatch.status, 428);

    const updatedRes = await deckItemRoute.onRequestPut({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, {
        method: "PUT",
        token: aliceToken,
        headers: { "If-Match": formatRevisionEtag(1), "Idempotency-Key": "live-upd-1" },
        body: sampleDeck("Alice Control v2")
      }),
      env
    });
    assert.equal(updatedRes.status, 200);
    assert.equal(updatedRes.headers.get("etag"), formatRevisionEtag(2));
    assert.equal((await updatedRes.json()).deck.name, "Alice Control v2");

    const stalePut = await deckItemRoute.onRequestPut({
      request: makeRequest(`/api/decks/${aliceDeck.deckId}`, {
        method: "PUT",
        token: aliceToken,
        headers: { "If-Match": formatRevisionEtag(1) },
        body: sampleDeck("Stale Device Edit")
      }),
      env
    });
    assert.equal(stalePut.status, 409);
    const conflict = await stalePut.json();
    assert.equal(conflict.currentRevision, 2);
    assert.equal(conflict.serverVersion.deck.name, "Alice Control v2");

    // Alice creates a second deck and Bob creates one deck.
    const aliceDeck2 = await (await decksIndexRoute.onRequestPost({
      request: makeRequest("/api/decks", {
        method: "POST",
        token: aliceToken,
        body: sampleDeck("Alice Burn")
      }),
      env
    })).json();
    const bobDeck = await (await decksIndexRoute.onRequestPost({
      request: makeRequest("/api/decks", {
        method: "POST",
        token: bobToken,
        body: sampleDeck("Bob Jund")
      }),
      env
    })).json();
    assert.equal(bobDeck.ownerId, expectedBobOwner);

    // Streaming export returns only Alice's decks.
    const exportRes = await accountExportRoute.onRequestGet({
      request: makeRequest("/api/account/export", { token: aliceToken }),
      env
    });
    assert.equal(exportRes.status, 200);
    assert.equal(exportRes.headers.get("cache-control"), "no-store");
    const exported = await exportRes.json();
    assert.equal(exported.schemaVersion, 1);
    assert.equal(exported.ownerId, expectedAliceOwner);
    assert.equal(exported.decks.length, 2);

    // Bounded cursor pagination works on GET /api/decks and rejects offset pagination; invalid UUID returns 404.
    const page1 = await (await decksIndexRoute.onRequestGet({
      request: makeRequest("/api/decks?limit=1", { token: aliceToken }),
      env
    })).json();
    assert.equal(page1.items.length, 1);
    assert.equal(page1.totalCount, 2);
    assert.equal(page1.hasMore, true);
    assert.ok(page1.nextCursor);
    const page2 = await (await decksIndexRoute.onRequestGet({
      request: makeRequest(`/api/decks?limit=1&after=${page1.nextCursor}`, { token: aliceToken }),
      env
    })).json();
    assert.equal(page2.items.length, 1);
    assert.equal(page2.hasMore, false);
    assert.notEqual(page2.items[0].deckId, page1.items[0].deckId);
    const badOffset = await decksIndexRoute.onRequestGet({
      request: makeRequest("/api/decks?offset=0", { token: aliceToken }),
      env
    });
    assert.equal(badOffset.status, 400);
    const badId = await deckItemRoute.onRequestGet({
      request: makeRequest("/api/decks/not-a-uuid", { token: aliceToken }),
      env
    });
    assert.equal(badId.status, 404);

    // Stale DELETE returns 409; valid If-Match DELETE removes Alice's second deck.
    const staleDel = await deckItemRoute.onRequestDelete({
      request: makeRequest(`/api/decks/${aliceDeck2.deckId}`, {
        method: "DELETE",
        token: aliceToken,
        headers: { "If-Match": formatRevisionEtag(99) }
      }),
      env
    });
    assert.equal(staleDel.status, 409);

    const validDel = await deckItemRoute.onRequestDelete({
      request: makeRequest(`/api/decks/${aliceDeck2.deckId}`, {
        method: "DELETE",
        token: aliceToken,
        headers: { "If-Match": formatRevisionEtag(1) }
      }),
      env
    });
    assert.equal(validDel.status, 200);

    // Account deletion rejects missing, invalid, or contradictory confirmation.
    const noConfirm = await accountDataRoute.onRequestDelete({
      request: makeRequest("/api/account/data", { method: "DELETE", token: aliceToken }),
      env
    });
    assert.equal(noConfirm.status, 400);

    const wrongHeader = await accountDataRoute.onRequestDelete({
      request: makeRequest("/api/account/data", {
        method: "DELETE",
        token: aliceToken,
        headers: { "X-Confirm-Delete": "false" },
        body: { confirm: true }
      }),
      env
    });
    assert.equal(wrongHeader.status, 400);

    const conflictingBody = await accountDataRoute.onRequestDelete({
      request: makeRequest("/api/account/data", {
        method: "DELETE",
        token: aliceToken,
        headers: { "X-Confirm-Delete": "true" },
        body: { confirm: false }
      }),
      env
    });
    assert.equal(conflictingBody.status, 400);

    // Account deletion succeeds with X-Confirm-Delete: true header (bodyless DELETE) and scrubs receipts to tombstones.
    const headerDeleted = await accountDataRoute.onRequestDelete({
      request: makeRequest("/api/account/data", {
        method: "DELETE",
        token: aliceToken,
        headers: { "X-Confirm-Delete": "true" }
      }),
      env
    });
    assert.equal(headerDeleted.status, 200);
    assert.deepEqual(await headerDeleted.json(), { deleted: true, deletedDeckCount: 1 });

    // Tombstone prevents delayed create retry from resurrecting Alice's deleted deck.
    const zombieReplay = await decksIndexRoute.onRequestPost({
      request: makeRequest("/api/decks", {
        method: "POST",
        token: aliceToken,
        headers: { "Idempotency-Key": "live-create-1" },
        body: sampleDeck("Alice Control")
      }),
      env
    });
    assert.equal(zombieReplay.status, 410);
    const receipts = db.prepare("SELECT response_json FROM private_deck_idempotency WHERE owner_id = ?").all(expectedAliceOwner);
    assert.ok(receipts.length >= 1);
    assert.ok(receipts.every(row => row.response_json === ""));

    // Bob's deck is completely untouched; Bob can also delete account via JSON { confirm: true }.
    const bobExport = await (await accountExportRoute.onRequestGet({
      request: makeRequest("/api/account/export", { token: bobToken }),
      env
    })).json();
    assert.equal(bobExport.decks.length, 1);
    assert.equal(bobExport.decks[0].deck.name, "Bob Jund");

    const bobDeleted = await accountDataRoute.onRequestDelete({
      request: makeRequest("/api/account/data", {
        method: "DELETE",
        token: bobToken,
        body: { confirm: true }
      }),
      env
    });
    assert.equal(bobDeleted.status, 200);
    assert.deepEqual(await bobDeleted.json(), { deleted: true, deletedDeckCount: 1 });
  });

  // All authenticated calls across Alice and Bob reused the cached JWKS document.
  assert.equal(jwksFetches, 1);
});

test("CSRF origin checks reject cross-origin and missing-origin mutations before touching JWKS or D1", async () => {
  const { adapter } = createMigratedD1();
  const env = createFullEnv(adapter);
  const token = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: nowSec() + 600 });

  let fetchCalls = 0;
  await withMockedFetch(async () => { fetchCalls++; return Response.json({ keys: [rsaKey.jwk] }); }, async () => {
    for (const badOrigin of ["https://evil.example", null]) {
      for (const [fn, req] of [
        [decksIndexRoute.onRequestPost, makeRequest("/api/decks", { method: "POST", token, origin: badOrigin, body: sampleDeck() })],
        [deckItemRoute.onRequestPut, makeRequest("/api/decks/11111111-1111-4111-8111-111111111111", { method: "PUT", token, origin: badOrigin, headers: { "If-Match": '"rev-1"' }, body: sampleDeck() })],
        [deckItemRoute.onRequestDelete, makeRequest("/api/decks/11111111-1111-4111-8111-111111111111", { method: "DELETE", token, origin: badOrigin, headers: { "If-Match": '"rev-1"' } })],
        [accountDataRoute.onRequestDelete, makeRequest("/api/account/data", { method: "DELETE", token, origin: badOrigin, headers: { "X-Confirm-Delete": "true" } })]
      ]) {
        const res = await fn({ request: req, env });
        assert.equal(res.status, 403);
        assert.equal(res.headers.get("cache-control"), "no-store");
      }
    }
  });

  assert.equal(fetchCalls, 0);
});

test("JWKS provider caches keys, deduplicates concurrent fetches, throttles unknown-kid refresh, supports key rotation, and fails closed on outages", async () => {
  const { adapter } = createMigratedD1();
  const env = createFullEnv(adapter);
  let clockMs = Date.parse("2026-12-05T12:00:00Z");
  const clockSec = () => Math.floor(clockMs / 1000);

  let activeKeys = [rsaKey.jwk];
  let fetchCount = 0;
  const cache = new Map();
  const inFlight = new Map();

  const jwksProvider = createAuth0JwksProvider({
    jwksUri: JWKS_URI,
    now: () => clockMs,
    cacheTtlMs: 300_000,
    minRefreshIntervalMs: 30_000,
    cache,
    inFlight,
    fetchImpl: async url => {
      assert.equal(String(url), JWKS_URI);
      fetchCount++;
      await new Promise(resolve => setTimeout(resolve, 10));
      return Response.json({ keys: activeKeys });
    }
  });

  const token1 = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: clockSec() + 600 });
  const rotatedToken = await signJwt(rotatedRsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: clockSec() + 600 });

  // Concurrent cold requests share a single JWKS fetch.
  const [r1, r2] = await Promise.all([
    handleLivePrivateStorageRequest({ request: makeRequest("/api/decks", { token: token1 }), env }, { getJwks: jwksProvider, nowMs: clockMs }),
    handleLivePrivateStorageRequest({ request: makeRequest("/api/decks", { token: token1 }), env }, { getJwks: jwksProvider, nowMs: clockMs })
  ]);
  assert.equal(r1.status, 200);
  assert.equal(r2.status, 200);
  assert.equal(fetchCount, 1);

  // Unknown kid inside the 30s cooldown does NOT trigger a refresh flood (returns 401).
  activeKeys = [rsaKey.jwk, rotatedRsaKey.jwk];
  clockMs += 5_000;
  const throttled = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: rotatedToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(throttled.status, 401);
  assert.equal(fetchCount, 1);

  // Once cooldown elapses, unknown kid refreshes JWKS and verifies rotated key cleanly.
  clockMs += 30_000;
  const rotatedOk = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: rotatedToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(rotatedOk.status, 200);
  assert.equal(fetchCount, 2);

  // Token without trailing slash on iss fails closed with 401 even with valid signature.
  const badIssToken = await signJwt(rsaKey, { iss: `https://${AUTH0_DOMAIN}`, aud: AUDIENCE, sub: "auth0|alice", exp: clockSec() + 600 });
  const badIssRes = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: badIssToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(badIssRes.status, 401);

  // Upstream JWKS outages (HTTP 500, invalid JSON, oversized payload) fail closed with 503.
  for (const failingFetch of [
    async () => new Response("server error", { status: 500 }),
    async () => Response.json({ keys: [] }),
    async () => new Response("x".repeat(70 * 1024), { status: 200 })
  ]) {
    const failingProvider = createAuth0JwksProvider({
      jwksUri: JWKS_URI,
      now: () => clockMs,
      cache: new Map(),
      inFlight: new Map(),
      failedRefreshes: new Map(),
      fetchImpl: failingFetch
    });
    const outageRes = await handleLivePrivateStorageRequest(
      { request: makeRequest("/api/decks", { token: token1 }), env },
      { getJwks: failingProvider, nowMs: clockMs }
    );
    assert.equal(outageRes.status, 503);
    assert.equal(outageRes.headers.get("cache-control"), "no-store");
  }
});

test("failed JWKS refresh enforces retry cooldown without blocking valid cached keys or extending cache expiry", async () => {
  const { adapter } = createMigratedD1();
  const env = createFullEnv(adapter);
  let clockMs = Date.parse("2026-12-05T12:00:00Z");
  const clockSec = () => Math.floor(clockMs / 1000);

  let upstreamMode = "initial";
  let fetchCount = 0;
  const cache = new Map();
  const inFlight = new Map();
  const failedRefreshes = new Map();

  const jwksProvider = createAuth0JwksProvider({
    jwksUri: JWKS_URI,
    now: () => clockMs,
    cacheTtlMs: 300_000,
    minRefreshIntervalMs: 30_000,
    cache,
    inFlight,
    failedRefreshes,
    fetchImpl: async () => {
      fetchCount++;
      if (upstreamMode === "initial") return Response.json({ keys: [rsaKey.jwk] });
      if (upstreamMode === "outage") return new Response("upstream down", { status: 503 });
      return Response.json({ keys: [rsaKey.jwk, rotatedRsaKey.jwk] });
    }
  });

  const validToken = await signJwt(rsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: clockSec() + 1800 });
  const unknownKidToken = await signJwt(rotatedRsaKey, { iss: ISSUER, aud: AUDIENCE, sub: "auth0|alice", exp: clockSec() + 1800 });

  // Initial fetch caches rsaKey at t=0 (expiresAt = t + 300s).
  const initialRes = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: validToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(initialRes.status, 200);
  assert.equal(fetchCount, 1);
  const originalExpiresAt = cache.get(JWKS_URI).expiresAt;

  // Advance past the 30s cooldown while upstream is down; 5 sequential unknown-kid requests
  // must issue only ONE upstream refresh and all 5 must fail closed with 503.
  upstreamMode = "outage";
  clockMs += 35_000;
  for (let i = 0; i < 5; i++) {
    const res = await handleLivePrivateStorageRequest(
      { request: makeRequest("/api/decks", { token: unknownKidToken }), env },
      { getJwks: jwksProvider, nowMs: clockMs }
    );
    assert.equal(res.status, 503);
    assert.equal(res.headers.get("cache-control"), "no-store");
  }
  assert.equal(fetchCount, 2);
  assert.equal(cache.get(JWKS_URI).expiresAt, originalExpiresAt);

  // Valid tokens signed by the already-cached key continue working during the failed-refresh cooldown.
  const cachedStillWorks = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: validToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(cachedStillWorks.status, 200);
  assert.equal(fetchCount, 2);

  // Once the 30s retry cooldown elapses and upstream recovers, the rotated key refreshes and succeeds.
  upstreamMode = "recovered";
  clockMs += 30_000;
  const recoveredRes = await handleLivePrivateStorageRequest(
    { request: makeRequest("/api/decks", { token: unknownKidToken }), env },
    { getJwks: jwksProvider, nowMs: clockMs }
  );
  assert.equal(recoveredRes.status, 200);
  assert.equal(fetchCount, 3);

  // Cold-start / expired-cache outage also enforces retry cooldown across sequential calls.
  const coldFailedRefreshes = new Map();
  let coldFetches = 0;
  const coldOutageProvider = createAuth0JwksProvider({
    jwksUri: JWKS_URI,
    now: () => clockMs,
    cacheTtlMs: 300_000,
    minRefreshIntervalMs: 30_000,
    cache: new Map(),
    inFlight: new Map(),
    failedRefreshes: coldFailedRefreshes,
    fetchImpl: async () => {
      coldFetches++;
      return new Response("upstream down", { status: 500 });
    }
  });
  for (let i = 0; i < 5; i++) {
    const res = await handleLivePrivateStorageRequest(
      { request: makeRequest("/api/decks", { token: validToken }), env },
      { getJwks: coldOutageProvider, nowMs: clockMs }
    );
    assert.equal(res.status, 503);
  }
  assert.equal(coldFetches, 1);
});
