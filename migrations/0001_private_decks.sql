-- Cloudflare D1 Free initial schema for per-user private deck storage (#30, paired with #29).
-- Matches docs/private-storage-architecture.md and functions/_lib/deck-storage-boundary.js.
-- Apply with:
--   npx wrangler d1 execute spellbook-decks --remote --file=migrations/0001_private_decks.sql

CREATE TABLE IF NOT EXISTS private_decks (
    owner_id        TEXT    NOT NULL,
    deck_id         TEXT    NOT NULL,
    schema_version  INTEGER NOT NULL DEFAULT 1 CHECK (schema_version >= 1),
    revision        INTEGER NOT NULL DEFAULT 1 CHECK (revision >= 1),
    deck_json       TEXT    NOT NULL,
    created_utc     TEXT    NOT NULL,
    updated_utc     TEXT    NOT NULL,
    last_request_id TEXT,
    PRIMARY KEY (owner_id, deck_id)
);

CREATE INDEX IF NOT EXISTS idx_private_decks_owner_updated
    ON private_decks (owner_id, updated_utc DESC, deck_id ASC);

-- Stores owner-scoped write idempotency receipts (with request_hash validation) and
-- empty-payload tombstones (response_json = '') after deck or account deletion so
-- delayed retries cannot recreate deleted data within the 24-hour retention window.
CREATE TABLE IF NOT EXISTS private_deck_idempotency (
    owner_id        TEXT    NOT NULL,
    idempotency_key TEXT    NOT NULL,
    operation       TEXT    NOT NULL CHECK (operation IN ('create', 'update')),
    deck_id         TEXT    NOT NULL,
    revision        INTEGER NOT NULL CHECK (revision >= 1),
    request_hash    TEXT    NOT NULL,
    response_json   TEXT    NOT NULL,
    created_utc     TEXT    NOT NULL,
    PRIMARY KEY (owner_id, idempotency_key)
);

CREATE INDEX IF NOT EXISTS idx_private_deck_idempotency_created
    ON private_deck_idempotency (created_utc);

CREATE INDEX IF NOT EXISTS idx_private_deck_idempotency_owner_deck
    ON private_deck_idempotency (owner_id, deck_id);
