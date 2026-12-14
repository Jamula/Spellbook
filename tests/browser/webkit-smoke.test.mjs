import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { webkit, devices } from 'playwright';
import { buildUnplayableHevcMov } from '../helpers/playable-mov.mjs';

const origin = process.env.SPELLBOOK_TEST_ORIGIN ?? 'http://127.0.0.1:4173';
const appOrigin = new URL(origin).origin;
const sampleCardImagePng = readFileSync('Spellbook/wwwroot/icons/spellbook-192.png');
const sampleIosMovBytes = readFileSync('tests/fixtures/synthetic-ios-sample.mov');
const browser = await webkit.launch({ headless: true });
const cleanupServers = [];

async function crossTabPages(seed) {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin, acceptDownloads: true });
  await context.route('**/*', route =>
    new URL(route.request().url()).origin === appOrigin ? route.continue() : route.abort());
  const first = await context.newPage();
  first.on('pageerror', error => console.error('Cross-tab first-page error:', error));
  await openAppReady(first);
  await first.evaluate(decks => localStorage.setItem('spellbook.decks.v1', JSON.stringify(decks)), seed);
  await first.reload();
  await first.getByRole('button', { name: 'Create deck' }).waitFor();
  const second = await context.newPage();
  second.on('pageerror', error => console.error('Cross-tab second-page error:', error));
  await openAppReady(second);
  return { context, first, second };
}

function syntheticDeck(name, suffix) {
  return {
    id: `00000000-0000-0000-0000-${suffix.padStart(12, '0')}`,
    name, format: 'Modern', updatedUtc: '2026-01-01T00:00:00Z', cards: []
  };
}

