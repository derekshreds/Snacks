// Focus engine: spatial navigation, the one "current" item, keyboard / remote /
// pointer modality, focus recovery, reveal and page scrolling, and route snapshots.
//
// One highlight, always: the engine owns html-wide `data-current` (+ `data-current-source`) and keeps it on
// at most one element. Every focus look in the CSS keys on [data-current] — never :hover or :focus-visible.
//   keyboard / remote (html[data-input="keyboard"|"remote"]): the DOM-focused element is current.
//   pointer (a real move, a press or the wheel): the hovered focusable is current; over no focusable, nothing is.
//   Hover lights, it never moves the keyboard's caret (DOM focus stays where the keys, a click or the app put it —
//   only inside a menu or list, role=menu / listbox, is the hovered row also the selection the arrows go on from).
//   Hover never scrolls anything (focusElement follow: false). The first arrow after pointer use reveals the caret
//   without moving; Enter / Space reveal it and activate it in the same press when it is on screen and the pointer
//   lights nothing else (else that press only shows it).
// Moves (core/move-scheduler.js decides when; this module decides where, with core/focus-model.js):
//   inside a zone by index; leaving a zone by its explicit override (data-focus-up|down|left|right =
//   "<zone-key>"|"none"), else beam-first (no diagonal jumps); entering a zone at its memory →
//   [data-focus-entry] → goal x → first item. Rows in owned tracks (core/track.js) move by the lane rule.
//   The page scrolls only by the engine's tween (core/motion.js), by the reveal rules (Reveal, below). A keyboard
//   or remote move never leaves the new current item outside the window: when the page would trail that
//   far (a partly hidden row, a held key's run of steps), the tween starts from the nearest position that
//   shows the item whole, then glides on — the rule Home's first Down uses for its rail.
//
// Markup contract (additive to the original):
//   data-focus-zone="row|column|grid"   data-focus-zone-key="…"      data-focus-section   data-focus-key="…"
//   data-autofocus   data-focus-skip   data-focus-open-ends   data-focus-chrome   data-focus-scroll="top"
//   data-focus-entry (item)   data-focus-memory="off"   data-focus-up/-down/-left/-right   data-focus-wrap
//   data-focus-track (row in an owned track)   data-focus-cols="<n>" (grid, written by grid.js)
//   data-focus-collection (rows/grids whose siblings recede while one item is current)
//   data-current-host (a container whose look follows "one of mine is current": a settings row, an episode row,
//   a grid cell; the engine marks it, so CSS never needs :has([data-current]), which re-matches on every move)
//   data-focus-rail (a vertical drum of rows: Home; repeat cap CAPS.rail)   data-focus-hover="intent" (the
//   owner runs pointer hover intent itself; the engine never changes current over it)
//   data-focus-lookahead="<n>" (a column of tall rows: under key repeat the page reveals n rows ahead, not one)
//   data-focus-scroll-x (a strip that scrolls sideways by itself, e.g. a narrow TV filter bar: a sideways move keeps
//   the new current item inside it, instantly)
// Engine-owned (never in templates): data-current, data-current-source, data-recede, data-has-current (on the
// current item's zone and its nearest data-current-host), html[data-input], html[data-current-look] (the current
// item's recipe kind, absent when nothing is current: a primary keeps its light rest only beside a tile or a lift).

import { pickInDirection, pickNearestX, moveInZone, pickBeam, entryIndex, caretKeyPlan, currentLook, gridLaneTop, touchesFocus as touchesFocusModel, FOCUS_ATTRIBUTES, tabWrapTarget } from './focus-model.js';
import { createPageTween, reducedMotion, TAU } from './motion.js';
import { CAPS } from './move-scheduler.js';
import { trackOf } from './track.js';
import { isEditable } from './keys.js';

export { pickInDirection, pickNearestX };

// Focusable whatever their tabindex (a roving tab stop on these moves nothing in or out of the focusable set).
const NATIVE_FOCUSABLE = [
  'a[href]', 'button:not([disabled])', 'input:not([disabled]):not([type="hidden"])', 'select:not([disabled])',
  'textarea:not([disabled])', '[contenteditable="true"]',
].join(',');
const FOCUSABLE = `${NATIVE_FOCUSABLE},[tabindex]:not([tabindex="-1"])`;
const CHROME = '.app-chrome, [data-focus-chrome]';
const FOCUS_STRUCTURE = `${FOCUSABLE}, [data-focus-zone], [data-index], [hidden], [inert], [data-focus-skip]`;
// Elements whose focusability `hidden` / `inert` / `disabled` / `tabindex` decide, whatever those attributes say now.
const FOCUS_KINDS = 'a[href], button, input, select, textarea, [tabindex], [contenteditable], [data-focus-zone], [data-index], [data-focus-skip]';

/** A mutation record that can change what is focusable or where (focus-model.js touchesFocus). */
const touchesFocus = (record) => touchesFocusModel(record, { structure: FOCUS_STRUCTURE, kinds: FOCUS_KINDS, native: NATIVE_FOCUSABLE });
const BAND_MARGIN_TOP = 24; // the reveal band starts this far below the top chrome
const BAND_MARGIN_BOTTOM = 32; // and ends this far above the dock / window bottom
const SECTION_DEEP_TOP = 72; // a section taller than the band: the target sits this far below the chrome
const GRID_PEEK = 0.35; // the grid lane: 35 % of the previous row peeks above the focused one
const POINTER_SLOP = 6; // px a pointer must move after a key before it counts as pointer use

const doc = () => globalThis.document;
const html = () => doc().documentElement;
const isTvMode = () => html().hasAttribute('data-tv');

let current = null; // the element carrying data-current
let recedeZone = null;
let hosts = []; // the elements carrying data-has-current (the current's zone and its data-current-host)
const listeners = new Set();
const keyMoveListeners = new Set(); // onKeyMove
let goalX = null;
let goalOwner = null; // the element the goal x belongs to; any other focus change resets it
const memory = new Map(); // zone key → { key, index }
const elementMemory = new WeakMap(); // zone element → element (zones without a key)
let pendingSource = null; // source of the focus change the engine is making right now
let lastFocused = null; // { el, key, zone, zoneKey, index, layer, rect }
let navigating = false;
let pageTween = null;
let installed = false;
let epoch = 0;
let pointerBlurAt = -1; // a pointerdown on nothing focusable (an intentional blur)
let keyPointer = null; // pointer position at the last key
let lastPointer = null;

// ---- DOM helpers -----------------------------------------------------------------------------

export function isVisible(element) {
  if (!element?.isConnected) return false;
  if (element.closest('[hidden],[inert]')) return false;
  const rect = element.getBoundingClientRect();
  return rect.width > 0 && rect.height > 0;
}

/** Focusable, visible, navigable elements inside `scope`. */
export function focusables(scope = doc().body) {
  return [...scope.querySelectorAll(FOCUSABLE)].filter((element) => !element.hasAttribute('data-focus-skip') && isVisible(element));
}

/** An element that can be current: a real control (not a view root, layer or the player stage). */
function navigable(element) {
  return Boolean(element?.nodeType === 1 && element.matches?.(FOCUSABLE) && !element.closest('[inert]'));
}

function usable(element) {
  if (!element?.isConnected || element.disabled || element.closest('[hidden],[inert]')) return false;
  return element.getClientRects().length > 0;
}

/**
 * Structurally focusable, with no layout read: connected, enabled, not skipped, not inside a hidden, inert or pending
 * part. Collections (data-focus-collection) list their items by this test, to keep keys fast: on the sparse grid every
 * off-screen card sits in a content-visibility:auto cell, and a rect read there forced that cell's own style + layout —
 * 226–326 ms per key into a 3,200-title grid. The one item a move lands on is still checked by rect (usable()).
 */
function present(element) {
  return Boolean(element?.isConnected) && !element.disabled && !element.hasAttribute('data-focus-skip') && !element.closest('[hidden],[inert],[data-pending]');
}

const itemCache = new WeakMap(); // zone → { epoch, items }
const structural = (zone) => zone.hasAttribute('data-focus-collection');

function zoneItems(zone) {
  const cached = itemCache.get(zone);
  if (cached && cached.epoch === epoch) return cached.items;
  const check = structural(zone) ? present : usable;
  const items = [...zone.querySelectorAll(FOCUSABLE)]
    .filter((element) => !element.hasAttribute('data-focus-skip') && element.closest('[data-focus-zone]') === zone && check(element));
  itemCache.set(zone, { epoch, items });
  return items;
}

/** True when a zone has at least one navigable item (stops at the first; no full list for big grids). */
function hasItems(zone) {
  const cached = itemCache.get(zone);
  if (cached && cached.epoch === epoch) return cached.items.length > 0;
  const check = structural(zone) ? present : usable;
  for (const element of zone.querySelectorAll(FOCUSABLE)) {
    if (!element.hasAttribute('data-focus-skip') && element.closest('[data-focus-zone]') === zone && check(element)) return true;
  }
  return false;
}

/**
 * Builds a zone's item list now, ahead of the first key (an idle moment after a view's first paint): the rect checks
 * the list needs then run outside any key (without this, the first Home key after a launch or Settings → Home paid
 * a forced style recalc + layout for them). Kept until the next layout epoch, like any list.
 */
export function warmZone(zone) {
  if (zone?.isConnected && zone.matches?.('[data-focus-zone]')) zoneItems(zone);
}

/** The cells of a sparse grid (data-focus-cols over direct [data-index] children, grid.js), or null for other zones. */
function gridCells(zone) {
  if (!zone?.dataset?.focusCols) return null;
  const cells = zone.querySelectorAll(':scope > [data-index]');
  return cells.length ? cells : null;
}

/** A grid cell's card control when its page is loaded and the card can take focus (structural: no layout read). */
function cellControl(cell) {
  if (!cell || cell.hasAttribute('data-pending')) return null;
  const control = cell.querySelector(FOCUSABLE);
  return control && present(control) ? control : null;
}

/** The loaded card nearest `index` (by index distance, outward), or null. */
function nearestCard(cells, index) {
  const count = cells.length;
  for (let distance = 0; index - distance >= 0 || index + distance < count; distance++) {
    const after = cellControl(cells[index + distance]);
    if (after) return after;
    const before = distance ? cellControl(cells[index - distance]) : null;
    if (before) return before;
  }
  return null;
}

