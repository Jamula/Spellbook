import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { runInNewContext } from 'node:vm';
import { createWebKitDiagnostics } from './webkit-diagnostics.mjs';

function createPage() {
  const page = new EventEmitter();
  page.url = () => 'http://127.0.0.1:4173/?token=private#private';
  page.mainFrame = () => page;
  page.evaluate = async callback => runInNewContext(`(${callback})()`, {
    navigator: {
      serviceWorker: {
        controller: { state: 'activated' },
        getRegistration: async () => ({ active: { state: 'activated' }, installing: { state: 'installing' } })
      }
    },
    document: {
      readyState: 'complete',
      querySelector: selector => {
        assert.equal(selector, '#app');
        return { get innerText() { throw new Error('Must not read private content'); } };
      }
    }
  });
  return page;
}

function capture(t) {
  const log = t.mock.method(console, 'error', () => {});
  return () => {
    assert.equal(log.mock.calls.length, 1);
    const [label, json] = log.mock.calls[0].arguments;
    assert.equal(label, 'Spellbook WebKit failure diagnostics');
    return JSON.parse(json);
  };
}

test('diagnostics do no page evaluation or logging on the successful path and remove listeners', t => {
  const page = createPage();
  const evaluate = t.mock.method(page, 'evaluate');
  const log = t.mock.method(console, 'error', () => {});
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'settings-import');
  diagnostics.phase('waiting-for-my-decks-after-reload');
  page.emit('framenavigated', page);
  diagnostics.dispose();
  assert.equal(evaluate.mock.calls.length, 0);
  assert.equal(log.mock.calls.length, 0);
  assert.deepEqual(page.eventNames(), []);
});

test('failure output retains phase, error categories, failed resources and worker states without private data', async t => {
  const page = createPage();
  const output = capture(t);
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'settings-import');
  diagnostics.phase('waiting-for-my-decks-after-reload');
  page.emit('framenavigated', { url: () => 'http://private-frame.invalid/token' });
  page.emit('framenavigated', page);
  page.emit('pageerror', new Error('Out of bounds memory access: Bearer private-token'));
  page.emit('console', { type: () => 'error', text: () => '[MONO] Assertion private-deck' });
  page.emit('console', { type: () => 'warning', text: () => 'private-warning' });
  page.emit('pageerror', new Error('Failed to start platform: private-session'));
  page.emit('pageerror', new Error('private-user-message'));
  page.emit('requestfailed', { url: () => 'http://127.0.0.1:4173/_framework/private.wasm?token=private' });
  page.emit('requestfailed', { url: () => 'https://private-host.invalid/private' });
  page.emit('response', { url: () => 'http://127.0.0.1:4173/service-worker.js', status: () => 503 });
  page.emit('response', { url: () => 'http://127.0.0.1:4173/?private', status: () => 200 });
  page.emit('crash');
  await diagnostics.report(new Error('Timeout 30000ms exceeded private-token'));
  diagnostics.dispose();
  const result = output();
  assert.equal(result.phase, 'waiting-for-my-decks-after-reload');
  assert.equal(result.failure, 'timeout');
  assert.equal(result.resource, 'decks');
  assert.deepEqual(result.events.map(({ phase, ...event }) => event), [
    { type: 'navigation', resource: 'decks' },
    { type: 'page-error', category: 'wasm-memory' },
    { type: 'console-error', category: 'runtime-assertion' },
    { type: 'page-error', category: 'runtime-startup' },
    { type: 'page-error', category: 'other' },
    { type: 'request-failed', resource: 'framework' },
    { type: 'request-failed', resource: 'other-origin' },
    { type: 'http-error', resource: 'service-worker', status: 503 },
    { type: 'page-crash' }
  ]);
  assert.deepEqual(result.state, {
    document: 'complete', appElementPresent: true, workerSupported: true,
    controller: 'activated', active: 'activated', waiting: null, installing: 'installing'
  });
  assert.ok(result.events.every(event => event.phase === result.phase));
  assert.doesNotMatch(JSON.stringify(result), /private|Bearer|https?:|\.wasm/);
});

test('diagnostics bound retained events and classify URLs without exposing paths', async t => {
  const page = createPage();
  const output = capture(t);
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'fresh-service-worker-launch');
  for (let i = 0; i < 42; i++) page.emit('crash');
  for (const path of ['/settings', '/deck/private-id', '/service-worker-assets.js', '/appsettings.json', '/private']) {
    page.emit('requestfailed', { url: () => `http://127.0.0.1:4173${path}?private` });
  }
  page.emit('requestfailed', { url: () => 'invalid-private-url' });
  await diagnostics.report();
  diagnostics.dispose();
  const result = output();
  assert.equal(result.events.length, 40);
  assert.equal(result.droppedEvents, 8);
  assert.deepEqual(result.events.slice(-6).map(event => event.resource),
    ['settings', 'deck', 'worker-manifest', 'app-config', 'other-same-origin', 'non-http']);
  assert.doesNotMatch(JSON.stringify(result), /private/);
});

test('a failed page evaluation still emits diagnostics without its potentially private error', async t => {
  const page = createPage();
  const output = capture(t);
  page.evaluate = async () => { throw new Error('private target closed'); };
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'settings-import');
  await diagnostics.report();
  diagnostics.dispose();
  assert.deepEqual(output().state, { unavailable: 'evaluation-failed' });
});

test('failure state tolerates browsers without service workers and does not read page content', async t => {
  const page = createPage();
  const output = capture(t);
  page.evaluate = async callback => runInNewContext(`(${callback})()`, {
    navigator: {},
    document: { readyState: 'loading', querySelector: () => null }
  });
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'settings-import');
  await diagnostics.report();
  diagnostics.dispose();
  assert.deepEqual(output().state, {
    document: 'loading', appElementPresent: false, workerSupported: false,
    controller: null, active: null, waiting: null, installing: null
  });
});

test('a hung renderer cannot prevent the failure report', async t => {
  const page = createPage();
  const output = capture(t);
  page.evaluate = () => new Promise(() => {});
  const diagnostics = createWebKitDiagnostics(page, 'http://127.0.0.1:4173', 'fresh-service-worker-launch');
  await diagnostics.report();
  diagnostics.dispose();
  assert.deepEqual(output().state, { unavailable: 'evaluation-timeout' });
});
