// Capacity step-down: on a mixed-encoder cluster Auto leaves a rung the server can't make right now
// (a 503 answer with little buffered, or a long wait for a main segment's first byte while the picture starves), goes to
// the highest lower rung of another codec family, keeps the rung it left out of Auto for a while and climbs back once
// its block ends. A locked rung, a playlist, an audio segment and the bottom rung are simply asked again.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createCapacityStepDown, pickStepDown, codecFamily, withBlockedLevels, busyCardDue, BUSY_CARD_MS, STEP_DOWN_DEFAULTS } from '../../renderer/js/player/capacity-model.js';
import { createRetryRule, MAIN_VIDEO_URL } from '../../renderer/js/player/recovery.js';
import { VideoEngine, createSnacksAbr, hlsConfig, PREPARING_HOLD_MS } from '../../renderer/js/player/engine.js';
import { FakeXhrLoader, fragmentContext } from './fixtures/fake-xhr-loader.mjs';

// hls.js sorts levels by bitrate: Romeo Long Form's ladder on a device that decodes HEVC.
const romeo = () => [
  { height: 480, bitrate: 1.5e6, videoCodec: 'avc1.64001e', codecSet: 'avc1,mp4a', uri: 'http://x/api/media/v1/playback/sessions/ps_r/video/v480/p1/index.m3u8' },
  { height: 720, bitrate: 4e6, videoCodec: 'avc1.64001f', codecSet: 'avc1,mp4a', uri: 'http://x/api/media/v1/playback/sessions/ps_r/video/v720/p1/index.m3u8' },
  { height: 1080, bitrate: 6e6, videoCodec: 'hvc1.1.6.L120.90', codecSet: 'hvc1,mp4a', uri: 'http://x/api/media/v1/playback/sessions/ps_r/video/v1080/p1/index.m3u8' },
];

test('codec families: HEVC, H.264, AV1 and VP9 by their sample entries; unknown strings stay themselves', () => {
  assert.equal(codecFamily({ videoCodec: 'hvc1.2.4.L150' }), 'hevc');
  assert.equal(codecFamily({ videoCodec: 'hev1.1.6.L93' }), 'hevc');
  assert.equal(codecFamily({ videoCodec: 'dvh1.08.06' }), 'hevc');
  assert.equal(codecFamily({ videoCodec: 'avc1.640028' }), 'avc');
  assert.equal(codecFamily({ codecSet: 'avc3,mp4a' }), 'avc');
  assert.equal(codecFamily({ videoCodec: 'av01.0.08M.08' }), 'av1');
  assert.equal(codecFamily({ videoCodec: 'vp09.00.40.08' }), 'vp9');
  assert.equal(codecFamily({}), null);
});

test('step-down target: the highest lower rung of another codec family, else the highest lower rung, never a blocked one', () => {
  const levels = romeo();
  assert.equal(pickStepDown(levels, 2), 1, 'HEVC 1080 → H.264 720 (the software node makes it)');
  assert.equal(pickStepDown(levels, 1), 0, 'H.264 720 → H.264 480: no other family below');
  assert.equal(pickStepDown(levels, 0), -1, 'the bottom rung has nothing below it');
  assert.equal(pickStepDown(levels, 2, { blocked: (index) => index === 1 }), 0, 'a blocked rung is skipped');
  const mixed = [
    { bitrate: 1.5e6, videoCodec: 'avc1.64001e' },
    { bitrate: 5e6, videoCodec: 'hvc1.1.6' },
    { bitrate: 8e6, videoCodec: 'avc1.640028' },
    { bitrate: 18e6, videoCodec: 'hvc1.2.4' },
  ];
  assert.equal(pickStepDown(mixed, 3), 2, 'another family first (here the rung right below is of the other family)');
  assert.equal(pickStepDown(mixed, 2), 1);
  // The rule itself: the rung right below is of the SAME family and is passed
  // over for the best lower rung of another family.
  const sameBelow = [
    { bitrate: 1.5e6, videoCodec: 'avc1.64001e' },
    { bitrate: 8e6, videoCodec: 'avc1.640028' },
    { bitrate: 12e6, videoCodec: 'hvc1.2.4' },
    { bitrate: 18e6, videoCodec: 'hvc1.2.4' },
  ];
  assert.equal(pickStepDown(sameBelow, 3), 1, 'another family first, even when a same-family rung sits right below: H.264 8 Mb/s, not HEVC 12');
  assert.equal(pickStepDown(sameBelow, 2), 1, 'HEVC 12 → H.264 8');
  assert.equal(pickStepDown(sameBelow, 1), 0, 'no other family below the H.264 8: the H.264 1.5');
  assert.equal(pickStepDown(null, 0), -1);
  assert.equal(pickStepDown(levels, 7), -1);
});

