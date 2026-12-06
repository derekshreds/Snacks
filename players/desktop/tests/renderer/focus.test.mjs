// Spatial navigation geometry (core/focus.js): direction picking and goal-x row entry.
import test from 'node:test';
import assert from 'node:assert/strict';
import { pickInDirection, pickNearestX } from '../../renderer/js/core/focus.js';

const rect = (left, top, width = 100, height = 150) => ({ left, top, width, height, right: left + width, bottom: top + height });
const at = (name, ...args) => ({ name, rect: rect(...args) });

test('pickInDirection prefers the neighbour in line over a closer diagonal one', () => {
  const from = rect(200, 200);
  const candidates = [
    at('right-in-line', 340, 200),
    at('right-diagonal', 320, 360), // nearer horizontally, but on the next row
    at('left', 60, 200),
  ];
  assert.equal(pickInDirection(from, 'right', candidates).name, 'right-in-line');
  assert.equal(pickInDirection(from, 'left', candidates).name, 'left');
});

test('pickInDirection ignores candidates behind or level with the origin', () => {
  const from = rect(200, 200);
  assert.equal(pickInDirection(from, 'up', [at('below', 200, 400), at('same-row', 340, 200)]), null);
  assert.equal(pickInDirection(from, 'down', [at('below', 200, 400), at('above', 200, 0)]).name, 'below');
});

test('pickInDirection moving down picks the overlapping column, not just the nearest centre', () => {
  const from = rect(200, 0);
  const row = [at('a', 0, 200), at('b', 180, 200), at('c', 360, 200)];
  assert.equal(pickInDirection(from, 'down', row).name, 'b');
});

test('pickNearestX enters a row at the item under the goal x', () => {
  const row = [at('a', 0, 0), at('b', 120, 0), at('c', 240, 0), at('d', 360, 0)];
  assert.equal(pickNearestX(300, row).name, 'c');
  assert.equal(pickNearestX(-50, row).name, 'a');
  assert.equal(pickNearestX(9999, row).name, 'd');
  assert.equal(pickNearestX(10, []), null);
});

// ---- The engine on a small DOM ------------------------------------------------------------------------------------------
// tests/renderer/fixtures/mini-dom.mjs: elements, selectors and test-given rects; every rect read is counted.
import { createDom } from './fixtures/mini-dom.mjs';
import {
  moveFocus, focusElement, setCurrent, currentElement, entryTarget, beginVisit, restoreFocusState, describeFocus,
  focusZoneIndex, warmZone, focusReturn, focusReturnFirst, revealCaret, onKeyMove,
} from '../../renderer/js/core/focus.js';
import { attachTrack } from '../../renderer/js/core/track.js';

/** A fresh document, installed as the globals focus.js reads; keyboard modality unless told otherwise. */
function page({ input = 'keyboard', width = 1920, height = 1080 } = {}) {
  const dom = createDom({ width, height });
  dom.install();
  globalThis.requestAnimationFrame = () => 0;
  globalThis.cancelAnimationFrame = () => {};
  globalThis.ResizeObserver = class { observe() {} disconnect() {} unobserve() {} };
  if (input) dom.document.documentElement.setAttribute('data-input', input);
  setCurrent(null);
  dom.document.activeElement = dom.document.body;
  beginVisit(); // each test is a new visit: no zone memory from the one before (the router does this on every mount)
  return dom;
}

/**
 * The Movies grid as grid.js renders it: `count` cells of `cols` columns (pitch 400, cell 288 wide), the first `loaded`
 * with a card link, the rest pending skeletons; data-focus-cols / data-focus-pitch published. Zone top at `top`.
 */
function grid(dom, { count = 3000, loaded = 360, cols = 6, top = 300, left = 96 } = {}) {
  const zone = dom.el('div', { class: 'sparse-grid', 'data-focus-zone': 'grid', 'data-focus-zone-key': 'grid', 'data-focus-collection': true,
    'data-focus-cols': cols, 'data-focus-pitch': 400 });
  zone.append(dom.el('div', { class: 'grid-sizer', inert: true }));
  const cards = [];
  for (let index = 0; index < count; index++) {
    const cell = dom.el('div', { class: 'grid-cell', 'data-index': index, 'data-current-host': true, 'data-pending': index >= loaded });
    const box = { left: left + (index % cols) * 288, top: top + Math.floor(index / cols) * 400, width: 272, height: 380 };
    dom.layout(cell, box);
    if (index < loaded) {
      const card = dom.el('a', { class: 'card-link', href: `#/movie/${index}`, 'data-focus-key': `item-${index}`, 'data-look': 'tile' });
      dom.layout(card, box);
      cell.append(card);
      cards.push(card);
    }
    zone.append(cell);
  }
  dom.layout(zone, { left, top, width: cols * 288, height: Math.ceil(count / cols) * 400 });
  return { zone, cards };
}

/** The A–Z rail: a column of letter buttons on the right. */
function alphabet(dom) {
  const zone = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'alpha' });
  const letters = ['A', 'B', 'C', 'D'].map((letter, index) => dom.layout(dom.el('button', { 'data-focus-key': `alpha:${letter}` }), { left: 1860, top: 400 + index * 40, width: 40, height: 36 }));
  zone.append(...letters);
  dom.layout(zone, { left: 1860, top: 400, width: 40, height: 160 });
  return { zone, letters };
}

test('entering a 3,000-cell grid reads ≤ 2 rects to choose its card, with and without memory', () => {
  const dom = page();
  const { zone, cards } = grid(dom);
  const { zone: rail, letters } = alphabet(dom);
  dom.root.append(zone, rail);
  // No memory: the column nearest the rail, the row nearest the letter's middle (row 0 here: letter B at 440–476).
  dom.reads.reset();
  const from = letters[1].getBoundingClientRect();
  dom.reads.reset();
  assert.equal(entryTarget(zone, 'left', from), cards[5], 'the last column of the row in line with the source');
  assert.ok(dom.reads.inside(zone) <= 2, `rect reads inside the grid: ${dom.reads.inside(zone)}`);
  // Memory: the card focused last there, on screen.
  focusElement(cards[7], { source: 'key' });
  dom.reads.reset();
  assert.equal(entryTarget(zone, 'left', from), cards[7], 'its memory');
  assert.ok(dom.reads.inside(zone) <= 2, `rect reads with memory: ${dom.reads.inside(zone)}`);
});

test('rail → grid by key: no card but the one landed on is measured, whatever the number of cards loaded', () => {
  const dom = page();
  const { zone, cards } = grid(dom, { loaded: 600 });
  const { zone: rail, letters } = alphabet(dom);
  dom.root.append(zone, rail);
  focusElement(letters[1], { source: 'key' });
  dom.reads.reset();
  assert.equal(moveFocus('left'), true);
  assert.equal(dom.document.activeElement, cards[5]);
  assert.equal(currentElement(), cards[5]);
  const measured = dom.reads.elements(zone).filter((element) => element !== zone && element !== cards[5] && element !== cards[5].parentElement);
  assert.deepEqual(measured, [], 'no other card or cell read');
  assert.ok(dom.reads.inside(zone) <= 6, `reads in the grid for the whole move: ${dom.reads.inside(zone)}`);
});

test('onKeyMove: each key move that lands somewhere new is told once; a move with nothing that way is not', () => {
  const dom = page();
  const { zone: rail, letters } = alphabet(dom);
  dom.root.append(rail);
  focusElement(letters[1], { source: 'key' });
  const moves = [];
  const stop = onKeyMove((direction, element) => moves.push([direction, element]));
  try {
    assert.equal(moveFocus('down'), true);
    assert.deepEqual(moves, [['down', letters[2]]]);
    moveFocus('right'); // nothing to the right of the rail: a nudge, focus stays
    assert.equal(dom.document.activeElement, letters[2]);
    assert.equal(moves.length, 1, 'no move, no tick');
    focusElement(letters[0], { source: 'key' }); // the app moving focus is not a key move
    assert.equal(moves.length, 1);
  } finally {
    stop();
  }
  moveFocus('down');
  assert.equal(moves.length, 1, 'unsubscribed');
});

test('a grid entered over a pending row steps to the nearest loaded card; a pending page is never entered', () => {
  const dom = page();
  const { zone, cards } = grid(dom, { loaded: 6, top: -1000 }); // rows 0..: row 3 (top 200) is the first in view
  const { zone: rail, letters } = alphabet(dom);
  dom.root.append(zone, rail);
  const from = letters[0].getBoundingClientRect();
  const target = entryTarget(zone, 'left', from);
  assert.equal(target, cards[5], 'row 3 is pending: the nearest loaded card (index 5)');
});

