// Cluster playback in the player: segments a busy or unreachable server answers are asked again (never a lower
// rung for it), an unreachable server past the grace becomes a calm reconnect, and the stats overlay tells producers
// apart by their per-segment init and shows the buffer against its goal.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createRecoveryPolicy, createRetryRule, busyKind, UNREACHABLE_GRACE_MS } from '../../renderer/js/player/recovery.js';
import { createProducerLog, initKey } from '../../renderer/js/player/producers.js';
import { statsRows, parseServerTiming, createRequestRow } from '../../renderer/js/player/stats.js';
import { hlsConfig, guardInitLoads, VideoEngine, createSnacksAbr } from '../../renderer/js/player/engine.js';
import { acrossCodecFamilies } from '../../renderer/js/player/climb-model.js';

const hlsError = (extra = {}) => ({ source: 'hls', type: 'network', fatal: false, status: 0, details: 'fragLoadError', ...extra });
const FakeHls = { DefaultConfig: { abrController: class {} }, Events: {} };

// ---- Retry rule (hls.js LoadPolicy.errorRetry.shouldRetry) ---------------------------------------------------------

test('busy kinds: 503 is the server being busy, the shell\'s 502/504 an unreachable server, anything else neither', () => {
  assert.equal(busyKind(503), 'capacity');
  assert.equal(busyKind('503'), 'capacity');
  assert.equal(busyKind(502), 'unreachable');
  assert.equal(busyKind(504), 'unreachable');
  for (const status of [0, 200, 404, 410, 500, undefined, null]) assert.equal(busyKind(status), null, String(status));
});

test('retry rule: a 503 is asked again for as long as the server answers it, past hls.js\'s own retry count', () => {
  const rule = createRetryRule();
  const config = { maxNumRetry: 6 };
  for (const count of [0, 6, 50, 500]) assert.equal(rule.shouldRetry(config, count, false, { code: 503 }, false), true, `retry ${count}`);
});

test('retry rule: an unreachable server is asked again for the grace from its first answer; a fragment restarts the grace', () => {
  let now = 1_000;
  const rule = createRetryRule({ now: () => now });
  const config = { maxNumRetry: 6 };
  assert.equal(rule.shouldRetry(config, 0, false, { code: 502 }, true), true);
  now += UNREACHABLE_GRACE_MS - 1;
  assert.equal(rule.shouldRetry(config, 9, false, { code: 504 }, false), true, 'still inside the grace, whatever hls.js counted');
  now += 2;
  assert.equal(rule.shouldRetry(config, 10, false, { code: 502 }, true), false, 'past the grace: give up (the policy reconnects)');
  rule.success();
  assert.equal(rule.shouldRetry(config, 0, false, { code: 502 }, true), true, 'a fragment arrived meanwhile: a new grace');
});

test('retry rule: other answers and timeouts keep hls.js\'s own decision', () => {
  const rule = createRetryRule();
  assert.equal(rule.shouldRetry({}, 0, false, { code: 500 }, true), true);
  assert.equal(rule.shouldRetry({}, 7, false, { code: 500 }, false), false);
  assert.equal(rule.shouldRetry({}, 0, false, { code: 404 }, false), false);
  assert.equal(rule.shouldRetry({}, 0, true, { code: 503 }, false), false, 'a timeout is not a busy answer');
});

test('hls config: fragment and playlist loads both ask the retry rule; the fragment policy keeps its on-demand timings', () => {
  const calls = [];
  const retry = { shouldRetry: (...args) => { calls.push(args); return 'decided'; } };
  const config = hlsConfig(FakeHls, 12, { retry });
  const frag = config.fragLoadPolicy.default;
  assert.equal(frag.maxTimeToFirstByteMs, 30_000);
  assert.equal(frag.errorRetry.maxNumRetry, 6);
  assert.equal(frag.errorRetry.shouldRetry({}, 1, false, { code: 503 }, false), 'decided');
  assert.equal(config.playlistLoadPolicy.default.errorRetry.shouldRetry({}, 2, false, { code: 502 }, false), 'decided');
  assert.equal(config.playlistLoadPolicy.default.maxTimeToFirstByteMs, 10_000, "hls.js's own playlist timings");
  assert.equal(calls.length, 2);
  assert.equal(typeof hlsConfig(FakeHls, 0).fragLoadPolicy.default.errorRetry.shouldRetry, 'function', 'a rule of its own by default');
});

