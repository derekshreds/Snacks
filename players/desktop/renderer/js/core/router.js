// Hash router with view lifecycle, history-entry keys and per-entry scroll/focus/state restore.
// DOM-free: the DOM pieces (rendering, roots, focus) are injected adapters, so it runs in node tests.
//
// View module contract (default export):
//   {
//     title?: string | (ctx) => string,
//     mount(ctx)            → void | Promise   render with ctx.render(html`…`); await data before resolving
//                                              so scroll restoration lands on real content
//     update?(ctx)          → boolean          same route + same params, new query (e.g. ?season=2):
//                                              return true to handle in place (no remount, scroll kept)
//     unmount?(ctx)
//     snapshot?(ctx)        → any              saved with the history entry; returned as ctx.restored on back
//     onBack?(ctx)          → boolean          Back key on this view; true = handled
//     onKey?(event, ctx)    → boolean          keys the view wants before spatial navigation
//   }
// ctx: { route, params, query, props, root, signal, restored, render(tpl), onCleanup(fn),
//        subscribe(source, fn), listen(target, type, fn, opts), setTitle(text), setTopbar(mode),
//        navigate(path, opts), back() }

import { createEmitter } from './emitter.js';

// ---- Pure helpers -----------------------------------------------------------------

export function compilePath(pattern) {
  const keys = [];
  const source = pattern
    .split('/')
    .filter(Boolean)
    .map((segment) => {
      if (segment.startsWith(':')) {
        keys.push(segment.slice(1));
        return '/([^/]+)';
      }
      return '/' + segment.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    })
    .join('');
  return { regex: new RegExp(`^${source || '/'}/?$`), keys };
}

/** "#/show/7?season=2" → { path: "/show/7", query: { season: "2" } } */
export function parseHash(hash) {
  const raw = String(hash || '').replace(/^#/, '');
  const [pathPart, search = ''] = raw.split('?');
  let path = pathPart || '/';
  if (!path.startsWith('/')) path = '/' + path;
  const query = Object.fromEntries(new URLSearchParams(search));
  return { path, query };
}

/** buildPath("/search", { q: "dune" }) → "/search?q=dune" (empty values dropped). */
export function buildPath(path, query) {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(query ?? {})) {
    if (value === null || value === undefined || value === '') continue;
    params.set(key, String(value));
  }
  const qs = params.toString();
  return qs ? `${path}?${qs}` : path;
}

export function matchRoute(routes, path) {
  for (const route of routes) {
    route.compiled ??= compilePath(route.path);
    const match = route.compiled.regex.exec(path);
    if (!match) continue;
    const params = {};
    route.compiled.keys.forEach((key, index) => {
      try {
        params[key] = decodeURIComponent(match[index + 1]);
      } catch {
        params[key] = match[index + 1];
      }
    });
    return { route, params };
  }
  return null;
}

function sameParams(a, b) {
  const keys = new Set([...Object.keys(a), ...Object.keys(b)]);
  for (const key of keys) if (a[key] !== b[key]) return false;
  return true;
}

// ---- Router -----------------------------------------------------------------------

/**
 * createRouter(options)
 *   routes          [{ name, path, load: () => import(...), props?, chrome?, topbar?, tab?, phase? }]
 *   win             window-like { location, history, addEventListener, removeEventListener, scrollTo, scrollY }
 *   fallback        path used for unknown routes and Back with no history ('/home')
 *   renderer        { render(template, root), clear(root) }
 *   createRoot()    → element the view renders into
 *   attachRoot(root)  swaps it into the outlet
 *   focus           { capture(root) → key|null, restore(key, root) → bool, initial(root, route), beginVisit?(root) }
 *                   beginVisit runs on every mount, after attachRoot and before view.mount (a new visit: zone memory
 *                   is the history entry's; restore re-seeds it on back/forward)
 *   guard(to)       → redirect path | null (phase gating: connect/profiles before the app)
 *   onRouteChange(to, view, ctx)  chrome/topbar/title updates
 *   onError(error, ctx)           renders a failed mount
 *   frame(fn)       requestAnimationFrame-like, used to retry scroll restoration
 *   swap(run, info) wraps the view swap (teardown → mount → scroll/focus restore); info is
 *                   { to, from, direction, focusKey }. main.js runs it inside a View Transition when
 *                   that can be instant. Must call run() exactly once and return its promise.
 */
