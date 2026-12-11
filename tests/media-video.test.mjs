import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import vm from 'node:vm';
import { buildPlayableMov, buildUnplayableHevcMov } from './helpers/playable-mov.mjs';

const mediaScript = await readFile(new URL('../Spellbook/wwwroot/js/media.js', import.meta.url), 'utf8');
const committedMovFixture = await readFile(new URL('./fixtures/synthetic-ios-sample.mov', import.meta.url));

function createVideo() {
  const listeners = new Map();
  let currentTime = 0;
  return {
    duration: Number.NaN,
    readyState: 0,
    get currentTime() { return currentTime; },
    set currentTime(value) {
      currentTime = value;
      this.dispatch('seeked');
    },
    seeking: false,
    videoWidth: 640,
    videoHeight: 480,
    error: null,
    pause() {},
    addEventListener(name, listener) {
      const group = listeners.get(name) ?? new Set();
      group.add(listener);
      listeners.set(name, group);
    },
    removeEventListener(name, listener) {
      listeners.get(name)?.delete(listener);
    },
    listenerCount(name) {
      return listeners.get(name)?.size ?? 0;
    },
    dispatch(name) {
      for (const listener of [...(listeners.get(name) ?? [])]) listener();
    }
  };
}

function createMedia(video, recognize = async () => ({ data: { text: '' } }), options = {}) {
  const createdCanvases = [];
  const canvasDimensionsAtDraw = [];
  const makeCanvas = () => {
    const canvas = {
      width: 0,
      height: 0,
      getContext: () => ({
        drawImage(_src, _x, _y, w, h) {
          canvasDimensionsAtDraw.push({ width: w, height: h });
        },
        getImageData: options.getImageData ?? (() => ({ data: new Uint8ClampedArray(0) }))
      }),
      toDataURL: () => 'data:image/jpeg;base64,AA=='
    };
    createdCanvases.push(canvas);
    return canvas;
  };
  const elements = new Map([['video-preview', video], ...(options.elements ?? [])]);
  const revokedUrls = [];
  let blobCounter = 0;
  const mockUrl = {
    createObjectURL: file => {
      blobCounter++;
      return `blob:mock-${blobCounter}-${file?.name ?? ''}`;
    },
    revokeObjectURL: url => { revokedUrls.push(url); }
  };
  const window = {
    addEventListener() {},
    Tesseract: { createWorker: async () => ({ recognize }) }
  };
  const sandbox = {
    window,
    document: {
      getElementById: id => elements.get(id) ?? null,
      createElement: name => name === 'canvas' ? makeCanvas() : null
    },
    Image: class {
      set src(_) { this.onerror?.(); }
    },
    URL: options.mockUrl ? mockUrl : URL,
    AbortController,
    setTimeout,
    clearTimeout,
    console
  };
  vm.runInNewContext(mediaScript, sandbox, { filename: 'media.js' });
  window.spellbookMedia.__debug = { createdCanvases, canvasDimensionsAtDraw, revokedUrls };
  return window.spellbookMedia;
}

test('video scanning waits for metadata and a decoded first frame', async () => {
  const video = createVideo();
  const media = createMedia(video);
  let complete = false;
  const scan = media.scanVideo('video-preview').then(result => {
    complete = true;
    return result;
  });

  await Promise.resolve();
  assert.equal(complete, false, 'scan waits instead of rejecting a video whose metadata is still loading');

  video.duration = 0.05;
  video.readyState = 1;
  video.dispatch('loadedmetadata');
  await Promise.resolve();
  assert.equal(complete, false, 'scan also waits for actual frame data before drawing a canvas');

  video.readyState = 2;
  video.dispatch('loadeddata');
  const result = await scan;
  assert.equal(result.frames.length, 1);
  assert.equal(result.frames[0].time, 0);
  assert.equal(result.cancelled, false);
});