// ---- Recovery policy ------------------------------------------------------------------------------------------------

test('recovery: a busy or unreachable answer while hls.js retries is said, never escalated', () => {
  const policy = createRecoveryPolicy();
  assert.deepEqual(policy.decide(hlsError({ status: 503 }), { canLowerLevel: true }), { action: 'busy', kind: 'capacity' });
  assert.deepEqual(policy.decide(hlsError({ status: 502 }), { canLowerLevel: true }), { action: 'busy', kind: 'unreachable' });
  // However often: the ladder (startLoad → lowerLevel → fail) is untouched afterwards.
  for (let i = 0; i < 20; i += 1) policy.decide(hlsError({ status: 503 }), { canLowerLevel: true });
  assert.deepEqual(policy.decide(hlsError({ fatal: true, status: 500 }), { canLowerLevel: true }), { action: 'startLoad', delayMs: 1000 });
});

test('recovery: a 503 that went fatal after all loads again without counting; an unreachable server past the grace reconnects', () => {
  const policy = createRecoveryPolicy();
  for (let i = 0; i < 10; i += 1) {
    assert.deepEqual(policy.decide(hlsError({ fatal: true, status: 503 }), { canLowerLevel: true }), { action: 'startLoad', delayMs: 2000, kind: 'capacity' }, `attempt ${i}: loaded again, counted as a busy answer (the player's busy run)`);
  }
  assert.deepEqual(policy.decide(hlsError({ fatal: true, status: 502 }), { canLowerLevel: true }), { action: 'reconnect' });
  assert.deepEqual(policy.decide(hlsError({ fatal: true, status: 504 }), { canLowerLevel: true }), { action: 'reconnect' });
  // A fatal network error with no status (a timeout) keeps the old ladder.
  assert.deepEqual(createRecoveryPolicy().decide(hlsError({ fatal: true, status: 0 }), { canLowerLevel: true }), { action: 'startLoad', delayMs: 1000 });
});

test('recovery: gone sessions, auth and burn-in still win over busy handling', () => {
  const policy = createRecoveryPolicy();
  assert.deepEqual(policy.decide(hlsError({ status: 410 })), { action: 'probeGone' });
  assert.deepEqual(policy.decide(hlsError({ status: 422 })), { action: 'burnInUnavailable' });
  assert.deepEqual(policy.decide(hlsError({ status: 401 })), { action: 'auth' });
  // Direct Play's own element errors are not segment answers.
  assert.equal(createRecoveryPolicy().decide({ source: 'video', type: 'network', fatal: true, status: 503 }).action, 'reload');
});

// ---- Producer log ---------------------------------------------------------------------------------------------------

const bytes = (...values) => Uint8Array.from(values);

test('init keys: same bytes → same key, different bytes → different keys; strings pass through', () => {
  assert.equal(initKey(bytes(1, 2, 3)), initKey(bytes(1, 2, 3)));
  assert.notEqual(initKey(bytes(1, 2, 3)), initKey(bytes(1, 2, 4)));
  assert.notEqual(initKey(bytes(1, 2, 3)), initKey(bytes(1, 2, 3, 0)), 'length is part of the key');
  assert.equal(initKey('k1'), 'k1');
  assert.equal(initKey(null), null);
});

