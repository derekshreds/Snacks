// views/browse-model.js: filter state ⇄ hash query ⇄ /items query, chips, alphabet rail lookups.
import test from 'node:test';
import assert from 'node:assert/strict';
import * as m from '../../renderer/js/views/browse-model.js';

// Mirrors electron/routes.cjs ITEM_FILTERS: anything else is a 400 from the shell proxy.
const ALLOWED = new Set(['type', 'libraryId', 'genre', 'decade', 'contentRating', 'resolution', 'hdr', 'watched', 'inMyList', 'sort', 'seed', 'order', 'skip', 'take']);

test('defaults: title A→Z, nothing in the URL', () => {
  const state = m.parseFilters({}, 'movie');
  assert.equal(state.sort, 'title');
  assert.equal(state.order, 'asc');
  assert.deepEqual(m.filtersToQuery(state), {});
  assert.deepEqual(m.apiQuery(state, 'movie'), { type: 'movie', sort: 'title', order: 'asc' });
  assert.equal(m.hasActiveFilters(state), false);
});

test('query round trip keeps every filter and drops natural orders', () => {
  const query = { sort: 'year', genre: 'Drama', decade: '1990', contentRating: 'PG-13', resolution: '4K', hdr: 'true', watched: 'inProgress', libraryId: '2' };
  const state = m.parseFilters(query, 'movie');
  assert.equal(state.order, 'desc'); // natural for year
  assert.equal(state.decade, 1990);
  assert.equal(state.hdr, true);
  assert.equal(state.libraryId, 2);
  assert.deepEqual(m.filtersToQuery(state), query);
  const api = m.apiQuery(state, 'movie');
  assert.ok(Object.keys(api).every((key) => ALLOWED.has(key)), Object.keys(api).join(','));
  assert.equal(api.hdr, 'true');
  assert.equal(api.order, 'desc');
  // Reversed order is kept in the URL.
  assert.deepEqual(m.filtersToQuery({ ...state, order: 'asc' }).order, 'asc');
});

test('invalid values are dropped, never forwarded', () => {
  const state = m.parseFilters({ sort: 'bogus', order: 'sideways', decade: '1995', resolution: '8K', watched: 'maybe', libraryId: '-3', genre: 'x'.repeat(101), hdr: 'yes' }, 'movie');
  assert.equal(state.sort, 'title');
  assert.equal(state.order, 'asc');
  assert.equal(state.decade, null); // not a decade boundary
  assert.equal(state.resolution, null);
  assert.equal(state.watched, null);
  assert.equal(state.libraryId, null);
  assert.equal(state.genre, null);
  assert.equal(state.hdr, null);
  // episodeAdded only exists for shows.
  assert.equal(m.parseFilters({ sort: 'episodeAdded' }, 'movie').sort, 'title');
  assert.equal(m.parseFilters({ sort: 'episodeAdded' }, 'show').sort, 'episodeAdded');
});

test('random sort carries a seed in the URL and the API query, never an order', () => {
  const state = m.withFilter(m.parseFilters({}, 'movie'), 'sort', 'random');
  assert.equal(state.order, null);
  assert.ok(Number.isInteger(state.seed) && state.seed > 0);
  const query = m.filtersToQuery(state);
  assert.equal(query.sort, 'random');
  assert.equal(query.seed, String(state.seed));
  assert.equal(query.order, undefined);
  const api = m.apiQuery(m.parseFilters(query, 'movie'), 'movie');
  assert.equal(api.seed, state.seed);
  assert.equal(api.order, undefined);
  // Switching back to a normal sort restores its natural order and drops the seed.
  const back = m.withFilter(state, 'sort', 'added');
  assert.equal(back.order, 'desc');
  assert.equal(back.seed, null);
});

test('index query: same filters, title sort, no paging/order/seed', () => {
  const state = m.parseFilters({ sort: 'year', genre: 'Drama' }, 'show');
  assert.deepEqual(m.indexQuery(state, 'show'), { type: 'show', genre: 'Drama', sort: 'title' });
});

