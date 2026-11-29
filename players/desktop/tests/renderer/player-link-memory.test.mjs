// Auto's first rung on a link known to be slow (player/link-memory.js): the reading per
// Snacks server, how long it is used, when it is trusted, and the rung it starts on. Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { createLinkMemory, seededStartLevel, carries, LINK_FRESH_MS, READING_MIN_MS } from '../../renderer/js/player/link-memory.js';

// The live climb runs' ladder (DS 480 2.56 Mb/s, 540 2.78, the 1080 Original 2.78) and a real one (480 / 720 / 1080 / orig).
const live = [{ level: 0, bitrate: 2_560_000, variantId: '480' }, { level: 1, bitrate: 2_780_000, variantId: '540' }, { level: 2, bitrate: 2_780_000, variantId: 'orig' }];
const ladder = [{ level: 0, bitrate: 1_500_000 }, { level: 1, bitrate: 4_000_000 }, { level: 2, bitrate: 8_000_000 }, { level: 3, bitrate: 20_000_000 }];
const trusted = (bps) => ({ bps, spanMs: 6000 });

test('the reading per server: the latest replaces the last, another server\'s is its own, and past LINK_FRESH_MS (10 min) none', () => {
  let now = 0;
  const memory = createLinkMemory({ now: () => now });
  assert.equal(LINK_FRESH_MS, 600_000);
  assert.equal(memory.recall('http://nas:6767'), null);
  memory.note('http://nas:6767', { bps: 1_000_000, spanMs: 9000 });
  memory.note('http://other:6767', { bps: 90_000_000, spanMs: 2000 });
  assert.deepEqual(memory.recall('http://nas:6767'), { bps: 1_000_000, spanMs: 9000 });
  memory.note('http://nas:6767', { bps: 40_000_000, spanMs: 30 });
  assert.deepEqual(memory.recall('http://nas:6767'), { bps: 40_000_000, spanMs: 30 }, 'a faster link replaces the slow reading at once, even untrusted');
  assert.deepEqual(memory.recall('http://other:6767'), { bps: 90_000_000, spanMs: 2000 });
  memory.note('http://nas:6767', { bps: null, spanMs: 9000 });
  memory.note(null, { bps: 1, spanMs: 9000 });
  assert.equal(memory.recall('http://nas:6767').bps, 40_000_000, 'no reading (before a main fragment) keeps the last');
  now = LINK_FRESH_MS;
  assert.notEqual(memory.recall('http://nas:6767'), null, 'ten minutes: still used');
  now = LINK_FRESH_MS + 1;
  assert.equal(memory.recall('http://nas:6767'), null, 'past it: the place or the network may have changed');
  assert.equal(memory.recall(null), null);
});

test('seededStartLevel: a trusted reading too slow for the chosen start → the highest rung below it the reading carries (CAP_SHARE 0.8, the stall cap\'s share), else the lowest; a reading that carries it, none, or one spanning under READING_MIN_MS keeps the start', () => {
  assert.equal(READING_MIN_MS, 1000);
  // The live run: ~1 Mb/s, Auto on the 1080 Original (2.78 Mb/s): no rung is carried (480 is 2.56 Mb/s), and 480 is barely
  // cheaper (0.92 of the start, above LOWEST_SHARE 0.75) → the start kept (a 480 seed there stuttered every ~4 s live, so
  // such a ladder keeps its start).
  assert.equal(seededStartLevel(live, 2, trusted(1_000_000)), 2);
  assert.equal(seededStartLevel(live, 2, trusted(3_300_000)), 0, '2.64 Mb/s usable: 480 (2.56) carried — the highest that is');
  assert.equal(seededStartLevel(ladder, 3, trusted(6_000_000)), 1, '4.8 Mb/s usable: 720 (4 Mb/s), not 1080 (8)');
  assert.equal(seededStartLevel(ladder, 3, trusted(10_000_000)), 2, '8 Mb/s usable: 1080');
  assert.equal(seededStartLevel(ladder, 3, trusted(25_000_000)), 3, 'the Original carried (20 ≤ 0.8 × 25): unchanged — the fast-link start');
  assert.equal(seededStartLevel(ladder, 3, trusted(24_000_000)), 2, 'just short of it: one rung down');
  assert.equal(seededStartLevel(ladder, 2, trusted(2_000_000)), 0, 'a start below the Original (an HFR one) seeds the same way');
  assert.equal(seededStartLevel(ladder, 2, trusted(1_000_000)), 0, 'no rung carried: the lowest rung, not the start');
  assert.equal(seededStartLevel(ladder, 0, trusted(500_000)), 0, 'the bottom rung: nothing below');
  assert.equal(seededStartLevel(ladder, 3, null), 3, 'no reading');
  assert.equal(seededStartLevel(ladder, 3, { bps: 2_000_000, spanMs: 80 }), 3, 'four small fragments in 80 ms: latency, not the link');
  assert.equal(seededStartLevel(ladder, 3, { bps: 0, spanMs: 9000 }), 3);
  assert.equal(seededStartLevel([{ level: 0, bitrate: null }], 0, trusted(1)), 0, 'no bitrate to judge by');
  assert.equal(carries(1_000_000, 800_000), true);
  assert.equal(carries(1_000_000, 800_001), false);
  assert.equal(carries(1_000_000, 0), false);
});

