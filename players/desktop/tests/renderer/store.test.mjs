// Store: ETag revalidation, stale-while-revalidate, shared requests + abort, StateChange application,
// user-state ordering, SSE invalidation. Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { createApi } from '../../renderer/js/core/api.js';
import { createStore, createUserStateMap, collectItemIds, resourceKey, reflectsStateChange, stateChangeKeepsList } from '../../renderer/js/core/store.js';
import { createActions } from '../../renderer/js/core/actions.js';

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

/** Fake server: routes map URL → handler(init) returning { status, body, etag }. Records requests. */
function fakeFetch(routes) {
  const calls = [];
  const fetch = async (url, init = {}) => {
    calls.push({ url, init });
    if (init.signal?.aborted) throw Object.assign(new Error('aborted'), { name: 'AbortError' });
    const handler = routes[url] ?? routes[url.split('?')[0]];
    if (!handler) return new Response(JSON.stringify({ error: 'not_found', message: 'Nope' }), { status: 404, headers: { 'Content-Type': 'application/json' } });
    const result = await handler(init, url);
    if (result.status === 304) return new Response(null, { status: 304, headers: { ETag: result.etag ?? '' } });
    return new Response(result.body === undefined ? null : JSON.stringify(result.body), {
      status: result.status ?? 200,
      headers: { 'Content-Type': 'application/json', ...(result.etag ? { ETag: result.etag } : {}) },
    });
  };
  return { fetch, calls };
}

const movie = (id, userState = {}) => ({ id, type: 'movie', title: `Movie ${id}`, durationSeconds: 6000, userState: { positionSeconds: 0, completed: false, inMyList: false, ...userState } });

test('resourceKey normalizes paths and sorts query keys', () => {
  assert.equal(resourceKey('/items', { take: 60, type: 'movie', skip: 0, genre: null }), '/api/media/v1/items?skip=0&take=60&type=movie');
  assert.equal(resourceKey('/api/media/v1/home'), '/api/media/v1/home');
  assert.throws(() => resourceKey('/../auth/login'));
  assert.throws(() => resourceKey('https://evil.example/api/media/v1/home'));
});

test('load() fetches once, then serves cache and revalidates with If-None-Match (304 keeps data)', async () => {
  let version = 1;
  const { fetch, calls } = fakeFetch({
    '/api/media/v1/home': (init) => {
      if (init.headers['If-None-Match'] === `"v${version}"`) return { status: 304, etag: `"v${version}"` };
      return { body: { rows: [{ id: 'mylist', items: [movie(1)] }], v: version }, etag: `"v${version}"` };
    },
  });
  let now = 1000;
  const store = createStore({ api: createApi({ fetch }), now: () => now, freshMs: 100 });
  const home = store.resource('/home');
  assert.equal(home.peek(), undefined);
  const first = await home.load();
  assert.equal(first.v, 1);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].init.cache, 'no-store');
  assert.equal(calls[0].init.headers['If-None-Match'], undefined);

  // Within freshMs: no request.
  now += 50;
  assert.equal((await home.load()).v, 1);
  assert.equal(calls.length, 1);

  // Stale: returns cached immediately and revalidates conditionally.
  now += 500;
  assert.equal((await home.load()).v, 1);
  await tick();
  await tick();
  assert.equal(calls.length, 2);
  assert.equal(calls[1].init.headers['If-None-Match'], '"v1"');
  assert.equal(home.peek().v, 1, '304 keeps cached data');

  // Server changed: a revalidation replaces data and notifies subscribers.
  version = 2;
  const seen = [];
  home.subscribe((data) => seen.push(data.v));
  await home.revalidate();
  assert.deepEqual(seen, [2]);
  assert.equal(home.peek().v, 2);
});

test('concurrent loads share one request; aborting every waiter cancels it', async () => {
  let release;
  const { fetch, calls } = fakeFetch({
    '/api/media/v1/items/7': (init) => new Promise((resolve, reject) => {
      release = () => resolve({ body: movie(7), etag: '"a"' });
      init.signal?.addEventListener('abort', () => reject(Object.assign(new Error('aborted'), { name: 'AbortError' })));
    }),
  });
  const store = createStore({ api: createApi({ fetch }) });
  const a = new AbortController();
  const b = new AbortController();
  const p1 = store.item(7).load({ signal: a.signal });
  const p2 = store.item(7).load({ signal: b.signal });
  await tick();
  assert.equal(calls.length, 1, 'one shared request');
  a.abort();
  await assert.rejects(p1, { name: 'AbortError' });
  assert.equal(calls[0].init.signal.aborted, false, 'still wanted by the second caller');
  b.abort();
  await assert.rejects(p2, { name: 'AbortError' });
  assert.equal(calls[0].init.signal.aborted, true, 'last waiter left: request cancelled');
  release?.();
});

