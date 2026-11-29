// "Can't play here" answers learned from POST /playback/sessions. DOM-free.
//
// A version's `playable`/`unplayableReason` on /items/{id} only covers what the server knows without
// a device (a missing file). Device-specific reasons (422 hdr_tonemap_unavailable,
// transcode_unavailable, no_video, dolby_vision_p5_unsupported) arrive when this device tries to play,
// with the server's sentence. The player records them here so the detail page can say the same thing
// next to its Play button for the rest of the app session (and drop it on a profile switch).
//
//   playability.record(itemId, versionId | null, { code, message })   null = the item's default version
//   playability.of(itemId, versionId | null) → { code, message } | null
//   playability.subscribe(fn) → unsubscribe     fn(itemId) after each change
//   playability.clear()

import { createEmitter } from './emitter.js';

const key = (itemId, versionId) => `${itemId}:${versionId ?? 'default'}`;

export function createPlayability() {
  const entries = new Map();
  const events = createEmitter();
  return {
    record(itemId, versionId, { code, message }) {
      if (!Number.isInteger(itemId)) return;
      entries.set(key(itemId, versionId), { code: String(code ?? ''), message: String(message ?? '') });
      events.emit('change', itemId);
    },
    of(itemId, versionId = null) {
      return entries.get(key(itemId, versionId)) ?? null;
    },
    subscribe(fn) {
      return events.on('change', fn);
    },
    clear() {
      if (!entries.size) return;
      entries.clear();
      events.emit('change', null);
    },
  };
}

export const playability = createPlayability();
