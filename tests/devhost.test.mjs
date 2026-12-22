import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const dll = resolve('Spellbook.DevHost/bin/Release/net10.0/Spellbook.DevHost.dll');

async function listen(server) {
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  return server.address().port;
}

async function stop(child) {
  if (child.exitCode !== null || child.signalCode !== null) return;
  const exited = once(child, 'exit');
  child.kill();
  await exited;
}

async function waitFor(predicate, message) {
  for (let i = 0; i < 100; i++) {
    if (await predicate()) return;
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error(message);
}

test('local host serves the SPA and exports only content-free telemetry to loopback', async () => {
  const root = await mkdtemp(join(tmpdir(), 'spellbook-devhost-'));
  const received = [];
  const collector = createServer((request, response) => {
    const chunks = [];
    request.on('data', chunk => chunks.push(chunk));
    request.on('end', () => {
      received.push({ path: request.url, body: Buffer.concat(chunks) });
      response.writeHead(200, { 'content-type': 'application/x-protobuf' }).end();
    });
  });
  let child;
  try {
    await writeFile(join(root, 'index.html'), '<h1>Local Spellbook</h1>');
    await mkdir(join(root, '_framework'));
    const runtimeAssets = ['icudt_EFIGS.synthetic.dat', 'timezone.synthetic.blat'];
    for (const asset of runtimeAssets) {
      await writeFile(join(root, '_framework', asset), asset);
    }
    const collectorPort = await listen(collector);
    const reservation = createServer();
    const appPort = await listen(reservation);
    await new Promise(resolve => reservation.close(resolve));
    const origin = `http://127.0.0.1:${appPort}`;
    child = spawn('dotnet', [dll], {
      env: {
        ...process.env,
        ASPNETCORE_URLS: origin,
        SPELLBOOK_STATIC_ROOT: root,
        OTEL_EXPORTER_OTLP_ENDPOINT: `http://127.0.0.1:${collectorPort}`,
        OTEL_EXPORTER_OTLP_TRACES_ENDPOINT: 'https://example.com/v1/traces',
        OTEL_EXPORTER_OTLP_METRICS_ENDPOINT: 'https://example.com/v1/metrics',
        OTEL_BSP_SCHEDULE_DELAY: '1000',
        OTEL_METRIC_EXPORT_INTERVAL: '1000'
      },
      stdio: 'ignore'
    });
    const clientTraceId = '0123456789abcdef0123456789abcdef';
    let response;
    // The first HTTP request is also the privacy case, so the first exported span
    // cannot come from a clean readiness probe.
    await waitFor(async () => {
      if (child.exitCode !== null) throw new Error(`Dev host exited: ${child.exitCode}`);
      try {
        response = await fetch(`${origin}/deck/private-deck-sentinel?card=private-card-sentinel`, {
          headers: {
            traceparent: `00-${clientTraceId}-0123456789abcdef-01`,
            tracestate: 'customer=private-trace-sentinel',
            baggage: 'customer=private-baggage-sentinel'
          }
        });
        return true;
      } catch {
        return false;
      }
    }, 'Dev host did not start');
    assert.equal(response.status, 200);
    assert.match(await response.text(), /Local Spellbook/);
    try {
      await waitFor(
        () => received.some(item => item.path === '/v1/traces' && item.body.includes('static request')) &&
          received.some(item => item.path === '/v1/metrics' && item.body.includes('spellbook.devhost.requests')),
        'Expected traces and metrics were not received by the local collector'
      );
    } catch (error) {
      throw new Error(`${error.message}; received: ${received.map(item => item.path).join(', ') || 'none'}`);
    }
    for (const item of received) {
      assert.doesNotMatch(item.body.toString('utf8'), /private-(deck|card|trace|baggage)-sentinel/);
      assert.ok(!item.body.includes(Buffer.from(clientTraceId, 'hex')), 'Client trace ID was exported');
    }
    for (const asset of runtimeAssets) {
      const runtimeResponse = await fetch(`${origin}/_framework/${asset}`);
      assert.equal(runtimeResponse.status, 200);
      assert.equal(runtimeResponse.headers.get('content-type'), 'application/octet-stream');
      assert.equal(await runtimeResponse.text(), asset);
    }
  } finally {
    if (child) await stop(child);
    await new Promise(resolve => collector.close(resolve));
    await rm(root, { recursive: true, force: true });
  }
});

test('remote OTLP endpoints fail closed', async () => {
  const root = await mkdtemp(join(tmpdir(), 'spellbook-devhost-'));
  try {
    const child = spawn('dotnet', [dll], {
      env: {
        ...process.env,
        SPELLBOOK_STATIC_ROOT: root,
        OTEL_EXPORTER_OTLP_ENDPOINT: 'https://example.com'
      },
      stdio: ['ignore', 'ignore', 'pipe']
    });
    let error = '';
    child.stderr.on('data', chunk => { error += chunk; });
    const [code] = await once(child, 'exit');
    assert.notEqual(code, 0);
    assert.match(error, /OTLP endpoint must be a loopback/);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('missing static output fails with an actionable error', async () => {
  const child = spawn('dotnet', [dll], {
    env: { ...process.env, SPELLBOOK_STATIC_ROOT: '' },
    stdio: ['ignore', 'ignore', 'pipe']
  });
  let error = '';
  child.stderr.on('data', chunk => { error += chunk; });
  const [code] = await once(child, 'exit');
  assert.notEqual(code, 0);
  assert.match(error, /Set SPELLBOOK_STATIC_ROOT to the published wwwroot directory/);
});
