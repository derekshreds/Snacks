// Key arbitration: player > dialog > search > view, media keys bypass layers, Back in fullscreen only
// exits fullscreen, Space in the player never activates a focused button,
// text fields keep their keys, inert lower layers, focus restore on pop, TV long-press OK.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createKeyRouter, PRIORITY, isEditable, logicalKey } from '../../renderer/js/core/keys.js';

function keyEvent(key, extra = {}) {
  return {
    key,
    repeat: false,
    metaKey: false,
    ctrlKey: false,
    altKey: false,
    target: { tagName: 'BUTTON' },
    defaultPrevented: false,
    preventDefault() {
      this.defaultPrevented = true;
    },
    ...extra,
  };
}

function setup(env = {}) {
  const calls = [];
  const router = createKeyRouter({
    media: { handleKey: (key) => { calls.push(`media:${key}`); return true; } },
    moveFocus: (direction, scope) => { calls.push(`move:${direction}:${scope?.name ?? 'none'}`); return true; },
    openSearch: () => calls.push('search'),
    openKeyboard: () => calls.push('keyboard'),
    exitFullscreen: () => calls.push('exit-fullscreen'),
    ...env,
  });
  const element = (name) => ({ name, inert: false });
  const layer = (name, priority, extra = {}) => router.pushLayer({
    name,
    priority,
    element: element(name),
    onKey: (event, info) => {
      calls.push(`${name}:${info.key}`);
      return extra.handles?.includes(info.key) ?? false;
    },
    onBack: () => {
      calls.push(`${name}:back`);
      return true;
    },
    modal: priority !== PRIORITY.VIEW,
    ...extra.options,
  });
  return { router, calls, layer };
}

test('only the topmost layer receives keys: player > dialog > search > view', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW, { handles: ['x'] });
  layer('search', PRIORITY.SEARCH, { handles: ['x'] });
  layer('player', PRIORITY.PLAYER, { handles: ['x'] });
  layer('dialog', PRIORITY.DIALOG, { handles: ['x'] }); // pushed after the player, still below it
  router.dispatch(keyEvent('x'));
  assert.deepEqual(calls, ['player:x']);
  assert.equal(router.top().name, 'player');
});

test('Space in the player goes to the player and is prevented (never clicks a focused Back button)', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  layer('player', PRIORITY.PLAYER, { handles: [' '] });
  const event = keyEvent(' ', { target: { tagName: 'BUTTON' } });
  assert.equal(router.dispatch(event), true);
  assert.equal(event.defaultPrevented, true);
  assert.deepEqual(calls, ['player: ']);
});

test('unhandled arrows move focus scoped to the top layer element', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  layer('dialog', PRIORITY.DIALOG);
  router.dispatch(keyEvent('ArrowDown'));
  assert.deepEqual(calls, ['dialog:ArrowDown', 'move:down:dialog']);
});

test('Back goes to the top layer onBack; the view layer handles it when alone', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  const dialog = layer('dialog', PRIORITY.DIALOG);
  router.dispatch(keyEvent('Escape'));
  dialog.pop();
  router.dispatch(keyEvent('BrowserBack'));
  router.dispatch(keyEvent('Backspace'));
  assert.deepEqual(calls, ['dialog:Back', 'dialog:back', 'view:Back', 'view:back', 'view:Back', 'view:back']);
});

test('Back in fullscreen only exits fullscreen unless the top layer consumes it', () => {
  let fullscreen = true;
  const { router, calls, layer } = setup({ isFullscreen: () => fullscreen });
  layer('view', PRIORITY.VIEW);
  const player = router.pushLayer({
    name: 'player',
    priority: PRIORITY.PLAYER,
    onKey: () => { calls.push('player:key'); return true; },
    onBack: () => { calls.push('player:close'); return true; },
    onBackInFullscreen: () => false,
  });
  router.dispatch(keyEvent('Escape'));
  assert.deepEqual(calls, ['exit-fullscreen'], 'player never sees the Back that left fullscreen');
  calls.length = 0;
  player.update({ onBackInFullscreen: () => { calls.push('player:close-menu'); return true; } });
  router.dispatch(keyEvent('Escape'));
  assert.deepEqual(calls, ['player:close-menu'], 'an open player menu closes first');
  calls.length = 0;
  fullscreen = false;
  router.dispatch(keyEvent('Escape'));
  assert.deepEqual(calls, ['player:key'], 'outside fullscreen Back reaches the player');
});

