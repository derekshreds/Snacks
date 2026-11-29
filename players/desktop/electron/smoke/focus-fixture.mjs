// Focus-engine fixture for tests/focus-engine-electron.test.mjs. Test-only (SNACKS_PLAYER_SMOKE=1,
// unpackaged builds; electron/smoke is never packaged). It runs the app's own focus engine (core/focus.js), key router and
// move scheduler (core/keys.js) and hash router (core/router.js) in real Electron over static fixture views — real layout,
// real trusted key events, the engine's MutationObserver — with no server. The wiring is the app's own: core/focus-wiring.js
// builds keys.configure's focus env, the router's focus adapter and the swap for main.js and for this fixture alike;
// only the views, the restore / initial callbacks, the TV flag and the base layer are the fixture's.
//
//   const fx = await window.smoke.focusFixture();   // mounts once; the views are #/a, #/b and #/hold
//   fx.state()  fx.focusKey('one:3')  fx.toggle('letter:C', 'skip', true)  fx.openLayer()  fx.rerender('row:two')
//   fx.sampler.start() … fx.sampler.peek() … fx.sampler.stop()   // per-frame: two lit, nothing lit, focus on <body>

import { installFocusEngine, focusFirst, focusElement, restoreFocusState } from '/js/core/focus.js';
import { keysFocusEnv, routerFocus, swapWithFocus } from '/js/core/focus-wiring.js';
import { keys, PRIORITY } from '/js/core/keys.js';
import { createRouter } from '/js/core/router.js';

const STYLE = `
  body { margin: 0; font: 14px system-ui, sans-serif; }
  #status, #video, #lit { display: none; }
  #app { position: relative; padding: 24px; }
  #view:focus { outline: none; }
  .fx-row { display: flex; gap: 20px; margin: 0 0 40px; }
  .fx-row > * { flex: none; width: 150px; height: 84px; display: grid; place-items: center; background: #ddd; border: 0; color: #000; text-decoration: none; }
  .fx-hold { gap: 4px; }
  .fx-hold > * { width: 14px; height: 40px; padding: 0; }
  .fx-col { position: absolute; right: 24px; top: 24px; display: flex; flex-direction: column; gap: 8px; }
  .fx-col > button { width: 48px; height: 32px; }
  .fx-spacer { height: 1600px; }
  [data-current] { background: #333; color: #fff; }
  .fx-dialog { position: fixed; left: 400px; top: 300px; display: flex; gap: 12px; padding: 16px; background: #eee; }
  .fx-dialog > button { width: 120px; height: 48px; }
`;

const LETTERS = 'ABCDEFGH'.split('');
const buttons = (prefix, count, start = 0) => Array.from({ length: count }, (_, i) => `<button type="button" data-focus-key="${prefix}:${start + i}">${prefix} ${start + i}</button>`).join('');

// Rows of links keep one Tab stop that follows the item focused last (a roving tabindex, as components/rail.js does).
const links = (prefix, count) => Array.from({ length: count }, (_, i) => `<a href="#/a" tabindex="${i === 0 ? 0 : -1}" data-focus-key="${prefix}:${i}">${prefix} ${i}</a>`).join('');

const VIEWS = {
  a: `
    <div class="fx-row" data-focus-zone="row" data-focus-zone-key="row:top">${buttons('top', 4)}</div>
    <div class="fx-row" data-focus-zone="row" data-focus-zone-key="row:one" data-focus-collection data-fx-roving>${links('one', 7)}</div>
    <div class="fx-row" data-focus-zone="row" data-focus-zone-key="row:two">${buttons('two', 6)}</div>
    <div class="fx-col" data-focus-zone="column" data-focus-zone-key="col:letters">${LETTERS.map((letter) => `<button type="button" tabindex="0" aria-disabled="false" data-focus-key="letter:${letter}">${letter}</button>`).join('')}</div>
    <div class="fx-spacer"></div>
    <div class="fx-row" data-focus-zone="row" data-focus-zone-key="row:bottom">${buttons('bottom', 4)}</div>`,
  b: `<div class="fx-row" data-focus-zone="row" data-focus-zone-key="row:b">${buttons('b', 3)}</div>`,
  hold: `<div class="fx-row fx-hold" data-focus-zone="row" data-focus-zone-key="row:hold">${buttons('hold', 60)}</div>`,
};

