# User Authentication & Account Lifecycle Design (#29)

Tracking: #29 (Parent roadmap: #1, Milestone: Phase3). Coordinated with #30 (private per-user storage) and #37 (Settings backup/interchange).

**Status:** Owner approved **Auth0 Free** (2026-12-05, $0 / no credit card). Groundwork, security boundaries, and live Cloudflare Pages Function routes (`functions/api/auth/config.js`, `functions/api/decks/*`, `functions/api/account/*`) are built and tested locally. All routes fail closed (`GET /api/auth/config` -> `{ "enabled": false, ... }`) until the owner configures the Auth0 Free SPA/API env vars in Cloudflare Pages using [docs/auth0-d1-setup.md](auth0-d1-setup.md). Core recurring cost remains **$0**, and guest/local-only usage remains the default.

---

## 1. Candidate OIDC/OAuth Provider Evaluation ($0 Free-Tier Gate)

Evaluated on 2026-12-05 against official provider documentation for compatibility with **Blazor WebAssembly** (public SPA using Authorization Code + PKCE, no embedded client secrets), **Cloudflare Pages Functions** (standard JWKS JWT verification), **iPhone Safari / standalone PWA** (Intelligent Tracking Prevention), and Spellbook's **$0 recurring cost / no payment method required** rule.

| Provider | Free-Tier User Limit | Payment Method / Account Prerequisite | Behavior at Limits / Inactivity | Blazor WASM OIDC + PKCE & iPhone Safari ITP Fit | Cost / Risk Notes |
| --- | --- | --- | --- | --- | --- |
| **Auth0 (Free)** | Up to **25,000 MAU** (B2C/B2B Free plan) | **No credit card required** | Rate-limited per tenant/endpoint; exceeding 25,000 MAU requires selecting a paid plan (no auto-charge without payment method). No 1-week inactivity pause. | Native OIDC Authorization Code + PKCE (`Microsoft.AspNetCore.Components.WebAssembly.Authentication`). Supports **Refresh Token Rotation** with reuse detection, avoiding Safari ITP third-party cookie silent-refresh failures. | Custom domains are paid, so redirects use `*.auth0.com` on Free; per-endpoint free rate limits apply. Strongest standards-compliant OIDC fit under $0/no-card gate. |
| **Clerk (Hobby / Free)** | Up to **50,000 MRU** (monthly retained users) | **No credit card required** | Free up to 50k MRU; production/advanced features (MFA, custom sessions, etc.) require Pro ($20–$25/mo + graduated overage). | Primarily SDK/Frontend-API-centric (JS/React first) rather than first-class Blazor WASM OIDC; requires custom JS interop or non-standard wiring compared to standard OIDC. | Generous free tier, but higher Blazor WASM integration complexity and vendor lock-in compared to standard OIDC. |
| **Supabase Auth (Free)** | Up to **50,000 MAU** (with 2 free projects, 500 MB DB, 5 GB bandwidth) | **No credit card required** | **Free projects are paused after 1 week of inactivity** (unreachable until manually restored). Built-in email sender capped at **2 emails/hour** without custom SMTP; 429 on rate-limit bursts. | Supports PKCE + JWT/JWKS, but 1-week inactivity pause breaks infrequent deck-building sessions unless paid ($25/mo Pro) or coupled with external maintenance. | Unsuitable as a reliable zero-maintenance auth layer on Free due to 1-week inactivity pause and 2 emails/hour default SMTP cap. |
| **Microsoft Entra External ID** | First **50,000 MAU/month** free | **Requires an Azure subscription** beyond the 30-day trial | Billed per MAU above 50,000 on the linked Azure subscription (and add-ons such as SMS/M2M incur charges). | Native MSAL / Blazor WASM OIDC + PKCE support; strong Safari compatibility via PKCE + refresh tokens. | **Fails the strict no-payment-method / no-billable-subscription prerequisite** unless the owner explicitly approves linking an Azure subscription with hard spend alerts/controls. |

### Evaluation Summary (Auth0 Free Selected; Live Activation Pending)
- **Selected $0 / no-card candidate:** **Auth0 Free** (standard OIDC Authorization Code + PKCE, native Blazor WASM support, Refresh Token Rotation avoids relying on third-party-cookie silent refresh, no credit card required, no 1-week inactivity pause). This does not establish physical Safari acceptance or immunity to network/session failures.
- **Alternative if owner explicitly approves an Azure subscription:** **Microsoft Entra External ID** (first 50,000 MAU free, first-party .NET/Blazor integration, requires linking an Azure subscription).
- **Not recommended on Free for #29:** **Supabase Auth** (1-week inactivity pause + 2 emails/hour built-in email cap) and **Clerk** (non-standard Blazor WASM OIDC wiring).

