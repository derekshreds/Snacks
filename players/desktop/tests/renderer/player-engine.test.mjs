// Device profile facts and the video engine's hls.js wiring: on-demand
// config + custom ABR, levels/audio resolved by URL, level lock, Auto, lower rung,
// normalized errors.
import test from 'node:test';
import assert from 'node:assert/strict';
import { buildDeviceProfile, withoutDirectPlay, getDeviceProfile } from '../../renderer/js/player/device-profile.js';
import { VideoEngine, hlsConfig, createSnacksAbr, bufferedAhead, chooseStartLevel, decodesLevel } from '../../renderer/js/player/engine.js';
import { initSegment, mediaSegment } from './fixtures/fmp4.mjs';

// ---- Device profile -----------------------------------------------------------------------

/** Electron 43 / Chromium 150 on macOS as measured in a prototype. */
function electronEnv(overrides = {}) {
  const playable = [
    'video/mp4', 'video/quicktime', 'video/x-matroska', 'video/webm',
    'video/mp4; codecs="avc1.640028"', 'video/mp4; codecs="hvc1.1.6.L120.90"', 'video/mp4; codecs="av01.0.08M.08"', 'video/webm; codecs="vp9"',
    'audio/mp4; codecs="mp4a.40.2"', 'audio/mpeg', 'audio/webm; codecs="opus"', 'audio/flac',
    // canPlayType claims these, but they direct-play silently: they must never be offered.
    'audio/mp4; codecs="ac-3"', 'audio/mp4; codecs="ec-3"',
  ];
  const mse = new Set([
    'video/mp4; codecs="avc1.640034"', 'video/mp4; codecs="hvc1.2.4.L153.B0"', 'video/mp4; codecs="av01.0.13M.10"', 'video/mp4; codecs="vp09.02.51.10"',
    'audio/mp4; codecs="mp4a.40.2"', 'audio/mp4; codecs="mp4a.69"', 'audio/mp4; codecs="opus"', 'audio/mp4; codecs="flac"',
  ]);
  return {
    canPlayType: (mime) => (playable.includes(mime) ? 'probably' : ''),
    isTypeSupported: (mime) => mse.has(mime),
    decodingInfo: async () => ({ supported: true, smooth: true, powerEfficient: true }),
    hdrDisplay: true,
    audioTrackSwitching: true,
    maxAudioChannels: 6,
    ...overrides,
  };
}

test('device profile: Electron facts — matroska direct play, no AC-3/E-AC-3/DTS, HDR on an HDR display', async () => {
  const profile = await buildDeviceProfile(electronEnv());
  assert.deepEqual(profile.directPlay, {
    containers: ['mp4', 'mov', 'matroska', 'webm'],
    videoCodecs: ['h264', 'hevc', 'av1', 'vp9'],
    audioCodecs: ['aac', 'mp3', 'opus', 'flac'],
  });
  assert.deepEqual(profile.mse.videoCodecs, [
    { codec: 'h264', maxLevel: 52 }, { codec: 'hevc', maxBitDepth: 10 }, { codec: 'av1', maxBitDepth: 10 }, { codec: 'vp9', maxBitDepth: 10 },
  ]);
  assert.deepEqual(profile.mse.audioCodecs, ['aac', 'mp3', 'opus', 'flac']);
  assert.deepEqual(profile.hdr, ['hdr10', 'hlg', 'hdr10plus']);
  assert.equal(profile.maxWidth, 3840);
  assert.equal(profile.maxHeight, 2160);
  assert.equal(profile.maxAudioChannels, 6);
  assert.equal(profile.audioTrackSwitching, true);
});

test('device profile: SDR display → no HDR (server tone-maps); no 4K decoder → 1080p ceiling', async () => {
  const sdr = await buildDeviceProfile(electronEnv({ hdrDisplay: false }));
  assert.deepEqual(sdr.hdr, []);
  const configs = [];
  const small = await buildDeviceProfile(electronEnv({
    hdrDisplay: false,
    decodingInfo: async (config) => {
      configs.push(config);
      return { supported: config.video.width < 3840 };
    },
  }));
  assert.equal(small.maxWidth, 1920);
  assert.equal(small.maxHeight, 1080);
  assert.equal(configs[0].type, 'media-source');
});

test('device profile: HDR probes use decodingInfo; without it only HDR10/HLG are trusted', async () => {
  const seen = [];
  const partial = await buildDeviceProfile(electronEnv({
    decodingInfo: async (config) => {
      seen.push(config.video);
      return { supported: config.video.transferFunction !== 'hlg' };
    },
  }));
  assert.deepEqual(partial.hdr, ['hdr10', 'hdr10plus']);
  assert.ok(seen.some((video) => video.transferFunction === 'pq' && video.colorGamut === 'rec2020'));
  const noCaps = await buildDeviceProfile(electronEnv({ decodingInfo: null }));
  assert.deepEqual(noCaps.hdr, ['hdr10', 'hlg']);
  // HEVC Main10 missing from MSE → no HDR passthrough at all.
  const no10 = await buildDeviceProfile(electronEnv({ isTypeSupported: (mime) => mime.includes('avc1') || mime.includes('mp4a') }));
  assert.deepEqual(no10.hdr, []);
  assert.deepEqual(no10.mse.videoCodecs, [{ codec: 'h264', maxLevel: 52 }]);
});

