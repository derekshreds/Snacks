// "Previously" after the player closes over Home: one rebuild of its frames per strip it draws (not
// 2 rebuilds / 12 trickplay src sets after a close, the thaw's and the server's echo of the DELETE's — the same
// five frames, keyed by the raw stop: 1294 from the player's optimistic write, 1294.068 from the server).
// The real components/filmstrip.js on the small DOM (tests/renderer/fixtures/mini-dom.mjs), fed by the real home-model.js
// pickupFilmstrip and keyed by the key showFilmstrip computes in home.js — its `const key = …;` line and the filmstripKey
// it calls, read from home.js and run here (home.js itself imports the whole app: lit, the music engine, the store), so a
// change to either is what this case runs. Rebuilds are counted as the live suite's Home behind the player case counts them: replaced children of the strip's
// frames element, and src sets of trickplay images.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createDom } from './fixtures/mini-dom.mjs';

const HOME = readFileSync(new URL('../../renderer/js/views/home.js', import.meta.url), 'utf8');

/** home.js's top-level `function <name>(…) { … }`, as a function (it must be pure: nothing of home.js's scope is there). */
function homeFunction(name) {
  const start = HOME.indexOf(`\nfunction ${name}(`);
  assert.ok(start >= 0, `home.js defines ${name}`);
  const end = HOME.indexOf('\n}\n', start);
  return new Function(`return (${HOME.slice(start + 1, end + 2)});`)();
}

/** showFilmstrip's key, as home.js computes it: (item, strip, userState) → key. */
function homeStripKey() {
  const start = HOME.indexOf('\n  function showFilmstrip(current, { instant = false } = {}) {');
  assert.ok(start >= 0, 'home.js has showFilmstrip');
  const line = /\n\s*const key = (.+);\n/.exec(HOME.slice(start, HOME.indexOf('\n  }\n', start)));
  assert.ok(line, 'showFilmstrip computes the strip\'s key');
  const run = new Function('item', 'strip', 'userState', 'filmstripKey', `return ${line[1]};`);
  const filmstripKey = HOME.includes('\nfunction filmstripKey(') ? homeFunction('filmstripKey') : null;
  return (item, strip, userState) => run(item, strip, userState, filmstripKey);
}

const HEX = (digit) => digit.repeat(64);
const SHEETS = [`/api/media/v1/trickplay/${HEX('a')}.jpg`, `/api/media/v1/trickplay/${HEX('b')}.jpg`];
const FRAME_OLD = `/api/media/v1/artwork/${HEX('c')}`; // the resume frame of the stop before this play (21:10)
const FRAME_NEW = `/api/media/v1/artwork/${HEX('d')}`; // the one the server makes a moment after this play ended
// 100 tiles of 10 s per sheet: 21:10 → 21:34 stays on the second sheet.
const CARD = { id: 48, type: 'movie', title: 'Forty-Eight', trickplay: { intervalSeconds: 10, tileWidth: 320, tileHeight: 180, columns: 10, rows: 10, sheets: SHEETS, timeOffsetSeconds: 0 } };

