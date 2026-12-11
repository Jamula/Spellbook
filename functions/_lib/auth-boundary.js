// Reusable server-side OIDC JWT verification and per-user authorization boundary
// for future private account endpoints (tracking #29 and #30).
// No public HTTP route is exported here; no provider credentials or secrets live in source.

const ALLOWED_ALGORITHMS = new Set(['RS256', 'ES256']);
const MUTATING_METHODS = new Set(['POST', 'PUT', 'PATCH', 'DELETE']);
const MAX_TOKEN_LENGTH = 8192;
const MAX_CLOCK_SKEW_SECONDS = 60;

export function authJsonResponse(data, status = 200, extraHeaders = {}) {
  return new Response(JSON.stringify(data), {
    status,
    headers: {
      'content-type': 'application/json; charset=utf-8',
      'cache-control': 'no-store',
      'x-content-type-options': 'nosniff',
      ...extraHeaders
    }
  });
}

function unauthorized(message = 'Authentication required', errorCode = null) {
  const challenge = errorCode ? `Bearer error="${errorCode}"` : 'Bearer';
  return authJsonResponse(
    { error: message },
    401,
    { 'www-authenticate': challenge }
  );
}

function base64UrlToBytes(segment) {
  if (typeof segment !== 'string' || !/^[A-Za-z0-9_-]+$/.test(segment)) {
    throw new Error('Invalid base64url segment');
  }
  const padded = segment.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - (segment.length % 4)) % 4);
  const binary = atob(padded);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i += 1) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

function decodeJsonSegment(segment) {
  const bytes = base64UrlToBytes(segment);
  const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
  const value = JSON.parse(text);
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    throw new Error('JWT segment must be a JSON object');
  }
  return value;
}

function validateIssuer(issuer) {
  if (typeof issuer !== 'string' || !issuer.trim() || issuer !== issuer.trim()) return null;
  try {
    const url = new URL(issuer);
    if (url.protocol !== 'https:' || url.username || url.password || url.search || url.hash) return null;
    return issuer;
  } catch {
    return null;
  }
}

export async function deriveOwnerId(issuer, subject) {
  const exactIssuer = validateIssuer(issuer);
  if (!exactIssuer || typeof subject !== 'string' || !subject.trim()) {
    throw new Error('Verified issuer and subject are required');
  }
  const data = new TextEncoder().encode(`${exactIssuer}\n${subject}`);
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', data));
  return Array.from(digest, b => b.toString(16).padStart(2, '0')).join('');
}

async function importVerificationKey(jwk, alg) {
  if (!jwk || typeof jwk !== 'object') return null;
  if (jwk.use && jwk.use !== 'sig') return null;
  if (jwk.alg && jwk.alg !== alg) return null;

  if (alg === 'RS256') {
    if (jwk.kty !== 'RSA' || !jwk.n || !jwk.e) return null;
    return crypto.subtle.importKey(
      'jwk',
      { kty: 'RSA', n: jwk.n, e: jwk.e, ext: true },
      { name: 'RSASSA-PKCS1-v1_5', hash: 'SHA-256' },
      false,
      ['verify']
    );
  }

  if (alg === 'ES256') {
    if (jwk.kty !== 'EC' || jwk.crv !== 'P-256' || !jwk.x || !jwk.y) return null;
    return crypto.subtle.importKey(
      'jwk',
      { kty: 'EC', crv: 'P-256', x: jwk.x, y: jwk.y, ext: true },
      { name: 'ECDSA', namedCurve: 'P-256' },
      false,
      ['verify']
    );
  }

  return null;
}

function verifyAlgorithmParams(alg) {
  return alg === 'RS256'
    ? { name: 'RSASSA-PKCS1-v1_5' }
    : { name: 'ECDSA', hash: 'SHA-256' };
}

function hasExpectedAudience(audClaim, expectedAudience) {
  if (typeof audClaim === 'string') return audClaim === expectedAudience;
  if (Array.isArray(audClaim)) return audClaim.includes(expectedAudience);
  return false;
}

function constantTimeStringEqual(a, b) {
  if (typeof a !== 'string' || typeof b !== 'string' || a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i += 1) {
    diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  }
  return diff === 0;
}

function parseFiniteNumberOption(value, fallback) {
  if (value === undefined) return fallback;
  if (typeof value === 'number') {
    return Number.isFinite(value) ? value : Number.NaN;
  }
  if (typeof value === 'string') {
    const trimmed = value.trim();
    if (!trimmed) return Number.NaN;
    const parsed = Number(trimmed);
    return Number.isFinite(parsed) ? parsed : Number.NaN;
  }
  return Number.NaN;
}

