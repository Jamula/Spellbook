// Server-side validation and Cloudflare R2 helpers for optional feedback videos (#86).
// No public HTTP route is exported here; no credentials or secrets live in source.

export const MAX_VIDEO_BYTES = 10 * 1024 * 1024; // 10 MiB (fits safely within R2 free tier)
export const MAX_VIDEO_DURATION_SECONDS = 60;
export const MAX_MULTIPART_OVERHEAD_BYTES = 64 * 1024;
export const MAX_MULTIPART_BYTES = MAX_VIDEO_BYTES + MAX_MULTIPART_OVERHEAD_BYTES;
export const MAX_BUCKET_STORAGE_BYTES = 8 * 1024 * 1024 * 1024; // 8 GiB hard budget (< 10 GB R2 free tier)
export const MAX_BUCKET_OBJECTS = 800;
const MAX_FTYP_COMPATIBLE_BRANDS = 64;
const MAX_EBML_DOCTYPE_BYTES = 16;
const MAX_LIST_PAGES = 20;

const MIME_TO_EXT = Object.freeze({
  "video/mp4": "mp4",
  "video/quicktime": "mov",
  "video/webm": "webm"
});

const EXT_TO_MIME = Object.freeze({
  mp4: "video/mp4",
  mov: "video/quicktime",
  webm: "video/webm"
});

export const ALLOWED_VIDEO_MIME_TYPES = Object.freeze(Object.keys(MIME_TO_EXT));

const MP4_VIDEO_BRANDS = new Set([
  "isom", "iso2", "iso3", "iso4", "iso5", "iso6",
  "mp41", "mp42", "avc1", "hvc1", "hev1",
  "M4V ", "m4v ", "f4v ", "dash", "msdh", "msix", "mp71",
  "3gp4", "3gp5", "3gp6"
]);

const REJECTED_ISOBMFF_MAJOR_BRANDS = new Set([
  "heic", "heix", "hevc", "hevx", "heim", "heis",
  "mif1", "msf1", "avif", "avis", "M4A ", "m4a ", "M4B ", "m4b "
]);

const OPAQUE_VIDEO_KEY_PATTERN = /^fv-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.(mp4|mov|webm)$/;

export function normalizeVideoMimeType(value) {
  if (typeof value !== "string") return "";
  return value.split(";")[0].trim().toLowerCase();
}

export function extensionForMimeType(mimeType) {
  return MIME_TO_EXT[normalizeVideoMimeType(mimeType)] ?? null;
}

export function mimeTypeForVideoKey(key) {
  if (typeof key !== "string") return null;
  const match = OPAQUE_VIDEO_KEY_PATTERN.exec(key);
  if (!match) return null;
  return EXT_TO_MIME[match[1]] ?? null;
}

export function isValidOpaqueVideoKey(key) {
  return typeof key === "string" && OPAQUE_VIDEO_KEY_PATTERN.test(key);
}

export function createOpaqueVideoKey(mimeType) {
  const ext = extensionForMimeType(mimeType);
  if (!ext) throw new Error("Unsupported video MIME type");
  return `fv-${crypto.randomUUID()}.${ext}`;
}

export function normalizeMediaBaseUrl(value) {
  if (value === undefined || value === null || value === "") return null;
  if (typeof value !== "string") return "";
  try {
    const parsed = new URL(value.trim());
    if (parsed.protocol !== "https:" || parsed.username || parsed.password || parsed.search || parsed.hash) {
      return "";
    }
    return parsed.toString().replace(/\/+$/, "");
  } catch {
    return "";
  }
}

export function resolveVideoStorageBudgetBytes(env) {
  const raw = env?.FEEDBACK_VIDEO_STORAGE_BUDGET_BYTES;
  if (raw === undefined || raw === null || raw === "") return MAX_BUCKET_STORAGE_BYTES;
  const parsed = Number(raw);
  if (!Number.isSafeInteger(parsed) || parsed <= 0 || parsed > MAX_BUCKET_STORAGE_BYTES) {
    return null;
  }
  return parsed;
}

export function hasVideoBucket(env) {
  return Boolean(
    env?.FEEDBACK_VIDEOS &&
    typeof env.FEEDBACK_VIDEOS.put === "function" &&
    typeof env.FEEDBACK_VIDEOS.list === "function" &&
    typeof env.FEEDBACK_VIDEOS.delete === "function"
  );
}

