// Cloudflare Pages Function serving uploaded public feedback videos from R2 (#86).
// Keys are strictly validated opaque UUIDs; no user-controlled path segments are allowed.
import { hasVideoReadBucket, mimeTypeForVideoKey } from "../../_lib/feedback-video.js";

const notFound = () => new Response(JSON.stringify({ error: "Video not found" }), {
  status: 404,
  headers: {
    "content-type": "application/json; charset=utf-8",
    "cache-control": "no-store",
    "x-content-type-options": "nosniff"
  }
});

function parseRangeHeader(header, totalSize) {
  if (!header || typeof totalSize !== "number" || totalSize <= 0) return null;
  const match = /^bytes=(\d*)-(\d*)$/i.exec(header.trim());
  if (!match) return "invalid";
  const [, rawStart, rawEnd] = match;
  if (!rawStart && !rawEnd) return "invalid";
  let start;
  let end;
  if (!rawStart) {
    const suffix = Number(rawEnd);
    if (!Number.isSafeInteger(suffix) || suffix <= 0) return "invalid";
    start = Math.max(0, totalSize - suffix);
    end = totalSize - 1;
  } else {
    start = Number(rawStart);
    end = rawEnd ? Number(rawEnd) : totalSize - 1;
    if (!Number.isSafeInteger(start) || !Number.isSafeInteger(end) || start < 0 || start >= totalSize || end < start) {
      return "invalid";
    }
    end = Math.min(end, totalSize - 1);
  }
  return { offset: start, length: end - start + 1, start, end };
}

export const MEDIA_CONTENT_SECURITY_POLICY =
  "default-src 'none'; media-src 'self'; style-src 'unsafe-inline'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

function mediaHeaders(contentType, key, length, extra = {}) {
  return {
    "content-type": contentType,
    "content-length": String(length),
    "content-disposition": `inline; filename="${key}"`,
    "accept-ranges": "bytes",
    "cache-control": "public, max-age=86400, immutable",
    "x-content-type-options": "nosniff",
    "content-security-policy": MEDIA_CONTENT_SECURITY_POLICY,
    ...extra
  };
}

export async function onRequestHead({ params, env }) {
  const key = params?.key;
  const contentType = mimeTypeForVideoKey(key);
  if (!contentType || !hasVideoReadBucket(env)) return notFound();
  const object = typeof env.FEEDBACK_VIDEOS.head === "function"
    ? await env.FEEDBACK_VIDEOS.head(key)
    : await env.FEEDBACK_VIDEOS.get(key);
  if (!object || typeof object.size !== "number") return notFound();
  return new Response(null, { status: 200, headers: mediaHeaders(contentType, key, object.size) });
}

export async function onRequestGet({ request, params, env }) {
  const key = params?.key;
  const contentType = mimeTypeForVideoKey(key);
  if (!contentType || !hasVideoReadBucket(env)) return notFound();

  const rangeHeader = request?.headers?.get("range");
  if (rangeHeader) {
    const meta = typeof env.FEEDBACK_VIDEOS.head === "function"
      ? await env.FEEDBACK_VIDEOS.head(key)
      : await env.FEEDBACK_VIDEOS.get(key);
    if (meta?.body && typeof meta.body.cancel === "function") {
      void meta.body.cancel().catch(() => {});
    }
    if (!meta || typeof meta.size !== "number") return notFound();
    const parsed = parseRangeHeader(rangeHeader, meta.size);
    if (parsed === "invalid") {
      return new Response(null, {
        status: 416,
        headers: { "content-range": `bytes */${meta.size}`, "x-content-type-options": "nosniff" }
      });
    }
    const ranged = await env.FEEDBACK_VIDEOS.get(key, {
      range: { offset: parsed.offset, length: parsed.length }
    });
    if (!ranged || !ranged.body) return notFound();
    return new Response(ranged.body, {
      status: 206,
      headers: mediaHeaders(contentType, key, parsed.length, {
        "content-range": `bytes ${parsed.start}-${parsed.end}/${meta.size}`
      })
    });
  }

  const object = await env.FEEDBACK_VIDEOS.get(key);
  if (!object || !object.body || typeof object.size !== "number") return notFound();
  return new Response(object.body, {
    status: 200,
    headers: mediaHeaders(contentType, key, object.size)
  });
}