test('media keys bypass layers', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  layer('dialog', PRIORITY.DIALOG, { handles: ['MediaPlayPause'] });
  router.dispatch(keyEvent('MediaPlayPause'));
  assert.deepEqual(calls, ['media:MediaPlayPause']);
});

test('text fields keep their keys; Back still works; TV Enter opens the keyboard', () => {
  let tv = false;
  const { router, calls, layer } = setup({ isTvMode: () => tv });
  layer('view', PRIORITY.VIEW);
  const input = { tagName: 'INPUT', type: 'text' };
  assert.equal(router.dispatch(keyEvent(' ', { target: input })), false);
  assert.equal(router.dispatch(keyEvent('Backspace', { target: input })), false, 'Backspace edits text');
  assert.equal(router.dispatch(keyEvent('ArrowLeft', { target: input })), false, 'caret movement stays native');
  router.dispatch(keyEvent('Escape', { target: input }));
  assert.ok(calls.includes('view:back'));
  tv = true;
  router.dispatch(keyEvent('Enter', { target: input }));
  assert.ok(calls.includes('keyboard'));
});

test('"/" and ⌘K open search only from the view layer', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  router.dispatch(keyEvent('/'));
  router.dispatch(keyEvent('k', { metaKey: true }));
  assert.equal(calls.filter((call) => call === 'search').length, 2);
  layer('dialog', PRIORITY.DIALOG);
  router.dispatch(keyEvent('/'));
  assert.equal(calls.filter((call) => call === 'search').length, 2);
});

test('already-prevented events are ignored (focused widgets own their keys)', () => {
  const { router, calls, layer } = setup();
  layer('view', PRIORITY.VIEW);
  const event = keyEvent('ArrowDown');
  event.defaultPrevented = true;
  assert.equal(router.dispatch(event), false);
  assert.deepEqual(calls, []);
});

test('modal layers make lower layers inert; popping restores them and focus', () => {
  const focused = [];
  const opener = { isConnected: true, focus: () => focused.push('opener') };
  let active = opener;
  const router = createKeyRouter({ activeElement: () => active });
  const view = { name: 'view', inert: false };
  const dialogElement = { name: 'dialog', inert: false };
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: view, modal: false, restoreFocus: false });
  const dialog = router.pushLayer({ name: 'dialog', priority: PRIORITY.DIALOG, element: dialogElement });
  assert.equal(view.inert, true);
  assert.equal(dialogElement.inert, false);
  active = { isConnected: true, focus() {} };
  dialog.pop();
  assert.equal(view.inert, false);
  assert.deepEqual(focused, ['opener']);
});

test('TV long-press OK opens a context menu; a short press clicks', () => {
  const timers = [];
  const router = createKeyRouter({
    isTvMode: () => true,
    setTimer: (fn) => { timers.push(fn); return timers.length; },
    clearTimer: () => {},
  });
  const listeners = {};
  const win = { addEventListener: (type, fn) => { listeners[type] = fn; }, removeEventListener() {} };
  router.install(win);
  globalThis.CustomEvent ??= class CustomEvent { constructor(type) { this.type = type; } };
  // The focused element is the card's link; [data-context] sits on the card around it.
  const card = { clicks: 0, events: [], click() { this.clicks += 1; }, dispatchEvent(event) { this.events.push(event.type); } };
  const target = { clicks: 0, click() { this.clicks += 1; }, closest: (selector) => (selector === '[data-context]' ? card : null) };

  listeners.keydown(keyEvent('Enter', { target }));
  listeners.keyup(keyEvent('Enter', { target }));
  assert.equal(target.clicks, 1, 'short press clicks the focused element on keyup');
  assert.equal(card.clicks, 0, 'never the [data-context] wrapper (a click on it would do nothing)');

  listeners.keydown(keyEvent('Enter', { target }));
  timers.at(-1)();
  listeners.keyup(keyEvent('Enter', { target }));
  assert.deepEqual(card.events, ['snacks-context']);
  assert.equal(target.clicks, 1, 'long press does not click');
});