async function storedDecks(page) {
  return page.evaluate(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')));
}

async function pauseNextDeckWrite(page) {
  await page.evaluate(() => {
    window.deckWriteReady = false;
    window.releaseDeckWrite = undefined;
    window.pauseDeckWrite = true;
    if (window.deckWriteProbeInstalled) return;
    window.deckWriteProbeInstalled = true;
    const save = window.spellbookStorage.compareExchangeDecks;
    window.deckWriteLog = [];
    window.spellbookStorage.compareExchangeDecks = async (...args) => {
      if (window.pauseDeckWrite) {
        window.pauseDeckWrite = false;
        window.deckWriteReady = true;
        await new Promise(resolve => { window.releaseDeckWrite = resolve; });
      }
      window.deckWriteLog.push(['requested', args]);
      const result = await save(...args);
      window.deckWriteLog.push(['result', result]);
      return result;
    };
  });
}
after(async () => {
  await browser.close();
  await Promise.all(cleanupServers.map(stopServer));
});

function createTestContext(options) {
  return browser.newContext({ ...options, serviceWorkers: 'block' });
}

async function openAppReady(page) {
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  const create = page.getByRole('button', { name: 'Create deck' });
  try {
    await create.waitFor({ timeout: 12000 });
  } catch {
    // WebKit WASM bootstrap can lag on a cold, loaded CI runner. One reload
    // verifies the app recovers rather than accepting a permanently blank page.
    console.warn('WebKit bootstrap was delayed; retrying once after reload');
    await page.reload({ waitUntil: 'domcontentloaded' });
    await create.waitFor({ timeout: 20000 });
  }
}

async function waitForServer(url, child) {
  for (let attempt = 0; attempt < 100; attempt++) {
    if (hasExited(child)) {
      throw new Error(`Static server exited with code ${child.exitCode ?? 'unknown'} and signal ${child.signalCode ?? 'none'}.`);
    }
    try {
      if ((await fetch(url)).ok) return;
    } catch {
      // The child may still be binding its loopback port.
    }
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error(`Static server did not become ready at ${url}.`);
}

async function stopServer(child) {
  if (hasExited(child)) return;
  await new Promise(resolve => {
    child.once('exit', resolve);
    child.kill();
  });
}

function hasExited(child) {
  return child.exitCode !== null || child.signalCode !== null;
}

function startStaticServer(port, { workerless = false, failReplacementShell = false } = {}) {
  return spawn(process.execPath, ['tests/browser/serve-static.mjs'], {
    env: {
      ...process.env,
      PORT: String(port),
      SPELLBOOK_STATIC_ROOT: process.env.SPELLBOOK_STATIC_ROOT ?? 'publish/wwwroot',
      SPELLBOOK_TEST_WORKERLESS: workerless ? '1' : '0',
      SPELLBOOK_TEST_WORKERLESS_FAIL_REPLACEMENT: failReplacementShell ? '1' : '0'
    },
    stdio: 'ignore'
  });
}

function navigateFrame(page, path) {
  return page.evaluate(pathname => new Promise((resolve, reject) => {
    const frame = document.createElement('iframe');
    const timeout = setTimeout(() => {
      frame.remove();
      reject(new Error(`Frame navigation timed out for ${pathname}`));
    }, 30000);
    frame.hidden = true;
    frame.addEventListener('load', () => {
      clearTimeout(timeout);
      const deployment = frame.contentDocument
        ?.querySelector('meta[name="spellbook-test-deployment"]')
        ?.getAttribute('content') ?? null;
      frame.remove();
      resolve(deployment);
    }, { once: true });
    frame.addEventListener('error', () => {
      clearTimeout(timeout);
      frame.remove();
      reject(new Error(`Frame navigation failed for ${pathname}`));
    }, { once: true });
    frame.src = pathname;
    document.body.append(frame);
  }), path);
}

test('cross-tab stale create rename delete and card edits preserve unrelated changes in real WebKit pages', { timeout: 150000 }, async () => {
  const { context, first: a, second: b } = await crossTabPages([
    syntheticDeck('Original', '1'), syntheticDeck('Delete me', '2')
  ]);
  try {
    await a.getByRole('textbox', { name: 'New deck name' }).fill('Created in A');
    await a.getByRole('button', { name: 'Create deck' }).click();
    await a.getByRole('heading', { name: 'Created in A', level: 1 }).waitFor();
    await b.getByRole('textbox', { name: 'Deck name for Original', exact: true }).fill('Renamed in B');
    await b.getByRole('textbox', { name: 'Deck name for Original', exact: true }).press('Tab');
    await b.getByText('Deck name saved.', { exact: true }).waitFor();
    assert.deepEqual((await storedDecks(a)).map(d => d.name).sort(), ['Created in A', 'Delete me', 'Renamed in B']);

    await a.getByRole('combobox', { name: 'Card name', exact: true }).fill('Synthetic local card');
    await a.getByRole('button', { name: 'Add', exact: true }).click();
    await a.getByText('Synthetic local card', { exact: true }).waitFor();
    await b.getByRole('button', { name: 'Delete deck Delete me', exact: true }).click();
    await b.getByRole('button', { name: 'Delete deck Delete me', exact: true }).waitFor({ state: 'detached' });
    await a.getByLabel('Deck name', { exact: true }).fill('A after deletion');
    await a.getByLabel('Deck name', { exact: true }).press('Tab');
    await a.waitForFunction(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')).some(d => d.name === 'A after deletion'));
    const saved = await storedDecks(a);
    assert.deepEqual(saved.map(d => d.name).sort(), ['A after deletion', 'Renamed in B']);
    assert.equal(saved.find(d => d.name === 'A after deletion').cards[0].name, 'Synthetic local card');
    await b.reload();
    await b.getByRole('textbox', { name: 'Deck name for A after deletion', exact: true }).waitFor();
    assert.equal(await b.getByRole('textbox', { name: 'Deck name for Delete me', exact: true }).count(), 0);
  } catch (error) {
    console.error('Cross-tab page A:', await a.locator('body').innerText());
    console.error('Cross-tab page B:', await b.locator('body').innerText());
    console.error('Cross-tab saved decks:', await a.evaluate(() => localStorage.getItem('spellbook.decks.v1')));
    throw error;
  } finally { await context.close(); }
});

test('cross-tab simultaneous creates retry the actual browser lock compare exchange', { timeout: 150000 }, async () => {
  const { context, first: a, second: b } = await crossTabPages([syntheticDeck('Original', '1')]);
  try {
    await Promise.all([pauseNextDeckWrite(a), pauseNextDeckWrite(b)]);
    await a.getByRole('textbox', { name: 'New deck name' }).fill('Concurrent A');
    await b.getByRole('textbox', { name: 'New deck name' }).fill('Concurrent B');
    await Promise.all([a.getByRole('button', { name: 'Create deck' }).click(), b.getByRole('button', { name: 'Create deck' }).click()]);
    await Promise.all([a.waitForFunction(() => window.deckWriteReady), b.waitForFunction(() => window.deckWriteReady)]);
    await Promise.all([a.evaluate(() => window.releaseDeckWrite()), b.evaluate(() => window.releaseDeckWrite())]);
    await a.getByRole('heading', { name: 'Concurrent A', level: 1 }).waitFor({ timeout: 15000 });
    await b.getByRole('heading', { name: 'Concurrent B', level: 1 }).waitFor({ timeout: 15000 });
    assert.deepEqual((await storedDecks(a)).map(d => d.name).sort(), ['Concurrent A', 'Concurrent B', 'Original']);
    const results = [...await a.evaluate(() => window.deckWriteLog), ...await b.evaluate(() => window.deckWriteLog)]
      .filter(entry => entry[0] === 'result').map(entry => entry[1]);
    assert.equal(results.filter(result => result === false).length, 1);
    assert.equal(results.filter(result => result === true).length, 2);
  } catch (error) {
    console.error('Concurrent create page A:', await a.locator('body').innerText());
    console.error('Concurrent create page B:', await b.locator('body').innerText());
    console.error('Concurrent create storage:', await a.evaluate(() => localStorage.getItem('spellbook.decks.v1')));
    console.error('Concurrent create A writes:', await a.evaluate(() => window.deckWriteLog));
    console.error('Concurrent create B writes:', await b.evaluate(() => window.deckWriteLog));
    throw error;
  } finally { await context.close(); }
});

test('cross-tab same-deck conflict downloads unsaved intent without replacing the winning card edit', { timeout: 150000 }, async () => {
  const deck = syntheticDeck('Shared deck', '1');
  const { context, first: a, second: b } = await crossTabPages([deck]);
  try {
    await Promise.all([a.goto(`/deck/${deck.id}`), b.goto(`/deck/${deck.id}`)]);
    await Promise.all([a.getByLabel('Deck name', { exact: true }).waitFor(), b.getByLabel('Deck name', { exact: true }).waitFor()]);
    await pauseNextDeckWrite(b);
    await b.getByLabel('Deck name', { exact: true }).fill('Unsaved B rename');
    await b.getByLabel('Deck name', { exact: true }).press('Tab');
    await b.waitForFunction(() => window.deckWriteReady);
    await a.getByRole('combobox', { name: 'Card name', exact: true }).fill('Winning A card');
    await a.getByRole('button', { name: 'Add', exact: true }).click();
    await a.getByText('Winning A card', { exact: true }).waitFor();
    await b.evaluate(() => window.releaseDeckWrite());
    await b.locator('[aria-label="Unsaved deck conflict"]').waitFor();
    const winner = await storedDecks(a);
    assert.equal(winner[0].name, 'Shared deck');
    assert.equal(winner[0].cards[0].name, 'Winning A card');
    const downloadEvent = b.waitForEvent('download');
    await b.getByRole('button', { name: 'Download unsaved changes' }).click();
    const download = await downloadEvent;
    const stream = await download.createReadStream();
    const chunks = [];
    for await (const chunk of stream) chunks.push(chunk);
    const unsaved = JSON.parse(Buffer.concat(chunks).toString('utf8'));
    assert.equal(unsaved[0].name, 'Unsaved B rename');
    assert.deepEqual(unsaved[0].cards, []);
    assert.deepEqual(await storedDecks(b), winner);
    await b.getByRole('button', { name: 'Reload saved decks' }).click();
    await b.getByText('Winning A card', { exact: true }).waitFor();
    assert.equal(await b.locator('[aria-label="Unsaved deck conflict"]').count(), 0);
  } finally { await context.close(); }
});

test('cross-tab JSON and text imports preserve a simultaneous create update and deletion', { timeout: 150000 }, async () => {
  const { context, first: a, second: b } = await crossTabPages([
    syntheticDeck('Original', '1'), syntheticDeck('Delete me', '2')
  ]);
  try {
    await b.goto('/settings');
    await b.getByLabel('Import JSON backup').waitFor();
    await pauseNextDeckWrite(b);
    await b.getByLabel('Import JSON backup').setInputFiles({
      name: 'synthetic.json', mimeType: 'application/json',
      buffer: Buffer.from(JSON.stringify([syntheticDeck('JSON import', '3')]))
    });
    await b.waitForFunction(() => window.deckWriteReady);
    await a.getByRole('button', { name: 'Delete deck Delete me', exact: true }).click();
    await a.getByRole('button', { name: 'Delete deck Delete me', exact: true }).waitFor({ state: 'detached' });
    await b.evaluate(() => window.releaseDeckWrite());
    await b.getByText('Imported 1 deck(s).', { exact: true }).waitFor();

    const transfer = b.locator('.decklist-transfer');
    await transfer.locator('textarea').fill('2 Synthetic Swamp');
    await transfer.getByLabel('Imported deck name').fill('Text import');
    await transfer.getByRole('button', { name: 'Review deck list', exact: true }).click();
    await transfer.getByRole('checkbox').check();
    await pauseNextDeckWrite(b);
    await transfer.getByRole('button', { name: 'Import reviewed deck', exact: true }).click();
    await b.waitForFunction(() => window.deckWriteReady);
    await a.getByRole('textbox', { name: 'Deck name for Original', exact: true }).fill('Concurrent rename');
    await a.getByRole('textbox', { name: 'Deck name for Original', exact: true }).press('Tab');
    await a.getByText('Deck name saved.', { exact: true }).waitFor();
    await a.getByRole('textbox', { name: 'New deck name' }).fill('Concurrent create');
    await a.getByRole('button', { name: 'Create deck' }).click();
    await a.getByRole('heading', { name: 'Concurrent create', level: 1 }).waitFor();
    await b.evaluate(() => window.releaseDeckWrite());
    await transfer.getByText('Deck list imported as a new deck.', { exact: true }).waitFor();
    const saved = await storedDecks(a);
    assert.deepEqual(saved.map(d => d.name).sort(), ['Concurrent create', 'Concurrent rename', 'JSON import', 'Text import']);
    assert.equal(saved.find(d => d.name === 'Text import').cards[0].quantity, 2);
  } catch (error) {
    console.error('Concurrent import page A:', await a.locator('body').innerText());
    console.error('Concurrent import page B:', await b.locator('body').innerText());
    console.error('Concurrent import storage:', await a.evaluate(() => localStorage.getItem('spellbook.decks.v1')));
    console.error('Concurrent import B writes:', await b.evaluate(() => window.deckWriteLog));
    throw error;
  } finally { await context.close(); }
});

test('cross-tab damaged removed quota and unsupported storage paths retain raw data and show recovery', { timeout: 180000 }, async () => {
  const seed = [syntheticDeck('Original', '1')];
  const { context, first: a, second: b } = await crossTabPages(seed);
  try {
    for (const scenario of ['damaged', 'removed', 'quota', 'unsupported']) {
      await a.evaluate(decks => localStorage.setItem('spellbook.decks.v1', JSON.stringify(decks)), seed);
      await b.reload();
      await b.getByRole('textbox', { name: 'Deck name for Original', exact: true }).waitFor();
      if (scenario === 'damaged') await a.evaluate(() => localStorage.setItem('spellbook.decks.v1', 'raw damaged data'));
      if (scenario === 'removed') await a.evaluate(() => localStorage.removeItem('spellbook.decks.v1'));
      if (scenario === 'quota') await b.evaluate(() => {
        const set = Storage.prototype.setItem;
        Storage.prototype.setItem = function (key, value) {
          if (key === 'spellbook.decks.v1') throw new DOMException('Synthetic quota exceeded', 'QuotaExceededError');
          return set.call(this, key, value);
        };
      });
      if (scenario === 'unsupported') await b.evaluate(() => Object.defineProperty(navigator, 'locks', { value: undefined }));
      const before = await a.evaluate(() => localStorage.getItem('spellbook.decks.v1'));
      await b.getByRole('textbox', { name: 'Deck name for Original', exact: true }).fill(`Pending ${scenario}`);
      await b.getByRole('textbox', { name: 'Deck name for Original', exact: true }).press('Tab');
      if (scenario === 'damaged' || scenario === 'removed') {
        await b.locator('[aria-label="Unsaved deck conflict"]').waitFor();
      } else {
        await b.getByRole('status').filter({ hasText: scenario === 'quota' ? 'Synthetic quota exceeded' : 'Safe cross-tab saving is unavailable' }).waitFor();
      }
      assert.equal(await a.evaluate(() => localStorage.getItem('spellbook.decks.v1')), before, scenario);
    }
  } finally { await context.close(); }
});

test('cross-tab recovery cannot replace another pages newly restored valid collection', { timeout: 150000 }, async () => {
  const { context, first: a, second: b } = await crossTabPages([]);
  try {
    await a.evaluate(() => localStorage.setItem('spellbook.decks.v1', 'damaged raw data'));
    await Promise.all([a.goto('/settings'), b.goto('/settings')]);
    await Promise.all([a.getByLabel('I understand restoring a backup will replace unreadable data.').check(),
      b.getByLabel('I understand restoring a backup will replace unreadable data.').check()]);
    await pauseNextDeckWrite(b);
    await b.getByLabel('Restore JSON backup').setInputFiles({
      name: 'pending.json', mimeType: 'application/json',
      buffer: Buffer.from(JSON.stringify([syntheticDeck('Pending restore', '2')]))
    });
    await b.waitForFunction(() => window.deckWriteReady);
    await a.getByLabel('Restore JSON backup').setInputFiles({
      name: 'winner.json', mimeType: 'application/json',
      buffer: Buffer.from(JSON.stringify([syntheticDeck('Winning restore', '1')]))
    });
    await a.getByText('Restored 1 deck(s).', { exact: true }).waitFor();
    await b.evaluate(() => window.releaseDeckWrite());
    await b.locator('[aria-label="Unsaved deck conflict"]').waitFor();
    assert.deepEqual((await storedDecks(a)).map(d => d.name), ['Winning restore']);
    assert.match(await b.locator('[aria-label="Unsaved deck conflict"]').textContent(), /changed since recovery was opened/);
  } finally { await context.close(); }
});


test('mobile WebKit loads Spellbook with PWA metadata and local icon', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    const response = await page.goto('/', { waitUntil: 'domcontentloaded' });
    assert.equal(response.status(), 200);
    await page.getByRole('heading', { name: 'My decks' }).waitFor({ timeout: 30000 });
    await page.getByRole('button', { name: 'Create deck' }).waitFor({ timeout: 30000 });
    assert.equal(await page.locator('link[rel="manifest"]').getAttribute('href'), 'manifest.webmanifest');
    assert.equal(await page.locator('meta[name="apple-mobile-web-app-title"]').getAttribute('content'), 'Spellbook');
    const manifestResponse = await page.request.get('/manifest.webmanifest');
    assert.equal(manifestResponse.status(), 200);
    const manifest = await manifestResponse.json();
    assert.equal(manifest.display, 'standalone');
    assert.equal(manifest.start_url, '/');
    assert.equal(manifest.scope, '/');
    assert.ok(manifest.icons.some(icon => icon.src === '/icons/spellbook.svg'));
    assert.ok(manifest.icons.some(icon => icon.src === '/icons/spellbook-192.png'));
    assert.ok(manifest.icons.some(icon => icon.src === '/icons/spellbook-512.png'));
    assert.equal((await page.request.get('/icons/spellbook.svg')).status(), 200);
    assert.equal((await page.request.get('/icons/spellbook-192.png')).status(), 200);
    assert.equal((await page.request.get('/icons/spellbook-512.png')).status(), 200);
    // A successful HTTP response does not prove an icon is a decodable image.
    for (const size of [192, 512]) {
      const dimensions = await page.evaluate(async size => {
        const img = new Image();
        img.src = `/icons/spellbook-${size}.png`;
        await img.decode();
        return [img.naturalWidth, img.naturalHeight];
      }, size);
      assert.deepEqual(dimensions, [size, size]);
    }
    assert.equal(await page.locator('link[rel="apple-touch-icon"]').getAttribute('href'), 'icons/spellbook-192.png');
  } finally {
    await context.close();
  }
});

test('iPhone WebKit loads the installed app shell offline and preserves local edits', async () => {
  const offlineOrigin = 'http://127.0.0.1:4181';
  let server = startStaticServer(4181);
  let context;
  try {
    await waitForServer(offlineOrigin, server);
    context = await browser.newContext({ ...devices['iPhone 13'], baseURL: offlineOrigin });
    const page = await context.newPage();
    await page.goto('/', { waitUntil: 'domcontentloaded' });
    await page.getByRole('button', { name: 'Create deck' }).waitFor({ timeout: 30000 });
    const workerUrl = await page.evaluate(async () => {
      const registration = await Promise.race([
        navigator.serviceWorker.ready,
        new Promise((_, reject) => setTimeout(
          () => reject(new Error('Service worker did not become ready.')), 60000))
      ]);
      if (!navigator.serviceWorker.controller) {
        await Promise.race([
          new Promise(resolve => navigator.serviceWorker.addEventListener(
            'controllerchange', resolve, { once: true })),
          new Promise((_, reject) => setTimeout(
            () => reject(new Error('Service worker did not control the page.')), 30000))
        ]);
      }
      return registration.active?.scriptURL;
    });
    assert.equal(new URL(workerUrl).pathname, '/service-worker.js');

    await page.getByRole('textbox', { name: 'New deck name' }).fill('Offline WebKit deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('heading', { name: 'Offline WebKit deck', level: 1 }).waitFor();

    const apiPage = await context.newPage();
    const apiResponse = await apiPage.goto('/api/feedback-media/synthetic.mov', {
      waitUntil: 'commit'
    });
    assert.equal(apiResponse.status(), 404);
    await apiPage.close();

    await stopServer(server);
    await page.reload({ waitUntil: 'commit', timeout: 30000 });
    await page.getByRole('heading', { name: 'Offline WebKit deck', level: 1 }).waitFor({ timeout: 30000 });
    await context.setOffline(true);
    await page.getByRole('combobox', { name: 'Card name' }).fill('Offline WebKit card');
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.getByText('Offline WebKit card', { exact: true }).first().waitFor();
    assert.match(await page.evaluate(() => localStorage.getItem('spellbook.decks.v1')), /Offline WebKit card/);

    await context.setOffline(false);
    server = startStaticServer(4181, { workerless: true, failReplacementShell: true });
    await waitForServer(offlineOrigin, server);
    assert.equal(await navigateFrame(page, '/rollback-failure'), null);
    assert.equal(await page.evaluate(() => navigator.serviceWorker.getRegistrations().then(items => items.length)), 1);
    assert.equal(await page.locator('meta[name="spellbook-test-deployment"]').count(), 0);
    assert.notEqual(await page.evaluate(() => caches.keys().then(names => names.length)), 0);
    await stopServer(server);

    server = startStaticServer(4181, { workerless: true });
    await waitForServer(offlineOrigin, server);
    assert.deepEqual(
      await Promise.all([
        navigateFrame(page, '/rollback-success-one'),
        navigateFrame(page, '/rollback-success-two')
      ]),
      ['workerless', 'workerless']
    );
    assert.equal(await page.evaluate(() => navigator.serviceWorker.getRegistrations().then(items => items.length)), 0);
    assert.equal(await page.evaluate(() => caches.keys().then(names => names.length)), 0);
    assert.match(
      await page.evaluate(() => fetch('/js/storage.js', { cache: 'no-store' }).then(response => response.text())),
      /spellbook-test-deployment: workerless/
    );
    const deckUrl = page.url();
    await page.close();
    const workerlessPage = await context.newPage();
    await workerlessPage.goto(deckUrl, { waitUntil: 'commit', timeout: 30000 });
    await workerlessPage.getByText('Offline WebKit card', { exact: true }).first().waitFor({ timeout: 30000 });
    assert.equal(await workerlessPage.evaluate(() => navigator.serviceWorker.controller), null);
  } finally {
    if (hasExited(server)) {
      server = startStaticServer(4181);
      await waitForServer(offlineOrigin, server);
    }
    await context?.close();
    cleanupServers.push(server);
  }
});

test('iPhone WebKit creates a deck, edits a card and persists after reload', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    await page.route('https://api.scryfall.com/**', route => {
      const url = new URL(route.request().url());
      const name = url.pathname === '/cards/named' ? (url.searchParams.get('exact') ?? 'Avacyn, Angel of Hope') : 'Avacyn, Angel of Hope';
      const card = {
        object: 'card', name, cmc: 8, mana_cost: '{5}{W}{W}{W}', type_line: 'Legendary Creature — Angel',
        colors: ['W'], image_uris: { small: 'https://cards.scryfall.io/small/front/a/b/avacyn.jpg' },
        scryfall_uri: 'https://scryfall.com/card/avr/6/avacyn-angel-of-hope'
      };
      return route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify(url.pathname === '/cards/named' ? card : { object: 'list', data: [card] })
      });
    });
    await page.route('https://cards.scryfall.io/**', route => route.fulfill({
      status: 200,
      contentType: 'image/png',
      body: sampleCardImagePng
    }));
    await openAppReady(page);
    await page.getByRole('button', { name: 'Create deck' }).waitFor({ timeout: 30000 });
    await page.getByRole('textbox', { name: 'New deck name' }).fill('WebKit smoke deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('heading', { name: 'WebKit smoke deck', level: 1 }).waitFor();
    await page.getByRole('combobox', { name: 'Card name' }).fill('Avacyn, Angel of Hope');
    await page.getByRole('option', { name: 'Avacyn, Angel of Hope' }).click();
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.getByText('Avacyn, Angel of Hope', { exact: true }).first().waitFor();
    const avacynImg = page.getByRole('img', { name: 'Card image for Avacyn, Angel of Hope' });
    await avacynImg.waitFor();
    await page.waitForFunction(() => {
      const img = document.querySelector('img.visual-card-art');
      return Boolean(img && img.complete && img.naturalWidth > 0);
    });
    assert.equal(await page.locator('.mana-symbol').count(), 4);
    await page.getByRole('button', { name: 'List', exact: true }).click();
    await page.locator('.card-rows.list-mode').waitFor();
    assert.equal(await page.locator('.visual-card-art').count(), 0);
    await page.getByRole('button', { name: 'Visual', exact: true }).click();
    await page.locator('.card-rows.visual-mode').waitFor();

    await page.getByRole('button', { name: 'Edit card name for Avacyn, Angel of Hope' }).click();
    await page.getByRole('textbox', { name: 'New card name for Avacyn, Angel of Hope' }).fill('Avacyn of Providence');
    await page.getByRole('button', { name: 'Save card name for Avacyn, Angel of Hope' }).click();
    await page.getByText('Card name verified and saved').waitFor();
    await page.getByRole('button', { name: 'Delete deck', exact: true }).click();
    await page.getByText('Delete this deck permanently? This cannot be undone.').waitFor();
    await page.getByRole('button', { name: 'Cancel', exact: true }).click();
    await openAppReady(page);
    const openDeck = page.getByRole('button', { name: /^Open deck/ });
    await openDeck.waitFor({ timeout: 30000 });
    await openDeck.click();
    await page.getByRole('heading', { name: 'WebKit smoke deck', level: 1 }).waitFor({ timeout: 30000 });
    await page.getByText('Avacyn of Providence', { exact: true }).first().waitFor();
    assert.match(await page.locator('.brand-version').innerText(), /^v0\.1\.\d+/);
  } finally {
    await context.close();
  }
});

