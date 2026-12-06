import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { onRequestGet, onRequestPost } from '../functions/api/feedback.js';
import {
  MEDIA_CONTENT_SECURITY_POLICY,
  onRequestGet as onMediaGet,
  onRequestHead as onMediaHead
} from '../functions/api/feedback-media/[key].js';
import {
  ALLOWED_VIDEO_MIME_TYPES,
  MAX_BUCKET_STORAGE_BYTES,
  MAX_MULTIPART_BYTES,
  MAX_VIDEO_BYTES,
  MAX_VIDEO_DURATION_SECONDS,
  validateVideoUpload
} from '../functions/_lib/feedback-video.js';

const envBase = {
  TURNSTILE_SITE_KEY: 'public-site-key',
  TURNSTILE_SECRET: 'secret-is-server-only',
  GITHUB_FEEDBACK_TOKEN: 'server-only-github-token'
};
const origin = 'https://spellbook-ag4.pages.dev';
const payload = {
  kind: 'Bug', title: 'Test scanner feedback',
  details: 'The extracted card title includes a mana symbol.',
  token: 'valid-single-use-challenge-token'
};

function createFakeR2({ failPut = false, failList = false, failListOnCall = null, pageSize = 1000, onBeforePut = null } = {}) {
  const objects = new Map();
  const puts = [];
  const deletes = [];
  const gets = [];
  const lists = [];
  let listCalls = 0;
  let seq = 0;
  return {
    objects,
    puts,
    deletes,
    gets,
    lists,
    async list(options = {}) {
      listCalls += 1;
      lists.push(options);
      if (failList || (failListOnCall !== null && listCalls === failListOnCall)) {
        throw new Error('R2 list failed');
      }
      const prefix = options.prefix || '';
      const all = [...objects.entries()]
        .filter(([key]) => key.startsWith(prefix))
        .map(([key, entry]) => ({ key, size: entry.size, uploaded: entry.uploaded }));
      const start = options.cursor ? Number(options.cursor) : 0;
      const limit = Math.min(options.limit || pageSize, pageSize);
      const slice = all.slice(start, start + limit);
      const next = start + slice.length;
      const truncated = next < all.length;
      return {
        objects: slice,
        truncated,
        ...(truncated ? { cursor: String(next) } : {})
      };
    },
    async put(key, value, options = {}) {
      if (typeof onBeforePut === 'function') await onBeforePut(key);
      puts.push({ key, byteLength: value.byteLength, options });
      if (failPut) throw new Error('R2 write failed');
      const bytes = value instanceof Uint8Array ? new Uint8Array(value) : new Uint8Array(await value.arrayBuffer());
      objects.set(key, { bytes, size: bytes.byteLength, options, uploaded: new Date(1700000000000 + (++seq) * 1000) });
    },
    async delete(key) {
      deletes.push(key);
      objects.delete(key);
    },
    async head(key) {
      const entry = objects.get(key);
      return entry ? { key, size: entry.size, httpMetadata: entry.options.httpMetadata } : null;
    },
    async get(key, options = {}) {
      gets.push({ key, options });
      const entry = objects.get(key);
      if (!entry) return null;
      let slice = entry.bytes;
      if (options.range) {
        const start = options.range.offset ?? 0;
        const end = start + (options.range.length ?? (entry.size - start));
        slice = entry.bytes.subarray(start, end);
      }
      return {
        key,
        size: entry.size,
        httpMetadata: entry.options.httpMetadata,
        body: new ReadableStream({
          start(controller) {
            controller.enqueue(slice);
            controller.close();
          }
        })
      };
    }
  };
}

function writeAscii(target, offset, text) {
  for (let i = 0; i < text.length; i += 1) target[offset + i] = text.charCodeAt(i);
}

// Builds a minimal valid ISO BMFF (MP4 or QuickTime MOV) containing ftyp + moov/mvhd.
function buildIsoBmffVideo({ brand = 'isom', durationSeconds = 12, timescale = 1000, version = 0, includeMoov = true } = {}) {
  const ftyp = new Uint8Array(20);
  const ftypView = new DataView(ftyp.buffer);
  ftypView.setUint32(0, ftyp.byteLength, false);
  writeAscii(ftyp, 4, 'ftyp');
  writeAscii(ftyp, 8, brand);
  ftypView.setUint32(12, 0, false);
  writeAscii(ftyp, 16, brand);

  if (!includeMoov) return ftyp;

  const mvhdPayloadSize = version === 1 ? 32 : 20;
  const mvhdSize = 8 + mvhdPayloadSize;
  const moovSize = 8 + mvhdSize;
  const bytes = new Uint8Array(ftyp.byteLength + moovSize);
  bytes.set(ftyp, 0);
  const view = new DataView(bytes.buffer);
  const moovOffset = ftyp.byteLength;
  view.setUint32(moovOffset, moovSize, false);
  writeAscii(bytes, moovOffset + 4, 'moov');
  const mvhdOffset = moovOffset + 8;
  view.setUint32(mvhdOffset, mvhdSize, false);
  writeAscii(bytes, mvhdOffset + 4, 'mvhd');
  const payloadOffset = mvhdOffset + 8;
  bytes[payloadOffset] = version;
  const durationUnits = Math.round(durationSeconds * timescale);
  if (version === 0) {
    view.setUint32(payloadOffset + 12, timescale, false);
    view.setUint32(payloadOffset + 16, durationUnits, false);
  } else {
    view.setUint32(payloadOffset + 20, timescale, false);
    view.setUint32(payloadOffset + 24, Math.floor(durationUnits / 4294967296), false);
    view.setUint32(payloadOffset + 28, durationUnits >>> 0, false);
  }
  return bytes;
}

