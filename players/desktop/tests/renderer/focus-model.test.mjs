// Focus model (core/focus-model.js): in-zone moves, beam-first leaving, overrides are DOM (focus.js), entry
// precedence, goal x, wrap, grid index maths, lane and anchor slot, clamping.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  moveInZone, pickBeam, entryIndex, trackStep, trackReveal, trackMaxOffset, nearestBoundary, slotOf, pickNearestY, caretKeyPlan, currentLook, gridLaneTop,
  touchesFocus, FOCUS_ATTRIBUTES, tabWrapTarget,
} from '../../renderer/js/core/focus-model.js';
import { pickInDirection, pickNearestX } from '../../renderer/js/core/focus.js';

const rect = (left, top, width = 100, height = 50) => ({ left, top, width, height, right: left + width, bottom: top + height });

test('focus.js still re-exports the geometry pickers', () => {
  assert.equal(typeof pickInDirection, 'function');
  assert.equal(typeof pickNearestX, 'function');
});

test('rows move by index, stop at the ends unless they wrap or are open', () => {
  assert.deepEqual(moveInZone({ type: 'row', index: 2, count: 5, direction: 'right' }), { index: 3 });
  assert.deepEqual(moveInZone({ type: 'row', index: 0, count: 5, direction: 'left' }), { fail: true });
  assert.deepEqual(moveInZone({ type: 'row', index: 4, count: 5, direction: 'right' }), { fail: true });
  assert.deepEqual(moveInZone({ type: 'row', index: 4, count: 5, direction: 'right', wrap: true }), { index: 0 });
  assert.deepEqual(moveInZone({ type: 'row', index: 4, count: 5, direction: 'right', openEnds: true }), { leave: true });
  assert.deepEqual(moveInZone({ type: 'row', index: 1, count: 5, direction: 'down' }), { leave: true });
});

test('columns move by index; ends leave (or wrap in menus); sideways leaves', () => {
  assert.deepEqual(moveInZone({ type: 'column', index: 0, count: 3, direction: 'down' }), { index: 1 });
  assert.deepEqual(moveInZone({ type: 'column', index: 2, count: 3, direction: 'down' }), { leave: true });
  assert.deepEqual(moveInZone({ type: 'column', index: 0, count: 3, direction: 'up', wrap: true }), { index: 2 });
  assert.deepEqual(moveInZone({ type: 'column', index: 2, count: 3, direction: 'down', wrap: true }), { index: 0 });
  assert.deepEqual(moveInZone({ type: 'column', index: 1, count: 3, direction: 'left' }), { leave: true });
});

test('grids with a column count are index arithmetic, including a partial last row', () => {
  const grid = (index, direction, count = 10) => moveInZone({ type: 'grid', index, count, direction, cols: 4 });
  assert.deepEqual(grid(1, 'right'), { index: 2 });
  assert.deepEqual(grid(3, 'right'), { leave: true, failIfNone: true }, 'row end: a zone beside it may take the move');
  assert.deepEqual(grid(4, 'left'), { leave: true, failIfNone: true });
  assert.deepEqual(grid(1, 'down'), { index: 5 });
  assert.deepEqual(grid(7, 'down'), { index: 9 }, 'past the end of the partial last row → its last item');
  assert.deepEqual(grid(9, 'down'), { leave: true });
  assert.deepEqual(grid(5, 'up'), { index: 1 });
  assert.deepEqual(grid(2, 'up'), { leave: true });
  assert.deepEqual(grid(9, 'right'), { leave: true, failIfNone: true }, 'the last item has no right neighbour');
  assert.deepEqual(moveInZone({ type: 'grid', index: 0, count: 5, direction: 'down' }), { geometric: true });
});

test('beam: Settings content Left lands on the nav column, not a wider control lower down', () => {
  const nav = { name: 'nav', rect: rect(100, 200, 200, 300) };
  const subtitles = { name: 'subtitles-select', rect: rect(500, 650, 300, 40) }; // further left than the toggle, lower down
  const item = rect(900, 300, 60, 40); // a toggle in the content column
  assert.equal(pickBeam({ item }, 'left', [subtitles, nav]).name, 'nav');
});

