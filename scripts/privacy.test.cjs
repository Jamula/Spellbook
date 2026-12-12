// Run with node --test scripts/privacy.test.cjs; isolated VM per scenario, no packages.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/js/privacy.js'), 'utf8');
const allowlistedEvents = ['page_view', 'deck_created', 'card_added', 'backup_exported', 'feedback_opened'];
const plain = (value) => JSON.parse(JSON.stringify(value));

function createFakeDom({
  initialCookies = [
    { name: '_ga', value: 'GA1.1.1', domain: '.spellbook.pages.dev' },
    { name: '_ga_ABC123', value: 'GS1.1', domain: null },
    { name: '_gid', value: 'GA1.2.2', domain: 'preview.spellbook.pages.dev' },
    { name: '_gat_gtag', value: '1', domain: null },
    { name: 'theme', value: 'blue-green', domain: null }
  ],
  referrer = 'https://preview.spellbook.pages.dev/deck/11111111-2222-3333-4444-555555555555',
  scriptOutcome = 'load'
} = {}) {
  const appended = [];
  const expiredCookies = [];
  const cookies = initialCookies.map(c => ({ ...c }));
  const head = {
    appendChild(el) {
      el.parentNode = head;
      appended.push(el);
      const outcome = typeof scriptOutcome === 'function' ? scriptOutcome(el) : scriptOutcome;
      if (outcome === 'load') {
        queueMicrotask(() => { if (typeof el.onload === 'function') el.onload(); });
      } else if (outcome === 'error') {
        queueMicrotask(() => { if (typeof el.onerror === 'function') el.onerror(); });
      }
      return el;
    },
    removeChild(el) {
      const idx = appended.indexOf(el);
      if (idx >= 0) appended.splice(idx, 1);
      el.parentNode = null;
    }
  };
  const document = {
    head,
    referrer,
    get cookie() {
      return cookies.map(c => `${c.name}=${c.value}`).join('; ');
    },
    set cookie(value) {
      expiredCookies.push(value);
      const parts = value.split(';').map(p => p.trim());
      const [name] = parts[0].split('=');
      const isDelete = parts.some(p => /^max-age=0$/i.test(p) || /^expires=Thu, 01 Jan 1970/i.test(p));
      if (!isDelete) return;
      const domainAttr = parts.find(p => /^domain=/i.test(p));
      const targetDomain = domainAttr ? domainAttr.slice(7).toLowerCase() : null;
      for (let i = cookies.length - 1; i >= 0; i--) {
        if (cookies[i].name !== name) continue;
        const storedDomain = cookies[i].domain ? cookies[i].domain.toLowerCase() : null;
        if (storedDomain === targetDomain) {
          cookies.splice(i, 1);
        }
      }
    },
    createElement(tag) {
      const attrs = new Map();
      const el = {
        tagName: tag.toUpperCase(),
        async: false,
        src: '',
        parentNode: null,
        setAttribute(k, v) { attrs.set(k, String(v)); },
        getAttribute(k) { return attrs.get(k) ?? null; },
        remove() {
          if (el.parentNode) el.parentNode.removeChild(el);
        }
      };
      return el;
    },
    querySelectorAll(selector) {
      if (selector === 'script[data-spellbook-ga4]') {
        return appended.filter(el => el.tagName === 'SCRIPT' && el.getAttribute('data-spellbook-ga4') !== null);
      }
      return [];
    }
  };
  return { document, appended, expiredCookies, cookies };
}