test('after the player closes over Home, "Previously" is rebuilt once: the server\'s echo of the stop the thaw showed rebuilds nothing; a new resume frame swaps the stop\'s picture alone; a stop in another frame swaps the strip in place', async () => {
  const dom = createDom();
  dom.install();
  globalThis.devicePixelRatio = 1;
  const counts = { rebuilds: 0, frameSrc: 0, sheetSrc: 0, fades: 0 };
  // The browser parts filmstrip.js uses that the small DOM lacks: createElement (className, replaceChildren, an <img>'s
  // src) and Image (the sheet cache's loads and the stop frame's decode).
  const make = (tag, counter) => {
    const element = dom.el(tag);
    Object.defineProperty(element, 'className', { get() { return this.getAttribute('class') ?? ''; }, set(value) { this.setAttribute('class', value); } });
    element.replaceChildren = (...nodes) => {
      if (element.className === 'stage-filmstrip-frames') counts.rebuilds += 1;
      for (const child of [...element.children]) child.remove();
      element.append(...nodes);
    };
    element.animate = () => {
      if (element.className === 'stage-filmstrip') counts.fades += 1;
      return { cancel() {}, finished: Promise.resolve() };
    };
    if (counter) {
      Object.defineProperty(element, 'src', { set(value) { this.url = value; if (/\/trickplay\//.test(value)) counts[counter] += 1; }, get() { return this.url; } });
      element.decode = () => Promise.resolve();
    }
    return element;
  };
  dom.document.createElement = (tag) => make(tag, tag === 'img' ? 'frameSrc' : null);
  globalThis.Image = function Image() { return make('img', 'sheetSrc'); };
  try {
    const { createFilmstrip } = await import('../../renderer/js/components/filmstrip.js');
    const { pickupFilmstrip } = await import('../../renderer/js/views/home-model.js');
    const { homeGeometry } = await import('../../renderer/js/views/home-geometry.js');
    const { clearSheets } = await import('../../renderer/js/player/trickplay.js');
    const keyOf = homeStripKey();
    const g = homeGeometry({ width: 1920, height: 1080 });
    const host = dom.el('div');
    dom.root.append(host);
    const filmstrip = createFilmstrip(host, { geometry: g });
    let state = null;
    const userState = { of: () => state };
    /** showFilmstrip for the settled Continue title, unfrozen: the strip for `next`, under home.js's key. */
    const show = (next, { instant = false } = {}) => {
      state = next;
      const strip = pickupFilmstrip(CARD, userState.of(CARD), { count: g.filmstrip.count });
      const key = keyOf(CARD, strip, userState);
      return filmstrip.show({ key, ...strip, onPick() {} }, { isCurrent: () => true, instant });
    };
    const reset = () => Object.assign(counts, { rebuilds: 0, frameSrc: 0, sheetSrc: 0, fades: 0 });
    const stopLabel = () => host.querySelector('[data-stop] .stage-filmstrip-time')?.textContent;

    // Home before the player: the 21:10 stop, its resume frame.
    assert.equal(await show({ positionSeconds: 1270.4, resumeFrame: FRAME_OLD }), true);
    assert.equal(stopLabel(), '21:10');
    reset();
    // The close: the player's optimistic write (a whole second, the previous stop's picture), its sheets dropped
    // (clearSheets); the thaw shows it at once, then the user-state subscription shows the same state again.
    clearSheets();
    assert.equal(await show({ positionSeconds: 1294, resumeFrame: FRAME_OLD }, { instant: true }), true);
    assert.equal(await show({ positionSeconds: 1294, resumeFrame: FRAME_OLD }), true);
    assert.equal(stopLabel(), '21:30');
    assert.deepEqual(counts, { rebuilds: 1, frameSrc: 4, sheetSrc: 1, fades: 0 }, 'the thaw: one rebuild in place (four frames from the sheet, the stop from its resume frame)');
    // The server's echo of the DELETE: the same stop to the millisecond, the previous stop's picture still (the server's
    // rule until the new frame exists). Same frames: nothing is rebuilt (a second rebuild here would make 12 src sets in all).
    reset();
    assert.equal(await show({ positionSeconds: 1294.068, resumeFrame: FRAME_OLD, lastPlayedAt: '2026-11-07T12:56:10.000Z' }), true);
    assert.deepEqual(counts, { rebuilds: 0, frameSrc: 0, sheetSrc: 0, fades: 0 }, 'the echo of a stop already shown rebuilds nothing');
    // A real change still swaps in place, never faded or hidden: the new resume frame; a stop in another frame.
    assert.equal(await show({ positionSeconds: 1294.068, resumeFrame: FRAME_NEW }), true);
    assert.deepEqual(counts, { rebuilds: 0, frameSrc: 0, sheetSrc: 0, fades: 0 }, 'the new resume frame: only the stop\'s picture swapped — the strip is not rebuilt, its four sheet frames not set again (no second rebuild after a close)');
    assert.equal(host.querySelector('[data-stop] .stage-filmstrip-still')?.url, `${FRAME_NEW}?w=185`);
    reset();
    assert.equal(await show({ positionSeconds: 1301.2, resumeFrame: FRAME_NEW }), true);
    assert.equal(counts.rebuilds, 1, 'a stop in the next frame is a new strip');
    assert.equal(stopLabel(), '21:40');
    assert.equal(counts.fades, 0);
    assert.equal(filmstrip.shown, true);
  } finally {
    delete globalThis.Image;
  }
});