test('device profile: probes that throw count as unsupported; channels snap to 2/6/8', async () => {
  const broken = await buildDeviceProfile({
    canPlayType: () => {
      throw new Error('boom');
    },
    isTypeSupported: () => {
      throw new Error('boom');
    },
    decodingInfo: async () => {
      throw new Error('boom');
    },
    hdrDisplay: true,
    audioTrackSwitching: false,
    maxAudioChannels: 'x',
  });
  assert.deepEqual(broken.directPlay, { containers: [], videoCodecs: [], audioCodecs: [] });
  assert.deepEqual(broken.mse, { videoCodecs: [], audioCodecs: [] });
  assert.deepEqual(broken.hdr, []);
  assert.equal(broken.maxAudioChannels, 2);
  assert.equal(broken.audioTrackSwitching, false);
  assert.equal((await buildDeviceProfile(electronEnv({ maxAudioChannels: 8 }))).maxAudioChannels, 8);
  assert.equal((await buildDeviceProfile(electronEnv({ maxAudioChannels: 7 }))).maxAudioChannels, 6);
});

test('getDeviceProfile: "Always SDR" presents an HDR display as SDR; the probe is redone when that changes', async () => {
  const saved = { document: globalThis.document, MediaSource: globalThis.MediaSource, matchMedia: globalThis.matchMedia };
  let probes = 0;
  globalThis.document = { createElement: () => ({ canPlayType: () => { probes += 1; return 'probably'; } }) };
  globalThis.MediaSource = { isTypeSupported: () => true };
  globalThis.matchMedia = () => ({ matches: true });
  try {
    const hdr = await getDeviceProfile();
    assert.deepEqual(hdr.hdr, ['hdr10', 'hlg'], 'no MediaCapabilities in node: the HDR display is trusted for HDR10/HLG');
    const sdr = await getDeviceProfile({ preferSdr: true });
    assert.deepEqual(sdr.hdr, []);
    assert.deepEqual(sdr.mse, hdr.mse, 'only the dynamic range changes');
    const again = probes;
    assert.deepEqual((await getDeviceProfile({ preferSdr: true })).hdr, [], 'cached while the answer is the same');
    assert.equal(probes, again);
    sdr.hdr.push('mutated');
    assert.deepEqual((await getDeviceProfile({ preferSdr: true })).hdr, [], 'callers get copies');
  } finally {
    Object.assign(globalThis, saved);
    for (const key of Object.keys(saved)) if (saved[key] === undefined) delete globalThis[key];
  }
});

test('withoutDirectPlay keeps MSE and drops every Direct Play capability', async () => {
  const profile = await buildDeviceProfile(electronEnv());
  const hls = withoutDirectPlay(profile);
  assert.deepEqual(hls.directPlay, { containers: [], videoCodecs: [], audioCodecs: [] });
  assert.deepEqual(hls.mse, profile.mse);
  assert.equal(profile.directPlay.containers.length, 4, 'the original is untouched');
});

// ---- hls.js config and ABR -------------------------------------------------------------------

class BaseAbr {
  constructor(hls) {
    this.hls = hls;
    this.recorded = [];
    this._abandonRulesCheck = () => 'abandon';
  }

  onFragBuffered(event, data) {
    this.recorded.push(['buffered', data.frag.stats.loading.start]);
  }

  onFragLoaded(event, data) {
    this.recorded.push(['loaded', data.frag.stats.loading.start]);
    data.frag.stats.loading.start = -1; // the base class may mutate; the subclass restores
  }
}

const Events = {
  MANIFEST_PARSED: 'hlsManifestParsed', LEVEL_SWITCHED: 'hlsLevelSwitched', AUDIO_TRACK_SWITCHED: 'hlsAudioTrackSwitched',
  FRAG_BUFFERED: 'hlsFragBuffered', ERROR: 'hlsError', BUFFER_APPENDING: 'hlsBufferAppending', LEVEL_SWITCHING: 'hlsLevelSwitching',
};

test('hls config: on-demand tuning', () => {
  const Hls = { DefaultConfig: { abrController: BaseAbr } };
  const config = hlsConfig(Hls, 812);
  assert.equal(config.startPosition, 812);
  assert.equal(config.autoStartLoad, false);
  assert.equal(config.testBandwidth, false);
  assert.equal(config.fragLoadPolicy.default.maxTimeToFirstByteMs, 30_000);
  assert.equal(config.fragLoadPolicy.default.timeoutRetry.maxNumRetry, 2);
  assert.equal(config.fragLoadPolicy.default.errorRetry.maxNumRetry, 6);
  assert.ok(config.abrEwmaDefaultEstimateMax >= 20_000_000);
  assert.ok(Object.prototype.isPrototypeOf.call(BaseAbr, config.abrController));
});

test('custom ABR: never abandons, measures bandwidth from the first byte', () => {
  const Abr = createSnacksAbr({ DefaultConfig: { abrController: BaseAbr } });
  const abr = new Abr({});
  assert.equal(abr._abandonRulesCheck(), undefined, 'emergency abandon is disabled');
  const stats = { loading: { start: 100, first: 4100, end: 4300 } };
  abr.onFragBuffered('e', { frag: { stats } });
  assert.deepEqual(abr.recorded.at(-1), ['buffered', 4100], 'encode wait is not counted as slow network');
  const loaded = { loading: { start: 100, first: 4100 } };
  abr.onFragLoaded('e', { frag: { stats: loaded } });
  assert.equal(loaded.loading.start, 100, 'restored after the base class ran');
  const parts = { loaded: 10, loading: { start: 5, first: 9 } };
  abr.onFragBuffered('e', { frag: { stats: { loading: { start: 0, first: 0 } } }, part: { stats: parts } });
  assert.equal(parts.loading.start, 9);
});