test('helpers: editable targets and logical keys', () => {
  assert.equal(isEditable({ tagName: 'INPUT', type: 'search' }), true);
  assert.equal(isEditable({ tagName: 'INPUT', type: 'range' }), false);
  assert.equal(isEditable({ tagName: 'TEXTAREA' }), true);
  assert.equal(isEditable({ tagName: 'DIV', isContentEditable: true }), true);
  assert.equal(logicalKey({ key: 'GoBack' }, false), 'Back');
  assert.equal(logicalKey({ key: 'Backspace' }, true), 'Backspace');
});

// ---- Scheduler, repeat guard, held-key arming, TV OK on key-up ----

function installed(env = {}) {
  const frames = [];
  const timers = [];
  const calls = [];
  const router = createKeyRouter({
    moveFocus: (direction) => { calls.push(`move:${direction}`); return true; },
    frame: (fn) => frames.push(fn),
    now: () => 0,
    setTimer: (fn) => { timers.push(fn); return timers.length; },
    clearTimer: () => {},
    ...env,
  });
  const listeners = {};
  router.install({ addEventListener: (type, fn) => { listeners[type] = fn; }, removeEventListener() {} });
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: { name: 'view' }, modal: false, restoreFocus: false });
  globalThis.CustomEvent ??= class CustomEvent { constructor(type) { this.type = type; } };
  return { router, listeners, frames, timers, calls };
}

test('a held arrow\'s auto-repeat reaches the focus engine as info.repeat (repeat springs, the Left lead)', () => {
  const infos = [];
  let clock = 0;
  const { listeners, frames } = installed({ now: () => clock, moveFocus: (direction, scope, info) => { infos.push([direction, Boolean(info?.repeat)]); return true; } });
  listeners.keydown(keyEvent('ArrowLeft', { timeStamp: 0 }));
  frames.splice(0).forEach((fn) => fn());
  clock = 400;
  listeners.keydown(keyEvent('ArrowLeft', { repeat: true, timeStamp: 400 }));
  frames.splice(0).forEach((fn) => fn());
  assert.deepEqual(infos[0], ['left', false]);
  assert.ok(infos.some(([direction, repeat]) => direction === 'left' && repeat), 'the repeat move carries repeat: true');
});

test('arrows are always preventDefaulted in a layer, even when nothing lies that way', () => {
  const { router } = setup({ moveFocus: () => false });
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: { name: 'view' }, modal: false });
  const event = keyEvent('ArrowUp');
  assert.equal(router.dispatch(event), true);
  assert.equal(event.defaultPrevented, true, 'Chromium never scrolls the page on an arrow');
});

test('two arrows in one frame: the first commits at once, the second at the next frame; key-up drops a pending one', () => {
  const { listeners, frames, calls } = installed();
  listeners.keydown(keyEvent('ArrowRight'));
  listeners.keydown(keyEvent('ArrowRight'));
  assert.deepEqual(calls, ['move:right']);
  frames.splice(0).forEach((fn) => fn());
  assert.deepEqual(calls, ['move:right', 'move:right']);
  frames.splice(0).forEach((fn) => fn()); // a new frame
  listeners.keydown(keyEvent('ArrowLeft'));
  listeners.keydown(keyEvent('ArrowLeft'));
  listeners.keyup(keyEvent('ArrowLeft'));
  frames.splice(0).forEach((fn) => fn());
  frames.splice(0).forEach((fn) => fn());
  assert.deepEqual(calls, ['move:right', 'move:right', 'move:left'], 'nothing moves after key-up');
});

test('Enter/Space auto-repeat never activates anything', () => {
  const { listeners } = installed();
  const enter = keyEvent('Enter', { repeat: true });
  listeners.keydown(enter);
  assert.equal(enter.defaultPrevented, true);
  const space = keyEvent(' ', { repeat: true });
  listeners.keydown(space);
  assert.equal(space.defaultPrevented, true);
  const typing = keyEvent(' ', { repeat: true, target: { tagName: 'INPUT', type: 'text' } });
  listeners.keydown(typing);
  assert.equal(typing.defaultPrevented, false, 'text fields keep repeats');
});

test('armHeld / armUntilKeyup: a layer opened by a held key ignores it until key-up', () => {
  const { router, listeners, calls } = installed();
  listeners.keydown(keyEvent('ArrowDown'));
  router.armHeld();
  const repeat = keyEvent('ArrowDown');
  listeners.keydown(repeat);
  assert.equal(repeat.defaultPrevented, true);
  assert.deepEqual(calls, ['move:down'], 'the armed key does nothing');
  listeners.keyup(keyEvent('ArrowDown'));
  listeners.keydown(keyEvent('ArrowDown', { timeStamp: 1000 }));
  assert.equal(calls.length >= 1, true);
  router.armUntilKeyup('Enter');
  const enter = keyEvent('Enter');
  listeners.keydown(enter);
  assert.equal(enter.defaultPrevented, true);
});

