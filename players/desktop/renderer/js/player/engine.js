// Video engine: hls.js for HLS sessions, the native <video> element for Direct Play.
// Owns the media element's source; the controller (player.js) owns everything else.
//
// hls.js is configured for on-demand segments (made as they are asked for): a custom ABR controller measures
// bandwidth from first to last byte (encode wait is not "slow network"), never abandons a load and
// climbs back promptly once the network recovers (climb-model.js), fragments may take up to 30 s to
// the first byte, levels and audio renditions are resolved by URL (hls.js sorts levels by bandwidth),
// and loading starts only after the level is chosen.
// Auto leaves a rung the server can't make right now (capacity-model.js): a 503 answer with little buffered, or a main
// segment that waits for its first byte while the picture starves, moves Auto to a lower rung (another codec family
// first) and keeps the rung it left out of Auto for a while (a mixed cluster: only one node may encode the top rung).
// Auto starts on the Original whenever this device decodes it smoothly (an HFR Original would otherwise
// wait for a transcode of the rung below), else on the best rung below it. Whenever segment 0
// is appended while the playhead is inside its lead, playback jumps to its first real picture
// (first-picture.js), so a file whose video starts late never shows a held still for its lead — at the
// start, and after a later seek back to the beginning; `firstPicture` is that time (seeks clamp to it).
//
// Events (engine.on(type, fn)):
//   manifest  { qualities: [{ variantId, level, width, height, bitrate, codecs }], audio: [{ index, id }] }
//   variant   variantId of the level now playing
//   audio     session audio index now playing
//   error     normalized { source, type, fatal, status, details }; for HLS also the element's own
//             decode error (details 'mediaElementError', fatal) and hls.js resetting the MediaSource
//             by itself (details 'mediaSourceRequiresReset', not fatal) — both leave the element paused
//   healthy   a fragment buffered (recovery counters may reset): { type: 'main' | 'audio' | … } (none for Direct Play)
//   blocked   autoplay was refused (the user has to press play)
//   stepDown  { from, to, reason: 'answer' | 'waiting' | 'no_encoder', blockMs } Auto left a rung the server can't make
//             right now
//   capacity  { level, variantId, kind: 'video' | 'audio' | 'other', init, url, reason, readyInSeconds, retryAfterSeconds,
//             polls, sinceMs } a segment or init answered `503 capacity` and is asked again by the loader
//             (fragment-loader.js: every 503 is polled inside it, never shown to hls.js's error controller)
//   noEncoder { variantId, to, all } a rung answered `no_encoder`: it is removed and playback goes on from `to`;
//             `all`: nothing else is left
// Capacity reasons (the server's 503 `reason`): `preparing` keeps the rung (no step-down, no block, no 8 s
// first-byte rule while the rung is being prepared — the server decodes from a keyframe minutes back, a lower rung would
// decode the same span): from its `preparing` answer until one of its fragments buffers, and for no longer than
// PREPARING_HOLD_MS after its last such answer (so the rule comes back with the rung's first buffered fragment, not a
// minute later, and a rung whose answers stopped is waited on like any other);
// `no_encoder` removes the rung (hls.removeLevel) and steps down at once; `busy` and an answer
// without a reason keep the capacity step-down rule (capacity-model.js).
// measuredBandwidth: the first-byte → last-byte throughput of the last main fragments (stall-model.js, the slow-link
// cap); noted per server after each main fragment (`link`, link-memory.js), and a fresh reading too slow for Auto's first
// rung starts it on the highest rung the reading carries, with that reading as the ABR's first estimate (`startSeed`).
// Every Auto load's first main fragment — no reading, a seeded start, or a start a fresh reading carries (a reading can be
// stale on a link that degraded since) — is judged by its own bytes after a second of them and left for the rung their rate
// seeds when finishing would take more than 3 s AND longer than that rung's fetch; never a rung being prepared, at most once
// per load (link-memory.js slowStartLevel, #slowStartCheck — `slowStart`).
// mainLoad: the main fragment in flight — its first byte, its bytes so far (for the player's slow-link line).
// setAutoCapHeight(h): Auto never goes above the smallest rung h device pixels tall (Picture-in-Picture).
// halt() on Direct Play keeps the last frame as the element's poster and lets go of the file (a halted element that kept
// its source went on asking the ended session's /file, ~35 requests a second).

import { createEmitter } from '../core/emitter.js';
import { firstPictureTime } from './first-picture.js';
import { createClimbAssist, createUpFlush, acrossCodecFamilies } from './climb-model.js';
import { createRetryRule, MAIN_VIDEO_URL } from './recovery.js';
import { createFragmentLoader } from './fragment-loader.js';
import { createCapacityStepDown, pickStepDown, withBlockedLevels } from './capacity-model.js';
import { createProducerLog, initKey } from './producers.js';
import { createThroughputWindow } from './stall-model.js';
import { pipCapLevel } from './quality.js';
import { seededStartLevel, slowStartLevel } from './link-memory.js';
import { parseServerTiming } from './stats.js';

const VARIANT_IN_URL = /\/video\/([^/]+)\//;
/** While a rung is being prepared (a `preparing` answer, none of its fragments buffered since), its main segment's long wait
 *  for a first byte is the server's decode, not a lost node — for at most this long after its last `preparing` answer. */
export const PREPARING_HOLD_MS = 60_000;
const AUDIO_IN_URL = /\/audio\/(\d+)\//;
const ERROR_TYPES = { networkError: 'network', mediaError: 'media', muxError: 'mux', keySystemError: 'other', otherError: 'other' };
const MEDIA_ERROR_TYPES = { 1: 'other', 2: 'network', 3: 'media', 4: 'unsupported' };

/**
 * hls.js ABR controller for on-demand segments (validated in Chromium and Electron), with
 * the up-switch assist (climb-model.js): main fragments feed it their first → last byte throughput, level
 * switches its down-switch hold, and the estimate the ABR decides with is hls.js's own or, while the
 * assist is engaged, the consistent recent throughput. Auto may switch across codec families, and
 * never up into a rung the capacity step-down left (`capacity`, capacity-model.js) while its block lasts.
 */
export function createSnacksAbr(Hls, { climb = () => createClimbAssist(), capacity = () => createCapacityStepDown() } = {}) {
  return class SnacksAbr extends Hls.DefaultConfig.abrController {
    constructor(hls) {
      super(hls);
      // An instance property in 1.7.3: emergency down-switches would restart encodes on another rung.
      this._abandonRulesCheck = () => {};
      this.climb = climb();
      this.capacity = capacity();
      this.measured = createThroughputWindow(); // the stall check's throughput (first byte → last byte, main fragments)
      this.baseUpFactor = hls?.config?.abrBandWidthUpFactor ?? 0.7;
      const switching = Hls.Events?.LEVEL_SWITCHING;
      if (switching && typeof hls?.on === 'function') {
        hls.on(switching, (event, data) => this.climb.levelSwitched(data?.bitrate ?? hls.levels?.[data?.level]?.bitrate));
      }
    }

    onFragBuffered(event, data) {
      const stats = data.part?.stats?.loaded ? data.part.stats : data.frag.stats;
      // Bandwidth = first byte → last byte; the time the server spent encoding is not throughput.
      if (stats.loading.first > stats.loading.start) stats.loading.start = stats.loading.first;
      if (data.frag?.type === 'main' && !data.part) {
        const sample = { bytes: stats.loaded, ms: stats.loading.end - stats.loading.first };
        this.climb.sample(sample);
        this.measured.sample(sample);
      }
      return super.onFragBuffered(event, data);
    }

    onFragLoaded(event, data) {
      const stats = data.part ? data.part.stats : data.frag.stats;
      const start = stats.loading.start;
      super.onFragLoaded(event, data);
      stats.loading.start = start;
    }

    // Auto may cross codec families (an HEVC top rung over H.264 rungs, climb-model.js acrossCodecFamilies); the first
    // choice of a load stays hls.js's own (chooseStartLevel already picked it).
    findBestLevel(...args) {
      const levels = this.hls?.levels;
      const current = this.lastLoadedFragLevel;
      const decide = () => withBlockedLevels(levels, (index) => this.capacity.blocked(index), () => super.findBestLevel(...args));
      if (!levels || current === undefined || current < 0 || this.hls.loadLevel === -1) return decide();
      return acrossCodecFamilies(levels, levels[current]?.codecSet, decide);
    }

    getBwEstimate() {
      const bufferAhead = this.getStarvationDelay?.() ?? 0;
      const estimate = this.climb.estimate(super.getBwEstimate(), { bufferAhead });
      // hls.js reads its up factor right after this call, for the same decision (getNextABRAutoLevel).
      const config = this.hls?.config;
      if (config) config.abrBandWidthUpFactor = this.climb.upFactor(this.baseUpFactor, { bufferAhead });
      return estimate;
    }
  };
}

