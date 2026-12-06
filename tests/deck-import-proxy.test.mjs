import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  createRateLimiter,
  getProxyStatus,
  handleDeckImportRequest,
  isSafeUpstreamUrl,
  normalizeMoxfieldDeck,
  parseRetryAfterHeader,
  resolveAllowedOrigin,
  validateApprovedUserAgent,
  verifySameOriginRequest
} from '../functions/_lib/deck-import-proxy.js';
import { onRequest, onRequestGet } from '../functions/api/deck-import.js';

const ORIGIN = 'https://spellbook-ag4.pages.dev';
const APPROVED_UA = 'SpellbookDeckLab/1.0 (+https://github.com/Jamula/Spellbook)';
const ENABLED_ENV = {
  DECK_PROXY_ORIGIN: ORIGIN,
  DECK_PROXY_MOXFIELD_ENABLED: 'true',
  MOXFIELD_APPROVED_USER_AGENT: APPROVED_UA
};

function makeRequest(query = '', headers = {}, method = 'GET', origin = ORIGIN) {
  const url = `${origin}/api/deck-import${query ? `?${query}` : ''}`;
  return new Request(url, { method, headers });
}

function sameOriginHeaders(extra = {}) {
  return {
    Origin: ORIGIN,
    'Sec-Fetch-Site': 'same-origin',
    'CF-Connecting-IP': '198.51.100.10',
    ...extra
  };
}

function sampleMoxfieldV3Deck() {
  return {
    name: '  Boros Angels  ',
    format: 'commander',
    boards: {
      commanders: {
        cards: {
          c1: {
            quantity: 1,
            finish: 'foil',
            card: { name: 'Avacyn, Angel of Hope', set: 'avr', cn: '6' }
          }
        }
      },
      mainboard: {
        cards: {
          m1: { quantity: 1, finish: 'nonFoil', card: { name: 'Swords to Plowshares' } },
          m2: { quantity: 35, finish: 'nonFoil', card: { name: 'Plains' } }
        }
      },
      sideboard: {
        cards: {
          s1: { quantity: 1, finish: 'nonFoil', card: { name: 'Fire // Ice' } }
        }
      },
      maybeboard: {
        cards: {
          mb1: { quantity: 1, finish: 'nonFoil', card: { name: 'Wrath of God' } }
        }
      },
      companions: {
        cards: {
          cp1: { quantity: 1, finish: 'nonFoil', card: { name: 'Kaheera, the Orphanguard' } }
        }
      },
      tokens: {
        cards: {
          t1: { quantity: 1, finish: 'nonFoil', card: { name: 'Angel Token' } }
        }
      }
    }
  };
}

test('fail-closed default status and fetch block all providers without upstream calls or secret leakage', async () => {
  let upstreamCalls = 0;
  const fetchImpl = async () => {
    upstreamCalls += 1;
    throw new Error('Unexpected upstream fetch');
  };

  const statusResp = await handleDeckImportRequest({
    request: makeRequest(),
    env: {},
    fetchImpl
  });
  assert.equal(statusResp.status, 200);
  const statusJson = await statusResp.json();
  assert.equal(statusJson.proxyEnabled, false);
  assert.equal(statusJson.providers.moxfield.enabled, false);
  assert.equal(statusJson.providers.archidekt.enabled, false);
  assert.equal(statusJson.providers.scryfall.enabled, false);

  const enabledStatusResp = await onRequestGet({ request: makeRequest(), env: ENABLED_ENV });
  const enabledText = await enabledStatusResp.text();
  assert.equal(enabledStatusResp.status, 200);
  assert.ok(!enabledText.includes(APPROVED_UA), 'Approved User-Agent must never leak in status response');
  const parsedEnabled = JSON.parse(enabledText);
  assert.equal(parsedEnabled.proxyEnabled, true);
  assert.equal(parsedEnabled.providers.moxfield.enabled, true);
  assert.equal(parsedEnabled.providers.archidekt.enabled, false);
  assert.equal(parsedEnabled.providers.scryfall.enabled, false);

  // Disabled Moxfield returns 503 with zero upstream calls.
  const disabledMox = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: {},
    fetchImpl
  });
  assert.equal(disabledMox.status, 503);
  assert.equal((await disabledMox.json()).code, 'provider_unavailable');

  // Flag true without approved UA fails closed.
  const missingUa = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: { DECK_PROXY_MOXFIELD_ENABLED: 'true', MOXFIELD_APPROVED_USER_AGENT: 'Mozilla/5.0 fake' },
    fetchImpl
  });
  assert.equal(missingUa.status, 503);

  // Archidekt and Scryfall remain permanently fail-closed even when Moxfield is enabled.
  const arch = await handleDeckImportRequest({
    request: makeRequest('provider=archidekt&id=123456', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl
  });
  assert.equal(arch.status, 503);
  assert.equal((await arch.json()).provider, 'archidekt');

  const scry = await handleDeckImportRequest({
    request: makeRequest('provider=scryfall&id=12345678-1234-1234-1234-123456789abc', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl
  });
  assert.equal(scry.status, 503);
  assert.equal((await scry.json()).provider, 'scryfall');

  assert.equal(upstreamCalls, 0);
});

