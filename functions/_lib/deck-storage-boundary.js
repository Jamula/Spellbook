// Server-side per-user deck storage HTTP boundary and Cloudflare D1 SQL adapter.
// Groundwork for #30 (not mounted as a public route until owner approves #29 auth + storage provider).
// Zero external dependencies; composes with verified (issuer, subject) ownerId from #29.

const CURRENT_SCHEMA_VERSION = 1;
const MAX_DECKS_PER_OWNER = 500;
const MAX_CARDS_PER_DECK = 1000;
const MAX_PAYLOAD_BYTES = 256 * 1024;
const MAX_PAGE_LIMIT = 100;
const DEFAULT_PAGE_LIMIT = 50;
const UUID_RE = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const SAFE_ASCII_RE = /^[\x21-\x7E]{1,128}$/;

const jsonResponse = (data, status = 200, extraHeaders = {}) =>
  new Response(JSON.stringify(data), {
    status,
    headers: {
      "content-type": "application/json; charset=utf-8",
      "cache-control": "no-store",
      "x-content-type-options": "nosniff",
      ...extraHeaders
    }
  });

export function formatRevisionEtag(revision) {
  return `"rev-${revision}"`;
}

export function parseIfMatchRevision(headerValue) {
  if (typeof headerValue !== "string") return null;
  const trimmed = headerValue.trim();
  const match = /^(?:W\/)?"rev-([1-9]\d*)"$/.exec(trimmed);
  if (!match) return null;
  const revision = Number(match[1]);
  return Number.isSafeInteger(revision) && revision >= 1 ? revision : null;
}

function isScryfallImageUrl(value) {
  try {
    const parsed = new URL(value);
    return parsed.protocol === "https:" && parsed.hostname.toLowerCase() === "cards.scryfall.io";
  } catch {
    return false;
  }
}

export function validateDeckPayload(deck) {
  if (!deck || typeof deck !== "object" || Array.isArray(deck)) {
    return "Deck object is required.";
  }
  if (typeof deck.name !== "string" || !deck.name.trim() || deck.name.length > 160) {
    return "Each deck needs a name of at most 160 characters.";
  }
  if (typeof deck.format !== "string" || !deck.format.trim() || deck.format.length > 80) {
    return "Each deck needs a valid format.";
  }
  if (!Array.isArray(deck.cards) || deck.cards.length > MAX_CARDS_PER_DECK) {
    return "A deck cannot contain more than 1,000 distinct card entries.";
  }

  const seen = new Set();
  for (const card of deck.cards) {
    if (!card || typeof card !== "object" || Array.isArray(card)) {
      return "Every card entry must be an object.";
    }
    if (typeof card.name !== "string" || !card.name.trim() || card.name.length > 200) {
      return "Every card entry must have a valid name.";
    }
    if (!Number.isInteger(card.quantity) || card.quantity < 1 || card.quantity > 250) {
      return "Card quantity must be between 1 and 250.";
    }
    if (typeof card.section !== "string" || !card.section.trim() || card.section.length > 80) {
      return "Every card entry needs a valid section.";
    }
    if (card.details != null) {
      if (typeof card.details !== "object" || Array.isArray(card.details)) {
        return "Card details must be an object.";
      }
      const d = card.details;
      if (d.manaValue != null && (typeof d.manaValue !== "number" || !Number.isFinite(d.manaValue) || d.manaValue < 0 || d.manaValue > 1000)) {
        return "Card details contain an invalid mana value.";
      }
      if (d.typeLine != null && (typeof d.typeLine !== "string" || d.typeLine.length > 500)) {
        return "Card details contain an invalid type line.";
      }
      if (d.manaCost != null && (typeof d.manaCost !== "string" || d.manaCost.length > 100)) {
        return "Card details contain an invalid mana cost.";
      }
      if (d.imageUrl != null && (typeof d.imageUrl !== "string" || !isScryfallImageUrl(d.imageUrl))) {
        return "Card image URL must use https://cards.scryfall.io.";
      }
      if (d.colors != null) {
        if (typeof d.colors !== "string" || d.colors.length > 5) {
          return "Card colors are invalid.";
        }
        const normalized = d.colors.trim().toUpperCase();
        if (normalized.length > 0 && (!/^[WUBRGC]+$/.test(normalized) || (normalized.includes("C") && normalized.length !== 1))) {
          return "Card colors are invalid.";
        }
      }
    }

    const dedupeKey = `${card.section.trim().toLowerCase()}\u001f${card.name.trim().toLowerCase()}`;
    if (seen.has(dedupeKey)) {
      return "Duplicate card entries were found in a deck.";
    }
    seen.add(dedupeKey);
  }

  return null;
}

