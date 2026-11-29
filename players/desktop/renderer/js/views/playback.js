// Starts playback from browsing views through the player / music modules' public entry points.
// The modules are imported lazily (the player pulls in hls.js and its chrome only when needed), and
// a missing or broken entry point degrades to a toast instead of an unhandled rejection.
//
//   play({ itemId, versionId?, startPositionSeconds? }, item)   video (js/player/index.js → play)
//   playItem(item)                                               any video item: shows/seasons resolve to their
//                                                                NextUp / first unwatched episode first
//   playMusic(item, { shuffle })                                 album / artist / track (js/music/index.js → playItem)
//
// startPositionSeconds: null/undefined = resume per the user's state (server default); 0 = from the start.

import { isAbortError } from '../core/api.js';
import { store, userState } from '../core/store.js';
import { toast, toastError } from '../components/toast.js';
import { stopWarmStart, warmAudioIntent } from '../player/warm-start.js';

let playerModule = null;
let musicModule = null;

function loadPlayer() {
  playerModule ??= import('../player/index.js').catch((error) => {
    playerModule = null;
    throw error;
  });
  return playerModule;
}

function loadMusic() {
  musicModule ??= import('../music/index.js').catch((error) => {
    musicModule = null;
    throw error;
  });
  return musicModule;
}

function unavailable(kind) {
  toast(kind === 'music' ? "Music playback isn't available right now." : "Playback isn't available right now.", { kind: 'error', id: `${kind}-unavailable` });
}

/** Plays a video item. Errors the player already surfaced (error.handled) are not toasted twice. */
export async function play(target, item) {
  if (!target || typeof target.itemId !== 'number') return null;
  // A play starts: the idle-time warm-up (player/warm-start.js) stops now, before the player module loads — its step in flight
  // included (a play that waited for that step started 28–116 ms later).
  stopWarmStart();
  let module;
  try {
    module = await loadPlayer();
  } catch {
    unavailable('video');
    return null;
  }
  if (typeof module?.play !== 'function') {
    unavailable('video');
    return null;
  }
  try {
    return await module.play(target, item);
  } catch (error) {
    if (!isAbortError(error) && !error?.handled) toastError(error, "Couldn't start playback.");
    return null;
  }
}

/** First episode to play in a season: the first one not finished, else the first. */
function seasonStart(episodes) {
  const list = episodes ?? [];
  return list.find((episode) => !userState.of(episode)?.completed) ?? list[0] ?? null;
}

/**
 * Resolves the leaf to play for any video item: movies/episodes are themselves; a show plays its
 * NextUp episode (else the first episode of its first regular season); a season its first unwatched.
 */
export async function resolvePlayable(item, { signal } = {}) {
  if (!item) return null;
  if (item.type === 'movie' || item.type === 'episode') return item;
  if (item.type === 'season') {
    const season = await store.item(item.id).load({ signal });
    return seasonStart(season?.episodes);
  }
  if (item.type === 'show') {
    const show = await store.item(item.id).load({ signal });
    if (show?.nextEpisode) return show.nextEpisode;
    const seasons = [...(show?.seasons ?? [])].sort((a, b) => (a.index === 0) - (b.index === 0) || a.index - b.index);
    if (!seasons.length) return null;
    const season = await store.item(seasons[0].id).load({ signal });
    return season?.episodes?.[0] ?? null;
  }
  return null;
}

/** Plays any video item (context menus, cards): shows and seasons resolve to an episode first. */
export async function playItem(item) {
  stopWarmStart(); // Play was pressed: before the show's episode is even resolved
  try {
    const leaf = await resolvePlayable(item);
    if (!leaf) {
      toast('There is nothing to play here yet.', { kind: 'info', id: 'nothing-to-play' });
      return null;
    }
    return play({ itemId: leaf.id }, leaf);
  } catch (error) {
    if (!isAbortError(error)) toastError(error, "Couldn't start playback.");
    return null;
  }
}

/** Plays an album, artist or track through the music queue. */
export async function playMusic(item, options = {}) {
  stopWarmStart(); // any play: the warm-up's clip never decodes beside it
  let module;
  try {
    module = await loadMusic();
  } catch {
    unavailable('music');
    return;
  }
  if (typeof module?.playItem !== 'function') {
    unavailable('music');
    return;
  }
  try {
    await module.playItem(item, options);
  } catch (error) {
    if (!isAbortError(error) && !error?.handled) toastError(error, "Couldn't play this.");
  }
}

/** Warms the player module (e.g. on detail pages) so the first Play is instant. */
export function preloadPlayer() {
  loadPlayer().catch(() => {});
}

/**
 * A view that leads to a play has opened (a detail page, a music view): what the first play would pay
 * for is warmed — the player module (`video`), and the audio path (player/warm-start.js warmAudioIntent: in an idle period,
 * never in the way of the view's first paint or a key). Returns the release the view hands to ctx.onCleanup: leaving lets
 * go of a warm-up still running.
 */
export function playIntent({ video = true } = {}) {
  if (video) preloadPlayer();
  return warmAudioIntent();
}
