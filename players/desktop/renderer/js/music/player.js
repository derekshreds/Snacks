// The app-wide music player: one engine (music/engine.js) wired to the DOM, the API, the store,
// media.js, shell prefs (volume) and the session (per-profile queue). Components and views import
// from here; music/index.js re-exports the public API plus the dock.
//
//   music                         the engine (state getters, transport, queue ops, subscribe)
//   playTracks(tracks, opts)      replace the queue and play (opts: startIndex, shuffle, context)
//   playItem(item, opts)          album / artist / track → resolve tracks and play (opts: shuffle)
//   enqueue(tracks, opts)         add tracks (opts: next, label) with a confirmation toast
//   queueItem(item, opts)         resolve an album/artist/track and enqueue it (opts: next)
//   openNowPlaying()              the full-screen player route

import { api, isAbortError } from '../core/api.js';
import { store } from '../core/store.js';
import { media } from '../core/media.js';
import { session } from '../core/session.js';
import { shell } from '../core/shell.js';
import { artUrl, pickArtwork } from '../core/images.js';
import { toast, toastError } from '../components/toast.js';
import { createMusicEngine } from './engine.js';
import { supportedCodecs } from './codecs.js';
import { createQueueStorage } from './storage.js';
import { createResolver } from './resolve.js';
import { stopWarmStart } from '../player/warm-start.js';

// ---- Elements: the page's <audio> plus a twin for gapless preloading ----------------------------

function audioElements() {
  const primary = document.getElementById('audio') ?? document.body.appendChild(document.createElement('audio'));
  const twin = document.createElement('audio');
  twin.id = 'audio-next';
  twin.preload = 'auto';
  primary.preload = 'auto';
  primary.after(twin);
  return [primary, twin];
}

// ---- Error diagnosis: <audio> errors don't say why, the API envelope does -----------------------

async function diagnose(url) {
  if (!url) return null;
  try {
    const response = await fetch(url, { headers: { Range: 'bytes=0-1' }, cache: 'no-store' });
    if (response.ok) {
      response.body?.cancel().catch(() => {});
      return { code: 'decode', message: null };
    }
    const body = await response.json().catch(() => null);
    return { code: body?.error ?? 'unknown', message: typeof body?.message === 'string' ? body.message : null };
  } catch {
    return { code: 'unreachable', message: "Can't reach your Snacks server." };
  }
}

// ---- Media Session artwork ------------------------------------------------------------------------
// Chromium only accepts http/https/data/blob artwork for the OS now-playing card, and the app runs
// on snacks://. So the cover is fetched through the proxy (immutable, cached) and handed over as
// a blob: URL; a few recent ones are kept (Previous/Next reuse them) and older ones revoked.

const ART_CACHE_LIMIT = 4;
const artCache = new Map(); // artwork URL → Promise<blob: URL | null>

function artworkEntry(url) {
  return [{ src: url, sizes: '500x500' }];
}

function mediaArtwork(track) {
  const src = artUrl(pickArtwork(track, 'square'), 500);
  if (!src) return [];
  if (/^https?:$/.test(location.protocol)) {
    try {
      return artworkEntry(new URL(src, location.href).href);
    } catch {
      return [];
    }
  }
  if (!artCache.has(src)) {
    const promise = fetch(src)
      .then((response) => (response.ok ? response.blob() : null))
      .then((blob) => (blob ? URL.createObjectURL(blob) : null))
      .catch(() => null);
    artCache.set(src, promise);
    if (artCache.size > ART_CACHE_LIMIT) {
      const [oldest, stale] = artCache.entries().next().value;
      artCache.delete(oldest);
      stale.then((url) => url && URL.revokeObjectURL(url));
    }
  }
  return artCache.get(src).then((url) => (url ? artworkEntry(url) : []));
}

// ---- Volume lives in the shell's device prefs (shared with the video player) -------------------

let volumeTimer = null;

function saveVolume({ volume, muted }) {
  clearTimeout(volumeTimer);
  volumeTimer = setTimeout(() => {
    shell.prefs.set({ device: { volume, muted } }).catch(() => {});
  }, 250);
}

const elements = audioElements();

// ---- The music's analyser (Now Playing's visuals) --------------------------------------------------
// Web Audio over both <audio> elements, made on first use and kept for the page's life: an element routed through Web
// Audio never leaves it. Each element still applies its own volume and mute before the graph (measured on Electron 43),
// so the sound and the volume control are unchanged; the visuals shift the analyser by the volume (visuals/model.js).
let tap = null;

/** The analyser of the music playing, or null when Web Audio is unavailable. */
export function musicAnalyser() {
  if (tap !== null) return tap.analyser;
  try {
    const context = new AudioContext();
    const analyser = context.createAnalyser();
    analyser.fftSize = 2048;
    analyser.smoothingTimeConstant = 0.7;
    for (const element of elements) {
      const source = context.createMediaElementSource(element);
      source.connect(context.destination);
      source.connect(analyser);
    }
    // The music now sounds only through this context: never left suspended (a device change, waking from sleep).
    const resume = () => { if (context.state === 'suspended') context.resume().catch(() => {}); };
    context.addEventListener('statechange', resume);
    resume();
    tap = { context, analyser };
  } catch (error) {
    console.warn('Music visuals: no Web Audio analyser', error);
    tap = { context: null, analyser: null };
  }
  return tap.analyser;
}

// A new selection, closing the player, clearing Up next or changing profile supersedes any
// outstanding lookups. A slow response must never restart playback or refill a cleared queue.
let request = 0;
let additions = Promise.resolve();
function cancelPending() {
  request += 1;
  additions = Promise.resolve();
}