function sanitizeDeckForStorage(deck, deckId, updatedUtc) {
  return {
    id: deckId,
    name: deck.name,
    format: deck.format,
    updatedUtc,
    cards: deck.cards.map(card => ({
      name: card.name,
      quantity: card.quantity,
      section: card.section,
      details: card.details == null ? null : {
        manaValue: card.details.manaValue ?? null,
        typeLine: card.details.typeLine ?? null,
        manaCost: card.details.manaCost ?? null,
        imageUrl: card.details.imageUrl ?? null,
        colors: card.details.colors ?? null,
        rolesReviewed: Boolean(card.details.rolesReviewed),
        draw: Boolean(card.details.draw),
        ramp: Boolean(card.details.ramp),
        removal: Boolean(card.details.removal)
      }
    }))
  };
}

async function readBoundedJson(request, maxBytes = MAX_PAYLOAD_BYTES) {
  if (!String(request.headers.get("content-type") || "").toLowerCase().startsWith("application/json")) {
    return { error: jsonResponse({ error: "Content-Type application/json is required." }, 415) };
  }
  const declared = Number(request.headers.get("content-length") || "0");
  if (declared > maxBytes) {
    return { error: jsonResponse({ error: "Payload exceeds maximum allowed size." }, 413) };
  }

  const reader = request.body?.getReader();
  if (!reader) {
    return { error: jsonResponse({ error: "Request body is required." }, 400) };
  }

  const decoder = new TextDecoder("utf-8", { fatal: true });
  let bytes = 0;
  let raw = "";
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      bytes += value.byteLength;
      if (bytes > maxBytes) {
        void reader.cancel().catch(() => {});
        return { error: jsonResponse({ error: "Payload exceeds maximum allowed size." }, 413) };
      }
      raw += decoder.decode(value, { stream: true });
    }
    raw += decoder.decode();
    return { value: JSON.parse(raw) };
  } catch {
    return { error: jsonResponse({ error: "Invalid JSON payload." }, 400) };
  } finally {
    reader.releaseLock();
  }
}