test('iPhone WebKit can find deck-list interchange under Settings Import', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    await page.getByRole('textbox', { name: 'New deck name' }).fill('Existing mobile deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('heading', { name: 'Existing mobile deck', level: 1 }).waitFor();

    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Decks', exact: true }).click();
    await page.getByRole('heading', { name: 'My decks' }).waitFor();
    assert.equal(await page.locator('.decklist-transfer').count(), 0);
    assert.equal(await page.getByText('Back up your decks').count(), 0);
    assert.equal(await page.getByRole('button', { name: 'Export JSON backup' }).count(), 0);

    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Settings' }).click();
    await page.getByRole('heading', { name: 'Import', level: 2 }).waitFor();
    await page.getByRole('heading', { name: 'Deck-list import and export', level: 3 }).waitFor();
    await page.getByText('Supported formats:').waitFor();
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true);

    const deckNameInput = page.getByRole('textbox', { name: 'Imported deck name' });
    const deckListInput = page.getByRole('textbox', { name: 'Deck list' });
    await deckListInput.fill('Not a valid card line');
    await page.getByRole('button', { name: 'Review deck list' }).click();
    await page.locator('.decklist-transfer [role="alert"]').waitFor();
    assert.match(await page.locator('.decklist-transfer [role="alert"]').innerText(), /expected a quantity/i);
    assert.equal(await deckListInput.inputValue(), 'Not a valid card line');
    const exportSelect = page.getByRole('combobox', { name: 'Deck to export' });
    assert.deepEqual(await exportSelect.locator('option').allInnerTexts(), ['Existing mobile deck']);

    await deckNameInput.fill('Mobile Imported Deck');
    await deckListInput.fill('4 Lightning Bolt\nSideboard\n2 Negate');
    await page.getByRole('button', { name: 'Review deck list' }).click();
    await page.getByText('4 × Lightning Bolt · Main').waitFor();
    await page.getByText('2 × Negate · Sideboard').waitFor();
    assert.equal(await page.getByRole('button', { name: 'Import reviewed deck' }).isDisabled(), true);
    await page.getByRole('checkbox', { name: /I reviewed the card names/ }).check();
    await page.getByRole('button', { name: 'Import reviewed deck' }).click();
    await page.locator('.decklist-transfer [role="status"]').getByText('Deck list imported as a new deck.').waitFor();
    assert.deepEqual(await exportSelect.locator('option').allInnerTexts(), ['Existing mobile deck', 'Mobile Imported Deck']);

    await page.evaluate(() => {
      window.__spellbookExportCapture = [];
      const original = window.spellbookStorage.download;
      window.spellbookStorage.download = (filename, content, contentType) => {
        window.__spellbookExportCapture.push({ filename, content, contentType });
        return original(filename, content, contentType);
      };
    });
    await exportSelect.selectOption({ label: 'Mobile Imported Deck' });
    await page.getByRole('button', { name: 'Export deck TXT' }).click();
    await page.locator('.decklist-transfer [role="status"]').getByText(/Deck list exported/).waitFor();
    await page.getByRole('button', { name: 'Export deck CSV' }).click();
    const exports = await page.evaluate(() => window.__spellbookExportCapture);
    assert.equal(exports.length, 2);
    assert.equal(exports[0].filename, 'spellbook-deck.txt');
    assert.match(exports[0].content, /4 Lightning Bolt/);
    assert.match(exports[0].content, /Sideboard[\r\n]+2 Negate/);
    assert.equal(exports[1].filename, 'spellbook-deck.csv');
    assert.match(exports[1].content, /4,"Lightning Bolt","Main"/);
    assert.match(exports[1].content, /2,"Negate","Sideboard"/);

    const expectedDecks = ['Existing mobile deck', 'Mobile Imported Deck'];
    for (const [roundTripName, content] of [['Round Trip TXT', exports[0].content], ['Round Trip CSV', exports[1].content]]) {
      await deckNameInput.fill(roundTripName);
      await deckListInput.fill(content);
      await page.getByRole('button', { name: 'Review deck list' }).click();
      await page.getByRole('heading', { name: `Review: ${roundTripName} · 6 cards`, level: 3 }).waitFor();
      await page.getByText('4 × Lightning Bolt · Main').waitFor();
      await page.getByText('2 × Negate · Sideboard').waitFor();
      assert.equal(await page.getByRole('button', { name: 'Import reviewed deck' }).isDisabled(), true);
      await page.getByRole('checkbox', { name: /I reviewed the card names/ }).check();
      await page.getByRole('button', { name: 'Import reviewed deck' }).click();
      await page.locator('.decklist-transfer [role="status"]').getByText('Deck list imported as a new deck.').waitFor();
      expectedDecks.push(roundTripName);
      assert.deepEqual(await exportSelect.locator('option').allInnerTexts(), expectedDecks);
    }

    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Decks', exact: true }).click();
    await page.getByRole('heading', { name: 'My decks' }).waitFor();
    assert.equal(await page.locator('.decklist-transfer').count(), 0);
    assert.equal(await page.getByText('Back up your decks').count(), 0);
    assert.equal(await page.getByRole('button', { name: 'Export JSON backup' }).count(), 0);
    for (const deckName of expectedDecks) {
      await page.getByRole('textbox', { name: `Deck name for ${deckName}` }).waitFor();
    }

    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.getByRole('heading', { name: 'My decks' }).waitFor({ timeout: 30000 });
    for (const [deckName, cardCount] of [
      ['Existing mobile deck', 0],
      ['Mobile Imported Deck', 6],
      ['Round Trip TXT', 6],
      ['Round Trip CSV', 6],
    ]) {
      const tile = page.locator('article.deck-tile', {
        has: page.getByRole('textbox', { name: `Deck name for ${deckName}` }),
      });
      await tile.waitFor({ timeout: 30000 });
      await tile.getByText(`${cardCount} cards ·`).waitFor();
    }
  } finally {
    await context.close();
  }
});

test('iPhone WebKit opens in-app feedback modal without navigation or private data', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    await page.getByRole('button', { name: 'Send feedback' }).click();
    // Inspect the real native dialog; WebKit's accessibility tree can lag behind it.
    const dialog = page.locator('dialog.feedback-dialog');
    await dialog.waitFor({ state: 'attached' });
    await page.waitForFunction(() => document.querySelector('dialog.feedback-dialog')?.open === true,
      null, { timeout: 10000 }).catch(async error => {
      console.error('feedback modal state', await page.evaluate(() => ({
        dialog: [...document.querySelectorAll('dialog.feedback-dialog')]
          .map(d => ({ open: d.open, html: d.outerHTML.slice(0, 240) })),
        status: [...document.querySelectorAll('[role=status]')].map(e => e.textContent),
        loaded: Boolean(window.spellbookFeedback)
      })));
      throw error;
    });
    assert.equal(await dialog.evaluate(element => element.open), true);
    await dialog.getByRole('textbox', { name: 'Title' }).fill('Scanner feedback');
    await dialog.getByRole('textbox', { name: 'Description and reproduction steps' })
      .fill('A mana symbol was included with the recognized card name.');
    await page.getByText('In-app feedback is unavailable because secure submission is not configured or could not be reached.').waitFor();
    assert.equal(await dialog.getByRole('link', { name: /Use GitHub directly/ }).count(), 1);
    assert.equal(await dialog.getByRole('button', { name: 'Submit feedback' }).isDisabled(), true);
    assert.equal(new URL(page.url()).pathname, '/');
    await dialog.getByRole('button', { name: 'Cancel' }).click();
    assert.equal(await dialog.evaluate(element => element.open), false);
  } finally { await context.close(); }
});