test('producer log: producers lettered in first-seen order per rung; the run start is "since"', () => {
  const log = createProducerLog();
  const vt = bytes(9, 9, 1); const x264 = bytes(7, 7, 2);
  log.appended({ sn: 0, start: 0, duration: 5, level: 1, init: vt });
  log.appended({ sn: 1, start: 5, duration: 5, level: 1, init: vt });
  log.appended({ sn: 2, start: 10, duration: 5, level: 1, init: x264 });
  log.appended({ sn: 3, start: 15, duration: 5, level: 1, init: x264 });
  log.appended({ sn: 4, start: 20, duration: 5, level: 1, init: vt });
  assert.deepEqual(log.at(3), { letter: 'A', count: 2, since: 0, level: 1, others: [{ letter: 'B', lastSeen: 20 }] });
  assert.deepEqual(log.at(12.5), { letter: 'B', count: 2, since: 10, level: 1, others: [{ letter: 'A', lastSeen: 25 }] });
  assert.deepEqual(log.at(17), { letter: 'B', count: 2, since: 10, level: 1, others: [{ letter: 'A', lastSeen: 25 }] });
  assert.deepEqual(log.at(21), { letter: 'A', count: 2, since: 20, level: 1, others: [{ letter: 'B', lastSeen: 20 }] }, 'back to A: a new run');
  assert.equal(log.at(25), null, 'nothing appended there');
  // Another rung is another encode: its producers are lettered on their own.
  log.appended({ sn: 5, start: 25, duration: 5, level: 0, init: x264 });
  assert.deepEqual(log.at(26), { letter: 'A', count: 1, since: 25, level: 0, others: [] });
  assert.equal(log.count(1), 2);
  log.reset();
  assert.equal(log.at(3), null);
  assert.equal(log.count(1), 0);
});

test('producer log: a segment appended again (seek back, re-fetch) replaces its range; bad input is ignored', () => {
  const log = createProducerLog();
  log.appended({ sn: 7, start: 35, duration: 5, level: 2, init: 'a' });
  log.appended({ sn: 7, start: 35, duration: 5, level: 2, init: 'b' });
  assert.deepEqual(log.at(36), { letter: 'B', count: 2, since: 35, level: 2, others: [] });
  log.appended({ sn: 8, start: Number.NaN, duration: 5, level: 2, init: 'a' });
  log.appended({ sn: 9, start: 45, duration: 0, level: 2, init: 'a' });
  log.appended({ sn: 10, start: 50, duration: 5, level: 2, init: null });
  assert.equal(log.at(46), null);
  assert.equal(log.at(51), null);
  assert.equal(log.at(Number.NaN), null);
});

// ---- Stats overlay ----------------------------------------------------------------------------------------------------

test('stats rows: on a cluster, the producer of the segment on screen and the buffer against its goal', () => {
  const session = { sessionId: 'ps_0123456789abcdefghij', method: 'transcode', transcode: { reason: 'video codec mpeg2video is transcoded', nodes: ['node-3415a3dc', 'node-828476f9'] } };
  const map = Object.fromEntries(statsRows({ session, bufferAhead: 41.46, bufferGoal: 60, producer: { letter: 'B', count: 2, since: 84, level: 1, others: [{ letter: 'A', lastSeen: 84 }] } }).map((row) => [row.label, row.value]));
  assert.equal(map.Machines, 'node-3415a3dc, node-828476f9 (at start)', 'opaque labels as the server gives them, eligible when the stream started');
  assert.equal(map['Made by'], 'Machine B of 2 · since 1:24', 'A handed over to B just now: nothing to mark');
  assert.equal(map.Buffer, '41.5 s ahead · goal 60 s');
  const lost = Object.fromEntries(statsRows({ session, producer: { letter: 'B', count: 2, since: 84, others: [{ letter: 'A', lastSeen: 80 }] } }).map((row) => [row.label, row.value]));
  assert.equal(lost['Made by'], 'Machine B of 2 · since 1:24 · A not seen since 1:20', 'a machine that stopped making the rung (a node lost)');
  const rows = statsRows({ session, bufferAhead: 3, bufferGoal: 60, producer: { letter: 'B', count: 2, since: 84 } }).map((row) => row.label);
  assert.equal(rows.indexOf('Made by'), rows.indexOf('Machines') + 1, 'next to the machines');
});