test('step-down: a 503 answer steps down with little buffered or on the second answer in a row; never locked or at the bottom', () => {
  const capacity = createCapacityStepDown();
  const ahead = STEP_DOWN_DEFAULTS.answerAheadSeconds;
  assert.equal(capacity.answer({ level: 2, bufferAhead: 3 }), true, 'asking again cannot answer before the buffer runs out');
  assert.equal(capacity.answer({ level: 1, bufferAhead: ahead + 20 }), false, 'a deep buffer waits for one more answer');
  assert.equal(capacity.answer({ level: 1, bufferAhead: ahead + 15 }), true, 'the same rung answered 503 twice in a row');
  capacity.flowing();
  assert.equal(capacity.answer({ level: 1, bufferAhead: ahead + 15 }), false, 'a fragment arrived: the run starts again');
  assert.equal(createCapacityStepDown().answer({ level: 2, bufferAhead: 0, auto: false }), false, 'a locked rung is asked again');
  assert.equal(createCapacityStepDown().answer({ level: 0, bufferAhead: 0, canStep: false }), false, 'nothing below: asked again');
});

test('step-down: a main segment waiting long for its first byte while the picture starves steps down at once', () => {
  const capacity = createCapacityStepDown();
  const wait = STEP_DOWN_DEFAULTS.waitMs;
  assert.equal(capacity.waiting({ waitingMs: wait, bufferAhead: 0.4 }), true);
  assert.equal(capacity.waiting({ waitingMs: wait - 1, bufferAhead: 0 }), false, 'not that long yet');
  assert.equal(capacity.waiting({ waitingMs: wait * 3, bufferAhead: 6 }), false, 'the picture still plays from the buffer');
  assert.equal(capacity.waiting({ waitingMs: wait * 3, bufferAhead: 0, firstByte: true }), false, 'bytes flow: the network, not an encoder');
  assert.equal(capacity.waiting({ waitingMs: wait * 3, bufferAhead: 0, auto: false }), false, 'a locked rung');
  assert.equal(capacity.waiting({ waitingMs: wait * 3, bufferAhead: 0, canStep: false }), false, 'the bottom rung');
});

test('step-down blocks: 60 s, doubling (to 10 min) when the rung fails again soon after its block; Auto may return after it', () => {
  let now = 0;
  const capacity = createCapacityStepDown({ now: () => now });
  assert.equal(capacity.block(2), 60_000);
  assert.equal(capacity.blocked(2), true);
  assert.equal(capacity.blocked(1), false);
  now += 60_000;
  assert.equal(capacity.blocked(2), false, 'the block ended: Auto may climb back into it');
  assert.equal(capacity.recentlyBlocked(2), true, 'but no up-switch flush into it for a while');
  assert.equal(capacity.block(2), 120_000, 'it failed again soon after: twice as long');
  now += 120_000;
  assert.equal(capacity.block(2), 240_000);
  for (let i = 0; i < 5; i += 1) {
    now += capacity.block(2);
  }
  assert.equal(capacity.block(2), 600_000, 'capped at 10 minutes');
  now += 600_000 + STEP_DOWN_DEFAULTS.repeatWindowMs;
  assert.equal(capacity.recentlyBlocked(2), false);
  assert.equal(capacity.block(2), 60_000, 'a failure long after the last one starts again at 60 s');
  capacity.reset();
  assert.equal(capacity.blocked(2), false);
});

test('blocked levels: the ABR decision sees them errored, every level keeps its own counters afterwards', () => {
  const levels = romeo().map((level) => ({ ...level, loadError: 0, loadErrorTime: 0 }));
  const seen = withBlockedLevels(levels, (index) => index === 2, () => levels.map((level) => level.loadError));
  assert.deepEqual(seen, [0, 0, 1]);
  assert.deepEqual(levels.map((level) => level.loadError), [0, 0, 0]);
  assert.equal(levels[2].loadErrorTime, 0);
  assert.equal(withBlockedLevels(levels, () => false, () => 'plain'), 'plain');
  assert.throws(() => withBlockedLevels(levels, () => true, () => { throw new Error('boom'); }), /boom/);
  assert.deepEqual(levels.map((level) => level.loadError), [0, 0, 0], 'restored after a throw too');
});

