// Router: route matching for every route, history keys, back/forward scroll + focus + snapshot
// restore, abort on leave, in-place query updates, guards, stale-load protection.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createRouter, matchRoute, parseHash, buildPath, compilePath } from '../../renderer/js/core/router.js';
import { routes, hrefFor, skeletonResource } from '../../renderer/js/core/routes.js';
import * as routesModule from '../../renderer/js/core/routes.js';

const tick = () => new Promise((resolve) => setTimeout(resolve, 0));
const settle = async () => {
  for (let i = 0; i < 5; i += 1) await tick();
};

/** Minimal window: hash history with state, popstate/hashchange events, scroll position. */
function fakeWindow(initialHash = '') {
  const listeners = { popstate: new Set(), hashchange: new Set() };
  const entries = [{ hash: initialHash, state: null }];
  let index = 0;
  const win = {
    scrollY: 0,
    location: {
      get hash() {
        return entries[index].hash;
      },
    },
    history: {
      get state() {
        return entries[index].state;
      },
      pushState(state, _title, hash) {
        entries.splice(index + 1);
        entries.push({ hash, state });
        index += 1;
      },
      replaceState(state, _title, hash) {
        entries[index] = { hash: hash ?? entries[index].hash, state };
      },
      back() {
        if (index === 0) return;
        index -= 1;
        queueMicrotask(() => {
          for (const fn of listeners.popstate) fn();
          for (const fn of listeners.hashchange) fn();
        });
      },
      forward() {
        if (index >= entries.length - 1) return;
        index += 1;
        queueMicrotask(() => {
          for (const fn of listeners.popstate) fn();
          for (const fn of listeners.hashchange) fn();
        });
      },
    },
    /** Simulates clicking <a href="#/…">: a new entry without state. */
    clickLink(hash) {
      entries.splice(index + 1);
      entries.push({ hash, state: null });
      index += 1;
      for (const fn of listeners.popstate) fn();
      for (const fn of listeners.hashchange) fn();
    },
    addEventListener(type, fn) {
      listeners[type]?.add(fn);
    },
    removeEventListener(type, fn) {
      listeners[type]?.delete(fn);
    },
    scrollTo(_x, y) {
      win.scrollY = typeof _x === 'object' ? _x.top : y;
    },
    get index() {
      return index;
    },
  };
  return win;
}

/** View factory that records lifecycle calls. */
function recordingView(log, name, extra = {}) {
  return {
    title: name,
    mount(ctx) {
      log.push(`mount:${name}:${JSON.stringify(ctx.params)}${ctx.restored ? `:restored=${JSON.stringify(ctx.restored)}` : ''}`);
      ctx.onCleanup(() => log.push(`cleanup:${name}`));
      ctx.signal.addEventListener('abort', () => log.push(`abort:${name}`));
      ctx.render(`<${name}>`);
      return extra.mount?.(ctx);
    },
    unmount: () => log.push(`unmount:${name}`),
    snapshot: extra.snapshot,
    update: extra.update,
    onBack: extra.onBack,
  };
}

function setup({ hash = '', views = {}, guard, log = [] } = {}) {
  const win = fakeWindow(hash);
  const focus = { captured: [], restored: [], visits: [] };
  const table = [
    { name: 'home', path: '/home', load: async () => views.home ?? recordingView(log, 'home') },
    { name: 'movie', path: '/movie/:id', load: async () => views.movie ?? recordingView(log, 'movie') },
    { name: 'show', path: '/show/:id', load: async () => views.show ?? recordingView(log, 'show') },
    { name: 'connect', path: '/connect', phase: 'any', load: async () => recordingView(log, 'connect') },
  ];
  const rendered = [];
  let activeFocusKey = null;
  const router = createRouter({
    routes: table,
    win,
    renderer: { render: (tpl) => rendered.push(tpl), clear: () => rendered.push('<cleared>') },
    focus: {
      capture: () => {
        focus.captured.push(activeFocusKey);
        return activeFocusKey;
      },
      restore: (key) => {
        focus.restored.push(key);
        return true;
      },
      initial: () => focus.restored.push('<initial>'),
      beginVisit: () => focus.visits.push(log.length), // where in the log a visit began
    },
    guard,
    frame: (fn) => setTimeout(fn, 0),
  });
  return { win, log, router, focus, rendered, setFocus: (key) => { activeFocusKey = key; } };
}

