import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../Spellbook/wwwroot/js/storage.js', import.meta.url), 'utf8');

function createHarness(options = {}) {
  const store = new Map();
  const appended = [];
  const clicks = [];
  const removed = [];
  const revoked = [];
  const timers = [];
  const listeners = new Map();
  const windowListeners = new Map();

  const localStorage = {
    getItem: key => (store.has(key) ? store.get(key) : null),
    setItem: (key, value) => {
      if (options.setError) throw options.setError;
      store.set(key, String(value));
    }
  };

  const document = {
    visibilityState: 'visible',
    body: {
      appendChild: node => appended.push(node)
    },
    createElement: tag => {
      const node = {
        tagName: tag.toUpperCase(),
        style: {},
        click: () => clicks.push(node),
        remove: () => removed.push(node)
      };
      return node;
    },
    addEventListener: (name, fn) => listeners.set(name, fn),
    removeEventListener: (name, fn) => {
      if (listeners.get(name) === fn) listeners.delete(name);
    }
  };

  const URL = {
    createObjectURL: blob => {
      URL.lastBlob = blob;
      return 'blob:spellbook-test-1';
    },
    revokeObjectURL: url => revoked.push(url)
  };

  const setTimeout = (fn, delay) => {
    timers.push({ fn, delay });
    return timers.length;
  };

  const window = {
    addEventListener: (name, fn) => windowListeners.set(name, fn),
    removeEventListener: (name, fn) => {
      if (windowListeners.get(name) === fn) windowListeners.delete(name);
    }
  };
  const context = {
    window,
    localStorage,
    document,
    URL,
    Blob,
    File,
    navigator: options.navigator ?? {},
    setTimeout
  };
  vm.runInNewContext(source, context);
  return {
    api: window.spellbookStorage,
    store,
    appended,
    clicks,
    removed,
    revoked,
    timers,
    listeners,
    windowListeners,
    document,
    URL
  };
}

test('storage get and set delegate to localStorage and propagate quota failures', () => {
  const ok = createHarness();
  assert.equal(ok.api.get('spellbook.decks.v1'), null);
  ok.api.set('recovery:example', '[]');
  assert.equal(ok.api.get('recovery:example'), '[]');
  assert.throws(() => ok.api.set('spellbook.decks.v1', '[]'), /cross-tab coordination/);

  const full = createHarness({ setError: new Error('QuotaExceededError') });
  assert.throws(() => full.api.set('recovery:example', '[]'), /QuotaExceededError/);
});

test('download attaches anchor to DOM, triggers click, removes it, and retains blob URL for iOS Safari', async () => {
  const h = createHarness();
  h.api.download('2026-12-05-local-decks-0.1.1.json', '[{"name":"Bolt"}]');

  assert.equal(h.appended.length, 1);
  assert.equal(h.clicks.length, 1);
  assert.equal(h.removed.length, 1);
  const link = h.clicks[0];
  assert.equal(link.download, '2026-12-05-local-decks-0.1.1.json');
  assert.equal(link.href, 'blob:spellbook-test-1');
  assert.equal(link.rel, 'noopener');
  assert.equal(link.style.display, 'none');
  assert.equal(await h.URL.lastBlob.text(), '[{"name":"Bolt"}]');
  assert.equal(h.URL.lastBlob.type, 'application/json');
  assert.equal(h.timers.length, 1);
  assert.ok(h.timers[0].delay >= 60000);
  assert.equal(h.revoked.length, 0);
  h.timers[0].fn();
  assert.deepEqual(h.revoked, ['blob:spellbook-test-1']);
});

