// Movies / TV Shows browse: filter state ⇄ URL query ⇄ API query. DOM-free (unit-tested in node).
//
// The filter state lives in the route's hash query (#/movies?sort=year&genre=Drama), so back/forward
// and reloads restore it. Only keys the shell's proxy allow-lists for /items are ever sent to the
// API (electron/routes.cjs ITEM_FILTERS): anything else would be a 400 from the shell.

/** Sort options per browse type, in menu order. `order` is the natural direction for that sort. */
const SORTS = {
  title: { label: 'Title', order: 'asc', types: ['movie', 'show'] },
  added: { label: 'Date added', order: 'desc', types: ['movie', 'show'] },
  episodeAdded: { label: 'New episodes', order: 'desc', types: ['show'] },
  year: { label: 'Release year', order: 'desc', types: ['movie', 'show'] },
  rating: { label: 'Rating', order: 'desc', types: ['movie', 'show'] },
  lastPlayed: { label: 'Recently watched', order: 'desc', types: ['movie', 'show'] },
  random: { label: 'Shuffle', order: null, types: ['movie', 'show'] },
};

export const DEFAULT_SORT = 'title';

export const WATCHED_OPTIONS = [
  { value: null, label: 'All' },
  { value: 'false', label: 'Unwatched' },
  { value: 'inProgress', label: 'In progress' },
  { value: 'true', label: 'Watched' },
];

export const RESOLUTIONS = ['4K', 'HD', 'SD'];

const MAX_SEED = 2_147_483_647;

/** Sort menu entries for a browse type: [{ value, label }]. */
export function sortOptions(type) {
  return Object.entries(SORTS)
    .filter(([, spec]) => spec.types.includes(type))
    .map(([value, spec]) => ({ value, label: spec.label }));
}

export function sortLabel(sort) {
  return SORTS[sort]?.label ?? SORTS[DEFAULT_SORT].label;
}

/** The natural order for a sort ('asc' | 'desc' | null for random). */
export function defaultOrder(sort) {
  return SORTS[sort]?.order ?? 'asc';
}

const ORDER_LABELS = {
  title: { asc: 'A to Z', desc: 'Z to A' },
  added: { desc: 'Newest first', asc: 'Oldest first' },
  episodeAdded: { desc: 'Newest first', asc: 'Oldest first' },
  year: { desc: 'Newest first', asc: 'Oldest first' },
  rating: { desc: 'Highest first', asc: 'Lowest first' },
  lastPlayed: { desc: 'Most recent first', asc: 'Least recent first' },
};

/** Human label for a sort direction ("A to Z", "Newest first"); null for random. */
export function orderLabel(sort, order) {
  if (sort === 'random') return null;
  return ORDER_LABELS[sort]?.[order] ?? (order === 'desc' ? 'Descending' : 'Ascending');
}

const isInt = (value) => /^\d{1,10}$/.test(String(value ?? ''));

/**
 * Hash query → normalized filter state. Unknown or invalid values are dropped, never passed on.
 *   { sort, order, seed, genre, decade, contentRating, resolution, hdr, watched, libraryId }
 */
export function parseFilters(query = {}, type = 'movie') {
  const sort = SORTS[query.sort]?.types.includes(type) ? query.sort : DEFAULT_SORT;
  const natural = defaultOrder(sort);
  const order = sort === 'random' ? null : query.order === 'asc' || query.order === 'desc' ? query.order : natural;
  const seed = sort === 'random' && isInt(query.seed) && Number(query.seed) <= MAX_SEED ? Number(query.seed) : null;
  const text = (value, max) => (typeof value === 'string' && value.trim() && value.length <= max && !/[\u0000-\u001f\u007f]/.test(value) ? value : null);
  const decade = isInt(query.decade) && Number(query.decade) >= 1800 && Number(query.decade) <= 2200 && Number(query.decade) % 10 === 0
    ? Number(query.decade) : null;
  return {
    sort,
    order,
    seed,
    genre: text(query.genre, 100),
    decade,
    contentRating: text(query.contentRating, 32),
    resolution: RESOLUTIONS.includes(query.resolution) ? query.resolution : null,
    hdr: query.hdr === 'true' || query.hdr === '1' ? true : null,
    watched: ['false', 'true', 'inProgress'].includes(query.watched) ? query.watched : null,
    libraryId: isInt(query.libraryId) && Number(query.libraryId) > 0 ? Number(query.libraryId) : null,
  };
}

/** Filter state → hash query (defaults omitted, so the plain #/movies URL is the default view). */
export function filtersToQuery(state) {
  const query = {};
  if (state.sort && state.sort !== DEFAULT_SORT) query.sort = state.sort;
  if (state.sort !== 'random' && state.order && state.order !== defaultOrder(state.sort)) query.order = state.order;
  if (state.sort === 'random' && state.seed !== null && state.seed !== undefined) query.seed = String(state.seed);
  if (state.genre) query.genre = state.genre;
  if (state.decade) query.decade = String(state.decade);
  if (state.contentRating) query.contentRating = state.contentRating;
  if (state.resolution) query.resolution = state.resolution;
  if (state.hdr) query.hdr = 'true';
  if (state.watched) query.watched = state.watched;
  if (state.libraryId) query.libraryId = String(state.libraryId);
  return query;
}