test('every design route matches with params', () => {
  const cases = {
    '/home': ['home', {}], '/movies': ['movies', {}], '/shows': ['shows', {}], '/movie/42': ['movie', { id: '42' }],
    '/show/7': ['show', { id: '7' }], '/episode/9': ['episode', { id: '9' }], '/person/3': ['person', { id: '3' }],
    '/search': ['search', {}], '/list': ['mylist', {}], '/music': ['music', {}], '/music/albums': ['music-albums', {}],
    '/music/artists': ['music-artists', {}], '/album/9': ['album', { id: '9' }], '/artist/3': ['artist', { id: '3' }],
    '/now-playing': ['now-playing', {}], '/settings': ['settings', {}], '/profiles': ['profiles', {}], '/connect': ['connect', {}],
    '/welcome': ['welcome', {}],
  };
  for (const [path, [name, params]] of Object.entries(cases)) {
    const match = matchRoute(routes, path);
    assert.ok(match, `matches ${path}`);
    assert.equal(match.route.name, name, path);
    assert.deepEqual(match.params, params, path);
  }
  assert.equal(matchRoute(routes, '/movie'), null);
  assert.equal(matchRoute(routes, '/nope'), null);
  for (const route of routes) assert.equal(typeof route.load, 'function', `${route.name} has a lazy view`);
});

test('hash parsing, building and item links', () => {
  assert.deepEqual(parseHash('#/show/7?season=2'), { path: '/show/7', query: { season: '2' } });
  assert.deepEqual(parseHash(''), { path: '/', query: {} });
  assert.equal(buildPath('/search', { q: 'dune night', empty: '' }), '/search?q=dune+night');
  assert.ok(compilePath('/movie/:id').regex.test('/movie/42/'));
  assert.equal(hrefFor({ id: 4, type: 'episode' }), '#/episode/4');
  assert.equal(hrefFor({ id: 4, type: 'season', index: 2, parent: { id: 7 } }), '#/show/7?season=2');
  assert.equal(hrefFor({ id: 4, type: 'track', parent: { id: 9, type: 'album' } }), '#/album/9');
});

test('start() defaults to the fallback route and tags the entry', async () => {
  const { win, log, router } = setup();
  await router.start();
  assert.equal(win.location.hash, '#/home');
  assert.ok(win.history.state.key);
  assert.equal(win.history.state.idx, 0);
  assert.deepEqual(log, ['mount:home:{}']);
  assert.equal(router.current.name, 'home');
});

test('navigating away aborts, cleans up and unmounts the previous view', async () => {
  const { log, router } = setup({ hash: '#/home' });
  await router.start();
  await router.navigate('/movie/42');
  assert.deepEqual(log, ['mount:home:{}', 'abort:home', 'cleanup:home', 'unmount:home', 'mount:movie:{"id":"42"}']);
  assert.equal(router.current.params.id, '42');
});

