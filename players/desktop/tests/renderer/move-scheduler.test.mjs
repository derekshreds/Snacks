// Move scheduler (core/move-scheduler.js): immediate first commit, one per frame, one pending (newest wins),
// repeat caps with the 500 ms ramp, key-up discards the pending move.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createMoveScheduler, CAPS, RAMP_MS } from '../../renderer/js/core/move-scheduler.js';

function setup(capFor = () => CAPS.row) {
  let clock = 0;
  const frames = [];
  const commits = [];
  const scheduler = createMoveScheduler({
    commit: (direction, info) => commits.push({ direction, t: clock, repeat: info.repeat }),
    capFor,
    frame: (fn) => frames.push(fn),
    now: () => clock,
  });
  const tick = (ms = 16.7) => {
    clock += ms;
    const run = frames.splice(0);
    for (const fn of run) fn();
  };
  return { scheduler, commits, tick, advance: (ms) => { clock += ms; }, get clock() { return clock; } };
}

test('a fresh press commits synchronously, in the keydown task', () => {
  const { scheduler, commits } = setup();
  assert.equal(scheduler.request('right', { t: 0 }), true);
  assert.deepEqual(commits.map((c) => c.direction), ['right']);
});

test('at most one move per frame; a second press in the same frame waits for the next frame', () => {
  const env = setup();
  env.scheduler.request('right', { t: 0 });
  env.scheduler.request('right', { t: 1 });
  assert.equal(env.commits.length, 1);
  assert.equal(env.scheduler.pending?.direction, 'right');
  env.tick();
  assert.equal(env.commits.length, 2, 'the pending move runs at the next frame');
});

test('only one pending move: the newest request replaces it (no queue)', () => {
  const env = setup();
  env.scheduler.request('right', { t: 0 });
  env.scheduler.request('right', { t: 1 });
  env.scheduler.request('down', { t: 2 });
  env.scheduler.request('left', { t: 3 });
  env.tick();
  env.tick();
  env.tick();
  assert.deepEqual(env.commits.map((c) => c.direction), ['right', 'left']);
});

test('auto-repeat is capped at 10/s for the first 500 ms, then 15/s (rows)', () => {
  const env = setup();
  env.scheduler.request('right', { t: 0 });
  // 33 ms repeats (a fast keyboard) for 2 s, frames at 60 Hz in between.
  let t = 250; // the OS repeat delay
  env.advance(250);
  const end = 2250;
  while (env.clock < end) {
    if (env.clock >= t) {
      env.scheduler.request('right', { repeat: true, t: env.clock });
      t += 33;
    }
    env.tick(16.7);
  }
  const repeats = env.commits.filter((c) => c.repeat);
  const early = repeats.filter((c) => c.t < 250 + RAMP_MS).length;
  const late = repeats.filter((c) => c.t >= 250 + RAMP_MS + 100).length;
  assert.ok(early >= 4 && early <= 6, `≈10/s in the first 500 ms (got ${early})`);
  const lateSeconds = (end - (250 + RAMP_MS + 100)) / 1000;
  assert.ok(Math.abs(late / lateSeconds - 15) <= 1.5, `≈15/s after the ramp (got ${(late / lateSeconds).toFixed(1)}/s)`);
});

test('caps come from the zone kind (columns 12→18/s, Home rail 6/s)', () => {
  const env = setup(() => CAPS.rail);
  env.scheduler.request('down', { t: 0 });
  env.advance(300);
  let t = env.clock;
  for (let i = 0; i < 60; i += 1) {
    if (env.clock >= t) {
      env.scheduler.request('down', { repeat: true, t: env.clock });
      t += 33;
    }
    env.tick(16.7);
  }
  const span = (env.clock - 300) / 1000;
  const rate = env.commits.filter((c) => c.repeat).length / span;
  assert.ok(rate <= 6.5 && rate >= 5, `≈6/s (got ${rate.toFixed(1)})`);
});

test('key-up discards the pending move: nothing moves after release', () => {
  const env = setup();
  env.scheduler.request('right', { t: 0 });
  env.advance(250);
  env.scheduler.request('right', { repeat: true, t: env.clock });
  env.scheduler.request('right', { repeat: true, t: env.clock + 10 });
  const before = env.commits.length;
  env.scheduler.release('right');
  for (let i = 0; i < 20; i += 1) env.tick();
  assert.equal(env.commits.length, before);
  assert.equal(env.scheduler.pending, null);
});

test('a fresh press after the hold is not capped (only repeats are)', () => {
  const env = setup();
  env.scheduler.request('right', { t: 0 });
  env.tick();
  env.scheduler.request('right', { t: env.clock });
  assert.equal(env.commits.length, 2);
});
