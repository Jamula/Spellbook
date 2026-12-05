# External deck import contract
Tracking #32, #37, #85. Existing Settings text/CSV and JSON interchange remains the fallback. Direct service availability is not assumed.

## Provider evaluation (verified 2026-12-05)
All three candidate services were evaluated against official documentation, Terms of Service, browser CORS headers, rate limits, and Spellbook's **$0 recurring infrastructure cost** and **no-scraping / no-client-secret** constraints:

| Provider | Official public deck API | Observed browser CORS (`Origin: https://spellbook.pages.dev`) | Terms, auth & rate-limit constraints | Current Spellbook status |
| --- | --- | --- | --- | --- |
| **Moxfield** | None documented (`api2.moxfield.com` is an undocumented private API) | `OPTIONS https://api2.moxfield.com/v3/decks/all/test` → `HTTP 403 Forbidden` (`Server: cloudflare`, no `Access-Control-Allow-Origin`) | Requires Moxfield-whitelisted `User-Agent` (cannot be set by browser JS) and Cloudflare clearance; no public third-party API terms | **Disabled (fallback to TXT paste/file import)** |
| **Archidekt** | None officially documented | `OPTIONS https://archidekt.com/api/decks/1/` → `Access-Control-Allow-Origin: http://localhost:3000` (blocks third-party production browser origins) | Terms of Service (`https://archidekt.com/terms`, Sections 2–3) prohibit automated agents/scripts generating automated requests/queries | **Disabled (fallback to TXT/CSV paste/file import)** |
| **Scryfall** | Card/set/ruling/bulk API documented at `https://scryfall.com/docs/api`, but **no public deck endpoint** is documented (`GET https://api.scryfall.com/decks/{uuid}` returns `HTTP 404`) | `api.scryfall.com` sends `Access-Control-Allow-Origin: *` for documented card endpoints | Free under WotC Fan Content Policy; hard rate limits (`2/s` for search/named/collection, `10/s` other endpoints, 30s penalty on `429`); keep browser `User-Agent` and `Accept` header | **Disabled for deck fetch (fallback to TXT/CSV paste/file import)** |

**Conclusion:** No candidate service currently exposes a documented, permitted, CORS-accessible public deck fetch endpoint usable directly from a static browser app at $0 recurring cost without reverse-engineering or an approved backend proxy. Accordingly, Spellbook ships the complete provider-agnostic read-only import boundary and pre-save review pipeline with live browser fetches disabled by default and explicit paste/file fallback guidance. Enabling a live provider requires either (a) an official, documented, CORS-enabled public deck API from a provider, or (b) explicit owner approval for a free-tier proxy + written provider permission (and Phase 3 #29/#30 for any account-linked private deck access).

## Adapter design
Accept an explicitly supplied public deck URL or ID for a selected supported provider (`DeckProviderUrlParser`). Validate exact HTTPS host and path against a provider allowlist, reject credentials, unexpected ports, local/private addresses and unsupported URL shapes. Never fetch arbitrary client-supplied destinations; construct outbound provider API URLs from validated IDs and re-verify the built endpoint against `IsSafeEndpointUri` before calling `IDeckProviderTransport`. Block redirects (`3xx`), limit request time (`10s`), response size (`2 MB`), and `429` rate-limit cooldowns (`Retry-After` clamped to `1–300s`, default `30s`), and omit browser credentials (`BrowserRequestCredentials.Omit`). No authenticated scraping and zero embedded provider secrets.
Normalize provider entries (`DeckProviderNormalizer`) to the existing card name, quantity, and supported zone model (`Main`, `Sideboard`, `Commander`, `Maybeboard`). Record warnings for unknown categories/printings and combined duplicate entries, and preserve user review. Preview before writing (`ExternalDeckImport.razor` under Settings → Import); import as a new deck by default; replacing requires explicit confirmation and a recovery export. Failed requests and malformed responses must not alter saved decks.
Only use documented provider-supported endpoints and official terms. If no permitted interface is established, show the text-import fallback rather than reverse-engineering an endpoint. Private connections are deferred until #29/#30 and explicit authorization.

## Acceptance matrix
- Supported example public deck (via mocked/enabled `IDeckProviderAdapter`) produces correct sections and quantities; no saved-state write before confirmation.
- Invalid host/URL, redirect, inaccessible/private deck, timeout, 429 cooldown, malformed payload and oversized response produce actionable errors and preserve saved decks.
- Quoted commas, split cards, duplicate names across zones and unsupported categories follow existing parser behavior.
- Scryfall paste/export tested in actual deck builder with canonical Avacyn, Angel of Hope, and commander/main/sideboard examples; document date and limitations.
- Native Files picker supports user-controlled locations only; no claim of automatic cloud sync.
- Confirm $0 additional cost, rate limits, no credential leakage and desktop/iPhone accessibility before release.