test('beam: vertical leaves use the zone extent; smallest gap wins; no beam → null (no diagonal jumps)', () => {
  const zone = rect(0, 0, 1000, 60);
  const item = rect(800, 0, 100, 60);
  const near = { name: 'near', rect: rect(0, 100, 300, 50) }; // under the zone, not under the item
  const far = { name: 'far', rect: rect(700, 400, 300, 50) };
  assert.equal(pickBeam({ item, zone }, 'down', [far, near]).name, 'near');
  assert.equal(pickBeam({ item }, 'down', [{ name: 'diagonal', rect: rect(950, 100, 40, 40) }]), null);
});

test('beam: the top bar only counts when no content lies that way, unless the move starts there', () => {
  const item = rect(100, 500, 100, 40);
  const chrome = { name: 'topbar', chrome: true, rect: rect(0, 0, 1920, 72) };
  const row = { name: 'row', rect: rect(0, 200, 1920, 200) };
  assert.equal(pickBeam({ item }, 'up', [chrome, row]).name, 'row');
  assert.equal(pickBeam({ item }, 'up', [chrome]).name, 'topbar');
  assert.equal(pickBeam({ item: rect(0, 0, 100, 72) }, 'down', [chrome, row], { fromChrome: true }).name, 'row');
});

test('entry precedence: memory → [data-focus-entry] → goal x → first', () => {
  const rects = [{ rect: rect(0, 0) }, { rect: rect(120, 0) }, { rect: rect(240, 0) }, { rect: rect(360, 0) }];
  assert.equal(entryIndex({ count: 4, memoryIndex: 2, entry: 0, direction: 'down', goalX: 400, rects }), 2);
  assert.equal(entryIndex({ count: 4, memoryIndex: 2, memoryUsable: false, entry: 1, direction: 'down', goalX: 400, rects }), 1);
  assert.equal(entryIndex({ count: 4, direction: 'down', goalX: 300, rects }), 2);
  assert.equal(entryIndex({ count: 4, direction: 'down', goalX: 300, rects: rects.map((r, i) => ({ ...r, visible: i < 2 })) }), 1, 'only visible items');
  assert.equal(entryIndex({ count: 4, direction: 'down' }), 0);
  assert.equal(entryIndex({ count: 0, direction: 'down' }), -1);
  const column = [{ rect: rect(0, 0) }, { rect: rect(0, 100) }, { rect: rect(0, 200) }];
  assert.equal(entryIndex({ count: 3, direction: 'right', sourceY: 210, rects: column }), 2, 'sideways: nearest vertical centre');
  assert.equal(pickNearestY(0, []), null);
});

test('geometric entry narrows to the nearest line in the direction of travel first', () => {
  // A settings column: the controls differ in width, so a wider one lower down can sit nearer the goal x.
  const column = [{ rect: rect(1100, 400, 200, 40) }, { rect: rect(1100, 480, 200, 40) }, { rect: rect(1000, 560, 300, 40) }];
  const from = rect(950, 260, 300, 42);
  assert.equal(entryIndex({ count: 3, direction: 'down', goalX: 1100, rects: column, from }), 0, 'going down: the top item');
  assert.equal(entryIndex({ count: 3, direction: 'up', goalX: 1100, rects: column, from: rect(950, 700, 300, 42) }), 2, 'going up: the bottom item');
  // A grid entered from above: the first visual row, then the goal x within it.
  const grid = [0, 1, 2, 3, 4, 5].map((i) => ({ rect: rect((i % 3) * 120, 200 + Math.floor(i / 3) * 200, 100, 150) }));
  assert.equal(entryIndex({ count: 6, direction: 'down', goalX: 250, rects: grid, from: rect(0, 0, 400, 40) }), 2);
  // A row entered sideways: the near end.
  const row = [{ rect: rect(500, 0) }, { rect: rect(620, 0) }, { rect: rect(740, 0) }];
  assert.equal(entryIndex({ count: 3, direction: 'right', sourceY: 25, rects: row, from: rect(100, 0, 100, 50) }), 0);
  assert.equal(entryIndex({ count: 3, direction: 'left', sourceY: 25, rects: row, from: rect(1000, 0, 100, 50) }), 2);
});