/** Index of an item in its zone: sparse grids by their cell index, owned tracks by their model, else the list. */
function indexIn(zone, element) {
  if (!zone) return -1;
  const cell = zone.dataset.focusCols ? element.closest('[data-index]') : null;
  if (cell && zone.contains(cell)) return Number(cell.dataset.index);
  const track = zone.matches('[data-focus-track]') ? trackOf(zone) : null;
  if (track) return track.indexOf(element);
  return zoneItems(zone).indexOf(element);
}

const zoneOf = (element) => element?.closest?.('[data-focus-zone]') ?? null;
const zoneKeyOf = (zone) => zone?.dataset?.focusZoneKey ?? null;
const keyOf = (element) => element?.closest?.('[data-focus-key]')?.dataset.focusKey ?? null;
const layerOf = (element) => element?.closest?.('.layer') ?? doc().querySelector('#app') ?? doc().body;

/** A zone's box for beam tests: owned tracks use their (unmoving) viewport, not the translated track. */
function zoneRect(zone) {
  const box = zone.matches('[data-focus-track]') ? zone.closest('[data-track-viewport]') ?? zone : zone;
  return box.getBoundingClientRect();
}

function findZone(key, scope) {
  if (!key) return null;
  const selector = `[data-focus-zone-key="${CSS.escape(key)}"]`;
  return scope?.querySelector?.(selector) ?? doc().querySelector(selector);
}

/** Height of the sticky chrome at the top (top bar, and an open status banner under it) and the dock at the bottom (and an
 *  open status banner above it). The banner is an overlay (components/banner.js): it covers what lies under it. */
export function chromeInsets() {
  const header = doc().querySelector('.app-chrome');
  const style = header ? getComputedStyle(header) : null;
  // A bare route keeps the chrome in the flow, hidden (layout.css): it covers nothing then.
  const shown = Boolean(style && style.display !== 'none' && style.visibility !== 'hidden');
  let top = shown ? header.getBoundingClientRect().bottom : 0;
  let bottom = parseFloat(getComputedStyle(html()).getPropertyValue('--dock-h')) || 0;
  const banner = shown ? doc().querySelector('.banner-slot[data-open] .banner') : null;
  if (banner) {
    const rect = banner.getBoundingClientRect();
    if (banner.closest('.banner-slot').dataset.place === 'bottom') bottom = Math.max(bottom, globalThis.window.innerHeight - rect.top);
    else top = Math.max(top, rect.bottom);
  }
  return { top: Math.max(0, top), bottom };
}

// ---- Current (the one highlight) ---------------------------------------------------------------

export function currentElement() {
  return current;
}

/** Subscribe to current changes: fn(element | null, previous | null, source). Returns an unsubscribe. */
export function onCurrentChange(fn) {
  listeners.add(fn);
  return () => listeners.delete(fn);
}

function modality() {
  return html().dataset.input ?? (isTvMode() ? 'remote' : 'pointer');
}

function setModality(value) {
  if (html().dataset.input === value) return;
  html().dataset.input = value;
  updateRecede();
}

/** Moves the highlight. `source`: key | pointer | restore | program. Strictly one element at a time. */
export function setCurrent(element, { source = 'program' } = {}) {
  const next = element && navigable(element) ? element : null;
  if (next === current) {
    if (next && next.dataset.currentSource !== source) next.dataset.currentSource = source;
    return;
  }
  const previous = current;
  if (previous) {
    previous.removeAttribute('data-current');
    previous.removeAttribute('data-current-source');
  }
  current = next;
  if (next) {
    next.setAttribute('data-current', '');
    next.dataset.currentSource = source;
  }
  markHosts(next);
  markLook(next);
  updateRecede();
  for (const fn of listeners) {
    try {
      fn(next, previous, source);
    } catch (error) {
      globalThis.reportError?.(error);
    }
  }
}

/** The current item's zone and its nearest [data-current-host] carry data-has-current (touching only the
 *  elements that change, so a move invalidates two small subtrees, never a :has() match over the page). */
function markHosts(element) {
  const next = element ? [element.closest('[data-focus-zone]'), element.closest('[data-current-host]')].filter(Boolean) : [];
  for (const host of hosts) if (!next.includes(host)) host.removeAttribute('data-has-current');
  for (const host of next) if (!hosts.includes(host)) host.setAttribute('data-has-current', '');
  hosts = next;
}

/** html[data-current-look], written only when the kind changes (a tile → tile move on Home writes nothing). */
function markLook(element) {
  const look = currentLook(element?.closest('[data-look]')?.dataset.look, { current: Boolean(element) });
  const root = html();
  if ((root.dataset.currentLook ?? null) === look) return;
  if (look) root.dataset.currentLook = look;
  else delete root.dataset.currentLook;
}

/** Collections (rows, grids, profiles) dim their other items while one is current, keyboard/remote only. */
function updateRecede() {
  const zone = current && modality() !== 'pointer' ? current.closest('[data-focus-collection]') : null;
  if (zone === recedeZone) return;
  recedeZone?.removeAttribute('data-recede');
  recedeZone = zone;
  zone?.setAttribute('data-recede', '');
}

// ---- Memory ------------------------------------------------------------------------------------

function remember(element) {
  const zone = zoneOf(element);
  if (!zone) return;
  elementMemory.set(zone, element);
  const zoneKey = zoneKeyOf(zone);
  if (zoneKey) memory.set(zoneKey, { key: keyOf(element), index: indexIn(zone, element) });
}

/**
 * A new visit (the router, on every mount: after the new view root is attached, before the view renders). Zone memory
 * belongs to a history entry (a row remembers "for the Home visit"; an unvisited row starts at item 0, offset 0), so
 * only the memory of chrome zones still on screen (the top bar, a dock) is kept. Back re-seeds the view's zones from
 * the route snapshot (restoreFocusState); a query-only change (view.update) is no new visit. When memory survived
 * fresh mounts, the first Down into a remembered Home or detail row landed on a tile outside the window and glided the
 * track several pitches in one press.
 */
export function beginVisit() {
  for (const key of [...memory.keys()]) {
    const zone = findZone(key, doc());
    if (!zone || !zone.closest(CHROME)) memory.delete(key);
  }
}

/**
 * What to come back to when something opened from `element` closes (keys.js pushLayer: the layer's opener): the element,
 * its focus key, its zone's key and its index there. Each lets the return find the place again if the element is gone
 * (without them, the player's opener tile re-keyed by autoplay left focus on <body>).
 */
export function describeFocus(element) {
  if (!element || element === doc()?.body || element.nodeType !== 1) return { element: null, focusKey: null, zoneKey: null, index: -1 };
  const zone = zoneOf(element);
  return { element, focusKey: keyOf(element), zoneKey: zoneKeyOf(zone), index: zone ? indexIn(zone, element) : -1 };
}

/**
 * Focus returning to `element` (a layer closed, keys.js): a control is focused through the engine — current in keyboard /
 * remote modality, revealed, source 'restore'; anything else (the view outlet, the player stage) just takes DOM focus,
 * with no reveal (it is no item: revealing it would scroll the page to the view's top).
 * In pointer modality every return is DOM focus only, as before the return order existed (the page stays where the
 * user put it): no highlight, no reveal, no track snap — the focusin bookkeeping still remembers it. Without this, a
 * menu dismissed by mouse over a half-cut episode row glided the page 175 px to bring its opener whole.
 */
export function focusReturn(element, { reveal = true } = {}) {
  if (!element?.isConnected) return false;
  if (navigable(element) && modality() !== 'pointer') return focusElement(element, { reveal, source: 'restore' });
  element.focus?.({ preventScroll: true });
  return doc().activeElement === element;
}

/** focusFirst's pick for a focus return (the last step of the return order, keys.js): focused by focusReturn's rules. */
export function focusReturnFirst(scope = doc().body) {
  const target = firstTarget(scope);
  return target ? focusReturn(target) : false;
}

/** The control for a focus key inside `scope` (the keyed element or the first control in it) when it can take focus. */
export function findFocusable(key, scope = doc()) {
  if (!key) return null;
  const keyed = (scope ?? doc()).querySelector?.(`[data-focus-key="${CSS.escape(key)}"]`);
  const target = keyed?.matches(FOCUSABLE) ? keyed : keyed?.querySelector(FOCUSABLE);
  return target && !target.hasAttribute('data-focus-skip') && usable(target) ? target : null;
}

/**
 * Focuses the item now at `index` in the zone keyed `zoneKey` (inside `scope`), clamped to the zone's items — the
 * recovery rule for an element re-rendered away (recoverFocus), for callers that kept the place, not the element.
 */
export function focusZoneIndex(zoneKey, index, scope = doc(), { reveal = true, source = 'restore' } = {}) {
  const zone = findZone(zoneKey, scope);
  if (!zone || !Number.isFinite(index) || index < 0) return false;
  const cells = gridCells(zone);
  const target = cells
    ? nearestCard(cells, Math.min(index, cells.length - 1))
    : (() => {
      const items = zoneItems(zone);
      return items.length ? items[Math.min(index, items.length - 1)] : null;
    })();
  if (!target || !usable(target)) return false;
  // A return (the default) follows focusReturn's modality rule: in pointer modality nothing scrolls.
  return source === 'restore' ? focusReturn(target, { reveal }) : focusElement(target, { reveal, source });
}

function rememberedIndex(zone, items) {
  if (zone.dataset.focusMemory === 'off') return -1;
  const element = elementMemory.get(zone);
  if (element) {
    const index = items.indexOf(element);
    if (index !== -1) return index;
  }
  const entry = memory.get(zoneKeyOf(zone));
  if (entry?.key) {
    const index = items.findIndex((item) => keyOf(item) === entry.key);
    if (index !== -1) return index;
  }
  return -1;
}

/**
 * Share of an element inside the window's free area for it (0..1): below the chrome and a sticky toolbar it isn't in,
 * above the dock (freeArea) — the area the reveal rules bring it into, so "at least half shown" and "shown" are measured
 * alike (otherwise a card under the Movies filter bar counted 61 % shown with 39 % of it visible).
 */
function visibleShare(element, chrome = readChrome()) {
  const rect = element.getBoundingClientRect();
  if (!rect.width || !rect.height) return 0;
  const free = freeArea(chrome, element);
  const w = Math.max(0, Math.min(rect.right, innerWidth) - Math.max(rect.left, 0));
  const h = Math.max(0, Math.min(rect.bottom, free.bottom) - Math.max(rect.top, free.top));
  return (w * h) / (rect.width * rect.height);
}

// ---- Moving --------------------------------------------------------------------------------------

