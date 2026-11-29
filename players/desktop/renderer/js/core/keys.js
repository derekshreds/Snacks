// Single key dispatcher and layer arbitration. DOM-light (all DOM access is injected), so the
// arbitration is unit-tested in node.
//
// Layers stack by priority: TOAST (600, a notice's action while it holds focus: toasts sit above everything) >
// MODAL (500, credential prompts over everything else, incl. the player) > PLAYER (400) > DIALOG (300) >
// SEARCH (200) > VIEW (100).
// Only the topmost layer receives keys (layers are modal); lower layers' elements are made inert.
// Views and components never add global keydown handlers — they push a layer or implement
// view.onKey / view.onBack (router), or handle keys on their own focused element and call
// event.preventDefault() (we skip events that are already defaultPrevented).
//
// Order for one keydown:
//   1. already defaultPrevented → ignore (a focused widget handled it)
//   2. media keys → media.handleKey (bypass layers; the active engine decides)
//   3. Back while fullscreen → top layer's onBackInFullscreen() may consume it (e.g. close a
//      player menu), otherwise ONLY exit fullscreen
//   4. top layer onKey(event, info) → true = handled
//   5. defaults within the top layer: Back → layer.onBack(); arrows → spatial navigation scoped to
//      the layer element, through the move scheduler (one move per frame, repeat caps, key-up discards
//      the pending move) and always preventDefault'ed (the page never scrolls on an arrow); Enter/Space
//      on a caret the pointer left hidden → reveal it, and activate it too when it is on screen (only an
//      out-of-sight caret is revealed instead of activated); '/' and ⌘K/Ctrl+K → search
//      (view layer only); Enter on a text field in TV mode → on-screen keyboard; Tab past either end of the tab
//      order → the other end, in this task (env.wrapTab; every other Tab is the browser's)
//   6. TV: OK activates on key-up (tvOS), for every control; a long press (550 ms) on [data-context]
//      dispatches 'snacks-context' (the context menu) instead
//   7. The menu key (ContextMenu), Shift+F10 and Control+Enter (⌃Return: a Mac keyboard has neither of the others
//      without fn; Control-click is its right-click) on an item inside [data-context] dispatch the same
//      'snacks-context' on every platform (macOS and synthetic keyboards send no contextmenu event; where the
//      platform does send one right after, it is swallowed so the menu opens once)
// Before any of it: Enter/Space auto-repeat never activates anything, and a key armed by
// armUntilKeyup()/armHeld() (a layer opened by a held key) is ignored until its key-up. After a route change
// that an Enter/Space started (noteRouteChange / noteViewReady, from main.js), Enter/Space activate nothing until the
// new view has painted + 350 ms and the opening key is up + 200 ms (otherwise a fast second Enter on a hovered card
// opened the title and also played it, through the new page's autofocused Play).

import { createMoveScheduler, CAPS } from './move-scheduler.js';

export const PRIORITY = Object.freeze({ VIEW: 100, SEARCH: 200, DIALOG: 300, PLAYER: 400, MODAL: 500, TOAST: 600 });

const MEDIA_KEYS = new Set([
  'MediaPlayPause', 'MediaPlay', 'MediaPause', 'MediaStop', 'MediaTrackNext', 'MediaTrackPrevious',
  'MediaFastForward', 'MediaRewind', 'PlayPause',
]);
const BACK_KEYS = new Set(['Escape', 'BrowserBack', 'GoBack', 'Back', 'SoftLeft']);
const ARROWS = { ArrowUp: 'up', ArrowDown: 'down', ArrowLeft: 'left', ArrowRight: 'right' };
const LONG_PRESS_MS = 550;
const KEY_MENU_ECHO_MS = 600; // a native contextmenu this soon after the menu key is that key's echo
const ACTIVATION_ROUTE_MS = 600; // a route change this soon after an Enter/Space activation was made by it
const GUARD_AFTER_PAINT_MS = 350; // no press can be a reaction to a page this soon after it appears
const GUARD_AFTER_KEYUP_MS = 200;
const GUARD_MAX_MS = 1500; // a guard never outlives this (a view that never reports ready)
const ACTIVATION_KEYS = new Set(['Enter', ' ']);