test('responses seed the user-state Map; cards read the Map', async () => {
  const { fetch } = fakeFetch({ '/api/media/v1/items': () => ({ body: { items: [movie(1, { positionSeconds: 60 }), movie(2)], total: 2 }, etag: '"x"' }) });
  const store = createStore({ api: createApi({ fetch }) });
  await store.resource('/items', { type: 'movie' }).load();
  assert.equal(store.userState.get(1).positionSeconds, 60);
  assert.equal(store.userState.of({ id: 2, userState: { inMyList: true } }).inMyList, false, 'Map wins over the embedded copy');
  assert.equal(store.userState.of({ id: 99, userState: { inMyList: true } }).inMyList, true, 'falls back to the embedded copy');
});

test('a slow response that started before a StateChange cannot overwrite it', async () => {
  let now = 100;
  const map = createUserStateMap({ now: () => now });
  map.ingest({ items: [movie(5, { inMyList: false })] }, 100);
  now = 200;
  map.apply({ changed: [{ id: 5, userState: { inMyList: true, positionSeconds: 0, completed: false } }] });
  // A list request that left at t=150 arrives late with the old value.
  map.ingest({ items: [movie(5, { inMyList: false })] }, 150);
  assert.equal(map.get(5).inMyList, true);
  // A newer response does apply.
  map.ingest({ items: [movie(5, { inMyList: false })] }, 250);
  assert.equal(map.get(5).inMyList, false);
});

test('user-state subscribers are batched per microtask and only told about real changes', async () => {
  const map = createUserStateMap();
  const batches = [];
  map.subscribe((ids) => batches.push([...ids].sort()));
  map.set(1, { inMyList: true }, 1);
  map.set(2, { inMyList: true }, 1);
  map.set(2, { inMyList: true }, 2); // identical → no notification
  await tick();
  assert.deepEqual(batches, [[1, 2]]);
  map.set(2, { inMyList: true }, 3);
  await tick();
  assert.equal(batches.length, 1);
});

test('applyStateChange updates the Map, ingests nextEpisode and revalidates dependent subscribed lists', async () => {
  let homeHits = 0;
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => ({ body: { rows: [], hit: ++homeHits }, etag: `"h${homeHits}"` }),
    '/api/media/v1/items/9': () => ({ body: movie(9), etag: '"m9"' }),
  });
  // Home was read long ago (a clock 5 s on): the change reads it again at once.
  let clock = 1_000_000;
  const store = createStore({ api: createApi({ fetch }), now: () => clock });
  const home = store.resource('/home');
  await home.load();
  await tick();
  clock += 5000;
  const updates = [];
  home.subscribe((data) => updates.push(data.hit));
  const events = [];
  store.on('stateChange', (change) => events.push(change));
  store.applyStateChange({
    changed: [{ id: 9, userState: { completed: true, positionSeconds: 0, inMyList: false } }],
    truncated: false,
    nextEpisode: { id: 10, type: 'episode', title: 'Next', userState: { positionSeconds: 0, completed: false } },
  });
  assert.equal(store.userState.get(9).completed, true);
  assert.equal(store.userState.get(10).completed, false);
  await tick();
  await tick();
  assert.deepEqual(updates, [2], 'Continue watching (home) revalidated');
  assert.equal(events.length, 1);
});

test('a burst of user-state changes while Home is being read costs one more read, not one each', async () => {
  let homeHits = 0;
  let release = null;
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => {
      homeHits += 1;
      const hit = homeHits;
      // The second read (the unlock's revalidation) is held open while the server's events arrive.
      if (hit === 2) return new Promise((resolve) => { release = () => resolve({ body: { rows: [], hit }, etag: `"h${hit}"` }); });
      return { body: { rows: [], hit }, etag: `"h${hit}"` };
    },
  });
  const timers = [];
  const store = createStore({ api: createApi({ fetch }), stateCoalesceMs: 1000, setTimer: (fn, ms) => timers.push({ fn, ms }) });
  const home = store.resource('/home');
  await home.load();
  await tick();
  home.subscribe(() => {});
  store.revalidateAll(); // the unlock: one read, on its way
  await tick(); await tick();
  const change = (id) => store.applyStateChange({ changed: [{ id, userState: { positionSeconds: id } }], truncated: false, nextEpisode: null });
  change(1); change(2); change(3); // session ended, another started… while that read is out
  assert.equal(homeHits, 2, 'no read per change while one is on its way');
  release();
  await tick(); await tick();
  assert.equal(timers.length, 1, 'one follow-up read is queued for the whole burst');
  assert.ok(timers[0].ms <= 1000);
  timers[0].fn();
  await tick(); await tick();
  assert.equal(homeHits, 3, 'and it runs once (it left after every change of the burst)');
  change(4); // a later lone change within the second: queued too, still one read
  change(5);
  await tick();
  assert.equal(timers.length, 2);
  assert.equal(homeHits, 3);
});

