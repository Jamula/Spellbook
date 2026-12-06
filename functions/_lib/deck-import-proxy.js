// Reusable server-side read-only deck import proxy boundary for Cloudflare Pages Functions.
// Fail-closed by default: zero upstream traffic is sent unless a provider has explicit approval
// and required server-only configuration. Never expose approved User-Agent values or secrets
// to browser code, and never follow upstream redirects or scrape HTML pages.

export const DEFAULT_PROXY_ORIGIN = 'https://spellbook-ag4.pages.dev';
export const MAX_UPSTREAM_BYTES = 2_000_000;
export const DEFAULT_UPSTREAM_TIMEOUT_MS = 8_000;
export const MAX_UPSTREAM_TIMEOUT_MS = 10_000;
export const DEFAULT_RETRY_AFTER_SECONDS = 30;
export const MIN_RETRY_AFTER_SECONDS = 1;
export const CLIENT_WINDOW_MS = 60_000;
export const CLIENT_MAX_REQUESTS_PER_WINDOW = 10;
export const PROVIDER_MIN_INTERVAL_MS = 1_000;
export const MAX_TRACKED_CLIENTS = 1_000;
export const MAX_DECK_CARDS = 1_000;
export const MAX_CARD_QUANTITY = 250;

const BLOCKED_UA_PREFIXES = [
  'mozilla/',
  'curl/',
  'wget/',
  'python-requests/',
  'python-urllib/',
  'node-fetch/',
  'undici',
  'axios/',
  'go-http-client/'
];

const MOXFIELD_FORMAT_MAP = new Map([
  ['commander', 'Commander'],
  ['edh', 'Commander'],
  ['standard', 'Standard'],
  ['modern', 'Modern'],
  ['twoheadedgiant', 'Two-Headed Giant'],
  ['two-headed giant', 'Two-Headed Giant'],
  ['casual', 'Casual 60-card']
]);

const MOXFIELD_BOARD_MAP = new Map([
  ['commanders', 'Commander'],
  ['commander', 'Commander'],
  ['mainboard', 'Main'],
  ['main', 'Main'],
  ['sideboard', 'Sideboard'],
  ['maybeboard', 'Maybeboard']
]);

const PROVIDERS = Object.freeze(Object.assign(Object.create(null), {
  moxfield: Object.freeze({
    id: 'moxfield',
    displayName: 'Moxfield',
    idPattern: /^[A-Za-z0-9_-]{6,64}$/,
    allowedHosts: Object.freeze(['api2.moxfield.com']),
    supportsProxy: true,
    buildUpstreamUrl: id => `https://api2.moxfield.com/v3/decks/all/${encodeURIComponent(id)}`,
    disabledReason: 'Moxfield proxy import requires written Moxfield API approval and server-side User-Agent configuration.'
  }),
  archidekt: Object.freeze({
    id: 'archidekt',
    displayName: 'Archidekt',
    idPattern: /^[1-9][0-9]{0,11}$/,
    allowedHosts: Object.freeze([]),
    supportsProxy: false,
    buildUpstreamUrl: () => null,
    disabledReason: 'Archidekt Terms of Service (Sections 2-3) prohibit automated request scripts; export TXT/CSV from Archidekt instead.'
  }),
  scryfall: Object.freeze({
    id: 'scryfall',
    displayName: 'Scryfall',
    idPattern: /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/,
    allowedHosts: Object.freeze([]),
    supportsProxy: false,
    buildUpstreamUrl: () => null,
    disabledReason: 'Scryfall does not publish an official public deck API endpoint; export TXT/CSV from Scryfall instead.'
  })
}));

export function proxyJsonResponse(data, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      'content-type': 'application/json; charset=utf-8',
      'cache-control': 'no-store',
      'x-content-type-options': 'nosniff',
      'referrer-policy': 'no-referrer',
      vary: 'Origin',
      ...extraHeaders
    }
  });
}

function hasControlChars(text) {
  for (let i = 0; i < text.length; i += 1) {
    const code = text.charCodeAt(i);
    if (code < 0x20 || code === 0x7f) return true;
  }
  return false;
}

