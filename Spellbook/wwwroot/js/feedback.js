// Public client code: no GitHub or Cloudflare credentials or deck data may appear here.
// Feedback text and optional user-selected videos stay local until the user confirms public visibility and submits.
window.spellbookFeedback = (() => {
  const DEFAULT_MAX_VIDEO_BYTES = 10 * 1024 * 1024;
  const DEFAULT_MAX_VIDEO_DURATION_SECONDS = 60;
  const ALLOWED_VIDEO_MIME_TYPES = new Set(["video/mp4", "video/quicktime", "video/webm"]);
  const EXT_TO_MIME = { mp4: "video/mp4", mov: "video/quicktime", webm: "video/webm" };
  const MIME_TO_EXT = { "video/mp4": "mp4", "video/quicktime": "mov", "video/webm": "webm" };

  let token = null;
  let scriptPromise;
  let widget;
  let selectedVideo = null;
  let inspectionGeneration = 0;

  function loadTurnstile() {
    if (window.turnstile) return Promise.resolve(window.turnstile);
    if (!scriptPromise) {
      scriptPromise = new Promise((resolve, reject) => {
        const s = document.createElement("script");
        s.src = "https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit";
        s.async = true;
        s.onload = () => window.turnstile ? resolve(window.turnstile) : reject(new Error("Spam prevention unavailable"));
        s.onerror = () => reject(new Error("Spam prevention unavailable"));
        document.head.appendChild(s);
      }).catch(e => { scriptPromise = null; throw e; });
    }
    return scriptPromise;
  }

  function normalizeMimeType(rawType, fileName) {
    if (typeof rawType === "string" && rawType.trim().length > 0) {
      return rawType.split(";")[0].trim().toLowerCase();
    }
    if (typeof fileName === "string") {
      const dot = fileName.lastIndexOf(".");
      if (dot >= 0) {
        const ext = fileName.slice(dot + 1).trim().toLowerCase();
        if (EXT_TO_MIME[ext]) return EXT_TO_MIME[ext];
      }
    }
    return "";
  }

  function formatSize(bytes) {
    if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`;
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KiB`;
    return `${bytes} B`;
  }

  function revokeSelectedVideo() {
    if (selectedVideo?.previewUrl) {
      try { URL.revokeObjectURL(selectedVideo.previewUrl); } catch { /* ignore */ }
    }
    selectedVideo = null;
  }

  function invalidateVideoState() {
    inspectionGeneration += 1;
    revokeSelectedVideo();
  }

  function clearVideo(input) {
    invalidateVideoState();
    if (input) input.value = "";
  }

  function openVideoPicker(input) {
    if (input && typeof input.click === "function") input.click();
  }

  function readVideoDuration(objectUrl) {
    return new Promise((resolve, reject) => {
      const probe = document.createElement("video");
      probe.preload = "metadata";
      probe.muted = true;
      probe.playsInline = true;
      let settled = false;
      const cleanup = () => {
        probe.removeEventListener("loadedmetadata", onMetadata);
        probe.removeEventListener("error", onError);
        clearTimeout(timer);
        try { probe.removeAttribute("src"); probe.load(); } catch { /* ignore */ }
      };
      const finish = (ok, value) => {
        if (settled) return;
        settled = true;
        cleanup();
        if (ok) resolve(value);
        else reject(value);
      };
      const onMetadata = () => finish(true, probe.duration);
      const onError = () => finish(false, new Error("Could not read video metadata"));
      const timer = setTimeout(() => finish(false, new Error("Timed out reading video metadata")), 10000);
      probe.addEventListener("loadedmetadata", onMetadata);
      probe.addEventListener("error", onError);
      probe.src = objectUrl;
    });
  }

  async function readIsoBmffDurationFromFile(file) {
    try {
      const bytes = new Uint8Array(await file.arrayBuffer());
      if (bytes.byteLength < 16) return null;
      const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
      const readTag = (off) => String.fromCharCode(bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]);
      if (readTag(4) !== "ftyp") return null;
      let offset = 0;
      for (let i = 0; offset + 8 <= bytes.byteLength && i < 512; i += 1) {
        let size = view.getUint32(offset, false);
        const type = readTag(offset + 4);
        let header = 8;
        if (size === 0) size = bytes.byteLength - offset;
        else if (size === 1) {
          if (offset + 16 > bytes.byteLength) return null;
          size = view.getUint32(offset + 8, false) * 4294967296 + view.getUint32(offset + 12, false);
          header = 16;
        }
        if (size < header || offset + size > bytes.byteLength) return null;
        if (type === "moov") {
          let pos = offset + header;
          const end = offset + size;
          for (let j = 0; pos + 8 <= end && j < 512; j += 1) {
            let childSize = view.getUint32(pos, false);
            const childType = readTag(pos + 4);
            const childHeader = childSize === 1 ? 16 : 8;
            if (childSize === 0) childSize = end - pos;
            else if (childSize === 1) {
              if (pos + 16 > end) return null;
              childSize = view.getUint32(pos + 8, false) * 4294967296 + view.getUint32(pos + 12, false);
            }
            if (childSize < childHeader || pos + childSize > end) return null;
            if (childType === "mvhd") {
              const p = pos + childHeader;
              const len = childSize - childHeader;
              const version = bytes[p];
              if (version === 0 && len >= 20) {
                const ts = view.getUint32(p + 12, false);
                const dur = view.getUint32(p + 16, false);
                return ts > 0 && dur > 0 && dur !== 0xffffffff ? dur / ts : null;
              }
              if (version === 1 && len >= 32) {
                const ts = view.getUint32(p + 20, false);
                const dur = view.getUint32(p + 24, false) * 4294967296 + view.getUint32(p + 28, false);
                return ts > 0 && dur > 0 ? dur / ts : null;
              }
              return null;
            }
            pos += childSize;
          }
          return null;
        }
        offset += size;
      }
      return null;
    } catch {
      return null;
    }
  }

  async function inspectSelectedVideo(input, maxBytes, maxDurationSeconds) {
    const file = input?.files?.[0];
    if (!file) return { selected: false, valid: false };

    const generation = ++inspectionGeneration;
    const limitBytes = typeof maxBytes === "number" && maxBytes > 0 ? maxBytes : DEFAULT_MAX_VIDEO_BYTES;
    const limitDuration = typeof maxDurationSeconds === "number" && maxDurationSeconds > 0
      ? maxDurationSeconds : DEFAULT_MAX_VIDEO_DURATION_SECONDS;
    const contentType = normalizeMimeType(file.type, file.name);
    const clearInput = () => { if (input) input.value = ""; };

    if (!ALLOWED_VIDEO_MIME_TYPES.has(contentType)) {
      clearInput();
      return {
        selected: true,
        valid: false,
        name: file.name || "",
        contentType,
        sizeBytes: file.size || 0,
        error: "Unsupported video format. Choose an MP4, MOV, or WebM clip."
      };
    }

    if (typeof file.size !== "number" || file.size <= 0) {
      clearInput();
      return {
        selected: true,
        valid: false,
        name: file.name || "",
        contentType,
        sizeBytes: 0,
        error: "The selected video file is empty. Choose a different clip."
      };
    }

    if (file.size > limitBytes) {
      clearInput();
      return {
        selected: true,
        valid: false,
        name: file.name || "",
        contentType,
        sizeBytes: file.size,
        error: `Video is too large (${formatSize(file.size)}). Maximum allowed size is ${formatSize(limitBytes)}.`
      };
    }

    const previewUrl = URL.createObjectURL(file);
    clearInput();
    let duration;
    try {
      duration = await readVideoDuration(previewUrl);
    } catch {
      duration = (contentType === "video/mp4" || contentType === "video/quicktime")
        ? await readIsoBmffDurationFromFile(file)
        : null;
      if (generation !== inspectionGeneration) {
        try { URL.revokeObjectURL(previewUrl); } catch { /* ignore */ }
        return { selected: false, valid: false };
      }
      if (!Number.isFinite(duration) || duration <= 0) {
        try { URL.revokeObjectURL(previewUrl); } catch { /* ignore */ }
        return {
          selected: true,
          valid: false,
          name: file.name || "",
          contentType,
          sizeBytes: file.size,
          error: "Could not read the video duration. Choose a supported MP4, MOV, or WebM clip."
        };
      }
    }

    if (generation !== inspectionGeneration) {
      try { URL.revokeObjectURL(previewUrl); } catch { /* ignore */ }
      return { selected: false, valid: false };
    }

    if (!Number.isFinite(duration) || duration <= 0) {
      try { URL.revokeObjectURL(previewUrl); } catch { /* ignore */ }
      return {
        selected: true,
        valid: false,
        name: file.name || "",
        contentType,
        sizeBytes: file.size,
        error: "Could not read the video duration. Choose a supported MP4, MOV, or WebM clip."
      };
    }

    if (duration > limitDuration) {
      try { URL.revokeObjectURL(previewUrl); } catch { /* ignore */ }
      return {
        selected: true,
        valid: false,
        name: file.name || "",
        contentType,
        sizeBytes: file.size,
        durationSeconds: duration,
        error: `Video is too long (${Math.ceil(duration)}s). Maximum allowed length is ${limitDuration} seconds.`
      };
    }

    revokeSelectedVideo();
    selectedVideo = { file, contentType, durationSeconds: duration, previewUrl };
    return {
      selected: true,
      valid: true,
      name: file.name || "Selected video",
      contentType,
      sizeBytes: file.size,
      durationSeconds: duration,
      previewUrl
    };
  }

  async function open(dialog) {
    dialog.showModal();
    if (typeof dialog.addEventListener === "function") {
      dialog.addEventListener("close", invalidateVideoState, { once: true });
    }
    token = null;
    invalidateVideoState();
    const unavailable = {
      enabled: false,
      videoUploadsEnabled: false,
      maxVideoBytes: DEFAULT_MAX_VIDEO_BYTES,
      maxVideoDurationSeconds: DEFAULT_MAX_VIDEO_DURATION_SECONDS
    };
    try {
      const response = await fetch("/api/feedback", { credentials: "same-origin", cache: "no-store" });
      if (!response.ok) return unavailable;
      const config = await response.json();
      if (!config.enabled || typeof config.siteKey !== "string") return unavailable;
      const turnstile = await loadTurnstile();
      if (widget !== undefined) turnstile.remove(widget);
      widget = turnstile.render(dialog.querySelector(".feedback-turnstile"), {
        sitekey: config.siteKey,
        action: "spellbook_feedback",
        callback: value => { token = value; },
        "expired-callback": () => { token = null; },
        "error-callback": () => { token = null; }
      });
      const maxVideoBytes = typeof config.videoLimits?.maxBytes === "number" && config.videoLimits.maxBytes > 0
        ? config.videoLimits.maxBytes : DEFAULT_MAX_VIDEO_BYTES;
      const maxVideoDurationSeconds = typeof config.videoLimits?.maxDurationSeconds === "number" && config.videoLimits.maxDurationSeconds > 0
        ? config.videoLimits.maxDurationSeconds : DEFAULT_MAX_VIDEO_DURATION_SECONDS;
      return {
        enabled: true,
        videoUploadsEnabled: Boolean(config.videoUploadsEnabled),
        maxVideoBytes,
        maxVideoDurationSeconds
      };
    } catch { return unavailable; }
  }

  function close(dialog) {
    invalidateVideoState();
    dialog.close();
    token = null;
  }

  async function submit(kind, title, details, includeVideo = false, publicAttachmentConsent = false) {
    if (!token) throw new Error("Complete the spam prevention challenge before submitting");
    try {
      let fetchOptions;
      if (includeVideo) {
        if (!selectedVideo?.file) {
          throw new Error("Video attachment is no longer selected. Choose the video again.");
        }
        if (publicAttachmentConsent !== true) {
          throw new Error("Confirm that the attached video will be linked in a public GitHub issue.");
        }
        const form = new FormData();
        form.set("kind", kind);
        form.set("title", title);
        form.set("details", details);
        form.set("token", token);
        form.set("publicAttachmentConsent", "true");
        form.set("videoDurationSeconds", String(selectedVideo.durationSeconds));
        // Strip the user's local filename before uploading so private device filenames never leave the browser.
        const ext = MIME_TO_EXT[selectedVideo.contentType] || "mp4";
        const sanitizedBlob = new Blob([selectedVideo.file], { type: selectedVideo.contentType });
        form.set("video", sanitizedBlob, `attachment.${ext}`);
        fetchOptions = { method: "POST", credentials: "same-origin", body: form };
      } else {
        fetchOptions = {
          method: "POST",
          credentials: "same-origin",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ kind, title, details, token })
        };
      }

      const response = await fetch("/api/feedback", fetchOptions);
      if (!response.ok) {
        let serverError = null;
        try {
          const parsed = await response.json();
          if (typeof parsed?.error === "string" && parsed.error.trim().length > 0) {
            serverError = parsed.error.trim();
          }
        } catch { /* ignore non-JSON error responses */ }
        throw new Error(serverError || "Feedback endpoint could not accept the request");
      }
      const result = await response.json();
      if (typeof result.issueUrl !== "string") throw new Error("Missing GitHub issue link");
      token = null;
      if (includeVideo) revokeSelectedVideo();
      return result.issueUrl;
    } catch (error) {
      // Siteverify consumes tokens even when GitHub or R2 later fails. Never reuse one.
      token = null;
      if (widget !== undefined && window.turnstile) window.turnstile.reset(widget);
      throw error;
    }
  }

  return { open, close, submit, inspectSelectedVideo, openVideoPicker, clearVideo };
})();
