// Data store: URL-keyed resource cache with ETag revalidation, plus the user-state Map.
// DOM-free (unit-tested in node).
//
// Resources (stale-while-revalidate):
//   const home = store.resource('/home');
//   home.peek()                 → cached data or undefined (render instantly on back navigation)
//   await home.load({ signal }) → cached data (revalidating in the background) or the network result
//   home.subscribe(fn)          → fn(data) whenever a revalidation brings new data; while subscribed,
//                                 SSE invalidations revalidate it immediately (If-None-Match → 304 is cheap)
//
// User state: one Map keyed by item id, fed by every ItemSummary that arrives, StateChange
// responses and SSE userState.changed. Cards read `userState.of(item)`, never the embedded copy.
// Each entry carries the time its source *started* (request start / mutation time), so a slow
// response that left before a mutation can never overwrite the newer state.

import { api as defaultApi, apiUrl, isAbortError } from './api.js';
import { createEmitter } from './emitter.js';

// ---- User state -------------------------------------------------------------------

function sameState(a, b) {
  if (a === b) return true;
  if (!a || !b) return false;
  const keys = new Set([...Object.keys(a), ...Object.keys(b)]);
  for (const key of keys) if (!Object.is(a[key], b[key])) return false;
  return true;
}

/** Calls visit(node) for every object in a JSON payload that looks like an ItemSummary with userState. */
export function forEachStatefulItem(payload, visit, depth = 0) {
  if (!payload || typeof payload !== 'object' || depth > 12) return;
  if (Array.isArray(payload)) {
    for (const entry of payload) forEachStatefulItem(entry, visit, depth + 1);
    return;
  }
  if (typeof payload.id === 'number' && payload.userState && typeof payload.userState === 'object') visit(payload);
  for (const value of Object.values(payload)) {
    if (value && typeof value === 'object') forEachStatefulItem(value, visit, depth + 1);
  }
}

/**
 * Whether a cached list already shows a user-state change: every changed item it holds carries exactly the changed
 * state, and it holds at least one of them. A StateChange is one commit on the server, so a response that shows one of
 * its items' new state was made after it (without this check, the read an in-player PIN unlock started already
 * carried the resumed title's state, and the coalesced re-read for the same change was a second /home within 1 s).
 */
export function reflectsStateChange(payload, changed) {
  if (!payload || !Array.isArray(changed) || !changed.length) return false;
  const wanted = new Map(changed.filter((entry) => typeof entry?.id === 'number').map((entry) => [entry.id, entry.userState]));
  let seen = 0;
  let differs = false;
  forEachStatefulItem(payload, (item) => {
    if (differs || !wanted.has(item.id)) return;
    seen += 1;
    if (!sameState(item.userState, wanted.get(item.id))) differs = true;
  });
  return seen > 0 && !differs;
}

const isNum = (value) => typeof value === 'number' && Number.isFinite(value);
const started = (state) => isNum(state?.positionSeconds) && state.positionSeconds > 0;
const playedAt = (state) => state?.lastPlayedAt ?? null;
// What the user-state Map shows on every card that holds a title (its progress, "Watched …", its resume frame, the play
// count's words). Every other member — completed, inMyList, the leaf counts, anything new — decides membership as is.
const OVERLAID = new Set(['positionSeconds', 'lastPlayedAt', 'resumeFrame', 'playCount']);

/**
 * Whether a user-state change leaves a list's membership and order as they are, so the list needs no other read: the
 * user-state Map already shows the change on its cards (without this, a resumed session commits its position twice
 * within a second, and each commit read /home again). It holds when the list holds a changed title at least, and
 *   - every changed title it holds moved only what the Map shows: its position (still started, or still not), when it
 *     was last played (ever played still, or never), its play count (still played, or never) and its resume frame —
 *     a frame appearing or moving with the position; a frame gone while the position stands is the title hidden from
 *     Continue (the server leaves the frame out of a hidden title's state: the only trace a hide leaves in it);
 *   - every changed id it doesn't hold is a container (a leaf count: a season or show the play is under) — a leaf it
 *     doesn't hold may be a new Continue card;
 *   - a moved last play leaves the order as it is: `playHeads` null (the list orders nothing by last play), else one of
 *     the changed ids is among them (`/home`: Continue's first card — the title already shows as the latest play).
 * Compared with the list's own copy of each title, not the Map: membership was decided on that copy.
 */
