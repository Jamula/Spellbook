// Consent-gated GA4 analytics loader (#22).
// Strictly zero vendor scripts or network requests run before explicit v2 opt-in,
// a valid configured GA4 Measurement ID, and confirmation that stream Enhanced Measurement
// is disabled. Microsoft Clarity remains omitted.
window.spellbookPrivacy = (() => {
  const key = 'spellbook.privacy.v2';
  const allowed = new Set(['page_view', 'deck_created', 'card_added', 'backup_exported', 'feedback_opened']);
  const ga4Pattern = /^G-[A-Z0-9]{6,20}$/;

  let measurementId = null;
  let choice = { usage: false, recordings: false, decided: false };
  let unsavedChoice = false;
  let ga4Active = false;
  let loadedId = null;
  let loadingId = null;
  let pendingLoad = null;
  let pendingResolve = null;
  let pendingTimer = null;
  let loadGeneration = 0;
  let consentVersion = 0;
  let previouslyDisabled = false;
  let nextSubscriptionId = 1;
  const subscribers = new Map();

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

  function safeCookieFlags() {
    try {
      if (typeof window !== 'undefined' && window.location && window.location.protocol === 'https:') {
        return 'SameSite=Lax;Secure';
      }
    } catch { /* Fall back to SameSite=Lax when location protocol is unavailable. */ }
    return 'SameSite=Lax';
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

  function syncFromStorage() {
    const prevUsage = choice.usage;
    const prevDecided = choice.decided;
    readFromStorage();
    if (choice.usage !== prevUsage || choice.decided !== prevDecided) {
      consentVersion++;
    }
    if (!choice.usage && (ga4Active || loadedId !== null || loadingId !== null)) {
      disableGa4();
    }
  }

  function notifySubscribers() {
    if (subscribers.size === 0) return;
    const state = snapshot();
    for (const ref of subscribers.values()) {
      try {
        if (ref && typeof ref.invokeMethodAsync === 'function') {
          Promise.resolve(ref.invokeMethodAsync('OnConsentStateChanged', state)).catch(() => {});
        }
      } catch { /* Ignore disposed .NET object references. */ }
    }
  }

  function subscribe(dotNetRef) {
    if (!dotNetRef || typeof dotNetRef.invokeMethodAsync !== 'function') return 0;
    const id = nextSubscriptionId++;
    subscribers.set(id, dotNetRef);
    return id;
  }

  function unsubscribe(id) {
    subscribers.delete(id);
  }

  function clearPendingLoad(result) {
    if (pendingTimer !== null) {
      try { clearTimeout(pendingTimer); } catch { /* Ignore missing timer cleanup. */ }
      pendingTimer = null;
    }
    const resolve = pendingResolve;
    pendingResolve = null;
    pendingLoad = null;
    loadingId = null;
    if (typeof resolve === 'function') resolve(result);
  }

  function clearGaCookies() {
    try {
      if (typeof document === 'undefined' || typeof document.cookie !== 'string') return;
      const names = document.cookie
        .split(';')
        .map(part => part.split('=')[0].trim())
        .filter(name => /^(_ga(_|$)|_gid$|_gat)/.test(name));
      const domains = [];
      let hostname = '';
      try {
        if (typeof window !== 'undefined' && window.location && typeof window.location.hostname === 'string') {
          hostname = window.location.hostname.trim().toLowerCase();
        }
      } catch { hostname = ''; }
      if (hostname && !/^\d+(?:\.\d+){3}$/.test(hostname) && !hostname.includes(':')) {
        const labels = hostname.split('.').filter(Boolean);
        for (let i = 0; i <= labels.length - 2; i++) {
          domains.push(labels.slice(i).join('.'));
        }
      }
      const expireBase = 'Max-Age=0; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; SameSite=Lax';
      for (const name of names) {
        // Expire host-only cookie (matches cookie_domain: 'none').
        document.cookie = `${name}=; ${expireBase}`;
        // Also expire any domain-scoped cookies on current and ancestor domains.
        for (const domain of domains) {
          document.cookie = `${name}=; ${expireBase}; domain=${domain}`;
          document.cookie = `${name}=; ${expireBase}; domain=.${domain}`;
        }
      }
    } catch { /* Ignore cookie restrictions in sandboxed environments. */ }
  }

  function disableGa4(clearCookies = false) {
    loadGeneration++;
    const wasLoaded = ga4Active || loadedId !== null || loadingId !== null;
    const idToDisable = loadedId || loadingId || measurementId;
    ga4Active = false;
    loadedId = null;
    clearPendingLoad(false);
    if (idToDisable) {
      try { window[`ga-disable-${idToDisable}`] = true; } catch { /* Ignore immutable window properties. */ }
    }
    if (!wasLoaded && !clearCookies) return;
    previouslyDisabled = true;
    if (wasLoaded) {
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
    }
    clearGaCookies();
  }

  function enableGa4() {
    if (!measurementId || !choice.usage) {
      disableGa4();
      return Promise.resolve(false);
    }
    if (ga4Active && loadedId === measurementId) return Promise.resolve(true);
    if (pendingLoad && loadingId === measurementId) return pendingLoad;
    if ((loadedId && loadedId !== measurementId) || (loadingId && loadingId !== measurementId)) {
      disableGa4();
    }

    try {
      if (typeof document === 'undefined' || typeof document.createElement !== 'function') {
        ga4Active = false;
        return Promise.resolve(false);
      }
      const host = document.head || document.documentElement;
      if (!host || typeof host.appendChild !== 'function') {
        ga4Active = false;
        return Promise.resolve(false);
      }

      const targetId = measurementId;
      const generation = ++loadGeneration;
      const safeLocation = safePageLocation();
      window[`ga-disable-${targetId}`] = false;
      window.dataLayer = Array.isArray(window.dataLayer) ? window.dataLayer : [];
      window.gtag = function gtag() { window.dataLayer.push(arguments); };
      window.gtag('consent', 'default', {
        analytics_storage: 'granted',
        ad_storage: 'denied',
        ad_user_data: 'denied',
        ad_personalization: 'denied'
      });
      if (previouslyDisabled) {
        // Restore analytics consent on an already-executed Google tag in the same session
        // after a prior revocation sent consent update denied, keeping ad storage denied.
        window.gtag('consent', 'update', {
          analytics_storage: 'granted',
          ad_storage: 'denied',
          ad_user_data: 'denied',
          ad_personalization: 'denied'
        });
      }
      // Lock down gtag-level defaults so raw deck URLs, document.referrer, or enhanced
      // conversions cannot be populated automatically.
      window.gtag('set', {
        page_location: safeLocation,
        page_title: 'Spellbook',
        page_referrer: '',
        allow_google_signals: false,
        allow_ad_personalization_signals: false,
        allow_enhanced_conversions: false
      });
      window.gtag('js', new Date());
      window.gtag('config', targetId, {
        send_page_view: false,
        anonymize_ip: true,
        allow_google_signals: false,
        allow_ad_personalization_signals: false,
        allow_enhanced_conversions: false,
        cookie_domain: 'none',
        cookie_flags: safeCookieFlags(),
        page_location: safeLocation,
        page_title: 'Spellbook',
        page_referrer: ''
      });

      const script = document.createElement('script');
      script.async = true;
      script.referrerPolicy = 'no-referrer';
      script.src = `https://www.googletagmanager.com/gtag/js?id=${encodeURIComponent(targetId)}`;
      if (typeof script.setAttribute === 'function') {
        script.setAttribute('data-spellbook-ga4', targetId);
      }

      loadingId = targetId;
      pendingLoad = new Promise(resolve => {
        pendingResolve = resolve;
        script.onload = () => {
          // Ignore callbacks from cancelled/superseded loads so a late onload never disables a newer loader.
          if (generation !== loadGeneration) return;
          syncFromStorage();
          if (generation !== loadGeneration || !choice.usage || measurementId !== targetId) {
            disableGa4();
            return;
          }
          loadedId = targetId;
          ga4Active = true;
          clearPendingLoad(true);
        };
        script.onerror = () => {
          if (generation !== loadGeneration) return;
          disableGa4();
          notifySubscribers();
        };
        if (typeof setTimeout === 'function') {
          pendingTimer = setTimeout(() => {
            if (generation !== loadGeneration) return;
            disableGa4();
            notifySubscribers();
          }, 10000);
        }
        host.appendChild(script);
      });
      return pendingLoad;
    } catch {
      disableGa4();
      return Promise.resolve(false);
    }
  }

  async function configure(rawMeasurementId, enhancedMeasurementDisabledConfirmed) {
    const nextId = enhancedMeasurementDisabledConfirmed === true
      ? normalizeMeasurementId(rawMeasurementId)
      : null;
    if (nextId !== measurementId) {
      if (ga4Active || loadedId || loadingId) disableGa4();
      measurementId = nextId;
    }
    syncFromStorage();
    if (measurementId && choice.usage) {
      await enableGa4();
    } else if (ga4Active || loadedId || loadingId) {
      disableGa4();
    }
    return snapshot();
  }

  function read() {
    syncFromStorage();
    return snapshot();
  }

  async function setConsent(usage, _recordings) {
    const opVersion = ++consentVersion;
    const allowUsage = usage === true;
    let hadUsageConsent = choice.usage === true;
    if (!allowUsage) {
      syncFromStorage();
      hadUsageConsent ||= choice.usage === true;
    }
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
        const enabled = await enableGa4();
        if (opVersion !== consentVersion) return false;
        if (!enabled && choice.usage) {
          // Loader failed offline or was blocked; revert to undecided so UI stays accurate and retries remain possible.
          choice = { usage: false, recordings: false, decided: false };
          try { localStorage.setItem(key, JSON.stringify(choice)); } catch { /* Ignore fallback storage error. */ }
        }
        return enabled;
      }
      disableGa4(hadUsageConsent);
      return true;
    } catch {
      if (opVersion !== consentVersion) return false;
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
    consentVersion++;
    let hadUsageConsent = choice.usage === true;
    syncFromStorage();
    hadUsageConsent ||= choice.usage === true;
    choice = { usage: false, recordings: false, decided: true };
    disableGa4(hadUsageConsent);
    try {
      localStorage.setItem(key, JSON.stringify(choice));
      unsavedChoice = false;
      return true;
    } catch {
      unsavedChoice = true;
      return false;
    }
  }

  function track(name, ...extra) {
    // Reject disallowed event names and any caller-supplied payload fields. Never queue events.
    if (typeof name !== 'string' || !allowed.has(name) || extra.length > 0) return false;
    // Re-read shared storage before sending so cross-tab revocation or storage clearing stops tracking immediately.
    syncFromStorage();
    if (!measurementId || !choice.usage || !ga4Active || typeof window.gtag !== 'function') return false;
    try {
      window.gtag('event', name, {
        send_to: measurementId,
        page_location: safePageLocation(),
        page_title: 'Spellbook',
        page_referrer: ''
      });
      return true;
    } catch {
      return false;
    }
  }

  // Propagate consent revocation or storage clearing immediately across open tabs.
  if (typeof window !== 'undefined' && typeof window.addEventListener === 'function') {
    try {
      window.addEventListener('storage', event => {
        if (event && event.key !== null && event.key !== key) return;
        syncFromStorage();
        notifySubscribers();
      });
    } catch { /* Ignore listener restrictions in non-standard hosts. */ }
  }

  return Object.freeze({ configure, read, setConsent, revoke, track, subscribe, unsubscribe });
})();
