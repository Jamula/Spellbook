import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import vm from 'node:vm';

const source = await readFile(new URL('../Spellbook/wwwroot/js/storage.js', import.meta.url), 'utf8');

function client(localStorage, navigator) {
  const window = {};
  vm.runInNewContext(source, { window, localStorage, navigator });
  return window.spellbookStorage;
}

function storage(initial = {}) {
  const data = new Map(Object.entries(initial));
  return {
    get length() { return data.size; },
    key(index) { return [...data.keys()][index] ?? null; },
    getItem(key) { return data.get(key) ?? null; },
    setItem(key, value) { data.set(key, value); },
    removeItem(key) { data.delete(key); }
  };
}

test('keys filters by exact prefix and remove affects only the specified key', () => {
  const api = client(storage({
    'recovery:alice:1': 'alice draft',
    'recovery:alice:2': 'second draft',
    'recovery:bob:1': 'bob draft',
    'unrelated': 'keep'
  }));
  assert.deepEqual([...api.keys('recovery:alice:')], ['recovery:alice:1', 'recovery:alice:2']);
  api.remove('recovery:alice:1');
  api.remove('missing');
  assert.deepEqual([...api.keys('recovery:alice:')], ['recovery:alice:2']);
  assert.deepEqual([...api.keys('missing:')], []);
  assert.equal(api.get('recovery:bob:1'), 'bob draft');
  assert.equal(api.get('unrelated'), 'keep');
  api.set('recovery:alice:3', 'new draft');
  assert.equal(api.get('recovery:alice:3'), 'new draft');
});

test('invalid prefixes and unavailable localStorage fail closed', () => {
  const api = client(storage());
  for (const prefix of ['', null, undefined, 42]) {
    assert.throws(() => api.keys(prefix), /nonempty storage prefix/);
  }
  const blocked = client({
    get length() { throw new Error('storage denied'); },
    removeItem() { throw new Error('storage denied'); }
  });
  assert.throws(() => blocked.keys('recovery:'), /storage denied/);
  assert.throws(() => blocked.remove('recovery:alice:1'), /storage denied/);
});

test('deck compare exchange serializes competing tabs under the same exclusive Web Lock', async () => {
  const data = storage({ 'spellbook.decks.v1': 'original' });
  let queue = Promise.resolve();
  const names = [];
  const navigator = { locks: { request(name, options, action) {
    names.push([name, options.mode]);
    const result = queue.then(action);
    queue = result.catch(() => {});
    return result;
  } } };
  const a = client(data, navigator);
  const b = client(data, navigator);
  assert.deepEqual(await Promise.all([
    a.compareExchangeDecks('spellbook.decks.v1', 'first', 'original'),
    b.compareExchangeDecks('spellbook.decks.v1', 'second', 'original')
  ]), [true, false]);
  assert.equal(data.getItem('spellbook.decks.v1'), 'first');
  assert.deepEqual(names, [['spellbook.decks.v1', 'exclusive'], ['spellbook.decks.v1', 'exclusive']]);
  assert.equal(await b.compareExchangeDecks('spellbook.decks.v1', 'merged', 'first'), true);
  assert.equal(data.getItem('spellbook.decks.v1'), 'merged');
});

test('unsupported coordination, storage denial and quota failures do not fall back to unsafe deck writes', async () => {
  const key = 'spellbook.decks.v1';
  const data = storage({ [key]: 'keep raw' });
  for (const navigator of [undefined, {}, { locks: {} }]) {
    await assert.rejects(client(data, navigator).compareExchangeDecks(key, 'replace', 'keep raw'), /unavailable/);
    assert.equal(data.getItem(key), 'keep raw');
  }
  const navigator = { locks: { request: async (_key, _options, action) => action() } };
  const api = client(data, navigator);
  await assert.rejects(api.compareExchangeDecks('wrong key', 'replace', null), /Invalid deck storage key/);
  assert.throws(() => api.set(key, 'unsafe'), /cross-tab coordination/);
  for (const failingOperation of ['getItem', 'setItem']) {
    const failing = { ...data, [failingOperation]() { throw new Error('Storage denied or quota exceeded'); } };
    await assert.rejects(client(failing, navigator).compareExchangeDecks(key, 'replace', 'keep raw'), /denied or quota/);
    assert.equal(data.getItem(key), 'keep raw');
  }
  data.removeItem(key);
  assert.equal(await api.compareExchangeDecks(key, 'resurrect', 'keep raw'), false);
  assert.equal(data.getItem(key), null);
});
