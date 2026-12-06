import { test } from "node:test";
import assert from "node:assert/strict";
import { DatabaseSync } from "node:sqlite";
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

function createSqliteD1() {
  const db = new DatabaseSync(":memory:");
  db.exec(`CREATE TABLE private_decks (
    owner_id TEXT NOT NULL, deck_id TEXT NOT NULL, schema_version INTEGER NOT NULL,
    revision INTEGER NOT NULL, deck_json TEXT NOT NULL, created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL, last_request_id TEXT, PRIMARY KEY (owner_id, deck_id));
    CREATE TABLE private_deck_idempotency (
    owner_id TEXT NOT NULL, idempotency_key TEXT NOT NULL, operation TEXT NOT NULL,
    deck_id TEXT NOT NULL, revision INTEGER NOT NULL, request_hash TEXT NOT NULL,
    response_json TEXT NOT NULL, created_utc TEXT NOT NULL, PRIMARY KEY (owner_id, idempotency_key));
    CREATE INDEX idx_private_deck_idempotency_created ON private_deck_idempotency (created_utc);`);
  const queries = [];
  const adapter = {
    prepare(sql) {
      return {
        sql,
        params: [],
        bind(...params) { this.params = params; return this; },
        async first() { queries.push(sql); return db.prepare(sql).get(...this.params) ?? null; },
        async all() { queries.push(sql); return { results: db.prepare(sql).all(...this.params) }; },
        run() {
          queries.push(sql);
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
  return { db, adapter, queries };
}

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
  const deletedReplay = await handler(makeRequest("/api/decks", {
    method: "POST", token: "token-alice",
    headers: { "Idempotency-Key": "req-create-1" }, body: sampleDeck("Shared Deck")
  }));
  assert.equal(deletedReplay.status, 410);
  assert.doesNotMatch(await deletedReplay.text(), /Shared Deck/);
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
  const { adapter: fakeD1, queries: executedQueries } = createSqliteD1();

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

  // Only global expiry maintenance is intentionally not owner scoped.
  assert.ok(executedQueries.length > 0);
  for (const q of executedQueries) {
    if (q.startsWith("DELETE FROM private_deck_idempotency WHERE rowid IN")) continue;
    assert.match(q, /owner_id/i, `Expected owner_id filter in SQL: ${q}`);
  }
  assert.equal(parseIfMatchRevision('"rev-42"'), 42);
  assert.equal(parseIfMatchRevision("invalid"), null);
});

test("writes prune a bounded global expiry batch and always expire the requested key", async () => {
  const { db, adapter } = createSqliteD1();
  const old = "2026-12-01T00:00:00.000Z";
  const active = "2026-12-05T00:00:00.000Z";
  const plan = db.prepare("EXPLAIN QUERY PLAN SELECT rowid FROM private_deck_idempotency WHERE created_utc <= ? ORDER BY created_utc LIMIT ?")
    .all(active, 100);
  assert.ok(plan.some(row => row.detail.includes("idx_private_deck_idempotency_created")));
  const insert = db.prepare("INSERT INTO private_deck_idempotency VALUES (?, ?, 'create', ?, 1, 'hash', '{}', ?)");
  for (let i = 0; i < 150; i++) insert.run("inactive-owner", `expired-${i}`, "deleted", old);
  insert.run("current-owner", "old-key", "deleted", old);
  insert.run("inactive-owner", "still-active", "deck", active);
  const store = createD1DeckStore(adapter, { now: () => active });
  const created = await store.createForOwner("current-owner", sampleDeck(), "old-key");
  assert.equal(created.status, "ok");
  assert.equal(created.idempotentReplay, false);
  assert.equal(db.prepare("SELECT COUNT(*) AS n FROM private_deck_idempotency WHERE owner_id = ? AND created_utc = ?")
    .get("inactive-owner", old).n, 50);
  assert.equal(db.prepare("SELECT COUNT(*) AS n FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?")
    .get("inactive-owner", "still-active").n, 1);
  await store.deleteForOwner("current-owner", created.envelope.deckId, 1);
  assert.equal(db.prepare("SELECT COUNT(*) AS n FROM private_deck_idempotency WHERE owner_id = ? AND created_utc = ?")
    .get("inactive-owner", old).n, 0);
});

test("origin configuration fails closed and mutations require an exact origin", async () => {
  const options = { verifyRequest: createTestAuthVerifier(), store: createMemoryDeckStore() };
  for (const allowedOrigin of [undefined, "", "null", "*", "https://example.com/path"]) {
    assert.throws(() => createDeckStorageHandler({ ...options, allowedOrigin }), /allowedOrigin/);
  }
  const handler = createDeckStorageHandler({ ...options, allowedOrigin: ORIGIN });
  assert.equal((await handler(makeRequest("/api/decks", {
    method: "POST", token: "token-alice", origin: null, body: sampleDeck()
  }))).status, 403);
});

test("validates schema, role types and actual sanitized UTF-8 size", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(), store: createMemoryDeckStore(), allowedOrigin: ORIGIN
  });
  const post = deck => handler(makeRequest("/api/decks", { method: "POST", token: "token-alice", body: deck }));
  for (const schemaVersion of [0, 2, -1, 1.5, "1"]) {
    assert.equal((await post({ ...sampleDeck(), schemaVersion })).status, 400);
  }
  for (const role of ["rolesReviewed", "draw", "ramp", "removal"]) {
    const deck = sampleDeck();
    for (const invalid of ["false", 1, null]) {
      deck.cards[0].details[role] = invalid;
      assert.equal((await post(deck)).status, 400);
    }
  }
  const deck = {
    name: "large", format: "Modern",
    cards: Array.from({ length: 900 }, (_, i) => ({
      name: `${i}-${"a".repeat(115)}`, section: "Main", quantity: 1, details: { typeLine: "x".repeat(60) }
    }))
  };
  assert.ok(Buffer.byteLength(JSON.stringify(deck)) < 256 * 1024);
  assert.equal((await post(deck)).status, 400);
  for (const store of [createMemoryDeckStore(), createD1DeckStore(createSqliteD1().adapter)]) {
    assert.equal((await store.createForOwner("owner", deck, null)).status, "invalid");
    const saved = await store.createForOwner("owner", sampleDeck(), null);
    assert.equal((await store.updateForOwner("owner", saved.envelope.deckId, 1, deck, null)).status, "invalid");
  }
  const validDeck = { ...sampleDeck(), schemaVersion: 1 };
  validDeck.cards[0].details = { ...validDeck.cards[0].details, rolesReviewed: true, draw: true, ramp: false };
  const createdRes = await post(validDeck);
  assert.equal(createdRes.status, 201);
  const created = await createdRes.json();
  assert.equal(created.deck.cards[0].details.rolesReviewed, true);
  assert.equal(created.deck.cards[0].details.draw, true);
  assert.equal(created.deck.cards[0].details.ramp, false);
  assert.equal(created.deck.cards[0].details.removal, false);
  const putOversized = await handler(makeRequest(`/api/decks/${created.deckId}`, {
    method: "PUT", token: "token-alice", headers: { "If-Match": formatRevisionEtag(1) }, body: deck
  }));
  assert.equal(putOversized.status, 400);
});

