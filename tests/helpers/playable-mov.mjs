// Deterministic, privacy-safe synthetic QuickTime (.MOV) builders for regression testing.
// Generates tiny (~1.3 KiB) H.264 QuickTime (.MOV) clips with optional iPhone portrait
// rotation metadata, plus an unplayable HEVC (.MOV) clip for codec-error testing.

function box(type, ...parts) {
  const total = 8 + parts.reduce((sum, p) => sum + p.length, 0);
  const out = new Uint8Array(total);
  new DataView(out.buffer).setUint32(0, total, false);
  for (let i = 0; i < 4; i++) out[4 + i] = type.charCodeAt(i);
  let off = 8;
  for (const p of parts) {
    out.set(p, off);
    off += p.length;
  }
  return out;
}

function fullBox(type, version, flags, ...parts) {
  return box(
    type,
    Uint8Array.from([version, (flags >>> 16) & 0xff, (flags >>> 8) & 0xff, flags & 0xff]),
    ...parts
  );
}

function u32(...vals) {
  const out = new Uint8Array(vals.length * 4);
  const view = new DataView(out.buffer);
  vals.forEach((n, i) => view.setUint32(i * 4, n >>> 0, false));
  return out;
}

function u16(...vals) {
  const out = new Uint8Array(vals.length * 2);
  const view = new DataView(out.buffer);
  vals.forEach((n, i) => view.setUint16(i * 2, n & 0xffff, false));
  return out;
}

function ascii(str) {
  return Uint8Array.from([...str].map(c => c.charCodeAt(0)));
}

const IDENTITY_MATRIX = u32(0x00010000, 0, 0, 0, 0x00010000, 0, 0, 0, 0x40000000);
// 90-degree clockwise rotation matrix matching portrait iPhone .MOV tkhd metadata.
const PORTRAIT_90_MATRIX = u32(0, 0x00010000, 0, 0xffff0000, 0, 0, 0x00400000, 0, 0x40000000);

// Minimal synthetic 64x64 solid-color H.264 Constrained Baseline avcC + IDR keyframe sample.
const AVC_CONFIG = Buffer.from('AULQC//hABBnQtALjGhCSagIaAg8IhGoAQAEaM48gA==', 'base64');
const AVC_SAMPLE = Buffer.from('AAAAIGW4AAQJ///4IooAAgD+OAAxwAD8nJydddddddddddde', 'base64');

export function buildPlayableMov(durationSeconds = 1.5, frameCount = 15, { portrait = true } = {}) {
  const mdatPayload = new Uint8Array(AVC_SAMPLE.length * frameCount);
  for (let i = 0; i < frameCount; i++) mdatPayload.set(AVC_SAMPLE, i * AVC_SAMPLE.length);

  const timescale = 1000;
  const frameDelta = Math.round((durationSeconds * timescale) / frameCount);
  const dur = frameDelta * frameCount;
  const ftyp = box('ftyp', ascii('qt  '), u32(0x20050300), ascii('qt  '));
  const mvhd = fullBox(
    'mvhd', 0, 0,
    u32(0, 0, timescale, dur, 0x00010000),
    u16(0x0100, 0),
    u32(0, 0),
    IDENTITY_MATRIX,
    u32(0, 0, 0, 0, 0, 0, 2)
  );
  const tkhd = fullBox(
    'tkhd', 0, 3,
    u32(0, 0, 1, 0, dur, 0, 0),
    u16(0, 0, 0, 0),
    portrait ? PORTRAIT_90_MATRIX : IDENTITY_MATRIX,
    u32(64 << 16, 64 << 16)
  );
  const mdhd = fullBox('mdhd', 0, 0, u32(0, 0, timescale, dur), u16(0x55c4, 0));
  const hdlr = fullBox('hdlr', 0, 0, ascii('mhlr'), ascii('vide'), u32(0, 0, 0), ascii('VideoHandler\0'));
  const vmhd = fullBox('vmhd', 0, 1, u16(0, 0, 0, 0));
  const dinf = box('dinf', fullBox('dref', 0, 0, u32(1), fullBox('url ', 0, 1)));
  const avcC = box('avcC', AVC_CONFIG);
  const avc1 = box(
    'avc1',
    new Uint8Array(6), u16(1),
    u16(0, 0), u32(0, 0, 0),
    u16(64, 64),
    u32(0x00480000, 0x00480000, 0),
    u16(1),
    new Uint8Array(32),
    u16(0x0018, 0xffff),
    avcC
  );
  const stsd = fullBox('stsd', 0, 0, u32(1), avc1);
  const stts = fullBox('stts', 0, 0, u32(1, frameCount, frameDelta));
  const stss = fullBox('stss', 0, 0, u32(frameCount, ...Array.from({ length: frameCount }, (_, i) => i + 1)));
  const stsc = fullBox('stsc', 0, 0, u32(1, 1, frameCount, 1));
  const stsz = fullBox('stsz', 0, 0, u32(AVC_SAMPLE.length, frameCount));
  const makeMoov = off => box(
    'moov',
    mvhd,
    box('trak', tkhd, box('mdia', mdhd, hdlr, box('minf', vmhd, dinf, box('stbl', stsd, stts, stss, stsc, stsz, fullBox('stco', 0, 0, u32(1, off))))))
  );
  const moov = makeMoov(ftyp.length + makeMoov(0).length + 8);
  const mdat = box('mdat', mdatPayload);
  const file = new Uint8Array(ftyp.length + moov.length + mdat.length);
  file.set(ftyp, 0);
  file.set(moov, ftyp.length);
  file.set(mdat, ftyp.length + moov.length);
  return file;
}

