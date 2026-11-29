// ABR up-switch assist: Auto climbs back promptly once the network recovers, without flapping.
// DOM-free, unit-tested; engine.js feeds it from the custom hls.js ABR controller.
//
// Why: hls.js estimates bandwidth with two EWMAs weighted by download *time* (half-lives 3 s and 9 s of
// downloading) and takes their minimum. With a full buffer, on-demand fragments load one per segment
// duration and arrive in a fraction of a second each, so the slow average gains a few hundred ms of
// weight per segment: after a 2.5 → 16 Mb/s release it took ~420 s to return to the Original (measured).
//
// The assist never lowers hls.js's estimate and never delays a down-switch. It only lets the estimate
// rise sooner, when the evidence is consistent (and it changes only hls.js's *up* factor, never the factor
// hls.js applies to staying on a level, so it never keeps a rung the link can't carry):
//   - it keeps the throughput (first → last byte) of the last `samples` main fragments big enough to
//     measure, and their minimum is the evidence (one slow fragment vetoes it at once);
//   - it engages only with a healthy buffer (≥ engageBufferSeconds ahead), all samples recent, no
//     down-switch in the last `hold` ms, and the evidence clearly above hls.js's own estimate;
//   - while engaged the ABR sees max(hls.js estimate, evidence) — hls.js's up factor (0.7) and its
//     down factor (0.95) still apply — until hls.js catches up, the buffer runs low, or a down-switch;
//   - with a deep buffer (≥ deepBufferSeconds ahead) the up factor hls.js uses is 0.8 instead of 0.7
//     (upFactor(): Shaka upgrades at 0.85, ExoPlayer at 0.7; engine.js writes it to hls.config, which hls.js
//     reads on every decision): a minute of buffer absorbs any shortfall long before it ends (it ends as the
//     buffer falls below that depth). The estimate itself is never scaled, so hls.js's 0.95 for staying on a
//     level still compares with what was measured (scaling it let a rung stay at 1.09× the link);
//   - a down-switch within `probationMs` of an up-switch the assist caused doubles `hold` (to ≤ 10 min),
//     so a link that can't carry the higher rung is tried less and less often.
//
// Up-switch flush (createUpFlush): hls.js switches level for the *next* fragment it loads, so
// after a recovery the ~60–90 s already buffered at the lower rung plays out first (the Original was fetched 13 s
// after the release but on screen 134 s after it). When Auto climbs with ≥ minAheadSeconds of the lower rung ahead,
// the engine moves the switch point forward once (hls.nextLevel = -1: Auto stays on, the forward buffer past the next
// fragment is dropped and refetched at the new level), so the picture improves within about 10–20 s. Never within
// afterDownMs of a down-switch, and after a down-switch never again within minGapMs of the last flush (no flapping);
// a chain of up-switches (480 → 720 → Original) may each flush.

export const CLIMB_DEFAULTS = Object.freeze({
  samples: 3, // fragments that must agree
  minBytes: 200_000, // smaller fragments measure TCP bursts, not the link
  maxAgeMs: 90_000, // older samples no longer describe the link
  engageBufferSeconds: 20, // buffer ahead needed to engage
  releaseBufferSeconds: 8, // engaged until the buffer falls below this
  deepBufferSeconds: 40, // from here the evidence is trusted a little more
  deepBoost: 0.8 / 0.7, // hls.js's up factor 0.7 → 0.8 with a deep buffer (upFactor)
  margin: 1.25, // evidence must exceed hls.js's estimate by this factor to engage
  holdMs: 20_000, // no assist this soon after a down-switch
  maxHoldMs: 600_000,
  probationMs: 60_000, // a down-switch this soon after an assisted up-switch backs the assist off
});