test('TV: OK on any control activates on key-up, never on keydown; a long press opens the menu and never clicks', () => {
  const { listeners, timers } = installed({ isTvMode: () => true, isActivatable: () => true });
  const button = { clicks: 0, click() { this.clicks += 1; }, closest: () => null };
  const down = keyEvent('Enter', { target: button });
  listeners.keydown(down);
  assert.equal(down.defaultPrevented, true, 'keydown is held back');
  assert.equal(button.clicks, 0);
  listeners.keyup(keyEvent('Enter', { target: button }));
  assert.equal(button.clicks, 1, 'clicked on key-up');
  assert.equal(timers.length, 0, 'no long-press timer outside [data-context]');
  // Long press on a card: menu, the held key is armed, its key-up clicks nothing.
  const card = { events: [], dispatchEvent(event) { this.events.push(event.type); } };
  const link = { clicks: 0, click() { this.clicks += 1; }, closest: (selector) => (selector === '[data-context]' ? card : null) };
  listeners.keydown(keyEvent('Enter', { target: link }));
  timers.at(-1)();
  const held = keyEvent('Enter', { target: link });
  listeners.keydown(held);
  assert.equal(held.defaultPrevented, true);
  listeners.keyup(keyEvent('Enter', { target: link }));
  assert.deepEqual(card.events, ['snacks-context']);
  assert.equal(link.clicks, 0);
});

test('a caret hidden by pointer use: the first Enter/Space reveals it instead of activating', () => {
  let hidden = true;
  const { router } = setup({ revealCaret: () => { const was = hidden; hidden = false; return was; } });
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: { name: 'view' }, modal: false });
  const first = keyEvent('Enter');
  assert.equal(router.dispatch(first), true);
  assert.equal(first.defaultPrevented, true);
  const second = keyEvent('Enter');
  assert.equal(router.dispatch(second), false, 'then Enter activates natively');
});

test('a hidden caret on screen: one Enter reveals it and activates it (revealCaret gets the key, returns false)', () => {
  const asked = [];
  const { router } = setup({ revealCaret: (key) => { asked.push(key); return false; } });
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: { name: 'view' }, modal: false });
  const enter = keyEvent('Enter');
  assert.equal(router.dispatch(enter), false, 'not consumed: the native activation runs in the same press');
  assert.equal(enter.defaultPrevented, false);
  router.dispatch(keyEvent(' '));
  assert.deepEqual(asked, ['Enter', ' ']);
});

test('the menu key and Shift+F10 open the focused item\'s context menu on every platform; a native echo is swallowed', () => {
  let clock = 1000;
  const { listeners } = installed({ now: () => clock });
  const card = { events: [], dispatchEvent(event) { this.events.push(event.type); } };
  const link = { closest: (selector) => (selector === '[data-context]' ? card : null) };
  const menuKey = keyEvent('ContextMenu', { target: link });
  listeners.keydown(menuKey);
  assert.deepEqual(card.events, ['snacks-context'], 'the menu key sends the long-press event');
  assert.equal(menuKey.defaultPrevented, true);
  // Windows follows the key with a native contextmenu: swallowed, so the card's own handler never opens a second menu.
  const echo = { prevented: false, stopped: false, preventDefault() { this.prevented = true; }, stopPropagation() { this.stopped = true; } };
  clock += 120;
  listeners.contextmenu(echo);
  assert.equal(echo.prevented && echo.stopped, true);
  // A right-click later is a real one.
  const click = { prevented: false, stopped: false, preventDefault() { this.prevented = true; }, stopPropagation() { this.stopped = true; } };
  clock += 2000;
  listeners.contextmenu(click);
  assert.equal(click.prevented || click.stopped, false);
  listeners.keydown(keyEvent('F10', { target: link, shiftKey: true }));
  assert.deepEqual(card.events, ['snacks-context', 'snacks-context'], 'Shift+F10 too');
  // Plain F10, a held menu key, or an item outside [data-context]: nothing.
  listeners.keydown(keyEvent('F10', { target: link }));
  listeners.keydown(keyEvent('ContextMenu', { target: link, repeat: true }));
  const plain = keyEvent('ContextMenu', { target: { closest: () => null } });
  listeners.keydown(plain);
  assert.equal(card.events.length, 2);
  assert.equal(plain.defaultPrevented, false);
});

