// Focus model: the pure decisions behind spatial navigation. DOM-free and
// unit-tested (tests/renderer/focus-model.test.mjs); core/focus.js measures the page and applies them.
//
//   pickInDirection(from, direction, candidates)   geometric neighbour (person grids, fallback)
//   pickNearestX(x, candidates) / pickNearestY(y, candidates)
//   moveInZone({ type, index, count, direction, wrap, openEnds, cols })  → { index } | { leave } | { fail } | { geometric }
//   pickBeam({ item, zone }, direction, candidates)  beam-first choice of the zone to enter when leaving one
//   entryIndex({ … })                               which item a zone is entered at (memory → entry → goal → first)
//   trackStep({ … }) / trackReveal({ … })          owned-track offsets: lane and anchor slot, never > one pitch
//   gridLaneTop({ … })                             where a grid's current card sits after a vertical move (the peek)
//   currentLook(look, { current })                 html[data-current-look]: the current item's recipe kind
//   touchesFocus(record, { structure, kinds })     whether a DOM mutation can change what is focusable or where
//   tabWrapTarget({ active, beyond, edge })        Tab past an end of the tab order: the stop at the other end
//
// Rects are { left, top, right, bottom, width, height } in one coordinate space.

// ---- Layout epochs: which DOM mutations rebuild the cached zone lists -------------------------

/** Attributes that change whether an element (or everything under it) can take focus. focus.js observes these.
 *  `data-focus-skip` too: the alphabet rail skips a letter in place (a native button, so its tabindex change alone
 *  counts for nothing), and without it the cached column kept the letter it had disabled. */
export const FOCUS_ATTRIBUTES = Object.freeze(['hidden', 'inert', 'disabled', 'tabindex', 'data-focus-skip']);

/** Whether a tabindex value puts an element in the focusable set by itself (`[tabindex]:not([tabindex="-1"])`). */
const tabbable = (value) => value !== null && value !== undefined && value !== '-1';

/**
 * A MutationRecord that can change what is focusable or where: a childList record that adds or removes a focusable or a
 * zone (`structure` matches it or something in it), or an attribute record (FOCUS_ATTRIBUTES) on such an element or one
 * holding one (`kinds`: elements whose focusability those attributes decide, matched whatever their value now) — e.g.
 * the player chrome going inert, a button disabled, a layer hidden. Text and decoration (Home's panel words, the
 * "Previously" strip's own `hidden`) are not: rebuilding on them cost a forced style recalc inside the next key.
 * A `tabindex` record counts only when it moves its own element in or out of the focusable set: never on an element
 * focusable whatever its tabindex (`native`: a link, an enabled button or field), so a rail's roving tab stop (−1 ↔ 0
 * on its tiles, a[href]) rebuilds nothing (otherwise it cost a zone rebuild on the first key after focus left or
 * re-entered the rail).
 */
export function touchesFocus(record, { structure, kinds, native = null }) {
  if (record?.type === 'attributes') {
    const target = record.target;
    if (target?.nodeType !== 1) return false;
    if (record.attributeName === 'tabindex') {
      if (native && target.matches(native)) return false;
      return tabbable(record.oldValue) !== tabbable(target.getAttribute('tabindex'));
    }
    return Boolean(target.matches(kinds) || target.querySelector(structure));
  }
  for (const list of [record?.addedNodes ?? [], record?.removedNodes ?? []]) {
    for (const node of list) {
      if (node.nodeType === 1 && (node.matches(structure) || node.querySelector(structure))) return true;
    }
  }
  return false;
}

/**
 * Tab with no tab stop after the focused element in document order (Shift+Tab: none before it): the stop at the other
 * end (`edge`: the page's first stop for Tab, its last for Shift+Tab), which the app focuses in the key's own task; null
 * for every other Tab (`beyond`: a stop lies that way — the browser's own step). Chromium hands a Tab past the page's end
 * to the browser process and back — focus leaves to nothing, then the other end gets it a task later (≈ 2–8 ms) — so a
 * frame could show nothing focused between them (measured on Home: Tab out of the rail to the top bar and Shift+Tab
 * back showed one frame on <body> in 4 of 10 tries, on every build). The focused element need not be a stop itself
 * (the rail's focused tile is tabindex −1 until focus leaves it).
 */