test('Snacks ABR: Auto never climbs into a blocked rung while its block lasts, and does once it ends', () => {
  // A stand-in for hls.js 1.7's findBestLevel: the highest level the estimate carries that has no error history.
  class PenaltyAbr {
    constructor(hls) { this.hls = hls; this.lastLoadedFragLevel = -1; }
    findBestLevel(bw) {
      const levels = this.hls.levels;
      for (let i = levels.length - 1; i >= 0; i -= 1) if (!levels[i].loadError && levels[i].bitrate <= bw) return i;
      return 0;
    }
  }
  let now = 0;
  const Hls = { DefaultConfig: { abrController: PenaltyAbr }, Events: {} };
  const SnacksAbr = createSnacksAbr(Hls, { capacity: () => createCapacityStepDown({ now: () => now }) });
  const hls = { levels: romeo(), loadLevel: 1, config: {}, on() {} };
  const abr = new SnacksAbr(hls);
  abr.lastLoadedFragLevel = 1;
  assert.equal(abr.findBestLevel(50e6), 2, 'free: the HEVC top rung');
  abr.capacity.block(2);
  assert.equal(abr.findBestLevel(50e6), 1, 'blocked: Auto stays on the H.264 720 rung');
  now += 60_000;
  assert.equal(abr.findBestLevel(50e6), 2, 'the block ended: back to the top (across codec families)');
});

test('retry rule: a main video segment\'s 503 is told to onCapacity first; playlists, audio and other answers are not', () => {
  const told = [];
  const rule = createRetryRule({ onCapacity: (response) => told.push(response.url) });
  const base = 'snacks://app/api/media/v1/playback/sessions/ps_r';
  for (const url of [`${base}/video/v1080/p1/1171.m4s`, `${base}/video/v1080/p1/init/1171.mp4`, `${base}/video/v1080/p1/init.mp4`]) {
    assert.equal(MAIN_VIDEO_URL.test(url), true, url);
    assert.equal(rule.shouldRetry({}, 3, false, { code: 503, url }, false, 'fragment'), true, 'still asked again (maybe on another rung)');
  }
  assert.equal(rule.shouldRetry({}, 3, false, { code: 503, url: `${base}/video/v1080/p1/index.m3u8` }, false, 'playlist'), true);
  assert.equal(rule.shouldRetry({}, 3, false, { code: 503, url: `${base}/audio/1/p1/12.m4s` }, false, 'fragment'), true);
  assert.equal(rule.shouldRetry({}, 3, false, { code: 500, url: `${base}/video/v1080/p1/12.m4s` }, false, 'fragment'), false);
  assert.equal(told.length, 3);
  assert.equal(MAIN_VIDEO_URL.test(`${base}/video/v1080/p1/index.m3u8`), false);
  assert.equal(MAIN_VIDEO_URL.test(`${base}/audio/2/p1/3.m4s`), false);
});

test('hls config: the retry rule hears which load it decides for (fragment or playlist)', () => {
  const loads = [];
  const config = hlsConfig({ DefaultConfig: { abrController: class {} }, Events: {} }, 0, { retry: { shouldRetry: (...args) => loads.push(args[5]) } });
  config.fragLoadPolicy.default.errorRetry.shouldRetry({}, 0, false, { code: 503 }, true);
  config.playlistLoadPolicy.default.errorRetry.shouldRetry({}, 0, false, { code: 503 }, true);
  config.manifestLoadPolicy.default.errorRetry.shouldRetry({}, 0, false, { code: 503 }, true);
  assert.deepEqual(loads, ['fragment', 'playlist', 'master']);
});

test('retry rule: the master\'s 503 is never asked again inside hls.js (the player hears each one); its other answers keep hls.js\'s own decision', () => {
  const told = [];
  let clock = 0;
  const rule = createRetryRule({ now: () => clock, onCapacity: (response) => told.push(response.url) });
  const master = 'snacks://app/api/media/v1/playback/sessions/ps_m/master.m3u8';
  assert.equal(rule.shouldRetry({}, 0, false, { code: 503, url: master }, true, 'master'), false, 'the first 503: given up at once (hls.js would retry it unheard)');
  assert.equal(rule.shouldRetry({}, 0, false, { code: 503, url: master }, false, 'master'), false);
  assert.equal(rule.shouldRetry({}, 0, false, { code: 502, url: master }, true, 'master'), true, 'unreachable: hls.js decides, as before');
  assert.equal(rule.shouldRetry({}, 1, false, { code: 504, url: master }, false, 'master'), false);
  clock += 1_000;
  assert.equal(rule.shouldRetry({}, 0, false, { code: 502, url: master }, true, 'master'), true, 'no grace of the segments\' kind on the master');
  assert.equal(rule.shouldRetry({}, 0, false, { code: 500, url: master }, true, 'master'), true);
  assert.equal(rule.shouldRetry({}, 0, false, { code: 404, url: master }, false, 'master'), false);
  assert.equal(rule.shouldRetry({}, 0, true, { code: 503, url: master }, true, 'master'), true, 'a timeout is not a busy answer');
  assert.equal(told.length, 0, 'a master 503 never moves Auto');
  const config = hlsConfig({ DefaultConfig: { abrController: class {} }, Events: {} }, 0);
  const policy = config.manifestLoadPolicy.default;
  assert.equal(policy.maxTimeToFirstByteMs, Infinity, "hls.js 1.7.3's own master timings");
  assert.equal(policy.maxLoadTimeMs, 20_000);
  assert.deepEqual(policy.timeoutRetry, { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 });
  assert.equal(policy.errorRetry.maxNumRetry, 1);
  assert.equal(policy.errorRetry.shouldRetry({}, 0, false, { code: 503, url: master }, true), false, 'the default config wires the rule for the master');
  assert.equal(policy.errorRetry.shouldRetry({}, 0, false, { code: 502, url: master }, true), true);
});

