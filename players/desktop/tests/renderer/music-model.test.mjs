// Music geometry and queue maths (renderer/js/views/music-model.js, DOM-free): the cover boxes mirror
// css/music.css and land on even CSS px; a cover asks for exactly the file its box needs; the queue scrolls the
// least that shows the target row and its neighbours ahead.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  heroCoverWidth, nowPlayingCoverWidth, coverRequestWidth, queueRevealTop,
} from '../../renderer/js/views/music-model.js';

const even = (n) => n % 2 === 0;

test('heroCoverWidth mirrors round(clamp(11rem, 21vw, 19rem), 2px) at every root step', () => {
  assert.equal(heroCoverWidth({ viewportWidth: 1280, rootPx: 16 }), 268); // 21vw = 268.8 → 268
  assert.equal(heroCoverWidth({ viewportWidth: 1920, rootPx: 17 }), 324); // capped at 19rem = 323 → 324
  assert.equal(heroCoverWidth({ viewportWidth: 2560, rootPx: 19 }), 362); // 19rem = 361 → 362
  assert.equal(heroCoverWidth({ viewportWidth: 3840, rootPx: 24 }), 456); // 19rem = 456
  assert.equal(heroCoverWidth({ viewportWidth: 820, rootPx: 16 }), 176); // floor 11rem
  assert.equal(heroCoverWidth({ viewportWidth: 1920, rootPx: 23 }), 404); // TV: 21vw = 403.2 → 404
  assert.equal(heroCoverWidth({ viewportWidth: 700, rootPx: 16 }), 256, 'narrow: min(16rem, 70vw)');
  for (const [w, r] of [[1280, 16], [1600, 16], [1920, 17], [2560, 19], [3840, 24], [1920, 23], [3840, 32.4]]) {
    assert.ok(even(heroCoverWidth({ viewportWidth: w, rootPx: r })), `${w}@${r} is even`);
  }
});

test('nowPlayingCoverWidth mirrors --np-cover-w (queue open, narrow and short windows)', () => {
  assert.equal(nowPlayingCoverWidth({ viewportWidth: 1920, viewportHeight: 1080 }), 604); // 56vh = 604.8
  assert.equal(nowPlayingCoverWidth({ viewportWidth: 1920, viewportHeight: 1080, queueOpen: true }), 538); // 28vw = 537.6
  assert.equal(nowPlayingCoverWidth({ viewportWidth: 1280, viewportHeight: 1440 }), 460); // 36vw = 460.8
  assert.equal(nowPlayingCoverWidth({ viewportWidth: 900, viewportHeight: 800 }), 304, 'narrow: min(38vh, 60vw)');
  assert.equal(nowPlayingCoverWidth({ viewportWidth: 1600, viewportHeight: 600 }), 288, 'short: min(48vh, 30vw)');
  for (const size of [[1920, 1080], [2560, 1440], [3840, 2160], [1280, 800]]) {
    for (const queueOpen of [false, true]) {
      assert.ok(even(nowPlayingCoverWidth({ viewportWidth: size[0], viewportHeight: size[1], queueOpen })));
    }
  }
});

test('coverRequestWidth asks for the box × DPR, snapped up to a served width', () => {
  assert.equal(coverRequestWidth({ cssWidth: 324, dpr: 2 }), 780); // 648 → 780
  assert.equal(coverRequestWidth({ cssWidth: 604, dpr: 2 }), 1280); // 1208 → 1280
  assert.equal(coverRequestWidth({ cssWidth: 604, dpr: 1.5 }), 1280); // 906 → 1280
  assert.equal(coverRequestWidth({ cssWidth: 456, dpr: 1 }), 500);
  assert.equal(coverRequestWidth({ cssWidth: 1209, dpr: 2 }), 2560, 'a 4K box can ask past 1280');
  assert.equal(coverRequestWidth({ cssWidth: 300, dpr: 0 }), 342, 'a missing DPR counts as 1');
});

test('queueRevealTop scrolls the least that shows the row and one neighbour, in whole pixels', () => {
  const base = { rowHeight: 60, viewportHeight: 600, total: 40 };
  assert.equal(queueRevealTop({ ...base, index: 3, direction: 1, scrollTop: 0 }), 0, 'already in view: stay');
  assert.equal(queueRevealTop({ ...base, index: 9, direction: 1, scrollTop: 0 }), 60, 'down: row 10 peeks at the bottom');
  assert.equal(queueRevealTop({ ...base, index: 10, direction: 1, scrollTop: 60 }), 120, 'each step down moves one row');
  assert.equal(queueRevealTop({ ...base, index: 5, direction: -1, scrollTop: 300 }), 240, 'up: row 4 peeks at the top');
  assert.equal(queueRevealTop({ ...base, index: 39, direction: 1, scrollTop: 0 }), 1800, 'the end clamps to the list');
  assert.equal(queueRevealTop({ ...base, index: 0, direction: -1, scrollTop: 500 }), 0, 'the start clamps to 0');
  assert.equal(queueRevealTop({ ...base, index: 20, direction: 0, scrollTop: 0 }), 660, 'no direction: just the row');
  assert.equal(queueRevealTop({ rowHeight: 60, viewportHeight: 90, total: 40, index: 5, direction: 1, scrollTop: 0 }), 300, 'tiny viewport: the row at the top');
  assert.equal(queueRevealTop({ rowHeight: 0, viewportHeight: 600, total: 40, index: 5, scrollTop: 12.4 }), 12, 'unmeasured: stay');
  assert.equal(queueRevealTop({ ...base, index: 7, direction: 1, ahead: 3, scrollTop: 0 }), 60, 'a held key keeps three rows ahead in view');
  assert.equal(queueRevealTop({ ...base, index: 7, direction: -1, ahead: 3, scrollTop: 300 }), 240, 'three rows ahead going up');
  assert.equal(queueRevealTop({ ...base, index: 38, direction: 1, ahead: 3, scrollTop: 0 }), 1800, 'the lead clamps at the end');
});