// ---- VideoEngine with a fake hls.js and <video> ------------------------------------------------

function fakeVideo() {
  const listeners = new Map();
  return {
    currentTime: 0,
    paused: true,
    readyState: 0,
    buffered: { length: 0, start: () => 0, end: () => 0 },
    attributes: {},
    plays: 0,
    play() {
      this.plays += 1;
      return Promise.resolve();
    },
    pause() {},
    load() {},
    removeAttribute(name) {
      delete this.attributes[name];
    },
    addEventListener(type, fn, options) {
      listeners.set(type, fn);
      options?.signal?.addEventListener('abort', () => listeners.delete(type));
    },
    emit(type) {
      listeners.get(type)?.();
    },
    getVideoPlaybackQuality: () => ({ droppedVideoFrames: 1, totalVideoFrames: 100 }),
  };
}

function fakeHlsClass() {
  const instances = [];
  class FakeHls {
    static Events = Events;

    static DefaultConfig = { abrController: BaseAbr };

    static version = '1.7.3';

    constructor(config) {
      this.config = config;
      this.handlers = new Map();
      this.firstLevel = 1;
      this.startLevel = -1;
      this.loadLevel = -1;
      this.currentLevel = -1;
      this.nextLevel = -1;
      this.audioTrack = 0;
      this.autoLevelEnabled = true;
      this.started = null;
      // Sorted by hls.js (ascending), not in master order: resolve by URL.
      this.levels = [
        { uri: 'http://x/api/media/v1/playback/sessions/ps_s/video/480/p1/index.m3u8', height: 480, bitrate: 1.2e6, videoCodec: 'avc1.64001e', audioCodec: 'mp4a.40.2' },
        { uri: 'http://x/api/media/v1/playback/sessions/ps_s/video/720/p1/index.m3u8', height: 720, bitrate: 3e6, videoCodec: 'avc1.64001f' },
        { url: ['http://x/api/media/v1/playback/sessions/ps_s/video/orig/p1/index.m3u8'], height: 1080, bitrate: 8e6, videoCodec: 'avc1.640028' },
      ];
      this.audioTracks = [
        { id: 0, name: 'English', url: 'http://x/api/media/v1/playback/sessions/ps_s/audio/1/p1/index.m3u8' },
        { id: 1, name: 'Spanish', url: 'http://x/api/media/v1/playback/sessions/ps_s/audio/2/p1/index.m3u8' },
      ];
      this.destroyed = false;
      instances.push(this);
    }

    on(event, fn) {
      this.handlers.set(event, fn);
    }

    emit(event, data = {}) {
      return this.handlers.get(event)?.(event, data);
    }

    loadSource(url) {
      this.source = url;
    }

    attachMedia(video) {
      this.media = video;
    }

    startLoad(position) {
      this.started = position;
    }

    recoverMediaError() {
      this.recovered = (this.recovered ?? 0) + 1;
    }

    swapAudioCodec() {
      this.swapped = true;
    }

    destroy() {
      this.destroyed = true;
    }
  }
  return { FakeHls, instances };
}

async function loadedEngine({ variantId = null, audioIndex = null, decodes = async () => true, startPosition = 812 } = {}) {
  const { FakeHls, instances } = fakeHlsClass();
  const video = fakeVideo();
  const engine = new VideoEngine(video, { loadHls: async () => FakeHls, decodes });
  const events = [];
  for (const type of ['manifest', 'variant', 'audio', 'error', 'healthy']) engine.on(type, (value) => events.push([type, value]));
  const session = { method: 'directStream', playbackUrl: '/api/media/v1/playback/sessions/ps_s/master.m3u8', audioTracks: [] };
  await engine.load(session, { startPosition, variantId, audioIndex });
  const hls = instances[0];
  await hls.emit(Events.MANIFEST_PARSED);
  return { engine, hls, video, events, FakeHls, instances };
}

test('engine: Auto starts on the Original when it decodes, loading starts at the position after the manifest', async () => {
  const { engine, hls, video, events } = await loadedEngine();
  assert.equal(hls.source, '/api/media/v1/playback/sessions/ps_s/master.m3u8');
  assert.equal(hls.media, video);
  assert.equal(hls.config.startPosition, 812);
  assert.equal(hls.started, 812);
  assert.equal(hls.startLevel, 2, 'the Original (resolved by URL), not hls.js\'s pick');
  assert.equal(hls.loadLevel, -1, 'still Auto');
  assert.equal(video.plays, 1, 'autoplay');
  const manifest = events.find(([type]) => type === 'manifest')[1];
  assert.deepEqual(manifest.qualities.map((q) => q.variantId), ['480', '720', 'orig']);
  assert.deepEqual(manifest.audio.map((a) => a.index), [1, 2]);
  assert.equal(engine.kind, 'hls');
});