/** hls.js stand-in for the engine: records the switches the engine asks for. */
function fakeHls({ auto = true } = {}) {
  const handlers = new Map();
  const made = [];
  class Hls {
    static Events = { MANIFEST_PARSED: 'm', LEVEL_SWITCHED: 'ls', LEVEL_SWITCHING: 'lsg', AUDIO_TRACK_SWITCHED: 'a', FRAG_LOADING: 'fg', FRAG_LOADED: 'fl', FRAG_BUFFERED: 'fb', BUFFER_APPENDING: 'ba', ERROR: 'e' };
    static DefaultConfig = { abrController: class { constructor(hls) { this.hls = hls; } } };
    constructor(config) {
      this.config = config;
      this.levels = romeo();
      this.audioTracks = [];
      this.allAudioTracks = [];
      this.firstLevel = 2;
      this.loadLevel = 2;
      this.autoLevelEnabled = auto;
      this.abrController = new config.abrController(this);
      this.switches = [];
      this.aborted = 0;
      this.streamController = { abortCurrentFrag: () => { this.aborted += 1; } };
      made.push(this);
    }
    set nextAutoLevel(level) { this.switches.push(['nextAutoLevel', level]); }
    set nextLoadLevel(level) { this.switches.push(['nextLoadLevel', level]); this.loadLevel = level; }
    on(event, fn) { handlers.set(event, fn); }
    loadSource() {} attachMedia() {} startLoad() {} destroy() {} stopLoad() {}
  }
  return { Hls, handlers, made };
}

const engineVideo = (ahead = 0) => ({
  preload: '', currentTime: 100, readyState: 4,
  buffered: { length: ahead ? 1 : 0, start: () => 100, end: () => 100 + ahead },
  play: () => Promise.resolve(), pause() {}, addEventListener() {}, removeAttribute() {}, load() {},
});

test('engine: each request\'s row keeps the server\'s own Server-Timing entries after the proxy\'s two (Playback info)', async () => {
  const { Hls, handlers } = fakeHls();
  const engine = new VideoEngine(engineVideo(2), { loadHls: async () => Hls, decodes: async () => true });
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await handlers.get('m')();
  const xhr = (header) => ({ getResponseHeader: (name) => (name.toLowerCase() === 'server-timing' ? header : null) });
  handlers.get('fl')('fl', { frag: { type: 'main', sn: 5, stats: { loading: { start: 1000, first: 1840, end: 1852 } } }, networkDetails: xhr('proxy;dur=1.2, upstream;dur=837.4, hold;dur=812.6, render;dur=20') });
  handlers.get('fl')('fl', { frag: { type: 'main', sn: 'initSegment', stats: { loading: { start: 2000, first: 2020, end: 2021 } } }, networkDetails: xhr('proxy;dur=0.5, upstream;dur=18') });
  const rows = Object.fromEntries(engine.stats().requests.map((row) => [row.kind, row]));
  assert.deepEqual(rows.fragment, { kind: 'fragment', ttfbMs: 840, upstreamMs: 837, appMs: 3, transferMs: 12, serverOwn: [{ name: 'hold', durMs: 812.6 }, { name: 'render', durMs: 20 }] });
  assert.deepEqual(rows.init.serverOwn, [], 'no entries of the server\'s own: none');
  handlers.get('fl')('fl', { frag: { type: 'main', sn: 6, stats: { loading: { start: 3000, first: 3010, end: 3011 } } }, networkDetails: { getResponseHeader: () => { throw new Error('gone'); } } });
  assert.deepEqual(Object.fromEntries(engine.stats().requests.map((row) => [row.kind, row])).fragment, { kind: 'fragment', ttfbMs: 10, upstreamMs: null, appMs: null, transferMs: 1, serverOwn: [] }, 'a header the page cannot read: the first byte alone');
  engine.destroy();
});

