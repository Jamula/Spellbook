const { test, expect } = require('@playwright/test');
const fs = require('node:fs/promises');

const SAVED_DECK_ID = 'c7e0945c-f38c-412d-9063-03aa09c13941';

// One isolated user journey exercises existing v1 data and user-owned backups.
// Run the same journey against the previous artifact before approving rollback.
test('saved v1 decks survive reload, editing, JSON export and CRUD', async ({ page }) => {
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));

  // Keep Scryfall lookups deterministic and offline-safe during release smoke.
  await page.route('https://api.scryfall.com/**', route => {
    const url = new URL(route.request().url());
    const name = url.pathname === '/cards/named'
      ? (url.searchParams.get('exact') || 'Snow-Covered Island')
      : 'Snow-Covered Island';
    const card = {
      object: 'card',
      name,
      cmc: 0,
      mana_cost: '',
      type_line: 'Basic Snow Land — Island',
      colors: [],
      scryfall_uri: 'https://scryfall.com/card/khm/278/snow-covered-island',
    };
    return route.fulfill({
      status: 200,
      contentType: 'application/json',
      body: JSON.stringify(url.pathname === '/cards/named' ? card : { object: 'list', data: [card] }),
    });
  });

  await page.addInitScript(deckId => {
    if (!localStorage.getItem('spellbook.decks.v1')) {
      localStorage.setItem('spellbook.decks.v1', JSON.stringify([
        {
          id: deckId,
          name: 'Saved compatibility deck',
          format: 'Casual 60-card',
          updatedUtc: '2026-01-01T00:00:00Z',
          cards: [{ name: 'Island', quantity: 2, section: 'Main' }],
        },
      ]));
    }
  }, SAVED_DECK_ID);

  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'My decks', exact: true })).toBeVisible();
  await expect(page.getByLabel('Deck name for Saved compatibility deck', { exact: true })).toHaveValue('Saved compatibility deck');
  await expect(page.getByText('2 cards · Casual 60-card', { exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Open deck Saved compatibility deck', exact: true }).click();
  await expect(page).toHaveURL(new RegExp(`/deck/${SAVED_DECK_ID}$`, 'i'));
  await expect(page.getByRole('heading', { name: 'Saved compatibility deck', level: 1, exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Increase quantity for Island', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Deck · 3 cards (all zones)', exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Edit card name for Island', exact: true }).click();
  await page.getByLabel('New card name for Island', { exact: true }).fill('Snow-Covered Island');
  await page.getByRole('button', { name: 'Save card name for Island', exact: true }).click();
  await expect(page.getByText('Card name verified and saved.', { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Find Snow-Covered Island on Scryfall', exact: true })).toBeVisible();

  const deckNameInput = page.getByLabel('Deck name', { exact: true });
  await deckNameInput.fill('Edited saved deck');
  await deckNameInput.press('Tab');
  await expect(page.getByRole('heading', { name: 'Edited saved deck', level: 1, exact: true })).toBeVisible();

  // Reload directly on /deck/{id} to verify SPA index.html fallback and local persistence.
  await page.reload();
  await expect(page).toHaveURL(new RegExp(`/deck/${SAVED_DECK_ID}$`, 'i'));
  await expect(page.getByRole('heading', { name: 'Edited saved deck', level: 1, exact: true })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Deck · 3 cards (all zones)', exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Find Snow-Covered Island on Scryfall', exact: true })).toBeVisible();

  await page.getByRole('button', { name: 'Menu' }).click();
  await page.getByRole('link', { name: 'Settings', exact: true }).click();
  await expect(page).toHaveURL(/\/settings$/);
  await expect(page.getByRole('heading', { name: 'Settings', level: 1, exact: true })).toBeVisible();

  await page.reload();
  await expect(page).toHaveURL(/\/settings$/);
  await expect(page.getByRole('heading', { name: 'Settings', level: 1, exact: true })).toBeVisible();

  const downloadPromise = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export JSON backup', exact: true }).click();
  const download = await downloadPromise;
  expect(download.suggestedFilename()).toMatch(/\.json$/i);
  const downloadPath = await download.path();
  expect(downloadPath).toBeTruthy();
  const backup = JSON.parse(await fs.readFile(downloadPath, 'utf8'));
  expect(Array.isArray(backup)).toBe(true);
  expect(backup).toHaveLength(1);
  expect(backup[0].id).toBe(SAVED_DECK_ID);
  expect(backup[0].name).toBe('Edited saved deck');
  expect(backup[0].cards[0].name).toBe('Snow-Covered Island');
  expect(backup[0].cards[0].quantity).toBe(3);

  await page.getByRole('button', { name: 'Menu' }).click();
  await page.getByRole('link', { name: 'Decks', exact: true }).click();
  await expect(page).toHaveURL(/\/$/);
  await expect(page.getByRole('heading', { name: 'My decks', exact: true })).toBeVisible();

  await page.getByLabel('New deck name', { exact: true }).fill('Disposable smoke deck');
  await page.getByRole('button', { name: 'Create deck', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Disposable smoke deck', level: 1, exact: true })).toBeVisible();

  await page.getByRole('link', { name: '← All decks', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'My decks', exact: true })).toBeVisible();
  await expect(page.getByLabel('Deck name for Disposable smoke deck', { exact: true })).toHaveValue('Disposable smoke deck');

  await page.getByRole('button', { name: 'Delete deck Disposable smoke deck', exact: true }).click();
  await expect(page.getByLabel('Deck name for Disposable smoke deck', { exact: true })).toHaveCount(0);
  await expect(page.getByLabel('Deck name for Edited saved deck', { exact: true })).toHaveValue('Edited saved deck');

  expect(errors).toEqual([]);
});
