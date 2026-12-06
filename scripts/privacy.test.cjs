// Run with node --test scripts/privacy.test.cjs; isolated VM per scenario, no packages.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/js/privacy.js'), 'utf8');
const allowlistedEvents = ['page_view', 'deck_created', 'card_added', 'backup_exported', 'feedback_opened'];
const plain = (value) => JSON.parse(JSON.stringify(value));

function createFakeDom({ initialCookies = '_ga=GA1.1.1; _ga_ABC123=GS1.1; _gid=GA1.2.2; _gat_gtag=1; theme=blue-green' } = {}) {
  const appended = [];
  const expiredCookies = [];
  let cookieJar = initialCookies;
  const head = {
    appendChild(el) {
      el.parentNode = head;
      appended.push(el);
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
    get cookie() {
      return cookieJar;
    },
    set cookie(value) {
      expiredCookies.push(value);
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
  return { document, appended, expiredCookies };
}

function browser({ storage = {}, blocked = false, withDom = false, trapDom = false, origin = 'https://spellbook.pages.dev' } = {}) {
  const store = new Map(Object.entries(storage));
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
  const windowObj = { location: { origin, href: `${origin}/deck/11111111-2222-3333-4444-555555555555?secret=1` } };
  const globals = { window: windowObj, localStorage };
  let dom = null;
  if (trapDom) {
    globals.document = new Proxy({}, {
      get() { throw Error('DOM must not be touched before consent'); }
    });
    globals.fetch = () => { throw Error('fetch must not be called'); };
    globals.XMLHttpRequest = function () { throw Error('XHR must not be called'); };
  } else if (withDom) {
    dom = createFakeDom();
    globals.document = dom.document;
  }
  const context = vm.createContext(globals);
  vm.runInContext(source, context);
  return { api: context.window.spellbookPrivacy, window: context.window, store, dom };
}

test('zero DOM/script/network activity before consent even when a valid GA4 ID is configured', () => {
  const env = browser({ trapDom: true });
  const initial = env.api.configure('G-ABC1234567');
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

test('missing or invalid GA4 Measurement IDs stay disabled even on opt-in or forged storage', () => {
  for (const invalidId of [null, undefined, '', '   ', 'UA-123456-1', 'GTM-ABC1234', 'G-12345', 'G-ABCDEFGHIJKLMNOPQRSTU', 'g-abc1234567', 'G-ABC1234567&evil=1', 'https://evil.example/G-ABC1234567']) {
    const env = browser({
      storage: { 'spellbook.privacy.v2': JSON.stringify({ usage: true, recordings: true, decided: true }) },
      trapDom: true
    });
    const state = env.api.configure(invalidId);
    assert.equal(state.configured, false, `Expected invalid ID to be rejected: ${String(invalidId)}`);
    assert.equal(state.active, false);
    assert.equal(state.recordings, false);
    assert.equal(env.api.setConsent(true, true), false);
    assert.equal(env.api.track('page_view'), false);
  }
});

test('legacy v1 stored consent never authorizes v2 GA4 loading or tracking', () => {
  const env = browser({
    storage: { 'spellbook.privacy.v1': JSON.stringify({ usage: true, recordings: true }) },
    trapDom: true
  });
  const state = env.api.configure('G-ABC1234567');
  assert.deepEqual(plain(state), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(env.api.track('page_view'), false);
});

test('explicit opt-in with valid GA4 ID dynamically injects gtag once, enforces strict allowlist, and omits Clarity', () => {
  const env = browser({ withDom: true });
  env.api.configure('  G-ABC1234567  ');
  assert.equal(env.dom.appended.length, 0);

  // Even when recordings=true is passed, Clarity remains omitted (recordings=false).
  assert.equal(env.api.setConsent(true, true), true);
  assert.deepEqual(plain(env.api.read()), { usage: true, recordings: false, decided: true, configured: true, active: true });
  assert.equal(env.window['ga-disable-G-ABC1234567'], false);
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.dom.appended[0].src, 'https://www.googletagmanager.com/gtag/js?id=G-ABC1234567');
  assert.equal(env.dom.appended[0].async, true);
  assert.equal(env.dom.appended[0].getAttribute('data-spellbook-ga4'), 'G-ABC1234567');

  // Re-opting in or re-configuring same ID is idempotent and does not duplicate script tags.
  assert.equal(env.api.setConsent(true, false), true);
  env.api.configure('G-ABC1234567');
  assert.equal(env.dom.appended.length, 1);

  // Verify Basic Consent Mode and safe config without deck URL or ad signals.
  const calls = env.window.dataLayer.map(args => Array.from(args));
  assert.deepEqual(plain(calls[0]), ['consent', 'default', {
    analytics_storage: 'granted',
    ad_storage: 'denied',
    ad_user_data: 'denied',
    ad_personalization: 'denied'
  }]);
  assert.equal(calls[1][0], 'js');
  assert.deepEqual(plain(calls[2]), ['config', 'G-ABC1234567', {
    send_page_view: false,
    anonymize_ip: true,
    allow_google_signals: false,
    allow_ad_personalization_signals: false,
    page_location: 'https://spellbook.pages.dev/',
    page_title: 'Spellbook'
  }]);

  // Every allowlisted event sends cleanly with sanitized root location and zero user/deck/card data.
  for (const name of allowlistedEvents) {
    assert.equal(env.api.track(name), true);
  }
  const eventCalls = env.window.dataLayer.slice(3).map(args => Array.from(args));
  assert.equal(eventCalls.length, allowlistedEvents.length);
  for (let i = 0; i < allowlistedEvents.length; i++) {
    assert.deepEqual(plain(eventCalls[i]), ['event', allowlistedEvents[i], {
      send_to: 'G-ABC1234567',
      page_location: 'https://spellbook.pages.dev/',
      page_title: 'Spellbook'
    }]);
  }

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

test('one-click revocation immediately stops tracking, removes script, clears state, expires GA cookies, and persists across reload', () => {
  const env = browser({ withDom: true });
  env.api.configure('G-ABC1234567');
  assert.equal(env.api.setConsent(true, false), true);
  assert.equal(env.api.track('deck_created'), true);
  assert.equal(env.dom.appended.length, 1);

  assert.equal(env.api.revoke(), true);
  assert.deepEqual(plain(env.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });
  assert.equal(env.window['ga-disable-G-ABC1234567'], true);
  assert.equal(env.dom.appended.length, 0);
  assert.equal(env.window.gtag, undefined);
  assert.equal(env.window.dataLayer.length, 0);
  assert.equal(env.api.track('page_view'), false);

  // Only GA cookies are expired; app cookies such as theme are untouched.
  assert.ok(env.dom.expiredCookies.some(c => c.startsWith('_ga=')));
  assert.ok(env.dom.expiredCookies.some(c => c.startsWith('_ga_ABC123=')));
  assert.ok(env.dom.expiredCookies.some(c => c.startsWith('_gid=')));
  assert.ok(env.dom.expiredCookies.some(c => c.startsWith('_gat_gtag=')));
  assert.equal(env.dom.expiredCookies.some(c => c.startsWith('theme=')), false);

  // Reloading with persisted refusal keeps GA4 off and touches zero DOM.
  const reloaded = browser({
    storage: { 'spellbook.privacy.v2': env.store.get('spellbook.privacy.v2') },
    trapDom: true
  });
  assert.deepEqual(plain(reloaded.api.configure('G-ABC1234567')), {
    usage: false,
    recordings: false,
    decided: true,
    configured: true,
    active: false
  });
  assert.equal(reloaded.api.track('page_view'), false);

  // User can explicitly opt back in later in the same session.
  assert.equal(env.api.setConsent(true, false), true);
  assert.equal(env.window['ga-disable-G-ABC1234567'], false);
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.api.track('card_added'), true);
});

test('returning opted-in user reloads GA4 only when a valid Measurement ID is configured', () => {
  const savedV2 = JSON.stringify({ usage: true, recordings: false, decided: true });
  const env = browser({ storage: { 'spellbook.privacy.v2': savedV2 }, withDom: true });
  assert.equal(env.dom.appended.length, 0);
  const state = env.api.configure('G-RETURN1234');
  assert.deepEqual(plain(state), { usage: true, recordings: false, decided: true, configured: true, active: true });
  assert.equal(env.dom.appended.length, 1);
  assert.equal(env.api.track('page_view'), true);

  // Script load error (ad-blocker / offline) disables active tracking cleanly without throwing.
  env.dom.appended[0].onerror();
  assert.equal(env.api.read().active, false);
  assert.equal(env.api.track('page_view'), false);
});

test('truthy non-booleans, corrupt/blocked storage, and missing DOM fail closed', () => {
  const truthy = browser({ withDom: true });
  truthy.api.configure('G-ABC1234567');
  assert.equal(truthy.api.setConsent('true', 1), true);
  assert.deepEqual(plain(truthy.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });
  assert.equal(truthy.dom.appended.length, 0);

  for (const raw of ['{broken', 'null', 'false', '{"usage":"true","decided":1}']) {
    const env = browser({ storage: { 'spellbook.privacy.v2': raw }, trapDom: true });
    assert.deepEqual(plain(env.api.configure('G-ABC1234567')), {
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
  blocked.api.configure('G-ABC1234567');
  assert.equal(blocked.api.setConsent(true, false), false);
  assert.equal(blocked.dom.appended.length, 0);
  assert.equal(blocked.api.track('page_view'), false);
  assert.equal(blocked.api.revoke(), false);
  assert.deepEqual(plain(blocked.api.read()), { usage: false, recordings: false, decided: true, configured: true, active: false });

  // Missing DOM fails closed on opt-in without activating tracking.
  const noDom = browser({ withDom: false });
  noDom.api.configure('G-ABC1234567');
  assert.equal(noDom.api.setConsent(true, false), false);
  assert.deepEqual(plain(noDom.api.read()), { usage: false, recordings: false, decided: false, configured: true, active: false });
  assert.equal(noDom.api.track('page_view'), false);
});

test('default deployment appsettings.json contains no hardcoded GA4 Measurement ID', () => {
  const settings = JSON.parse(fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/appsettings.json'), 'utf8'));
  assert.equal(settings?.Analytics?.Ga4MeasurementId, '');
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
