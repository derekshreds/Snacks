// Accelerating keyboard / remote scrubbing. DOM-free, unit-tested.
//
// Arrow presses move a *preview* position (the scrubber and trickplay thumbnail follow it); the
// video only seeks once, when the gesture is committed. Holding the key (auto-repeat) or tapping
// quickly accelerates the step. Commit timing:
//   - a held key commits as soon as it is released;
//   - a tap commits after `tapGraceMs` (0 on desktop = immediately; ~400 ms on a TV remote, whose
//     buttons often send discrete presses, so quick taps add up into one seek);
//   - a quiet period after the last press commits even if the keyup never arrives (focus loss).
//
//   const scrub = createScrub({ tapGraceMs });
//   scrub.press(+1, { position, duration, repeat })  → preview time
//   scrub.release()                                    → ms until commit (0 = now)
//   scrub.commit()                                     → target time (and ends the gesture)

export const QUIET_COMMIT_MS = 900;

/** Step in seconds for the n-th move (1-based) of a gesture, scaled for long titles. */
export function scrubStep(count, duration = 0) {
  let step;
  if (count <= 3) step = 10;
  else if (count <= 8) step = 20;
  else if (count <= 15) step = 30;
  else if (count <= 25) step = 60;
  else step = 120;
  // Never jump more than ~1/25 of the title per move (short episodes stay controllable).
  const cap = duration > 0 ? Math.max(10, Math.round(duration / 25)) : step;
  return Math.min(step, cap);
}

export function createScrub({ tapGraceMs = 0 } = {}) {
  let active = false;
  let preview = 0;
  let duration = 0;
  let count = 0;
  let direction = 0;
  let held = false;

  return {
    get active() {
      return active;
    },
    get preview() {
      return preview;
    },
    get direction() {
      return direction;
    },
    /** One arrow keydown. dir = -1 | +1. Returns the new preview time. */
    press(dir, { position = 0, duration: total = 0, repeat = false } = {}) {
      if (!active) {
        active = true;
        preview = Number(position) || 0;
        count = 0;
        held = false;
      }
      duration = Number(total) || duration;
      if (dir !== direction) count = 0; // reversing restarts the acceleration
      direction = dir;
      count += 1;
      if (repeat) held = true;
      const max = duration > 0 ? Math.max(0, duration - 1) : Infinity;
      preview = Math.min(max, Math.max(0, preview + dir * scrubStep(count, duration)));
      return preview;
    },
    /** Key released. Returns how long to wait before committing (ms). */
    release(grace = tapGraceMs) {
      if (!active) return null;
      return held ? 0 : grace;
    },
    /** Ends the gesture and returns the time to seek to (null when idle). */
    commit() {
      if (!active) return null;
      active = false;
      direction = 0;
      count = 0;
      held = false;
      return preview;
    },
    cancel() {
      active = false;
      direction = 0;
      count = 0;
      held = false;
    },
  };
}