export function createMemoryDeckStore({ now = () => new Date().toISOString() } = {}) {
  const decks = new Map();
  const idempotency = new Map();
  const composite = (ownerId, deckId) => `${ownerId}\u001f${deckId}`;
  const clone = value => structuredClone(value);

  return {
    async listByOwner(ownerId, offset, limit) {
      const owned = [];
      for (const envelope of decks.values()) {
        if (envelope.ownerId === ownerId) owned.push(clone(envelope));
      }
      owned.sort((a, b) => b.updatedUtc.localeCompare(a.updatedUtc) || a.deckId.localeCompare(b.deckId));
      const items = owned.slice(offset, offset + limit);
      return { items, totalCount: owned.length, offset, limit, hasMore: offset + items.length < owned.length };
    },

    async getByOwnerAndId(ownerId, deckId) {
      const found = decks.get(composite(ownerId, deckId));
      return found ? clone(found) : null;
    },

    async createForOwner(ownerId, deck, idempotencyKey) {
      if (idempotencyKey) {
        const prior = idempotency.get(composite(ownerId, idempotencyKey));
        if (prior) {
          if (prior.operation !== "create") return { status: "invalid", error: "Idempotency key already used for a different operation." };
          return { status: "ok", envelope: clone(prior.envelope), idempotentReplay: true };
        }
      }

      let count = 0;
      for (const envelope of decks.values()) {
        if (envelope.ownerId === ownerId) count++;
      }
      if (count >= MAX_DECKS_PER_OWNER) {
        return { status: "limit", error: `Account deck limit of ${MAX_DECKS_PER_OWNER} reached.` };
      }

      const deckId = crypto.randomUUID();
      const timestamp = now();
      const envelope = {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        deckId,
        ownerId,
        revision: 1,
        createdUtc: timestamp,
        updatedUtc: timestamp,
        deck: sanitizeDeckForStorage(deck, deckId, timestamp),
        clientRequestId: idempotencyKey ?? null
      };
      decks.set(composite(ownerId, deckId), envelope);
      if (idempotencyKey) {
        idempotency.set(composite(ownerId, idempotencyKey), { operation: "create", deckId, envelope: clone(envelope) });
      }
      return { status: "ok", envelope: clone(envelope), idempotentReplay: false };
    },

    async updateForOwner(ownerId, deckId, expectedRevision, deck, idempotencyKey) {
      if (idempotencyKey) {
        const prior = idempotency.get(composite(ownerId, idempotencyKey));
        if (prior) {
          if (prior.operation !== "update" || prior.deckId !== deckId) {
            return { status: "invalid", error: "Idempotency key already used for a different operation." };
          }
          return { status: "ok", envelope: clone(prior.envelope), idempotentReplay: true };
        }
      }

      const existing = decks.get(composite(ownerId, deckId));
      if (!existing) return { status: "not_found" };
      if (existing.revision !== expectedRevision) {
        return { status: "conflict", currentRevision: existing.revision, serverVersion: clone(existing) };
      }

      const timestamp = now();
      const updated = {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        deckId,
        ownerId,
        revision: existing.revision + 1,
        createdUtc: existing.createdUtc,
        updatedUtc: timestamp,
        deck: sanitizeDeckForStorage(deck, deckId, timestamp),
        clientRequestId: idempotencyKey ?? null
      };
      decks.set(composite(ownerId, deckId), updated);
      if (idempotencyKey) {
        idempotency.set(composite(ownerId, idempotencyKey), { operation: "update", deckId, envelope: clone(updated) });
      }
      return { status: "ok", envelope: clone(updated), idempotentReplay: false };
    },

    async deleteForOwner(ownerId, deckId, expectedRevision) {
      const existing = decks.get(composite(ownerId, deckId));
      if (!existing) return { status: "not_found" };
      if (existing.revision !== expectedRevision) {
        return { status: "conflict", currentRevision: existing.revision, serverVersion: clone(existing) };
      }
      decks.delete(composite(ownerId, deckId));
      return { status: "ok" };
    },

    async exportByOwner(ownerId) {
      const { items } = await this.listByOwner(ownerId, 0, MAX_DECKS_PER_OWNER);
      return {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        exportedUtc: now(),
        ownerId,
        decks: items
      };
    },

    async deleteAllByOwner(ownerId) {
      let deletedCount = 0;
      for (const [key, envelope] of decks.entries()) {
        if (envelope.ownerId === ownerId) {
          decks.delete(key);
          deletedCount++;
        }
      }
      for (const key of idempotency.keys()) {
        if (key.startsWith(`${ownerId}\u001f`)) idempotency.delete(key);
      }
      return { deletedCount };
    }
  };
}

/**
 * Cloudflare D1 SQL adapter using parameterized owner-scoped queries and atomic revision CAS.
 */
