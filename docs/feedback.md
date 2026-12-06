# Spellbook public feedback endpoint (#38 & #86)

The in-app modal is the UI for **public user-created GitHub issues**, with optional user-selected short video attachments (#86). Cloudflare Pages Functions provides:
- `GET /api/feedback`: public availability, Turnstile site key, whether `videoUploadsEnabled` is active, and client-visible video limits.
- `POST /api/feedback`: server-side validation, Turnstile verification, optional R2 video upload, and GitHub issue creation.
- `GET /api/feedback-media/<key>` (and `HEAD`): safe read-only retrieval of uploaded feedback videos from R2 using strictly validated opaque keys (supporting HTTP byte `Range` requests for Safari `<video>` playback).

The browser never receives GitHub credentials, Turnstile secrets, or Cloudflare R2 API keys.

## Required free-tier configuration (not provisioned by this code PR)

1. Enable free Cloudflare Turnstile for the exact production hostname `spellbook-ag4.pages.dev`. Add the public **TURNSTILE_SITE_KEY** as a Pages environment variable and **TURNSTILE_SECRET** as a Pages secret.
2. Create a GitHub App installation token mechanism or a repo-scoped fine-grained token authorized **only** to create issues in `Jamula/Spellbook`. Store it solely as a Cloudflare Pages secret named **GITHUB_FEEDBACK_TOKEN**. Prefer a GitHub App with short-lived credentials; if using a fine-grained token, rotate/revoke it and restrict scope to this repository and Issues write. Never paste this secret in issues, code, test fixtures, or a browser setting.
3. Optionally set **FEEDBACK_ORIGIN** to the exact HTTPS origin; the default is `https://spellbook-ag4.pages.dev`. Preview domains are denied until separately authorized.
4. Confirm Cloudflare Pages is deploying the root `functions/` directory (`functions/api/feedback.js`, `functions/api/feedback-media/[key].js`, and `functions/_lib/feedback-video.js`) along with the Blazor published `wwwroot` output. A static-only deployment will not expose the endpoint, in which case the modal truthfully reports that submission is unavailable.
5. Verify with a harmless, explicitly reviewed test report from an actual browser. Check that it produces one GitHub issue and that no deck data, token, original local filename, or user identity appears in its body. Check error and retry behavior. No screenshots or videos are uploaded automatically.

## Optional Cloudflare R2 video attachment setup (#86 — owner-approved free tier)

Text-only feedback works without R2. When the `FEEDBACK_VIDEOS` R2 bucket binding is not yet provisioned in Cloudflare Pages, `GET /api/feedback` returns `videoUploadsEnabled: false`, the modal explains that video attachments are unavailable, and text-only submission continues without regression.

### Free-tier limits and zero-cost guardrails
Cloudflare R2's free tier provides:
- **10 GB-month** standard storage
- **1,000,000 Class A operations/month** (uploads/writes)
- **10,000,000 Class B operations/month** (reads/views)
- **$0 egress** fees

To keep usage well within the free tier and prevent unexpected billing:
- **Allowed formats (client + server MIME & magic-byte enforced):** `video/mp4` (`.mp4`), `video/quicktime` (`.mov`), `video/webm` (`.webm`). Image/audio ISO BMFF brands (`heic`, `avif`, `M4A `, etc.) and non-WebM EBML files are rejected.
- **Maximum clip size:** **10 MiB** (`10,485,760` bytes) per report.
- **Hard fail-closed aggregate storage budget (enforced server-side before and after every write):** `FEEDBACK_VIDEOS` enforces an **8 GiB** total byte budget (`8,589,934,592` bytes, optionally lowered via `FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES`) and **800-object** cap across all `fv-` objects — safely below R2's 10 GB free-tier allowance. Because R2 `list()` is strongly consistent after `put()`, every upload checks the budget both pre-write and post-write and deterministically rolls back (`delete()`) any excess concurrent write with HTTP `503` so concurrent uploads cannot exceed the free-tier allowance.
- **Maximum clip duration:** **60 seconds**, validated on the client via `<video preload="metadata">` and verified server-side from MP4/MOV `mvhd` and WebM `Info/Duration` container metadata.
- **Lifecycle retention (required before enabling in production):** Configure an R2 bucket lifecycle rule to automatically delete objects after **30 days** (prefix: `fv-`) so storage capacity recycles steadily alongside the hard 8 GiB server budget.
- **Billing safeguard:** Enable Cloudflare usage notifications/alerts on the R2 bucket as an additional defense-in-depth signal.

### Bucket binding steps in Cloudflare Dashboard (owner action)
1. In Cloudflare Dashboard -> **R2 Object Storage**, create a dedicated bucket (for example, `spellbook-feedback-videos`) using the **Standard** storage class.
2. Add an **Object Lifecycle Rule** on that bucket to expire/delete objects after **30 days** (prefix: `fv-`).
3. In Cloudflare Dashboard -> **Workers & Pages -> spellbook -> Settings -> Functions -> R2 bucket bindings**, bind variable name **`FEEDBACK_VIDEOS`** to `spellbook-feedback-videos` (Production; optionally Preview only if preview feedback is explicitly authorized).
4. **Retrieval URL options:**
   - **Default (zero extra DNS setup):** Leave `FEEDBACK_MEDIA_BASE_URL` unset. Issues link to `https://spellbook-ag4.pages.dev/api/feedback-media/fv-<uuid>.<ext>`, served safely by `functions/api/feedback-media/[key].js` with strict opaque-key validation, `X-Content-Type-Options: nosniff`, playback-compatible CSP (`default-src 'none'; media-src 'self'; style-src 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`), and `Range` support for direct Safari `<video>` playback.
   - **Optional custom domain:** If you attach an R2 public custom domain (e.g., `https://feedback-media.example.com`), set the Pages environment variable **`FEEDBACK_MEDIA_BASE_URL`** to that exact `https://` origin (no query/hash/credentials).
5. Trigger a Pages deployment and verify `GET /api/feedback` reports `"videoUploadsEnabled": true`, then test one short MP4/MOV clip from iPhone Safari and desktop.

## Security and privacy properties

- Native dialog; explicit public-content consent for text, plus a separate explicit public-sharing consent checkbox whenever a video is attached.
- No stored decks, card-scan photos/videos, local filenames, logs, or browser telemetry are included automatically. The client strips the user's local filename before uploading and the server stores only opaque `fv-<uuid>.<ext>` keys.
- Strict category/length/content-type, streaming byte cap (32 KiB JSON / 10 MiB + 64 KiB multipart), MIME, magic-byte, duration, and same-origin checks.
- Each submission requires a one-time server-verified Cloudflare Turnstile token with the expected hostname and action **before** any R2 object write or GitHub API call.
- When GitHub definitively rejects issue creation (a non-`201` HTTP response), the server performs best-effort deletion of the newly uploaded R2 object so orphaned videos are not left behind. When GitHub returns HTTP `201` with an unreadable response body or when the network connection drops ambiguously after submission, the server returns HTTP `502` (never claiming false success) and deliberately retains the R2 object until bucket lifecycle expiry so an already-created public issue does not link to a permanent 404.
- Issues are posted to a single hardcoded repository (`Jamula/Spellbook`), never to a caller-provided path.
- GitHub auth and R2 bindings are accessed only server-side; failures return generic/actionable errors without leaking credentials or losing user-entered text.

## Tests

- Worker & R2 boundary tests: `node --test tests/feedback-worker.test.mjs`
- Privacy & bootstrap boundary tests: `node --test scripts/privacy.test.cjs`
- C# MSTest/bUnit modal and policy tests: `dotnet test --project Spellbook.Tests/Spellbook.Tests.csproj -c Release` (enforcing >=97% line and >=90% branch coverage via `CoverageChecker --require-branch`).

**Do not close #38 or #86 until the live endpoint and `FEEDBACK_VIDEOS` R2 binding are configured, end-to-end issue + video attachment creation succeeds, and the iPhone Safari modal receives physical device verification.**
