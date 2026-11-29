// ABR up-switch assist (~420 s back to the Original was measured after a 2.5 → 16 Mb/s release): Auto climbs
// once the evidence is consistent, never lowers hls.js's estimate, and backs off instead of flapping.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createClimbAssist, createUpFlush, CLIMB_DEFAULTS, FLUSH_DEFAULTS } from '../../renderer/js/player/climb-model.js';
import { createSnacksAbr } from '../../renderer/js/player/engine.js';

const MB = 1_000_000;
// A fragment of `mbit` megabits that took `ms` between its first and last byte.
const frag = (mbps, seconds = 4, rate = 8) => ({ bytes: (rate * MB * seconds) / 8, ms: ((rate * seconds) / mbps) * 1000 });

function clock() {
  let t = 1_000_000;
  return { now: () => t, advance: (ms) => (t += ms) };
}

test('climb: after the network recovers, consistent fast fragments lift a lagging estimate (healthy buffer only)', () => {
  const c = clock();
  const climb = createClimbAssist({ now: c.now });
  climb.levelSwitched(1.2 * MB);
  for (let i = 0; i < 3; i += 1) {
    climb.sample(frag(16, 4, 1.2));
    c.advance(4000);
  }
  assert.equal(climb.estimate(4 * MB, { bufferAhead: 10 }), 4 * MB, 'buffer not healthy yet: hls.js decides');
  assert.ok(Math.abs(climb.estimate(4 * MB, { bufferAhead: 30 }) - 16 * MB) < 1, 'the recent throughput');
  assert.ok(Math.abs(climb.estimate(4 * MB, { bufferAhead: 60 }) - 16 * MB) < 1, 'a deep buffer never scales the estimate');
  assert.ok(Math.abs(climb.upFactor(0.7, { bufferAhead: 60 }) - 0.8) < 1e-9, 'a deep buffer: up factor 0.8 instead of 0.7');
  assert.equal(climb.upFactor(0.7, { bufferAhead: 30 }), 0.7, 'not deep: hls.js\'s own up factor');
  assert.equal(climb.engaged, true);
  assert.ok(Math.abs(climb.estimate(4 * MB, { bufferAhead: 12 }) - 16 * MB) < 1, 'stays engaged above the release level');
  assert.equal(climb.estimate(4 * MB, { bufferAhead: 5 }), 4 * MB, 'the buffer runs low: hls.js again');
  assert.equal(climb.estimate(20 * MB, { bufferAhead: 30 }), 20 * MB, 'never below hls.js');
});

test('climb: one slow fragment vetoes; too few, too small or stale samples do nothing', () => {
  const c = clock();
  const climb = createClimbAssist({ now: c.now });
  climb.sample(frag(16));
  climb.sample(frag(16));
  assert.equal(climb.estimate(3 * MB, { bufferAhead: 40 }), 3 * MB, 'two samples are not enough');
  climb.sample(frag(2.5));
  assert.equal(climb.estimate(3 * MB, { bufferAhead: 40 }), 3 * MB, 'the minimum is the slow fragment');
  climb.sample({ bytes: 50_000, ms: 5 });
  assert.equal(climb.evidence(), 2.5 * MB, 'a tiny fragment is ignored (TCP burst)');
  climb.sample(frag(16));
  climb.sample(frag(16));
  climb.sample(frag(16));
  assert.ok(climb.estimate(3 * MB, { bufferAhead: 40 }) > 15 * MB);
  c.advance(CLIMB_DEFAULTS.maxAgeMs + 1);
  assert.equal(climb.estimate(3 * MB, { bufferAhead: 40 }), 3 * MB, 'stale evidence');
});

test('climb: no assist right after a down-switch; an assisted up-switch that falls back doubles the hold', () => {
  const c = clock();
  const climb = createClimbAssist({ now: c.now });
  const fast = () => { for (let i = 0; i < 3; i += 1) climb.sample(frag(16)); };
  climb.levelSwitched(8 * MB);
  climb.levelSwitched(1.2 * MB); // network dropped: down
  fast();
  assert.equal(climb.estimate(3 * MB, { bufferAhead: 40 }), 3 * MB, 'within the hold after a down-switch');
  c.advance(CLIMB_DEFAULTS.holdMs);
  assert.ok(climb.estimate(3 * MB, { bufferAhead: 40 }) > 15 * MB, 'hold over');
  climb.levelSwitched(8 * MB); // the up-switch the assist caused
  c.advance(10_000);
  climb.levelSwitched(1.2 * MB); // and it did not hold
  assert.equal(climb.holdMs, CLIMB_DEFAULTS.holdMs * 2);
  assert.equal(climb.engaged, false);
  fast();
  c.advance(CLIMB_DEFAULTS.holdMs);
  assert.equal(climb.estimate(3 * MB, { bufferAhead: 40 }), 3 * MB, 'still held (doubled)');
  c.advance(CLIMB_DEFAULTS.holdMs);
  assert.ok(climb.estimate(3 * MB, { bufferAhead: 40 }) > 15 * MB);
  for (let i = 0; i < 10; i += 1) { climb.levelSwitched(8 * MB); climb.levelSwitched(1.2 * MB); }
  assert.equal(climb.holdMs, CLIMB_DEFAULTS.maxHoldMs, 'bounded');
  climb.reset();
  assert.equal(climb.holdMs, CLIMB_DEFAULTS.holdMs);
});