// Commit selections in click order. Once the caller has its list, it updates the queue
// synchronously. Further selections needn't wait for audio to buffer or a failed lookup to retry.
function pendingSelection(selection) {
  additions = selection.then(() => {}, () => {});
  return selection;
}

export const music = createMusicEngine({
  elements,
  api,
  applyStateChange: (change) => store.applyStateChange(change),
  mediaHub: media,
  storage: createQueueStorage(),
  codecs: supportedCodecs(elements[0]),
  diagnose,
  notify: (message, { kind = 'info' } = {}) => toast(message, { kind, id: 'music-status' }),
  artworkFor: mediaArtwork,
  onVolumeChange: saveVolume,
  onCancelPending: cancelPending,
});

/** Re-reads volume from the shell prefs cache (after boot or a profile switch loaded them). */
export function syncVolume() {
  const device = shell.prefs.get()?.device ?? {};
  music.applyVolume({ volume: typeof device.volume === 'number' ? device.volume : 1, muted: Boolean(device.muted) });
}

shell.prefs.subscribe((prefs) => {
  const device = prefs?.device ?? {};
  if (device.volume !== music.volume || Boolean(device.muted) !== music.muted) syncVolume();
});

// ---- Session: the queue belongs to the active profile ---------------------------------------------

function profileFor(state) {
  // The picker opened from "Switch profile" keeps the profile active: music keeps playing there.
  return state?.phase === 'app' || state?.phase === 'profiles' ? state.activeProfileKey ?? null : null;
}

session.state.subscribe((state) => {
  music.setProfile(profileFor(state));
  syncVolume();
});
music.setProfile(profileFor(session.current));

// ---- Public API ---------------------------------------------------------------------------------------

const resolver = createResolver({ loadItem: (id, signal) => store.item(id).load({ signal }) });

/**
 * Replaces the queue and plays.
 *   shuffle: true  → shuffle on, random first track (unless startIndex is given)
 *            false → shuffle off ("Play")
 *            undefined → keep the current shuffle mode (picking a track in a list)
 */
export function playTracks(tracks, { startIndex, shuffle, context = null } = {}) {
  stopWarmStart('music'); // a play: the warm-ups stop now (player/warm-start.js; views/playback.js stops them first on its paths)
  cancelPending();
  const list = (tracks ?? []).filter((track) => track && typeof track.id === 'number');
  if (!list.length) return Promise.resolve();
  syncVolume();
  return music.playTracks(list, {
    startIndex: startIndex ?? 0,
    shuffle,
    randomStart: shuffle === true && startIndex === undefined,
    context,
  });
}

/** Resolves an album / artist / track and plays it. Resolves when playback was asked to start. */
export async function playItem(item, { shuffle } = {}) {
  stopWarmStart('music'); // as playTracks: from the album / artist pages, track lists, menus — before the tracks resolve
  const token = ++request;
  try {
    const all = shuffle === true && item?.type === 'artist';
    const { tracks, startIndex, context } = await pendingSelection(resolver.forItem(item, { all }));
    if (token !== request) return;
    if (!tracks.length) {
      toast("There's nothing to play here yet.", { kind: 'info', id: 'music-status' });
      return;
    }
    syncVolume();
    await music.playTracks(tracks, {
      startIndex,
      shuffle,
      randomStart: shuffle === true && item.type !== 'track',
      context,
    });
  } catch (error) {
    if (isAbortError(error) || token !== request) return;
    toastError(error, "Couldn't start playback.");
  }
}

function quoted(text) {
  return text ? `“${text}”` : 'Your selection';
}

/** Adds tracks to the queue (next = right after the current track) and confirms with a toast. */
export async function enqueue(tracks, { next = false, label, context = null } = {}) {
  const list = (tracks ?? []).filter((track) => track && typeof track.id === 'number' && track.available !== false);
  if (!list.length) {
    toast('No playable songs.', { kind: 'info', id: 'music-queue' });
    return;
  }
  const startsPlayback = !music.current;
  if (startsPlayback) {
    stopWarmStart('music');
    syncVolume();
  }
  await music.enqueue(list, { next, context });
  if (startsPlayback) return;
  const what = label ?? (list.length === 1 ? quoted(list[0].title) : `${list.length} songs`);
  const plural = !label && list.length > 1;
  toast(next ? `${what} ${plural ? 'play' : 'plays'} next` : `Added ${what} to the queue`, { kind: 'success', id: 'music-queue' });
}

/** Preserve click order when an album needs loading. A new Play or profile invalidates old requests. */
export async function queueItem(item, { next = false } = {}) {
  const token = request;
  try {
    const tracks = await pendingSelection(additions.then(() => token === request ? resolver.forQueue(item) : null));
    if (token !== request || !item || (!music.current && media.active?.kind === 'video')) return;
    const context = item.type === 'track' ? null : item;
    await enqueue(tracks, { next, context, label: context ? quoted(item.title) : undefined });
  } catch (error) {
    if (token === request && !isAbortError(error)) toastError(error, "Couldn't add to the queue.");
  }
}

/** Opens the full-screen player (optionally with the queue panel open). */
export function openNowPlaying({ queue = false } = {}) {
  const target = queue ? '#/now-playing?queue=1' : '#/now-playing';
  if (location.hash !== target) location.hash = target;
}

/** True when `trackId` is the current track. */
export function isCurrentTrack(trackId) {
  return music.track?.id === trackId;
}