/** Filter state → /items query (allow-listed keys only; paging is added by the caller). */
export function apiQuery(state, type) {
  const query = { type, sort: state.sort };
  if (state.sort === 'random') query.seed = state.seed ?? 1;
  else query.order = state.order ?? defaultOrder(state.sort);
  if (state.genre) query.genre = state.genre;
  if (state.decade) query.decade = state.decade;
  if (state.contentRating) query.contentRating = state.contentRating;
  if (state.resolution) query.resolution = state.resolution;
  if (state.hdr) query.hdr = 'true';
  if (state.watched) query.watched = state.watched;
  if (state.libraryId) query.libraryId = state.libraryId;
  return query;
}

/** /items/index query for the alphabet rail: same filters, title sort, no order/seed/paging. */
export function indexQuery(state, type) {
  const { order, seed, sort, ...rest } = apiQuery(state, type);
  return { ...rest, sort: 'title' };
}

/** Stable identity of the result set (grid reset key). */
export function filtersKey(state, type) {
  return JSON.stringify(apiQuery(state, type));
}

/** True when any narrowing filter (not sort) is active. */
export function hasActiveFilters(state) {
  return Boolean(state.genre || state.decade || state.contentRating || state.resolution || state.hdr || state.watched || state.libraryId);
}

export function decadeLabel(decade) {
  return `${decade}s`;
}

export function watchedLabel(value) {
  return WATCHED_OPTIONS.find((option) => option.value === value)?.label ?? 'All';
}

/**
 * Chips for the active filters: [{ key, label }]. Removing a chip clears `key` (see withoutFilter).
 * `libraries` resolves libraryId → name.
 */
export function activeFilterChips(state, { libraries = [] } = {}) {
  const chips = [];
  if (state.libraryId) chips.push({ key: 'libraryId', label: libraries.find((lib) => lib.id === state.libraryId)?.name ?? 'Library' });
  if (state.genre) chips.push({ key: 'genre', label: state.genre });
  if (state.decade) chips.push({ key: 'decade', label: decadeLabel(state.decade) });
  if (state.contentRating) chips.push({ key: 'contentRating', label: `Rated ${state.contentRating}` });
  if (state.resolution) chips.push({ key: 'resolution', label: state.resolution });
  if (state.hdr) chips.push({ key: 'hdr', label: 'HDR' });
  if (state.watched) chips.push({ key: 'watched', label: watchedLabel(state.watched) });
  return chips;
}

export function withFilter(state, key, value) {
  const next = { ...state, [key]: value ?? null };
  if (key === 'sort') {
    next.order = value === 'random' ? null : defaultOrder(value);
    next.seed = value === 'random' ? state.seed ?? randomSeed() : null;
  }
  return next;
}

export function withoutFilter(state, key) {
  return withFilter(state, key, null);
}

export function clearFilters(state) {
  return {
    ...state, genre: null, decade: null, contentRating: null, resolution: null, hdr: null, watched: null, libraryId: null,
  };
}

export function randomSeed(random = Math.random) {
  return 1 + Math.floor(random() * (MAX_SEED - 1));
}

// ---- Alphabet rail ---------------------------------------------------------------------------

export const ALPHABET = ['#', ...'ABCDEFGHIJKLMNOPQRSTUVWXYZ'];

/**
 * Rail entries for all 27 letters from /items/index (letters with no titles are disabled).
 * → [{ letter, offset, count, enabled }]
 */
export function railEntries(index) {
  const byLetter = new Map((index?.letters ?? []).map((entry) => [entry.letter, entry]));
  return ALPHABET.map((letter) => {
    const entry = byLetter.get(letter);
    const count = entry?.count ?? 0;
    return { letter, offset: entry?.offset ?? null, count, enabled: count > 0 && Number.isInteger(entry?.offset) };
  });
}

/**
 * Alphabet rail geometry: every letter slot is the same whole, even number of CSS px — the
 * largest that fits `count` letters in `height` — so the letters and the sliding platter circle behind the
 * current one land on whole device pixels at DPR 1, 1.5 and 2. Below `min` the rail would be unreadable: null.
 *   railLayout(734, 27) → { slot: 26, length: 702 }
 */
export function railLayout(height, count = ALPHABET.length, { min = 16, max = Infinity } = {}) {
  if (!(height > 0) || !(count > 0)) return null;
  const fit = Math.min(max, Math.floor(height / count));
  const slot = fit - (fit % 2);
  return slot >= min ? { slot, length: slot * count } : null;
}

/** The letter whose range contains `index` (letters sorted by offset), or null. */
export function letterForIndex(letters, index) {
  let current = null;
  for (const entry of letters ?? []) {
    if (!entry.count || !Number.isInteger(entry.offset)) continue;
    if (entry.offset <= index) current = entry.letter;
    else break;
  }
  return current;
}

/** Letter key typed on the keyboard → the rail letter ('#' for digits), or null. */
export function letterForKey(key) {
  if (typeof key !== 'string' || key.length !== 1) return null;
  if (/[0-9]/.test(key)) return '#';
  const upper = key.toUpperCase();
  return /[A-Z]/.test(upper) ? upper : null;
}

// ---- Copy ----------------------------------------------------------------------------------

export function nouns(type) {
  return type === 'show' ? { one: 'show', many: 'shows', title: 'TV Shows' } : { one: 'movie', many: 'movies', title: 'Movies' };
}
