// views/home-model.js: "See all" targets, the optimistic Continue-watching hides, and the /home evidence
// (evidenceFrom cards completed from the first card of their id, stage art, the time-zone query).
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  seeAllHref, settledHides, visibleRows, resolveHome, hasEvidence, stageBackdrop, stageStoryboard, logoTone, homeQuery, EVIDENCE_FIELDS,
  pickupPicture, pickupFilmstrip, RESUME_FRAME_MAX, STAGE_MIN_FILL,
} from '../../renderer/js/views/home-model.js';

test('See all opens the matching browse view', () => {
  assert.equal(seeAllHref({ id: 'recent-movies' }), '#/movies?sort=added');
  assert.equal(seeAllHref({ id: 'recent-shows' }), '#/shows?sort=episodeAdded');
  assert.equal(seeAllHref({ id: 'mylist' }), '#/list');
  assert.equal(seeAllHref({ id: 'recent-albums' }), '#/music/albums');
  assert.equal(seeAllHref({ id: 'continue' }), null);
  assert.equal(seeAllHref({ id: 'recent-music' }), null, 'no browse view lists recently played albums');
  assert.equal(seeAllHref({ id: 'genre:' }), null);
  const movies = [{ type: 'movie' }, { type: 'movie' }, { type: 'show' }];
  assert.equal(seeAllHref({ id: 'genre:Science Fiction', items: movies }), '#/movies?genre=Science%20Fiction');
  const shows = [{ type: 'show' }, { type: 'show' }, { type: 'movie' }];
  assert.equal(seeAllHref({ id: 'genre:Drama & Crime', items: shows }), '#/shows?genre=Drama%20%26%20Crime');
});

test('visible rows drop empty rows and optimistically hidden Continue cards, keeping row identity', () => {
  const posters = { id: 'recent-movies', kind: 'posters', items: [{ id: 1 }] };
  const empty = { id: 'mylist', kind: 'posters', items: [] };
  const cont = { id: 'continue', kind: 'continue', items: [{ id: 7 }, { id: 8 }] };
  const rows = [cont, posters, empty];
  const none = visibleRows(rows);
  assert.deepEqual(none.map((row) => row.id), ['continue', 'recent-movies']);
  assert.equal(none[0], cont, 'no hides: same object (shelves skip re-rendering)');
  const hidden = visibleRows(rows, new Set([7]));
  assert.deepEqual(hidden[0].items.map((item) => item.id), [8]);
  assert.equal(hidden[1], posters);
  assert.deepEqual(visibleRows([{ ...cont, items: [{ id: 7 }] }], new Set([7])), [], 'a Continue row emptied by hides disappears');
  assert.deepEqual(visibleRows(undefined), []);
});

test('hides settle once /home stops listing the card; stale responses keep them hidden', () => {
  const stale = [{ id: 'continue', kind: 'continue', items: [{ id: 7 }, { id: 8 }] }];
  assert.deepEqual([...settledHides(new Set([7]), stale)], [7], 'a response from before the DELETE still has it: keep hiding');
  const fresh = [{ id: 'continue', kind: 'continue', items: [{ id: 8 }] }];
  assert.deepEqual([...settledHides(new Set([7]), fresh)], []);
  assert.deepEqual([...settledHides(new Set([7]), [])], [], 'no Continue row at all');
});

// ---- /home evidence ----

const SEVERANCE = {
  id: 23, type: 'show', title: 'Severance', userState: { inMyList: false },
  overview: 'Mark leads a team whose memories are split.', tagline: "There's more to work than life.",
  castPreview: [{ personId: 80, name: 'Adam Scott' }], directors: [], creators: ['Dan Erickson'], hasTrailer: true,
  ratings: [{ source: 'tmdb', value: 8.4, scale: 10, votes: 3084 }], remainingSeconds: null,
  nextEpisode: { id: 25, type: 'episode', parentIndex: 1, index: 1, userState: { positionSeconds: 0 } },
  playTarget: { itemId: 25, label: 'Play S1 · E1' }, seasonCount: 2, status: 'Returning Series', endYear: null,
  reason: { kind: 'recentlyAdded', text: 'Added today' },
  artwork: {
    backdrop: '/api/media/v1/artwork/b1', logo: '/api/media/v1/artwork/l1', sizes: { backdrop: { width: 3840, height: 2160 }, logo: { width: 7095, height: 1176 } },
    backdropTextless: '/api/media/v1/artwork/t1', logoTone: 'light',
    backdrops: [{ url: '/api/media/v1/artwork/t1', width: 3840, height: 2160 }, { url: '/api/media/v1/artwork/t2', width: 1920, height: 1080 }],
  },
};
const repeatOf = (card, from, extra = {}) => {
  const out = { id: card.id, type: card.type, title: card.title, userState: card.userState, evidenceFrom: from, reason: null, ...extra };
  out.artwork = { backdrop: card.artwork.backdrop, logo: card.artwork.logo, sizes: card.artwork.sizes };
  return out;
};