test('non-GET methods return 405 without CORS allow headers', async () => {
  for (const method of ['POST', 'PUT', 'DELETE', 'OPTIONS']) {
    const resp = await onRequest({
      request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders(), method),
      env: ENABLED_ENV
    });
    assert.equal(resp.status, 405);
    assert.equal(resp.headers.get('allow'), 'GET');
    assert.equal(resp.headers.get('access-control-allow-origin'), null);
  }
});

test('same-origin check blocks cross-origin, anonymous, forged referer, and bad env origins', async () => {
  let upstreamCalls = 0;
  const fetchImpl = async () => {
    upstreamCalls += 1;
    throw new Error('Unexpected fetch');
  };

  const cases = [
    makeRequest('provider=moxfield&id=AbCdEf_12345', {}),
    makeRequest('provider=moxfield&id=AbCdEf_12345', { Origin: 'https://evil.example' }),
    makeRequest('provider=moxfield&id=AbCdEf_12345', { 'Sec-Fetch-Site': 'cross-site' }),
    makeRequest('provider=moxfield&id=AbCdEf_12345', { 'Sec-Fetch-Site': 'same-site' }),
    makeRequest('provider=moxfield&id=AbCdEf_12345', { Referer: 'https://evil.example/page' }),
    makeRequest('provider=moxfield&id=AbCdEf_12345', { Referer: 'not-a-url' }),
    makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders(), 'GET', 'https://other.pages.dev')
  ];

  for (const request of cases) {
    const resp = await handleDeckImportRequest({ request, env: ENABLED_ENV, fetchImpl });
    assert.equal(resp.status, 403);
    assert.equal(resp.headers.get('access-control-allow-origin'), null);
  }

  // Referer-only (older Safari without Sec-Fetch-Site/Origin on GET) is accepted when exact origin matches.
  assert.equal(
    verifySameOriginRequest(
      makeRequest('provider=moxfield&id=AbCdEf_12345', { Referer: `${ORIGIN}/settings` }),
      ORIGIN
    ),
    true
  );

  // Invalid configured DECK_PROXY_ORIGIN fails closed.
  assert.equal(resolveAllowedOrigin({ DECK_PROXY_ORIGIN: 'http://spellbook-ag4.pages.dev' }), null);
  assert.equal(resolveAllowedOrigin({ DECK_PROXY_ORIGIN: 'https://127.0.0.1' }), null);
  assert.equal(resolveAllowedOrigin({ DECK_PROXY_ORIGIN: 'https://localhost' }), null);
  assert.equal(resolveAllowedOrigin({ DECK_PROXY_ORIGIN: 'https://spellbook-ag4.pages.dev/path' }), null);

  assert.equal(upstreamCalls, 0);
});