test('back restores scroll, focus and the view snapshot; forward too', async () => {
  const views = {};
  const log = [];
  views.home = recordingView(log, 'home', { snapshot: () => ({ row: 'continue', scrollLeft: 780 }) });
  const env = setup({ hash: '#/home', views });
  const { win, router, focus } = env;
  await router.start();
  win.scrollY = 1234;
  env.setFocus('continue:17');
  await router.navigate('/movie/42');
  assert.equal(win.scrollY, 0, 'push scrolls to top');
  win.scrollY = 300;
  win.history.back();
  await settle();
  assert.equal(router.current.name, 'home');
  assert.equal(win.scrollY, 1234, 'scroll restored');
  assert.ok(focus.restored.includes('continue:17'), 'focus restored');
  assert.ok(log.some((line) => line.includes('restored={"row":"continue","scrollLeft":780}')), 'snapshot handed back');

  win.history.forward();
  await settle();
  assert.equal(router.current.name, 'movie');
  assert.equal(win.scrollY, 300, 'forward restores the movie page scroll too');
});

test('link clicks create tagged entries and popstate+hashchange pairs mount once', async () => {
  const { win, log, router } = setup({ hash: '#/home' });
  await router.start();
  win.clickLink('#/show/7');
  await settle();
  assert.equal(log.filter((line) => line.startsWith('mount:show')).length, 1);
  assert.equal(win.history.state.idx, 1);
  assert.ok(router.canGoBack);
});

test('same route with a new query updates in place when the view handles it', async () => {
  const log = [];
  const views = {
    show: recordingView(log, 'show', {
      update: (ctx) => {
        log.push(`update:${ctx.query.season}`);
        return true;
      },
    }),
  };
  const { router } = setup({ hash: '#/show/7', views });
  await router.start();
  await router.navigate('/show/7?season=2');
  assert.deepEqual(log, ['mount:show:{"id":"7"}', 'update:2']);
  await router.navigate('/show/8');
  assert.ok(log.includes('mount:show:{"id":"8"}'), 'different params remount');
});

test('a slow view load is dropped when another navigation wins', async () => {
  const log = [];
  let release;
  const slowMovie = recordingView(log, 'movie');
  const win = fakeWindow('#/home');
  const router = createRouter({
    routes: [
      { name: 'home', path: '/home', load: async () => recordingView(log, 'home') },
      { name: 'movie', path: '/movie/:id', load: () => new Promise((resolve) => { release = () => resolve(slowMovie); }) },
      { name: 'show', path: '/show/:id', load: async () => recordingView(log, 'show') },
    ],
    win,
  });
  await router.start();
  const slow = router.navigate('/movie/1');
  await router.navigate('/show/2');
  release();
  await slow;
  assert.ok(!log.some((line) => line.startsWith('mount:movie')), 'stale view never mounts');
  assert.equal(router.current.name, 'show');
});

test('guard redirects (phase gating) and unknown routes fall back', async () => {
  let phase = 'connect';
  const { win, router } = setup({ hash: '#/movie/4', guard: (to) => (phase !== 'app' && to.meta?.phase !== 'any' ? '/connect' : null) });
  await router.start();
  assert.equal(router.current.name, 'connect');
  assert.equal(win.location.hash, '#/connect');
  phase = 'app';
  await router.navigate('/nowhere');
  assert.equal(router.current.name, 'home');
});

test('handleBack lets the view consume Back, otherwise goes back or to the fallback', async () => {
  let consume = true;
  const log = [];
  const views = { movie: recordingView(log, 'movie', { onBack: () => consume }) };
  const { win, router } = setup({ hash: '#/movie/1', views });
  await router.start();
  assert.equal(router.handleBack(), true);
  assert.equal(router.current.name, 'movie', 'view consumed Back');
  consume = false;
  router.handleBack();
  await settle();
  assert.equal(router.current.name, 'home', 'no history → fallback');
  assert.equal(win.index, 0, 'fallback replaces instead of pushing');
});

test('a throwing mount reports through onError and leaves the router usable', async () => {
  const errors = [];
  const win = fakeWindow('#/home');
  const router = createRouter({
    routes: [
      { name: 'home', path: '/home', load: async () => ({ mount: () => { throw new Error('boom'); } }) },
      { name: 'show', path: '/show/:id', load: async () => ({ mount() {} }) },
    ],
    win,
    onError: (error) => errors.push(error.message),
  });
  await router.start();
  assert.deepEqual(errors, ['boom']);
  await router.navigate('/show/1');
  assert.equal(router.current.name, 'show');
});