test('climb: once hls.js catches up its own estimate rules (no lingering floor)', () => {
  const climb = createClimbAssist();
  for (let i = 0; i < 3; i += 1) climb.sample(frag(16));
  assert.ok(climb.estimate(4 * MB, { bufferAhead: 30 }) > 15 * MB);
  assert.equal(climb.estimate(17 * MB, { bufferAhead: 30 }), 17 * MB);
  assert.equal(climb.engaged, false);
  assert.equal(climb.estimate(14 * MB, { bufferAhead: 30 }), 14 * MB, 'within the margin: not re-engaged');
});

test('climb in the ABR: main fragments feed it, level switches reach it, the ABR reads the assisted estimate', () => {
  class BaseAbr {
    constructor(hls) {
      this.hls = hls;
    }

    onFragBuffered() {}

    getBwEstimate() {
      return 3 * MB;
    }

    getStarvationDelay() {
      return 40;
    }
  }
  const handlers = new Map();
  const hls = { on: (event, fn) => handlers.set(event, fn), levels: [{ bitrate: 1.2 * MB }, { bitrate: 8 * MB }], config: { abrBandWidthUpFactor: 0.7, abrBandWidthFactor: 0.95 } };
  const Abr = createSnacksAbr({ DefaultConfig: { abrController: BaseAbr }, Events: { LEVEL_SWITCHING: 'hlsLevelSwitching' } });
  const abr = new Abr(hls);
  handlers.get('hlsLevelSwitching')('e', { level: 0 });
  for (let i = 0; i < 3; i += 1) {
    abr.onFragBuffered('e', { frag: { type: 'main', stats: { loaded: 2 * MB, loading: { start: 0, first: 100, end: 1100 } } } });
  }
  abr.onFragBuffered('e', { frag: { type: 'audio', stats: { loaded: 50_000, loading: { start: 0, first: 1, end: 1000 } } } });
  assert.ok(Math.abs(abr.getBwEstimate() - 16 * MB) < 1, '2 MB in 1 s of transfer = 16 Mb/s, unscaled');
  assert.ok(Math.abs(hls.config.abrBandWidthUpFactor - 0.8) < 1e-9, '40 s ahead (deep): hls.js climbs at 0.8');
  assert.equal(hls.config.abrBandWidthFactor, 0.95, 'the factor for staying on a level is never touched');
  handlers.get('hlsLevelSwitching')('e', { level: 1, bitrate: 8 * MB });
  assert.equal(abr.climb.engaged, true);
});

test('up-switch flush: once Auto climbs with ≥ 30 s of the lower rung ahead, the switch point moves forward', () => {
  const c = clock();
  const flush = createUpFlush({ now: c.now });
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 0 }), false, 'the first level is no switch');
  assert.equal(flush.levelSwitched(1.2 * MB, { bufferAhead: 50 }), false, 'a down-switch never flushes');
  c.advance(10_000);
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 80 }), false, 'too soon after the down-switch');
  flush.levelSwitched(1.2 * MB, { bufferAhead: 80 });
  c.advance(FLUSH_DEFAULTS.afterDownMs);
  assert.equal(flush.levelSwitched(3 * MB, { bufferAhead: 20 }), false, 'too little of the lower rung ahead: it plays out soon');
  flush.levelSwitched(1.2 * MB, { bufferAhead: 80 });
  c.advance(FLUSH_DEFAULTS.afterDownMs);
  assert.equal(flush.levelSwitched(3 * MB, { bufferAhead: 85, auto: false }), false, 'a locked rung is the viewer\'s choice');
  flush.levelSwitched(1.2 * MB, { bufferAhead: 80 });
  c.advance(FLUSH_DEFAULTS.afterDownMs);
  assert.equal(flush.levelSwitched(3 * MB, { bufferAhead: 85 }), true, '480 → 720 with 85 s ahead: flush');
  c.advance(4000);
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 70 }), true, 'a chain of up-switches may each flush');
});

test('up-switch flush: after a down-switch, never again within 60 s of the last flush (no flapping)', () => {
  const c = clock();
  const flush = createUpFlush({ now: c.now });
  flush.levelSwitched(1.2 * MB);
  c.advance(30_000);
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 90 }), true);
  c.advance(5000);
  flush.levelSwitched(1.2 * MB, { bufferAhead: 40 }); // the link could not carry it
  c.advance(FLUSH_DEFAULTS.afterDownMs);
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 90 }), false, '25 s after the last flush: plays out instead');
  flush.levelSwitched(1.2 * MB, { bufferAhead: 90 });
  c.advance(FLUSH_DEFAULTS.minGapMs);
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 90 }), true, 'a minute later it may try again');
  flush.reset();
  assert.equal(flush.levelSwitched(8 * MB, { bufferAhead: 90 }), false, 'reset: a new load starts fresh');
});