test('SSRF and input validation block arbitrary hosts, IPs, credentials, ports, and malformed IDs', async () => {
  assert.equal(isSafeUpstreamUrl('https://api2.moxfield.com/v3/decks/all/AbCdEf_123', ['api2.moxfield.com']), true);
  for (const unsafe of [
    'http://api2.moxfield.com/v3/decks/all/AbCdEf_123',
    'https://user:pass@api2.moxfield.com/v3/decks/all/AbCdEf_123',
    'https://api2.moxfield.com:8443/v3/decks/all/AbCdEf_123',
    'https://127.0.0.1/v3/decks/all/AbCdEf_123',
    'https://169.254.169.254/latest/meta-data/',
    'https://[::1]/v3/decks/all/AbCdEf_123',
    'https://localhost/v3/decks/all/AbCdEf_123',
    'https://metadata.internal/v3/decks/all/AbCdEf_123',
    'https://api2.moxfield.com./v3/decks/all/AbCdEf_123',
    'https://api2.moxfield.com.evil.example/v3/decks/all/AbCdEf_123'
  ]) {
    assert.equal(isSafeUpstreamUrl(unsafe, ['api2.moxfield.com', '127.0.0.1', 'localhost']), false, unsafe);
  }

  for (const badQuery of [
    'provider=unknown&id=AbCdEf_12345',
    'provider=constructor&id=AbCdEf_12345',
    'provider=__proto__&id=AbCdEf_12345',
    'provider=toString&id=AbCdEf_12345',
    'provider=moxfield&id=short',
    'provider=moxfield&id=https://evil.example/deck',
    'provider=moxfield&id=../../secret',
    'provider=archidekt&id=0',
    'provider=scryfall&id=not-a-uuid'
  ]) {
    const resp = await handleDeckImportRequest({
      request: makeRequest(badQuery, sameOriginHeaders()),
      env: ENABLED_ENV,
      fetchImpl: async () => {
        throw new Error('Must not fetch on invalid input');
      }
    });
    assert.equal(resp.status, 400, badQuery);
  }
});

test('approved Moxfield proxy request strips client credentials, enforces allowlist, and normalizes deck JSON', async () => {
  let seenUrl;
  let seenOptions;
  const fetchImpl = async (url, options) => {
    seenUrl = url;
    seenOptions = options;
    return new Response(JSON.stringify(sampleMoxfieldV3Deck()), {
      status: 200,
      headers: { 'content-type': 'application/json; charset=utf-8' }
    });
  };

  const resp = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders({
      Authorization: 'Bearer client-secret',
      Cookie: 'session=client-cookie',
      'User-Agent': 'ClientBrowser/1.0'
    })),
    env: ENABLED_ENV,
    fetchImpl,
    rateLimiter: createRateLimiter()
  });

  assert.equal(resp.status, 200);
  assert.equal(seenUrl, 'https://api2.moxfield.com/v3/decks/all/AbCdEf_12345');
  assert.equal(seenOptions.method, 'GET');
  assert.equal(seenOptions.redirect, 'manual');
  assert.deepEqual(seenOptions.headers, {
    accept: 'application/json',
    'user-agent': APPROVED_UA
  });

  const body = await resp.json();
  assert.equal(body.name, 'Boros Angels');
  assert.equal(body.format, 'Commander');
  assert.equal(body.cards.length, 6);
  assert.deepEqual(body.cards[0], {
    name: 'Avacyn, Angel of Hope',
    quantity: 1,
    section: 'Commander',
    hasPrintingDetails: true
  });
  assert.ok(body.cards.some(c => c.name === 'Fire // Ice' && c.section === 'Sideboard'));
  assert.ok(body.cards.some(c => c.name === 'Wrath of God' && c.section === 'Maybeboard'));
  assert.ok(body.cards.some(c => c.name === 'Kaheera, the Orphanguard' && c.section === 'companions'));
  assert.ok(!body.cards.some(c => c.name === 'Angel Token'), 'Tokens board must be omitted');
});