test('a fresh visit forgets the view zones\' memory and keeps the chrome\'s; entering then lands by goal x', () => {
  const dom = page();
  const chrome = dom.el('div', { class: 'app-chrome' });
  const topbar = dom.el('nav', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'topbar' });
  const tabs = [0, 1, 2].map((index) => dom.layout(dom.el('a', { href: `#/t${index}`, 'data-focus-key': `tab:${index}` }), { left: 100 + index * 120, top: 20, width: 100, height: 40 }));
  topbar.append(...tabs);
  dom.layout(topbar, { left: 100, top: 20, width: 340, height: 40 });
  chrome.append(topbar);
  const view = (dom.el('main', { id: 'view' }));
  dom.root.append(chrome, view);
  const row = () => {
    const zone = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'shelf:related' });
    const items = Array.from({ length: 10 }, (_, index) => dom.layout(dom.el('a', { href: `#/m${index}`, 'data-focus-key': `related:${index}` }), { left: 96 + index * 200, top: 400, width: 180, height: 270 }));
    zone.append(...items);
    dom.layout(zone, { left: 96, top: 400, width: 2000, height: 270 });
    return { zone, items };
  };
  // Visit 1: card 7 of the row is focused (remembered), and a top-bar tab.
  const first = row();
  view.append(first.zone);
  focusElement(first.items[7], { source: 'key' });
  focusElement(tabs[0], { source: 'key' });
  // Visit 2 (a fresh mount: new elements, same keys). Without beginVisit the old memory (related:7) would be trusted.
  first.zone.remove();
  const second = row();
  view.append(second.zone);
  beginVisit();
  focusElement(tabs[0], { source: 'key' });
  moveFocus('down');
  assert.equal(dom.document.activeElement, second.items[0], 'the item under the goal x, not the old visit\'s card 7');
  // The chrome's memory survives the visit: back up into the top bar lands on the tab it left.
  focusElement(tabs[2], { source: 'key' });
  focusElement(second.items[0], { source: 'key' });
  beginVisit();
  moveFocus('up');
  assert.equal(dom.document.activeElement, tabs[2], 'the top bar remembers its tab across visits');
});

/** A Home-like tracked row: 12 tiles of pitch 200 in a 1000-px viewport; the track registered with track.js. */
function trackedRow(dom, key = 'rail:spotlight') {
  const host = dom.el('section');
  const viewport = dom.el('div', { 'data-track-viewport': true });
  const zone = dom.el('div', { role: 'list', 'data-focus-zone': 'row', 'data-focus-zone-key': key, 'data-focus-track': true });
  const items = Array.from({ length: 12 }, (_, index) => {
    const item = dom.el('div', { role: 'listitem' });
    Object.assign(item, { offsetLeft: index * 200, offsetWidth: 180 });
    const tile = dom.layout(dom.el('a', { href: `#/i${index}`, 'data-focus-key': `${key}:${index}` }), { left: index * 200, top: 600, width: 180, height: 100 });
    item.append(tile);
    return item;
  });
  zone.append(...items);
  viewport.append(zone);
  host.append(viewport);
  Object.assign(viewport, { clientWidth: 1000 });
  dom.layout(viewport, { left: 0, top: 600, width: 1000, height: 100 });
  dom.layout(zone, { left: 0, top: 600, width: 2400, height: 100 });
  const track = attachTrack({ host, viewport, track: zone, items: () => [...zone.children] });
  return { host, zone, track, tiles: items.map((item) => item.children[0]) };
}

test('Back restores a tracked row\'s item and offset; a remembered item outside the track window is not trusted', () => {
  const dom = page();
  const actions = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'home-actions' });
  const play = dom.layout(dom.el('button', { 'data-focus-key': 'home:play' }), { left: 20, top: 300, width: 160, height: 56 });
  actions.append(play);
  dom.layout(actions, { left: 20, top: 300, width: 400, height: 56 });
  const row = trackedRow(dom);
  dom.root.append(actions, row.host);
  // Back: the snapshot re-seeds memory (tile 7) and the offset that showed it (6 pitches).
  beginVisit();
  restoreFocusState({ zones: { 'rail:spotlight': { itemKey: 'rail:spotlight:7', offset: 1200, anchorSlot: 1 } } });
  assert.equal(row.track.offset, 1200);
  focusElement(play, { source: 'key' });
  moveFocus('down');
  assert.equal(dom.document.activeElement, row.tiles[7], 'Back: the remembered tile, shown at the restored offset');
  // The same memory with the track at 0 (a fresh visit that somehow kept it): tile 7 is outside the window.
  row.track.restore({ offset: 0 });
  focusElement(play, { source: 'key' });
  restoreFocusState({ zones: { 'rail:spotlight': { itemKey: 'rail:spotlight:7' } } });
  moveFocus('down');
  assert.equal(dom.document.activeElement, row.tiles[0], 'the tile under the goal x, not a glide of 7 pitches');
});

test('the first arrow after pointer use: an off-screen caret hands over to what is on screen, no page scroll', () => {
  const dom = page({ input: 'pointer' });
  const actions = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'detail-actions' });
  const play = dom.layout(dom.el('button', { 'data-focus-key': 'detail:play' }), { left: 96, top: 200, width: 160, height: 56 });
  actions.append(play);
  dom.layout(actions, { left: 96, top: 200, width: 600, height: 56 });
  const cast = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cast' });
  const people = [0, 1, 2, 3].map((index) => dom.layout(dom.el('a', { href: `#/p${index}`, 'data-focus-key': `cast:${index}` }), { left: 96 + index * 220, top: 500, width: 200, height: 200 }));
  cast.append(...people);
  dom.layout(cast, { left: 96, top: 500, width: 880, height: 200 });
  dom.root.append(actions, cast);
  // Hover Play (current + focus), the pointer leaves it (nothing current), the wheel scrolls Play away.
  focusElement(play, { source: 'pointer' });
  setCurrent(null);
  dom.layout(play, { left: 96, top: -362, width: 160, height: 56 });
  dom.layout(actions, { left: 96, top: -362, width: 600, height: 56 });
  dom.document.documentElement.setAttribute('data-input', 'keyboard'); // the key's capture listener
  assert.equal(moveFocus('down'), true);
  assert.notEqual(currentElement(), play, 'the hidden caret is not lit');
  assert.ok(people.includes(currentElement()), 'an item on screen is lit');
  assert.equal(dom.document.activeElement, currentElement(), 'and focused, so the next arrow moves from it');
  assert.deepEqual(dom.scrolls, [], 'no page scroll');
});

test('the first arrow after pointer use: a caret at least half on screen is lit where it is, cut or not, with no page scroll', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const rows = [0, 1, 2].map((index) => dom.layout(dom.el('a', { href: `#/e${index}`, 'data-focus-key': `ep:${index}` }), { left: 96, top: 200 + index * 160, width: 800, height: 150 }));
  column.append(...rows);
  dom.layout(column, { left: 96, top: 200, width: 800, height: 480 });
  dom.root.append(chrome, column);
  const hoverAway = () => { // hovered (focus follows), then the pointer left it: focused, nothing lit
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(rows[1], { source: 'pointer', reveal: false }); // hover: focus with preventScroll, as the engine's hover() does
    setCurrent(null);
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', 'keyboard'); // the key's capture listener
  };
  // Visible: lit where it is.
  hoverAway();
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[1], 'the visible caret is lit, no move');
  assert.equal(dom.document.activeElement, rows[1]);
  assert.deepEqual(dom.scrolls, []);
  // Cut by the window's bottom, 60 % on screen (a wheel stopped there): lit in place, the window stays.
  dom.layout(rows[1], { left: 96, top: 990, width: 800, height: 150 });
  hoverAway();
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[1], 'the caret cut by the window\'s edge is lit');
  assert.deepEqual(dom.scrolls, [], 'and the window does not scroll to reveal it');
  // Cut by the top bar (72 px), 60 % below it: the same.
  dom.layout(rows[1], { left: 96, top: 12, width: 800, height: 150 });
  hoverAway();
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[1], 'the caret under the top bar is lit');
  assert.deepEqual(dom.scrolls, [], 'no window scroll either');
  // The next press moves, and that move may scroll (the caret was shown; arrows move from the second press on).
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[2], 'the second press moves');
});

test('the first arrow after pointer use: a tracked tile half cut by its row is lit without rolling the track', () => {
  const dom = page({ input: 'pointer' });
  const row = trackedRow(dom, 'shelf:related');
  dom.root.append(row.host);
  // The shelf's window is 900 px wide: tile 4 (800–980) shows 100 of its 180 px, cut by the shelf's own edge.
  const viewport = row.host.children[0];
  Object.assign(viewport, { clientWidth: 900 });
  dom.layout(viewport, { left: 0, top: 600, width: 900, height: 100 });
  row.tiles[4].focus({ preventScroll: true }); // hovered (the engine's hover() focuses with preventScroll), then left
  assert.equal(row.track.offset, 0);
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  assert.equal(moveFocus('right'), true);
  assert.equal(currentElement(), row.tiles[4], 'lit in place');
  assert.equal(row.track.offset, 0, 'the track does not roll on the press that only shows the caret');
  assert.deepEqual(dom.scrolls, []);
});