test('share uses Web Share API with File payload when supported and handles cancellation', async () => {
  const sharedPayloads = [];
  const h = createHarness({
    navigator: {
      canShare: payload => Array.isArray(payload.files) && payload.files.length === 1,
      share: async payload => { sharedPayloads.push(payload); }
    }
  });

  const outcome = await h.api.share('2026-12-05-local-decks-0.1.1.json', '[]');
  assert.equal(outcome, 'shared');
  assert.equal(sharedPayloads.length, 1);
  assert.equal(sharedPayloads[0].title, '2026-12-05-local-decks-0.1.1.json');
  assert.equal(sharedPayloads[0].files[0].name, '2026-12-05-local-decks-0.1.1.json');
  assert.equal(h.clicks.length, 0);

  const cancelled = createHarness({
    navigator: {
      canShare: () => true,
      share: async () => {
        const err = new Error('User cancelled');
        err.name = 'AbortError';
        throw err;
      }
    }
  });
  assert.equal(await cancelled.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), 'cancelled');
  assert.equal(cancelled.clicks.length, 0);

  const errored = createHarness({
    navigator: {
      canShare: () => true,
      share: async () => { throw new Error('NotAllowedError'); }
    }
  });
  await assert.rejects(() => errored.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), /NotAllowedError/);
});

test('share falls back cleanly to browser download when file sharing is unsupported', async () => {
  const noShare = createHarness({ navigator: {} });
  assert.equal(await noShare.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), 'downloaded');
  assert.equal(noShare.clicks.length, 1);

  const textOnlyShare = createHarness({
    navigator: { share: async () => { throw new Error('Should not be called'); } }
  });
  assert.equal(await textOnlyShare.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), 'downloaded');
  assert.equal(textOnlyShare.clicks.length, 1);

  const cannotShareFiles = createHarness({
    navigator: {
      canShare: () => false,
      share: async () => { throw new Error('Should not be called'); }
    }
  });
  assert.equal(await cannotShareFiles.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), 'downloaded');
  assert.equal(cannotShareFiles.clicks.length, 1);

  const failingCapabilityCheck = createHarness({
    navigator: {
      canShare: () => { throw new Error('Capability check unavailable'); },
      share: async () => { throw new Error('Should not be called'); }
    }
  });
  assert.equal(await failingCapabilityCheck.api.share('2026-12-05-local-decks-0.1.1.json', '[]'), 'downloaded');
  assert.equal(failingCapabilityCheck.clicks.length, 1);
});

test('clicking an enabled file input resets its value so re-selecting the same file fires change', () => {
  const h = createHarness();
  const clickHandler = h.listeners.get('click');
  assert.equal(typeof clickHandler, 'function');

  const enabledFile = { tagName: 'INPUT', type: 'file', disabled: false, value: 'C:\\fakepath\\backup.json' };
  clickHandler({ target: enabledFile });
  assert.equal(enabledFile.value, '');

  const disabledFile = { tagName: 'INPUT', type: 'file', disabled: true, value: 'C:\\fakepath\\backup.json' };
  clickHandler({ target: disabledFile });
  assert.equal(disabledFile.value, 'C:\\fakepath\\backup.json');

  const textInput = { tagName: 'INPUT', type: 'text', disabled: false, value: 'Alpha' };
  clickHandler({ target: textInput });
  assert.equal(textInput.value, 'Alpha');
});

test('subscribe notifies on matching storage and visibility changes and cleans up on unsubscribe', () => {
  const h = createHarness();
  const calls = [];
  const dotNetRef = {
    invokeMethodAsync: method => {
      calls.push(method);
      return Promise.resolve();
    }
  };

  const id = h.api.subscribe('spellbook.decks.v1', dotNetRef);
  assert.ok(id > 0);

  const onStorage = h.windowListeners.get('storage');
  const onVisibility = h.listeners.get('visibilitychange');
  assert.equal(typeof onStorage, 'function');
  assert.equal(typeof onVisibility, 'function');

  onStorage({ key: 'other.key' });
  assert.equal(calls.length, 0);

  onStorage({ key: 'spellbook.decks.v1' });
  onStorage({ key: null });
  assert.deepEqual(calls, ['OnStorageChanged', 'OnStorageChanged']);

  h.document.visibilityState = 'hidden';
  onVisibility();
  assert.equal(calls.length, 2);

  h.document.visibilityState = 'visible';
  onVisibility();
  assert.equal(calls.length, 3);

  h.api.unsubscribe(id);
  h.api.unsubscribe(999);
  assert.equal(h.windowListeners.has('storage'), false);
  assert.equal(h.listeners.has('visibilitychange'), false);
});