function isIpOrLocalHostname(hostname) {
  const lower = hostname.toLowerCase();
  if (!lower || lower.endsWith('.') || lower.includes(':')) return true;
  if (lower === 'localhost' || lower.endsWith('.localhost') || lower.endsWith('.local') || lower.endsWith('.internal')) {
    return true;
  }
  if (/^\d+(?:\.\d+){3}$/.test(lower)) return true;
  if (/^\d+$/.test(lower) || /^0x[0-9a-f]+$/i.test(lower)) return true;
  return false;
}

export function resolveAllowedOrigin(env) {
  const candidate = String(env?.DECK_PROXY_ORIGIN || env?.FEEDBACK_ORIGIN || DEFAULT_PROXY_ORIGIN).trim();
  if (!candidate || hasControlChars(candidate)) return null;
  try {
    const parsed = new URL(candidate);
    if (
      parsed.protocol !== 'https:' ||
      parsed.username ||
      parsed.password ||
      parsed.search ||
      parsed.hash ||
      parsed.pathname !== '/' ||
      isIpOrLocalHostname(parsed.hostname)
    ) {
      return null;
    }
    return parsed.origin;
  } catch {
    return null;
  }
}

export function validateApprovedUserAgent(value) {
  if (typeof value !== 'string') return null;
  const trimmed = value.trim();
  if (trimmed.length < 8 || trimmed.length > 200) return null;
  if (!/^[\x21-\x7E][\x20-\x7E]{6,198}[\x21-\x7E]$/.test(trimmed)) return null;
  const lower = trimmed.toLowerCase();
  if (BLOCKED_UA_PREFIXES.some(prefix => lower.startsWith(prefix))) return null;
  return trimmed;
}

export function isMoxfieldProxyEnabled(env) {
  const flag = String(env?.DECK_PROXY_MOXFIELD_ENABLED || '').trim().toLowerCase();
  return flag === 'true' && validateApprovedUserAgent(env?.MOXFIELD_APPROVED_USER_AGENT) !== null;
}

export function getProxyStatus(env) {
  const moxfieldEnabled = isMoxfieldProxyEnabled(env);
  return {
    proxyEnabled: moxfieldEnabled,
    providers: {
      moxfield: {
        enabled: moxfieldEnabled,
        reason: moxfieldEnabled
          ? 'Read-only public deck import is enabled via the Spellbook Pages proxy.'
          : PROVIDERS.moxfield.disabledReason
      },
      archidekt: {
        enabled: false,
        reason: PROVIDERS.archidekt.disabledReason
      },
      scryfall: {
        enabled: false,
        reason: PROVIDERS.scryfall.disabledReason
      }
    }
  };
}

export function isSafeUpstreamUrl(urlString, allowedHosts) {
  if (typeof urlString !== 'string' || !Array.isArray(allowedHosts) || allowedHosts.length === 0) {
    return false;
  }
  try {
    const parsed = new URL(urlString);
    if (
      parsed.protocol !== 'https:' ||
      parsed.username ||
      parsed.password ||
      parsed.port !== '' ||
      isIpOrLocalHostname(parsed.hostname)
    ) {
      return false;
    }
    const normalizedHost = parsed.hostname.toLowerCase();
    return allowedHosts.some(host => String(host).toLowerCase() === normalizedHost);
  } catch {
    return false;
  }
}

export function verifySameOriginRequest(request, allowedOrigin) {
  if (!allowedOrigin) return false;
  let requestOrigin;
  try {
    requestOrigin = new URL(request.url).origin;
  } catch {
    return false;
  }
  if (requestOrigin !== allowedOrigin) return false;

  const originHeader = request.headers.get('Origin');
  const fetchSiteHeader = request.headers.get('Sec-Fetch-Site');
  const refererHeader = request.headers.get('Referer');

  // Require at least one explicit browser same-origin signal; fail closed for anonymous callers.
  if (!originHeader && !fetchSiteHeader && !refererHeader) {
    return false;
  }
  if (originHeader && originHeader !== allowedOrigin) {
    return false;
  }
  if (fetchSiteHeader && fetchSiteHeader.toLowerCase() !== 'same-origin') {
    return false;
  }
  if (refererHeader) {
    try {
      if (new URL(refererHeader).origin !== allowedOrigin) return false;
    } catch {
      return false;
    }
  }
  return true;
}

export function clampRetryAfterSeconds(seconds) {
  if (typeof seconds !== 'number' || !Number.isFinite(seconds)) {
    return DEFAULT_RETRY_AFTER_SECONDS;
  }
  return Math.max(MIN_RETRY_AFTER_SECONDS, Math.ceil(seconds));
}

