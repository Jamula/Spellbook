// Cloudflare Pages Function for read-only public deck import proxy (#85).
// Fail-closed by default: requires explicit provider approval and server-only
// MOXFIELD_APPROVED_USER_AGENT + DECK_PROXY_MOXFIELD_ENABLED=true environment variables.
// Never expose approved User-Agent strings or secrets to browser code.
// Note: isolateRateLimiter applies per Cloudflare isolate (not globally across isolates),
// and static-only release promotion does not bundle functions/ until release packaging is updated.

import {
  createRateLimiter,
  handleDeckImportRequest,
  proxyJsonResponse
} from '../_lib/deck-import-proxy.js';

// Best-effort per-isolate pacing and upstream 429 cooldown tracker.
const isolateRateLimiter = createRateLimiter();

export async function onRequestGet({ request, env }) {
  return handleDeckImportRequest({
    request,
    env,
    rateLimiter: isolateRateLimiter
  });
}

export async function onRequest({ request, env }) {
  if ((request.method || '').toUpperCase() === 'GET') {
    return onRequestGet({ request, env });
  }
  return proxyJsonResponse(
    { error: 'Method not allowed.', code: 'method_not_allowed' },
    405,
    { allow: 'GET' }
  );
}
