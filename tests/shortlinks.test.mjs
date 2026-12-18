import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../', import.meta.url));
const read = (relativePath) => readFileSync(join(root, relativePath), 'utf8').replace(/\r\n/g, '\n');

test('shortlinks/_redirects preserves Spellbook and Singapore trip 302 redirects', () => {
  const rules = read('shortlinks/_redirects')
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0 && !line.startsWith('#'));

  assert.deepEqual(rules, [
    '/spellbook https://spellbook-ag4.pages.dev/ 302',
    '/singapore https://singapore-trip-december-2026.cyrusj.chatgpt.site/ 302',
  ]);
});

test('shortlinks/index.html links to /spellbook with no external links or scripts', () => {
  const html = read('shortlinks/index.html');
  assert.ok(html.includes('<a href="/spellbook">Spellbook</a>'));
  assert.doesNotMatch(html, /<script\b/i);

  const linkTargets = [...html.matchAll(/\b(?:href|src)="([^"]+)"/gi)].map((match) => match[1]);
  assert.deepEqual(linkTargets, ['/spellbook']);
});

test('shortlinks/README.md documents active branded links, official fallback, and retired Bitly links', () => {
  const readme = read('shortlinks/README.md');
  const documentedUrls = new Set();

  for (const match of readme.matchAll(/`([^`\n]+)`/g)) {
    const token = match[1].trim();
    if (token.startsWith('https://') || token.startsWith('http://')) {
      documentedUrls.add(new URL(token).href);
    }
  }

  for (const expectedUrl of [
    'https://s.jamula.net/spellbook',
    'https://s.jamula.com/spellbook',
    'https://spellbook-ag4.pages.dev/',
    'https://bit.ly/sp3llbook',
    'https://bit.ly/4iLdcq5',
  ]) {
    assert.ok(documentedUrls.has(expectedUrl), `Expected documented URL: ${expectedUrl}`);
  }

  assert.ok(readme.includes('2026-12-05'));
  assert.ok(readme.includes('2026-12-11'));
  assert.match(readme, /\bretired\b/i);
  assert.match(
    readme,
    /Only physical iPhone Safari acceptance of both branded URLs remains open in #17/,
  );
  assert.doesNotMatch(readme, /physical desktop and iPhone Safari/i);

  // Ensure the runnable curl verification block probes only active hosts, not retired Bitly URLs.
  const allowedBashHosts = new Set([
    'jamula-links.pages.dev',
    's.jamula.net',
    's.jamula.com',
    'spellbook-ag4.pages.dev',
  ]);
  const bashBlocks = [...readme.matchAll(/```bash\n([\s\S]*?)```/g)].map((m) => m[1]);
  assert.ok(bashBlocks.length > 0, 'Expected at least one bash check block in shortlinks/README.md');

  for (const block of bashBlocks) {
    const tokens = block
      .split(/\s+/)
      .map((token) => token.replace(/^["']|["']$/g, ''))
      .filter(Boolean);

    const loweredTokens = new Set(tokens.map((token) => token.toLowerCase()));
    assert.equal(loweredTokens.has('bit.ly'), false, 'Runnable check block should not reference retired Bitly host');

    for (const token of tokens) {
      if (token === 'https://$host/spellbook') {
        continue;
      }
      if (token.startsWith('https://') || token.startsWith('http://')) {
        const parsed = new URL(token);
        assert.ok(
          allowedBashHosts.has(parsed.hostname),
          `Unexpected URL host in runnable check block: ${parsed.hostname}`,
        );
      }
    }
  }
});