export function parseRetryAfterHeader(headerValue, nowMs = Date.now()) {
  if (typeof headerValue !== 'string' || !headerValue.trim()) {
    return DEFAULT_RETRY_AFTER_SECONDS;
  }
  const trimmed = headerValue.trim();
  if (/^\d+$/.test(trimmed)) {
    return clampRetryAfterSeconds(Number(trimmed));
  }
  const parsedDate = Date.parse(trimmed);
  if (Number.isFinite(parsedDate)) {
    const deltaSeconds = (parsedDate - nowMs) / 1000;
    return clampRetryAfterSeconds(deltaSeconds);
  }
  return DEFAULT_RETRY_AFTER_SECONDS;
}

// Per-isolate in-memory rate limiter (zero-cost; not shared across separate Cloudflare edge isolates).
export function createRateLimiter(options = {}) {
  const windowMs = Number.isFinite(options.windowMs) && options.windowMs > 0 ? options.windowMs : CLIENT_WINDOW_MS;
  const maxRequestsPerWindow =
    Number.isInteger(options.maxRequestsPerWindow) && options.maxRequestsPerWindow > 0
      ? options.maxRequestsPerWindow
      : CLIENT_MAX_REQUESTS_PER_WINDOW;
  const providerMinIntervalMs =
    Number.isFinite(options.providerMinIntervalMs) && options.providerMinIntervalMs >= 0
      ? options.providerMinIntervalMs
      : PROVIDER_MIN_INTERVAL_MS;
  const maxTrackedClients =
    Number.isInteger(options.maxTrackedClients) && options.maxTrackedClients > 0
      ? options.maxTrackedClients
      : MAX_TRACKED_CLIENTS;

  const clientWindows = new Map();
  const providerNextAllowedAt = new Map();

  function pruneClients(nowMs) {
    for (const [key, timestamps] of clientWindows) {
      const recent = timestamps.filter(ts => nowMs - ts < windowMs);
      if (recent.length === 0) {
        clientWindows.delete(key);
      } else {
        clientWindows.set(key, recent);
      }
    }
    while (clientWindows.size >= maxTrackedClients) {
      const oldestKey = clientWindows.keys().next().value;
      if (oldestKey === undefined) break;
      clientWindows.delete(oldestKey);
    }
  }

  return {
    checkAndConsume(providerId, clientKey, nowMs = Date.now()) {
      const nextProviderAt = providerNextAllowedAt.get(providerId) || 0;
      if (nowMs < nextProviderAt) {
        return {
          allowed: false,
          scope: 'provider',
          retryAfterSeconds: clampRetryAfterSeconds((nextProviderAt - nowMs) / 1000)
        };
      }

      const normalizedClient = String(clientKey || 'anonymous').slice(0, 128);
      const existing = (clientWindows.get(normalizedClient) || []).filter(ts => nowMs - ts < windowMs);
      if (existing.length >= maxRequestsPerWindow) {
        clientWindows.set(normalizedClient, existing);
        const oldest = existing[0];
        const retrySeconds = clampRetryAfterSeconds((oldest + windowMs - nowMs) / 1000);
        return {
          allowed: false,
          scope: 'client',
          retryAfterSeconds: retrySeconds
        };
      }

      if (!clientWindows.has(normalizedClient) && clientWindows.size >= maxTrackedClients) {
        pruneClients(nowMs);
      }

      existing.push(nowMs);
      clientWindows.set(normalizedClient, existing);
      if (providerMinIntervalMs > 0) {
        providerNextAllowedAt.set(providerId, nowMs + providerMinIntervalMs);
      }
      return { allowed: true };
    },

    recordUpstreamRateLimit(providerId, retryAfterSeconds, nowMs = Date.now()) {
      const clamped = clampRetryAfterSeconds(retryAfterSeconds);
      const existing = providerNextAllowedAt.get(providerId) || 0;
      const cooldownUntil = nowMs + clamped * 1000;
      providerNextAllowedAt.set(providerId, Math.max(existing, cooldownUntil));
      return clamped;
    }
  };
}