test('stats rows: no producer row without cluster nodes or before a segment is known; no goal on Direct Play', () => {
  const local = Object.fromEntries(statsRows({ session: { method: 'transcode', transcode: { nodes: [] } }, producer: { letter: 'A', count: 1, since: 0 }, bufferAhead: 5, bufferGoal: 60 }).map((row) => [row.label, row.value]));
  assert.equal(local['Made by'], undefined);
  assert.equal(local['Encoding on'], 'This server');
  const unknown = Object.fromEntries(statsRows({ session: { method: 'transcode', transcode: { nodes: ['node-1'] } }, producer: null }).map((row) => [row.label, row.value]));
  assert.equal(unknown['Made by'], undefined);
  const direct = Object.fromEntries(statsRows({ session: { method: 'directPlay' }, bufferAhead: 12, bufferGoal: null }).map((row) => [row.label, row.value]));
  assert.equal(direct.Buffer, '12.0 s ahead');
});

// ---- Per-segment init guard (hls.js 1.7.3 stream controller) --------------------------------------------------------

/** A stand-in for hls.js's _loadInitSegment: each call is a request the test settles by hand. */
function fakeController() {
  const requests = [];
  const controller = {
    _loadInitSegment(initFrag) {
      let settle;
      const promise = new Promise((resolve, reject) => { settle = { resolve, reject }; });
      requests.push({ initFrag, ...settle, promise });
      return promise;
    },
  };
  return { controller, requests };
}
const flush = () => new Promise((resolve) => setImmediate(resolve));

test('init guard: a second request for the init still on its way shares it (no abort, no new request)', async () => {
  const { controller, requests } = fakeController();
  assert.equal(guardInitLoads(controller), true);
  assert.equal(guardInitLoads(controller), false, 'installed once');
  const init = { sn: 'initSegment', relurl: 'init/1171.mp4' };
  const first = controller._loadInitSegment(init);
  const second = controller._loadInitSegment(init);
  assert.equal(first, second);
  assert.equal(requests.length, 1);
  requests[0].resolve({ frag: init, payload: 'bytes' });
  assert.deepEqual(await second, { frag: init, payload: 'bytes' });
  controller._loadInitSegment(init);
  assert.equal(requests.length, 2, 'settled: the next call loads again');
});

test('init guard: an init superseded by another settles nowhere, so its abort cannot reach the new fragment', async () => {
  const { controller, requests } = fakeController();
  guardInitLoads(controller);
  const old = { relurl: 'init/1249.mp4' };
  const fresh = { relurl: 'init/1171.mp4' };
  let oldSettled = false;
  controller._loadInitSegment(old).then(() => { oldSettled = true; }, () => { oldSettled = true; });
  const next = controller._loadInitSegment(fresh);
  requests[0].reject(Object.assign(new Error('Aborted'), { data: { details: 'aborted' } }));
  await flush();
  assert.equal(oldSettled, false, 'the superseded init neither rejects (which would abort the fragment loader) nor resolves');
  requests[1].reject(new Error('503'));
  await assert.rejects(next, /503/, 'the current init still reports its own failure (hls.js retries it)');
});

test('init guard: without the hls.js method it does nothing', () => {
  assert.equal(guardInitLoads(null), false);
  assert.equal(guardInitLoads({}), false);
});

// ---- Audio switch while playing ----------------------------------------------------------------------------------------