/**
 * hls.js configuration for a session starting at `startPosition`. `retry` (recovery.js createRetryRule) decides whether
 * a failed fragment or playlist load is asked again: always while the server answers 503 (busy; a main segment's 503 may
 * first move Auto to a lower rung), for a grace while it is unreachable, as hls.js would otherwise; and the master's 503
 * never (the player hears each one and loads again after its Retry-After).
 */
export function hlsConfig(Hls, startPosition, { retry = createRetryRule(), fragmentLoader = null } = {}) {
  const loadRule = (load) => (config, count, isTimeout, response, decided) => retry.shouldRetry(config, count, isTimeout, response, decided, load);
  return {
    abrController: createSnacksAbr(Hls),
    // Segments and inits: every `503 capacity` is asked again inside the loader (fragment-loader.js) — never an error
    // hls.js would hold against the rung for the rest of the session.
    ...(fragmentLoader ? { fLoader: fragmentLoader } : {}),
    autoStartLoad: false,
    startPosition,
    // No bandwidth probe on a low rung first: on demand that would start an encode nobody needs.
    testBandwidth: false,
    // hls.js seeds its estimate from the first-listed rung (the server lists the preferred one
    // first) but caps it at 5 Mb/s by default, which would start a LAN 8 Mb/s session a rung low.
    abrEwmaDefaultEstimateMax: 50_000_000,
    capLevelToPlayerSize: false,
    capLevelOnFPSDrop: false,
    enableWorker: true,
    lowLatencyMode: false,
    // The server encodes ahead ~90 s; keep a minute ahead and a minute behind (quick rewinds).
    maxBufferLength: 60,
    maxMaxBufferLength: 120,
    backBufferLength: 60,
    fragLoadPolicy: {
      default: {
        maxTimeToFirstByteMs: 30_000,
        maxLoadTimeMs: 120_000,
        timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
        errorRetry: { maxNumRetry: 6, retryDelayMs: 1000, maxRetryDelayMs: 8000, shouldRetry: loadRule('fragment') },
      },
    },
    // hls.js 1.7.3's defaults, plus the same retry rule (a rung switch while the server is busy or restarting).
    playlistLoadPolicy: {
      default: {
        maxTimeToFirstByteMs: 10_000,
        maxLoadTimeMs: 20_000,
        timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
        errorRetry: { maxNumRetry: 2, retryDelayMs: 1000, maxRetryDelayMs: 8000, shouldRetry: loadRule('playlist') },
      },
    },
    // The master: hls.js 1.7.3's defaults, with the rule — a `503 capacity` is never asked again inside hls.js, so the
    // player hears each one (its line shows from the FIRST `preparing` answer; recovery.js loads it again after its
    // Retry-After). hls.js's own policy retried the first 503 without a word, so the first answer went unseen.
    manifestLoadPolicy: {
      default: {
        maxTimeToFirstByteMs: Infinity,
        maxLoadTimeMs: 20_000,
        timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 },
        errorRetry: { maxNumRetry: 1, retryDelayMs: 1000, maxRetryDelayMs: 8000, shouldRetry: loadRule('master') },
      },
    },
  };
}

const levelUrl = (level) => level?.uri || (Array.isArray(level?.url) ? level.url[0] : level?.url) || '';

/** The session's qualities from hls.js's levels (sorted by bandwidth), each resolved to its variant by URL. */
function qualitiesOf(levels) {
  return levels.map((level, index) => ({
    variantId: VARIANT_IN_URL.exec(levelUrl(level))?.[1] ?? `level-${index}`,
    level: index,
    width: level.width,
    height: level.height,
    bitrate: level.bitrate,
    codecs: [level.videoCodec, level.audioCodec].filter(Boolean).join(', '),
  }));
}

/**
 * Per-segment init guard for hls.js 1.7.3's stream controller (measured on a cluster). A rung that several
 * cluster producers write names an init per segment (`init/{n}.mp4`); the server holds that request until segment n
 * exists, like the segment itself. hls.js loads the init beside the fragment and, on the next init, aborts the one still
 * on its way — and that aborted promise's handler aborts *the fragment loader*, which by then loads the new fragment;
 * the controller goes idle, the next tick (100 ms) requests init + fragment again and aborts them again, until an
 * init answers within one tick. After a seek on a node-made rung that was 20 requests a second at the master for as
 * long as the encode took, and a busy server's 503 never got through (its requests never lasted the 20 s).
 * Guarded: a second request for the init already on its way shares it, and an init superseded by another one settles
 * nowhere (its fragment was abandoned with it), so its abort can't reach the new fragment.
 */
export function guardInitLoads(controller) {
  const load = controller?._loadInitSegment;
  if (typeof load !== 'function' || controller.snacksInitGuard) return false;
  let inFlight = null; // { frag, promise, superseded }
  controller._loadInitSegment = function guardedLoadInitSegment(initFrag, ...rest) {
    if (inFlight && inFlight.frag === initFrag) return inFlight.promise;
    if (inFlight) inFlight.superseded = true;
    const entry = { frag: initFrag, superseded: false, promise: null };
    inFlight = entry;
    const loading = load.call(this, initFrag, ...rest);
    entry.promise = new Promise((resolve, reject) => {
      Promise.resolve(loading).then((data) => {
        if (inFlight === entry) inFlight = null;
        resolve(data);
      }, (error) => {
        if (inFlight === entry) inFlight = null;
        if (!entry.superseded) reject(error);
      });
    });
    return entry.promise;
  };
  controller.snacksInitGuard = true;
  return true;
}

/**
 * Whether this device decodes an hls.js level smoothly enough to start on it. hls.js keeps every level
 * whose codecs MSE accepts (`supported` is true for all of them), so this asks MediaCapabilities about
 * the level's size and frame rate (HFR, 4K) and wants `smooth` too: true / false, or null when there is
 * no answer within 400 ms (or no API to ask).
 */
export async function decodesLevel(level, { mediaCapabilities = globalThis.navigator?.mediaCapabilities, timeoutMs = 400 } = {}) {
  if (!level?.videoCodec || !mediaCapabilities?.decodingInfo) return null;
  const config = {
    type: 'media-source',
    video: {
      contentType: `video/mp4; codecs="${level.videoCodec}"`,
      width: level.width || 1920,
      height: level.height || 1080,
      bitrate: level.bitrate || 8_000_000,
      framerate: Number(level.frameRate) || 30,
    },
  };
  const answer = mediaCapabilities.decodingInfo(config).then((info) => Boolean(info?.supported && info?.smooth), () => null);
  return Promise.race([answer, new Promise((resolve) => setTimeout(() => resolve(null), timeoutMs))]);
}