test('engine: a main segment\'s 503 with little buffered moves Auto to the 720 rung (Auto stays on) and blocks the 1080', async () => {
  const { Hls, handlers, made } = fakeHls();
  const engine = new VideoEngine(engineVideo(2), { loadHls: async () => Hls, decodes: async () => true });
  const steps = [];
  engine.on('stepDown', (step) => steps.push(step));
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await handlers.get('m')();
  const hls = made[0];
  const shouldRetry = hls.config.fragLoadPolicy.default.errorRetry.shouldRetry;
  const url = 'snacks://app/api/media/v1/playback/sessions/ps_r/video/v1080/p1/1171.m4s';
  assert.equal(shouldRetry({}, 1, false, { code: 503, url }, false), true, 'the request is still asked again: on the new rung');
  assert.deepEqual(hls.switches, [['nextAutoLevel', 1], ['nextLoadLevel', 1]]);
  assert.equal(hls.aborted, 0, 'the answer came: nothing to drop');
  assert.deepEqual(steps.map(({ from, to, reason }) => ({ from, to, reason })), [{ from: 2, to: 1, reason: 'answer' }]);
  assert.equal(hls.abrController.capacity.blocked(2), true);
  shouldRetry({}, 2, false, { code: 503, url }, false);
  assert.equal(steps.length, 1, 'a late answer of the rung it left changes nothing');
  engine.destroy();
});

test('engine: a locked rung or the bottom rung is asked again without a switch', async () => {
  const locked = fakeHls({ auto: false });
  const engine = new VideoEngine(engineVideo(0), { loadHls: async () => locked.Hls, decodes: async () => true });
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await locked.handlers.get('m')();
  const url = 'snacks://app/api/media/v1/playback/sessions/ps_r/video/v1080/p1/12.m4s';
  assert.equal(locked.made[0].config.fragLoadPolicy.default.errorRetry.shouldRetry({}, 1, false, { code: 503, url }, false), true);
  assert.deepEqual(locked.made[0].switches, []);
  engine.destroy();

  const bottom = fakeHls();
  const engine2 = new VideoEngine(engineVideo(0), { loadHls: async () => bottom.Hls, decodes: async () => true });
  await engine2.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await bottom.handlers.get('m')();
  bottom.made[0].config.fragLoadPolicy.default.errorRetry.shouldRetry({}, 1, false, { code: 503, url: url.replace('v1080', 'v480') }, false);
  assert.deepEqual(bottom.made[0].switches, [], 'nothing below 480');
  engine2.destroy();
});

test('engine: a main segment without a first byte for 8 s while the picture starves is dropped and Auto steps down', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  // A whole-millisecond clock: eight steps of 1000 from a fractional start sum to 7999.999… (without it the
  // test failed now and then, never the engine).
  let clock = Math.ceil(performance.now());
  t.mock.method(performance, 'now', () => clock);
  const { Hls, handlers, made } = fakeHls();
  const engine = new VideoEngine(engineVideo(0.2), { loadHls: async () => Hls, decodes: async () => true });
  const steps = [];
  engine.on('stepDown', (step) => steps.push(step));
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await handlers.get('m')();
  const frag = { type: 'main', level: 2, sn: 1171, stats: { loading: { start: clock, first: 0 } } };
  handlers.get('fg')('fg', { frag });
  for (let second = 1; second <= 7; second += 1) {
    clock += 1000;
    t.mock.timers.tick(1000);
  }
  assert.equal(steps.length, 0, 'seven seconds: still waiting');
  clock += 1000;
  t.mock.timers.tick(1000);
  assert.deepEqual(steps.map(({ from, to, reason }) => ({ from, to, reason })), [{ from: 2, to: 1, reason: 'waiting' }]);
  assert.equal(made[0].aborted, 1, 'the held request is dropped: the new rung loads now');
  engine.destroy();
});

test('busy card: a run of 503 answers gets the card after 150 s, never before', () => {
  assert.equal(BUSY_CARD_MS, 150_000);
  assert.equal(busyCardDue(null, 1e9), false);
  assert.equal(busyCardDue(1000, 1000 + BUSY_CARD_MS - 1), false);
  assert.equal(busyCardDue(1000, 1000 + BUSY_CARD_MS), true);
});

// ---- The loader polls every capacity answer; the reason decides (preparing / busy / no_encoder) ----------------------

