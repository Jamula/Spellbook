# Physical-device acceptance checklist
Tracking #4, #17, #31, #37, #79. Record actual app version, date, device/iOS/Safari version, network and pass/fail evidence. Use disposable test decks and non-sensitive test media. A simulator is not physical-device acceptance.

| Check | Procedure | Pass condition |
| --- | --- | --- |
| Direct and branded URLs | Open https://spellbook-ag4.pages.dev/, https://s.jamula.net/spellbook and https://s.jamula.com/spellbook in desktop and iPhone Safari | Correct app, valid HTTPS, no warning/interstitial |
| Install | Safari Share > Add to Home Screen; launch icon | Correct icon/name and standalone view |
| Persistence | Create test deck, add a card, edit quantity; quit and relaunch | Same deck and quantity |
| Offline | Load the HTTPS app once and allow the service worker to activate; disconnect network, relaunch the installed app, add or edit a disposable deck, reload, and reconnect | Previously cached app shell and saved decks load; manual card entry works offline; offline edits persist across reload with no silent loss; network-backed lookup remains clearly unavailable |
| Backup (#37) | In Settings, tap Export JSON backup and Share JSON backup to save to Files (iCloud Drive, OneDrive, or Google Drive if configured); tap Import JSON backup and restore both the new dated backup and a legacy `spellbook-decks.json` in an isolated test context | Native iOS file picker opens reliably; filename matches `yyyy-MM-dd-local-decks-<appversion>-<32-hex-id>.json`; deck data round-trips without overwriting unrelated decks |
| Scanner | Select short privacy-safe iPhone MOV, scan immediately, cancel, retry | Results or specific recoverable error; cancelled work does not add cards; no automatic upload |
| Feedback | Use disposable text only after credentials configured and explicit public consent | Exactly one public issue, correct URL, error preserves text |
| Release | Use existing release runbook only after protection settings verified | Tested immutable artifact promoted and prior known-good artifact restored; no bypass |

For #17, do not treat a Bitly warning page returning HTTP 200 as a successful redirect. Keep direct app URL as fallback. For #79, original clip or equivalent reviewed fixture is still required for reported failure. For #31, see docs/releases.md: do not disable automatic production deployment before protected promotion is operational. Record unresolved failures on their respective issues rather than closing on emulation alone.