test('iPhone WebKit keeps selected photo local and requires editable card-name confirmation', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    await page.getByRole('button', { name: 'Create deck' }).waitFor({ timeout: 30000 });
    await page.getByRole('textbox', { name: 'New deck name' }).fill('Photo smoke deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('region', { name: 'Scan a card' }).waitFor();
    const { readFileSync } = await import('node:fs');
    await page.locator('#card-media-picker').setInputFiles({
      name: 'local-card.png',
      mimeType: 'image/png',
      buffer: readFileSync('Spellbook/wwwroot/icons/spellbook-192.png')
    });
    await page.locator('.scan-preview').waitFor();
    assert.match(await page.locator('.scan-preview').getAttribute('src'), /^data:image\/png;base64,/);
    assert.equal(await page.locator('.card-row').count(), 0);
    const candidate = page.getByRole('textbox', { name: 'Name from photo' });
    await candidate.fill('Avacyn, Angel of Hope');
    await candidate.press('Tab');
    await page.getByRole('button', { name: 'Add confirmed card' }).click();
    await page.locator('.card-row a[href^="https://scryfall.com/search"]').waitFor();
    assert.equal(await page.locator('.card-row').count(), 1);
  } finally { await context.close(); }
});

test('stack edge estimate is low-confidence when visible edges are present and unavailable otherwise', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    const result = await page.evaluate(async () => {
      const canvas = document.createElement('canvas');
      canvas.width = 320; canvas.height = 240;
      const ctx = canvas.getContext('2d');
      ctx.fillStyle = '#aaa'; ctx.fillRect(0, 0, 320, 240);
      ctx.fillStyle = '#111';
      for (let y = 160; y < 220; y += 8) ctx.fillRect(24, y, 272, 4);
      const estimate = await window.spellbookMedia.estimateStackEdges(canvas.toDataURL('image/png'));
      ctx.fillStyle = '#888'; ctx.fillRect(0, 0, 320, 240);
      const unavailable = await window.spellbookMedia.estimateStackEdges(canvas.toDataURL('image/png'));
      return { estimate, unavailable };
    });
    assert.equal(result.estimate?.confidence, 'low');
    assert.ok(result.estimate.count >= 4);
    assert.equal(result.unavailable, null);
  } finally { await context.close(); }
});

test('iPhone WebKit scrolls a long autocomplete list and selects the last result by keyboard', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();
  try {
    const cards = Array.from({ length: 10 }, (_, i) => ({
      object: 'card', name: 'Test Angel ' + (i + 1), cmc: 3,
      mana_cost: '{2}{W}', type_line: 'Creature', colors: ['W']
    }));
    await page.route('https://api.scryfall.com/**', route => route.fulfill({
      status: 200, contentType: 'application/json',
      body: JSON.stringify({ object: 'list', data: cards })
    }));
    await openAppReady(page);
    await page.getByRole('textbox', { name: 'New deck name' }).fill('Autocomplete scroll test');
    await page.getByRole('button', { name: 'Create deck' }).click();
    const input = page.getByRole('combobox', { name: 'Card name' });
    await input.fill('Angel');
    const list = page.getByRole('listbox', { name: 'Card suggestions' });
    await list.getByRole('option', { name: 'Test Angel 10', exact: true }).waitFor();
    assert.equal(await list.getByRole('option').count(), 10);
    assert.ok(await list.evaluate(el => el.scrollHeight > el.clientHeight));
    await list.scrollIntoViewIfNeeded();
    const pageScroll = () => page.evaluate(() => [window.scrollX, window.scrollY]);
    const startScroll = await pageScroll();
    for (let i = 1; i < 10; i++) {
      await input.press('ArrowDown');
      await page.waitForFunction(index =>
        document.querySelector('[role="combobox"]')?.getAttribute('aria-activedescendant') === 'card-suggestion-' + index, i);
      assert.deepEqual(await pageScroll(), startScroll);
    }
    assert.ok(await list.evaluate(el => el.scrollTop > 0));
    const visible = await list.evaluate(el => {
      const option = el.querySelector('#card-suggestion-9').getBoundingClientRect();
      const bounds = el.getBoundingClientRect();
      const activeStyle = getComputedStyle(el.querySelector('#card-suggestion-9'));
      const inactiveStyle = getComputedStyle(el.querySelector('#card-suggestion-0'));
      return {
        inBounds: option.top >= bounds.top - 1 && option.bottom <= bounds.bottom + 1
          && option.top >= 0 && option.bottom <= window.innerHeight
          && bounds.left >= 0 && bounds.right <= window.innerWidth,
        highlighted: activeStyle.backgroundColor !== inactiveStyle.backgroundColor
          && activeStyle.outlineStyle !== 'none'
      };
    });
    assert.equal(visible.inBounds, true);
    assert.equal(visible.highlighted, true);
    await input.press('Enter');
    assert.deepEqual(await pageScroll(), startScroll);
    await list.waitFor({ state: 'detached' });
    assert.equal(await input.inputValue(), 'Test Angel 10');
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.locator('.card-row').getByText('Test Angel 10', { exact: true }).waitFor();
  } finally { await context.close(); }
});

for (const profile of [
  { name: 'iPhone', options: { ...devices['iPhone 13'] } },
  { name: 'desktop', options: { viewport: { width: 1280, height: 800 } } }
]) {
  test(`${profile.name} WebKit toggles list and visual modes with inline images, fallback rows, unsaved edits, and scroll context`, async () => {
    const context = await createTestContext({ ...profile.options, baseURL: origin });
    const page = await context.newPage();
    const deckId = '11111111-2222-3333-4444-555555555555';
    const deck = {
      id: deckId,
      name: `Visual mode ${profile.name} deck`,
      format: 'Modern',
      cards: [
        {
          name: 'Avacyn, Angel of Hope',
          quantity: 2,
          section: 'Main',
          details: {
            manaCost: '{5}{W}{W}{W}',
            manaValue: 8,
            typeLine: 'Legendary Creature — Angel',
            colors: 'W',
            imageUrl: 'https://cards.scryfall.io/small/front/a/b/avacyn.jpg'
          }
        },
        {
          name: 'Broken Art Angel',
          quantity: 1,
          section: 'Main',
          details: {
            manaCost: '{3}{W}',
            manaValue: 4,
            typeLine: 'Creature — Angel',
            colors: 'W',
            imageUrl: 'https://cards.scryfall.io/small/front/b/r/missing.jpg'
          }
        },
        {
          name: 'Path to Exile',
          quantity: 3,
          section: 'Sideboard'
        },
        ...Array.from({ length: 12 }, (_, i) => ({
          name: `Plains Variant ${String(i + 1).padStart(2, '0')}`,
          quantity: 4,
          section: 'Main'
        }))
      ]
    };
    const unexpectedExternalRequests = [];
    let imageAvailable = false;
    try {
      await page.addInitScript(serialized => {
        localStorage.setItem('spellbook.decks.v1', serialized);
      }, JSON.stringify([deck]));
      await page.route('https://**/*', route => {
        const request = route.request();
        const url = request.url();
        if (new URL(url).origin === appOrigin) {
          return route.continue();
        }
        if (request.method() === 'GET' && url === 'https://cards.scryfall.io/small/front/a/b/avacyn.jpg') {
          return route.fulfill({
            status: 200,
            contentType: 'image/png',
            body: sampleCardImagePng
          });
        }
        if (request.method() === 'GET' && url === 'https://cards.scryfall.io/small/front/b/r/missing.jpg') {
          return imageAvailable
            ? route.fulfill({ status: 200, contentType: 'image/png', body: sampleCardImagePng })
            : route.fulfill({ status: 404, headers: { 'cache-control': 'no-store' }, body: 'Not found' });
        }
        if (request.method() === 'GET' && url.startsWith('https://api.scryfall.com/cards/search?')) {
          assert.equal(url.includes('Plains'), false, 'deck contents must not be sent to Scryfall');
          return route.fulfill({
            status: 200,
            contentType: 'application/json',
            body: JSON.stringify({ object: 'list', data: [] })
          });
        }
        unexpectedExternalRequests.push(`${request.method()} ${url}`);
        return route.abort();
      });

      await openAppReady(page);
      const openDeck = page.getByRole('button', { name: new RegExp(`^Open deck ${deck.name}`) });
      await openDeck.waitFor({ timeout: 30000 });
      await openDeck.click();
      await page.getByRole('heading', { name: deck.name, level: 1 }).waitFor({ timeout: 30000 });
      const visualButton = page.getByRole('button', { name: 'Visual', exact: true });
      const listButton = page.getByRole('button', { name: 'List', exact: true });
      await visualButton.waitFor({ timeout: 30000 });

      assert.equal(await visualButton.getAttribute('aria-pressed'), 'true');
      assert.equal(await listButton.getAttribute('aria-pressed'), 'false');
      await page.locator('.card-rows.visual-mode').waitFor();

      // Inline card-face image loads cleanly inside the editor.
      await page.waitForFunction(() => {
        const img = document.querySelector('img.visual-card-art[alt="Card image for Avacyn, Angel of Hope"]');
        return Boolean(img && img.complete && img.naturalWidth > 0);
      });

      // Failed remote image falls back to a readable card row instead of staying broken.
      await page.waitForFunction(() =>
        document.querySelectorAll('img.visual-card-art').length === 1);
      const brokenCard = page.locator('.card-row').filter({ hasText: 'Broken Art Angel' });
      assert.equal(await brokenCard.locator('.visual-card-fallback').count(), 1);
      assert.equal(await brokenCard.locator('img').count(), 0);
      assert.equal(await brokenCard.locator('strong[aria-label="Quantity"]').textContent(), '1');
      assert.equal(await brokenCard.locator('small').textContent(), 'Main');

      // Missing image URL renders the fallback card row with name, quantity, and section.
      const missingCard = page.locator('.card-row').filter({ hasText: 'Path to Exile' });
      assert.equal(await missingCard.locator('.visual-card-fallback').count(), 1);
      assert.equal(await missingCard.locator('strong[aria-label="Quantity"]').textContent(), '3');
      assert.equal(await missingCard.locator('small').textContent(), 'Sideboard');

      // Prepare unsaved edits and scroll context before toggling modes.
      const addInput = page.getByRole('combobox', { name: 'Card name' });
      await addInput.fill('Unsaved Sol Ring');
      // Wait for the debounced autocomplete status line to settle before measuring scroll.
      await page.getByText('No suggestions. You can still add the name manually.').waitFor();
      await page.getByRole('button', { name: 'Edit card name for Avacyn, Angel of Hope' }).click();
      const renameInput = page.getByRole('textbox', { name: 'New card name for Avacyn, Angel of Hope' });
      await renameInput.fill('Unsaved Avacyn Draft');

      await listButton.focus();
      const controls = page.locator('.card-display-controls');
      await controls.scrollIntoViewIfNeeded();
      await page.evaluate(() => {
        const el = document.querySelector('.card-display-controls');
        if (el) window.scrollTo(0, Math.max(120, el.getBoundingClientRect().top + window.scrollY - 24));
      });
      const scrollBeforeList = await page.evaluate(() => window.scrollY);
      assert.ok(scrollBeforeList >= 120, `expected scrolled viewport before toggle, got ${scrollBeforeList}`);

      await listButton.click();
      await page.locator('.card-rows.list-mode').waitFor();
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      assert.equal(await listButton.getAttribute('aria-pressed'), 'true');
      assert.equal(await visualButton.getAttribute('aria-pressed'), 'false');
      assert.equal(await page.locator('.visual-card-art').count(), 0);
      assert.equal(await addInput.inputValue(), 'Unsaved Sol Ring');
      assert.equal(await renameInput.inputValue(), 'Unsaved Avacyn Draft');
      assert.equal(await missingCard.locator('small').textContent(), 'Sideboard');
      assert.equal(await missingCard.locator('strong[aria-label="Quantity"]').textContent(), '3');

      const scrollAfterList = await page.evaluate(() => ({
        y: window.scrollY,
        controlsTop: document.querySelector('.card-display-controls')?.getBoundingClientRect().top ?? -1,
        viewportHeight: window.innerHeight,
        maxScroll: Math.max(0, document.documentElement.scrollHeight - window.innerHeight),
        overflowX: document.documentElement.scrollWidth - document.documentElement.clientWidth
      }));
      assert.ok(Math.abs(scrollAfterList.y - Math.min(scrollBeforeList, scrollAfterList.maxScroll)) <= 40,
        `expected scrollY near ${Math.min(scrollBeforeList, scrollAfterList.maxScroll)} in list mode, got ${JSON.stringify(scrollAfterList)}`);
      assert.ok(scrollAfterList.controlsTop >= -4 && scrollAfterList.controlsTop < scrollAfterList.viewportHeight,
        `expected mode controls in view in list mode, got top=${scrollAfterList.controlsTop}`);
      assert.ok(scrollAfterList.overflowX <= 1, `unexpected horizontal overflow in list mode: ${scrollAfterList.overflowX}px`);

      await visualButton.click();
      await page.locator('.card-rows.visual-mode').waitFor();
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      assert.equal(await visualButton.getAttribute('aria-pressed'), 'true');
      assert.equal(await listButton.getAttribute('aria-pressed'), 'false');
      await page.waitForFunction(() => {
        const img = document.querySelector('img.visual-card-art[alt="Card image for Avacyn, Angel of Hope"]');
        return Boolean(img && img.complete && img.naturalWidth > 0);
      });
      assert.equal(await page.locator('img.visual-card-art').count(), 1);
      assert.equal(await addInput.inputValue(), 'Unsaved Sol Ring');
      assert.equal(await renameInput.inputValue(), 'Unsaved Avacyn Draft');

      const scrollAfterVisual = await page.evaluate(() => ({
        y: window.scrollY,
        controlsTop: document.querySelector('.card-display-controls')?.getBoundingClientRect().top ?? -1,
        viewportHeight: window.innerHeight,
        overflowX: document.documentElement.scrollWidth - document.documentElement.clientWidth
      }));
      assert.ok(Math.abs(scrollAfterVisual.y - scrollAfterList.y) <= 40,
        `expected scrollY near ${scrollAfterList.y} in visual mode, got ${JSON.stringify(scrollAfterVisual)} after ${JSON.stringify(scrollAfterList)}`);
      assert.ok(scrollAfterVisual.controlsTop >= -4 && scrollAfterVisual.controlsTop < scrollAfterVisual.viewportHeight,
        `expected mode controls in view in visual mode, got top=${scrollAfterVisual.controlsTop}`);
      assert.ok(scrollAfterVisual.overflowX <= 1, `unexpected horizontal overflow in visual mode: ${scrollAfterVisual.overflowX}px`);

      const retryImage = brokenCard.getByRole('button', { name: 'Retry card image for Broken Art Angel' });
      const firstRetryFailed = page.waitForResponse(response =>
        response.url() === 'https://cards.scryfall.io/small/front/b/r/missing.jpg' && response.status() === 404);
      await retryImage.click();
      await firstRetryFailed;
      await retryImage.waitFor();
      assert.equal(await brokenCard.locator('.visual-card-fallback').count(), 1);
      imageAvailable = true;
      await retryImage.click();
      await page.waitForFunction(() => {
        const img = document.querySelector('img.visual-card-art[alt="Card image for Broken Art Angel"]');
        return Boolean(img && img.complete && img.naturalWidth > 0);
      });
      assert.equal(await brokenCard.locator('.visual-card-fallback').count(), 0);
      assert.equal(await missingCard.locator('.visual-card-fallback').count(), 1);
      assert.equal(await renameInput.inputValue(), 'Unsaved Avacyn Draft');
      assert.deepEqual(unexpectedExternalRequests, []);
    } finally {
      await context.close();
    }
  });
}