export function tabWrapTarget({ active, beyond, edge }) {
  if (!active || beyond || !edge || edge === active) return null;
  return edge;
}

// ---- Geometry pickers (moved from focus.js; focus.js re-exports them) ------------------------

/**
 * Picks the best candidate rect in a direction from `from` (rects: { left, top, right, bottom, width, height }).
 * Prefers candidates overlapping on the cross axis, then distance.
 */
export function pickInDirection(from, direction, candidates) {
  const cx = from.left + from.width / 2;
  const cy = from.top + from.height / 2;
  const horizontal = direction === 'left' || direction === 'right';
  let best = null;
  let bestScore = Infinity;
  for (const candidate of candidates) {
    const rect = candidate.rect;
    const dx = rect.left + rect.width / 2 - cx;
    const dy = rect.top + rect.height / 2 - cy;
    const forward = direction === 'right' ? rect.left - from.right + rect.width / 2
      : direction === 'left' ? from.left - rect.right + rect.width / 2
      : direction === 'down' ? rect.top - from.bottom + rect.height / 2
      : from.top - rect.bottom + rect.height / 2;
    const primary = direction === 'right' ? dx : direction === 'left' ? -dx : direction === 'down' ? dy : -dy;
    if (primary < 4 || forward < -Math.max(rect.width, rect.height) / 2) continue;
    const overlap = horizontal
      ? rect.bottom > from.top && rect.top < from.bottom
      : rect.right > from.left && rect.left < from.right;
    const cross = Math.abs(horizontal ? dy : dx);
    const score = primary + cross * (overlap ? 0.3 : 2.5) + (overlap ? 0 : 200);
    if (score < bestScore) {
      bestScore = score;
      best = candidate;
    }
  }
  return best;
}

/** Nearest candidate to an x coordinate (entering a row from above/below). */
export function pickNearestX(x, candidates) {
  let best = null;
  let bestDistance = Infinity;
  for (const candidate of candidates) {
    const center = candidate.rect.left + candidate.rect.width / 2;
    const distance = Math.abs(center - x);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = candidate;
    }
  }
  return best;
}

/** Nearest candidate to a y coordinate (entering a column sideways). */
export function pickNearestY(y, candidates) {
  let best = null;
  let bestDistance = Infinity;
  for (const candidate of candidates) {
    const center = candidate.rect.top + candidate.rect.height / 2;
    const distance = Math.abs(center - y);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = candidate;
    }
  }
  return best;
}

// ---- Moves inside a zone ---------------------------------------------------------------------

const HORIZONTAL = new Set(['left', 'right']);

/**
 * A move inside the current zone, by index (no geometry).
 *   row:    Left/Right ±1; at an end: wrap (menus) | leave sideways (open ends) | fail. Up/Down leave.
 *   column: Up/Down ±1; at an end: wrap | leave. Left/Right leave.
 *   grid with `cols`: Left/Right inside the visual row (an end leaves, so a zone beside it can take the
 *   move, else the caller fails); Down = i + cols (the last item when it lands past the end of a partial
 *   last row); Up = i − cols; the first/last row leaves.
 *   grid without cols → { geometric: true } (the caller picks by rects).
 */
export function moveInZone({ type, index, count, direction, wrap = false, openEnds = false, cols = 0 }) {
  if (index < 0 || count <= 0) return { leave: true };
  const horizontal = HORIZONTAL.has(direction);
  const step = direction === 'right' || direction === 'down' ? 1 : -1;
  if (type === 'row') {
    if (!horizontal) return { leave: true };
    const next = index + step;
    if (next >= 0 && next < count) return { index: next };
    if (wrap) return { index: (next + count) % count };
    return openEnds ? { leave: true } : { fail: true };
  }
  if (type === 'column') {
    if (horizontal) return { leave: true };
    const next = index + step;
    if (next >= 0 && next < count) return { index: next };
    if (wrap) return { index: (next + count) % count };
    return { leave: true };
  }
  if (type === 'grid') {
    if (!(cols > 0)) return { geometric: true };
    const column = index % cols;
    if (horizontal) {
      const next = index + step;
      const sameRow = step > 0 ? column < cols - 1 && next < count : column > 0;
      return sameRow ? { index: next } : { leave: true, failIfNone: true };
    }
    if (step > 0) {
      const below = index + cols;
      if (below < count) return { index: below };
      const lastRow = Math.floor((count - 1) / cols);
      return Math.floor(index / cols) < lastRow ? { index: count - 1 } : { leave: true };
    }
    const above = index - cols;
    return above >= 0 ? { index: above } : { leave: true };
  }
  return { leave: true };
}