export async function verifyAccessToken(token, options) {
  const expectedIssuer = validateIssuer(options?.issuer);
  const expectedAudience = typeof options?.audience === 'string' ? options.audience.trim() : '';
  const jwksProvider = options?.getJwks;
  const nowMs = parseFiniteNumberOption(options?.nowMs, Date.now());
  const configuredClockSkew = parseFiniteNumberOption(options?.clockSkewSeconds, 30);

  if (!expectedIssuer || !expectedAudience || typeof jwksProvider !== 'function' ||
      !Number.isFinite(nowMs) || !Number.isFinite(configuredClockSkew)) {
    return { ok: false, status: 503, error: 'Authentication is not configured' };
  }
  const nowSeconds = Math.floor(nowMs / 1000);
  const clockSkew = Math.min(Math.max(0, configuredClockSkew), MAX_CLOCK_SKEW_SECONDS);

  if (typeof token !== 'string' || token.length < 20 || token.length > MAX_TOKEN_LENGTH) {
    return { ok: false, status: 401, error: 'Invalid bearer token' };
  }

  const parts = token.split('.');
  if (parts.length !== 3) {
    return { ok: false, status: 401, error: 'Malformed bearer token' };
  }

  let header;
  let payload;
  let signatureBytes;
  try {
    header = decodeJsonSegment(parts[0]);
    payload = decodeJsonSegment(parts[1]);
    signatureBytes = base64UrlToBytes(parts[2]);
  } catch {
    return { ok: false, status: 401, error: 'Malformed bearer token' };
  }

  // Reject header key-injection vectors and unapproved algorithms before touching JWKS.
  const forbiddenHeaders = ['jwk', 'jku', 'x5u', 'x5c', 'crit'];
  if (forbiddenHeaders.some(name => Object.prototype.hasOwnProperty.call(header, name))) {
    return { ok: false, status: 401, error: 'Unsupported token header' };
  }
  if (!ALLOWED_ALGORITHMS.has(header.alg) || typeof header.kid !== 'string' || !header.kid.trim()) {
    return { ok: false, status: 401, error: 'Unsupported token algorithm or key identifier' };
  }
  if (typeof header.typ === 'string' && header.typ.toLowerCase() === 'logout+jwt') {
    return { ok: false, status: 401, error: 'Invalid token type' };
  }

  let jwks;
  try {
    jwks = await jwksProvider(header.kid);
  } catch {
    return { ok: false, status: 503, error: 'Unable to verify signing keys' };
  }

  const keys = Array.isArray(jwks?.keys) ? jwks.keys : [];
  const jwk = keys.find(candidate => candidate?.kid === header.kid);
  if (!jwk) {
    return { ok: false, status: 401, error: 'Unknown signing key' };
  }

  let cryptoKey;
  try {
    cryptoKey = await importVerificationKey(jwk, header.alg);
  } catch {
    cryptoKey = null;
  }
  if (!cryptoKey) {
    return { ok: false, status: 401, error: 'Incompatible signing key' };
  }

  const signingInput = new TextEncoder().encode(`${parts[0]}.${parts[1]}`);
  const validSignature = await crypto.subtle.verify(
    verifyAlgorithmParams(header.alg),
    cryptoKey,
    signatureBytes,
    signingInput
  );
  if (!validSignature) {
    return { ok: false, status: 401, error: 'Invalid token signature' };
  }

  // Validate issuer, audience, expiry, not-before, subject, and intended token use.
  const tokenIssuer = validateIssuer(payload.iss);
  if (!tokenIssuer || tokenIssuer !== expectedIssuer) {
    return { ok: false, status: 401, error: 'Untrusted token issuer' };
  }
  if (!hasExpectedAudience(payload.aud, expectedAudience)) {
    return { ok: false, status: 401, error: 'Invalid token audience' };
  }
  if (typeof payload.exp !== 'number' || !Number.isFinite(payload.exp) || nowSeconds >= payload.exp + clockSkew) {
    return { ok: false, status: 401, error: 'Token expired' };
  }
  if (payload.nbf !== undefined && (typeof payload.nbf !== 'number' || !Number.isFinite(payload.nbf) || nowSeconds + clockSkew < payload.nbf)) {
    return { ok: false, status: 401, error: 'Token not yet valid' };
  }
  if (typeof payload.token_use === 'string' && payload.token_use !== 'access') {
    return { ok: false, status: 401, error: 'Token is not an access token' };
  }
  if (typeof payload.sub !== 'string' || !payload.sub.trim() || payload.sub.length > 255) {
    return { ok: false, status: 401, error: 'Token subject missing' };
  }

  const subject = payload.sub;
  const ownerId = await deriveOwnerId(tokenIssuer, subject);
  return {
    ok: true,
    principal: Object.freeze({
      ownerId,
      issuer: tokenIssuer,
      subject,
      expiresAt: payload.exp
    })
  };
}

export async function authorizePrivateRequest(request, options) {
  const allowedOrigin = typeof options?.allowedOrigin === 'string' ? options.allowedOrigin.trim() : '';
  if (MUTATING_METHODS.has((request.method || 'GET').toUpperCase())) {
    const requestOrigin = request.headers.get('Origin');
    if (!allowedOrigin || requestOrigin !== allowedOrigin) {
      return { ok: false, response: authJsonResponse({ error: 'Origin not allowed' }, 403) };
    }
  }

  const authorization = (request.headers.get('Authorization') || '').trim();
  const match = authorization.match(/^Bearer\s+([^\s]+)$/i);
  if (!match) {
    return { ok: false, response: unauthorized('Authentication required') };
  }

  const verification = await verifyAccessToken(match[1], options);
  if (!verification.ok) {
    if (verification.status === 503) {
      return { ok: false, response: authJsonResponse({ error: verification.error }, 503) };
    }
    return { ok: false, response: unauthorized(verification.error, 'invalid_token') };
  }

  // Ownership is derived solely from the verified token principal; client-supplied headers,
  // query parameters, or JSON body user IDs are never trusted.
  return { ok: true, principal: verification.principal };
}

export function assertResourceOwner(principal, resourceOwnerId) {
  if (!principal || typeof principal.ownerId !== 'string' || !constantTimeStringEqual(principal.ownerId, resourceOwnerId)) {
    // Return 404 without disclosing whether another owner's resource ID exists.
    return { ok: false, response: authJsonResponse({ error: 'Resource not found' }, 404) };
  }
  return { ok: true };
}
