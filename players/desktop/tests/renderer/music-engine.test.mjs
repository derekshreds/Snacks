// Music engine (renderer/js/music/engine.js) against fake <audio> elements. Ports the intent of
// tests/music-player.test.mjs to the session-less, two-element design: generation guards, stale
// events, never-resume, shuffle/repeat, plus preload, /played accounting, errors and persistence.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createMusicEngine, playedThreshold, streamPath } from '../../renderer/js/music/engine.js';
import { createMediaHub } from '../../renderer/js/core/media.js';

class FakeAudio extends EventTarget {
  constructor(name) {
    super();
    this.name = name;
    this.paused = true;
    this.ended = false;
    this.readyState = 0;
    this.duration = NaN;
    this.volume = 1;
    this.muted = false;
    this.playbackRate = 1;
    this.preload = '';
    this.loads = 0;
    this.playImpl = null; // () => Promise, to defer or reject play()
    this.time = 0;
    this.source = '';
  }

  get src() {
    return this.source;
  }

  set src(value) {
    this.source = value;
    this.loads += 1;
    this.readyState = 0;
    this.duration = NaN;
    this.time = 0;
    this.ended = false;
    this.paused = true;
  }

  get currentTime() {
    return this.time;
  }

  set currentTime(value) {
    this.time = value;
    this.ended = false;
    this.fire('seeking');
    this.fire('timeupdate');
    this.fire('seeked');
  }

  removeAttribute(name) {
    if (name === 'src') this.source = '';
  }

  load() {
    this.readyState = 0;
  }

  play() {
    if (this.playImpl) return this.playImpl();
    if (!this.source) return Promise.reject(Object.assign(new Error('no source'), { name: 'NotSupportedError' }));
    this.paused = false;
    this.fire('play');
    this.fire('playing');
    return Promise.resolve();
  }

  pause() {
    if (this.paused) return;
    this.paused = true;
    this.fire('pause');
  }

  ready(duration = 120) {
    this.readyState = 4;
    this.duration = duration;
    this.fire('loadedmetadata');
    this.fire('durationchange');
    this.fire('canplay');
  }

  /** Simulates playback in 0.25 s timeupdate steps. */
  advance(seconds) {
    const steps = Math.round(seconds / 0.25);
    for (let i = 0; i < steps; i += 1) {
      this.time += 0.25;
      this.fire('timeupdate');
    }
  }

  finish() {
    this.time = this.duration;
    this.fire('timeupdate');
    this.paused = true;
    this.ended = true;
    this.fire('pause');
    this.fire('ended');
  }

  fire(type) {
    this.dispatchEvent(new Event(type));
  }
}

const track = (id, duration = 120) => ({ id, type: 'track', title: `Track ${id}`, durationSeconds: duration, artistName: 'Artist', parent: { id: 900, type: 'album', title: 'Album' } });
const tick = () => new Promise((resolve) => setImmediate(resolve));