export function hasVideoReadBucket(env) {
  return Boolean(env?.FEEDBACK_VIDEOS && typeof env.FEEDBACK_VIDEOS.get === "function");
}

export function isVideoUploadConfigured(env) {
  if (!hasVideoBucket(env)) return false;
  const baseUrl = normalizeMediaBaseUrl(env.FEEDBACK_MEDIA_BASE_URL);
  if (baseUrl === "") return false; // Explicitly set to an invalid URL -> fail closed.
  if (resolveVideoStorageBudgetBytes(env) === null) return false; // Invalid storage budget -> fail closed.
  return true;
}

async function listFeedbackVideos(bucket) {
  const objects = [];
  let totalBytes = 0;
  let cursor;
  for (let page = 0; page < MAX_LIST_PAGES; page += 1) {
    let result;
    try {
      result = await bucket.list({ prefix: "fv-", limit: 1000, ...(cursor ? { cursor } : {}) });
    } catch {
      return { ok: false };
    }
    if (!result || !Array.isArray(result.objects)) return { ok: false };
    for (const entry of result.objects) {
      if (!entry || typeof entry.key !== "string" || typeof entry.size !== "number" || !Number.isFinite(entry.size) || entry.size < 0) {
        return { ok: false };
      }
      const uploadedMs = entry.uploaded instanceof Date
        ? entry.uploaded.getTime()
        : (typeof entry.uploaded === "string" || typeof entry.uploaded === "number"
          ? Date.parse(String(entry.uploaded))
          : 0);
      objects.push({
        key: entry.key,
        size: entry.size,
        uploadedMs: Number.isFinite(uploadedMs) ? uploadedMs : 0
      });
      totalBytes += entry.size;
    }
    if (!result.truncated) {
      return { ok: true, objects, totalBytes, totalCount: objects.length };
    }
    if (typeof result.cursor !== "string" || result.cursor.length === 0) {
      return { ok: false };
    }
    cursor = result.cursor;
  }
  return { ok: false }; // Never undercount when bucket listing exceeds page bound.
}

export async function storeVideoWithinBudget({ env, objectKey, bytes, mimeType, durationSeconds }) {
  const budgetBytes = resolveVideoStorageBudgetBytes(env);
  if (budgetBytes === null || !hasVideoBucket(env)) {
    return { ok: false, status: 503, error: "Video attachments are not configured" };
  }

  const before = await listFeedbackVideos(env.FEEDBACK_VIDEOS);
  if (!before.ok) {
    return {
      ok: false,
      status: 503,
      error: "Video storage is temporarily unavailable. Remove the video to submit text-only feedback."
    };
  }
  if (before.totalBytes + bytes.byteLength > budgetBytes || before.totalCount + 1 > MAX_BUCKET_OBJECTS) {
    return {
      ok: false,
      status: 503,
      error: "Video attachment storage budget is full. Remove the video to submit text-only feedback."
    };
  }

  try {
    await env.FEEDBACK_VIDEOS.put(objectKey, bytes, {
      onlyIf: { etagDoesNotMatch: "*" },
      httpMetadata: { contentType: mimeType },
      customMetadata: {
        uploadedAt: new Date().toISOString(),
        sizeBytes: String(bytes.byteLength),
        durationSeconds: String(Math.round(durationSeconds * 10) / 10)
      }
    });
  } catch {
    return { ok: false, status: 502, error: "Video upload unavailable" };
  }

  // Concurrency-safe post-write verification using strongly consistent R2 listing:
  // check the full bucket totals rather than only a prefix so equal-timestamp or
  // staggered concurrent uploads can never both pass and leave storage over budget.
  const after = await listFeedbackVideos(env.FEEDBACK_VIDEOS);
  const rollback = async () => {
    try { await env.FEEDBACK_VIDEOS.delete(objectKey); } catch { /* Best-effort rollback. */ }
  };
  if (!after.ok) {
    await rollback();
    return {
      ok: false,
      status: 503,
      error: "Video storage is temporarily unavailable. Remove the video to submit text-only feedback."
    };
  }

  const foundSelf = after.objects.some(item => item.key === objectKey);
  if (!foundSelf || after.totalBytes > budgetBytes || after.totalCount > MAX_BUCKET_OBJECTS) {
    await rollback();
    return {
      ok: false,
      status: 503,
      error: "Video attachment storage budget is full. Remove the video to submit text-only feedback."
    };
  }

  return { ok: true };
}