test('every mount begins a new visit (zone memory) after the root is attached and before the view mounts', async () => {
  const log = [];
  const views = {
    home: recordingView(log, 'home'),
    movie: recordingView(log, 'movie', { update: () => true }),
  };
  const env = setup({ hash: '#/home', views, log });
  const { win, router, focus } = env;
  // Each mount line must sit exactly where a visit began (the visit was recorded just before view.mount logged).
  const mountsAtVisits = () => focus.visits.map((at) => log[at]?.split(':').slice(0, 2).join(':'));
  await router.start();
  await router.navigate('/movie/42');
  await router.navigate('/movie/42', { query: { tab: 'cast' } }); // same view, new query: handled in place, no new visit
  win.history.back(); // back to /movie/42: in place too
  await settle();
  win.history.back(); // back to Home: a remount (restore re-seeds memory after it)
  await settle();
  await router.reload(); // a profile switch remounts: a new visit
  assert.deepEqual(mountsAtVisits(), ['mount:home', 'mount:movie', 'mount:home', 'mount:home']);
  assert.equal(log.filter((line) => line.startsWith('mount:')).length, focus.visits.length, 'one visit per mount, none per in-place update');
});

test('skeletonResource: the resource a skeleton-first page waits on — titles and episodes /items, a person /people', () => {
  assert.equal(skeletonResource('/movie/12'), '/items/12');
  assert.equal(skeletonResource('/show/23'), '/items/23');
  assert.equal(skeletonResource('/show/23?season=1&episode=26'), '/items/23');
  assert.equal(skeletonResource('/album/4'), '/items/4');
  assert.equal(skeletonResource('/artist/5'), '/items/5');
  assert.equal(skeletonResource('/episode/26'), '/items/26', 'episode.js reads the episode item, then replaces to its show');
  assert.equal(skeletonResource('/person/7'), '/people/7', 'person.js reads /people/<id>');
  for (const other of ['/home', '/movies', '/search', '/person/0', '/person/x', '/moviex/1', '/movie/', null, undefined]) {
    assert.equal(skeletonResource(other), null, String(other));
  }
  // Every route that uses it exists in the table.
  for (const name of ['movie', 'show', 'album', 'artist', 'episode', 'person']) assert.ok(routes.some((route) => route.name === name), name);
});

// entryTarget. The behavioural control is the Electron case in tests/player-signout-electron.test.mjs, the case where the in-app
// Add profile form is open with a user name typed and the Parent's access is renewed silently meanwhile: the form stays with what
// was typed (a renewal's refresh must not move the in-app connect form to Home).
test('entryTarget — from connect or the picker the app goes Home only when the user ENTERS it (a phase change or another profile), never on a commit of the profile already in use (a renewal\'s refresh); a guarded deep link wins; no route yet → Home', () => {
  const { entryTarget } = routesModule;
  assert.equal(entryTarget({ from: 'connect', entered: false }), null, 'a renewal\'s refresh on the in-app connect form: stays (never Home)');
  assert.equal(entryTarget({ from: 'profiles', entered: false }), null, 'the in-app picker stays');
  assert.equal(entryTarget({ from: 'connect', entered: true }), '/home', 'signed in / connected into the app: Home');
  assert.equal(entryTarget({ from: 'profiles', entered: true }), '/home', 'a profile chosen: Home');
  assert.equal(entryTarget({ from: undefined, entered: false }), '/home', 'no route yet (the boot)');
  assert.equal(entryTarget({ from: 'detail', entered: true }), null, 'already in the app (a page): stays');
  assert.equal(entryTarget({ from: 'connect', entered: false, intendedPath: '/item/5' }), '/item/5', 'a guarded deep link wins');
});
