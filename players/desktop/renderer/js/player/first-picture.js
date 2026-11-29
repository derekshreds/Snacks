// First real picture of an HLS session's segment 0. DOM-free, unit-tested.
//
// A file whose video starts after t = 0 reaches the player in one of two shapes:
//   - lead ≤ ~1.5 s: segment 0's video simply starts late; hls.js would show frame 0 at t = 0 for a moment,
//     then jump the hole;
//   - longer leads: segment 0 opens with held samples from t = 0 — filler copies of the first keyframe, or (an
//     open-GOP copy) the first picture stretched over the lead — so playback from 0 shows a still for the whole
//     lead, and Chromium then drops frames while it catches up.
// Either way, starting at the first real picture is what Direct Play shows. firstPictureTime() reads the video
// track's sample table from the init segment (timescale, defaults) and segment 0's first moof (tfdt, trun) and
// returns that time in media seconds; the engine adds hls.js's timestamp offset to get currentTime.

const HELD_FACTOR = 1.5; // a sample this many times longer than the segment's median frame duration is "held"

function box(view, offset, end) {
  if (offset + 8 > end) return null;
  let size = view.getUint32(offset);
  const type = String.fromCharCode(view.getUint8(offset + 4), view.getUint8(offset + 5), view.getUint8(offset + 6), view.getUint8(offset + 7));
  let header = 8;
  if (size === 1) {
    if (offset + 16 > end) return null;
    size = Number(view.getBigUint64(offset + 8));
    header = 16;
  } else if (size === 0) {
    size = end - offset;
  }
  if (size < header || offset + size > end) return null;
  return { type, start: offset + header, end: offset + size };
}

function* children(view, start, end) {
  let offset = start;
  for (;;) {
    const next = box(view, offset, end);
    if (!next) return;
    yield next;
    offset = next.end;
  }
}

function child(view, parent, type) {
  for (const entry of children(view, parent.start, parent.end)) if (entry.type === type) return entry;
  return null;
}

const viewOf = (bytes) => new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);

/** Video track facts from an init segment: { trackId, timescale, defaultDuration, defaultSize } or null. */
export function videoTrackInfo(init) {
  if (!(init instanceof Uint8Array) || init.byteLength < 16) return null;
  const view = viewOf(init);
  const moov = [...children(view, 0, init.byteLength)].find((entry) => entry.type === 'moov');
  if (!moov) return null;
  let track = null;
  for (const trak of children(view, moov.start, moov.end)) {
    if (trak.type !== 'trak') continue;
    const mdia = child(view, trak, 'mdia');
    const hdlr = mdia && child(view, mdia, 'hdlr');
    if (!hdlr || hdlr.start + 12 > hdlr.end) continue;
    const handler = String.fromCharCode(...init.subarray(hdlr.start + 8, hdlr.start + 12));
    if (handler !== 'vide') continue;
    const tkhd = child(view, trak, 'tkhd');
    const mdhd = child(view, mdia, 'mdhd');
    if (!tkhd || !mdhd) return null;
    const trackId = view.getUint8(tkhd.start) === 1 ? view.getUint32(tkhd.start + 20) : view.getUint32(tkhd.start + 12);
    const timescale = view.getUint8(mdhd.start) === 1 ? view.getUint32(mdhd.start + 20) : view.getUint32(mdhd.start + 12);
    track = { trackId, timescale, defaultDuration: 0, defaultSize: 0 };
    break;
  }
  if (!track || !track.timescale) return null;
  const mvex = child(view, moov, 'mvex');
  for (const trex of mvex ? children(view, mvex.start, mvex.end) : []) {
    if (trex.type !== 'trex' || trex.start + 24 > trex.end || view.getUint32(trex.start + 4) !== track.trackId) continue;
    track.defaultDuration = view.getUint32(trex.start + 12);
    track.defaultSize = view.getUint32(trex.start + 16);
  }
  return track;
}

