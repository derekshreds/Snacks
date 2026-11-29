// Minimal fragmented-MP4 builders for player tests: an init segment (moov with one video and one audio
// track + mvex/trex) and a media segment (moof with a video traf: tfhd, tfdt, trun + mdat).

const u32 = (value) => [(value >>> 24) & 255, (value >>> 16) & 255, (value >>> 8) & 255, value & 255];
const u64 = (value) => [...u32(Math.floor(value / 2 ** 32)), ...u32(value >>> 0)];
const fourcc = (type) => [...type].map((c) => c.charCodeAt(0));

export function box(type, ...payload) {
  const body = payload.flat(Infinity);
  return [...u32(8 + body.length), ...fourcc(type), ...body];
}
const full = (type, version, flags, ...payload) => box(type, [version, (flags >>> 16) & 255, (flags >>> 8) & 255, flags & 255], ...payload);

function trak({ trackId, handler, timescale, version = 0 }) {
  const tkhd = version === 1
    ? full('tkhd', 1, 3, u64(0), u64(0), u32(trackId), u32(0), u64(0), new Array(60).fill(0))
    : full('tkhd', 0, 3, u32(0), u32(0), u32(trackId), u32(0), u32(0), new Array(60).fill(0));
  const mdhd = version === 1
    ? full('mdhd', 1, 0, u64(0), u64(0), u32(timescale), u64(0), u32(0))
    : full('mdhd', 0, 0, u32(0), u32(0), u32(timescale), u32(0), u32(0));
  const hdlr = full('hdlr', 0, 0, u32(0), fourcc(handler), u32(0), u32(0), u32(0), [0]);
  return box('trak', tkhd, box('mdia', mdhd, hdlr));
}

/** Init segment: audio track 1 (48 kHz) first, video track `videoId` second (realistic order is irrelevant). */
export function initSegment({ videoId = 2, timescale = 90000, defaultDuration = 0, version = 0 } = {}) {
  const trex = (id, duration) => full('trex', 0, 0, u32(id), u32(1), u32(duration), u32(0), u32(0));
  return new Uint8Array([
    ...box('ftyp', fourcc('isom'), u32(512)),
    ...box('moov', trak({ trackId: 1, handler: 'soun', timescale: 48000, version }), trak({ trackId: videoId, handler: 'vide', timescale, version }),
      box('mvex', trex(1, 1024), trex(videoId, defaultDuration))),
  ]);
}

/**
 * Media segment with one video traf. samples: [{ duration, size, cto? }]. trunVersion 1 writes signed
 * composition offsets. `defaults` moves the duration into tfhd (default_sample_duration) when every
 * sample shares it.
 */
export function mediaSegment({ videoId = 2, baseTime, samples, trunVersion = 0, tfdtVersion = 1, defaults = false }) {
  const withCto = samples.some((sample) => sample.cto);
  const perSampleDuration = !defaults;
  let flags = 0x1 | 0x200 | (perSampleDuration ? 0x100 : 0) | (withCto ? 0x800 : 0);
  const entries = samples.map((sample) => [
    perSampleDuration ? u32(sample.duration) : [],
    u32(sample.size),
    withCto ? u32((sample.cto ?? 0) >>> 0) : [],
  ]);
  const tfhd = defaults ? full('tfhd', 0, 0x20000 | 0x8, u32(videoId), u32(samples[0].duration)) : full('tfhd', 0, 0x20000, u32(videoId));
  const tfdt = tfdtVersion === 1 ? full('tfdt', 1, 0, u64(baseTime)) : full('tfdt', 0, 0, u32(baseTime));
  const trun = full('trun', trunVersion, flags, u32(samples.length), u32(0), entries);
  const audioTraf = box('traf', full('tfhd', 0, 0x20000, u32(1)), full('tfdt', 1, 0, u64(baseTime)), full('trun', 0, 0x301, u32(1), u32(0), u32(1024), u32(10)));
  return new Uint8Array([
    ...box('moof', full('mfhd', 0, 0, u32(1)), audioTraf, box('traf', tfhd, tfdt, trun)),
    ...box('mdat', new Array(16).fill(0)),
  ]);
}