test('evidence: a later card takes the members it left out from the first card of its id (featured first)', () => {
  const later = repeatOf(SEVERANCE, 'featured', { reason: { kind: 'inMyList', text: 'On your list' }, chapters: null });
  const data = { featured: [SEVERANCE], rows: [{ id: 'genre:Drama', kind: 'posters', items: [later] }] };
  const resolved = resolveHome(data);
  const card = resolved.rows[0].items[0];
  for (const field of EVIDENCE_FIELDS) assert.deepEqual(card[field], SEVERANCE[field], field);
  assert.deepEqual(card.reason, { kind: 'inMyList', text: 'On your list' }, 'the card keeps its own reason');
  assert.equal(card.chapters, null, 'and its own chapters');
  assert.equal(card.artwork.backdropTextless, '/api/media/v1/artwork/t1', 'stage art comes along');
  assert.equal(card.artwork.logoTone, 'light');
  assert.equal(card.artwork.backdrops.length, 2);
  assert.equal(resolved.featured[0], SEVERANCE, 'first cards are untouched');
  assert.equal(resolveHome(data), resolved, 'one response resolves to one object (keyed rows do not re-render)');
});

test('evidence: rows that need nothing keep their identity; a card whose source is missing stays as it is', () => {
  const row = { id: 'recent-shows', kind: 'posters', items: [SEVERANCE] };
  const orphan = repeatOf({ ...SEVERANCE, id: 99 }, 'recent-movies');
  const data = { featured: [], rows: [row, { id: 'mylist', kind: 'posters', items: [orphan] }] };
  const resolved = resolveHome(data);
  assert.equal(resolved.rows[0], row);
  assert.equal(resolved.rows[1].items[0], orphan, 'no first card with that id: nothing to copy');
  const plain = { featured: [SEVERANCE], rows: [row] };
  assert.equal(resolveHome(plain), plain, 'nothing to complete: the same response');
  assert.equal(resolveHome(null), null);
});

test('evidence: an episode repeat gets its show refs\' stage art and sizes (an episode stage needs its show\'s)', () => {
  const first = {
    id: 48, type: 'episode', title: 'Infected', overview: 'x', castPreview: [], hasTrailer: false,
    grandparent: { id: 45, type: 'show', title: 'The Last of Us', artwork: { backdrop: '/api/media/v1/artwork/g1', sizes: { backdrop: { width: 3840, height: 2160 } }, backdropTextless: '/api/media/v1/artwork/g2', logoTone: 'light' } },
    artwork: { thumb: '/api/media/v1/artwork/s1' },
  };
  const later = { id: 48, type: 'episode', title: 'Infected', evidenceFrom: 'continue', artwork: { thumb: '/api/media/v1/artwork/s1' },
    grandparent: { id: 45, type: 'show', title: 'The Last of Us', artwork: { backdrop: '/api/media/v1/artwork/g1' } } };
  const resolved = resolveHome({ featured: [], rows: [{ id: 'continue', items: [first] }, { id: 'genre:Drama', items: [later] }] });
  const card = resolved.rows[1].items[0];
  assert.equal(card.grandparent.artwork.backdropTextless, '/api/media/v1/artwork/g2');
  assert.deepEqual(card.grandparent.artwork.sizes, { backdrop: { width: 3840, height: 2160 } });
  assert.deepEqual(stageBackdrop(card), { path: '/api/media/v1/artwork/g2', width: null, height: null }, 'textless known by url only: no size');
});

