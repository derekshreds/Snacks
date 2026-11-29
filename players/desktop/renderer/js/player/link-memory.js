// Auto's first rung on a link known to be slow. DOM-free, unit-tested; engine.js asks it
// at each load, player.js says which Snacks server the reading belongs to.
//
// Auto starts on the Original when this device decodes it (engine.js chooseStartLevel) — right on a fast link (first frame
// ~1 s), wrong on a slow one: on ~1 Mb/s the first 1080 fragment took 10.5 s, a 5.1 s stall followed, and 480p reached the
// screen at ~20.7 s (measured climb runs). The engine's own reading of the link — the bytes-weighted first
// byte → last byte throughput of the last main fragments (stall-model.js createThroughputWindow) — is noted after every main
// fragment, per server, and the next load on that server reads it back:
//   - where: in this renderer's memory, per server address (the session's `server.url`, as #askServerFeatures keys it). Not
//     the shell's device prefs: electron/prefs.cjs accepts only the device keys it validates (volume, muted, tvMode, …), and
//     a reading taken before a restart may belong to another network (a laptop moved from Wi-Fi to Ethernet); a relaunch
//     therefore starts on the Original again, as before. Nothing secret is kept (an address and a number).
//   - recent: LINK_FRESH_MS (10 min) — the next title on the same link (the next episode, a title picked from Home) is the
//     common case; past that the place or the network may have changed. A stale low reading would cost one low first rung
//     that ABR climbs out of within seconds; no reading keeps today's start.
//   - trusted: a reading spanning less than READING_MIN_MS of transfer is not used (fragments that arrive in a few ms on a
//     fast link measure the request's latency, not the link: four 60 kB fragments at 20 ms each would read 25 Mb/s); every
//     reading still replaces the last one, so a link that got faster stops seeding at once.
//   - the safety factor: a rung is carried when its bitrate is at most CAP_SHARE (0.8) of the reading — the share the
//     slow-link cap asks the server for (stall-model.js stallCap), so a seeded start and a cap agree.
// A reading that carries no rung below the start: the lowest rung when it is at most LOWEST_SHARE of the start's bitrate (the
// picture soonest). A fast reading, no reading, a locked rung or a start the reading carries: the start as chosen (the Original on a fast
// link — the fast-link start and its picture are unchanged). The ABR's first estimate is the reading too (engine.js sets
// hls.bandwidthEstimate), so its second fragment does not climb straight back to the rung the link cannot carry.
// Every Auto load's first main fragment is watched (slowStartLevel below) — with no trusted reading the start is as
// chosen, and a seeded start or one a fresh reading carries is watched too (the reading can be stale on a link that degraded since;
// engine.js applies the rule to every one of them). After a second of its bytes their rate is a reading taken then, and a
// fragment that would take more than SLOW_START_MIN_MS (3 s) AND longer than the seeded rung's fetch (RUNG_START_MS + its share of
// the bytes) to finish is left for that rung (engine.js #slowStartCheck); never a rung being prepared, at most once per load.

import { CAP_SHARE } from './stall-model.js';

/** A reading older than this is not used (ms). */
export const LINK_FRESH_MS = 600_000;
/** A reading spanning less transfer time than this measured latency, not the link (ms). */
export const READING_MIN_MS = 1000;
/** When the reading carries no rung, the lowest is the start only if its bitrate is at most this share of the chosen start's —
 *  the picture materially sooner (Kilo Scope: 1.84 / 3.3 Mb/s = 0.56, first frame ≈ 3.4 s vs 12.8 s). A rung barely cheaper gains
 *  almost nothing and starts with no cushion (a live ladder with 480p at 2.56 and the Original at 2.78 Mb/s = 0.92: its ring
 *  stuttered every ~4 s): the start is kept there. */
export const LOWEST_SHARE = 0.75;

/** Readings per server: note(server, { bps, spanMs }) after each main fragment; recall(server) → the fresh one, or null. */
export function createLinkMemory({ now = () => Date.now(), freshMs = LINK_FRESH_MS } = {}) {
  const readings = new Map();
  return {
    note(server, reading) {
      const bps = Number(reading?.bps);
      if (!server || !(bps > 0)) return;
      readings.set(server, { bps, spanMs: Math.max(0, Number(reading?.spanMs) || 0), at: now() });
    },
    recall(server) {
      const reading = server ? readings.get(server) : null;
      if (!reading) return null;
      if (now() - reading.at > freshMs) {
        readings.delete(server);
        return null;
      }
      return { bps: reading.bps, spanMs: reading.spanMs };
    },
    forget() {
      readings.clear();
    },
  };
}