test('the read an unlock started already shows the change: no second /home for it', async () => {
  let homeHits = 0;
  let release = null;
  const card = (state) => ({ rows: [{ id: 'continue', kind: 'continue', items: [{ id: 7, type: 'movie', title: 'Seven', userState: state }] }] });
  const resumed = { positionSeconds: 30, completed: false };
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => {
      homeHits += 1;
      const hit = homeHits;
      if (hit === 1) return { body: card({ positionSeconds: 12, completed: false }), etag: '"h1"' };
      // The unlock's read: on its way while the session's change arrives, and made after it (it shows the new state).
      return new Promise((resolve) => { release = () => resolve({ body: card(resumed), etag: `"h${hit}"` }); });
    },
  });
  const timers = [];
  const store = createStore({ api: createApi({ fetch }), stateCoalesceMs: 1000, setTimer: (fn, ms) => timers.push({ fn, ms }) });
  const home = store.resource('/home');
  await home.load();
  await tick();
  home.subscribe(() => {});
  store.invalidateAll(); // the PIN unlock
  await tick(); await tick();
  assert.equal(homeHits, 2);
  store.applyStateChange({ changed: [{ id: 7, userState: resumed }], truncated: false, nextEpisode: null });
  release();
  await tick(); await tick();
  assert.equal(timers.length, 1, 'a follow-up is queued while the read is out');
  timers[0].fn();
  await tick(); await tick();
  assert.equal(homeHits, 2, 'the list it brought shows the change: no other read');

  // The same change again (the SSE echo of a change the list already shows): nothing at all.
  store.applyStateChange({ changed: [{ id: 7, userState: resumed }], truncated: false, nextEpisode: null });
  await tick();
  assert.equal(timers.length, 1);
  assert.equal(homeHits, 2);

  // A change the list doesn't show yet is read as before — one that moves membership (a position alone the user-state
  // Map shows on the card).
  store.applyStateChange({ changed: [{ id: 7, userState: { positionSeconds: 0, completed: true } }], truncated: false, nextEpisode: null });
  await tick();
  assert.equal(timers.length, 2, 'queued: the last read started under a second ago');
  timers[1].fn();
  await tick(); await tick();
  assert.equal(homeHits, 3);
});

test('reflectsStateChange: every changed item the list holds carries the new state, and it holds one at least', () => {
  const payload = { rows: [{ items: [{ id: 1, type: 'movie', userState: { positionSeconds: 5 } }, { id: 2, type: 'movie', userState: { positionSeconds: 9 } }] }] };
  assert.equal(reflectsStateChange(payload, [{ id: 1, userState: { positionSeconds: 5 } }]), true);
  assert.equal(reflectsStateChange(payload, [{ id: 1, userState: { positionSeconds: 5 } }, { id: 3, userState: {} }]), true, 'an item it doesn\'t hold (an ancestor) is no evidence either way');
  assert.equal(reflectsStateChange(payload, [{ id: 1, userState: { positionSeconds: 6 } }]), false);
  assert.equal(reflectsStateChange(payload, [{ id: 1, userState: { positionSeconds: 5 } }, { id: 2, userState: { positionSeconds: 1 } }]), false);
  assert.equal(reflectsStateChange(payload, [{ id: 3, userState: {} }]), false, 'a title not in the list yet (a new Continue card): read it');
  assert.equal(reflectsStateChange(undefined, [{ id: 1, userState: {} }]), false);
  assert.equal(reflectsStateChange(payload, []), false);
});

// ---- Changes the user-state Map shows on the cards need no other read ----------------------------------------------

const T0 = '2026-11-03T00:56:30.000Z';
const playing = (positionSeconds, lastPlayedAt, extra = {}) => ({
  positionSeconds, completed: false, inMyList: false, playCount: 0, lastPlayedAt, leafCount: null, watchedLeafCount: null, newLeafCount: null, ...extra,
});
/** A /home body: Continue = [5 (the title being played, first), 8], My List holds show 40 (a container). */
const homeBody = (state5 = playing(30, T0, { resumeFrame: '/api/media/v1/artwork/' + 'a'.repeat(64) })) => ({
  featured: [],
  rows: [
    { id: 'continue', kind: 'continue', items: [{ id: 5, type: 'movie', title: 'Five', userState: state5 }, { id: 8, type: 'movie', title: 'Eight', userState: playing(600, '2026-11-01T20:00:00.000Z') }] },
    { id: 'mylist', kind: 'posters', items: [{ id: 40, type: 'show', title: 'Forty', userState: { positionSeconds: 0, completed: false, inMyList: true, playCount: 2, lastPlayedAt: '2026-10-30T20:00:00.000Z', leafCount: 10, watchedLeafCount: 3, newLeafCount: 0 } }] },
  ],
});