function mapMoxfieldFormat(rawFormat) {
  if (rawFormat === undefined || rawFormat === null) return null;
  if (typeof rawFormat !== 'string') {
    throw new Error('Upstream deck payload contains an invalid format value.');
  }
  const trimmed = rawFormat.trim();
  if (!trimmed) return null;
  if (trimmed.length > 80 || hasControlChars(trimmed)) {
    throw new Error('Upstream deck payload contains an invalid format value.');
  }
  return MOXFIELD_FORMAT_MAP.get(trimmed.toLowerCase()) || trimmed;
}

function collectMoxfieldBoardEntries(raw) {
  const boards = [];
  if (raw.boards !== undefined && raw.boards !== null) {
    if (typeof raw.boards !== 'object' || Array.isArray(raw.boards)) {
      throw new Error('Upstream deck boards must be a JSON object.');
    }
    for (const [boardName, boardValue] of Object.entries(raw.boards)) {
      if (boardName.toLowerCase() === 'tokens') continue;
      if (boardValue === undefined || boardValue === null) continue;
      if (typeof boardValue !== 'object' || Array.isArray(boardValue)) {
        throw new Error(`Upstream deck board '${boardName}' must be a JSON object.`);
      }
      const cardsObj = boardValue.cards;
      if (cardsObj === undefined || cardsObj === null) continue;
      if (typeof cardsObj !== 'object' || Array.isArray(cardsObj)) {
        throw new Error(`Upstream deck board '${boardName}' cards must be a JSON object.`);
      }
      boards.push([boardName, Object.values(cardsObj)]);
    }
    return boards;
  }

  for (const boardName of ['commanders', 'mainboard', 'sideboard', 'maybeboard', 'companions']) {
    if (!Object.hasOwn(raw, boardName)) continue;
    const cardsObj = raw[boardName];
    if (cardsObj === undefined || cardsObj === null) continue;
    if (typeof cardsObj !== 'object' || Array.isArray(cardsObj)) {
      throw new Error(`Upstream deck board '${boardName}' must be a JSON object.`);
    }
    boards.push([boardName, Object.values(cardsObj)]);
  }
  return boards;
}

export function normalizeMoxfieldDeck(raw) {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) {
    throw new Error('Upstream deck payload must be a JSON object.');
  }
  const deckName = typeof raw.name === 'string' ? raw.name.trim() : '';
  if (deckName.length < 1 || deckName.length > 160 || hasControlChars(deckName)) {
    throw new Error('Upstream deck payload is missing a valid deck name.');
  }

  const format = mapMoxfieldFormat(raw.format);
  const boards = collectMoxfieldBoardEntries(raw);
  const cards = [];

  for (const [boardName, entries] of boards) {
    const mappedSection = MOXFIELD_BOARD_MAP.get(boardName.toLowerCase()) || boardName;
    if (mappedSection.length > 80 || hasControlChars(mappedSection)) {
      throw new Error('Upstream deck payload contains an invalid board name.');
    }

    for (const entry of entries) {
      if (!entry || typeof entry !== 'object') {
        throw new Error('Upstream deck payload contains an invalid card entry.');
      }
      const cardName = typeof entry.card?.name === 'string' ? entry.card.name.trim() : '';
      if (cardName.length < 1 || cardName.length > 200 || hasControlChars(cardName)) {
        throw new Error('Upstream deck payload contains an invalid card name.');
      }
      const quantity = entry.quantity;
      if (!Number.isInteger(quantity) || quantity < 1 || quantity > MAX_CARD_QUANTITY) {
        throw new Error(`Card '${cardName}' has an invalid quantity.`);
      }
      const hasPrintingDetails = Boolean(
        entry.card?.set ||
        entry.card?.cn ||
        (typeof entry.finish === 'string' && entry.finish && entry.finish !== 'nonFoil')
      );
      cards.push({
        name: cardName,
        quantity,
        section: mappedSection,
        hasPrintingDetails
      });
      if (cards.length > MAX_DECK_CARDS) {
        throw new Error('Upstream deck exceeds the 1,000 card entry limit.');
      }
    }
  }

  if (cards.length === 0) {
    throw new Error('Upstream deck response contained no cards.');
  }

  return format ? { name: deckName, format, cards } : { name: deckName, cards };
}

