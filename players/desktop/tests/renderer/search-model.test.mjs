// views/search-model.js: debounced/abortable controller, grouped results, recent searches.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSearchController, createRecentSearches, normalizeQuery, visibleGroups } from '../../renderer/js/views/search-model.js';

function fakeTimers() {
  let now = 0;
  let seq = 0;
  const timers = new Map();
  return {
    setTimer: (fn, ms) => {
      const id = ++seq;
      timers.set(id, { fn, at: now + ms });
      return id;
    },
    clearTimer: (id) => timers.delete(id),
    advance(ms) {
      now += ms;
      for (const [id, timer] of [...timers]) {
        if (timer.at <= now) {
          timers.delete(id);
          timer.fn();
        }
      }
    },
  };
}

const tick = () => new Promise((resolve) => setImmediate(resolve));

test('debounces typing into one request', async () => {
  const timers = fakeTimers();
  const calls = [];
  const results = [];
  const controller = createSearchController({
    ...timers,
    search: async (query) => {
      calls.push(query);
      return { query };
    },
    onResult: (query) => results.push(query),
  });
  controller.set('d');
  timers.advance(100);
  controller.set('du');
  timers.advance(100);
  controller.set('dun');
  timers.advance(149);
  assert.deepEqual(calls, []);
  timers.advance(1);
  await tick();
  assert.deepEqual(calls, ['dun']);
  assert.deepEqual(results, ['dun']);
});

test('aborts the previous request and drops late responses', async () => {
  const timers = fakeTimers();
  const pending = [];
  const results = [];
  const controller = createSearchController({
    ...timers,
    search: (query, signal) => new Promise((resolve, reject) => {
      pending.push({ query, signal, resolve });
      signal.addEventListener('abort', () => reject(Object.assign(new Error('aborted'), { name: 'AbortError' })));
    }),
    onResult: (query, result) => results.push([query, result]),
    onError: () => assert.fail('aborts are not errors'),
  });
  controller.set('dune');
  timers.advance(150);
  controller.set('dune part');
  timers.advance(150);
  assert.equal(pending.length, 2);
  assert.equal(pending[0].signal.aborted, true);
  pending[1].resolve({ ok: 2 });
  await tick();
  assert.deepEqual(results, [['dune part', { ok: 2 }]]);
});

test('a response for an older query never lands after a newer one started', async () => {
  const timers = fakeTimers();
  const pending = [];
  const results = [];
  const controller = createSearchController({
    ...timers,
    // A transport that ignores abort (resolves anyway).
    search: (query) => new Promise((resolve) => pending.push({ query, resolve })),
    onResult: (query) => results.push(query),
  });
  controller.set('a');
  timers.advance(150);
  controller.set('ab');
  pending[0].resolve({});
  await tick();
  assert.deepEqual(results, []);
  timers.advance(150);
  pending[1].resolve({});
  await tick();
  assert.deepEqual(results, ['ab']);
});

test('empty input clears immediately; flush runs the pending query now', async () => {
  const timers = fakeTimers();
  const calls = [];
  const results = [];
  const controller = createSearchController({
    ...timers,
    search: async (query) => {
      calls.push(query);
      return {};
    },
    onResult: (query, result) => results.push([query, result]),
  });
  controller.set('x');
  controller.set('   ');
  await tick();
  assert.deepEqual(results, [['', null]]);
  controller.set('matrix');
  controller.flush();
  await tick();
  assert.deepEqual(calls, ['matrix']);
  controller.dispose();
  controller.set('later');
  timers.advance(500);
  assert.deepEqual(calls, ['matrix']);
});

test('errors reach onError for the current query', async () => {
  const timers = fakeTimers();
  const errors = [];
  const controller = createSearchController({
    ...timers,
    search: async () => {
      throw Object.assign(new Error('boom'), { code: 'server_error' });
    },
    onError: (query, error) => errors.push([query, error.code]),
  });
  controller.set('q');
  timers.advance(150);
  await tick();
  assert.deepEqual(errors, [['q', 'server_error']]);
});

test('normalizes queries and orders groups', () => {
  assert.equal(normalizeQuery('  dune   part  two '), 'dune part two');
  assert.equal(normalizeQuery('x'.repeat(300)).length, 200);
  const groups = visibleGroups({ groups: [
    { type: 'track', items: [{ id: 1 }] },
    { type: 'artist', items: [] },
    { type: 'movie', items: [{ id: 2 }] },
  ] });
  assert.deepEqual(groups.map((group) => [group.type, group.label]), [['movie', 'Movies'], ['track', 'Songs']]);
  assert.deepEqual(visibleGroups(null), []);
});

test('recent searches: newest first, case-insensitive dedupe, cap, storage failures tolerated', () => {
  const backing = new Map();
  const storage = { getItem: (key) => backing.get(key) ?? null, setItem: (key, value) => backing.set(key, value), removeItem: (key) => backing.delete(key) };
  const recents = createRecentSearches(storage, 'k', { cap: 3 });
  recents.add('Dune');
  recents.add('severance');
  recents.add('dune');
  assert.deepEqual(recents.list(), ['dune', 'severance']);
  recents.add('a');
  recents.add('b');
  assert.deepEqual(recents.list(), ['b', 'a', 'dune']);
  assert.deepEqual(createRecentSearches(storage, 'k').list(), ['b', 'a', 'dune']);
  assert.deepEqual(recents.remove('a'), ['b', 'dune']);
  assert.deepEqual(recents.clear(), []);
  assert.equal(backing.has('k'), false);

  const broken = { getItem: () => { throw new Error('denied'); }, setItem: () => { throw new Error('quota'); }, removeItem: () => { throw new Error('x'); } };
  const memory = createRecentSearches(broken, 'k');
  memory.add('still works');
  assert.deepEqual(memory.list(), ['still works']);
  assert.deepEqual(memory.clear(), []);
  storage.setItem('bad', '{not json');
  assert.deepEqual(createRecentSearches(storage, 'bad').list(), []);
});