/** Repeat caps for a held arrow from the current element (move-scheduler.js). */
export function moveCap(direction) {
  const zone = zoneOf(doc().activeElement);
  const type = zone?.dataset.focusZone;
  const horizontal = direction === 'left' || direction === 'right';
  // The Home rail drum: rows step at most 6 per second, held or not.
  if (!horizontal && zone?.closest('[data-focus-rail]')) return CAPS.rail;
  if (type === 'row') return horizontal ? CAPS.row : CAPS.section;
  if (type === 'grid') return horizontal ? CAPS.gridHorizontal : CAPS.gridVertical;
  if (type === 'column') return horizontal ? CAPS.section : CAPS.column;
  return CAPS.section;
}

/**
 * Moves focus in a direction ('up'|'down'|'left'|'right') within `scope`. Returns true if handled.
 * The goal x only survives consecutive arrow moves: focus moved by anything else (a click, a route
 * change, a restored focus key) starts a fresh column, like a text caret.
 */
export function moveFocus(direction, scope = null, info = {}) {
  const started = globalThis.performance?.now?.() ?? 0;
  const from = doc().activeElement;
  if (from !== goalOwner) goalX = null;
  const handled = moveFrom(direction, scope, info);
  goalOwner = doc().activeElement;
  if (handled && goalOwner !== from) notifyKeyMove(direction, goalOwner);
  try {
    globalThis.performance?.measure?.('focus:move', { start: started, detail: { direction } });
  } catch {
    /* measure is best-effort */
  }
  return handled;
}

function moveFrom(direction, scope, info) {
  const root = scope ?? doc().querySelector('#app') ?? doc().body;
  const active = doc().activeElement;
  if (!active || active === doc().body || !root.contains(active) || !navigable(active)) {
    // Nothing navigable focused (a fresh page, the player stage): enter at the scope's first zone.
    return focusFirst(root, { source: 'key' }) || true;
  }
  // First press after pointer use: show where the caret is, don't move. The Home stage subject is
  // always shown lit (data-stage-subject), so there the first press moves.
  if (current !== active && !active.hasAttribute('data-stage-subject')) return showCaret(active, root, direction);
  const horizontal = direction === 'left' || direction === 'right';
  if (horizontal) goalX = null;
  const zone = zoneOf(active);

  if (zone && root.contains(zone)) {
    const type = zone.dataset.focusZone;
    const cols = Number(zone.dataset.focusCols) || 0;
    const located = locate(zone, active, cols);
    const step = moveInZone({
      type, index: located.index, count: located.count, direction, cols,
      wrap: zone.hasAttribute('data-focus-wrap'), openEnds: Boolean(zone.closest('[data-focus-open-ends]')),
    });
    if (step.index !== undefined) {
      const target = located.at(step.index);
      if (target) return commit(target, { direction, from: active, repeat: info.repeat });
      return true; // the cell there is not loaded yet: stay
    }
    if (step.fail) return failMove(active, direction, { repeat: info.repeat });
    if (step.geometric) {
      const fromRect = active.getBoundingClientRect();
      const pick = pickInDirection(fromRect, direction, zoneItems(zone).filter((el) => el !== active).map((el) => ({ el, rect: el.getBoundingClientRect() })));
      if (pick) return commit(pick.el, { direction, from: active, repeat: info.repeat });
    }
  }
  return leave(direction, active, zone, root, { repeat: info.repeat });
}

/**
 * The first arrow after pointer use: it shows the caret without moving it or scrolling the window, a visible change in
 * ≤ 1 frame. A caret at least half on screen is lit where it is: the page does not scroll and a row's track does not
 * roll, even when the top bar or the window's edge cuts it (revealing it glided the window 45–229 px on a press meant
 * only to light it); the next press moves and reveals as usual. Only a scroller of its own that never moves the page
 * brings it whole into view: a menu row cut by the menu's list (a layer), a chip cut by its strip
 * (data-focus-scroll-x). Enter / Space do the same for an on-screen caret (revealCaret). A caret the page was wheeled
 * away from is not lit where nobody sees it (lighting it there changed nothing visible, and the next press jumped the
 * page back to it): the item under the pointer takes focus and the highlight instead; else the press is read from the
 * caret, inside its own zone, at every distance. For a caret partly on screen — or just beyond the free area's edge,
 * within one of its own heights (nearFreeArea: 3 % and 0 % alike) — that is the item it moves to there (stepFrom); for
 * one wheeled further away, the first item of its zone that way with any part on screen (shownStep). That item takes the
 * highlight with no scroll when it is wholly in view (the card below a card the top bar cuts, on Down); else it is
 * revealed, as an ordinary move from the caret, only when the press runs along the axis the caret is cut on and away from
 * its cut edge (awayFromCut: Down on a row the top bar cuts, a caret just beyond the edge whose next item is cut too).
 * When the press points at the caret's cut edge, or across it (a sideways press on a row the top bar cuts: its neighbour
 * is cut by as much, so moving there would scroll the window as far and move a card too), or its zone has nothing
 * that way, a caret partly on screen or just beyond the edge is itself revealed and lit, as the next press would have
 * to anyway — the highlight goes the arrow's way or stays on the caret, never against it, and one thing changes
 * (otherwise Up on an episode the top bar cut lit the episode below it, and the next Up jumped the window back past it;
 * 6 px of wheel between 3 % and 0 % threw the highlight 491 px across the page instead of 182). A caret far off screen
 * whose zone shows nothing that way hands over to the item nearest the pointer's x in the zone nearest the window's
 * middle; else to the top bar's current tab — those stand-ins without scrolling. Only when there is nothing on
 * screen to hand over to (a window with no zone in it), or in TV mode (no pointer, so no stand-in: a remote's caret is
 * almost always lit already, focusin lights it), is the hidden caret revealed and lit.
 */
