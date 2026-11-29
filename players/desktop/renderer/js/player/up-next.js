// Up Next, Skip Intro / Skip Credits and "Are you still watching?" rules. DOM-free, unit-tested.
// The chrome (ui/overlays.js) renders what these functions decide.

export const COUNTDOWN_SECONDS = 10;
export const STILL_WATCHING_AFTER = 3; // autoplayed episodes in a row without any input

/** When the Up Next card appears: the credits marker, else 30 s before the end. */
export function upNextStart(markers, duration) {
  const credits = Number(markers?.creditsStartSeconds);
  if (Number.isFinite(credits) && credits > 0 && (!duration || credits < duration)) return credits;
  if (!Number.isFinite(duration) || duration <= 0) return null;
  return Math.max(0, duration - 30);
}

/**
 * Skip Intro is offered inside [introStart, introEnd − 1) when the intro is at least 5 s long.
 * Returns the seek target (introEnd) or null.
 */
export function skipIntroTarget(markers, t) {
  const start = Number(markers?.introStartSeconds);
  const end = Number(markers?.introEndSeconds);
  if (!Number.isFinite(start) || !Number.isFinite(end) || end - start < 5) return null;
  return t >= start && t < end - 1 ? end : null;
}

/**
 * What the end-of-title overlay should show at time t:
 *   'none'        nothing
 *   'up-next'     the Up Next card (an episode with a next one)
 *   'skip-credits' a Skip Credits pill (no next item; closes the player)
 */
export function endOverlay({ t, duration, markers, hasNext, dismissed }) {
  const start = upNextStart(markers, duration);
  if (start === null || !Number.isFinite(t) || t < start) return 'none';
  if (hasNext) return dismissed ? 'none' : 'up-next';
  const credits = Number(markers?.creditsStartSeconds);
  return Number.isFinite(credits) && credits > 0 && !dismissed ? 'skip-credits' : 'none';
}

/**
 * Counts episodes that started by themselves. Any real input (key, click, tap) resets it.
 * After STILL_WATCHING_AFTER autoplays in a row the next autoplay asks first.
 */
export function createAutoplayGate({ limit = STILL_WATCHING_AFTER } = {}) {
  let streak = 0;
  return {
    get streak() {
      return streak;
    },
    /** True when the next automatic start must ask "Are you still watching?" first. */
    shouldAsk() {
      return streak >= limit;
    },
    recordAutoplay() {
      streak += 1;
    },
    recordInteraction() {
      streak = 0;
    },
  };
}

/**
 * Countdown that only runs while playing. tick(elapsedMs) advances it; returns the remaining
 * whole seconds (shown in the ring) and whether it just finished.
 */
export function createCountdown(seconds = COUNTDOWN_SECONDS) {
  let remainingMs = seconds * 1000;
  let finished = false;
  return {
    get remaining() {
      return Math.max(0, Math.ceil(remainingMs / 1000));
    },
    get fraction() {
      return Math.min(1, Math.max(0, 1 - remainingMs / (seconds * 1000)));
    },
    get finished() {
      return finished;
    },
    tick(elapsedMs) {
      if (finished) return false;
      remainingMs -= Math.max(0, elapsedMs);
      if (remainingMs <= 0) {
        finished = true;
        return true;
      }
      return false;
    },
  };
}