// Builds a minimal WebM EBML header + optional Segment/Info/Duration.
function buildWebmVideo({ docType = 'webm', durationSeconds = 15, includeDuration = true } = {}) {
  const docTypeBytes = Buffer.from(docType, 'ascii');
  const ebmlBody = Buffer.concat([
    Buffer.from([0x42, 0x82, 0x80 | docTypeBytes.length]),
    docTypeBytes
  ]);
  const ebmlHeader = Buffer.concat([
    Buffer.from([0x1a, 0x45, 0xdf, 0xa3, 0x80 | ebmlBody.length]),
    ebmlBody
  ]);

  if (!includeDuration) return new Uint8Array(ebmlHeader);

  // TimestampScale = 1_000_000 (0x0F4240), Duration in float64 milliseconds.
  const durationBuf = Buffer.alloc(8);
  durationBuf.writeDoubleBE(durationSeconds * 1000, 0);
  const infoBody = Buffer.concat([
    Buffer.from([0x2a, 0xd7, 0xb1, 0x83, 0x0f, 0x42, 0x40]),
    Buffer.from([0x44, 0x89, 0x88]),
    durationBuf
  ]);
  const info = Buffer.concat([
    Buffer.from([0x15, 0x49, 0xa9, 0x66, 0x80 | infoBody.length]),
    infoBody
  ]);
  const segment = Buffer.concat([
    Buffer.from([0x18, 0x53, 0x80, 0x67, 0x80 | info.length]),
    info
  ]);
  return new Uint8Array(Buffer.concat([ebmlHeader, segment]));
}

const jsonReq = (value, from = origin) => new Request(origin + '/api/feedback', {
  method: 'POST',
  headers: { Origin: from, 'Content-Type': 'application/json' },
  body: JSON.stringify(value)
});

function multipartReq(fields, from = origin) {
  const form = new FormData();
  for (const [key, value] of Object.entries(fields)) {
    if (value === undefined) continue;
    if (value && typeof value === 'object' && value.bytes instanceof Uint8Array) {
      form.set(key, new Blob([value.bytes], { type: value.type }), value.filename || 'clip.mp4');
    } else {
      form.set(key, String(value));
    }
  }
  return new Request(origin + '/api/feedback', {
    method: 'POST',
    headers: { Origin: from },
    body: form
  });
}

const runRequest = async (request, fetcher, customEnv = envBase) => {
  const original = globalThis.fetch;
  globalThis.fetch = fetcher;
  try { return await onRequestPost({ request, env: customEnv }); }
  finally { globalThis.fetch = original; }
};

const runJson = (value, fetcher, from, customEnv = envBase) =>
  runRequest(jsonReq(value, from), fetcher, customEnv);

test('public config never returns a private token or secret and reports videoUploadsEnabled accurately', async () => {
  const withoutR2 = await onRequestGet({ env: envBase });
  const withoutR2Text = await withoutR2.text();
  assert.equal(withoutR2.status, 200);
  assert.deepEqual(JSON.parse(withoutR2Text), {
    enabled: true,
    siteKey: envBase.TURNSTILE_SITE_KEY,
    videoUploadsEnabled: false,
    videoLimits: {
      maxBytes: MAX_VIDEO_BYTES,
      maxDurationSeconds: MAX_VIDEO_DURATION_SECONDS,
      allowedMimeTypes: [...ALLOWED_VIDEO_MIME_TYPES]
    }
  });
  assert.ok(!withoutR2Text.includes(envBase.GITHUB_FEEDBACK_TOKEN));
  assert.ok(!withoutR2Text.includes(envBase.TURNSTILE_SECRET));

  const withR2 = await onRequestGet({ env: { ...envBase, FEEDBACK_VIDEOS: createFakeR2() } });
  const withR2Json = await withR2.json();
  assert.equal(withR2Json.enabled, true);
  assert.equal(withR2Json.videoUploadsEnabled, true);

  // Invalid FEEDBACK_MEDIA_BASE_URL fails video uploads closed.
  const badBaseUrl = await onRequestGet({
    env: { ...envBase, FEEDBACK_VIDEOS: createFakeR2(), FEEDBACK_MEDIA_BASE_URL: 'http://insecure.example' }
  });
  assert.equal((await badBaseUrl.json()).videoUploadsEnabled, false);

  // Invalid or over-free-tier FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES fails closed.
  for (const badBudget of ['0', '-1', 'not-a-number', String(MAX_BUCKET_STORAGE_BYTES + 1)]) {
    const res = await onRequestGet({
      env: { ...envBase, FEEDBACK_VIDEOS: createFakeR2(), FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES: badBudget }
    });
    assert.equal((await res.json()).videoUploadsEnabled, false, `Expected budget ${badBudget} to fail closed`);
  }

  // Unconfigured feedback keeps both enabled and videoUploadsEnabled false even when R2 is bound.
  const unconfigured = await onRequestGet({ env: { FEEDBACK_VIDEOS: createFakeR2() } });
  assert.deepEqual(await unconfigured.json(), {
    enabled: false,
    siteKey: null,
    videoUploadsEnabled: false,
    videoLimits: {
      maxBytes: MAX_VIDEO_BYTES,
      maxDurationSeconds: MAX_VIDEO_DURATION_SECONDS,
      allowedMimeTypes: [...ALLOWED_VIDEO_MIME_TYPES]
    }
  });
});

test('invalid and cross-origin feedback cannot contact GitHub', async () => {
  let requests = 0;
  const fetcher = async () => { requests++; throw Error('Unexpected external request'); };
  assert.equal((await runJson(payload, fetcher, 'https://evil.example')).status, 403);
  for (const bad of [
    { ...payload, title: 'no' },
    { ...payload, kind: 'Admin' },
    { ...payload, details: 'short' },
    { ...payload, title: 12345 },
    { ...payload, token: '' }
  ]) assert.equal((await runJson(bad, fetcher)).status, 400);
  assert.equal(requests, 0);
});

test('single-use Turnstile verified text-only feedback creates only an authorized repository issue', async () => {
  const requests = [];
  const fetcher = async (url, options) => {
    requests.push({ url, options });
    if (String(url).includes('/siteverify'))
      return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
    assert.equal(String(url), 'https://api.github.com/repos/Jamula/Spellbook/issues');
    assert.equal(options.headers.authorization, 'Bearer ' + envBase.GITHUB_FEEDBACK_TOKEN);
    const submitted = JSON.parse(options.body);
    assert.equal(submitted.title, '[User feedback] [Bug] Test scanner feedback');
    assert.ok(submitted.body.includes(payload.details));
    assert.ok(!submitted.body.includes(payload.token));
    assert.ok(!submitted.body.includes('## Attached video'));
    return Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/99' }, { status: 201 });
  };
  const response = await runJson(payload, fetcher);
  assert.equal(response.status, 201);
  assert.deepEqual(await response.json(), { issueUrl: 'https://github.com/Jamula/Spellbook/issues/99' });
  assert.equal(requests.length, 2);
});

