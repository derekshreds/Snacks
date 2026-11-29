// core/motion.js createPageTween `within`: a keyboard move on any page zone (focus.js) passes
// the scroll positions that show the new current item whole. A trailing page (a held key, a tween already running) jumps
// to the nearest of them, then glides on; a fresh single press never jumps: one continuous spring that brings the item
// into the window within two frames, then eases out. Without `within` the tween is unchanged.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createPageTween } from '../../renderer/js/core/motion.js';

/** A window-like object: scroll writes are recorded, frames run on demand, the clock is manual. */
function fakeWindow({ scrollY = 0, scrollHeight = 10_000, innerHeight = 1000 } = {}) {
  const writes = [];
  const frames = [];
  let clock = 0;
  const win = {
    scrollY,
    innerHeight,
    document: { scrollingElement: { scrollHeight } },
    performance: { now: () => clock },
    scrollTo({ top }) { win.scrollY = top; writes.push(top); },
    requestAnimationFrame(fn) { frames.push(fn); return frames.length; },
    cancelAnimationFrame() {},
    addEventListener() {},
    advance(ms) { clock += ms; const run = frames.splice(0); for (const fn of run) fn(clock); },
    writes,
  };
  return win;
}

test('without `within` a retarget glides from where the page is (unchanged behaviour)', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(1200);
  assert.deepEqual(win.writes, []); // nothing until the first frame
  win.advance(16);
  assert.ok(win.scrollY > 0 && win.scrollY < 400, `first frame ${win.scrollY}`);
});

test('a held key: `within` jumps a trailing page to the nearest position that shows the item, then glides on', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(1200, { within: [700, 1400], hold: true });
  assert.deepEqual(win.writes, [700]); // in the key's own task: the item is on screen in the next frame
  win.advance(16);
  assert.ok(win.scrollY >= 700 && win.scrollY <= 1200, `glides on from the kept position (${win.scrollY})`);
  for (let k = 0; k < 40; k++) win.advance(16);
  assert.equal(win.scrollY, 1200);
  // Every frame stayed inside the visible range on the way.
  assert.ok(win.writes.every((y) => y >= 700 && y <= 1400), win.writes.join(','));
});

test('a fresh press never jumps: one continuous spring, the item in the window by the second frame, then ease-out', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(1200, { within: [700, 1400] });
  assert.deepEqual(win.writes, [], 'nothing written in the key task (the old lurch wrote 700 here: 58 % in one frame)');
  win.advance(16.7);
  const first = win.scrollY;
  assert.ok(first > 0 && first < 0.45 * 1200, `first frame moves part of the way, not a jump (${first})`);
  win.advance(16.7);
  assert.ok(win.scrollY >= 700, `the item is wholly in the window by the second frame (${win.scrollY})`);
  for (let k = 0; k < 40; k++) win.advance(16.7);
  assert.equal(win.scrollY, 1200);
  // Frame-to-frame deltas never grow: a fast start that only slows down (no jump, then an ease from rest).
  const deltas = [win.writes[0], ...win.writes.slice(1).map((y, i) => y - win.writes[i])];
  for (let i = 1; i < deltas.length; i++) assert.ok(deltas[i] <= deltas[i - 1] + 1, `delta ${i}: ${deltas.join(',')}`);
  assert.ok(Math.max(...deltas) <= 0.45 * 1200, `largest single-frame step ${Math.max(...deltas)} px`);
});

test('a fresh press on the title page (Play → cast row, ~710 px): small first step, in view within two frames', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(710, { within: [320, 1300] });
  win.advance(16.7);
  assert.ok(win.scrollY < 260, `first frame ${win.scrollY} px (was a 320 px jump in the key task)`);
  win.advance(16.7);
  assert.ok(win.scrollY >= 320, `in view by frame 2 (${win.scrollY})`);
});

test('a fresh press whose item is already reachable from rest keeps the plain spring', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(1000, { within: [20, 1400] });
  win.advance(16.7);
  const plain = createPageTween(fakeWindow({ scrollY: 0 }));
  const other = fakeWindow({ scrollY: 0 });
  createPageTween(other).to(1000);
  other.advance(16.7);
  assert.equal(win.scrollY, other.scrollY, 'same first frame as without `within`');
  assert.ok(plain);
});

test('`within` leaves a page that already shows the item alone', () => {
  const win = fakeWindow({ scrollY: 900 });
  const tween = createPageTween(win);
  tween.to(1200, { within: [700, 1400] });
  assert.deepEqual(win.writes, []);
});

test('moving up under a held key: a page trailing below the range jumps to its upper edge', () => {
  const win = fakeWindow({ scrollY: 3000 });
  const tween = createPageTween(win);
  tween.to(1800, { within: [1500, 2100], hold: true });
  assert.deepEqual(win.writes, [2100]);
});

test('moving up with a single press: no jump, in view by the second frame', () => {
  const win = fakeWindow({ scrollY: 3000 });
  const tween = createPageTween(win);
  tween.to(1800, { within: [1500, 2100] });
  assert.deepEqual(win.writes, []);
  win.advance(16.7);
  assert.ok(win.scrollY < 3000 && win.scrollY > 2100, `first frame part of the way (${win.scrollY})`);
  win.advance(16.7);
  assert.ok(win.scrollY <= 2100, `in view by frame 2 (${win.scrollY})`);
});

test('a press while the tween is still running counts as trailing (the clamp holds)', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(400);
  win.advance(16.7);
  const at = win.scrollY;
  tween.to(1600, { within: [900, 1700] });
  assert.equal(win.writes.at(-1), 900, `jumps from ${at} to the range edge while moving`);
});

test('`within` never applies to an instant move (it jumps to the destination)', () => {
  const win = fakeWindow({ scrollY: 0 });
  const tween = createPageTween(win);
  tween.to(1200, { within: [700, 1400], instant: true });
  assert.deepEqual(win.writes, [1200]);
});
