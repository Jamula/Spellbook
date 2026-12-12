# Consent-gated GA4 analytics and privacy (#22, roadmap #1)

Spellbook implements a **consent-gated GA4 analytics service and loader** that stays **completely inactive by default** unless a valid public GA4 Measurement ID is configured in deployment settings **and** the user explicitly opts in under consent version `v2` (`spellbook.privacy.v2`). **Microsoft Clarity remains omitted** unless explicitly approved after real iPhone Safari masking verification.

## Privacy and consent guarantees

- **Zero third-party scripts or network requests before opt-in**: `Spellbook/wwwroot/index.html` contains zero remote scripts, tracking pixels, or speculative `preconnect`/`dns-prefetch` links. `Spellbook/wwwroot/js/privacy.js` makes zero DOM or network calls until both a valid GA4 Measurement ID (`^G-[A-Z0-9]{6,20}$`) is configured and explicit `v2` opt-in is saved.
- **Consent version isolation (`spellbook.privacy.v2`)**: Stored choices from the `v1` groundwork key (`spellbook.privacy.v1`) are ignored and cannot authorize tracking.
- **Disabled when unconfigured or unverified**: `Spellbook/wwwroot/appsettings.json` ships with `"Analytics": { "Ga4MeasurementId": "", "EnhancedMeasurementDisabledConfirmed": false }`. GA4 remains inactive unless **both** a valid Measurement ID (`^G-[A-Z0-9]{6,20}$`) is supplied **and** `EnhancedMeasurementDisabledConfirmed` is `true` (confirming that automatic Enhanced Measurement — especially outbound click tracking on Scryfall card links — has been disabled on the GA4 web stream). Even forged `v2` storage cannot trigger a script load or network request when unconfigured or unconfirmed.
- **Explicit opt-in, persistent refusal, and one-click cross-tab revocation**:
  - In **Settings → Privacy and analytics** (`PrivacyControls.razor`), users see clear disclosure of allowed events and IP/network metadata, can opt in when GA4 is configured, or click **Reject optional analytics / revoke consent** at any time.
  - When GA4 is configured and the user has not yet decided, an unobtrusive notice (`PrivacyNoticeBanner.razor`) lets them allow usage counts, keep analytics off permanently, or open Privacy settings.
  - Revocation immediately sets `window['ga-disable-<id>'] = true`, sends Google Consent Mode `consent update` with all storage denied, removes the injected `<script data-spellbook-ga4>` element, clears `window.dataLayer` and `window.gtag`, expires host-only and domain-scoped GA cookies (`_ga`, `_ga_*`, `_gid`, `_gat*`) even when the deployment is temporarily unconfigured, persists refusal locally, propagates immediately across open tabs (via `storage` events and storage re-verification before every `track()`), and blocks subsequent events.
- **Strict GA4 app-event allowlist, built-in lifecycle disclosure, and zero payload boundary**: Spellbook sends only five allowlisted app events (`page_view`, `deck_created`, `card_added`, `backup_exported`, `feedback_opened`) with zero caller-supplied payload properties (and emits one sanitized `page_view` on a first-time off-to-on opt-in transition without replaying pre-consent views). Both C# (`AnalyticsEventAllowlist` / `AnalyticsConsentService`) and JS (`privacy.js`) drop disallowed event names and reject any payload fields (no card names, deck text, IDs, user data, JSON, uploaded media, or screenshots). GA4 is configured in Basic Consent Mode with `send_page_view: false`, `anonymize_ip: true`, `allow_google_signals: false`, `allow_ad_personalization_signals: false`, `allow_enhanced_conversions: false`, host-only cookies (`cookie_domain: 'none'`), a `no-referrer` policy for the consent-gated loader request, root-only `page_location` (`<origin>/`), and cleared `page_referrer: ''` (preventing `/deck/<guid>` leakage via `document.referrer`). Note that once `gtag.js` loads, GA4 automatically emits its standard built-in session lifecycle events (`first_visit`, `session_start`, `user_engagement` — see https://support.google.com/analytics/answer/9234069) independently of Enhanced Measurement; live activation remains blocked by default until the owner explicitly confirms both stream Enhanced Measurement deactivation and acceptance of GA4's built-in lifecycle events.
- **Confirmed loader activation, same-session re-opt-in, and cross-tab UI sync**: `privacy.js` awaits `script.onload` before marking GA4 active (cleaning up and reverting consent on offline/ad-blocked `onerror` so retries remain possible), sends a granted `consent update` (keeping ad storage denied) when re-opting in after same-session revocation, and pushes cross-tab `storage` updates back to `AnalyticsConsentService` so `PrivacyControls` and `PrivacyNoticeBanner` stay synchronized.
- **Fail-closed error handling**: Blocked or corrupt `localStorage`, missing DOM, ad blockers, or JS interop errors fail closed without breaking decks or settings.
- **Microsoft Clarity omitted**: Clarity controls remain disabled and no Clarity loader or ID exists in this release.

## Deployment configuration (remaining live activation step)

No GA4 Measurement ID is committed to source control or configured by default. To activate optional GA4 in a specific deployment after owner approval:

1. Confirm owner acceptance of GA4's built-in automatically collected lifecycle events (`first_visit`, `session_start`, `user_engagement`), and in the GA4 Admin web data stream disable **Enhanced Measurement** (specifically outbound clicks, page changes, scrolls, site search, form interactions, video engagement, and file downloads) so the vendor cannot emit unallowlisted events containing Scryfall card link URLs.
2. Provide the public GA4 Measurement ID (`G-…`) and set `"EnhancedMeasurementDisabledConfirmed": true` in the deployed `wwwroot/appsettings.json` under `Analytics` (never commit secrets or enable paid services/ads).
3. Verify live GA4 payloads (including automatically collected network metadata, cleared `page_referrer`, host-only cookies, and absence of outbound click events), cross-tab revocation/cookie clearing, ad-blocker/offline resilience, and SPA navigation on the preview deployment before enabling in production.
4. Keep Microsoft Clarity omitted unless the owner separately approves Clarity's ConsentV2 denied-mode behavior, supplies a public Clarity project ID, and verifies sensitive-region masking on real iPhone Safari recordings.

Do not close #22 until live GA4 Measurement ID configuration and post-deploy verification are complete (or Clarity decision is finalized).

## References

- Google basic vs. advanced consent: https://developers.google.com/tag-platform/security/concepts/consent-mode#basic-vs-advanced
- Google consent setup guide: https://developers.google.com/tag-platform/security/guides/consent
- Clarity consent mode (omitted): https://learn.microsoft.com/en-us/clarity/setup-and-installation/consent-mode
- Clarity ConsentV2 API (omitted): https://learn.microsoft.com/en-us/clarity/setup-and-installation/clarity-consent-api-v2