test('normalizer handles Moxfield v2 shape, omitted/blank formats, unknown formats, and rejects invalid formats/payloads', async () => {
  const v2 = normalizeMoxfieldDeck({
    name: 'Legacy Brew',
    format: 'pioneer',
    mainboard: {
      a: { quantity: 4, card: { name: 'Opt' } }
    }
  });
  assert.equal(v2.name, 'Legacy Brew');
  assert.equal(v2.format, 'pioneer');
  assert.deepEqual(v2.cards, [{ name: 'Opt', quantity: 4, section: 'Main', hasPrintingDetails: false }]);

  // Omitted, null, or blank format is allowed and omitted from normalized output.
  for (const format of [undefined, null, '   ']) {
    const deck = normalizeMoxfieldDeck({
      name: 'No Format',
      ...(format !== undefined ? { format } : {}),
      mainboard: { a: { quantity: 1, card: { name: 'Plains' } } }
    });
    assert.equal('format' in deck, false);
  }

  for (const bad of [
    null,
    [],
    { name: '', boards: {} },
    { name: 'Bad\nName', boards: {} },
    { name: 'InvalidNumericFormat', format: 123, mainboard: { a: { quantity: 1, card: { name: 'Opt' } } } },
    { name: 'InvalidObjectFormat', format: { id: 'modern' }, mainboard: { a: { quantity: 1, card: { name: 'Opt' } } } },
    { name: 'OverlongFormat', format: 'f'.repeat(81), mainboard: { a: { quantity: 1, card: { name: 'Opt' } } } },
    { name: 'ControlCharFormat', format: 'Modern\nBad', mainboard: { a: { quantity: 1, card: { name: 'Opt' } } } },
    { name: 'Empty', boards: { mainboard: { cards: {} } } },
    { name: 'ArrayBoards', boards: [] },
    {
      name: 'MalformedBoardV3',
      boards: {
        commanders: { cards: { c1: { quantity: 1, card: { name: 'Avacyn, Angel of Hope' } } } },
        mainboard: []
      }
    },
    {
      name: 'MalformedBoardCardsV3',
      boards: {
        commanders: { cards: { c1: { quantity: 1, card: { name: 'Avacyn, Angel of Hope' } } } },
        mainboard: { cards: [] }
      }
    },
    {
      name: 'MalformedBoardV2',
      commanders: { c1: { quantity: 1, card: { name: 'Avacyn, Angel of Hope' } } },
      mainboard: []
    },
    { name: 'BadQty', boards: { mainboard: { cards: { a: { quantity: 0, card: { name: 'Opt' } } } } } },
    { name: 'BadCard', boards: { mainboard: { cards: { a: { quantity: 1, card: { name: '' } } } } } }
  ]) {
    assert.throws(() => normalizeMoxfieldDeck(bad));
  }

  // Invalid format in upstream JSON fails closed with 502 malformed_payload rather than defaulting to Casual 60-card.
  const badFormatResp = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl: async () => new Response(JSON.stringify({
      name: 'Malformed Format Deck',
      format: 123,
      mainboard: { a: { quantity: 1, card: { name: 'Plains' } } }
    }), { status: 200, headers: { 'content-type': 'application/json' } })
  });
  assert.equal(badFormatResp.status, 502);
  assert.equal((await badFormatResp.json()).code, 'malformed_payload');
});