/** True when the target is a text-entry control (keys belong to it). */
export function isEditable(target) {
  if (!target || typeof target !== 'object') return false;
  if (target.isContentEditable) return true;
  const tag = String(target.tagName || '').toUpperCase();
  if (tag === 'TEXTAREA' || tag === 'SELECT') return true;
  if (tag !== 'INPUT') return false;
  const type = String(target.type || 'text').toLowerCase();
  return !['button', 'checkbox', 'radio', 'range', 'submit', 'reset', 'color', 'file', 'image'].includes(type);
}

/** Normalizes a keydown into a logical key name (Back, arrows, media keys pass through). */
export function logicalKey(event, editing) {
  if (BACK_KEYS.has(event.key)) return 'Back';
  if (event.key === 'Backspace' && !editing) return 'Back';
  return event.key;
}

/**
 * createKeyRouter(env)
 *   env.isTvMode()            → boolean
 *   env.isFullscreen()        → boolean
 *   env.exitFullscreen()
 *   env.media                 → { handleKey(key) → boolean }
 *   env.moveFocus(dir, scope, info) → boolean    (focus.js; info.repeat = a held key's auto-repeat move)
 *   env.openSearch()
 *   env.openKeyboard(input)               (TV on-screen keyboard)
 *   env.activeElement()       → element | null
 *   env.now()                 → ms
 *   env.frame(fn)             requestAnimationFrame-like (the move scheduler's frame clock)
 *   env.moveCap(direction)    → [early, late] moves/s for a held arrow (focus.js moveCap)
 *   env.revealCaret(key)      → true when Enter/Space only revealed a hidden caret (consumed); false lets it activate
 *   env.wrapTab(backward)     → true when Tab / Shift+Tab past an end of the tab order moved focus to the other end
 *   env.isActivatable(target) → true for controls OK activates on key-up in TV mode
 *   env.setTimer / clearTimer
 *   Focus return when a layer pops (focus.js through main.js; the defaults keep plain element.focus()):
 *   env.describeFocus(element) → { element, focusKey, zoneKey, index }   the opener, recorded at push
 *   env.findFocusable(key, scope) → element | null                      a focus key re-queried in the layer below
 *   env.focusZoneIndex(zoneKey, index, scope) → boolean                 the item now at the opener's place in its zone
 *   env.focusElement(element, { source, reveal }) → boolean
 *   env.focusFirst(scope) → boolean                                     the view's first item (the last resort)
 */