test('desktop and iPhone WebKit render mana symbols, malformed fallbacks, and accessible icon actions', async () => {
  const seededDecks = [
    {
      id: '11111111-1111-1111-1111-111111111111',
      name: 'Mana & Icons Deck',
      format: 'Modern',
      cards: [
        {
          name: 'Avacyn, Angel of Hope',
          quantity: 2,
          section: 'Main',
          details: { manaCost: '{5}{W}{W}{W}', manaValue: 8, typeLine: 'Legendary Creature — Angel', colors: 'W' }
        },
        {
          name: 'Broken Mana Card',
          quantity: 1,
          section: 'Sideboard',
          details: { manaCost: 'not-a-mana-cost' }
        },
        {
          name: 'Blank Braces Card',
          quantity: 3,
          section: 'Main',
          details: { manaCost: '{   }' }
        },
        {
          name: 'Missing Metadata Card',
          quantity: 4,
          section: 'Main'
        }
      ]
    },
    {
      id: '22222222-2222-2222-2222-222222222222',
      name: 'Disposable Deck',
      format: 'Casual 60-card',
      cards: []
    }
  ];

  async function expectAccessibleIconAction(page, locator, expectedGlyph) {
    await locator.waitFor();
    const box = await locator.boundingBox();
    assert.ok(box && box.width >= 44 && box.height >= 44,
      `Expected >=44x44 touch target, got ${JSON.stringify(box)}`);
    const glyph = await locator.evaluate(el => ({
      text: el.textContent?.trim(),
      ariaHidden: el.querySelector('span')?.getAttribute('aria-hidden')
    }));
    assert.equal(glyph.text, expectedGlyph);
    assert.equal(glyph.ariaHidden, 'true');

    // Verify keyboard focus produces a visible focus ring via :focus-visible.
    await locator.focus();
    await page.keyboard.press('Tab');
    await page.keyboard.press('Shift+Tab');
    const focusStyle = await locator.evaluate(el => {
      const style = getComputedStyle(el);
      return {
        isFocused: document.activeElement === el,
        outlineStyle: style.outlineStyle,
        outlineWidth: Number.parseFloat(style.outlineWidth)
      };
    });
    assert.equal(focusStyle.isFocused, true);
    assert.notEqual(focusStyle.outlineStyle, 'none');
    assert.ok(focusStyle.outlineWidth >= 2, `Expected visible focus outline, got ${JSON.stringify(focusStyle)}`);
  }

  for (const [label, contextOptions] of [
    ['desktop', { viewport: { width: 1280, height: 800 }, baseURL: origin }],
    ['iPhone', { ...devices['iPhone 13'], baseURL: origin }]
  ]) {
    const context = await createTestContext(contextOptions);
    const page = await context.newPage();
    try {
      await page.addInitScript(data => {
        if (!localStorage.getItem('spellbook.decks.v1')) {
          localStorage.setItem('spellbook.decks.v1', JSON.stringify(data));
        }
      }, seededDecks);
      await openAppReady(page);

      const openBtn = page.getByRole('button', { name: 'Open deck Mana & Icons Deck' });
      const deleteDisposableBtn = page.getByRole('button', { name: 'Delete deck Disposable Deck' });
      await expectAccessibleIconAction(page, openBtn, '↗');
      await expectAccessibleIconAction(page, deleteDisposableBtn, '×');

      await deleteDisposableBtn.click();
      assert.equal(await page.getByRole('button', { name: 'Delete deck Disposable Deck' }).count(), 0);

      await openBtn.click();
      await page.getByRole('heading', { name: 'Mana & Icons Deck', level: 1 }).waitFor({ timeout: 30000 });
      await expectAccessibleIconAction(page, page.getByRole('button', { name: 'Delete deck', exact: true }), '×');

      for (const mode of ['Visual', 'List']) {
        await page.getByRole('button', { name: mode, exact: true }).click();
        await page.locator(mode === 'Visual' ? '.card-rows.visual-mode' : '.card-rows.list-mode').waitFor();

        const validRow = page.locator('.card-row', { hasText: 'Avacyn, Angel of Hope' });
        const manaContainer = validRow.locator('.mana-cost');
        assert.equal(await manaContainer.getAttribute('aria-label'), 'Mana cost {5}{W}{W}{W}');
        const pips = validRow.locator('.mana-symbol');
        assert.equal(await pips.count(), 4);
        assert.deepEqual(await pips.allTextContents(), ['5', 'W', 'W', 'W']);
        const pipBox = await pips.first().boundingBox();
        assert.ok(pipBox && pipBox.width >= 20 && pipBox.height >= 20,
          `Expected legible mana symbol on ${label} (${mode}), got ${JSON.stringify(pipBox)}`);

        for (const fallbackName of ['Broken Mana Card', 'Blank Braces Card', 'Missing Metadata Card']) {
          const fallbackRow = page.locator('.card-row', { hasText: fallbackName });
          await fallbackRow.waitFor();
          assert.equal(await fallbackRow.locator('.mana-cost').count(), 0,
            `${fallbackName} should not render empty .mana-cost on ${label} (${mode})`);
          assert.equal(await fallbackRow.locator('.mana-symbol').count(), 0);
        }
      }

      const removeBrokenBtn = page.getByRole('button', { name: 'Remove Broken Mana Card (Sideboard)' });
      await expectAccessibleIconAction(page, removeBrokenBtn, '×');
      await removeBrokenBtn.click();
      assert.equal(await page.locator('.card-row').count(), 3);

      // Verify saved deck state persists cleanly after reloading the app root.
      await openAppReady(page);
      assert.equal(await page.getByRole('button', { name: 'Delete deck Disposable Deck' }).count(), 0);
      await page.getByRole('button', { name: 'Open deck Mana & Icons Deck' }).click();
      await page.getByRole('heading', { name: 'Mana & Icons Deck', level: 1 }).waitFor({ timeout: 30000 });
      assert.equal(await page.locator('.card-row').count(), 3);
      assert.equal(await page.locator('.card-row', { hasText: 'Avacyn, Angel of Hope' }).locator('.mana-symbol').count(), 4);
    } finally {
      await context.close();
    }
  }
});