test('upstream redirects, non-JSON WAF responses, 404/403, 5xx, timeout, and >2MB streaming responses fail safely', async () => {
  const req = () => makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders());

  // 3xx redirect blocked without following.
  const redirectResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    fetchImpl: async () => new Response(null, { status: 302, headers: { location: 'https://evil.example/steal' } })
  });
  assert.equal(redirectResp.status, 502);
  assert.equal((await redirectResp.json()).code, 'redirect_blocked');

  // HTML WAF/challenge page returned as 200 text/html is rejected.
  const htmlResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    fetchImpl: async () => new Response('<html>Just a moment...</html>', {
      status: 200,
      headers: { 'content-type': 'text/html' }
    })
  });
  assert.equal(htmlResp.status, 502);
  assert.equal((await htmlResp.json()).code, 'malformed_payload');

  // 401/403/404 mapped to 404 without leaking upstream details or server UA.
  for (const status of [401, 403, 404]) {
    const resp = await handleDeckImportRequest({
      request: req(),
      env: ENABLED_ENV,
      fetchImpl: async () => new Response(`secret ${APPROVED_UA}`, { status })
    });
    assert.equal(resp.status, 404);
    const text = await resp.text();
    assert.ok(!text.includes(APPROVED_UA));
    assert.equal(JSON.parse(text).code, 'not_found_or_private');
  }

  // Upstream 500 -> 502.
  const serverErr = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    fetchImpl: async () => new Response('boom', { status: 500 })
  });
  assert.equal(serverErr.status, 502);

  // Timeout during fetch headers -> 504.
  const timeoutResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    timeoutMs: 100,
    fetchImpl: (_url, { signal }) => new Promise((_, reject) => {
      signal.addEventListener('abort', () => {
        const err = new Error('aborted');
        err.name = 'AbortError';
        reject(err);
      });
    })
  });
  assert.equal(timeoutResp.status, 504);
  assert.equal((await timeoutResp.json()).code, 'timeout');

  // Timeout during stalled response body streaming -> 504 and cancels reader.
  let stalledCancelled = false;
  const stalledStream = new ReadableStream({
    pull() {
      return new Promise(() => {});
    },
    cancel() {
      stalledCancelled = true;
    }
  });
  const stalledBodyResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    timeoutMs: 100,
    fetchImpl: async () => new Response(stalledStream, {
      status: 200,
      headers: { 'content-type': 'application/json' }
    })
  });
  assert.equal(stalledBodyResp.status, 504);
  assert.equal((await stalledBodyResp.json()).code, 'timeout');
  assert.equal(stalledCancelled, true);

  // Oversized streaming response without Content-Length cancels stream and returns 502.
  let cancelled = false;
  const oversizedStream = new ReadableStream({
    start(controller) {
      controller.enqueue(new Uint8Array(2048));
    },
    cancel() {
      cancelled = true;
    }
  });
  const largeResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    maxBytes: 1024,
    fetchImpl: async () => new Response(oversizedStream, {
      status: 200,
      headers: { 'content-type': 'application/json' }
    })
  });
  assert.equal(largeResp.status, 502);
  assert.equal((await largeResp.json()).code, 'response_too_large');
  assert.equal(cancelled, true);

  // Oversized declared Content-Length fails fast.
  const headerLargeResp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    maxBytes: 1024,
    fetchImpl: async () => new Response('{}', {
      status: 200,
      headers: { 'content-type': 'application/json', 'content-length': '2048' }
    })
  });
  assert.equal(headerLargeResp.status, 502);
  assert.equal((await headerLargeResp.json()).code, 'response_too_large');

  // Invalid UTF-8 in streaming response cancels the reader and returns 502 malformed_payload.
  let badUtf8Cancelled = false;
  const badUtf8Stream = new ReadableStream({
    start(controller) {
      controller.enqueue(new Uint8Array([0xff, 0xfe]));
    },
    cancel() {
      badUtf8Cancelled = true;
    }
  });
  const badUtf8Resp = await handleDeckImportRequest({
    request: req(),
    env: ENABLED_ENV,
    fetchImpl: async () => new Response(badUtf8Stream, {
      status: 200,
      headers: { 'content-type': 'application/json' }
    })
  });
  assert.equal(badUtf8Resp.status, 502);
  assert.equal((await badUtf8Resp.json()).code, 'malformed_payload');
  assert.equal(badUtf8Cancelled, true);
});