test('engine: an Original this device cannot decode smoothly (HFR) leaves Auto on the server-listed rung', async () => {
  const asked = [];
  const { hls } = await loadedEngine({ decodes: async (level) => { asked.push(level.height); return false; } });
  assert.deepEqual(asked, [1080], 'only the Original is checked');
  assert.equal(hls.startLevel, 1, 'hls.firstLevel');
  assert.equal(hls.started, 812);
});

test('start level: Original by id when it decodes smoothly, else the best rung below it (never hls.firstLevel = the Original)', async () => {
  const levels = [{ height: 1080, frameRate: 59.94 }, { height: 1080, frameRate: 119.88 }, { height: 720, frameRate: 59.94 }];
  // hls.js sorts by bandwidth; the server lists the Original first, so hls.firstLevel IS the Original (1).
  const qualities = [{ variantId: '1080', level: 0, bitrate: 8e6 }, { variantId: 'orig', level: 1, bitrate: 20e6 }, { variantId: '720', level: 2, bitrate: 4e6 }];
  assert.equal(await chooseStartLevel(qualities, levels, 1, async () => true), 1);
  assert.equal(await chooseStartLevel(qualities, levels, 1, async () => false), 0, 'not smooth → the best rung, not firstLevel');
  // No answer: an HFR (or 4K) Original starts on the rung; an ordinary one stays (Direct Stream, no encode).
  assert.equal(await chooseStartLevel(qualities, levels, 1, async () => null), 0);
  const plain = [{ height: 1080, frameRate: 23.976 }, { height: 720, frameRate: 23.976 }];
  assert.equal(await chooseStartLevel([{ variantId: 'orig', level: 0, bitrate: 6e6 }, { variantId: '720', level: 1, bitrate: 4e6 }], plain, 0, async () => null), 0);
  assert.equal(await chooseStartLevel([{ variantId: 'orig', level: 0, bitrate: 30e6 }, { variantId: '1080', level: 1, bitrate: 8e6 }], [{ height: 2160, width: 3840 }, { height: 1080 }], 0, async () => null), 1);
  // Only an Original, or no Original at all.
  assert.equal(await chooseStartLevel([{ variantId: 'orig', level: 0 }], levels, 0, async () => false), 0);
  assert.equal(await chooseStartLevel([{ variantId: '720', level: 0 }], levels, 0, async () => true), 0);
});

test('decodesLevel: asks MediaCapabilities with the level\'s size and frame rate, wants supported AND smooth; no API or no answer = unknown', async () => {
  const configs = [];
  const caps = { decodingInfo: async (config) => { configs.push(config); return { supported: true, smooth: config.video.framerate < 100 }; } };
  assert.equal(await decodesLevel({ videoCodec: 'avc1.640033', width: 1920, height: 1080, bitrate: 9e6, frameRate: 119.88 }, { mediaCapabilities: caps }), false, 'supported but not smooth');
  assert.deepEqual(configs[0], { type: 'media-source', video: { contentType: 'video/mp4; codecs="avc1.640033"', width: 1920, height: 1080, bitrate: 9e6, framerate: 119.88 } });
  assert.equal(await decodesLevel({ videoCodec: 'avc1.64002a', height: 1080, frameRate: 59.94 }, { mediaCapabilities: caps }), true);
  assert.equal(await decodesLevel({ videoCodec: 'avc1.64002a' }, { mediaCapabilities: { decodingInfo: async () => ({ supported: false, smooth: true }) } }), false);
  assert.equal(await decodesLevel({ videoCodec: 'avc1.640033' }, { mediaCapabilities: null }), null);
  assert.equal(await decodesLevel({ videoCodec: 'avc1.640033' }, { mediaCapabilities: { decodingInfo: () => new Promise(() => {}) }, timeoutMs: 20 }), null, 'times out to unknown');
});

test('engine: a session starting before segment 0\'s first real picture starts on it', async () => {
  const lead = 2.5 * 90000;
  const init = initSegment();
  const segment = mediaSegment({ baseTime: 900000, samples: [{ duration: lead, size: 41000 }, { duration: 3754, size: 41000 }, { duration: 3754, size: 800 }, { duration: 3754, size: 800 }] });
  const append = (hls, extra = {}) => hls.emit(Events.BUFFER_APPENDING, { parent: 'main', type: 'video', frag: { sn: 0, initSegment: { data: init } }, data: segment, offset: -10, ...extra });

  const { hls, video, engine } = await loadedEngine({ startPosition: 0 });
  append(hls, { parent: 'audio', type: 'audio' });
  assert.equal(engine.firstPicture, null, 'audio appends are ignored');
  append(hls);
  assert.equal(engine.firstPicture, 2.5);
  assert.equal(video.currentTime, 2.5, 'jumped over the held still');
  // Segment 0 appended again later (a seek back to the start) with the playhead in the lead: jump again.
  video.readyState = 4;
  video.currentTime = 0.5;
  append(hls);
  assert.equal(video.currentTime, 2.5, 'the lead is never shown');
  video.currentTime = 3;
  append(hls);
  assert.equal(video.currentTime, 3, 'a playhead past the lead is left alone');

  // A resume past the lead is left alone; the time is still known (seeks clamp to it).
  const resumed = await loadedEngine({ startPosition: 812 });
  resumed.video.currentTime = 812;
  append(resumed.hls);
  assert.equal(resumed.engine.firstPicture, 2.5);
  assert.equal(resumed.video.currentTime, 812);

  // Resumed far in, segment 0 loads only when the user goes back to the start (0 / Home /
  // a drag; firstPicture was unknown, so the seek clamp let 0 through): its first append jumps too.
  const far = await loadedEngine({ startPosition: 1200 });
  far.video.readyState = 4;
  far.video.currentTime = 0;
  append(far.hls);
  assert.equal(far.video.currentTime, 2.5);

  // A start inside segment 0 but past the lead: hls.js seeks there itself after the first append.
  const near = await loadedEngine({ startPosition: 3.5 });
  append(near.hls);
  assert.equal(near.video.currentTime, 0, 'left for hls.js to move to 3.5');

  // No lead (or an unreadable segment): nothing changes.
  const plain = await loadedEngine({ startPosition: 0 });
  append(plain.hls, { data: mediaSegment({ baseTime: 900000, samples: [{ duration: 3754, size: 9000 }, { duration: 3754, size: 800 }] }) });
  assert.equal(plain.engine.firstPicture, null);
  assert.equal(plain.video.currentTime, 0);
  const broken = await loadedEngine({ startPosition: 0 });
  append(broken.hls, { data: new Uint8Array(12) });
  assert.equal(broken.video.currentTime, 0);
  broken.engine.destroy();
  assert.equal(broken.engine.firstPicture, null);
});