/** This renderer's readings (one per Snacks server). */
export const linkMemory = createLinkMemory();

/** Whether a rung of `bitrate` (bit/s) is carried by a link reading `bps` (CAP_SHARE of it). */
export function carries(bps, bitrate) {
  return Number(bitrate) > 0 && Number(bitrate) <= CAP_SHARE * Number(bps);
}

/**
 * Auto's first level: `start` (chooseStartLevel's choice) unless a trusted `reading` ({ bps, spanMs }, READING_MIN_MS) says
 * the link cannot carry it — then the highest rung below it the reading carries, and when it carries none of them, the LOWEST
 * rung below it when that is materially cheaper (LOWEST_SHARE): the picture soonest (on Kilo Scope at 0.96 Mb/s a 358p
 * fragment took 3.3 s and played with 0 stall, while the Original's first took 12.6 s, a first frame at 12.8 s). A lowest
 * rung barely cheaper than the start (2.56 of 2.78 Mb/s on a live ladder, whose ring stuttered every ~4 s) is not worth it:
 * that ladder keeps its start (LOWEST_SHARE).
 * `qualities`: the engine's [{ level, bitrate }]. Never above `start`.
 */
export function seededStartLevel(qualities, start, reading) {
  const bps = Number(reading?.bps);
  if (!(bps > 0) || !(Number(reading?.spanMs) >= READING_MIN_MS)) return start;
  const chosen = qualities.find((quality) => quality.level === start);
  const need = Number(chosen?.bitrate) || 0;
  if (!(need > 0) || carries(bps, need)) return start;
  const below = qualities.filter((quality) => Number(quality.bitrate) > 0 && Number(quality.bitrate) < need)
    .sort((a, b) => Number(b.bitrate) - Number(a.bitrate));
  if (!below.length) return start;
  const fits = below.find((quality) => carries(bps, quality.bitrate));
  if (fits) return fits.level;
  const lowest = below[below.length - 1];
  return Number(lowest.bitrate) <= LOWEST_SHARE * need ? lowest.level : start;
}

/** A start fragment due within this long at its measured rate is kept, whatever a lower rung would cost (ms). */
export const SLOW_START_MIN_MS = 3000;
/** What leaving a fragment costs before the lower rung's bytes flow: a new request, and its encode starting on the server (ms). */
export const RUNG_START_MS = 1000;

/**
 * The start with NO trusted reading (a first play, a stale or relaunched reading, or one of latency starts on the Original,
 * whose first fragment took ~12.6 s at ~1 Mb/s, a first frame at 12.8 s). The engine looks at the load's first main fragment once a second (engine.js
 * #checkMainWait) and asks this: `load` = { bytes, total, receivingMs, duration } of the fragment in flight on `level`. Once its
 * bytes have arrived for READING_MIN_MS (the trust rule of a reading), their rate is a reading taken now: the rung it seeds
 * (seededStartLevel — the same rule, 0.8× and LOWEST_SHARE included) is the answer when finishing this fragment would take both
 * longer than SLOW_START_MIN_MS and longer than fetching that rung's fragment from scratch (RUNG_START_MS + the same span's bytes
 * on that rung — this fragment's size × the bitrate share, Content-Length when known, else bitrate × duration). Otherwise `level`.
 * A fast link never gets here: its fragment is in before a second of bytes (its first frame comes in ~0.4 s).
 */
export function slowStartLevel(qualities, level, load) {
  const ms = Number(load?.receivingMs);
  const bytes = Number(load?.bytes) || 0;
  if (!(ms >= READING_MIN_MS) || !(bytes > 0)) return level;
  const bps = (bytes * 8 * 1000) / ms;
  const target = seededStartLevel(qualities, level, { bps, spanMs: ms });
  if (target === level) return level;
  const need = Number(qualities.find((quality) => quality.level === level)?.bitrate) || 0;
  const lower = Number(qualities.find((quality) => quality.level === target)?.bitrate) || 0;
  if (!(need > 0) || !(lower > 0)) return level;
  const declared = Number(load?.duration) > 0 ? (need * Number(load.duration)) / 8 : 0;
  const total = Math.max(bytes, Number(load?.total) > 0 ? Number(load.total) : declared);
  const remainingMs = ((total - bytes) * 8 * 1000) / bps;
  const rungMs = RUNG_START_MS + ((total * (lower / need)) * 8 * 1000) / bps;
  return remainingMs > SLOW_START_MIN_MS && remainingMs > rungMs ? target : level;
}
