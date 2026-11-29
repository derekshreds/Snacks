// User-state mutations. DOM-free.
// Each one is optimistic: the Map changes immediately (cards update in place), the server's
// StateChange then becomes authoritative, and failures roll back and rethrow so the caller can toast.

import { api as defaultApi } from './api.js';
import { store as defaultStore } from './store.js';

export function createActions({ api = defaultApi, store = defaultStore } = {}) {
  const { userState } = store;

  // Accepts an ItemSummary or an id. Seeding from the item keeps the optimistic patch complete
  // (position, counts) even when the item never passed through the store.
  function idOf(itemOrId) {
    if (itemOrId && typeof itemOrId === 'object') {
      if (itemOrId.userState && !userState.has(itemOrId.id)) userState.set(itemOrId.id, itemOrId.userState, 0);
      return itemOrId.id;
    }
    return itemOrId;
  }

  // `moved`: the mutation moves list membership in a way the user state doesn't show (store.applyStateChange).
  async function mutate(id, optimistic, request, { moved = false } = {}) {
    const previous = optimistic ? userState.patch(id, optimistic) : null;
    const since = store.mark?.() ?? null;
    try {
      const stateChange = await request();
      // own: the SSE echo of this answer (before or after it) is recognised and costs no other read.
      store.applyStateChange(stateChange, { moved, own: true, since });
      return stateChange;
    } catch (error) {
      if (optimistic) userState.restore(id, previous);
      throw error;
    }
  }

  return {
    /** Adds/removes an item from My List (any type). */
    setInMyList(item, inMyList) {
      const id = idOf(item);
      return mutate(id, { inMyList }, () => api.put(`/items/${id}/state`, { inMyList }));
    },

    /** Marks a movie/episode/season/show watched or unwatched (cascades to visible leaves server-side). */
    setWatched(item, watched) {
      const id = idOf(item);
      const current = userState.get(id) ?? {};
      // Containers (show/season/album) track leaf counts; leaves track completion.
      const optimistic = typeof current.leafCount === 'number'
        ? { watchedLeafCount: watched ? current.leafCount : 0 }
        : { completed: watched, positionSeconds: 0 };
      return mutate(id, optimistic, () => (watched ? api.post(`/items/${id}/watched`) : api.del(`/items/${id}/watched`)));
    },

    /** Hides an item from Continue watching until it is played again (its state may stay exactly as it was). */
    removeFromContinue(item) {
      const id = idOf(item);
      return mutate(id, null, () => api.del(`/me/continue/${id}`), { moved: true });
    },

    /** Saves a resume position outside a playback session (rarely needed; sessions report progress). */
    setPosition(item, positionSeconds) {
      const id = idOf(item);
      return mutate(id, { positionSeconds }, () => api.put(`/items/${id}/state`, { positionSeconds }));
    },

    /** Music: report a qualifying play (≥ 50 % or ≥ 240 s). */
    reportPlayed: (id, secondsPlayed) => api.post(`/items/${id}/played`, { secondsPlayed }),
  };
}

export const actions = createActions();