function browser({
  storage = {},
  sharedStore = null,
  blocked = false,
  withDom = false,
  trapDom = false,
  origin = 'https://preview.spellbook.pages.dev',
  withStorageEvents = false,
  scriptOutcome = 'load'
} = {}) {
  const store = sharedStore ?? new Map(Object.entries(storage));
  const localStorage = {
    getItem(k) {
      if (blocked) throw Error('blocked');
      return store.has(k) ? store.get(k) : null;
    },
    setItem(k, next) {
      if (blocked) throw Error('blocked');
      store.set(k, String(next));
    }
  };
  const parsedOrigin = new URL(origin);
  const listeners = new Map();
  const windowObj = {
    location: {
      origin: parsedOrigin.origin,
      hostname: parsedOrigin.hostname,
      protocol: parsedOrigin.protocol,
      href: `${parsedOrigin.origin}/deck/11111111-2222-3333-4444-555555555555?secret=1`
    }
  };
  if (withStorageEvents) {
    windowObj.addEventListener = (type, fn) => {
      if (!listeners.has(type)) listeners.set(type, []);
      listeners.get(type).push(fn);
    };
  }
  const dispatchStorage = (event) => {
    for (const fn of listeners.get('storage') ?? []) fn(event);
  };
  const globals = { window: windowObj, localStorage };
  let dom = null;
  if (trapDom) {
    globals.document = new Proxy({}, {
      get() { throw Error('DOM must not be touched before consent'); }
    });
    globals.fetch = () => { throw Error('fetch must not be called'); };
    globals.XMLHttpRequest = function () { throw Error('XHR must not be called'); };
  } else if (withDom) {
    dom = createFakeDom({ scriptOutcome });
    globals.document = dom.document;
  }
  const context = vm.createContext(globals);
  vm.runInContext(source, context);
  return { api: context.window.spellbookPrivacy, window: context.window, store, dom, dispatchStorage };
}