test('the first arrow after pointer use: "at least half on screen" is measured in the free area, below a sticky toolbar and above the dock; 30–50 % hands over', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const view = dom.el('main', { id: 'view' });
  // The Movies filter bar: sticky under the top bar, 72 → 146.
  const toolbar = dom.layout(dom.el('div', { 'data-sticky-toolbar': '' }), { left: 0, top: 72, width: 1920, height: 74 });
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'cards' });
  const H = 336; // a grid card's height: 61 % of it below the top bar is 39 % below the filter bar
  const rows = [0, 1, 2, 3].map((index) => dom.el('a', { href: `#/c${index}`, 'data-focus-key': `card:${index}` }));
  column.append(...rows);
  view.append(toolbar, column);
  dom.root.append(chrome, view);
  /** The column's rows from `top` (a 20 px gap), then hover the caret and leave it (focused, nothing lit). */
  const place = (top, caret = rows[0]) => {
    rows.forEach((row, index) => dom.layout(row, { left: 96, top: top + index * (H + 20), width: 800, height: H }));
    dom.layout(column, { left: 96, top, width: 800, height: 4 * (H + 20) });
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(caret, { source: 'pointer', reveal: false });
    setCurrent(null);
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', 'keyboard');
  };
  const share = (row) => { // what really shows of it, by the test's own arithmetic
    const r = row.getBoundingClientRect();
    return (Math.min(r.bottom, 1080) - Math.max(r.top, 146)) / H;
  };
  // 61 % below the top bar, 39 % below the filter bar: mostly hidden, so not lit there; an item on screen takes over.
  place(72 + 0.61 * H - H);
  assert.ok(Math.abs(share(rows[0]) - 0.39) < 0.01);
  assert.equal(moveFocus('down'), true);
  assert.notEqual(currentElement(), rows[0], 'a card 39 % visible under the filter bar is not lit in place');
  assert.equal(dom.document.activeElement, currentElement(), 'the stand-in takes focus and the highlight');
  const lit = currentElement().getBoundingClientRect();
  assert.ok(lit.top >= 146 && lit.bottom <= 1080, `the stand-in is wholly in the free area (${lit.top}–${lit.bottom})`);
  assert.deepEqual(dom.scrolls, [], 'no page scroll');
  // 61 % below the filter bar: lit where it is.
  place(146 + 0.61 * H - H);
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[0], 'a card 61 % below the filter bar is lit in place');
  assert.deepEqual(dom.scrolls, []);
  // The 30–50 % band at the window's bottom edge (no toolbar involved): at 49 % and at 31 % never lit where it is — Up
  // (away from the cut edge) hands over to the row above, no scroll; Down (at the cut edge) reveals it, then lights it;
  // at 51 % lit in place either way, no scroll.
  for (const [visible, inPlace] of [[0.49, false], [0.31, false], [0.51, true]]) {
    place(1080 - visible * H - 2 * (H + 20), rows[2]);
    assert.ok(Math.abs(share(rows[2]) - visible) < 0.01);
    assert.equal(moveFocus('up'), true);
    assert.equal(currentElement(), inPlace ? rows[2] : rows[1], `${Math.round(visible * 100)} % on screen, Up: ${inPlace ? 'lit in place' : 'the row above takes over'}`);
    assert.deepEqual(dom.scrolls, [], `${Math.round(visible * 100)} %, Up: no page scroll`);
    place(1080 - visible * H - 2 * (H + 20), rows[2]);
    assert.equal(moveFocus('down'), true);
    assert.equal(currentElement(), rows[2], `${Math.round(visible * 100)} % on screen, Down: the caret itself`);
    assert.equal(dom.scrolls.length, inPlace ? 0 : 1, `${Math.round(visible * 100)} %, Down: ${inPlace ? 'no scroll' : 'revealed (one page scroll)'}`);
  }
  // Above the dock (TV's hint dock, 120 px): 60 % above the window's edge is 24 % above the dock — handed over.
  const css = globalThis.getComputedStyle;
  globalThis.getComputedStyle = (element) => (element === dom.document.documentElement
    ? { display: 'block', visibility: 'visible', getPropertyValue: (name) => (name === '--dock-h' ? '120' : '') } : css(element));
  try {
    place(1080 - 0.6 * H - 2 * (H + 20), rows[2]);
    assert.equal(moveFocus('up'), true);
    assert.notEqual(currentElement(), rows[2], 'a card 60 % above the window\'s edge but 24 % above the dock is not lit in place');
    assert.ok(currentElement().getBoundingClientRect().bottom <= 1080 - 120, 'the stand-in is above the dock');
    assert.deepEqual(dom.scrolls, []);
    place(1080 - 0.6 * H - 2 * (H + 20), rows[2]);
    assert.equal(moveFocus('down'), true);
    assert.equal(currentElement(), rows[2], 'Down, at the dock\'s edge: the caret itself, revealed');
    assert.equal(dom.scrolls.length, 1);
  } finally {
    globalThis.getComputedStyle = css;
  }
});

test('the first arrow after pointer use: a menu row cut by the menu\'s own list is brought whole into view there; the page stays', () => {
  const dom = page({ input: 'pointer' });
  const layer = dom.el('div', { class: 'layer' });
  const list = dom.el('div', { role: 'menu', 'data-focus-zone': 'column', 'data-focus-zone-key': 'menu:genre', 'data-focus-wrap': '' });
  const items = [0, 1, 2, 3].map((index) => dom.layout(dom.el('button', { role: 'menuitemradio', 'data-focus-key': `genre:${index}` }), { left: 400, top: 140 + index * 42, width: 300, height: 42 }));
  list.append(...items);
  dom.layout(list, { left: 400, top: 140, width: 300, height: 168 });
  layer.append(list);
  dom.document.body.append(layer);
  // The checked row, 60 % visible at the window's bottom edge (the list was wheeled), focused with nothing lit.
  dom.layout(items[3], { left: 400, top: 1055, width: 300, height: 42 });
  focusElement(items[3], { source: 'pointer', reveal: false });
  setCurrent(null);
  items[3].calls.length = 0;
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  assert.equal(moveFocus('down', layer), true);
  assert.equal(currentElement(), items[3], 'the cut row is lit');
  assert.deepEqual(items[3].calls.filter(([name]) => name === 'scrollIntoView'), [['scrollIntoView', { block: 'nearest', inline: 'nearest', behavior: 'instant' }]],
    'inside its own list (the menu is a fixed layer: the page cannot move)');
  assert.deepEqual(dom.scrolls, [], 'no window scroll');
});

