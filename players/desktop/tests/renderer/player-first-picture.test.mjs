// First real picture of segment 0: held samples at the start of an HLS session's first
// segment (filler copies of the first keyframe, or a stretched first picture) are skipped.
import test from 'node:test';
import assert from 'node:assert/strict';
import { firstPictureTime, videoTrackInfo, videoSamples } from '../../renderer/js/player/first-picture.js';
import { initSegment, mediaSegment } from './fixtures/fmp4.mjs';

const OFFSET = 10 * 90000; // the server's media time = t + 10 s
const frames = (count, { duration = 3754, size = 900 } = {}) => Array.from({ length: count }, () => ({ duration, size }));

test('track info: the video track of the init segment (timescale, trex defaults), v0 and v1 boxes', () => {
  assert.deepEqual(videoTrackInfo(initSegment({ videoId: 2, timescale: 90000, defaultDuration: 3003 })), { trackId: 2, timescale: 90000, defaultDuration: 3003, defaultSize: 0 });
  assert.equal(videoTrackInfo(initSegment({ videoId: 7, timescale: 24000, version: 1 })).timescale, 24000);
  assert.equal(videoTrackInfo(new Uint8Array(4)), null);
  assert.equal(videoTrackInfo(null), null);
});

test('no lead: the first picture is the segment start (nothing to skip)', () => {
  const init = initSegment();
  const segment = mediaSegment({ baseTime: OFFSET, samples: frames(48) });
  assert.equal(firstPictureTime(init, segment), 10);
});

test('a late start without filler (lead ≤ 1.5 s): the first picture is where the video begins', () => {
  const segment = mediaSegment({ baseTime: OFFSET + 124800, samples: frames(40, { duration: 3000 }) });
  assert.equal(firstPictureTime(initSegment(), segment), 10 + 124800 / 90000);
});

test('filler run (lead > 1.5 s): copies of the first keyframe are skipped, playback starts on the real one', () => {
  const lead = 2.5 * 90000;
  const samples = [{ duration: lead, size: 41000 }, { duration: 3754, size: 41000 }, ...frames(30)];
  const segment = mediaSegment({ baseTime: OFFSET, samples });
  assert.equal(firstPictureTime(initSegment(), segment), 12.5);
  // Long leads are split over several filler samples (each ≤ int32 ticks).
  const split = mediaSegment({ baseTime: OFFSET, samples: [{ duration: lead / 2, size: 41000 }, { duration: lead / 2, size: 41000 }, { duration: 3754, size: 41000 }, ...frames(30)] });
  assert.equal(firstPictureTime(initSegment(), split), 12.5);
});

test('stretched first picture (open-GOP copy): one frame of it stays on screen', () => {
  const lead = 2.5 * 90000;
  const samples = [{ duration: lead + 3754, size: 41000 }, { duration: 3754, size: 700 }, ...frames(30, { size: 650 })];
  const segment = mediaSegment({ baseTime: OFFSET, samples });
  assert.equal(firstPictureTime(initSegment(), segment), (OFFSET + lead) / 90000);
});

test('composition offsets: the earliest presented picture counts (B-frames, signed v1 offsets)', () => {
  const samples = [{ duration: 3003, size: 9000, cto: 6006 }, { duration: 3003, size: 400, cto: 12012 }, { duration: 3003, size: 300, cto: 0 }, ...frames(20, { duration: 3003 })];
  // dts 0/3003/6006 + cto 6006/12012/0 → presented at 6006, 15015, 6006: the first picture shows at 6006.
  assert.equal(firstPictureTime(initSegment(), mediaSegment({ baseTime: OFFSET, samples })), (OFFSET + 6006) / 90000);
  const signed = [{ duration: 3003, size: 9000, cto: -3003 }, ...frames(20, { duration: 3003 })];
  assert.equal(firstPictureTime(initSegment(), mediaSegment({ baseTime: OFFSET + 3003, samples: signed, trunVersion: 1 })), 10);
});

test('default durations from tfhd/trex and 32-bit tfdt are read', () => {
  const segment = mediaSegment({ baseTime: OFFSET, samples: frames(10, { duration: 3000 }), defaults: true, tfdtVersion: 0 });
  const table = videoSamples(segment, videoTrackInfo(initSegment()));
  assert.equal(table.samples.length, 10);
  assert.equal(table.samples[1].dts, OFFSET + 3000);
});

test('unreadable input → null (the engine then leaves playback alone)', () => {
  const init = initSegment();
  assert.equal(firstPictureTime(init, new Uint8Array(32)), null);
  assert.equal(firstPictureTime(new Uint8Array(32), mediaSegment({ baseTime: 0, samples: frames(3) })), null);
  assert.equal(firstPictureTime(init, mediaSegment({ videoId: 9, baseTime: 0, samples: frames(3) })), null, 'no traf for the video track');
  const truncated = mediaSegment({ baseTime: 0, samples: frames(30) }).slice(0, 120);
  assert.equal(firstPictureTime(init, truncated), null);
});