export function createRouter({
  routes,
  win = globalThis.window,
  fallback = '/home',
  renderer = { render() {}, clear() {} },
  createRoot = () => ({}),
  attachRoot = () => {},
  focus = { capture: () => null, restore: () => false, initial: () => {} },
  guard = () => null,
  onRouteChange = () => {},
  onError = () => {},
  frame = (fn) => setTimeout(fn, 16),
  swap = (run) => run(),
} = {}) {
  const events = createEmitter();
  const snapshots = new Map(); // entry key → { scrollY, focus, focusKey, state }
  const loadedViews = new Map();
  let current = null;
  let lastHandled = null; // { key, hash } of the newest transition (dedupes popstate + hashchange)
  let navToken = 0;
  let keySeq = 0;
  let started = false;

  const newKey = () => `e${Date.now().toString(36)}${(keySeq++).toString(36)}`;
  const historyState = () => win.history.state ?? {};

  // ---- History plumbing ----

  function onLocationChange() {
    const state = historyState();
    const hash = win.location.hash || '';
    if (lastHandled && state.key && state.key === lastHandled.key && hash === lastHandled.hash) return; // popstate+hashchange pair
    let { key, idx } = state;
    let direction;
    if (!key) {
      // New entry created by a link click or location.hash assignment: tag it.
      key = newKey();
      idx = (lastHandled?.idx ?? 0) + 1;
      win.history.replaceState({ ...state, key, idx }, '', hash);
      direction = 'push';
    } else {
      direction = lastHandled && idx < lastHandled.idx ? 'back' : 'forward';
    }
    transition({ hash, key, idx, direction });
  }

  function navigate(path, { replace = false, query } = {}) {
    const target = query ? buildPath(path, query) : path;
    const hash = '#' + target;
    if (!replace && current && hash === current.hash) return Promise.resolve();
    const key = newKey();
    const idx = replace ? current?.idx ?? 0 : (current?.idx ?? -1) + 1;
    if (replace) {
      if (current) snapshots.delete(current.entryKey);
      win.history.replaceState({ key, idx }, '', hash);
    } else {
      win.history.pushState({ key, idx }, '', hash);
    }
    return transition({ hash, key, idx, direction: replace ? 'replace' : 'push' });
  }

  function back() {
    if (current && current.idx > 0) {
      win.history.back();
      return;
    }
    navigate(fallback, { replace: true });
  }

  // ---- Lifecycle ----

  function saveSnapshot(entry) {
    let state = null;
    try {
      state = entry.view.snapshot?.(entry.ctx) ?? null;
    } catch {
      state = null;
    }
    const focusState = focus.capture(entry.root);
    snapshots.set(entry.entryKey, {
      scrollY: win.scrollY ?? 0,
      focus: focusState,
      focusKey: typeof focusState === 'string' ? focusState : focusState?.currentKey ?? null,
      state,
    });
    // Bound memory: keep the most recent 60 entries.
    if (snapshots.size > 60) snapshots.delete(snapshots.keys().next().value);
  }

  function teardown(entry) {
    entry.controller.abort();
    for (const fn of entry.cleanups.splice(0).reverse()) {
      try {
        fn();
      } catch (error) {
        if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
      }
    }
    try {
      entry.view.unmount?.(entry.ctx);
    } catch (error) {
      if (typeof globalThis.reportError === 'function') globalThis.reportError(error);
    }
    renderer.clear(entry.root);
  }

  async function loadView(route) {
    if (loadedViews.has(route)) return loadedViews.get(route);
    const module = await route.load();
    const view = module?.default ?? module;
    loadedViews.set(route, view);
    return view;
  }

  function restoreScroll(target) {
    let attempts = 0;
    const apply = () => {
      win.scrollTo(0, target);
      attempts += 1;
      // Content (sparse grids, images in aspect boxes) may still be laying out: retry a few frames.
      if (attempts < 12 && Math.abs((win.scrollY ?? target) - target) > 2) frame(apply);
    };
    apply();
  }

  function buildCtx(to, route, root, controller, cleanups, restored) {
    const ctx = {
      route: to,
      params: to.params,
      query: to.query,
      props: route.props ?? {},
      root,
      signal: controller.signal,
      restored,
      render(template) {
        if (!controller.signal.aborted) renderer.render(template, root);
      },
      onCleanup(fn) {
        cleanups.push(fn);
      },
      subscribe(source, fn) {
        const off = source.subscribe(fn);
        cleanups.push(off);
        return off;
      },
      listen(target, type, fn, options = {}) {
        target.addEventListener(type, fn, { ...options, signal: controller.signal });
      },
      setTitle(text) {
        events.emit('title', text);
      },
      setTopbar(mode) {
        events.emit('topbar', mode);
      },
      navigate,
      back,
    };
    return ctx;
  }

  async function transition({ hash, key, idx, direction }) {
    const token = ++navToken;
    lastHandled = { key, hash, idx };
    const { path, query } = parseHash(hash);
    const match = matchRoute(routes, path);
    const to = {
      name: match?.route.name ?? null,
      path,
      query,
      params: match?.params ?? {},
      hash,
      key,
      idx,
      direction,
      meta: match?.route ?? null,
    };

    const redirect = guard(to);
    if (redirect && redirect !== path) return navigate(redirect, { replace: true });
    if (!match) return navigate(fallback, { replace: true });

    // Same view and params, different query: let the view update in place.
    if (current && current.route.name === to.name && sameParams(current.route.params, to.params) && current.view.update) {
      const previous = current.route;
      current.ctx.route = to;
      current.ctx.query = to.query;
      let handled = false;
      try {
        handled = current.view.update(current.ctx) === true;
      } catch (error) {
        onError(error, current.ctx);
        handled = true;
      }
      if (handled) {
        Object.assign(current, { route: to, entryKey: key, idx, hash });
        events.emit('change', { to, from: previous });
        return;
      }
      // Not handled: restore and fall through to a remount.
      current.ctx.route = previous;
      current.ctx.query = previous.query;
    }

    const from = current?.route ?? null;
    const restoring = direction === 'back' || direction === 'forward';
    const snapshot = restoring ? snapshots.get(key) ?? null : null;
    return swap(() => mountRoute({ to, from, match, token, snapshot }), { to, from, direction, focusKey: snapshot?.focusKey ?? null });
  }

  async function mountRoute({ to, from, match, token, snapshot }) {
    if (token !== navToken) return;
    if (current) {
      saveSnapshot(current);
      teardown(current);
      current = null;
    }

    let view;
    try {
      view = await loadView(match.route);
    } catch (error) {
      if (token !== navToken) return;
      view = { mount: () => { throw error; } };
    }
    if (token !== navToken) return;

    const root = createRoot(to);
    const controller = new AbortController();
    const cleanups = [];
    const ctx = buildCtx(to, match.route, root, controller, cleanups, snapshot?.state ?? null);
    current = { route: to, entryKey: to.key, idx: to.idx, hash: to.hash, view, ctx, controller, cleanups, root };

    attachRoot(root);
    // Every mount is a new visit: zone memory from the last one goes (Back re-seeds it from the snapshot after mount).
    // Before view.mount, which may already remember (Home's landing).
    focus.beginVisit?.(root);
    onRouteChange(to, view, ctx);
    events.emit('change', { to, from });

    try {
      await view.mount?.(ctx);
    } catch (error) {
      if (controller.signal.aborted || error?.name === 'AbortError') return;
      onError(error, ctx);
    }
    if (token !== navToken || controller.signal.aborted) return;

    if (snapshot) {
      restoreScroll(snapshot.scrollY);
      if (!(snapshot.focus ?? snapshot.focusKey) || !focus.restore(snapshot.focus ?? snapshot.focusKey, root)) focus.initial(root, to);
    } else {
      win.scrollTo(0, 0);
      focus.initial(root, to);
    }
    events.emit('ready', { to });
  }

  return {
    start() {
      if (started) return;
      started = true;
      win.addEventListener('popstate', onLocationChange);
      win.addEventListener('hashchange', onLocationChange);
      const state = historyState();
      let hash = win.location.hash || '';
      if (!hash || hash === '#' || hash === '#/') hash = '#' + fallback;
      const key = state.key ?? newKey();
      const idx = state.idx ?? 0;
      win.history.replaceState({ ...state, key, idx }, '', hash);
      return transition({ hash, key, idx, direction: 'load' });
    },
    stop() {
      win.removeEventListener('popstate', onLocationChange);
      win.removeEventListener('hashchange', onLocationChange);
      if (current) teardown(current);
      current = null;
      started = false;
    },
    navigate,
    back,
    /** Remounts the current route (e.g. after a profile switch). */
    reload() {
      if (!current) return Promise.resolve();
      const { hash, entryKey, idx } = current;
      teardown(current);
      current = null;
      return transition({ hash, key: entryKey, idx, direction: 'replace' });
    },
    /** Routes the Back key: the view may handle it (e.g. Home scrolls to top), otherwise history back. */
    handleBack() {
      if (current?.view.onBack?.(current.ctx) === true) return true;
      back();
      return true;
    },
    /** Gives the current view first refusal on a key (see keys.js view layer). */
    handleKey(event) {
      return current?.view.onKey?.(event, current.ctx) === true;
    },
    get current() {
      return current?.route ?? null;
    },
    get canGoBack() {
      return Boolean(current && current.idx > 0);
    },
    on: events.on,
    /** For tests. */
    _snapshots: snapshots,
  };
}