/** hls.js stand-in with its XhrLoader (fixtures/fake-xhr-loader.mjs), removeLevel and the init loader. */
function loaderHls({ auto = true, levels = romeo } = {}) {
  const handlers = new Map();
  const made = [];
  class Hls {
    static Events = { MANIFEST_PARSED: 'm', LEVEL_SWITCHED: 'ls', LEVEL_SWITCHING: 'lsg', LEVELS_UPDATED: 'lu', AUDIO_TRACK_SWITCHED: 'a', FRAG_LOADING: 'fg', FRAG_LOADED: 'fl', FRAG_BUFFERED: 'fb', BUFFER_APPENDING: 'ba', ERROR: 'e' };
    static DefaultConfig = { abrController: class { constructor(hls) { this.hls = hls; } }, loader: FakeXhrLoader };
    constructor(config) {
      this.config = config;
      this.levels = levels();
      this.audioTracks = [];
      this.allAudioTracks = [];
      this.firstLevel = this.levels.length - 1;
      this.loadLevel = this.levels.length - 1;
      this.autoLevelEnabled = auto;
      this.abrController = new config.abrController(this);
      this.switches = [];
      this.removed = [];
      this.aborted = 0;
      this.initAborted = 0;
      this.streamController = { abortCurrentFrag: () => { this.aborted += 1; }, initFragmentLoader: { abort: () => { this.initAborted += 1; } } };
      made.push(this);
    }
    set nextAutoLevel(level) { this.switches.push(['nextAutoLevel', level]); }
    set nextLoadLevel(level) { this.switches.push(['nextLoadLevel', level]); this.loadLevel = level; }
    removeLevel(index) {
      this.removed.push(index);
      this.levels = this.levels.filter((level, i) => i !== index);
      handlers.get('lu')?.('lu', { levels: this.levels });
    }
    on(event, fn) { handlers.set(event, fn); }
    loadSource() {} attachMedia() {} startLoad() {} destroy() {} stopLoad() {}
  }
  return { Hls, handlers, made };
}

const json = (body) => new TextEncoder().encode(JSON.stringify(body)).buffer;
const answer503 = (loader, body, retryAfter = 2, headers = {}) => loader.respond(503, { headers: { 'Retry-After': String(retryAfter), ...headers }, body: json({ error: 'capacity', retryAfterSeconds: retryAfter, ...body }) });
const URL1080 = (n) => `snacks://app/api/media/v1/playback/sessions/ps_r/video/v1080/p1/${n}`;

async function loaded(t, options = {}) {
  const { Hls, handlers, made } = loaderHls(options);
  const engine = new VideoEngine(engineVideo(options.ahead ?? 0), { loadHls: async () => Hls, decodes: async () => true });
  const events = { capacity: [], stepDown: [], noEncoder: [], manifest: [] };
  for (const type of Object.keys(events)) engine.on(type, (value) => events[type].push(value));
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { autoplay: false });
  await handlers.get('m')();
  const hls = made[0];
  const loader = (url, frag) => {
    const instance = new hls.config.fLoader(hls.config);
    instance.load(fragmentContext(url, frag), {}, { onSuccess() {}, onError() {}, onAbort() {} });
    return instance;
  };
  return { engine, hls, handlers, events, loader };
}

test('engine: the fragment loader is hls.js\'s fLoader; a preparing segment or init keeps its rung — no step-down, no block, no 8 s rule', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  let clock = Math.ceil(performance.now());
  t.mock.method(performance, 'now', () => clock);
  const { engine, hls, handlers, events, loader } = await loaded(t, { ahead: 0 });
  assert.equal(typeof hls.config.fLoader, 'function', 'segments and inits load through the Snacks loader');
  const init = loader(URL1080('init/300.mp4'), { level: 2, sn: 'initSegment' });
  answer503(init, { reason: 'preparing', readyInSeconds: 41 }, 10, { 'X-Snacks-Ready-In': '40' });
  const segment = loader(URL1080('300.m4s'), { level: 2, sn: 300 });
  const frag = { type: 'main', level: 2, sn: 300, stats: segment.stats };
  handlers.get('fg')('fg', { frag });
  answer503(segment, { reason: 'preparing', readyInSeconds: 41 }, 10);
  assert.deepEqual(events.capacity.map(({ level, variantId, kind, init: isInit, reason, readyInSeconds, retryAfterSeconds }) => ({ level, variantId, kind, init: isInit, reason, readyInSeconds, retryAfterSeconds })), [
    { level: 2, variantId: 'v1080', kind: 'video', init: true, reason: 'preparing', readyInSeconds: 40, retryAfterSeconds: 10 },
    { level: 2, variantId: 'v1080', kind: 'video', init: false, reason: 'preparing', readyInSeconds: 41, retryAfterSeconds: 10 },
  ]);
  // A minute of waiting with nothing buffered: the 8 s first-byte rule would have stepped down at 8 s.
  for (let second = 1; second <= 30; second += 1) {
    clock += 1000;
    t.mock.timers.tick(1000);
    // Each poll at Retry-After is answered `preparing` again (the server answers after ~5 s; at once here).
    if (second % 10 === 0 && second < 30) {
      answer503(init, { reason: 'preparing', readyInSeconds: 41 - second }, 10);
      answer503(segment, { reason: 'preparing', readyInSeconds: 41 - second }, 10);
    }
  }
  assert.deepEqual(events.stepDown, [], 'kept on the rung while it is prepared');
  assert.deepEqual(hls.switches, []);
  assert.equal(hls.abrController.capacity.blocked(2), false);
  assert.equal(segment.sent.length, 4, 'the segment is polled every Retry-After (10 s): 0, 10, 20, 30 s');
  assert.equal(init.sent.length, 4);
  segment.respond(200, { body: new ArrayBuffer(8) });
  handlers.get('fl')('fl', { frag });
  engine.destroy();
});

