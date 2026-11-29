// A link slower than a single-variant video. DOM-free, unit-tested; player.js feeds it the
// picture's waits and the measured throughput, and owns the PATCH, the toast and the quality menu's lock row.
//
// HDR10 passthrough (the Original listed alone) and Direct Play have one variant: hls.js has no lower rung to step to and
// recovery.js never acts on a slow link (slow loads are not errors). When the picture keeps waiting for the network —
// waits not caused by a start, a seek, a fresh 503 or a 502/504; at least STALL_WAITS such waits, or STALL_WAIT_MS of
// waiting, within STALL_WINDOW_MS — and the measured throughput is below SLOW_MARGIN × the variant's bitrate, the player
// asks the server once per title for a bitrate cap: PATCH { maxBitrate: stallCap(throughput), positionSeconds }. The
// Player API's bitrate cap, not a quality class: the server keeps the Original when the cap is above it, Direct Streams or
// transcodes under it (Direct Play included), and the player could not tell whether a class rung is cheaper (an HDR
// session lists the Original only; its "1080" answer may be an 8 Mb/s rung for a 478 kb/s source).
// Throughput: HLS — the engine's first-byte → last-byte estimate of main fragments (the server's encode wait excluded);
// Direct Play — how fast the buffered end grows per wall-clock second over the slow spell (from a second into its first
// counting wait, the playing between the waits included), × the file's bitrate (createGrowthMeter).

export const STALL_WINDOW_MS = 60_000;
export const STALL_WAITS = 2;
export const STALL_WAIT_MS = 6000;
/** A wait shorter than this is a hiccup, not a stall (it still counts towards STALL_WAIT_MS). */
export const STALL_MIN_WAIT_MS = 1000;
export const SLOW_MARGIN = 1.1;
export const CAP_SHARE = 0.8;
/** The cap never goes below this (a sanity floor; the server makes the rung that fits). */
export const MIN_CAP_BPS = 64_000;

/** A session the player can't step down by itself: Direct Play, or one variant (HDR passthrough). */
export function singleVariant(session) {
  if (!session) return false;
  return session.method === 'directPlay' || (session.variants?.length ?? 0) <= 1;
}

/** Whether `throughput` (bit/s) can't carry a variant of `bitrate` (bit/s). */
export function slowLink({ throughput, bitrate } = {}) {
  const rate = Number(throughput);
  const need = Number(bitrate);
  return Number.isFinite(rate) && rate > 0 && Number.isFinite(need) && need > 0 && rate < SLOW_MARGIN * need;
}

/** The maxBitrate to ask for: CAP_SHARE of the throughput, whole bits. */
export function stallCap(throughput) {
  return Math.max(MIN_CAP_BPS, Math.floor(CAP_SHARE * (Number(throughput) || 0)));
}

/** A main fragment's bytes have been arriving this long before the link is judged by them. */
export const TRICKLE_MIN_MS = 1000;
/** No first byte for this long: the server holds the request (its busy hold, a part it prepares; player.js SERVER_HOLD_MS). */
export const LINK_HOLD_MS = 4000;

/**
 * Whether the picture's wait is the link's: the main fragment in flight (`load`, the
 * engine's mainLoad: { firstByte, receivingMs, waitingMs, bytes, bitrate }) has its first byte — the server answered, its
 * headers are in — and its bytes have been arriving for TRICKLE_MIN_MS at less than SLOW_MARGIN × its rung's bitrate (no
 * bitrate known: arriving at all that long). Before that a wait has no answer yet and stays the server's ("Waiting for your
 * Snacks server"). `was`: the link was the cause at the last look — it stays so between fragments (none in flight) and
 * through the next one's first moments (its first byte within LINK_HOLD_MS, its first TRICKLE_MIN_MS of bytes), so the
 * line does not flip to the server's at every fragment of a slow link.
 */
export function linkBound(load, { was = false } = {}) {
  if (!load) return Boolean(was);
  if (!load.firstByte) return Boolean(was) && load.waitingMs < LINK_HOLD_MS;
  if (!(load.receivingMs >= TRICKLE_MIN_MS)) return Boolean(was);
  const bitrate = Number(load.bitrate);
  if (!(bitrate > 0)) return true;
  return ((Number(load.bytes) || 0) * 8 * 1000) / load.receivingMs < SLOW_MARGIN * bitrate;
}

/**
 * The picture's waits: waitStart({ excused }) when it starts waiting (excused: a start, a seek, a fresh 503 / 502 / 504),
 * excuse(by) when one of those happens during the wait, waitEnd() when it plays again. stalled() says whether the waits
 * in the window add up to a stall. Each wait keeps WHAT excused it first (`by`: 'start' — explained when it began — or the
 * caller's reason: 'busy', 'capacity', 'serverHold', 'seek', 'paused'); the last few that ended are kept for diagnostics
 * (recentWaits, the player's debug view: a test can tell which rule excused a wait, so it does not depend on the
 * machine's load to tell them apart).
 */