test('an in-player PIN unlock then two position commits of the resumed title: /home is read once, for the unlock', async () => {
  let homeHits = 0;
  let release = null;
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => {
      homeHits += 1;
      const hit = homeHits;
      // The unlock's read left before both commits and brings the title as it was (live runs: +53 ms).
      if (hit === 2) return new Promise((resolve) => { release = () => resolve({ body: homeBody(), etag: `"h${hit}"` }); });
      return { body: homeBody(), etag: `"h${hit}"` };
    },
  });
  const timers = [];
  const store = createStore({ api: createApi({ fetch }), stateCoalesceMs: 1000, setTimer: (fn, ms) => timers.push({ fn, ms }) });
  const home = store.resource('/home');
  await home.load();
  await tick();
  home.subscribe(() => {});
  store.invalidateAll(); // the PIN unlock
  await tick(); await tick();
  assert.equal(homeHits, 2);
  const commit = (position, at) => store.applyStateChange({ changed: [{ id: 5, userState: playing(position, at) }], truncated: false, nextEpisode: null });
  commit(31.518, '2026-11-03T00:57:06.303Z'); // +80 ms: the read is still out
  release();
  await tick(); await tick();
  commit(31.876, '2026-11-03T00:57:06.740Z'); // +520 ms: a read started under a second ago, so it joins the queue
  await tick();
  assert.equal(timers.length, 1, 'one follow-up is queued for both');
  timers[0].fn();
  await tick(); await tick();
  assert.equal(homeHits, 2, 'only the position and the last play moved, of the title Continue already shows first: no other read');
  assert.equal(store.userState.get(5).positionSeconds, 31.876, 'the cards read the newest position from the Map');

  // Later commits of the same title (nothing queued, nothing out): not even a timer.
  commit(41.9, '2026-11-03T00:57:16.700Z');
  await tick();
  assert.equal(timers.length, 1);
  assert.equal(homeHits, 2);

  // The title finishing does change Continue: read (queued behind the last read, then run).
  store.applyStateChange({ changed: [{ id: 5, userState: { ...playing(0, '2026-11-03T01:40:00.000Z'), completed: true, playCount: 1 } }], truncated: false, nextEpisode: null });
  await tick();
  const last = timers.at(-1);
  if (timers.length > 1) last.fn();
  await tick(); await tick();
  assert.equal(homeHits, 3);
});

/** An in-player PIN unlock (revalidateAll) with Home under the player, then the resumed session's first commit of `id`. */
async function unlockThenCommit({ hold, id = 9, position = 31.5 }) {
  let homeHits = 0;
  let clock = 10_000;
  const { fetch } = fakeFetch({ '/api/media/v1/home': () => { homeHits += 1; return { body: homeBody(), etag: `"h${homeHits}"` }; } });
  const timers = [];
  const store = createStore({ api: createApi({ fetch }), now: () => clock, stateCoalesceMs: 1000, setTimer: (fn, ms) => timers.push({ fn, ms }) });
  const home = store.resource('/home');
  await home.load();
  await tick();
  home.subscribe(() => {});
  clock += 60_000; // the film has played a while: Home's last read is long gone
  const release = hold ? home.holdReads() : null; // Home under the player (views/home.js)
  store.invalidateAll(); // the PIN unlock (main.js enterApp)
  await tick(); await tick();
  const afterUnlock = homeHits;
  clock += 2400; // the resumed session's first commit, ~2.4 s later (as measured live)
  store.applyStateChange({ changed: [{ id, userState: playing(position, '2026-11-03T00:57:06.303Z') }], truncated: false, nextEpisode: null });
  await tick(); await tick();
  for (const timer of timers.splice(0)) timer.fn();
  await tick(); await tick();
  return { store, home, release, afterUnlock, hits: () => homeHits };
}

test('an in-player PIN unlock while the kid plays a title for the FIRST time — Home under the player does not read /home for the unlock\'s revalidateAll; the resumed session\'s commit (the title entering Continue) reads it: one /home, not two; the close reads it once more', async () => {
  const run = await unlockThenCommit({ hold: true });
  assert.equal(run.afterUnlock, 1, 'the unlock\'s revalidateAll is held: Home is under the player');
  assert.equal(run.hits(), 2, 'the commit of a title /home does not hold yet reads it: the one read after the unlock');
  assert.equal(run.store.userState.get(9).positionSeconds, 31.5);
  run.release(); // the player closes (views/home.js), which reads /home itself
  await tick(); await tick();
  assert.equal(run.hits(), 2, 'a read left after the held invalidation: the release reads nothing more');
  run.home.revalidate(); // Home's own read at the close
  await tick(); await tick();
  assert.equal(run.hits(), 3);
});

test('the held unlock\'s positive control: without the hold the same unlock reads /home at once and the commit reads it again — the second /home (live, without the hold: at ~35 ms and ~2,370 ms)', async () => {
  const run = await unlockThenCommit({ hold: false });
  assert.equal(run.afterUnlock, 2, 'the unlock read');
  assert.equal(run.hits(), 3, 'and the commit\'s');
});

