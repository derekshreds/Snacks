// <snacks-grid> keeps the user's place across relayouts: pure anchor geometry.
import test from 'node:test';
import assert from 'node:assert/strict';
import { captureAnchor, restoreScroll, layoutChanged, rowTop, validLayout, FOCUS_MARGIN } from '../../renderer/js/components/grid-anchor.js';

// 1280×720 → 1440×900 on Movies: 6 → 7 columns, taller cells, the toolbar is a little shorter.
const at1280 = { columns: 6, pitch: 330, cellHeight: 306, top: 180, stickyBottom: 150, viewport: 720, bottomInset: 0 };
const at1440 = { columns: 7, pitch: 345, cellHeight: 321, top: 176, stickyBottom: 146, viewport: 900, bottomInset: 0 };

test('layouts: validity and what counts as a change', () => {
  assert.equal(validLayout(at1280), true);
  assert.equal(validLayout({ ...at1280, columns: 0 }), false);
  assert.equal(validLayout(null), false);
  assert.equal(layoutChanged(at1280, { ...at1280 }), false);
  assert.equal(layoutChanged(at1280, { ...at1280, pitch: 330.3 }), false, 'sub-pixel noise is not a relayout');
  assert.equal(layoutChanged(at1280, { ...at1280, viewport: 900 }), false, 'a taller window alone moves nothing');
  assert.equal(layoutChanged(at1280, at1440), true);
  assert.equal(layoutChanged(at1280, { ...at1280, top: 220 }), true, 'content above the grid changed height');
  assert.equal(layoutChanged(null, at1440), false, 'first measurement: nothing to restore');
});

test('a focused card keeps its place on screen through a resize', () => {
  const index = 522; // row 87 at 6 columns
  const scrollY = rowTop(at1280, index) - 300; // the card's top is 300 px down the viewport
  const anchor = captureAnchor(at1280, scrollY, index);
  assert.deepEqual(anchor, { kind: 'focus', index, y: 300 });
  const top = restoreScroll(anchor, at1440);
  assert.equal(rowTop(at1440, index) - top, 300, 'same viewport y at 7 columns');
});

test('a focused card that would end up under a bar is pulled fully into view', () => {
  const index = 600;
  const scrollY = rowTop(at1280, index) - 560; // low on a 720 px screen, still visible
  const anchor = captureAnchor(at1280, scrollY, index);
  const smaller = { ...at1440, viewport: 640, bottomInset: 90 }; // shorter window + music dock
  const y = rowTop(smaller, index) - restoreScroll(anchor, smaller);
  assert.ok(y >= smaller.stickyBottom + FOCUS_MARGIN, `below the toolbar (${y})`);
  assert.ok(y + smaller.cellHeight <= smaller.viewport - smaller.bottomInset - FOCUS_MARGIN, `above the dock (${y})`);
});

test('without a visible focused card, the first row under the toolbar stays first', () => {
  const scrollY = 95_224;
  const offscreenFocus = 3;
  const anchor = captureAnchor(at1280, scrollY, offscreenFocus);
  assert.equal(anchor.kind, 'row', 'an off-screen focused card does not drag the view');
  const covered = scrollY + at1280.stickyBottom - at1280.top;
  assert.equal(anchor.index, Math.floor(covered / at1280.pitch) * 6);
  const top = restoreScroll(anchor, at1440);
  const firstVisible = Math.floor((top + at1440.stickyBottom - at1440.top) / at1440.pitch) * 7;
  assert.ok(Math.abs(firstVisible - anchor.index) < 7, `first visible ${firstVisible} vs ${anchor.index}`);
  // Round trip back to 1280 lands within one row (a 7-column row straddles two 6-column rows).
  const back = restoreScroll(captureAnchor(at1440, top), at1280);
  assert.ok(Math.abs(back - scrollY) <= at1280.pitch, `${back} vs ${scrollY}`);
});

test('more columns near the end (1280 → 1920): computed from the scroll position before the resize', () => {
  const at1920 = { columns: 9, pitch: 345, cellHeight: 321, top: 176, stickyBottom: 146, viewport: 1080, bottomInset: 0 };
  const index = 3000; // T…, not the end of a 3,200-title catalog
  const scrollY = rowTop(at1280, index) - 400;
  const top = restoreScroll(captureAnchor(at1280, scrollY, index), at1920);
  assert.equal(rowTop(at1920, index) - top, 400);
});

test('at the top of the page nothing is restored', () => {
  assert.equal(captureAnchor(at1280, 0), null);
  assert.equal(captureAnchor(at1280, 20), null, 'the grid start is still visible under the toolbar');
  assert.equal(restoreScroll(null, at1440), null);
  assert.equal(restoreScroll(captureAnchor(at1280, 5000), { ...at1440, columns: 0 }), null, 'invalid layout');
});