export function buildVideoRetrievalUrl(env, allowedOrigin, objectKey) {
  const baseUrl = normalizeMediaBaseUrl(env?.FEEDBACK_MEDIA_BASE_URL);
  if (baseUrl) return `${baseUrl}/${objectKey}`;
  return `${allowedOrigin.replace(/\/+$/, "")}/api/feedback-media/${objectKey}`;
}

export function formatVideoSize(bytes) {
  if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`;
  if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KiB`;
  return `${bytes} B`;
}

function readAscii(bytes, offset, length) {
  let out = "";
  for (let i = 0; i < length; i += 1) out += String.fromCharCode(bytes[offset + i]);
  return out;
}

function validateIsoBmffBrands(bytes, mimeType) {
  if (bytes.byteLength < 16) return false;
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  const ftypSize = view.getUint32(0, false);
  if (ftypSize < 16 || ftypSize > bytes.byteLength) return false;
  if (readAscii(bytes, 4, 4) !== "ftyp") return false;

  const majorBrand = readAscii(bytes, 8, 4);
  if (REJECTED_ISOBMFF_MAJOR_BRANDS.has(majorBrand)) return false;

  // Check major brand first and scan compatible brands incrementally with a strict bound
  // to avoid CPU/memory amplification on crafted multi-megabyte ftyp boxes.
  const scanEnd = Math.min(ftypSize, 16 + MAX_FTYP_COMPATIBLE_BRANDS * 4);
  if (mimeType === "video/quicktime") {
    if (majorBrand === "qt  ") return true;
    for (let pos = 16; pos + 4 <= scanEnd; pos += 4) {
      if (readAscii(bytes, pos, 4) === "qt  ") return true;
    }
    return false;
  }
  if (mimeType === "video/mp4") {
    if (majorBrand === "qt  ") return false;
    if (MP4_VIDEO_BRANDS.has(majorBrand)) return true;
    for (let pos = 16; pos + 4 <= scanEnd; pos += 4) {
      if (MP4_VIDEO_BRANDS.has(readAscii(bytes, pos, 4))) return true;
    }
    return false;
  }
  return false;
}

function extractIsoBmffDurationSeconds(bytes) {
  const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
  let offset = 0;
  let iterations = 0;
  while (offset + 8 <= bytes.byteLength && iterations < 512) {
    iterations += 1;
    let size = view.getUint32(offset, false);
    const type = readAscii(bytes, offset + 4, 4);
    let headerSize = 8;
    if (size === 0) {
      size = bytes.byteLength - offset;
    } else if (size === 1) {
      if (offset + 16 > bytes.byteLength) return null;
      const hi = view.getUint32(offset + 8, false);
      const lo = view.getUint32(offset + 12, false);
      size = hi * 4294967296 + lo;
      headerSize = 16;
    }
    if (size < headerSize || offset + size > bytes.byteLength) return null;

    if (type === "moov") {
      let childOffset = offset + headerSize;
      const moovEnd = offset + size;
      let childIterations = 0;
      while (childOffset + 8 <= moovEnd && childIterations < 512) {
        childIterations += 1;
        let childSize = view.getUint32(childOffset, false);
        const childType = readAscii(bytes, childOffset + 4, 4);
        let childHeaderSize = 8;
        if (childSize === 0) {
          childSize = moovEnd - childOffset;
        } else if (childSize === 1) {
          if (childOffset + 16 > moovEnd) return null;
          const hi = view.getUint32(childOffset + 8, false);
          const lo = view.getUint32(childOffset + 12, false);
          childSize = hi * 4294967296 + lo;
          childHeaderSize = 16;
        }
        if (childSize < childHeaderSize || childOffset + childSize > moovEnd) return null;

        if (childType === "mvhd") {
          const payload = childOffset + childHeaderSize;
          const payloadLength = childSize - childHeaderSize;
          if (payloadLength < 20) return null;
          const version = bytes[payload];
          if (version === 0 && payloadLength >= 20) {
            const timescale = view.getUint32(payload + 12, false);
            const duration = view.getUint32(payload + 16, false);
            if (timescale > 0 && duration > 0 && duration !== 0xffffffff) {
              return duration / timescale;
            }
            return null;
          }
          if (version === 1 && payloadLength >= 32) {
            const timescale = view.getUint32(payload + 20, false);
            const hi = view.getUint32(payload + 24, false);
            const lo = view.getUint32(payload + 28, false);
            const duration = hi * 4294967296 + lo;
            if (timescale > 0 && duration > 0) {
              return duration / timescale;
            }
            return null;
          }
          return null;
        }
        childOffset += childSize;
      }
      return null;
    }
    offset += size;
  }
  return null;
}