test('a held invalidation that no read covered is read at the release: the unlock, then a commit /home already shows (its Continue title moved on) — nothing read under the player, one read at the close', async () => {
  const run = await unlockThenCommit({ hold: true, id: 5, position: 40 }); // title 5 is Continue's first card: a position-only change keeps it
  assert.equal(run.hits(), 1, 'nothing read under the player');
  run.release();
  await tick(); await tick();
  assert.equal(run.hits(), 2, 'the held unlock\'s read, at the release');
  run.release();
  await tick();
  assert.equal(run.hits(), 2, 'a release is once');
  const again = run.home.holdReads(); // the player opens again: a second release of the first hold must not undo this one
  run.store.invalidateAll();
  await tick(); await tick();
  assert.equal(run.hits(), 2, 'the new hold holds');
  again();
  await tick(); await tick();
  assert.equal(run.hits(), 3);
});

test('user-state reads are never held: under the player a title entering Continue still re-reads /home — so closing the player after autoplay lands on the next episode\'s tile', async () => {
  let homeHits = 0;
  let clock = 10_000;
  const { fetch } = fakeFetch({ '/api/media/v1/home': () => { homeHits += 1; return { body: homeBody(), etag: `"h${homeHits}"` }; } });
  const store = createStore({ api: createApi({ fetch }), now: () => clock, stateCoalesceMs: 1000, setTimer: () => {} });
  const home = store.resource('/home');
  await home.load();
  home.subscribe(() => {});
  const release = home.holdReads();
  clock += 5000;
  store.applyStateChange({ changed: [{ id: 27, userState: playing(12, '2026-11-03T01:00:00.000Z') }], truncated: false, nextEpisode: null });
  await tick(); await tick();
  assert.equal(homeHits, 2, 'read at once, held or not');
  release();
});

test('items.changed of a title /home holds is held under the player as revalidateAll is (a cold server\'s catalog jobs) — no /home while Home is covered, one read at the release; without the hold it reads at once, and a title /home does not hold reads nothing', async () => {
  let homeHits = 0;
  let clock = 10_000;
  const { fetch } = fakeFetch({ '/api/media/v1/home': () => { homeHits += 1; return { body: homeBody(), etag: `"h${homeHits}"` }; } });
  const store = createStore({ api: createApi({ fetch }), now: () => clock, stateCoalesceMs: 1000, setTimer: () => {} });
  const home = store.resource('/home');
  await home.load();
  await tick();
  home.subscribe(() => {});
  clock += 60_000;
  const release = home.holdReads(); // Home under the player (views/home.js)
  store.handleEvent('items.changed', { ids: [8] }); // Continue's second title
  await tick(); await tick();
  assert.equal(homeHits, 1, 'items.changed reads no /home under the player');
  release(); // the player closes
  await tick(); await tick();
  assert.equal(homeHits, 2, 'the held change is read at the release, once');
  // The positive control: no hold, the same change reads at once.
  clock += 5000;
  store.handleEvent('items.changed', { ids: [8] });
  await tick(); await tick();
  assert.equal(homeHits, 3, 'not held: read at once');
  clock += 5000;
  store.handleEvent('items.changed', { ids: [999] });
  await tick(); await tick();
  assert.equal(homeHits, 3, 'a title /home does not hold: nothing');
});

