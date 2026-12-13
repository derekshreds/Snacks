// Music playback engine. DOM-free: the two <audio> elements, the API, storage, the media hub and
// toasts are injected, so the engine runs against fake elements in node tests
// (tests/renderer/music-engine.test.mjs).
//
// Playback model:
//   - Every track streams from GET /items/{id}/stream?codecs=… (Range, no session) and always starts
//     at 0: tracks never resume.
//   - A play counts once per play of an entry, when ≥ 50 % of the track or ≥ 240 s was actually
//     listened to (seeks don't count): POST /items/{id}/played { secondsPlayed } → StateChange.
//   - Near-gapless: two elements play ping-pong. When the current track has ≤ 30 s left, the next
//     entry is preloaded into the idle element; on 'ended' the engine swaps elements and plays.
//     Every new track loads into the idle element, so the active element never sees a src change
//     (no stray 'pause' events while loading).
//   - Generation guards: every start bumps `generation`; async continuations (play() promises,
//     error diagnosis) from an older generation are dropped, and events from the idle element are
//     ignored, so a late event can never advance the queue or flip the UI.
//   - Media ownership: the engine registers with media.js (kind 'music') and activates when it
//     starts playing, which pauses the video player (and vice versa).
//   - The queue persists per profile (storage), debounced; positions are never stored.

import { createQueue } from './queue.js';

export const PRELOAD_LEAD_SECONDS = 30;
export const PLAYED_CAP_SECONDS = 240;
export const MAX_CONSECUTIVE_ERRORS = 3;
export const RESTART_THRESHOLD_SECONDS = 3;
const POSITION_REPORT_MS = 5000;

/** Seconds of listening that make a play count: half the track, capped at 240 s. */
export function playedThreshold(durationSeconds) {
  return Number.isFinite(durationSeconds) && durationSeconds > 0
    ? Math.min(PLAYED_CAP_SECONDS, durationSeconds * 0.5)
    : PLAYED_CAP_SECONDS;
}

/** Default stream URL builder: server-relative, codecs as a comma list ([a-z0-9] only, per the proxy). */
export function streamPath(trackId, codecs = []) {
  const list = codecs.filter((codec) => /^[a-z0-9]{1,16}$/.test(codec));
  return `/api/media/v1/items/${trackId}/stream${list.length ? `?codecs=${list.join(',')}` : ''}`;
}

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const finite = (value) => (Number.isFinite(value) ? value : null);