function deferred() {
  let resolve;
  let reject;
  const promise = new Promise((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function setup(overrides = {}) {
  const a = new FakeAudio('a');
  const b = new FakeAudio('b');
  const calls = [];
  const applied = [];
  const notes = [];
  const saved = new Map();
  const timers = [];
  const api = {
    post: async (path, body) => {
      calls.push({ path, body });
      return { changed: [{ id: Number(path.split('/')[2]), userState: { playCount: 1 } }], truncated: false, nextEpisode: null };
    },
  };
  const storage = {
    load: (key) => (saved.has(key) ? JSON.parse(saved.get(key)) : null),
    save: (key, data) => saved.set(key, JSON.stringify(data)),
    remove: (key) => saved.delete(key),
  };
  const hub = createMediaHub({ mediaSession: null });
  const engine = createMusicEngine({
    elements: [a, b],
    api,
    applyStateChange: (change) => applied.push(change),
    mediaHub: hub,
    storage,
    codecs: ['aac', 'mp3', 'opus', 'flac'],
    notify: (message, options) => notes.push({ message, ...options }),
    setTimer: (fn) => {
      timers.push(fn);
      return timers.length;
    },
    clearTimer: () => {},
    random: () => 0.5,
    ...overrides,
  });
  return { a, b, engine, calls, applied, notes, saved, hub, storage, timers };
}

test('stream URLs carry only safe codec names', () => {
  assert.equal(streamPath(42, ['aac', 'mp3', 'bad codec', 'opus']), '/api/media/v1/items/42/stream?codecs=aac,mp3,opus');
  assert.equal(streamPath(7), '/api/media/v1/items/7/stream');
});

test('the play threshold is half the track, capped at 240 s', () => {
  assert.equal(playedThreshold(120), 60);
  assert.equal(playedThreshold(600), 240);
  assert.equal(playedThreshold(NaN), 240);
});

test('playTracks streams the chosen track from 0 and takes over media ownership', async () => {
  const { engine, hub } = setup();
  const video = { kind: 'video', play() {}, pause() { this.paused = true; }, toggle() {} };
  hub.register(video).activate();
  await engine.playTracks([track(1), track(2), track(3)], { startIndex: 1 });
  const el = engine.activeElement;
  assert.equal(el.src, '/api/media/v1/items/2/stream?codecs=aac,mp3,opus,flac');
  assert.equal(el.currentTime, 0);
  assert.equal(engine.status, 'playing');
  assert.equal(engine.track.id, 2);
  assert.equal(hub.active, engine.controls, 'music is the active engine');
  assert.equal(video.paused, true, 'starting music paused the video');
});

test('tracks never resume, even with a saved position', async () => {
  const { engine } = setup();
  const resumable = { ...track(1), userState: { positionSeconds: 95, completed: false } };
  await engine.playTracks([resumable]);
  engine.activeElement.ready(120);
  assert.equal(engine.activeElement.currentTime, 0);
  assert.equal(engine.position, 0);
});

test('overlapping playTracks calls honor the most recent selection', async () => {
  const { a, b, engine, notes } = setup();
  const first = deferred();
  b.playImpl = () => first.promise; // the first start loads into the idle element (b)
  const opening = engine.playTracks([track(1)]);
  await engine.playTracks([track(2)]);
  first.reject(Object.assign(new Error('interrupted'), { name: 'AbortError' }));
  await opening;
  assert.equal(engine.track.id, 2);
  assert.equal(engine.activeElement, a);
  assert.equal(engine.status, 'playing');
  assert.equal(notes.length, 0, 'the aborted play of the first selection is not an error');
});

test('a late failure from a superseded start does not skip the new track', async () => {
  const { b, engine, notes } = setup();
  const first = deferred();
  b.playImpl = () => first.promise;
  const opening = engine.playTracks([track(1), track(5)]);
  await engine.playTracks([track(2), track(3)]);
  first.reject(Object.assign(new Error('decode'), { name: 'NotSupportedError' }));
  await opening;
  await tick();
  assert.equal(engine.track.id, 2);
  assert.equal(notes.length, 0);
});

test('events from the idle element never advance the queue, flip state or count plays', async () => {
  const { engine, calls } = setup();
  await engine.playTracks([track(1), track(2), track(3)]);
  const first = engine.activeElement;
  first.ready(120);
  await engine.next();
  const second = engine.activeElement;
  assert.notEqual(first, second);
  second.ready(120);
  const status = engine.status;
  // Stray events from the released element (late 'ended', 'playing', progress, errors).
  first.time = 119;
  first.fire('timeupdate');
  first.fire('playing');
  first.fire('pause');
  first.fire('ended');
  first.fire('error');
  await tick();
  assert.equal(engine.track.id, 2);
  assert.equal(engine.status, status);
  assert.equal(calls.length, 0);
});

test('preload and gapless swap', async () => {
  const { a, b, engine } = setup();
  await engine.playTracks([track(1, 60), track(2, 60)]);
  const first = engine.activeElement;
  const idle = first === a ? b : a;
  first.ready(60);
  first.advance(20);
  assert.equal(idle.src, '', 'not preloaded with 40 s left');
  first.advance(12);
  assert.equal(idle.src, '/api/media/v1/items/2/stream?codecs=aac,mp3,opus,flac', 'preloaded with ≤ 30 s left');
  const loads = idle.loads;
  idle.ready(60);
  first.finish();
  await tick();
  assert.equal(engine.activeElement, idle, 'swapped to the preloaded element');
  assert.equal(idle.loads, loads, 'no reload on swap');
  assert.equal(engine.track.id, 2);
  assert.equal(engine.status, 'playing');
  assert.equal(first.src, '', 'the finished element is released');
});

test('the pause fired just before ended never shows as paused between tracks', async () => {
  const states = [];
  const mediaSession = { metadata: null, setActionHandler() {}, setPositionState() {} };
  Object.defineProperty(mediaSession, 'playbackState', { set: (value) => states.push(value), get: () => states.at(-1) ?? 'none' });
  const { engine } = setup({ mediaHub: createMediaHub({ mediaSession, MediaMetadataCtor: Object }) });
  await engine.playTracks([track(1, 60), track(2, 60)]);
  const first = engine.activeElement;
  first.ready(60);
  first.advance(40);
  // What a browser does at the end: paused + ended are set, then 'pause', then 'ended'.
  first.time = 60;
  first.paused = true;
  first.ended = true;
  states.length = 0;
  first.fire('pause');
  assert.equal(engine.status, 'playing', "the end-of-track 'pause' is ignored");
  first.fire('ended');
  await tick();
  assert.equal(engine.track.id, 2);
  assert.equal(engine.status, 'playing');
  assert.ok(!states.includes('paused'), `OS card states: ${states.join(', ')}`);
});

test('async artwork (blob: covers) reaches the OS card only while its track is current', async () => {
  const metadata = [];
  const mediaSession = { playbackState: 'none', setActionHandler() {}, setPositionState() {} };
  Object.defineProperty(mediaSession, 'metadata', { set: (value) => metadata.push(value), get: () => metadata.at(-1) ?? null });
  const covers = new Map();
  const artworkFor = (track) => {
    const pending = deferred();
    covers.set(track.id, pending);
    return pending.promise;
  };
  const { engine } = setup({ mediaHub: createMediaHub({ mediaSession, MediaMetadataCtor: Object }), artworkFor });
  await engine.playTracks([track(1), track(2)]);
  assert.equal(metadata.at(-1).title, 'Track 1');
  assert.deepEqual(metadata.at(-1).artwork, [], 'text first, artwork when ready');
  covers.get(1).resolve([{ src: 'blob:one' }]);
  await tick();
  assert.deepEqual(metadata.at(-1).artwork, [{ src: 'blob:one' }]);
  await engine.next();
  assert.equal(metadata.at(-1).title, 'Track 2');
  const count = metadata.length;
  covers.get(1).resolve([{ src: 'blob:late' }]); // already settled: no effect
  covers.get(2).resolve([{ src: 'blob:two' }]);
  await tick();
  assert.equal(metadata.length, count + 1);
  assert.deepEqual(metadata.at(-1), { title: 'Track 2', artist: 'Artist', album: 'Album', artwork: [{ src: 'blob:two' }] });
});

test('a cover that arrives after a skip never lands on the next track', async () => {
  const metadata = [];
  const mediaSession = { playbackState: 'none', setActionHandler() {}, setPositionState() {} };
  Object.defineProperty(mediaSession, 'metadata', { set: (value) => metadata.push(value), get: () => metadata.at(-1) ?? null });
  const slow = deferred();
  const artworkFor = (t) => (t.id === 1 ? slow.promise : [{ src: `blob:${t.id}` }]);
  const { engine } = setup({ mediaHub: createMediaHub({ mediaSession, MediaMetadataCtor: Object }), artworkFor });
  await engine.playTracks([track(1), track(2)]);
  await engine.next();
  slow.resolve([{ src: 'blob:1' }]);
  await tick();
  assert.equal(metadata.at(-1).title, 'Track 2');
  assert.deepEqual(metadata.at(-1).artwork, [{ src: 'blob:2' }]);
});

test('changing what plays next drops a stale preload', async () => {
  const { a, b, engine } = setup();
  await engine.playTracks([track(1, 40), track(2), track(3)]);
  const first = engine.activeElement;
  const idle = first === a ? b : a;
  first.ready(40);
  first.advance(12);
  assert.match(idle.src, /items\/2\//);
  engine.move(engine.queue.entries[2].key, 0); // track 3 now plays next
  assert.match(idle.src, /items\/3\//, 'preload follows the new next track');
  engine.toggleShuffle();
  engine.cycleRepeat();
  engine.cycleRepeat(); // repeat one → nothing to preload
  assert.equal(idle.src, '');
});

test('a play counts once at the threshold; seeks do not count', async () => {
  const { engine, calls, applied } = setup();
  await engine.playTracks([track(1, 120)]);
  const el = engine.activeElement;
  el.ready(120);
  el.advance(30);
  el.currentTime = 100; // seek: not listened time
  el.advance(10);
  assert.equal(calls.length, 0, '40 s listened of a 60 s threshold');
  el.advance(21);
  await tick();
  assert.equal(calls.length, 1);
  assert.equal(calls[0].path, '/items/1/played');
  assert.ok(calls[0].body.secondsPlayed >= 60 && calls[0].body.secondsPlayed <= 62);
  assert.equal(applied.length, 1, 'the StateChange is applied to the store');
  el.advance(30);
  await tick();
  assert.equal(calls.length, 1, 'counted once per play');
});

test('long tracks count after 240 s', async () => {
  const { engine, calls } = setup();
  await engine.playTracks([track(1, 900)]);
  const el = engine.activeElement;
  el.ready(900);
  el.advance(239);
  assert.equal(calls.length, 0);
  el.advance(1.5);
  await tick();
  assert.equal(calls.length, 1);
});

test('repeat one replays in place and counts each play', async () => {
  const { engine, calls } = setup();
  await engine.playTracks([track(1, 20), track(2, 20)]);
  engine.cycleRepeat();
  engine.cycleRepeat();
  const el = engine.activeElement;
  el.ready(20);
  el.advance(15);
  el.finish();
  await tick();
  assert.equal(engine.track.id, 1);
  assert.equal(engine.activeElement, el);
  assert.equal(el.currentTime, 0);
  el.advance(12);
  await tick();
  assert.equal(calls.length, 2);
});

test('the end of the queue returns to the first track, paused', async () => {
  const { engine } = setup();
  await engine.playTracks([track(1, 30), track(2, 30)], { startIndex: 1 });
  const el = engine.activeElement;
  el.ready(30);
  el.finish();
  await tick();
  assert.equal(engine.track.id, 1);
  assert.equal(engine.status, 'paused');
  assert.equal(engine.activeElement.paused, true);
  await engine.play();
  assert.equal(engine.status, 'playing');
});

test('previous restarts after 3 s, otherwise goes back a track', async () => {
  const { engine } = setup();
  await engine.playTracks([track(1), track(2)], { startIndex: 1 });
  const el = engine.activeElement;
  el.ready(120);
  el.advance(10);
  await engine.previous();
  assert.equal(engine.track.id, 2);
  assert.equal(el.currentTime, 0);
  await engine.previous();
  assert.equal(engine.track.id, 1);
});

test('a broken track is diagnosed, announced and skipped; three in a row stop playback', async () => {
  const { a, b, engine, notes } = setup({ diagnose: async () => ({ code: 'media_unavailable', message: 'The file for this track is missing or offline.' }) });
  // Broken sources fail before 'playing' (play() never settles before the error event).
  a.playImpl = b.playImpl = () => new Promise(() => {});
  engine.playTracks([track(1), track(2), track(3), track(4)]);
  await tick();
  engine.activeElement.fire('error');
  await tick();
  await tick();
  assert.equal(engine.track.id, 2);
  assert.match(notes[0].message, /missing or offline\. Skipping/);
  engine.activeElement.fire('error');
  await tick();
  await tick();
  engine.activeElement.fire('error');
  await tick();
  await tick();
  assert.equal(engine.status, 'error');
  assert.equal(engine.track.id, 3);
  assert.equal(engine.error, 'The file for this track is missing or offline.');
  a.playImpl = b.playImpl = null;
  await engine.play(); // Retry restarts the track
  assert.equal(engine.status, 'playing');
});

test('autoplay refusal leaves the player paused, not failed', async () => {
  const { a, b, engine, notes } = setup();
  a.playImpl = b.playImpl = () => Promise.reject(Object.assign(new Error('gesture'), { name: 'NotAllowedError' }));
  await engine.playTracks([track(1)]);
  assert.equal(engine.status, 'paused');
  assert.equal(notes.length, 0);
});

test('shuffle keeps the current track; repeat cycles predictably', async () => {
  const { engine } = setup();
  await engine.playTracks([track(1), track(2), track(3)], { startIndex: 1 });
  engine.toggleShuffle();
  assert.equal(engine.track.id, 2);
  assert.deepEqual(new Set(engine.queue.entries.map((entry) => entry.track.id)), new Set([1, 2, 3]));
  engine.cycleRepeat();
  assert.equal(engine.queue.repeat, 'all');
  engine.cycleRepeat();
  assert.equal(engine.queue.repeat, 'one');
  engine.cycleRepeat();
  assert.equal(engine.queue.repeat, 'off');
});

test('enqueue starts an empty queue and "next" inserts after the current track', async () => {
  const { engine } = setup();
  await engine.enqueue([track(5)]);
  assert.equal(engine.track.id, 5);
  assert.equal(engine.status, 'playing');
  await engine.enqueue([track(6)]);
  await engine.enqueue([track(7)], { next: true });
  assert.deepEqual(engine.queue.entries.map((entry) => entry.track.id), [5, 7, 6]);
  assert.equal(engine.track.id, 5, 'adding never interrupts');
});

test('Play next updates the preload without disturbing the paused song or the rest of the queue', async () => {
  const { a, b, engine } = setup();
  await engine.playTracks([track(1), track(2, 40), track(3)], { startIndex: 1 });
  const current = engine.activeElement;
  const standby = current === a ? b : a;
  current.ready(40);
  current.advance(13);
  engine.pause();
  const position = current.currentTime;
  assert.match(standby.src, /items\/3\//);
  await engine.enqueue([track(2)]);
  await engine.enqueue([track(4), track(5)], { next: true });
  assert.deepEqual(engine.queue.entries.map(entry => entry.track.id), [1, 2, 4, 5, 3, 2]);
  assert.equal(engine.activeElement, current);
  assert.equal(current.currentTime, position);
  assert.equal(current.paused, true);
  assert.match(standby.src, /items\/4\//);
  await engine.next();
  assert.equal(engine.track.id, 4);
});

test('stop keeps the queue and releases media ownership', async () => {
  const { engine, hub } = setup();
  await engine.playTracks([track(1), track(2)]);
  engine.stop();
  assert.equal(engine.status, 'idle');
  assert.equal(engine.queue.length, 2);
  assert.equal(hub.active, null);
  assert.equal(engine.activeElement.src, '');
  await engine.play();
  assert.equal(engine.status, 'playing');
  assert.equal(engine.track.id, 1);
});

test('video taking over pauses music', async () => {
  const { engine, hub } = setup();
  await engine.playTracks([track(1)]);
  hub.register({ kind: 'video', play() {}, pause() {}, toggle() {} }).activate();
  assert.equal(engine.status, 'paused');
});

test('after a video closes, the paused track is back on the OS card and hardware keys', async () => {
  const handlers = {};
  const mediaSession = { metadata: null, playbackState: 'none', setActionHandler: (name, fn) => { handlers[name] = fn; }, setPositionState() {} };
  const hub = createMediaHub({ mediaSession, MediaMetadataCtor: Object });
  const { engine } = setup({ mediaHub: hub });
  await engine.playTracks([track(1), track(2)]);
  engine.activeElement.ready(120);
  const video = hub.register({ kind: 'video', play() {}, pause() {}, toggle() {} });
  video.activate();
  video.setMetadata({ title: 'A movie' });
  assert.equal(engine.status, 'paused');
  // player.js #hide: state none, then deactivate.
  video.setPlaybackState('none');
  video.deactivate();
  assert.equal(hub.active?.kind, 'music', 'music owns the media keys again');
  assert.equal(mediaSession.metadata.title, 'Track 1');
  assert.equal(mediaSession.playbackState, 'paused');
  assert.equal(engine.status, 'paused', 'handing back never starts playback');
  handlers.play();
  await tick();
  assert.equal(engine.status, 'playing', 'the OS Play button resumes the music');
});

test('a stopped queue is not handed the OS card back', async () => {
  const mediaSession = { metadata: null, playbackState: 'none', setActionHandler() {}, setPositionState() {} };
  const hub = createMediaHub({ mediaSession, MediaMetadataCtor: Object });
  const { engine } = setup({ mediaHub: hub });
  await engine.playTracks([track(1)]);
  const video = hub.register({ kind: 'video', play() {}, pause() {}, toggle() {} });
  video.activate();
  engine.stop(); // sign-out / profile switch while the video plays
  video.deactivate();
  assert.equal(hub.active, null);
  assert.equal(mediaSession.metadata, null);
  assert.equal(mediaSession.playbackState, 'none');
});

test('the queue persists per profile and restores paused at 0', async () => {
  const { engine, saved, timers } = setup();
  engine.setProfile('p1');
  await engine.playTracks([track(1), track(2), track(3)], { startIndex: 1, context: { type: 'album', id: 900, title: 'Album' } });
  engine.activeElement.ready(120);
  engine.activeElement.advance(40);
  timers.at(-1)(); // debounce fires
  assert.ok(saved.has('p1'));
  const data = JSON.parse(saved.get('p1'));
  assert.equal(data.index, 1);
  assert.ok(!('position' in data), 'no position is stored');

  engine.setProfile('p2');
  assert.equal(engine.queue.length, 0);
  assert.equal(engine.status, 'idle');
  engine.setProfile('p1');
  assert.equal(engine.track.id, 2);
  assert.equal(engine.status, 'idle', 'restored paused, nothing loaded');
  assert.deepEqual(engine.queue.context, { type: 'album', id: 900, title: 'Album' });
  await engine.play();
  assert.equal(engine.activeElement.currentTime, 0);
  assert.equal(engine.status, 'playing');

  engine.close();
  assert.equal(saved.has('p1'), false, 'dismissing the player forgets the queue');
  engine.setProfile(null);
  assert.equal(engine.visible, false);
});

test('flush saves the queue and waits for a pending play report', async () => {
  let release;
  const gate = new Promise((resolve) => {
    release = resolve;
  });
  const posted = [];
  const { engine, saved } = setup({
    api: {
      post: async (path) => {
        posted.push(path);
        await gate;
        return { changed: [], truncated: false, nextEpisode: null };
      },
    },
  });
  engine.setProfile('p1');
  await engine.playTracks([track(1, 20)]);
  const el = engine.activeElement;
  el.ready(20);
  el.advance(11);
  await tick();
  let flushed = false;
  const flushing = engine.flush().then(() => {
    flushed = true;
  });
  await tick();
  assert.ok(saved.has('p1'), 'saved synchronously');
  assert.equal(flushed, false, 'waits for /played');
  release();
  await flushing;
  assert.equal(posted.length, 1);
});

test('volume applies to both elements and reports changes', async () => {
  const changes = [];
  const { a, b, engine } = setup({ onVolumeChange: (value) => changes.push(value) });
  engine.applyVolume({ volume: 0.4, muted: false });
  assert.equal(a.volume, 0.4);
  assert.equal(b.volume, 0.4);
  assert.equal(changes.length, 0, 'applying prefs does not echo');
  engine.setMuted(true);
  assert.equal(a.muted, true);
  engine.setVolume(0.7);
  assert.equal(b.volume, 0.7);
  assert.equal(b.muted, false, 'raising the volume unmutes');
  assert.deepEqual(changes, [{ volume: 0.4, muted: true }, { volume: 0.7, muted: false }]);
});
