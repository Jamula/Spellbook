import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

test('application index has one complete document and one Blazor bootstrap', () => {
  const html = readFileSync(new URL('../Spellbook/wwwroot/index.html', import.meta.url), 'utf8');
  assert.equal((html.match(/<!doctype html>/gi) ?? []).length, 1);
  assert.equal((html.match(/<\/html>/gi) ?? []).length, 1);
  assert.equal((html.match(/_framework\/blazor\.webassembly\.js/g) ?? []).length, 1);
  assert.equal((html.match(/js\/auth-session\.js/g) ?? []).length, 1);
  assert.match(html, /<\/html>\s*$/);
});