/** A level that only a capable device plays smoothly: high frame rate, or above 1080p. */
const demanding = (level) => (Number(level?.frameRate) || 0) > 60.5 || (Number(level?.height) || 0) > 1088 || (Number(level?.width) || 0) > 1920;

/**
 * Start level for Auto: the Original when this device decodes it smoothly, else the best rung below it
 * (hls.firstLevel would be the Original again: the server lists it first). No answer keeps an
 * ordinary Original (Direct Stream, no encode) and starts a demanding one (HFR, 4K) on the rung.
 */
export async function chooseStartLevel(qualities, levels, firstLevel, decodes = decodesLevel) {
  const original = qualities.find((quality) => quality.variantId === 'orig');
  if (!original) return firstLevel;
  const rung = qualities.filter((quality) => quality.variantId !== 'orig').sort((a, b) => (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0))[0];
  if (!rung) return original.level;
  const level = levels[original.level];
  const verdict = await decodes(level);
  if (verdict === true || (verdict === null && !demanding(level))) return original.level;
  return rung.level;
}

/**
 * What a `503 capacity` answer that reached hls.js says (its loader's XHR, `networkDetails`): `reason` and `readyInSeconds` from
 * its JSON envelope, `readyInSeconds` also from X-Snacks-Ready-In (the proxy forwards it on segments and the master), and
 * `retryAfterSeconds` from Retry-After or the envelope. The server's master 503 names its Original's init answer (its
 * PlaybackController). Every member only when well-formed; never throws.
 */
export function capacityAnswerOf(details) {
  const out = { reason: null, readyInSeconds: null, retryAfterSeconds: null };
  if (!details || typeof details !== 'object') return out;
  const header = (name) => {
    try { return typeof details.getResponseHeader === 'function' ? details.getResponseHeader(name) : details.headers?.get?.(name) ?? null; } catch { return null; }
  };
  let body = null;
  try {
    const text = typeof details.responseText === 'string' ? details.responseText : typeof details.response === 'string' ? details.response
      : details.response instanceof ArrayBuffer ? new TextDecoder().decode(details.response) : null;
    body = text ? JSON.parse(text) : null;
  } catch { body = null; }
  if (typeof body?.reason === 'string') out.reason = body.reason;
  const num = (value) => (value === null || value === undefined || value === '' ? null : Number(value));
  const ready = num(body?.readyInSeconds) ?? num(header('X-Snacks-Ready-In'));
  if (Number.isFinite(ready) && ready >= 0) out.readyInSeconds = ready;
  const retry = num(header('Retry-After')) ?? num(body?.retryAfterSeconds);
  if (Number.isFinite(retry) && retry >= 0) out.retryAfterSeconds = retry;
  return out;
}

export class VideoEngine {
  #video;
  #loadHls;
  #events = createEmitter();
  #hls = null;
  #Hls = null;
  #kind = null; // 'hls' | 'native' | null
  #session = null;
  #qualities = [];
  #audio = [];
  #timers = new Set();
  #generation = 0;
  #nativeCleanup = null;
  #hlsCleanup = null;
  #audioIndex = null;
  #decodes;
  #firstPicture = null;
  #producers = createProducerLog();
  #initKeys = new WeakMap(); // hls.js init fragment → initKey of its bytes (each per-segment init is hashed once)
  #source = null; // the session's master URL (startLoad asks it again when it never loaded)
  // The last request of each kind (master, playlists, inits, fragments): where its time went (Playback info's start time).
  #requests = new Map();

