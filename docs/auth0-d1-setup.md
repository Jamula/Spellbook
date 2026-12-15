# Auth0 Free + Cloudflare D1 Free Owner Setup Checklist (#29 / #30)

Owner decision recorded (2026-12-05): **Auth0 Free** + **Cloudflare D1 Free** ($0 recurring cost, no credit card required).

Until the owner completes the steps below in Auth0 and Cloudflare Pages, all live endpoints fail closed (`GET /api/auth/config` returns `{ "enabled": false, ... }`, and `/api/decks*` / `/api/account/*` return HTTP `503`), and Spellbook continues running in **guest / local-only mode** with zero regressions.

---

## Live Cloudflare Pages Functions Routes

| Route | Methods | Purpose |
| --- | --- | --- |
| `/api/auth/config` | `GET` | Public non-secret runtime availability (`{ enabled, authority, clientId, audience, storageEnabled }`). Fails closed (`enabled: false`) when incomplete. |
| `/api/decks` | `GET`, `POST` | Owner-scoped bounded deck list (`?limit=50&after=<deckId>`) and deck creation with optional `Idempotency-Key`. |
| `/api/decks/{id}` | `GET`, `PUT`, `DELETE` | Owner-scoped read (`404` on other users' IDs), optimistic-CAS update (`If-Match: "rev-<n>"`), and optimistic-CAS delete (`If-Match: "rev-<n>"`). |
| `/api/account/export` | `GET` | Bounded streaming JSON export of all decks for the verified owner. |
| `/api/account/data` | `DELETE` | Owner-scoped deletion of all decks + scrubbing idempotency receipts to tombstones. Requires explicit confirmation (`X-Confirm-Delete: true` header or `{ "confirm": true }` JSON body). |

All private routes enforce:
- Fail-closed `503` when Auth0 env vars or `DECKS_DB` binding are missing/invalid.
- Same-origin `Origin` CSRF check (`403`) on `POST`, `PUT`, and `DELETE`.
- Auth0 JWKS fetch with bounded in-memory caching (5-minute TTL, 30-second rotation refresh cooldown, 5-second timeout, `redirect: "error"`, 64 KiB cap) and RS256/ES256 signature verification via `functions/_lib/auth-boundary.js`.
- Canonical `ownerId = SHA-256(exactIssuer + "\n" + exactSubject)` derived strictly from verified JWT claims.
- `Cache-Control: no-store` and `X-Content-Type-Options: nosniff` on every response.

---

## Step 1: Register Auth0 Free SPA + API ($0, No Credit Card)

1. Sign in to the Auth0 Dashboard and create or select a **Free** plan tenant (no credit card required; up to 25,000 MAU).
   - Record your tenant domain, e.g. `spellbook-app.us.auth0.com` (**without** path, query, or port).
2. Create an **Application** -> choose **Single Page Web Applications** (public PKCE client — **never** use or commit a client secret):
   - Record the public **Client ID**.
   - **Allowed Callback URLs:** `https://spellbook-ag4.pages.dev/authentication/login-callback`
   - **Allowed Logout URLs:** `https://spellbook-ag4.pages.dev/settings`
   - **Allowed Web Origins:** `https://spellbook-ag4.pages.dev`
   - Do **not** use wildcard URLs (`*`).
   - Under **Refresh Token Rotation**, enable **Rotation** and **Reuse Detection** (required for iPhone Safari ITP resilience; never store tokens in `localStorage`).
   - Disable **Refresh Token Revocation Deletes Grant**. Spellbook revokes only a submitted refresh token; grant-wide revocation could invalidate a newer replacement sign-in that belongs to the same authorization grant. Leave auth disabled until this per-token revocation behavior is confirmed in the tenant.
   - Confirm **Grant Types** includes `Authorization Code` (and `Refresh Token` if using rotation); disable `Implicit` and `Password`.
3. Create an **API** under **Applications -> APIs**:
   - **Name:** `Spellbook Private Decks API`
   - **Identifier (Audience):** `https://spellbook-ag4.pages.dev/api`
   - **Signing Algorithm:** `RS256`
   - Enable **Allow Offline Access** so the public SPA can request the `offline_access` scope and receive rotating refresh tokens.
4. Verify your tenant's public JWKS document is reachable at:
   `https://<your-tenant-domain>/.well-known/jwks.json`

---

## Step 2: Provision Cloudflare D1 Free Database & Run Migration ($0, No Credit Card)

1. Verify in Cloudflare Dashboard that **Workers/Pages/D1 remain on the Free plan** (no paid upgrades enabled).
2. Authenticate Wrangler locally in a trusted operator shell (never commit tokens):
   ```sh
   npx wrangler login
   ```
3. Create the D1 database:
   ```sh
   npx wrangler d1 create spellbook-decks
   ```
4. Apply the initial schema migration (`migrations/0001_private_decks.sql`):
   ```sh
   npx wrangler d1 execute spellbook-decks --remote --file=migrations/0001_private_decks.sql
   ```
5. Verify both tables and all three indexes exist:
   ```sh
   npx wrangler d1 execute spellbook-decks --remote --command="SELECT type, name FROM sqlite_master WHERE type IN ('table','index') ORDER BY type, name;"
   ```
   Expected objects:
   - Tables: `private_decks`, `private_deck_idempotency`
   - Indexes: `idx_private_decks_owner_updated`, `idx_private_deck_idempotency_created`, `idx_private_deck_idempotency_owner_deck`

---

## Step 3: Configure Cloudflare Pages Environment Variables & D1 Binding

In **Cloudflare Dashboard -> Workers & Pages -> `spellbook` -> Settings**:

1. **Variables and Secrets** (Production environment — all four are non-secret public configuration values; **do not** store any Auth0 Client Secret):
   | Variable | Value |
   | --- | --- |
   | `AUTH0_DOMAIN` | `<your-tenant-domain>` (e.g. `spellbook-app.us.auth0.com`) |
   | `AUTH0_CLIENT_ID` | `<Auth0 SPA public Client ID>` |
   | `AUTH0_AUDIENCE` | `https://spellbook-ag4.pages.dev/api` |
   | `APP_ORIGIN` *(optional)* | `https://spellbook-ag4.pages.dev` *(defaults to this value if omitted)* |

2. **Bindings** (Production environment):
   - Add a **D1 database** binding:
     - **Variable name:** `DECKS_DB`
     - **D1 database:** `spellbook-decks`

3. **Deployment & release contract prerequisite (`docs/releases.md`, #31):**
   - Do **not** trigger an ad-hoc production Git rebuild that bypasses the protected release workflow in [docs/releases.md](releases.md).
   - `.github/workflows/build.yml`, `.github/workflows/release-candidate.yml`, and `.github/workflows/promote-release.yml` package, SHA-256 verify, and deploy both static `publish/wwwroot` (`site/`) and `functions/` together in the schema 2 `spellbook-site.zip` release artifact.
   - Before promoting to production through `promote-release.yml`, ensure the two remaining owner Cloudflare bindings are configured in the GitHub `production` environment (`CLOUDFLARE_API_TOKEN` secret and `CLOUDFLARE_ACCOUNT_ID` variable) and complete the owner activation checklist in [docs/releases.md](releases.md). Until live Auth0 variables and the `DECKS_DB` binding are configured in Cloudflare Pages, `/api/auth/config` and `/api/decks*` fail closed and keep Spellbook safely in guest/local-only mode.

---

## Step 4: Live Verification & Rollback Checklist

1. **Public config check:**
   ```sh
   curl -i https://spellbook-ag4.pages.dev/api/auth/config
   ```
   Confirm HTTP `200`, `Cache-Control: no-store`, JSON `{ "enabled": true, "authority": "https://<your-tenant-domain>", "clientId": "...", "audience": "https://spellbook-ag4.pages.dev/api", "storageEnabled": true }`, and zero secret values.
2. **Fail-closed unauthenticated check:**
   ```sh
   curl -i https://spellbook-ag4.pages.dev/api/decks
   ```
   Confirm HTTP `401`, `Cache-Control: no-store`, and `WWW-Authenticate: Bearer`.
3. **Guest-mode regression check:**
   - Open `https://spellbook-ag4.pages.dev` without signing in and confirm deck creation, editing, card search, and JSON export/import remain completely local and functional.
4. **End-to-end acceptance before closing #29 and #30:**
   - Verify two independent Auth0 test accounts on desktop and physical iPhone Safari (including standalone Home Screen PWA mode): sign-in, deck CRUD, cross-user `404` isolation, `If-Match` `409` conflict handling, export, confirmed account deletion, sign-out, and session expiry recovery.
   - Verify **Refresh Token Revocation Deletes Grant** remains disabled, then overlap two sign-in attempts for the same test account; when the older exchange is superseded, confirm the newer session can still refresh while the older returned refresh token is either not revoked locally or cannot delete the newer grant.
5. **Instant $0 rollback:**
   - Removing `AUTH0_DOMAIN` (or `DECKS_DB`) immediately returns `/api/auth/config` to `{ "enabled": false, ... }` (or `storageEnabled: false`) and private routes to fail-closed `503` without affecting local guest `localStorage` decks.
