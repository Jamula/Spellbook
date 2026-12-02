import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import vm from 'node:vm';

const mediaScript = await readFile(new URL('../Spellbook/wwwroot/js/media.js', import.meta.url), 'utf8');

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

function createMedia(video, recognize = async () => ({ data: { text: '' } })) {
  const canvas = {
    width: 0,
    height: 0,
    getContext: () => ({ drawImage() {}, getImageData: () => ({ data: new Uint8ClampedArray(0) }) }),
    toDataURL: () => 'data:image/jpeg;base64,AA=='
  };
  const window = {
    addEventListener() {},
    Tesseract: { createWorker: async () => ({ recognize }) }
  };
  const sandbox = {
    window,
    document: {
      getElementById: id => id === 'video-preview' ? video : null,
      createElement: name => name === 'canvas' ? canvas : null
    },
    Image: class {
      set src(_) { this.onerror?.(); }
    },
    URL,
    AbortController,
    setTimeout,
    clearTimeout,
    console
  };
  vm.runInNewContext(mediaScript, sandbox, { filename: 'media.js' });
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