test('the first arrow after pointer use: a caret partly in view — or just beyond the edge — hands over the arrow\'s way inside its own zone, and is revealed when the arrow points at its cut edge', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const view = dom.el('main', { id: 'view' });
  const toolbar = dom.layout(dom.el('div', { 'data-sticky-toolbar': '' }), { left: 0, top: 72, width: 1920, height: 74 });
  view.append(toolbar);
  dom.root.append(chrome, view);
  const BASE = 2000; // the page is scrolled: a reveal moves it from here, up or down
  /** Hover `caret` (focus follows), the pointer leaves it: focused, nothing lit; then the key's capture listener. */
  const hoverAway = (caret) => {
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(caret, { source: 'pointer', reveal: false });
    setCurrent(null);
    dom.window.scrollY = BASE;
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', 'keyboard');
  };
  const key = () => currentElement()?.getAttribute('data-focus-key');
  const centre = (el) => { const r = el.getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; };
  const distance = (a, b) => Math.hypot(centre(a)[0] - centre(b)[0], centre(a)[1] - centre(b)[1]);
  /** The press lit `expected` with no page scroll (a stand-in), or revealed it: one scroll, the way the arrow points. */
  const handed = (expected, label) => {
    assert.equal(currentElement(), expected, `${label}: got ${key()}`);
    assert.equal(dom.document.activeElement, expected, `${label}: focused too, so the next arrow moves from it`);
    assert.deepEqual(dom.scrolls, [], `${label}: no page scroll`);
  };
  const revealed = (caret, way, label) => {
    assert.equal(currentElement(), caret, `${label}: the caret itself is lit (got ${key()})`);
    assert.equal(dom.scrolls.length, 1, `${label}: revealed by one page scroll`);
    assert.ok(way === 'up' ? dom.scrolls[0] < BASE : dom.scrolls[0] > BASE, `${label}: the window moves ${way} (${dom.scrolls[0]} from ${BASE})`);
  };
  /** The press moved from the caret to `expected` as an ordinary move: lit, focused, revealed by one page scroll. */
  const moved = (expected, label) => {
    assert.equal(currentElement(), expected, `${label}: got ${key()}`);
    assert.equal(dom.document.activeElement, expected);
    assert.equal(dom.scrolls.length, 1, `${label}: the move's own reveal`);
  };

  // 1. The Movies grid (6 columns, pitch 288 × 400) under the filter bar (72 → 146): card 1 (row 0, column 1) wheeled to
  //    39 % below the filter bar. Down: the card under it (7), one row away — not the card nearest the window's middle
  //    (that can be three to six columns over). Up, at the cut edge: card 1 itself, revealed — never the card below it
  //    (else the highlight goes down on Up, and the next Up jumps the window back past it). Sideways on the cut row:
  //    its neighbour is as cut as it is, so the caret itself is revealed (a move there would scroll the window as
  //    far and move a card too; the sideways cases are below, "a sideways press on a row cut …").
  const placeGrid = (top) => {
    dom.layout(zone, { left: 96, top, width: 6 * 288, height: 10 * 400 });
    cards.forEach((card, index) => {
      const box = { left: 96 + (index % 6) * 288, top: top + Math.floor(index / 6) * 400, width: 272, height: 380 };
      dom.layout(card, box);
      dom.layout(card.parentElement, box);
    });
  };
  const { zone, cards } = grid(dom, { count: 60, loaded: 60, cols: 6, top: 146 - 0.61 * 380 });
  view.append(zone);
  placeGrid(146 - 0.61 * 380);
  hoverAway(cards[1]);
  assert.equal(moveFocus('down'), true);
  handed(cards[7], 'grid cut at the top, Down');
  assert.equal(Math.round(distance(cards[1], cards[7])), 400, 'one row pitch from the caret');
  hoverAway(cards[1]);
  assert.equal(moveFocus('up'), true);
  revealed(cards[1], 'up', 'grid cut at the top, Up');
  hoverAway(cards[1]);
  assert.equal(moveFocus('right'), true);
  revealed(cards[1], 'up', 'grid cut at the top, Right (the next card is as cut: the caret itself)');
  // Cut by the window's bottom instead (row 2 of this window, 30 % on screen): Up, the card above it; Down, card 16
  // revealed.
  placeGrid(1080 - 0.3 * 380 - 2 * 400);
  hoverAway(cards[16]);
  assert.equal(moveFocus('up'), true);
  handed(cards[10], 'grid cut at the bottom, Up');
  hoverAway(cards[16]);
  assert.equal(moveFocus('down'), true);
  revealed(cards[16], 'down', 'grid cut at the bottom, Down');
  zone.remove();

  // 2. A list (a show's episodes) cut by the filter bar at 49 %: Down, the next row below it; Up, the caret revealed.
  //    Above the dock (120 px) at 25 %: Up, the row above it; Down, the caret revealed.
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const episodes = [0, 1, 2, 3, 4].map((index) => dom.el('a', { href: `#/e${index}`, 'data-focus-key': `ep:${index}` }));
  column.append(...episodes);
  const cast = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cast' });
  const people = [0, 1, 2, 3, 4, 5].map((index) => dom.el('a', { href: `#/p${index}`, 'data-focus-key': `cast:${index}` }));
  cast.append(...people);
  view.append(column, cast);
  const placeList = (top) => {
    episodes.forEach((row, index) => dom.layout(row, { left: 96, top: top + index * 170, width: 1200, height: 150 }));
    dom.layout(column, { left: 96, top, width: 1200, height: 5 * 170 });
    people.forEach((tile, index) => dom.layout(tile, { left: 1400 + (index % 2) * 220, top: 300 + Math.floor(index / 2) * 220, width: 200, height: 200 }));
    dom.layout(cast, { left: 1400, top: 300, width: 440, height: 660 });
  };
  placeList(146 - 0.51 * 150);
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  handed(episodes[1], 'list cut at the top, Down');
  hoverAway(episodes[0]);
  assert.equal(moveFocus('up'), true);
  revealed(episodes[0], 'up', 'list cut at the top, Up');
  const css = globalThis.getComputedStyle;
  globalThis.getComputedStyle = (element) => (element === dom.document.documentElement
    ? { display: 'block', visibility: 'visible', getPropertyValue: (name) => (name === '--dock-h' ? '120' : '') } : css(element));
  try {
    placeList(960 - 0.25 * 150 - 3 * 170);
    hoverAway(episodes[3]);
    assert.equal(moveFocus('up'), true);
    handed(episodes[2], 'list above the dock, Up');
    assert.ok(currentElement().getBoundingClientRect().bottom <= 960, 'wholly above the dock');
    hoverAway(episodes[3]);
    assert.equal(moveFocus('down'), true);
    revealed(episodes[3], 'down', 'list above the dock, Down (at the dock\'s edge)');
  } finally {
    globalThis.getComputedStyle = css;
  }

  // 3. A shelf tile cut by the window's left edge (a sideways wheel), 34 % in view: Right, the next tile of the shelf;
  //    Left, at the cut edge, the tile itself (the page cannot scroll sideways: lit, a shelf's track would roll to it).
  const shelf = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'shelf:artists' });
  const tiles = [0, 1, 2, 3, 4].map((index) => dom.layout(dom.el('a', { href: `#/a${index}`, 'data-focus-key': `artist:${index}` }), { left: -0.66 * 200 + index * 220, top: 700, width: 200, height: 200 }));
  shelf.append(...tiles);
  dom.layout(shelf, { left: -132, top: 700, width: 1100, height: 200 });
  view.append(shelf);
  hoverAway(tiles[0]);
  assert.equal(moveFocus('right'), true);
  handed(tiles[1], 'shelf cut at the left, Right');
  hoverAway(tiles[0]);
  assert.equal(moveFocus('left'), true);
  assert.equal(currentElement(), tiles[0], `shelf cut at the left, Left: the caret itself (got ${key()})`);
  shelf.remove();

  // 4. A row of actions cut across its height (40 % below the filter bar): nothing in its own zone lies Down, so the
  //    caret is revealed — the hand-over stays in the caret's zone (never the episode under it, another zone).
  const actions = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'detail-actions' });
  const buttons = [0, 1, 2].map((index) => dom.layout(dom.el('button', { 'data-focus-key': `detail:${index}` }), { left: 96 + index * 180, top: 146 - 0.6 * 56, width: 160, height: 56 }));
  actions.append(...buttons);
  dom.layout(actions, { left: 96, top: 146 - 0.6 * 56, width: 520, height: 56 });
  view.append(actions);
  placeList(160);
  hoverAway(buttons[0]);
  assert.equal(moveFocus('down'), true);
  revealed(buttons[0], 'up', 'actions cut across their height, Down');
  actions.remove();

  // 5. No cliff at 0 %: the episode 3 % below the filter bar and the same episode 6 px further up (0 %, just beyond the
  //    edge) hand over alike — Down, the next episode, 0 px; Up, the caret revealed. Further beyond (but within its own
  //    height) the next episode is cut too: Down moves there as from a lit caret, revealing it (the highlight still
  //    goes the arrow's way). A caret scrolled further away (more than its own height beyond the edge) still reads Down
  //    from its own zone — the first episode on screen that way (one rule at every distance); only a press
  //    its zone shows nothing for (Up, from above) takes the stand-in rule: the item nearest the window's middle.
  for (const [label, top] of [['3 %', 146 - 0.97 * 150], ['0 %', 146 - 150 - 6]]) {
    placeList(top);
    hoverAway(episodes[0]);
    assert.equal(moveFocus('down'), true);
    handed(episodes[1], `${label}, Down`);
    hoverAway(episodes[0]);
    assert.equal(moveFocus('up'), true);
    revealed(episodes[0], 'up', `${label}, Up`);
  }
  placeList(146 - 150 - 140);
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  moved(episodes[1], '140 px beyond, Down (the next episode is cut too)');
  placeList(-60); // the caret 0 %, just beyond the edge; the next episode (110–260) 76 % below the filter bar: cut, not whole
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  moved(episodes[1], '0 %, Down, the next episode 76 % shown (never lit cut: it is revealed as it is lit)');
  hoverAway(episodes[0]);
  assert.equal(moveFocus('up'), true);
  revealed(episodes[0], 'up', '140 px beyond, Up');
  placeList(146 - 1.5 * 150 - 150); // the caret's bottom 1.5 of its heights above the free area: far away
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  // Episode 1 (−59–91) is still under the filter bar; episode 2 (111–261) is the first that shows, cut: revealed.
  moved(episodes[2], 'far away, Down: the first episode of its zone on screen that way');
  assert.ok(dom.scrolls[0] < BASE, 'its reveal scrolls the window up (episode 2 is cut by the filter bar)');
  hoverAway(episodes[0]);
  assert.equal(moveFocus('up'), true);
  // The stand-in rule: the zone nearest the window's middle (576) is the episodes' own, entered by place at the line nearest it.
  assert.equal(currentElement(), episodes[4], `far away, Up (nothing of its zone that way): the stand-in rule, the item nearest the window's middle (got ${key()})`);
  assert.deepEqual(dom.scrolls, [], 'far away: no page scroll');
});

