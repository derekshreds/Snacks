// Move scheduler: arrow moves commit at once, at most one per frame, with at most one
// pending move (a newer request replaces it); held keys are capped (a ramp: slower for the first 500 ms of
// auto-repeat, then faster); key-up discards the pending move, so nothing moves after the key is released.
// DOM-free (frame/now are injected), unit-tested in tests/renderer/move-scheduler.test.mjs.
//
//   const scheduler = createMoveScheduler({ commit: (direction, info) => {…}, capFor: (direction) => CAPS.row });
//   scheduler.request('right', { repeat: event.repeat, t: event.timeStamp });   // keydown
//   scheduler.release('right');                                                  // keyup

/** Moves per second under auto-repeat: [first 500 ms of repeat, after]. A fresh press is only frame-limited. */
export const CAPS = Object.freeze({
  row: [10, 15], // rows and tracks (horizontal)
  rail: [6, 6], // Home rail (vertical)
  gridVertical: [8, 10],
  gridHorizontal: [10, 15],
  column: [12, 18], // menus, settings, episode and track lists
  section: [6, 8], // page sections (detail vertical)
});
export const RAMP_MS = 500;
const SLACK_MS = 4; // a repeat a few ms early still counts as on time (timer jitter)

export function createMoveScheduler({
  commit,
  capFor = () => CAPS.row,
  frame = (fn) => globalThis.requestAnimationFrame?.(fn) ?? setTimeout(fn, 16),
  now = () => globalThis.performance?.now?.() ?? Date.now(),
} = {}) {
  let committedThisFrame = false;
  let frameQueued = false;
  let lastCommitAt = -Infinity;
  let pending = null; // { direction, info, notBefore }
  let held = null; // { direction, repeatStart }

  function ensureFrame() {
    if (frameQueued) return;
    frameQueued = true;
    frame(onFrame);
  }

  function onFrame() {
    frameQueued = false;
    committedThisFrame = false;
    if (!pending) return;
    if (now() + SLACK_MS < pending.notBefore) {
      ensureFrame(); // capped: try again next frame
      return;
    }
    const { direction, info } = pending;
    pending = null;
    run(direction, info);
  }

  function run(direction, info) {
    committedThisFrame = true;
    lastCommitAt = now();
    ensureFrame(); // the next frame clears the one-per-frame flag (and runs a pending move)
    commit(direction, info);
  }

  /** A keydown for `direction`. Always handled (committed now or kept as the single pending move). */
  function request(direction, { repeat = false, t = now(), ...rest } = {}) {
    const info = { repeat, t, ...rest };
    if (!repeat || !held || held.direction !== direction) held = { direction, repeatStart: repeat ? t : null };
    else held.repeatStart ??= t;
    let notBefore = 0;
    if (repeat) {
      const [early, late] = capFor(direction) ?? CAPS.row;
      const elapsed = t - (held.repeatStart ?? t);
      notBefore = lastCommitAt + 1000 / (elapsed < RAMP_MS ? early : late);
    }
    if (committedThisFrame || now() + SLACK_MS < notBefore) {
      pending = { direction, info, notBefore };
      ensureFrame();
      return true;
    }
    pending = null;
    run(direction, info);
    return true;
  }

  /** Key-up: drop the pending move for that direction (nothing moves after the key is released). */
  function release(direction) {
    if (!direction || pending?.direction === direction) pending = null;
    if (!direction || held?.direction === direction) held = null;
  }

  function cancel() {
    pending = null;
    held = null;
  }

  return {
    request,
    release,
    cancel,
    get pending() {
      return pending ? { direction: pending.direction, notBefore: pending.notBefore } : null;
    },
  };
}