test('failed bot validation or GitHub API leaves no false success', async () => {
  const failedChallenge = await runJson(payload, async () => Response.json({
    success: false, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev'
  }));
  assert.equal(failedChallenge.status, 403);
  const failedGitHub = await runJson(payload, async url =>
    String(url).includes('/siteverify')
      ? Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' })
      : Response.json({ message: 'No permission' }, { status: 403 }));
  assert.equal(failedGitHub.status, 502);
});

test('valid UTF-8 feedback is accepted within character limits', async () => {
  const unicode = { ...payload, details: '漢'.repeat(2200) };
  let body;
  const response = await runJson(unicode, async (url, options) => {
    if (String(url).includes('/siteverify'))
      return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
    body = JSON.parse(options.body);
    return Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/100' }, { status: 201 });
  });
  assert.equal(response.status, 201);
  assert.ok(body.body.includes(unicode.details));
});

test('oversized streaming feedback without Content-Length is rejected before external calls', async () => {
  let cancelled = false;
  const body = new ReadableStream({
    start(controller) { controller.enqueue(new Uint8Array(32769)); },
    cancel() { cancelled = true; }
  });
  const request = new Request(origin + '/api/feedback', {
    method: 'POST', headers: { Origin: origin, 'Content-Type': 'application/json' },
    body, duplex: 'half'
  });
  let calls = 0;
  const response = await runRequest(request, async () => { calls++; throw Error('Unexpected request'); });
  assert.equal(response.status, 413);
  assert.equal(cancelled, true);
  assert.equal(calls, 0);
});

test('failing request body streams return controlled 400 JSON without unhandled rejection', async () => {
  let calls = 0;
  const fetcher = async () => { calls++; throw Error('Unexpected request'); };
  for (const contentType of ['application/json', 'multipart/form-data; boundary=----broken']) {
    const brokenStream = new ReadableStream({
      pull(controller) { controller.error(new Error('client disconnected mid-upload')); }
    });
    const request = new Request(origin + '/api/feedback', {
      method: 'POST',
      headers: { Origin: origin, 'Content-Type': contentType },
      body: brokenStream,
      duplex: 'half'
    });
    const response = await runRequest(request, fetcher, { ...envBase, FEEDBACK_VIDEOS: createFakeR2() });
    assert.equal(response.status, 400);
    assert.deepEqual(await response.json(), { error: 'Invalid feedback' });
  }
  assert.equal(calls, 0);
});

test('multipart video upload requires configured R2 binding while text-only multipart still works', async () => {
  let externalCalls = 0;
  const mp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 10 });
  const rejected = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '10',
      video: { bytes: mp4, type: 'video/mp4', filename: 'scan.mp4' }
    }),
    async () => { externalCalls++; throw Error('Unexpected external call'); },
    envBase
  );
  assert.equal(rejected.status, 503);
  assert.equal(externalCalls, 0);

  // Text-only multipart without video still succeeds even without R2 binding.
  const okText = await runRequest(
    multipartReq(payload),
    async (url) => String(url).includes('/siteverify')
      ? Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' })
      : Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/101' }, { status: 201 }),
    envBase
  );
  assert.equal(okText.status, 201);
});