test('track: Right from the lane slides exactly one pitch; the new item lands in slot 0', () => {
  const step = trackStep({ from: 3, to: 4, offset: 3 * 208, pitch: 208, maxOffset: 10 * 208 });
  assert.deepEqual(step, { offset: 4 * 208, anchorSlot: 0 });
});

test('track: anchor slot from the pointer — Right keeps slot k, Left walks back without motion, then slides', () => {
  const base = { pitch: 200, maxOffset: 4000 };
  // Pointer made item 5 current at slot 3 (offset 400): Right → item 6 still in slot 3, one pitch.
  assert.deepEqual(trackStep({ ...base, from: 5, to: 6, offset: 400 }), { offset: 600, anchorSlot: 3 });
  // Left from slot 3: walk back with no motion.
  assert.deepEqual(trackStep({ ...base, from: 6, to: 5, offset: 600, anchorSlot: 3 }), { offset: 600, anchorSlot: 2 });
  // Lane 0: from slot 0, Left slides one pitch and stays at slot 0.
  assert.deepEqual(trackStep({ ...base, from: 3, to: 2, offset: 600, anchorSlot: 0 }), { offset: 400, anchorSlot: 0 });
});

test('track: lane 1 keeps both neighbours of the current item fully in view', () => {
  const base = { pitch: 200, maxOffset: 4000, lane: 1 };
  assert.deepEqual(trackStep({ ...base, from: 0, to: 1, offset: 0 }), { offset: 0, anchorSlot: 1 }, 'walks to the lane first');
  assert.deepEqual(trackStep({ ...base, from: 1, to: 2, offset: 0 }), { offset: 200, anchorSlot: 1 });
  assert.deepEqual(trackStep({ ...base, from: 5, to: 4, offset: 800, anchorSlot: 1 }), { offset: 600, anchorSlot: 1 }, 'left slides, the item stays in slot 1');
  assert.deepEqual(trackStep({ ...base, from: 1, to: 0, offset: 0 }), { offset: 0, anchorSlot: 0 }, 'the first item ends in slot 0');
  assert.equal(trackReveal({ index: 9, offset: 0, pitch: 200, maxOffset: 4000, start: 96, width: 192, viewport: 1920, lane: 1 }), 1600);
});

test('track: at the row end the item walks right through the visible slots; never past maxOffset', () => {
  const step = trackStep({ from: 18, to: 19, offset: 3000, pitch: 200, maxOffset: 3000 });
  assert.equal(step.offset, 3000);
  assert.ok(slotOf(19, step.offset, 200) > 0);
  assert.equal(trackStep({ from: 0, to: 1, offset: 0, pitch: 200, maxOffset: 120 }).offset, 120, 'clamped to a short track');
});

test('track: a held Left on a lane-0 row leads by one slot, so the item it lands on is already in view', () => {
  const base = { pitch: 208, maxOffset: 4000 };
  // First repeat from slot 0: the item to the left peeks at slot -1; the lead brings it to slot 1 (one two-pitch glide).
  assert.deepEqual(trackStep({ ...base, from: 10, to: 9, offset: 10 * 208, lead: true }), { offset: 8 * 208, anchorSlot: 1 });
  // Then every repeat: the next item is at slot 0 (fully in view) when it becomes current, and slides to slot 1.
  const next = trackStep({ ...base, from: 9, to: 8, offset: 8 * 208, anchorSlot: 1, lead: true });
  assert.deepEqual(next, { offset: 7 * 208, anchorSlot: 1 });
  assert.ok(slotOf(8, 8 * 208, 208) >= 0, 'in view before the slide');
  // Without the lead (a single press) lane 0 keeps its one-pitch slide to slot 0.
  assert.deepEqual(trackStep({ ...base, from: 10, to: 9, offset: 10 * 208 }), { offset: 9 * 208, anchorSlot: 0 });
  // At the row's start the lead runs out: the item walks to slot 0 with no motion.
  assert.deepEqual(trackStep({ ...base, from: 1, to: 0, offset: 0, anchorSlot: 1, lead: true }), { offset: 0, anchorSlot: 0 });
});