async function readBoundedText(response, maxBytes, signal) {
  const declaredLength = Number(response.headers.get('content-length') || '0');
  if (Number.isFinite(declaredLength) && declaredLength > maxBytes) {
    if (response.body) {
      void response.body.cancel().catch(() => {});
    }
    return { truncated: true, text: null };
  }

  const reader = response.body?.getReader();
  if (!reader) {
    return { truncated: false, text: '' };
  }

  const onAbort = () => {
    void reader.cancel().catch(() => {});
  };
  if (signal) {
    if (signal.aborted) {
      onAbort();
      const abortError = new Error('Upstream read aborted');
      abortError.name = 'AbortError';
      throw abortError;
    }
    signal.addEventListener('abort', onAbort, { once: true });
  }

  const decoder = new TextDecoder('utf-8', { fatal: true });
  let bytes = 0;
  let text = '';
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (signal?.aborted) {
        const abortError = new Error('Upstream read aborted');
        abortError.name = 'AbortError';
        throw abortError;
      }
      if (done) break;
      bytes += value.byteLength;
      if (bytes > maxBytes) {
        void reader.cancel().catch(() => {});
        return { truncated: true, text: null };
      }
      text += decoder.decode(value, { stream: true });
    }
    text += decoder.decode();
    return { truncated: false, text };
  } catch (error) {
    void reader.cancel().catch(() => {});
    throw error;
  } finally {
    if (signal) {
      signal.removeEventListener('abort', onAbort);
    }
    reader.releaseLock();
  }
}

