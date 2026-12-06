// Consent-gated GA4 analytics loader (#22).
// Strictly zero vendor scripts or network requests run before explicit v2 opt-in
// AND a valid configured GA4 Measurement ID. Microsoft Clarity remains omitted.
window.spellbookPrivacy = (() => {
  const key = 'spellbook.privacy.v2';
  const allowed = new Set(['page_view', 'deck_created', 'card_added', 'backup_exported', 'feedback_opened']);
  const ga4Pattern = /^G-[A-Z0-9]{6,20}$/;

  let measurementId = null;
  let choice = { usage: false, recordings: false, decided: false };
  let unsavedChoice = false;
  let ga4Active = false;
  let loadedId = null;

  function normalizeMeasurementId(raw) {
    if (typeof raw !== 'string') return null;
    const trimmed = raw.trim();
    return ga4Pattern.test(trimmed) ? trimmed : null;
  }

  function safePageLocation() {
    try {
      if (typeof window !== 'undefined' && window.location && typeof window.location.origin === 'string' && window.location.origin !== 'null') {
        return `${window.location.origin}/`;
      }
    } catch { /* Fall back to root path when location is unavailable. */ }
    return '/';
  }

  function snapshot() {
    return {
      usage: choice.usage === true,
      recordings: false,
      decided: choice.decided === true,
      configured: measurementId !== null,
      active: ga4Active === true && measurementId !== null && choice.usage === true
    };
  }

  function readFromStorage() {
    if (unsavedChoice) return;
    try {
      const saved = JSON.parse(localStorage.getItem(key));
      const usage = saved?.usage === true;
      const decided = saved?.decided === true || usage;
      choice = { usage, recordings: false, decided };
    } catch {
      choice = { usage: false, recordings: false, decided: false };
    }
  }

  function clearGaCookies() {
    if (typeof document === 'undefined' || typeof document.cookie !== 'string') return;
    try {
      const names = document.cookie
        .split(';')
        .map(part => part.split('=')[0].trim())
        .filter(name => /^(_ga(_|$)|_gid$|_gat)/.test(name));
      for (const name of names) {
        document.cookie = `${name}=; Max-Age=0; path=/; SameSite=Lax`;
      }
    } catch { /* Ignore cookie restrictions in sandboxed environments. */ }
  }

  function disableGa4() {
    const wasLoaded = ga4Active || loadedId !== null;
    const idToDisable = loadedId || measurementId;
    ga4Active = false;
    loadedId = null;
    if (idToDisable) {
      try { window[`ga-disable-${idToDisable}`] = true; } catch { /* Ignore immutable window properties. */ }
    }
    if (!wasLoaded) return;
    try {
      if (typeof window.gtag === 'function') {
        window.gtag('consent', 'update', {
          analytics_storage: 'denied',
          ad_storage: 'denied',
          ad_user_data: 'denied',
          ad_personalization: 'denied'
        });
      }
    } catch { /* Ignore vendor stub failures during revocation. */ }
    try {
      if (typeof document !== 'undefined' && typeof document.querySelectorAll === 'function') {
        for (const el of document.querySelectorAll('script[data-spellbook-ga4]')) {
          if (typeof el.remove === 'function') el.remove();
          else if (el.parentNode && typeof el.parentNode.removeChild === 'function') el.parentNode.removeChild(el);
        }
      }
    } catch { /* Ignore DOM errors during cleanup. */ }
    try {
      if (Array.isArray(window.dataLayer)) window.dataLayer.length = 0;
      window.gtag = undefined;
    } catch { /* Ignore cleanup restrictions. */ }
    clearGaCookies();
  }

  function enableGa4() {
    if (!measurementId || !choice.usage) {
      disableGa4();
      return false;
    }
    if (ga4Active && loadedId === measurementId) return true;
    if (loadedId && loadedId !== measurementId) disableGa4();

    try {
      if (typeof document === 'undefined' || typeof document.createElement !== 'function') {
        ga4Active = false;
        return false;
      }
      const host = document.head || document.documentElement;
      if (!host || typeof host.appendChild !== 'function') {
        ga4Active = false;
        return false;
      }

      window[`ga-disable-${measurementId}`] = false;
      window.dataLayer = Array.isArray(window.dataLayer) ? window.dataLayer : [];
      window.gtag = function gtag() { window.dataLayer.push(arguments); };
      window.gtag('consent', 'default', {
        analytics_storage: 'granted',
        ad_storage: 'denied',
        ad_user_data: 'denied',
        ad_personalization: 'denied'
      });
      window.gtag('js', new Date());
      window.gtag('config', measurementId, {
        send_page_view: false,
        anonymize_ip: true,
        allow_google_signals: false,
        allow_ad_personalization_signals: false,
        page_location: safePageLocation(),
        page_title: 'Spellbook'
      });

      const script = document.createElement('script');
      script.async = true;
      script.src = `https://www.googletagmanager.com/gtag/js?id=${encodeURIComponent(measurementId)}`;
      if (typeof script.setAttribute === 'function') {
        script.setAttribute('data-spellbook-ga4', measurementId);
      }
      script.onerror = () => {
        if (loadedId === measurementId) ga4Active = false;
      };
      host.appendChild(script);
      loadedId = measurementId;
      ga4Active = true;
      return true;
    } catch {
      disableGa4();
      return false;
    }
  }

  function configure(rawMeasurementId) {
    const nextId = normalizeMeasurementId(rawMeasurementId);
    if (nextId !== measurementId) {
      if (ga4Active || loadedId) disableGa4();
      measurementId = nextId;
    }
    readFromStorage();
    if (measurementId && choice.usage) {
      enableGa4();
    } else if (ga4Active) {
      disableGa4();
    }
    return snapshot();
  }

  function read() {
    readFromStorage();
    return snapshot();
  }

  function setConsent(usage, _recordings) {
    const allowUsage = usage === true;
    if (allowUsage && !measurementId) {
      choice = { usage: false, recordings: false, decided: choice.decided };
      disableGa4();
      return false;
    }

    const next = { usage: allowUsage, recordings: false, decided: true };
    try {
      localStorage.setItem(key, JSON.stringify(next));
      choice = next;
      unsavedChoice = false;
      if (allowUsage) {
        const enabled = enableGa4();
        if (!enabled) {
          choice = { usage: false, recordings: false, decided: false };
          try { localStorage.setItem(key, JSON.stringify(choice)); } catch { /* Ignore fallback storage error. */ }
        }
        return enabled;
      }
      disableGa4();
      return true;
    } catch {
      if (allowUsage) {
        // Fail closed on opt-in when preference storage cannot be persisted.
        choice = { usage: false, recordings: false, decided: false };
        disableGa4();
        return false;
      }
      // Denial/revocation still applies to this page in memory even if storage is blocked.
      choice = { usage: false, recordings: false, decided: true };
      unsavedChoice = true;
      disableGa4();
      return false;
    }
  }

  function revoke() {
    return setConsent(false, false);
  }

  function track(name, ...extra) {
    // Reject disallowed event names and any caller-supplied payload fields. Never queue events.
    if (typeof name !== 'string' || !allowed.has(name) || extra.length > 0) return false;
    if (!measurementId || !choice.usage || !ga4Active || typeof window.gtag !== 'function') return false;
    try {
      window.gtag('event', name, {
        send_to: measurementId,
        page_location: safePageLocation(),
        page_title: 'Spellbook'
      });
      return true;
    } catch {
      return false;
    }
  }

  return Object.freeze({ configure, read, setConsent, revoke, track });
})();
