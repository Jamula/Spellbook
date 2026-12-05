import { test } from "node:test";
import assert from "node:assert/strict";
import {
  createDeckStorageHandler,
  createMemoryDeckStore,
  createD1DeckStore,
  formatRevisionEtag,
  parseIfMatchRevision
} from "../functions/_lib/deck-storage-boundary.js";

const ORIGIN = "https://spellbook-ag4.pages.dev";

function createTestAuthVerifier() {
  const tokenMap = new Map([
    ["token-alice", { ok: true, ownerId: "owner_alice_sha256" }],
    ["token-bob", { ok: true, ownerId: "owner_bob_sha256" }],
    ["token-outage", { ok: false, status: 503 }]
  ]);
  return async request => {
    const auth = request.headers.get("Authorization") || "";
    const token = auth.startsWith("Bearer ") ? auth.slice(7) : null;
    if (!token) return { ok: false, status: 401 };
    if (token === "token-throw") throw new Error("JWKS unreachable");
    return tokenMap.get(token) || { ok: false, status: 401 };
  };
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

const sampleDeck = (name = "Izzet Tempo") => ({
  id: "11111111-1111-1111-1111-111111111111", // untrusted client ID must be ignored on POST
  ownerId: "spoofed_owner",
  name,
  format: "Modern",
  cards: [
    {
      name: "Lightning Bolt",
      quantity: 4,
      section: "Main",
      details: {
        manaValue: 1,
        manaCost: "{R}",
        typeLine: "Instant",
        colors: "R",
        imageUrl: "https://cards.scryfall.io/small/front/1/2/bolt.jpg"
      }
    }
  ]
});

test("unauthenticated, expired, and verifier-outage requests fail closed with no-store", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(),
    store: createMemoryDeckStore(),
    allowedOrigin: ORIGIN
  });

  const anon = await handler(makeRequest("/api/decks"));
  assert.equal(anon.status, 401);
  assert.equal(anon.headers.get("cache-control"), "no-store");

  const invalidToken = await handler(makeRequest("/api/decks", { token: "expired-token" }));
  assert.equal(invalidToken.status, 401);

  const outage = await handler(makeRequest("/api/decks", { token: "token-outage" }));
  assert.equal(outage.status, 503);

  const thrown = await handler(makeRequest("/api/decks", { token: "token-throw" }));
  assert.equal(thrown.status, 503);

  const wrongOrigin = await handler(makeRequest("/api/decks", {
    method: "POST",
    token: "token-alice",
    origin: "https://evil.example",
    body: sampleDeck()
  }));
  assert.equal(wrongOrigin.status, 403);
});

test("server-enforced per-user isolation blocks enumeration, reads, updates, deletes, and export across users", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(),
    store: createMemoryDeckStore(),
    allowedOrigin: ORIGIN
  });

  const createRes = await handler(makeRequest("/api/decks", {
    method: "POST",
    token: "token-alice",
    body: sampleDeck("Alice Secret Deck")
  }));
  assert.equal(createRes.status, 201);
  assert.equal(createRes.headers.get("etag"), formatRevisionEtag(1));
  const created = await createRes.json();
  assert.equal(created.ownerId, "owner_alice_sha256");
  assert.notEqual(created.deckId, "11111111-1111-1111-1111-111111111111");
  assert.equal(created.deck.id, created.deckId);

  // Bob cannot list, read, update, delete, or export Alice's deck (404 = zero existence disclosure)
  const bobList = await (await handler(makeRequest("/api/decks", { token: "token-bob" }))).json();
  assert.equal(bobList.totalCount, 0);
  assert.deepEqual(bobList.items, []);

  const bobGet = await handler(makeRequest(`/api/decks/${created.deckId}`, { token: "token-bob" }));
  assert.equal(bobGet.status, 404);

  const bobPut = await handler(makeRequest(`/api/decks/${created.deckId}`, {
    method: "PUT",
    token: "token-bob",
    headers: { "If-Match": formatRevisionEtag(1) },
    body: sampleDeck("Tampered by Bob")
  }));
  assert.equal(bobPut.status, 404);

  const bobDelete = await handler(makeRequest(`/api/decks/${created.deckId}`, {
    method: "DELETE",
    token: "token-bob",
    headers: { "If-Match": formatRevisionEtag(1) }
  }));
  assert.equal(bobDelete.status, 404);

  // Alice's deck remains intact at revision 1
  const aliceGet = await handler(makeRequest(`/api/decks/${created.deckId}`, { token: "token-alice" }));
  assert.equal(aliceGet.status, 200);
  const aliceDeck = await aliceGet.json();
  assert.equal(aliceDeck.revision, 1);
  assert.equal(aliceDeck.deck.name, "Alice Secret Deck");
});