test('video scan preserves spatial OCR title groups from separate cards', async () => {
  const video = createVideo();
  video.duration = 0.05;
  video.readyState = 2;
  const words = [
    { text: 'Baneslayer', confidence: 94, bbox: { x0: 100, y0: 440, x1: 210, y1: 458 } },
    { text: 'Angel', confidence: 96, bbox: { x0: 230, y0: 439, x1: 282, y1: 458 } },
    { text: '{R}', confidence: 98, bbox: { x0: 300, y0: 442, x1: 326, y1: 458 } },
    { text: 'Adarkar', confidence: 62, bbox: { x0: 720, y0: 441, x1: 806, y1: 459 } },
    { text: 'Vi', confidence: 34, bbox: { x0: 825, y0: 442, x1: 850, y1: 458 } },
    { text: 'Flying,', confidence: 86, bbox: { x0: 110, y0: 730, x1: 185, y1: 748 } },
    { text: 'first', confidence: 88, bbox: { x0: 200, y0: 730, x1: 240, y1: 748 } },
    { text: 'strike', confidence: 89, bbox: { x0: 255, y0: 729, x1: 310, y1: 748 } },
    { text: 'Opt', confidence: 91, bbox: { x0: 120, y0: 900, x1: 155, y1: 920 } },
    { text: 'Incinerate', confidence: 96, bbox: { x0: 100, y0: 1030, x1: 205, y1: 1048 } },
    { text: '1', confidence: 95, bbox: { x0: 225, y0: 1030, x1: 235, y1: 1048 } },
    { text: 'R', confidence: 94, bbox: { x0: 250, y0: 1030, x1: 262, y1: 1048 } },
    { text: 'Incinerate', confidence: 96, bbox: { x0: 100, y0: 1080, x1: 205, y1: 1098 } },
    { text: '{1}{R}', confidence: 95, bbox: { x0: 225, y0: 1080, x1: 282, y1: 1098 } },
    { text: 'Creature', confidence: 96, bbox: { x0: 100, y0: 1120, x1: 175, y1: 1138 } },
    { text: '—', confidence: 94, bbox: { x0: 195, y0: 1120, x1: 215, y1: 1138 } },
    { text: 'Angel', confidence: 97, bbox: { x0: 235, y0: 1120, x1: 290, y1: 1138 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'combined full-frame OCR', confidence: 41, words }
  }));

  const result = await media.scanVideo('video-preview');

  assert.equal(result.frames.length, 1);
  assert.deepEqual(
    [...result.frames[0].segments].map(segment => segment.text),
    ['Baneslayer Angel {R}', 'Adarkar Vi', 'Flying, first strike', 'Opt', 'Incinerate 1 R', 'Incinerate {1}{R}', 'Creature — Angel']
  );
  assert.equal(result.frames[0].segments[0].confidence, 95);
  assert.equal(result.frames[0].text, 'combined full-frame OCR');
});

test('video scan drops spatially split mana-only title-row groups', async () => {
  const video = createVideo();
  video.duration = 0.05;
  video.readyState = 2;
  const words = [
    { text: 'Counterspell', confidence: 98, bbox: { x0: 100, y0: 100, x1: 215, y1: 118 } },
    { text: '{U}{U}', confidence: 97, bbox: { x0: 360, y0: 100, x1: 418, y1: 118 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'Counterspell {U}{U}', confidence: 96, words }
  }));

  const result = await media.scanVideo('video-preview');

  assert.equal(result.frames.length, 1);
  assert.deepEqual(
    [...result.frames[0].segments].map(segment => segment.text),
    ['Counterspell']
  );
});

test('detailed OCR retains title-size evidence for artist footer names', async () => {
  const video = createVideo();
  const words = [
    { text: 'Cloudhoof', confidence: 95, bbox: { x0: 100, y0: 100, x1: 196, y1: 124 } },
    { text: 'Kirin', confidence: 96, bbox: { x0: 208, y0: 100, x1: 260, y1: 124 } },
    { text: 'Spirit', confidence: 94, bbox: { x0: 100, y0: 250, x1: 151, y1: 266 } },
    { text: '—', confidence: 92, bbox: { x0: 165, y0: 250, x1: 180, y1: 266 } },
    { text: 'Spirit', confidence: 95, bbox: { x0: 195, y0: 250, x1: 246, y1: 266 } },
    { text: 'Chris', confidence: 99, bbox: { x0: 100, y0: 850, x1: 137, y1: 860 } },
    { text: 'Rahn', confidence: 99, bbox: { x0: 146, y0: 850, x1: 175, y1: 860 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'Cloudhoof Kirin\nSpirit — Spirit\nChris Rahn', confidence: 97, words }
  }));

  const result = await media.recognizeDetailed('data:image/jpeg;base64,AA==');
  const title = result.segments.find(segment => segment.text === 'Cloudhoof Kirin');
  const footer = result.segments.find(segment => segment.text === 'Chris Rahn');

  assert.equal(title.isLikelyTitleRow, true);
  assert.equal(title.height, 24);
  assert.equal(footer.isLikelyTitleRow, false);
  assert.equal(footer.height, 10);
});

