# Spellbook · Magic Deck Lab

A **local-first .NET 10 Blazor WebAssembly** app for Magic: The Gathering deck management. Designed to run in mobile Safari and desktop browsers, with **no required paid services**.

## Features
- Create, rename and delete decks; choose a format, including casual and Two-Headed Giant.
- Add cards by name; adjust quantities.
- Autosave deck data in browser `localStorage`.
- Import and export complete collections as JSON files.
- Select photos and videos for local card recognition and editable review; use Scryfall to verify names. Media is not uploaded by the scanner.
- Responsive mobile layout, list and visual card modes, mana symbols, and web app manifest.

## Run locally

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
dotnet restore Spellbook/Spellbook.csproj
dotnet run --project Spellbook/Spellbook.csproj
```

Use the URL shown in the terminal. To publish static assets for Cloudflare Pages:

```bash
dotnet publish Spellbook/Spellbook.csproj -c Release -o publish
```

The deployable static site is `publish/wwwroot`. Cloudflare Pages builds can run in CI where .NET 10 is installed, or you can upload the published directory as an artifact.

### Optional local Aspire dashboard

For local development only, publish the static app and start the Aspire AppHost:

```bash
dotnet publish Spellbook/Spellbook.csproj -c Release -o publish
dotnet run --project Spellbook.AppHost/Spellbook.AppHost.csproj
```

The .NET 10 SDK and the Aspire CLI are required; the SDK can acquire the pinned
CLI when needed. Aspire may prompt to trust a local development certificate.
Open the dashboard login URL printed by the AppHost, then open the `spellbook`
resource endpoint. Republish after changing the app. The local host serves the
published static site but does **not** implement Cloudflare Pages Functions;
account, feedback, and other API-dependent features require their normal backend.
It is not a production deployment configuration.

The local host sends an OpenTelemetry count and a generic span for each static
request to the local Aspire dashboard. It does not instrument the WebAssembly
client or collect request paths, query strings, deck data, identities, or media.
The host rejects non-loopback OTLP endpoints; ordinary app runs and production
do not use this host or export this telemetry. Keep dashboard access private.
The dashboard and orchestration run locally without a paid service.

To check the local host's serving, telemetry and endpoint restrictions:

```bash
dotnet build Spellbook.AppHost/Spellbook.AppHost.csproj -c Release
node --test tests/devhost.test.mjs
```

The CI iPhone WebKit smoke job uses Playwright against the published app.
Seeded browser-test limitations are tracked in [#152](https://github.com/Jamula/Spellbook/issues/152);
physical iPhone Safari acceptance remains separate.

## Tests and code coverage

Run the component workflow, persistence, import validation, export, and card-count tests with:

```bash
dotnet test --project Spellbook.Tests/Spellbook.Tests.csproj -c Release --results-directory coverage --coverage --coverage-output-format cobertura --coverage-output coverage.cobertura.xml --coverage-settings coverage.runsettings --report-trx --report-trx-filename tests.trx
cp coverage/coverage.cobertura.xml coverage.cobertura.xml
dotnet run --project .github/scripts/CoverageChecker/CoverageChecker.csproj -c Release -- coverage.cobertura.xml --require-branch
```

Use a fresh `coverage` directory for each run. Coverage measures the application assembly, including UI code; test code and generated build files are excluded. Component tests exercise deck/card editing, restoration, import/export and media workflows using a fake browser storage boundary. They do not measure JavaScript or replace browser testing.

GitHub Actions runs the tests, enforces at least 97% application line coverage and 90% application branch coverage fail-closed, saves a downloadable Cobertura report, and uploads it directly to GitHub's built-in coverage service. No separate service, secret, or paid API is required. Fork PRs run tests and retain the report without requesting write access to the base repository. The `Test coverage` check is required in the default-branch ruleset alongside the build, mobile browser, release-readiness, policy and CodeQL checks. Coverage on `main` establishes the baseline after merge.

## Cost & privacy safeguards
- No Azure resources, paid APIs, or external services are required.
- Typing at least two characters in the new-card field can automatically send search text to Scryfall after a 350 ms pause. New cards can still be entered manually offline. Saving a changed existing card name requires an exact Scryfall lookup; scanned names are looked up when you choose verification. Lookups send the name or search text, not saved decks or media.
- After one successful HTTPS load, the versioned service worker keeps the app shell available offline. Network-backed card lookup and account features still need connectivity, while manual deck/card editing continues locally. Data exists **only in the current browser** unless exported. Clearing browser data or the app's installed storage can erase it. **Export backups regularly.**
- JSON imports are merged as new decks; duplicate names are allowed.
- Card media remains on your device; the picker does not send files anywhere.
- The app is deployed at [Spellbook](https://spellbook-ag4.pages.dev/). Physical iPhone installation and offline acceptance are tracked in [#4](https://github.com/Jamula/Spellbook/issues/4).

## Roadmap and repository

See the [roadmap](https://github.com/Jamula/Spellbook/issues/1) and [open issues](https://github.com/Jamula/Spellbook/issues) for current delivery scope, acceptance gates and dependencies. Authentication and private-storage foundations are implemented, but live account configuration and cross-device acceptance remain gated on [#29](https://github.com/Jamula/Spellbook/issues/29) and [#30](https://github.com/Jamula/Spellbook/issues/30). The private-storage panel supports listing, migration, recovery and export; a usable account-backed deck editor/create/delete flow is still tracked in [#151](https://github.com/Jamula/Spellbook/issues/151). Guest deck editing remains browser-local; no account sync is enabled in the reviewed live configuration.

## Settings-based JSON backups and cloud-file folders

Open **Settings > Deck backup and restore** to export, share, import, or recover complete deck collections. Deck backup and restore controls live in Settings rather than the deck editor.

- **Export filename format:** Every downloaded or shared JSON backup is named `yyyy-MM-dd-<user>-decks-<appversion>-<uniqueid>.json`:
  - `yyyy-MM-dd` is the user's local calendar date at export time.
  - `<user>` is a sanitized account handle when sign-in ([#29](https://github.com/Jamula/Spellbook/issues/29)) is configured and active. In guest mode—or if an identifier is missing, unusable, or looks like an email address or access token—it falls back to `local`.
  - `<appversion>` is the compiled app version (with any `+` build metadata stripped), falling back to `unknown` if unavailable.
  - `<uniqueid>` is a 32-character lowercase hexadecimal identifier that prevents otherwise-identical exports on the same day from sharing a suggested filename.
  - Only filesystem-safe ASCII characters (`A-Z`, `a-z`, `0-9`, `-`, `_`, `.`) are emitted.
- **Backward compatibility:** Importing legacy `spellbook-decks.json` and any other valid Spellbook JSON backup continues to work without data loss. The filename is informational metadata, not a trust or validation boundary; every import validates the JSON structure and appends imported decks as new entries without overwriting existing decks.
- **Native cloud-file providers ($0 cost, user-controlled):** On iPhone Safari and supported devices, **Export JSON backup**, **Share JSON backup** (using the OS Share Sheet when supported, falling back to browser download), and the native **Import JSON backup** file picker can save to or open from user-configured Files locations such as **iCloud Drive**, **OneDrive**, or **Google Drive**. This is strictly user-directed local file access—Spellbook does not embed OAuth credentials, connect to cloud provider APIs, incur cloud costs, or perform automatic sync. Account-backed cloud storage remains gated on [#29](https://github.com/Jamula/Spellbook/issues/29) and [#30](https://github.com/Jamula/Spellbook/issues/30).
- **Damaged storage recovery:** If saved browser data becomes unreadable, Spellbook refuses to overwrite it silently and directs you to Settings to download the raw saved data and explicitly confirm before restoring a validated JSON backup.
- **Local save safety:** Autosave validates the same deck/card rules as JSON restore before writing: up to 500 decks, 1,000 distinct entries per deck, 200 characters per card name, quantities of 1-250, and 10,000,000 UTF-8 bytes per collection. Invalid edits leave the last saved collection intact; manual Add keeps your input for correction or retry and rejects combined quantities above 250 rather than truncating them. Guest decks do not have the smaller cloud per-deck size cap. Browser storage does not sync across devices.

## Deck-list text and CSV interchange

Open **Settings > Import > Deck-list import and export**. Paste an export or choose a `.txt`/`.csv` file, give the new deck a name, and select **Review deck list**. Check every card name, quantity, and zone, acknowledge the review, then import. This creates a new deck and leaves existing decks intact. There is no account connection, URL scraping, automatic card-name lookup, or remote upload.

Supported interchange formats:

- Plain text: `4 Lightning Bolt`, `1x Sol Ring`, optional `(SET) collector-number` printing suffixes, and headings `Mainboard`, `Sideboard`, `Commander`, `Maybeboard` (optional colon/brackets). `SB: 2 Negate` is also accepted. Split card names such as `Fire // Ice` are preserved.
- Archidekt-style text: `1x Sol Ring (CMM) 410 [Mainboard]`. Recognized board tags set the zone. Custom categories such as `[Ramp]` are omitted with a review warning.
- Comma-delimited CSV: `Quantity,Name,Board`, with aliases `Count`/`Qty`, `Card Name`/`Card`, and `Section`/`Categories`/`Category`. Quoted names containing commas or quotes are supported. A `Commander` column of `true` or `1` marks the command zone. Unknown categories default to Main with a warning; conflicting board categories are rejected.