test('stage art: textless first with its size, else the backdrop with artwork.sizes; storyboard ≤ 4; logo tone', () => {
  assert.deepEqual(stageBackdrop(SEVERANCE), { path: '/api/media/v1/artwork/t1', width: 3840, height: 2160 });
  const plain = { type: 'movie', artwork: { backdrop: '/api/media/v1/artwork/b9', sizes: { backdrop: { width: 1920, height: 800 } } } };
  assert.deepEqual(stageBackdrop(plain), { path: '/api/media/v1/artwork/b9', width: 1920, height: 800 });
  assert.equal(stageBackdrop({ type: 'movie', artwork: { poster: '/api/media/v1/artwork/p' } }), null);
  assert.equal(stageStoryboard(SEVERANCE).length, 2);
  assert.deepEqual(stageStoryboard({ artwork: { backdrops: Array.from({ length: 6 }, (_, i) => ({ url: `/api/media/v1/artwork/x${i}` })) } }).length, 4);
  assert.deepEqual(stageStoryboard({ artwork: {} }), [], 'backdrops may be absent: treated as none');
  assert.equal(logoTone(SEVERANCE), 'light');
  assert.equal(logoTone({ type: 'episode', artwork: {}, grandparent: { artwork: { logoTone: 'dark' } } }), 'dark', 'an episode uses its show\'s logo');
  assert.equal(logoTone({ type: 'movie', artwork: { logoTone: 'dark' } }), null, 'no logo, no tone');
});

test('evidence detection and the time-zone query (unknown or malformed zones are left out)', () => {
  assert.ok(hasEvidence(SEVERANCE));
  assert.ok(hasEvidence({ id: 1, castPreview: [] }));
  assert.ok(!hasEvidence({ id: 1, title: 'old server card' }));
  assert.deepEqual(homeQuery('America/Chicago'), { tz: 'America/Chicago' });
  assert.deepEqual(homeQuery('Etc/GMT+5'), { tz: 'Etc/GMT+5' });
  assert.equal(homeQuery('Bad Zone!'), undefined);
  assert.equal(homeQuery('x'.repeat(65)), undefined);
  assert.equal(homeQuery(null), undefined);
  assert.equal(typeof homeQuery()?.tz, 'string', 'the runtime zone (Intl) by default');
});

test('stageBackdrop: a null or malformed entry in backdrops never throws', () => {
  const card = { artwork: { backdrop: '/api/media/v1/artwork/b1', backdrops: [null, 'x', { url: '/api/media/v1/artwork/t1', width: 1920, height: 1080 }] } };
  assert.deepEqual(stageBackdrop(card), { path: '/api/media/v1/artwork/t1', width: 1920, height: 1080 });
  assert.deepEqual(stageBackdrop({ artwork: { backdrop: '/api/media/v1/artwork/b1', backdrops: [null] } }), { path: '/api/media/v1/artwork/b1', width: null, height: null });
});

// ---- Continue: the pick-up stage (resume frames and the Continue trickplay reference) ----

const ART = (name) => `/api/media/v1/artwork/${name}`;
const EPISODE = {
  id: 7, type: 'episode', title: 'Pilot', artwork: { thumb: ART('still'), sizes: { thumb: { width: 3840, height: 2160 } } },
  grandparent: { id: 3, type: 'show', artwork: { backdrop: ART('show-backdrop'), poster: ART('show-poster') } },
};

test('pickupPicture: resume frame → episode still → backdrop → none (the caller\'s poster plate)', () => {
  assert.deepEqual(pickupPicture(EPISODE, { positionSeconds: 812, resumeFrame: ART('frame') }), { path: ART('frame'), width: RESUME_FRAME_MAX, kind: 'resume' });
  assert.deepEqual(pickupPicture(EPISODE, { positionSeconds: 812 }), { path: ART('still'), width: 3840, kind: 'still' });
  assert.deepEqual(pickupPicture({ ...EPISODE, artwork: {} }, { positionSeconds: 812 }), { path: ART('show-backdrop'), width: null, kind: 'backdrop' });
  const movie = { id: 9, type: 'movie', artwork: { backdrop: ART('movie-backdrop'), poster: ART('poster') } };
  assert.equal(pickupPicture(movie, {}).kind, 'backdrop', 'a movie has no still: its backdrop');
  assert.equal(pickupPicture({ id: 1, type: 'movie', artwork: { poster: ART('poster') } }, {}), null);
  // Only an artwork path is a resume frame (never a URL elsewhere).
  assert.equal(pickupPicture(movie, { resumeFrame: 'https://elsewhere.example/frame.jpg' }).kind, 'backdrop');
  assert.equal(RESUME_FRAME_MAX, 1920);
  // A 1920 frame on a 4K-density stage (3916 device px) would be a 2× upscale: the stage takes the title's picture.
  assert.equal(pickupPicture(EPISODE, { positionSeconds: 812, resumeFrame: ART('frame') }, { boxWidth: 3916 }).kind, 'still');
  assert.equal(pickupPicture(movie, { resumeFrame: ART('frame') }, { boxWidth: 3916 }).kind, 'backdrop');
  assert.equal(pickupPicture(EPISODE, { positionSeconds: 812, resumeFrame: ART('frame') }, { boxWidth: 1958 }).kind, 'resume', 'a 1× 1920 stage: the frame');
  assert.equal(pickupPicture(EPISODE, { positionSeconds: 812, resumeFrame: ART('frame') }, { boxWidth: RESUME_FRAME_MAX / STAGE_MIN_FILL }).kind, 'resume', 'at the limit');
  assert.equal(pickupPicture(EPISODE, { positionSeconds: 812, resumeFrame: ART('frame') }).kind, 'resume', 'no box (the tile): the frame');
});