/** The video samples of a segment's first moof: { baseTime, samples: [{ dts, pts, duration, size }] } or null. */
export function videoSamples(segment, track) {
  if (!(segment instanceof Uint8Array) || !track) return null;
  const view = viewOf(segment);
  const moof = [...children(view, 0, segment.byteLength)].find((entry) => entry.type === 'moof');
  if (!moof) return null;
  for (const traf of children(view, moof.start, moof.end)) {
    if (traf.type !== 'traf') continue;
    const tfhd = child(view, traf, 'tfhd');
    if (!tfhd || view.getUint32(tfhd.start + 4) !== track.trackId) continue;
    const tfhdFlags = view.getUint32(tfhd.start) & 0xffffff;
    let cursor = tfhd.start + 8;
    if (tfhdFlags & 0x1) cursor += 8; // base_data_offset
    if (tfhdFlags & 0x2) cursor += 4; // sample_description_index
    let defaultDuration = track.defaultDuration;
    let defaultSize = track.defaultSize;
    if (tfhdFlags & 0x8) { defaultDuration = view.getUint32(cursor); cursor += 4; }
    if (tfhdFlags & 0x10) { defaultSize = view.getUint32(cursor); cursor += 4; }
    const tfdt = child(view, traf, 'tfdt');
    if (!tfdt) return null;
    const baseTime = view.getUint8(tfdt.start) === 1 ? Number(view.getBigUint64(tfdt.start + 4)) : view.getUint32(tfdt.start + 4);
    const samples = [];
    let dts = baseTime;
    for (const trun of children(view, traf.start, traf.end)) {
      if (trun.type !== 'trun') continue;
      const version = view.getUint8(trun.start);
      const flags = view.getUint32(trun.start) & 0xffffff;
      const count = view.getUint32(trun.start + 4);
      let at = trun.start + 8;
      if (flags & 0x1) at += 4; // data_offset
      if (flags & 0x4) at += 4; // first_sample_flags
      const stride = ((flags & 0x100) ? 4 : 0) + ((flags & 0x200) ? 4 : 0) + ((flags & 0x400) ? 4 : 0) + ((flags & 0x800) ? 4 : 0);
      if (at + count * stride > trun.end) return null;
      for (let i = 0; i < count; i += 1) {
        let duration = defaultDuration;
        let size = defaultSize;
        let offset = 0;
        if (flags & 0x100) { duration = view.getUint32(at); at += 4; }
        if (flags & 0x200) { size = view.getUint32(at); at += 4; }
        if (flags & 0x400) at += 4;
        if (flags & 0x800) { offset = version === 1 ? view.getInt32(at) : view.getUint32(at); at += 4; }
        samples.push({ dts, pts: dts + offset, duration, size });
        dts += duration;
      }
    }
    return samples.length ? { baseTime, samples } : null;
  }
  return null;
}

/**
 * Media time (seconds, the segment's own clock) of the first picture worth showing in segment 0, or null when
 * the segment can't be read. Held samples at the start (filler copies — same size as the first real keyframe —
 * or one stretched first picture) are skipped: a filler run starts at the first real picture; a stretched first
 * picture keeps one frame of it on screen.
 */
export function firstPictureTime(init, segment) {
  const track = videoTrackInfo(init);
  const table = track && videoSamples(segment, track);
  if (!table) return null;
  const { samples } = table;
  const durations = samples.map((sample) => sample.duration).filter((value) => value > 0).sort((a, b) => a - b);
  const median = durations.length ? durations[Math.floor(durations.length / 2)] : 0;
  let held = 0;
  if (median > 0) while (held < samples.length - 1 && samples[held].duration > median * HELD_FACTOR) held += 1;
  const rest = samples.slice(held);
  const earliest = Math.min(...rest.map((sample) => sample.pts));
  let time = earliest;
  if (held > 0) {
    const filler = samples.slice(0, held).every((sample) => sample.size === rest[0].size);
    if (!filler) time = Math.max(samples[0].pts, earliest - median);
  }
  return time / track.timescale;
}