// Kilo Scope's ladder, as measured live (HLS 358p 1.84 / 536p 3.298 / the Original 3.299 Mb/s; Auto on the Original).
// At 0.96 Mb/s each 358p fragment took 3.3 s and played with 0 stall, the Original's first 12.6 s: a fresh trusted reading
// that carries NO rung starts on the lowest rung (the picture soonest), not on the Original — a reading seeds even when no
// rung fits.
const kilo = [{ level: 0, bitrate: 1_840_000, variantId: '358' }, { level: 1, bitrate: 3_298_000, variantId: '536' }, { level: 2, bitrate: 3_299_000, variantId: 'orig' }];
test('a fresh trusted reading that carries no rung starts on the LOWEST rung below the start (the picture soonest) — 0.97 Mb/s and 2.02 Mb/s on Kilo Scope\'s ladder → 358p (on the Original the first frame took 12.8 s / 6.3 s live); a rung it carries is still the highest such; no reading, an untrusted one, the bottom rung or a locked start unchanged', () => {
  assert.equal(seededStartLevel(kilo, 2, trusted(970_000)), 0, '0.97 Mb/s: 358p, not the Original');
  assert.equal(seededStartLevel(kilo, 2, trusted(2_020_000)), 0, '2.02 Mb/s (0.8 × 2.02 = 1.62 < 1.84): 358p');
  assert.equal(seededStartLevel(kilo, 2, trusted(2_600_000)), 0, '2.6 Mb/s (2.08 ≥ 1.84): 358p carried, the highest that is');
  assert.equal(seededStartLevel(kilo, 2, trusted(4_100_000)), 0, '4.1 Mb/s (3.28 < 3.298): 358p, the highest carried');
  assert.equal(seededStartLevel(kilo, 2, trusted(4_200_000)), 2, '4.2 Mb/s (3.36 ≥ 3.299): the Original carried (the fast start unchanged)');
  assert.equal(seededStartLevel(kilo, 2, { bps: 970_000, spanMs: 400 }), 2, 'an untrusted reading (under READING_MIN_MS): the Original (Auto\'s default)');
  assert.equal(seededStartLevel(kilo, 2, null), 2, 'no reading (a relaunch, a stale one): the Original');
  assert.equal(seededStartLevel(kilo, 0, trusted(500_000)), 0, 'already the bottom rung: nothing below');
  assert.equal(seededStartLevel(ladder, 3, trusted(1_000_000)), 0, 'the real ladder at 1 Mb/s: 480 (1.5 Mb/s), the lowest');
});

test('the lowest rung is the no-fit start only when materially cheaper — at most LOWEST_SHARE (0.75) of the start\'s bitrate', async () => {
  const { LOWEST_SHARE } = await import('../../renderer/js/player/link-memory.js');
  assert.equal(LOWEST_SHARE, 0.75);
  const two = (low) => [{ level: 0, bitrate: low }, { level: 1, bitrate: 4_000_000, variantId: 'orig' }];
  assert.equal(seededStartLevel(two(3_000_000), 1, trusted(1_000_000)), 0, '0.75 of the start: the lowest');
  assert.equal(seededStartLevel(two(3_000_001), 1, trusted(1_000_000)), 1, 'just above: the start kept');
  assert.equal(seededStartLevel(kilo, 2, trusted(970_000)), 0, 'Kilo Scope (0.56): the lowest');
});