  /**
   * One request's time (hls.js's stats: sent, first byte, last byte; the proxy's Server-Timing: in the shell before it went
   * upstream, and upstream until the server's headers — the connection, the network, the server):
   * { kind, ttfbMs, appMs, upstreamMs, transferMs }. appMs is the request's time before it left the app: the renderer to the
   * shell, the token check, any wait in the proxy.
   */
  #noteRequest(kind, stats, xhr) {
    const loading = stats?.loading;
    if (!loading || !(loading.start > 0)) return;
    const ttfb = loading.first > 0 ? loading.first - loading.start : null;
    const transfer = loading.end > 0 && loading.first > 0 ? loading.end - loading.first : null;
    let timing = parseServerTiming(null);
    try {
      timing = parseServerTiming(typeof xhr?.getResponseHeader === 'function' ? xhr.getResponseHeader('Server-Timing') : null);
    } catch {
      /* a header the page cannot read */
    }
    const upstream = timing.upstreamMs;
    const proxy = timing.proxyMs;
    const round = (value) => (Number.isFinite(value) ? Math.round(value) : null);
    this.#requests.set(kind, {
      kind,
      ttfbMs: round(ttfb),
      upstreamMs: round(upstream),
      appMs: Number.isFinite(ttfb) && Number.isFinite(upstream) ? Math.max(0, Math.round(ttfb - upstream)) : round(proxy),
      transferMs: round(transfer),
      serverOwn: timing.server, // the server's own Server-Timing entries, when it names them
    });
  }
  #mainWait = null; // the main fragment (or init) in flight: { key, frag, level, at } (capacity step-down)
  // Levels being prepared → performance.now() of their last `preparing` answer: set by the answer, gone when a main fragment
  // of the level buffers or another answer comes for it (no 8 s rule meanwhile, PREPARING_HOLD_MS at most).
  #preparingAt = new Map();
  #waitTimer = 0;
  #autoCapHeight = null; // Picture-in-Picture: Auto stays at or below the smallest rung this many device pixels tall
  #posterHeld = false; // halt() put the last Direct Play frame up as the poster
  // The link's last reading for this server (link-memory.js; a slow link starts lower): { recall() → { bps, spanMs } |
  // null, note({ bps, spanMs }) } from the player; and the last load's seeded start ({ bps, from, to } or null).
  #link = null;
  #startSeed = null;
  // The start with no trusted reading (link-memory.js slowStartLevel): whether a main fragment of this load has
  // buffered yet (the picture waits on the first one), and the step this load's first-fragment watch made ({ bps, estimate,
  // receivingMs, from, to } or null) — at most one per load.
  #mainBuffered = false;
  #slowStart = null;

  constructor(video, { loadHls, decodes = decodesLevel, link = null }) {
    this.#video = video;
    this.#loadHls = loadHls;
    this.#decodes = decodes;
    this.#link = link;
  }

  /** currentTime of the first real picture of an HLS session's segment 0 (null until known, or Direct Play). */
  get firstPicture() {
    return this.#firstPicture;
  }

  on(type, fn) {
    return this.#events.on(type, fn);
  }

  get video() {
    return this.#video;
  }

  get kind() {
    return this.#kind;
  }

  get hls() {
    return this.#hls;
  }

  get qualities() {
    return this.#qualities;
  }

  get audioRenditions() {
    return this.#audio;
  }

  /**
   * Loads a session. options: { startPosition, audioIndex, variantId (lock; null = Auto), autoplay }.
   * Resolves once the source is attached (not when playback starts).
   */
  async load(session, { startPosition = 0, audioIndex = null, variantId = null, autoplay = true } = {}) {
    this.destroy();
    const generation = ++this.#generation;
    this.#session = session;
    this.#audioIndex = audioIndex;
    this.#startSeed = null;
    this.#mainBuffered = false;
    this.#slowStart = null;
    const video = this.#video;
    video.preload = 'auto';

    if (session.method === 'directPlay') {
      this.#kind = 'native';
      this.#loadNative(session, { startPosition, audioIndex, autoplay, generation });
      return;
    }

    const Hls = this.#Hls ?? (this.#Hls = await this.#loadHls());
    if (generation !== this.#generation) return;
    this.#kind = 'hls';
    const retry = createRetryRule();
    let hls = null;
    const fragmentLoader = createFragmentLoader(Hls.DefaultConfig.loader, {
      onAnswer: (answer) => {
        if (hls && generation === this.#generation && this.#hls === hls) this.#loaderAnswer(hls, answer);
      },
    });
    hls = new Hls(hlsConfig(Hls, startPosition, { retry, fragmentLoader }));
    guardInitLoads(hls.streamController);
    this.#hls = hls;
    this.#preparingAt = new Map();
    const { Events } = Hls;
    // A main segment the server can't make right now: Auto may move its retry to a lower rung (capacity-model.js).
    retry.onCapacity = (response) => {
      if (generation === this.#generation && this.#hls === hls) this.#capacityAnswer(hls, response);
    };
    this.#watchMainWait(hls, generation, Events);

    hls.on(Events.MANIFEST_PARSED, async () => {
      if (generation !== this.#generation) return;
      this.#qualities = qualitiesOf(hls.levels);
      // Every rendition of the master. hls.audioTracks (the current group) stays empty until the
      // first level loads, so map session audio indexes from allAudioTracks by URL.
      this.#audio = (hls.allAudioTracks ?? hls.audioTracks ?? []).map((track) => ({
        index: Number(AUDIO_IN_URL.exec(track.url ?? '')?.[1] ?? NaN),
        url: track.url ?? '',
        name: track.name,
        track,
      }));
      // Lock before loading starts so the first fragment already comes from the chosen rung.
      const locked = variantId ? this.#qualities.find((quality) => quality.variantId === variantId) : null;
      if (locked) {
        hls.startLevel = locked.level;
        hls.loadLevel = locked.level; // manual level: ABR stays off until Auto is chosen again
      } else {
        // Auto starts on the Original when this device decodes it, else on the rung the server listed
        // first (hls.firstLevel maps manifest order onto hls.js's sorted levels); ABR adapts from the
        // first measured fragment.
        const start = await chooseStartLevel(this.#qualities, hls.levels, hls.firstLevel, this.#decodes);
        if (generation !== this.#generation) return;
        // A link this server was lately measured too slow for that rung: the highest rung it carries (link-memory.js),
        // with the ABR's first estimate that reading (its default — the first rung's bitrate — would climb straight back).
        const reading = this.#link?.recall?.() ?? null;
        const seeded = seededStartLevel(this.#qualities, start, reading);
        hls.startLevel = seeded;
        if (seeded !== start) {
          hls.bandwidthEstimate = reading.bps;
          // `estimate`: the ABR's first estimate as hls.js reads it back once set — the reading itself; the 0.8× margin is
          // applied once, by carries(), and never a second time here.
          this.#startSeed = { bps: reading.bps, estimate: hls.bandwidthEstimate, from: this.#qualities[start]?.variantId ?? null, to: this.#qualities[seeded]?.variantId ?? null };
        }
      }
      if (audioIndex !== null) this.#selectHlsAudio(audioIndex);
      this.#applyAutoCap();
      this.#events.emit('manifest', { qualities: this.#qualities, audio: this.#audio });
      hls.startLoad(startPosition);
    });
    // A rung removed (no_encoder): indexes shift; everything kept per index follows its variant.
    if (Events.LEVELS_UPDATED) {
      hls.on(Events.LEVELS_UPDATED, () => {
        if (generation === this.#generation && this.#hls === hls) this.#levelsUpdated(hls);
      });
    }
    hls.on(Events.LEVEL_SWITCHED, (event, data) => {
      if (generation === this.#generation) this.#events.emit('variant', this.#qualities[data.level]?.variantId ?? null);
    });
    // Auto climbed with a long run of the lower rung buffered: show the new rung soon (climb-model.js createUpFlush).
    // The stream controller is mid-switch inside this event, so the switch point moves in the next task.
    const flush = createUpFlush();
    hls.on(Events.LEVEL_SWITCHING, (event, data) => {
      if (generation !== this.#generation) return;
      const bitrate = data?.bitrate ?? hls.levels?.[data?.level]?.bitrate;
      // Never throw the buffer away for a rung the capacity step-down left lately: it may still answer only 503.
      const probation = Boolean(hls.abrController?.capacity?.recentlyBlocked(data?.level));
      if (!flush.levelSwitched(bitrate, { auto: hls.autoLevelEnabled && !probation, bufferAhead: bufferedAhead(video) })) return;
      setTimeout(() => {
        if (generation === this.#generation && this.#hls === hls && hls.autoLevelEnabled) hls.nextLevel = -1;
      }, 0);
    });
    hls.on(Events.AUDIO_TRACK_SWITCHED, (event, data) => {
      if (generation !== this.#generation) return;
      const url = hls.audioTracks?.[data.id]?.url ?? '';
      const index = this.#audio.find((entry) => entry.url === url)?.index ?? null;
      this.#audioIndex = index;
      this.#events.emit('audio', index);
    });
    hls.on(Events.FRAG_LOADED, (event, data) => {
      if (generation !== this.#generation) return;
      retry.success();
      const frag = data?.frag;
      const audio = frag?.type === 'audio';
      this.#noteRequest(frag?.sn === 'initSegment' ? (audio ? 'audioInit' : 'init') : audio ? 'audioFragment' : 'fragment', frag?.stats ?? data?.stats, data?.networkDetails);
    });
    // Per-request timing for Playback info's start time: the master and the playlists too.
    for (const [name, kind] of [['MANIFEST_LOADED', 'master'], ['LEVEL_LOADED', 'videoPlaylist'], ['AUDIO_TRACK_LOADED', 'audioPlaylist']]) {
      if (!Events[name]) continue;
      hls.on(Events[name], (event, data) => {
        if (generation === this.#generation) this.#noteRequest(kind, data?.stats, data?.networkDetails);
      });
    }
    hls.on(Events.FRAG_BUFFERED, (event, data) => {
      if (generation !== this.#generation) return;
      if (data?.frag?.type === 'main') {
        this.#mainBuffered = true; // the start's fragment is in: the first-fragment watch is over for this load
        hls.abrController?.capacity?.flowing();
        this.#preparingAt.delete(data.frag.level); // prepared: the 8 s rule is back for this rung
        // The link's reading for this server's next load (link-memory.js: a slow link starts lower next time).
        const measured = hls.abrController?.measured;
        if (measured) this.#link?.note?.({ bps: measured.estimate(), spanMs: measured.spanMs });
      }
      this.#events.emit('healthy', { type: data?.frag?.type ?? null });
    });
    // Segment 0's video is about to be appended: find its first real picture (parsed once per load) and,
    // whenever the playhead is inside the lead then — the start, or a later seek back to the beginning
    // (a resume far in loads segment 0 only then) — go there instead of a held still.
    let pictureChecked = false;
    hls.on(Events.BUFFER_APPENDING, (event, data) => {
      if (generation !== this.#generation || data.parent !== 'main') return;
      if (data.type !== 'video' && data.type !== 'audiovideo') return;
      this.#noteProducer(data.frag);
      if (data.frag?.sn !== 0) return;
      if (!pictureChecked) {
        pictureChecked = true;
        const media = firstPictureTime(data.frag.initSegment?.data, data.data);
        if (media === null || !Number.isFinite(data.offset)) return;
        const picture = Math.max(0, media + data.offset);
        if (picture < 0.04 || picture > 30) return; // no lead, or a mapping this check doesn't understand
        this.#firstPicture = picture;
      }
      const picture = this.#firstPicture;
      if (picture === null || video.currentTime >= picture - 0.04) return;
      // The load's first append (nothing buffered yet): hls.js seeks to startPosition itself afterwards
      // (unless a seek is pending), so only a start inside the lead moves here.
      if (video.readyState === 0 && startPosition >= picture - 0.04) return;
      video.currentTime = picture;
    });
    hls.on(Events.ERROR, (event, data) => {
      if (generation !== this.#generation) return;
      const status = Number(data.response?.code ?? data.networkDetails?.status ?? 0) || 0;
      this.#events.emit('error', {
        source: 'hls',
        type: ERROR_TYPES[data.type] ?? 'other',
        fatal: Boolean(data.fatal),
        status,
        details: data.details ?? '',
        // A 503's own words (a master answers for its Original's init — reason, estimate, Retry-After).
        ...(status === 503 ? { capacity: capacityAnswerOf(data.networkDetails) } : {}),
      });
    });
    // The element's own decode error (e.g. PIPELINE CHUNK_DEMUXER_ERROR_APPEND_FAILED during a level
    // switch): playback stops there and hls.js only notices at its next append, which may be a
    // minute away with a full buffer. Report it at once (the policy re-attaches the media). When hls.js
    // got there first, its reset already cleared video.error and there is nothing to report.
    const controller = new AbortController();
    this.#hlsCleanup = () => controller.abort();
    video.addEventListener('error', () => {
      if (generation !== this.#generation || !video.error) return;
      this.#events.emit('error', {
        source: 'hls',
        type: 'media',
        fatal: true,
        status: 0,
        details: `mediaElementError: ${video.error.message || `MediaError ${video.error.code}`}`,
      });
    }, { signal: controller.signal });

    this.#source = session.playbackUrl;
    hls.loadSource(session.playbackUrl);
    hls.attachMedia(video);
    if (autoplay) this.#autoplay();
  }

  // ---- Capacity step-down (capacity-model.js) ---------------------------------------------------------------------

  /** The main fragment in flight, and a once-a-second look at whether the picture starves while it waits. */
  #watchMainWait(hls, generation, Events) {
    this.#mainWait = null;
    hls.on(Events.FRAG_LOADING, (event, data) => {
      const frag = data?.frag;
      if (generation !== this.#generation || frag?.type !== 'main') return;
      const key = `${frag.level}:${frag.sn}`;
      // A retry of the same fragment keeps waiting from its first request.
      if (this.#mainWait?.key === key) this.#mainWait.frag = frag;
      else this.#mainWait = { key, frag, level: frag.level, at: performance.now() };
      this.#armWaitCheck(hls, generation);
    });
    hls.on(Events.FRAG_LOADED, (event, data) => {
      if (generation === this.#generation && data?.frag?.type === 'main') this.#mainWait = null;
    });
  }

  /** A look every second for as long as a main fragment is in flight (the chain ends with it). */
  #armWaitCheck(hls, generation) {
    if (this.#waitTimer) return;
    const tick = () => {
      this.#waitTimer = 0;
      if (generation !== this.#generation || this.#hls !== hls || !this.#mainWait) return;
      this.#checkMainWait(hls);
      if (this.#mainWait) this.#waitTimer = setTimeout(tick, 1000);
    };
    this.#waitTimer = setTimeout(tick, 1000);
  }

  #stepTarget(hls, level) {
    const capacity = hls.abrController?.capacity;
    return pickStepDown(hls.levels, level, { blocked: (index) => Boolean(capacity?.blocked(index)) });
  }

  /** The rung of a main video URL, by the variant in it (hls.js sorts levels by bandwidth), else hls.js's own. */
  #levelOf(hls, url, frag = null) {
    const variantId = VARIANT_IN_URL.exec(String(url ?? ''))?.[1];
    const known = this.#qualities.find((quality) => quality.variantId === variantId)?.level;
    if (known >= 0) return known;
    return Number.isInteger(frag?.level) && frag.level >= 0 ? frag.level : hls.loadLevel;
  }

  /**
   * The loader asks a segment or init again after a `503 capacity` (fragment-loader.js): say so (the player's busy and
   * preparing lines), and for a main video segment or init let the reason decide whether Auto leaves the rung.
   */
  #loaderAnswer(hls, answer) {
    const url = String(answer?.url ?? '');
    const main = MAIN_VIDEO_URL.test(url);
    const level = main ? this.#levelOf(hls, url, answer.frag) : null;
    const reason = answer.reason ?? null;
    this.#events.emit('capacity', {
      level,
      variantId: main ? this.#qualities[level]?.variantId ?? VARIANT_IN_URL.exec(url)?.[1] ?? null : null,
      kind: main ? 'video' : AUDIO_IN_URL.test(url) ? 'audio' : 'other',
      init: /\/init(?:\/\d+)?\.mp4(?:[?#]|$)/.test(url),
      url,
      reason,
      readyInSeconds: answer.readyInSeconds ?? null,
      retryAfterSeconds: answer.retryAfterSeconds ?? null,
      polls: answer.polls ?? 1,
      sinceMs: answer.sinceMs ?? 0,
    });
    // The main fragment waiting now is being prepared (its init or itself): its whole wait is the server's decode.
    if (main && reason === 'preparing' && this.#mainWait?.level === level) this.#mainWait.preparing = true;
    if (main) this.#capacityAnswer(hls, { url, reason, level }, { inLoader: true });
  }

  /**
   * A 503 answer for a main segment or init — from the loader (it polls the same request until something aborts it) or,
   * for an answer that reached hls.js after all, the retry rule — and its rung, by the variant in the URL.
   */
  #capacityAnswer(hls, response, { inLoader = false } = {}) {
    const capacity = hls.abrController?.capacity;
    const level = response?.level >= 0 ? response.level : this.#levelOf(hls, response?.url);
    if (!capacity || !(level >= 0)) return;
    const reason = response?.reason ?? null;
    // Being prepared (a decode from a keyframe minutes back): the segment comes without anything else changing, and a
    // lower rung would decode the same span from the same keyframe — keep the rung, block nothing.
    if (reason === 'preparing') {
      this.#preparingAt.set(level, performance.now());
      return;
    }
    this.#preparingAt.delete(level);
    // No encoder online can make this rung: asking again only waits; it leaves the session's ladder.
    if (reason === 'no_encoder') {
      this.#noEncoder(hls, level);
      return;
    }
    if (capacity.blocked(level)) return;
    const decision = capacity.answer({
      level,
      bufferAhead: bufferedAhead(this.#video),
      auto: hls.autoLevelEnabled,
      canStep: this.#stepTarget(hls, level) >= 0,
    });
    if (decision) this.#stepDown(hls, level, 'answer', { abort: inLoader });
  }

  #checkMainWait(hls) {
    if (this.#slowStartCheck(hls)) return;
    const wait = this.#mainWait;
    const capacity = hls.abrController?.capacity;
    if (!wait || !capacity || !(wait.level >= 0) || capacity.blocked(wait.level)) return;
    const loading = wait.frag?.stats?.loading;
    const firstByte = Boolean(loading && loading.first > 0 && loading.first >= loading.start);
    const decision = capacity.waiting({
      waitingMs: performance.now() - wait.at,
      firstByte,
      bufferAhead: bufferedAhead(this.#video),
      auto: hls.autoLevelEnabled,
      canStep: this.#stepTarget(hls, wait.level) >= 0,
      // Being prepared: this wait had a `preparing` answer, or its rung is being prepared (the init's answer while the
      // fragment's own is on its way; a `preparing` answer since its last fragment buffered) and was answered so lately.
      preparing: Boolean(wait.preparing) || performance.now() - (this.#preparingAt.get(wait.level) ?? -Infinity) < PREPARING_HOLD_MS,
    });
    if (decision) this.#stepDown(hls, wait.level, 'waiting');
  }

  /**
   * The start with no trusted reading (or a reading that may be stale): the load's
   * first main fragment — Auto on, nothing of the load buffered yet (the picture waits on it), its first byte in, not a rung being
   * prepared — is judged by its own bytes once they have flowed a second (link-memory.js slowStartLevel: the rung that rate seeds,
   * when finishing would take longer than fetching that rung's fragment). Then Auto goes on from that rung as hls.js's own error
   * switch does (nextAutoLevel + nextLoadLevel), with the measured rate as the ABR's estimate (as a seeded start), and the fragment
   * in flight is dropped. Unlike a capacity step-down (#stepDown) nothing is blocked: the link, not the server, was the cause, so
   * Auto climbs back as soon as the link carries more (the climb after a lift unchanged). At most once per load. → true: it stepped.
   */
  #slowStartCheck(hls) {
    const wait = this.#mainWait;
    if (!wait || this.#slowStart || this.#mainBuffered || !hls.autoLevelEnabled || !(wait.level >= 0)) return false;
    if (wait.preparing || performance.now() - (this.#preparingAt.get(wait.level) ?? -Infinity) < PREPARING_HOLD_MS) return false;
    const stats = wait.frag?.stats;
    const loading = stats?.loading;
    if (!(loading && loading.first > 0 && loading.first >= loading.start)) return false;
    const receivingMs = Math.max(0, performance.now() - loading.first);
    const bytes = Number(stats.loaded) || 0;
    const to = slowStartLevel(this.#qualities, wait.level, { bytes, total: Number(stats.total) || 0, receivingMs, duration: Number(wait.frag?.duration) || 0 });
    if (to === wait.level || !(to >= 0) || hls.abrController?.capacity?.blocked?.(to)) return false;
    const from = wait.level;
    const bps = Math.round((bytes * 8 * 1000) / receivingMs);
    hls.nextAutoLevel = to;
    hls.nextLoadLevel = to;
    hls.bandwidthEstimate = bps;
    this.#mainWait = null;
    this.#abortMainLoads(hls);
    this.#slowStart = { bps, estimate: hls.bandwidthEstimate, receivingMs: Math.round(receivingMs), from: this.#qualities[from]?.variantId ?? null, to: this.#qualities[to]?.variantId ?? null };
    this.#events.emit('stepDown', { from, to, reason: 'slow-start', blockMs: null });
    return true;
  }

  /** Drops the main fragment and init in flight (the loader would otherwise keep asking the rung Auto just left). */
  #abortMainLoads(hls) {
    try {
      hls.streamController?.initFragmentLoader?.abort?.();
    } catch {
      /* nothing in flight */
    }
    hls.streamController?.abortCurrentFrag?.();
  }

  /**
   * Auto goes on from a lower rung (hls.js's own error switch does the same: nextAutoLevel + nextLoadLevel, Auto stays
   * on) and leaves `level` out of Auto for its block. After a long wait, or an answer the loader would ask again, the
   * request in flight is dropped (the server would answer it only at the end of its hold, and a request it keeps polling
   * keeps the rung's encode demanded on the server); an answer that reached hls.js simply goes to the new rung.
   */
  #stepDown(hls, level, reason, { abort = false } = {}) {
    const capacity = hls.abrController?.capacity;
    const to = this.#stepTarget(hls, level);
    if (!capacity || to < 0) return false;
    const blockMs = capacity.block(level);
    hls.nextAutoLevel = to;
    hls.nextLoadLevel = to;
    this.#mainWait = null;
    if (reason === 'waiting' || abort) this.#abortMainLoads(hls);
    this.#events.emit('stepDown', { from: level, to, reason, blockMs });
    return true;
  }

  /**
   * `no_encoder` for a rung: no encoder that makes it is online, so it leaves the session's
   * ladder (hls.removeLevel) and playback steps down at once — to a lower rung (another codec family first), else to
   * any other rung (the Original is a copy); a locked rung moves its lock with it. With nothing else left, `noEncoder
   * { all: true }` (the player's "encoders offline" card).
   */
  #noEncoder(hls, level) {
    const removed = this.#qualities[level];
    if (!removed) return;
    const capacity = hls.abrController?.capacity;
    let to = this.#stepTarget(hls, level);
    if (to < 0) {
      to = this.#qualities.filter((quality) => quality.level !== level && !capacity?.blocked(quality.level))
        .sort((a, b) => (Number(b.bitrate) || 0) - (Number(a.bitrate) || 0))[0]?.level ?? -1;
    }
    if (to < 0 || (hls.levels?.length ?? 0) < 2) {
      this.#events.emit('noEncoder', { variantId: removed.variantId, to: null, all: true });
      return;
    }
    const target = this.#qualities[to].variantId;
    const manual = !hls.autoLevelEnabled;
    this.#mainWait = null;
    this.#abortMainLoads(hls);
    hls.removeLevel(level); // → LEVELS_UPDATED: #levelsUpdated re-maps every index
    const next = this.#qualities.find((quality) => quality.variantId === target)?.level ?? -1;
    if (next >= 0) {
      if (manual) {
        hls.loadLevel = next; // the viewer's lock moves to the rung that plays now
      } else {
        hls.nextAutoLevel = next;
        hls.nextLoadLevel = next;
      }
    }
    this.#events.emit('stepDown', { from: level, to: next, reason: 'no_encoder', blockMs: null });
    this.#events.emit('noEncoder', { variantId: removed.variantId, to: target, all: false, manual });
  }

  /** hls.js's levels changed (a rung removed): qualities, capacity blocks and preparing marks follow their variant. */
  #levelsUpdated(hls) {
    const before = this.#qualities;
    const after = qualitiesOf(hls.levels ?? []);
    const index = new Map(after.map((quality) => [quality.variantId, quality.level]));
    const map = (level) => index.get(before[level]?.variantId) ?? -1;
    this.#qualities = after;
    hls.abrController?.capacity?.remap?.(map);
    this.#preparingAt = new Map([...this.#preparingAt].map(([level, at]) => [map(level), at]).filter(([level]) => level >= 0));
    this.#producers.remap?.(map);
    this.#applyAutoCap();
    this.#events.emit('manifest', { qualities: this.#qualities, audio: this.#audio });
  }

  /** Records which init (≈ which producer, producers.js) the main segment being appended came with. */
  #noteProducer(frag) {
    const init = frag?.initSegment;
    if (!init?.data || typeof frag.sn !== 'number') return;
    let key = this.#initKeys.get(init);
    if (key === undefined) {
      key = initKey(init.data);
      this.#initKeys.set(init, key);
    }
    // The X-Snacks-Producer header names who made the segment; the init's bytes stand in for it on older servers.
    const producer = frag.snacksProducer ?? init.snacksProducer ?? null;
    this.#producers.appended({ sn: frag.sn, start: frag.start, duration: frag.duration, level: frag.level, init: key, producer });
  }

  #loadNative(session, { startPosition, audioIndex, autoplay, generation }) {
    const video = this.#video;
    const controller = new AbortController();
    const { signal } = controller;
    this.#nativeCleanup = () => controller.abort();
    video.addEventListener('loadedmetadata', () => {
      if (generation !== this.#generation) return;
      if (startPosition > 0) video.currentTime = startPosition;
      if (audioIndex !== null) this.#selectNativeAudio(audioIndex);
      this.#qualities = [];
      this.#events.emit('manifest', { qualities: [], audio: this.#nativeAudio() });
    }, { once: true, signal });
    video.addEventListener('error', () => {
      if (generation !== this.#generation || !video.error) return;
      this.#events.emit('error', {
        source: 'video',
        type: MEDIA_ERROR_TYPES[video.error.code] ?? 'other',
        fatal: true,
        status: 0,
        details: video.error.message || `MediaError ${video.error.code}`,
      });
    }, { signal });
    video.addEventListener('progress', () => {
      if (generation === this.#generation) this.#events.emit('healthy');
    }, { signal });
    video.src = session.playbackUrl;
    if (autoplay) this.#autoplay();
  }

  /** The ABR's up-switch assist of the current HLS load (climb-model.js), for stats and test drivers. */
  get climb() {
    return this.#hls?.abrController?.climb ?? null;
  }

  #autoplay() {
    const attempt = this.#video.play();
    attempt?.catch?.((error) => {
      if (error?.name === 'NotAllowedError') this.#events.emit('blocked');
      // AbortError: a newer load() or pause() interrupted it — expected.
    });
  }

  // ---- Quality ------------------------------------------------------------------------------

  /**
   * How long the main fragment (or init) in flight has waited for its first byte (ms; 0 when none waits or bytes came):
   * the server holding it (its busy hold, a segment being prepared) rather than a slow link, whose first byte comes at once.
   */
  get serverHoldMs() {
    const wait = this.#mainWait;
    if (this.#kind !== 'hls' || !wait) return 0;
    const loading = wait.frag?.stats?.loading;
    if (loading && loading.first > 0 && loading.first >= loading.start) return 0;
    return Math.max(0, performance.now() - wait.at);
  }

  /**
   * The main fragment (or init) in flight (HLS only; null when none): how long it has waited (`waitingMs`), whether its first
   * byte came — the server answered (`firstByte`) — and since when (`receivingMs`), its bytes so far, its rung's bitrate and
   * whether Auto has a lower rung to go to (`lower`). What stall-model.js linkBound reads for the slow-link line.
   */
  get mainLoad() {
    const wait = this.#mainWait;
    const hls = this.#hls;
    if (this.#kind !== 'hls' || !wait || !hls) return null;
    const now = performance.now();
    const stats = wait.frag?.stats;
    const loading = stats?.loading;
    const firstByte = Boolean(loading && loading.first > 0 && loading.first >= loading.start);
    const bitrate = Number(this.#qualities[wait.level]?.bitrate) || null;
    return {
      waitingMs: Math.max(0, now - wait.at),
      firstByte,
      receivingMs: firstByte ? Math.max(0, now - loading.first) : 0,
      bytes: Number(stats?.loaded) || 0,
      bitrate,
      // (After the first-fragment watch stepped down, the start's wait is the lowering itself until its first fragment is
      // in — so the line does not turn from "Lowering the quality" to the no-ladder one on the lowest rung mid-wait.)
      lower: Boolean(hls.autoLevelEnabled) && bitrate !== null && (this.#qualities.some((quality) => Number(quality.bitrate) > 0 && quality.bitrate < bitrate)
        || (Boolean(this.#slowStart) && !this.#mainBuffered)),
    };
  }

  /** The last load's seeded first rung ({ bps, from, to }: link-memory.js), or null when Auto started as chosen. */
  get startSeed() {
    return this.#startSeed;
  }

  /** The step the last load's first-fragment watch made ({ bps, estimate, receivingMs, from, to }: #slowStartCheck), or null. */
  get slowStart() {
    return this.#slowStart;
  }

  /** Throughput (bit/s) of the last main fragments, first byte → last byte, or null before the first (HLS only). */
  get measuredBandwidth() {
    if (this.#kind !== 'hls') return null;
    return this.#hls?.abrController?.measured?.estimate?.() ?? null;
  }

  /**
   * Picture-in-Picture: Auto stays at or below the smallest rung `height` device pixels tall (quality.js pipCapLevel);
   * null lifts the cap. Kept across loads (a recreate while in Picture-in-Picture). A locked rung is the viewer's.
   */
  setAutoCapHeight(height) {
    this.#autoCapHeight = Number(height) > 0 ? Math.round(Number(height)) : null;
    this.#applyAutoCap();
  }

  #applyAutoCap() {
    const hls = this.#hls;
    if (this.#kind !== 'hls' || !hls?.levels?.length) return;
    const cap = this.#autoCapHeight ? pipCapLevel(hls.levels, this.#autoCapHeight) : -1;
    if (hls.autoLevelCapping !== cap) hls.autoLevelCapping = cap;
  }

  /** True while hls.js picks the rung itself. */
  get autoQuality() {
    return this.#kind !== 'hls' || !this.#hls || this.#hls.autoLevelEnabled;
  }

  /** Variant id of the level currently playing (HLS), 'orig' for Direct Play. */
  get playingVariantId() {
    if (this.#kind === 'native') return 'orig';
    const hls = this.#hls;
    if (!hls) return null;
    const level = hls.currentLevel >= 0 ? hls.currentLevel : hls.loadLevel;
    return this.#qualities[level]?.variantId ?? null;
  }

  /** Locks a rung (smooth switch at the next fragment) or returns to Auto. False when not in the master. */
  setQuality(variantId) {
    const hls = this.#hls;
    if (this.#kind !== 'hls' || !hls) return false;
    if (!variantId || variantId === 'auto') {
      hls.loadLevel = -1; // ABR takes over from the next fragment; nothing buffered is thrown away
      return true;
    }
    const target = this.#qualities.find((quality) => quality.variantId === variantId);
    if (!target) return false;
    hls.nextLevel = target.level;
    return true;
  }

  /** Locks the next lower rung. Returns its variant id, or null at the bottom. */
  lowerLevel() {
    const hls = this.#hls;
    if (this.#kind !== 'hls' || !hls || !this.#qualities.length) return null;
    const current = hls.currentLevel >= 0 ? hls.currentLevel : hls.loadLevel;
    const bitrate = this.#qualities[current]?.bitrate ?? Infinity;
    const lower = this.#qualities.filter((quality) => quality.bitrate < bitrate).sort((a, b) => b.bitrate - a.bitrate)[0];
    if (!lower) return null;
    hls.currentLevel = lower.level;
    return lower.variantId;
  }

  canLowerLevel() {
    if (this.#kind !== 'hls' || !this.#hls) return false;
    const current = this.#hls.currentLevel >= 0 ? this.#hls.currentLevel : this.#hls.loadLevel;
    const bitrate = this.#qualities[current]?.bitrate ?? 0;
    return this.#qualities.some((quality) => quality.bitrate < bitrate);
  }

  // ---- Audio --------------------------------------------------------------------------------

  get audioIndex() {
    return this.#audioIndex;
  }

  /** True when the track can be switched client-side (HLS rendition or native audioTracks). */
  canSwitchAudio(index) {
    if (this.#kind === 'hls') return this.#audio.some((entry) => entry.index === index);
    if (this.#kind === 'native') return Boolean(this.#video.audioTracks) && this.#nativeAudio().some((entry) => entry.index === index);
    return false;
  }

  /** The viewer's switch while playing: HLS switches without stopping the picture (hls.js nextAudioTrack). */
  setAudio(index) {
    if (this.#kind === 'hls') return this.#selectHlsAudio(index, { smooth: true });
    if (this.#kind === 'native') return this.#selectNativeAudio(index);
    return false;
  }

  #selectHlsAudio(index, { smooth = false } = {}) {
    const hls = this.#hls;
    const entry = this.#audio.find((candidate) => candidate.index === index);
    if (!entry || !hls) return false;
    // hls.audioTrack indexes the current group's tracks; before the group is known (no level
    // loaded yet) the preference makes hls.js pick this rendition when it is.
    const inGroup = (hls.audioTracks ?? []).findIndex((track) => track.url === entry.url);
    if (inGroup !== -1) {
      // A switch while playing: audioTrack flushes the audio ahead of the playhead at once, so the picture waited
      // for the new rendition's first segment (0.6–0.7 s measured on a transcoded 5.1 track); nextAudioTrack keeps the
      // current audio playing and flushes only once the new track's data is in (hls.js 1.6+).
      if (hls.audioTrack !== inGroup) {
        if (smooth && 'nextAudioTrack' in hls) hls.nextAudioTrack = inGroup;
        else hls.audioTrack = inGroup;
      }
    } else {
      hls.config.audioPreference = entry.track;
    }
    this.#audioIndex = index;
    return true;
  }

  /** Native audio tracks in container order, matched to the session's audio list by position. */
  #nativeAudio() {
    const tracks = this.#video.audioTracks;
    const listed = this.#session?.audioTracks ?? [];
    if (!tracks) return [];
    return listed.slice(0, tracks.length).map((track, position) => ({ index: track.index, id: position }));
  }

  #selectNativeAudio(index) {
    const tracks = this.#video.audioTracks;
    const entry = this.#nativeAudio().find((candidate) => candidate.index === index);
    if (!tracks || !entry) return false;
    for (let i = 0; i < tracks.length; i += 1) tracks[i].enabled = i === entry.id;
    this.#audioIndex = index;
    this.#events.emit('audio', index);
    return true;
  }

  // ---- Recovery operations (decided by recovery.js) -------------------------------------------

  /**
   * Re-attaches the media (hls.recoverMediaError): a fresh MediaSource, so everything buffered — the
   * append that failed included — is flushed, and loading restarts at the playhead. The element is left
   * paused; the player resumes it when the viewer had been playing.
   */
  recoverMedia() {
    this.#hls?.recoverMediaError();
  }

  swapAudio() {
    if (!this.#hls) return;
    this.#hls.swapAudioCodec();
    this.#hls.recoverMediaError();
  }

  /** Restarts fragment loading at the current position after `delayMs`. */
  startLoad(delayMs = 0) {
    const hls = this.#hls;
    if (!hls) return;
    const generation = this.#generation;
    const timer = setTimeout(() => {
      this.#timers.delete(timer);
      if (generation !== this.#generation || this.#hls !== hls) return;
      // The master never loaded (hls.js gave up on it): startLoad would wait for levels that never come — ask it again.
      if (!(hls.levels?.length > 0) && this.#source) hls.loadSource(this.#source);
      else hls.startLoad(this.#video.currentTime);
    }, delayMs);
    this.#timers.add(timer);
  }

  // ---- Stats -----------------------------------------------------------------------------------

  stats() {
    const video = this.#video;
    const quality = video.getVideoPlaybackQuality?.();
    const hls = this.#hls;
    const level = hls ? (hls.currentLevel >= 0 ? hls.currentLevel : hls.loadLevel) : -1;
    return {
      engine: this.#kind === 'hls' ? `hls.js ${this.#Hls?.version ?? ''}`.trim() : this.#kind === 'native' ? 'Native <video>' : null,
      width: video.videoWidth || null,
      height: video.videoHeight || null,
      levelCodecs: this.#qualities[level]?.codecs ?? null,
      bandwidth: hls && Number.isFinite(hls.bandwidthEstimate) ? hls.bandwidthEstimate : null,
      bufferAhead: bufferedAhead(video),
      bufferGoal: hls ? hls.config?.maxBufferLength ?? null : null,
      producer: hls ? this.#producers.at(video.currentTime) : null,
      requests: hls ? [...this.#requests.values()] : [],
      dropped: quality?.droppedVideoFrames ?? null,
      decoded: quality?.totalVideoFrames ?? null,
    };
  }

  // ---- Teardown --------------------------------------------------------------------------------

  /**
   * Stops loading and playback but keeps the last frame on screen (the server ended the session; a
   * message is shown over it). Later events of this load are ignored; load() or destroy() follows.
   */
  halt() {
    this.#generation += 1;
    for (const timer of this.#timers) clearTimeout(timer);
    this.#timers.clear();
    clearTimeout(this.#waitTimer);
    this.#waitTimer = 0;
    this.#mainWait = null;
    try {
      this.#hls?.stopLoad();
    } catch {
      /* already torn down */
    }
    this.#video.pause();
    if (this.#kind === 'native') this.#releaseFile();
  }

  /**
   * Direct Play halted: the element would keep reading the session's /file (an ended session answers 410, and the media
   * pipeline asks again and again: 811–849 requests in 24 s were measured). The last frame goes up as the
   * poster (no frame to copy: the element goes dark), then the source is let go; load() or destroy() follows.
   */
  #releaseFile() {
    const video = this.#video;
    if (typeof video.getAttribute === 'function' && !video.getAttribute('src')) return;
    try {
      const width = Number(video.videoWidth) || 0;
      const height = Number(video.videoHeight) || 0;
      const canvas = width && height && video.readyState >= 2 ? globalThis.document?.createElement('canvas') : null;
      if (canvas) {
        const scale = Math.min(1, 1920 / width);
        canvas.width = Math.round(width * scale);
        canvas.height = Math.round(height * scale);
        canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
        video.poster = canvas.toDataURL('image/jpeg', 0.85);
        this.#posterHeld = true;
      }
    } catch {
      /* a frame that can't be copied: the element goes dark behind the card */
    }
    video.removeAttribute('src');
    video.load();
  }

  /**
   * Stops loading but keeps playing what is buffered (the server went away mid-stream: a restart is bridged with the
   * buffer, status-model.js). Later events of this load are ignored, like after halt(); load() or destroy() follows.
   */
  suspend() {
    this.#generation += 1;
    for (const timer of this.#timers) clearTimeout(timer);
    this.#timers.clear();
    clearTimeout(this.#waitTimer);
    this.#waitTimer = 0;
    this.#mainWait = null;
    try {
      this.#hls?.stopLoad();
    } catch {
      /* already torn down */
    }
  }

  /** Detaches the source and releases the decoder and network. Safe to call repeatedly. */
  destroy() {
    this.#generation += 1;
    for (const timer of this.#timers) clearTimeout(timer);
    this.#timers.clear();
    clearTimeout(this.#waitTimer);
    this.#waitTimer = 0;
    this.#mainWait = null;
    this.#nativeCleanup?.();
    this.#nativeCleanup = null;
    this.#hlsCleanup?.();
    this.#hlsCleanup = null;
    const video = this.#video;
    if (this.#hls) {
      try {
        this.#hls.destroy();
      } catch {
        /* already torn down */
      }
      this.#hls = null;
    }
    if (this.#kind) {
      video.pause();
      video.removeAttribute('src');
      video.load();
    }
    if (this.#posterHeld) {
      video.removeAttribute('poster');
      this.#posterHeld = false;
    }
    this.#kind = null;
    this.#session = null;
    this.#qualities = [];
    this.#audio = [];
    this.#firstPicture = null;
    this.#producers.reset();
  }
}

/** The end of the buffered range that holds the playhead (the playhead itself when none does). */
export function bufferedEnd(video) {
  const t = video.currentTime;
  const ranges = video.buffered;
  for (let i = 0; i < ranges.length; i += 1) {
    if (ranges.start(i) <= t + 0.25 && ranges.end(i) > t) return ranges.end(i);
  }
  return t;
}

/** Seconds buffered ahead of the playhead. */
export function bufferedAhead(video) {
  const t = video.currentTime;
  const ranges = video.buffered;
  for (let i = 0; i < ranges.length; i += 1) {
    if (ranges.start(i) <= t + 0.25 && ranges.end(i) > t) return Math.max(0, ranges.end(i) - t);
  }
  return 0;
}