test('stateChangeKeepsList: what only the Map shows keeps the list; membership, order and new titles do not', () => {
  const heads = { playHeads: [5] }; // /home: Continue's first card
  const keeps = (changed, options = heads, body = homeBody()) => stateChangeKeepsList(body, changed, options);
  const later = '2026-11-03T00:57:06.740Z';
  // Overlaid: position (still started), last play of the first Continue card, a resume frame appearing or moving with it.
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }]), true, 'a position commit of the title being played');
  assert.equal(keeps([{ id: 5, userState: playing(30, T0, { resumeFrame: '/api/media/v1/artwork/' + 'b'.repeat(64) }) }]), true, 'its resume frame replaced');
  assert.equal(keeps([{ id: 5, userState: playing(30, T0) }], heads, homeBody(playing(30, T0))), true, 'no frame before, none now');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }, { id: 40, userState: { positionSeconds: 0, completed: false, inMyList: true, playCount: 2, lastPlayedAt: later, leafCount: 10, watchedLeafCount: 3, newLeafCount: 0 } }]), true,
    'an episode-like play with its show (held, a container): the show\'s last play moves too');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }, { id: 41, userState: { positionSeconds: 0, completed: false, inMyList: false, playCount: 0, lastPlayedAt: later, leafCount: 4, watchedLeafCount: 0, newLeafCount: 0 } }]), true,
    'a season it doesn\'t hold (a container) is no evidence either way');
  // Membership.
  assert.equal(keeps([{ id: 5, userState: { ...playing(0, later), completed: true, playCount: 1 } }]), false, 'finished: leaves Continue');
  assert.equal(keeps([{ id: 5, userState: playing(0, later) }]), false, 'position back to 0: leaves Continue');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later, { inMyList: true }) }]), false, 'added to My List');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later, { playCount: 1 }) }]), false, 'its first counted play');
  assert.equal(keeps([{ id: 5, userState: playing(30, T0) }]), false, 'the resume frame gone, the position standing: hidden from Continue');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later, { someNewMember: 1 }) }]), false, 'a member the client doesn\'t know decides as is');
  assert.equal(keeps([{ id: 99, userState: playing(31.9, later) }]), false, 'a title the list doesn\'t hold: maybe a new Continue card');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }, { id: 99, userState: playing(12, later) }]), false, 'with a leaf it doesn\'t hold');
  // Order.
  assert.equal(keeps([{ id: 8, userState: playing(612, later) }]), false, 'a later play of the second Continue card moves it first');
  assert.equal(keeps([{ id: 8, userState: playing(612, '2026-11-01T20:00:00.000Z') }]), true, 'its position saved without a play (same last play)');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }], { playHeads: [] }), false, 'a list ordered by last play with no head (sort=lastPlayed)');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, later) }], { playHeads: null }), true, 'a list that orders nothing by last play (My List)');
  assert.equal(keeps([{ id: 5, userState: playing(31.9, null) }]), false, 'never played again (a last play cleared)');
  assert.equal(keeps([], heads), false);
  assert.equal(stateChangeKeepsList(undefined, [{ id: 5, userState: playing(31.9, later) }], heads), false, 'nothing cached');
});

test('a sort=lastPlayed grid is read again for a play; a My List grid is not (it orders nothing by last play)', async () => {
  const hits = { played: 0, listed: 0 };
  const grid = (state) => ({ items: [{ id: 5, type: 'movie', title: 'Five', userState: state }, { id: 8, type: 'movie', title: 'Eight', userState: playing(600, T0, { inMyList: true }) }], total: 2 });
  const { fetch } = fakeFetch({
    '/api/media/v1/items': (_init, url) => {
      if (url.includes('sort=lastPlayed')) { hits.played += 1; return { body: grid(playing(30, T0)), etag: `"p${hits.played}"` }; }
      hits.listed += 1;
      return { body: grid(playing(30, T0, { inMyList: true })), etag: `"l${hits.listed}"` };
    },
  });
  let clock = 1_000_000;
  const store = createStore({ api: createApi({ fetch }), now: () => clock });
  const played = store.resource('/items', { sort: 'lastPlayed', take: 60 });
  const listed = store.resource('/items', { inMyList: true, sort: 'listAdded', take: 60 });
  await played.load();
  await listed.load();
  played.subscribe(() => {});
  listed.subscribe(() => {});
  clock += 5000;
  store.applyStateChange({ changed: [{ id: 5, userState: playing(41, '2026-11-03T00:57:16.700Z', { inMyList: true }) }], truncated: false, nextEpisode: null });
  await tick(); await tick();
  assert.equal(hits.played, 2, 'the order may have changed: read');
  assert.equal(hits.listed, 1, 'My List: only the Map\'s members moved');
});

test('hiding a title from Continue reads /home although its state did not change (the hide leaves no trace in it)', async () => {
  let homeHits = 0;
  const still = playing(600, '2026-11-01T20:00:00.000Z');
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => ({ body: homeBody(playing(30, T0)), etag: `"h${++homeHits}"` }),
    '/api/media/v1/me/continue/8': () => ({ body: { changed: [{ id: 8, userState: still }], truncated: false, nextEpisode: null } }),
  });
  let clock = 1_000_000;
  const api = createApi({ fetch });
  const store = createStore({ api, now: () => clock });
  const actions = createActions({ api, store });
  const home = store.resource('/home');
  await home.load();
  home.subscribe(() => {});
  clock += 5000;
  // The SSE echo of an unchanged state: the list shows it, nothing to read.
  store.handleEvent('userState.changed', { changed: [{ id: 8, userState: still }], truncated: false, nextEpisode: null });
  await tick(); await tick();
  assert.equal(homeHits, 1);
  await actions.removeFromContinue({ id: 8, type: 'movie', userState: still });
  await tick(); await tick();
  assert.equal(homeHits, 2, 'the hide is read whatever the state says');
});