test('rate limiter enforces provider pacing, per-client window, and upstream 429 Retry-After cooldowns', async () => {
  let nowMs = Date.parse('2026-12-05T12:00:00Z');
  const limiter = createRateLimiter({
    windowMs: 60_000,
    maxRequestsPerWindow: 2,
    providerMinIntervalMs: 1_000
  });
  let upstreamCalls = 0;

  const okFetch = async () => {
    upstreamCalls += 1;
    return new Response(JSON.stringify(sampleMoxfieldV3Deck()), {
      status: 200,
      headers: { 'content-type': 'application/json' }
    });
  };

  // First call succeeds.
  const first = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(first.status, 200);
  assert.equal(upstreamCalls, 1);

  // Immediate second call blocked by 1 req/sec provider fair-use pacing.
  nowMs += 200;
  const paced = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(paced.status, 429);
  assert.equal(paced.headers.get('retry-after'), '1');
  assert.equal(upstreamCalls, 1);

  // After 1 second, second call succeeds; third call within 60s window hits per-client limit.
  nowMs += 1_000;
  const second = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(second.status, 200);
  assert.equal(upstreamCalls, 2);

  nowMs += 2_000;
  const clientLimited = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders()),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(clientLimited.status, 429);
  assert.equal(upstreamCalls, 2);

  // Upstream 429 triggers provider-wide cooldown honoring Retry-After across all clients.
  nowMs += 60_000;
  const upstream429 = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders({ 'CF-Connecting-IP': '203.0.113.5' })),
    env: ENABLED_ENV,
    fetchImpl: async () => {
      upstreamCalls += 1;
      return new Response(null, { status: 429, headers: { 'retry-after': '45' } });
    },
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(upstream429.status, 429);
  assert.equal(upstream429.headers.get('retry-after'), '45');
  assert.equal(upstreamCalls, 3);

  nowMs += 10_000;
  const blockedOtherClient = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders({ 'CF-Connecting-IP': '203.0.113.99' })),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(blockedOtherClient.status, 429);
  assert.equal(blockedOtherClient.headers.get('retry-after'), '35');
  assert.equal(upstreamCalls, 3);

  // Retry-After parser preserves full valid upstream cooldowns (e.g. 7200s / multi-hour HTTP-date) without truncating.
  assert.equal(parseRetryAfterHeader('0', nowMs), 1);
  assert.equal(parseRetryAfterHeader('7200', nowMs), 7200);
  assert.equal(parseRetryAfterHeader(new Date(nowMs + 7_200_000).toUTCString(), nowMs), 7200);
  assert.equal(parseRetryAfterHeader(new Date(nowMs + 12_000).toUTCString(), nowMs), 12);
  assert.equal(parseRetryAfterHeader('not-valid', nowMs), 30);

  // Full 7200s upstream Retry-After cooldown blocks requests even after 3600s have elapsed.
  nowMs += 60_000;
  const long429 = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders({ 'CF-Connecting-IP': '203.0.113.7' })),
    env: ENABLED_ENV,
    fetchImpl: async () => {
      upstreamCalls += 1;
      return new Response(null, { status: 429, headers: { 'retry-after': '7200' } });
    },
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(long429.status, 429);
  assert.equal(long429.headers.get('retry-after'), '7200');
  assert.equal(upstreamCalls, 4);

  nowMs += 4_000_000; // 4000s > 3600s, still 3200s left in the 7200s cooldown.
  const stillCooling = await handleDeckImportRequest({
    request: makeRequest('provider=moxfield&id=AbCdEf_12345', sameOriginHeaders({ 'CF-Connecting-IP': '203.0.113.8' })),
    env: ENABLED_ENV,
    fetchImpl: okFetch,
    now: () => nowMs,
    rateLimiter: limiter
  });
  assert.equal(stillCooling.status, 429);
  assert.equal(stillCooling.headers.get('retry-after'), '3200');
  assert.equal(upstreamCalls, 4);
});

test('approved User-Agent validation rejects control characters, short strings, and spoofed browser/library UAs', () => {
  assert.equal(validateApprovedUserAgent(APPROVED_UA), APPROVED_UA);
  for (const bad of [
    null,
    'short',
    'Spellbook\r\nInjected: true',
    'Mozilla/5.0 (Macintosh; Intel Mac OS X)',
    'curl/8.4.0',
    'python-requests/2.31.0',
    'a'.repeat(201)
  ]) {
    assert.equal(validateApprovedUserAgent(bad), null, String(bad));
  }

  assert.equal(getProxyStatus({ DECK_PROXY_MOXFIELD_ENABLED: 'false', MOXFIELD_APPROVED_USER_AGENT: APPROVED_UA }).proxyEnabled, false);
});
