// Run with node --test scripts/privacy.test.cjs; isolated VM per scenario, no packages.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const vm = require('node:vm');
const fs = require('node:fs');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../Spellbook/wwwroot/js/privacy.js'), 'utf8');
function browser(value = null, blocked = false) {
  const localStorage = { getItem() { if (blocked) throw Error('blocked'); return value; }, setItem(key, next) { if (blocked) throw Error('blocked'); value = next; } };
  // Every possible network/DOM entry used by common tracking loaders is absent:
  // touching one throws instead of silently allowing a request.
  const context = vm.createContext({ window: {}, localStorage });
  vm.runInContext(source, context);
  return context.window.spellbookPrivacy;
}
test('no transport before consent, after opt-in, refusal, reload or revocation; strict payload boundary', () => {
  const api = browser();
  assert.equal(JSON.stringify(api.read()), '{"usage":false,"recordings":false}');
  const events = ['page_view', 'deck_created', 'card_added', 'backup_exported', 'feedback_opened'];
  for (const consent of [[false, false], [true, false], [true, true], [false, true]]) {
    assert.equal(api.setConsent(...consent), true);
    assert.equal(JSON.stringify(api.read()), JSON.stringify({ usage: consent[0], recordings: consent[1] }));
    for (const name of events) {
      assert.equal(api.track(name), false);
      assert.equal(api.track(name, { deck: 'private', id: 'secret' }), false);
    }
    for (const name of ['private deck', 'click', undefined, {}, 'page_view?secret']) assert.equal(api.track(name), false);
  }
  assert.equal(api.revoke(), true);
  assert.equal(JSON.stringify(api.read()), '{"usage":false,"recordings":false}');
  assert.equal(api.setConsent('true', 1), true);
  assert.equal(JSON.stringify(api.read()), '{"usage":false,"recordings":false}');
  assert.equal(browser('{"usage":true,"recordings":true}').track('page_view'), false);
});
test('corrupt/blocked storage and blocker/offline environment fail closed', () => {
  for (const api of [browser('{broken'), browser(null, true), browser('null'), browser('false')]) {
    assert.equal(JSON.stringify(api.read()), '{"usage":false,"recordings":false}');
    assert.equal(api.track('page_view'), false);
    assert.doesNotThrow(() => api.revoke());
  }
  const api = browser(null, true);
  assert.equal(api.setConsent(true, true), false);
  assert.equal(api.revoke(), false);
  assert.equal(api.track('page_view'), false);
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
