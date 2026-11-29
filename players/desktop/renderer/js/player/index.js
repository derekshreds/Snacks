// Video player public entry (views/playback.js imports this lazily; preloadPlayer() warms it).
//
//   play(target, item?)
//     target: { itemId, versionId?, startPositionSeconds? }   (FeaturedItem.playTarget fits)
//             startPositionSeconds null/undefined = resume per the user's state (server decides)
//     item:   optional ItemSummary for instant chrome (title/backdrop) while the session starts
//     → Promise<{ itemId } | null>
//   isOpen() → boolean
//   close()  → Promise (final progress + DELETE /playback/sessions/{id}, focus back to the opener)
//   loadHls() → Promise<Hls>  (vendored hls.js, loaded once)
//
// Importing this module has no side effects: the player (its DOM, keys layer, media.js engine) is
// created on the first play(). hls.js loads on the first HLS session.

import { getPlayer, hasPlayer } from './player.js';
import { stopWarmStart } from './warm-start.js';

export { loadHls } from './hls-loader.js';

export function play(target, item) {
  stopWarmStart('player'); // the first load does the warm-up's work itself now (warm-start.js; views/playback.js stops it first)
  return getPlayer().play(target, item ?? null);
}

export function isOpen() {
  return hasPlayer() && getPlayer().isOpen;
}

export async function close() {
  if (hasPlayer()) await getPlayer().close();
}
