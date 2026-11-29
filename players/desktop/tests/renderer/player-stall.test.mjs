// A link slower than a single-variant video: the stall model, the throughput measures, the cap, the copy and the
// quality menu; Picture-in-Picture's rung choice. Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { createStallModel, createGrowthMeter, createThroughputWindow, singleVariant, slowLink, stallCap, STALL_WAIT_MS, MIN_CAP_BPS, SPELL_MIN_MS, SPELL_SETTLE_MS } from '../../renderer/js/player/stall-model.js';
import { busyLine, STATUS } from '../../renderer/js/player/status-model.js';
import { qualityMenu, pipCapLevel, capLabel } from '../../renderer/js/player/quality.js';

function clock() {
  let t = 0;
  return { now: () => t, advance: (ms) => { t += ms; } };
}

test('stall model: two waits of the link within a minute are a stall; starts, seeks and busy answers are not', () => {
  const c = clock();
  const model = createStallModel({ now: c.now });
  model.waitStart({ excused: true }); // the start
  c.advance(5000);
  model.waitEnd();
  model.waitStart();
  c.advance(1500);
  model.waitEnd();
  assert.equal(model.stalled(), false, 'one wait of the link');
  model.waitStart();
  model.excuse(); // a seek during it
  c.advance(3000);
  model.waitEnd();
  assert.equal(model.stalled(), false, 'the seek\'s wait does not count');
  c.advance(10_000);
  model.waitStart();
  c.advance(1200);
  assert.equal(model.stalled(), true, 'the second wait counts while it goes on');
  model.waitEnd();
  c.advance(60_000);
  assert.equal(model.stalled(), false, 'out of the window');
});

test('stall model: 6 s of waiting in a minute is a stall even in one wait; hiccups under 1 s count only towards it', () => {
  const c = clock();
  const model = createStallModel({ now: c.now });
  model.waitStart();
  c.advance(STALL_WAIT_MS - 1);
  assert.equal(model.stalled(), false);
  c.advance(1);
  assert.equal(model.stalled(), true);
  model.reset();
  for (let i = 0; i < 3; i += 1) {
    model.waitStart();
    c.advance(400);
    model.waitEnd();
    c.advance(1000);
  }
  assert.deepEqual(model.tally(), { count: 0, ms: 1200 });
  assert.equal(model.stalled(), false);
});

test('throughput: HLS first byte → last byte window; Direct Play buffered-end growth over the slow spell', () => {
  const window = createThroughputWindow({ size: 2 });
  assert.equal(window.estimate(), null);
  window.sample({ bytes: 125_000, ms: 1000 }); // 1 Mb/s
  window.sample({ bytes: 375_000, ms: 1000 }); // 3 Mb/s
  assert.equal(window.estimate(), 2_000_000);
  window.sample({ bytes: 25_000, ms: 1000 });
  assert.equal(window.estimate(), 1_600_000, 'the last two only');
  const c = clock();
  // The spell's minimum span is 3 s (SPELL_MIN_MS: the pipeline's chunks make a 1 s reading coarse); 1 s here to follow it.
  const coarse = createGrowthMeter({ now: c.now });
  coarse.sample(10, { waitingMs: SPELL_SETTLE_MS });
  c.advance(SPELL_MIN_MS - 1);
  coarse.sample(11.29, { waitingMs: SPELL_SETTLE_MS + SPELL_MIN_MS - 1 });
  assert.equal(coarse.rate(), null, 'under SPELL_MIN_MS of spell: no reading');
  c.advance(1);
  coarse.sample(11.29, { waitingMs: SPELL_SETTLE_MS + SPELL_MIN_MS });
  assert.ok(Math.abs(coarse.rate() - 0.43) < 1e-9);
  const growth = createGrowthMeter({ now: c.now, minSpanMs: 1000 });
  // A wait begins; what the receiving side held lands in its first moment (a burst): not yet the spell.
  growth.sample(100, { waitingMs: 0 });
  c.advance(400);
  growth.sample(101.5, { waitingMs: 400 });
  assert.equal(growth.anchored, false, 'the spell starts a second into a counting wait, after the burst');
  assert.equal(growth.rate(), null);
  c.advance(600);
  growth.sample(101.76, { waitingMs: 1000 }); // anchored here
  c.advance(500);
  growth.sample(101.98, { waitingMs: 1500 });
  assert.equal(growth.rate(), null, 'under a second of spell');
  // The picture plays 3 s (no samples: the buffered end keeps growing with what arrives), then waits again.
  c.advance(3500);
  growth.sample(103.48, { waitingMs: 0 }); // the next wait's first tick: its burst is the playing time's bytes
  assert.ok(Math.abs(growth.rate() - 0.43) < 1e-9, `1.72 media s in 4 s, the playing included (${growth.rate()})`);
  c.advance(1000);
  growth.sample(103.91, { waitingMs: 1000 });
  assert.ok(Math.abs(growth.rate() - 0.43) < 1e-9);
  // A buffer that moved backwards (a flush) starts the spell again, a second into a wait.
  growth.sample(50, { waitingMs: 1200 });
  assert.equal(growth.anchored, true);
  assert.equal(growth.rate(), null);
  c.advance(2000);
  growth.sample(50.86, { waitingMs: 3200 });
  assert.ok(Math.abs(growth.rate() - 0.43) < 1e-9);
  growth.sample(40, { waitingMs: null }); // backwards outside a counting wait: no spell until the next one settles
  assert.equal(growth.anchored, false);
  growth.sample(41, { waitingMs: 1000 });
  growth.reset();
  assert.equal(growth.anchored, false, 'reset forgets the spell');
  assert.equal(growth.rate(), null);
});