// The hold's length is the contract's (engine.js): 60 s. Pinned here as a number of its own, and the behaviour below
// counts its own 60 s — never the imported constant (a case that advances the clock BY the constant passes with any value:
// set to 10 min, every tier stayed green).
const HOLD_MS = 60_000;

test('the preparing hold is 60 s (the value, pinned apart from the behaviour that uses it)', () => {
  assert.equal(PREPARING_HOLD_MS, HOLD_MS);
});

test('engine: the 8 s rule is off only while the rung is being prepared — back with its first buffered fragment, and once its last preparing answer is 60 s old', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout', 'Date'] });
  let clock = Math.ceil(performance.now());
  t.mock.method(performance, 'now', () => clock);
  const pass = (ms) => {
    for (let left = ms; left > 0; left -= 1000) {
      clock += Math.min(1000, left);
      t.mock.timers.tick(Math.min(1000, left));
    }
  };
  const waiting = (frag) => frag.stats.loading.first === 0;
  // (1) Prepared, then buffered: the next fragment of the rung that gets no first byte for 8 s with the picture starving
  // steps down at 8 s, as on any rung (the old player kept the rule off for a minute after the last answer).
  const a = await loaded(t, { ahead: 0 });
  const first = a.loader(URL1080('300.m4s'), { level: 2, sn: 300 });
  const fragA = { type: 'main', level: 2, sn: 300, stats: first.stats };
  a.handlers.get('fg')('fg', { frag: fragA });
  answer503(first, { reason: 'preparing', readyInSeconds: 6 }, 4);
  pass(6000);
  assert.deepEqual(a.events.stepDown, [], 'kept while it is prepared');
  first.respond(200, { body: new ArrayBuffer(8) });
  a.handlers.get('fl')('fl', { frag: fragA });
  a.handlers.get('fb')('fb', { frag: fragA });
  const next = { type: 'main', level: 2, sn: 301, stats: { loading: { start: clock, first: 0 } } };
  a.handlers.get('fg')('fg', { frag: next });
  pass(7000);
  assert.ok(waiting(next));
  assert.deepEqual(a.events.stepDown, [], 'seven seconds: still waiting');
  pass(1000);
  assert.deepEqual(a.events.stepDown.map(({ from, to, reason }) => ({ from, to, reason })), [{ from: 2, to: 1, reason: 'waiting' }], 'the rung was prepared: 8 s, not 8 s + the hold');
  a.engine.destroy();

  // (2) Answered `preparing`, never buffered since, and then no answer at all (the request it asked dropped by a seek, the
  // next one hanging): the rule stays off for 60 s after that answer, then the hanging fragment steps down.
  const b = await loaded(t, { ahead: 0 });
  const asked = b.loader(URL1080('300.m4s'), { level: 2, sn: 300 });
  const fragB = { type: 'main', level: 2, sn: 300, stats: asked.stats };
  b.handlers.get('fg')('fg', { frag: fragB });
  const answeredAt = clock;
  answer503(asked, { reason: 'preparing', readyInSeconds: 90 }, 10);
  pass(2000);
  asked.abort?.();
  const far = { type: 'main', level: 2, sn: 500, stats: { loading: { start: clock, first: 0 } } };
  b.handlers.get('fg')('fg', { frag: far }); // a seek: another fragment of the same rung
  pass(57_000); // 59 s after its last preparing answer
  assert.deepEqual(b.events.stepDown, [], 'within the hold of its last preparing answer: kept, however long the wait');
  pass(2000); // 61 s after it
  assert.ok(clock - answeredAt > HOLD_MS);
  assert.deepEqual(b.events.stepDown.map(({ from, to, reason }) => ({ from, to, reason })), [{ from: 2, to: 1, reason: 'waiting' }], 'the hold ended: the wait is judged like any other');
  b.engine.destroy();
});