export function createStallModel({ now = () => Date.now(), windowMs = STALL_WINDOW_MS, waits: waitsNeeded = STALL_WAITS, waitMs = STALL_WAIT_MS, minWaitMs = STALL_MIN_WAIT_MS } = {}) {
  let waits = []; // { start, end } of waits that count
  let current = null; // { start, excused, by }
  let recent = []; // the last waits that ended: { start, end, excused, by }
  const RECENT = 8;

  const prune = (at) => {
    waits = waits.filter((wait) => at - wait.end < windowMs);
  };

  return {
    waitStart({ excused = false, by = 'start' } = {}) {
      if (current) {
        if (excused && !current.excused) Object.assign(current, { excused: true, by });
        return;
      }
      current = { start: now(), excused, by: excused ? by : null };
    },
    excuse(by = 'other') {
      if (current && !current.excused) Object.assign(current, { excused: true, by });
    },
    waitEnd() {
      if (!current) return;
      const at = now();
      if (!current.excused) waits.push({ start: current.start, end: at });
      recent.push({ start: current.start, end: at, excused: current.excused, by: current.by });
      if (recent.length > RECENT) recent.shift();
      current = null;
      prune(at);
    },
    reset() {
      waits = [];
      current = null;
      recent = [];
    },
    /** The wait going on ({ start, excused, by }), or null. */
    get current() {
      return current ? { ...current } : null;
    },
    /** The last waits that ended, oldest first ({ start, end, excused, by }). */
    recentWaits() {
      return recent.map((wait) => ({ ...wait }));
    },
    get waiting() {
      return Boolean(current);
    },
    /** How long the wait going on has counted (ms), or null when none does (no wait, or an excused one). */
    waitAge(at = now()) {
      return current && !current.excused ? Math.max(0, at - current.start) : null;
    },
    /** { count, ms }: the counting waits within the window, the one going on included (when it counts). */
    tally(at = now()) {
      prune(at);
      const spells = current && !current.excused ? [...waits, { start: current.start, end: at }] : waits;
      let ms = 0;
      let count = 0;
      for (const spell of spells) {
        const length = spell.end - Math.max(spell.start, at - windowMs);
        if (length <= 0) continue;
        ms += length;
        if (spell.end - spell.start >= minWaitMs) count += 1;
      }
      return { count, ms };
    },
    stalled(at = now()) {
      const { count, ms } = this.tally(at);
      return count >= waitsNeeded || ms >= waitMs;
    },
  };
}

/**
 * Direct Play throughput over the slow spell. sample(bufferedEnd, { waitingMs }) on each tick of a wait: the spell starts
 * at the first sample `settleMs` into a counting wait (`waitingMs`: how long the wait going on has counted; null: none),
 * and rate() is the buffered end's growth in media seconds per wall-clock second from there to the last sample — the
 * waits and the playing between them alike — or null under `minSpanMs`. A Direct Play file's buffered end is its received
 * bytes mapped onto the duration, so over the spell it is the link's own rate. Read only inside the waits from their first
 * moment, it read 1.6–1.9 × the link on a busy machine: bytes the receiving side held while the renderer was
 * starved reached the pipeline in a burst as a wait began. The spell starts once a wait has drained that
 * burst, and spans the playing after it, where a later burst only moves bytes in time. reset() after anything that moves
 * or reloads the buffer — a seek, a load or a recovery the player starts, a new session, a new spell — and on the viewer's
 * pause (a paused download stops at the buffer's limit); a buffer that moved backwards starts the spell again.
 */
/** A link reading spans at least this much of the spell: a Direct Play buffer grows in the pipeline's chunks (16 kB is
 *  0.43 s of a 300 kb/s link), so a 1 s reading could be 40 % off; the cap is asked once per title. */
export const SPELL_MIN_MS = 3000;
/** The spell starts this far into a counting wait: what the receiving side held has reached the pipeline by then. */
export const SPELL_SETTLE_MS = 1000;

export function createGrowthMeter({ now = () => Date.now(), minSpanMs = SPELL_MIN_MS, settleMs = SPELL_SETTLE_MS } = {}) {
  let first = null; // { end, at }: the spell's start
  let last = null;
  return {
    sample(bufferedEnd, { waitingMs = null } = {}) {
      if (!Number.isFinite(bufferedEnd)) return;
      if (first && bufferedEnd < last.end) {
        // A flush or a jump back: the spell starts again (here, if this wait has settled).
        first = null;
        last = null;
      }
      if (!first) {
        if (waitingMs !== null && waitingMs >= settleMs) {
          first = { end: bufferedEnd, at: now() };
          last = first;
        }
        return;
      }
      last = { end: bufferedEnd, at: now() };
    },
    reset() {
      first = null;
      last = null;
    },
    get anchored() {
      return Boolean(first);
    },
    rate() {
      if (!first || !last) return null;
      const wall = last.at - first.at;
      if (wall < minSpanMs) return null;
      return ((last.end - first.end) * 1000) / wall;
    },
  };
}

/**
 * Bytes-weighted throughput (bit/s) of the last `size` main fragments (first byte → last byte), or null before the first:
 * what the engine reports for an HLS session's stall check.
 */
export function createThroughputWindow({ size = 4 } = {}) {
  let samples = [];
  return {
    sample({ bytes, ms }) {
      if (!(bytes > 0) || !(ms > 0)) return;
      samples.push({ bytes, ms });
      if (samples.length > size) samples = samples.slice(-size);
    },
    reset() {
      samples = [];
    },
    get count() {
      return samples.length;
    },
    /** The transfer time the estimate spans (ms, first byte → last byte summed): how much of the link it has seen (link-memory.js trusts only a long enough one). */
    get spanMs() {
      return samples.reduce((sum, sample) => sum + sample.ms, 0);
    },
    estimate() {
      if (!samples.length) return null;
      const bytes = samples.reduce((sum, sample) => sum + sample.bytes, 0);
      const ms = samples.reduce((sum, sample) => sum + sample.ms, 0);
      return ms > 0 ? (bytes * 8 * 1000) / ms : null;
    },
  };
}