test('track: no shiver at a row\'s end — a residual slide under a quarter pitch is skipped, the item walks a slot', () => {
  const max = 10 * 208 + 16; // the track's last 16 px
  const step = trackStep({ from: 10, to: 11, offset: 10 * 208, pitch: 208, maxOffset: max, viewport: 1920, start: 96, width: 192 });
  assert.equal(step.offset, 10 * 208, 'the track holds');
  assert.equal(step.anchorSlot, 1, 'the item walks one slot');
  const again = trackStep({ from: 11, to: 12, offset: step.offset, anchorSlot: step.anchorSlot, pitch: 208, maxOffset: max, viewport: 1920, start: 96, width: 192 });
  assert.equal(again.offset, 10 * 208);
  // A full-pitch step near the end is unaffected.
  assert.equal(trackStep({ from: 9, to: 10, offset: 9 * 208, pitch: 208, maxOffset: max }).offset, 10 * 208);
});

test('track: an item moved out of view (wheel) is revealed at the lane, otherwise steps stay one pitch', () => {
  const step = trackStep({ from: 2, to: 3, offset: 1600, pitch: 200, maxOffset: 4000, viewport: 1800, start: 96, width: 192 });
  assert.deepEqual(step, { offset: 600, anchorSlot: 0 });
});

test('trackReveal keeps a visible item still and brings a hidden one to the lane', () => {
  const geo = { pitch: 208, maxOffset: 2000, start: 96, width: 192, viewport: 1920 };
  assert.equal(trackReveal({ ...geo, index: 3, offset: 0 }), 0);
  assert.equal(trackReveal({ ...geo, index: 12, offset: 0 }), 2000, 'clamped to the end');
  assert.equal(trackReveal({ ...geo, index: 8, offset: 0 }), 8 * 208);
});

test('trackMaxOffset and nearestBoundary', () => {
  assert.equal(trackMaxOffset({ count: 3, pitch: 208, width: 192, start: 96, viewport: 1920 }), 0, 'short rows do not move');
  assert.equal(trackMaxOffset({ count: 20, pitch: 208, width: 192, start: 96, viewport: 1920 }), 96 + 19 * 208 + 192 + 96 - 1920);
  assert.equal(nearestBoundary(320, 208, 4000), 416);
  assert.equal(nearestBoundary(3990, 208, 4000), 4000, 'the end is a boundary');
  assert.equal(nearestBoundary(110, 208, 4000), 208);
  assert.equal(nearestBoundary(-50, 208, 4000), 0);
  assert.equal(nearestBoundary(5000, 208, 4000), 4000);
});

test('a caret the pointer left hidden: arrows only reveal; Enter / Space reveal and activate it when it is on screen', () => {
  assert.deepEqual(caretKeyPlan({ key: 'Enter', hidden: true, onScreen: true }), { reveal: true, consume: false }, 'one Enter plays (owner-pack defect)');
  assert.deepEqual(caretKeyPlan({ key: ' ', hidden: true, onScreen: true }), { reveal: true, consume: false });
  assert.deepEqual(caretKeyPlan({ key: 'Enter', hidden: true, onScreen: false }), { reveal: true, consume: true }, 'out of sight: shown first, never activated unseen');
  assert.deepEqual(caretKeyPlan({ key: 'ArrowDown', hidden: true, onScreen: true }), { reveal: true, consume: true }, 'the first arrow shows where you are');
  assert.deepEqual(caretKeyPlan({ key: 'Enter', hidden: false, onScreen: true }), { reveal: false, consume: false }, 'already shown: nothing to do');
});

test('currentLook: the current item\'s recipe kind for html[data-current-look]', () => {
  assert.equal(currentLook('field'), 'field', 'a text field: the form\'s primary yields');
  assert.equal(currentLook('tile'), 'tile', 'a tile: the primary keeps its light rest (lift + light, no white platter)');
  assert.equal(currentLook('platter-item'), 'platter-item');
  assert.equal(currentLook(undefined), 'platter', 'a focusable without data-look draws the platter recipe');
  assert.equal(currentLook('Bad Value"]'), 'platter', 'never writes an arbitrary string into the html attribute');
  assert.equal(currentLook('tile', { current: false }), null, 'nothing current: no attribute, the primary rests light');
});

