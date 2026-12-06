// Shared live Cloudflare Pages Functions runtime wiring for Auth0 Free OIDC (#29)
// and Cloudflare D1 Free private deck storage (#30).
// Fails closed when env vars or D1 bindings are incomplete; never exposes secrets.

import { authJsonResponse, authorizePrivateRequest } from "./auth-boundary.js";
import { createD1DeckStore, createDeckStorageHandler } from "./deck-storage-boundary.js";

const DEFAULT_APP_ORIGIN = "https://spellbook-ag4.pages.dev";
const PUBLIC_TOKEN_RE = /^[\x21-\x7E]{1,200}$/;
const DNS_HOSTNAME_RE = /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$/;
const IPV4_RE = /^\d+(?:\.\d+){3}$/;

const DEFAULT_JWKS_TTL_MS = 5 * 60 * 1000;
const DEFAULT_MIN_REFRESH_INTERVAL_MS = 30 * 1000;
const DEFAULT_JWKS_TIMEOUT_MS = 5 * 1000;
const MAX_JWKS_BYTES = 64 * 1024;
const MAX_JWKS_KEYS = 64;
const MAX_JWKS_CACHE_ENTRIES = 8;

const defaultJwksCache = new Map();
const defaultInFlightFetches = new Map();
const defaultFailedRefreshes = new Map();

export function clearJwksCache() {
  defaultJwksCache.clear();
  defaultInFlightFetches.clear();
  defaultFailedRefreshes.clear();
}

function recordFailedRefresh(failedRefreshes, jwksUri, failedAt) {
  if (failedRefreshes.size >= MAX_JWKS_CACHE_ENTRIES && !failedRefreshes.has(jwksUri)) {
    const oldestKey = failedRefreshes.keys().next().value;
    failedRefreshes.delete(oldestKey);
  }
  failedRefreshes.set(jwksUri, failedAt);
}

function parseAuth0Domain(rawDomain) {
  if (typeof rawDomain !== "string" || !rawDomain || rawDomain !== rawDomain.trim() || rawDomain.length > 253) {
    return null;
  }
  if (/[\s*\x00-\x1F\x7F]/.test(rawDomain)) {
    return null;
  }

  const candidate = rawDomain.includes("://") ? rawDomain : `https://${rawDomain}`;
  let parsed;
  try {
    parsed = new URL(candidate);
  } catch {
    return null;
  }

  if (parsed.protocol !== "https:" || parsed.username || parsed.password || parsed.port ||
      parsed.search || parsed.hash || (parsed.pathname !== "/" && parsed.pathname !== "")) {
    return null;
  }

  const hostname = parsed.hostname.toLowerCase();
  if (!DNS_HOSTNAME_RE.test(hostname) || IPV4_RE.test(hostname) ||
      hostname === "localhost" || hostname.endsWith(".local") || hostname.endsWith(".internal")) {
    return null;
  }

  return {
    domain: hostname,
    authority: `https://${hostname}`,
    // Auth0 OIDC access tokens always emit iss with a trailing slash.
    issuer: `https://${hostname}/`,
    jwksUri: `https://${hostname}/.well-known/jwks.json`
  };
}

function parseAllowedOrigin(rawOrigin) {
  if (rawOrigin === undefined || rawOrigin === null || rawOrigin === "") {
    return DEFAULT_APP_ORIGIN;
  }
  if (typeof rawOrigin !== "string" || rawOrigin !== rawOrigin.trim() || rawOrigin.includes("*")) {
    return null;
  }
  let parsed;
  try {
    parsed = new URL(rawOrigin);
  } catch {
    return null;
  }
  if (parsed.origin !== rawOrigin || parsed.username || parsed.password || parsed.search || parsed.hash) {
    return null;
  }
  const isHttps = parsed.protocol === "https:";
  const isLoopbackHttp = parsed.protocol === "http:" &&
    (parsed.hostname === "localhost" || parsed.hostname === "127.0.0.1");
  return isHttps || isLoopbackHttp ? parsed.origin : null;
}

function hasValidDecksDb(env) {
  const db = env?.DECKS_DB;
  return Boolean(db && typeof db.prepare === "function" && typeof db.batch === "function");
}

export function resolveAccountConfig(env) {
  const allowedOrigin = parseAllowedOrigin(env?.APP_ORIGIN);
  const auth0 = parseAuth0Domain(env?.AUTH0_DOMAIN);
  const clientId = typeof env?.AUTH0_CLIENT_ID === "string" && PUBLIC_TOKEN_RE.test(env.AUTH0_CLIENT_ID)
    ? env.AUTH0_CLIENT_ID
    : null;
  const audience = typeof env?.AUTH0_AUDIENCE === "string" && PUBLIC_TOKEN_RE.test(env.AUTH0_AUDIENCE)
    ? env.AUTH0_AUDIENCE
    : null;

  const authEnabled = Boolean(allowedOrigin && auth0 && clientId && audience);
  const storageEnabled = authEnabled && hasValidDecksDb(env);

  if (!authEnabled) {
    return {
      authEnabled: false,
      storageEnabled: false,
      allowedOrigin: null,
      authority: null,
      issuer: null,
      jwksUri: null,
      clientId: null,
      audience: null
    };
  }

  return {
    authEnabled: true,
    storageEnabled,
    allowedOrigin,
    authority: auth0.authority,
    issuer: auth0.issuer,
    jwksUri: auth0.jwksUri,
    clientId,
    audience
  };
}