test('engine: the viewer\'s audio switch uses hls.js nextAudioTrack (no flush, no stall); the load-time choice audioTrack', async () => {
  const handlers = new Map();
  const tracks = [
    { id: 0, name: 'English', url: 'http://x/api/media/v1/playback/sessions/ps_s/audio/1/p1/index.m3u8' },
    { id: 1, name: 'Spanish', url: 'http://x/api/media/v1/playback/sessions/ps_s/audio/2/p1/index.m3u8' },
  ];
  const set = [];
  class Hls {
    static Events = { MANIFEST_PARSED: 'm', LEVEL_SWITCHED: 'ls', LEVEL_SWITCHING: 'lsg', AUDIO_TRACK_SWITCHED: 'a', FRAG_LOADED: 'fl', FRAG_BUFFERED: 'fb', BUFFER_APPENDING: 'ba', ERROR: 'e' };
    static DefaultConfig = { abrController: class {} };
    constructor(config) { this.config = config; this.levels = [{ uri: 'http://x/api/media/v1/playback/sessions/ps_s/video/720/p1/index.m3u8', height: 720, bitrate: 3e6 }]; this.audioTracks = tracks; this.allAudioTracks = tracks; this.firstLevel = 0; this.track = 0; }
    get audioTrack() { return this.track; }
    set audioTrack(id) { set.push(['audioTrack', id]); this.track = id; }
    get nextAudioTrack() { return this.track; }
    set nextAudioTrack(id) { set.push(['nextAudioTrack', id]); this.track = id; }
    on(event, fn) { handlers.set(event, fn); }
    loadSource() {} attachMedia() {} startLoad() {} destroy() {}
  }
  const video = { preload: '', currentTime: 0, buffered: { length: 0 }, play: () => Promise.resolve(), pause() {}, addEventListener() {}, removeAttribute() {}, load() {} };
  const engine = new VideoEngine(video, { loadHls: async () => Hls, decodes: async () => true });
  await engine.load({ method: 'transcode', playbackUrl: '/m.m3u8', audioTracks: [] }, { audioIndex: 2, autoplay: false });
  await handlers.get('m')();
  assert.deepEqual(set, [['audioTrack', 1]], 'chosen before loading: a plain selection');
  set.length = 0;
  assert.equal(engine.setAudio(1), true);
  assert.deepEqual(set, [['nextAudioTrack', 0]], 'while playing: switch without flushing what plays');
  assert.equal(engine.audioIndex, 1);
  set.length = 0;
  engine.setAudio(1);
  assert.deepEqual(set, [], 'already that track');
});

// ---- ABR across codec families -----------------------------------------------------------------------------------------

const ladder = () => [
  { height: 480, bitrate: 1.5e6, codecSet: 'avc1,mp4a' },
  { height: 720, bitrate: 4e6, codecSet: 'avc1,mp4a' },
  { height: 1080, bitrate: 12e6, codecSet: 'hvc1,mp4a' },
];

test('across codec families: the decision sees one family, every level keeps its own codecSet afterwards', () => {
  const levels = ladder();
  const seen = acrossCodecFamilies(levels, 'avc1,mp4a', () => levels.map((level) => level.codecSet));
  assert.deepEqual(seen, ['avc1,mp4a', 'avc1,mp4a', 'avc1,mp4a']);
  assert.deepEqual(levels.map((level) => level.codecSet), ['avc1,mp4a', 'avc1,mp4a', 'hvc1,mp4a']);
  assert.throws(() => acrossCodecFamilies(levels, 'avc1,mp4a', () => { throw new Error('boom'); }), /boom/);
  assert.equal(levels[2].codecSet, 'hvc1,mp4a', 'restored after a throw too');
  assert.equal(acrossCodecFamilies(null, 'x', () => 7), 7);
  assert.equal(acrossCodecFamilies(levels, null, () => 8), 8);
});

