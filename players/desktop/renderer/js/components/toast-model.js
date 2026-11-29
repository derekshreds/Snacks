// Toast stack rules (components/toast.js), DOM-free (tests/renderer/toast-model.test.mjs).
//
//   durationFor({ kind, action, duration })   how long a toast stays (ms; 0 = until dismissed)
//   overflow(toasts, max)                      ids of the oldest visible toasts beyond `max` (they leave first)
//   stackOffsets(heights, gap)                 each toast's distance (px) above the stack's bottom edge, oldest
//                                              first, newest at the bottom (offset 0)
//   actionTarget(toasts)                       the id of the toast a remote reaches (the newest with an action)
//   reachDirection(direction, { repeat })      whether a failed move that way enters the notice (vertical, fresh
//                                              presses only: a held arrow running into a grid's end never does)
//
// The stack is laid out by transform only: every toast sits at the same bottom edge in layout and is lifted by its
// offset, so a toast arriving or leaving slides the others (a transform transition) and never moves anything in
// layout (no layout shift, no jump).

export const MAX_VISIBLE = 3;

/** Errors stay a little longer, and a toast with an action longer still (time to reach it); `duration` wins. */
export function durationFor({ kind = 'info', action = null, duration } = {}) {
  if (Number.isFinite(duration) && duration >= 0) return duration;
  if (action) return 7000;
  return kind === 'error' ? 6000 : 3800;
}

/** The oldest visible (not leaving) toasts past the cap, oldest first. */
export function overflow(toasts, max = MAX_VISIBLE) {
  const visible = toasts.filter((entry) => !entry.leaving);
  return visible.slice(0, Math.max(0, visible.length - max)).map((entry) => entry.id);
}

/** Offsets above the bottom edge for toasts of `heights` (oldest first), `gap` px apart; whole px. */
export function stackOffsets(heights, gap = 8) {
  const offsets = new Array(heights.length).fill(0);
  let y = 0;
  for (let index = heights.length - 1; index >= 0; index -= 1) {
    offsets[index] = Math.round(y);
    y += (Number(heights[index]) || 0) + gap;
  }
  return offsets;
}

/** The toast whose action a keyboard / remote move enters: the newest visible one with an action, else null. */
export function actionTarget(toasts) {
  for (let index = toasts.length - 1; index >= 0; index -= 1) {
    const entry = toasts[index];
    if (entry && !entry.leaving && entry.action) return entry.id;
  }
  return null;
}

/** A failed vertical move (nothing above the top bar, nothing below the last row) enters the notice; sideways never,
 *  and never a held key's auto-repeat: holding Down to the end of a grid stops there. */
export function reachDirection(direction, { repeat = false } = {}) {
  return !repeat && (direction === 'up' || direction === 'down');
}

/** How long a notice stays after focus leaves its action (Back): enough to read it again, then it goes. */
export const AFTER_FOCUS_MS = 4000;
