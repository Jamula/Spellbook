# Jamula branded short links

Source for a **separate** free Cloudflare Pages static site. This site is not the Spellbook Blazor application.

- Git repository: `Jamula/Spellbook` (temporary home; can split into its own repo later).
- Pages project name: `jamula-links`, output directory: `shortlinks`, build command: empty.
- Active branded URLs: `https://s.jamula.net/spellbook` and `https://s.jamula.com/spellbook` (same redirect table on `s.jamula.net` and `s.jamula.com`).
- Official zero-cost fallback: `https://spellbook-ag4.pages.dev/` (owner-approved on 2026-12-05).
- Retired legacy Bitly URLs (do not use): `https://bit.ly/sp3llbook`, `https://bit.ly/4iLdcq5`.
- Redirects configured in [`_redirects`](./_redirects); additions need a GitHub issue/PR.

## Deployment and verification status

[Issue #17](https://github.com/Jamula/Spellbook/issues/17) records the owner's choice to replace Bitly custom-domain hosting with this free Pages site. Its original Bitly-DNS title predates that decision.

On 2026-11-07, the issue recorded successful deployment to `jamula-links.pages.dev` and Cloudflare API confirmation that both custom domains, DNS verification and SSL validation were active. The deployment parsed one valid redirect rule. Do not recreate the project or repeat the DNS migration solely because the original issue is still open.

**Public DNS and HTTP verification completed on 2026-11-07 and re-verified on 2026-12-05.** On 2026-11-07, Google Public DNS returned `jamula-links.pages.dev.` for the CNAME records of both branded domains, and requests to `https://jamula-links.pages.dev/spellbook`, `https://s.jamula.net/spellbook`, and `https://s.jamula.com/spellbook` returned HTTP 302 with `Location: https://spellbook-ag4.pages.dev/`; following either branded link reached the app with HTTP 200. On 2026-12-05, fresh direct-host HTTP checks (no proxy) confirmed:

- `https://s.jamula.net/spellbook` -> HTTP 302 -> HTTP 200 `https://spellbook-ag4.pages.dev/`
- `https://s.jamula.com/spellbook` -> HTTP 302 -> HTTP 200 `https://spellbook-ag4.pages.dev/`
- Legacy Bitly URLs (`https://bit.ly/sp3llbook` and `https://bit.ly/4iLdcq5`) return HTTP 301 on `HEAD`, but still serve Bitly's HTTP 200 warning interstitial page on `GET` rather than redirecting to Spellbook.

**2026-12-11 re-verification:** DNS still points both branded hosts to `jamula-links.pages.dev`; all three `/spellbook` hosts returned HTTP 302 with the exact `Location: https://spellbook-ag4.pages.dev/`, and certificate-validating follow requests reached the fallback with HTTP 200 and one redirect. A desktop Microsoft Edge navigation check loaded the Spellbook document from every path.

**Fallback decision (owner-approved on 2026-12-05):** The blocked legacy Bitly URLs (`https://bit.ly/sp3llbook` and `https://bit.ly/4iLdcq5`) are **retired / do not use** due to Bitly's `GET` warning interstitial. Do not distribute, advertise, or rely on them as fallbacks. Standardize on `https://spellbook-ag4.pages.dev/` as the official zero-cost fallback alongside both active branded URLs (`https://s.jamula.net/spellbook` and `https://s.jamula.com/spellbook`). Only physical iPhone Safari acceptance of both branded URLs remains open in #17; desktop and emulated browser checks do not replace that hardware acceptance.

## Repeat the public checks

Run these checks from a network that permits the hosts when a fresh check is needed. No provider credential or paid API is needed for these public checks.

```bash
dig +short CNAME s.jamula.net
dig +short CNAME s.jamula.com
# If a CNAME answer is empty, inspect address answers before drawing conclusions.
for host in s.jamula.net s.jamula.com; do
  dig +short A "$host"
  dig +short AAAA "$host"
done

# Do not add --location: inspect the initial response from each short-link host.
for host in jamula-links.pages.dev s.jamula.net s.jamula.com; do
  curl --silent --show-error --fail --dump-header - --output /dev/null \
    "https://$host/spellbook"
done

curl --silent --show-error --fail --output /dev/null \
  --write-out 'Spellbook HTTP %{http_code}\n' https://spellbook-ag4.pages.dev/
```

Expected results:

| Check | Required result |
| --- | --- |
| Branded DNS | For the recorded external Namecheap CNAME setup, target `jamula-links.pages.dev.`; flattened or proxied DNS may instead expose A/AAAA answers (see below) |
| All three `/spellbook` responses | HTTP 302; `Location: https://spellbook-ag4.pages.dev/`; valid HTTPS without disabling certificate checks |
| Official zero-cost fallback (`https://spellbook-ag4.pages.dev/`) | HTTP 200 and the Spellbook application loads cleanly with no warning or interstitial |
| Retired legacy Bitly links (`https://bit.ly/sp3llbook`, `https://bit.ly/4iLdcq5`) | **Retired — do not use.** On 2026-12-05 both returned HTTP 301 on `HEAD` but still served Bitly's HTTP 200 warning interstitial on `GET`. Do not treat `HEAD` 301 or `GET` 200 warning responses as working redirects; use `https://spellbook-ag4.pages.dev/` instead |

An empty `dig CNAME` answer alone is not a failure. DNS flattening or proxying can return valid A/AAAA answers instead. Check those answers, the HTTPS results and the DNS provider's actual record configuration together with Pages custom-domain status. Verify the existing Pages project's assigned target before proposing any record change; do not infer a required IP address from a transient address answer.

Desktop browser verification is recorded. On a physical iPhone, open both branded `/spellbook` links (`https://s.jamula.net/spellbook` and `https://s.jamula.com/spellbook`) in Safari, confirm that Spellbook loads with no TLS or interstitial warnings, and record the dated results in #17 before closing it. Keep `https://spellbook-ag4.pages.dev/` as the documented zero-cost fallback; both legacy Bitly URLs (`https://bit.ly/sp3llbook` and `https://bit.ly/4iLdcq5`) are retired and must not be advertised or used.

## Diagnose a failed check

1. Compare the deployed Pages `/spellbook` response with the two custom-domain responses. If Pages itself fails, inspect the latest `jamula-links` deployment and its parsed `_redirects` rules before changing DNS.
2. In Pages > Custom domains, inspect **both** `s.jamula.net` and `s.jamula.com`. Confirm their current DNS and certificate status, and compare the DNS provider's configured records with any flattening/proxy behavior. A missing public CNAME with working address resolution and HTTPS does not justify replacing records. These are subdomains recorded as using external Namecheap DNS; no nameserver migration is needed.
3. If the combined DNS, HTTPS and provider-status checks establish an incorrect configuration, verify the current required CNAME in the existing Pages project first. The assigned target recorded in #17 is `jamula-links.pages.dev`. Only after verification and owner authorization, correct the `s` CNAME in the affected zone. Do not restore `cname.bitly.com` for this Pages-hosted link, create competing records, or change MX, nameservers or unrelated records.
4. Wait for DNS propagation and certificate activation, then repeat the public checks. Keep the direct app URL available throughout troubleshooting.

Changes to redirect destinations should remain focused issue-linked PRs. Verify the Pages response and both branded links after deployment; retain 302 redirects while destinations are being validated.

These are server-side 302 redirects; no application server, database or pay-per-request API is required. Cloudflare Pages limits and acceptable use apply.

References: https://developers.cloudflare.com/pages/configuration/custom-domains/ and https://developers.cloudflare.com/pages/configuration/redirects/