test('after a route change an Enter started, Enter/Space activate nothing until the new view is seen', () => {
  let clock = 0;
  const { router, listeners, frames } = installed({ now: () => clock });
  // Enter on a hovered card opens the title: the router reports the change, then the view's readiness.
  const open = keyEvent('Enter');
  listeners.keydown(open);
  assert.equal(open.defaultPrevented, false, 'the first Enter activates natively');
  clock = 5;
  router.noteRouteChange();
  for (const gap of [60, 150]) {
    clock = gap;
    const again = keyEvent('Enter');
    listeners.keydown(again);
    assert.equal(again.defaultPrevented, true, `a second Enter ${gap} ms later is swallowed (it would press Play)`);
  }
  clock = 80;
  listeners.keyup(keyEvent('Enter'));
  clock = 100;
  router.noteViewReady();
  frames.splice(0).forEach((fn) => fn());
  frames.splice(0).forEach((fn) => fn()); // first paint at 100
  clock = 300;
  const late = keyEvent('Enter');
  listeners.keydown(late);
  assert.equal(late.defaultPrevented, true, '300 ms after the first press, 200 ms after the paint: still guarded');
  clock = 451;
  const seen = keyEvent('Enter');
  listeners.keydown(seen);
  assert.equal(seen.defaultPrevented, false, 'once the page has been on screen 350 ms, Enter works');
});

test('the guard waits for the opening key\'s key-up, ignores pointer-made route changes and never outlives 1.5 s', () => {
  let clock = 0;
  const { router, listeners, frames } = installed({ now: () => clock });
  listeners.keydown(keyEvent('Enter'));
  router.noteRouteChange(); // the key is still held
  router.noteViewReady();
  frames.splice(0).forEach((fn) => fn());
  frames.splice(0).forEach((fn) => fn());
  clock = 600;
  const held = keyEvent(' ');
  listeners.keydown(held);
  assert.equal(held.defaultPrevented, true, 'Enter still down: guarded');
  listeners.keyup(keyEvent('Enter'));
  clock = 810;
  const after = keyEvent(' ');
  listeners.keydown(after);
  assert.equal(after.defaultPrevented, false, 'key-up + 200 ms: free');
  listeners.keyup(keyEvent(' '));
  // A click (no recent Enter/Space) changes the route: no guard.
  clock = 5000;
  router.noteRouteChange();
  const enter = keyEvent('Enter');
  listeners.keydown(enter);
  assert.equal(enter.defaultPrevented, false);
  // A view that never reports ready: the guard ends by itself.
  clock = 9000;
  listeners.keydown(keyEvent('Enter'));
  listeners.keyup(keyEvent('Enter'));
  router.noteRouteChange();
  clock = 10_600;
  const stuck = keyEvent('Enter');
  listeners.keydown(stuck);
  assert.equal(stuck.defaultPrevented, false);
  // Text fields are never guarded.
  clock = 20_000;
  listeners.keydown(keyEvent('Enter'));
  listeners.keyup(keyEvent('Enter'));
  router.noteRouteChange();
  const typing = keyEvent('Enter', { target: { tagName: 'INPUT', type: 'text' } });
  listeners.keydown(typing);
  assert.equal(typing.defaultPrevented, false);
});

test('TV: an OK key-up click that changes the route guards the next OK press too', () => {
  let clock = 0;
  const { router, listeners } = installed({ now: () => clock, isTvMode: () => true, isActivatable: () => true });
  const card = { clicks: 0, click() { this.clicks += 1; }, closest: () => null };
  listeners.keydown(keyEvent('Enter', { target: card }));
  clock = 90;
  listeners.keyup(keyEvent('Enter', { target: card }));
  assert.equal(card.clicks, 1);
  router.noteRouteChange();
  clock = 200;
  const play = { clicks: 0, click() { this.clicks += 1; }, closest: () => null };
  const second = keyEvent('Enter', { target: play });
  listeners.keydown(second);
  listeners.keyup(keyEvent('Enter', { target: play }));
  assert.equal(second.defaultPrevented, true);
  assert.equal(play.clicks, 0, 'the new page\'s Play is not pressed');
});

