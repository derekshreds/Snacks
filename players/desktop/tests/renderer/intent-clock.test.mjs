// components/intent-clock.js: beats, adaptive dwell, travel enter/exit, generation cancel, freeze, previews.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createIntentClock, considerDelay, TIMINGS } from '../../renderer/js/components/intent-clock.js';

/** A clock on a fake timeline: advance(ms) runs every wake-up that falls inside. */
function harness() {
  let t = 1000;
  let wakeAt = Infinity;
  const beats = [];
  const clock = createIntentClock({
    now: () => t,
    wake: (at) => { wakeAt = at; },
    onBeat: (beat, info) => beats.push({ beat, at: t, gen: info.gen, id: info.id }),
  });
  const advance = (ms) => {
    const end = t + ms;
    while (wakeAt <= end) {
      t = Math.max(t, wakeAt);
      wakeAt = Infinity;
      clock.tick();
    }
    t = end;
  };
  /** A single key press: down, the move, up `hold` ms later. */
  const press = (id, { hold = 60, repeat = false, preview = false, landing = false, tv = false } = {}) => {
    clock.keyDown({ repeat });
    clock.change({ id, source: 'key', repeat, preview, landing, tv });
    advance(hold);
    clock.keyUp();
  };
  return { clock, beats, advance, press, get t() { return t; }, names: () => beats.map((b) => b.beat) };
}

test('considerDelay: 1.3 × the median of the last 3 intervals, clamped; pauses do not count', () => {
  assert.equal(considerDelay([]), 220);
  assert.equal(considerDelay([600, 600, 600]), 220, 'single steps 600 ms apart → 220');
  assert.equal(considerDelay([300, 300, 300]), 390, 'a 300 ms tapper waits past its next tap');
  assert.equal(considerDelay([50, 60, 70]), 220);
  assert.equal(considerDelay([450, 500, 550]), 600);
  assert.equal(considerDelay([300, 300], TIMINGS.tv.consider), 390);
  assert.equal(considerDelay([], TIMINGS.tv.consider), 300);
});

test('single step: glance at once, consider at the dwell after key-up, settle at 1200', () => {
  const h = harness();
  h.press('a');
  assert.deepEqual(h.names(), ['glance']);
  h.advance(5000);
  const consider = h.beats.find((b) => b.beat === 'consider');
  const settle = h.beats.find((b) => b.beat === 'settle');
  assert.equal(consider.at - 1000, 60 + 220, 'counted from key-up');
  assert.equal(settle.at - 1000, 1200);
  assert.equal(h.clock.inRhythm, false, 'a single step is not a rhythm');
  assert.deepEqual(h.names(), ['glance', 'consider', 'settle'], 'no taste without a preview');
});

test('with a preview: warm 800 ms before taste; taste at 2500 (4000 on landing)', () => {
  const h = harness();
  h.press('a', { preview: true });
  h.advance(5000);
  assert.deepEqual(h.names(), ['glance', 'consider', 'settle', 'warm', 'taste']);
  assert.equal(h.beats.find((b) => b.beat === 'taste').at - 1000, 2500);
  assert.equal(h.beats.find((b) => b.beat === 'warm').at - 1000, 1700);
  const landing = harness();
  landing.clock.change({ id: 'l', source: 'program', landing: true, preview: true });
  landing.advance(6000);
  assert.equal(landing.beats.find((b) => b.beat === 'taste').at - 1000, 4000);
});

test('TV timings are longer (consider ≥ 300, settle 1500, taste 3000)', () => {
  const h = harness();
  h.press('a', { tv: true, preview: true });
  h.advance(5000);
  assert.equal(h.beats.find((b) => b.beat === 'consider').at - 1000, 60 + 300);
  assert.equal(h.beats.find((b) => b.beat === 'settle').at - 1000, 1500);
  assert.equal(h.beats.find((b) => b.beat === 'taste').at - 1000, 3000);
});

test('a new current cancels every waiting tier in the same call (generation)', () => {
  const h = harness();
  h.press('a', { preview: true });
  h.advance(150); // consider not reached (60 + 220)
  h.press('b', { preview: true });
  h.advance(5000);
  const forA = h.beats.filter((b) => b.id === 'a').map((b) => b.beat);
  assert.deepEqual(forA, ['glance'], 'a never reached consider');
  assert.ok(h.beats.filter((b) => b.id === 'b').map((b) => b.beat).includes('taste'));
  assert.ok(h.beats.every((b, i) => i === 0 || b.gen >= h.beats[i - 1].gen));
});