export function getPublicAuthConfig(env) {
  const config = resolveAccountConfig(env);
  if (!config.authEnabled) {
    return {
      enabled: false,
      authority: null,
      clientId: null,
      audience: null,
      storageEnabled: false
    };
  }
  return {
    enabled: true,
    authority: config.authority,
    clientId: config.clientId,
    audience: config.audience,
    storageEnabled: config.storageEnabled
  };
}

async function readBoundedText(response, maxBytes) {
  const declared = Number(response.headers?.get?.("content-length") || "0");
  if (declared > maxBytes) {
    throw new Error("JWKS payload exceeds maximum size");
  }

  const reader = response.body?.getReader?.();
  if (!reader) {
    const text = await response.text();
    if (new TextEncoder().encode(text).byteLength > maxBytes) {
      throw new Error("JWKS payload exceeds maximum size");
    }
    return text;
  }

  const decoder = new TextDecoder("utf-8", { fatal: true });
  let bytes = 0;
  let text = "";
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      bytes += value.byteLength;
      if (bytes > maxBytes) {
        void reader.cancel().catch(() => {});
        throw new Error("JWKS payload exceeds maximum size");
      }
      text += decoder.decode(value, { stream: true });
    }
    text += decoder.decode();
    return text;
  } finally {
    reader.releaseLock();
  }
}

export function createAuth0JwksProvider({
  jwksUri,
  fetchImpl,
  now = () => Date.now(),
  cacheTtlMs = DEFAULT_JWKS_TTL_MS,
  minRefreshIntervalMs = DEFAULT_MIN_REFRESH_INTERVAL_MS,
  timeoutMs = DEFAULT_JWKS_TIMEOUT_MS,
  cache = defaultJwksCache,
  inFlight = defaultInFlightFetches,
  failedRefreshes = defaultFailedRefreshes
}) {
  return async function getJwks(kid) {
    const currentNow = now();
    const cached = cache.get(jwksUri);
    if (cached && currentNow < cached.expiresAt) {
      const hasKid = !kid || cached.jwks.keys.some(key => key?.kid === kid);
      if (hasKid || (currentNow >= cached.fetchedAt && currentNow - cached.fetchedAt < minRefreshIntervalMs)) {
        return cached.jwks;
      }
    }

    if (inFlight.has(jwksUri)) {
      return await inFlight.get(jwksUri);
    }

    const lastFailedAt = failedRefreshes.get(jwksUri);
    if (lastFailedAt !== undefined && currentNow >= lastFailedAt && currentNow - lastFailedAt < minRefreshIntervalMs) {
      throw new Error("JWKS refresh cooldown active");
    }

    const activeFetch = typeof fetchImpl === "function" ? fetchImpl : globalThis.fetch;
    if (typeof activeFetch !== "function") {
      throw new Error("Fetch API unavailable for JWKS retrieval");
    }

    const promise = (async () => {
      const controller = new AbortController();
      const timer = setTimeout(() => controller.abort(), timeoutMs);
      try {
        const response = await activeFetch(jwksUri, {
          method: "GET",
          headers: { accept: "application/json" },
          redirect: "error",
          signal: controller.signal
        });
        if (!response || response.status !== 200) {
          throw new Error("Failed to fetch JWKS");
        }
        const text = await readBoundedText(response, MAX_JWKS_BYTES);
        const parsed = JSON.parse(text);
        if (!parsed || typeof parsed !== "object" || !Array.isArray(parsed.keys) ||
            parsed.keys.length === 0 || parsed.keys.length > MAX_JWKS_KEYS) {
          throw new Error("Invalid JWKS document");
        }
        const keys = parsed.keys.filter(key => key && typeof key === "object" && !Array.isArray(key));
        if (keys.length === 0) {
          throw new Error("JWKS document contains no valid keys");
        }

        const jwks = { keys };
        const fetchedAt = now();
        if (cache.size >= MAX_JWKS_CACHE_ENTRIES && !cache.has(jwksUri)) {
          const oldestKey = cache.keys().next().value;
          cache.delete(oldestKey);
        }
        failedRefreshes.delete(jwksUri);
        cache.set(jwksUri, { jwks, fetchedAt, expiresAt: fetchedAt + cacheTtlMs });
        return jwks;
      } catch (error) {
        recordFailedRefresh(failedRefreshes, jwksUri, now());
        throw error;
      } finally {
        clearTimeout(timer);
        inFlight.delete(jwksUri);
      }
    })();

    inFlight.set(jwksUri, promise);
    return await promise;
  };
}

export function methodNotAllowedResponse(allowedMethods) {
  return authJsonResponse(
    { error: "Method not allowed." },
    405,
    { allow: allowedMethods.join(", ") }
  );
}

export async function handleLivePrivateStorageRequest(context, options = {}) {
  const { request, env } = context;
  const config = resolveAccountConfig(env);
  if (!config.authEnabled || !config.storageEnabled) {
    return authJsonResponse({ error: "Private deck storage is not configured." }, 503);
  }

  const getJwks = options.getJwks ?? createAuth0JwksProvider({
    jwksUri: config.jwksUri,
    fetchImpl: options.fetchImpl,
    now: options.now
  });

  const auth = await authorizePrivateRequest(request, {
    issuer: config.issuer,
    audience: config.audience,
    allowedOrigin: config.allowedOrigin,
    getJwks,
    nowMs: options.nowMs
  });
  if (!auth.ok) {
    return auth.response;
  }

  const store = createD1DeckStore(env.DECKS_DB, options.storeOptions);
  const handler = createDeckStorageHandler({
    verifyRequest: async () => ({ ok: true, ownerId: auth.principal.ownerId }),
    store,
    allowedOrigin: config.allowedOrigin
  });

  return handler(request);
}