test("optimistic concurrency via If-Match prevents silent multi-device overwrites and supports idempotent retries", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(),
    store: createMemoryDeckStore(),
    allowedOrigin: ORIGIN
  });

  // Idempotent POST retry returns same deck without creating duplicates
  const create1 = await handler(makeRequest("/api/decks", {
    method: "POST",
    token: "token-alice",
    headers: { "Idempotency-Key": "req-create-1" },
    body: sampleDeck("Shared Deck")
  }));
  const create2 = await handler(makeRequest("/api/decks", {
    method: "POST",
    token: "token-alice",
    headers: { "Idempotency-Key": "req-create-1" },
    body: sampleDeck("Shared Deck")
  }));
  const deck1 = await create1.json();
  const deck2 = await create2.json();
  assert.equal(deck1.deckId, deck2.deckId);
  assert.equal(create2.headers.get("x-idempotent-replay"), "true");

  // Missing If-Match fails with 428
  const missingPrecondition = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "PUT",
    token: "token-alice",
    body: sampleDeck("No If-Match")
  }));
  assert.equal(missingPrecondition.status, 428);

  // Device 1 updates rev 1 -> rev 2
  const device1Update = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "PUT",
    token: "token-alice",
    headers: { "If-Match": formatRevisionEtag(1), "Idempotency-Key": "req-update-1" },
    body: sampleDeck("Device 1 Edit")
  }));
  assert.equal(device1Update.status, 200);
  assert.equal(device1Update.headers.get("etag"), formatRevisionEtag(2));

  // Retrying Device 1 update with same Idempotency-Key replays rev 2 instead of conflicting
  const device1Retry = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "PUT",
    token: "token-alice",
    headers: { "If-Match": formatRevisionEtag(1), "Idempotency-Key": "req-update-1" },
    body: sampleDeck("Device 1 Edit")
  }));
  assert.equal(device1Retry.status, 200);
  assert.equal(device1Retry.headers.get("x-idempotent-replay"), "true");

  // Device 2 tries to save stale rev 1 -> 409 Conflict with serverVersion, no overwrite
  const device2Conflict = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "PUT",
    token: "token-alice",
    headers: { "If-Match": formatRevisionEtag(1) },
    body: sampleDeck("Device 2 Stale Edit")
  }));
  assert.equal(device2Conflict.status, 409);
  const conflictBody = await device2Conflict.json();
  assert.equal(conflictBody.currentRevision, 2);
  assert.equal(conflictBody.serverVersion.deck.name, "Device 1 Edit");

  // Stale delete returns 409; current-revision delete succeeds
  const staleDelete = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "DELETE",
    token: "token-alice",
    headers: { "If-Match": formatRevisionEtag(1) }
  }));
  assert.equal(staleDelete.status, 409);

  const validDelete = await handler(makeRequest(`/api/decks/${deck1.deckId}`, {
    method: "DELETE",
    token: "token-alice",
    headers: { "If-Match": formatRevisionEtag(2) }
  }));
  assert.equal(validDelete.status, 200);
});

