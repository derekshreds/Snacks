// Capacity step-down: Auto leaves a rung the server can't make right now. DOM-free, unit-tested;
// engine.js feeds it from hls.js (the retry rule's 503 answers, the main fragment in flight) and its ABR controller.
//
// Why: on a cluster the rungs of one title may need different encoders. The top rung of an HEVC ladder is HEVC 1080,
// which only a VideoToolbox node makes, while a software node (libx264) makes the H.264 720 / 480 rungs. When the
// VideoToolbox node goes, its rung answers `503 capacity` (after the server's ~20 s hold) for as long as no producer can
// make it, and asking again only waits (measured: 36–57 s stalls, no resume while the software node was free). A lower
// rung, preferably of another codec family, usually has a producer. So, in Auto (a locked rung is the viewer's choice
// and is asked again; so is a rung with nothing below it):
//   - a 503 answer for a main video segment or init steps down when less than `answerAheadSeconds` is buffered (asking
//     again cannot answer before ~20 s hold + ≤ 8 s retry delay), or when the same rung answers 503 twice in a row;
//   - a main segment (or its init) still waiting for its first byte after `waitMs` (8 s: a healthy first segment on a
//     node took 1–3 s here, 5–6 s under load) while the picture has less than `starvedSeconds` buffered steps down at
//     once (the in-flight request is dropped): the server noticed its node loss and will answer 503 only at the end of
//     its hold;
//   - the rung it left is out of Auto for `blockMs` (doubling, to `maxBlockMs`, when it fails again within
//     `repeatWindowMs` of its last block): Auto doesn't climb straight back into it, and climbs back (across codec
//     families, climb-model.js) once the block ends and segments flow;
//   - the step goes to the highest lower rung of another codec family when there is one, else the highest lower rung.
//
//   const capacity = createCapacityStepDown();
//   capacity.answer({ level, bufferAhead, auto, canStep }) → true: step down now (a 503 answer)
//   capacity.waiting({ waitingMs, firstByte, bufferAhead, auto, canStep, preparing }) → true: step down now (a long wait;
//                     never while the rung is `preparing` — its wait is the server's decode)
//   capacity.remap(map)   a rung left the ladder (no_encoder): every index follows map(old) → new (-1 = gone)
//   capacity.block(level) → ms   capacity.blocked(level)   capacity.recentlyBlocked(level)   capacity.flowing()
//   pickStepDown(levels, current, { blocked }) → level index | -1

export const STEP_DOWN_DEFAULTS = Object.freeze({
  answerAheadSeconds: 25,
  waitMs: 8_000,
  starvedSeconds: 1,
  blockMs: 60_000,
  maxBlockMs: 600_000,
  repeatWindowMs: 600_000,
});

const FAMILIES = [
  [/^(hvc1|hev1|hevc|dvh1|dvhe)/i, 'hevc'],
  [/^(avc1|avc3|h264)/i, 'avc'],
  [/^av01/i, 'av1'],
  [/^(vp09|vp9)/i, 'vp9'],
];

/** The video codec family of an hls.js level ('hevc' | 'avc' | 'av1' | 'vp9' | the codec string | null). */
export function codecFamily(level) {
  const codec = String(level?.videoCodec || String(level?.codecSet ?? '').split(',')[0] || '').trim();
  if (!codec) return null;
  return FAMILIES.find(([pattern]) => pattern.test(codec))?.[1] ?? codec.toLowerCase();
}

const bitrateOf = (level) => Number(level?.bitrate) || 0;

/**
 * The rung to step down to from `current`: the highest lower rung (by bitrate) of another codec family when there is
 * one — the encoder that can't make this rung may well make that one — else the highest lower rung; never a blocked
 * one. -1 when there is none.
 */
export function pickStepDown(levels, current, { blocked = () => false } = {}) {
  if (!Array.isArray(levels) || !levels[current]) return -1;
  const from = levels[current];
  const top = bitrateOf(from);
  const lower = levels
    .map((level, index) => ({ level, index }))
    .filter(({ level, index }) => index !== current && level && bitrateOf(level) < top && !blocked(index));
  if (!lower.length) return -1;
  const family = codecFamily(from);
  const other = lower.filter(({ level }) => codecFamily(level) !== family);
  const pool = other.length ? other : lower;
  pool.sort((a, b) => bitrateOf(b.level) - bitrateOf(a.level) || (Number(b.level.height) || 0) - (Number(a.level.height) || 0));
  return pool[0].index;
}