### Official Sources Reviewed (2026-12-05)
- Auth0 Pricing & Free Plan: https://auth0.com/pricing
- Auth0 Refresh Token Rotation (ITP resilience): https://auth0.com/docs/secure/tokens/refresh-tokens/refresh-token-rotation
- Auth0 Free Rate Limits: https://auth0.com/docs/troubleshoot/customer-support/operational-policies/rate-limit-policy/rate-limit-configurations/free-public
- Microsoft Entra External ID Pricing & Subscription Linking: https://learn.microsoft.com/en-us/entra/external-id/external-identities-pricing and https://learn.microsoft.com/en-us/entra/external-id/customers/how-to-create-external-tenant-portal
- Clerk Pricing: https://clerk.com/pricing
- Supabase Pricing & Auth Rate Limits: https://supabase.com/pricing and https://supabase.com/docs/guides/auth/rate-limits
- Blazor WebAssembly OIDC + PKCE Security: https://learn.microsoft.com/en-us/aspnet/core/blazor/security/webassembly/

---

## 2. Implemented Groundwork & Security Boundaries

### Client-Side Blazor WASM Boundary (`Spellbook/Services/` & `Spellbook/Layout/AccountControls.razor`)
- **Actual implementation:** Spellbook uses its own `PkceAuthFlow`, `OidcTokenClient`, `AuthConfigClient` and session boundary, not the native authentication library listed in the provider evaluation. Open PR #145 owns additional token-validation/refresh hardening; its review and physical acceptance remain separate from merged foundations.
- **Guest-first default:** `AccountSessionBoundary` starts in `Guest` mode with zero network requests, zero remote scripts in `index.html`, and zero changes to `localStorage` deck storage.
- **Authorization Code + PKCE (`PkceAuthFlow` & `OidcClientConfiguration`):**
  - Enforces HTTPS OIDC authority, an exact HTTPS `AuthorizationEndpoint` (configured from OIDC discovery `authorization_endpoint`, such as Entra's `https://tenant.ciamlogin.com/<tenant-id>/oauth2/v2.0/authorize`, or defaulting to `{Authority}/authorize` when omitted), exact redirect/post-logout origins (no wildcards, credentials, queries, or fragments), `openid` scope, and **omits any client secret** (public SPA model).
  - Supports an optional validated API `Audience` emitted as the `audience` query parameter on authorization requests so providers such as Auth0 issue an API-targeted JWT access token accepted by `verifyAccessToken` rather than a UserInfo token when no tenant Default Audience is configured.
  - Generates RFC 7636 S256 `code_challenge` from 32-byte cryptographically random `code_verifier`, plus cryptographically random single-use `state` and `nonce`.
  - Redacts `code_verifier`, `state`, and `nonce` in `ToString()` so secrets cannot leak into logs.
  - Persists the redirect transaction in tab-scoped `sessionStorage` before navigation and atomically removes it when restoring the callback; validates callback `state` in constant time, enforces flow expiry, and prevents replay.
  - Redacts callback code, state, and provider error details in `ToString()`; provider errors (`access_denied`, outages) fail safely back to guest mode.
- **Safe Return-URL Guard (`SafeReturnUrl`):**
  - Allows only relative in-app paths starting with `/`.
  - Rejects absolute URLs, protocol-relative (`//`), backslashes, control characters, oversized paths (> 2048 chars), and auth callback paths (`/authentication/...`, `/auth/callback`) to prevent open redirects and redirect loops.
- **Session Expiry, Account Switching & Per-User Owner Derivation (`AccountSessionBoundary` & `AccountIdentity`):**
  - Owner key is `SHA-256(exactIssuer + "\n" + exactSubject)` — derived strictly from verified `(issuer, subject)` without identity-claim normalization, never email or client-supplied user ID.
  - Expiry is scheduled at `ExpiresAtUtc`; the transition notifies Settings, clears private in-memory state, and fails closed (`UnauthorizedAccessException`) without touching guest decks. Failed cleanup revokes the session and blocks a new sign-in until cleanup succeeds.
  - Switching from User A to User B clears User A's private state before User B's session activates.
  - Sign-out clears session, tab-scoped pending PKCE state, and private cache while leaving local guest decks untouched.
  - `AccountControls.razor` in Settings surfaces honest guest/unconfigured status today (disabled Sign in button, zero JS calls) and supports authenticated/expired recovery UI when a provider is configured.

### Server-Side Authorization Boundary (`functions/_lib/auth-boundary.js`)
- Pure Web Crypto ES module (zero npm packages), composed into the Pages Function routes by `account-runtime.js`; live availability remains configuration-gated.
- **Fail-closed JWT verification (`verifyAccessToken`):**
  - Rejects unconfigured issuer/audience/JWKS (HTTP 503) and missing/malformed tokens (HTTP 401 with `Cache-Control: no-store` and `WWW-Authenticate: Bearer`).
  - Strict asymmetric algorithm allowlist (`RS256`, `ES256` only) — rejects `alg: "none"`, `HS256` confusion, `jwk`/`jku`/`x5u`/`x5c`/`crit` header injection, and `typ: "logout+jwt"`.
  - Verifies cryptographic signature against trusted issuer JWKS by `kid`, checks exact HTTPS `iss`, `aud`, `exp`, `nbf`, non-empty `sub`, and rejects ID tokens (`token_use: "id"`) misused as access tokens.
- **Strict Ownership Enforcement (`authorizePrivateRequest` & `assertResourceOwner`):**
  - Enforces same-origin `Origin` checks on mutating requests (`POST`, `PUT`, `PATCH`, `DELETE`) as CSRF defense.
  - Derives `principal.ownerId` exclusively from verified `(iss, sub)` — ignoring client-supplied `X-User-Id`, query params, or JSON body fields.
  - Cross-user resource checks use constant-time comparison and return HTTP 404 without disclosing whether another user's resource ID exists.
  - Never echoes raw tokens, claims, or secrets in responses.

---

## 3. Account Lifecycle, Personal Data Inventory & Controls

### Personal Data Inventory
| Data Item | Collected When | Purpose | Storage / Retention |
| --- | --- | --- | --- |
| Verified `iss` + `sub` (hashed to canonical `ownerId`) | Only after user explicitly signs in | Per-user ownership & isolation across devices | Server-side per-user record (once #30 is enabled); never logged in plaintext |
| Optional display handle (if user opts in / provider supplies) | Only after sign-in | Shown in Settings UI & sanitized backup filename (`yyyy-MM-dd-<handle>-decks-<ver>-<32-hex-id>.json`) | In-memory client session; never used as authorization key |
| Local decks & card details | Local guest use (no account required) | Core deck builder | Browser `localStorage` only; never uploaded automatically |
| Card photos / videos | Local scanner use | On-device OCR / frame inspection | Never uploaded to auth or storage servers |
| Tokens (`access_token`, `id_token`) and PKCE `code_verifier` | During active authenticated session or redirect transaction | Session authentication | Tokens remain in memory or a same-origin `HttpOnly; Secure` cookie if BFF chosen; verifier is short-lived in tab-scoped `sessionStorage`; **never** in `localStorage`, URLs, logs, telemetry, or issue templates |

### Lifecycle Flows
1. **Guest / Local-Only (Default):** Full deck editing, card search, scanner, and lossless JSON export/import work without an account. Backup filenames use `local`.
2. **Sign-In (Implemented, after live configuration):** User clicks Sign in -> PKCE S256 redirect to approved OIDC issuer -> callback validates single-use `state` and `code` -> session activates -> safe return navigation. Local decks remain untouched until explicit user consent in the #30 migration flow.
3. **Session Expiry & iPhone Safari Recovery:** When a session expires (or Safari ITP clears third-party state), private cached state is cleared immediately, private API calls fail closed with HTTP 401, local guest decks remain usable, and Settings prompts clean re-authentication.
4. **Sign-Out & Account Switching:** Clears active session, pending PKCE state, and private cached state so User B never sees User A's cached data; local guest decks are preserved.
5. **Data Export:** Users can export lossless JSON backups at any time in Settings (using sanitized handle while signed in, `local` as guest).
6. **Cloud Deck Data Deletion (paired with #30):** Explicit user confirmation deletes the owner's server-side deck data, retires server retry payloads and clears the private in-memory cache while preserving guest decks. Local recovery drafts are retired only if browser-storage cleanup succeeds; cleanup failure can leave drafts available and puts the sync service in `ErrorPreservingLocal` with an explicit error even after server deletion succeeds. This is not Auth0 identity/profile deletion or token revocation, and it does not automatically sign the user out. Provider-account deletion requires a separately specified lifecycle flow.

---

## 4. Owner Decisions & Remaining Exit Criteria (Issue #29 Remains Open)

1. **Provider Selection & Approval (Complete — 2026-12-05):** Owner approved **Auth0 Free** ($0, no credit card, OIDC + PKCE with Refresh Token Rotation).
2. **Server-Side Pages Function Wiring (Built):** `functions/_lib/account-runtime.js` and `functions/api/auth/config.js` compose `functions/_lib/auth-boundary.js` with cached Auth0 JWKS verification (RS256/ES256) and fail closed when env vars are incomplete.
3. **Tenant & Redirect Registration (Owner-provisioned):** Follow [docs/auth0-d1-setup.md](auth0-d1-setup.md) to register the Auth0 Free public SPA client (no client secret) and API (`https://spellbook-ag4.pages.dev/api`), and set non-secret Cloudflare Pages env vars (`AUTH0_DOMAIN`, `AUTH0_CLIENT_ID`, `AUTH0_AUDIENCE`).
4. **Client Live OIDC Activation & Physical iPhone Safari Acceptance:** The Blazor configuration/callback/token/session foundations are implemented; complete independent review of PR #145, configure `/api/auth/config` + Auth0, and verify two independent test accounts signing in, signing out, expiring/recovering, and remaining isolated on both desktop and physical iPhone Safari (including standalone Home Screen PWA mode). Configuration and green emulation do not replace this acceptance.