export function createD1DeckStore(db, { now = () => new Date().toISOString() } = {}) {
  const rowToEnvelope = row => ({
    schemaVersion: row.schema_version,
    deckId: row.deck_id,
    ownerId: row.owner_id,
    revision: row.revision,
    createdUtc: row.created_utc,
    updatedUtc: row.updated_utc,
    deck: JSON.parse(row.deck_json),
    clientRequestId: row.last_request_id ?? null
  });

  return {
    async listByOwner(ownerId, offset, limit) {
      const countRow = await db
        .prepare("SELECT COUNT(*) AS total FROM private_decks WHERE owner_id = ?")
        .bind(ownerId)
        .first();
      const totalCount = Number(countRow?.total ?? 0);
      const { results } = await db
        .prepare(
          "SELECT owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id " +
          "FROM private_decks WHERE owner_id = ? ORDER BY updated_utc DESC, deck_id ASC LIMIT ? OFFSET ?"
        )
        .bind(ownerId, limit, offset)
        .all();
      const items = (results || []).map(rowToEnvelope);
      return { items, totalCount, offset, limit, hasMore: offset + items.length < totalCount };
    },

    async getByOwnerAndId(ownerId, deckId) {
      const row = await db
        .prepare(
          "SELECT owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id " +
          "FROM private_decks WHERE owner_id = ? AND deck_id = ?"
        )
        .bind(ownerId, deckId)
        .first();
      return row ? rowToEnvelope(row) : null;
    },

    async createForOwner(ownerId, deck, idempotencyKey) {
      if (idempotencyKey) {
        const prior = await db
          .prepare("SELECT operation, deck_id, response_json FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?")
          .bind(ownerId, idempotencyKey)
          .first();
        if (prior) {
          if (prior.operation !== "create") return { status: "invalid", error: "Idempotency key already used for a different operation." };
          return { status: "ok", envelope: JSON.parse(prior.response_json), idempotentReplay: true };
        }
      }

      const countRow = await db
        .prepare("SELECT COUNT(*) AS total FROM private_decks WHERE owner_id = ?")
        .bind(ownerId)
        .first();
      if (Number(countRow?.total ?? 0) >= MAX_DECKS_PER_OWNER) {
        return { status: "limit", error: `Account deck limit of ${MAX_DECKS_PER_OWNER} reached.` };
      }

      const deckId = crypto.randomUUID();
      const timestamp = now();
      const sanitized = sanitizeDeckForStorage(deck, deckId, timestamp);
      const envelope = {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        deckId,
        ownerId,
        revision: 1,
        createdUtc: timestamp,
        updatedUtc: timestamp,
        deck: sanitized,
        clientRequestId: idempotencyKey ?? null
      };

      const statements = [
        db
          .prepare(
            "INSERT INTO private_decks (owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id) " +
            "VALUES (?, ?, ?, ?, ?, ?, ?, ?)"
          )
          .bind(ownerId, deckId, CURRENT_SCHEMA_VERSION, 1, JSON.stringify(sanitized), timestamp, timestamp, idempotencyKey ?? null)
      ];

      if (idempotencyKey) {
        statements.push(
          db
            .prepare(
              "INSERT INTO private_deck_idempotency (owner_id, idempotency_key, operation, deck_id, revision, response_json, created_utc) " +
              "VALUES (?, ?, ?, ?, ?, ?, ?)"
            )
            .bind(ownerId, idempotencyKey, "create", deckId, 1, JSON.stringify(envelope), timestamp)
        );
      }

      await db.batch(statements);
      return { status: "ok", envelope, idempotentReplay: false };
    },

    async updateForOwner(ownerId, deckId, expectedRevision, deck, idempotencyKey) {
      if (idempotencyKey) {
        const prior = await db
          .prepare("SELECT operation, deck_id, response_json FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?")
          .bind(ownerId, idempotencyKey)
          .first();
        if (prior) {
          if (prior.operation !== "update" || prior.deck_id !== deckId) {
            return { status: "invalid", error: "Idempotency key already used for a different operation." };
          }
          return { status: "ok", envelope: JSON.parse(prior.response_json), idempotentReplay: true };
        }
      }

      const timestamp = now();
      const sanitized = sanitizeDeckForStorage(deck, deckId, timestamp);
      const nextRevision = expectedRevision + 1;

      const updateResult = await db
        .prepare(
          "UPDATE private_decks SET schema_version = ?, revision = ?, deck_json = ?, updated_utc = ?, last_request_id = ? " +
          "WHERE owner_id = ? AND deck_id = ? AND revision = ?"
        )
        .bind(CURRENT_SCHEMA_VERSION, nextRevision, JSON.stringify(sanitized), timestamp, idempotencyKey ?? null, ownerId, deckId, expectedRevision)
        .run();

      if (!updateResult?.meta?.changes) {
        const existing = await this.getByOwnerAndId(ownerId, deckId);
        if (!existing) return { status: "not_found" };
        return { status: "conflict", currentRevision: existing.revision, serverVersion: existing };
      }

      const updated = await this.getByOwnerAndId(ownerId, deckId);
      if (idempotencyKey && updated) {
        await db
          .prepare(
            "INSERT OR REPLACE INTO private_deck_idempotency (owner_id, idempotency_key, operation, deck_id, revision, response_json, created_utc) " +
            "VALUES (?, ?, ?, ?, ?, ?, ?)"
          )
          .bind(ownerId, idempotencyKey, "update", deckId, updated.revision, JSON.stringify(updated), timestamp)
          .run();
      }
      return { status: "ok", envelope: updated, idempotentReplay: false };
    },

    async deleteForOwner(ownerId, deckId, expectedRevision) {
      const result = await db
        .prepare("DELETE FROM private_decks WHERE owner_id = ? AND deck_id = ? AND revision = ?")
        .bind(ownerId, deckId, expectedRevision)
        .run();

      if (!result?.meta?.changes) {
        const existing = await this.getByOwnerAndId(ownerId, deckId);
        if (!existing) return { status: "not_found" };
        return { status: "conflict", currentRevision: existing.revision, serverVersion: existing };
      }
      return { status: "ok" };
    },

    async exportByOwner(ownerId) {
      const { items } = await this.listByOwner(ownerId, 0, MAX_DECKS_PER_OWNER);
      return {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        exportedUtc: now(),
        ownerId,
        decks: items
      };
    },

    async deleteAllByOwner(ownerId) {
      const [decksResult] = await db.batch([
        db.prepare("DELETE FROM private_decks WHERE owner_id = ?").bind(ownerId),
        db.prepare("DELETE FROM private_deck_idempotency WHERE owner_id = ?").bind(ownerId)
      ]);
      return { deletedCount: Number(decksResult?.meta?.changes ?? 0) };
    }
  };
}

