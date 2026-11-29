// Where playback continues when this device comes back to a title another device may have moved on.
// DOM-free, unit-tested; player.js owns the session, the timers and the cards.
//
// One rule ties it together: a device that is not watching releases its session without a position (session.js
// positionMoved: a DELETE writes only a playhead that moved since its last stored report), so its stale playhead never
// lands on top of another device's newer progress. That release happens when
//   - another device takes over while this one is paused (takenOver: a userState.changed for the playing title that is
//     not this device's own write),
//   - the player sat paused for IDLE_PAUSED_MS, or hidden while paused for IDLE_HIDDEN_MS (createIdleRelease),
//   - the window comes back after WAKE_HIDDEN_MS hidden while paused and the title moved on meanwhile.
// When the viewer comes back (Play after a release, the "stopped from another device" card, a lapsed lease),
// resumePoint() compares this device's playhead with what the server stored and offers the newer position.

/** A stored position this far from this device's playhead was made elsewhere. */
export const ELSEWHERE_SECONDS = 10;
/** A stored position this close to one this device saved is its own write (StoreOffset, rounding). */
export const OWN_SLACK_SECONDS = 2;
/** A paused player releases its session after this long… */
export const IDLE_PAUSED_MS = 20 * 60_000;
/** …or after this long hidden while paused. */
export const IDLE_HIDDEN_MS = 10 * 60_000;
/** After this long hidden, a paused player checks whether the title moved on elsewhere. */
export const WAKE_HIDDEN_MS = 60_000;
/** The server's completion rule (PlaybackRules.CompletionFraction), with a few seconds of margin. */
const COMPLETION_FRACTION = 0.9;
const END_MARGIN_SECONDS = 5;

const timeOf = (iso) => {
  const value = Date.parse(iso ?? '');
  return Number.isFinite(value) ? value : null;
};
const finite = (value) => (value === null || value === undefined || value === '' ? NaN : Number(value));

/** Whether `position` is where the server would count the title watched (≥ 90 % or the credits), give or take 5 s. */
export function nearEnd(position, durationSeconds, creditsStartSeconds = null) {
  const at = Number(position) || 0;
  const duration = Number(durationSeconds) || 0;
  const credits = Number(creditsStartSeconds) || 0;
  return (duration > 0 && at >= COMPLETION_FRACTION * duration - END_MARGIN_SECONDS) || (credits > 0 && at >= credits - END_MARGIN_SECONDS);
}

/**
 * Where to continue:
 *   local    this device's playhead (seconds)
 *   stored   the title's user state as the server has it ({ positionSeconds, completed, lastPlayedAt }) or null
 *   saved    the last position the server stored from this device ({ positionSeconds, at }: at = this device's clock)
 *   since    this device's clock when its session for the title started (when nothing was saved yet)
 *   nearEnd  this device's playhead is where the title counts as watched (a completion is then its own)
 *   writer   who wrote `stored`, when the server named it: 'own' | 'other' | null —
 *            the server's word replaces the position match (another device writing exactly where this one last wrote is
 *            another device's, which the position match alone gets wrong)
 * → { kind: 'local', position }              nothing newer elsewhere: continue here
 *   { kind: 'elsewhere', position, local }   another device played on (later than this device's last write, more
 *                                            than ELSEWHERE_SECONDS away): offer its position
 *   { kind: 'finished', local }              another device finished the title
 * This device's own write is never "elsewhere", whatever the clocks say (its stored position is one it saved).
 */
export function resumePoint({ local, stored = null, saved = null, since = null, nearEnd: atEnd = false, writer = null } = {}) {
  const here = { kind: 'local', position: local };
  if (!stored) return here;
  const position = finite(stored.positionSeconds);
  const own = writer ? writer === 'own'
    : saved && Number.isFinite(position) && Math.abs(position - Number(saved.positionSeconds)) < OWN_SLACK_SECONDS;
  if (own && !stored.completed) return here;
  const at = timeOf(stored.lastPlayedAt);
  const after = saved?.at ?? since;
  if (at === null || (Number.isFinite(after) && at <= after)) return here;
  if (stored.completed) return atEnd ? here : { kind: 'finished', local };
  if (!Number.isFinite(position) || Math.abs(position - local) <= ELSEWHERE_SECONDS) return here;
  return { kind: 'elsewhere', position, local };
}

/**
 * Whether a user-state change for the playing title, arriving while this device is paused, is another device taking over:
 * a write after this device's session started that is none of its own saves (`own`: positions it saved, StoreOffset
 * aside) and either moves the title more than ELSEWHERE_SECONDS from this device's playhead, or finishes it while this
 * device is not at its end.
 */
export function takenOver({ stored = null, local = 0, own = [], since = null, nearEnd: atEnd = false } = {}) {
  if (!stored) return false;
  const at = timeOf(stored.lastPlayedAt);
  if (at === null || (Number.isFinite(since) && at <= since)) return false;
  if (stored.completed) return !atEnd;
  const position = finite(stored.positionSeconds);
  if (!Number.isFinite(position)) return false;
  if (own.some((mine) => Math.abs(position - Number(mine)) < OWN_SLACK_SECONDS)) return false;
  return Math.abs(position - local) > ELSEWHERE_SECONDS;
}

/**
 * The paused-idle release: paused for IDLE_PAUSED_MS, or hidden while paused for IDLE_HIDDEN_MS (counted from
 * whichever came last). The player tells it what happens and arms one timer for dueIn().
 */
export function createIdleRelease({ now = () => Date.now(), pausedMs = IDLE_PAUSED_MS, hiddenMs = IDLE_HIDDEN_MS } = {}) {
  let pausedAt = null;
  let hiddenAt = null;
  return {
    paused(at = now()) {
      pausedAt ??= at;
    },
    playing() {
      pausedAt = null;
    },
    hidden(at = now()) {
      hiddenAt ??= at;
    },
    visible() {
      hiddenAt = null;
    },
    reset() {
      pausedAt = null;
      hiddenAt = null;
    },
    get armed() {
      return pausedAt !== null;
    },
    /** Milliseconds until the release is due (0: due now), or null while playing. */
    dueIn(at = now()) {
      if (pausedAt === null) return null;
      const byPause = pausedAt + pausedMs - at;
      const byHidden = hiddenAt !== null ? Math.max(hiddenAt, pausedAt) + hiddenMs - at : Infinity;
      return Math.max(0, Math.min(byPause, byHidden));
    },
  };
}