for (const kind of ["memory", "D1"]) {
  test(`${kind}: stored size includes the assigned ID and actual timestamp`, async () => {
    const id = "00000000-0000-4000-8000-000000000001";
    const shortTime = "2026-12-05T00:00:00.000Z";
    const longTime = "2026-12-05T00:00:00.000000000Z";
    let time = shortTime;
    const options = { now: () => time, newId: () => id };
    const store = kind === "memory" ? createMemoryDeckStore(options) : createD1DeckStore(createSqliteD1().adapter, options);
    const deck = {
      name: "limit", format: "Modern",
      cards: Array.from({ length: 1000 }, (_, i) => ({
        name: `${i}-${"a".repeat(90)}`, section: "s".repeat(75), quantity: 1
      }))
    };
    const sanitized = () => ({
      id, name: deck.name, format: deck.format, updatedUtc: shortTime,
      cards: deck.cards.map(card => ({ ...card, details: null }))
    });
    let remaining = 256 * 1024 - Buffer.byteLength(JSON.stringify(sanitized()));
    assert.ok(remaining > 0);
    for (const card of deck.cards) {
      const add = Math.min(remaining, 200 - card.name.length);
      card.name += "x".repeat(add);
      remaining -= add;
    }
    assert.equal(remaining, 0);
    assert.equal(Buffer.byteLength(JSON.stringify(sanitized())), 256 * 1024);
    const created = await store.createForOwner("owner", deck, null);
    assert.equal(created.status, "ok");
    assert.equal(Buffer.byteLength(JSON.stringify(created.envelope.deck)), 256 * 1024);
    time = longTime;
    assert.equal((await store.updateForOwner("owner", id, 1, deck, null)).status, "invalid");
    assert.equal((await store.getByOwnerAndId("owner", id)).revision, 1);
    assert.equal((await store.createForOwner("other-owner", deck, null)).status, "invalid");
    assert.equal((await store.listByOwner("other-owner", null, 10)).totalCount, 0);
    time = shortTime;
    deck.cards[0].name = deck.cards[0].name.slice(0, -2) + "💡";
    assert.equal((await store.updateForOwner("owner", id, 1, deck, null)).status, "invalid");
  });
}