test('iPhone WebKit Settings JSON backup/restore round-trips dated export, legacy import, touch targets and file picker', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin, acceptDownloads: true });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    await page.getByRole('textbox', { name: 'New deck name' }).fill('Backup Roundtrip');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('heading', { name: 'Backup Roundtrip', level: 1 }).waitFor();
    await page.getByRole('combobox', { name: 'Card name' }).fill('Lightning Bolt');
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.locator('.card-row').getByText('Lightning Bolt', { exact: true }).waitFor();

    // Backup/restore controls must not be duplicated in the deck editor.
    assert.equal(await page.getByRole('button', { name: 'Export JSON backup' }).count(), 0);
    assert.equal(await page.locator('#json-backup-import').count(), 0);
    assert.equal(await page.locator('#json-backup-restore').count(), 0);

    const version = (await page.locator('.brand-version').innerText()).replace(/^v/, '');
    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Settings' }).click();
    await page.getByRole('heading', { name: 'Deck backup and restore', level: 2 }).waitFor();

    const exportButton = page.getByRole('button', { name: 'Export JSON backup' });
    const importInput = page.getByLabel('Import JSON backup');
    await importInput.waitFor();

    // Verify visible native file input (no opacity:0 overlay) and >=44px touch targets + keyboard focus.
    const metrics = await page.evaluate(() => {
      const ids = ['#json-backup-import'];
      const input = document.querySelector(ids[0]);
      const style = getComputedStyle(input);
      const exportBtn = [...document.querySelectorAll('button')].find(b => b.textContent.trim() === 'Export JSON backup');
      const shareBtn = [...document.querySelectorAll('button')].find(b => b.textContent.trim() === 'Share JSON backup');
      return {
        opacity: style.opacity,
        position: style.position,
        inputHeight: input.getBoundingClientRect().height,
        exportHeight: exportBtn.getBoundingClientRect().height,
        shareHeight: shareBtn.getBoundingClientRect().height
      };
    });
    assert.equal(metrics.opacity, '1');
    assert.equal(metrics.position, 'static');
    assert.ok(metrics.inputHeight >= 44, `Expected file input height >= 44, got ${metrics.inputHeight}`);
    assert.ok(metrics.exportHeight >= 44, `Expected export button height >= 44, got ${metrics.exportHeight}`);
    assert.ok(metrics.shareHeight >= 44, `Expected share button height >= 44, got ${metrics.shareHeight}`);
    await importInput.focus();
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'json-backup-import');

    // Verify native file picker actually opens on click in mobile WebKit.
    const chooserPromise = page.waitForEvent('filechooser');
    await importInput.click();
    const chooser = await chooserPromise;
    assert.ok(chooser);

    // Export JSON backup and verify local-date filename contract + actual compiled version.
    const localDate = await page.evaluate(() => {
      const now = new Date();
      return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, '0')}-${String(now.getDate()).padStart(2, '0')}`;
    });
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      exportButton.click()
    ]);
    const suggestedFilename = download.suggestedFilename();
    const expectedPrefix = `${localDate}-local-decks-${version}-`;
    assert.ok(suggestedFilename.startsWith(expectedPrefix));
    assert.match(suggestedFilename.slice(expectedPrefix.length), /^[0-9a-f]{32}\.json$/);
    const downloadPath = await download.path();
    const { readFileSync } = await import('node:fs');
    const exportedJson = readFileSync(downloadPath, 'utf8');
    const parsedExport = JSON.parse(exportedJson);
    assert.equal(parsedExport.length, 1);
    assert.equal(parsedExport[0].name, 'Backup Roundtrip');

    // Clear storage, reload from app root, open Settings, and round-trip the exported backup.
    await page.evaluate(() => localStorage.clear());
    await openAppReady(page);
    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Settings' }).click();
    await page.getByLabel('Import JSON backup').waitFor({ timeout: 30000 });
    await page.getByLabel('Import JSON backup').setInputFiles({
      name: download.suggestedFilename(),
      mimeType: 'application/json',
      buffer: Buffer.from(exportedJson, 'utf8')
    });
    await page.getByText('Imported 1 deck(s).').waitFor();

    // Legacy spellbook-decks.json without optional CardDetails must also import losslessly alongside existing decks.
    const legacyBackup = JSON.stringify([{
      id: '11111111-1111-1111-1111-111111111111',
      name: 'Legacy Spellbook Deck',
      format: 'Two-Headed Giant',
      updatedUtc: '2026-01-01T00:00:00Z',
      cards: [{ name: 'Sol Ring', quantity: 1, section: 'Main' }]
    }]);
    await page.getByLabel('Import JSON backup').setInputFiles({
      name: 'spellbook-decks.json',
      mimeType: 'application/json',
      buffer: Buffer.from(legacyBackup, 'utf8')
    });
    await page.waitForFunction(() => {
      const decks = JSON.parse(localStorage.getItem('spellbook.decks.v1') ?? '[]');
      return decks.some(deck => deck.name === 'Legacy Spellbook Deck');
    });

    // Verify both decks persisted in localStorage and survived reload.
    const storedAfterImport = await page.evaluate(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')));
    assert.equal(storedAfterImport.length, 2);
    assert.deepEqual(storedAfterImport.map(d => d.name), ['Backup Roundtrip', 'Legacy Spellbook Deck']);
    assert.equal(storedAfterImport[0].cards[0].name, 'Lightning Bolt');
    assert.equal(storedAfterImport[1].cards[0].name, 'Sol Ring');
  } finally { await context.close(); }
});

test('iPhone WebKit Settings preserves decks on negative inputs and storage errors, supports recovery and share/download', async () => {
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin, acceptDownloads: true });
  const page = await context.newPage();
  try {
    await openAppReady(page);
    await page.evaluate(() => {
      localStorage.setItem('spellbook.decks.v1', JSON.stringify([{
        id: '22222222-2222-2222-2222-222222222222',
        name: 'Existing Deck',
        format: 'Casual 60-card',
        cards: [{ name: 'Island', quantity: 4, section: 'Main' }]
      }]));
    });
    await openAppReady(page);
    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Settings' }).click();
    const importInput = page.getByLabel('Import JSON backup');
    await importInput.waitFor({ timeout: 30000 });

    // Negative input: invalid JSON leaves existing decks untouched.
    await importInput.setInputFiles({
      name: 'corrupt.json',
      mimeType: 'application/json',
      buffer: Buffer.from('{bad json', 'utf8')
    });
    await page.getByText(/Import failed:/).waitFor();
    assert.equal((await page.evaluate(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')))).length, 1);

    // Storage error during import leaves existing decks intact.
    await page.evaluate(() => {
      window.__origSetItem = Storage.prototype.setItem;
      Storage.prototype.setItem = () => { throw new DOMException('Quota exceeded', 'QuotaExceededError'); };
    });
    await importInput.setInputFiles({
      name: 'valid.json',
      mimeType: 'application/json',
      buffer: Buffer.from('[{"name":"Should Not Overwrite","cards":[]}]', 'utf8')
    });
    await page.getByText(/Import failed:.*Quota/i).waitFor();
    await page.evaluate(() => { Storage.prototype.setItem = window.__origSetItem; });
    assert.deepEqual(
      await page.evaluate(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')).map(d => d.name)),
      ['Existing Deck']
    );

    // Share JSON backup: falls back to download when Web Share file sharing is unavailable,
    // and invokes navigator.share with a dated File when supported (including AbortError cancellation).
    const shareButton = page.getByRole('button', { name: 'Share JSON backup' });
    const [fallbackDownload] = await Promise.all([
      page.waitForEvent('download'),
      shareButton.click()
    ]);
    assert.match(fallbackDownload.suggestedFilename(), /^\d{4}-\d{2}-\d{2}-local-decks-\d+\.\d+\.\d+-[0-9a-f]{32}\.json$/);

    await page.evaluate(() => {
      window.__sharedFiles = [];
      window.__sharedPayloads = [];
      Object.defineProperty(navigator, 'canShare', { configurable: true, value: () => true });
      Object.defineProperty(navigator, 'share', {
        configurable: true,
        value: async payload => {
          window.__sharedFiles.push(payload.files[0].name);
          window.__sharedPayloads.push(await payload.files[0].text());
          if (window.__sharedFiles.length === 2) {
            const err = new Error('Cancelled');
            err.name = 'AbortError';
            throw err;
          }
        }
      });
    });

    // Cross-tab edit updates Settings before Share without needing an extra async load on click.
    // Open a lightweight same-origin document in a second tab to trigger a real browser storage event without booting a second WASM instance.
    const otherTab = await context.newPage();
    try {
      await otherTab.goto('/manifest.webmanifest', { waitUntil: 'domcontentloaded' });
      await otherTab.evaluate(() => {
        const decks = JSON.parse(localStorage.getItem('spellbook.decks.v1') ?? '[]');
        decks.push({
          id: '33333333-3333-3333-3333-333333333333',
          name: 'Other Tab Deck',
          format: 'Casual 60-card',
          cards: [{ name: 'Mountain', quantity: 2, section: 'Main' }]
        });
        localStorage.setItem('spellbook.decks.v1', JSON.stringify(decks));
      });
    } finally { await otherTab.close(); }
    // Wait deterministically for Settings' cross-tab storage listener to synchronize the new deck.
    await page.locator('select[aria-label="Deck to export"] option', { hasText: 'Other Tab Deck' }).waitFor({ state: 'attached' });

    await shareButton.click();
    await page.getByText('JSON backup shared.').waitFor();
    await shareButton.click();
    await page.getByText('Backup share was cancelled.').waitFor();
    const { sharedNames, sharedDecks } = await page.evaluate(() => ({
      sharedNames: window.__sharedFiles,
      sharedDecks: JSON.parse(window.__sharedPayloads[0]).map(d => d.name)
    }));
    assert.equal(sharedNames.length, 2);
    assert.match(sharedNames[0], /^\d{4}-\d{2}-\d{2}-local-decks-\d+\.\d+\.\d+-[0-9a-f]{32}\.json$/);
    assert.deepEqual(sharedDecks, ['Existing Deck', 'Other Tab Deck']);

    // Damaged storage: editor redirects to Settings without duplicated recovery controls;
    // Settings requires confirmation before restoring.
    await page.getByRole('button', { name: 'Menu' }).click();
    await page.getByRole('link', { name: 'Decks' }).click();
    await page.getByRole('button', { name: 'Open deck Existing Deck' }).waitFor({ timeout: 30000 });
    await page.evaluate(() => localStorage.setItem('spellbook.decks.v1', '{damaged'));
    await page.getByRole('button', { name: 'Open deck Existing Deck' }).click();
    await page.getByRole('link', { name: 'Open Settings' }).waitFor({ timeout: 30000 });
    assert.equal(await page.locator('#json-backup-restore').count(), 0);
    await page.getByRole('link', { name: 'Open Settings' }).click();
    const restoreInput = page.getByLabel('Restore JSON backup');
    await restoreInput.waitFor();
    assert.equal(await restoreInput.isDisabled(), true);
    const [rawDownload] = await Promise.all([
      page.waitForEvent('download'),
      page.getByRole('button', { name: 'Download raw saved data' }).click()
    ]);
    assert.match(rawDownload.suggestedFilename(), /^\d{4}-\d{2}-\d{2}-local-decks-\d+\.\d+\.\d+-[0-9a-f]{32}\.json$/);
    await page.getByRole('checkbox', { name: /I understand restoring a backup/ }).check();
    assert.equal(await restoreInput.isDisabled(), false);
    await restoreInput.setInputFiles({
      name: 'spellbook-decks.json',
      mimeType: 'application/json',
      buffer: Buffer.from('[{"name":"Recovered Deck","cards":[{"name":"Forest","quantity":2}]}]', 'utf8')
    });
    await page.getByText('Restored 1 deck(s).').waitFor();
    assert.deepEqual(
      await page.evaluate(() => JSON.parse(localStorage.getItem('spellbook.decks.v1')).map(d => d.name)),
      ['Recovered Deck']
    );
  } finally { await context.close(); }
});

function buildPlayableMp4(durationSeconds = 1.5, frameCount = 15) {
  const box = (type, ...parts) => {
    const total = 8 + parts.reduce((sum, p) => sum + p.length, 0);
    const out = new Uint8Array(total);
    new DataView(out.buffer).setUint32(0, total, false);
    for (let i = 0; i < 4; i++) out[4 + i] = type.charCodeAt(i);
    let off = 8; for (const p of parts) { out.set(p, off); off += p.length; }
    return out;
  };
  const fullBox = (type, version, flags, ...parts) =>
    box(type, Uint8Array.from([version, (flags >>> 16) & 0xff, (flags >>> 8) & 0xff, flags & 0xff]), ...parts);
  const u32 = (...vals) => { const out = new Uint8Array(vals.length * 4); const v = new DataView(out.buffer); vals.forEach((n, i) => v.setUint32(i * 4, n, false)); return out; };
  const u16 = (...vals) => { const out = new Uint8Array(vals.length * 2); const v = new DataView(out.buffer); vals.forEach((n, i) => v.setUint16(i * 2, n, false)); return out; };
  const ascii = (str) => Uint8Array.from([...str].map(c => c.charCodeAt(0)));

  // Minimal synthetic 64x64 solid-color H.264 Constrained Baseline avcC + IDR keyframe sample.
  const avcCPayload = Buffer.from('AULQC//hABBnQtALjGhCSagIaAg8IhGoAQAEaM48gA==', 'base64');
  const sample = Buffer.from('AAAAIGW4AAQJ///4IooAAgD+OAAxwAD8nJydddddddddddde', 'base64');
  const mdatPayload = new Uint8Array(sample.length * frameCount);
  for (let i = 0; i < frameCount; i++) mdatPayload.set(sample, i * sample.length);

  const timescale = 1000;
  const frameDelta = Math.round((durationSeconds * timescale) / frameCount);
  const dur = frameDelta * frameCount;
  const ftyp = box('ftyp', ascii('isom'), u32(0x200), ascii('isom'), ascii('iso2'), ascii('avc1'), ascii('mp41'));
  const matrix = u32(0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000);
  const mvhd = fullBox('mvhd', 0, 0, u32(0, 0, timescale, dur, 0x00010000), u16(0x0100, 0), u32(0, 0), matrix, u32(0, 0, 0, 0, 0, 0, 2));
  const tkhd = fullBox('tkhd', 0, 3, u32(0, 0, 1, 0, dur, 0, 0), u16(0, 0, 0, 0), matrix, u32(64 << 16, 64 << 16));
  const mdhd = fullBox('mdhd', 0, 0, u32(0, 0, timescale, dur), u16(0x55c4, 0));
  const hdlr = fullBox('hdlr', 0, 0, u32(0), ascii('vide'), u32(0, 0, 0), ascii('VideoHandler\0'));
  const vmhd = fullBox('vmhd', 0, 1, u16(0, 0, 0, 0));
  const dinf = box('dinf', fullBox('dref', 0, 0, u32(1), fullBox('url ', 0, 1)));
  const avcC = box('avcC', avcCPayload);
  const avc1 = box('avc1', new Uint8Array(6), u16(1), u16(0, 0), u32(0, 0, 0), u16(64, 64), u32(0x00480000, 0x00480000, 0), u16(1), new Uint8Array(32), u16(0x0018, 0xffff), avcC);
  const stsd = fullBox('stsd', 0, 0, u32(1), avc1);
  const stts = fullBox('stts', 0, 0, u32(1, frameCount, frameDelta));
  const stss = fullBox('stss', 0, 0, u32(frameCount, ...Array.from({ length: frameCount }, (_, i) => i + 1)));
  const stsc = fullBox('stsc', 0, 0, u32(1, 1, frameCount, 1));
  const stsz = fullBox('stsz', 0, 0, u32(sample.length, frameCount));
  const makeMoov = (off) => box('moov', mvhd, box('trak', tkhd, box('mdia', mdhd, hdlr, box('minf', vmhd, dinf, box('stbl', stsd, stts, stss, stsc, stsz, fullBox('stco', 0, 0, u32(1, off)))))));
  const moov = makeMoov(ftyp.length + makeMoov(0).length + 8);
  const mdat = box('mdat', mdatPayload);
  const file = new Uint8Array(ftyp.length + moov.length + mdat.length);
  file.set(ftyp, 0);
  file.set(moov, ftyp.length);
  file.set(mdat, ftyp.length + moov.length);
  return file;
}

test('iPhone WebKit direct navigation to feedback-media endpoint decodes and plays video without CSP blocks', async () => {
  const http = await import('node:http');
  const { onRequestGet: onMediaGet } = await import('../../functions/api/feedback-media/[key].js');
  const key = 'fv-12345678-1234-4234-8234-123456789abc.mp4';
  const mp4Bytes = buildPlayableMp4(1.5);
  const fakeR2 = {
    async head(k) { return k === key ? { key, size: mp4Bytes.byteLength } : null; },
    async get(k, opts = {}) {
      if (k !== key) return null;
      let slice = mp4Bytes;
      if (opts.range) {
        const start = opts.range.offset ?? 0;
        slice = mp4Bytes.subarray(start, start + (opts.range.length ?? (mp4Bytes.byteLength - start)));
      }
      return {
        key,
        size: mp4Bytes.byteLength,
        body: new ReadableStream({
          start(controller) { controller.enqueue(slice); controller.close(); }
        })
      };
    }
  };

  // Serve through a real ephemeral local HTTP server so WebKit's native media pipeline
  // exercises Range requests and enforces the exact response CSP header on direct navigation.
  const mediaServer = http.createServer(async (req, res) => {
    const reqUrl = `http://127.0.0.1:${mediaServer.address().port}${req.url}`;
    const workerRes = await onMediaGet({
      request: new Request(reqUrl, { headers: req.headers }),
      params: { key },
      env: { FEEDBACK_VIDEOS: fakeR2 }
    });
    res.writeHead(workerRes.status, Object.fromEntries(workerRes.headers.entries()));
    res.end(Buffer.from(await workerRes.arrayBuffer()));
  });
  await new Promise(resolve => mediaServer.listen(0, '127.0.0.1', resolve));
  const mediaOrigin = `http://127.0.0.1:${mediaServer.address().port}`;

  const context = await createTestContext({ ...devices['iPhone 13'] });
  const page = await context.newPage();
  const cspConsoleErrors = [];
  page.on('console', msg => {
    const text = msg.text();
    if (/content security policy|refused to load/i.test(text)) cspConsoleErrors.push(text);
  });
  await page.addInitScript(() => {
    window.__cspViolations = [];
    document.addEventListener('securitypolicyviolation', event => {
      window.__cspViolations.push({
        violatedDirective: event.violatedDirective,
        effectiveDirective: event.effectiveDirective,
        blockedURI: event.blockedURI
      });
    });
  });

  try {
    const response = await page.goto(`${mediaOrigin}/api/feedback-media/${key}`, { waitUntil: 'domcontentloaded' });
    assert.ok(response && (response.status() === 200 || response.status() === 206));
    assert.ok(response.headers()['content-security-policy']?.includes("media-src 'self'"));
    await page.waitForFunction(() => {
      const video = document.querySelector('video');
      return video && (video.readyState >= 2 || video.error !== null);
    }, null, { timeout: 10000 });

    await page.evaluate(() => {
      const video = document.querySelector('video');
      if (video) {
        video.muted = true;
        video.playsInline = true;
        if (video.paused && !video.ended) {
          void video.play().catch(() => {});
        }
      }
    });

    await page.waitForFunction(() => {
      const video = document.querySelector('video');
      return video && (video.error !== null || video.ended || !video.paused || video.currentTime > 0);
    }, null, { timeout: 5000 });

    const playback = await page.evaluate(() => {
      const video = document.querySelector('video');
      if (!video) return null;
      const snapshot = {
        readyState: video.readyState,
        duration: video.duration,
        width: video.videoWidth,
        height: video.videoHeight,
        hasError: video.error !== null,
        errorCode: video.error?.code ?? null,
        endedOrPlaying: video.ended || !video.paused || video.currentTime > 0
      };
      video.pause();
      for (const source of video.querySelectorAll('source')) source.remove();
      video.removeAttribute('src');
      video.load();
      return snapshot;
    });

    assert.ok(playback, 'Expected native MediaDocument <video> element');
    assert.equal(playback.hasError, false, `Unexpected media decode error: ${JSON.stringify(playback)}`);
    assert.ok(playback.readyState >= 2, `Expected decoded frame data (readyState >= 2), got ${JSON.stringify(playback)}`);
    assert.equal(playback.width, 64, `Expected decoded 64px width, got ${JSON.stringify(playback)}`);
    assert.equal(playback.height, 64, `Expected decoded 64px height, got ${JSON.stringify(playback)}`);
    assert.ok(Number.isFinite(playback.duration) && playback.duration > 0, `Expected positive duration, got ${JSON.stringify(playback)}`);
    assert.equal(playback.endedOrPlaying, true, `Expected video to play or finish playing: ${JSON.stringify(playback)}`);

    const violations = await page.evaluate(() => window.__cspViolations ?? []);
    assert.deepEqual(violations, [], `Unexpected CSP violations on direct media navigation: ${JSON.stringify(violations)}`);
    assert.deepEqual(cspConsoleErrors, [], `Unexpected CSP console errors: ${JSON.stringify(cspConsoleErrors)}`);
  } finally {
    await page.goto('about:blank', { waitUntil: 'domcontentloaded' }).catch(() => {});
    mediaServer.closeAllConnections();
    mediaServer.close();
    await context.close();
  }
});