export function buildUnplayableHevcMov(durationSeconds = 1.5) {
  const timescale = 1000;
  const dur = Math.round(durationSeconds * timescale);
  const ftyp = box('ftyp', ascii('qt  '), u32(0x20050300), ascii('qt  '));
  const mvhd = fullBox(
    'mvhd', 0, 0,
    u32(0, 0, timescale, dur, 0x00010000),
    u16(0x0100, 0),
    u32(0, 0),
    IDENTITY_MATRIX,
    u32(0, 0, 0, 0, 0, 0, 2)
  );
  const tkhd = fullBox(
    'tkhd', 0, 3,
    u32(0, 0, 1, 0, dur, 0, 0),
    u16(0, 0, 0, 0),
    PORTRAIT_90_MATRIX,
    u32(64 << 16, 64 << 16)
  );
  const mdhd = fullBox('mdhd', 0, 0, u32(0, 0, timescale, dur), u16(0x55c4, 0));
  const hdlr = fullBox('hdlr', 0, 0, ascii('mhlr'), ascii('vide'), u32(0, 0, 0), ascii('VideoHandler\0'));
  const vmhd = fullBox('vmhd', 0, 1, u16(0, 0, 0, 0));
  const dinf = box('dinf', fullBox('dref', 0, 0, u32(1), fullBox('url ', 0, 1)));
  // Synthetic invalid HEVC (hvc1) track header + empty hvcC so decoders reject it cleanly.
  const hvcC = box('hvcC', new Uint8Array(23));
  const hvc1 = box(
    'hvc1',
    new Uint8Array(6), u16(1),
    u16(0, 0), u32(0, 0, 0),
    u16(64, 64),
    u32(0x00480000, 0x00480000, 0),
    u16(1),
    new Uint8Array(32),
    u16(0x0018, 0xffff),
    hvcC
  );
  const sample = new Uint8Array(16);
  const stsd = fullBox('stsd', 0, 0, u32(1), hvc1);
  const stts = fullBox('stts', 0, 0, u32(1, 1, dur));
  const stsc = fullBox('stsc', 0, 0, u32(1, 1, 1, 1));
  const stsz = fullBox('stsz', 0, 0, u32(sample.length, 1));
  const makeMoov = off => box(
    'moov',
    mvhd,
    box('trak', tkhd, box('mdia', mdhd, hdlr, box('minf', vmhd, dinf, box('stbl', stsd, stts, stsc, stsz, fullBox('stco', 0, 0, u32(1, off))))))
  );
  const moov = makeMoov(ftyp.length + makeMoov(0).length + 8);
  const mdat = box('mdat', sample);
  const file = new Uint8Array(ftyp.length + moov.length + mdat.length);
  file.set(ftyp, 0);
  file.set(moov, ftyp.length);
  file.set(mdat, ftyp.length + moov.length);
  return file;
}