test('travel: a held key — repeats are travel, no consider until key-up + 250 ms, then exactly one', () => {
  const h = harness();
  h.clock.keyDown({ repeat: false });
  h.clock.change({ id: 0, source: 'key' });
  h.advance(250);
  for (let i = 1; i <= 15; i += 1) {
    h.clock.keyDown({ repeat: true });
    h.clock.change({ id: i, source: 'key', repeat: true });
    h.advance(66);
  }
  assert.ok(h.clock.travelling);
  assert.equal(h.names().filter((n) => n === 'consider').length, 0);
  h.clock.keyUp();
  const upAt = h.t;
  h.advance(200);
  assert.ok(h.clock.travelling, 'still travelling 200 ms after key-up');
  h.advance(3000);
  assert.ok(!h.clock.travelling);
  const names = h.names();
  assert.equal(names.filter((n) => n === 'travel-end').length, 1);
  assert.equal(names.filter((n) => n === 'consider').length, 1, 'exactly one consider');
  const consider = h.beats.find((b) => b.beat === 'consider');
  assert.equal(consider.id, 15);
  assert.ok(consider.at >= upAt + 250, 'never before travel ends');
});

test('travel: 8 taps 150 ms apart are travel; one consider after the last', () => {
  const h = harness();
  for (let i = 0; i < 8; i += 1) {
    h.press(i, { hold: 40 });
    h.advance(110);
  }
  h.advance(3000);
  const names = h.names();
  assert.equal(names[0], 'glance');
  assert.equal(names.filter((n) => n === 'travel').length, 7);
  assert.equal(names.filter((n) => n === 'consider').length, 1);
  assert.equal(h.beats.find((b) => b.beat === 'consider').id, 7);
});

test('tapper at 300 ms: no consider between taps (adaptive dwell), one after the pause', () => {
  const h = harness();
  h.press(0, { hold: 50 });
  h.advance(250);
  const early = h.names().filter((n) => n === 'consider').length; // the first tap cannot know a rhythm follows
  for (let i = 1; i < 10; i += 1) {
    h.press(i, { hold: 50 });
    h.advance(250);
  }
  assert.equal(h.names().filter((n) => n === 'travel').length, 0, '300 ms apart is not travel');
  assert.equal(h.clock.inRhythm, true, 'a 300 ms rhythm: decoded pictures wait for Consider too');
  assert.equal(h.names().filter((n) => n === 'consider').length, early, 'no consider during the rhythm');
  h.advance(3000);
  assert.equal(h.names().filter((n) => n === 'consider').length, early + 1);
  assert.equal(h.beats.filter((b) => b.beat === 'consider').at(-1).id, 9);
});

test('pointer: consider 120 ms after intent, settle 1000, taste after 1500 of a still pointer', () => {
  const h = harness();
  h.clock.change({ id: 'p', source: 'pointer', preview: true });
  h.advance(1000);
  h.clock.poke(); // the pointer moved over the same tile: taste restarts
  h.advance(5000);
  assert.equal(h.beats.find((b) => b.beat === 'consider').at - 1000, 120);
  assert.equal(h.beats.find((b) => b.beat === 'settle').at - 1000, 1000);
  assert.equal(h.beats.find((b) => b.beat === 'taste').at - 1000, 1000 + 1500);
});

test('pointer: once the preview plays, the pointer moving over its title leaves it playing', () => {
  const h = harness();
  h.clock.change({ id: 'p', source: 'pointer', preview: true });
  h.advance(2000);
  assert.ok(h.names().includes('taste'));
  h.clock.poke(); // a hand on the mouse: a small move over the same tile
  h.advance(5000);
  assert.ok(!h.names().includes('interrupt'), `${h.names()}`);
  assert.equal(h.names().filter((name) => name === 'taste').length, 1, 'it is not started again either');
});

test('freeze (hidden / blurred / player open) holds every beat; thaw resumes the remainder', () => {
  const h = harness();
  h.press('a');
  h.clock.freeze('hidden');
  h.advance(10_000);
  assert.deepEqual(h.names(), ['glance']);
  h.clock.thaw('hidden');
  h.advance(240);
  assert.ok(h.names().includes('consider'));
  assert.ok(!h.names().includes('settle'));
  h.advance(2000);
  assert.ok(h.names().includes('settle'));
});

test('interrupt during taste returns to settle; curtain after the clip', () => {
  const h = harness();
  h.press('a', { preview: true });
  h.advance(3000);
  assert.equal(h.clock.state, 'taste');
  assert.equal(h.clock.interrupt(), true);
  assert.equal(h.clock.state, 'settle');
  assert.equal(h.clock.interrupt(), false);
  const g = harness();
  g.press('b', { preview: true });
  g.advance(3000);
  g.clock.curtain();
  assert.equal(g.clock.state, 'settle');
  assert.ok(g.names().includes('curtain'));
});