test('Snacks ABR: Auto climbs from the H.264 rungs back to an HEVC top rung (hls.js alone stays in the family)', () => {
  // A stand-in for hls.js 1.7's findBestLevel: the highest level the estimate carries, of the current level's family.
  class FamilyAbr {
    constructor(hls) { this.hls = hls; this.lastLoadedFragLevel = -1; }
    findBestLevel(bw) {
      const levels = this.hls.levels;
      const family = levels[this.lastLoadedFragLevel]?.codecSet;
      for (let i = levels.length - 1; i >= 0; i -= 1) if ((!family || levels[i].codecSet === family) && levels[i].bitrate <= bw) return i;
      return 0;
    }
  }
  const Hls = { DefaultConfig: { abrController: FamilyAbr }, Events: {} };
  const SnacksAbr = createSnacksAbr(Hls);
  const hls = { levels: ladder(), loadLevel: 1, config: {}, on() {} };
  const plain = new FamilyAbr(hls);
  plain.lastLoadedFragLevel = 1;
  assert.equal(plain.findBestLevel(50e6), 1, 'hls.js on its own: stuck at 720 (H.264)');
  const abr = new SnacksAbr(hls);
  abr.lastLoadedFragLevel = 1;
  assert.equal(abr.findBestLevel(50e6), 2, 'Snacks: back to the HEVC 1080 rung');
  assert.equal(abr.findBestLevel(5e6), 1, 'the estimate still rules');
  assert.equal(hls.levels[2].codecSet, 'hvc1,mp4a');
  abr.lastLoadedFragLevel = -1;
  assert.equal(abr.findBestLevel(50e6), 2, 'first choice: hls.js decides as it would');
});

test('producer log and stats: a producer that names itself (X-Snacks-Producer) is shown by name — "This server" for local', () => {
  const log = createProducerLog();
  log.appended({ sn: 0, start: 0, duration: 4, level: 1, init: 'init-a', producer: 'node-1a2b3c4d' });
  log.appended({ sn: 1, start: 4, duration: 4, level: 1, init: 'init-a', producer: 'node-1a2b3c4d' });
  log.appended({ sn: 2, start: 8, duration: 4, level: 1, init: 'init-a', producer: 'local' });
  const local = log.at(9);
  assert.deepEqual({ letter: local.letter, name: local.name, count: local.count, since: local.since }, { letter: 'B', name: 'local', count: 2, since: 8 },
    'same init bytes, two producers: the header tells them apart');
  assert.deepEqual(local.others, [{ letter: 'A', name: 'node-1a2b3c4d', lastSeen: 8 }]);
  const solo = Object.fromEntries(statsRows({ session: { method: 'transcode' }, producer: local }).map((row) => [row.label, row.value]));
  assert.equal(solo['Made by'], 'This server · since 0:08', 'a named producer is shown without cluster nodes too');
  assert.equal(solo['Encoding on'], undefined);
  const node = Object.fromEntries(statsRows({ session: { method: 'transcode', transcode: { nodes: ['node-1a2b3c4d', 'node-77'] } }, producer: log.at(5) }).map((row) => [row.label, row.value]));
  assert.equal(node['Made by'], 'node-1a2b3c4d · since 0:00');
  assert.equal(node.Machines, 'node-1a2b3c4d, node-77 (at start)');
  log.remap((level) => (level === 1 ? 0 : -1));
  assert.equal(log.at(9).level, 0, 'a rung removed below it: its producers follow the new index');
  log.remap(() => -1);
  assert.equal(log.at(9), null);
});

test('Playback info: where each kind of request\'s time went — to its first byte, in the app and upstream (the proxy\'s Server-Timing), then the transfer', () => {
  const rows = Object.fromEntries(statsRows({ session: { method: 'transcode' }, requests: [
    { kind: 'master', ttfbMs: 55, appMs: 14, upstreamMs: 41, transferMs: 2 },
    { kind: 'fragment', ttfbMs: 840, appMs: 3, upstreamMs: 837, transferMs: 12 },
    { kind: 'audioInit', ttfbMs: 20, appMs: null, upstreamMs: null, transferMs: null },
  ] }).map((row) => [row.label, row.value]));
  assert.equal(rows.Master, 'first byte 55 ms (app 14 · server 41) · transfer 2 ms');
  assert.equal(rows['Video segment'], 'first byte 840 ms (app 3 · server 837) · transfer 12 ms');
  assert.equal(rows['Audio init'], 'first byte 20 ms', 'an older shell without Server-Timing: the first byte alone');
  assert.equal(rows['Video playlist'], undefined, 'nothing asked yet: no row');
});