// ---- The start with NO trusted reading ----
// slowStartLevel(qualities, level, { bytes, total, receivingMs, duration }): the load's first main fragment judged by its own bytes
// (engine.js #checkMainWait). The numbers are live ones (Kilo Scope: 358p 1.84 / 536p 3.298 / Original 3.299 Mb/s;
// the Original's first fragment took 12.6 s at 0.96 Mb/s ≈ 1.51 MB) and two more live starts (3.8 Mb/s: Original 3,371 ms;
// 2.6 Mb/s: Original 5,067 ms) — coverage of the pure rule; the control is the engine case (VideoEngine with FakeHls).
test('slowStartLevel: the first fragment of a start with no reading is left for the rung its own rate seeds only when finishing it would take > 3 s AND longer than that rung\'s fragment from scratch (1 s + the same span at the bitrate share) — Kilo Scope at 0.96 Mb/s → 358p; at 3.8 and 2.6 Mb/s kept (those live starts unchanged); the 0.92 ladder kept (LOWEST_SHARE); under a second of bytes, a fast link, or a fragment nearly in: kept', async () => {
  const { slowStartLevel, SLOW_START_MIN_MS, RUNG_START_MS } = await import('../../renderer/js/player/link-memory.js');
  assert.equal(SLOW_START_MIN_MS, 3000);
  assert.equal(RUNG_START_MS, 1000);
  const kilo = [{ level: 0, bitrate: 1_840_000, variantId: '358' }, { level: 1, bitrate: 3_298_000, variantId: '536' }, { level: 2, bitrate: 3_299_000, variantId: 'orig' }];
  const fragment = 1_512_000; // bytes of the Original's first fragment (12.6 s × 0.96 Mb/s / 8)
  const at = (bps, receivingMs, total = fragment) => ({ bytes: Math.round((bps * receivingMs) / 8000), total, receivingMs, duration: 3.67 });
  // ~1 Mb/s: 11.1 s still to come vs 358p's fragment ≈ 1 + 7.0 s → 358p (nothing carried: 0.8 × 0.96 < 1.84; 1.84 ≤ 0.75 × 3.299).
  assert.equal(slowStartLevel(kilo, 2, at(960_000, 1500)), 0, 'unseeded at 0.96 Mb/s: 358p (the Original took 12.8 s)');
  assert.equal(slowStartLevel(kilo, 2, at(960_000, 2500)), 0, '…judged a second later too');
  // 3.8 Mb/s: 1.7 s to come — kept (a start this near is not worth leaving).
  assert.equal(slowStartLevel(kilo, 2, at(3_800_000, 1500)), 2, '3.8 Mb/s: the Original kept');
  // 2.6 Mb/s: 3.15 s to come, 358p's fragment ≈ 1 + 2.6 s → kept.
  assert.equal(slowStartLevel(kilo, 2, at(2_600_000, 1500)), 2, '2.6 Mb/s: the Original kept');
  // The live climb ladder (480 2.56 / Original 2.78 = 0.92 > LOWEST_SHARE) at ~1 Mb/s: no rung seeded → kept (a 480 seed there stuttered).
  const live92 = [{ level: 0, bitrate: 2_560_000 }, { level: 1, bitrate: 2_780_000 }];
  assert.equal(slowStartLevel(live92, 1, { bytes: 190_000, total: 1_400_000, receivingMs: 1500, duration: 4 }), 1, 'the 0.92 ladder keeps its start');
  // Under a second of bytes (the reading trust rule), no bytes, a fast link (the fragment in), a lowest rung already: kept.
  assert.equal(slowStartLevel(kilo, 2, at(960_000, 900)), 2, 'under READING_MIN_MS of bytes: not judged yet');
  assert.equal(slowStartLevel(kilo, 2, { bytes: 0, total: fragment, receivingMs: 3000, duration: 3.67 }), 2);
  assert.equal(slowStartLevel(kilo, 2, { bytes: fragment, total: fragment, receivingMs: 1200, duration: 3.67 }), 2, 'a fast link: the fragment is in');
  assert.equal(slowStartLevel(kilo, 0, at(300_000, 2000)), 0, 'on the lowest rung: nothing below');
  // No Content-Length: the size is the rung's bitrate × the fragment's duration (here 3.299 Mb/s × 3.67 s ≈ the same 1.51 MB).
  assert.equal(slowStartLevel(kilo, 2, { bytes: 180_000, total: 0, receivingMs: 1500, duration: 3.67 }), 0, 'size from bitrate × duration');
  // A carried rung when the rate carries one: 4 Mb/s on an 8 Mb/s Original of 4 MB → 720 (3 ≤ 0.8 × 4), 5.5 s to come vs 1 + 3 s.
  const ladder3 = [{ level: 0, bitrate: 1_200_000 }, { level: 1, bitrate: 3_000_000 }, { level: 2, bitrate: 8_000_000 }];
  assert.equal(slowStartLevel(ladder3, 2, { bytes: 1_250_000, total: 4_000_000, receivingMs: 2500, duration: 4 }), 1, 'the highest carried rung, as a reading would seed');
  // The 3 s floor on its own: 1.47 s still to come at 3 Mb/s, and 480's fetch would be sooner (1 + 0.4 s) — still kept: a start this
  // near is not worth a new request (the bytes in hand thrown away, a server encode started).
  assert.equal(slowStartLevel(ladder3, 2, { bytes: 450_000, total: 1_000_000, receivingMs: 1200, duration: 4 }), 2, 'due within SLOW_START_MIN_MS: kept');
});