test('SSE: userState.changed applies; items.changed invalidates only affected subscribed resources; library.changed invalidates all', async () => {
  const hits = { a: 0, b: 0 };
  const { fetch } = fakeFetch({
    '/api/media/v1/items/1': () => ({ body: { ...movie(1), title: `A${++hits.a}` }, etag: `"a${hits.a}"` }),
    '/api/media/v1/items/2': () => ({ body: { ...movie(2), title: `B${++hits.b}` }, etag: `"b${hits.b}"` }),
  });
  const store = createStore({ api: createApi({ fetch }) });
  const one = store.item(1);
  const two = store.item(2);
  await one.load();
  await two.load();
  const seen = [];
  one.subscribe((data) => seen.push(data.title));
  two.subscribe((data) => seen.push(data.title));

  store.handleEvent('userState.changed', { changed: [{ id: 5, userState: { inMyList: true } }], truncated: false, nextEpisode: null });
  assert.equal(store.userState.get(5).inMyList, true);

  store.handleEvent('items.changed', { ids: [1] });
  await tick();
  await tick();
  assert.ok(seen.includes('A2'), 'item 1 revalidated');
  assert.ok(!seen.includes('B2'), 'item 2 untouched by items.changed');

  const libraryEvents = [];
  store.on('libraryChanged', (data) => libraryEvents.push(data));
  store.handleEvent('library.changed', { libraryId: 1, revision: 5 });
  await tick();
  await tick();
  assert.ok(seen.includes('B2'), 'library.changed revalidates everything subscribed');
  assert.equal(libraryEvents.length, 1);
});

test('collectItemIds finds nested ids for targeted invalidation', () => {
  const ids = collectItemIds({ rows: [{ id: 'continue', items: [movie(3), { id: 4, type: 'episode', grandparent: { id: 40, type: 'show' } }] }] });
  assert.deepEqual([...ids].sort((a, b) => a - b), [3, 4, 40]);
});

test('errors become typed ApiErrors from the contract envelope', async () => {
  const { fetch } = fakeFetch({
    '/api/media/v1/items/5': () => ({ status: 429, body: { error: 'stream_limit', message: 'Too many', activeSessions: [] } }),
  });
  const api = createApi({ fetch });
  const seen = [];
  api.onError((error) => seen.push(error.code));
  await assert.rejects(api.get('/items/5'), (error) => error.name === 'ApiError' && error.code === 'stream_limit' && error.status === 429 && Array.isArray(error.body.activeSessions));
  assert.deepEqual(seen, ['stream_limit']);
  const offline = createApi({ fetch: async () => { throw new TypeError('Failed to fetch'); } });
  await assert.rejects(offline.get('/home'), { code: 'unreachable', status: 0 });
});

test('actions are optimistic, apply the StateChange and roll back on failure', async () => {
  let fail = false;
  const { fetch } = fakeFetch({
    '/api/media/v1/items/3/state': (init) => (fail
      ? { status: 500, body: { error: 'server_error', message: 'boom' } }
      : { body: { changed: [{ id: 3, userState: { ...JSON.parse(init.body), positionSeconds: 10, completed: false } }], truncated: false, nextEpisode: null } }),
  });
  const api = createApi({ fetch });
  const store = createStore({ api });
  const actions = createActions({ api, store });
  const item = movie(3, { positionSeconds: 10 });
  const pending = actions.setInMyList(item, true);
  assert.equal(store.userState.get(3).inMyList, true, 'optimistic');
  assert.equal(store.userState.get(3).positionSeconds, 10, 'seeded from the item, not a partial state');
  await pending;
  assert.equal(store.userState.get(3).inMyList, true);
  fail = true;
  await assert.rejects(actions.setInMyList(3, false));
  assert.equal(store.userState.get(3).inMyList, true, 'rolled back');
});

test('clear() drops cached data and user state (profile switch)', async () => {
  const { fetch } = fakeFetch({ '/api/media/v1/items/1': () => ({ body: movie(1, { inMyList: true }), etag: '"1"' }) });
  const store = createStore({ api: createApi({ fetch }) });
  await store.item(1).load();
  store.clear();
  assert.equal(store.item(1).peek(), undefined);
  assert.equal(store.userState.get(1), undefined);
});

test('clear() drops a resume frame with the user state and tells the picture pools (cleared)', async () => {
  const frame = '/api/media/v1/artwork/' + 'f'.repeat(64);
  const { fetch } = fakeFetch({ '/api/media/v1/items/1': () => ({ body: movie(1, { positionSeconds: 812, resumeFrame: frame }), etag: '"1"' }) });
  const store = createStore({ api: createApi({ fetch }) });
  await store.item(1).load();
  assert.equal(store.userState.of({ id: 1 }).resumeFrame, frame, 'the frame lives in the per-profile user-state store');
  let cleared = 0;
  store.on('cleared', () => { cleared += 1; });
  store.clear();
  assert.equal(store.userState.of({ id: 1 })?.resumeFrame, undefined, 'another profile never sees it');
  assert.equal(cleared, 1, 'Home drops its decoded pictures on this (stage pool, shown tile art)');
});

// ---- This device's own change and its SSE echo cost one read, in either order -----------------------------------------