test('video validation rejects missing consent, bad MIME, magic-byte spoofing, oversized clips, and >60s duration before Turnstile or R2', async () => {
  const r2 = createFakeR2();
  const envWithR2 = { ...envBase, FEEDBACK_VIDEOS: r2 };
  let externalCalls = 0;
  const failFetch = async () => { externalCalls++; throw Error('Unexpected external call'); };

  const validMp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 10 });
  const validMov = buildIsoBmffVideo({ brand: 'qt  ', durationSeconds: 10 });
  const stubMp4NoMoov = buildIsoBmffVideo({ brand: 'isom', includeMoov: false });
  const heicBytes = buildIsoBmffVideo({ brand: 'heic', durationSeconds: 10 });
  const tooLongMp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 61 });
  const tooLongWebm = buildWebmVideo({ docType: 'webm', durationSeconds: 75 });
  const matroskaBytes = buildWebmVideo({ docType: 'matroska', durationSeconds: 10 });
  const noDurationWebm = buildWebmVideo({ docType: 'webm', includeDuration: false });
  const fakeBytes = new TextEncoder().encode('not actually a video file at all!');

  const cases = [
    // Missing public attachment consent
    {
      name: 'missing consent',
      fields: { ...payload, videoDurationSeconds: '10', video: { bytes: validMp4, type: 'video/mp4' } },
      expectedStatus: 400
    },
    // Unsupported MIME type
    {
      name: 'unsupported MIME',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: validMp4, type: 'video/x-msvideo' } },
      expectedStatus: 415
    },
    // Empty video
    {
      name: 'empty video',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: new Uint8Array(0), type: 'video/mp4' } },
      expectedStatus: 400
    },
    // Magic-byte spoofing: text as MP4
    {
      name: 'text spoofed as mp4',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: fakeBytes, type: 'video/mp4' } },
      expectedStatus: 415
    },
    // Magic-byte spoofing: HEIC image brand as MP4
    {
      name: 'heic spoofed as mp4',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: heicBytes, type: 'video/mp4' } },
      expectedStatus: 415
    },
    // Magic-byte mismatch: QuickTime qt brand sent as video/mp4
    {
      name: 'mov brand as mp4',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: validMov, type: 'video/mp4' } },
      expectedStatus: 415
    },
    // Magic-byte mismatch: Matroska sent as video/webm
    {
      name: 'matroska as webm',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: matroskaBytes, type: 'video/webm' } },
      expectedStatus: 415
    },
    // Duration > 60s in container even if client claims 5s!
    {
      name: 'spoofed client duration vs 61s mp4 container',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '5', video: { bytes: tooLongMp4, type: 'video/mp4' } },
      expectedStatus: 400
    },
    // Duration > 60s in WebM container
    {
      name: '75s webm container',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '5', video: { bytes: tooLongWebm, type: 'video/webm' } },
      expectedStatus: 400
    },
    // Client-reported duration > 60s
    {
      name: 'reported duration > 60s',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '65', video: { bytes: validMp4, type: 'video/mp4' } },
      expectedStatus: 400
    },
    // WebM without container duration AND without client duration
    {
      name: 'webm missing both durations',
      fields: { ...payload, publicAttachmentConsent: 'true', video: { bytes: noDurationWebm, type: 'video/webm' } },
      expectedStatus: 400
    },
    // WebM without container duration MUST still be rejected even if caller supplies videoDurationSeconds
    {
      name: 'duration-less webm with caller-reported duration',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '10', video: { bytes: noDurationWebm, type: 'video/webm' } },
      expectedStatus: 400
    },
    // 20-byte MP4 ftyp stub without moov/mvhd MUST be rejected even if caller supplies videoDurationSeconds=1
    {
      name: '20-byte mp4 ftyp stub with caller-reported duration',
      fields: { ...payload, publicAttachmentConsent: 'true', videoDurationSeconds: '1', video: { bytes: stubMp4NoMoov, type: 'video/mp4' } },
      expectedStatus: 400
    }
  ];

  for (const scenario of cases) {
    const res = await runRequest(multipartReq(scenario.fields), failFetch, envWithR2);
    assert.equal(res.status, scenario.expectedStatus, `Failed case: ${scenario.name}`);
  }

  // Reject multiple video fields in a single multipart submission.
  const multiForm = new FormData();
  for (const [k, v] of Object.entries(payload)) multiForm.set(k, String(v));
  multiForm.set('publicAttachmentConsent', 'true');
  multiForm.append('video', new Blob([validMp4], { type: 'video/mp4' }), 'a.mp4');
  multiForm.append('video', new Blob([validMp4], { type: 'video/mp4' }), 'b.mp4');
  const multiRes = await runRequest(
    new Request(origin + '/api/feedback', { method: 'POST', headers: { Origin: origin }, body: multiForm }),
    failFetch,
    envWithR2
  );
  assert.equal(multiRes.status, 400);

  // Oversized multipart body (> MAX_MULTIPART_BYTES) rejected while streaming without calling external APIs.
  let cancelled = false;
  const oversizedStream = new ReadableStream({
    start(controller) { controller.enqueue(new Uint8Array(MAX_MULTIPART_BYTES + 1)); },
    cancel() { cancelled = true; }
  });
  const streamReq = new Request(origin + '/api/feedback', {
    method: 'POST',
    headers: { Origin: origin, 'Content-Type': 'multipart/form-data; boundary=----test' },
    body: oversizedStream,
    duplex: 'half'
  });
  const streamRes = await runRequest(streamReq, failFetch, envWithR2);
  assert.equal(streamRes.status, 413);
  assert.equal(cancelled, true);

  assert.equal(externalCalls, 0);
  assert.equal(r2.puts.length, 0);
});

test('Turnstile verification runs strictly before R2 storage; failed challenge writes zero objects', async () => {
  const r2 = createFakeR2();
  const envWithR2 = { ...envBase, FEEDBACK_VIDEOS: r2 };
  const mp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 12 });
  const events = [];

  const failedTurnstile = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '12',
      video: { bytes: mp4, type: 'video/mp4', filename: 'PrivateDeck_JaneDoe.mp4' }
    }),
    async (url) => {
      events.push('turnstile');
      assert.ok(String(url).includes('/siteverify'));
      return Response.json({ success: false, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
    },
    envWithR2
  );
  assert.equal(failedTurnstile.status, 403);
  assert.deepEqual(events, ['turnstile']);
  assert.equal(r2.puts.length, 0);
});

test('valid MP4, MOV, and WebM uploads store opaque R2 keys after Turnstile and link video in GitHub issue without leaking local filenames', async () => {
  const variants = [
    { mime: 'video/mp4', ext: 'mp4', bytes: buildIsoBmffVideo({ brand: 'mp42', durationSeconds: 14, version: 1 }), baseUrl: undefined },
    { mime: 'video/quicktime', ext: 'mov', bytes: buildIsoBmffVideo({ brand: 'qt  ', durationSeconds: 8 }), baseUrl: 'https://media.spellbook.example/' },
    { mime: 'video/webm', ext: 'webm', bytes: buildWebmVideo({ docType: 'webm', durationSeconds: 15, includeDuration: true }), baseUrl: undefined }
  ];

  for (const variant of variants) {
    const r2 = createFakeR2();
    const callOrder = [];
    const wrappedR2 = {
      ...r2,
      async put(key, bytes, options) {
        callOrder.push('r2.put');
        return r2.put(key, bytes, options);
      }
    };
    const testEnv = {
      ...envBase,
      FEEDBACK_VIDEOS: wrappedR2,
      ...(variant.baseUrl ? { FEEDBACK_MEDIA_BASE_URL: variant.baseUrl } : {})
    };
    let submittedIssue = null;
    const response = await runRequest(
      multipartReq({
        ...payload,
        publicAttachmentConsent: 'true',
        videoDurationSeconds: '14',
        video: { bytes: variant.bytes, type: variant.mime, filename: 'SecretPhoneName_PrivateDeck.mov' }
      }),
      async (url, options) => {
        if (String(url).includes('/siteverify')) {
          callOrder.push('turnstile');
          return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
        }
        callOrder.push('github');
        submittedIssue = JSON.parse(options.body);
        return Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/205' }, { status: 201 });
      },
      testEnv
    );

    assert.equal(response.status, 201);
    assert.deepEqual(callOrder, ['turnstile', 'r2.put', 'github']);
    assert.equal(r2.puts.length, 1);

    const storedKey = r2.puts[0].key;
    assert.match(storedKey, new RegExp(`^fv-[0-9a-f-]{36}\\.${variant.ext}$`));
    assert.equal(r2.puts[0].options.httpMetadata.contentType, variant.mime);
    assert.ok(!JSON.stringify(r2.puts[0]).includes('SecretPhoneName'));

    const body = await response.json();
    const expectedPrefix = variant.baseUrl
      ? 'https://media.spellbook.example/'
      : `${origin}/api/feedback-media/`;
    assert.equal(body.issueUrl, 'https://github.com/Jamula/Spellbook/issues/205');
    assert.equal(body.videoUrl, `${expectedPrefix}${storedKey}`);
    assert.ok(submittedIssue.body.includes(`- Link: ${body.videoUrl}`));
    assert.ok(submittedIssue.body.includes(`- Format: ${variant.mime}`));
    assert.ok(!submittedIssue.body.includes('SecretPhoneName'));
    assert.ok(!submittedIssue.body.includes(payload.token));
  }
});