/** A page for the first-arrow cases below: the top bar (0–72), optionally the Movies filter bar (72–146), page scrolled. */
function caretPage({ toolbar = false } = {}) {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const view = dom.el('main', { id: 'view' });
  if (toolbar) view.append(dom.layout(dom.el('div', { 'data-sticky-toolbar': '' }), { left: 0, top: 72, width: 1920, height: 74 }));
  dom.root.append(chrome, view);
  const BASE = 2000;
  /** Hover `caret` (focus follows), the pointer leaves it: focused, nothing lit; then the key's capture listener. */
  const hoverAway = (caret) => {
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(caret, { source: 'pointer', reveal: false });
    setCurrent(null);
    dom.window.scrollY = BASE;
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', 'keyboard');
  };
  return { dom, view, BASE, hoverAway, key: () => currentElement()?.getAttribute('data-focus-key') };
}

test('the first arrow after pointer use: a sideways press on a row the filter bar or the window\'s bottom cuts reveals the caret where it is — one change, never a card moved and the window scrolled', () => {
  const { dom, view, BASE, hoverAway, key } = caretPage({ toolbar: true });
  // The Movies grid (6 columns, pitch 288 × 400, cards 380 tall) with its first row 39 % visible under the filter bar.
  const { zone, cards } = grid(dom, { count: 60, loaded: 60, cols: 6, top: 146 - 0.61 * 380 });
  view.append(zone);
  const place = (top) => {
    dom.layout(zone, { left: 96, top, width: 6 * 288, height: 10 * 400 });
    cards.forEach((card, index) => {
      const box = { left: 96 + (index % 6) * 288, top: top + Math.floor(index / 6) * 400, width: 272, height: 380 };
      dom.layout(card, box);
      dom.layout(card.parentElement, box);
    });
  };
  /** The press lit the caret itself, focused, revealed by one page scroll the way its cut edge lies. */
  const inPlace = (caret, way, label) => {
    assert.equal(currentElement(), caret, `${label}: the caret is lit, no card moved to (got ${key()})`);
    assert.equal(dom.document.activeElement, caret, `${label}: focus stays on it`);
    assert.equal(dom.scrolls.length, 1, `${label}: revealed by one page scroll`);
    assert.ok(way === 'up' ? dom.scrolls[0] < BASE : dom.scrolls[0] > BASE, `${label}: the window moves ${way} (${dom.scrolls[0]} from ${BASE})`);
  };
  place(146 - 0.61 * 380);
  for (const [caret, direction] of [[cards[1], 'right'], [cards[1], 'left'], [cards[0], 'right'], [cards[5], 'left']]) {
    hoverAway(caret);
    assert.equal(moveFocus(direction), true);
    inPlace(caret, 'up', `row cut by the filter bar, ${direction} from ${caret.getAttribute('data-focus-key')}`);
  }
  // The scroll is the caret's own reveal (the lane its row would take on any move into it): the same row, the same y.
  hoverAway(cards[1]);
  moveFocus('right');
  const own = dom.scrolls[0];
  hoverAway(cards[4]);
  moveFocus('left');
  assert.equal(dom.scrolls[0], own, 'any card of the row is revealed to the same window position');
  // From the second press on, arrows move: sideways along the row, and (the caret now lit) no new reveal for it.
  dom.scrolls.length = 0;
  assert.equal(moveFocus('right'), true);
  assert.equal(currentElement(), cards[5], 'the second press moves');
  assert.deepEqual(dom.scrolls, [], 'a sideways move within the row');
  // Along the cut axis the press still moves: Down, the card under it, wholly in view, no scroll.
  hoverAway(cards[1]);
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), cards[7], `Down on the cut row: the card below (got ${key()})`);
  assert.deepEqual(dom.scrolls, []);
  // A row 30 % on screen above the window's bottom edge: sideways, the caret revealed downward.
  place(1080 - 0.3 * 380 - 2 * 400);
  for (const direction of ['right', 'left']) {
    hoverAway(cards[16]);
    assert.equal(moveFocus(direction), true);
    inPlace(cards[16], 'down', `row cut by the window's bottom, ${direction}`);
  }
  // Just beyond the filter bar (0 %, within one height): sideways, the caret revealed; Down, the next row's card.
  place(146 - 380 - 6);
  hoverAway(cards[2]);
  assert.equal(moveFocus('right'), true);
  inPlace(cards[2], 'up', 'row just beyond the filter bar, right');
  hoverAway(cards[2]);
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), cards[8], `row just beyond the filter bar, Down: the card below (got ${key()})`);
  assert.deepEqual(dom.scrolls, [], 'wholly in view: no scroll');
});

test('the first arrow after pointer use: one rule at every distance — with the caret 0.98, 1.00 and 1.02 of its heights past the top bar, Down lights the next episode by the same reveal, never a title 1,000 px away', () => {
  const { dom, view, BASE, hoverAway, key } = caretPage();
  // The show page (item-26 178 px tall at a 182 px pitch, the last episode item-27, then the cast and the
  // related shelf): the zone nearest the window's middle is the related shelf, 1,199 px from the caret.
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const episodes = [25, 26, 27].map((n) => dom.el('a', { href: `#/e${n}`, 'data-focus-key': `item-${n}` }));
  column.append(...episodes);
  const castRow = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cast' });
  const cast = [80, 81, 82, 83, 84].map((n) => dom.el('a', { href: `#/p${n}`, 'data-focus-key': `cast:${n}` }));
  castRow.append(...cast);
  const relatedRow = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'related' });
  const related = [31, 32, 33, 34, 35, 36].map((n) => dom.el('a', { href: `#/r${n}`, 'data-focus-key': `related:${n}` }));
  relatedRow.append(...related);
  view.append(column, castRow, relatedRow);
  const place = (caretBottom) => {
    const top = caretBottom - 178 - 182; // item-25's top
    episodes.forEach((row, index) => dom.layout(row, { left: 83, top: top + index * 182, width: 1754, height: 178 }));
    dom.layout(column, { left: 83, top, width: 1754, height: 3 * 182 });
    const castTop = top + 2 * 182 + 277;
    cast.forEach((tile, index) => dom.layout(tile, { left: 96 + index * 194, top: castTop, width: 176, height: 242 }));
    dom.layout(castRow, { left: 96, top: castTop, width: 5 * 194, height: 242 });
    const relatedTop = top + 2 * 182 + 635;
    related.forEach((tile, index) => dom.layout(tile, { left: 214 + index * 276, top: relatedTop, width: 230, height: 416 }));
    dom.layout(relatedRow, { left: 214, top: relatedTop, width: 6 * 276, height: 416 });
  };
  const [, caret, next] = episodes;
  for (const heights of [0.98, 1.0, 1.02]) {
    const label = `${heights.toFixed(2)} heights past the top bar`;
    place(72 - heights * 178);
    const nextTop = next.getBoundingClientRect().top;
    assert.ok(nextTop + 178 > 72, `${label}: some of item-27 shows below the bar`);
    hoverAway(caret);
    assert.equal(moveFocus('down'), true);
    assert.equal(currentElement(), next, `${label}: Down lights item-27, 182 px from the caret (got ${key()})`);
    assert.equal(dom.document.activeElement, next);
    assert.equal(dom.scrolls.length, 1, `${label}: one page scroll, item-27's reveal`);
    assert.ok(Math.abs(dom.scrolls[0] - (BASE + nextTop - 96)) < 0.01, `${label}: item-27 brought to the band's top (window ${(dom.scrolls[0] - BASE).toFixed(1)} px)`);
    // The next press moves as usual (the caret was shown).
    assert.equal(moveFocus('up'), true);
    assert.equal(currentElement(), caret, `${label}: then Up, item-26`);
  }
  // Up from beyond the band (nothing of its zone on screen that way): the stand-in on screen, no scroll.
  place(72 - 1.02 * 178);
  hoverAway(caret);
  assert.equal(moveFocus('up'), true);
  assert.ok(related.includes(currentElement()), `1.02 heights, Up: the zone nearest the window's middle (got ${key()})`);
  assert.deepEqual(dom.scrolls, []);
  // Once the column shows nothing below the bar (item-27 wholly under it), Down has nothing of its own zone on screen
  // either: the stand-in, no scroll.
  place(72 - 178 - 182 - 4);
  hoverAway(caret);
  assert.equal(moveFocus('down'), true);
  assert.ok(related.includes(currentElement()), `nothing of the column on screen, Down: the stand-in (got ${key()})`);
  assert.deepEqual(dom.scrolls, []);
});

