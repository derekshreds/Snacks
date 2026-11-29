// Pure layout helpers for the music components (DOM-free; unit-tested in
// tests/renderer/music-layout.test.mjs).
//
//   visibleRange(scrollTop, viewportHeight, rowHeight, total, overscan)   queue panel window
//   dragSlot(position, from, to)                                          row slots while dragging
//   discGroups(tracks)                                                    album track list by disc

export const QUEUE_OVERSCAN = 6;

/** Visible window [start, end) of fixed-height rows for a scroll position (+ overscan both ways). */
export function visibleRange(scrollTop, viewportHeight, rowHeight, total, overscan = QUEUE_OVERSCAN) {
  if (!(rowHeight > 0) || total <= 0) return [0, Math.min(Math.max(total, 0), overscan * 2)];
  const start = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan);
  const end = Math.min(total, Math.ceil((scrollTop + Math.max(viewportHeight, rowHeight)) / rowHeight) + overscan);
  return [start, Math.max(start, end)];
}

/**
 * Where row `position` is drawn while row `from` is being dragged over slot `to`: the rows in
 * between shift by one to open a gap; the dragged row itself follows the pointer.
 */
export function dragSlot(position, from, to) {
  if (from === null || from === undefined || to === null || to === undefined || position === from) return position;
  if (from < to && position > from && position <= to) return position - 1;
  if (to < from && position >= to && position < from) return position + 1;
  return position;
}

/**
 * Groups album tracks by disc (parentIndex; missing = disc 1), discs ascending, album order kept
 * inside a disc. `index` is the track's position in the original list (what playback starts from).
 */
export function discGroups(tracks) {
  const groups = new Map();
  for (const [index, track] of (tracks ?? []).entries()) {
    const disc = Number.isInteger(track?.parentIndex) && track.parentIndex > 0 ? track.parentIndex : 1;
    if (!groups.has(disc)) groups.set(disc, []);
    groups.get(disc).push({ track, index });
  }
  return [...groups.entries()].sort(([a], [b]) => a - b).map(([disc, rows]) => ({ disc, rows }));
}
