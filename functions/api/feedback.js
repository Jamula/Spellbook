// Cloudflare Pages Function for public feedback. Requires free Turnstile,
// a server-only, repo-scoped GitHub Issues write credential, and optional
// Cloudflare R2 bucket binding (FEEDBACK_VIDEOS) for user-selected short videos (#86).
// Never expose GITHUB_FEEDBACK_TOKEN, TURNSTILE_SECRET, or R2 credentials to browser code.
import {
  ALLOWED_VIDEO_MIME_TYPES,
  MAX_MULTIPART_BYTES,
  MAX_VIDEO_BYTES,
  MAX_VIDEO_DURATION_SECONDS,
  buildVideoRetrievalUrl,
  createOpaqueVideoKey,
  formatVideoSize,
  isVideoUploadConfigured,
  storeVideoWithinBudget,
  validateVideoUpload
} from "../_lib/feedback-video.js";

const MAX_JSON_BYTES = 32768;
const allowedOrigin = env => env.FEEDBACK_ORIGIN || "https://spellbook-ag4.pages.dev";
const json = (data, status = 200) => new Response(JSON.stringify(data), {
  status,
  headers: { "content-type": "application/json; charset=utf-8", "cache-control": "no-store", "x-content-type-options": "nosniff" }
});
const configured = env => Boolean(env.TURNSTILE_SITE_KEY && env.TURNSTILE_SECRET && env.GITHUB_FEEDBACK_TOKEN);

async function readBoundedBytes(request, limitBytes) {
  const contentLengthHeader = request.headers.get("content-length");
  if (contentLengthHeader !== null && Number(contentLengthHeader) > limitBytes) {
    return { ok: false, status: 413 };
  }
  const reader = request.body?.getReader();
  if (!reader) return { ok: false, status: 400 };
  const chunks = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > limitBytes) {
        // Do not wait for a potentially hostile producer to finish.
        void reader.cancel().catch(() => {});
        return { ok: false, status: 413 };
      }
      chunks.push(value);
    }
  } catch {
    return { ok: false, status: 400 };
  } finally {
    reader.releaseLock();
  }
  const bytes = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) {
    bytes.set(chunk, offset);
    offset += chunk.byteLength;
  }
  return { ok: true, bytes };
}

export async function onRequestGet({ env }) {
  const isEnabled = configured(env);
  const videoUploadsEnabled = isEnabled && isVideoUploadConfigured(env);
  return json({
    enabled: isEnabled,
    siteKey: isEnabled ? env.TURNSTILE_SITE_KEY : null,
    videoUploadsEnabled,
    videoLimits: {
      maxBytes: MAX_VIDEO_BYTES,
      maxDurationSeconds: MAX_VIDEO_DURATION_SECONDS,
      allowedMimeTypes: [...ALLOWED_VIDEO_MIME_TYPES]
    }
  });
}