function readEbmlVint(bytes, offset, keepMarker = false) {
  if (offset >= bytes.byteLength) return null;
  const first = bytes[offset];
  if (first === 0) return null;
  let length = 1;
  let mask = 0x80;
  while (length <= 8 && (first & mask) === 0) {
    mask >>= 1;
    length += 1;
  }
  if (length > 8 || offset + length > bytes.byteLength) return null;
  let value = keepMarker ? first : (first & (mask - 1));
  let allOnes = !keepMarker && value === (mask - 1);
  for (let i = 1; i < length; i += 1) {
    const next = bytes[offset + i];
    value = value * 256 + next;
    if (next !== 0xff) allOnes = false;
  }
  return { value: allOnes ? null : value, length };
}

function readEbmlUint(bytes, offset, length) {
  if (length <= 0 || length > 8 || offset + length > bytes.byteLength) return null;
  let value = 0;
  for (let i = 0; i < length; i += 1) value = value * 256 + bytes[offset + i];
  return value;
}

function parseWebmMetadata(bytes) {
  if (bytes.byteLength < 12) return { valid: false, durationSeconds: null };
  if (bytes[0] !== 0x1a || bytes[1] !== 0x45 || bytes[2] !== 0xdf || bytes[3] !== 0xa3) {
    return { valid: false, durationSeconds: null };
  }
  const headerSizeVint = readEbmlVint(bytes, 4, false);
  if (!headerSizeVint || headerSizeVint.value === null) return { valid: false, durationSeconds: null };
  const headerStart = 4 + headerSizeVint.length;
  const headerEnd = headerStart + headerSizeVint.value;
  if (headerEnd > bytes.byteLength) return { valid: false, durationSeconds: null };

  // Verify DocType element (0x42 0x82) inside the EBML header equals "webm"
  // using a strict byte-length bound and direct byte checks (no unbounded string allocation).
  let isWebmDocType = false;
  let pos = headerStart;
  let steps = 0;
  while (pos < headerEnd && steps < 64) {
    steps += 1;
    const id = readEbmlVint(bytes, pos, true);
    if (!id) break;
    pos += id.length;
    const size = readEbmlVint(bytes, pos, false);
    if (!size || size.value === null) break;
    pos += size.length;
    if (pos + size.value > headerEnd) break;
    if (id.value === 0x4282) {
      if (size.value >= 4 && size.value <= MAX_EBML_DOCTYPE_BYTES && readAscii(bytes, pos, 4).toLowerCase() === "webm") {
        let paddingValid = true;
        for (let i = 4; i < size.value; i += 1) {
          if (bytes[pos + i] !== 0) {
            paddingValid = false;
            break;
          }
        }
        isWebmDocType = paddingValid;
      }
      break;
    }
    pos += size.value;
  }
  if (!isWebmDocType) return { valid: false, durationSeconds: null };

  // Inspect top-level Segment (0x18538067) -> Info (0x1549A966) for optional Duration.
  let durationSeconds = null;
  let segPos = headerEnd;
  let topSteps = 0;
  while (segPos < bytes.byteLength && topSteps < 32) {
    topSteps += 1;
    const id = readEbmlVint(bytes, segPos, true);
    if (!id) break;
    segPos += id.length;
    const size = readEbmlVint(bytes, segPos, false);
    if (!size) break;
    segPos += size.length;
    const segEnd = size.value === null ? bytes.byteLength : Math.min(bytes.byteLength, segPos + size.value);

    if (id.value === 0x18538067) {
      let childPos = segPos;
      let childSteps = 0;
      const scanLimit = Math.min(segEnd, segPos + 1024 * 1024);
      while (childPos < scanLimit && childSteps < 64) {
        childSteps += 1;
        const childId = readEbmlVint(bytes, childPos, true);
        if (!childId) break;
        childPos += childId.length;
        const childSize = readEbmlVint(bytes, childPos, false);
        if (!childSize || childSize.value === null) break;
        childPos += childSize.length;
        const childEnd = childPos + childSize.value;
        if (childEnd > segEnd) break;

        if (childId.value === 0x1f43b675) break; // Reached first media Cluster.
        if (childId.value === 0x1549a966) {
          let infoPos = childPos;
          let infoSteps = 0;
          let timestampScale = 1_000_000;
          let rawDuration = null;
          const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
          while (infoPos < childEnd && infoSteps < 64) {
            infoSteps += 1;
            const fieldId = readEbmlVint(bytes, infoPos, true);
            if (!fieldId) break;
            infoPos += fieldId.length;
            const fieldSize = readEbmlVint(bytes, infoPos, false);
            if (!fieldSize || fieldSize.value === null) break;
            infoPos += fieldSize.length;
            if (infoPos + fieldSize.value > childEnd) break;

            if (fieldId.value === 0x2ad7b1) {
              const parsed = readEbmlUint(bytes, infoPos, fieldSize.value);
              if (parsed && parsed > 0) timestampScale = parsed;
            } else if (fieldId.value === 0x4489) {
              if (fieldSize.value === 4) rawDuration = view.getFloat32(infoPos, false);
              else if (fieldSize.value === 8) rawDuration = view.getFloat64(infoPos, false);
            }
            infoPos += fieldSize.value;
          }
          if (typeof rawDuration === "number" && Number.isFinite(rawDuration) && rawDuration > 0) {
            durationSeconds = (rawDuration * timestampScale) / 1e9;
          }
          break;
        }
        childPos = childEnd;
      }
      break;
    }
    if (size.value === null) break;
    segPos = segEnd;
  }

  return { valid: true, durationSeconds };
}

