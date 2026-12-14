# Deploy Spellbook to Cloudflare Pages (free-first)

Spellbook is a **static .NET 10 Blazor WebAssembly** app. No server process or database is needed for core guest deck editing. Optional feedback and account features use Pages Functions; private account storage additionally requires owner-configured D1. After a successful HTTPS load, its service worker caches the versioned Blazor app shell so a previously visited installation can reload offline; deck edits remain in browser `localStorage`. Network-backed card lookup and account features still require connectivity. Hosting must remain on a free tier, with paid features disabled unless the owner explicitly approves them.

## Build locally or in GitHub Actions

```sh
dotnet restore Spellbook/Spellbook.csproj --locked-mode
dotnet publish Spellbook/Spellbook.csproj -c Release --no-restore -o publish
```

The deployable files are under `publish/wwwroot`. The GitHub Actions **Build Spellbook** workflow produces `spellbook-site`, containing a ZIP of those exact files plus integrity metadata. See [releases.md](releases.md) for extraction and production controls.

## Existing Pages build configuration

The existing Git-connected `spellbook` project uses the following build command, updated 2026-11-24 to resolve #101. Read the exact SDK from `global.json` and restore in locked mode:

```sh
sdk_version=$(python3 -c 'import json; print(json.load(open("global.json"))["sdk"]["version"])') &&
curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh &&
bash /tmp/dotnet-install.sh --version "$sdk_version" --install-dir /tmp/dotnet &&
/tmp/dotnet/dotnet --version &&
/tmp/dotnet/dotnet restore Spellbook/Spellbook.csproj --locked-mode &&
/tmp/dotnet/dotnet publish Spellbook/Spellbook.csproj -c Release --no-restore -o publish
```

Output directory remains `publish/wwwroot`. This records the build configuration used to resolve #101, not proof of the current production settings. Preserve previews and follow the owner-reviewed production transition in [releases.md](releases.md). Do not substitute a floating SDK channel; update SDK and generated lockfiles together. Do not create another project.

## Create a free Pages project (new installations only)

1. In Cloudflare Dashboard, go to **Workers & Pages** and create a **Pages / Direct Upload** project named `spellbook` if the name is available. Verify the free-plan terms for your account before proceeding.
2. Do **not** enable paid Workers, R2, D1, Azure, or AI APIs. Do not attach payment methods specifically for this app.
3. Authenticate Wrangler in a trusted developer environment (never commit access tokens):

```sh
npx wrangler login
npx wrangler pages deploy publish/wwwroot --project-name spellbook
```

Cloudflare should return a `*.pages.dev` deployment address. Project setup and deployment have **not** been performed by this document.

## Optional automated deployment

The existing project uses Git integration for previews. The owner-reviewed
activation plan in [releases.md](releases.md) supersedes automatic main-to-production
deployment; do not add another production job or retain a competing Git path.

The existing candidate and promotion workflows already implement this route. With explicit owner authorization, configure `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ACCOUNT_ID` in the protected GitHub **production environment** as described in [releases.md](releases.md). Promote only the immutable, verified release ZIP containing both `site/` and its matching `functions/`; do not rebuild or upload repository HEAD as production. Verify the public release manifest and complete the observed rollback drill under #31. Never put secrets in a Blazor client app, repository or issue.

## Verify on an iPhone

1. Open the HTTPS `*.pages.dev` URL in Safari.
2. Create a deck, add and adjust a card, reload the page and confirm it persists.
3. Export JSON to Files and import it again.
4. Select synthetic photos/video for local card recognition and editable review; verify names explicitly and confirm cancellation/recovery. The scanner does not upload media.
5. Add the web app to the Home Screen and test launching it.
6. Disconnect the network, relaunch the installed app, add or edit a disposable deck, reload, and confirm the local changes survive.
7. Check that no external images/videos or deck data are uploaded during ordinary editing.

**Data caution:** Decks live in the current browser's localStorage. They are not automatically synchronized to another device, and clearing Safari site data can erase them. Export backups regularly.

## References

- Cloudflare Pages direct upload: https://developers.cloudflare.com/pages/how-to/use-direct-upload-with-continuous-integration/
- GitHub Actions: `.github/workflows/build.yml`
- Tracking: #4 (deployment), #12 (GitHub merge security checks)