test('detailed OCR calculates height and center from each spatial group', async () => {
  const video = createVideo();
  const words = [
    { text: 'Baneslayer', confidence: 95, bbox: { x0: 100, y0: 100, x1: 210, y1: 124 } },
    { text: 'Angel', confidence: 96, bbox: { x0: 225, y0: 100, x1: 275, y1: 124 } },
    { text: 'Flying,', confidence: 95, bbox: { x0: 430, y0: 105, x1: 485, y1: 119 } },
    { text: 'first', confidence: 95, bbox: { x0: 500, y0: 105, x1: 530, y1: 119 } },
    { text: 'strike,', confidence: 95, bbox: { x0: 545, y0: 105, x1: 595, y1: 119 } },
    { text: 'lifelink,', confidence: 95, bbox: { x0: 610, y0: 105, x1: 670, y1: 119 } },
    { text: 'vigilance', confidence: 95, bbox: { x0: 685, y0: 105, x1: 755, y1: 119 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'Baneslayer Angel Flying, first strike, lifelink, vigilance', confidence: 95, words }
  }));

  const result = await media.recognizeDetailed('data:image/jpeg;base64,AA==');
  const title = result.segments.find(segment => segment.text === 'Baneslayer Angel');
  const rules = result.segments.find(segment => segment.text.startsWith('Flying, first strike'));

  assert.equal(title.height, 24);
  assert.equal(title.y, 112);
  assert.equal(rules.height, 14);
  assert.equal(rules.y, 112);
});

test('detailed OCR does not compare titles from vertically separated overlapping cards', async () => {
  const video = createVideo();
  const words = [
    { text: 'Baneslayer', confidence: 95, bbox: { x0: 100, y0: 100, x1: 210, y1: 124 } },
    { text: 'Angel', confidence: 95, bbox: { x0: 225, y0: 100, x1: 275, y1: 124 } },
    { text: 'Oblivion', confidence: 95, bbox: { x0: 100, y0: 230, x1: 180, y1: 248 } },
    { text: 'Ring', confidence: 95, bbox: { x0: 195, y0: 230, x1: 235, y1: 248 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'Baneslayer Angel\nOblivion Ring', confidence: 95, words }
  }));

  const result = await media.recognizeDetailed('data:image/jpeg;base64,AA==');
  const baneslayer = result.segments.find(segment => segment.text === 'Baneslayer Angel');
  const oblivion = result.segments.find(segment => segment.text === 'Oblivion Ring');

  assert.equal(baneslayer.isLikelyTitleRow, true);
  assert.equal(oblivion.isLikelyTitleRow, true);
});

test('detailed OCR scopes title-size peers to vertically separated cards at different scales', async () => {
  const video = createVideo();
  const words = [
    { text: 'Lightning', confidence: 98, bbox: { x0: 100, y0: 100, x1: 205, y1: 124 } },
    { text: 'Bolt', confidence: 99, bbox: { x0: 220, y0: 100, x1: 265, y1: 124 } },
    { text: 'Chris', confidence: 99, bbox: { x0: 100, y0: 850, x1: 137, y1: 860 } },
    { text: 'Rahn', confidence: 99, bbox: { x0: 146, y0: 850, x1: 175, y1: 860 } },
    { text: 'Counterspell', confidence: 99, bbox: { x0: 105, y0: 1000, x1: 270, y1: 1018 } },
    { text: 'Mark', confidence: 99, bbox: { x0: 100, y0: 1700, x1: 132, y1: 1710 } },
    { text: 'Tedin', confidence: 99, bbox: { x0: 141, y0: 1700, x1: 175, y1: 1710 } }
  ];
  const media = createMedia(video, async () => ({
    data: { text: 'Lightning Bolt\nChris Rahn\nCounterspell\nMark Tedin', confidence: 98, words }
  }));

  const result = await media.recognizeDetailed('data:image/jpeg;base64,AA==');
  const segment = text => result.segments.find(candidate => candidate.text === text);

  assert.equal(segment('Lightning Bolt').height, 24);
  assert.equal(segment('Lightning Bolt').isLikelyTitleRow, true);
  assert.equal(segment('Counterspell').height, 18);
  assert.equal(segment('Counterspell').isLikelyTitleRow, true);
  assert.equal(segment('Chris Rahn').isLikelyTitleRow, false);
  assert.equal(segment('Mark Tedin').isLikelyTitleRow, false);
});