test('engine: a locked rung is resolved by URL and locked before the first fragment', async () => {
  const { hls, engine } = await loadedEngine({ variantId: 'orig', audioIndex: 2 });
  assert.equal(hls.startLevel, 2);
  assert.equal(hls.loadLevel, 2, 'manual level');
  assert.equal(hls.audioTrack, 1, 'audio rendition resolved by its URL index');
  assert.equal(engine.audioIndex, 2);
});

test('engine: audio chosen before hls.js knows the group becomes its audio preference', async () => {
  const { FakeHls, instances } = fakeHlsClass();
  const engine = new VideoEngine(fakeVideo(), { loadHls: async () => FakeHls });
  await engine.load({ method: 'directStream', playbackUrl: '/m.m3u8', audioTracks: [] }, { audioIndex: 2 });
  const hls = instances[0];
  hls.allAudioTracks = hls.audioTracks;
  hls.audioTracks = []; // hls.js 1.7: the group's tracks arrive with the first level
  await hls.emit(Events.MANIFEST_PARSED);
  assert.equal(engine.canSwitchAudio(2), true, 'renditions come from allAudioTracks');
  assert.equal(hls.config.audioPreference?.name, 'Spanish');
  assert.equal(hls.audioTrack, 0, 'no invalid in-group index was set');
  assert.equal(engine.audioIndex, 2);
});

test('engine: level/audio switches, quality lock/Auto, lower rung, normalized errors', async () => {
  const { engine, hls, events } = await loadedEngine();
  hls.currentLevel = 1;
  hls.emit(Events.LEVEL_SWITCHED, { level: 2 });
  assert.deepEqual(events.at(-1), ['variant', 'orig']);
  assert.equal(engine.playingVariantId, '720');

  assert.equal(engine.setQuality('480'), true);
  assert.equal(hls.nextLevel, 0);
  assert.equal(engine.setQuality('1080'), false, 'not in the master → caller PATCHes');
  assert.equal(engine.setQuality('auto'), true);
  assert.equal(hls.loadLevel, -1);

  assert.equal(engine.canSwitchAudio(2), true);
  assert.equal(engine.canSwitchAudio(7), false);
  engine.setAudio(2);
  assert.equal(hls.audioTrack, 1);
  hls.emit(Events.AUDIO_TRACK_SWITCHED, { id: 0 });
  assert.deepEqual(events.at(-1), ['audio', 1]);

  hls.currentLevel = 2;
  assert.equal(engine.canLowerLevel(), true);
  assert.equal(engine.lowerLevel(), '720');
  assert.equal(hls.currentLevel, 1);
  hls.currentLevel = 0;
  assert.equal(engine.canLowerLevel(), false);
  assert.equal(engine.lowerLevel(), null);

  hls.emit(Events.ERROR, { type: 'networkError', details: 'fragLoadError', fatal: true, response: { code: 410 } });
  assert.deepEqual(events.at(-1), ['error', { source: 'hls', type: 'network', fatal: true, status: 410, details: 'fragLoadError' }]);
  hls.emit(Events.ERROR, { type: 'mediaError', details: 'bufferStalledError', fatal: false });
  assert.deepEqual(events.at(-1), ['error', { source: 'hls', type: 'media', fatal: false, status: 0, details: 'bufferStalledError' }]);
  hls.emit(Events.FRAG_BUFFERED, {});
  assert.deepEqual(events.at(-1), ['healthy', { type: null }], 'healthy names the kind of fragment that buffered (none here)');
  hls.emit(Events.FRAG_BUFFERED, { frag: { type: 'audio' } });
  assert.deepEqual(events.at(-1), ['healthy', { type: 'audio' }], 'an audio fragment does not end a video wait (player.js)');

  engine.swapAudio();
  assert.equal(hls.swapped, true);
  assert.equal(hls.recovered, 1);
});

test('engine: halt stops loading and playback, keeps the frame, and ignores later events', async () => {
  const { engine, hls, video, events } = await loadedEngine();
  let stopped = 0;
  let paused = 0;
  hls.stopLoad = () => { stopped += 1; };
  video.pause = () => { paused += 1; };
  engine.halt();
  assert.equal(stopped, 1);
  assert.equal(paused, 1);
  assert.equal(hls.destroyed, false, 'the source stays attached (last frame on screen)');
  const before = events.length;
  hls.emit(Events.ERROR, { type: 'networkError', fatal: true, response: { code: 410 } });
  assert.equal(events.length, before, 'errors of the ended session are ignored');
});