export function validateVideoUpload({ bytes, mimeType, reportedDurationSeconds }) {
  const normalizedMime = normalizeVideoMimeType(mimeType);
  if (!extensionForMimeType(normalizedMime)) {
    return {
      ok: false,
      status: 415,
      error: "Unsupported video format. Allowed formats: MP4, MOV, and WebM."
    };
  }
  if (!(bytes instanceof Uint8Array) || bytes.byteLength === 0) {
    return { ok: false, status: 400, error: "Video attachment is empty." };
  }
  if (bytes.byteLength > MAX_VIDEO_BYTES) {
    return { ok: false, status: 413, error: "Video attachment exceeds the 10 MiB limit." };
  }

  if (reportedDurationSeconds !== undefined && reportedDurationSeconds !== null && reportedDurationSeconds !== "") {
    const numeric = Number(reportedDurationSeconds);
    if (!Number.isFinite(numeric) || numeric <= 0) {
      return { ok: false, status: 400, error: "Video duration is invalid." };
    }
    if (numeric > MAX_VIDEO_DURATION_SECONDS) {
      return {
        ok: false,
        status: 400,
        error: `Video attachment exceeds the ${MAX_VIDEO_DURATION_SECONDS}-second duration limit.`
      };
    }
  }

  let containerDuration = null;
  if (normalizedMime === "video/webm") {
    const webm = parseWebmMetadata(bytes);
    if (!webm.valid) {
      return {
        ok: false,
        status: 415,
        error: "Video file content does not match the allowed WebM format."
      };
    }
    containerDuration = webm.durationSeconds;
  } else {
    if (!validateIsoBmffBrands(bytes, normalizedMime)) {
      return {
        ok: false,
        status: 415,
        error: "Video file content does not match an allowed format (MP4, MOV, WebM)."
      };
    }
    containerDuration = extractIsoBmffDurationSeconds(bytes);
  }

  // Never trust the caller-supplied duration field as proof of clip length:
  // require verified container metadata (MP4/MOV mvhd or WebM Info/Duration).
  if (containerDuration === null) {
    return {
      ok: false,
      status: 400,
      error: `Video duration could not be verified from the file metadata. Attach a supported MP4, MOV, or WebM clip that is ${MAX_VIDEO_DURATION_SECONDS} seconds or shorter.`
    };
  }
  if (!Number.isFinite(containerDuration) || containerDuration <= 0) {
    return { ok: false, status: 400, error: "Video duration is invalid." };
  }
  if (containerDuration > MAX_VIDEO_DURATION_SECONDS) {
    return {
      ok: false,
      status: 400,
      error: `Video attachment exceeds the ${MAX_VIDEO_DURATION_SECONDS}-second duration limit.`
    };
  }

  return {
    ok: true,
    mimeType: normalizedMime,
    durationSeconds: containerDuration
  };
}