export function createClimbAssist({ now = () => Date.now(), ...options } = {}) {
  const o = { ...CLIMB_DEFAULTS, ...options };
  let recent = []; // [{ bps, at }]
  let engaged = false;
  let hold = o.holdMs;
  let lastDownAt = -Infinity;
  let assistedUpAt = -Infinity;
  let levelBitrate = null;

  /** The minimum throughput of the last `samples` recent fragments (b/s), or null without enough of them. */
  function evidence(at = now()) {
    const fresh = recent.filter((entry) => at - entry.at <= o.maxAgeMs);
    if (fresh.length < o.samples) return null;
    return Math.min(...fresh.slice(-o.samples).map((entry) => entry.bps));
  }

  return {
    get engaged() {
      return engaged;
    },
    get holdMs() {
      return hold;
    },
    evidence,

    /** One main-level fragment: `bytes` received between its first and last byte, `ms` apart. */
    sample({ bytes, ms }) {
      if (!(bytes >= o.minBytes) || !(ms > 0)) return;
      recent.push({ bps: (bytes * 8000) / ms, at: now() });
      if (recent.length > o.samples) recent = recent.slice(-o.samples);
    },

    /** The level being loaded changed to one of `bitrate` b/s (hls.js LEVEL_SWITCHING). */
    levelSwitched(bitrate) {
      const at = now();
      const next = Number(bitrate) || 0;
      if (levelBitrate !== null && next < levelBitrate) {
        lastDownAt = at;
        engaged = false;
        if (at - assistedUpAt <= o.probationMs) hold = Math.min(hold * 2, o.maxHoldMs);
      } else if (levelBitrate !== null && next > levelBitrate && engaged) {
        assistedUpAt = at;
      }
      levelBitrate = next;
    },

    /**
     * The estimate the ABR should use: hls.js's own `base`, or the evidence when the assist is engaged.
     * bufferAhead: seconds buffered ahead of the playhead (the ABR's starvation delay).
     */
    estimate(base, { bufferAhead = 0 } = {}) {
      const at = now();
      const floor = evidence(at);
      const own = Number(base) || 0;
      if (floor === null || floor <= own) {
        engaged = false; // hls.js has caught up (or the evidence fell): its estimate rules again
        return own;
      }
      if (engaged && bufferAhead < o.releaseBufferSeconds) engaged = false;
      if (!engaged && bufferAhead >= o.engageBufferSeconds && at - lastDownAt >= hold && floor >= own * o.margin) engaged = true;
      if (!engaged) return own;
      return floor;
    },

    /** hls.js's up factor for this decision: `base` (0.7), or base × deepBoost while engaged with a deep buffer. */
    upFactor(base = 0.7, { bufferAhead = 0 } = {}) {
      return engaged && bufferAhead >= o.deepBufferSeconds ? base * o.deepBoost : base;
    },

    /** Forget everything (a new session or engine load). */
    reset() {
      recent = [];
      engaged = false;
      hold = o.holdMs;
      lastDownAt = -Infinity;
      assistedUpAt = -Infinity;
      levelBitrate = null;
    },
  };
}

export const FLUSH_DEFAULTS = Object.freeze({
  minAheadSeconds: 30, // only worth it with this much of the lower rung ahead
  minGapMs: 60_000, // after a down-switch, no new flush this soon after the last one
  afterDownMs: 20_000, // never this soon after a down-switch (the climb assist's own hold)
});

/**
 * The up-switch flush decision (see the header). levelSwitched(bitrate, { auto, bufferAhead }) is called for every
 * level hls.js starts loading; it returns true when the engine should move the switch point forward now.
 */
export function createUpFlush({ now = () => Date.now(), ...options } = {}) {
  const o = { ...FLUSH_DEFAULTS, ...options };
  let bitrate = null;
  let lastFlushAt = -Infinity;
  let lastDownAt = -Infinity;
  return {
    levelSwitched(next, { auto = true, bufferAhead = 0 } = {}) {
      const at = now();
      const value = Number(next) || 0;
      const previous = bitrate;
      bitrate = value;
      if (previous === null || value === previous) return false;
      if (value < previous) {
        lastDownAt = at;
        return false;
      }
      if (!auto || bufferAhead < o.minAheadSeconds || at - lastDownAt < o.afterDownMs) return false;
      const downSinceFlush = lastDownAt > lastFlushAt;
      if (downSinceFlush && at - lastFlushAt < o.minGapMs) return false;
      lastFlushAt = at;
      return true;
    },
    reset() {
      bitrate = null;
      lastFlushAt = -Infinity;
      lastDownAt = -Infinity;
    },
  };
}

/**
 * Runs `decide` (hls.js's findBestLevel) as if every level were of `codecSet` — the level being played — then restores
 * each level's own codecSet. hls.js 1.7 lets Auto choose only levels of the current level's codec family: on a
 * Snacks ladder the top rung may be HEVC (the Original, or the 1080 rung when the device decodes HEVC) above H.264
 * rungs, so after any down-switch to H.264 Auto never climbed back to the top (measured: 480 → 720, never the HEVC
 * 1080, over 140 s on a free LAN). Chromium switches codecs within one SourceBuffer, as manual picks already do; video
 * range (HDR/SDR) and frame rate still rule as hls.js decides them.
 */
export function acrossCodecFamilies(levels, codecSet, decide) {
  if (!Array.isArray(levels) || !codecSet) return decide();
  const own = levels.map((level) => level?.codecSet);
  if (own.every((value) => value === codecSet || value === undefined)) return decide();
  levels.forEach((level) => {
    if (level?.codecSet) level.codecSet = codecSet;
  });
  try {
    return decide();
  } finally {
    levels.forEach((level, index) => {
      if (level && own[index] !== undefined) level.codecSet = own[index];
    });
  }
}