test("rejects invalid payloads, untrusted media URLs, oversized bodies, and unconfirmed account deletion", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(),
    store: createMemoryDeckStore(),
    allowedOrigin: ORIGIN
  });

  // Untrusted image URL (data: URI / non-Scryfall host) rejected
  const badImage = sampleDeck("Media Attempt");
  badImage.cards[0].details.imageUrl = "data:image/png;base64,AAAA";
  const badImageRes = await handler(makeRequest("/api/decks", { method: "POST", token: "token-alice", body: badImage }));
  assert.equal(badImageRes.status, 400);

  // Oversized payload rejected with 413
  const hugeBody = JSON.stringify({ name: "Huge", format: "Modern", cards: [], pad: "x".repeat(300 * 1024) });
  const hugeRes = await handler(makeRequest("/api/decks", { method: "POST", token: "token-alice", body: hugeBody }));
  assert.equal(hugeRes.status, 413);

  // Account export & confirmed deletion only affect the verified owner
  await handler(makeRequest("/api/decks", { method: "POST", token: "token-alice", body: sampleDeck("Alice Deck") }));
  await handler(makeRequest("/api/decks", { method: "POST", token: "token-bob", body: sampleDeck("Bob Deck") }));

  const exportRes = await handler(makeRequest("/api/account/export", { token: "token-alice" }));
  assert.equal(exportRes.status, 200);
  const exportBody = await exportRes.json();
  assert.equal(exportBody.ownerId, "owner_alice_sha256");
  assert.equal(exportBody.decks.length, 1);

  const unconfirmedDel = await handler(makeRequest("/api/account/data", {
    method: "DELETE",
    token: "token-alice",
    body: { confirm: false }
  }));
  assert.equal(unconfirmedDel.status, 400);

  const confirmedDel = await handler(makeRequest("/api/account/data", {
    method: "DELETE",
    token: "token-alice",
    body: { confirm: true }
  }));
  assert.equal(confirmedDel.status, 200);
  assert.equal((await confirmedDel.json()).deletedDeckCount, 1);

  // Bob's deck is still untouched
  const bobAfter = await (await handler(makeRequest("/api/decks", { token: "token-bob" }))).json();
  assert.equal(bobAfter.totalCount, 1);
  assert.equal(bobAfter.items[0].deck.name, "Bob Deck");
});

