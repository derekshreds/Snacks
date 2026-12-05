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
// Speed:
//   - each press of a run steps by the ladder (scrubStep: 10 s, then 20, 30, 60, 120);
//   - a run carries on through a held key's repeats and through quick taps: a press within STREAK_MS
//     of the last one, the same way, keeps climbing the ladder even after the previous tap committed
//     (a lone tap, a slower tap and a reversal start again at 10 s);
//   - a held key's repeats move by the ladder step or by the hold speed for the time since the
//     previous repeat, whichever is more: never slower than the ladder alone, and as fast on a
//     slow key repeat as on a quick one (holdSpeed: 120 s a second, rising after half a second
//     to a quarter of the title a second, at most 30 minutes a second).
//
//   const scrub = createScrub({ tapGraceMs });
//   scrub.press(+1, { position, duration, repeat, now })  → preview time
//   scrub.release()                                         → ms until commit (0 = now)
//   scrub.commit()                                          → target time (and ends the gesture)

export const QUIET_COMMIT_MS = 900;

/** A press this soon after the previous one (ms), the same way, carries on that run's acceleration. */
export const STREAK_MS = 450;

/** A held key's speed (film seconds per second) for its first HOLD_RAMP_AFTER_MS. */
export const HOLD_START_SPEED = 120;
export const HOLD_RAMP_AFTER_MS = 500;
/** From there the speed rises to holdTopSpeed over this long. */
export const HOLD_RAMP_MS = 1500;
/** One repeat moves at most this long's travel (a late or bunched key never leaps). */
export const HOLD_STEP_MAX_MS = 150;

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

/** A held key's top speed (film seconds per second): a quarter of the title, 5–30 minutes a second. */
export function holdTopSpeed(duration = 0) {
  return Math.min(1800, Math.max(300, (Number(duration) || 0) / 4));
}

/** A held key's speed (film seconds per second) after it has been held `heldMs`. */
export function holdSpeed(heldMs, duration = 0) {
  if (!(heldMs > HOLD_RAMP_AFTER_MS)) return HOLD_START_SPEED;
  const ramp = Math.min(1, (heldMs - HOLD_RAMP_AFTER_MS) / HOLD_RAMP_MS);
  return HOLD_START_SPEED * (holdTopSpeed(duration) / HOLD_START_SPEED) ** ramp;
}

export function createScrub({ tapGraceMs = 0 } = {}) {
  let active = false;
  let preview = 0;
  let duration = 0;
  let count = 0;
  let direction = 0;
  let held = false;
  let lastAt = null; // the previous press (ms; null when the caller gives no clock)
  let downAt = null; // the key-down the current hold started from

  const reset = () => {
    active = false;
    direction = 0;
    count = 0;
    held = false;
    lastAt = null;
    downAt = null;
  };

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
    /** One arrow keydown. dir = -1 | +1; `now` (ms) times the run. Returns the new preview time. */
    press(dir, { position = 0, duration: total = 0, repeat = false, now = null } = {}) {
      const at = Number.isFinite(now) ? now : null;
      // The run goes on through a held key's repeats while its gesture lasts, and through a tap the same way within
      // STREAK_MS of the previous press (even one already committed); a slower tap, or a reversal, starts again at the first
      // step. (Without a clock: while the gesture lasts.)
      const timed = at !== null && lastAt !== null;
      const carries = dir === direction && (repeat ? active : timed ? at - lastAt <= STREAK_MS : active);
      if (!active) {
        active = true;
        preview = Number(position) || 0;
        held = false;
      }
      duration = Number(total) || duration;
      if (!carries) {
        // A new run: nothing of an earlier one times it.
        count = 0;
        lastAt = null;
        downAt = null;
      }
      direction = dir;
      count += 1;
      let step = scrubStep(count, duration);
      if (repeat) {
        held = true;
        if (at !== null && lastAt !== null) {
          const since = Math.min(HOLD_STEP_MAX_MS, Math.max(0, at - lastAt));
          step = Math.max(step, (holdSpeed(at - (downAt ?? lastAt), duration) * since) / 1000);
        }
      } else {
        downAt = at;
      }
      lastAt = at;
      const max = duration > 0 ? Math.max(0, duration - 1) : Infinity;
      preview = Math.min(max, Math.max(0, preview + dir * step));
      return preview;
    },
    /** Key released. Returns how long to wait before committing (ms). */
    release(grace = tapGraceMs) {
      if (!active) return null;
      return held ? 0 : grace;
    },
    /** Ends the gesture and returns the time to seek to (null when idle). A quick next tap still carries on its run. */
    commit() {
      if (!active) return null;
      active = false;
      held = false;
      return preview;
    },
    cancel() {
      reset();
    },
  };
}