export function stateChangeKeepsList(payload, changed, { playHeads = null } = {}) {
  if (!payload || !Array.isArray(changed) || !changed.length) return false;
  const wanted = new Map(changed.filter((entry) => typeof entry?.id === 'number').map((entry) => [entry.id, entry.userState ?? {}]));
  if (!wanted.size) return false;
  const held = new Set();
  let keeps = true;
  let replayed = false;
  forEachStatefulItem(payload, (item) => {
    if (!keeps || !wanted.has(item.id)) return;
    held.add(item.id);
    const before = item.userState;
    const after = wanted.get(item.id);
    for (const key of new Set([...Object.keys(before), ...Object.keys(after)])) {
      if (!OVERLAID.has(key) && !Object.is(before[key], after[key])) keeps = false;
    }
    if (started(before) !== started(after)) keeps = false;
    if ((playedAt(before) === null) !== (playedAt(after) === null)) keeps = false;
    if (((before.playCount ?? 0) > 0) !== ((after.playCount ?? 0) > 0)) keeps = false;
    if (before.resumeFrame && !after.resumeFrame && Object.is(before.positionSeconds, after.positionSeconds)) keeps = false;
    if (playedAt(before) !== playedAt(after)) replayed = true;
  });
  if (!keeps || !held.size) return false;
  for (const [id, state] of wanted) if (!held.has(id) && !isNum(state.leafCount)) return false;
  if (replayed && playHeads && !playHeads.some((id) => wanted.has(id))) return false;
  return true;
}

/** Collects numeric item ids appearing anywhere in a payload (for targeted invalidation). */
export function collectItemIds(payload, out = new Set(), depth = 0) {
  if (!payload || typeof payload !== 'object' || depth > 12) return out;
  if (Array.isArray(payload)) {
    for (const entry of payload) collectItemIds(entry, out, depth + 1);
    return out;
  }
  if (typeof payload.id === 'number' && typeof payload.type === 'string') out.add(payload.id);
  for (const value of Object.values(payload)) {
    if (value && typeof value === 'object') collectItemIds(value, out, depth + 1);
  }
  return out;
}

export function createUserStateMap({ now = Date.now } = {}) {
  const map = new Map(); // id → { state, at }
  const subscribers = new Set();
  let pending = null;

  function flush() {
    const ids = pending;
    pending = null;
    for (const fn of [...subscribers]) {
      try {
        fn(ids);
      } catch (error) {
        if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
      }
    }
  }

  function notify(id) {
    if (!pending) {
      pending = new Set();
      queueMicrotask(flush);
    }
    pending.add(id);
  }

  // id → { sessionId, lastPlayedAt }: who wrote the last state a StateChange brought for the item, when the server names it
  // (`changed[].writer`); the player's own-write recognition reads it. Cleared by an entry that names none.
  const writers = new Map();

  /** Stores `state` for `id` unless a newer entry exists. Returns true when it changed. */
  function set(id, state, at = now()) {
    if (typeof id !== 'number' || !state) return false;
    const existing = map.get(id);
    if (existing && existing.at > at) return false;
    if (existing && sameState(existing.state, state)) {
      existing.at = Math.max(existing.at, at);
      return false;
    }
    map.set(id, { state: { ...state }, at });
    notify(id);
    return true;
  }

  return {
    set,
    get: (id) => map.get(id)?.state,
    /** The writer of the item's last applied state ({ sessionId, lastPlayedAt }), when the server named it. */
    writerOf: (id) => writers.get(id) ?? null,
    /** The authoritative state for an item: the Map entry, falling back to the embedded copy. */
    of: (item) => (item ? map.get(item.id)?.state ?? item.userState ?? null : null),
    has: (id) => map.has(id),
    /** Seeds the Map from any payload (rows, grids, details, search). `at` = request start time. */
    ingest(payload, at = now()) {
      forEachStatefulItem(payload, (item) => set(item.id, item.userState, at));
    },
    /** Applies a StateChange { changed:[{id,userState,writer?}], truncated, nextEpisode }. Returns changed ids. */
    apply(stateChange, at = now()) {
      const ids = [];
      for (const entry of stateChange?.changed ?? []) {
        if (typeof entry?.id === 'number') {
          const sessionId = typeof entry.writer?.sessionId === 'string' ? entry.writer.sessionId : null;
          if (sessionId) writers.set(entry.id, { sessionId, lastPlayedAt: entry.userState?.lastPlayedAt ?? null });
          else writers.delete(entry.id);
        }
        if (set(entry.id, entry.userState, at)) ids.push(entry.id);
      }
      if (stateChange?.nextEpisode) this.ingest(stateChange.nextEpisode, at);
      return ids;
    },
    /** Optimistic local edit; returns the previous state so callers can roll back. */
    patch(id, partial, at = now()) {
      const previous = map.get(id)?.state ?? null;
      set(id, { ...(previous ?? {}), ...partial }, at);
      return previous;
    },
    /** fn(Set<id>) after any change (batched per microtask). Returns unsubscribe. */
    subscribe(fn) {
      subscribers.add(fn);
      return () => subscribers.delete(fn);
    },
    /** Rolls back an optimistic patch: restores `previous`, or forgets the entry when there was none. */
    restore(id, previous, at = now()) {
      if (previous) {
        map.set(id, { state: { ...previous }, at });
      } else {
        map.delete(id);
      }
      notify(id);
    },
    clear() {
      map.clear();
    },
    get size() {
      return map.size;
    },
  };
}

