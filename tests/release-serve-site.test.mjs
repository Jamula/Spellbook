import assert from 'node:assert/strict';
import http from 'node:http';
import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';

const require = createRequire(import.meta.url);
const { createStaticSpaServer } = require('../.github/release-tools/serve-site.cjs');

function rawRequest(port, method, path) {
  return new Promise((resolve, reject) => {
    const req = http.request({ host: '127.0.0.1', port, method, path }, res => {
      const chunks = [];
      res.on('data', chunk => chunks.push(chunk));
      res.on('end', () => resolve({
        status: res.statusCode,
        headers: res.headers,
        body: Buffer.concat(chunks).toString('utf8'),
      }));
    });
    req.on('error', reject);
    req.end();
  });
}

test('release static SPA server serves assets, falls back for client routes, and rejects missing assets or escapes', async () => {
  const workspace = await mkdtemp(join(tmpdir(), 'spellbook-serve-site-'));
  const siteDir = join(workspace, 'site');
  await mkdir(join(siteDir, '_framework'), { recursive: true });
  await writeFile(join(workspace, 'secret.txt'), 'outside-root');
  await writeFile(join(siteDir, 'index.html'), '<!doctype html><title>Spellbook</title>');
  await writeFile(join(siteDir, '_framework', 'dotnet.mjs'), 'export const boot = true;');
  await writeFile(join(siteDir, '_framework', 'app.wasm'), 'wasm-bytes');

  const server = createStaticSpaServer(siteDir);
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address();

  try {
    const rootRes = await rawRequest(port, 'GET', '/');
    assert.equal(rootRes.status, 200);
    assert.match(rootRes.headers['content-type'], /^text\/html/);
    assert.equal(rootRes.body, '<!doctype html><title>Spellbook</title>');

    const headRes = await rawRequest(port, 'HEAD', '/deck/c7e0945c-f38c-412d-9063-03aa09c13941');
    assert.equal(headRes.status, 200);
    assert.match(headRes.headers['content-type'], /^text\/html/);
    assert.equal(headRes.body, '');

    for (const spaRoute of ['/deck/c7e0945c-f38c-412d-9063-03aa09c13941', '/settings', '/settings/']) {
      const res = await rawRequest(port, 'GET', spaRoute);
      assert.equal(res.status, 200, `Expected SPA fallback for ${spaRoute}`);
      assert.match(res.headers['content-type'], /^text\/html/);
      assert.equal(res.body, '<!doctype html><title>Spellbook</title>');
    }

    const mjsRes = await rawRequest(port, 'GET', '/_framework/dotnet.mjs');
    assert.equal(mjsRes.status, 200);
    assert.match(mjsRes.headers['content-type'], /^text\/javascript/);
    assert.equal(mjsRes.body, 'export const boot = true;');

    const wasmRes = await rawRequest(port, 'GET', '/_framework/app.wasm');
    assert.equal(wasmRes.status, 200);
    assert.equal(wasmRes.headers['content-type'], 'application/wasm');
    assert.equal(wasmRes.body, 'wasm-bytes');

    const missingAsset = await rawRequest(port, 'GET', '/_framework/missing.wasm');
    assert.equal(missingAsset.status, 404);

    const apiProbe = await rawRequest(port, 'GET', '/api/auth/config');
    assert.equal(apiProbe.status, 404);

    const collapsedTraversal = await rawRequest(port, 'GET', '/%2e%2e/secret.txt');
    assert.equal(collapsedTraversal.status, 404);
    assert.notEqual(collapsedTraversal.body, 'outside-root');

    const encodedSlashTraversal = await rawRequest(port, 'GET', '/..%2fsecret.txt');
    assert.equal(encodedSlashTraversal.status, 403);
    assert.notEqual(encodedSlashTraversal.body, 'outside-root');

    const badEncoding = await rawRequest(port, 'GET', '/%E0%A4%A');
    assert.equal(badEncoding.status, 400);

    const badMethod = await rawRequest(port, 'POST', '/');
    assert.equal(badMethod.status, 405);
  } finally {
    await new Promise(resolve => server.close(resolve));
    await rm(workspace, { recursive: true, force: true });
  }
});