test('gridLaneTop: the peek above a grid card, never leaving the card cut', () => {
  // 1920×1080: the lane keeps 35 % of a 400 px pitch above the card.
  assert.equal(gridLaneTop({ bandTop: 160, bandBottom: 1048, freeTop: 136, freeBottom: 1080, height: 360, peek: 140 }), 300);
  // TV 900×600 (measured: art 321–622 in a 600 px window): the peek shrinks so the card ends on the band's bottom.
  const tv = { bandTop: 190, bandBottom: 568, freeTop: 166, freeBottom: 600, height: 356, peek: 133 };
  assert.equal(gridLaneTop(tv), 212);
  assert.ok(gridLaneTop(tv) + tv.height <= tv.bandBottom, 'whole inside the band');
  // Desktop 900×600 (art 379–683): the card (352) is taller than the band (320): no peek, whole in the free area.
  const desk = { bandTop: 248, bandBottom: 568, freeTop: 224, freeBottom: 600, height: 352, peek: 135 };
  const top = gridLaneTop(desk);
  assert.ok(top >= desk.freeTop && top + desk.height <= desk.freeBottom, `whole on screen (${top})`);
  assert.equal(top, 248);
  // Taller still (an even smaller window): it rises to end at the free area's bottom, but never under the bar.
  assert.equal(gridLaneTop({ ...desk, height: 370 }), 230);
  assert.equal(gridLaneTop({ ...desk, height: 420 }), 224, 'taller than the free area: its top (the art) shows first');
  // No peek asked (no pitch known): the band's top.
  assert.equal(gridLaneTop({ bandTop: 100, bandBottom: 900, height: 300 }), 100);
});

// ---- Layout epochs -----------------------------------------------------------------------------------------------------

test('touchesFocus: adding or removing focusables and zones counts; text does not; focus attributes on focus kinds count', () => {
  const STRUCTURE = 'button, [data-focus-zone]';
  const KINDS = 'button, [tabindex], [data-focus-zone]';
  // A fake element: `tag` decides what it matches, `inner` whether it holds a focusable.
  const el = (tag, { inner = false, attrs = {} } = {}) => ({
    nodeType: 1,
    matches: (selector) => selector.split(',').map((part) => part.trim()).includes(tag),
    querySelector: () => (inner ? {} : null),
    getAttribute: (name) => attrs[name] ?? null,
  });
  const text = { nodeType: 3 };
  const options = { structure: STRUCTURE, kinds: KINDS };
  const child = (added = [], removed = []) => ({ type: 'childList', addedNodes: added, removedNodes: removed });
  const attr = (target, name, oldValue = null) => ({ type: 'attributes', target, attributeName: name, oldValue, addedNodes: [], removedNodes: [] });
  assert.equal(touchesFocus(child([el('button')]), options), true, 'a button added');
  assert.equal(touchesFocus(child([], [el('div', { inner: true })]), options), true, 'a row of buttons removed');
  assert.equal(touchesFocus(child([text], [text]), options), false, 'the player clock / panel words');
  assert.equal(touchesFocus(child([el('span')]), options), false, 'a fact chip');
  assert.equal(touchesFocus(attr(el('div', { inner: true }), 'inert', null), options), true, 'the player chrome going inert');
  assert.equal(touchesFocus(attr(el('button'), 'disabled', null), options), true, 'a button disabled');
  assert.equal(touchesFocus(attr(el('[data-focus-zone]'), 'hidden', ''), options), true, 'a zone shown again');
  assert.equal(touchesFocus(attr(el('div'), 'hidden', null), options), false, "Home's filmstrip: no focusable in it");
  assert.equal(touchesFocus(attr(el('div'), 'tabindex', '0'), options), true, 'a tabindex removed (it had one)');
  assert.equal(touchesFocus(attr(text, 'hidden'), options), false);
  assert.deepEqual([...FOCUS_ATTRIBUTES], ['hidden', 'inert', 'disabled', 'tabindex', 'data-focus-skip']);
  // An alphabet letter (a native button) skipped or un-skipped in place rebuilds the zone lists.
  assert.equal(touchesFocus(attr(el('button'), 'data-focus-skip', null), options), true, 'a button skipped in place');
  assert.equal(touchesFocus(attr(el('button'), 'data-focus-skip', ''), options), true, 'a button un-skipped in place');
});