// ---- Leaving a zone: beam-first ----------------------------------------------------------------

const TOLERANCE = 8; // px of overlap still counted as "beyond" (zones that touch or overlap slightly)

function lies(candidate, item, direction) {
  switch (direction) {
    case 'down': return candidate.top >= item.bottom - TOLERANCE && candidate.bottom > item.bottom;
    case 'up': return candidate.bottom <= item.top + TOLERANCE && candidate.top < item.top;
    case 'right': return candidate.left >= item.right - TOLERANCE && candidate.right > item.right;
    default: return candidate.right <= item.left + TOLERANCE && candidate.left < item.left;
  }
}

function gap(candidate, item, direction) {
  switch (direction) {
    case 'down': return Math.max(0, candidate.top - item.bottom);
    case 'up': return Math.max(0, item.top - candidate.bottom);
    case 'right': return Math.max(0, candidate.left - item.right);
    default: return Math.max(0, item.left - candidate.right);
  }
}

const overlapOf = (a1, a2, b1, b2) => Math.min(a2, b2) - Math.max(a1, b1);

/**
 * Beam-first zone choice (Android FocusFinder): among `candidates` ({ rect, chrome? }), those lying in
 * `direction` that overlap the source on the cross axis — vertical leaves use the source zone's
 * horizontal extent, horizontal leaves the source item's vertical extent. Smallest primary-axis gap wins,
 * then the larger overlap. Chrome (the sticky top bar, the dock) only counts when no content candidate
 * does (unless the move starts in the chrome). No beam candidate → null (the move fails: no diagonal jumps).
 */
export function pickBeam({ item, zone = item }, direction, candidates, { fromChrome = false } = {}) {
  const vertical = !HORIZONTAL.has(direction);
  const ranked = [];
  for (const candidate of candidates) {
    const rect = candidate.rect;
    if (!rect || rect.width <= 0 || rect.height <= 0 || !lies(rect, item, direction)) continue;
    const overlap = vertical ? overlapOf(zone.left, zone.right, rect.left, rect.right) : overlapOf(item.top, item.bottom, rect.top, rect.bottom);
    if (overlap <= 0) continue;
    ranked.push({ candidate, gap: gap(rect, item, direction), overlap });
  }
  ranked.sort((a, b) => a.gap - b.gap || b.overlap - a.overlap);
  if (fromChrome) return ranked[0]?.candidate ?? null;
  return ranked.find((entry) => !entry.candidate.chrome)?.candidate ?? ranked[0]?.candidate ?? null;
}

// ---- Entering a zone -----------------------------------------------------------------------------

/**
 * Which item a zone is entered at, in order: the remembered item (unless memory is off, or it is gone or
 * less than half visible), the zone's [data-focus-entry] item, then by geometry: the nearest line of
 * visible items in the direction of travel (the first row of a grid or column going down, the leftmost
 * item of a row going right …), and within it the item nearest the goal x (vertical entry) or the source's
 * vertical centre (horizontal entry); else the first item.
 *   rects: per item { rect, visible }; from: the source rect (where the move started)
 */
export function entryIndex({ count, memoryIndex = -1, memoryUsable = true, entry = -1, direction, goalX = null, sourceY = null, rects = null, from = null }) {
  if (count <= 0) return -1;
  if (memoryIndex >= 0 && memoryIndex < count && memoryUsable) return memoryIndex;
  if (entry >= 0 && entry < count) return entry;
  if (rects?.length) {
    const visible = rects.map((r, index) => ({ ...r, index })).filter((r) => r.visible !== false);
    let pool = visible.length ? visible : rects.map((r, index) => ({ ...r, index }));
    const vertical = direction === 'up' || direction === 'down';
    if (from) pool = nearestLine(pool, direction, from);
    const pick = vertical && goalX !== null ? pickNearestX(goalX, pool) : !vertical && sourceY !== null ? pickNearestY(sourceY, pool) : pool[0];
    if (pick) return pick.index;
  }
  return 0;
}