test('the first arrow after pointer use: a caret wheeled many items away reads Down from its own zone — the first item that shows, found in a few rect reads, a list or a 3,000-cell grid', () => {
  const { dom, view, BASE, hoverAway, key } = caretPage({ toolbar: true });
  // A season of 24 episodes (150 tall, pitch 170) wheeled so that the caret (episode 0) is 6 to 7 pitches above the
  // filter bar, beside a cast shelf nearer the window's middle.
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const episodes = Array.from({ length: 24 }, (_, index) => dom.el('a', { href: `#/e${index}`, 'data-focus-key': `ep:${index}` }));
  column.append(...episodes);
  const castRow = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cast' });
  const cast = [0, 1, 2].map((index) => dom.layout(dom.el('a', { href: `#/p${index}`, 'data-focus-key': `cast:${index}` }), { left: 1400 + index * 160, top: 500, width: 140, height: 200 }));
  castRow.append(...cast);
  dom.layout(castRow, { left: 1400, top: 500, width: 480, height: 200 });
  view.append(column, castRow);
  const placeList = (top) => {
    episodes.forEach((row, index) => dom.layout(row, { left: 96, top: top + index * 170, width: 1200, height: 150 }));
    dom.layout(column, { left: 96, top, width: 1200, height: 24 * 170 });
  };
  // Episode 7 (top 146 + 10) is the first wholly below the filter bar, episode 6 (−14–136) wholly under it: lit, no scroll.
  placeList(146 + 10 - 7 * 170);
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), episodes[7], `the first episode wholly in view below the caret (got ${key()})`);
  assert.deepEqual(dom.scrolls, [], 'wholly in view: no scroll');
  // 80 px further down the page: episode 6 (66–216) is the first that shows, cut: the ordinary move to it, revealed.
  placeList(146 + 90 - 7 * 170);
  hoverAway(episodes[0]);
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), episodes[6], `the first episode that shows (got ${key()})`);
  assert.equal(dom.scrolls.length, 1);
  assert.ok(dom.scrolls[0] < BASE, 'revealed: the window moves up to show it whole');
  column.remove();
  castRow.remove();

  // The Movies grid, 3,000 cells: card 1 (row 0) wheeled 30 rows above the filter bar. Down: the caret's column on the
  // first row that shows; only cells are measured on the way (never a card in a skipped cell).
  const { zone, cards } = grid(dom, { count: 3000, loaded: 360, cols: 6, top: 146 + 10 - 30 * 400 });
  view.append(zone);
  hoverAway(cards[1]);
  dom.reads.reset();
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), cards[30 * 6 + 1], `row 30's card in the caret's column, wholly in view (got ${key()})`);
  assert.deepEqual(dom.scrolls, []);
  const cardsRead = dom.reads.elements(zone).filter((element) => element.matches('.card-link'));
  assert.ok(cardsRead.every((card) => [cards[1], cards[7], cards[30 * 6 + 1]].includes(card)), `cards measured: the caret, its step and the target only (${cardsRead.map((card) => card.getAttribute('data-focus-key'))})`);
  assert.ok(dom.reads.inside(zone) <= 24, `rect reads in the grid: ${dom.reads.inside(zone)} (a binary search over 500 rows)`);
});

test('a layer\'s row is measured in the window, not under the page\'s top bar, sticky toolbar or dock: the first arrow lights it in place, Enter activates it', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const view = dom.el('main', { id: 'view' });
  // The Movies filter bar, sticky under the top bar (72 → 146), and the page's cards under it.
  const toolbar = dom.layout(dom.el('div', { 'data-sticky-toolbar': '' }), { left: 0, top: 72, width: 1920, height: 74 });
  const cards = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cards' });
  const card = dom.layout(dom.el('a', { href: '#/c0', 'data-focus-key': 'card:0' }), { left: 96, top: 400, width: 272, height: 380 });
  cards.append(card);
  dom.layout(cards, { left: 96, top: 400, width: 1700, height: 380 });
  view.append(toolbar, cards);
  dom.root.append(chrome, view);
  // The Genre menu: a layer over the whole window (above the top bar, the toolbar and the dock), its list from 136.
  const layer = dom.el('div', { class: 'layer layer-overlay' });
  const list = dom.el('div', { role: 'menu', 'data-focus-zone': 'column', 'data-focus-zone-key': 'menu:genre', 'data-focus-wrap': '' });
  const rows = [0, 1, 2, 3, 4, 5].map((index) => dom.el('button', { role: 'menuitemradio', 'data-focus-key': `genre:${index}` }));
  list.append(...rows);
  layer.append(list);
  dom.document.body.append(layer);
  const place = (top) => {
    rows.forEach((row, index) => dom.layout(row, { left: 400, top: top + index * 42, width: 300, height: 42 }));
    dom.layout(list, { left: 400, top, width: 300, height: 6 * 42 });
  };
  /** Hover `row` (focus follows), then the pointer leaves it: focused, nothing lit; then the key's capture listener. */
  const hoverAway = (row) => {
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(row, { source: 'pointer', reveal: false });
    setCurrent(null);
    for (const each of rows) each.calls.length = 0;
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', 'keyboard');
  };
  const intoView = (row) => row.calls.filter(([name]) => name === 'scrollIntoView');
  // Row 0 at 115–157 (its list wheeled 31 px): wholly in the window, 26 % of it over the filter bar's band.
  place(115);
  hoverAway(rows[0]);
  assert.equal(moveFocus('down', layer), true);
  assert.equal(currentElement(), rows[0], 'the row is lit where it is: no layer row is covered by the page\'s toolbar');
  assert.equal(dom.document.activeElement, rows[0]);
  assert.deepEqual(intoView(rows[0]), [['scrollIntoView', { block: 'nearest', inline: 'nearest', behavior: 'instant' }]], 'its own list brings it whole into view');
  assert.ok(rows.slice(1).every((row) => intoView(row).length === 0), 'no other row is touched');
  assert.deepEqual(dom.scrolls, [], 'the page does not scroll');
  // Enter on it activates it (revealCaret does not consume the key to reveal a row that is on screen).
  hoverAway(rows[0]);
  assert.equal(revealCaret('Enter'), false, 'Enter goes on to choose the row');
  assert.equal(currentElement(), rows[0]);
  assert.deepEqual(dom.scrolls, []);
  // A row over the top bar's band (a sheet near the window's top, 20–62): lit in place too.
  place(20);
  hoverAway(rows[0]);
  assert.equal(moveFocus('up', layer), true);
  assert.equal(currentElement(), rows[0], 'a layer row over the top bar is lit in place');
  assert.deepEqual(dom.scrolls, []);
  // Over the dock's band (TV's hint dock, 120 px: 960–1080), the last row at 1000–1042: lit in place, the dock is below it.
  const css = globalThis.getComputedStyle;
  globalThis.getComputedStyle = (element) => (element === dom.document.documentElement
    ? { display: 'block', visibility: 'visible', getPropertyValue: (name) => (name === '--dock-h' ? '120' : '') } : css(element));
  try {
    place(1000 - 5 * 42);
    hoverAway(rows[5]);
    assert.equal(moveFocus('down', layer), true);
    assert.equal(currentElement(), rows[5], 'a layer row over the dock\'s band is lit in place');
    assert.deepEqual(dom.scrolls, []);
    hoverAway(rows[5]);
    assert.equal(revealCaret(' '), false, 'Space goes on to choose it');
  } finally {
    globalThis.getComputedStyle = css;
  }
  // The page's own card under the filter bar is still measured below it (the free-area rule stays): 39 % below the bar → handed over.
  dom.layout(card, { left: 96, top: 146 - 0.61 * 380, width: 272, height: 380 });
  dom.document.documentElement.setAttribute('data-input', 'pointer');
  focusElement(card, { source: 'pointer', reveal: false });
  setCurrent(null);
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  assert.equal(revealCaret('Enter'), true, 'Enter on a page card mostly under the filter bar is consumed to reveal it first');
});

