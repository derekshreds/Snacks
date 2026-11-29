// Motion maths (core/motion.js): critically damped springs, retarget with velocity carry, no overshoot,
// settle times, the linear() easing and device-pixel snapping.
import test from 'node:test';
import assert from 'node:assert/strict';
import { spring, linearEasing, snapToDevice, TAU, reducedMotion, reachTime, reachSpring, dueThisFrame } from '../../renderer/js/core/motion.js';

test('spring starts at `from`, ends at `to`, and reaches 98 % in about 5.83 τ from rest', () => {
  const curve = spring({ from: 0, to: 352, tau: TAU.row });
  assert.equal(curve.at(0).x, 0);
  assert.equal(curve.at(0).v, 0, 'from rest the velocity starts at 0');
  const t98 = 5.83 * TAU.row;
  assert.ok(Math.abs(curve.at(t98).x / 352 - 0.98) < 0.005, `98 % at 5.83 τ (got ${curve.at(t98).x / 352})`);
  assert.ok(Math.abs(curve.at(curve.duration).x - 352) < 0.5, 'within half a px at the duration');
  assert.ok(curve.duration > t98 && curve.duration < 14 * TAU.row, `duration ${curve.duration}`);
});

test('spring position is monotonic toward the target (no overshoot) from rest', () => {
  const curve = spring({ from: 100, to: -200, tau: 30 });
  let last = 100;
  for (let t = 0; t <= curve.duration; t += 4) {
    const { x } = curve.at(t);
    assert.ok(x <= last + 1e-9, `moves one way only (t=${t})`);
    assert.ok(x >= -200 - 1e-9, 'never past the target');
    last = x;
  }
});

test('a retarget carries velocity and never overshoots, even with a fast carried velocity', () => {
  const first = spring({ from: 0, to: 352, tau: TAU.rowRepeat });
  const mid = first.at(40); // a repeat 40 ms in: still moving fast
  assert.ok(mid.v > 0);
  const second = spring({ from: mid.x, to: 704, velocity: mid.v, tau: TAU.rowRepeat });
  assert.ok(Math.abs(second.at(0).x - mid.x) < 1e-9, 'continuous position');
  assert.ok(Math.abs(second.at(0).v - mid.v) < 1e-9, 'continuous velocity');
  // A huge velocity toward the target is clamped so the curve lands without passing the target.
  const fast = spring({ from: 0, to: 100, velocity: 50, tau: 46 });
  for (let t = 0; t <= fast.duration; t += 2) assert.ok(fast.at(t).x <= 100 + 1e-6, `no overshoot at t=${t}`);
});

test('velocity away from the target decelerates, then converges (reversal is allowed, overshoot is not)', () => {
  const curve = spring({ from: 0, to: 200, velocity: -2, tau: 46 });
  assert.ok(curve.at(10).x < 0, 'keeps moving the old way for a moment');
  for (let t = 0; t <= curve.duration; t += 5) assert.ok(curve.at(t).x <= 200 + 1e-6);
  assert.ok(Math.abs(curve.at(curve.duration).x - 200) < 0.5);
});