test('engine: destroy releases hls.js and ignores late events from the old instance', async () => {
  const { engine, hls, events } = await loadedEngine();
  const count = events.length;
  engine.destroy();
  assert.equal(hls.destroyed, true);
  assert.equal(engine.kind, null);
  hls.emit(Events.LEVEL_SWITCHED, { level: 0 });
  hls.emit(Events.ERROR, { type: 'networkError', fatal: true });
  assert.equal(events.length, count);
  engine.destroy(); // idempotent
});

test('engine: Direct Play uses the element itself; seeks to the start once metadata is in', async () => {
  const video = fakeVideo();
  const engine = new VideoEngine(video, { loadHls: async () => assert.fail('no hls.js for Direct Play') });
  const events = [];
  engine.on('manifest', (value) => events.push(value));
  await engine.load({ method: 'directPlay', playbackUrl: '/api/media/v1/playback/sessions/ps_s/file', audioTracks: [{ index: 1 }] }, { startPosition: 30 });
  assert.equal(engine.kind, 'native');
  assert.equal(video.src, '/api/media/v1/playback/sessions/ps_s/file');
  video.emit('loadedmetadata');
  assert.equal(video.currentTime, 30);
  assert.equal(events.length, 1);
  assert.equal(engine.playingVariantId, 'orig');
  assert.equal(engine.setQuality('720'), false, 'Direct Play changes quality through PATCH');
});

test('bufferedAhead: seconds buffered past the playhead in the range that holds it', () => {
  const ranges = (...pairs) => ({ length: pairs.length, start: (i) => pairs[i][0], end: (i) => pairs[i][1] });
  assert.equal(bufferedAhead({ currentTime: 15, buffered: ranges([0, 10], [12, 40]) }), 25);
  assert.equal(bufferedAhead({ currentTime: 11, buffered: ranges([0, 10], [12, 40]) }), 0);
  assert.equal(bufferedAhead({ currentTime: 11.9, buffered: ranges([12, 40]) }), 28.1);
  assert.equal(bufferedAhead({ currentTime: 0, buffered: ranges() }), 0);
});

test('engine: Auto climbing with a minute of the lower rung buffered moves the switch point forward once', async () => {
  const { hls, video } = await loadedEngine();
  const flushes = [];
  let level = -1;
  Object.defineProperty(hls, 'nextLevel', { get: () => level, set: (value) => { level = value; flushes.push(value); }, configurable: true });
  video.currentTime = 100;
  video.buffered = { length: 1, start: () => 90, end: () => 185 };
  hls.emit(Events.LEVEL_SWITCHING, { level: 0 });
  hls.emit(Events.LEVEL_SWITCHING, { level: 2 }); // 480 → Original, 85 s of 480 ahead
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(flushes, [-1], 'hls.nextLevel = -1: Auto stays on, the forward buffer is refetched at the new level');
  hls.autoLevelEnabled = false;
  hls.emit(Events.LEVEL_SWITCHING, { level: 0 });
  hls.emit(Events.LEVEL_SWITCHING, { level: 2 });
  await new Promise((resolve) => setTimeout(resolve, 5));
  assert.deepEqual(flushes, [-1], 'a locked rung is never flushed');
});

test('engine: a fresh, trusted reading of this server\'s link too slow for Auto\'s first rung starts it on the highest rung the reading carries, with that reading as the ABR\'s first estimate; no reading, a fast one, a reading of latency or a locked rung start as chosen; each main fragment notes the reading for the next load', async () => {
  const start = async (reading, { variantId = null } = {}) => {
    const { FakeHls, instances } = fakeHlsClass();
    const noted = [];
    const engine = new VideoEngine(fakeVideo(), { loadHls: async () => FakeHls, decodes: async () => true, link: { recall: () => reading, note: (value) => noted.push(value) } });
    await engine.load({ method: 'directStream', playbackUrl: '/api/media/v1/playback/sessions/ps_s/master.m3u8', audioTracks: [] }, { startPosition: 0, variantId });
    const hls = instances[0];
    await hls.emit(Events.MANIFEST_PARSED);
    return { engine, hls, noted };
  };
  // The fake's ladder: 480 (1.2 Mb/s), 720 (3 Mb/s), the Original (8 Mb/s), which this device decodes.
  const slow = await start({ bps: 4_000_000, spanMs: 5000 });
  assert.equal(slow.hls.startLevel, 1, '720p: 3 Mb/s fits 0.8 × 4 Mb/s, the Original does not');
  assert.equal(slow.hls.bandwidthEstimate, 4_000_000, 'the ABR starts from the reading, not the first rung\'s 8 Mb/s');
  assert.deepEqual(slow.engine.startSeed, { bps: 4_000_000, estimate: 4_000_000, from: 'orig', to: '720' });
  assert.equal(slow.hls.started, 0, 'loading starts as before');
  const crawl = await start({ bps: 1_000_000, spanMs: 9000 });
  // A link that carries no rung starts on the lowest (the picture soonest), not on the Original.
  assert.equal(crawl.hls.startLevel, 0, 'nothing carried (480 is 1.2 Mb/s > 0.8 Mb/s usable): the lowest rung, 480 (not the Original)');
  assert.equal(crawl.hls.bandwidthEstimate, 1_000_000, 'the ABR starts from the reading: it stays on the lowest rung');
  assert.deepEqual(crawl.engine.startSeed, { bps: 1_000_000, estimate: 1_000_000, from: 'orig', to: '480' });
  for (const [label, reading] of [['fast', { bps: 50_000_000, spanMs: 3000 }], ['latency', { bps: 2_000_000, spanMs: 80 }], ['none', null]]) {
    const { hls, engine } = await start(reading);
    assert.equal(hls.startLevel, 2, `${label}: the Original, as chosen (the fast-link start unchanged)`);
    assert.equal(hls.bandwidthEstimate, undefined, `${label}: hls.js's own first estimate`);
    assert.equal(engine.startSeed, null);
  }
  const locked = await start({ bps: 1_000_000, spanMs: 9000 }, { variantId: '720' });
  assert.deepEqual([locked.hls.startLevel, locked.hls.loadLevel, locked.engine.startSeed], [1, 1, null], 'the viewer\'s rung is theirs');
  // The reading the next load reads: after each main fragment (the ABR's first byte → last byte window).
  slow.hls.abrController = { measured: { estimate: () => 2_500_000, spanMs: 4200 }, capacity: { flowing() {} } };
  slow.hls.emit(Events.FRAG_BUFFERED, { frag: { type: 'main', level: 1 } });
  slow.hls.emit(Events.FRAG_BUFFERED, { frag: { type: 'audio' } });
  assert.deepEqual(slow.noted, [{ bps: 2_500_000, spanMs: 4200 }], 'main fragments only');
});