test('touchesFocus: a tabindex change counts only when it moves its element in or out of the focusable set', () => {
  const el = (tag, attrs = {}) => ({
    nodeType: 1,
    matches: (selector) => selector.split(',').map((part) => part.trim()).includes(tag),
    querySelector: () => null,
    getAttribute: (name) => attrs[name] ?? null,
  });
  // `native`: focusable whatever their tabindex (focus.js passes its FOCUSABLE list without the [tabindex] clause).
  const options = { structure: 'a[href], button, [tabindex]', kinds: 'a[href], button, [tabindex], div', native: 'a[href], button' };
  const tab = (target, oldValue) => ({ type: 'attributes', target, attributeName: 'tabindex', oldValue, addedNodes: [], removedNodes: [] });
  // The rail's roving tab stop on its tiles (a[href]): a tile is focusable at −1 and at 0, so the zone lists stand.
  assert.equal(touchesFocus(tab(el('a[href]', { tabindex: '0' }), '-1'), options), false, 'a tile becomes the Tab stop');
  assert.equal(touchesFocus(tab(el('a[href]', { tabindex: '-1' }), '0'), options), false, 'a tile stops being the Tab stop');
  assert.equal(touchesFocus(tab(el('a[href]', { tabindex: '-1' }), null), options), false, 'a tile gets its first tabindex');
  assert.equal(touchesFocus(tab(el('button', { tabindex: '0' }), '-1'), options), false, 'an enabled button');
  // Elements that only the tabindex makes focusable.
  assert.equal(touchesFocus(tab(el('div', { tabindex: '0' }), '-1'), options), true, 'a div joins the focusable set');
  assert.equal(touchesFocus(tab(el('div', { tabindex: '-1' }), '0'), options), true, 'a div leaves it');
  assert.equal(touchesFocus(tab(el('div', { tabindex: '0' }), null), options), true, 'a div given tabindex 0');
  assert.equal(touchesFocus(tab(el('div'), '-1'), options), false, 'a div loses a tabindex of −1: out before and after');
  assert.equal(touchesFocus(tab(el('div', { tabindex: '-1' }), null), options), false, 'a div given tabindex −1: still out');
  assert.equal(touchesFocus(tab(el('div', { tabindex: '2' }), '0'), options), false, 'another positive value: in before and after');
  // A disabled button is not native: only its tabindex keeps it focusable (FOCUSABLE's [tabindex] clause).
  assert.equal(touchesFocus(tab(el('button[disabled]', { tabindex: '-1' }), '0'), options), true, 'a disabled button loses its tab stop');
  // Without `native`, every element is judged by its tabindex alone.
  assert.equal(touchesFocus(tab(el('a[href]', { tabindex: '0' }), '-1'), { structure: options.structure, kinds: options.kinds }), true);
});

test('tabWrapTarget: a Tab with no stop beyond the focused element goes to the stop at the other end; any other Tab is the browser\'s', () => {
  const [topbar, tile] = [{ n: 'topbar:home (the first stop)' }, { n: 'rail tile (after the last stop)' }];
  assert.equal(tabWrapTarget({ active: tile, beyond: false, edge: topbar }), topbar, 'Tab out of the rail: the first stop');
  assert.equal(tabWrapTarget({ active: topbar, beyond: false, edge: tile }), tile, 'Shift+Tab back from the top bar: the last stop');
  assert.equal(tabWrapTarget({ active: tile, beyond: true, edge: topbar }), null, 'a stop lies that way: the browser steps');
  assert.equal(tabWrapTarget({ active: tile, beyond: false, edge: tile }), null, 'the only stop: nothing to wrap to');
  assert.equal(tabWrapTarget({ active: tile, beyond: false, edge: null }), null, 'no stop at all');
  assert.equal(tabWrapTarget({ active: null, beyond: false, edge: topbar }), null, 'nothing focused: the browser\'s Tab');
});