// ---- Resources -----------------------------------------------------------------------

const ITEM_DETAIL = /^\/api\/media\/v1\/items\/(\d+)$/;

/** Stable cache key: normalized path with sorted query keys. */
export function resourceKey(path, query) {
  const sorted = query
    ? Object.fromEntries(Object.entries(query).filter(([, v]) => v !== null && v !== undefined && v !== '').sort(([a], [b]) => a.localeCompare(b)))
    : undefined;
  return apiUrl(path, sorted);
}

function abortError(signal) {
  if (signal?.reason?.name === 'AbortError') return signal.reason;
  const error = new Error('The operation was aborted.');
  error.name = 'AbortError';
  return error;
}

/** How long a StateChange applied here is remembered, to recognise its echo from the other source. */
export const ECHO_MS = 5000;

/** JSON with sorted keys: two copies of one user state compare equal whatever their member order. */
function stableJson(value) {
  if (!value || typeof value !== 'object') return JSON.stringify(value ?? null);
  if (Array.isArray(value)) return `[${value.map(stableJson).join(',')}]`;
  return `{${Object.keys(value).sort().map((key) => `${JSON.stringify(key)}:${stableJson(value[key])}`).join(',')}}`;
}

export function createStore({ api = defaultApi, now = Date.now, freshMs = 1500, maxEntries = 400, stateCoalesceMs = 1000,
  setTimer = (fn, ms) => setTimeout(fn, ms), echoMs = ECHO_MS } = {}) {
  const entries = new Map(); // key → entry
  const userState = createUserStateMap({ now });
  const events = createEmitter();
  // Order of reads and user-state changes (a counter, not the clock: a read started in the same millisecond as a change,
  // but after it, still shows it).
  let order = 0;
  const nextOrder = () => ++order;
  // StateChange entries applied lately (id → { json, at, order, own }): this device's own mutation answer and the SSE
  // echo of the same server commit arrive both, in either order.
  const recent = new Map();

  function getEntry(key) {
    let entry = entries.get(key);
    if (!entry) {
      entry = {
        key,
        data: undefined,
        etag: null,
        fetchedAt: 0,
        stale: false,
        error: null,
        itemIds: new Set(),
        subscribers: new Set(),
        flight: null,
        lastUsed: now(),
        readAt: -Infinity, // when the last request for it started
        readOrder: 0, // and its place in the order of reads and changes
        stateQueued: false, // a read for user-state changes is waiting (one per entry)
        stateChanged: [], // the changes that read is for ({ id, userState }, newest last)
        stateChangedOrder: 0, // the place of the last of them in the order of reads and changes
        stateMoved: false, // one of them moved membership in a way user state doesn't show (read it whatever it shows)
        holds: 0, // holdReads(): its view is out of sight (Home under the player) and reads it itself when it is back
        heldOrder: 0, // the place of the last invalidation held meanwhile (0: none); release reads it unless a read left since
      };
      entries.set(key, entry);
      evict();
    }
    entry.lastUsed = now();
    return entry;
  }

  function evict() {
    if (entries.size <= maxEntries) return;
    const candidates = [...entries.values()]
      .filter((entry) => !entry.subscribers.size && !entry.flight)
      .sort((a, b) => a.lastUsed - b.lastUsed);
    for (const entry of candidates) {
      if (entries.size <= maxEntries) break;
      entries.delete(entry.key);
    }
  }

  function notify(entry) {
    for (const fn of [...entry.subscribers]) {
      try {
        fn(entry.data);
      } catch (error) {
        if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
      }
    }
  }

  function startFlight(entry) {
    const controller = new AbortController();
    const startedAt = now();
    const conditional = entry.data !== undefined && entry.etag;
    const flight = { controller, waiters: 0, pinned: false, promise: null };
    entry.readAt = startedAt;
    entry.readOrder = nextOrder();
    flight.promise = api
      .request('GET', entry.key, { etag: conditional ? entry.etag : null, signal: controller.signal })
      .then((result) => {
        entry.error = null;
        entry.stale = false;
        entry.fetchedAt = now();
        if (result.notModified) return entry.data;
        entry.data = result.data;
        entry.etag = result.etag;
        entry.itemIds = collectItemIds(result.data);
        userState.ingest(result.data, startedAt);
        notify(entry);
        return entry.data;
      })
      .catch((error) => {
        if (!isAbortError(error)) entry.error = error;
        throw error;
      })
      .finally(() => {
        if (entry.flight === flight) entry.flight = null;
      });
    entry.flight = flight;
    return flight;
  }

  /** Joins (or starts) the shared request. Without a signal the request is pinned (never aborted). */
  function join(entry, signal) {
    const flight = entry.flight ?? startFlight(entry);
    if (!signal) {
      flight.pinned = true;
      return flight.promise;
    }
    if (signal.aborted) return Promise.reject(abortError(signal));
    flight.waiters += 1;
    return new Promise((resolve, reject) => {
      let settled = false;
      const leave = () => {
        if (settled) return false;
        settled = true;
        flight.waiters -= 1;
        signal.removeEventListener('abort', onAbort);
        return true;
      };
      const onAbort = () => {
        if (!leave()) return;
        // Last interested caller left: cancel the request (frees one of the 6 sockets).
        if (flight.waiters === 0 && !flight.pinned) flight.controller.abort();
        reject(abortError(signal));
      };
      signal.addEventListener('abort', onAbort, { once: true });
      flight.promise.then(
        (value) => leave() && resolve(value),
        (error) => leave() && reject(error),
      );
    });
  }

  function revalidate(entry) {
    const promise = join(entry, null);
    promise.catch(() => {});
    return promise;
  }

  function invalidate(entry) {
    entry.stale = true;
    if (!entry.subscribers.size) return;
    if (entry.holds > 0) {
      entry.heldOrder = nextOrder(); // its view reads it when it is back (holdReads)
      return;
    }
    revalidate(entry);
  }

  /**
   * A user-state change makes a list stale (Continue, My List). It is read again at once unless a read is on its way or
   * started less than `stateCoalesceMs` ago (it may have left before the change, and the server sends changes in bursts:
   * a session ending, another starting): then one read follows, `stateCoalesceMs` after the last one started, and every
   * change meanwhile joins it — a burst costs one read, never one each (otherwise an in-player PIN unlock read /home
   * 3–4 times). That read is skipped when the list already shows every change it was for (showsStateChange), or a read
   * that started after the last of them is on its way or done. `moved`: the change moved
   * membership in a way user state doesn't show (hidden from Continue), so the list is read whatever it shows.
   * `at`: the change's place in the order of reads and changes when it arrived earlier from the other source (this
   * device's mutation answer after its SSE echo): a read started after that needs no other one.
   */
  function invalidateForState(entry, changed = [], { moved = false, at = null } = {}) {
    if (at !== null && entry.readOrder > at) return;
    if (!moved && entry.data !== undefined && !entry.flight && !entry.stateQueued && showsStateChange(entry, changed)) return;
    entry.stale = true;
    if (!entry.subscribers.size) return;
    entry.stateChanged.push(...changed);
    entry.stateChangedOrder = Math.max(entry.stateChangedOrder, at ?? nextOrder());
    if (moved) entry.stateMoved = true;
    if (entry.stateQueued) return;
    if (!entry.flight && now() - entry.readAt >= stateCoalesceMs) {
      entry.stateChanged = [];
      entry.stateMoved = false;
      revalidate(entry);
      return;
    }
    entry.stateQueued = true;
    const after = entry.flight ? entry.flight.promise.catch(() => {}) : Promise.resolve();
    after.then(() => setTimer(() => {
      entry.stateQueued = false;
      const pending = entry.stateChanged;
      const movedSince = entry.stateMoved;
      entry.stateChanged = [];
      entry.stateMoved = false;
      if (!entry.subscribers.size || entries.get(entry.key) !== entry) return;
      // A read that left after the last change, or a list that already shows them all, needs no other read.
      if (entry.readOrder > entry.stateChangedOrder) return;
      if (!movedSince && !entry.flight && showsStateChange(entry, latestStates(pending))) {
        entry.stale = false;
        return;
      }
      revalidate(entry);
    }, Math.max(0, stateCoalesceMs - (now() - entry.readAt))));
  }

  /**
   * Whether a cached list already shows a user-state change: its own copies carry the new state (reflectsStateChange),
   * or — a list whose membership depends on user state — the change leaves its membership and order as they are, and
   * the user-state Map shows the rest on its cards (stateChangeKeepsList; without it, a resumed session's position
   * commits read /home once each). Accepted staleness until the next read: a started show's exact time left on its
   * card, and a Continue card's chapters when another version was played; closing the player reads /home anyway.
   */
  function showsStateChange(entry, changed) {
    if (reflectsStateChange(entry.data, changed)) return true;
    return dependsOnUserState(entry.key) && stateChangeKeepsList(entry.data, changed, { playHeads: playHeadsOf(entry) });
  }

  /** The cards a newer play cannot move (stateChangeKeepsList): null when the list orders nothing by last play. */
  function playHeadsOf(entry) {
    if (entry.key.startsWith('/api/media/v1/home')) {
      const row = (entry.data?.rows ?? []).find((candidate) => candidate?.kind === 'continue');
      return row?.items?.length ? [row.items[0].id] : [];
    }
    return /sort=lastPlayed/.test(entry.key) ? [] : null;
  }

  /** The newest state per item of a list of changes. */
  function latestStates(changed) {
    return [...new Map(changed.map((entry) => [entry.id, entry])).values()];
  }

  function handle(entry) {
    return {
      key: entry.key,
      peek: () => entry.data,
      get loaded() {
        return entry.data !== undefined;
      },
      get error() {
        return entry.error;
      },
      /** Cached data (background revalidation when stale/old) or the network result. */
      load({ signal, force = false } = {}) {
        entry.lastUsed = now();
        if (entry.data !== undefined && !force) {
          if (entry.stale || now() - entry.fetchedAt > freshMs) revalidate(entry);
          return Promise.resolve(entry.data);
        }
        return join(entry, signal);
      },
      revalidate: () => revalidate(entry),
      invalidate: () => invalidate(entry),
      /**
       * Holds the reads an invalidation makes of this list (revalidateAll — an in-player PIN unlock's —, items / library
       * changes) until the returned release(): for a view that is out of sight and reads the list itself when it is back
       * (Home under the player: closing the player reads /home). Without the hold, an in-player PIN unlock read /home at
       * once, and the resumed title's first commit (a title not yet in Continue) read it again ~2.4 s later; now the
       * commit's read is the one. User-state reads go on as before — a covered Home still follows its Continue row (a live
       * test checks that closing the player after autoplay lands on the next episode's tile). release() reads the list
       * once if an invalidation was held and no read has left since.
       */
      holdReads() {
        entry.holds += 1;
        let held = true;
        return () => {
          if (!held) return;
          held = false;
          entry.holds -= 1;
          if (entry.holds > 0 || !entry.heldOrder) return;
          const due = entry.readOrder < entry.heldOrder;
          entry.heldOrder = 0;
          if (due && entry.subscribers.size && entries.get(entry.key) === entry) revalidate(entry);
        };
      },
      subscribe(fn) {
        entry.subscribers.add(fn);
        if (entry.stale && entry.data !== undefined) revalidate(entry);
        return () => entry.subscribers.delete(fn);
      },
      /** Replaces cached data locally (e.g. after a mutation that returns the full shape). */
      set(data) {
        entry.data = data;
        entry.itemIds = collectItemIds(data);
        userState.ingest(data, now());
        notify(entry);
      },
    };
  }

  function resource(path, query) {
    return handle(getEntry(resourceKey(path, query)));
  }

  function eachEntry(predicate, fn) {
    for (const entry of [...entries.values()]) if (predicate(entry)) fn(entry);
  }

  function invalidateItems(ids) {
    const wanted = new Set(ids);
    eachEntry((entry) => {
      const detail = entry.key.match(ITEM_DETAIL);
      if (detail && wanted.has(Number(detail[1]))) return true;
      for (const id of entry.itemIds) if (wanted.has(id)) return true;
      return false;
    }, invalidate);
  }

  function invalidateAll() {
    eachEntry(() => true, invalidate);
  }

  /** Lists whose membership depends on user state (Continue, My List, watched filters). */
  function dependsOnUserState(key) {
    return key.startsWith('/api/media/v1/home')
      || (key.startsWith('/api/media/v1/items?') && /(?:inMyList|watched|sort=lastPlayed|sort=listAdded)/.test(key));
  }

  /**
   * This device's own mutation answer and the SSE echo of the same commit: the entries of `changed` left
   * to act on, and `at` — the place the change took when its echo came first (a read started after it shows it), or
   * null. The echo of an own change already applied is dropped: its answer did what the change needs (a hide's read),
   * and a second read of a list the first read already shows without the title was the bug. An own answer is matched
   * only with an echo that arrived after its request left (`since`, store.mark()): an earlier event with the same
   * state is another commit (a hide leaves the state as it was), whose read may have left before the hide.
   */
  function withoutEcho(changed, own, since = null) {
    const time = now();
    for (const [id, seen] of recent) if (time - seen.at >= echoMs) recent.delete(id);
    const kept = [];
    let dated = null;
    let fresh = false;
    for (const entry of changed) {
      const json = stableJson(entry.userState);
      const seen = recent.get(entry.id);
      const echo = seen && seen.json === json && seen.own !== own && (!own || since === null || seen.order > since);
      if (echo) {
        recent.delete(entry.id);
        if (seen.own) continue;
        dated = dated === null ? seen.order : Math.min(dated, seen.order);
        kept.push(entry);
        continue;
      }
      recent.set(entry.id, { json, at: time, order: nextOrder(), own });
      fresh = true;
      kept.push(entry);
    }
    return { changed: kept, at: fresh ? null : dated };
  }

  /**
   * Applies a StateChange to the Map and makes what depends on it stale. `moved`: the mutation moved list membership in
   * a way user state doesn't show (hidden from Continue: a title without a resume frame keeps its state exactly).
   * `own`: this device's mutation answer (core/actions.js) — its SSE echo, before or after it, costs no other read;
   * `since`: store.mark() taken when its request left.
   */
  function applyStateChange(stateChange, { moved = false, own = false, since = null } = {}) {
    if (!stateChange) return [];
    const ids = userState.apply(stateChange);
    if (stateChange.truncated) {
      invalidateAll();
    } else {
      const all = (stateChange.changed ?? []).filter((entry) => typeof entry?.id === 'number');
      const { changed, at } = withoutEcho(all, own, since);
      const touched = new Set(changed.map((entry) => entry.id));
      if (changed.length) {
        eachEntry((entry) => {
          if (dependsOnUserState(entry.key)) return true;
          const detail = entry.key.match(ITEM_DETAIL);
          return Boolean(detail && touched.has(Number(detail[1])));
        }, (entry) => invalidateForState(entry, changed, { moved: moved && dependsOnUserState(entry.key), at }));
      }
    }
    events.emit('stateChange', stateChange);
    return ids;
  }

  /** Routes an SSE event (events.js) into the cache. */
  function handleEvent(name, data) {
    switch (name) {
      case 'userState.changed':
        applyStateChange(data);
        break;
      case 'items.changed':
        if (data?.all) invalidateAll();
        else if (Array.isArray(data?.ids)) invalidateItems(data.ids);
        events.emit('itemsChanged', data);
        break;
      case 'library.changed':
        invalidateAll();
        events.emit('libraryChanged', data);
        break;
      default:
        events.emit(name, data);
    }
  }

  return {
    resource,
    item: (id) => resource(`/items/${id}`),
    userState,
    applyStateChange,
    /** A place in the order of reads and changes: taken when a mutation's request leaves (applyStateChange `since`). */
    mark: () => nextOrder(),
    handleEvent,
    invalidateItems,
    invalidateAll,
    /** After an SSE gap: everything subscribed revalidates (ETags make this cheap). */
    revalidateAll: invalidateAll,
    on: events.on,
    /** Drops every cached response and all user state (profile switch / sign out); `cleared` tells the views that keep
     *  pictures of the profile (a resume frame is one profile's picture) to drop them too. */
    clear() {
      for (const entry of entries.values()) entry.flight?.controller.abort();
      entries.clear();
      recent.clear();
      userState.clear();
      events.emit('cleared');
    },
    get size() {
      return entries.size;
    },
  };
}

/** App-wide store instance. */
export const store = createStore();
export const userState = store.userState;