test('zero DOM/script/network activity before consent even when a valid GA4 ID is configured', async () => {
  const env = browser({ trapDom: true });
  const initial = await env.api.configure('G-ABC1234567', true);
  assert.deepEqual(plain(initial), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(env.window.gtag, undefined);
  assert.equal(env.window.dataLayer, undefined);
  for (const name of allowlistedEvents) {
    assert.equal(env.api.track(name), false);
  }
  // Refusal before opt-in must persist without touching DOM or network.
  assert.equal(env.api.revoke(), true);
  assert.deepEqual(plain(env.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });
  assert.equal(env.api.track('page_view'), false);
});

test('missing, invalid, or unverified-enhanced-measurement GA4 configs stay disabled even on opt-in or forged storage', async () => {
  for (const invalidId of [null, undefined, '', '   ', 'UA-123456-1', 'GTM-ABC1234', 'G-12345', 'G-ABCDEFGHIJKLMNOPQRSTU', 'g-abc1234567', 'G-ABC1234567&evil=1', 'https://evil.example/G-ABC1234567']) {
    const env = browser({
      storage: { 'spellbook.privacy.v2': JSON.stringify({ usage: true, recordings: true, decided: true }) },
      trapDom: true
    });
    const state = await env.api.configure(invalidId, true);
    assert.equal(state.configured, false, `Expected invalid ID to be rejected: ${String(invalidId)}`);
    assert.equal(state.active, false);
    assert.equal(state.recordings, false);
    assert.equal(await env.api.setConsent(true, true), false);
    assert.equal(env.api.track('page_view'), false);
  }

  // Valid GA4 ID WITHOUT confirmed disabled Enhanced Measurement must stay disabled.
  for (const flag of [undefined, null, false, 'true', 1]) {
    const env = browser({
      storage: { 'spellbook.privacy.v2': JSON.stringify({ usage: true, recordings: false, decided: true }) },
      trapDom: true
    });
    const state = await env.api.configure('G-ABC1234567', flag);
    assert.equal(state.configured, false, `Expected unverified enhanced-measurement flag to fail closed: ${String(flag)}`);
    assert.equal(state.active, false);
    assert.equal(await env.api.setConsent(true, false), false);
    assert.equal(env.api.track('page_view'), false);
  }
});

test('legacy v1 stored consent never authorizes v2 GA4 loading or tracking', async () => {
  const env = browser({
    storage: { 'spellbook.privacy.v1': JSON.stringify({ usage: true, recordings: true }) },
    trapDom: true
  });
  const state = await env.api.configure('G-ABC1234567', true);
  assert.deepEqual(plain(state), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(env.api.track('page_view'), false);
});

test('explicit opt-in with valid GA4 ID dynamically injects gtag once, clears referrer, disables automatic collection, configures host-only cookies, enforces strict allowlist, and omits Clarity', async () => {
  const env = browser({ withDom: true, origin: 'https://preview.spellbook.pages.dev' });
  await env.api.configure('  G-ABC1234567  ', true);
  assert.equal(env.dom.appended.length, 0);

  // Even when recordings=true is passed, Clarity remains omitted (recordings=false).
  assert.equal(await env.api.setConsent(true, true), true);
  assert.deepEqual(plain(env.api.read()), { usage: true, recordings: false, decided: true, configured: true, active: true });
  assert.equal(env.window['ga-disable-G-ABC1234567'], false);
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.dom.appended[0].src, 'https://www.googletagmanager.com/gtag/js?id=G-ABC1234567');
  assert.equal(env.dom.appended[0].async, true);
  assert.equal(env.dom.appended[0].referrerPolicy, 'no-referrer');
  assert.equal(env.dom.appended[0].getAttribute('data-spellbook-ga4'), 'G-ABC1234567');

  // Re-opting in or re-configuring same ID is idempotent and does not duplicate script tags.
  assert.equal(await env.api.setConsent(true, false), true);
  await env.api.configure('G-ABC1234567', true);
  assert.equal(env.dom.appended.length, 1);

  // Verify Basic Consent Mode, global gtag('set') lock-down, cleared page_referrer, and host-only cookie_domain.
  const calls = env.window.dataLayer.map(args => Array.from(args));
  assert.deepEqual(plain(calls[0]), ['consent', 'default', {
    analytics_storage: 'granted',
    ad_storage: 'denied',
    ad_user_data: 'denied',
    ad_personalization: 'denied'
  }]);
  assert.deepEqual(plain(calls[1]), ['set', {
    page_location: 'https://preview.spellbook.pages.dev/',
    page_title: 'Spellbook',
    page_referrer: '',
    allow_google_signals: false,
    allow_ad_personalization_signals: false,
    allow_enhanced_conversions: false
  }]);
  assert.equal(calls[2][0], 'js');
  assert.deepEqual(plain(calls[3]), ['config', 'G-ABC1234567', {
    send_page_view: false,
    anonymize_ip: true,
    allow_google_signals: false,
    allow_ad_personalization_signals: false,
    allow_enhanced_conversions: false,
    cookie_domain: 'none',
    cookie_flags: 'SameSite=Lax;Secure',
    page_location: 'https://preview.spellbook.pages.dev/',
    page_title: 'Spellbook',
    page_referrer: ''
  }]);

  // Every allowlisted event sends cleanly with sanitized root location, cleared referrer, and zero user/deck/card data.
  for (const name of allowlistedEvents) {
    assert.equal(env.api.track(name), true);
  }
  const eventCalls = env.window.dataLayer.slice(4).map(args => Array.from(args));
  assert.equal(eventCalls.length, allowlistedEvents.length);
  for (let i = 0; i < allowlistedEvents.length; i++) {
    assert.deepEqual(plain(eventCalls[i]), ['event', allowlistedEvents[i], {
      send_to: 'G-ABC1234567',
      page_location: 'https://preview.spellbook.pages.dev/',
      page_title: 'Spellbook',
      page_referrer: ''
    }]);
  }
  // Confirm deck GUID from document.referrer never appears anywhere in dataLayer.
  assert.equal(JSON.stringify(plain(env.window.dataLayer)).includes('11111111-2222-3333-4444-555555555555'), false);

  // Disallowed event names and ANY payload (card/deck/ID/PII/media/JSON) are strictly rejected.
  const countBeforeRejected = env.window.dataLayer.length;
  for (const badName of ['private deck', 'click', 'PAGE_VIEW', 'deck_deleted', undefined, null, {}, 'page_view?secret=1']) {
    assert.equal(env.api.track(badName), false);
  }
  for (const name of allowlistedEvents) {
    assert.equal(env.api.track(name, { card: 'Black Lotus' }), false);
    assert.equal(env.api.track(name, { deckName: 'Secret Elves', deckId: '1234' }), false);
    assert.equal(env.api.track(name, { email: 'user@example.com', json: '{"decks":[]}', screenshot: 'data:image/png;base64,AAA' }), false);
    assert.equal(env.api.track(name, {}), false);
  }
  assert.equal(env.window.dataLayer.length, countBeforeRejected);
});

test('one-click revocation immediately stops tracking, removes script, clears state, deletes host and parent-domain GA cookies, and persists across reload', async () => {
  const env = browser({ withDom: true, origin: 'https://preview.spellbook.pages.dev' });
  await env.api.configure('G-ABC1234567', true);
  assert.equal(await env.api.setConsent(true, false), true);
  assert.equal(env.api.track('deck_created'), true);
  assert.equal(env.dom.appended.length, 1);

  assert.equal(env.api.revoke(), true);
  assert.deepEqual(plain(env.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });
  assert.equal(env.window['ga-disable-G-ABC1234567'], true);
  assert.equal(env.dom.appended.length, 0);
  assert.equal(env.window.gtag, undefined);
  assert.equal(env.window.dataLayer.length, 0);
  assert.equal(env.api.track('page_view'), false);

  // Domain-aware cookie jar verifies actual deletion of host-only, subdomain, and parent-domain GA cookies while preserving theme.
  assert.deepEqual(env.dom.cookies, [{ name: 'theme', value: 'blue-green', domain: null }]);
  assert.equal(env.dom.document.cookie, 'theme=blue-green');

  // Reloading with persisted refusal keeps GA4 off and touches zero DOM.
  const reloaded = browser({
    storage: { 'spellbook.privacy.v2': env.store.get('spellbook.privacy.v2') },
    trapDom: true
  });
  assert.deepEqual(plain(await reloaded.api.configure('G-ABC1234567', true)), {
    usage: false,
    recordings: false,
    decided: true,
    configured: true,
    active: false
  });
  assert.equal(reloaded.api.track('page_view'), false);

  // User can explicitly opt back in later in the same session, sending a granted consent update (ad storage still denied).
  assert.equal(await env.api.setConsent(true, false), true);
  assert.equal(env.window['ga-disable-G-ABC1234567'], false);
  assert.equal(env.dom.appended.length, 1);
  const reOptInCalls = env.window.dataLayer.map(args => Array.from(args));
  assert.ok(reOptInCalls.some(call => JSON.stringify(plain(call)) === JSON.stringify(['consent', 'update', {
    analytics_storage: 'granted',
    ad_storage: 'denied',
    ad_user_data: 'denied',
    ad_personalization: 'denied'
  }])));
  assert.equal(env.api.track('card_added'), true);

  // A saved opt-in can outlive a deployment configuration. Revocation must still clear accessible
  // GA cookies even when no loader is active in that deployment.
  const inactive = browser({
    storage: { 'spellbook.privacy.v2': JSON.stringify({ usage: true, recordings: false, decided: true }) },
    withDom: true
  });
  assert.equal(inactive.dom.appended.length, 0);
  assert.equal(inactive.api.revoke(), true);
  assert.deepEqual(inactive.dom.cookies, [{ name: 'theme', value: 'blue-green', domain: null }]);
});

test('loader awaits onload before reporting active, cleans up on offline/ad-blocked onerror, allows retry, and cancels on mid-flight revocation', async () => {
  // Scenario A: script fails on first attempt (offline/ad-blocked), cleans up, and succeeds on retry.
  let attempt = 0;
  const env = browser({
    withDom: true,
    scriptOutcome: () => (++attempt === 1 ? 'error' : 'load')
  });
  await env.api.configure('G-ABC1234567', true);
  const firstOptIn = await env.api.setConsent(true, false);
  assert.equal(firstOptIn, false);
  assert.deepEqual(plain(env.api.read()), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(env.dom.appended.length, 0);
  assert.equal(env.window.gtag, undefined);
  assert.equal(env.api.track('page_view'), false);

  // Retrying after coming back online injects a fresh script and activates cleanly on onload.
  const retryOptIn = await env.api.setConsent(true, false);
  assert.equal(retryOptIn, true);
  assert.deepEqual(plain(env.api.read()), { usage: true, recordings: false, decided: true, configured: true, active: true });
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.api.track('page_view'), true);

  // Scenario B: active stays false while script is still in flight; revoking mid-flight cancels activation,
  // and overlapping setConsent(true) -> revoke() -> setConsent(true) keeps the newer load active even when
  // the cancelled first continuation resumes and the stale first onload arrives late.
  const pendingEnv = browser({ withDom: true, scriptOutcome: 'manual' });
  await pendingEnv.api.configure('G-ABC1234567', true);
  const firstPending = pendingEnv.api.setConsent(true, false);
  assert.equal(pendingEnv.dom.appended.length, 1);
  assert.equal(pendingEnv.api.read().active, false);
  assert.equal(pendingEnv.api.track('page_view'), false);

  const firstScript = pendingEnv.dom.appended[0];
  assert.equal(pendingEnv.api.revoke(), true);
  // Start a newer opt-in synchronously before firstPending's continuation has resumed.
  const secondPending = pendingEnv.api.setConsent(true, false);
  assert.equal(pendingEnv.dom.appended.length, 1);
  const secondScript = pendingEnv.dom.appended[0];
  assert.notEqual(secondScript, firstScript);

  // First cancelled opt-in settles false without overwriting the newer opt-in's storage/state.
  assert.equal(await firstPending, false);
  assert.equal(pendingEnv.api.read().usage, true);
  assert.equal(pendingEnv.dom.appended.length, 1);

  // Complete load B, then fire load A's stale onload late: load B must remain active and untouched.
  secondScript.onload();
  assert.equal(await secondPending, true);
  assert.equal(pendingEnv.api.read().active, true);

  firstScript.onload();
  assert.equal(pendingEnv.window['ga-disable-G-ABC1234567'], false);
  assert.equal(pendingEnv.dom.appended.length, 1);
  assert.equal(pendingEnv.api.read().active, true);
  assert.equal(pendingEnv.api.track('page_view'), true);
});

test('revoking consent or clearing storage propagates immediately across other open tabs', async () => {
  // Scenario A: two open tabs sharing localStorage without storage event delivery (re-checked on track).
  const shared = new Map();
  const tab1 = browser({ sharedStore: shared, withDom: true });
  const tab2 = browser({ sharedStore: shared, withDom: true });
  await tab1.api.configure('G-ABC1234567', true);
  await tab2.api.configure('G-ABC1234567', true);
  assert.equal(await tab1.api.setConsent(true, false), true);
  assert.equal(await tab2.api.setConsent(true, false), true);
  assert.equal(tab2.api.track('page_view'), true);
  assert.equal(tab2.dom.appended.length, 1);

  // Tab 1 revokes consent; Tab 2 must refuse tracking and immediately disable GA4.
  assert.equal(tab1.api.revoke(), true);
  assert.equal(tab2.api.track('deck_created'), false);
  assert.equal(tab2.window['ga-disable-G-ABC1234567'], true);
  assert.equal(tab2.dom.appended.length, 0);
  assert.equal(tab2.window.gtag, undefined);
  assert.deepEqual(plain(tab2.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });

  // Scenario B: storage event propagates revocation proactively and notifies .NET subscribers before track() is called.
  const sharedEvents = new Map();
  const tabA = browser({ sharedStore: sharedEvents, withDom: true, withStorageEvents: true });
  const tabB = browser({ sharedStore: sharedEvents, withDom: true, withStorageEvents: true });
  await tabA.api.configure('G-ABC1234567', true);
  await tabB.api.configure('G-ABC1234567', true);
  const notifications = [];
  const subId = tabB.api.subscribe({
    invokeMethodAsync(method, payload) {
      notifications.push({ method, payload: plain(payload) });
      return Promise.resolve();
    }
  });
  assert.ok(subId > 0);
  assert.equal(await tabA.api.setConsent(true, false), true);
  assert.equal(await tabB.api.setConsent(true, false), true);
  assert.equal(tabB.dom.appended.length, 1);

  assert.equal(tabA.api.revoke(), true);
  tabB.dispatchStorage({ key: 'spellbook.privacy.v2', newValue: sharedEvents.get('spellbook.privacy.v2') });
  assert.equal(tabB.window['ga-disable-G-ABC1234567'], true);
  assert.equal(tabB.dom.appended.length, 0);
  assert.equal(tabB.window.gtag, undefined);
  assert.equal(tabB.api.track('card_added'), false);
  assert.equal(notifications.length, 1);
  assert.equal(notifications[0].method, 'OnConsentStateChanged');
  assert.deepEqual(notifications[0].payload, { usage: false, recordings: false, decided: true, configured: true, active: false });

  // Scenario C: localStorage.clear() (storage event with key === null) disables GA4 and resets decided=false in subscribers.
  assert.equal(await tabB.api.setConsent(true, false), true);
  assert.equal(tabB.dom.appended.length, 1);
  sharedEvents.clear();
  tabB.dispatchStorage({ key: null, newValue: null });
  assert.equal(tabB.window['ga-disable-G-ABC1234567'], true);
  assert.equal(tabB.dom.appended.length, 0);
  assert.equal(tabB.api.track('page_view'), false);
  assert.equal(notifications.length, 2);
  assert.deepEqual(notifications[1].payload, { usage: false, recordings: false, decided: false, configured: true, active: false });

  // Unsubscribing stops further notifications cleanly.
  tabB.api.unsubscribe(subId);
  tabB.dispatchStorage({ key: null, newValue: null });
  assert.equal(notifications.length, 2);
});

test('returning opted-in user reloads GA4 only when a valid Measurement ID and enhanced-measurement confirmation are configured', async () => {
  const savedV2 = JSON.stringify({ usage: true, recordings: false, decided: true });
  const env = browser({ storage: { 'spellbook.privacy.v2': savedV2 }, withDom: true });
  assert.equal(env.dom.appended.length, 0);
  const state = await env.api.configure('G-RETURN1234', true);
  assert.deepEqual(plain(state), { usage: true, recordings: false, decided: true, configured: true, active: true });
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.api.track('page_view'), true);

  // Returning opted-in user offline/ad-blocked fails closed without leaving active=true or stale script.
  const offlineEnv = browser({ storage: { 'spellbook.privacy.v2': savedV2 }, withDom: true, scriptOutcome: 'error' });
  const offlineState = await offlineEnv.api.configure('G-RETURN1234', true);
  assert.equal(offlineState.active, false);
  assert.equal(offlineEnv.dom.appended.length, 0);
  assert.equal(offlineEnv.api.track('page_view'), false);
});