/** The candidates on the line nearest the source in `direction` (within half an item of the nearest edge). */
function nearestLine(pool, direction, from) {
  const edge = (r) => (direction === 'down' ? r.rect.top - from.top
    : direction === 'up' ? from.bottom - r.rect.bottom
      : direction === 'right' ? r.rect.left - from.left
        : from.right - r.rect.right);
  const ahead = pool.filter((r) => edge(r) >= -1);
  const list = ahead.length ? ahead : pool;
  const nearest = Math.min(...list.map(edge));
  const size = (r) => (direction === 'up' || direction === 'down' ? r.rect.height : r.rect.width);
  return list.filter((r) => edge(r) <= nearest + size(r) / 2);
}

// ---- Owned tracks (lane and anchor slot) -----------------------------------------------------------

const clamp = (value, low, high) => Math.min(Math.max(value, low), high);

/** The (possibly fractional) slot an item sits in at an offset: 0 = the lane at the gutter. */
export function slotOf(index, offset, pitch) {
  return pitch > 0 ? (index * pitch - offset) / pitch : 0;
}

/**
 * Track offset after a keyboard step from `from` to `to` (adjacent indexes), with a lane slot (0 = the item
 * sits at the gutter; data-focus-lane on the track):
 *   Right keeps the anchor slot (at least the lane): the track slides exactly one pitch so the new item
 *   lands where the old one was; at the row's end (offset = maxOffset) the item walks right through the
 *   visible slots; at the row's start it walks right up to the anchor first.
 *   Left walks back through the visible slots without motion down to the lane, then slides one pitch.
 * Lane 1 (the shelf rows, components/shelf.js) keeps both neighbours of the current item fully on screen, so a held
 * arrow never moves focus onto an item that is still sliding in. Never more than one pitch per press.
 * `lead` (a held Left, key repeat): the lane becomes at least slot 1, so the next item to the left is already
 * fully in view when it becomes current — the one step that enters the lead may slide two pitches (inside a
 * held glide, not a press); the item then stays in slot 1 (the anchor) after key-up: nothing moves on release.
 * At the row's end a residual slide shorter than a quarter pitch is skipped (the item walks a slot instead of
 * the track shivering a few px), unless the item would not be fully in view.
 * Returns { offset, anchorSlot }.
 */
export function trackStep({ from, to, offset, pitch, maxOffset, anchorSlot = null, lane = 0, lead = false, viewport = null, start = 0, width = pitch }) {
  if (!(pitch > 0)) return { offset: 0, anchorSlot: 0 };
  const max = Math.max(0, maxOffset);
  const here = Math.max(0, Math.round(slotOf(from, offset, pitch)));
  let result;
  if (to > from) {
    const anchor = Math.max(lane, anchorSlot ?? here);
    const target = clamp((to - anchor) * pitch, offset, max);
    let next = Math.min(target, offset + pitch);
    if (next - offset > 0 && next - offset < pitch / 4) next = offset;
    result = { offset: next, anchorSlot: Math.max(0, Math.round(slotOf(to, next, pitch))) };
    if (next === target || next === offset + pitch) result.anchorSlot = anchor;
  } else {
    const laneHere = lead ? Math.max(lane, 1) : lane;
    const slot = slotOf(to, offset, pitch);
    if (slot >= laneHere - 0.001 || offset <= 0) {
      result = { offset, anchorSlot: Math.max(0, Math.round(slot)) };
    } else {
      const reach = lead && slot < lane - 0.001 ? 2 : 1;
      let next = Math.max(clamp((to - laneHere) * pitch, 0, max), offset - reach * pitch);
      if (offset - next > 0 && offset - next < pitch / 4 && slot >= -0.001) next = offset;
      result = { offset: next, anchorSlot: Math.max(0, Math.round(slotOf(to, next, pitch))) };
    }
  }
  // The track was moved some other way (wheel, paging arrows) and the item is out of view: reveal it.
  if (viewport !== null) {
    const revealed = trackReveal({ index: to, offset: result.offset, pitch, maxOffset: max, start, width, viewport, lane });
    if (revealed !== result.offset) return { offset: revealed, anchorSlot: Math.min(lane, to) };
  }
  return result;
}