export function createMusicEngine({
  elements,
  api,
  applyStateChange = () => {},
  mediaHub = null,
  storage = null,
  codecs = [],
  streamUrl = streamPath,
  diagnose = async () => null,
  notify = () => {},
  artworkFor = () => [],
  onVolumeChange = () => {},
  onCancelPending = () => {},
  random = Math.random,
  now = () => Date.now(),
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = (id) => clearTimeout(id),
  persistDelayMs = 400,
} = {}) {
  if (!elements || elements.length < 2) throw new TypeError('The music engine needs two audio elements.');

  const queue = createQueue({ random });
  const slots = elements.slice(0, 2).map((el) => ({ el, key: null, url: null }));
  let active = 0;
  let generation = 0;
  let failedGeneration = -1;
  let status = 'idle'; // idle | loading | playing | paused | error
  let buffering = false;
  let error = null;
  let consecutiveErrors = 0;
  let pendingSeek = null;
  let listen = null; // { key, id, seconds, last, reported, duration }
  let lastPositionReport = 0;
  let profileKey = null;
  let persistTimer = null;
  let volume = 1;
  let muted = false;
  const pendingReports = new Set();

  // ---- Change notifications (batched per microtask; listeners get the Set of reasons) ----------

  const subscribers = new Set();
  let reasons = null;

  function emit(reason) {
    if (!reasons) {
      reasons = new Set();
      queueMicrotask(() => {
        const batch = reasons;
        reasons = null;
        for (const fn of [...subscribers]) {
          try {
            fn(batch);
          } catch (failure) {
            if (typeof globalThis.reportError === 'function') globalThis.reportError(failure);
          }
        }
      });
    }
    reasons.add(reason);
  }

  // ---- Media hub (OS now-playing card, hardware keys, video/music arbitration) -------------------

  const controls = {
    kind: 'music',
    play: () => play(),
    pause: () => pause(),
    toggle: () => toggle(),
    stop: () => stop(),
    seekBy: (seconds) => seekBy(seconds),
    seekTo: (seconds) => seekTo(seconds),
    next: () => next(),
    previous: () => previous(),
    // Defined before register(): the hub only collects flushers at registration time.
    flush: () => flush(),
    // A video that paused us has closed: put the paused track back on the OS card (no playback).
    reclaim: () => reclaimMediaSession(),
  };
  const handle = mediaHub?.register(controls) ?? null;

  /**
   * OS now-playing card. `artworkFor` may return the artwork list or a Promise of it (snacks://
   * covers must be turned into blob: URLs first); a late list only applies while the same entry
   * is still current.
   */
  function mediaMetadata() {
    const entry = queue.current;
    const track = entry?.track;
    if (!track || !handle) return;
    const meta = {
      title: track.title || 'Untitled track',
      artist: track.artistName || track.grandparent?.title || '',
      album: track.parent?.title || '',
    };
    let artwork = [];
    try {
      artwork = artworkFor(track) ?? [];
    } catch {
      artwork = [];
    }
    if (typeof artwork?.then === 'function') {
      handle.setMetadata({ ...meta, artwork: [] });
      artwork.then((list) => {
        if (queue.current === entry && Array.isArray(list) && list.length) handle.setMetadata({ ...meta, artwork: list });
      }, () => {});
      return;
    }
    handle.setMetadata({ ...meta, artwork: Array.isArray(artwork) ? artwork : [] });
  }

  function reclaimMediaSession() {
    if (!handle || !queue.current || status === 'idle') return false;
    mediaMetadata();
    handle.setPlaybackState(status === 'playing' ? 'playing' : 'paused');
    mediaPosition(true);
    return true;
  }

  function mediaPosition(force = false) {
    if (!handle) return;
    const at = now();
    if (!force && at - lastPositionReport < POSITION_REPORT_MS) return;
    lastPositionReport = at;
    const el = slots[active].el;
    handle.setPosition({ duration: duration(), position: position(), playbackRate: finite(el.playbackRate) ?? 1 });
  }

  // ---- Element slots ------------------------------------------------------------------------------

  function activeSlot() {
    return slots[active];
  }

  function idleSlot() {
    return slots[1 - active];
  }

  function loadInto(slot, entry) {
    const url = streamUrl(entry.track.id, codecs);
    slot.key = entry.key;
    slot.url = url;
    slot.el.preload = 'auto';
    slot.el.volume = volume;
    slot.el.muted = muted;
    slot.el.src = url;
    return url;
  }

  /** Stops an element and drops its source (frees the connection). */
  function release(slot) {
    try {
      slot.el.pause();
    } catch {
      /* ignore */
    }
    if (slot.url) {
      slot.el.removeAttribute('src');
      try {
        slot.el.load();
      } catch {
        /* ignore */
      }
    }
    slot.key = null;
    slot.url = null;
  }

  /** Drops a preload that no longer matches what plays next, and preloads when it's time. */
  function syncPreload() {
    const standby = idleSlot();
    const upcoming = queue.peekNext({ auto: true });
    const wanted = upcoming && !upcoming.repeat ? upcoming.entry : null;
    if (standby.key !== null && standby.key !== wanted?.key) release(standby);
    if (!wanted || standby.key === wanted.key || status === 'idle' || status === 'error') return;
    const remaining = duration() - position();
    if (Number.isFinite(remaining) && duration() > 0 && remaining <= PRELOAD_LEAD_SECONDS) loadInto(standby, wanted);
  }

  // ---- Position --------------------------------------------------------------------------------

  function position() {
    const slot = activeSlot();
    if (!slot.key) return 0;
    return finite(slot.el.currentTime) ?? 0;
  }

  function duration() {
    const slot = activeSlot();
    const fromElement = slot.key ? finite(slot.el.duration) : null;
    if (fromElement && fromElement > 0) return fromElement;
    return finite(queue.current?.track.durationSeconds) ?? 0;
  }

  // ---- Listening accounting (/played) ------------------------------------------------------------

  function startListening(entry) {
    listen = entry
      ? { key: entry.key, id: entry.track.id, seconds: 0, last: null, reported: false, duration: entry.track.durationSeconds }
      : null;
  }

  function countListening(el) {
    if (!listen || el.paused) return;
    const time = finite(el.currentTime);
    if (time === null) return;
    if (listen.last !== null) {
      const delta = time - listen.last;
      // timeupdate fires ~4×/s; anything bigger than a few seconds of playback is a seek.
      if (delta > 0 && delta <= 4 * (finite(el.playbackRate) ?? 1) + 1) listen.seconds += delta;
    }
    listen.last = time;
    const total = finite(el.duration) ?? listen.duration;
    if (!listen.reported && listen.seconds >= playedThreshold(total)) reportPlayed(listen);
  }

  function reportPlayed(record) {
    record.reported = true;
    const request = Promise.resolve()
      .then(() => api.post(`/items/${record.id}/played`, { secondsPlayed: Math.round(record.seconds) }))
      .then((change) => {
        if (change) applyStateChange(change);
      })
      .catch(() => {
        /* a missed play count is not worth interrupting the music */
      });
    pendingReports.add(request);
    request.finally(() => pendingReports.delete(request));
  }

  // ---- Element events (only the active element counts) ---------------------------------------------

  function bind(slot) {
    const on = (type, fn) => slot.el.addEventListener(type, (event) => {
      if (slots[active] === slot && slot.key !== null) fn(event);
    });
    on('playing', () => {
      status = 'playing';
      buffering = false;
      error = null;
      consecutiveErrors = 0;
      handle?.setPlaybackState('playing');
      mediaPosition(true);
      emit('status');
    });
    on('pause', () => {
      // Browsers fire 'pause' right before 'ended'; onEnded() decides what happens next, so the UI
      // and the OS card never flash "paused" between two tracks.
      if (status === 'idle' || slot.el.ended) return;
      if (status !== 'error') status = 'paused';
      buffering = false;
      handle?.setPlaybackState('paused');
      mediaPosition(true);
      emit('status');
    });
    on('waiting', () => {
      buffering = true;
      emit('status');
    });
    on('canplay', () => {
      // While playing, 'playing' clears buffering; a paused element that can play isn't buffering.
      if (buffering && slot.el.paused && status === 'paused') {
        buffering = false;
        emit('status');
      }
    });
    const metadata = () => {
      if (pendingSeek !== null) {
        const target = pendingSeek;
        pendingSeek = null;
        seekTo(target);
      }
      emit('time');
    };
    on('loadedmetadata', metadata);
    on('durationchange', () => emit('time'));
    on('seeking', () => {
      if (listen) listen.last = null;
    });
    on('seeked', () => mediaPosition(true));
    on('timeupdate', () => {
      countListening(slot.el);
      syncPreload();
      mediaPosition();
      emit('time');
    });
    on('ended', () => onEnded());
    // The idle element's errors only invalidate its preload.
    slot.el.addEventListener('error', () => {
      if (slots[active] === slot && slot.key !== null) fail(generation);
      else if (slot.key !== null) release(slot);
    });
  }
  slots.forEach(bind);

  // ---- Starting tracks -------------------------------------------------------------------------------

  async function playActive(token) {
    const slot = activeSlot();
    handle?.activate();
    mediaMetadata();
    try {
      await slot.el.play();
    } catch (failure) {
      if (token !== generation || activeSlot() !== slot) return;
      if (failure?.name === 'AbortError') return;
      if (failure?.name === 'NotAllowedError') {
        status = 'paused';
        buffering = false;
        emit('status');
        return;
      }
      fail(token);
    }
  }

  /** Loads the current entry from 0 into the idle element (or uses its preload), then swaps. */
  function startCurrent({ autoplay = true } = {}) {
    const token = ++generation;
    const entry = queue.current;
    pendingSeek = null;
    if (!entry) {
      slots.forEach(release);
      status = 'idle';
      buffering = false;
      startListening(null);
      handle?.deactivate();
      emit('track');
      emit('status');
      return Promise.resolve();
    }
    const previous = activeSlot();
    const target = idleSlot();
    const url = streamUrl(entry.track.id, codecs);
    if (target.key !== entry.key || target.url !== url) loadInto(target, entry);
    active = slots.indexOf(target);
    release(previous);
    try {
      if (target.el.currentTime) target.el.currentTime = 0; // never resume
    } catch {
      /* not seekable yet: it starts at 0 anyway */
    }
    status = autoplay ? 'loading' : 'paused';
    buffering = autoplay;
    error = null;
    startListening(entry);
    lastPositionReport = 0;
    emit('track');
    emit('status');
    emit('time');
    persistSoon();
    if (!autoplay) return Promise.resolve();
    return playActive(token);
  }

  function onEnded() {
    const upcoming = queue.peekNext({ auto: true });
    if (upcoming?.repeat) {
      // Repeat one: replay in place (a new play for the /played count).
      const slot = activeSlot();
      slot.el.currentTime = 0;
      startListening(queue.current);
      playActive(generation);
      return;
    }
    if (upcoming) {
      queue.advance({ auto: true });
      emit('queue');
      startCurrent({ autoplay: true });
      return;
    }
    // End of the queue: back to the first entry, paused (nothing is lost; Play starts it again).
    const first = queue.entries[0];
    if (first) queue.jump(first.key);
    emit('queue');
    startCurrent({ autoplay: false });
    handle?.setPlaybackState('paused');
  }

  async function fail(token) {
    if (token !== generation || failedGeneration === token) return;
    failedGeneration = token;
    const slot = activeSlot();
    const entry = queue.current;
    const url = slot.url;
    buffering = false;
    let detail = null;
    try {
      detail = await diagnose(url);
    } catch {
      detail = null;
    }
    if (token !== generation) return;
    release(slot);
    consecutiveErrors += 1;
    const title = entry?.track.title ? `“${entry.track.title}”` : 'This track';
    const message = detail?.message || `${title} couldn't be played.`;
    const hasNext = Boolean(queue.peekNext({ auto: false }));
    if (hasNext && consecutiveErrors < MAX_CONSECUTIVE_ERRORS) {
      notify(`${message} Skipping to the next track.`, { kind: 'error' });
      queue.advance({ auto: false });
      emit('queue');
      startCurrent({ autoplay: true });
      return;
    }
    status = 'error';
    error = message;
    handle?.setPlaybackState('paused');
    notify(message, { kind: 'error' });
    emit('status');
  }

  // ---- Transport ---------------------------------------------------------------------------------------

  function isPlaying() {
    return status === 'playing' || status === 'loading';
  }

  function play() {
    if (!queue.current) return Promise.resolve();
    const slot = activeSlot();
    if (status === 'idle' || status === 'error' || slot.key !== queue.current.key) {
      consecutiveErrors = 0;
      return startCurrent({ autoplay: true });
    }
    if (slot.el.ended) slot.el.currentTime = 0;
    if (status === 'paused') {
      status = 'loading';
      emit('status');
    }
    return playActive(generation);
  }

  function pause() {
    const slot = activeSlot();
    if (!slot.key) return;
    slot.el.pause();
  }

  function toggle() {
    return isPlaying() ? pause() : play();
  }

  function seekTo(seconds) {
    if (!queue.current) return;
    const slot = activeSlot();
    const target = Math.max(0, Number(seconds) || 0);
    if (!slot.key) {
      // Nothing loaded (restored queue): load paused, then seek once metadata arrives.
      startCurrent({ autoplay: false });
      pendingSeek = target;
      return;
    }
    if (!(slot.el.readyState >= 1)) {
      pendingSeek = target;
      return;
    }
    const end = duration();
    slot.el.currentTime = end > 0 ? clamp(target, 0, Math.max(0, end - 0.05)) : target;
    if (listen) listen.last = null;
    emit('time');
  }

  function seekBy(delta) {
    seekTo(position() + (Number(delta) || 0));
  }

  function next() {
    if (!queue.current) return Promise.resolve();
    const entry = queue.advance({ auto: false });
    if (!entry) {
      // Past the end: back to the first entry, paused.
      const first = queue.entries[0];
      if (first) queue.jump(first.key);
      emit('queue');
      return startCurrent({ autoplay: false });
    }
    emit('queue');
    return startCurrent({ autoplay: true });
  }

  function previous() {
    if (!queue.current) return Promise.resolve();
    if (position() > RESTART_THRESHOLD_SECONDS) {
      seekTo(0);
      return Promise.resolve();
    }
    const entry = queue.retreat();
    if (!entry) {
      seekTo(0);
      return Promise.resolve();
    }
    emit('queue');
    return startCurrent({ autoplay: true });
  }

  /** Pauses and releases both elements; keeps the queue (sign-out, profile switch, media.stopAll). */
  function stop() {
    onCancelPending();
    generation += 1;
    pendingSeek = null;
    slots.forEach(release);
    status = 'idle';
    buffering = false;
    startListening(null);
    handle?.deactivate();
    emit('status');
    emit('time');
  }

  // ---- Queue operations ----------------------------------------------------------------------------

  function queueChanged() {
    syncPreload();
    persistSoon();
    emit('queue');
  }

  function playTracks(tracks, { startIndex = 0, shuffle, randomStart = false, context = null } = {}) {
    const entry = queue.replace(tracks, { startIndex, shuffle, randomStart, context });
    consecutiveErrors = 0;
    emit('queue');
    if (!entry) return startCurrent({ autoplay: false });
    return startCurrent({ autoplay: true });
  }

  /** Adds tracks after the current one (next) or at the end. Starts playing an empty queue. */
  function enqueue(tracks, { next: playNext = false, context = null } = {}) {
    const wasEmpty = !queue.current;
    const added = playNext ? queue.insertNext(tracks, context) : queue.append(tracks, context);
    if (!added.length) return Promise.resolve(added);
    if (wasEmpty) {
      emit('queue');
      return startCurrent({ autoplay: true }).then(() => added);
    }
    queueChanged();
    return Promise.resolve(added);
  }

  function jump(key) {
    if (queue.current?.key === key) return play();
    if (!queue.jump(key)) return Promise.resolve();
    emit('queue');
    return startCurrent({ autoplay: true });
  }

  function remove(key) {
    if (queue.remove(key)) queueChanged();
  }

  function move(key, upcomingPosition) {
    if (queue.move(key, upcomingPosition)) queueChanged();
  }

  function clearUpcoming() {
    onCancelPending();
    queue.clearUpcoming();
    queueChanged();
  }

  function toggleShuffle() {
    queue.toggleShuffle();
    queueChanged();
  }

  function cycleRepeat() {
    queue.cycleRepeat();
    queueChanged();
  }

  /** The user dismissed the player: stop and forget the queue. */
  function close() {
    stop();
    queue.clear();
    persistNow();
    emit('queue');
    emit('track');
  }

  // ---- Persistence (per profile) ---------------------------------------------------------------------

  function persistNow() {
    clearTimer(persistTimer);
    persistTimer = null;
    if (!storage || !profileKey) return;
    try {
      if (queue.length) storage.save(profileKey, queue.serialize());
      else storage.remove(profileKey);
    } catch {
      /* storage full or unavailable: the queue still works for this session */
    }
  }

  function persistSoon() {
    if (!storage || !profileKey) return;
    clearTimer(persistTimer);
    persistTimer = setTimer(persistNow, persistDelayMs);
  }

  /**
   * Switches the queue to a profile's saved one (paused, nothing loaded). null unloads (sign-out).
   * The outgoing profile's queue is saved first.
   */
  function setProfile(key) {
    const next = key ?? null;
    if (next === profileKey) return;
    if (profileKey !== null) persistNow();
    stop();
    queue.clear();
    profileKey = next;
    if (profileKey && storage) {
      let saved = null;
      try {
        saved = storage.load(profileKey);
      } catch {
        saved = null;
      }
      queue.restore(saved);
    }
    emit('queue');
    emit('track');
  }

  async function flush() {
    persistNow();
    await Promise.allSettled([...pendingReports]);
  }

  // ---- Volume ------------------------------------------------------------------------------------------

  function applyVolume({ volume: nextVolume = volume, muted: nextMuted = muted } = {}) {
    volume = clamp(Number(nextVolume) || 0, 0, 1);
    muted = Boolean(nextMuted);
    for (const slot of slots) {
      slot.el.volume = volume;
      slot.el.muted = muted;
    }
    emit('volume');
  }

  function setVolume(value) {
    applyVolume({ volume: value, muted: Number(value) > 0 ? false : muted });
    onVolumeChange({ volume, muted });
  }

  function setMuted(value) {
    applyVolume({ muted: value });
    onVolumeChange({ volume, muted });
  }

  // ---- Public surface -----------------------------------------------------------------------------------

  return {
    controls,
    queue,
    play,
    pause,
    toggle,
    stop,
    seekTo,
    seekBy,
    next,
    previous,
    playTracks,
    enqueue,
    jump,
    remove,
    move,
    clearUpcoming,
    toggleShuffle,
    cycleRepeat,
    close,
    setProfile,
    flush,
    applyVolume,
    setVolume,
    setMuted,
    isPlaying,
    /** fn(Set<'queue'|'track'|'status'|'time'|'volume'>) after changes (batched). Returns unsubscribe. */
    subscribe(fn) {
      subscribers.add(fn);
      return () => subscribers.delete(fn);
    },
    get status() {
      return status;
    },
    get buffering() {
      return buffering;
    },
    get error() {
      return error;
    },
    get current() {
      return queue.current;
    },
    get track() {
      return queue.current?.track ?? null;
    },
    get visible() {
      return queue.length > 0;
    },
    get position() {
      return position();
    },
    get duration() {
      return duration();
    },
    get volume() {
      return volume;
    },
    get muted() {
      return muted;
    },
    get profileKey() {
      return profileKey;
    },
    /** For tests: which element is playing. */
    get activeElement() {
      return activeSlot().el;
    },
    get generation() {
      return generation;
    },
  };
}