test('cancelling while metadata is loading stops the scan without capturing a frame', async () => {
  const video = createVideo();
  const media = createMedia(video);
  const scan = media.scanVideo('video-preview');

  await Promise.resolve();
  media.cancelVideoScan();
  const result = await scan;

  assert.equal(result.frames.length, 0);
  assert.equal(result.cancelled, true);
  assert.equal(result.sampledFrames, 0);
  assert.equal(video.listenerCount('loadedmetadata'), 0);
  assert.equal(video.listenerCount('durationchange'), 0);
  assert.equal(video.listenerCount('abort'), 0);
});

test('cancelling during OCR discards the in-flight frame and emits no progress', async () => {
  const video = createVideo();
  video.duration = 0.05;
  video.readyState = 2;
  let entered, release;
  const started = new Promise(resolve => { entered = resolve; });
  const media = createMedia(video, () => {
    entered();
    return new Promise(resolve => { release = resolve; });
  });
  let updates = 0;
  const scan = media.scanVideo('video-preview', {
    invokeMethodAsync: async () => { updates++; }
  }, 1);
  await started;
  media.cancelVideoScan();
  release({ data: { text: 'Avacyn' } });
  const result = await scan;
  assert.equal(result.cancelled, true);
  assert.equal(result.frames.length, 0);
  assert.equal(updates, 0);
});

test('cancelling after a prior sample preserves frames when in-flight OCR rejects', async () => {
  const video = createVideo();
  video.duration = 1.6;
  video.readyState = 2;
  let entered, rejectOcr;
  const started = new Promise(resolve => { entered = resolve; });
  let calls = 0;
  const media = createMedia(video, async () => {
    calls++;
    if (calls === 1) return { data: { text: 'Avacyn' } };
    entered();
    return new Promise((_, reject) => { rejectOcr = reject; });
  });
  const updates = [];
  const scan = media.scanVideo('video-preview', {
    invokeMethodAsync: async (_, __, completed) => { updates.push(completed); }
  }, 1);
  await started;
  media.cancelVideoScan();
  rejectOcr(new Error('OCR worker stopped'));
  const result = await scan;

  assert.equal(result.cancelled, true);
  assert.equal(result.sampledFrames, 3);
  assert.equal(result.frames.length, 1);
  assert.equal(result.frames[0].text, 'Avacyn');
  assert.deepEqual(updates, [1]);
});

test('active video scan still reports OCR failures', async () => {
  const video = createVideo();
  video.duration = 0.05;
  video.readyState = 2;
  const failure = new Error('OCR worker failed');
  const media = createMedia(video, async () => { throw failure; });

  await assert.rejects(media.scanVideo('video-preview'), error => error === failure);
});

test('committed synthetic iOS MOV fixture matches deterministic ftypqt H.264 generator and stays tiny', () => {
  const generated = buildPlayableMov(1.5, 15, { portrait: true });
  assert.ok(committedMovFixture.byteLength < 4096, 'synthetic fixture must remain privacy-safe and tiny');
  assert.equal(Buffer.from(committedMovFixture.subarray(4, 12)).toString('ascii'), 'ftypqt  ');
  assert.deepEqual(new Uint8Array(committedMovFixture), generated);
});

test('prepareVideo accepts iOS uppercase .MOV with blank MIME type, preserves QuickTime MIME on blob, and rejects empty files', () => {
  const video = createVideo();
  const sliced = [];
  const picker = {
    files: [{
      name: '20261107_031908000_iOS.MOV',
      type: '',
      size: committedMovFixture.byteLength,
      slice(start, end, type) {
        sliced.push({ start, end, type });
        return { name: '20261107_031908000_iOS.MOV', type, size: end - start };
      },
      arrayBuffer: async () => committedMovFixture.buffer.slice(committedMovFixture.byteOffset, committedMovFixture.byteOffset + committedMovFixture.byteLength)
    }]
  };
  const media = createMedia(video, undefined, { elements: [['card-media-picker', picker]], mockUrl: true });

  const blobUrl = media.prepareVideo('card-media-picker');
  assert.match(blobUrl, /^blob:mock-1-20261107_031908000_iOS\.MOV$/);
  assert.deepEqual(sliced, [{ start: 0, end: committedMovFixture.byteLength, type: 'video/quicktime' }]);

  picker.files = [{ name: 'empty_iOS.MOV', type: 'video/quicktime', size: 0 }];
  assert.throws(() => media.prepareVideo('card-media-picker'), /\[VIDEO_EMPTY\]/);
});