test('iPhone WebKit enabled feedback modal supports video selection, replace, remove, consent, failure recovery, and sanitized submit', async () => {
  const mp4Clip1 = Buffer.from(buildPlayableMp4(1.5));
  const mp4Clip2 = Buffer.from(buildPlayableMp4(2.0));
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();

  // Stub Cloudflare Turnstile so the modal runs cleanly offline against mocked /api/feedback.
  await page.addInitScript(() => {
    window.__turnstileResets = 0;
    window.__turnstileCallback = null;
    window.turnstile = {
      render(_el, opts) {
        window.__turnstileCallback = opts.callback;
        queueMicrotask(() => opts.callback('synthetic-single-use-token-1'));
        return 'widget-smoke-1';
      },
      remove() {},
      reset() {
        window.__turnstileResets += 1;
        if (window.__turnstileCallback) {
          queueMicrotask(() => window.__turnstileCallback(`synthetic-single-use-token-${window.__turnstileResets + 1}`));
        }
      }
    };
  });

  const postPayloads = [];
  await page.route('**/api/feedback', async route => {
    if (route.request().method() === 'GET') {
      await route.fulfill({
        status: 200,
        contentType: 'application/json',
        body: JSON.stringify({
          enabled: true,
          siteKey: 'public-smoke-site-key',
          videoUploadsEnabled: true,
          videoLimits: {
            maxBytes: 10 * 1024 * 1024,
            maxDurationSeconds: 60,
            allowedMimeTypes: ['video/mp4', 'video/quicktime', 'video/webm']
          }
        })
      });
      return;
    }

    const rawBody = route.request().postDataBuffer()?.toString('latin1') ?? '';
    postPayloads.push({
      contentType: route.request().headers()['content-type'] ?? '',
      rawBody
    });

    // First attempt fails (502) to verify text + attachment preservation and Turnstile reset.
    if (postPayloads.length === 1) {
      await route.fulfill({
        status: 502,
        contentType: 'application/json',
        body: JSON.stringify({ error: 'Video upload unavailable' })
      });
      return;
    }

    await route.fulfill({
      status: 201,
      contentType: 'application/json',
      body: JSON.stringify({
        issueUrl: 'https://github.com/Jamula/Spellbook/issues/555',
        videoUrl: 'https://spellbook-ag4.pages.dev/api/feedback-media/fv-12345678-1234-4234-8234-123456789abc.mp4'
      })
    });
  });

  try {
    await openAppReady(page);
    await page.getByRole('button', { name: 'Send feedback' }).click();
    const dialog = page.locator('dialog.feedback-dialog');
    await dialog.waitFor({ state: 'attached' });
    await page.waitForFunction(() => document.querySelector('dialog.feedback-dialog')?.open === true, null, { timeout: 10000 });

    const videoInput = dialog.locator('#feedback-video');
    await videoInput.waitFor({ timeout: 10000 });
    await dialog.getByRole('textbox', { name: 'Title' }).fill('Video scan glare bug');
    await dialog.getByRole('textbox', { name: 'Description and reproduction steps' })
      .fill('Short clip showing card glare during scanning on iPhone.');
    await dialog.locator('.feedback-consent input').first().check();

    const submitButton = dialog.getByRole('button', { name: 'Submit feedback' });
    assert.equal(await submitButton.isDisabled(), false);

    // Unsupported format shows actionable error without losing written feedback.
    await videoInput.setInputFiles({
      name: 'not-a-video.png',
      mimeType: 'image/png',
      buffer: Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])
    });
    await dialog.locator('.feedback-video-error').waitFor();
    assert.match(await dialog.locator('.feedback-video-error').innerText(), /Unsupported video format/);
    assert.equal(await dialog.getByRole('textbox', { name: 'Title' }).inputValue(), 'Video scan glare bug');

    // Select a real playable MP4: preview renders, metadata is read by WebKit, and separate public consent is required.
    await videoInput.setInputFiles({
      name: 'PrivatePhone_SecretDeck.mp4',
      mimeType: 'video/mp4',
      buffer: mp4Clip1
    });
    const preview = dialog.locator('video.feedback-video-preview');
    await preview.waitFor({ timeout: 10000 });
    assert.match(await preview.getAttribute('src'), /^blob:/);
    assert.match(await dialog.locator('.feedback-video-meta').innerText(), /PrivatePhone_SecretDeck\.mp4/);
    assert.equal(await submitButton.isDisabled(), true, 'Submit must stay disabled until video public consent is checked');

    // Check video consent -> Submit becomes enabled, then replace with a second clip -> consent resets.
    await dialog.locator('.feedback-video-consent input').check();
    assert.equal(await submitButton.isDisabled(), false);
    await videoInput.setInputFiles({
      name: 'replacement-clip.mp4',
      mimeType: 'video/mp4',
      buffer: mp4Clip2
    });
    await page.waitForFunction(() =>
      document.querySelector('.feedback-video-meta')?.textContent?.includes('replacement-clip.mp4'),
      null, { timeout: 10000 }
    );
    assert.equal(await submitButton.isDisabled(), true, 'Replacing video must require re-confirming public consent');

    // Remove video -> preview and video consent disappear, text-only submit is enabled again.
    await dialog.getByRole('button', { name: 'Remove video' }).click();
    assert.equal(await dialog.locator('video.feedback-video-preview').count(), 0);
    assert.equal(await dialog.locator('.feedback-video-consent').count(), 0);
    assert.equal(await submitButton.isDisabled(), false);

    // Re-attach clip, confirm public consent, and verify failed upload preserves text + video for retry.
    await videoInput.setInputFiles({
      name: 'PrivatePhone_SecretDeck.mp4',
      mimeType: 'video/mp4',
      buffer: mp4Clip1
    });
    await preview.waitFor({ timeout: 10000 });
    await dialog.locator('.feedback-video-consent input').check();
    await submitButton.click();

    await dialog.getByText(/Video attachment could not be submitted: Video upload unavailable/).waitFor();
    assert.equal(await dialog.locator('a[href*="/issues/555"]').count(), 0, 'Must not claim false success on 502');
    assert.equal(await dialog.getByRole('textbox', { name: 'Title' }).inputValue(), 'Video scan glare bug');
    assert.equal(await dialog.locator('video.feedback-video-preview').count(), 1, 'Attachment must stay available for retry');
    assert.equal(await page.evaluate(() => window.__turnstileResets), 1);

    // Retry succeeds -> created GitHub issue link renders, preview clears, and local filename was stripped before upload.
    await submitButton.click();
    await dialog.getByText('Your feedback and video attachment were submitted. The GitHub issue is ready to view.').waitFor();
    assert.equal(await dialog.locator('a[href="https://github.com/Jamula/Spellbook/issues/555"]').count(), 1);
    assert.equal(await dialog.locator('video.feedback-video-preview').count(), 0);
    assert.equal(postPayloads.length, 2);
    assert.match(postPayloads[1].contentType, /^multipart\/form-data;/i);
    assert.ok(postPayloads[1].rawBody.includes('filename="attachment.mp4"'));
    assert.ok(!postPayloads[1].rawBody.includes('PrivatePhone_SecretDeck'));
  } finally {
    await context.close();
  }
});

