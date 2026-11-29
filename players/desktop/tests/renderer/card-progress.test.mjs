// A card's progress is the played version's (components/card.js leafProgress, which no other test reaches). A title with two versions — a 100-minute extended cut (the leaf's own length) and a
// 50-minute theatrical one — played 25 minutes into the theatrical cut is half watched, not a quarter: the server names the
// played version's length in the user state (`userState.durationSeconds`); an older server does not,
// and the leaf's own length stands. Driven through the real card.js — leafProgress and the poster / landscape cards' progress
// bars, read off their lit templates — with the user state in the app's real store. card.js imports lit-html (renderer
// vendor), which touches the DOM at load: the few globals it reads there are stubbed (nothing is rendered).
import test from 'node:test';
import assert from 'node:assert/strict';

globalThis.document ??= { documentElement: { hasAttribute: () => false, getAttribute: () => null, dataset: {} }, createTreeWalker: () => ({}), createElement: () => ({ setAttribute() {}, content: {} }), createComment: () => ({}), createTextNode: () => ({}) };
globalThis.HTMLElement ??= class {};
globalThis.customElements ??= { define() {}, get() {} };
globalThis.getComputedStyle ??= () => ({ fontSize: '16px' }); // components/artwork.js: the root font size, for its widths
globalThis.requestAnimationFrame ??= () => 0; // (and forgets it at the next frame)
globalThis.devicePixelRatio ??= 1;
const { leafProgress, posterCard, landscapeCard } = await import('../../renderer/js/components/card.js');
const { userState } = await import('../../renderer/js/core/store.js');

const EXTENDED = 6000; // the leaf's own length (its longest version)
const THEATRICAL = 3000; // the version the position was saved in
const movie = (id, extra = {}) => ({ id, type: 'movie', title: `Film ${id}`, durationSeconds: EXTENDED, available: true, artwork: {}, ...extra });

/** The value the card's progress bar shows (aria-valuenow, a percentage), found in its lit template; null without a bar. */
function barPercent(template) {
  const seen = new Set();
  const walk = (value) => {
    if (!value || typeof value !== 'object' || seen.has(value)) return null;
    seen.add(value);
    if (Array.isArray(value.strings) && Array.isArray(value.values)) {
      const at = value.strings.findIndex((text) => text.includes('role="progressbar"'));
      if (at >= 0) return value.values[at]; // the first binding after the role: aria-valuenow
      for (const inner of value.values) {
        const found = walk(inner);
        if (found !== null) return found;
      }
      return null;
    }
    if (Array.isArray(value)) for (const inner of value) { const found = walk(inner); if (found !== null) return found; }
    return null;
  };
  return walk(template);
}

test('leafProgress: the played version\'s length when the server names it — half of the theatrical cut is 0.5, not the extended cut\'s 0.25; an older server (no durationSeconds in the state) keeps the leaf\'s own', () => {
  const item = movie(7001);
  assert.equal(leafProgress(item, { positionSeconds: 1500, durationSeconds: THEATRICAL, completed: false }), 0.5);
  assert.equal(leafProgress(item, { positionSeconds: 1500, completed: false }), 0.25, 'no played length: the leaf\'s');
  assert.equal(leafProgress(item, { positionSeconds: 1500, durationSeconds: 0, completed: false }), 0.25, 'a zero length is no length');
  assert.equal(leafProgress(item, { positionSeconds: 1500, durationSeconds: THEATRICAL, completed: true }), 0, 'finished: no bar');
  assert.equal(leafProgress(item, { positionSeconds: 0, durationSeconds: THEATRICAL, completed: false }), 0, 'not started');
  assert.equal(leafProgress(item, null), 0);
  assert.equal(leafProgress(movie(7002, { durationSeconds: null, runtimeMinutes: 100 }), { positionSeconds: 1500, durationSeconds: THEATRICAL, completed: false }), 0.5, 'a leaf known by its runtime only: still the played version\'s');
});

test('the poster and landscape cards draw that progress: the user state from the store (as /home or an event brought it) → a bar at 50 %, not 25 %', () => {
  const item = movie(7003);
  userState.set(item.id, { positionSeconds: 1500, durationSeconds: THEATRICAL, completed: false });
  assert.equal(barPercent(posterCard(item)), 50, 'poster card');
  assert.equal(barPercent(landscapeCard(item)), 50, 'landscape card');
  const older = movie(7004);
  userState.set(older.id, { positionSeconds: 1500, completed: false });
  assert.equal(barPercent(posterCard(older)), 25, 'an older server\'s state: the leaf\'s length');
  const done = movie(7005);
  userState.set(done.id, { positionSeconds: 2900, durationSeconds: THEATRICAL, completed: true });
  assert.equal(barPercent(posterCard(done)), null, 'finished: no bar');
});
