# Private Per-User Deck Storage Architecture & Provider Evaluation

Tracking: [#30](https://github.com/Jamula/Spellbook/issues/30) (Phase 3; depends on [#29](https://github.com/Jamula/Spellbook/issues/29) authentication/authorization boundary).
Contract reference: [account-storage-contract.md](account-storage-contract.md).

**Acceptance gap:** The service/repository layer implements account-backed CRUD, revisions, drafts and recovery, but the Settings panel currently lists cloud decks rather than offering a per-deck editor/create/delete workflow. [#151](https://github.com/Jamula/Spellbook/issues/151) tracks that missing UI slice of #30. Live configuration and two-device acceptance remain separate; guest decks must never upload automatically on sign-in.

**Status:** Owner approved **Cloudflare D1 Free** paired with **Auth0 Free** (2026-12-05, $0 / no credit card). The Cloudflare Pages Function routes (`functions/api/decks/index.js`, `functions/api/decks/[id].js`, `functions/api/account/export.js`, `functions/api/account/data.js`) and initial D1 schema migration (`migrations/0001_private_decks.sql`) are implemented and tested locally. The routes fail closed (`503`) without the required `DECKS_DB` binding and `AUTH0_*` configuration ([docs/auth0-d1-setup.md](auth0-d1-setup.md)); the reviewed live capability remains disabled. Provisioning or binding history alone does not establish current configuration or acceptance. No credentials are stored in this repository, core recurring cost remains **$0**, and browser-local `localStorage` decks + JSON export remain the default workflow.

---

## 1. Free-Tier Hosted Storage Provider Evaluation

Verified against official provider documentation (December 2026). All candidates are evaluated against Spellbook's hard constraints: **$0 recurring cost**, **no credit card required for free tier**, **hard-stop behavior (no surprise overage billing)**, **no destructive inactivity pause**, **predictable backup/recovery**, and **minimal secret/credential footprint** alongside Cloudflare Pages.

| Criterion | **Cloudflare D1 (Workers Free)** *(Recommended)* | **Turso (Free / libSQL)** | **Neon Postgres (Free)** | **Supabase Postgres (Free)** *(Not Recommended)* |
| --- | --- | --- | --- | --- |
| **Monthly Cost & Payment Method** | **$0/mo**, no credit card required | **$0/mo**, no credit card required | **$0/mo**, no credit card required | **$0/mo**, no credit card required (max 2 active projects) |
| **Free Storage Capacity** | **500 MB** per database; **5 GB** total across up to 10 databases | **5 GB** total across up to 100 databases | **1 GB** per project (up to 20 GB across 100 projects) | **500 MB** Postgres database (plus 1 GB file storage, unused) |
| **Request / Row / Compute Limits** | **5,000,000 rows read/day**, **100,000 rows written/day** (reset 00:00 UTC); Pages Functions Free: **100,000 req/day** | **500M rows read/mo**, **10M rows written/mo**, **3 GB syncs/mo** | **100 CU-hours/mo** per project (~400 active hrs at 0.25 CU; auto-scales to 0.25–2 CU) | Unlimited API requests on shared CPU / 500 MB RAM |
| **Bandwidth / Egress** | **No D1 egress fees** (same-edge native binding in Cloudflare Pages Functions) | Included within 3 GB/mo sync allowance + external HTTP egress | **5 GB** public network transfer/mo per project | **5 GB** egress + 5 GB cached egress/mo |
| **Backups & Point-in-Time Recovery** | **7-day Time Travel PITR included on Free** (minute granularity, up to 10 restores / 10 min) + `wrangler d1 export` SQL dumps | **1-day PITR** on Free (post-delete recovery not guaranteed; `VACUUM` disabled) | Short instant-restore window on Free + `pg_dump` | **No automated daily backups or PITR on Free** (manual `pg_dump` only) |
| **Inactivity / Pause Policy** | **Never pauses on inactivity** | **Never pauses on inactivity** (idle DBs cost only storage) | Scales compute to zero after 5 min idle; **auto-wakes** in a few hundred ms | **Pauses entire project after 1 week of inactivity** (requires manual dashboard unpause) |
| **Overage / $0 Hard-Stop Behavior** | **Hard stop**: returns API errors when daily read/write or storage cap is reached; **no automatic billing** | **Hard stop**: returns `BLOCKED` on quota exhaustion; **no overage billing on Free** | **Hard stop**: writes fail at 1 GB cap; compute suspends at compute/egress cap until next cycle; **no overage billing** | **Hard stop**: project restricted/paused on quota exhaustion; **no automatic billing** |
| **Operational Fit with Spellbook** | **Best fit**: native Pages Functions binding (`env.DECKS_DB`), co-located with #29's JWT verifier, **zero external DB secrets or connection strings**, SQLite atomic CAS | External HTTP URL + auth token secret required in Pages Functions; extra network hop | External serverless HTTP driver + Postgres credential secret required; cold-start latency on wake | External project URL + service key required; 1-week inactivity pause breaks infrequent deck editing |

### Recommendation

1. **Primary recommendation: Cloudflare D1 (Workers Free)** bound directly to Cloudflare Pages Functions.
   - Spellbook is already hosted on Cloudflare Pages (`docs/cloudflare-pages.md`). D1 binds directly to Pages Functions without adding a third-party vendor, database password, or connection pooler.
   - 500 MB per database holds tens of thousands of JSON deck payloads (a typical 60–100 card deck with `CardDetails` is ~4–12 KB; 500 MB accommodates ~40,000–100,000 decks).
   - 7-day Time Travel PITR is included on the Free plan at $0, and D1 never pauses for inactivity.
   - Daily quota resets at 00:00 UTC with hard-stop errors and zero surprise billing.
2. **Fallback option: Neon Postgres (Free)** or **Turso (Free)** if the owner prefers a vendor decoupled from Cloudflare. Both offer $0 hard-stop limits without credit cards and avoid Supabase's 1-week manual-unpause penalty.
3. **Not recommended: Supabase Postgres (Free)** due to the 1-week inactivity pause and lack of Free automated backups.

### Owner Approval Gate Before Provisioning

Before creating any live database or exposing `/api/decks*` routes:
1. Owner approves the storage provider (Cloudflare D1 Free vs. alternative) and #29's OIDC provider.
2. Owner provisions the D1 database in the existing Cloudflare account (Free tier only; paid Workers/D1 upgrades remain disabled).
3. Owner binds `DECKS_DB` to the Pages project and enables cloud sync explicitly via configuration flag.

---

## 2. Versioned Schema & Backward Compatibility

### Logical Envelope (`SchemaVersion = 1`)

Every stored deck record is wrapped in a versioned envelope (`StoredDeckEnvelope`):

```json
{
  "schemaVersion": 1,
  "deckId": "8b72a25d-5d6f-4d7c-9b81-2f1f3f1d7b11",
  "ownerId": "<verified sha256(issuer + newline + subject)>",
  "revision": 3,
  "createdUtc": "2026-12-05T20:00:00Z",
  "updatedUtc": "2026-12-05T21:15:00Z",
  "deck": {
    "id": "8b72a25d-5d6f-4d7c-9b81-2f1f3f1d7b11",
    "name": "Izzet Tempo",
    "format": "Modern",
    "updatedUtc": "2026-12-05T21:15:00Z",
    "cards": []
  }
}
```

### SQLite / Cloudflare D1 DDL (`migrations/0001_private_decks.sql` Blueprint)

```sql
CREATE TABLE IF NOT EXISTS private_decks (
    owner_id       TEXT    NOT NULL,
    deck_id        TEXT    NOT NULL,
    schema_version INTEGER NOT NULL DEFAULT 1 CHECK (schema_version >= 1),
    revision       INTEGER NOT NULL DEFAULT 1 CHECK (revision >= 1),
    deck_json      TEXT    NOT NULL,
    created_utc    TEXT    NOT NULL,
    updated_utc    TEXT    NOT NULL,
    last_request_id TEXT,
    PRIMARY KEY (owner_id, deck_id)
);

CREATE INDEX IF NOT EXISTS idx_private_decks_owner_updated
    ON private_decks (owner_id, updated_utc DESC, deck_id ASC);

CREATE TABLE IF NOT EXISTS private_deck_idempotency (
    owner_id        TEXT NOT NULL,
    idempotency_key TEXT NOT NULL,
    operation       TEXT NOT NULL,
    deck_id         TEXT NOT NULL,
    revision        INTEGER NOT NULL,
    request_hash    TEXT NOT NULL,
    response_json   TEXT NOT NULL,
    created_utc     TEXT NOT NULL,
    PRIMARY KEY (owner_id, idempotency_key)
);

CREATE INDEX IF NOT EXISTS idx_private_deck_idempotency_created
    ON private_deck_idempotency (created_utc);
```

### Schema Rules & Data Boundaries

- **Ownership invariant:** Deck and receipt access is scoped to `owner_id = ?` derived exclusively from the server-verified OIDC `(issuer, subject)` identity (#29). Expired-receipt cleanup is the only cross-owner operation and returns no user data. Client-supplied `ownerId`, email, or foreign `deck_id` values are never trusted.
- **No media sync by default:** Only structured deck metadata, card quantities/sections, and verified `https://cards.scryfall.io/...` `ImageUrl` references are permitted. Raw photos, videos, `data:`/`blob:` URIs, base64 blobs, auth tokens, and provider secrets are rejected server-side and client-side.
- **Size & validation caps:** At most **500 decks per owner**, **1,000 distinct card entries per deck**, **1..250 quantity per card**, **256 KiB UTF-8 JSON payload per deck**, deck name 1..160 chars, format 1..80 chars, card name 1..200 chars, section 1..80 chars, and unique `(section, cardName)` per deck (case-insensitive).
- **Schema migrations & backward compatibility:**
  - Every deck row and account export carries `schemaVersion` (currently `1`).
  - Future schema changes must be additive and backward-compatible during rollout (older readers ignore unknown optional fields; newer readers upgrade `schemaVersion < Current` deterministically in memory before saving at `Current`).
  - Readers **fail closed** if `schemaVersion <= 0` or `schemaVersion > Current` so an outdated client never corrupts newer data.

---

## 3. Server-Enforced API & Concurrency Contract

Implemented in `functions/_lib/deck-storage-boundary.js`, mounted by the Pages Function routes listed above, and mirrored in C# by `IPrivateDeckRepository` / `InMemoryPrivateDeckRepository`. These routes fail closed until their required live configuration is available.

| Endpoint | Behavior & Security Invariants |
| --- | --- |
| `GET /api/decks?limit=50&after=<deckId>` | Requires verified session (`401` if unauthenticated). Owner-filtered, bounded pagination (`limit` 1..100), ordered by immutable deck ID; omit `after` on the first page and use `nextCursor` for the next. Offset pagination is unsupported. Returns `Cache-Control: no-store`. |
| `GET /api/decks/{id}` | Owner-filtered (`WHERE owner_id = ? AND deck_id = ?`). Returns `404` when missing **or** owned by another user (zero existence disclosure). Sets `ETag: "rev-<revision>"`. |
| `POST /api/decks` | Same-origin `Origin` CSRF check (`403`), JSON `Content-Type` (`415`), 256 KiB payload cap (`413`), full deck validation (`400`), per-owner 500-deck cap (`409`). **Server assigns `deckId`** (ignores any client-supplied ID or `ownerId`). Optional `Idempotency-Key` replays the same `201` envelope for the same owner without creating duplicates. |
| `PUT /api/decks/{id}` | Same-origin CSRF check + required `If-Match: "rev-<n>"` (`428` if missing, `400` if malformed). Atomic compare-and-swap (`WHERE owner_id = ? AND deck_id = ? AND revision = ?`). Returns `404` if missing or owned by another user, `409 Conflict` with `{ currentRevision, serverVersion }` if revision is stale (**never silently overwrites**), or `200` with incremented `revision` and `ETag`. Supports owner-scoped `Idempotency-Key` replay. |
| `DELETE /api/decks/{id}` | Same-origin CSRF check + required `If-Match: "rev-<n>"`. Atomic owner + revision check (`404` for missing/other-user, `409` for stale revision, `200` on delete). |
| `GET /api/account/export` | Streams a versioned `UserAccountExport` JSON bundle using bounded paged database reads (50 decks/page) for the verified owner (`Cache-Control: no-store`). |
| `DELETE /api/account/data` | Same-origin CSRF check + explicit confirmation (`X-Confirm-Delete: true` header or `{ "confirm": true }` JSON body; `400` otherwise). Deletes all `private_decks` rows for the verified owner and scrubs `private_deck_idempotency` rows to non-payload tombstones (`response_json = ''`) until 24-hour expiry so delayed create retries cannot recreate deleted decks. |

Cursor traversal avoids duplicates and omissions caused by updates or deletion before the cursor, but is not a snapshot: decks inserted before the cursor appear on a subsequent refresh.

---

## 4. Client Sync, Offline Fallback, Account Switching & Migration

Implemented in `Spellbook/Services/PrivateDeckSyncService.cs`:

- **Guest / Offline Default:** Starts in `GuestLocalOnly` with zero network calls. On transient network/5xx errors during cloud operations, performs bounded retries using the **same idempotency key** (preventing duplicate creates/edits), then transitions to `SignedInOfflineFallback` or `ErrorPreservingLocal` while keeping local browser decks intact.
- **Recovery drafts:** Before a cloud write, the attempted deck, account, expected revision and retry key are stored in browser-local storage. If that storage is unavailable, the write fails closed. Drafts are account-isolated, do not sync across devices, and require manual reconciliation after the 24-hour retry window or a detected clock rollback.
- **Optimistic Concurrency & Conflict Resolution:** A stale-revision write records a `DeckConflictDetails` entry (`ConflictPending`) without silently overwriting either device. The user explicitly chooses:
  1. `KeepServer` — accept the server's latest revision.
  2. `OverwriteServerWithLocal` — resubmit the local deck with the server's current revision (still protected by CAS against a third concurrent edit).
  3. `SaveLocalAsCopy` — create a new cloud deck copy (`"<Name> (Local copy)"`) while preserving the server deck.
- **Account Switching & Sign-Out Isolation:** Signing out or switching from User A to User B immediately clears User A's in-memory private cache, pending conflicts, and error state **before** loading User B's decks (even if User B's load fails). Guest `localStorage` decks are never erased on sign-out, expiry, or account switch.
- **Explicit Local-to-Cloud Migration & Merge:**
  1. `PreviewMigrationAsync` compares local decks and cloud decks without mutating either store.
  2. Decks are **never merged by display name alone**:
     - Identical content -> `SkipIdentical`
     - Same `DeckId`, different content -> `KeepBothAsCopy` (recommended default; user may also select `UpdateCloud` or `KeepCloud`)
     - Different `DeckId`, same display name -> `KeepBothAsCopy` (explicitly surfaced as a name collision)
     - New local deck -> `UploadNew`
  3. `ExecuteMigrationAsync` requires `userConfirmed == true` and verifies the active owner still matches `preview.OwnerId`.
  4. **Mandatory recovery export runs first** via `ILocalDeckBackingStore.ExportRecoveryBackupAsync`. If export fails or exceeds the sync service's 2,000,000-byte recovery-backup cap, migration aborts with zero cloud writes. This is a narrower service cap, not the guest collection restore limit of 10,000,000 UTF-8 bytes and 500 decks.
  5. Each reviewed preview has its own operation identity. Decision keys also distinguish the local payload, action, copy name and target revision; identical retries reuse their key, while later previews do not replay old writes. Local decks are preserved regardless of partial or full failure.

---

## 5. Export, Deletion & Retention

- **User Export:** The account API returns a versioned `UserAccountExport`. The client downloads compatible deck-array backups, chunked to at most 500 decks and 2,000,000 UTF-8 bytes per file. Guest JSON restore allows up to 10,000,000 UTF-8 bytes per collection; cloud per-deck writes retain the separate 256 KiB cap.
- **Cloud Deck Data Deletion:** Requires explicit confirmation (`userConfirmed == true` client-side, `{ "confirm": true }` server-side). Deletes all `private_decks` rows for that owner, scrubs server retry receipt payloads to temporary tombstones, clears the private in-memory cache, and preserves local guest decks. Local recovery drafts are retired only when browser-storage cleanup succeeds; cleanup failure can preserve drafts and sets `ErrorPreservingLocal` with an explicit cleanup error even though server deletion succeeded. It does not delete the Auth0 identity/profile, revoke provider tokens, or automatically sign out.
- **Retention:**
  - Active `private_decks` rows are retained until the user deletes a deck or deletes their account data.
  - Retry receipts expire after 24 hours; subsequent keyed writes opportunistically prune up to 100 expired records across owners. Without writes, expired records remain until cleanup resumes. Deleting a deck removes its receipt snapshots while retaining tombstones until expiry, so stale retries cannot resurrect it within the retry window.
  - Under Cloudflare D1 Free, deleted rows age out of Time Travel point-in-time recovery automatically after 7 days.

---

## 6. Recovery & Rollback Procedures

### User Data Recovery
1. **Before migration:** Spellbook triggers a local JSON recovery download prior to uploading local decks. If migration is interrupted or undesired, the user can re-import that JSON file via the existing Backup/Restore flow.
2. **Offline or cloud save failure:** Local `localStorage` decks are never cleared on failed sign-in, offline edits, or failed cloud saves. Users can immediately export their local JSON backup.
3. **Damaged browser storage:** Existing `DeckStore.ExportDamagedAsync()` preserves raw browser storage without overwriting it.

### Operator Database Recovery (Cloudflare D1)
1. **Point-in-time restore (Time Travel):** Use `wrangler d1 time-travel info <db>` to identify the bookmark immediately prior to an incident or bad migration, verify impact, and run `wrangler d1 time-travel restore <db> --bookmark=<id>`.
2. **Offline backup export:** Before any future schema migration (`0002+`), export a SQL snapshot via `wrangler d1 export <db> --remote --output=backup-YYYY-MM-DD.sql` in a trusted operator session (never commit user dumps to Git).

### Feature Rollback (Zero-Downtime, Zero-Cost Fallback)
1. Disable the cloud sync configuration flag / remove the `/api/decks` Pages Function binding and redeploy the previous known-good `spellbook-site` artifact (`docs/releases.md`).
2. Verify that unavailable private APIs produce honest offline/error state without exposing another account's data. Guest editing and local JSON export remain available, and existing browser `localStorage` decks must remain readable and editable; disabling the server does not itself guarantee a client transition to `GuestLocalOnly`.
3. Schema migrations must remain additive (expand-and-contract) so rolling back application code never breaks existing rows in `private_decks`.