test('layers are measured in the window: the PIN pad over the top bar\'s band, a context menu opened over the dock, a TV menu — the first key lights the caret\'s row where it is, and Enter and Space act on that row', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const view = dom.el('main', { id: 'view' });
  const cards = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'cards' });
  const card = dom.layout(dom.el('a', { href: '#/c0', 'data-focus-key': 'card:0' }), { left: 96, top: 400, width: 272, height: 380 });
  cards.append(card);
  dom.layout(cards, { left: 96, top: 400, width: 1700, height: 380 });
  view.append(cards);
  dom.root.append(chrome, view);
  const css = globalThis.getComputedStyle;
  const withDock = (px) => {
    globalThis.getComputedStyle = (element) => (element === dom.document.documentElement
      ? { display: 'block', visibility: 'visible', getPropertyValue: (name) => (name === '--dock-h' ? String(px) : '') } : css(element));
  };
  /** Hover `row` (focus follows), then the pointer leaves it: focused, nothing lit; then the key's capture listener. */
  const hoverAway = (row, all, input = 'keyboard') => {
    dom.document.documentElement.setAttribute('data-input', 'pointer');
    focusElement(row, { source: 'pointer', reveal: false });
    setCurrent(null);
    for (const each of all) each.calls.length = 0;
    dom.scrolls.length = 0;
    dom.document.documentElement.setAttribute('data-input', input);
  };
  const intoView = (row) => row.calls.filter(([name]) => name === 'scrollIntoView').length;
  /** The lit row is the caret, nothing scrolled the window, no other row was brought into view; Enter and Space then act. */
  const litInPlace = (caret, all, label) => {
    assert.equal(currentElement(), caret, `${label}: the caret's row is lit (got ${currentElement()?.getAttribute('data-focus-key')})`);
    assert.equal(dom.document.activeElement, caret, `${label}: focused`);
    assert.deepEqual(dom.scrolls, [], `${label}: the window does not scroll`);
    assert.ok(all.filter((row) => row !== caret).every((row) => intoView(row) === 0), `${label}: no other row moved into view`);
    assert.equal(revealCaret('Enter'), false, `${label}: Enter acts on the lit row`);
    assert.equal(revealCaret(' '), false, `${label}: Space acts on the lit row`);
    assert.equal(currentElement(), caret);
  };
  try {
    // 1. The PIN pad (a sheet in the overlay layer): its 3 × 4 keys from y = 30, the first row over the top bar's band
    //    (0–72). Measured under the bar, the "2" (30–90) would be 30 % shown and handed over; in its layer it is lit.
    const sheet = dom.el('div', { class: 'layer layer-overlay' });
    const pad = dom.el('div', { class: 'pin-keys', 'data-focus-zone': 'grid', 'data-focus-cols': 3, 'data-focus-zone-key': 'pin-pad', 'data-focus-memory': 'off' });
    const keys = ['1', '2', '3', '4', '5', '6', '7', '8', '9', 'back', '0', 'ok'].map((label, index) => dom.layout(dom.el('button', { 'data-focus-key': `pin:${label}` }),
      { left: 800 + (index % 3) * 110, top: 30 + Math.floor(index / 3) * 70, width: 100, height: 60 }));
    pad.append(...keys);
    dom.layout(pad, { left: 800, top: 30, width: 320, height: 270 });
    sheet.append(pad);
    dom.document.body.append(sheet);
    for (const key of ['down', 'up', 'right']) {
      hoverAway(keys[1], keys);
      assert.equal(moveFocus(key, sheet), true);
      litInPlace(keys[1], keys, `PIN pad, ${key}`);
    }
    sheet.remove();

    // 2. A card's context menu opened over the dock (music playing: 89 px, 991–1080), its last row (Play) at 1006–1048,
    //    under the pointer's release point. Measured above the dock it would be hidden; in its layer it is lit.
    withDock(89);
    const overlay = dom.el('div', { class: 'layer layer-overlay' });
    const menu = dom.el('div', { class: 'menu', role: 'menu', 'data-focus-zone': 'column', 'data-focus-wrap': '', 'data-focus-zone-key': 'menu:card', 'data-focus-memory': 'off' });
    const items = ['details', 'mylist', 'play'].map((label, index) => dom.layout(dom.el('button', { role: 'menuitem', 'data-focus-key': `menu:${label}` }),
      { left: 300, top: 922 + index * 42, width: 260, height: 42 }));
    menu.append(...items);
    dom.layout(menu, { left: 300, top: 922, width: 260, height: 126 });
    overlay.append(menu);
    dom.document.body.append(overlay);
    for (const key of ['down', 'up']) {
      hoverAway(items[2], items);
      assert.equal(moveFocus(key, overlay), true);
      litInPlace(items[2], items, `context menu over the dock, ${key}`);
    }
    overlay.remove();

    // 3. TV mode (the remote; the hint dock 120 px, no pointer, so no stand-in): the Genre menu as a layer. Its row over the
    //    top bar's band is lit in place; a row its own list cuts at the window's bottom (30 % shown) is brought whole into
    //    its list and lit — the press shows the caret, never a neighbour (Up would otherwise light the row above it).
    withDock(120);
    dom.document.documentElement.setAttribute('data-tv', '');
    const tvLayer = dom.el('div', { class: 'layer layer-overlay' });
    const list = dom.el('div', { role: 'menu', 'data-focus-zone': 'column', 'data-focus-wrap': '', 'data-focus-zone-key': 'menu:genre' });
    const rows = Array.from({ length: 12 }, (_, index) => dom.el('button', { role: 'menuitemradio', 'data-focus-key': `genre:${index}` }));
    list.append(...rows);
    tvLayer.append(list);
    dom.document.body.append(tvLayer);
    const place = (top) => {
      rows.forEach((row, index) => dom.layout(row, { left: 400, top: top + index * 42, width: 300, height: 42 }));
      dom.layout(list, { left: 400, top, width: 300, height: rows.length * 42 });
    };
    place(20);
    hoverAway(rows[0], rows, 'remote');
    assert.equal(moveFocus('down', tvLayer), true);
    litInPlace(rows[0], rows, 'TV menu row over the top bar\'s band');
    place(1080 - 0.3 * 42 - 11 * 42); // row 11 shows 30 % at the window's bottom
    hoverAway(rows[11], rows, 'remote');
    assert.equal(moveFocus('up', tvLayer), true);
    assert.equal(currentElement(), rows[11], `TV, a row its list cuts: the caret itself (got ${currentElement()?.getAttribute('data-focus-key')})`);
    assert.equal(intoView(rows[11]), 1, 'brought whole into its own list');
    assert.ok(rows.slice(0, 11).every((row) => intoView(row) === 0), 'no other row');
    assert.deepEqual(dom.scrolls, [], 'the window does not scroll (a fixed layer)');
    assert.equal(revealCaret('Enter'), false, 'TV: OK (Enter) acts on the lit row');
    assert.equal(revealCaret(' '), false, 'TV: Space acts on the lit row');
    tvLayer.remove();
  } finally {
    globalThis.getComputedStyle = css;
    dom.document.documentElement.removeAttribute('data-tv');
  }
});

test('the first remote key with the caret off screen and nothing lit (TV: no pointer, no stand-in) reveals it and lights it', () => {
  const dom = page({ input: 'remote' });
  dom.document.documentElement.setAttribute('data-tv', '');
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes' });
  const rows = [0, 1].map((index) => dom.layout(dom.el('a', { href: `#/e${index}`, 'data-focus-key': `ep:${index}` }), { left: 96, top: 1400 + index * 160, width: 800, height: 150 }));
  column.append(...rows);
  dom.layout(column, { left: 96, top: 1400, width: 800, height: 320 });
  dom.root.append(column);
  focusElement(rows[0], { source: 'key' });
  setCurrent(null); // an explicit blur kept the element focused with nothing current (checkLost)
  dom.scrolls.length = 0;
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), rows[0], 'the caret is lit, not moved from');
  assert.equal(dom.scrolls.length, 1, 'and revealed: nothing else is on screen to hand over to');
  dom.document.documentElement.removeAttribute('data-tv');
});

test('focus returns by zone + index when the opener was re-rendered away (autoplay re-keys the Continue tile)', () => {
  const dom = page();
  const make = (ids) => {
    const zone = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'rail:continue' });
    const tiles = ids.map((id, index) => dom.layout(dom.el('a', { href: `#/c${id}`, 'data-focus-key': `continue:${id}` }), { left: 96 + index * 300, top: 600, width: 280, height: 160 }));
    zone.append(...tiles);
    dom.layout(zone, { left: 96, top: 600, width: 1200, height: 160 });
    return { zone, tiles };
  };
  const before = make([26, 3, 8]);
  dom.root.append(before.zone);
  focusElement(before.tiles[0], { source: 'key' });
  const opener = describeFocus(dom.document.activeElement);
  assert.deepEqual({ ...opener, element: opener.element === before.tiles[0] }, { element: true, focusKey: 'continue:26', zoneKey: 'rail:continue', index: 0 });
  // The row re-renders while the player is open: S1 E3 replaces S1 E2 (continue:27).
  before.zone.remove();
  dom.document.activeElement = dom.document.body;
  setCurrent(null);
  const after = make([27, 3, 8]);
  dom.root.append(after.zone);
  assert.equal(focusZoneIndex(opener.zoneKey, opener.index), true);
  assert.equal(dom.document.activeElement, after.tiles[0], 'continue:27, the tile now at the opener\'s place');
  assert.equal(currentElement(), after.tiles[0], 'lit (keyboard modality)');
  assert.equal(focusZoneIndex('rail:gone', 0), false, 'no such zone: nothing focused');
});

test('warmZone builds a zone\'s item list ahead of the first key', () => {
  const dom = page();
  const zone = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'rail:next' });
  const items = [0, 1, 2].map((index) => dom.layout(dom.el('a', { href: `#/w${index}` }), { left: index * 200, top: 700, width: 180, height: 100 }));
  zone.append(...items);
  dom.layout(zone, { left: 0, top: 700, width: 600, height: 100 });
  dom.root.append(zone);
  warmZone(zone);
  const warmed = dom.reads.count();
  assert.equal(warmed, 3, 'the rect checks ran now');
  dom.reads.reset();
  assert.equal(focusZoneIndex('rail:next', 2), true);
  assert.equal(dom.reads.count(items[0]) + dom.reads.count(items[1]), 0, 'the key reads no other item\'s rect');
});

