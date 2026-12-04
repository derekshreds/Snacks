// IntentClock: paces the Home stage by how long the same title has been
// current. Every change of `current` bumps a generation and, in the same call, cancels every tier still waiting;
// the beats then fire in order while nothing changes:
//
//   glance    in the change's own frame: tile lift, panel words (or `travel` while moving fast)
//   consider  adaptive dwell: overview + people, evidence fetch, backdrop decode + crossfade, logo
//   settle    siblings deepen, key hints, the living still; with a preview, `warm` fires 800 ms before taste
//   taste     only with a preview: the muted clip fades in, the panel steps back
//
// Travel (moving fast) starts on a key-repeat move or a second move within 250 ms of the previous one, and ends
// when no key is held and nothing moved for 250 ms; while travelling only `travel` fires, and when it ends there is
// exactly one `travel-end` then one consider. The core is DOM-free (tests/renderer/intent-clock.test.mjs): time
// comes from `now()` and the adapter calls `tick()` when `wake(at)` asks (one timer, never a pile of timeouts).
//
//   const clock = createIntentClock({ now, wake: (at) => …, onBeat: (beat, info) => … });
//   clock.change({ id, source: 'key'|'pointer'|'restore'|'program', landing, preview, tv })
//   clock.keyDown() / clock.keyUp()                 clock.poke() (pointer moved over the subject: Taste restarts)
//   clock.freeze(reason) / clock.thaw(reason)     hidden window, blurred window, player open
//   clock.interrupt()                              any input during Taste/Curtain: back to Settle (the stage fades the clip)

export const TRAVEL_GAP_MS = 250;

/** Beat timings (ms from the change). Consider is adaptive: [min, max]. */
export const TIMINGS = Object.freeze({
  desktop: { consider: [220, 600], settle: 1200, taste: 2500, tasteLanding: 4000 },
  tv: { consider: [300, 700], settle: 1500, taste: 3000, tasteLanding: 4500 },
  pointer: { consider: [120, 120], settle: 1000, taste: 1500, tasteLanding: 1500 },
});
const WARM_LEAD_MS = 800;

const median = (values) => {
  const sorted = [...values].sort((a, b) => a - b);
  const mid = sorted.length >> 1;
  return sorted.length % 2 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
};

/**
 * Consider dwell: clamp(min, 1.3 × median of the last 3 inter-move intervals, max). Intervals at or past the
 * maximum are pauses, not a rhythm, and don't count (single steps 600 ms apart → the minimum).
 */
export function considerDelay(intervals, [min, max] = TIMINGS.desktop.consider) {
  const rhythm = (intervals ?? []).slice(-3).filter((value) => value > 0 && value < max);
  if (!rhythm.length) return min;
  return Math.round(Math.min(max, Math.max(min, 1.3 * median(rhythm))));
}