// ---- The start with NO trusted reading ----
// Without a watch the first frame took 12.8 s live, seeded or not. With no reading (a first play, a stale or relaunched one, a
// reading of latency) Auto starts on the Original; on a ~1 Mb/s link its first fragment takes ~12.6 s. The engine watches the
// load's first main fragment (the once-a-second look of #checkMainWait): after a trusted span of its bytes (1 s, as a reading) it
// leaves it for the rung that rate would seed (link-memory.js's seeding rule) when finishing it would take longer than fetching that
// rung's fragment from scratch. Driven through VideoEngine's own wiring (FakeHls), no new export: an engine without the watch fails
// here at its own check (no step down), not by absence.
const SLOW_EVENTS = { ...Events, FRAG_LOADING: 'hlsFragLoading', FRAG_LOADED: 'hlsFragLoaded' };
/** A first main fragment whose bytes arrive at `bps` since a first byte `receivedMs` ago (of `total` bytes, `duration` s). */
function trickling(level, { bps, receivedMs = 1500, total = 4_000_000, duration = 4, sn = 0 } = {}) {
  const first = performance.now() - receivedMs;
  const stats = { total, loading: { start: first - 300, first } };
  Object.defineProperty(stats, 'loaded', { enumerable: true, get: () => Math.min(total, Math.round(((performance.now() - first) * bps) / 8000)) });
  return { type: 'main', level, sn, duration, stats };
}
async function slowStartEngine({ variantId = null } = {}) {
  // hls.js's stats are performance.now() times; a first byte "1.5 s ago" must be a positive time (a fresh process starts near 0).
  while (performance.now() < 4000) await new Promise((resolve) => setTimeout(resolve, 50));
  const { FakeHls, instances } = fakeHlsClass();
  // The fragment events by their own names (the shared table leaves them out: FRAG_LOADING and FRAG_LOADED would share one key).
  class SlowHls extends FakeHls { static Events = SLOW_EVENTS; }
  const engine = new VideoEngine(fakeVideo(), { loadHls: async () => SlowHls, decodes: async () => true, link: { recall: () => null, note() {} } });
  const steps = [];
  engine.on('stepDown', (step) => steps.push(step));
  await engine.load({ method: 'directStream', playbackUrl: '/api/media/v1/playback/sessions/ps_s/master.m3u8', audioTracks: [] }, { startPosition: 0, variantId });
  const hls = instances[0];
  await hls.emit(SLOW_EVENTS.MANIFEST_PARSED);
  const aborted = { frags: 0 };
  hls.streamController = { abortCurrentFrag: () => { aborted.frags += 1; }, initFragmentLoader: { abort() {} } };
  hls.abrController = { capacity: { blocked: () => false, waiting: () => null, answer: () => null, block: () => 0, flowing() {} }, measured: { estimate: () => 0, spanMs: 0 } };
  return { engine, hls, steps, aborted };
}

test('engine, with no reading: on a ~1 Mb/s link the first-ever start\'s Original fragment (4 MB: ~32 s at this rate) is left after its first trusted second of bytes for the rung the rate seeds — the lowest, 480 (nothing carried; 1.2 ≤ 0.75 × 8 Mb/s) — with the measured rate as the ABR\'s estimate and the fragment in flight dropped (on the Original the first frame took 12.8 s live)', async () => {
  const { engine, hls, steps, aborted } = await slowStartEngine();
  try {
    assert.equal(hls.startLevel, 2, 'no reading: the Original first (the fast-link start unchanged)');
    hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 1_000_000 }) });
    await new Promise((resolve) => setTimeout(resolve, 1300)); // the once-a-second look
    assert.equal(hls.nextLoadLevel, 0, 'the lowest rung next, not the Original');
    assert.equal(hls.nextAutoLevel, 0);
    assert.ok(Math.abs(hls.bandwidthEstimate - 1_000_000) < 100_000, `the ABR starts from the measured rate (${hls.bandwidthEstimate})`);
    assert.ok(aborted.frags >= 1, 'the Original\'s fragment in flight dropped');
    assert.deepEqual(steps.map((s) => [s.from, s.to, s.reason]), [[2, 0, 'slow-start']]);
  } finally {
    engine.destroy(); // its once-a-second look ends with it (a fragment still in flight would keep the file's process alive)
  }
});

