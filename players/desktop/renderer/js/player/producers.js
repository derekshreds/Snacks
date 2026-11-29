// Which producer made the picture on screen (for the stats overlay). DOM-free, unit-tested.
//
// On a Snacks cluster a transcoded rung may be written by several producers (a node's VideoToolbox, another node's
// x264, …): its media playlist then names a per-segment init (`#EXT-X-MAP:URI="init/{n}.mp4"`),
// and every producer's init has its own bytes. The player API names the cluster's nodes only as a list
// (`transcode.nodes`, opaque labels, eligible at create/PATCH) — never which node made a given segment — so this log
// tells producers apart by their init: the same bytes = the same producer. Producers are lettered A, B, C… in the
// order this session first showed them, per rung (another rung is another encode, so its letters start again).
// On a current server a segment and `init/{n}.mp4` name their producer in `X-Snacks-Producer` (`local` or an opaque
// `node-…` label, as in `transcode.nodes`; fragment-loader.js reads it): a segment that came with one is that producer
// (`name`), lettered all the same; the init bytes stay the identity of segments without it (an older server, a segment
// the master found in its cache after a restart).
//
//   const log = createProducerLog();
//   log.appended({ sn, start, duration, level, init, producer })   // init = the init bytes or a key; producer = the
//                                                                  //   X-Snacks-Producer label or null
//   log.at(currentTime) → { letter, name?, count, since, level, others: [{ letter, name?, lastSeen }] } | null
//   log.remap(map)                                                 // a rung left the ladder: levels follow map(old) → new
//   log.reset()                                            // a new load (seek far, rung switch keep it; a new session resets)

const MAX_RANGES = 2000;

/** FNV-1a over the bytes: a cheap identity for an init of ~1 KB (collisions are harmless here). */
export function initKey(bytes) {
  if (typeof bytes === 'string') return bytes;
  if (!bytes || typeof bytes.length !== 'number') return null;
  let hash = 0x811c9dc5;
  for (let i = 0; i < bytes.length; i += 1) {
    hash ^= bytes[i];
    hash = Math.imul(hash, 0x01000193) >>> 0;
  }
  return `${bytes.length.toString(16)}-${hash.toString(16).padStart(8, '0')}`;
}

const letterOf = (index) => (index < 26 ? String.fromCharCode(65 + index) : `#${index + 1}`);

export function createProducerLog() {
  // level → Map(identity → index), in first-seen order; identity = 'p:' + the producer's name, else the init key.
  let producers = new Map();
  // level → Map(index → name) for producers that named themselves.
  let names = new Map();
  // Appended main segments: { start, end, level, index }, newest last (a seek may append out of order).
  let ranges = [];

  function indexFor(level, key) {
    let known = producers.get(level);
    if (!known) producers.set(level, (known = new Map()));
    if (!known.has(key)) known.set(key, known.size);
    return known.get(key);
  }

  return {
    /** A main (video) segment is being appended with its init. */
    appended({ sn, start, duration, level = 0, init, producer = null }) {
      const name = typeof producer === 'string' && producer ? producer : null;
      const key = name ? `p:${name}` : initKey(init);
      if (key === null || !Number.isFinite(start) || !Number.isFinite(duration) || duration <= 0) return;
      const index = indexFor(level, key);
      if (name) {
        if (!names.has(level)) names.set(level, new Map());
        names.get(level).set(index, name);
      }
      const end = start + duration;
      // A segment appended again (a seek back, a re-fetch) replaces its own range.
      ranges = ranges.filter((range) => range.end <= start + 0.001 || range.start >= end - 0.001);
      ranges.push({ sn, start, end, level, index });
      if (ranges.length > MAX_RANGES) ranges = ranges.slice(-MAX_RANGES);
    },

    /**
     * The producer of the segment playing at `time`: its letter, how many producers this rung has shown, and since when
     * (the start of the run of adjacent segments from the same producer); `others`: the rung's other producers with the
     * end of the last segment they made (a producer that stopped — a node lost — shows how long ago). Null when no
     * appended segment covers `time`.
     */
    at(time) {
      if (!Number.isFinite(time)) return null;
      const range = ranges.findLast((candidate) => candidate.start <= time + 0.001 && candidate.end > time);
      if (!range) return null;
      let since = range.start;
      for (;;) {
        const before = ranges.findLast((candidate) => candidate.level === range.level && Math.abs(candidate.end - since) < 0.05);
        if (!before || before.index !== range.index) break;
        since = before.start;
      }
      const last = new Map();
      for (const candidate of ranges) {
        if (candidate.level !== range.level || candidate.index === range.index) continue;
        if (!last.has(candidate.index) || candidate.end > last.get(candidate.index)) last.set(candidate.index, candidate.end);
      }
      const named = names.get(range.level);
      // `name` only for a producer that named itself (X-Snacks-Producer).
      const withName = (entry, index) => (named?.has(index) ? { ...entry, name: named.get(index) } : entry);
      const others = [...last].sort((a, b) => a[0] - b[0]).map(([index, lastSeen]) => withName({ letter: letterOf(index), lastSeen }, index));
      return withName({ letter: letterOf(range.index), count: producers.get(range.level)?.size ?? 1, since, level: range.level, others }, range.index);
    },

    /** A rung left the ladder (engine.js, no_encoder): every level follows `map(old)` → new; -1 drops it. */
    remap(map) {
      const move = (source) => new Map([...source].map(([level, value]) => [map(level), value]).filter(([level]) => level >= 0));
      producers = move(producers);
      names = move(names);
      ranges = ranges.map((range) => ({ ...range, level: map(range.level) })).filter((range) => range.level >= 0);
    },

    /** Producers seen on a rung (for tests and stats). */
    count(level) {
      return producers.get(level)?.size ?? 0;
    },

    reset() {
      producers = new Map();
      names = new Map();
      ranges = [];
    },
  };
}