// ---- A layer's focus return (keys.js pop → core/focus-wiring.js → focusReturn / focusZoneIndex / focusReturnFirst) ----
// In pointer modality a return moves DOM focus only — no highlight, no page scroll, no track snap;
// with the keyboard or the remote it lights the item and reveals it.

/** An episode list cut by the window's bottom edge: row 2 shows only its top 35 px. */
function cutColumn(dom) {
  const column = dom.el('div', { 'data-focus-zone': 'column', 'data-focus-zone-key': 'episodes', 'data-focus-collection': true });
  const rows = [0, 1, 2].map((index) => dom.layout(dom.el('a', { href: `#/e${index}`, 'data-focus-key': `item-${20 + index}` }), { left: 96, top: 745 + index * 150, width: 900, height: 140 }));
  column.append(...rows);
  dom.layout(column, { left: 96, top: 745, width: 900, height: 450 });
  dom.root.append(column);
  return { column, rows };
}

test('a return in pointer modality focuses the opener with no reveal and no highlight; by keyboard it is lit and revealed', () => {
  const dom = page({ input: 'pointer' });
  const { rows } = cutColumn(dom);
  dom.document.activeElement = dom.document.body;
  assert.equal(focusReturn(rows[2]), true);
  assert.equal(dom.document.activeElement, rows[2], 'DOM focus is back on the opener');
  assert.equal(currentElement(), null, 'nothing lit by the return (the pointer owns the highlight)');
  assert.deepEqual(dom.scrolls, [], 'no page scroll toward the cut opener');
  // The same return by keyboard (Escape closed it): lit and brought whole into view.
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  dom.document.activeElement = dom.document.body;
  assert.equal(focusReturn(rows[2]), true);
  assert.equal(currentElement(), rows[2], 'keyboard: lit');
  assert.equal(dom.scrolls.length, 1, 'keyboard: one reveal scroll');
});

test('a return by zone + index or to the view\'s first item follows the same modality rule (the fallbacks for an opener re-rendered away)', () => {
  const dom = page({ input: 'pointer' });
  const { rows } = cutColumn(dom);
  dom.document.activeElement = dom.document.body;
  assert.equal(focusZoneIndex('episodes', 2), true);
  assert.equal(dom.document.activeElement, rows[2]);
  assert.deepEqual(dom.scrolls, [], 'zone + index in pointer modality: no scroll');
  dom.document.activeElement = dom.document.body;
  rows[0].setAttribute('data-autofocus', '');
  dom.layout(rows[0], { left: 96, top: 1300, width: 900, height: 140 }); // the first item is off screen below
  assert.equal(focusReturnFirst(dom.root), true);
  assert.equal(dom.document.activeElement, rows[0]);
  assert.deepEqual(dom.scrolls, [], 'the last resort in pointer modality: no scroll either');
  assert.equal(currentElement(), null);
});

test('a return in pointer modality never snaps a tracked row to its item (not focusElement(reveal: false))', () => {
  const dom = page({ input: 'pointer' });
  const row = trackedRow(dom);
  dom.root.append(row.host);
  assert.equal(row.track.offset, 0);
  dom.document.activeElement = dom.document.body;
  assert.equal(focusReturn(row.tiles[9]), true, 'tile 9 sits outside the track window (0–1000)');
  assert.equal(row.track.offset, 0, 'the track stays where the user left it');
  assert.deepEqual(dom.scrolls, []);
  // By keyboard the same return brings tile 9 into the track window.
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  dom.document.activeElement = dom.document.body;
  assert.equal(focusReturn(row.tiles[9]), true);
  assert.ok(row.track.offset > 0, `keyboard: the track moved to show tile 9 (offset ${row.track.offset})`);
});

test('the first arrow after pointer use with no content zone on screen lights the top bar\'s tab, no scroll; Down then enters the page', () => {
  const dom = page({ input: 'pointer' });
  const chrome = dom.layout(dom.el('div', { class: 'app-chrome' }), { left: 0, top: 0, width: 1920, height: 72 });
  const bar = dom.el('nav', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'topbar', 'data-focus-memory': 'off' });
  const tabs = ['home', 'movies', 'shows'].map((name, index) => dom.layout(dom.el('a', { href: `#/${name}`, 'data-focus-key': `tab:${name}`, ...(index === 1 ? { 'data-focus-entry': '' } : {}) }), { left: 200 + index * 120, top: 16, width: 100, height: 40 }));
  bar.append(...tabs);
  dom.layout(bar, { left: 200, top: 16, width: 400, height: 40 });
  chrome.append(bar);
  const actions = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'detail-actions' });
  const play = dom.layout(dom.el('button', { 'data-focus-key': 'detail:play' }), { left: 96, top: 200, width: 160, height: 56 });
  actions.append(play);
  dom.layout(actions, { left: 96, top: 200, width: 600, height: 56 });
  const techZone = dom.el('div', { 'data-focus-zone': 'row', 'data-focus-zone-key': 'tech' });
  const tech = dom.layout(dom.el('button', { 'data-focus-key': 'tech:toggle' }), { left: 96, top: 1300, width: 240, height: 52 });
  techZone.append(tech);
  dom.layout(techZone, { left: 96, top: 1300, width: 240, height: 52 });
  dom.root.append(chrome, actions, techZone);
  // Hover Play, the pointer leaves it, the wheel takes the page to its bottom: Play far above the window, the technical-
  // details toggle under the top bar (10–62 px, the bar is 72), nothing focusable in the window.
  focusElement(play, { source: 'pointer' });
  setCurrent(null);
  dom.layout(play, { left: 96, top: -900, width: 160, height: 56 });
  dom.layout(actions, { left: 96, top: -900, width: 600, height: 56 });
  dom.layout(tech, { left: 96, top: 10, width: 240, height: 52 });
  dom.layout(techZone, { left: 96, top: 10, width: 240, height: 52 });
  dom.document.documentElement.setAttribute('data-input', 'keyboard');
  assert.equal(moveFocus('down'), true);
  assert.equal(currentElement(), tabs[1], 'the top bar\'s current tab is lit (it is on screen)');
  assert.equal(dom.document.activeElement, tabs[1]);
  assert.deepEqual(dom.scrolls, [], 'no page scroll on the first key');
  assert.equal(moveFocus('down'), true);
  assert.equal(dom.document.activeElement, tech, 'Down from the bar enters the nearest content zone (under the bar)');
  assert.equal(currentElement(), tech);
  assert.equal(dom.scrolls.length, 1, 'and reveals it (a move may scroll)');
});

// ---- Two rules no other test guards (breaking either one passed every other test) -------------------------------------

test('track.shows: an item counts as shown only while at least half of it is inside the track window (belt and braces)', () => {
  const dom = page();
  const row = trackedRow(dom); // pitch 200, items 180 wide, a 1000-px window
  dom.root.append(row.host);
  assert.deepEqual([0, 1, 2, 3, 4, 5].map((i) => row.track.shows(i)), [true, true, true, true, true, false], 'at offset 0: items 0–4, not 5 (at 1000)');
  row.track.restore({ offset: 1200 });
  assert.deepEqual([5, 6, 10, 11].map((i) => row.track.shows(i)), [false, true, true, false], 'at offset 1200: items 6–10');
  row.track.restore({ offset: 90 });
  assert.equal(row.track.shows(0), true, 'exactly half (90 of 180 px) still shows');
  row.track.restore({ offset: 91 });
  assert.equal(row.track.shows(0), false, 'less than half does not');
  assert.equal(row.track.shows(-1), false);
});

test('a grid is entered at its remembered card only while that card is on screen (as a tracked row is)', () => {
  const dom = page();
  const { zone, cards } = grid(dom);
  const { zone: rail, letters } = alphabet(dom);
  dom.root.append(zone, rail);
  focusElement(cards[7], { source: 'key' }); // remembered (row 1, column 1)
  focusElement(letters[1], { source: 'key' });
  const from = letters[1].getBoundingClientRect();
  assert.equal(entryTarget(zone, 'left', from), cards[7], 'on screen: its memory');
  // The page scrolled on (the grid moved up 2,000 px): card 7 is far above the window now.
  dom.layout(zone, { left: 96, top: -1700, width: 6 * 288, height: 500 * 400 });
  for (const [index, card] of cards.entries()) dom.layout(card, { left: 96 + (index % 6) * 288, top: -1700 + Math.floor(index / 6) * 400, width: 272, height: 380 });
  const entered = entryTarget(zone, 'left', from);
  assert.notEqual(entered, cards[7], 'an off-screen remembered card is not trusted');
  const box = entered.getBoundingClientRect();
  assert.ok(box.bottom > 0 && box.top < 1080, `the card entered is on screen (${box.top}–${box.bottom})`);
});