/**
 * Offset that reveals `index` when it was focused some other way (Tab, restore, entry): unchanged when
 * the item is fully inside the viewport, else the item goes to the lane (clamped to the track's ends).
 *   viewport: visible width of the track (px); start: x of item 0 in the track (the gutter); width: item width.
 */
export function trackReveal({ index, offset, pitch, maxOffset, start = 0, width = pitch, viewport, lane = 0 }) {
  if (!(pitch > 0)) return offset;
  const left = start + index * pitch - offset;
  const right = left + width;
  if (left >= -0.5 && right <= viewport + 0.5) return offset;
  return clamp((index - lane) * pitch, 0, Math.max(0, maxOffset));
}

/**
 * Where a grid's current card sits in the window after a vertical move (the grid lane): the lane keeps `peek` px of the
 * previous row above it (focus.js: 35 % of the row pitch). It never leaves the card cut:
 * when card + peek pass the band's bottom the peek shrinks so the card's bottom is the band's; a card taller than the
 * band (a small window: 900×600 under the filter bar) sits as low as the band's top but high enough to end at the
 * free area's bottom, and never above the free area's top (the chrome / sticky bar), so a card that fits the window
 * is always whole and a taller one shows its top (its art) first.
 *   bandTop / bandBottom: the reveal band (the free area less its margins); freeTop / freeBottom: below the chrome
 *   and the sticky toolbar, above the dock; height: the card's box (art and caption). All in window px.
 */
export function gridLaneTop({ bandTop, bandBottom, freeTop = bandTop, freeBottom = bandBottom, height, peek = 0 }) {
  const lane = bandTop + Math.max(0, peek);
  if (lane + height <= bandBottom) return lane;
  if (bandTop + height <= bandBottom) return bandBottom - height;
  return Math.max(freeTop, Math.min(bandTop, freeBottom - height));
}

/** Largest offset: the last item's end plus the end gutter at the viewport's right edge. */
export function trackMaxOffset({ count, pitch, width, start, end = start, viewport }) {
  if (count <= 0) return 0;
  const content = start + (count - 1) * pitch + width + end;
  return Math.max(0, content - viewport);
}

/** The nearest pitch boundary for an offset (wheel settle), clamped to the track; the track's end counts as one. */
export function nearestBoundary(offset, pitch, maxOffset) {
  if (!(pitch > 0)) return 0;
  const max = Math.max(0, maxOffset);
  const snapped = clamp(Math.round(offset / pitch) * pitch, 0, max);
  return Math.abs(max - offset) < Math.abs(snapped - offset) ? max : snapped;
}

/**
 * A key on a caret the pointer left hidden (so the first Enter does more than show the highlight). The look is always
 * revealed. Arrows stop there (the first arrow shows where you are, the next one
 * moves). Enter / Space go on to activate the caret when it is on screen — it is the element under the eye — and
 * only reveal it when it is not (scrolled away or under the top bar), so nothing unseen is ever activated.
 * Returns { reveal, consume }; `consume` = the key ends here.
 */
export function caretKeyPlan({ key, hidden, onScreen }) {
  if (!hidden) return { reveal: false, consume: false };
  if (key === 'Enter' || key === ' ') return { reveal: true, consume: !onScreen };
  return { reveal: true, consume: true };
}

/**
 * The value of html[data-current-look] (it keeps two white platters from showing at once): the current item's recipe
 * kind, from its own or nearest [data-look] (`look`; a focusable without one draws the platter recipe), or null when
 * nothing is current (pointer over nothing: the primary keeps its light rest so the eye finds it). CSS lets a primary
 * keep its light rest only while the current is a tile or a lift (a lift + light, never a white platter); any other
 * current draws a white or filled platter of its own, so the primary yields and only one thing on screen is white.
 */
export function currentLook(look, { current = true } = {}) {
  if (!current) return null;
  return typeof look === 'string' && /^[a-z][a-z-]*$/.test(look) ? look : 'platter';
}