test('engine: a busy answer from the loader with little buffered steps down at once and drops the loads in flight; the left rung is out of Auto only for its block', async (t) => {
  const { engine, hls, events, loader } = await loaded(t, { ahead: 2 });
  const init = loader(URL1080('init/12.mp4'), { level: 2, sn: 'initSegment' });
  answer503(init, { reason: 'busy' }, 2);
  assert.deepEqual(hls.switches, [['nextAutoLevel', 1], ['nextLoadLevel', 1]]);
  assert.equal(hls.aborted, 1, 'the fragment in flight is dropped: the loader would keep asking the rung Auto left');
  assert.equal(hls.initAborted, 1, 'so is the init');
  assert.deepEqual(events.stepDown.map(({ from, to, reason }) => ({ from, to, reason })), [{ from: 2, to: 1, reason: 'answer' }]);
  assert.equal(hls.abrController.capacity.blocked(2), true);
  assert.equal(events.capacity[0].reason, 'busy');
  // hls.js itself never saw an error, so its fragmentError penalty never holds the rung (abr-controller.ts 985–989):
  assert.equal(hls.levels[2].fragmentError ?? 0, 0);
  engine.destroy();
});

test('engine: no_encoder on one rung removes it and steps down at once; indexes follow their variants; a lone rung shows the offline card', async (t) => {
  const { engine, hls, events, loader } = await loaded(t, { ahead: 30 });
  hls.abrController.capacity.block(0); // the 480's block must follow it to its new index (unchanged here)
  const segment = loader(URL1080('40.m4s'), { level: 2, sn: 40 });
  answer503(segment, { reason: 'no_encoder' }, 2);
  assert.deepEqual(hls.removed, [2], 'the 1080 leaves the ladder');
  assert.deepEqual(events.noEncoder, [{ variantId: 'v1080', to: 'v720', all: false, manual: false }]);
  assert.deepEqual(hls.switches, [['nextAutoLevel', 1], ['nextLoadLevel', 1]], 'at once, whatever is buffered (30 s here)');
  assert.equal(hls.aborted, 1);
  assert.deepEqual(engine.qualities.map((quality) => [quality.variantId, quality.level]), [['v480', 0], ['v720', 1]]);
  assert.deepEqual(events.manifest.at(-1).qualities.map((quality) => quality.variantId), ['v480', 'v720'], 'the player hears the new ladder');
  assert.equal(hls.abrController.capacity.blocked(0), true);
  engine.destroy();

  const lone = await loaded(t, { levels: () => romeo().slice(2) });
  answer503(lone.loader(URL1080('40.m4s'), { level: 0, sn: 40 }), { reason: 'no_encoder' }, 2);
  assert.deepEqual(lone.events.noEncoder, [{ variantId: 'v1080', to: null, all: true }]);
  assert.deepEqual(lone.hls.removed, []);
  lone.engine.destroy();

  const locked = await loaded(t, { auto: false });
  answer503(locked.loader(URL1080('40.m4s'), { level: 2, sn: 40 }), { reason: 'no_encoder' }, 2);
  assert.deepEqual(locked.events.noEncoder, [{ variantId: 'v1080', to: 'v720', all: false, manual: true }]);
  assert.equal(locked.hls.loadLevel, 1, 'a lock moves to the rung that plays now');
  locked.engine.destroy();
});

test('engine: no_encoder on the bottom rung goes to the best other rung that is not blocked; blocks follow their rung to its new index', async (t) => {
  const { engine, hls, events, loader } = await loaded(t, { ahead: 30 });
  hls.abrController.capacity.block(2); // the 1080 is out of Auto for a while
  answer503(loader(URL1080('40.m4s').replace('v1080', 'v480'), { level: 0, sn: 40 }), { reason: 'no_encoder' }, 2);
  assert.deepEqual(hls.removed, [0]);
  assert.deepEqual(events.noEncoder, [{ variantId: 'v480', to: 'v720', all: false, manual: false }], 'nothing below the 480: the best rung not blocked');
  assert.deepEqual(engine.qualities.map((quality) => quality.variantId), ['v720', 'v1080']);
  assert.equal(hls.abrController.capacity.blocked(1), true, 'the 1080 (now index 1) is still blocked');
  assert.equal(hls.abrController.capacity.blocked(0), false, 'the 720 (now index 0) is not');
  assert.deepEqual(hls.switches, [['nextAutoLevel', 0], ['nextLoadLevel', 0]]);
  engine.destroy();
});
