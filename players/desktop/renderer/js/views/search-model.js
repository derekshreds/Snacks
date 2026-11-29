// Search: grouped-result order, the debounced/abortable query controller and recent searches.
// DOM-free (unit-tested in node).

export const SEARCH_TYPES = ['movie', 'show', 'episode', 'artist', 'album', 'track'];

const GROUP_LABELS = {
  movie: 'Movies', show: 'TV Shows', episode: 'Episodes', artist: 'Artists', album: 'Albums', track: 'Songs',
};

export function groupLabel(type) {
  return GROUP_LABELS[type] ?? type;
}

/** Trims, collapses whitespace and caps the length to what the shell allows (200). */
export function normalizeQuery(value) {
  return String(value ?? '').replace(/\s+/g, ' ').trim().slice(0, 200);
}

/** Non-empty groups in contract order, each { type, label, items }. */
export function visibleGroups(result) {
  const byType = new Map((result?.groups ?? []).map((group) => [group.type, group]));
  return SEARCH_TYPES
    .map((type) => byType.get(type))
    .filter((group) => group && Array.isArray(group.items) && group.items.length)
    .map((group) => ({ type: group.type, label: groupLabel(group.type), items: group.items }));
}

/**
 * Debounced, abortable search. Only the newest query's result is ever delivered:
 *   - typing restarts the debounce timer;
 *   - starting a request aborts the previous one;
 *   - a response that arrives after a newer query started is dropped.
 *
 *   const controller = createSearchController({
 *     search: (query, signal) => api.get('/search', { query: {...}, signal }),
 *     onResult: (query, result) => …, onError: (query, error) => …, onPending: (query) => …,
 *   });
 *   controller.set('dune');  controller.flush();  controller.dispose();
 */
export function createSearchController({
  search,
  delay = 150,
  onResult = () => {},
  onError = () => {},
  onPending = () => {},
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = (id) => clearTimeout(id),
  isAbort = (error) => error?.name === 'AbortError',
} = {}) {
  let timer = null;
  let controller = null;
  let generation = 0;
  let current = '';
  let disposed = false;

  function cancelInFlight() {
    controller?.abort();
    controller = null;
  }

  async function run(query, token) {
    cancelInFlight();
    if (!query) {
      onResult('', null);
      return;
    }
    const own = new AbortController();
    controller = own;
    onPending(query);
    try {
      const result = await search(query, own.signal);
      if (token !== generation || disposed) return;
      onResult(query, result);
    } catch (error) {
      if (token !== generation || disposed || isAbort(error)) return;
      onError(query, error);
    } finally {
      if (controller === own) controller = null;
    }
  }

  return {
    /** New input text. Empty input clears immediately; anything else waits for the debounce. */
    set(value) {
      if (disposed) return;
      const query = normalizeQuery(value);
      if (query === current && (timer || controller)) return;
      current = query;
      generation += 1;
      const token = generation;
      if (timer !== null) clearTimer(timer);
      timer = null;
      if (!query) {
        run('', token);
        return;
      }
      timer = setTimer(() => {
        timer = null;
        run(query, token);
      }, delay);
    },
    /** Runs the pending query now (Enter). */
    flush() {
      if (timer === null || disposed) return;
      clearTimer(timer);
      timer = null;
      run(current, generation);
    },
    get query() {
      return current;
    },
    get pending() {
      return timer !== null || controller !== null;
    },
    dispose() {
      disposed = true;
      if (timer !== null) clearTimer(timer);
      timer = null;
      cancelInFlight();
    },
  };
}

/**
 * Recent searches for one profile, newest first, deduplicated case-insensitively, capped.
 * Storage may throw (private mode, quota): every access is guarded and the list still works in memory.
 */
export function createRecentSearches(storage, key, { cap = 8 } = {}) {
  let items = [];
  try {
    const raw = storage?.getItem(key);
    const parsed = raw ? JSON.parse(raw) : [];
    if (Array.isArray(parsed)) items = parsed.filter((entry) => typeof entry === 'string' && entry.trim()).slice(0, cap);
  } catch {
    items = [];
  }

  function save() {
    try {
      storage?.setItem(key, JSON.stringify(items));
    } catch {
      /* in-memory only */
    }
  }

  return {
    list: () => [...items],
    add(value) {
      const query = normalizeQuery(value);
      if (!query) return [...items];
      items = [query, ...items.filter((entry) => entry.toLowerCase() !== query.toLowerCase())].slice(0, cap);
      save();
      return [...items];
    },
    remove(value) {
      items = items.filter((entry) => entry !== value);
      save();
      return [...items];
    },
    clear() {
      items = [];
      try {
        storage?.removeItem(key);
      } catch {
        /* ignore */
      }
      return [];
    },
  };
}