test('R2 failure avoids GitHub creation and GitHub failure cleans up the uploaded R2 object', async () => {
  const mp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 9 });

  // Case 1: R2 write fails -> GitHub is never called.
  const failingR2 = createFakeR2({ failPut: true });
  let githubCalled = false;
  const r2FailRes = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '9',
      video: { bytes: mp4, type: 'video/mp4' }
    }),
    async (url) => {
      if (String(url).includes('/siteverify'))
        return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
      githubCalled = true;
      return Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/206' }, { status: 201 });
    },
    { ...envBase, FEEDBACK_VIDEOS: failingR2 }
  );
  assert.equal(r2FailRes.status, 502);
  assert.equal(githubCalled, false);

  // Case 2: R2 write succeeds, then GitHub definitively rejects (HTTP 500) -> R2 object is cleaned up.
  const r2 = createFakeR2();
  const ghFailRes = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '9',
      video: { bytes: mp4, type: 'video/mp4' }
    }),
    async (url) => String(url).includes('/siteverify')
      ? Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' })
      : Response.json({ message: 'GitHub error' }, { status: 500 }),
    { ...envBase, FEEDBACK_VIDEOS: r2 }
  );
  assert.equal(ghFailRes.status, 502);
  assert.equal(r2.puts.length, 1);
  assert.deepEqual(r2.deletes, [r2.puts[0].key]);
  assert.equal(r2.objects.size, 0);

  // Case 3: GitHub returns HTTP 201 (issue created) but response JSON is unreadable ->
  // return 502 without false success, and RETAIN the R2 video so the created issue link does not 404.
  const r2CreatedBadBody = createFakeR2();
  const gh201BadBodyRes = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '9',
      video: { bytes: mp4, type: 'video/mp4' }
    }),
    async (url) => String(url).includes('/siteverify')
      ? Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' })
      : new Response('{truncated-json', { status: 201, headers: { 'content-type': 'application/json' } }),
    { ...envBase, FEEDBACK_VIDEOS: r2CreatedBadBody }
  );
  assert.equal(gh201BadBodyRes.status, 502);
  assert.equal(r2CreatedBadBody.puts.length, 1);
  assert.equal(r2CreatedBadBody.deletes.length, 0);
  assert.equal(r2CreatedBadBody.objects.size, 1);

  // Case 4: Ambiguous network failure calling GitHub -> return 502 and RETAIN the R2 video
  // for lifecycle expiry rather than risking a broken link on a potentially created issue.
  const r2NetworkDrop = createFakeR2();
  const ghDropRes = await runRequest(
    multipartReq({
      ...payload,
      publicAttachmentConsent: 'true',
      videoDurationSeconds: '9',
      video: { bytes: mp4, type: 'video/mp4' }
    }),
    async (url) => {
      if (String(url).includes('/siteverify'))
        return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
      throw new Error('socket hang up');
    },
    { ...envBase, FEEDBACK_VIDEOS: r2NetworkDrop }
  );
  assert.equal(ghDropRes.status, 502);
  assert.equal(r2NetworkDrop.puts.length, 1);
  assert.equal(r2NetworkDrop.deletes.length, 0);
  assert.equal(r2NetworkDrop.objects.size, 1);
});