function showCaret(active, root, direction = null) {
  const chrome = readChrome();
  const share = visibleShare(active, chrome);
  if (share >= 0.5) {
    // Inner scrollers only, read before setCurrent writes anything (a strip's offset is a layout read).
    const strip = active.closest('[data-focus-scroll-x]');
    const left = strip ? stripScrollFor(strip, active) : null;
    setCurrent(active, { source: 'key' });
    if (strip && left !== null) strip.scrollLeft = left;
    if (active.closest('.layer')) active.scrollIntoView?.({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
    return true;
  }
  if (!isTvMode()) {
    const under = pointerStandIn(root, active);
    if (under && focusElement(under, { reveal: false, source: 'key' })) return true;
    const near = share > 0 || nearFreeArea(active, chrome);
    // One rule at every distance: the press read from the caret in its own zone, near or far.
    const step = near ? stepFrom(active, direction, root) : shownStep(active, direction, root, chrome);
    if (step && wholeInView(step, chrome) && focusElement(step, { reveal: false, source: 'key' })) return true;
    // Revealed whole: only along the cut axis, away from the cut edge (never a sideways move that scrolls too).
    if (step && awayFromCut(active, direction, chrome) && commit(step, { direction, from: active, entering: true })) return true;
    // Near: the press points at the caret's cut edge or across it, or nothing lies that way in its zone: the caret,
    // revealed. Far, with nothing of its zone on screen that way: the screen stand-ins, without scrolling.
    const target = near ? null : screenStandIn(root);
    if (target && focusElement(target, { reveal: false, source: 'key' })) return true;
  }
  const plan = planReveal(active, { entering: true });
  setCurrent(active, { source: 'key' });
  applyReveal(plan);
  return true;
}

/** Whether `element` can take the caret's place: wholly inside its free area (and its track's window), and focusable. */
function wholeInView(element, chrome) {
  if (!element || !usable(element) || element.hasAttribute('data-focus-skip')) return false;
  const track = trackOf(element);
  if (track && !trackShows(track, element)) return false;
  return visibleShare(element, chrome) >= 0.99;
}

/**
 * Whether a caret wholly outside its free area is still just beyond its edge: within one of its own heights above or
 * below it (and one width beside the window). The hand-over then reads the press from it as for a partly visible caret:
 * its zone's next item that way, whatever it shows, else the caret revealed (without this band, at 3 % the next episode
 * took over, 182 px away; 6 px more wheel, at 0 %, the cast shelf 491 px away). Further away the press is still read
 * from it (shownStep: the first item of its zone that way on screen), and only a zone showing nothing that way leaves it
 * to the window-middle rule (screenStandIn) — not this band's edge (when the band's edge decided, 4 px of wheel past
 * one caret height threw the first Down from the next episode, 182 px away, to a related title 1,199 px away).
 */
function nearFreeArea(element, chrome) {
  const rect = element.getBoundingClientRect();
  if (!rect.width || !rect.height) return false;
  const free = freeArea(chrome, element);
  return rect.bottom > free.top - rect.height && rect.top < free.bottom + rect.height && rect.right > -rect.width && rect.left < innerWidth + rect.width;
}

/**
 * The item the press moves to from `active` inside its own zone — moveFrom's in-zone step: a row's or column's next
 * item, a grid's next card in that row or column, no wrap — or null (the step would leave the zone or fail, or its cell
 * is not loaded). A sparse grid's cells by index (never a list of its cards).
 */
function stepFrom(active, direction, root) {
  const zone = zoneOf(active);
  if (!direction || !zone || !root.contains(zone)) return null;
  const cols = Number(zone.dataset.focusCols) || 0;
  const located = locate(zone, active, cols);
  const step = moveInZone({ type: zone.dataset.focusZone, index: located.index, count: located.count, direction, cols });
  if (step.index === undefined) return null;
  const target = located.at(step.index);
  return target && target !== active && usable(target) ? target : null;
}

/**
 * The first item of `active`'s own zone that the press reaches on screen, for a caret wheeled beyond the near band
 * (showCaret): its in-zone step (stepFrom) when any of that shows in the free area, else — the step still short
 * of the free area — the first item further along the same line (a column's or a row's items, a grid's column) with any
 * part inside it; null when the line ends first, passes the window without showing, or the item there cannot take
 * focus. The line's items lie in order along the press, so a binary search finds it with a few rect reads however long
 * the zone is (a sparse grid is measured by its cells' own boxes: never a list of its cards).
 */
function shownStep(active, direction, root, chrome) {
  const step = stepFrom(active, direction, root);
  if (!step) return null;
  const free = freeArea(chrome, active);
  const vertical = direction === 'up' || direction === 'down';
  // −1: the box is still short of the free area along the press; 1: past it; 0: across it.
  const along = (rect) => {
    const [short, past] = direction === 'down' ? [rect.bottom <= free.top, rect.top >= free.bottom]
      : direction === 'up' ? [rect.top >= free.bottom, rect.bottom <= free.top]
        : direction === 'right' ? [rect.right <= 0, rect.left >= innerWidth] : [rect.left >= innerWidth, rect.right <= 0];
    return short ? -1 : past ? 1 : 0;
  };
  const shows = (rect) => rect.width > 0 && rect.height > 0 && along(rect) === 0
    && (vertical ? rect.right > 0 && rect.left < innerWidth : rect.bottom > free.top && rect.top < free.bottom);
  const first = step.getBoundingClientRect();
  if (shows(first)) return step;
  if (along(first) !== -1) return null;
  const zone = zoneOf(active);
  const type = zone.dataset.focusZone;
  const cols = Number(zone.dataset.focusCols) || 0;
  const stride = type === 'grid' && cols > 0 && vertical ? cols : (type === 'column' && vertical) || (type === 'row' && !vertical) ? 1 : 0;
  if (!stride) return null;
  const cells = gridCells(zone);
  const items = cells ? null : zoneItems(zone);
  const count = cells ? cells.length : items.length;
  const start = cells ? Number(step.closest('[data-index]')?.dataset.index) : items.indexOf(step);
  if (!(start >= 0)) return null;
  const sign = direction === 'down' || direction === 'right' ? stride : -stride;
  const room = sign > 0 ? Math.floor((count - 1 - start) / stride) : Math.floor(start / stride); // steps past `step`
  const box = (k) => (cells ? cells[start + k * sign] : items[start + k * sign]);
  let low = 0; // short of the free area
  let high = room + 1; // not short (or past the line's end)
  while (high - low > 1) {
    const mid = (low + high) >> 1;
    if (along(box(mid).getBoundingClientRect()) === -1) low = mid;
    else high = mid;
  }
  if (high > room) return null;
  const at = box(high);
  if (cells && Number(at.dataset.index) !== start + high * sign) return null;
  if (!shows(at.getBoundingClientRect())) return null;
  const target = cells ? cellControl(at) : at;
  return target && target !== active && usable(target) ? target : null;
}

/**
 * Whether the press runs along the axis `active` is cut on and away from its cut edge — Down or Up for a caret the free
 * area's top or bottom cuts (only), Right or Left for one the window's left or right side cuts: the only presses whose
 * in-zone step showCaret may reveal as a move (a sideways press on a row the filter bar cut moved a card and scrolled
 * the window 229 px; revealing the caret scrolls as far and moves nothing).
 */
function awayFromCut(active, direction, chrome) {
  const rect = active.getBoundingClientRect();
  const free = freeArea(chrome, active);
  const top = rect.top < free.top;
  const bottom = rect.bottom > free.bottom;
  const left = rect.left < 0;
  const right = rect.right > innerWidth;
  if (direction === 'up') return bottom && !top;
  if (direction === 'down') return top && !bottom;
  if (direction === 'left') return right && !left;
  if (direction === 'right') return left && !right;
  return false;
}

/** The control under the pointer, which a hidden caret hands over to first (showCaret), or null. */
function pointerStandIn(root, active) {
  const point = lastPointer;
  if (!point) return null;
  const hit = doc().elementFromPoint?.(point.x, point.y)?.closest?.(FOCUSABLE) ?? null;
  return hit && hit !== active && root.contains(hit) && navigable(hit) && !isEditable(hit) && !hit.hasAttribute('data-focus-skip')
    && !hit.closest('[data-focus-hover="off"]') && zoneOf(hit) && usable(hit) ? hit : null;
}

/**
 * The control a caret far off screen hands over to without scrolling when its own zone shows nothing the press's way
 * (showCaret): in the content zone nearest the window's middle, nearest the pointer's x; else — no content zone on
 * screen (a short page wheeled to a bottom with nothing focusable) — the top bar's entry (its current tab), which is
 * on screen: the press then lights something visible and scrolls nothing, and the next Down enters the page from
 * there.
 */
function screenStandIn(root) {
  const point = lastPointer;
  const top = chromeInsets().top;
  const middle = (top + innerHeight) / 2;
  let best = null;
  let bestDistance = Infinity;
  for (const zone of layout(root).zones) {
    if (!zone.isConnected || zone.closest(CHROME)) continue;
    const rect = zoneRect(zone);
    if (!rect.width || !rect.height || rect.bottom <= top || rect.top >= innerHeight || rect.right <= 0 || rect.left >= innerWidth) continue;
    const distance = rect.top > middle ? rect.top - middle : rect.bottom < middle ? middle - rect.bottom : 0;
    if (distance < bestDistance && hasItems(zone)) {
      best = zone;
      bestDistance = distance;
    }
  }
  const x = point?.x ?? innerWidth / 2;
  const at = { left: x, right: x, width: 0, top: middle, bottom: middle, height: 0 };
  if (best) return entryTarget(best, null, at, { x });
  for (const zone of layout(root).zones) {
    if (!zone.isConnected || !zone.closest(CHROME)) continue;
    const items = zoneItems(zone);
    const target = items.find((item) => item.hasAttribute('data-focus-entry')) ?? items[0];
    const rect = target?.getBoundingClientRect();
    if (rect?.width && rect.height && rect.bottom > 0 && rect.top < innerHeight && rect.right > 0 && rect.left < innerWidth) return target;
  }
  return null;
}

const layoutCache = new WeakMap(); // scope root → { epoch, zones, loose }

/** The scope's zones and its loose focusables (outside any zone), cached per layout epoch. */
function layout(root) {
  const cached = layoutCache.get(root);
  if (cached && cached.epoch === epoch) return cached;
  const zones = [...root.querySelectorAll('[data-focus-zone]')];
  const loose = [...root.querySelectorAll(FOCUSABLE)].filter((element) => !element.hasAttribute('data-focus-skip') && !element.closest('[data-focus-zone]'));
  const entry = { epoch, zones, loose };
  layoutCache.set(root, entry);
  return entry;
}

/** Index of the active item in its zone and a lookup by index (sparse grids index their cells). */
function locate(zone, active, cols) {
  const cell = cols ? active.closest('[data-index]') : null;
  if (cell && zone.contains(cell)) {
    const cells = zone.querySelectorAll(':scope > [data-index]');
    const count = cells.length;
    return {
      index: Number(cell.dataset.index),
      count,
      at: (index) => {
        const target = cells[index];
        if (!target || Number(target.dataset.index) !== index) return null;
        const control = target.querySelector(FOCUSABLE);
        return control && usable(control) ? control : null;
      },
    };
  }
  const items = zoneItems(zone);
  return { index: items.indexOf(active), count: items.length, at: (index) => items[index] ?? null };
}

function leave(direction, active, zone, root, { repeat = false } = {}) {
  const horizontal = direction === 'left' || direction === 'right';
  const override = zone?.dataset[`focus${direction[0].toUpperCase()}${direction.slice(1)}`];
  if (override === 'none') return failMove(active, direction, { repeat });
  const itemRect = active.getBoundingClientRect();
  if (!horizontal) goalX ??= itemRect.left + itemRect.width / 2;
  if (override) {
    const target = findZone(override, root);
    if (target && root.contains(target) && enter(target, direction, active, itemRect, repeat)) return true;
  }
  const fromChrome = Boolean(active.closest(CHROME));
  const chromeBottom = chromeInsets().top;
  const candidates = [];
  const { zones, loose } = layout(root);
  for (const candidate of zones) {
    if (candidate === zone || candidate.contains(active) || !candidate.isConnected || !hasItems(candidate)) continue;
    const chrome = Boolean(candidate.closest(CHROME));
    if (!fromChrome && horizontal && chrome) continue; // sideways never jumps into the top bar
    const rect = zoneRect(candidate);
    // From the top bar going down, content hidden under the bar is out of reach.
    if (fromChrome && direction === 'down' && !chrome && rect.bottom <= chromeBottom + 1) continue;
    candidates.push({ zone: candidate, rect, chrome });
  }
  // Loose focusables outside any zone count as single-item zones.
  for (const element of loose) {
    if (element === active || !usable(element)) continue;
    const chrome = Boolean(element.closest(CHROME));
    if (!fromChrome && horizontal && chrome) continue;
    candidates.push({ element, rect: element.getBoundingClientRect(), chrome });
  }
  const pick = pickBeam({ item: itemRect, zone: zone && !horizontal ? zoneRect(zone) : itemRect }, direction, candidates, { fromChrome });
  if (!pick && fromChrome && direction === 'down') {
    // Down from the top bar with no content below it in the window (all of it scrolled above, or under the bar): what an
    // edge handler offers on screen (a toast's action), else the nearest content zone, revealed — Down from the bar
    // always enters the page.
    if (edgeTakes(active, direction, repeat)) return true;
    const nearest = nearestContent(zones, chromeBottom);
    if (nearest && enter(nearest, direction, active, itemRect, repeat)) return true;
  }
  if (!pick) return failMove(active, direction, { repeat }); // nothing that way: the move fails quietly (no scroll, no diagonal jump)
  if (pick.element) return commit(pick.element, { direction, from: active, entering: true, repeat });
  return enter(pick.zone, direction, active, itemRect, repeat) || true;
}

/** The content zone (not chrome, with items) whose box is nearest the line `y`, wherever it is. */
function nearestContent(zones, y) {
  let best = null;
  let bestDistance = Infinity;
  for (const zone of zones) {
    if (!zone.isConnected || zone.closest(CHROME) || !hasItems(zone)) continue;
    const rect = zoneRect(zone);
    if (!rect.width || !rect.height) continue;
    const distance = rect.top >= y ? rect.top - y : rect.bottom <= y ? y - rect.bottom : 0;
    if (distance < bestDistance) {
      best = zone;
      bestDistance = distance;
    }
  }
  return best;
}

/** Enters `zone` from `from` moving in `direction`: memory → [data-focus-entry] → goal x / centre → first. */
function enter(zone, direction, from, fromRect, repeat) {
  const target = entryTarget(zone, direction, fromRect);
  if (!target) return false;
  const vertical = direction === 'up' || direction === 'down';
  const keep = goalX;
  const moved = commit(target, { direction, from, entering: true, repeat });
  if (vertical) goalX = keep;
  return moved;
}

/**
 * The item `zone` is entered at, moving `direction` from a box at `fromRect` (no focus change): its memory → its
 * [data-focus-entry] → the item under the goal x (vertical) or nearest the source's middle (sideways) → the first.
 * `direction` null = a point (the caret stand-in): the item nearest `x` on the line nearest the point's y, among those in
 * view. A sparse grid is entered by its geometry, never by a list of its cards; an owned track trusts its memory only
 * while the remembered item is inside the track's window (entering at a tile outside it would glide the track several
 * pitches in one press).
 */
export function entryTarget(zone, direction, fromRect, { x = null, memory = true } = {}) {
  const vertical = direction === 'up' || direction === 'down';
  const goal = x ?? (vertical ? goalX ?? fromRect.left + fromRect.width / 2 : null);
  const cells = gridCells(zone);
  if (cells) {
    const target = gridEntry(zone, cells, direction, fromRect, goal, { memory });
    if (target) return target;
  }
  const items = zoneItems(zone);
  if (!items.length) return null;
  const memoryIndex = memory ? rememberedIndex(zone, items) : -1;
  const track = zone.matches('[data-focus-track]') ? trackOf(zone) : null;
  const memoryUsable = memoryIndex >= 0 && (track ? trackShows(track, items[memoryIndex]) : visibleShare(items[memoryIndex]) >= 0.5);
  const entry = items.findIndex((item) => item.hasAttribute('data-focus-entry') || (item.closest('[data-focus-entry]') && zone.contains(item.closest('[data-focus-entry]'))));
  let rects = null;
  if (!(memoryUsable || entry >= 0)) {
    rects = items.map((item) => {
      const rect = item.getBoundingClientRect();
      return { rect, visible: rect.right > 0 && rect.left < innerWidth && rect.bottom > 0 && rect.top < innerHeight };
    });
  }
  if (!direction) {
    if (memoryUsable) return items[memoryIndex];
    if (entry >= 0 && visibleShare(items[entry]) >= 0.5) return items[entry];
    return nearestPoint(rects ?? items.map((item) => ({ rect: item.getBoundingClientRect(), visible: true })), items, goal ?? innerWidth / 2, fromRect.top);
  }
  const index = entryIndex({
    count: items.length, memoryIndex, memoryUsable, entry, direction,
    goalX: vertical ? goal : null,
    sourceY: vertical ? null : fromRect.top + fromRect.height / 2,
    rects, from: fromRect,
  });
  return items[index] ?? null;
}

/** The item on the line nearest `y` (among those in the window), nearest `x` on it. */
function nearestPoint(rects, items, x, y) {
  let best = -1;
  let bestScore = Infinity;
  rects.forEach(({ rect, visible }, index) => {
    if (visible === false || !rect.width || !rect.height) return;
    const dy = y < rect.top ? rect.top - y : y > rect.bottom ? y - rect.bottom : 0;
    const dx = Math.abs(rect.left + rect.width / 2 - x);
    const score = dy * 4 + dx;
    if (score < bestScore) {
      bestScore = score;
      best = index;
    }
  });
  return best >= 0 ? items[best] : null;
}

/** Whether a tracked row's item is (at least half) inside the track's window at the offset it rests at or heads to. */
function trackShows(track, element) {
  const index = track.indexOf(element);
  return index >= 0 && (track.shows?.(index) ?? true);
}

const clampTo = (value, low, high) => Math.min(Math.max(value, low), high);

/**
 * A sparse grid's entry card from its geometry: the zone's box, the grid's own row pitch (data-focus-pitch, grid.js),
 * data-focus-cols and the cells' indexes — one zone rect and one rect check of the card chosen, whatever the number of
 * cards loaded. Memory first (the card focused last here, still loaded and mostly on screen: one rect).
 * Vertical: the column under the goal x on the first row at/below (down) or last row at/above (up) the source. Sideways:
 * the column nearest the source on that side, on the row nearest the source's middle among the rows in view. A point
 * (null): the column under x, the row nearest y. A pending cell steps to the nearest loaded card. Undefined = use the
 * list path (no geometry, or the card chosen cannot take focus, e.g. a cell briefly [data-relayout]).
 */
function gridEntry(zone, cells, direction, fromRect, goal, { memory = true } = {}) {
  if (memory && zone.dataset.focusMemory !== 'off') {
    const remembered = rememberedCard(zone, cells);
    if (remembered && visibleShare(remembered) >= 0.5) return remembered;
  }
  const cols = Math.max(1, Number(zone.dataset.focusCols) || 1);
  const count = cells.length;
  const box = zone.getBoundingClientRect();
  const pitch = Number(zone.dataset.focusPitch) || rowPitch(zone, cells[0]);
  if (!box.width || !(pitch > 0)) return undefined;
  const rows = Math.ceil(count / cols);
  const columnAt = (px) => clampTo(Math.floor((px - box.left) / (box.width / cols)), 0, cols - 1);
  const firstShown = Math.max(0, Math.floor(-box.top / pitch));
  const lastShown = Math.min(rows - 1, Math.ceil((innerHeight - box.top) / pitch) - 1);
  const nearestRow = (y) => {
    const row = Math.round((y - box.top - pitch / 2) / pitch);
    return firstShown <= lastShown ? clampTo(row, firstShown, lastShown) : row;
  };
  let col;
  let row;
  if (direction === 'left') col = columnAt(fromRect.left - 1);
  else if (direction === 'right') col = columnAt(fromRect.right + 1);
  else col = columnAt(goal ?? fromRect.left + fromRect.width / 2);
  if (direction === 'down') row = Math.ceil((fromRect.top - 1 - box.top) / pitch);
  else if (direction === 'up') row = Math.floor((fromRect.bottom + 1 - box.top) / pitch) - 1;
  else row = nearestRow(fromRect.top + fromRect.height / 2);
  row = clampTo(row, 0, rows - 1);
  const target = nearestCard(cells, Math.min(row * cols + col, count - 1));
  return target && usable(target) ? target : undefined;
}

/** The grid's remembered card (the element focused last, else the keyed memory a Back restored), if it can take focus. */
function rememberedCard(zone, cells) {
  const element = elementMemory.get(zone);
  if (element && element.isConnected && zone.contains(element) && present(element)) return element;
  const entry = memory.get(zoneKeyOf(zone));
  if (!entry?.key) return null;
  const at = entry.index >= 0 ? cellControl(cells[entry.index]) : null;
  if (at && keyOf(at) === entry.key) return at;
  const keyed = zone.querySelector(`[data-focus-key="${CSS.escape(entry.key)}"]`);
  const control = keyed?.matches(FOCUSABLE) ? keyed : keyed?.querySelector(FOCUSABLE);
  return control && present(control) ? control : null;
}

/** Focuses `target` for a keyboard move: reveal plan read first (no layout after writes), then commit. */
function commit(target, { direction = null, from = null, entering = false, repeat = false, source = 'key' } = {}) {
  const plan = planReveal(target, { direction, from, entering, repeat });
  pendingSource = source;
  try {
    target.focus({ preventScroll: true });
  } finally {
    pendingSource = null;
  }
  if (doc().activeElement !== target) return false;
  setCurrent(target, { source });
  applyReveal(plan);
  return true;
}

// ---- Reveal: tracks, layers and the page ----------------------------------------------------------

function planReveal(target, { direction = null, from = null, entering = false, repeat = false, instant = false } = {}) {
  const plan = { target, instant, repeat };
  const track = trackOf(target);
  if (track) {
    const index = track.indexOf(target);
    const fromIndex = from && trackOf(from) === track ? track.indexOf(from) : -1;
    plan.track = fromIndex >= 0 && Math.abs(fromIndex - index) === 1 && !entering
      ? { track, step: [fromIndex, index], repeat }
      : { track, reveal: index };
  }
  const horizontal = direction === 'left' || direction === 'right';
  // A sideways strip's new scroll offset is read here, before the focus change writes anything: read after
  // data-current / data-recede, it forced a restyle of the whole grid inside the key's task (on Up from the Movies grid
  // into the filter bar, 851 elements).
  const strip = target.closest('[data-focus-scroll-x]');
  if (strip) plan.strip = { strip, left: stripScrollFor(strip, target) };
  if (target.closest('.layer')) plan.layer = true;
  else if (!horizontal || entering) {
    const chrome = readChrome(); // once per plan: both reads below share it
    plan.pageY = pageTarget(target, direction, repeat, chrome);
    // In view (every page zone): the page may trail its destination (the tween's lag, a held key's run
    // of steps) but never so far that the new current item is outside the window. That holds when the item needs no
    // new destination too (it is in the band where the running tween lands, not yet on screen): the destination
    // stays and only the start is clamped. Keyboard and remote moves only (a direction); the chrome and a sticky
    // toolbar are always on screen, and Home's rail never scrolls the window (it rolls by transform), so neither
    // pays for the extra reads.
    if (direction && !target.closest(CHROME) && !target.closest('[data-sticky-toolbar]') && !target.closest('[data-focus-rail]')) {
      plan.within = visibleRange(target, chrome);
      if (plan.within && (plan.pageY === null || plan.pageY === undefined) && pageTween?.moving) plan.pageY = pageTween.target;
    }
    // The page's scroll range and position, read here while layout is clean (the plan already read rects): read by the
    // tween after the move's writes (setCurrent, a Home row's activation), they forced that restyle + a layout inside
    // the key (556–639 elements on every Home Down that scrolls, and the same on a held grid key).
    if (plan.pageY !== null && plan.pageY !== undefined) {
      const win = globalThis.window;
      plan.page = { max: pageMaxScroll(win), from: win.scrollY };
    }
  }
  return plan;
}

/** The window's largest scroll offset (a layout read). */
function pageMaxScroll(win = globalThis.window) {
  const element = win.document?.scrollingElement ?? win.document?.documentElement;
  return element ? Math.max(0, element.scrollHeight - win.innerHeight) : Infinity;
}

/** The chrome insets and the view's sticky toolbar, read once per reveal plan (style reads and rects). */
function readChrome() {
  const toolbar = doc().querySelector('#view [data-sticky-toolbar]');
  const toolbarBottom = toolbar && toolbar.getClientRects().length ? toolbar.getBoundingClientRect().bottom : null;
  return { insets: chromeInsets(), toolbar, toolbarBottom };
}

/** Where the window's free area starts for `target`: below the chrome, and below a sticky toolbar it isn't in. */
function chromeTopFor(chrome, target) {
  const { insets, toolbar, toolbarBottom } = chrome;
  return toolbar && toolbarBottom !== null && !toolbar.contains(target) ? Math.max(insets.top, toolbarBottom) : insets.top;
}

/**
 * The window's free area for `target`, in viewport y: from below the chrome (and a sticky toolbar it isn't in) down to
 * the dock. The one rule for "on screen": visibleShare measures in it; visibleRange and pageTarget bring targets into it.
 * A target in a layer (a menu, sheet, dialog, search, the player: `.layer`, fixed over the whole window) is drawn above
 * the top bar, a sticky toolbar and the dock, so none of them covers it: its free area is the window (measured against
 * the page, a Genre menu row over the Movies filter bar counted as hidden, and the first arrow threw the highlight
 * 438 px down the menu). A row its own list cuts is brought whole into view there (showCaret), never measured against
 * the page.
 */
function freeArea(chrome, target) {
  const height = globalThis.window.innerHeight;
  if (target?.closest?.('.layer')) return { top: 0, bottom: height };
  return { top: chromeTopFor(chrome, target), bottom: height - chrome.insets.bottom };
}

/** Scroll positions at which `target` is wholly inside its free area (freeArea). */
function visibleRange(target, chrome = readChrome()) {
  const win = globalThis.window;
  const free = freeArea(chrome, target);
  const rect = target.getBoundingClientRect();
  const top = win.scrollY + rect.top;
  const low = top + rect.height - free.bottom;
  const high = top - free.top;
  return low <= high ? [low, high] : null;
}

function applyReveal(plan) {
  if (plan.strip && plan.strip.left !== null) plan.strip.strip.scrollLeft = plan.strip.left;
  if (plan.track) {
    const { track } = plan.track;
    if (plan.track.step) track.step(plan.track.step[0], plan.track.step[1], { repeat: plan.track.repeat });
    else track.reveal(plan.track.reveal, { instant: plan.instant });
  }
  if (plan.layer) {
    plan.target.scrollIntoView?.({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
  } else if (plan.pageY !== null && plan.pageY !== undefined) {
    scrollPageTo(plan.pageY, { instant: plan.instant, repeat: plan.repeat, within: plan.within, max: plan.page?.max, from: plan.page?.from });
  }
}

/** A sideways-scrolling strip (data-focus-scroll-x) scrolls itself, at once, so `target` is wholly inside it: the
 *  strip's new scrollLeft, or null when it need not move (it does not overflow, or the target is already inside). */
function stripScrollFor(strip, target) {
  if (strip.scrollWidth <= strip.clientWidth + 1) return null;
  const box = strip.getBoundingClientRect();
  const rect = target.getBoundingClientRect();
  const pad = 8;
  if (rect.left < box.left + pad) return strip.scrollLeft - (box.left + pad - rect.left);
  if (rect.right > box.right - pad) return strip.scrollLeft + rect.right - (box.right - pad);
  return null;
}

/**
 * The page tween (installFocusEngine creates it). Scrolls without native smooth scrolling. `within`: see motion.js.
 * `max` / `from`: the page's scroll range and position when the caller read them before writing anything (a reveal
 * plan), so the tween reads no layout; without them it reads both itself.
 */
export function scrollPageTo(top, { instant = false, repeat = false, within = null, max = null, from = null } = {}) {
  if (pageTween) pageTween.to(top, { instant, tau: repeat ? TAU.scrollRepeat : TAU.scroll, within, hold: repeat, max, from });
  else globalThis.window?.scrollTo({ top, behavior: 'instant' });
}

/** The scroll offset the page tween wrote last while it is moving (a scroll event it caused), else null: listeners can
 *  record the page's position from it without reading layout (grid.js). */
export function pageTweenEcho() {
  return pageTween?.echo ?? null;
}

/**
 * Where the page should scroll so `target` is shown by the reveal rules, or null for "stay":
 *   data-focus-scroll="top" → 0; grids → the lane (35 % of the previous row peeks above, less or none when the card
 *   would not fit: gridLaneTop); long columns → the target plus one neighbour in the direction of travel; sections →
 *   the heading at the top of the band, or the target near the top when the section is taller than the band;
 *   otherwise minimal.
 */
function pageTarget(target, direction, repeat = false, chrome = readChrome()) {
  if (target.closest('[data-focus-scroll="top"]')) return 0;
  const win = globalThis.window;
  const { toolbar } = chrome;
  const free = freeArea(chrome, target);
  if (toolbar?.contains(target) || target.closest(CHROME)) return null; // sticky things are always on screen
  const bandTop = free.top + BAND_MARGIN_TOP;
  const bandBottom = free.bottom - BAND_MARGIN_BOTTOM;
  const base = pageTween?.moving ? pageTween.target : win.scrollY;
  const drift = base - win.scrollY; // where things will be once the running tween lands
  const rect = shift(target.getBoundingClientRect(), -drift);
  const zone = zoneOf(target);
  const type = zone?.dataset.focusZone;

  if (type === 'grid' && zone.dataset.focusCols) {
    if (rect.top >= bandTop && rect.bottom <= bandBottom) return null;
    const cell = target.closest('[data-index]') ?? target;
    const pitch = rowPitch(zone, cell) ?? rect.height;
    // The lane's peek, shrunk or dropped when it would leave the card cut (a small window; focus-model.js).
    const top = gridLaneTop({
      bandTop, bandBottom, freeTop: free.top, freeBottom: free.bottom, height: rect.height, peek: GRID_PEEK * pitch,
    });
    return base + rect.top - top;
  }
  if (type === 'column' && zone.closest('.layer') === null) {
    const items = zoneItems(zone);
    const index = items.indexOf(target);
    // data-focus-lookahead="<n>" on a column of tall rows (absent = 1): under key repeat the page spring trails the
    // held key by ≈ 2·τ·v (≈ 120–300 px at 11–18 rows/s), so reveal n rows ahead, not one, to keep the new current
    // item inside the window.
    const ahead = repeat && index >= 0 ? Math.max(1, Number(zone.dataset.focusLookahead) || 1) : 1;
    const step = direction === 'down' ? Math.min(ahead, items.length - 1 - index) : direction === 'up' ? -Math.min(ahead, index) : 0;
    const neighbour = ahead === 1
      ? (direction === 'down' ? items[index + 1] : direction === 'up' ? items[index - 1] : null)
      : step ? items[index + step] : null;
    const extra = neighbour ? shift(neighbour.getBoundingClientRect(), -drift) : null;
    const top = Math.min(rect.top, extra?.top ?? rect.top);
    const bottom = Math.max(rect.bottom, extra?.bottom ?? rect.bottom);
    if (bottom - top > bandBottom - bandTop) return base + rect.top - bandTop;
    if (top < bandTop) return base + top - bandTop;
    if (bottom > bandBottom) return base + bottom - bandBottom;
    return null;
  }
  const section = target.closest('[data-focus-section]');
  if (section) {
    const box = shift(section.getBoundingClientRect(), -drift);
    if (box.top >= bandTop - 1 && rect.bottom <= bandBottom) return null; // heading through target fits
    if (rect.bottom - box.top <= bandBottom - bandTop) return base + box.top - bandTop;
    if (rect.top >= bandTop && rect.bottom <= bandBottom) return null;
    return base + rect.top - (free.top + SECTION_DEEP_TOP);
  }
  if (rect.top < bandTop) return base + rect.top - bandTop;
  if (rect.bottom > bandBottom) return base + Math.min(rect.bottom - bandBottom, rect.top - bandTop);
  return null;
}

const shift = (rect, dy) => ({ left: rect.left, right: rect.right, width: rect.width, height: rect.height, top: rect.top + dy, bottom: rect.bottom + dy });

function rowPitch(zone, cell) {
  // The sparse grid publishes its pitch (grid.js measures it on every relayout): no cell rects to read.
  const published = Number(zone.dataset.focusPitch);
  if (published > 0) return published;
  const cols = Number(zone.dataset.focusCols) || 0;
  const index = Number(cell.dataset?.index);
  if (!cols || !Number.isFinite(index)) return null;
  const cells = zone.querySelectorAll(':scope > [data-index]');
  const below = cells[index + cols] ?? null;
  const above = cells[index - cols] ?? null;
  const own = cell.getBoundingClientRect();
  if (below) return below.getBoundingClientRect().top - own.top;
  if (above) return own.top - above.getBoundingClientRect().top;
  return null;
}

/**
 * Reveals `element` (track and page) without moving focus. Kept for callers outside the engine.
 * `behavior: 'instant'` jumps.
 */
export function revealElement(element, { behavior } = {}) {
  applyReveal(planReveal(element, { entering: true, instant: behavior === 'instant' }));
}

const edgeHandlers = new Set();

/**
 * Something outside the key layer's own zones that a failed move can reach: fn(direction, active, { repeat }) → true
 * when it took focus (the move is then not a failure). `repeat`: the failed move is a held key's auto-repeat (a hold
 * that ran into the end of a grid), which a handler should ignore: only a fresh press reaches past the edge. Toasts
 * with an action use it (components/toast.js: a vertical move with nothing that way enters the notice, so a remote
 * reaches Retry). Returns an unsubscribe.
 */
/**
 * Subscribe to the cursor's key moves: fn(direction, element) once per arrow / remote move that put focus somewhere new (not
 * a nudge at an edge, nor the first arrow after pointer use, which only shows the caret). Returns an unsubscribe.
 */
export function onKeyMove(fn) {
  keyMoveListeners.add(fn);
  return () => keyMoveListeners.delete(fn);
}

function notifyKeyMove(direction, element) {
  for (const fn of keyMoveListeners) {
    try {
      fn(direction, element);
    } catch (error) {
      globalThis.reportError?.(error);
    }
  }
}

export function onMoveEdge(fn) {
  edgeHandlers.add(fn);
  return () => edgeHandlers.delete(fn);
}

function failMove(active, direction, { repeat = false } = {}) {
  if (edgeTakes(active, direction, repeat)) return true;
  nudge(active, direction);
  return true;
}

/** True when an edge handler (onMoveEdge) took focus for a move with nothing that way. */
function edgeTakes(active, direction, repeat) {
  for (const fn of edgeHandlers) {
    try {
      if (fn(direction, active, { repeat: Boolean(repeat) }) === true) return true;
    } catch (error) {
      globalThis.reportError?.(error);
    }
  }
  return false;
}

/** A failed move: a 4 px, 120 ms nudge of the current item in the move's direction (none under reduced motion). */
function nudge(element, direction) {
  if (!element?.animate || reducedMotion()) return;
  const dx = direction === 'left' ? -4 : direction === 'right' ? 4 : 0;
  const dy = direction === 'up' ? -4 : direction === 'down' ? 4 : 0;
  element.animate([{ transform: 'translate(0, 0)' }, { transform: `translate(${dx}px, ${dy}px)` }, { transform: 'translate(0, 0)' }], {
    duration: 120, easing: 'cubic-bezier(0.22, 1, 0.36, 1)', composite: 'add',
  });
}

// ---- Focusing (API) ------------------------------------------------------------------------------

/** Focuses without the browser's own scroll, then reveals by the engine's rules. */
export function focusElement(element, { reveal = true, source = 'program', follow = true } = {}) {
  if (!element) return false;
  // follow: false — the pointer's hover: nothing scrolls, not even the item's own row track (the row must not slide
  // under the pointer; a click, the wheel and the keys move things).
  const plan = reveal && follow ? planReveal(element, { entering: true }) : null;
  pendingSource = source;
  try {
    element.focus({ preventScroll: true });
  } finally {
    pendingSource = null;
  }
  if (doc().activeElement !== element) return false;
  remember(element);
  if (modality() !== 'pointer' || source === 'pointer') setCurrent(element, { source });
  if (plan) applyReveal(plan);
  else if (follow) trackOf(element)?.reveal(trackOf(element).indexOf(element), { instant: true });
  return true;
}

/** Initial focus inside a scope: [data-autofocus] first, else the first zone's entry item, else the first control. */
export function focusFirst(scope = doc().body, { source = 'program' } = {}) {
  const target = firstTarget(scope);
  return target ? focusElement(target, { source }) : false;
}

/** What focusFirst lands on in `scope`, or null. */
function firstTarget(scope) {
  const preferred = scope.querySelector('[data-autofocus]');
  if (preferred && isVisible(preferred) && !preferred.closest('[data-focus-skip]')) return preferred;
  const all = [...scope.querySelectorAll('[data-focus-zone]')];
  const ordered = [...all.filter((zone) => !zone.closest(CHROME)), ...all.filter((zone) => zone.closest(CHROME))];
  for (const zone of ordered) {
    const items = zoneItems(zone);
    if (!items.length) continue;
    const entry = items.findIndex((item) => item.hasAttribute('data-focus-entry'));
    const index = entryIndex({ count: items.length, memoryIndex: rememberedIndex(zone, items), entry, direction: 'down' });
    if (items[index] && isVisible(items[index])) return items[index];
  }
  const [first] = focusables(scope);
  return first ?? null;
}

/**
 * Focus was lost (the focused node was re-rendered away): land on the nearest surviving item instead of
 * the page's autofocus or its top — the same focus key in the same zone, the item now at the old index,
 * then the nearest zone of the layer.
 */
export function recoverFocus(scope = doc().body) {
  const record = lastFocused;
  if (record) {
    const layer = record.layer?.isConnected ? record.layer : scope;
    if (record.el?.isConnected && usable(record.el) && layer.contains(record.el)) return focusElement(record.el, { reveal: false, source: 'restore' });
    const zone = (record.zoneKey && findZone(record.zoneKey, layer)) || (record.zone?.isConnected ? record.zone : null);
    if (zone) {
      const items = zoneItems(zone);
      const byKey = record.key ? items.find((item) => keyOf(item) === record.key) : null;
      const target = byKey ?? items[Math.min(Math.max(0, record.index), items.length - 1)];
      if (target && focusElement(target, { reveal: false, source: 'restore' })) return true;
    }
    if (record.key) {
      const keyed = layer.querySelector(`[data-focus-key="${CSS.escape(record.key)}"]`);
      const target = keyed?.matches(FOCUSABLE) ? keyed : keyed?.querySelector(FOCUSABLE);
      if (target && usable(target) && focusElement(target, { reveal: false, source: 'restore' })) return true;
    }
    // A container that keeps the focus of what is removed inside it (`data-focus-recover`: the player's stage): the item
    // gone with its zone (a wait's row cleared by Try now or by the wait's end, a Skip pill a seek removed, Up Next's
    // card), the focus goes to the container — never to the nearest zone, which in the player can be a Back (the top
    // bar's, or a wait's lone Back) that the next OK would act on.
    const home = record.recover;
    if (home && home !== record.el && usable(home) && layer.contains(home)) {
      home.focus({ preventScroll: true });
      if (doc().activeElement === home) return true;
    }
    // Nearest surviving zone in the layer (by vertical distance to where focus was).
    let best = null;
    let bestDistance = Infinity;
    const y = record.rect ? record.rect.top + record.rect.height / 2 : 0;
    for (const candidate of layer.querySelectorAll('[data-focus-zone]')) {
      if (candidate.closest(CHROME) && layer.querySelector('#view')) continue;
      if (!zoneItems(candidate).length) continue;
      const rect = candidate.getBoundingClientRect();
      if (!rect.height) continue;
      const distance = Math.abs(rect.top + rect.height / 2 - y);
      if (distance < bestDistance) {
        bestDistance = distance;
        best = candidate;
      }
    }
    if (best) {
      const items = zoneItems(best);
      const index = entryIndex({ count: items.length, memoryIndex: rememberedIndex(best, items), direction: 'down' });
      if (items[index] && focusElement(items[index], { reveal: false, source: 'restore' })) return true;
    }
  }
  const view = scope.querySelector?.('#view') ?? scope;
  return focusFirst(view, { source: 'restore' }) || focusFirst(scope, { source: 'restore' });
}

/** A route change is in progress: focus loss is the router's to settle (initial focus / restore). */
export function setNavigating(value) {
  navigating = Boolean(value);
  if (navigating) pageTween?.stop(); // the router owns the new page's scroll position
}

/**
 * Enter / Space on a caret that is focused but not shown (pointer use): show it, and let the key activate it when
 * it is on screen (focus-model.js caretKeyPlan). True when the key is consumed (the caret was out of sight: it is
 * revealed — scrolled into view — and the next press activates it).
 */
export function revealCaret(key = 'Enter') {
  const active = doc().activeElement;
  const hidden = navigable(active) && current !== active && !isEditable(active) && !active.hasAttribute('data-stage-subject');
  // The pointer lights another item: the press only shows the caret (activating an item nobody sees lit would start
  // the wrong thing); the next press activates it.
  const elsewhere = hidden && current?.dataset.currentSource === 'pointer';
  const plan = caretKeyPlan({ key, hidden, onScreen: hidden && !elsewhere && isVisible(active) && visibleShare(active) >= 0.5 });
  if (!plan.reveal) return false;
  setCurrent(active, { source: 'key' });
  if (plan.consume) applyReveal(planReveal(active, { entering: true }));
  return plan.consume;
}

/** A tab stop: in the focusable set, tabindex ≥ 0, enabled and rendered (inert and hidden subtrees are never walked). */
function isTabStop(element) {
  return element.matches(FOCUSABLE) && element.tabIndex >= 0 && !element.disabled && element.getClientRects().length > 0;
}

/** Elements of the page in document order, skipping inert and hidden subtrees whole. */
function tabWalker() {
  return doc().createTreeWalker(doc().body, 1 /* SHOW_ELEMENT */, {
    acceptNode: (node) => (node.inert || node.hidden ? 2 /* FILTER_REJECT */ : 1 /* FILTER_ACCEPT */),
  });
}

/** Whether a tab stop follows `from` in document order (`backward`: precedes it); the walk ends at the first one. */
function tabStopBeyond(from, backward) {
  const walker = tabWalker();
  walker.currentNode = from;
  const step = () => (backward ? walker.previousNode() : walker.nextNode());
  for (let node = step(); node && node !== doc().body; node = step()) if (isTabStop(node)) return true;
  return false;
}

/** The page's first tab stop (`last`: its last one). */
function edgeTabStop(last) {
  const walker = tabWalker();
  if (!last) {
    for (let node = walker.nextNode(); node; node = walker.nextNode()) if (isTabStop(node)) return node;
    return null;
  }
  while (walker.lastChild()) { /* down to the page's last element */ }
  for (let node = walker.currentNode; node && node !== doc().body; node = walker.previousNode()) if (isTabStop(node)) return node;
  return null;
}

/**
 * Tab past either end of the page's tab order wraps to the other end in the key's own task (keys.js; focus-model.js
 * tabWrapTarget). Cheap on any page: the walk from the focused element stops at the first tab stop that way (the
 * browser's own step), and only a real end walks to the page's other edge. Document order is the tab order here (no
 * positive tabindex, no shadow roots in the app); a modal layer makes the rest inert. Returns true when it moved focus.
 */
export function wrapTab(backward = false) {
  const active = doc().activeElement;
  if (!active || active === doc().body) return false;
  const beyond = tabStopBeyond(active, backward);
  const target = tabWrapTarget({ active, beyond, edge: beyond ? null : edgeTabStop(backward) });
  if (!target) return false;
  target.focus();
  return doc().activeElement === target;
}

// ---- Focus keys and route snapshots ---------------------------------------------------------------

export function restoreFocusKey(key, scope = doc()) {
  if (!key) return false;
  const element = scope.querySelector(`[data-focus-key="${CSS.escape(key)}"]`);
  if (!element) return false;
  const target = element.matches(FOCUSABLE) ? element : element.querySelector(FOCUSABLE);
  return target ? focusElement(target, { reveal: false, source: 'restore' }) : false;
}

/**
 * Everything needed to come back to the same place: the current item and zone, each keyed zone's
 * remembered item and owned-track offset. { currentKey, currentZoneKey, chromeKey, zones: { [zoneKey]: { itemKey,
 * offset, anchorSlot } } }. `chromeKey`: the route was left from a [data-focus-chrome] row outside the view (the music
 * dock's cover opens Now Playing), so Back lands there again, not on the view's first item.
 */
export function captureFocusState(scope = doc()) {
  // During a route swap focus is parked on the view outlet (main.js): the item it came from still counts.
  let active = doc().activeElement;
  const left = active && active !== doc().body ? active : lastFocused?.el ?? null;
  const chromeKey = left?.isConnected && !scope.contains?.(left) && left.closest?.('[data-focus-chrome]') ? keyOf(left) : null;
  if (!(active && active !== doc().body && scope.contains?.(active)) && lastFocused?.el && scope.contains?.(lastFocused.el)) active = lastFocused.el;
  const inScope = active && active !== doc().body && scope.contains?.(active);
  const zones = {};
  for (const zone of scope.querySelectorAll?.('[data-focus-zone-key]') ?? []) {
    const zoneKey = zoneKeyOf(zone);
    const entry = { itemKey: memory.get(zoneKey)?.key ?? null };
    const track = zone.matches('[data-focus-track]') ? trackOf(zone) : null;
    if (track) Object.assign(entry, track.snapshot());
    zones[zoneKey] = entry;
  }
  return {
    currentKey: inScope ? keyOf(active) : null,
    currentZoneKey: inScope ? zoneKeyOf(zoneOf(active)) : null,
    chromeKey,
    zones,
  };
}

/**
 * Restores zone memory and track offsets instantly, then focuses the current key (preventScroll). A
 * plain focus-key string is accepted too. True when the current item was found and focused.
 */
export function restoreFocusState(state, scope = doc()) {
  if (!state) return false;
  if (typeof state === 'string') return restoreFocusKey(state, scope);
  for (const [zoneKey, entry] of Object.entries(state.zones ?? {})) {
    if (entry?.itemKey) memory.set(zoneKey, { key: entry.itemKey, index: -1 });
    const zone = scope.querySelector?.(`[data-focus-zone-key="${CSS.escape(zoneKey)}"]`);
    const track = zone?.matches('[data-focus-track]') ? trackOf(zone) : null;
    if (track && Number.isFinite(entry?.offset)) track.restore(entry);
  }
  if (state.chromeKey) {
    const keyed = doc().querySelector(`[data-focus-chrome] [data-focus-key="${CSS.escape(state.chromeKey)}"]`);
    const target = keyed?.matches(FOCUSABLE) ? keyed : keyed?.querySelector(FOCUSABLE);
    if (target && usable(target) && focusElement(target, { reveal: false, source: 'restore' })) return true;
  }
  return state.currentKey ? restoreFocusKey(state.currentKey, scope) : false;
}

// ---- Engine install: modality, hover, recovery, epochs ------------------------------------------------

function checkLost() {
  if (navigating || !installed) return;
  const active = doc().activeElement;
  if (active && active !== doc().body) return;
  if (!doc().hasFocus?.()) return;
  if (pointerBlurAt >= 0 && performance.now() - pointerBlurAt < 1000) {
    setCurrent(null);
    return;
  }
  if (!lastFocused) return;
  const { el } = lastFocused;
  if (el?.isConnected && usable(el)) {
    // Still here: a keyed re-render moved it (lit repeat() uses insertBefore) → keep focus on it; an
    // explicit blur() leaves nothing focused (and nothing current).
    if (!lastFocused.moved) {
      setCurrent(null);
      return;
    }
    lastFocused.moved = false;
    pendingSource = 'restore';
    try {
      el.focus({ preventScroll: true });
    } finally {
      pendingSource = null;
    }
    if (doc().activeElement === el && modality() !== 'pointer') setCurrent(el, { source: 'restore' });
    return;
  }
  recoverFocus(lastFocused.layer?.isConnected ? lastFocused.layer : doc().body);
}

/**
 * Installs the engine once: modality tracking, pointer hover → current, focus bookkeeping and recovery,
 * layout epochs and the page tween. Safe to call more than once.
 */
export function installFocusEngine({ win = globalThis.window } = {}) {
  if (installed) return;
  installed = true;
  const root = win.document.documentElement;
  root.setAttribute('data-focus-engine', '');
  if (!root.dataset.input) root.dataset.input = isTvMode() ? 'remote' : 'pointer';
  pageTween = createPageTween(win);

  win.addEventListener('keydown', (event) => {
    const key = event.key;
    // Typing in a text field is not navigating: a space, or the caret moved by Left / Right, keeps the pointer's look (a
    // search typed with the mouse in hand never switches the app to the keyboard's).
    if (isEditable(event.target) && (key === ' ' || key === 'ArrowLeft' || key === 'ArrowRight')) return;
    if (key.startsWith('Arrow') || key === 'Tab' || key === 'Enter' || key === ' ' || key === 'Escape') {
      setModality(isTvMode() ? 'remote' : 'keyboard');
      keyPointer = lastPointer;
    }
  }, true);

  // Pointer: only a real move (≥ 6 px since the last key) counts; content sliding under a still pointer
  // never changes the current item. TV mode has no pointer modality.
  win.addEventListener('pointermove', (event) => {
    lastPointer = { x: event.clientX, y: event.clientY };
    if (isTvMode() || event.pointerType === 'touch') return;
    if (keyPointer && Math.abs(event.clientX - keyPointer.x) + Math.abs(event.clientY - keyPointer.y) < POINTER_SLOP) return;
    keyPointer = null;
    setModality('pointer');
    hover(event.target);
  }, { passive: true, capture: true });
  win.addEventListener('pointerdown', (event) => {
    if (!isTvMode()) setModality('pointer');
    pointerBlurAt = event.target?.closest?.(FOCUSABLE) ? -1 : performance.now();
  }, { passive: true, capture: true });
  // The wheel (a mouse's or a trackpad's) is pointer use too: the keyboard look — the key's item lit, its row or grid
  // dimmed around it — gives way at once, so a page scrolled away from that item never stays dimmed. What is under the
  // pointer becomes current (Home's rail keeps its own subject: it runs hover itself). Ctrl + wheel (zoom) is not use.
  win.addEventListener('wheel', (event) => {
    if (isTvMode() || event.ctrlKey || modality() === 'pointer') return;
    keyPointer = null;
    setModality('pointer');
    hover(event.target);
  }, { passive: true, capture: true });
  win.document.addEventListener('pointerleave', () => {
    if (modality() === 'pointer' && current?.dataset.currentSource === 'pointer') setCurrent(null);
  });

  win.document.addEventListener('focusin', (event) => {
    const target = event.target;
    if (!navigable(target)) {
      if (current && !current.contains(target)) setCurrent(null);
      return;
    }
    remember(target);
    const zone = zoneOf(target);
    // The rect only serves recovery (the nearest zone by height, once the element is gone). An engine move along the
    // same row keeps the one it has (a row's items share their height): no rect read inside every Home key.
    const keep = pendingSource && zone && lastFocused?.zone === zone && zone.dataset.focusZone === 'row' && lastFocused.rect;
    lastFocused = {
      el: target, key: keyOf(target), zone, zoneKey: zoneKeyOf(zone), layer: layerOf(target),
      index: indexIn(zone, target), rect: keep ? lastFocused.rect : target.getBoundingClientRect(),
      recover: target.closest?.('[data-focus-recover]') ?? null, // (recoverFocus: where a focus lost inside it goes)
    };
    const source = pendingSource;
    if (source) return; // the engine made this change and sets current itself
    // Focus moved by the browser (Tab) or by app code (menus, the player): keyboard/remote shows it and
    // reveals an off-screen target; pointer use keeps the hovered item current.
    if (modality() !== 'pointer') {
      setCurrent(target, { source: 'key' });
      const plan = planReveal(target, { entering: true });
      applyReveal(plan);
    }
  }, true);
  win.document.addEventListener('focusout', (event) => {
    if (event.relatedTarget) return;
    queueMicrotask(checkLost);
    win.requestAnimationFrame(checkLost);
  }, true);

  // Layout epochs: cached zone item lists are rebuilt after a DOM change in the app or its layers that adds or removes
  // a focusable element or a zone, or makes one (or what holds one) hidden, inert, disabled or untabbable (otherwise
  // those were healed only by the next text change, e.g. the player clock). Text and decoration (Home's panel words and
  // fact chips, the filmstrip's own `hidden`) leave them as they are: a new epoch on every Home key made the next key
  // re-check every row item's rects, a forced style recalc inside the key. A record that removed the focused element
  // (or an ancestor) marks it moved/removed for recovery.
  const bump = (records) => {
    if (!records || records.some(touchesFocus)) epoch += 1;
    const lost = lastFocused?.el;
    if (lost && records) {
      for (const record of records) {
        for (const node of record.removedNodes) {
          if (node === lost || (node.nodeType === 1 && node.contains(lost))) lastFocused.moved = true;
        }
      }
    }
    // Only a structural change can take the focused element away. An attribute batch arrives between a Tab's focusout
    // and its focusin (the rail writes its Tab stop then): checking there would find the body focused mid-move.
    if (!records || records.some((record) => record.type === 'childList')) checkLost();
  };
  const observer = new win.MutationObserver(bump);
  for (const element of [win.document.getElementById('app'), ...win.document.querySelectorAll('body > .layer')]) {
    if (element) observer.observe(element, { childList: true, subtree: true, attributes: true, attributeFilter: FOCUS_ATTRIBUTES, attributeOldValue: true });
  }
  // A resize can leave the current item cut by the window's edge (a TV window made smaller): once the layout settles,
  // the reveal rule runs for it, instantly. Keyboard / remote only; the pointer needs no reveal.
  let resizeFrame = 0;
  win.addEventListener('resize', () => {
    epoch += 1;
    win.cancelAnimationFrame(resizeFrame);
    resizeFrame = win.requestAnimationFrame(() => {
      const element = current;
      if (!element?.isConnected || modality() === 'pointer' || navigating) return;
      applyReveal(planReveal(element, { entering: true, instant: true }));
    });
  });
  // TV mode (on at boot or switched in Settings) is remote-only: the current item is always shown.
  const tvWatch = new win.MutationObserver(() => {
    epoch += 1;
    if (!isTvMode()) return;
    setModality('remote');
    const active = win.document.activeElement;
    if (navigable(active)) setCurrent(active, { source: 'key' });
  });
  tvWatch.observe(root, { attributes: true, attributeFilter: ['data-tv'] });
}

/**
 * Pointer over an element: it becomes current. The keyboard's caret stays where it is — the next arrow is read from
 * there (its first press shows it), so hovering the top bar and pressing a key never sends the keys up there and back.
 * Inside a menu or list (role=menu / listbox) the hovered row is the selection: DOM focus follows (not into or out of a
 * text field).
 */
function hover(target) {
  // Items under [data-focus-hover="intent"] (the Home rail) run their own hover intent and set current
  // themselves (a fast sweep must change nothing): the engine leaves current alone over them.
  if (target?.closest?.('[data-focus-hover="intent"]')) return;
  let element = target?.closest?.(FOCUSABLE) ?? null;
  if (element && (!navigable(element) || isEditable(element) || element.closest('[data-focus-hover="off"]'))) element = null;
  if (!element) {
    if (current) setCurrent(null);
    return;
  }
  if (element === current) return;
  setCurrent(element, { source: 'pointer' });
  const track = trackOf(element);
  if (track) track.anchorAt(track.indexOf(element));
  if (!element.closest('[role="menu"], [role="listbox"]')) return;
  const active = doc().activeElement;
  if (active && active !== element && isEditable(active)) return;
  pendingSource = 'pointer';
  try {
    element.focus({ preventScroll: true });
  } finally {
    pendingSource = null;
  }
}