test('pickupFilmstrip: five frames from the card\'s trickplay reference, ending at the stop; nothing without one', () => {
  const trickplay = { intervalSeconds: 10, tileWidth: 640, tileHeight: 360, columns: 5, rows: 5, timeOffsetSeconds: 0,
    sheets: [1, 2, 3].map((n) => `/api/media/v1/trickplay/${String(n).repeat(64)}.jpg`) };
  const strip = pickupFilmstrip({ ...EPISODE, trickplay }, { positionSeconds: 600 });
  assert.equal(strip.tiles.length, 5);
  assert.equal(strip.tiles.at(-1).index, 60, 'the last frame is the stop');
  assert.deepEqual(strip.tiles.map((tile) => tile.resumeAt), [360, 420, 480, 540, 600]);
  assert.equal(strip.stopFrame, null, 'no resume frame: the stop is its thumbnail');
  assert.equal(pickupFilmstrip({ ...EPISODE, trickplay }, { positionSeconds: 600, resumeFrame: ART('frame') }).stopFrame, ART('frame'), 'the stop drawn from the resume frame');
  assert.equal(pickupFilmstrip(EPISODE, { positionSeconds: 600 }), null, 'no reference (the set is not ready): no strip, no placeholder');
  assert.equal(pickupFilmstrip({ ...EPISODE, trickplay }, { positionSeconds: 0 }), null, 'not started');
  assert.equal(pickupFilmstrip({ ...EPISODE, trickplay }, { positionSeconds: 4 }), null, 'one frame is no strip');
  assert.equal(pickupFilmstrip({ ...EPISODE, trickplay: { ...trickplay, sheets: ['https://x.example/a.jpg'] } }, { positionSeconds: 600 }), null);
});

// The stage model's memo rebuilds when any input changes — the user state above all (a progress or My List change makes
// a new state object; a model kept across it shows the old progress and My List).
import { modelInputs, createModelMemo } from '../../renderer/js/views/home-model.js';

test('the Home stage model memo: same inputs reuse the model; a new user state, minute, geometry or setting rebuilds it', () => {
  const memo = createModelMemo();
  const item = { id: 3 };
  const row = { id: 'continue' };
  const base = { item, row, state: { positionSeconds: 600 }, evidence: null, now: 120_000, geometry: { w: 1920 }, reducedMotion: false, previews: true };
  let built = 0;
  const get = (over = {}) => memo.get('continue:3', modelInputs({ ...base, ...over }), () => ({ n: ++built }));
  const first = get();
  assert.equal(get(), first, 'the same inputs: the kept model');
  assert.equal(get({ now: 150_000 }), first, 'within the same minute: kept');
  assert.notEqual(get({ state: { positionSeconds: 900 } }), first, 'a new user state object: rebuilt');
  for (const over of [{ now: 190_000 }, { geometry: { w: 1280 } }, { reducedMotion: true }, { previews: false }, { evidence: { kind: 'x' } }, { item: { id: 3 } }, { row: { id: 'continue' } }]) {
    get(); // back to the base inputs (one rebuild after the previous change)
    const before = built;
    assert.equal(get(), get(), 'kept while nothing changes');
    get(over);
    assert.equal(built, before + 1, `rebuilt when only ${Object.keys(over)[0]} changes`);
  }
  memo.clear();
  assert.equal(memo.size, 0);
});