test("D1 SQL adapter executes parameterized owner-scoped queries and atomic revision CAS", async () => {
  const executedQueries = [];
  const rows = new Map();
  const idemRows = new Map();

  const fakeD1 = {
    prepare(sql) {
      return {
        sql,
        params: [],
        bind(...params) {
          this.params = params;
          return this;
        },
        async first() {
          executedQueries.push({ sql: this.sql, params: this.params });
          if (this.sql.startsWith("SELECT COUNT(*)")) {
            const ownerId = this.params[0];
            let total = 0;
            for (const row of rows.values()) if (row.owner_id === ownerId) total++;
            return { total };
          }
          if (this.sql.includes("FROM private_deck_idempotency")) {
            return idemRows.get(`${this.params[0]}\u001f${this.params[1]}`) ?? null;
          }
          if (this.sql.includes("WHERE owner_id = ? AND deck_id = ?")) {
            return rows.get(`${this.params[0]}\u001f${this.params[1]}`) ?? null;
          }
          return null;
        },
        async all() {
          executedQueries.push({ sql: this.sql, params: this.params });
          const [ownerId, limit, offset] = this.params;
          const owned = [...rows.values()]
            .filter(r => r.owner_id === ownerId)
            .sort((a, b) => b.updated_utc.localeCompare(a.updated_utc) || a.deck_id.localeCompare(b.deck_id));
          return { results: owned.slice(offset, offset + limit) };
        },
        async run() {
          executedQueries.push({ sql: this.sql, params: this.params });
          if (this.sql.startsWith("INSERT INTO private_decks")) {
            const [owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id] = this.params;
            rows.set(`${owner_id}\u001f${deck_id}`, { owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id });
            return { meta: { changes: 1 } };
          }
          if (this.sql.startsWith("INSERT INTO private_deck_idempotency") || this.sql.startsWith("INSERT OR REPLACE INTO private_deck_idempotency")) {
            const [owner_id, idempotency_key, operation, deck_id, revision, response_json, created_utc] = this.params;
            idemRows.set(`${owner_id}\u001f${idempotency_key}`, { owner_id, idempotency_key, operation, deck_id, revision, response_json, created_utc });
            return { meta: { changes: 1 } };
          }
          if (this.sql.startsWith("UPDATE private_decks")) {
            const [schema_version, nextRev, deck_json, updated_utc, last_request_id, owner_id, deck_id, expectedRev] = this.params;
            const key = `${owner_id}\u001f${deck_id}`;
            const existing = rows.get(key);
            if (!existing || existing.revision !== expectedRev) return { meta: { changes: 0 } };
            rows.set(key, { ...existing, schema_version, revision: nextRev, deck_json, updated_utc, last_request_id });
            return { meta: { changes: 1 } };
          }
          if (this.sql.startsWith("DELETE FROM private_decks WHERE owner_id = ? AND deck_id = ? AND revision = ?")) {
            const [owner_id, deck_id, expectedRev] = this.params;
            const key = `${owner_id}\u001f${deck_id}`;
            const existing = rows.get(key);
            if (!existing || existing.revision !== expectedRev) return { meta: { changes: 0 } };
            rows.delete(key);
            return { meta: { changes: 1 } };
          }
          if (this.sql.startsWith("DELETE FROM private_decks WHERE owner_id = ?")) {
            const owner_id = this.params[0];
            let changes = 0;
            for (const [key, row] of rows.entries()) {
              if (row.owner_id === owner_id) { rows.delete(key); changes++; }
            }
            return { meta: { changes } };
          }
          if (this.sql.startsWith("DELETE FROM private_deck_idempotency WHERE owner_id = ?")) {
            const owner_id = this.params[0];
            let changes = 0;
            for (const [key, row] of idemRows.entries()) {
              if (row.owner_id === owner_id) { idemRows.delete(key); changes++; }
            }
            return { meta: { changes } };
          }
          return { meta: { changes: 0 } };
        }
      };
    },
    async batch(statements) {
      const results = [];
      for (const stmt of statements) results.push(await stmt.run());
      return results;
    }
  };

  const d1Store = createD1DeckStore(fakeD1, { now: () => "2026-12-05T20:00:00.000Z" });
  const created = await d1Store.createForOwner("owner_alice", sampleDeck("D1 Deck"), "d1-key-1");
  assert.equal(created.status, "ok");
  assert.equal(created.envelope.revision, 1);

  // Stale CAS update does not mutate row
  const stale = await d1Store.updateForOwner("owner_alice", created.envelope.deckId, 99, sampleDeck("Stale"), null);
  assert.equal(stale.status, "conflict");
  assert.equal(stale.currentRevision, 1);

  // Valid CAS update increments revision
  const updated = await d1Store.updateForOwner("owner_alice", created.envelope.deckId, 1, sampleDeck("Updated"), "d1-upd-1");
  assert.equal(updated.status, "ok");
  assert.equal(updated.envelope.revision, 2);

  // Cross-owner query finds nothing
  assert.equal(await d1Store.getByOwnerAndId("owner_bob", created.envelope.deckId), null);

  // Verify every SQL query contains owner_id parameter binding
  assert.ok(executedQueries.length > 0);
  for (const q of executedQueries) {
    assert.match(q.sql, /owner_id/i, `Expected owner_id filter in SQL: ${q.sql}`);
  }
  assert.equal(parseIfMatchRevision('"rev-42"'), 42);
  assert.equal(parseIfMatchRevision("invalid"), null);
});