test('linear() easing samples the curve, ends at exactly 1 and stays at or below 1', () => {
  const curve = spring({ from: 0, to: 300, tau: 46 });
  const easing = linearEasing(curve);
  assert.match(easing, /^linear\(0, /);
  const stops = easing.slice(7, -1).split(', ').map(Number);
  assert.equal(stops.length, 25);
  assert.equal(stops.at(-1), 1);
  for (let i = 1; i < stops.length; i += 1) assert.ok(stops[i] >= stops[i - 1] && stops[i] <= 1);
  assert.equal(linearEasing(spring({ from: 5, to: 5, tau: 46 })), 'linear', 'no distance → plain linear');
});

test('zero distance at rest has zero duration', () => {
  assert.equal(spring({ from: 10, to: 10, tau: 46 }).duration, 0);
});

test('snapToDevice lands on whole device pixels at DPR 1, 1.5 and 2', () => {
  assert.equal(snapToDevice(100.3, 1), 100);
  assert.equal(snapToDevice(100.3, 2), 100.5);
  assert.equal(snapToDevice(100.4, 1.5), 100 + 2 / 3);
  assert.equal(snapToDevice(7.2, 0), 7);
});

test('reducedMotion() is false without a DOM (node)', () => {
  assert.equal(reducedMotion(), false);
});

test('reachTime: when a spring first reaches a value (the Home roll lights its tile from that frame)', () => {
  const curve = spring({ from: 0, to: 352, tau: TAU.rail });
  assert.equal(reachTime(curve, 0), 0, 'already there');
  assert.equal(reachTime(curve, -10), 0, 'behind the start counts as reached');
  assert.equal(reachTime(curve, 400), Infinity, 'past the target: never');
  const t = reachTime(curve, 266);
  assert.ok(Math.abs(curve.at(t).x - 266) < 0.05, `x(t) = 266 at t = ${t}`);
  assert.ok(curve.at(t - 1).x < 266, 'and not before');
  // A poster arrival at 1920 (unlit for about 117–143 ms) and a wide-row arrival (about 54 ms).
  assert.ok(t > 100 && t < 160, `poster tile clears the window at ${t.toFixed(0)} ms`);
  assert.ok(reachTime(spring({ from: 0, to: 254, tau: TAU.rail }), 60) < 70);
  // Downward-moving values too (Up / the page moving up).
  const up = spring({ from: 500, to: 100, tau: 40 });
  const tu = reachTime(up, 300);
  assert.ok(Math.abs(up.at(tu).x - 300) < 0.05);
});

test('reachSpring: a fresh move reaches its value by the deadline with no overshoot and shrinking steps', () => {
  // Incl. the title page's Play → cast row (886 px, the row whole from 187 px: 21 %), measured live.
  for (const [from, to, reach] of [[0, 1200, 700], [0, 710, 320], [3000, 1800, 2100], [0, 2400, 2300], [0, 886, 187]]) {
    const curve = reachSpring({ from, to, reach, tau: TAU.scroll, deadline: 33.4 });
    const sign = Math.sign(to - from);
    assert.ok((curve.at(33.4).x - reach) * sign >= -0.5, `${from}→${to}: at 2 frames ${curve.at(33.4).x} vs ${reach}`);
    let last = from;
    let step = Infinity;
    for (let t = 16.7; t <= curve.duration + 17; t += 16.7) {
      const x = curve.at(t).x;
      assert.ok((x - to) * sign <= 1e-6, 'never past the target');
      const d = Math.abs(x - last);
      assert.ok(d <= step + 1e-6, `steps only shrink (t=${t.toFixed(0)})`);
      step = d;
      last = x;
    }
    assert.ok(Math.abs(curve.at(curve.duration).x - to) < 0.5);
  }
  // Already reachable from rest: the ordinary spring.
  const plain = reachSpring({ from: 0, to: 1000, reach: 20, tau: TAU.scroll });
  assert.equal(plain.velocity, 0);
});

test('dueThisFrame: a change written now first shows a frame later, never before `at`', () => {
  const frame = 1000 / 60;
  assert.equal(dueThisFrame(100, 122, frame), false, '22 ms early: two frames to go');
  assert.equal(dueThisFrame(106, 122, frame), true, 'the next frame (122.7 ms) is the first at or after 122 ms');
  assert.equal(dueThisFrame(0, 0, frame), true, 'nothing to wait for');
  assert.equal(dueThisFrame(110, 122, 8.33), false, 'at 120 Hz the next frame is still early');
  // Driven frame by frame from the motion's first frame: the change is written in the last frame before `at`.
  const at = clear(TAU.rail);
  let elapsed = 0;
  while (!dueThisFrame(elapsed, at, frame)) elapsed += frame;
  assert.ok(elapsed < at && elapsed + frame >= at, `written at ${elapsed.toFixed(1)} ms, shows at ${(elapsed + frame).toFixed(1)} ≥ ${at.toFixed(1)}`);
});

/** The Home poster roll's clear time at 1920 (≈ 88 px of the arriving tile below the window at rest, 352 px of travel). */
function clear(tau) {
  return reachTime(spring({ from: 0, to: 352, tau, epsilon: 0.25 }), 88);
}


// The reveal plan reads the page's scroll range and position before the move writes anything and
// hands them to the tween; reading them after the writes would force the row activation's restyle + a layout inside the key.
test('page tween: to(top, { max, from }) reads neither scrollHeight nor scrollY; without them it reads both', async () => {
  const { createPageTween } = await import('../../renderer/js/core/motion.js');
  const reads = { scrollHeight: 0, scrollY: 0 };
  const writes = [];
  const frames = [];
  let clock = 0;
  let y = 0;
  const win = {
    get scrollY() { reads.scrollY += 1; return y; },
    innerHeight: 1000,
    document: { scrollingElement: { get scrollHeight() { reads.scrollHeight += 1; return 5000; } } },
    performance: { now: () => clock },
    scrollTo({ top }) { y = top; writes.push(top); },
    requestAnimationFrame(fn) { frames.push(fn); return frames.length; },
    cancelAnimationFrame() {},
    addEventListener() {},
  };
  const tween = createPageTween(win);
  tween.to(1200, { max: 4000, from: 0 });
  assert.deepEqual(reads, { scrollHeight: 0, scrollY: 0 }, 'a fresh press');
  tween.to(1600, { max: 4000, from: 300, within: [900, 1500], hold: true });
  assert.deepEqual(reads, { scrollHeight: 0, scrollY: 0 }, 'a held key (the within jump included)');
  assert.deepEqual(writes, [900], 'the held key jumps to the nearest position that shows the item');
  assert.equal(tween.echo, 900, 'its echo, while moving');
  tween.to(9000, { max: 4000, from: 900, instant: true });
  assert.deepEqual(writes.at(-1), 4000, 'clamped by the given range');
  assert.equal(tween.echo, null, 'at rest: no echo');
  assert.deepEqual(reads, { scrollHeight: 0, scrollY: 0 });
  tween.to(100);
  assert.ok(reads.scrollHeight >= 1 && reads.scrollY >= 1, 'no range given: the tween reads it itself');
  // Frames write the spring's positions; each one is the echo of the next scroll event, and the last one is not.
  for (let k = 0; k < 120 && frames.length; k++) {
    clock += 16;
    const run = frames.splice(0);
    for (const fn of run) fn(clock);
    if (frames.length) assert.equal(tween.echo, writes.at(-1));
  }
  assert.equal(tween.moving, false);
  assert.equal(tween.echo, null);
});