for (const kind of ["memory", "D1"]) {
  test(`${kind}: concurrent replays, tombstones, retention and immutable ordering`, async () => {
    let time = "2026-12-05T00:00:00.000Z";
    const now = () => time;
    const fixture = kind === "D1" ? createSqliteD1() : null;
    const store = fixture ? createD1DeckStore(fixture.adapter, { now }) : createMemoryDeckStore({ now });
    const owner = "owner";
    const [a, b] = await Promise.all([
      store.createForOwner(owner, sampleDeck("first"), "create-key"),
      store.createForOwner(owner, sampleDeck("first"), "create-key")
    ]);
    assert.equal(a.envelope.deckId, b.envelope.deckId);
    assert.equal([a, b].filter(x => x.idempotentReplay).length, 1);
    const id = a.envelope.deckId;
    time = "2026-12-05T00:00:01.000Z";
    const other = await store.createForOwner(owner, sampleDeck("second"), null);
    const [one, two] = await Promise.all([
      store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key"),
      store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key")
    ]);
    assert.equal(one.envelope.revision, 2);
    assert.deepEqual(one.envelope, two.envelope);
    assert.equal([one, two].filter(x => x.idempotentReplay).length, 1);
    time = "2026-12-05T00:00:02.000Z";
    assert.equal((await store.updateForOwner(owner, id, 2, sampleDeck("later"), null)).status, "ok");
    const replay = await store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key");
    assert.equal(replay.envelope.deck.name, "update");
    assert.equal(replay.envelope.revision, 2);
    const ordered = [id, other.envelope.deckId].sort();
    const first = await store.listByOwner(owner, null, 1);
    assert.deepEqual(first.items.map(x => x.deckId), [ordered[0]]);
    assert.equal(first.nextCursor, ordered[0]);
    assert.deepEqual((await store.listByOwner(owner, first.nextCursor, 1)).items.map(x => x.deckId), [ordered[1]]);
    assert.equal((await store.createForOwner(owner, sampleDeck(), "update-key")).status, "invalid");
    assert.equal((await store.deleteForOwner(owner, id, 3)).status, "ok");
    assert.equal((await store.createForOwner(owner, sampleDeck("first"), "create-key")).status, "gone");
    assert.equal((await store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key")).status, "gone");
    assert.equal((await store.createForOwner(owner, sampleDeck("different"), "create-key")).status, "invalid");
    assert.equal((await store.updateForOwner(owner, id, 1, sampleDeck("different"), "update-key")).status, "invalid");
    assert.equal((await store.updateForOwner(owner, id, 2, sampleDeck("update"), "update-key")).status, "invalid");
    time = "2026-12-06T00:00:00.000Z";
    assert.equal((await store.createForOwner(owner, sampleDeck("new"), "create-key")).status, "ok");
    assert.equal((await store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key")).status, "gone");
    time = "2026-12-06T00:00:01.000Z";
    assert.equal((await store.updateForOwner(owner, id, 1, sampleDeck("update"), "update-key")).status, "not_found");
    if (fixture) {
      assert.equal(fixture.db.prepare("SELECT COUNT(*) AS n FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?")
        .get(owner, "update-key").n, 0);
    }
  });
}

test("competing D1 updates cannot both succeed or record a stale receipt", async () => {
  const { db, adapter } = createSqliteD1();
  const store = createD1DeckStore(adapter);
  const created = await store.createForOwner("owner", sampleDeck(), null);
  const id = created.envelope.deckId;
  const results = await Promise.all([
    store.updateForOwner("owner", id, 1, sampleDeck("first"), "first"),
    store.updateForOwner("owner", id, 1, sampleDeck("second"), "second")
  ]);
  assert.deepEqual(results.map(x => x.status).sort(), ["conflict", "ok"]);
  const conflict = results.find(x => x.status === "conflict");
  assert.equal(conflict.currentRevision, 2);
  assert.equal(db.prepare("SELECT COUNT(*) AS n FROM private_deck_idempotency WHERE owner_id = ?").get("owner").n, 1);
});

for (const kind of ["memory", "D1"]) {
  test(`${kind}: cursor pagination survives deletion and insertion before the cursor`, async () => {
    const uuid = n => `00000000-0000-4000-8000-${String(n).padStart(12, "0")}`;
    const ids = [2, 4, 6, 1, 5].map(uuid);
    const options = { newId: () => ids.shift() };
    const store = kind === "memory" ? createMemoryDeckStore(options) : createD1DeckStore(createSqliteD1().adapter, options);
    for (let i = 0; i < 3; i++) await store.createForOwner("owner", sampleDeck(), null);
    const first = await store.listByOwner("owner", null, 2);
    assert.deepEqual(first.items.map(item => item.deckId), [uuid(2), uuid(4)]);
    assert.equal(first.hasMore, true);
    assert.equal(first.nextCursor, uuid(4));
    await store.deleteForOwner("owner", uuid(2), 1);
    await store.createForOwner("owner", sampleDeck(), null);
    await store.createForOwner("owner", sampleDeck(), null);
    const second = await store.listByOwner("owner", first.nextCursor, 2);
    assert.deepEqual(second.items.map(item => item.deckId), [uuid(5), uuid(6)]);
    assert.equal(second.hasMore, false);
    assert.equal(second.nextCursor, null);
    assert.equal(second.totalCount, 4);
  });
}

test("HTTP pagination validates exclusive deck-ID cursors and rejects offsets", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(), store: createMemoryDeckStore(), allowedOrigin: ORIGIN
  });
  for (const query of ["offset=0", "after=", "after=bad", "after=a&after=b", "limit=1&limit=2", "limit=0"]) {
    assert.equal((await handler(makeRequest(`/api/decks?${query}`, { token: "token-alice" }))).status, 400);
  }
  for (let i = 0; i < 2; i++) {
    assert.equal((await handler(makeRequest("/api/decks", {
      method: "POST", token: "token-alice", body: sampleDeck()
    }))).status, 201);
  }
  const first = await (await handler(makeRequest("/api/decks?limit=1", { token: "token-alice" }))).json();
  assert.equal(first.hasMore, true);
  assert.equal(first.nextCursor, first.items[0].deckId);
  const second = await (await handler(makeRequest(`/api/decks?limit=1&after=${first.nextCursor.toUpperCase()}`, { token: "token-alice" }))).json();
  assert.equal(second.hasMore, false);
  assert.equal(second.after, first.nextCursor);
  assert.notEqual(second.items[0].deckId, first.items[0].deckId);
});

test("D1 enforces quota atomically and rolls back a failed receipt", async () => {
  const { db, adapter } = createSqliteD1();
  const store = createD1DeckStore(adapter, { now: () => "2026-12-05T00:00:00.000Z" });
  const insert = db.prepare("INSERT INTO private_decks VALUES (?, ?, 1, 1, ?, ?, ?, NULL)");
  for (let i = 0; i < 499; i++) insert.run("owner", `existing-${i}`, "{}", "2026", "2026");
  const results = await Promise.all([
    store.createForOwner("owner", sampleDeck(), "key-a"),
    store.createForOwner("owner", sampleDeck(), "key-b")
  ]);
  assert.deepEqual(results.map(x => x.status).sort(), ["limit", "ok"]);
  assert.equal(db.prepare("SELECT COUNT(*) AS n FROM private_decks WHERE owner_id = ?").get("owner").n, 500);
  const deck = results.find(x => x.status === "ok").envelope;
  db.exec("CREATE TRIGGER reject_receipt BEFORE INSERT ON private_deck_idempotency BEGIN SELECT RAISE(ABORT, 'receipt failed'); END");
  await assert.rejects(store.createForOwner("other-owner", sampleDeck(), "failure-key"), /receipt failed/);
  assert.equal((await store.listByOwner("other-owner", null, 10)).totalCount, 0);
  await assert.rejects(store.updateForOwner("owner", deck.deckId, 1, sampleDeck("lost"), "failure-key"), /receipt failed/);
  assert.equal((await store.getByOwnerAndId("owner", deck.deckId)).revision, 1);
  db.exec("DROP TRIGGER reject_receipt");
  assert.equal((await store.updateForOwner("owner", deck.deckId, 1, sampleDeck("saved"), "failure-key")).status, "ok");
  db.exec("CREATE TRIGGER reject_scrub BEFORE UPDATE ON private_deck_idempotency BEGIN SELECT RAISE(ABORT, 'scrub failed'); END");
  await assert.rejects(store.deleteForOwner("owner", deck.deckId, 2), /scrub failed/);
  assert.equal((await store.getByOwnerAndId("owner", deck.deckId)).revision, 2);
  db.exec("DROP TRIGGER reject_scrub");
  assert.equal((await store.deleteForOwner("owner", deck.deckId, 2)).status, "ok");
  const receipts = db.prepare("SELECT response_json FROM private_deck_idempotency WHERE owner_id = ? AND deck_id = ?").all("owner", deck.deckId);
  assert.equal(receipts.length, 2);
  assert.ok(receipts.every(x => x.response_json === ""));
});

test("D1 refuses unsupported stored schema on reads and updates", async () => {
  const { db, adapter } = createSqliteD1();
  const store = createD1DeckStore(adapter);
  const created = await store.createForOwner("owner", sampleDeck(), null);
  for (const version of [0, 1.5, 2]) {
    db.prepare("UPDATE private_decks SET schema_version = ? WHERE owner_id = ? AND deck_id = ?")
      .run(version, "owner", created.envelope.deckId);
    await assert.rejects(store.getByOwnerAndId("owner", created.envelope.deckId), /schema version/);
    await assert.rejects(store.listByOwner("owner", null, 10), /schema version/);
    await assert.rejects(store.updateForOwner("owner", created.envelope.deckId, 1, sampleDeck(), "key"), /schema version/);
    assert.equal(db.prepare("SELECT revision FROM private_decks WHERE owner_id = ?").get("owner").revision, 1);
  }
});

test("storage failures return a generic no-store JSON response", async () => {
  const handler = createDeckStorageHandler({
    verifyRequest: createTestAuthVerifier(),
    store: { listByOwner() { throw new Error("sensitive provider details"); } },
    allowedOrigin: ORIGIN
  });
  const response = await handler(makeRequest("/api/decks", { token: "token-alice" }));
  assert.equal(response.status, 503);
  assert.equal(response.headers.get("cache-control"), "no-store");
  assert.deepEqual(await response.json(), { error: "Storage service unavailable." });
});

for (const kind of ["memory", "D1"]) {
  test(`${kind}: item routes normalize uppercase UUIDs, receipts verify payload/revision fingerprint, export pages boundedly, and account deletion retains tombstones`, async () => {
    const fixture = kind === "D1" ? createSqliteD1() : null;
    const store = fixture
      ? createD1DeckStore(fixture.adapter, { now: () => "2026-12-05T12:00:00.000Z" })
      : createMemoryDeckStore({ now: () => "2026-12-05T12:00:00.000Z" });
    const handler = createDeckStorageHandler({
      verifyRequest: createTestAuthVerifier(),
      store,
      allowedOrigin: ORIGIN
    });

    // Create with idempotency key; reusing key with different payload must return 400
    const createdRes = await handler(makeRequest("/api/decks", {
      method: "POST", token: "token-alice", headers: { "Idempotency-Key": "fp-create" }, body: sampleDeck("Original")
    }));
    assert.equal(createdRes.status, 201);
    const created = await createdRes.json();
    const mismatchCreate = await handler(makeRequest("/api/decks", {
      method: "POST", token: "token-alice", headers: { "Idempotency-Key": "fp-create" }, body: sampleDeck("Mutated")
    }));
    assert.equal(mismatchCreate.status, 400);

    // Uppercase UUID works identically on GET, PUT, and DELETE
    const upperId = created.deckId.toUpperCase();
    assert.equal((await handler(makeRequest(`/api/decks/${upperId}`, { token: "token-alice" }))).status, 200);
    const upperPut = await handler(makeRequest(`/api/decks/${upperId}`, {
      method: "PUT", token: "token-alice",
      headers: { "If-Match": formatRevisionEtag(1), "Idempotency-Key": "fp-update" },
      body: sampleDeck("Updated Upper")
    }));
    assert.equal(upperPut.status, 200);
    // Reusing update key with different payload or different If-Match revision fails with 400
    const mismatchPayloadPut = await handler(makeRequest(`/api/decks/${upperId}`, {
      method: "PUT", token: "token-alice",
      headers: { "If-Match": formatRevisionEtag(1), "Idempotency-Key": "fp-update" },
      body: sampleDeck("Different Payload")
    }));
    assert.equal(mismatchPayloadPut.status, 400);
    const mismatchRevPut = await handler(makeRequest(`/api/decks/${upperId}`, {
      method: "PUT", token: "token-alice",
      headers: { "If-Match": formatRevisionEtag(2), "Idempotency-Key": "fp-update" },
      body: sampleDeck("Updated Upper")
    }));
    assert.equal(mismatchRevPut.status, 400);

    // Seed 65 total decks and verify streamed /api/account/export pages in bounded chunks (<= 50/query)
    for (let i = 0; i < 64; i++) {
      assert.equal((await store.createForOwner("owner_alice_sha256", sampleDeck(`Deck ${i}`), null)).status, "ok");
    }
    const queryCountBeforeExport = fixture ? fixture.queries.length : 0;
    const exportRes = await handler(makeRequest("/api/account/export", { token: "token-alice" }));
    assert.equal(exportRes.status, 200);
    assert.equal(exportRes.headers.get("cache-control"), "no-store");
    const exported = await exportRes.json();
    assert.equal(exported.decks.length, 65);
    assert.equal(new Set(exported.decks.map(d => d.deckId)).size, 65);
    if (fixture) {
      const exportSelects = fixture.queries.slice(queryCountBeforeExport).filter(sql => sql.includes("LIMIT ?"));
      assert.equal(exportSelects.length, 2); // 50 + 15 in two bounded pages
    }

    // Account deletion retains non-payload tombstones so delayed create retry returns 410 instead of recreating
    const delAll = await handler(makeRequest("/api/account/data", {
      method: "DELETE", token: "token-alice", body: { confirm: true }
    }));
    assert.equal(delAll.status, 200);
    assert.equal((await delAll.json()).deletedDeckCount, 65);

    const delayedRetry = await handler(makeRequest("/api/decks", {
      method: "POST", token: "token-alice", headers: { "Idempotency-Key": "fp-create" }, body: sampleDeck("Original")
    }));
    assert.equal(delayedRetry.status, 410);
    assert.equal((await store.listByOwner("owner_alice_sha256", null, 10)).totalCount, 0);
    if (fixture) {
      const tombstones = fixture.db.prepare("SELECT response_json FROM private_deck_idempotency WHERE owner_id = ?").all("owner_alice_sha256");
      assert.ok(tombstones.length >= 2);
      assert.ok(tombstones.every(row => row.response_json === ""));
    }

    // Uppercase UUID DELETE on a fresh deck succeeds
    const fresh = await (await handler(makeRequest("/api/decks", {
      method: "POST", token: "token-alice", body: sampleDeck("To Delete")
    }))).json();
    assert.equal((await handler(makeRequest(`/api/decks/${fresh.deckId.toUpperCase()}`, {
      method: "DELETE", token: "token-alice", headers: { "If-Match": formatRevisionEtag(1) }
    }))).status, 200);
  });
}