const view = (name) => ({
  title: name,
  mount(ctx) {
    ctx.root.innerHTML = VIEWS[name];
  },
});

const keyOf = (element) => element?.closest?.('[data-focus-key]')?.dataset.focusKey ?? null;

let fixture = null;

export function focusFixture() {
  fixture ??= mount();
  return fixture;
}

function mount() {
  const style = document.createElement('style');
  style.textContent = STYLE;
  document.head.append(style);
  // The engine observes #app and every body > .layer (main.js renders #app; index.html holds the layers).
  const app = document.createElement('div');
  app.id = 'app';
  app.innerHTML = '<main class="view-outlet" id="view" tabindex="-1"></main>';
  const layer = document.createElement('div');
  layer.className = 'layer';
  layer.id = 'fx-layer';
  document.body.append(app, layer);
  const outlet = app.querySelector('#view');
  const root = document.documentElement;

  const router = createRouter({
    routes: [
      { name: 'a', path: '/a', load: async () => ({ default: view('a') }) },
      { name: 'b', path: '/b', load: async () => ({ default: view('b') }) },
      { name: 'hold', path: '/hold', load: async () => ({ default: view('hold') }) },
    ],
    fallback: '/a',
    renderer: { render() {}, clear: (element) => element.replaceChildren() },
    createRoot: (to) => {
      const element = document.createElement('div');
      element.className = 'view';
      element.dataset.route = to.name ?? '';
      return element;
    },
    attachRoot: (element) => outlet.replaceChildren(element),
    // The app's adapter (capture per entry, a new visit on every mount) with the fixture's restore and initial focus.
    focus: routerFocus({
      restore: (state, scope) => restoreFocusState(state, scope),
      initial: (scope) => {
        if (!focusFirst(scope)) outlet.focus({ preventScroll: true });
      },
    }),
    frame: (fn) => requestAnimationFrame(fn),
    // The app's swap: focus waits on the outlet (never <body>) while the views change.
    swap: (run) => swapWithFocus(outlet, run),
  });

  keys.configure({
    ...keysFocusEnv(),
    isTvMode: () => root.hasAttribute('data-tv'),
    isFullscreen: () => false,
    exitFullscreen: () => {},
    media: { handleKey: () => false },
    openSearch: () => {},
    openKeyboard: () => {},
  });
  keys.install(window);
  keys.pushLayer({
    name: 'view', priority: PRIORITY.VIEW, element: app, modal: false, restoreFocus: false,
    onKey: (event) => router.handleKey(event),
    onBack: () => router.handleBack(),
  });
  installFocusEngine({ win: window });

  // The roving Tab stop of row:one follows its focused item.
  app.addEventListener('focusin', (event) => {
    const row = event.target.closest?.('[data-fx-roving]');
    if (!row) return;
    for (const item of row.querySelectorAll('a')) {
      const value = item === event.target ? '0' : '-1';
      if (item.getAttribute('tabindex') !== value) item.setAttribute('tabindex', value);
    }
  });

  let dialog = null;
  const sampler = createSampler();
  const ready = router.start();
  // Resolves once the router has mounted the next route and placed focus (its 'ready' event), after `act` navigates.
  const arrival = (act) => new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      off();
      reject(new Error(`no route arrived in 5 s (at ${location.hash})`));
    }, 5000);
    const off = router.on('ready', ({ to }) => {
      off();
      clearTimeout(timer);
      requestAnimationFrame(() => resolve(to.hash));
    });
    act();
  });

  const element = (key) => document.querySelector(`[data-focus-key="${CSS.escape(key)}"]`);
  const fx = {
    ready: () => ready.then(() => true),
    /** A new history entry (a link, a top-bar tab): a fresh visit. */
    go: (hash) => (location.hash === hash ? Promise.reject(new Error(`already at ${hash}: go elsewhere first`)) : arrival(() => { location.hash = hash; })),
    /** Back (history): the route snapshot restores scroll, focus and zone memory. */
    back: () => arrival(() => history.back()),
    /** Where focus and the highlight are. */
    state() {
      const active = document.activeElement;
      const lit = [...document.querySelectorAll('[data-current]')];
      const box = (el) => {
        if (!el) return null;
        const r = el.getBoundingClientRect();
        return { top: Math.round(r.top), bottom: Math.round(r.bottom), left: Math.round(r.left), right: Math.round(r.right), onScreen: r.top >= 0 && r.bottom <= innerHeight && r.left >= 0 && r.right <= innerWidth };
      };
      return {
        hash: location.hash, input: root.dataset.input ?? null, scrollY: Math.round(scrollY),
        active: active === document.body ? 'BODY' : (keyOf(active) ?? active?.id ?? active?.tagName ?? null),
        lit: lit.map(keyOf), litBox: box(lit[0]), activeIsLit: lit.length === 1 && lit[0] === active,
        tabStops: [...document.querySelectorAll('[data-fx-roving] a')].filter((a) => a.tabIndex >= 0).map(keyOf),
      };
    },
    /** Focus an item through the engine as a key move would (keyboard modality: it becomes current). */
    focusKey(key) {
      return focusElement(element(key), { source: 'key' });
    },
    /** In place, as a component re-render would: 'skip' (as alphabet-rail.js does), 'disabled' or 'hidden'. */
    toggle(key, kind, on) {
      const target = element(key);
      if (kind === 'skip') {
        target.setAttribute('tabindex', on ? '-1' : '0');
        target.setAttribute('aria-disabled', on ? 'true' : 'false');
        target.toggleAttribute('data-focus-skip', on);
      } else if (kind === 'disabled') {
        target.disabled = on;
      } else if (kind === 'hidden') {
        target.hidden = on;
      }
      return true;
    },
    /** Replaces a row's items with new elements (same keys, or new keys: `rekey`), as a keyed re-render does. */
    rerender(zoneKey, { rekey = false } = {}) {
      const zone = document.querySelector(`[data-focus-zone-key="${CSS.escape(zoneKey)}"]`);
      const [prefix] = zoneKey.split(':').slice(-1);
      zone.innerHTML = buttons(prefix, zone.children.length, rekey ? 10 : 0);
      return zone.children.length;
    },
    /** A modal dialog layer opened from the focused item (keys.pushLayer); Escape closes it through onBack. */
    openLayer() {
      layer.innerHTML = '<div class="fx-dialog" role="dialog"><button type="button" data-focus-key="dialog:ok">OK</button><button type="button" data-focus-key="dialog:cancel">Cancel</button></div>';
      dialog = keys.pushLayer({
        name: 'fx-dialog', priority: PRIORITY.DIALOG, element: layer, modal: true,
        onBack: () => {
          fx.closeLayer();
          return true;
        },
      });
      return focusElement(element('dialog:ok'), { source: 'key' }) && { opener: dialog.opener ? { focusKey: dialog.opener.focusKey, zoneKey: dialog.opener.zoneKey, index: dialog.opener.index } : null };
    },
    closeLayer() {
      const handle = dialog;
      dialog = null;
      layer.replaceChildren();
      handle?.pop();
      return true;
    },
    sampler,
  };
  window.fx = fx;
  return fx;
}

/** Per-frame record: frames with two or more lit, with nothing lit, with focus on <body>. */
function createSampler() {
  let run = null;
  return {
    start() {
      const record = { frames: 0, twoLit: 0, unlit: 0, body: 0 };
      run = record;
      const tick = () => {
        if (run !== record) return;
        record.frames += 1;
        const lit = document.querySelectorAll('[data-current]').length;
        if (lit > 1) record.twoLit += 1;
        if (lit === 0) record.unlit += 1;
        const active = document.activeElement;
        if (!active || active === document.body) record.body += 1;
        requestAnimationFrame(tick);
      };
      requestAnimationFrame(tick);
      return true;
    },
    /** The running tally so far (subtract two peeks for one step's frames). */
    peek() {
      return run ? { ...run } : null;
    },
    stop() {
      const record = run;
      run = null;
      return record;
    },
  };
}