/** A store whose /home and DELETE /me/continue/{id} answers the test releases by hand. */
function hideRig({ hidden = 8, before = homeBody(), after = null } = {}) {
  const homes = [];
  const deletes = [];
  const { fetch } = fakeFetch({
    '/api/media/v1/home': () => new Promise((resolve) => homes.push(() => resolve({ body: homes.length > 1 ? after : before, etag: `"h${homes.length}"` }))),
    [`/api/media/v1/me/continue/${hidden}`]: () => new Promise((resolve) => deletes.push(resolve)),
  });
  let clock = 1_000_000;
  const timers = [];
  const api = createApi({ fetch });
  const store = createStore({ api, now: () => clock, stateCoalesceMs: 1000, setTimer: (fn, ms) => timers.push({ fn, ms }) });
  const actions = createActions({ api, store });
  return { store, actions, homes, deletes, timers, advance: (ms) => { clock += ms; } };
}

const runTimers = async (timers) => {
  while (timers.length) {
    timers.shift().fn();
    await tick(); await tick();
  }
};

test('hide from Continue, then its SSE echo while the hide\'s read is out: /home is read once (F.7)', async () => {
  const still = playing(600, '2026-11-01T20:00:00.000Z');
  const change = { changed: [{ id: 8, userState: still }], truncated: false, nextEpisode: null };
  const withoutEight = { ...homeBody(), rows: [{ id: 'continue', kind: 'continue', items: [homeBody().rows[0].items[0]] }, homeBody().rows[1]] };
  const rig = hideRig({ after: withoutEight });
  const home = rig.store.resource('/home');
  const first = home.load();
  rig.homes[0]();
  await first;
  home.subscribe(() => {});
  rig.advance(5000);
  const hiding = rig.actions.removeFromContinue({ id: 8, type: 'movie', userState: still });
  await tick();
  rig.deletes[0]({ body: change }); // the hide's answer: the read for it leaves at once
  await hiding;
  await tick(); await tick();
  assert.equal(rig.homes.length, 2, 'the hide reads /home');
  rig.advance(200);
  rig.store.handleEvent('userState.changed', { ...change, changed: [{ id: 8, userState: { ...still } }] }); // the echo, same commit
  rig.homes[1]();
  await tick(); await tick();
  await runTimers(rig.timers);
  assert.equal(rig.homes.length, 2, 'the echo of this device\'s own change costs no second read');
});

test('the SSE echo first, then the hide\'s own answer: /home is read once (F.7, the other order)', async () => {
  const framed = playing(30, T0, { resumeFrame: '/api/media/v1/artwork/' + 'a'.repeat(64) });
  const hiddenState = playing(30, T0); // the server leaves the frame out of a hidden title's state
  const change = { changed: [{ id: 5, userState: hiddenState }], truncated: false, nextEpisode: null };
  const rig = hideRig({ hidden: 5, before: homeBody(framed), after: homeBody(hiddenState) });
  const home = rig.store.resource('/home');
  const first = home.load();
  rig.homes[0]();
  await first;
  home.subscribe(() => {});
  rig.advance(5000);
  const hiding = rig.actions.removeFromContinue({ id: 5, type: 'movie', userState: framed });
  await tick();
  // The echo beats the DELETE answer: the frame is gone, so the list is read for it.
  rig.store.handleEvent('userState.changed', change);
  await tick(); await tick();
  assert.equal(rig.homes.length, 2, 'the echo reads /home');
  rig.homes[1]();
  await tick(); await tick();
  rig.advance(1500); // a slow DELETE answer: the echo's read is done and over a second old
  rig.deletes[0]({ body: change });
  await hiding;
  await tick(); await tick();
  await runTimers(rig.timers);
  assert.equal(rig.homes.length, 2, 'the answer of the same commit, after a read that left after it: no other read');
});

test('a hide right after an unrelated change with the same state is still read (an earlier event is not its echo)', async () => {
  const framed = playing(30, T0, { resumeFrame: '/api/media/v1/artwork/' + 'a'.repeat(64) });
  const hiddenState = playing(30, T0);
  const change = { changed: [{ id: 5, userState: hiddenState }], truncated: false, nextEpisode: null };
  const rig = hideRig({ hidden: 5, before: homeBody(framed), after: homeBody(hiddenState) });
  const home = rig.store.resource('/home');
  const first = home.load();
  rig.homes[0]();
  await first;
  home.subscribe(() => {});
  rig.advance(5000);
  // Another commit with that state arrives (and is read) before this device even asks for the hide.
  rig.store.handleEvent('userState.changed', change);
  await tick(); await tick();
  assert.equal(rig.homes.length, 2);
  rig.homes[1]();
  await tick(); await tick();
  rig.advance(2000);
  const hiding = rig.actions.removeFromContinue({ id: 5, type: 'movie', userState: hiddenState });
  await tick();
  rig.deletes[0]({ body: change });
  await hiding;
  await tick(); await tick();
  await runTimers(rig.timers);
  assert.equal(rig.homes.length, 3, 'the hide is read: the earlier read may have left before the hide');
  rig.homes[2]?.();
});