export function createDeckStorageHandler({ verifyRequest, store, allowedOrigin }) {
  if (typeof verifyRequest !== "function") throw new Error("verifyRequest callback is required.");
  if (!store) throw new Error("Storage adapter is required.");

  return async function handleRequest(request) {
    // Fail closed if auth verification fails or returns no canonical ownerId.
    let auth;
    try {
      auth = await verifyRequest(request);
    } catch {
      return jsonResponse({ error: "Authentication service unavailable." }, 503);
    }
    if (!auth?.ok || typeof auth.ownerId !== "string" || !SAFE_ASCII_RE.test(auth.ownerId)) {
      const status = auth?.status === 503 ? 503 : 401;
      return jsonResponse({ error: status === 503 ? "Authentication service unavailable." : "Authentication required." }, status);
    }
    const ownerId = auth.ownerId;

    const method = request.method.toUpperCase();
    const isMutating = method === "POST" || method === "PUT" || method === "DELETE";
    if (isMutating && allowedOrigin && request.headers.get("Origin") !== allowedOrigin) {
      return jsonResponse({ error: "Origin not allowed." }, 403);
    }

    const url = new URL(request.url);
    const path = url.pathname;

    if (path === "/api/account/export" && method === "GET") {
      return jsonResponse(await store.exportByOwner(ownerId), 200);
    }
    if (path === "/api/account/data" && method === "DELETE") {
      const body = await readBoundedJson(request, 1024);
      if (body.error) return body.error;
      if (body.value?.confirm !== true) {
        return jsonResponse({ error: "Explicit confirmation ({ confirm: true }) is required." }, 400);
      }
      const deleted = await store.deleteAllByOwner(ownerId);
      return jsonResponse({ deleted: true, deletedDeckCount: deleted.deletedCount }, 200);
    }

    if (path === "/api/decks") {
      if (method === "GET") {
        const offsetParam = url.searchParams.get("offset");
        const limitParam = url.searchParams.get("limit");
        const offset = offsetParam === null ? 0 : Number(offsetParam);
        const limit = limitParam === null ? DEFAULT_PAGE_LIMIT : Number(limitParam);
        if (!Number.isInteger(offset) || offset < 0 || !Number.isInteger(limit) || limit < 1 || limit > MAX_PAGE_LIMIT) {
          return jsonResponse({ error: `Invalid pagination parameters (offset >= 0, 1 <= limit <= ${MAX_PAGE_LIMIT}).` }, 400);
        }
        return jsonResponse(await store.listByOwner(ownerId, offset, limit), 200);
      }

      if (method === "POST") {
        const idempotencyKey = request.headers.get("Idempotency-Key");
        if (idempotencyKey !== null && !SAFE_ASCII_RE.test(idempotencyKey)) {
          return jsonResponse({ error: "Invalid Idempotency-Key header." }, 400);
        }
        const body = await readBoundedJson(request);
        if (body.error) return body.error;
        const validationError = validateDeckPayload(body.value);
        if (validationError) return jsonResponse({ error: validationError }, 400);

        const created = await store.createForOwner(ownerId, body.value, idempotencyKey);
        if (created.status === "invalid") return jsonResponse({ error: created.error }, 400);
        if (created.status === "limit") return jsonResponse({ error: created.error }, 409);

        return jsonResponse(created.envelope, 201, {
          etag: formatRevisionEtag(created.envelope.revision),
          ...(created.idempotentReplay ? { "x-idempotent-replay": "true" } : {})
        });
      }

      return jsonResponse({ error: "Method not allowed." }, 405);
    }

    const itemMatch = /^\/api\/decks\/([^/]+)$/.exec(path);
    if (!itemMatch) {
      return jsonResponse({ error: "Not found." }, 404);
    }
    const deckId = itemMatch[1];
    if (!UUID_RE.test(deckId)) {
      return jsonResponse({ error: "Not found." }, 404);
    }

    if (method === "GET") {
      const found = await store.getByOwnerAndId(ownerId, deckId);
      if (!found) return jsonResponse({ error: "Not found." }, 404);
      return jsonResponse(found, 200, { etag: formatRevisionEtag(found.revision) });
    }

    if (method === "PUT") {
      const ifMatch = request.headers.get("If-Match");
      if (!ifMatch) return jsonResponse({ error: "If-Match revision header is required." }, 428);
      const expectedRevision = parseIfMatchRevision(ifMatch);
      if (expectedRevision === null) return jsonResponse({ error: "Invalid If-Match revision header." }, 400);

      const idempotencyKey = request.headers.get("Idempotency-Key");
      if (idempotencyKey !== null && !SAFE_ASCII_RE.test(idempotencyKey)) {
        return jsonResponse({ error: "Invalid Idempotency-Key header." }, 400);
      }
      const body = await readBoundedJson(request);
      if (body.error) return body.error;
      const validationError = validateDeckPayload(body.value);
      if (validationError) return jsonResponse({ error: validationError }, 400);

      const updated = await store.updateForOwner(ownerId, deckId, expectedRevision, body.value, idempotencyKey);
      if (updated.status === "invalid") return jsonResponse({ error: updated.error }, 400);
      if (updated.status === "not_found") return jsonResponse({ error: "Not found." }, 404);
      if (updated.status === "conflict") {
        return jsonResponse(
          { error: "Deck revision conflict.", currentRevision: updated.currentRevision, serverVersion: updated.serverVersion },
          409,
          { etag: formatRevisionEtag(updated.currentRevision) }
        );
      }

      return jsonResponse(updated.envelope, 200, {
        etag: formatRevisionEtag(updated.envelope.revision),
        ...(updated.idempotentReplay ? { "x-idempotent-replay": "true" } : {})
      });
    }

    if (method === "DELETE") {
      const ifMatch = request.headers.get("If-Match");
      if (!ifMatch) return jsonResponse({ error: "If-Match revision header is required." }, 428);
      const expectedRevision = parseIfMatchRevision(ifMatch);
      if (expectedRevision === null) return jsonResponse({ error: "Invalid If-Match revision header." }, 400);

      const deleted = await store.deleteForOwner(ownerId, deckId, expectedRevision);
      if (deleted.status === "not_found") return jsonResponse({ error: "Not found." }, 404);
      if (deleted.status === "conflict") {
        return jsonResponse(
          { error: "Deck revision conflict.", currentRevision: deleted.currentRevision, serverVersion: deleted.serverVersion },
          409,
          { etag: formatRevisionEtag(deleted.currentRevision) }
        );
      }
      return jsonResponse({ deleted: true, deckId }, 200);
    }

    return jsonResponse({ error: "Method not allowed." }, 405);
  };
}