export function createIntentClock({ now = () => globalThis.performance?.now?.() ?? Date.now(), wake = () => {}, onBeat = () => {} } = {}) {
  let generation = 0;
  let subject = null; // { id, source, landing, preview, tv, changedAt }
  let state = 'idle';
  let travelling = false;
  let keyHeld = false;
  let keyUpAt = -Infinity;
  let lastMoveAt = -Infinity;
  const intervals = [];
  let due = []; // [{ beat, at }] for the current generation, ascending
  const frozen = new Set();
  let frozenAt = 0;
  let nextWake = Infinity;

  const timings = () => (subject?.source === 'pointer' ? TIMINGS.pointer : subject?.tv ? TIMINGS.tv : TIMINGS.desktop);
  const info = (beat) => ({ beat, gen: generation, id: subject?.id ?? null, source: subject?.source ?? null, landing: Boolean(subject?.landing), state });

  function emit(beat) {
    if (beat !== 'warm' && beat !== 'travel-end') state = beat;
    try {
      onBeat(beat, info(beat));
    } catch (error) {
      globalThis.reportError?.(error);
    }
  }

  function requestWake() {
    if (frozen.size) return;
    const candidates = due.map((entry) => entry.at);
    if (travelling) candidates.push(Math.max(lastMoveAt, keyHeld ? Infinity : keyUpAt) + TRAVEL_GAP_MS);
    const at = Math.min(...candidates, Infinity);
    if (at !== nextWake) {
      nextWake = at;
      if (Number.isFinite(at)) wake(at);
    }
  }

  /** Beats after Glance for the current subject, anchored at `from` (the change, or key-up / travel end). */
  function plan(from) {
    const t = timings();
    const consider = from + considerDelay(intervals, t.consider);
    const settle = Math.max(consider, (subject?.changedAt ?? from) + t.settle);
    const list = [{ beat: 'consider', at: consider }, { beat: 'settle', at: settle }];
    if (subject?.preview) {
      const taste = Math.max(settle, (subject.changedAt ?? from) + (subject.landing ? t.tasteLanding : t.taste));
      list.push({ beat: 'warm', at: Math.max(settle, taste - WARM_LEAD_MS) }, { beat: 'taste', at: taste });
    }
    due = list.sort((a, b) => a.at - b.at);
  }

  // Counted from key-up when held: while the key is down the beats are planned from the move and planned again
  // from the release (keyUp).
  const anchor = () => (keyHeld ? lastMoveAt : Math.max(lastMoveAt, keyUpAt));

  const clock = {
    /** The current title changed. Returns the new generation. Glance (or travel) fires synchronously. */
    change({ id = null, source = 'key', landing = false, preview = false, tv = false, repeat = false } = {}) {
      const t = now();
      const interval = t - lastMoveAt;
      if (Number.isFinite(interval)) {
        intervals.push(interval);
        if (intervals.length > 6) intervals.shift();
      }
      const fast = source === 'key' && (repeat || interval < TRAVEL_GAP_MS);
      lastMoveAt = t;
      generation += 1;
      subject = { id, source, landing, preview, tv, changedAt: t };
      due = [];
      if (fast) {
        travelling = true;
        emit('travel');
      } else {
        travelling = false;
        emit('glance');
        // A key still held: the dwell is counted from its release (keyUp plans the beats).
        if (source === 'key' && keyHeld) due = [];
        else plan(source === 'key' ? anchor() : t);
      }
      requestWake();
      return generation;
    },

    /** An arrow went down (before its move commits). */
    keyDown() {
      keyHeld = true;
    },

    keyUp() {
      keyHeld = false;
      keyUpAt = now();
      // A single press: the dwell counts from the release (the beats were planned from the keydown).
      if (!travelling && subject?.source === 'key' && state === 'glance') {
        plan(Math.max(lastMoveAt, keyUpAt));
        nextWake = Infinity;
      }
      requestWake();
    },

    /**
     * The pointer moved over the subject (not a new subject): before its preview, the wait for a still pointer starts
     * again; once the preview plays, it plays on (a hand on the mouse is never still: a small move over the title must not
     * stop it — another tile, the top bar, a click, the wheel or leaving the window does, home.js).
     */
    poke() {
      if (!subject || subject.source !== 'pointer' || !subject.preview) return;
      if (state === 'taste' || state === 'curtain') return;
      const t = now();
      const taste = t + TIMINGS.pointer.taste;
      due = due.filter((entry) => entry.beat !== 'taste' && entry.beat !== 'warm');
      due.push({ beat: 'warm', at: Math.max(t, taste - WARM_LEAD_MS) }, { beat: 'taste', at: taste });
      due.sort((a, b) => a.at - b.at);
      nextWake = Infinity;
      requestWake();
    },

    /** Any input while the preview runs: the stage stops it; the clock returns to Settle (no replay this visit). */
    interrupt() {
      if (state !== 'taste' && state !== 'curtain') return false;
      due = due.filter((entry) => entry.beat !== 'taste' && entry.beat !== 'warm');
      emit('interrupt');
      state = 'settle';
      return true;
    },

    /** The preview ended (or 30 s): back to the still. */
    curtain() {
      if (state !== 'taste') return;
      emit('curtain');
      state = 'settle';
    },

    freeze(reason) {
      if (!frozen.size) frozenAt = now();
      frozen.add(reason);
    },

    thaw(reason) {
      if (!frozen.delete(reason) || frozen.size) return;
      const shift = now() - frozenAt;
      due = due.map((entry) => ({ ...entry, at: entry.at + shift }));
      nextWake = Infinity;
      requestWake();
    },

    /** Fires every beat that is due (the adapter calls this when `wake` asked, inside a frame). */
    tick() {
      nextWake = Infinity;
      if (frozen.size) return;
      const t = now();
      if (travelling && !keyHeld && t - Math.max(lastMoveAt, keyUpAt) >= TRAVEL_GAP_MS) {
        travelling = false;
        state = 'glance';
        emit('travel-end');
        plan(Math.max(lastMoveAt, keyUpAt));
        // Never earlier than the travel end itself.
        due = due.map((entry) => ({ ...entry, at: Math.max(entry.at, t) }));
      }
      while (!travelling && due.length && due[0].at <= t + 1) emit(due.shift().beat);
      requestWake();
    },

    get generation() {
      return generation;
    },
    get state() {
      return state;
    },
    get travelling() {
      return travelling;
    },
    /** True when the last change came inside a rhythm of moves (an interval shorter than the Consider maximum):
     *  a decoded picture still waits for Consider then, so a tapper sees no picture swaps until it pauses. */
    get inRhythm() {
      const last = intervals[intervals.length - 1];
      return Number.isFinite(last) && last < timings().consider[1];
    },
    get subject() {
      return subject;
    },
    get frozen() {
      return frozen.size > 0;
    },
    /** For tests and the harness: the pending beats. */
    get pending() {
      return due.map((entry) => ({ ...entry }));
    },
  };
  return clock;
}