test('aggregate R2 storage budget fails closed pre-write, on list outages, and under concurrent uploads', async () => {
  const mp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 9 });
  const okFetcher = async (url) => String(url).includes('/siteverify')
    ? Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' })
    : Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/208' }, { status: 201 });

  // 1. Pre-write budget full -> rejects with 503 before R2 put or GitHub call.
  const fullR2 = createFakeR2({ pageSize: 1 });
  await fullR2.put('fv-11111111-1111-4111-8111-111111111111.mp4', mp4);
  let githubCalls = 0;
  const fullRes = await runRequest(
    multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
    async (url) => {
      if (String(url).includes('/siteverify'))
        return Response.json({ success: true, action: 'spellbook_feedback', hostname: 'spellbook-ag4.pages.dev' });
      githubCalls += 1;
      return Response.json({ html_url: 'https://github.com/Jamula/Spellbook/issues/208' }, { status: 201 });
    },
    { ...envBase, FEEDBACK_VIDEOS: fullR2, FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES: String(mp4.byteLength + 10) }
  );
  assert.equal(fullRes.status, 503);
  assert.equal(fullR2.puts.length, 1); // Only the pre-seeded object; no new put.
  assert.equal(githubCalls, 0);

  // 2. Post-write list outage -> fails closed with 503 and rolls back the newly written object.
  const flakyR2 = createFakeR2({ failListOnCall: 2 });
  const flakyRes = await runRequest(
    multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
    okFetcher,
    { ...envBase, FEEDBACK_VIDEOS: flakyR2 }
  );
  assert.equal(flakyRes.status, 503);
  assert.equal(flakyR2.puts.length, 1);
  assert.equal(flakyR2.deletes.length, 1);
  assert.equal(flakyR2.objects.size, 0);

  // 3. Simultaneous concurrent uploads where both post-write lists see {A, B} > budget:
  // checking full post-write totals conservatively rolls back BOTH uploads so storage never exceeds budget.
  let arrived = 0;
  let releaseBarrier;
  const barrier = new Promise(resolve => { releaseBarrier = resolve; });
  const raceR2 = createFakeR2({
    async onBeforePut() {
      arrived += 1;
      if (arrived === 2) releaseBarrier();
      await barrier;
    }
  });
  const raceEnv = {
    ...envBase,
    FEEDBACK_VIDEOS: raceR2,
    FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES: String(mp4.byteLength + 5)
  };
  const originalFetch = globalThis.fetch;
  globalThis.fetch = okFetcher;
  let raceResponses;
  try {
    raceResponses = await Promise.all([
      onRequestPost({
        request: multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
        env: raceEnv
      }),
      onRequestPost({
        request: multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
        env: raceEnv
      })
    ]);
  } finally {
    globalThis.fetch = originalFetch;
  }
  assert.deepEqual(raceResponses.map(r => r.status), [503, 503]);
  assert.equal(raceR2.objects.size, 0);
  assert.equal(raceR2.deletes.length, 2);

  // 4. Tied-timestamp staggered race: A writes and completes its post-write list seeing only {A} (passes),
  // then B writes with the EXACT SAME uploaded timestamp and a lexicographically smaller key; B's post-write
  // list sees {B, A} whose full total exceeds budget, so B MUST roll back rather than succeeding via prefix check.
  const tiedTimestamp = new Date(1700000005000);
  const staggeredObjects = new Map();
  const staggeredDeletes = [];
  const staggeredR2 = {
    async list({ prefix = '' } = {}) {
      const objs = [...staggeredObjects.entries()]
        .filter(([key]) => key.startsWith(prefix))
        .map(([key, entry]) => ({ key, size: entry.size, uploaded: tiedTimestamp }));
      return { objects: objs, truncated: false };
    },
    async put(key, value) {
      staggeredObjects.set(key, { size: value.byteLength, uploaded: tiedTimestamp });
    },
    async delete(key) {
      staggeredDeletes.push(key);
      staggeredObjects.delete(key);
    },
    async get() { return null; }
  };
  const originalRandomUuid = crypto.randomUUID.bind(crypto);
  const uuids = [
    'ffffffff-ffff-4fff-8fff-ffffffffffff', // A: larger key, commits first
    '00000000-0000-4000-8000-000000000000'  // B: smaller key, tied timestamp, commits second
  ];
  let uuidIdx = 0;
  let preWriteDone = 0;
  let releaseAfterBothPreWrites;
  const bothPreWritesDone = new Promise(resolve => { releaseAfterBothPreWrites = resolve; });
  let releaseB;
  const waitForAPostWrite = new Promise(resolve => { releaseB = resolve; });
  let putCalls = 0;
  const origPut = staggeredR2.put;
  staggeredR2.put = async (key, value) => {
    putCalls += 1;
    const isB = putCalls === 2;
    if (isB) await waitForAPostWrite;
    await origPut(key, value);
  };
  const origList = staggeredR2.list;
  let listCalls = 0;
  staggeredR2.list = async (opts) => {
    listCalls += 1;
    const callNum = listCalls;
    const result = await origList(opts);
    // Calls 1 & 2 are A and B pre-write lists (both see empty bucket before either puts).
    if (callNum <= 2) {
      preWriteDone += 1;
      if (preWriteDone === 2) releaseAfterBothPreWrites();
      await bothPreWritesDone;
    } else if (callNum === 3) {
      // Call 3 is A's post-write list (sees only A); release B to put and run its post-write list.
      releaseB();
    }
    return result;
  };
  crypto.randomUUID = () => uuids[uuidIdx++];
  globalThis.fetch = okFetcher;
  try {
    const staggeredEnv = {
      ...envBase,
      FEEDBACK_VIDEOS: staggeredR2,
      FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES: String(mp4.byteLength + 5)
    };
    const [resA, resB] = await Promise.all([
      onRequestPost({
        request: multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
        env: staggeredEnv
      }),
      onRequestPost({
        request: multipartReq({ ...payload, publicAttachmentConsent: 'true', video: { bytes: mp4, type: 'video/mp4' } }),
        env: staggeredEnv
      })
    ]);
    assert.deepEqual([resA.status, resB.status].sort(), [201, 503]);
    assert.equal(staggeredObjects.size, 1);
    assert.equal(staggeredDeletes.length, 1);
  } finally {
    crypto.randomUUID = originalRandomUuid;
    globalThis.fetch = originalFetch;
  }
});

test('crafted multi-megabyte EBML DocType is rejected in bounded time without allocating the field', () => {
  // Craft a 4 MiB EBML header whose DocType element is "webm" followed by ~4 MiB of NUL padding.
  const docTypeLen = 4 * 1024 * 1024;
  const docTypeHeader = Buffer.from([
    0x42, 0x82,
    0x10 | ((docTypeLen >>> 24) & 0x0f),
    (docTypeLen >>> 16) & 0xff,
    (docTypeLen >>> 8) & 0xff,
    docTypeLen & 0xff
  ]);
  const ebmlBodyLen = docTypeHeader.length + docTypeLen;
  const ebmlHeader = Buffer.from([
    0x1a, 0x45, 0xdf, 0xa3,
    0x10 | ((ebmlBodyLen >>> 24) & 0x0f),
    (ebmlBodyLen >>> 16) & 0xff,
    (ebmlBodyLen >>> 8) & 0xff,
    ebmlBodyLen & 0xff
  ]);
  const crafted = new Uint8Array(ebmlHeader.length + ebmlBodyLen);
  crafted.set(ebmlHeader, 0);
  crafted.set(docTypeHeader, ebmlHeader.length);
  writeAscii(crafted, ebmlHeader.length + docTypeHeader.length, 'webm');

  const res = validateVideoUpload({ bytes: crafted, mimeType: 'video/webm', reportedDurationSeconds: null });
  assert.equal(res.ok, false);
  assert.equal(res.status, 415);
});

test('crafted multi-megabyte ftyp boxes are checked in bounded time without allocating all compatible brands', () => {
  // Craft a 4 MiB ftyp box containing ~1 million non-matching compatible brands, followed by a valid moov/mvhd.
  const ftypSize = 4 * 1024 * 1024;
  const validTail = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 10 }).subarray(20); // moov+mvhd
  const crafted = new Uint8Array(ftypSize + validTail.byteLength);
  const view = new DataView(crafted.buffer);
  view.setUint32(0, ftypSize, false);
  writeAscii(crafted, 4, 'ftyp');
  writeAscii(crafted, 8, 'xxxx'); // Non-matching major brand
  // Place a matching brand far past the 64-brand scan bound to prove scanning is strictly bounded.
  writeAscii(crafted, ftypSize - 4, 'isom');
  crafted.set(validTail, ftypSize);

  const rejected = validateVideoUpload({ bytes: crafted, mimeType: 'video/mp4', reportedDurationSeconds: null });
  assert.equal(rejected.ok, false);
  assert.equal(rejected.status, 415);

  // Fast-path: when majorBrand already matches, validation succeeds immediately without scanning compatible brands.
  writeAscii(crafted, 8, 'isom');
  const accepted = validateVideoUpload({ bytes: crafted, mimeType: 'video/mp4', reportedDurationSeconds: null });
  assert.equal(accepted.ok, true);
  assert.equal(accepted.durationSeconds, 10);
});