export function createKeyRouter(initialEnv = {}) {
  const defaults = {
    isTvMode: () => false,
    isFullscreen: () => false,
    exitFullscreen: () => {},
    media: { handleKey: () => false },
    moveFocus: () => false,
    openSearch: () => {},
    openKeyboard: () => {},
    activeElement: () => null,
    now: () => globalThis.performance?.now?.() ?? Date.now(),
    frame: (fn) => (globalThis.requestAnimationFrame ? globalThis.requestAnimationFrame(fn) : setTimeout(fn, 16)),
    moveCap: () => CAPS.row,
    revealCaret: () => false,
    wrapTab: () => false,
    isActivatable: (target) => Boolean(target?.closest?.('[data-context]')),
    setTimer: (fn, ms) => setTimeout(fn, ms),
    clearTimer: (id) => clearTimeout(id),
    onLayersChanged: () => {},
    describeFocus: (element) => ({ element: element ?? null, focusKey: null, zoneKey: null, index: -1 }),
    findFocusable: () => null,
    focusZoneIndex: () => false,
    focusElement: (element) => {
      element.focus({ preventScroll: true });
      return true;
    },
    focusFirst: () => false,
  };
  // Mutable so the app can wire late-bound pieces (search, keyboard, fullscreen) after boot.
  const env = { ...defaults, ...initialEnv };
  const isTvMode = () => env.isTvMode();
  const isFullscreen = () => env.isFullscreen();
  const exitFullscreen = () => env.exitFullscreen();
  // `info` carries the scheduler's { repeat, t }: a held key's moves run on the repeat springs and the lead
  // (focus.js / track.js). Dropping it here made holds use single-press motion.
  const moveFocus = (dir, scope, info) => env.moveFocus(dir, scope, info);
  const openSearch = () => env.openSearch();
  const openKeyboard = (input) => env.openKeyboard(input);
  const activeElement = () => env.activeElement();
  const setTimer = (fn, ms) => env.setTimer(fn, ms);
  const clearTimer = (id) => env.clearTimer(id);
  const media = { handleKey: (key) => env.media.handleKey(key) };

  const layers = []; // sorted by priority, then insertion
  let sequence = 0;
  let longPress = null; // { target, timer, fired }: TV OK held (activates on key-up)
  let keyMenuAt = -Infinity; // when the menu key last opened a context menu (its native echo is swallowed)
  const down = new Set(); // keys currently held
  const armed = new Set(); // keys ignored until their key-up
  let activatedAt = -Infinity; // the last Enter/Space that reached an activation (keydown; TV: its key-up click)
  let activationUpAt = -Infinity; // that key's key-up
  let guard = null; // { started, paintAt, keyupAt }: Enter/Space after an activation's route change (see header)
  const scheduler = createMoveScheduler({
    commit: (direction, info) => moveFocus(direction, info.scope, info),
    capFor: (direction) => env.moveCap(direction),
    frame: (fn) => env.frame(fn),
    now: () => env.now(),
  });

  function sorted() {
    return layers;
  }

  function top() {
    return layers[layers.length - 1] ?? null;
  }

  /** Applies inert to every layer element below the topmost modal layer. */
  function applyInert() {
    const topLayer = top();
    for (const layer of layers) {
      if (!layer.element) continue;
      const shouldBeInert = Boolean(topLayer && layer !== topLayer && topLayer.modal && layer.priority <= topLayer.priority);
      layer.element.inert = shouldBeInert;
    }
    env.onLayersChanged(topLayer);
  }

  /**
   * pushLayer({ name, priority, element, onKey, onBack, onBackInFullscreen, modal = true, restoreFocus = true })
   * Returns a handle { pop(), update(patch), get isTop, get opener }.
   *   opener (read-only): where focus was when the layer opened, { element, focusKey, zoneKey, index } (null with
   *     restoreFocus: false) — the place pop() returns to.
   *   update({ returnCandidates: [focusKey, …] }): places to prefer on return, in order, over the opener (the player
   *     names the tile of the title it plays now: autoplay re-keys the Continue tile it was opened from).
   * pop({ restoreFocus = true }) returns focus, unless the layer now on top is inert, to the first of: a connected
   * returnCandidate → the opener element, if still connected → the opener's focus key, re-queried → the item now at
   * the opener's zone + index → the view's first item (only when the opener was a real place). Never <body> when one of
   * them exists (an opener re-rendered away used to leave focus on <body>, nothing current, the next key swallowed).
   */
  function pushLayer(options) {
    const layer = {
      name: options.name ?? 'layer',
      priority: options.priority ?? PRIORITY.DIALOG,
      element: options.element ?? null,
      onKey: options.onKey ?? null,
      onBack: options.onBack ?? null,
      onBackInFullscreen: options.onBackInFullscreen ?? null,
      modal: options.modal ?? true,
      returnCandidates: [],
      order: sequence++,
    };
    const opener = options.restoreFocus === false ? null : describeOpener(activeElement());
    layers.push(layer);
    layers.sort((a, b) => a.priority - b.priority || a.order - b.order);
    applyInert();
    let popped = false;
    return {
      pop({ restoreFocus = true } = {}) {
        if (popped) return;
        popped = true;
        const index = layers.indexOf(layer);
        if (index !== -1) layers.splice(index, 1);
        applyInert();
        const below = top();
        if (restoreFocus && opener && below && !below.element?.inert) returnFocus(layer, opener, below);
      },
      update(patch) {
        const { opener: _opener, returnCandidates, ...rest } = patch ?? {};
        Object.assign(layer, rest);
        if (returnCandidates !== undefined) layer.returnCandidates = [...(returnCandidates ?? [])].filter(Boolean);
      },
      get isTop() {
        return top() === layer;
      },
      get opener() {
        return opener ? { ...opener } : null;
      },
    };
  }

  function describeOpener(element) {
    if (!element) return null;
    try {
      const described = env.describeFocus(element);
      return Object.freeze({
        element: described?.element ?? null,
        focusKey: described?.focusKey ?? null,
        zoneKey: described?.zoneKey ?? null,
        index: Number.isFinite(described?.index) ? described.index : -1,
      });
    } catch {
      return Object.freeze({ element, focusKey: null, zoneKey: null, index: -1 });
    }
  }

  /** The return order of pop() (see pushLayer). Every step focuses through env.focusElement (source 'restore', reveal). */
  function returnFocus(layer, opener, below) {
    const scope = below.element ?? null;
    const focus = (element) => {
      if (!element || element.isConnected === false || typeof element.focus !== 'function') return false;
      try {
        return env.focusElement(element, { source: 'restore', reveal: true }) === true;
      } catch {
        return false;
      }
    };
    const keyed = (key) => {
      try {
        return env.findFocusable(key, scope);
      } catch {
        return null;
      }
    };
    for (const key of layer.returnCandidates) if (focus(keyed(key))) return true;
    if (focus(opener.element)) return true;
    if (opener.focusKey && focus(keyed(opener.focusKey))) return true;
    if (opener.zoneKey && opener.index >= 0 && env.focusZoneIndex(opener.zoneKey, opener.index, scope) === true) return true;
    // Nothing of the old place is left: the view's first item. Only when there was a place (a layer opened over nothing
    // focused leaves focus where it was, as before).
    if (opener.element || opener.focusKey || opener.zoneKey) return env.focusFirst(scope) === true;
    return false;
  }

  function cancelLongPress() {
    if (longPress) clearTimer(longPress.timer);
    longPress = null;
  }

  /** Dispatches a keydown-like event { key, repeat, metaKey, ctrlKey, altKey, target, defaultPrevented, preventDefault() }. */
  function dispatch(event) {
    if (event.defaultPrevented) return false;
    const target = event.target ?? activeElement();
    const editing = isEditable(target);
    const key = logicalKey(event, editing);
    const layer = top();
    const handled = () => {
      event.preventDefault?.();
      return true;
    };

    // 2. Media keys go to the active engine regardless of layers.
    if (MEDIA_KEYS.has(key)) return media.handleKey(key) ? handled() : false;

    // 3. Back in fullscreen only leaves fullscreen.
    if (key === 'Back' && isFullscreen()) {
      if (layer?.onBackInFullscreen?.() === true) return handled();
      exitFullscreen();
      return handled();
    }

    // Text fields keep their keys, except Back and (in TV mode) vertical moves out of the field.
    if (editing && key !== 'Back') {
      const info = { key, editing, tv: isTvMode(), layer: layer?.name ?? null };
      if (layer?.onKey?.(event, info) === true) return handled();
      if (key === 'Enter' && isTvMode() && String(target?.tagName).toUpperCase() !== 'TEXTAREA') {
        openKeyboard(target);
        return handled();
      }
      if ((key === 'ArrowUp' || key === 'ArrowDown') && moveFocus(ARROWS[key], layer?.element ?? null)) return handled();
      return false;
    }

    // 4. The topmost layer gets first refusal.
    const info = { key, editing, tv: isTvMode(), layer: layer?.name ?? null };
    if (layer?.onKey?.(event, info) === true) return handled();

    // TV: OK activates on key-up (tvOS); a long press on [data-context] opens its menu instead.
    if (key === 'Enter' && isTvMode() && env.isActivatable(target)) {
      startPress(target, event);
      return handled();
    }

    // The menu key / Shift+F10: the focused item's context menu, the same event a TV long press sends.
    const menuKey = key === 'ContextMenu' || (key === 'F10' && event.shiftKey) || (key === 'Enter' && event.ctrlKey && !event.metaKey && !event.altKey);
    if (menuKey && !event.repeat) {
      const element = target?.closest?.('[data-context]') ?? null;
      if (element) {
        keyMenuAt = env.now();
        element.dispatchEvent?.(new CustomEvent('snacks-context', { bubbles: true }));
        return handled();
      }
    }

    // 5. Defaults scoped to the top layer.
    if (key === 'Back') {
      if (layer?.onBack?.() === true) return handled();
      return false;
    }
    if (ARROWS[key] && !event.altKey && !event.metaKey && !event.ctrlKey) {
      scheduler.request(ARROWS[key], { repeat: Boolean(event.repeat), t: event.timeStamp ?? env.now(), scope: layer?.element ?? null });
      return handled();
    }
    // Tab past either end of the tab order wraps to the other end now (focus.js wrapTab): the browser's own wrap goes
    // through the browser process, and a frame could show nothing focused meanwhile. Every other Tab is the browser's.
    if (key === 'Tab' && !event.altKey && !event.metaKey && !event.ctrlKey && env.wrapTab(Boolean(event.shiftKey))) return handled();
    // Pointer use left the caret hidden: Enter/Space shows it, and activates it when it is on screen (focus.js).
    if ((key === 'Enter' || key === ' ') && !event.altKey && !event.metaKey && !event.ctrlKey && env.revealCaret(key)) return handled();
    const searchShortcut = (key === '/' && !event.metaKey && !event.ctrlKey) || ((event.metaKey || event.ctrlKey) && key.toLowerCase() === 'k');
    if (searchShortcut && (!layer || layer.priority === PRIORITY.VIEW)) {
      openSearch();
      return handled();
    }
    return false;
  }

  /**
   * TV OK: the press is held back and the focused control is clicked on key-up; if it is held 550 ms on
   * an element inside [data-context], a 'snacks-context' CustomEvent goes to that element instead, and
   * the still-held key is armed (ignored until key-up), so the menu it opens never activates an item.
   */
  function startPress(target, event) {
    if (event.repeat || longPress) return;
    const element = target.closest?.('[data-context]') ?? null;
    const press = { target, fired: false, timer: 0 };
    if (element) {
      press.timer = setTimer(() => {
        if (longPress !== press) return;
        press.fired = true;
        armed.add('Enter');
        element.dispatchEvent?.(new CustomEvent('snacks-context', { bubbles: true }));
      }, LONG_PRESS_MS);
    }
    longPress = press;
  }

  function onKeyUpForLongPress(event) {
    if (event.key !== 'Enter' || !longPress) return;
    const { target, fired } = longPress;
    cancelLongPress();
    if (!fired) {
      activatedAt = env.now();
      target.click?.();
    }
  }

  /** True while Enter/Space must not activate (a route change an activation made, until its view is seen). */
  function guarded(now) {
    if (!guard) return false;
    if (now - guard.started > GUARD_MAX_MS) {
      guard = null;
      return false;
    }
    if (guard.paintAt === null || guard.keyupAt === null) return true;
    if (now < Math.max(guard.paintAt + GUARD_AFTER_PAINT_MS, guard.keyupAt + GUARD_AFTER_KEYUP_MS)) return true;
    guard = null;
    return false;
  }

  /** A route change starts (main.js): when an Enter/Space just activated something, guard the next ones. */
  function noteRouteChange() {
    const now = env.now();
    const held = [...ACTIVATION_KEYS].some((key) => down.has(key));
    if (!held && now - activatedAt > ACTIVATION_ROUTE_MS) return;
    guard = { started: now, paintAt: null, keyupAt: held ? null : Math.max(activationUpAt, activatedAt) };
  }

  /** The new view rendered and took its focus (router 'ready'): the guard runs from its first paint. */
  function noteViewReady() {
    const pending = guard;
    if (!pending || pending.paintAt !== null) return;
    env.frame(() => env.frame(() => {
      if (guard === pending) pending.paintAt = env.now();
    }));
  }

  /** Ignores `key` until it is released (a layer opened by that held key, e.g. a long-press menu). */
  function armUntilKeyup(key) {
    if (key) armed.add(key);
  }

  /** Arms every key held right now (menus opened from a keydown call this). */
  function armHeld() {
    for (const key of down) armed.add(key);
  }

  /** Attaches the single window keydown/keyup listener pair. */
  function install(win) {
    const keydown = (event) => {
      if (event.defaultPrevented) return;
      down.add(event.key);
      if (armed.has(event.key)) {
        event.preventDefault?.();
        return;
      }
      // Enter/Space auto-repeat never activates anything (a held OK must not click through a menu).
      if ((event.key === 'Enter' || event.key === ' ') && event.repeat && !isEditable(event.target)) {
        event.preventDefault?.();
        return;
      }
      if (ACTIVATION_KEYS.has(event.key) && !isEditable(event.target)) {
        // The page an activation just opened is not on screen long enough to be what this press is for.
        if (guarded(env.now())) {
          event.preventDefault?.();
          return;
        }
        if (!isTvMode()) activatedAt = env.now();
      }
      dispatch(event);
    };
    const keyup = (event) => {
      down.delete(event.key);
      if (ACTIVATION_KEYS.has(event.key)) {
        activationUpAt = env.now();
        if (guard && guard.keyupAt === null) guard.keyupAt = activationUpAt;
      }
      const wasArmed = armed.delete(event.key);
      if (ARROWS[event.key]) scheduler.release(ARROWS[event.key]);
      if (wasArmed && longPress?.fired) {
        cancelLongPress();
        return;
      }
      onKeyUpForLongPress(event);
    };
    const blur = () => {
      cancelLongPress();
      down.clear();
      armed.clear();
      scheduler.cancel();
    };
    // Windows follows the menu key with a native contextmenu: the menu is already open (item 7 of the header's key order).
    const contextmenu = (event) => {
      if (env.now() - keyMenuAt > KEY_MENU_ECHO_MS) return;
      keyMenuAt = -Infinity;
      event.preventDefault?.();
      event.stopPropagation?.();
    };
    win.addEventListener('keydown', keydown);
    win.addEventListener('keyup', keyup);
    win.addEventListener('blur', blur);
    win.addEventListener('contextmenu', contextmenu, true);
    return () => {
      win.removeEventListener('keydown', keydown);
      win.removeEventListener('keyup', keyup);
      win.removeEventListener('blur', blur);
      win.removeEventListener('contextmenu', contextmenu, true);
    };
  }

  return {
    pushLayer,
    dispatch,
    install,
    armUntilKeyup,
    armHeld,
    noteRouteChange,
    noteViewReady,
    top,
    layers: sorted,
    PRIORITY,
    /** Late-binds environment pieces (main.js wires search, keyboard, fullscreen, media, focus). */
    configure(patch) {
      Object.assign(env, patch);
    },
  };
}

/** App-wide key router (main.js configures and installs it). */
export const keys = createKeyRouter({
  activeElement: () => globalThis.document?.activeElement ?? null,
});