test('iOS HAVE_METADATA video primes first frame via muted play/pause, releases canvases, and preserves portrait ratio', async () => {
  const video = createVideo();
  video.duration = 0.05;
  video.readyState = 1;
  video.preload = 'metadata';
  video.videoWidth = 1080;
  video.videoHeight = 1920;
  let playCalls = 0;
  let pauseCalls = 0;
  video.pause = () => { pauseCalls++; };
  video.play = () => {
    playCalls++;
    queueMicrotask(() => {
      video.readyState = 2;
      video.dispatch('loadeddata');
    });
    return Promise.resolve();
  };
  const media = createMedia(video, async () => ({ data: { text: 'Lightning Bolt\n{R}', confidence: 64.2 } }), {
    getImageData: (x, y) => ({ data: new Uint8ClampedArray([x % 255, y % 255, 80, 255]) })
  });

  const result = await media.scanVideo('video-preview');
  assert.equal(playCalls, 1, 'muted play() primes iOS WebKit decoder at t=0 when readyState is HAVE_METADATA');
  assert.ok(pauseCalls >= 2, 'video is paused after priming and on completion');
  assert.equal(video.muted, true);
  assert.equal(video.playsInline, true);
  assert.equal(video.preload, 'auto');
  assert.equal(result.cancelled, false);
  assert.equal(result.uniformFrames, 0);
  assert.equal(result.frames.length, 1);
  assert.equal(result.frames[0].ocrConfidence, 64.2);
  assert.deepEqual(media.__debug.canvasDimensionsAtDraw[0], { width: 900, height: 1600 });
  assert.ok(media.__debug.createdCanvases.every(c => c.width === 0 && c.height === 0), 'temporary canvases are released for iOS Safari memory safety');
});

test('scanVideo calls video.load() when iOS Safari starts in NETWORK_EMPTY and reports uniform frames', async () => {
  const video = createVideo();
  video.src = 'blob:local-mov';
  video.networkState = 0;
  video.readyState = 0;
  let loadCalls = 0;
  video.load = () => {
    loadCalls++;
    queueMicrotask(() => {
      video.duration = 0.05;
      video.readyState = 2;
      video.dispatch('loadeddata');
    });
  };
  const media = createMedia(video, async () => ({ data: { text: '', confidence: 0 } }), {
    getImageData: () => ({ data: new Uint8ClampedArray([16, 16, 16, 255]) })
  });

  const result = await media.scanVideo('video-preview');
  assert.equal(loadCalls, 1);
  assert.equal(result.frames.length, 1);
  assert.equal(result.uniformFrames, 1);
});

test('cancelling during a stalled seek aborts immediately and cleans up video listeners', async () => {
  const video = createVideo();
  video.duration = 2.0;
  video.readyState = 1;
  Object.defineProperty(video, 'currentTime', {
    get() { return 0; },
    set() { /* simulate iOS seek stall where seeked never fires */ }
  });
  const media = createMedia(video);
  const scan = media.scanVideo('video-preview');

  await new Promise(resolve => setTimeout(resolve, 10));
  media.cancelVideoScan();
  const result = await scan;

  assert.equal(result.cancelled, true);
  assert.equal(result.frames.length, 0);
  assert.equal(video.listenerCount('seeked'), 0);
  assert.equal(video.listenerCount('loadeddata'), 0);
  assert.equal(video.listenerCount('canplay'), 0);
  assert.equal(video.listenerCount('error'), 0);
});

test('zero-dimension HEVC .MOV and MediaError reject immediately with actionable codec code', async () => {
  const hevcBytes = buildUnplayableHevcMov(1.5);
  const video = createVideo();
  video.duration = 1.5;
  video.readyState = 2;
  video.videoWidth = 0;
  video.videoHeight = 0;
  const picker = {
    files: [{
      name: '20261107_031908000_iOS.MOV',
      type: 'video/quicktime',
      size: hevcBytes.byteLength,
      arrayBuffer: async () => hevcBytes.buffer.slice(hevcBytes.byteOffset, hevcBytes.byteOffset + hevcBytes.byteLength)
    }]
  };
  const media = createMedia(video, undefined, { elements: [['card-media-picker', picker]], mockUrl: true });
  media.prepareVideo('card-media-picker');

  await assert.rejects(
    media.scanVideo('video-preview'),
    /\[VIDEO_CODEC_UNSUPPORTED\].*HEVC/i
  );

  // Audio-only / zero-dimension non-HEVC clip reports VIDEO_NO_VISUAL_TRACK.
  picker.files = [{
    name: 'audio-only.mp4',
    type: 'video/mp4',
    size: 16,
    arrayBuffer: async () => new Uint8Array(16).buffer
  }];
  media.prepareVideo('card-media-picker');
  await assert.rejects(
    media.scanVideo('video-preview'),
    /\[VIDEO_NO_VISUAL_TRACK\]/
  );
  assert.throws(() => media.captureFrame('video-preview'), /\[VIDEO_NO_VISUAL_TRACK\]/);

  // Immediate MediaError rejects without waiting for timeout.
  video.readyState = 0;
  video.error = { code: 4 };
  await assert.rejects(media.scanVideo('video-preview'), /\[VIDEO_CODEC_UNSUPPORTED\]/);
});