test('stall model: waitAge is the counting wait going on, never an excused one', () => {
  const c = clock();
  const model = createStallModel({ now: c.now });
  assert.equal(model.waitAge(), null);
  model.waitStart();
  c.advance(1300);
  assert.equal(model.waitAge(), 1300);
  model.excuse();
  assert.equal(model.waitAge(), null, 'a seek during it: not the link\'s');
  model.waitEnd();
  model.waitStart({ excused: true });
  c.advance(500);
  assert.equal(model.waitAge(), null);
  model.waitEnd();
  assert.equal(model.waitAge(), null);
});

test('slow link and the cap: below 1.1 × the bitrate; cap 0.8 × throughput', () => {
  assert.equal(slowLink({ throughput: 200_000, bitrate: 478_000 }), true);
  assert.equal(slowLink({ throughput: 1_000_000, bitrate: 2_330_000 }), true);
  assert.equal(slowLink({ throughput: 3_000_000, bitrate: 2_330_000 }), false);
  assert.equal(slowLink({ throughput: 2_400_000, bitrate: 2_330_000 }), true, 'a link barely above the bitrate still stalls (10 % margin)');
  assert.equal(slowLink({ throughput: null, bitrate: 2_330_000 }), false, 'unknown is not slow');
  assert.equal(slowLink({ throughput: NaN, bitrate: 2_330_000 }), false);
  assert.equal(stallCap(1_000_000), 800_000);
  assert.equal(stallCap(1_234_567), 987_653);
  assert.equal(stallCap(10_000), MIN_CAP_BPS);
  assert.equal(singleVariant({ method: 'directPlay', variants: [{ id: 'orig' }] }), true);
  assert.equal(singleVariant({ method: 'directStream', variants: [{ id: 'orig', hdr: 'hdr10' }] }), true);
  assert.equal(singleVariant({ method: 'directStream', variants: [{ id: 'orig' }, { id: '720' }] }), false);
});

test('the wait line on a slow link: "Your connection is slower than this video needs", at once and over the server line', () => {
  assert.equal(busyLine({ buffering: true, slow: true }), STATUS.slow);
  assert.equal(busyLine({ buffering: true, slow: true, long: true }), STATUS.slow);
  assert.equal(busyLine({ buffering: true, slow: false, long: true }), STATUS.wait);
  assert.equal(busyLine({ buffering: true, slow: true, busy: { kind: 'capacity', at: 0 }, now: 1 }), STATUS.capacity, 'a fresh 503 still says so');
  assert.equal(busyLine({ buffering: true, slow: false }), null, 'Direct Play\'s short waits stay quiet without a verdict');
});

