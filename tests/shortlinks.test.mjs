import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const read = (relativePath) => readFileSync(join(root, relativePath), 'utf8').replace(/\r\n/g, '\n');

test('shortlinks/_redirects preserves the /spellbook 302 redirect to the direct Pages URL', () => {
  const rules = read('shortlinks/_redirects')
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0 && !line.startsWith('#'));

  assert.deepEqual(rules, ['/spellbook https://spellbook-ag4.pages.dev/ 302']);
});

test('shortlinks/index.html links to /spellbook with no external scripts or Bitly links', () => {
  const html = read('shortlinks/index.html');
  assert.match(html, /<a href="\/spellbook">Spellbook<\/a>/);
  assert.doesNotMatch(html, /bit\.ly/i);
  assert.doesNotMatch(html, /<script\b/i);
});

test('shortlinks/README.md documents active branded links, official fallback, and retired Bitly links', () => {
  const readme = read('shortlinks/README.md');

  assert.match(readme, /https:\/\/s\.jamula\.net\/spellbook/);
  assert.match(readme, /https:\/\/s\.jamula\.com\/spellbook/);
  assert.match(readme, /https:\/\/spellbook-ag4\.pages\.dev\//);
  assert.match(readme, /2026-12-05/);
  assert.match(readme, /retired/i);
  assert.match(readme, /bit\.ly\/sp3llbook/);
  assert.match(readme, /bit\.ly\/4iLdcq5/);

  // Ensure the runnable curl verification block checks active hosts and does not probe retired Bitly URLs.
  const bashBlocks = [...readme.matchAll(/```bash\n([\s\S]*?)```/g)].map((m) => m[1]);
  assert.ok(bashBlocks.length > 0, 'Expected at least one bash check block in shortlinks/README.md');
  for (const block of bashBlocks) {
    assert.doesNotMatch(block, /bit\.ly/i, 'Runnable check block should not probe retired Bitly URLs');
  }
});