export async function onRequestPost({ request, env }) {
  if (!configured(env)) return json({ error: "Feedback is unavailable" }, 503);
  // Same-origin submission only, plus single-use Turnstile validation.
  if (request.headers.get("Origin") !== allowedOrigin(env))
    return json({ error: "Origin not allowed" }, 403);

  const contentType = String(request.headers.get("content-type") || "");
  const normalizedContentType = contentType.toLowerCase();
  const isJson = normalizedContentType.startsWith("application/json");
  const isMultipart = normalizedContentType.startsWith("multipart/form-data");
  if (!isJson && !isMultipart)
    return json({ error: "JSON or multipart form data is required" }, 415);

  let kind;
  let title;
  let details;
  let token;
  let validatedVideo = null;

  if (isJson) {
    const read = await readBoundedBytes(request, MAX_JSON_BYTES);
    if (!read.ok) return json({ error: read.status === 413 ? "Feedback too large" : "Invalid feedback" }, read.status);
    let payload;
    try {
      const raw = new TextDecoder("utf-8", { fatal: true }).decode(read.bytes);
      payload = JSON.parse(raw);
    } catch { return json({ error: "Invalid feedback" }, 400); }
    kind = payload?.kind;
    title = typeof payload?.title === "string" ? payload.title.trim() : null;
    details = typeof payload?.details === "string" ? payload.details.trim() : null;
    token = payload?.token;
  } else {
    const read = await readBoundedBytes(request, MAX_MULTIPART_BYTES);
    if (!read.ok) return json({ error: read.status === 413 ? "Feedback or video attachment is too large" : "Invalid feedback" }, read.status);
    let formData;
    try {
      formData = await new Response(read.bytes, { headers: { "content-type": contentType } }).formData();
    } catch { return json({ error: "Invalid feedback" }, 400); }

    const rawKind = formData.get("kind");
    const rawTitle = formData.get("title");
    const rawDetails = formData.get("details");
    const rawToken = formData.get("token");
    kind = typeof rawKind === "string" ? rawKind : null;
    title = typeof rawTitle === "string" ? rawTitle.trim() : null;
    details = typeof rawDetails === "string" ? rawDetails.trim() : null;
    token = typeof rawToken === "string" ? rawToken : null;

    const videoEntries = formData.getAll("video");
    if (videoEntries.length > 1)
      return json({ error: "Only one video attachment is allowed" }, 400);
    const videoEntry = videoEntries[0] ?? null;
    if (videoEntry !== null) {
      if (!isVideoUploadConfigured(env))
        return json({ error: "Video attachments are not configured" }, 503);
      if (formData.get("publicAttachmentConsent") !== "true")
        return json({ error: "Confirm that the attached video will be linked in a public GitHub issue" }, 400);
      if (typeof videoEntry === "string" || typeof videoEntry.arrayBuffer !== "function")
        return json({ error: "Invalid video attachment" }, 400);
      if (typeof videoEntry.size === "number" && videoEntry.size > MAX_VIDEO_BYTES)
        return json({ error: "Video attachment exceeds the 10 MiB limit." }, 413);

      const videoBytes = new Uint8Array(await videoEntry.arrayBuffer());
      const reportedDuration = formData.get("videoDurationSeconds");
      const validation = validateVideoUpload({
        bytes: videoBytes,
        mimeType: videoEntry.type,
        reportedDurationSeconds: typeof reportedDuration === "string" ? reportedDuration : null
      });
      if (!validation.ok) return json({ error: validation.error }, validation.status);
      validatedVideo = {
        bytes: videoBytes,
        mimeType: validation.mimeType,
        durationSeconds: validation.durationSeconds
      };
    }
  }

  if (!["Bug", "Feature", "General"].includes(kind) ||
      typeof title !== "string" || title.length < 3 || title.length > 120 ||
      typeof details !== "string" || details.length < 10 || details.length > 4000 ||
      typeof token !== "string" || token.length < 10 || token.length > 4096)
    return json({ error: "Check feedback fields and verification" }, 400);

  // Always verify the single-use Turnstile challenge BEFORE storing any video object in R2.
  const form = new FormData();
  form.set("secret", env.TURNSTILE_SECRET);
  form.set("response", token);
  let verification;
  try {
    const check = await fetch("https://challenges.cloudflare.com/turnstile/v0/siteverify", { method: "POST", body: form });
    verification = check.ok ? await check.json() : null;
  } catch { return json({ error: "Verification unavailable" }, 503); }
  if (!verification?.success || verification.action !== "spellbook_feedback" ||
      verification.hostname !== new URL(allowedOrigin(env)).hostname)
    return json({ error: "Verification failed" }, 403);

  let objectKey = null;
  let videoUrl = null;
  if (validatedVideo) {
    objectKey = createOpaqueVideoKey(validatedVideo.mimeType);
    const stored = await storeVideoWithinBudget({
      env,
      objectKey,
      bytes: validatedVideo.bytes,
      mimeType: validatedVideo.mimeType,
      durationSeconds: validatedVideo.durationSeconds
    });
    if (!stored.ok) {
      return json({ error: stored.error }, stored.status);
    }
    videoUrl = buildVideoRetrievalUrl(env, allowedOrigin(env), objectKey);
  }

  // Explicit user-entered content only. No deck, browser storage, original filename, or personal metadata.
  const attachmentSection = validatedVideo && videoUrl
    ? `\n\n## Attached video\n- Link: ${videoUrl}\n- Format: ${validatedVideo.mimeType}\n- Size: ${formatVideoSize(validatedVideo.bytes.byteLength)}\n- Duration: ~${Math.max(1, Math.round(validatedVideo.durationSeconds))}s\n- Retention: Hosted in Spellbook feedback storage (auto-expires per retention policy).`
    : "";
  const issueBody = `## Type\n${kind}\n\n## Feedback\n${details}${attachmentSection}\n\n---\nSubmitted through the Spellbook public feedback form.\n`;

  let created = null;
  let definitiveRejection = false;
  try {
    const result = await fetch("https://api.github.com/repos/Jamula/Spellbook/issues", {
      method: "POST",
      headers: {
        "authorization": `Bearer ${env.GITHUB_FEEDBACK_TOKEN}`,
        "accept": "application/vnd.github+json",
        "user-agent": "Spellbook-Feedback",
        "x-github-api-version": "2022-11-28",
        "content-type": "application/json"
      },
      body: JSON.stringify({ title: `[User feedback] [${kind}] ${title}`, body: issueBody })
    });
    if (result.status === 201) {
      try { created = await result.json(); } catch { created = null; }
    } else {
      definitiveRejection = true;
    }
  } catch {
    created = null;
  }

  if (!created?.html_url || !/^https:\/\/github\.com\/Jamula\/Spellbook\/issues\/\d+$/.test(created.html_url)) {
    // Only delete the uploaded video when GitHub definitively rejected issue creation.
    // On HTTP 201 with an unreadable body or an ambiguous network drop, retain the object
    // (subject to bucket lifecycle expiry) so a potentially created issue does not link to a 404.
    if (definitiveRejection && objectKey && typeof env.FEEDBACK_VIDEOS?.delete === "function") {
      try { await env.FEEDBACK_VIDEOS.delete(objectKey); } catch { /* Best-effort orphan cleanup. */ }
    }
    return json({ error: "Issue creation unavailable" }, 502);
  }

  return json(videoUrl ? { issueUrl: created.html_url, videoUrl } : { issueUrl: created.html_url }, 201);
}
