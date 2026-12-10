// Local-only OCR adapter. No image bytes are sent to a server by this application.
// On first use the browser downloads third-party Tesseract.js code and English OCR data.
// The selected image stays in browser memory and is processed by a Web Worker.
window.spellbookMedia = (() => {
  const scriptUrl = "https://cdn.jsdelivr.net/npm/tesseract.js@5.1.1/dist/tesseract.min.js";
  let libraryPromise;
  let workerPromise;
  function loadLibrary() {
    if (window.Tesseract) return Promise.resolve(window.Tesseract);
    if (libraryPromise) return libraryPromise;
    libraryPromise = new Promise((resolve, reject) => {
      const script = document.createElement("script");
      script.src = scriptUrl;
      script.crossOrigin = "anonymous";
      script.onload = () => window.Tesseract ? resolve(window.Tesseract) : reject(new Error("OCR library unavailable"));
      script.onerror = () => reject(new Error("OCR library could not load"));
      document.head.appendChild(script);
    }).catch(e => { libraryPromise = undefined; throw e; });
    return libraryPromise;
  }
  async function recognizeDetailed(imageDataUrl) {
    if (typeof imageDataUrl !== "string" || !imageDataUrl.startsWith("data:image/")) {
      throw new Error("Only local image previews are supported");
    }
    const tesseract = await loadLibrary();
    if (!workerPromise) workerPromise = tesseract.createWorker("eng").catch(error => { workerPromise = undefined; throw error; });
    const worker = await workerPromise;
    const result = await worker.recognize(imageDataUrl);
    const confidence = typeof result?.data?.confidence === "number" && Number.isFinite(result.data.confidence)
      ? Math.round(result.data.confidence * 10) / 10
      : null;
    return {
      text: result?.data?.text || "",
      confidence,
      segments: ocrTitleSegments(result?.data?.words)
    };
  }
  async function recognize(imageDataUrl) {
    const result = await recognizeDetailed(imageDataUrl);
    return result.text;
  }

  function ocrTitleSegments(words) {
    if (!Array.isArray(words)) return [];
    const rows = [];
    for (const word of words) {
      const box = word?.bbox;
      if (!box || ![box.x0, box.y0, box.x1, box.y1].every(Number.isFinite)) continue;
      const rawText = String(word.text || "").trim();
      const manaToken = /^(?:\{(?:\d{1,2}|[WUBRGCXS]|[WUBRG]\/[WUBRG])\})+$/i.test(rawText) ||
        /^\d{1,2}$/.test(rawText) ||
        /^[WUBRGCXS]$/i.test(rawText);
      const typeSeparator = /^[-—–]+$/.test(rawText);
      const text = manaToken || typeSeparator ? (typeSeparator ? "—" : rawText) : rawText
        .replace(/^[^\p{L}\p{N}']+/u, "")
        .replace(/[^\p{L}\p{N}'’.,:/-]+$/u, "");
      if ((!manaToken && !typeSeparator && !/[\p{L}]/u.test(text)) || text.length > 50) continue;
      const height = Math.max(1, box.y1 - box.y0);
      const center = (box.y0 + box.y1) / 2;
      let row = rows.find(existing =>
        Math.abs(existing.center - center) <= Math.max(8, Math.min(existing.height, height) * 0.8));
      if (!row) {
        row = { center, height, words: [] };
        rows.push(row);
      } else {
        const count = row.words.length;
        row.center = (row.center * count + center) / (count + 1);
        row.height = (row.height * count + height) / (count + 1);
      }
      row.words.push({
        text,
        x0: box.x0,
        x1: box.x1,
        y0: box.y0,
        y1: box.y1,
        height,
        center,
        confidence: Number.isFinite(word.confidence) ? word.confidence : null,
        manaToken,
        typeSeparator
      });
    }
    const segments = [];
    for (const row of rows) {
      row.words.sort((a, b) => a.x0 - b.x0);
      const groups = [];
      let group = [];
      for (const word of row.words) {
        const previous = group[group.length - 1];
        const gap = previous ? word.x0 - previous.x1 : 0;
        const split = previous && gap > Math.max(22, Math.max(previous.height, word.height) * 2.1);
        if (split) {
          groups.push(group);
          group = [];
        }
        group.push(word);
      }
      if (group.length) groups.push(group);
      for (const wordsInGroup of groups) {
        if (wordsInGroup.every(word => word.manaToken || word.typeSeparator)) continue;
        const text = wordsInGroup.map(word => word.text).join(" ").trim();
        if (text.length < 3 || text.length > 80) continue;
        const confidenceValues = wordsInGroup
          .filter(word => !word.manaToken && !word.typeSeparator)
          .map(word => word.confidence)
          .filter(value => value !== null);
        const confidence = confidenceValues.length
          ? Math.round(confidenceValues.reduce((sum, value) => sum + value, 0) / confidenceValues.length * 10) / 10
          : null;
        const y0 = Math.min(...wordsInGroup.map(word => word.y0));
        const y1 = Math.max(...wordsInGroup.map(word => word.y1));
        segments.push({
          text,
          confidence,
          x: Math.min(...wordsInGroup.map(word => word.x0)),
          y: (y0 + y1) / 2,
          height: y1 - y0,
          width: Math.max(...wordsInGroup.map(word => word.x1)) - Math.min(...wordsInGroup.map(word => word.x0))
        });
      }
    }
    for (const segment of segments) {
      const peers = segments.filter(other => {
        const overlap = Math.min(segment.x + segment.width, other.x + other.width) -
          Math.max(segment.x, other.x);
        if (overlap < Math.min(segment.width, other.width) * 0.3) return false;
        const verticalGap = Math.max(
          0,
          Math.abs(segment.y - other.y) - (segment.height + other.height) / 2
        );
        const scaleRatio = Math.min(segment.height, other.height) /
          Math.max(segment.height, other.height);
        if (scaleRatio >= 0.7) {
          return verticalGap <= Math.max(36, Math.max(segment.height, other.height) * 2.5);
        }
        // Much smaller rows still provide footer context without allowing one card's
        // title scale to suppress a title on another card.
        return true;
      });
      const largestPeerHeight = Math.max(...peers.map(peer => peer.height));
      const relativeHeight = segment.height / largestPeerHeight;
      segment.isLikelyTitleRow = relativeHeight >= 0.82
        ? true
        : relativeHeight >= 0.7
          ? null
          : false;
    }
    return segments
      .filter(segment => segment.text.split(/\s+/).length >= 2 || segment.text.length >= 3)
      .sort((a, b) => a.y - b.y || a.x - b.x)
      .slice(0, 80);
  }

  // Only the user-selected local File is read. A conversion library may be
  // downloaded if Safari cannot decode HEIC itself; image bytes are never uploaded.
  const heicScript = "https://cdn.jsdelivr.net/npm/heic2any@0.0.4/dist/heic2any.min.js";
  let heicPromise;
  let activeVideoUrl;
  let activeVideoFile;
  function selectedFile(inputId, predicate) {
    const picker = document.getElementById(inputId);
    const file = Array.from(picker?.files || []).find(predicate);
    if (!file) throw new Error("No matching local media file selected");
    return file;
  }
  function releaseVideo() {
    if (activeVideoUrl) URL.revokeObjectURL(activeVideoUrl);
    activeVideoUrl = undefined;
    activeVideoFile = undefined;
  }
  function heicFile(file) {
    const type = typeof file?.type === "string" ? file.type.trim() : "";
    const name = typeof file?.name === "string" ? file.name.trim() : "";
    return /^image\/hei[cf](?:;|$)/i.test(type) || /\.(hei[cf])$/i.test(name);
  }
  function videoFile(file) {
    const type = typeof file?.type === "string" ? file.type.trim() : "";
    const name = typeof file?.name === "string" ? file.name.trim() : "";
    return /^video\//i.test(type) || /\.(mov|mp4|m4v|webm)$/i.test(name);
  }
  function inferVideoMimeType(file) {
    const raw = typeof file?.type === "string" ? file.type.split(";")[0].trim().toLowerCase() : "";
    if (raw.startsWith("video/")) return raw;
    const name = typeof file?.name === "string" ? file.name.trim().toLowerCase() : "";
    if (name.endsWith(".mov")) return "video/quicktime";
    if (name.endsWith(".mp4") || name.endsWith(".m4v")) return "video/mp4";
    if (name.endsWith(".webm")) return "video/webm";
    return "";
  }
  function hasFourCc(bytes, tags) {
    if (!bytes || bytes.length < 4) return false;
    for (const tag of tags) {
      const c0 = tag.charCodeAt(0), c1 = tag.charCodeAt(1), c2 = tag.charCodeAt(2), c3 = tag.charCodeAt(3);
      for (let i = 0; i <= bytes.length - 4; i++) {
        if (bytes[i] === c0 && bytes[i + 1] === c1 && bytes[i + 2] === c2 && bytes[i + 3] === c3) return true;
      }
    }
    return false;
  }
  // Inspect only small local header/tail slices on decode failure; never uploads video bytes.
  async function inspectLocalVideoCodec(file) {
    const info = { isQuickTime: false, isHevc: false };
    if (!file) return info;
    if (typeof file.name === "string" && /\.mov$/i.test(file.name.trim())) info.isQuickTime = true;
    if (typeof file.type === "string" && /video\/quicktime/i.test(file.type)) info.isQuickTime = true;
    if (typeof file.slice !== "function" && typeof file.arrayBuffer !== "function") return info;
    try {
      const sliceSize = 65536;
      const chunks = [];
      if (typeof file.slice === "function" && typeof file.size === "number" && file.size > sliceSize * 2) {
        chunks.push(new Uint8Array(await file.slice(0, sliceSize).arrayBuffer()));
        chunks.push(new Uint8Array(await file.slice(file.size - sliceSize, file.size).arrayBuffer()));
      } else if (typeof file.arrayBuffer === "function") {
        chunks.push(new Uint8Array(await file.arrayBuffer()));
      }
      for (const bytes of chunks) {
        if (hasFourCc(bytes, ["qt  "])) info.isQuickTime = true;
        if (hasFourCc(bytes, ["hvc1", "hev1", "dvh1", "dvhe"])) info.isHevc = true;
      }
    } catch { /* ignore local header probe failures */ }
    return info;
  }
  function describeVideoError(video, fallbackMessage, codecInfo) {
    const code = video?.error?.code;
    if (codecInfo?.isHevc) {
      return new Error("[VIDEO_CODEC_UNSUPPORTED] HEVC/HDR .MOV codec could not be decoded in this browser");
    }
    if (code === 3 || code === 4) {
      return new Error("[VIDEO_CODEC_UNSUPPORTED] Video format or codec could not be decoded in this browser");
    }
    if (code === 1 || code === 2) {
      return new Error("[VIDEO_LOAD_FAILED] Video could not be read locally");
    }
    return new Error(fallbackMessage);
  }
  function releaseCanvas(canvas) {
    if (!canvas) return;
    canvas.width = 0;
    canvas.height = 0;
  }
  function isUniformFrame(context, width, height) {
    if (!context || typeof context.getImageData !== "function" || width <= 0 || height <= 0) return false;
    try {
      const xs = [0.15, 0.38, 0.62, 0.85].map(p => Math.min(width - 1, Math.max(0, Math.floor(width * p))));
      const ys = [0.15, 0.38, 0.62, 0.85].map(p => Math.min(height - 1, Math.max(0, Math.floor(height * p))));
      let firstR = -1, firstG = -1, firstB = -1;
      for (const y of ys) {
        for (const x of xs) {
          const data = context.getImageData(x, y, 1, 1)?.data;
          if (!data || data.length < 4) return false;
          if (firstR < 0) {
            firstR = data[0]; firstG = data[1]; firstB = data[2];
          } else if (Math.abs(data[0] - firstR) > 6 || Math.abs(data[1] - firstG) > 6 || Math.abs(data[2] - firstB) > 6) {
            return false;
          }
        }
      }
      return firstR >= 0;
    } catch {
      return false;
    }
  }
  function ensureVideoAttributes(video) {
    if (!video) return;
    try { video.playsInline = true; } catch { /* ignore */ }
    try { video.muted = true; } catch { /* ignore */ }
    if (typeof video.setAttribute === "function") {
      try { video.setAttribute("playsinline", ""); } catch { /* ignore */ }
      try { video.setAttribute("muted", ""); } catch { /* ignore */ }
    }
    if (!video.preload || video.preload === "none" || video.preload === "metadata") {
      try { video.preload = "auto"; } catch { /* ignore */ }
    }
  }
  function loadHeic() {
    if (window.heic2any) return Promise.resolve(window.heic2any);
    if (!heicPromise) {
      heicPromise = new Promise((resolve, reject) => {
        const script = document.createElement("script");
        script.src = heicScript;
        script.crossOrigin = "anonymous";
        script.onload = () => window.heic2any ? resolve(window.heic2any) : reject(new Error("HEIC decoder unavailable"));
        script.onerror = () => reject(new Error("HEIC decoder could not load"));
        document.head.appendChild(script);
      }).catch(error => { heicPromise = undefined; throw error; });
    }
    return heicPromise;
  }
  async function jpegPreview(blob) {
    const url = URL.createObjectURL(blob);
    try {
      const img = new Image();
      await new Promise((resolve, reject) => {
        img.onload = resolve;
        img.onerror = () => reject(new Error("This image cannot be decoded in your browser"));
        img.src = url;
      });
      const longest = Math.max(img.naturalWidth, img.naturalHeight);
      if (!longest) throw new Error("Image has no visible pixels");
      const factor = Math.min(1, 1600 / longest);
      const canvas = document.createElement("canvas");
      canvas.width = Math.max(1, Math.round(img.naturalWidth * factor));
      canvas.height = Math.max(1, Math.round(img.naturalHeight * factor));
      try {
        const ctx = canvas.getContext("2d");
        if (!ctx) throw new Error("Canvas is not available");
        ctx.drawImage(img, 0, 0, canvas.width, canvas.height);
        return canvas.toDataURL("image/jpeg", 0.82);
      } finally {
        releaseCanvas(canvas);
      }
    } finally {
      URL.revokeObjectURL(url);
    }
  }
  async function convertHeic(inputId) {
    const file = selectedFile(inputId, heicFile);
    if (file.size > 20_000_000) throw new Error("HEIC image exceeds the 20 MB limit");
    try {
      return await jpegPreview(file); // Safari versions with native HEIC support
    } catch {
      const convert = await loadHeic();
      const output = await convert({ blob: file, toType: "image/jpeg", quality: 0.82 });
      return jpegPreview(Array.isArray(output) ? output[0] : output);
    }
  }
  function prepareVideo(inputId) {
    const file = selectedFile(inputId, videoFile);
    if (typeof file.size !== "number" || file.size <= 0) throw new Error("[VIDEO_EMPTY] The selected video file is empty");
    if (file.size > 250_000_000) throw new Error("[VIDEO_TOO_LARGE] Video exceeds the 250 MB limit");
    releaseVideo();
    const mimeType = inferVideoMimeType(file);
    // iOS Safari can report an empty file.type for .MOV clips; preserve the QuickTime/MP4 MIME
    // type on the blob URL (which has no filename extension) via a zero-copy slice.
    const sourceBlob = (!file.type || !file.type.trim()) && mimeType && typeof file.slice === "function"
      ? file.slice(0, file.size, mimeType)
      : file;
    activeVideoUrl = URL.createObjectURL(sourceBlob);
    activeVideoFile = file;
    return activeVideoUrl;
  }
  function captureFrameData(videoId) {
    const video = document.getElementById(videoId);
    if (!video) throw new Error("[VIDEO_UNAVAILABLE] Selected video preview is unavailable");
    if (video.error) throw describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video could not be decoded");
    if (video.readyState < 2 || video.seeking)
      throw new Error("[VIDEO_NOT_READY] Wait until the selected video frame has loaded before capturing");
    if (!video.videoWidth || !video.videoHeight)
      throw new Error("[VIDEO_NO_VISUAL_TRACK] This video has no decodable visual frames");
    if (typeof video.pause === "function") video.pause();
    const factor = Math.min(1, 1600 / Math.max(video.videoWidth, video.videoHeight));
    const canvas = document.createElement("canvas");
    const width = Math.max(1, Math.round(video.videoWidth * factor));
    const height = Math.max(1, Math.round(video.videoHeight * factor));
    canvas.width = width;
    canvas.height = height;
    try {
      const context = canvas.getContext("2d");
      if (!context) throw new Error("[VIDEO_CANVAS_UNAVAILABLE] Canvas is not available");
      context.drawImage(video, 0, 0, width, height);
      const dataUrl = canvas.toDataURL("image/jpeg", 0.82);
      const uniform = isUniformFrame(context, width, height);
      return { dataUrl, uniform };
    } finally {
      releaseCanvas(canvas);
    }
  }
  function captureFrame(videoId) {
    return captureFrameData(videoId).dataUrl;
  }
  let activeScanId;
  let activeScanController;
  let cancelScan = false;
  function primeDecodedFrame(video, signal) {
    if (!video || signal?.aborted || video.readyState >= 2 || typeof video.play !== "function") {
      return Promise.resolve(false);
    }
    ensureVideoAttributes(video);
    return new Promise(resolve => {
      let settled = false;
      let frameCallbackId = null;
      const done = played => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        if (frameCallbackId !== null && typeof video.cancelVideoFrameCallback === "function") {
          try { video.cancelVideoFrameCallback(frameCallbackId); } catch { /* ignore */ }
        }
        video.removeEventListener("loadeddata", onReady);
        video.removeEventListener("canplay", onReady);
        video.removeEventListener("playing", onReady);
        video.removeEventListener("timeupdate", onReady);
        video.removeEventListener("error", onStop);
        signal?.removeEventListener("abort", onStop);
        try { video.pause?.(); } catch { /* ignore */ }
        resolve(played);
      };
      const onReady = () => {
        if (video.readyState >= 2) done(true);
      };
      const onStop = () => done(false);
      const timer = setTimeout(() => done(video.readyState >= 2), 1200);
      video.addEventListener("loadeddata", onReady);
      video.addEventListener("canplay", onReady);
      video.addEventListener("playing", onReady);
      video.addEventListener("timeupdate", onReady);
      video.addEventListener("error", onStop);
      signal?.addEventListener("abort", onStop, { once: true });
      if (typeof video.requestVideoFrameCallback === "function") {
        try {
          frameCallbackId = video.requestVideoFrameCallback(() => {
            frameCallbackId = null;
            done(true);
          });
        } catch { frameCallbackId = null; }
      }
      try {
        const result = video.play();
        if (result && typeof result.then === "function") {
          result.then(() => {
            if (video.readyState >= 2 && frameCallbackId === null) done(true);
          }, () => done(false));
        } else if (video.readyState >= 2) {
          done(true);
        }
      } catch {
        done(false);
      }
    });
  }
  function seek(video, time, signal) {
    if (signal?.aborted) return Promise.resolve(false);
    if (video.error) return Promise.reject(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video frame could not be decoded"));
    if (Math.abs(video.currentTime - time) < 0.04 && video.readyState >= 2 && !video.seeking) return Promise.resolve(true);
    return new Promise((resolve, reject) => {
      let settled = false;
      const timeout = setTimeout(() => finish(new Error("[VIDEO_TIMEOUT] Video frame timed out")), 15000);
      const finish = (error, ready = true) => {
        if (settled) return;
        settled = true;
        clearTimeout(timeout);
        video.removeEventListener("seeked", done);
        video.removeEventListener("loadeddata", done);
        video.removeEventListener("canplay", done);
        video.removeEventListener("error", failed);
        video.removeEventListener("abort", failed);
        signal?.removeEventListener("abort", cancelled);
        if (error) reject(error);
        else resolve(ready);
      };
      const done = () => {
        if (video.error) return finish(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video frame could not be decoded"));
        if (signal?.aborted) finish(null, false);
        else if (video.readyState >= 2 && !video.seeking) finish(null, true);
      };
      const failed = () => finish(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video frame could not be decoded"));
      const cancelled = () => finish(null, false);
      video.addEventListener("seeked", done);
      video.addEventListener("loadeddata", done);
      video.addEventListener("canplay", done);
      video.addEventListener("error", failed);
      video.addEventListener("abort", failed);
      signal?.addEventListener("abort", cancelled, { once: true });
      const needsSeek = Math.abs(video.currentTime - time) >= 0.04;
      if (needsSeek) {
        try {
          video.currentTime = time;
        } catch (error) {
          finish(error instanceof Error ? error : new Error("Video seek failed"));
          return;
        }
        done();
      } else {
        // On iOS Safari, currentTime === 0 with readyState === 1 (HAVE_METADATA) will not
        // emit loadeddata/seeked on its own; prime decode via muted play/pause or a tiny seek nudge.
        primeDecodedFrame(video, signal).then(primed => {
          if (settled) return;
          done();
          if (!settled && !primed && video.readyState < 2 && Number.isFinite(video.duration) && video.duration > 0.05) {
            try {
              const nudge = time < 0.02 ? Math.min(0.01, video.duration / 4) : time;
              if (Math.abs(video.currentTime - nudge) > 0.0005) video.currentTime = nudge;
            } catch { /* wait for remaining media events or timeout */ }
            done();
          }
        });
      }
    });
  }
  function waitForVideoMetadata(video, signal) {
    ensureVideoAttributes(video);
    const ready = () => video.readyState >= 1 && Number.isFinite(video.duration) && video.duration > 0;
    if (signal.aborted) return Promise.resolve(false);
    if (video.error) return Promise.reject(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video could not be decoded"));
    if (ready()) return Promise.resolve(true);
    return new Promise((resolve, reject) => {
      let settled = false;
      const shouldKickLoad = video.readyState === 0 && (video.networkState === 0 || video.networkState === 1) && (video.currentSrc || video.src) && typeof video.load === "function";
      let ignoreLoadAbort = shouldKickLoad;
      const timeout = setTimeout(() => finish(new Error("[VIDEO_TIMEOUT] Video metadata timed out")), 15000);
      const finish = (error, metadataReady = true) => {
        if (settled) return;
        settled = true;
        ignoreLoadAbort = false;
        clearTimeout(timeout);
        video.removeEventListener("loadedmetadata", check);
        video.removeEventListener("durationchange", check);
        video.removeEventListener("loadeddata", check);
        video.removeEventListener("canplay", check);
        video.removeEventListener("error", failed);
        video.removeEventListener("abort", aborted);
        signal.removeEventListener("abort", cancelled);
        if (error) reject(error);
        else resolve(metadataReady);
      };
      const check = () => {
        if (video.error) return finish(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video could not be decoded"));
        if (signal.aborted) finish(null, false);
        else if (ready()) finish(null, true);
      };
      const failed = () => finish(describeVideoError(video, "[VIDEO_CODEC_UNSUPPORTED] Video metadata could not be loaded"));
      const aborted = () => {
        // Calling video.load() from NETWORK_IDLE queues an expected abort event for the superseded load.
        if (ignoreLoadAbort) {
          ignoreLoadAbort = false;
          return;
        }
        failed();
      };
      const cancelled = () => finish(null, false);
      video.addEventListener("loadedmetadata", check);
      video.addEventListener("durationchange", check);
      video.addEventListener("loadeddata", check);
      video.addEventListener("canplay", check);
      video.addEventListener("error", failed);
      video.addEventListener("abort", aborted);
      signal.addEventListener("abort", cancelled, { once: true });
      if (shouldKickLoad) {
        try { video.load(); } catch { ignoreLoadAbort = false; }
      }
      check();
    });
  }
  function estimateStackEdges(dataUrl) {
    return new Promise(resolve => {
      const image = new Image();
      image.onload = () => {
        const scale = Math.min(1, 240 / Math.max(image.naturalWidth, image.naturalHeight));
        const canvas = document.createElement("canvas");
        canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
        canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
        let pixels, width, height;
        try {
          const context = canvas.getContext("2d", { willReadFrequently: true });
          if (!context) return resolve(null);
          context.drawImage(image, 0, 0, canvas.width, canvas.height);
          width = canvas.width;
          height = canvas.height;
          pixels = context.getImageData(0, 0, width, height).data;
        } finally {
          releaseCanvas(canvas);
        }
        const gray = new Float32Array(width * height);
        for (let y = 0; y < height; y++) for (let x = 0; x < width; x++) {
          const p = (y * width + x) * 4;
          gray[y * width + x] = (pixels[p] * 299 + pixels[p + 1] * 587 + pixels[p + 2] * 114) / 1000;
        }
        let best = null;
        // Project edge energy at several orientations so the estimate does not require a fixed phone angle.
        for (let angle = 0; angle < 180; angle += 15) {
          const radians = angle * Math.PI / 180, nx = Math.cos(radians), ny = Math.sin(radians);
          const limit = Math.ceil(Math.abs(nx) * width + Math.abs(ny) * height);
          const profile = new Float32Array(limit * 2 + 1);
          for (let y = 1; y < height - 1; y += 2) for (let x = 1; x < width - 1; x += 2) {
            const i = y * width + x;
            const gx = (gray[i + 1] - gray[i - 1]) / 2;
            const gy = (gray[i + width] - gray[i - width]) / 2;
            const energy = Math.abs(gx * nx + gy * ny);
            if (energy < 24) continue;
            const r = Math.round(x * nx + y * ny) + limit;
            profile[r] += energy;
          }
          const smooth = new Float32Array(profile.length);
          for (let i = 2; i < profile.length - 2; i++) smooth[i] = (profile[i - 2] + profile[i - 1] + profile[i] + profile[i + 1] + profile[i + 2]) / 5;
          const mean = smooth.reduce((a, b) => a + b, 0) / smooth.length;
          const peaks = [];
          for (let i = 3; i < smooth.length - 3; i++) {
            if (smooth[i] > mean * 2.2 && smooth[i] >= smooth[i - 1] && smooth[i] >= smooth[i + 1] && (!peaks.length || i - peaks[peaks.length - 1] >= 3)) peaks.push(i);
          }
          if (peaks.length >= 4 && peaks.length <= 20 && (!best || peaks.length > best.count)) {
            best = { count: peaks.length };
          }
        }
        // A weak visual heuristic only; face-on cards and unclear edges stay unavailable.
        resolve(best ? { count: best.count, confidence: "low" } : null);
      };
      image.onerror = () => resolve(null);
      image.src = dataUrl;
    });
  }
  async function scanVideo(videoId, callback, generation) {
    const video = document.getElementById(videoId);
    if (!video) throw new Error("[VIDEO_UNAVAILABLE] Selected video preview is unavailable");
    activeScanController?.abort();
    const controller = new AbortController();
    const stopped = () => controller.signal.aborted || activeScanController !== controller;
    activeScanId = videoId;
    activeScanController = controller;
    cancelScan = false;
    ensureVideoAttributes(video);
    video.pause();
    const frames = [];
    let sampledFrames = 0;
    let uniformFrames = 0;
    try {
      const metadataReady = await waitForVideoMetadata(video, controller.signal);
      if (!metadataReady || controller.signal.aborted) return { frames, cancelled: true, sampledFrames: 0, uniformFrames: 0 };
      if (!Number.isFinite(video.duration) || video.duration <= 0) throw new Error("[VIDEO_DURATION_UNAVAILABLE] Video duration is unavailable");
      const interval = Math.max(0.75, video.duration / 100);
      const times = [];
      for (let t = 0; t < video.duration && times.length < 100; t += interval) times.push(t);
      if (times.length < 100 && times.length && times[times.length - 1] < video.duration - 0.1) times.push(Math.max(0, video.duration - 0.05));
      sampledFrames = times.length;
      for (let i = 0; i < times.length; i++) {
        if (stopped()) break;
        const seekReady = await seek(video, times[i], controller.signal);
        if (!seekReady || stopped()) break;
        if (!video.videoWidth || !video.videoHeight) {
          const codecInfo = await inspectLocalVideoCodec(activeVideoFile);
          if (stopped()) break;
          throw codecInfo.isHevc
            ? new Error("[VIDEO_CODEC_UNSUPPORTED] HEVC/HDR .MOV visual track could not be decoded in this browser")
            : new Error("[VIDEO_NO_VISUAL_TRACK] This video has no decodable visual frames");
        }
        const captured = captureFrameData(videoId);
        if (captured.uniform) uniformFrames++;
        const ocr = await recognizeDetailed(captured.dataUrl);
        if (stopped()) break;
        const stack = ocr.text.trim() ? await estimateStackEdges(captured.dataUrl) : null;
        if (stopped()) break;
        frames.push({
          time: times[i],
          text: ocr.text,
          ocrConfidence: ocr.confidence,
          segments: ocr.segments,
          stackCountEstimate: stack?.count ?? null,
          stackConfidence: stack?.confidence ?? "unavailable",
          sampleIndex: i
        });
        if (callback) await callback.invokeMethodAsync("OnVideoScanProgress", generation, i + 1, times.length);
      }
      return { frames, cancelled: stopped(), sampledFrames, uniformFrames };
    } catch (error) {
      if (stopped()) return { frames, cancelled: true, sampledFrames, uniformFrames };
      if (video.error || (error instanceof Error && /^\[VIDEO_(?:CODEC_UNSUPPORTED|TIMEOUT)\]/.test(error.message))) {
        const codecInfo = await inspectLocalVideoCodec(activeVideoFile);
        if (stopped()) return { frames, cancelled: true, sampledFrames, uniformFrames };
        if (codecInfo.isHevc) {
          throw describeVideoError(video, error instanceof Error ? error.message : "Video could not be decoded", codecInfo);
        }
      }
      throw error;
    } finally {
      if (activeScanController === controller) {
        activeScanId = undefined;
        activeScanController = undefined;
        video.pause();
      }
    }
  }
  function cancelVideoScan() {
    cancelScan = true;
    activeScanController?.abort();
  }
  window.addEventListener("pagehide", releaseVideo);

  return { recognize, recognizeDetailed, convertHeic, prepareVideo, captureFrame, scanVideo, cancelVideoScan, estimateStackEdges, releaseVideo };
})();