test('filtersKey changes with filters, not with chip order', () => {
  const a = m.parseFilters({ genre: 'Drama', decade: '1990' }, 'movie');
  const b = m.parseFilters({ decade: '1990', genre: 'Drama' }, 'movie');
  assert.equal(m.filtersKey(a, 'movie'), m.filtersKey(b, 'movie'));
  assert.notEqual(m.filtersKey(a, 'movie'), m.filtersKey(m.withoutFilter(a, 'genre'), 'movie'));
});

test('chips and clearing', () => {
  const state = m.parseFilters({ genre: 'Drama', decade: '1980', hdr: 'true', watched: 'false', libraryId: '1', contentRating: 'R' }, 'movie');
  const chips = m.activeFilterChips(state, { libraries: [{ id: 1, name: 'Movies' }] });
  assert.deepEqual(chips.map((chip) => chip.label), ['Movies', 'Drama', '1980s', 'Rated R', 'HDR', 'Unwatched']);
  const cleared = m.clearFilters(state);
  assert.equal(m.hasActiveFilters(cleared), false);
  assert.equal(cleared.sort, state.sort);
});

test('order labels', () => {
  assert.equal(m.orderLabel('title', 'asc'), 'A to Z');
  assert.equal(m.orderLabel('added', 'desc'), 'Newest first');
  assert.equal(m.orderLabel('random', null), null);
});

test('alphabet rail entries and letter lookup', () => {
  const index = { letters: [{ letter: '#', offset: 0, count: 3 }, { letter: 'A', offset: 3, count: 10 }, { letter: 'C', offset: 13, count: 2 }] };
  const entries = m.railEntries(index);
  assert.equal(entries.length, 27);
  assert.deepEqual(entries.slice(0, 4).map((entry) => [entry.letter, entry.enabled]), [['#', true], ['A', true], ['B', false], ['C', true]]);
  assert.equal(m.letterForIndex(index.letters, 0), '#');
  assert.equal(m.letterForIndex(index.letters, 2), '#');
  assert.equal(m.letterForIndex(index.letters, 3), 'A');
  assert.equal(m.letterForIndex(index.letters, 12), 'A');
  assert.equal(m.letterForIndex(index.letters, 500), 'C');
  assert.equal(m.letterForIndex([], 5), null);
  // Zero-count letters (offset shared with the next letter) never win.
  assert.equal(m.letterForIndex([{ letter: 'A', offset: 0, count: 2 }, { letter: 'B', offset: 2, count: 0 }, { letter: 'C', offset: 2, count: 1 }], 2), 'C');
});

test('letter keys', () => {
  assert.equal(m.letterForKey('m'), 'M');
  assert.equal(m.letterForKey('7'), '#');
  assert.equal(m.letterForKey('ArrowDown'), null);
  assert.equal(m.letterForKey('/'), null);
});

test('alphabet rail layout: equal, whole, even px slots that fit the rail', () => {
  assert.deepEqual(m.railLayout(734, 27), { slot: 26, length: 702 }); // 1920×1080: 27.2 px → 26
  assert.deepEqual(m.railLayout(632, 27), { slot: 22, length: 594 }); // 1280×800
  assert.deepEqual(m.railLayout(1037, 27), { slot: 38, length: 1026 }); // 3840×2160 at 1×
  // Odd fits round down to even (DPR 1.5 lands on whole device px), never up past the rail.
  for (const height of [470, 555, 703, 741, 999]) {
    const { slot, length } = m.railLayout(height, 27);
    assert.equal(slot % 2, 0, `slot ${slot} for ${height}`);
    assert.ok(length <= height, `${length} > ${height}`);
  }
  assert.equal(m.railLayout(734, 27, { max: 24 }).slot, 24);
  assert.equal(m.railLayout(400, 27), null); // 14 px letters would be unreadable: no rail
  assert.equal(m.railLayout(0, 27), null);
  assert.equal(m.railLayout(500, 0), null);
  assert.equal(m.railLayout(Number.NaN, 27), null);
  // The default count is the whole alphabet (# A–Z).
  assert.deepEqual(m.railLayout(734), m.railLayout(734, m.ALPHABET.length));
});
