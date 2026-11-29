// Music entry point (signatures kept from the original stub, so views written against it keep working).
//
//   playTracks(tracks, { startIndex, shuffle, context })   replace the queue and play
//   enqueue(tracks, { next })                              add to the queue (toast confirms)
//   playItem(item, { shuffle })                            album / artist / track → resolve and play
//   queueItem(item, { next })                              album / artist / track → resolve and enqueue
//   mountDock(element)                                     mini player dock (main.js passes .dock-slot)
//   music                                                  the engine (state + transport), see engine.js
//
// The engine streams GET /items/{id}/stream?codecs=…, reports POST /items/{id}/played, never
// resumes tracks, preloads the next track for near-gapless playback, owns music in media.js and
// keeps the queue per profile (music/player.js).

import { html, render } from '../core/render.js';
import { syncVolume } from './player.js';
import '../components/mini-player.js';

export { music, playTracks, playItem, enqueue, queueItem, openNowPlaying, isCurrentTrack } from './player.js';

/** Renders the dock into main.js's .dock-slot (once). */
export function mountDock(element) {
  if (!element || element.querySelector('snacks-mini-player')) return;
  syncVolume(); // boot loaded the shell prefs just before rendering the shell
  render(html`<snacks-mini-player></snacks-mini-player>`, element);
}