test('⌃Return opens the focused item\'s menu too (a Mac keyboard has no menu key, and F10 needs fn); not in a text field', () => {
  const { listeners } = installed();
  const card = { events: [], dispatchEvent(event) { this.events.push(event.type); } };
  const link = { tagName: 'A', closest: (selector) => (selector === '[data-context]' ? card : null) };
  const press = keyEvent('Enter', { ctrlKey: true, target: link });
  listeners.keydown(press);
  assert.deepEqual(card.events, ['snacks-context']);
  assert.equal(press.defaultPrevented, true, 'the link is not followed');
  const field = keyEvent('Enter', { ctrlKey: true, target: { tagName: 'INPUT', type: 'text', closest: () => card } });
  listeners.keydown(field);
  assert.deepEqual(card.events, ['snacks-context'], 'text fields keep ⌃Return');
});

test('Tab past either end of the tab order wraps in the key\'s own task; every other Tab is the browser\'s', () => {
  const wraps = [];
  let atEnd = true;
  const { router, layer } = setup({ wrapTab: (backward) => { wraps.push(backward); return atEnd; } });
  layer('view', PRIORITY.VIEW);
  const tab = keyEvent('Tab');
  assert.equal(router.dispatch(tab), true);
  assert.equal(tab.defaultPrevented, true, 'the app moved focus: no browser wrap through the browser process');
  const back = keyEvent('Tab', { shiftKey: true });
  assert.equal(router.dispatch(back), true);
  assert.deepEqual(wraps, [false, true]);
  atEnd = false;
  const inside = keyEvent('Tab');
  assert.equal(router.dispatch(inside), false, 'not at an end: the browser steps');
  assert.equal(inside.defaultPrevented, false);
  wraps.length = 0;
  router.dispatch(keyEvent('Tab', { ctrlKey: true }));
  router.dispatch(keyEvent('Tab', { target: { tagName: 'INPUT', type: 'text' } }));
  assert.deepEqual(wraps, [], 'Ctrl+Tab and a text field keep the browser\'s Tab');
});

test('a layer that takes Tab (a menu closes on it) wins over the wrap', () => {
  const wraps = [];
  const { router, layer, calls } = setup({ wrapTab: (backward) => { wraps.push(backward); return true; } });
  layer('view', PRIORITY.VIEW);
  layer('menu', PRIORITY.DIALOG, { handles: ['Tab'] });
  assert.equal(router.dispatch(keyEvent('Tab')), true);
  assert.deepEqual(calls, ['menu:Tab']);
  assert.deepEqual(wraps, []);
});

// ---- Focus return when a layer pops ------------------------------------------------------------------------------------
// The opener is recorded at push as { element, focusKey, zoneKey, index } (env.describeFocus); pop() returns to the first
// of: a connected returnCandidate → the opener element → its focus key re-queried → its zone + index → the view's first
// item. Here the "DOM" is a set of fakes: `place` holds what exists after the layer closes.
function returnSetup() {
  const focused = [];
  const body = { name: 'body', isConnected: true, focus() {} };
  let active = null;
  const element = (name) => ({ name, isConnected: true, focus() { active = this; } });
  const place = { keys: new Map(), zones: new Map(), first: null };
  const router = createKeyRouter({
    activeElement: () => active ?? body,
    describeFocus: (el) => (el === body ? { element: null, focusKey: null, zoneKey: null, index: -1 } : { element: el, focusKey: el.key ?? null, zoneKey: el.zone ?? null, index: el.index ?? -1 }),
    findFocusable: (key) => place.keys.get(key) ?? null,
    focusZoneIndex: (zoneKey, index) => {
      const items = place.zones.get(zoneKey);
      const target = items?.[Math.min(index, items.length - 1)];
      if (!target) return false;
      focused.push(`zone:${target.name}`);
      active = target;
      return true;
    },
    focusElement: (el, options) => {
      focused.push(`${el.name}:${options.source}:${options.reveal}`);
      active = el;
      return true;
    },
    focusFirst: () => {
      if (!place.first) return false;
      focused.push(`first:${place.first.name}`);
      active = place.first;
      return true;
    },
  });
  router.pushLayer({ name: 'view', priority: PRIORITY.VIEW, element: { name: 'view', inert: false }, modal: false, restoreFocus: false });
  return { router, focused, element, place, setActive: (el) => { active = el; }, active: () => active ?? body, body };
}