Quantities must be 1–250; duplicate names in the same zone are combined with a review warning only when their total remains within that limit. The same card can be present in different zones. Lists are limited to 1,000 distinct entries and files to 2 MB. Invalid input is rejected without saving a partial deck. Names are only syntax-checked: Spellbook cannot confirm that a name is a real Magic card, so review is required.

**Export deck TXT/CSV** downloads the selected deck in normalized common interchange syntax. Select a matching text or CSV import option at the destination and review it there; site-specific custom CSV schemas may need column mapping. Quantities and supported zones round-trip through Spellbook. Card printings, foil choices, prices, custom tags/categories, and deck metadata are not included. Custom zones or unsafe names are rejected on deck-list export; use **Export JSON** for lossless Spellbook collection backups.

The small representative examples in [`samples/decklists`](samples/decklists) cover Moxfield-style text, Archidekt-style text/CSV, and an illustrative Scryfall-style quantity/name list. They are not downloads from an account. Automated tests import each example and round-trip names, quantities, and zones within Spellbook; they do not prove compatibility with the destination sites.

Scryfall deck-builder paste/import compatibility, including section headings, has **not been verified**. On 2026-12-05 a public deck's **Download Text** produced quantity/name lines and `// Commander` and `// Outside the Game` headings; the latter is unsupported by Spellbook, so cards in it must be moved or removed before import. An attempt to open the deck builder redirected to sign-in and encountered a security verification page, so no paste into the editor was tested. Scryfall's [deck limits](https://scryfall.com/docs/faqs/about-scryfall-deck-limits-15) include 99 copies per entry, less than Spellbook's limit of 250. No documented, permitted public deck URL interface or complete policy review has been established for this feature. Spellbook does not access Scryfall accounts or deck URLs, scrape pages, or sync decks. Use the local text fallback and keep a JSON backup; verify any transferred list in the destination.

## Deck statistics and local card details

Deck statistics run locally and recompute when you edit the selected deck. Open
**Review local card details** to enter printed mana values, type lines and card
colors (`WUBRG`, or `C` for colorless), and explicitly review draw/ramp/removal
roles. Counts are weighted by quantity and include only the `Main` section;
other sections are reported separately. Multicolor cards contribute to every
listed color. The curve excludes known lands and groups mana values of 7 or
more; fractional values round down. A blank detail is unknown, not zero. Split/multiface type lines remain
unknown because a single combined type line cannot establish which face is played. Role
counts are user-confirmed labels, can overlap, and do not prove a card's rules
behavior. Advice explains its basis and is for playtesting, not legality rulings.

Optional card details survive local storage and JSON export/import. Legacy
backups still load; malformed detail values are rejected through the existing
backup-recovery flow without overwriting saved data. The statistics calculation makes no network calls. Scryfall lookups can prefill known card metadata; roles still require user review.
