// Server-side per-user deck storage HTTP boundary and Cloudflare D1 SQL adapter.
// Groundwork for #30 (not mounted as a public route until owner approves #29 auth + storage provider).
// Zero external dependencies; composes with verified (issuer, subject) ownerId from #29.

const CURRENT_SCHEMA_VERSION = 1;
const MAX_DECKS_PER_OWNER = 500;
const MAX_CARDS_PER_DECK = 1000;
const MAX_PAYLOAD_BYTES = 256 * 1024;
const MAX_PAGE_LIMIT = 100;
const DEFAULT_PAGE_LIMIT = 50;
const EXPORT_PAGE_SIZE = 50;
// Each write prunes a bounded batch of expired receipts across owners.
const IDEMPOTENCY_RETENTION_MS = 24 * 60 * 60 * 1000;
const IDEMPOTENCY_PRUNE_BATCH = 100;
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
  if (deck.schemaVersion != null && (!Number.isInteger(deck.schemaVersion) || deck.schemaVersion < 1 || deck.schemaVersion > CURRENT_SCHEMA_VERSION)) {
    return "Unsupported deck schema version.";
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
      for (const role of ["rolesReviewed", "draw", "ramp", "removal"]) {
        if (d[role] !== undefined && typeof d[role] !== "boolean") return "Card roles must be booleans.";
      }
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

function storedDeckSizeError(deck) {
  return new TextEncoder().encode(JSON.stringify(deck)).length > MAX_PAYLOAD_BYTES
    ? "Stored deck exceeds maximum allowed size."
    : null;
}

async function computeRequestHash(operation, deckId, expectedRevision, sanitizedDeck) {
  const payload = JSON.stringify({
    operation,
    deckId: operation === "update" ? deckId : null,
    expectedRevision: operation === "update" ? expectedRevision : null,
    name: sanitizedDeck.name,
    format: sanitizedDeck.format,
    cards: sanitizedDeck.cards
  });
  const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(payload));
  return Array.from(new Uint8Array(digest), b => b.toString(16).padStart(2, "0")).join("");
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

export function createMemoryDeckStore({ now = () => new Date().toISOString(), newId = () => crypto.randomUUID() } = {}) {
  const decks = new Map();
  const idempotency = new Map();
  const composite = (ownerId, deckId) => `${ownerId}\u001f${deckId}`;
  const clone = value => structuredClone(value);
  const prune = (timestamp, ownerId, idempotencyKey) => {
    const cutoff = new Date(Date.parse(timestamp) - IDEMPOTENCY_RETENTION_MS).toISOString();
    const key = idempotencyKey && composite(ownerId, idempotencyKey);
    if (key && idempotency.get(key)?.createdUtc <= cutoff) idempotency.delete(key);
    let remaining = IDEMPOTENCY_PRUNE_BATCH;
    for (const [key, receipt] of idempotency) {
      if (receipt.createdUtc <= cutoff) {
        idempotency.delete(key);
        if (--remaining === 0) break;
      }
    }
  };

  return {
    async listByOwner(ownerId, after, limit) {
      const owned = [];
      for (const envelope of decks.values()) {
        if (envelope.ownerId === ownerId) owned.push(clone(envelope));
      }
      owned.sort((a, b) => a.deckId < b.deckId ? -1 : a.deckId > b.deckId ? 1 : 0);
      const candidates = owned.filter(envelope => !after || envelope.deckId > after);
      const items = candidates.slice(0, limit);
      const hasMore = candidates.length > items.length;
      return { items, totalCount: owned.length, after, limit, hasMore, nextCursor: hasMore ? items.at(-1).deckId : null };
    },

    async getByOwnerAndId(ownerId, deckId) {
      const found = decks.get(composite(ownerId, deckId.toLowerCase()));
      return found ? clone(found) : null;
    },

    async createForOwner(ownerId, deck, idempotencyKey) {
      const error = validateDeckPayload(deck);
      if (error) return { status: "invalid", error };
      const timestamp = now();
      const deckId = newId().toLowerCase();
      const sanitized = sanitizeDeckForStorage(deck, deckId, timestamp);
      const sizeError = storedDeckSizeError(sanitized);
      if (sizeError) return { status: "invalid", error: sizeError };
      const requestHash = idempotencyKey ? await computeRequestHash("create", null, null, sanitized) : null;
      prune(timestamp, ownerId, idempotencyKey);
      if (idempotencyKey) {
        const prior = idempotency.get(composite(ownerId, idempotencyKey));
        if (prior) {
          if (prior.operation !== "create" || prior.requestHash !== requestHash) {
            return { status: "invalid", error: "Idempotency key already used for a different request." };
          }
          if (!prior.envelope) return { status: "gone" };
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
      decks.set(composite(ownerId, deckId), envelope);
      if (idempotencyKey) {
        idempotency.set(composite(ownerId, idempotencyKey), {
          operation: "create", deckId, requestHash, envelope: clone(envelope), createdUtc: timestamp
        });
      }
      return { status: "ok", envelope: clone(envelope), idempotentReplay: false };
    },

    async updateForOwner(ownerId, deckId, expectedRevision, deck, idempotencyKey) {
      const error = validateDeckPayload(deck);
      if (error) return { status: "invalid", error };
      const normalizedId = deckId.toLowerCase();
      const timestamp = now();
      const sanitized = sanitizeDeckForStorage(deck, normalizedId, timestamp);
      const sizeError = storedDeckSizeError(sanitized);
      if (sizeError) return { status: "invalid", error: sizeError };
      const requestHash = idempotencyKey ? await computeRequestHash("update", normalizedId, expectedRevision, sanitized) : null;
      prune(timestamp, ownerId, idempotencyKey);
      if (idempotencyKey) {
        const prior = idempotency.get(composite(ownerId, idempotencyKey));
        if (prior) {
          if (prior.operation !== "update" || prior.deckId !== normalizedId || prior.requestHash !== requestHash) {
            return { status: "invalid", error: "Idempotency key already used for a different request." };
          }
          if (!prior.envelope) return { status: "gone" };
          return { status: "ok", envelope: clone(prior.envelope), idempotentReplay: true };
        }
      }

      const existing = decks.get(composite(ownerId, normalizedId));
      if (!existing) return { status: "not_found" };
      if (existing.revision !== expectedRevision) {
        return { status: "conflict", currentRevision: existing.revision, serverVersion: clone(existing) };
      }

      const updated = {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        deckId: normalizedId,
        ownerId,
        revision: existing.revision + 1,
        createdUtc: existing.createdUtc,
        updatedUtc: timestamp,
        deck: sanitized,
        clientRequestId: idempotencyKey ?? null
      };
      decks.set(composite(ownerId, normalizedId), updated);
      if (idempotencyKey) {
        idempotency.set(composite(ownerId, idempotencyKey), {
          operation: "update", deckId: normalizedId, requestHash, envelope: clone(updated), createdUtc: timestamp
        });
      }
      return { status: "ok", envelope: clone(updated), idempotentReplay: false };
    },

    async deleteForOwner(ownerId, deckId, expectedRevision) {
      prune(now());
      const normalizedId = deckId.toLowerCase();
      const existing = decks.get(composite(ownerId, normalizedId));
      if (!existing) return { status: "not_found" };
      if (existing.revision !== expectedRevision) {
        return { status: "conflict", currentRevision: existing.revision, serverVersion: clone(existing) };
      }
      decks.delete(composite(ownerId, normalizedId));
      for (const [key, receipt] of idempotency) {
        if (key.startsWith(`${ownerId}\u001f`) && receipt.deckId === normalizedId) receipt.envelope = null;
      }
      return { status: "ok" };
    },

    async exportByOwner(ownerId) {
      const decksOut = [];
      let cursor = null;
      while (true) {
        const page = await this.listByOwner(ownerId, cursor, EXPORT_PAGE_SIZE);
        decksOut.push(...page.items);
        if (!page.hasMore || !page.nextCursor) break;
        cursor = page.nextCursor;
      }
      return {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        exportedUtc: now(),
        ownerId,
        decks: decksOut
      };
    },

    async deleteAllByOwner(ownerId) {
      prune(now());
      let deletedCount = 0;
      for (const [key, envelope] of decks.entries()) {
        if (envelope.ownerId === ownerId) {
          decks.delete(key);
          deletedCount++;
        }
      }
      // Retain non-payload tombstones until 24h expiry so delayed create retries cannot recreate deleted data.
      for (const [key, receipt] of idempotency) {
        if (key.startsWith(`${ownerId}\u001f`)) receipt.envelope = null;
      }
      return { deletedCount };
    }
  };
}

/**
 * Cloudflare D1 SQL adapter using parameterized owner-scoped queries and atomic revision CAS.
 */
export function createD1DeckStore(db, { now = () => new Date().toISOString(), newId = () => crypto.randomUUID() } = {}) {
  const rowToEnvelope = row => {
    if (!Number.isInteger(row.schema_version) || row.schema_version < 1 || row.schema_version > CURRENT_SCHEMA_VERSION) {
      throw new Error("Unsupported stored deck schema version.");
    }
    return {
      schemaVersion: row.schema_version,
      deckId: row.deck_id,
      ownerId: row.owner_id,
      revision: row.revision,
      createdUtc: row.created_utc,
      updatedUtc: row.updated_utc,
      deck: JSON.parse(row.deck_json),
      clientRequestId: row.last_request_id ?? null
    };
  };
  const cutoff = timestamp => new Date(Date.parse(timestamp) - IDEMPOTENCY_RETENTION_MS).toISOString();
  const pruneStatement = timestamp => db.prepare(
    "DELETE FROM private_deck_idempotency WHERE rowid IN " +
    "(SELECT rowid FROM private_deck_idempotency WHERE created_utc <= ? ORDER BY created_utc LIMIT ?)"
  ).bind(cutoff(timestamp), IDEMPOTENCY_PRUNE_BATCH);
  const pruneKeyStatement = (ownerId, key, timestamp) => db.prepare(
    "DELETE FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ? AND created_utc <= ?"
  ).bind(ownerId, key, cutoff(timestamp));
  const receiptStatement = (ownerId, key, operation, deckId, requestHash, timestamp) => db.prepare(
    "INSERT INTO private_deck_idempotency (owner_id, idempotency_key, operation, deck_id, revision, request_hash, response_json, created_utc) " +
    "SELECT owner_id, ?, ?, deck_id, revision, ?, json_object('schemaVersion', schema_version, 'deckId', deck_id, " +
    "'ownerId', owner_id, 'revision', revision, 'createdUtc', created_utc, 'updatedUtc', updated_utc, " +
    "'deck', json(deck_json), 'clientRequestId', last_request_id), ? FROM private_decks " +
    "WHERE owner_id = ? AND deck_id = ? AND changes() = 1"
  ).bind(key, operation, requestHash, timestamp, ownerId, deckId);
  const replay = async (ownerId, key, operation, deckId, requestHash) => {
    if (!key) return null;
    const prior = await db.prepare(
      "SELECT operation, deck_id, request_hash, response_json FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?"
    ).bind(ownerId, key).first();
    if (!prior) return null;
    if (prior.operation !== operation || (operation === "update" && prior.deck_id !== deckId) || prior.request_hash !== requestHash) {
      return { status: "invalid", error: "Idempotency key already used for a different request." };
    }
    if (!prior.response_json) return { status: "gone" };
    const envelope = JSON.parse(prior.response_json);
    if (!Number.isInteger(envelope.schemaVersion) || envelope.schemaVersion < 1 || envelope.schemaVersion > CURRENT_SCHEMA_VERSION) {
      throw new Error("Unsupported stored deck schema version.");
    }
    return { status: "ok", envelope, idempotentReplay: true };
  };

  return {
    async listByOwner(ownerId, after, limit) {
      const countRow = await db
        .prepare("SELECT COUNT(*) AS total FROM private_decks WHERE owner_id = ?")
        .bind(ownerId)
        .first();
      const totalCount = Number(countRow?.total ?? 0);
      const { results } = await db
        .prepare(
          "SELECT owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id " +
          "FROM private_decks WHERE owner_id = ? AND (? IS NULL OR deck_id > ?) ORDER BY deck_id ASC LIMIT ?"
        )
        .bind(ownerId, after, after, limit + 1)
        .all();
      const rows = results || [];
      const hasMore = rows.length > limit;
      const items = rows.slice(0, limit).map(rowToEnvelope);
      return { items, totalCount, after, limit, hasMore, nextCursor: hasMore ? items.at(-1).deckId : null };
    },

    async getByOwnerAndId(ownerId, deckId) {
      const row = await db
        .prepare(
          "SELECT owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id " +
          "FROM private_decks WHERE owner_id = ? AND deck_id = ?"
        )
        .bind(ownerId, deckId.toLowerCase())
        .first();
      return row ? rowToEnvelope(row) : null;
    },

    async createForOwner(ownerId, deck, idempotencyKey) {
      const error = validateDeckPayload(deck);
      if (error) return { status: "invalid", error };
      const deckId = newId().toLowerCase();
      const timestamp = now();
      const sanitized = sanitizeDeckForStorage(deck, deckId, timestamp);
      const sizeError = storedDeckSizeError(sanitized);
      if (sizeError) return { status: "invalid", error: sizeError };
      const requestHash = idempotencyKey ? await computeRequestHash("create", null, null, sanitized) : null;
      const statements = [pruneStatement(timestamp)];
      if (idempotencyKey) statements.push(pruneKeyStatement(ownerId, idempotencyKey, timestamp));
      statements.push(db.prepare(
        "INSERT INTO private_decks (owner_id, deck_id, schema_version, revision, deck_json, created_utc, updated_utc, last_request_id) " +
        "SELECT ?, ?, ?, ?, ?, ?, ?, ? WHERE (SELECT COUNT(*) FROM private_decks WHERE owner_id = ?) < ? " +
        "AND (? IS NULL OR NOT EXISTS (SELECT 1 FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?)) RETURNING *"
      ).bind(ownerId, deckId, CURRENT_SCHEMA_VERSION, 1, JSON.stringify(sanitized), timestamp, timestamp, idempotencyKey ?? null,
        ownerId, MAX_DECKS_PER_OWNER, idempotencyKey ?? null, ownerId, idempotencyKey ?? null));
      if (idempotencyKey) statements.push(receiptStatement(ownerId, idempotencyKey, "create", deckId, requestHash, timestamp));
      const results = await db.batch(statements);
      const row = results[idempotencyKey ? 2 : 1]?.results?.[0];
      if (row) return { status: "ok", envelope: rowToEnvelope(row), idempotentReplay: false };
      return await replay(ownerId, idempotencyKey, "create", deckId, requestHash) ??
        { status: "limit", error: `Account deck limit of ${MAX_DECKS_PER_OWNER} reached.` };
    },

    async updateForOwner(ownerId, deckId, expectedRevision, deck, idempotencyKey) {
      const error = validateDeckPayload(deck);
      if (error) return { status: "invalid", error };
      const normalizedId = deckId.toLowerCase();
      const timestamp = now();
      const sanitized = sanitizeDeckForStorage(deck, normalizedId, timestamp);
      const sizeError = storedDeckSizeError(sanitized);
      if (sizeError) return { status: "invalid", error: sizeError };
      const requestHash = idempotencyKey ? await computeRequestHash("update", normalizedId, expectedRevision, sanitized) : null;
      const nextRevision = expectedRevision + 1;
      const statements = [pruneStatement(timestamp)];
      if (idempotencyKey) statements.push(pruneKeyStatement(ownerId, idempotencyKey, timestamp));
      statements.push(db.prepare(
        "UPDATE private_decks SET schema_version = ?, revision = ?, deck_json = ?, updated_utc = ?, last_request_id = ? " +
        "WHERE owner_id = ? AND deck_id = ? AND revision = ? AND typeof(schema_version) = 'integer' AND schema_version BETWEEN 1 AND ? " +
        "AND (? IS NULL OR NOT EXISTS (SELECT 1 FROM private_deck_idempotency WHERE owner_id = ? AND idempotency_key = ?)) RETURNING *"
      ).bind(CURRENT_SCHEMA_VERSION, nextRevision, JSON.stringify(sanitized), timestamp, idempotencyKey ?? null,
        ownerId, normalizedId, expectedRevision, CURRENT_SCHEMA_VERSION, idempotencyKey ?? null, ownerId, idempotencyKey ?? null));
      if (idempotencyKey) statements.push(receiptStatement(ownerId, idempotencyKey, "update", normalizedId, requestHash, timestamp));
      const results = await db.batch(statements);
      const row = results[idempotencyKey ? 2 : 1]?.results?.[0];
      if (row) return { status: "ok", envelope: rowToEnvelope(row), idempotentReplay: false };
      const prior = await replay(ownerId, idempotencyKey, "update", normalizedId, requestHash);
      if (prior) return prior;
      const existing = await this.getByOwnerAndId(ownerId, normalizedId);
      if (!existing) return { status: "not_found" };
      return { status: "conflict", currentRevision: existing.revision, serverVersion: existing };
    },

    async deleteForOwner(ownerId, deckId, expectedRevision) {
      const normalizedId = deckId.toLowerCase();
      const [result] = await db.batch([
        db.prepare("DELETE FROM private_decks WHERE owner_id = ? AND deck_id = ? AND revision = ?")
          .bind(ownerId, normalizedId, expectedRevision),
        db.prepare("UPDATE private_deck_idempotency SET response_json = '' WHERE owner_id = ? AND deck_id = ? AND changes() = 1")
          .bind(ownerId, normalizedId),
        pruneStatement(now())
      ]);

      if (!result?.meta?.changes) {
        const existing = await this.getByOwnerAndId(ownerId, normalizedId);
        if (!existing) return { status: "not_found" };
        return { status: "conflict", currentRevision: existing.revision, serverVersion: existing };
      }
      return { status: "ok" };
    },

    async exportByOwner(ownerId) {
      const decksOut = [];
      let cursor = null;
      while (true) {
        const page = await this.listByOwner(ownerId, cursor, EXPORT_PAGE_SIZE);
        decksOut.push(...page.items);
        if (!page.hasMore || !page.nextCursor) break;
        cursor = page.nextCursor;
      }
      return {
        schemaVersion: CURRENT_SCHEMA_VERSION,
        exportedUtc: now(),
        ownerId,
        decks: decksOut
      };
    },

    async deleteAllByOwner(ownerId) {
      // Retain non-payload tombstones until 24h expiry so delayed create retries cannot recreate deleted data.
      const [decksResult] = await db.batch([
        db.prepare("DELETE FROM private_decks WHERE owner_id = ?").bind(ownerId),
        db.prepare("UPDATE private_deck_idempotency SET response_json = '' WHERE owner_id = ?").bind(ownerId),
        pruneStatement(now())
      ]);
      return { deletedCount: Number(decksResult?.meta?.changes ?? 0) };
    }
  };
}

export function createDeckStorageHandler({ verifyRequest, store, allowedOrigin }) {
  if (typeof verifyRequest !== "function") throw new Error("verifyRequest callback is required.");
  if (!store) throw new Error("Storage adapter is required.");
  let origin;
  try {
    const parsed = new URL(allowedOrigin);
    if (!["http:", "https:"].includes(parsed.protocol) || parsed.origin !== allowedOrigin) throw new Error();
    origin = parsed.origin;
  } catch {
    throw new Error("A valid allowedOrigin is required.");
  }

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

    try {
      const method = request.method.toUpperCase();
      const isMutating = method === "POST" || method === "PUT" || method === "DELETE";
      if (isMutating && request.headers.get("Origin") !== origin) {
        return jsonResponse({ error: "Origin not allowed." }, 403);
      }

      const url = new URL(request.url);
      const path = url.pathname;

      if (path === "/api/account/export" && method === "GET") {
        if (typeof store.listByOwner !== "function") {
          return jsonResponse(await store.exportByOwner(ownerId), 200);
        }
        const firstPage = await store.listByOwner(ownerId, null, EXPORT_PAGE_SIZE);
        const exportedUtc = new Date().toISOString();
        const encoder = new TextEncoder();
        let nextPage = firstPage;
        let wroteHeader = false;
        let wroteItem = false;
        const stream = new ReadableStream({
          async pull(controller) {
            try {
              if (!wroteHeader) {
                wroteHeader = true;
                controller.enqueue(encoder.encode(
                  `{"schemaVersion":${CURRENT_SCHEMA_VERSION},"exportedUtc":${JSON.stringify(exportedUtc)},"ownerId":${JSON.stringify(ownerId)},"decks":[`
                ));
              }
              if (nextPage) {
                const page = nextPage;
                nextPage = null;
                let chunk = "";
                for (const item of page.items) {
                  chunk += (wroteItem ? "," : "") + JSON.stringify(item);
                  wroteItem = true;
                }
                if (chunk) controller.enqueue(encoder.encode(chunk));
                if (page.hasMore && page.nextCursor) {
                  nextPage = await store.listByOwner(ownerId, page.nextCursor, EXPORT_PAGE_SIZE);
                } else {
                  controller.enqueue(encoder.encode("]}"));
                  controller.close();
                }
              }
            } catch (err) {
              controller.error(err);
            }
          }
        });
        return new Response(stream, {
          status: 200,
          headers: {
            "content-type": "application/json; charset=utf-8",
            "cache-control": "no-store",
            "x-content-type-options": "nosniff"
          }
        });
      }
      if (path === "/api/account/data" && method === "DELETE") {
        const confirmHeader = request.headers.get("X-Confirm-Delete");
        if (confirmHeader !== null && confirmHeader.trim() !== "true") {
          return jsonResponse({ error: "Explicit confirmation (X-Confirm-Delete: true or { confirm: true }) is required." }, 400);
        }
        const headerConfirmed = confirmHeader !== null && confirmHeader.trim() === "true";
        const hasBody = request.body !== null && request.headers.get("content-length") !== "0";
        if (hasBody || (!headerConfirmed && request.headers.has("content-type"))) {
          const body = await readBoundedJson(request, 1024);
          if (body.error) return body.error;
          if (body.value?.confirm !== true) {
            return jsonResponse({ error: "Explicit confirmation (X-Confirm-Delete: true or { confirm: true }) is required." }, 400);
          }
        } else if (!headerConfirmed) {
          return jsonResponse({ error: "Explicit confirmation (X-Confirm-Delete: true or { confirm: true }) is required." }, 400);
        }
        const deleted = await store.deleteAllByOwner(ownerId);
        return jsonResponse({ deleted: true, deletedDeckCount: deleted.deletedCount }, 200);
      }

      if (path === "/api/decks") {
        if (method === "GET") {
          const afterParam = url.searchParams.get("after");
          const limitParam = url.searchParams.get("limit");
          const limit = limitParam === null ? DEFAULT_PAGE_LIMIT : Number(limitParam);
          if (url.searchParams.has("offset") || url.searchParams.getAll("after").length > 1 ||
              url.searchParams.getAll("limit").length > 1 || (afterParam !== null && !UUID_RE.test(afterParam)) ||
              !Number.isInteger(limit) || limit < 1 || limit > MAX_PAGE_LIMIT) {
            return jsonResponse({ error: `Invalid pagination parameters (after must be a deck ID, 1 <= limit <= ${MAX_PAGE_LIMIT}; offset is unsupported).` }, 400);
          }
          return jsonResponse(await store.listByOwner(ownerId, afterParam?.toLowerCase() ?? null, limit), 200);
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
          if (created.status === "gone") return jsonResponse({ error: "The original deck was deleted." }, 410);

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
      if (!UUID_RE.test(itemMatch[1])) {
        return jsonResponse({ error: "Not found." }, 404);
      }
      const deckId = itemMatch[1].toLowerCase();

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
        if (updated.status === "gone") return jsonResponse({ error: "The original deck was deleted." }, 410);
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
    } catch {
      return jsonResponse({ error: "Storage service unavailable." }, 503);
    }
  };
}