test('truthy non-booleans, corrupt/blocked storage, and missing DOM fail closed', async () => {
  const truthy = browser({ withDom: true });
  await truthy.api.configure('G-ABC1234567', true);
  assert.equal(await truthy.api.setConsent('true', 1), true);
  assert.deepEqual(plain(truthy.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });
  assert.equal(truthy.dom.appended.length, 0);

  for (const raw of ['{broken', 'null', 'false', '{"usage":"true","decided":1}']) {
    const env = browser({ storage: { 'spellbook.privacy.v2': raw }, trapDom: true });
    assert.deepEqual(plain(await env.api.configure('G-ABC1234567', true)), {
      usage: false,
      recordings: false,
      decided: false,
      configured: true,
      active: false
    });
    assert.equal(env.api.track('page_view'), false);
    assert.doesNotThrow(() => env.api.revoke());
  }

  // Blocked storage fails closed on opt-in and preserves in-memory revocation.
  const blocked = browser({ blocked: true, withDom: true });
  await blocked.api.configure('G-ABC1234567', true);
  assert.equal(await blocked.api.setConsent(true, false), false);
  assert.equal(blocked.dom.appended.length, 0);
  assert.equal(blocked.api.track('page_view'), false);
  assert.equal(blocked.api.revoke(), false);
  assert.deepEqual(plain(blocked.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });

  // Missing DOM fails closed on opt-in without activating tracking.
  const noDom = browser({ withDom: false });
  await noDom.api.configure('G-ABC1234567', true);
  assert.equal(await noDom.api.setConsent(true, false), false);
  assert.deepEqual(plain(noDom.api.read()), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(noDom.api.track('page_view'), false);
});

test('default deployment appsettings.json contains no hardcoded GA4 Measurement ID and leaves EnhancedMeasurementDisabledConfirmed false', () => {
  const settings = JSON.parse(fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/appsettings.json'), 'utf8'));
  assert.equal(settings?.Analytics?.Ga4MeasurementId, '');
  assert.equal(settings?.Analytics?.EnhancedMeasurementDisabledConfirmed, false);
});

function assertLocalBootstrap(html) {
  for (const match of html.matchAll(/<(?:base|script|img|iframe|link|source)(?=[\t\n\f\r />])/gi)) {
    const tag = html.slice(match.index).match(/^<[a-z]+(?:[^"'<>]|"[^"]*"|'[^']*')*>/i)?.[0];
    assert.ok(tag, `Unsupported tag syntax: ${match[0]}`);
    const attributes = new Map();
    let remaining = tag.slice(match[0].length, -1);
    while (remaining && !/^[\t\n\f\r ]*\/?[\t\n\f\r ]*$/.test(remaining)) {
      const attribute = remaining.match(/^[\t\n\f\r ]+([^\t\n\f\r "'<>/=]+)(?:[\t\n\f\r ]*=[\t\n\f\r ]*(?:"([^"]*)"|'([^']*)'))?/);
      assert.ok(attribute, `Unsupported attribute syntax: ${tag}`);
      const name = attribute[1].toLowerCase();
      assert.equal(attributes.has(name), false, `Duplicate attribute: ${tag}`);
      attributes.set(name, attribute[2] ?? attribute[3] ?? null);
      remaining = remaining.slice(attribute[0].length);
    }
    const localUrl = (value) => {
      assert.notEqual(value, null, `Missing URL: ${tag}`);
      const url = value.trim();
      assert.match(url, /^[a-z0-9._~/?#%+-]+$/i, tag);
      assert.doesNotMatch(url, /^\/\//, tag);
    };
    for (const name of ['src', 'href']) {
      if (attributes.has(name)) localUrl(attributes.get(name));
    }
    if (attributes.has('srcset')) {
      const srcset = attributes.get('srcset');
      assert.notEqual(srcset, null, `Missing srcset: ${tag}`);
      for (const candidate of srcset.split(',')) {
        const parts = candidate.trim().match(/^([^ \t\n\f\r]+)(?:[ \t\n\f\r]+(?:[1-9]\d*w|(?:\d+(?:\.\d+)?|\.\d+)x))?$/);
        assert.ok(parts, `Unsupported srcset candidate: ${tag}`);
        localUrl(parts[1]);
      }
    }
    if (attributes.has('rel')) {
      const rel = attributes.get('rel');
      assert.notEqual(rel, null, `Missing rel: ${tag}`);
      assert.doesNotMatch(rel, /&/, tag);
      assert.doesNotMatch(rel, /(?:^|[\t\n\f\r ])(?:preconnect|dns-prefetch)(?=$|[\t\n\f\r ])/i, tag);
    }
  }
}

test('application bootstrap has no remote scripts, tracking pixels or speculative external connections', () => {
  assertLocalBootstrap(fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/index.html'), 'utf8'));
});

test('bootstrap guard accepts local resources and rejects remote or ambiguous markup', () => {
  for (const html of [
    '<base href="/">',
    '<script src=" js/privacy.js "></script>',
    '<link rel="stylesheet preload" href="css/app.css">',
    '<picture><source srcset="images/a.png 1x, images/b.png 2x"><img src="images/a.png"></picture>',
    '<img srcset="images/a.png 320w, images/b.png 640w">',
  ]) assert.doesNotThrow(() => assertLocalBootstrap(html), html);

  for (const html of [
    '<base href="https://tracker.example/">',
    '<script src=https://tracker.example/a.js></script>',
    '<script src=local.js></script>',
    '<script/src="https://tracker.example/a.js"></script>',
    '<script src></script>',
    '<link href=//tracker.example/a.css>',
    '<link rel=preconnect href="/">',
    '<img src="  https://tracker.example/pixel">',
    '<iframe src=" //tracker.example/"></iframe>',
    '<img src="&#104;ttps://tracker.example/pixel">',
    '<img src="https:\t//tracker.example/pixel">',
    '<img srcset="local.png 1x, https://tracker.example/pixel 2x">',
    '<source srcset="local.png 1x, //tracker.example/pixel 2x">',
    '<img srcset="local.png 1x,">',
    '<link rel="stylesheet preconnect" href="/">',
    '<link rel="DNS-PREFETCH" href="/">',
    '<link rel="pre&#99;onnect" href="/">',
    '<script src="local.js" src="https://tracker.example/a.js"></script>',
  ]) assert.throws(() => assertLocalBootstrap(html), undefined, html);
});