test('pop returns to the opener when it is still there, through the engine (source restore, revealed)', () => {
  const { router, focused, element, setActive } = returnSetup();
  const tile = Object.assign(element('continue:3'), { key: 'continue:3', zone: 'rail:continue', index: 1 });
  setActive(tile);
  const player = router.pushLayer({ name: 'player', priority: PRIORITY.PLAYER, element: { name: 'player', inert: false } });
  assert.deepEqual(player.opener, { element: tile, focusKey: 'continue:3', zoneKey: 'rail:continue', index: 1 });
  player.opener.index = 99; // read-only: a copy
  assert.equal(player.opener.index, 1);
  player.pop();
  assert.deepEqual(focused, ['continue:3:restore:true']);
});

test('a disconnected opener recovers by key, then by zone + index, then the first item, never <body>', () => {
  // By key: the tile was re-rendered (a new element, same key).
  {
    const { router, focused, element, place, setActive, active, body } = returnSetup();
    const tile = Object.assign(element('old'), { key: 'continue:26', zone: 'rail:continue', index: 0 });
    setActive(tile);
    const player = router.pushLayer({ name: 'player', priority: PRIORITY.PLAYER, element: { name: 'player', inert: false } });
    tile.isConnected = false;
    place.keys.set('continue:26', element('new-26'));
    player.pop();
    assert.deepEqual(focused, ['new-26:restore:true']);
    assert.notEqual(active(), body);
  }
  // By zone + index: autoplay re-keyed the tile (continue:26 → continue:27).
  {
    const { router, focused, element, place, setActive, active, body } = returnSetup();
    const tile = Object.assign(element('old'), { key: 'continue:26', zone: 'rail:continue', index: 0 });
    setActive(tile);
    const player = router.pushLayer({ name: 'player', priority: PRIORITY.PLAYER, element: { name: 'player', inert: false } });
    tile.isConnected = false;
    place.zones.set('rail:continue', [element('continue:27'), element('continue:3')]);
    player.pop();
    assert.deepEqual(focused, ['zone:continue:27']);
    assert.notEqual(active(), body);
  }
  // The whole row is gone: the view's first item.
  {
    const { router, focused, element, place, setActive, active, body } = returnSetup();
    const tile = Object.assign(element('old'), { key: 'continue:26', zone: 'rail:continue', index: 0 });
    setActive(tile);
    const player = router.pushLayer({ name: 'player', priority: PRIORITY.PLAYER, element: { name: 'player', inert: false } });
    tile.isConnected = false;
    place.first = element('spotlight:1');
    player.pop();
    assert.deepEqual(focused, ['first:spotlight:1']);
    assert.notEqual(active(), body);
  }
});

test('returnCandidates (the player names the tile of what it plays now) come first; update() cannot replace the opener', () => {
  const { router, focused, element, place, setActive } = returnSetup();
  const tile = Object.assign(element('old'), { key: 'continue:26', zone: 'rail:continue', index: 0 });
  setActive(tile);
  const player = router.pushLayer({ name: 'player', priority: PRIORITY.PLAYER, element: { name: 'player', inert: false } });
  player.update({ returnCandidates: ['rail:continue:27', 'item-27', null], opener: { element: null } });
  assert.equal(player.opener.focusKey, 'continue:26', 'the opener stays');
  place.keys.set('item-27', element('item-27'));
  player.pop();
  assert.deepEqual(focused, ['item-27:restore:true'], 'the first candidate that exists (rail:continue:27 does not)');
});

test('no return: restoreFocus false, or a layer opened over nothing focused', () => {
  {
    const { router, focused, element, setActive } = returnSetup();
    setActive(Object.assign(element('tile'), { key: 'k' }));
    router.pushLayer({ name: 'menu', priority: PRIORITY.DIALOG, element: { name: 'menu', inert: false } }).pop({ restoreFocus: false });
    assert.deepEqual(focused, []);
  }
  {
    const { router, focused, place, element } = returnSetup(); // nothing focused (body)
    place.first = element('first');
    router.pushLayer({ name: 'dialog', priority: PRIORITY.DIALOG, element: { name: 'dialog', inert: false } }).pop();
    assert.deepEqual(focused, [], 'opened over nothing: focus is left as it was');
  }
});