test('quality menu: a one-variant session\'s Auto says "Original only"; the cap row is first and lifts it', () => {
  const hdr = { method: 'directStream', versionId: 1, variants: [{ id: 'orig', height: 2160, width: 3840, bitrate: 478_000, hdr: 'hdr10' }] };
  const rows = qualityMenu({ session: hdr, quality: { auto: true } });
  assert.equal(rows[0].key, 'q-auto');
  assert.equal(rows[0].hint, 'Original only');
  const ladder = { method: 'transcode', versionId: 1, variants: [{ id: '360', height: 360, width: 640, bitrate: 300_000 }, { id: '240', height: 240, width: 426, bitrate: 150_000 }] };
  const capped = qualityMenu({ session: ladder, quality: { auto: true, cap: 160_000 } });
  assert.equal(capped[0].key, 'q-cap');
  assert.equal(capped[0].label, 'Limited to 160 kb/s');
  assert.deepEqual(capped[0].action, { type: 'uncap', value: null });
  assert.equal(capped[1].hint, 'Adjusts to your network', 'several rungs: Auto adjusts');
  assert.equal(capLabel(1_250_000), '1.3 Mb/s');
  const one = qualityMenu({ session: { ...ladder, variants: [ladder.variants[0]] }, quality: { auto: true, cap: 300_000 } });
  assert.equal(one[1].hint, 'One quality only', 'one transcoded rung under the cap is not "Original only"');
});

test('an HDR source with HDR rungs (a live HDR session\'s variants) — Auto adjusts between them (no "Original only"), each rung listed, the slow link\'s one-variant cap off; a cap the server answers with HDR rungs lists them under the cap row', () => {
  const v = (id, label, height, width, bitrate, quality) => ({ id, label, height, width, bitrate, codec: 'hevc', hdr: 'hdr10', quality });
  const variants = [v('orig', 'Original · 4K HDR10', 2160, 3840, 10_000_000, 'original'), v('1080', '1080p HDR10', 1080, 1920, 8_000_000, '1080'),
    v('720', '720p HDR10', 720, 1280, 4_000_000, '720'), v('480', '480p HDR10', 480, 854, 1_500_000, '480')];
  const session = { method: 'directStream', versionId: 1, variants };
  const rows = qualityMenu({ session, quality: { auto: true }, playing: 'orig' });
  assert.deepEqual(rows.map((row) => row.label), ['Auto · Original', 'Original · 4K HDR10', '1080p', '720p', '480p'], 'the rows the live probe read');
  assert.equal(rows[0].hint, 'Adjusts to your network');
  assert.equal(singleVariant(session), false, 'several rungs: the slow-link cap of a one-variant session stays off (ABR steps down HDR → HDR)');
  const capped = qualityMenu({ session: { ...session, method: 'transcode', variants: variants.slice(2) }, quality: { auto: true, cap: 5_000_000 } });
  assert.deepEqual(capped.map((row) => row.label), ['Limited to 5 Mb/s', 'Auto', 'Original', '720p', '480p']);
  assert.equal(capped[1].hint, 'Adjusts to your network');
});

test('Picture-in-Picture: Auto caps at the smallest rung at least the window\'s device height', () => {
  const levels = [{ height: 480, bitrate: 1.5e6 }, { height: 720, bitrate: 4e6 }, { height: 1080, bitrate: 8e6 }];
  assert.equal(pipCapLevel(levels, 450), 0, 'a 225 px window at 2×');
  assert.equal(pipCapLevel(levels, 481), 1);
  assert.equal(pipCapLevel(levels, 720), 1);
  assert.equal(pipCapLevel(levels, 800), -1, 'the top rung: no cap');
  assert.equal(pipCapLevel(levels, 2000), -1, 'taller than every rung');
  assert.equal(pipCapLevel(levels, 0), -1);
  assert.equal(pipCapLevel([], 400), -1);
  // Two rungs of one height (an HEVC and an H.264 1080): the higher index, so both stay in Auto.
  assert.equal(pipCapLevel([{ height: 720, bitrate: 4e6 }, { height: 1080, bitrate: 5e6 }, { height: 1080, bitrate: 8e6 }, { height: 2160, bitrate: 20e6 }], 900), 2);
});

