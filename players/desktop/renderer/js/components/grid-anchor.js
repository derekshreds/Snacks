// Keeps the user's place in <snacks-grid> across relayouts (window resize, maximize, fullscreen, a
// move to another display, TV mode). The column count and row height change, so the same scrollY
// would show other titles. Pure geometry, no DOM: tests/renderer/grid-anchor.test.mjs.
//
// A layout snapshot (all px, measured by grid.js after layout):
//   { columns, pitch, cellHeight, top, stickyBottom, viewport, bottomInset }
//   pitch        row height + row gap
//   top          the grid's document y
//   stickyBottom viewport y under the top bar + the view's sticky toolbar (what covers the grid)
//   viewport     innerHeight
//   bottomInset  what covers the bottom (the music dock)
//
//   const anchor = captureAnchor(oldLayout, scrollYBeforeTheResize, focusedIndex);
//   const top = restoreScroll(anchor, newLayout);   // null = leave the scroll position alone
//   if (top !== null) scrollTo({ top, behavior: 'instant' });

/** Breathing room kept between a focused card and the bars covering the grid. */
export const FOCUS_MARGIN = 12;

export function validLayout(layout) {
  return Boolean(layout)
    && Number.isInteger(layout.columns) && layout.columns > 0
    && Number.isFinite(layout.pitch) && layout.pitch > 0
    && Number.isFinite(layout.cellHeight) && layout.cellHeight > 0
    && Number.isFinite(layout.top)
    && Number.isFinite(layout.stickyBottom)
    && Number.isFinite(layout.viewport) && layout.viewport > 0;
}

/** True when cells would land somewhere else for the same scrollY. */
export function layoutChanged(before, after) {
  if (!validLayout(before) || !validLayout(after)) return false;
  return before.columns !== after.columns
    || Math.abs(before.pitch - after.pitch) > 0.5
    || Math.abs(before.top - after.top) > 0.5;
}

/** Document y of the row holding `index`. */
export function rowTop(layout, index) {
  return layout.top + Math.floor(index / layout.columns) * layout.pitch;
}

/**
 * What to keep in place, measured with the layout that was on screen:
 *   - the focused card, when it was on screen (its centre between the bars): same viewport y afterwards;
 *   - else the first row under the sticky toolbar, at the same fraction of a row under it.
 * Returns null when there is nothing to keep (the grid's start was still on screen: the page
 * scroll position stays as is).
 */
export function captureAnchor(layout, scrollY, focusIndex = null) {
  if (!validLayout(layout) || !Number.isFinite(scrollY)) return null;
  const bottom = layout.viewport - (layout.bottomInset || 0);
  if (Number.isInteger(focusIndex) && focusIndex >= 0) {
    const y = rowTop(layout, focusIndex) - scrollY;
    const centre = y + layout.cellHeight / 2;
    if (centre > layout.stickyBottom && centre < bottom) {
      return { kind: 'focus', index: focusIndex, y };
    }
  }
  const covered = scrollY + layout.stickyBottom - layout.top; // grid px hidden under the toolbar
  if (covered <= 0) return null;
  const row = Math.floor(covered / layout.pitch);
  return { kind: 'row', index: row * layout.columns, fraction: (covered - row * layout.pitch) / layout.pitch };
}

/** Where the anchor's row top belongs in the viewport under `layout` (px from the viewport top). */
export function anchorViewportY(anchor, layout) {
  if (anchor.kind === 'focus') {
    // Same viewport y as before, but always fully visible between the bars.
    const min = layout.stickyBottom + FOCUS_MARGIN;
    const max = layout.viewport - (layout.bottomInset || 0) - layout.cellHeight - FOCUS_MARGIN;
    return max < min ? min : Math.min(max, Math.max(min, anchor.y));
  }
  return layout.stickyBottom - anchor.fraction * layout.pitch;
}

/** The scrollY that puts `anchor` back in place under `layout`, or null to leave scrolling alone. */
export function restoreScroll(anchor, layout) {
  if (!anchor || !validLayout(layout)) return null;
  return Math.max(0, Math.round(rowTop(layout, anchor.index) - anchorViewportY(anchor, layout)));
}

/**
 * Cell indices around `index` that may be on screen once it is restored (±1 viewport of rows, plus
 * one): everything outside can have its remembered size dropped without a visible flash.
 */
export function nearRange(layout, index) {
  const rows = Math.ceil(layout.viewport / layout.pitch) + 1;
  const row = Math.floor(index / layout.columns);
  return { first: Math.max(0, (row - rows) * layout.columns), last: (row + rows + 1) * layout.columns - 1 };
}