test('feedback-media retrieval endpoint enforces opaque keys, security headers, HEAD, and Range playback', async () => {
  const r2 = createFakeR2();
  const key = 'fv-12345678-1234-4234-8234-123456789abc.mp4';
  const mp4 = buildIsoBmffVideo({ brand: 'isom', durationSeconds: 5 });
  await r2.put(key, mp4, { httpMetadata: { contentType: 'video/mp4' } });

  // Invalid / traversal keys never touch R2.
  for (const badKey of ['../secret.mp4', 'fv-not-a-uuid.mp4', 'fv-12345678-1234-4234-8234-123456789abc.html', '']) {
    const res = await onMediaGet({ request: new Request(`${origin}/api/feedback-media/bad`), params: { key: badKey }, env: { FEEDBACK_VIDEOS: r2 } });
    assert.equal(res.status, 404);
  }
  assert.equal(r2.gets.length, 0);

  // Unbound R2 returns 404.
  assert.equal((await onMediaGet({ request: new Request(`${origin}/api/feedback-media/${key}`), params: { key }, env: {} })).status, 404);

  // HEAD request succeeds with playback-compatible security headers (allows same-origin media load without sandbox).
  const headRes = await onMediaHead({ params: { key }, env: { FEEDBACK_VIDEOS: r2 } });
  assert.equal(headRes.status, 200);
  assert.equal(headRes.headers.get('content-type'), 'video/mp4');
  assert.equal(headRes.headers.get('content-length'), String(mp4.byteLength));
  assert.equal(headRes.headers.get('x-content-type-options'), 'nosniff');
  assert.equal(headRes.headers.get('content-security-policy'), MEDIA_CONTENT_SECURITY_POLICY);
  assert.ok(headRes.headers.get('content-security-policy').includes("media-src 'self'"));
  assert.ok(!headRes.headers.get('content-security-policy').includes('sandbox'));
  assert.equal(headRes.headers.get('accept-ranges'), 'bytes');

  // Full GET returns full video bytes.
  const fullRes = await onMediaGet({ request: new Request(`${origin}/api/feedback-media/${key}`), params: { key }, env: { FEEDBACK_VIDEOS: r2 } });
  assert.equal(fullRes.status, 200);
  assert.deepEqual(new Uint8Array(await fullRes.arrayBuffer()), mp4);

  // Range GET returns 206 Partial Content for Safari video streaming.
  const rangeRes = await onMediaGet({
    request: new Request(`${origin}/api/feedback-media/${key}`, { headers: { Range: 'bytes=0-15' } }),
    params: { key },
    env: { FEEDBACK_VIDEOS: r2 }
  });
  assert.equal(rangeRes.status, 206);
  assert.equal(rangeRes.headers.get('content-range'), `bytes 0-15/${mp4.byteLength}`);
  assert.equal(rangeRes.headers.get('content-length'), '16');
  assert.deepEqual(new Uint8Array(await rangeRes.arrayBuffer()), mp4.subarray(0, 16));

  // Invalid Range returns 416.
  const badRange = await onMediaGet({
    request: new Request(`${origin}/api/feedback-media/${key}`, { headers: { Range: 'bytes=9999-10000' } }),
    params: { key },
    env: { FEEDBACK_VIDEOS: r2 }
  });
  assert.equal(badRange.status, 416);
});