test('iPhone WebKit scans a local iOS .MOV clip without uploading video bytes and flags uncertain or unplayable outcomes', async () => {
  const http = await import('node:http');
  const hevcMovBytes = Buffer.from(buildUnplayableHevcMov(1.5));
  const context = await createTestContext({ ...devices['iPhone 13'], baseURL: origin });
  const page = await context.newPage();

  // Keep OCR deterministic and offline in CI while still executing the real WebKit video
  // decoding, canvas capture, and Blazor review pipeline end to end.
  await page.addInitScript(() => {
    window.__ocrMode = 'candidates';
    window.__ocrFramesCaptured = [];
    window.Tesseract = {
      async createWorker() {
        return {
          async recognize(imageDataUrl) {
            window.__ocrFramesCaptured.push(typeof imageDataUrl === 'string' && imageDataUrl.startsWith('data:image/jpeg;base64,'));
            if (window.__ocrMode === 'blank') {
              return { data: { text: '', confidence: 0 } };
            }
            const index = window.__ocrFramesCaptured.length;
            if (index === 1) {
              return { data: { text: 'Avacyn, Angel of Hope {5}{W}{W}{W}\nLegendary Creature', confidence: 54.0 } };
            }
            return { data: { text: 'Lightning Bolt {R}\nInstant', confidence: 91.5 } };
          }
        };
      }
    };
  });

  const nonGetOrExternalRequests = [];
  page.on('request', req => {
    const url = req.url();
    if (url.startsWith('blob:') || url.startsWith('data:')) return;
    if (req.method() !== 'GET' || !url.startsWith(appOrigin)) {
      nonGetOrExternalRequests.push({ method: req.method(), url });
    }
  });

  try {
    await openAppReady(page);
    await page.getByRole('textbox', { name: 'New deck name' }).fill('iOS MOV scan deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('region', { name: 'Scan a card' }).waitFor();

    // 1. Select the synthetic portrait QuickTime .MOV with an uppercase extension and empty MIME type
    //    (matching iOS Safari's file picker behavior on certain Photos/Files selections).
    const picker = page.locator('#card-media-picker');
    await picker.setInputFiles({
      name: '20261107_031908000_iOS.MOV',
      mimeType: '',
      buffer: sampleIosMovBytes
    });

    const preview = page.locator('#card-video-preview');
    await preview.waitFor({ timeout: 10000 });
    assert.match(await preview.getAttribute('src'), /^blob:/);
    assert.equal(await preview.getAttribute('preload'), 'auto');
    assert.equal(await preview.evaluate(el => el.muted && el.playsInline), true);

    await page.waitForFunction(() => {
      const video = document.querySelector('#card-video-preview');
      return video && (video.readyState >= 1 || video.error !== null);
    }, null, { timeout: 10000 });

    const blobDecodeState = await preview.evaluate(el => ({
      readyState: el.readyState,
      errorCode: el.error?.code ?? null
    }));

    // On Linux/macOS WebKit (including CI), blob: QuickTime .MOV decodes natively end to end.
    // On Windows WinCairo MediaFoundation, blob: <video> URLs reject with MEDIA_ERR_SRC_NOT_SUPPORTED (4):
    // verify the actionable error path on blob: and verify native QuickTime .MOV decoding over local HTTP.
    if (process.platform === 'win32' && blobDecodeState.errorCode === 4) {
      await page.getByRole('button', { name: 'Scan video for cards' }).click();
      await page.getByText(/could not be decoded/i).waitFor({ timeout: 15000 });

      const movServer = http.createServer((_req, res) => {
        res.writeHead(200, {
          'content-type': 'video/quicktime',
          'content-length': sampleIosMovBytes.byteLength,
          'accept-ranges': 'bytes',
          'access-control-allow-origin': '*'
        });
        res.end(sampleIosMovBytes);
      });
      await new Promise(resolve => movServer.listen(0, '127.0.0.1', resolve));
      const movUrl = `http://127.0.0.1:${movServer.address().port}/20261107_031908000_iOS.MOV`;
      try {
        const decoded = await page.evaluate(async url => {
          const v = document.createElement('video');
          v.muted = true;
          v.playsInline = true;
          v.preload = 'auto';
          document.body.appendChild(v);
          v.src = url;
          await new Promise(resolve => {
            const done = () => { clearTimeout(t); resolve(); };
            const t = setTimeout(done, 5000);
            v.addEventListener('loadeddata', done, { once: true });
            v.addEventListener('error', done, { once: true });
          });
          const snapshot = {
            readyState: v.readyState,
            width: v.videoWidth,
            height: v.videoHeight,
            duration: v.duration,
            error: v.error?.code ?? null
          };
          v.pause();
          v.removeAttribute('src');
          v.load();
          v.remove();
          return snapshot;
        }, movUrl);
        assert.equal(decoded.error, null, `Expected synthetic QuickTime .MOV to decode cleanly: ${JSON.stringify(decoded)}`);
        assert.ok(decoded.readyState >= 2, `Expected decoded QuickTime frame, got ${JSON.stringify(decoded)}`);
        assert.equal(decoded.width, 64);
        assert.equal(decoded.height, 64);
        assert.ok(Number.isFinite(decoded.duration) && decoded.duration > 0);
      } finally {
        movServer.closeAllConnections();
        movServer.close();
      }
      for (let i = nonGetOrExternalRequests.length - 1; i >= 0; i--) {
        if (nonGetOrExternalRequests[i].method === 'GET' && nonGetOrExternalRequests[i].url === movUrl) {
          nonGetOrExternalRequests.splice(i, 1);
        }
      }
    } else {
      await page.getByRole('button', { name: 'Scan video for cards' }).click();
      await page.locator('.video-scan-review').waitFor({ timeout: 20000 });

      const candidateCount = await page.locator('.video-candidate').count();
      assert.ok(candidateCount >= 1, `Expected at least 1 candidate from MOV scan, got ${candidateCount}`);
      await page.locator('.video-candidate-uncertain').first().waitFor();
      await page.getByText(/Uncertain OCR matches are flagged for verification/).waitFor();
      assert.equal(await page.locator('.card-row').count(), 0, 'Video scan must never auto-add cards before user review');

      const capturedFrames = await page.evaluate(() => window.__ocrFramesCaptured);
      assert.ok(capturedFrames.length >= 1 && capturedFrames.every(Boolean), 'Expected real JPEG canvas frames decoded from QuickTime .MOV');

      await page.getByRole('button', { name: 'Add reviewed cards' }).click();
      await page.getByText('Avacyn, Angel of Hope', { exact: true }).first().waitFor();
      assert.ok(await page.locator('.card-row').count() >= 1);

      // 2. When OCR finds 0 titles on uniform synthetic frames, show explicit actionable guidance (never silent no-op).
      await page.evaluate(() => { window.__ocrMode = 'blank'; });
      await page.getByRole('button', { name: 'Scan video for cards' }).click();
      await page.getByText(/frames appeared blank or lacked visible card text|no readable card titles were found/i).waitFor({ timeout: 20000 });
    }

    // 3. Selecting an unplayable HEVC .MOV reports a specific actionable codec/decode error instead of hanging silently.
    await picker.setInputFiles({
      name: '20261107_031908000_HEVC_iOS.MOV',
      mimeType: 'video/quicktime',
      buffer: hevcMovBytes
    });
    await preview.waitFor({ timeout: 10000 });
    await page.getByRole('button', { name: 'Scan video for cards' }).click();
    await page.getByText(/could not be decoded|No decodable video image track|Timed out waiting for video frames/i).waitFor({ timeout: 25000 });

    // Verify strict local-only processing: zero uploads and zero external requests for video bytes.
    assert.deepEqual(nonGetOrExternalRequests, [], `Video scan must stay strictly local; saw: ${JSON.stringify(nonGetOrExternalRequests)}`);
  } finally {
    await context.close();
  }
});
