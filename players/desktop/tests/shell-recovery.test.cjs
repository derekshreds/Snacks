'use strict';
// Renderer crash / hang recovery rules (electron/recovery.cjs) on a fake clock.
const test = require('node:test');
const assert = require('node:assert/strict');
const { createCrashRecovery, RECOVERY_DEFAULTS } = require('../electron/recovery.cjs');

function setup({ quitting = false } = {}) {
  let time = 1_000_000;
  const timers = new Map();
  let nextId = 1;
  const calls = [];
  const prompts = [];
  const state = { quitting, crashed: true };
  const recovery = createCrashRecovery({
    reload: () => { calls.push('reload'); state.crashed = false; },
    crashRenderer: () => { calls.push('kill'); state.crashed = true; },
    isCrashed: () => state.crashed,
    prompt: info => new Promise(resolve => {
      const entry = { ...info, resolve };
      prompts.push(entry);
      info.signal.addEventListener('abort', () => resolve(null), { once: true });
    }),
    quit: () => calls.push('quit'),
    isQuitting: () => state.quitting,
    now: () => time,
    setTimer: (fn, ms) => { const id = nextId++; timers.set(id, { fn, at: time + ms }); return id; },
    clearTimer: id => timers.delete(id),
  });
  const advance = ms => {
    time += ms;
    for (const [id, timer] of [...timers].sort((a, b) => a[1].at - b[1].at)) {
      if (timer.at <= time && timers.has(id)) { timers.delete(id); timer.fn(); }
    }
  };
  const settle = () => new Promise(resolve => setImmediate(resolve));
  return { recovery, calls, prompts, state, advance, settle, timers };
}

test('defaults: 3 reloads per 60 s, 250 ms after the crash, a 10 s hang', () => {
  assert.deepEqual({ ...RECOVERY_DEFAULTS }, { limit: 3, windowMs: 60_000, delayMs: 250, hangMs: 10_000 });
});

test('a crash reloads after 250 ms; a clean exit or a crash while quitting does not', () => {
  const { recovery, calls, advance, state } = setup();
  assert.equal(recovery.gone('crashed'), 'reload');
  advance(249);
  assert.deepEqual(calls, [], 'not before 250 ms');
  advance(1);
  assert.deepEqual(calls, ['reload']);
  assert.equal(recovery.gone('clean-exit'), 'ignored');
  state.quitting = true;
  assert.equal(recovery.gone('oom'), 'ignored');
  advance(1000);
  assert.deepEqual(calls, ['reload']);
});

test('cap: the 4th crash within 60 s asks instead of reloading; Reload reloads once, Quit quits', async () => {
  const { recovery, calls, prompts, advance, settle } = setup();
  for (let k = 0; k < 3; k++) {
    assert.equal(recovery.gone('crashed'), 'reload');
    advance(300);
    advance(10_000);
  }
  assert.deepEqual(calls, ['reload', 'reload', 'reload']);
  assert.equal(recovery.gone('crashed'), 'prompt', '4th crash in the minute');
  advance(1000);
  assert.equal(calls.length, 3, 'no blind reload past the cap');
  assert.equal(prompts.length, 1);
  assert.equal(prompts[0].cause, 'crash');
  prompts[0].resolve('reload');
  await settle();
  assert.deepEqual(calls, ['reload', 'reload', 'reload', 'reload']);
  // Still inside the window: the next crash asks again; Quit quits.
  assert.equal(recovery.gone('crashed'), 'prompt');
  prompts[1].resolve('quit');
  await settle();
  assert.equal(calls.at(-1), 'quit');
  assert.equal(recovery.stats().prompts, 2);
});

test('the window slides: crashes more than 60 s apart keep reloading', () => {
  const { recovery, calls, advance } = setup();
  for (let k = 0; k < 6; k++) {
    assert.equal(recovery.gone('crashed'), 'reload', `crash ${k + 1}`);
    advance(25_000);
  }
  assert.equal(calls.length, 6);
});

test('a hang over 10 s asks; Reload kills the renderer and its crash reloads uncounted', async () => {
  const { recovery, calls, prompts, advance, settle, state } = setup();
  state.crashed = false;
  recovery.unresponsive();
  advance(9_999);
  assert.equal(prompts.length, 0);
  advance(1);
  assert.equal(prompts.length, 1);
  assert.equal(prompts[0].cause, 'hang');
  prompts[0].resolve('reload');
  await settle();
  assert.deepEqual(calls, ['kill']);
  assert.equal(recovery.gone('killed'), 'reload');
  advance(250);
  assert.deepEqual(calls, ['kill', 'reload']);
  assert.equal(recovery.stats().recent, 0, 'the requested kill is not a crash against the cap');
});

test('a page that answers again in time cancels the hang prompt, or closes it and ignores its answer', async () => {
  const { recovery, prompts, advance, settle, calls, state } = setup();
  state.crashed = false;
  recovery.unresponsive();
  advance(5_000);
  recovery.responsive();
  advance(10_000);
  assert.equal(prompts.length, 0, 'answered within 10 s: nothing asked');
  recovery.unresponsive();
  advance(10_000);
  assert.equal(prompts.length, 1);
  recovery.responsive();
  assert.equal(prompts[0].signal.aborted, true, 'the open prompt is closed');
  prompts[0].resolve('quit');
  await settle();
  assert.deepEqual(calls, [], 'a closed prompt\'s answer is ignored');
});

test('a hung page that crashes while asked: the crash rules take over', async () => {
  const { recovery, prompts, advance, calls, state } = setup();
  state.crashed = false;
  recovery.unresponsive();
  advance(10_000);
  assert.equal(prompts.length, 1);
  assert.equal(recovery.gone('crashed'), 'reload');
  assert.equal(prompts[0].signal.aborted, true);
  advance(250);
  assert.deepEqual(calls, ['reload']);
});