export function createCapacityStepDown({ now = () => Date.now(), ...options } = {}) {
  const o = { ...STEP_DOWN_DEFAULTS, ...options };
  const blocks = new Map(); // level → { until, ms }
  const answers = new Map(); // level → consecutive 503 answers since the last fragment arrived

  return {
    /** A 503 answer for a main video segment or init of `level`: step down now? */
    answer({ level, bufferAhead = 0, auto = true, canStep = true } = {}) {
      const count = (answers.get(level) ?? 0) + 1;
      answers.set(level, count);
      if (!auto || !canStep) return false;
      return bufferAhead < o.answerAheadSeconds || count >= 2;
    },

    /** The main fragment in flight has waited `waitingMs` (`firstByte`: bytes arrived): step down now? */
    waiting({ waitingMs = 0, firstByte = false, bufferAhead = 0, auto = true, canStep = true, preparing = false } = {}) {
      return Boolean(auto && canStep && !preparing && !firstByte && waitingMs >= o.waitMs && bufferAhead < o.starvedSeconds);
    },

    /** The ladder lost a rung: blocks and answer runs move to the rungs' new indexes (`map(old)` → new, -1 = gone). */
    remap(map) {
      const move = (source) => new Map([...source].map(([level, value]) => [map(level), value]).filter(([level]) => level >= 0));
      const nextBlocks = move(blocks);
      const nextAnswers = move(answers);
      blocks.clear();
      answers.clear();
      for (const [level, value] of nextBlocks) blocks.set(level, value);
      for (const [level, value] of nextAnswers) answers.set(level, value);
    },

    /** Leaves `level` out of Auto; returns for how long (ms). */
    block(level) {
      const at = now();
      const previous = blocks.get(level);
      const ms = previous && at - previous.until < o.repeatWindowMs ? Math.min(previous.ms * 2, o.maxBlockMs) : o.blockMs;
      blocks.set(level, { until: at + ms, ms });
      answers.delete(level);
      return ms;
    },

    blocked(level) {
      const entry = blocks.get(level);
      return Boolean(entry && now() < entry.until);
    },

    /** Blocked now, or its block ended within `repeatWindowMs` (no up-switch flush into it). */
    recentlyBlocked(level) {
      const entry = blocks.get(level);
      return Boolean(entry && now() - entry.until < o.repeatWindowMs);
    },

    /** A main fragment arrived: the 503 run of every rung is over. */
    flowing() {
      answers.clear();
    },

    reset() {
      blocks.clear();
      answers.clear();
    },
  };
}

/**
 * Runs `decide` (hls.js's findBestLevel) with every blocked level marked as an errored one (hls.js leaves levels with
 * `loadError` out of an up-switch while their penalty lasts; the penalty never expires by itself in 1.7.3), then
 * restores each level's own counters.
 */
export function withBlockedLevels(levels, isBlocked, decide) {
  if (!Array.isArray(levels) || !levels.some((level, index) => level && isBlocked(index))) return decide();
  const saved = levels.map((level, index) => (level && isBlocked(index) ? { loadError: level.loadError, loadErrorTime: level.loadErrorTime } : null));
  saved.forEach((entry, index) => {
    if (!entry) return;
    levels[index].loadError = Math.max(1, Number(entry.loadError) || 0);
    levels[index].loadErrorTime = globalThis.performance?.now?.() ?? Date.now();
  });
  try {
    return decide();
  } finally {
    saved.forEach((entry, index) => {
      if (!entry || !levels[index]) return;
      levels[index].loadError = entry.loadError;
      levels[index].loadErrorTime = entry.loadErrorTime;
    });
  }
}

/** A run of 503 answers this long while the picture waits shows the card (Try again · Try a lower quality · Back). */
export const BUSY_CARD_MS = 150_000;

/** Whether a busy run that started at `since` (ms, null = none) has gone on long enough for the card. */
export function busyCardDue(since, at, limitMs = BUSY_CARD_MS) {
  return Number.isFinite(since) && at - since >= limitMs;
}