test('client feedback.js validates videos locally, strips private filenames on upload, and preserves video on failed submit', async () => {
  const clientSource = readFileSync(new URL('../Spellbook/wwwroot/js/feedback.js', import.meta.url), 'utf8');
  let nextDuration = 12;
  let shouldErrorMetadata = false;
  const revokedUrls = [];
  let urlCounter = 0;
  let turnstileCallback = null;
  let turnstileResets = 0;
  let fetchHandler = async () => Response.json({
    enabled: true,
    siteKey: 'public-site-key',
    videoUploadsEnabled: true,
    videoLimits: { maxBytes: MAX_VIDEO_BYTES, maxDurationSeconds: MAX_VIDEO_DURATION_SECONDS }
  });

  const sandbox = {
    window: {
      turnstile: {
        render(_el, opts) { turnstileCallback = opts.callback; return 'widget-1'; },
        remove() {},
        reset() { turnstileResets += 1; }
      }
    },
    document: {
      createElement(tag) {
        if (tag !== 'video') return {};
        const listeners = new Map();
        const videoEl = {
          preload: '',
          muted: false,
          playsInline: false,
          duration: nextDuration,
          addEventListener(name, fn) { listeners.set(name, fn); },
          removeEventListener(name) { listeners.delete(name); },
          removeAttribute() {},
          load() {},
          set src(_val) {
            queueMicrotask(() => {
              if (shouldErrorMetadata) listeners.get('error')?.();
              else {
                videoEl.duration = nextDuration;
                listeners.get('loadedmetadata')?.();
              }
            });
          }
        };
        return videoEl;
      },
      head: { appendChild() {} }
    },
    URL: {
      createObjectURL() { return `blob:spellbook/${++urlCounter}`; },
      revokeObjectURL(url) { revokedUrls.push(url); }
    },
    fetch: (...args) => fetchHandler(...args),
    FormData,
    Blob,
    setTimeout,
    clearTimeout
  };
  vm.runInNewContext(clientSource, sandbox, { filename: 'feedback.js' });
  const api = sandbox.window.spellbookFeedback;

  const dialog = {
    shown: false,
    showModal() { this.shown = true; },
    close() { this.shown = false; },
    querySelector() { return {}; }
  };
  const openResult = await api.open(dialog);
  assert.equal(openResult.enabled, true);
  assert.equal(openResult.videoUploadsEnabled, true);

  // Reject unsupported MIME without network call.
  let networkCalls = 0;
  fetchHandler = async () => { networkCalls++; throw new Error('no network during selection'); };
  const badInput = { files: [{ name: 'photo.png', type: 'image/png', size: 1024 }], value: 'C:\\photo.png' };
  const badRes = await api.inspectSelectedVideo(badInput, MAX_VIDEO_BYTES, MAX_VIDEO_DURATION_SECONDS);
  assert.equal(badRes.valid, false);
  assert.match(badRes.error, /Unsupported video format/);
  assert.equal(badInput.value, '');

  // Reject > 60s video and revoke preview URL.
  nextDuration = 72;
  const longInput = { files: [new Blob([new Uint8Array(64)], { type: 'video/mp4' })], value: 'long.mp4' };
  longInput.files[0].name = 'long.mp4';
  const longRes = await api.inspectSelectedVideo(longInput, MAX_VIDEO_BYTES, MAX_VIDEO_DURATION_SECONDS);
  assert.equal(longRes.valid, false);
  assert.match(longRes.error, /too long/);
  assert.equal(revokedUrls.length, 1);
  assert.equal(networkCalls, 0);

  // Accept valid short video locally.
  nextDuration = 11;
  const goodFile = new Blob([buildIsoBmffVideo({ brand: 'isom', durationSeconds: 11 })], { type: 'video/mp4' });
  Object.defineProperty(goodFile, 'name', { value: 'JohnDoe_PrivateScan.mp4' });
  const goodInput = { files: [goodFile], value: 'JohnDoe_PrivateScan.mp4' };
  const goodRes = await api.inspectSelectedVideo(goodInput, MAX_VIDEO_BYTES, MAX_VIDEO_DURATION_SECONDS);
  assert.equal(goodRes.valid, true);
  assert.equal(goodRes.previewUrl, 'blob:spellbook/2');
  assert.equal(networkCalls, 0);

  // Failed submit resets Turnstile token AND retains the video for retry.
  turnstileCallback('single-use-token-1');
  fetchHandler = async () => Response.json({ error: 'Video upload unavailable' }, { status: 502 });
  await assert.rejects(
    api.submit('Bug', 'Scan bug', 'Video shows card scan failing on glare.', true, true),
    /Video upload unavailable/
  );
  assert.equal(turnstileResets, 1);

  // Retry succeeds and strips the private filename before sending multipart FormData.
  turnstileCallback('single-use-token-2');
  let uploadedFilename = null;
  let uploadedConsent = null;
  fetchHandler = async (_url, options) => {
    assert.ok(options.body instanceof FormData);
    uploadedFilename = options.body.get('video')?.name;
    uploadedConsent = options.body.get('publicAttachmentConsent');
    return Response.json({ issueUrl: 'https://github.com/Jamula/Spellbook/issues/300' }, { status: 201 });
  };
  const issueUrl = await api.submit('Bug', 'Scan bug', 'Video shows card scan failing on glare.', true, true);
  assert.equal(issueUrl, 'https://github.com/Jamula/Spellbook/issues/300');
  assert.equal(uploadedFilename, 'attachment.mp4');
  assert.equal(uploadedConsent, 'true');
  assert.ok(revokedUrls.includes('blob:spellbook/2'));
});

test('client feedback.js invalidates in-flight metadata inspection on remove or close and revokes stale preview URL', async () => {
  const clientSource = readFileSync(new URL('../Spellbook/wwwroot/js/feedback.js', import.meta.url), 'utf8');
  const revokedUrls = [];
  let urlCounter = 0;
  let pendingListeners = null;
  let pendingVideoEl = null;

  const sandbox = {
    window: {
      turnstile: {
        render(_el, opts) { opts.callback('valid-token'); return 'w-1'; },
        remove() {},
        reset() {}
      }
    },
    document: {
      createElement(tag) {
        if (tag !== 'video') return {};
        const listeners = new Map();
        const videoEl = {
          preload: '',
          muted: false,
          playsInline: false,
          duration: 10,
          addEventListener(name, fn) { listeners.set(name, fn); },
          removeEventListener(name) { listeners.delete(name); },
          removeAttribute() {},
          load() {},
          set src(_val) {
            pendingListeners = listeners;
            pendingVideoEl = videoEl;
          }
        };
        return videoEl;
      },
      head: { appendChild() {} }
    },
    URL: {
      createObjectURL() { return `blob:spellbook/stale-${++urlCounter}`; },
      revokeObjectURL(url) { revokedUrls.push(url); }
    },
    fetch: async () => Response.json({
      enabled: true,
      siteKey: 'public-site-key',
      videoUploadsEnabled: true,
      videoLimits: { maxBytes: MAX_VIDEO_BYTES, maxDurationSeconds: MAX_VIDEO_DURATION_SECONDS }
    }),
    FormData,
    Blob,
    setTimeout,
    clearTimeout
  };
  vm.runInNewContext(clientSource, sandbox, { filename: 'feedback.js' });
  const api = sandbox.window.spellbookFeedback;

  const dialog = {
    showModal() {},
    close() {},
    addEventListener() {},
    querySelector() { return {}; }
  };
  await api.open(dialog);

  // Start slow metadata inspection, then clearVideo before loadedmetadata fires.
  const file1 = new Blob([buildIsoBmffVideo({ brand: 'isom', durationSeconds: 10 })], { type: 'video/mp4' });
  Object.defineProperty(file1, 'name', { value: 'removed.mp4' });
  const input = { files: [file1], value: 'removed.mp4' };
  const inspectPromise = api.inspectSelectedVideo(input, MAX_VIDEO_BYTES, MAX_VIDEO_DURATION_SECONDS);
  assert.ok(pendingListeners);

  api.clearVideo(input);
  pendingVideoEl.duration = 10;
  pendingListeners.get('loadedmetadata')();
  const staleResult = await inspectPromise;

  assert.equal(staleResult.selected, false);
  assert.equal(staleResult.valid, false);
  assert.ok(revokedUrls.includes('blob:spellbook/stale-1'));

  // Trying to submit with includeVideo=true must fail because stale inspection did NOT restore selectedVideo.
  await assert.rejects(
    api.submit('Bug', 'Title', 'Long enough description text.', true, true),
    /no longer selected/
  );
});
