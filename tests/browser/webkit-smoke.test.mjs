import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { webkit, devices } from 'playwright';

const origin = process.env.SPELLBOOK_TEST_ORIGIN ?? 'http://127.0.0.1:4173';
const browser = await webkit.launch({ headless: true });
after(async () => browser.close());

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


test('mobile WebKit loads Spellbook with PWA metadata and local icon', async () => {
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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

test('iPhone WebKit creates a deck, edits a card and persists after reload', async () => {
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
    await page.route('https://cards.scryfall.io/**', route => route.abort());
    await openAppReady(page);
    await page.getByRole('button', { name: 'Create deck' }).waitFor({ timeout: 30000 });
    await page.getByRole('textbox', { name: 'New deck name' }).fill('WebKit smoke deck');
    await page.getByRole('button', { name: 'Create deck' }).click();
    await page.getByRole('heading', { name: 'WebKit smoke deck', level: 1 }).waitFor();
    await page.getByRole('combobox', { name: 'Card name' }).fill('Avacyn, Angel of Hope');
    await page.getByRole('option', { name: 'Avacyn, Angel of Hope' }).click();
    await page.getByRole('button', { name: 'Add', exact: true }).click();
    await page.getByText('Avacyn, Angel of Hope', { exact: true }).first().waitFor();
    await page.getByRole('img', { name: 'Card image for Avacyn, Angel of Hope' }).waitFor();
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
    await page.goto('/', { waitUntil: 'domcontentloaded' });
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
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
  const context = await browser.newContext({ ...devices['iPhone 13'], baseURL: origin });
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
    const context = await browser.newContext(contextOptions);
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