test('each wait keeps what excused it first — "start" when it began explained, else the caller\'s reason — and the last waits that ended are kept with it (the 502 case reads it, so it does not depend on load)', () => {
  let clock = 0;
  const model = createStallModel({ now: () => clock });
  model.waitStart({ excused: true }); // a start: explained when it began
  clock += 500;
  model.excuse('busy');
  clock += 500;
  model.waitEnd();
  model.waitStart();
  clock += 1200;
  assert.deepEqual(model.current, { start: 1000, excused: false, by: null }, 'counting');
  model.excuse('busy');
  clock += 300;
  model.excuse('serverHold'); // a later excuse does not replace the first
  model.waitEnd();
  model.waitStart();
  clock += 1500;
  model.waitEnd();
  assert.deepEqual(model.recentWaits(), [
    { start: 0, end: 1000, excused: true, by: 'start' },
    { start: 1000, end: 2500, excused: true, by: 'busy' },
    { start: 2500, end: 4000, excused: false, by: null },
  ]);
  assert.equal(model.tally().count, 1, 'only the unexcused one counts');
  for (let i = 0; i < 10; i += 1) { model.waitStart(); clock += 10; model.waitEnd(); }
  assert.equal(model.recentWaits().length, 8, 'the last eight');
  model.reset();
  assert.deepEqual([model.current, model.recentWaits()], [null, []]);
});

// ---- The link's part in a wait on a ladder; how much of the link a reading saw ----

test('linkBound: the fragment in flight answered (first byte) and its bytes have arrived for a second slower than its rung — the link; no answer yet, or bytes at the rung\'s rate — not the link; once the link, it stays so between fragments and through the next one\'s first moments (no flip to the server\'s line every fragment)', async () => {
  const { linkBound, TRICKLE_MIN_MS, LINK_HOLD_MS } = await import('../../renderer/js/player/stall-model.js');
  assert.deepEqual([TRICKLE_MIN_MS, LINK_HOLD_MS], [1000, 4000]);
  // The live run: the 1080 fragment's headers at 694 ms, ~1 Mb/s after (declared 2.78 Mb/s).
  const trickle = { firstByte: true, waitingMs: 9000, receivingMs: 8300, bytes: 1_037_500, bitrate: 2_780_000 };
  assert.equal(linkBound(trickle), true);
  assert.equal(linkBound({ ...trickle, firstByte: false, receivingMs: 0, bytes: 0 }), false, 'no answer yet: the server\'s (its hold, a part it prepares)');
  assert.equal(linkBound({ ...trickle, receivingMs: 900 }), false, 'under a second of bytes: not judged yet');
  assert.equal(linkBound({ ...trickle, bytes: 3_200_000 }), false, 'arriving at the rung\'s rate with margin (3.08 Mb/s ≥ 1.1 × 2.78): not the link');
  assert.equal(linkBound({ ...trickle, bitrate: null }), true, 'no bitrate known: bytes trickling for that long');
  assert.equal(linkBound(null), false, 'nothing in flight');
  assert.equal(linkBound(null, { was: true }), true, 'between fragments of a slow link');
  assert.equal(linkBound({ firstByte: false, waitingMs: 300, receivingMs: 0, bytes: 0, bitrate: 2_780_000 }, { was: true }), true, 'the next one\'s first byte on its way');
  assert.equal(linkBound({ firstByte: false, waitingMs: LINK_HOLD_MS, receivingMs: 0, bytes: 0, bitrate: 2_780_000 }, { was: true }), false, 'held 4 s without a byte: the server\'s now');
  assert.equal(linkBound({ ...trickle, receivingMs: 500, bytes: 10 }, { was: true }), true, 'its first moments of bytes');
  assert.equal(linkBound({ ...trickle, bytes: 3_200_000 }, { was: true }), false, 'a fragment arriving fast ends it');
});

test('the throughput window says how much transfer it spans (a reading of a few ms measures latency, not the link)', () => {
  const window = createThroughputWindow({ size: 2 });
  assert.equal(window.spanMs, 0);
  window.sample({ bytes: 60_000, ms: 20 });
  window.sample({ bytes: 60_000, ms: 30 });
  assert.equal(window.spanMs, 50);
  window.sample({ bytes: 1_000_000, ms: 8000 });
  assert.equal(window.spanMs, 8030, 'the last two');
});