// The watch's "never a rung being prepared" guard (engine.js #slowStartCheck's preparing line). A `503 preparing` answer for the
// start's own segment (a one-keyframe film, the keyframe-index scan) before its first fragment trickles at ~1 Mb/s: that fragment
// is never left — a lower rung decodes the same span from the same keyframe and would only start another preparing wait. The
// same fragment with nothing preparing IS left (the case's own control: the watch is live here). With the preparing guard
// dropped, this case fails.
test('the first-fragment watch never leaves a rung being PREPARED — a `503 preparing` answer for the Original\'s segment (through hls.js\'s own retry rule), then its first fragment at ~1 Mb/s: kept, no step; the same fragment with no preparing answer: left for the lowest rung', async () => {
  const runs = await Promise.all([true, false].map(async (preparing) => {
    const r = await slowStartEngine();
    if (preparing) {
      const { shouldRetry } = r.hls.config.fragLoadPolicy.default.errorRetry;
      shouldRetry({ maxNumRetry: 6 }, 0, false, { code: 503, url: '/api/media/v1/playback/sessions/ps_s/video/orig/v1/0.m4s', level: 2, reason: 'preparing' }, true);
    }
    r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 1_000_000 }) });
    await new Promise((resolve) => setTimeout(resolve, 1300)); // the once-a-second look
    return [preparing, r];
  }));
  try {
    const [[, prepared], [, plain]] = runs;
    assert.deepEqual(prepared.steps, [], 'a rung being prepared: its first fragment kept (a lower rung decodes from the same keyframe)');
    assert.equal(prepared.hls.nextLoadLevel, undefined, 'hls.js\'s own choice');
    assert.equal(prepared.engine.slowStart ?? null, null, 'nothing recorded');
    assert.deepEqual(plain.steps.map((s) => [s.from, s.to, s.reason]), [[2, 0, 'slow-start']], 'nothing preparing: the same fragment left (the watch is live in this case)');
  } finally {
    for (const [, r] of runs) r.engine.destroy();
  }
});

test('engine: the first-fragment watch leaves the start alone where it should — a fast link, a fragment due within 3 s (6 Mb/s on the 4 MB Original), a locked rung, a fragment after the load\'s first one buffered (mid-play: hls.js\'s ABR has its samples); and it steps at most once per load (a second slow fragment after the step is kept)', async () => {
  const look = () => new Promise((resolve) => setTimeout(resolve, 1300));
  const runs = await Promise.all([
    (async () => { // a fast link: the fragment is in at its first look
      const r = await slowStartEngine();
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 50_000_000 }) });
      await look();
      return ['fast', r];
    })(),
    (async () => { // 6 Mb/s: ~2.7 s still to come at the look (< 3 s; 720's fetch ≈ 1 + 2 s): kept
      const r = await slowStartEngine();
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 6_000_000 }) });
      await look();
      return ['near', r];
    })(),
    (async () => { // a locked rung: the viewer's choice is never changed
      const r = await slowStartEngine({ variantId: 'orig' });
      r.hls.autoLevelEnabled = false;
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 1_000_000 }) });
      await look();
      return ['locked', r];
    })(),
    (async () => { // mid-play: a main fragment of this load already buffered
      const r = await slowStartEngine();
      r.hls.emit(SLOW_EVENTS.FRAG_BUFFERED, { frag: { type: 'main', level: 2, sn: 0 } });
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 1_000_000, sn: 1 }) });
      await look();
      return ['mid-play', r];
    })(),
    (async () => { // once per load: 4 Mb/s → 720 (carried); then 720's fragment at 1 Mb/s would seed 480 — kept
      const r = await slowStartEngine();
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(2, { bps: 4_000_000 }) });
      await look();
      r.hls.emit(SLOW_EVENTS.FRAG_LOADING, { frag: trickling(1, { bps: 1_000_000, total: 1_500_000 }) });
      await look();
      return ['once', r];
    })(),
  ]);
  try {
    for (const [label, r] of runs) {
      if (label === 'once') {
        assert.deepEqual(r.steps.map((s) => [s.from, s.to, s.reason]), [[2, 1, 'slow-start']], 'once: one step (to 720), never a second');
        assert.deepEqual([r.engine.slowStart?.from, r.engine.slowStart?.to], ['orig', '720']);
        continue;
      }
      assert.deepEqual(r.steps, [], `${label}: no step`);
      assert.equal(r.hls.nextLoadLevel, undefined, `${label}: hls.js's own choice`);
      assert.equal(r.engine.slowStart ?? null, null, `${label}: nothing recorded`); // (?? null: a tree without the getter reads undefined)
    }
  } finally {
    for (const [, r] of runs) r.engine.destroy();
  }
});