test('video.load() from NETWORK_IDLE ignores expected replacement abort while subsequent abort still fails', async () => {
  const video = createVideo();
  video.src = 'blob:local-mov';
  video.networkState = 1; // NETWORK_IDLE
  video.readyState = 0;
  let loadCalls = 0;
  video.load = () => {
    loadCalls++;
    queueMicrotask(() => {
      // Spec-compliant queued abort from the superseded idle load, followed by new metadata/data.
      video.dispatch('abort');
      video.duration = 0.05;
      video.readyState = 2;
      video.dispatch('loadedmetadata');
      video.dispatch('loadeddata');
    });
  };
  const media = createMedia(video, async () => ({ data: { text: 'Island', confidence: 92 } }));

  const result = await media.scanVideo('video-preview');
  assert.equal(loadCalls, 1);
  assert.equal(result.cancelled, false);
  assert.equal(result.frames.length, 1);
  assert.equal(result.frames[0].text, 'Island');
  assert.equal(video.listenerCount('abort'), 0);

  // A second abort after the expected load-kick abort still rejects cleanly.
  const failingVideo = createVideo();
  failingVideo.src = 'blob:local-mov';
  failingVideo.networkState = 1;
  failingVideo.readyState = 0;
  failingVideo.load = () => {
    queueMicrotask(() => {
      failingVideo.dispatch('abort');
      failingVideo.dispatch('abort');
    });
  };
  const failingMedia = createMedia(failingVideo);
  await assert.rejects(failingMedia.scanVideo('video-preview'), /\[VIDEO_CODEC_UNSUPPORTED\]/);
  assert.equal(failingVideo.listenerCount('abort'), 0);
});

test('cancelling while awaiting async codec inspection returns cancelled instead of throwing', async () => {
  const hevcBytes = buildUnplayableHevcMov(1.5);
  const makeDeferredFile = () => {
    let entered, release;
    const started = new Promise(resolve => { entered = resolve; });
    const file = {
      name: '20261107_031908000_iOS.MOV',
      type: 'video/quicktime',
      size: hevcBytes.byteLength,
      arrayBuffer: () => {
        entered();
        return new Promise(resolve => { release = resolve; });
      }
    };
    return { file, started, release: () => release(hevcBytes.buffer.slice(hevcBytes.byteOffset, hevcBytes.byteOffset + hevcBytes.byteLength)) };
  };

  // Case 1: catch-block async codec probe cancelled mid-flight after MediaError.
  const video1 = createVideo();
  video1.readyState = 0;
  video1.error = { code: 4 };
  const deferred1 = makeDeferredFile();
  const picker1 = { files: [deferred1.file] };
  const media1 = createMedia(video1, undefined, { elements: [['card-media-picker', picker1]], mockUrl: true });
  media1.prepareVideo('card-media-picker');

  const scan1 = media1.scanVideo('video-preview');
  await deferred1.started;
  media1.cancelVideoScan();
  deferred1.release();
  const res1 = await scan1;
  assert.equal(res1.cancelled, true);
  assert.equal(res1.frames.length, 0);

  // Case 2: zero-dimension async codec probe cancelled mid-flight.
  const video2 = createVideo();
  video2.duration = 1.5;
  video2.readyState = 2;
  video2.videoWidth = 0;
  video2.videoHeight = 0;
  const deferred2 = makeDeferredFile();
  const picker2 = { files: [deferred2.file] };
  const media2 = createMedia(video2, undefined, { elements: [['card-media-picker', picker2]], mockUrl: true });
  media2.prepareVideo('card-media-picker');

  const scan2 = media2.scanVideo('video-preview');
  await deferred2.started;
  media2.cancelVideoScan();
  deferred2.release();
  const res2 = await scan2;
  assert.equal(res2.cancelled, true);
  assert.equal(res2.frames.length, 0);
});
