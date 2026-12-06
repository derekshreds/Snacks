// The cursor's tick (core/nav-sound.js): its samples, its WAV, and when it plays.
import test from 'node:test';
import assert from 'node:assert/strict';
import { tickSamples, wavBytes, createNavSound, TICK_RATE, TICK_MS, TICK_PEAK, MIN_GAP_MS } from '../../renderer/js/core/nav-sound.js';

test('tick samples: 45 ms, peak at TICK_PEAK, silent at both ends, the same every time', () => {
  const samples = tickSamples();
  assert.equal(samples.length, Math.round((TICK_RATE * TICK_MS) / 1000));
  const peak = samples.reduce((max, value) => Math.max(max, Math.abs(value)), 0);
  assert.ok(Math.abs(peak - TICK_PEAK) < 1e-6, `peak ${peak}`);
  assert.ok(Math.abs(samples[0]) < 0.01, 'fades in: no click at the start');
  assert.equal(Math.abs(samples[samples.length - 1]), 0, 'fades out to nothing');
  assert.deepEqual(tickSamples(), samples);
});

test('tick WAV: 16-bit mono PCM at 48 kHz', () => {
  const samples = tickSamples();
  const bytes = wavBytes(samples);
  const view = new DataView(bytes.buffer);
  const text = (offset, length) => String.fromCharCode(...bytes.slice(offset, offset + length));
  assert.equal(text(0, 4), 'RIFF');
  assert.equal(text(8, 4), 'WAVE');
  assert.equal(view.getUint16(20, true), 1, 'PCM');
  assert.equal(view.getUint16(22, true), 1, 'mono');
  assert.equal(view.getUint32(24, true), TICK_RATE);
  assert.equal(view.getUint16(34, true), 16);
  assert.equal(view.getUint32(40, true), samples.length * 2);
  assert.equal(bytes.length, 44 + samples.length * 2);
});

/** A sound over fake elements and a test clock. */
function sound({ silent = () => false } = {}) {
  let clock = 0;
  const made = [];
  const plays = [];
  const nav = createNavSound({
    makeUrl: () => 'blob:tick',
    makeAudio: (url) => {
      const audio = { url, currentTime: 5, play() { plays.push(made.indexOf(audio)); this.currentTime = 1; return Promise.resolve(); } };
      made.push(audio);
      return audio;
    },
    now: () => clock,
    silent,
  });
  return { nav, made, plays, at: (ms) => { clock = ms; } };
}

test('tick player: no element at prepare (no audio service at idle); voices made as ticks need them, in turn, from the start', () => {
  const { nav, made, plays, at } = sound();
  nav.prepare();
  nav.prepare();
  assert.equal(made.length, 0, 'prepare renders the WAV only');
  for (let i = 0; i < 4; i += 1) {
    at(i * 100);
    assert.equal(nav.play(), true);
  }
  assert.equal(made.length, 3, 'three voices at most, each made once');
  assert.ok(made.every((audio) => audio.preload === 'auto' && audio.url === 'blob:tick'));
  assert.deepEqual(plays, [0, 1, 2, 0]);
});

test('tick player: moves closer than MIN_GAP_MS tick once; nothing plays while silent', () => {
  let open = false;
  const { nav, plays, at } = sound({ silent: () => open });
  at(1000);
  assert.equal(nav.play(), true);
  at(1000 + MIN_GAP_MS - 1);
  assert.equal(nav.play(), false, 'too soon');
  at(1000 + MIN_GAP_MS);
  assert.equal(nav.play(), true);
  open = true;
  at(5000);
  assert.equal(nav.play(), false, 'the video player is open');
  assert.equal(plays.length, 2);
});

test('tick player: a machine without audio stays silent and never throws', () => {
  const nav = createNavSound({ makeUrl: () => 'blob:x', makeAudio: () => { throw new Error('no audio'); }, now: () => 0 });
  assert.equal(nav.play(), false);
});