export async function handleDeckImportRequest({
  request,
  env = {},
  fetchImpl = globalThis.fetch,
  now = () => Date.now(),
  rateLimiter,
  timeoutMs = DEFAULT_UPSTREAM_TIMEOUT_MS,
  maxBytes = MAX_UPSTREAM_BYTES
}) {
  const method = (request.method || 'GET').toUpperCase();
  if (method !== 'GET') {
    return proxyJsonResponse({ error: 'Method not allowed.', code: 'method_not_allowed' }, 405, { allow: 'GET' });
  }

  let parsedUrl;
  try {
    parsedUrl = new URL(request.url);
  } catch {
    return proxyJsonResponse({ error: 'Invalid request URL.', code: 'invalid_input' }, 400);
  }

  const providerParam = parsedUrl.searchParams.get('provider');
  const idParam = parsedUrl.searchParams.get('id');

  // Status discovery endpoint: returns public capability metadata only (never secrets/UAs).
  if (providerParam === null && idParam === null) {
    return proxyJsonResponse(getProxyStatus(env), 200);
  }

  const allowedOrigin = resolveAllowedOrigin(env);
  if (!verifySameOriginRequest(request, allowedOrigin)) {
    return proxyJsonResponse({ error: 'Origin not allowed.', code: 'origin_not_allowed' }, 403);
  }

  const providerKey = String(providerParam || '').trim().toLowerCase();
  const provider = Object.hasOwn(PROVIDERS, providerKey) ? PROVIDERS[providerKey] : null;
  if (!provider) {
    return proxyJsonResponse({ error: 'Unsupported deck provider.', code: 'invalid_input' }, 400);
  }

  const deckId = String(idParam || '').trim();
  if (!provider.idPattern.test(deckId)) {
    return proxyJsonResponse(
      { error: `Invalid ${provider.displayName} public deck ID.`, code: 'invalid_input' },
      400
    );
  }

  // Fail closed when provider is permanently disabled or missing server-side approval/config.
  if (!provider.supportsProxy || !isMoxfieldProxyEnabled(env)) {
    return proxyJsonResponse(
      { error: provider.disabledReason, code: 'provider_unavailable', provider: provider.id },
      503
    );
  }

  const approvedUserAgent = validateApprovedUserAgent(env.MOXFIELD_APPROVED_USER_AGENT);
  const upstreamUrl = provider.buildUpstreamUrl(deckId);
  if (!approvedUserAgent || !isSafeUpstreamUrl(upstreamUrl, provider.allowedHosts)) {
    return proxyJsonResponse(
      { error: 'Deck proxy configuration failed safety validation.', code: 'provider_unavailable' },
      503
    );
  }

  const nowMs = now();
  const clientKey = request.headers.get('CF-Connecting-IP') || 'unknown-client';
  if (rateLimiter) {
    const decision = rateLimiter.checkAndConsume(provider.id, clientKey, nowMs);
    if (!decision.allowed) {
      return proxyJsonResponse(
        {
          error: `${provider.displayName} import rate limit is active. Wait ${decision.retryAfterSeconds} seconds before retrying.`,
          code: 'rate_limited',
          retryAfterSeconds: decision.retryAfterSeconds
        },
        429,
        { 'retry-after': String(decision.retryAfterSeconds) }
      );
    }
  }

  const effectiveTimeoutMs = Math.min(
    MAX_UPSTREAM_TIMEOUT_MS,
    Math.max(100, Number.isFinite(timeoutMs) ? timeoutMs : DEFAULT_UPSTREAM_TIMEOUT_MS)
  );
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), effectiveTimeoutMs);

  let bounded;
  try {
    let upstream;
    try {
      upstream = await fetchImpl(upstreamUrl, {
        method: 'GET',
        redirect: 'manual',
        signal: controller.signal,
        headers: {
          accept: 'application/json',
          'user-agent': approvedUserAgent
        }
      });
    } catch (error) {
      if (error && error.name === 'AbortError') {
        return proxyJsonResponse(
          { error: `Timed out waiting for ${provider.displayName}.`, code: 'timeout' },
          504
        );
      }
      return proxyJsonResponse(
        { error: `Could not reach ${provider.displayName}.`, code: 'upstream_error' },
        502
      );
    }

    if (upstream.type === 'opaqueredirect' || (upstream.status >= 300 && upstream.status < 400)) {
      if (upstream.body) {
        void upstream.body.cancel().catch(() => {});
      }
      return proxyJsonResponse(
        { error: `${provider.displayName} redirected the request; redirects are blocked for safety.`, code: 'redirect_blocked' },
        502
      );
    }

    if (upstream.status === 429) {
      if (upstream.body) {
        void upstream.body.cancel().catch(() => {});
      }
      const retryAfterSeconds = parseRetryAfterHeader(upstream.headers.get('retry-after'), now());
      const enforced = rateLimiter
        ? rateLimiter.recordUpstreamRateLimit(provider.id, retryAfterSeconds, now())
        : retryAfterSeconds;
      return proxyJsonResponse(
        {
          error: `${provider.displayName} rate-limited this request. Wait ${enforced} seconds before retrying.`,
          code: 'rate_limited',
          retryAfterSeconds: enforced
        },
        429,
        { 'retry-after': String(enforced) }
      );
    }

    if (upstream.status === 401 || upstream.status === 403 || upstream.status === 404) {
      if (upstream.body) {
        void upstream.body.cancel().catch(() => {});
      }
      return proxyJsonResponse(
        {
          error: `Could not access that ${provider.displayName} deck. Confirm it is public or export and paste the deck list.`,
          code: 'not_found_or_private'
        },
        404
      );
    }

    if (upstream.status < 200 || upstream.status >= 300) {
      if (upstream.body) {
        void upstream.body.cancel().catch(() => {});
      }
      return proxyJsonResponse(
        { error: `${provider.displayName} returned HTTP ${upstream.status}.`, code: 'upstream_error' },
        502
      );
    }

    const contentType = String(upstream.headers.get('content-type') || '').toLowerCase();
    if (!contentType.includes('application/json')) {
      if (upstream.body) {
        void upstream.body.cancel().catch(() => {});
      }
      return proxyJsonResponse(
        { error: `${provider.displayName} returned a non-JSON response.`, code: 'malformed_payload' },
        502
      );
    }

    try {
      bounded = await readBoundedText(upstream, maxBytes, controller.signal);
    } catch (error) {
      if (error && error.name === 'AbortError') {
        return proxyJsonResponse(
          { error: `Timed out waiting for ${provider.displayName}.`, code: 'timeout' },
          504
        );
      }
      return proxyJsonResponse(
        { error: `Could not decode the response from ${provider.displayName}.`, code: 'malformed_payload' },
        502
      );
    }
  } finally {
    clearTimeout(timer);
  }

  if (bounded.truncated) {
    return proxyJsonResponse(
      { error: `${provider.displayName} returned a response larger than 2 MB.`, code: 'response_too_large' },
      502
    );
  }

  let normalized;
  try {
    const parsed = JSON.parse(bounded.text);
    normalized = normalizeMoxfieldDeck(parsed);
  } catch {
    return proxyJsonResponse(
      { error: `Could not read the deck payload returned by ${provider.displayName}.`, code: 'malformed_payload' },
      502
    );
  }

  return proxyJsonResponse(normalized, 200);
}