test('Playback info: the server\'s own part of a request (its Server-Timing entries after the proxy\'s two) and the session start\'s row (the server\'s `create;dur=` entry)', () => {
  assert.deepEqual(parseServerTiming('proxy;dur=1.5, upstream;dur=3125.2, create;dur=3124.7'), { proxyMs: 1.5, upstreamMs: 3125.2, server: [{ name: 'create', durMs: 3124.7 }] });
  assert.deepEqual(parseServerTiming('proxy;dur=0.4, upstream;dur=40, cache;desc="hit", db;desc=x;dur=2'), { proxyMs: 0.4, upstreamMs: 40, server: [{ name: 'db', durMs: 2 }] }, 'an entry without a duration is left out; dur= anywhere in its parameters');
  assert.deepEqual(parseServerTiming(null), { proxyMs: null, upstreamMs: null, server: [] });
  assert.deepEqual(parseServerTiming('garbage;;, ;dur=3, x;dur=abc'), { proxyMs: null, upstreamMs: null, server: [] }, 'never throws');
  const create = createRequestRow({ header: 'proxy;dur=1.5, upstream;dur=3125.2, create;dur=3124.7', totalMs: 3140.4 });
  assert.deepEqual(create, { kind: 'create', ttfbMs: 3140, upstreamMs: 3125, appMs: 15, transferMs: null, serverOwn: [{ name: 'create', durMs: 3124.7 }] });
  assert.equal(createRequestRow(null), null, 'no create timing: no row');
  assert.deepEqual(createRequestRow({ header: null, totalMs: 80 }), { kind: 'create', ttfbMs: 80, upstreamMs: null, appMs: null, transferMs: null, serverOwn: [] }, 'an older shell: the time alone');
  const rows = Object.fromEntries(statsRows({ session: { method: 'transcode' }, requests: [
    create,
    { kind: 'master', ttfbMs: 3420, appMs: 4, upstreamMs: 3416, transferMs: 1, serverOwn: [{ name: 'hold', durMs: 3390.4 }, { name: 'render', durMs: 12 }] },
    { kind: 'fragment', ttfbMs: 840, appMs: 3, upstreamMs: 837, transferMs: 12, serverOwn: [] },
  ] }).map((row) => [row.label, row.value]));
  assert.equal(rows['Session start'], 'answered in 3140 ms (app 15 · server 3125, its own: create 3125)', 'the server\'s own time beside the proxy\'s split; timed to the whole answer');
  assert.equal(rows.Master, 'first byte 3420 ms (app 4 · server 3416, its own: hold 3390, render 12) · transfer 1 ms');
  assert.equal(rows['Video segment'], 'first byte 840 ms (app 3 · server 837) · transfer 12 ms', 'no own entries: as before');
  const labels = statsRows({ session: { method: 'transcode' }, requests: [{ kind: 'fragment', ttfbMs: 1 }, create] }).map((row) => row.label);
  assert.ok(labels.indexOf('Session start') < labels.indexOf('Video segment'), 'the session start first, in the order of a start');
});

test('retry rule: a variant or audio PLAYLIST keeps the unreachable grace as a fragment does — asked again inside it whatever hls.js counted — while only the master is left to hls.js\'s own decision', () => {
  let now = 1_000;
  const rule = createRetryRule({ now: () => now });
  const config = { maxNumRetry: 2 };
  assert.equal(rule.shouldRetry(config, 0, false, { code: 502 }, true, 'playlist'), true);
  now += UNREACHABLE_GRACE_MS - 1;
  assert.equal(rule.shouldRetry(config, 9, false, { code: 504 }, false, 'playlist'), true, 'a playlist inside the grace: asked again, past hls.js\'s count');
  now += 2;
  assert.equal(rule.shouldRetry(config, 10, false, { code: 502 }, true, 'playlist'), false, 'past the grace: given up (the policy reconnects)');
  rule.success();
  assert.equal(rule.shouldRetry(config, 9, false, { code: 502 }, false, 'master'), false, 'the master: hls.js\'s own decision (no grace)');
  assert.equal(rule.shouldRetry(config, 0, false, { code: 502 }, true, 'master'), true);
});
