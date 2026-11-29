// views/profiles.js — "Who's watching?": a pending PIN-less ask's UI never outlives the ask.
// The REAL view, mounted with a fake router ctx: what it renders is read as data, at render
// time (lit's TemplateResult { strings, values }, a repeat() expanded through its own template — nothing reaches a DOM), and its
// buttons are pressed by calling their @click handlers. The confirm sheet, the PIN pad and the toasts (DOM widgets) are recorders,
// resolved for views/profiles.js's own imports only (a module resolve hook); the shell is a fake bridge (window.snacks.shell) whose
// answers each case holds (a silent server) and releases.
//   - Manage profiles opened while a pick's ask is held: the tile's spinner goes at once and its Remove acts at once (otherwise
//     every tile is refused, Remove included, until the shell call answers — up to its 15 s on a silent server); that pick's
//     late answer never clears the Remove's own busy state (a pick ends only its own hold).
//   - The pad over a held ask cancelled, the boot's ask left from main.js, another profile asked: the left ask's spinner goes at
//     once (it never stays until the shell call answers).
//   - Off the picker: a new mount shows no ask the user left (coverage).
import test from 'node:test';
import assert from 'node:assert/strict';
import * as nodeModule from 'node:module';

// lit-html reads a few DOM globals when it loads (as tests/renderer/dom-move.test.mjs); nothing here renders.
globalThis.document ??= { createTreeWalker: () => ({}), createComment: () => ({}), createElement: () => ({}) };
globalThis.document.getElementById ??= (id) => ({ id }); // (core/auth-pad.js mounts in #layer-modal: the container is read by id)
globalThis.HTMLElement ??= class {};
globalThis.customElements ??= { define() {}, get() {} };
globalThis.Node ??= class {};

const ui = { confirms: [], pads: [], toasts: [] };
globalThis.__pickerTest = ui;
const STUBS = {
  '../components/sheet.js': 'export const confirmDialog = (options) => globalThis.__pickerTest.confirm(options);',
  '../components/pin-pad.js': 'export const openPinPad = (options) => globalThis.__pickerTest.pad(options);',
  '../components/toast.js': 'export const toast = (...args) => { globalThis.__pickerTest.toasts.push(args); };\n'
    + 'export const toastError = (...args) => { globalThis.__pickerTest.toasts.push(args); };',
};
const PICKER = '/renderer/js/views/profiles.js';
// (The picker opens its pads through core/auth-pad.js, whose own import of components/pin-pad.js is the recorder too.)
const AUTH_PAD = '/renderer/js/core/auth-pad.js';
const stubFor = (parent, specifier) => (parent?.endsWith(PICKER) || (parent?.endsWith(AUTH_PAD) && specifier === '../components/pin-pad.js') ? STUBS[specifier] : undefined);
if (typeof nodeModule.registerHooks === 'function') {
  nodeModule.registerHooks({
    resolve(specifier, context, nextResolve) {
      const stub = stubFor(context.parentURL, specifier);
      if (stub) return { url: `data:text/javascript,${encodeURIComponent(stub)}`, shortCircuit: true };
      return nextResolve(specifier, context);
    },
  });
} else {
  nodeModule.register(`data:text/javascript,${encodeURIComponent(`const STUBS = ${JSON.stringify(STUBS)};
export async function resolve(specifier, context, nextResolve) {
  const stub = context.parentURL?.endsWith(${JSON.stringify(PICKER)}) ? STUBS[specifier] : undefined;
  if (stub) return { url: 'data:text/javascript,' + encodeURIComponent(stub), shortCircuit: true };
  return nextResolve(specifier, context);
}`)}`);
}

const { default: picker } = await import('../../renderer/js/views/profiles.js');
const { session } = await import('../../renderer/js/core/session.js');

const flush = async () => {
  for (let i = 0; i < 10; i += 1) await new Promise((resolve) => setImmediate(resolve));
};
async function until(check, ms, label) {
  const end = Date.now() + ms;
  while (!check()) {
    if (Date.now() > end) assert.fail(`timed out: ${label}`);
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
}

const PROFILES = {
  kid: { key: 'kid', displayName: 'Kid', hasPin: false, remembered: true },
  teen: { key: 'teen', displayName: 'Teen', hasPin: true, remembered: true },
  parent: { key: 'parent', displayName: 'Parent', hasPin: false, remembered: true },
};

/** A fake bridge as auth.cjs answers it: every activation and forget is the user's latest choice when it begins; an ask's
 *  200 is PARKED until settleAsk; a profile with a PIN asked without it: 403 pin_required. hold(kind, key): the next `kind`
 *  ('activate' | 'read') call for `key` waits for the returned release() — a silent server. */
function fakeShell(keys, { active = null } = {}) {
  const state = { server: { url: 'http://s', name: 'S' }, profiles: keys.map((key) => ({ ...PROFILES[key] })), activeProfileKey: active, platform: 'darwin', appVersion: 't' };
  const holds = new Map();
  const gate = async (kind, key) => {
    const next = holds.get(`${kind}:${key}`)?.shift();
    if (next) await next;
  };
  const shell = {
    state,
    posts: [],
    reads: [],
    settles: [],
    forgets: [],
    choices: 0,
    parked: null,
    hold(kind, key) {
      let release;
      const held = new Promise((resolve) => { release = resolve; });
      holds.set(`${kind}:${key}`, [...(holds.get(`${kind}:${key}`) ?? []), held]);
      return () => release();
    },
    getState: async () => structuredClone({ ...state, profiles: state.profiles.map((p) => ({ ...p, loginGroup: p.loginGroup ?? p.login ?? p.key })) }), // (the opaque login group, as auth.cjs hands it on)
    activate: async (key, pin, options) => {
      shell.posts.push(key);
      shell.choices += 1;
      const choice = shell.choices;
      shell.latest = { key, choice }; // (auth.cjs `latest`: settleAsk's drop reads it)
      shell.parked = null;
      await gate('activate', key);
      const listed = state.profiles.find((profile) => profile.key === key);
      if (listed?.hasPin && (pin === undefined || pin === null)) throw { code: 'pin_required', message: 'Enter the PIN for this profile.' };
      if (choice !== shell.choices) throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      if (options?.hold) {
        shell.parked = { key, choice };
        return { id: 1 };
      }
      state.activeProfileKey = key;
      return { id: 1 };
    },
    settleAsk: async (key, take) => {
      shell.settles.push([key, take]);
      const held = shell.parked?.key === key ? shell.parked : null;
      if (held) shell.parked = null;
      // As auth.cjs settleAsk: the drop of the LATEST activation is a new choice — its answer still
      // out installs and parks nothing.
      if (!take && shell.latest?.key === key && shell.latest.choice === shell.choices) shell.choices += 1;
      if (!take) return null;
      if (!held || held.choice !== shell.choices) throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      state.activeProfileKey = key;
      return { id: 1 };
    },
    // As auth.cjs leaveSwitch: the chain's end; closes nothing yet, answers the access as it is.
    switchLeaves: [],
    leaveSwitch: async () => {
      shell.switchLeaves.push(state.activeProfileKey);
      return { key: state.activeProfileKey, held: Boolean(state.activeProfileKey), outcome: 'none' };
    },
    readProfile: async (key) => {
      shell.reads.push(key);
      await gate('read', key);
      const listed = state.profiles.find((profile) => profile.key === key);
      return listed ? { ...listed } : null;
    },
    // The active profile's PIN-less re-mint (auth.cjs reauthenticate): a profile that has its PIN on the server is
    // refused (403 pin_required: the shell's access ends — nobody active), else a new token for it. hold('reauth', key) holds it.
    // (As the shell answers — no access: { ok: false } with nothing sent; another profile installed meanwhile: not ok;
    // another CHOICE made meanwhile, its 200 installs nothing: `superseded`.)
    reauthenticate: async () => {
      const key = state.activeProfileKey;
      if (!key) return { ok: false };
      const choice = shell.choices;
      shell.posts.push(`reauth:${key}`);
      await gate('reauth', key);
      const listed = state.profiles.find((profile) => profile.key === key);
      if (state.activeProfileKey !== key || !listed) return { ok: false };
      if (listed.hasPin) {
        state.activeProfileKey = null;
        return { ok: false };
      }
      if (choice !== shell.choices) throw { code: 'superseded', message: 'Another choice was made meanwhile.' };
      return { ok: true };
    },
    forget: async (key) => {
      shell.choices += 1;
      shell.forgets.push(key);
      state.profiles = state.profiles.filter((profile) => profile.key !== key);
      if (state.activeProfileKey === key) state.activeProfileKey = null;
    },
  };
  globalThis.snacks = { shell };
  return shell;
}

/** The UI widgets as recorders: the confirm sheet answers when the case says; the pad's `cancel()` closes it unlocked: false. */
function recorders() {
  ui.confirms.length = 0;
  ui.pads.length = 0;
  ui.toasts.length = 0;
  ui.confirm = (options) => new Promise((resolve) => { ui.confirms.push({ options, answer: resolve }); });
  ui.pad = (options) => {
    let close = null;
    const closed = new Promise((resolve) => { close = resolve; });
    const entry = { options, cancel: () => close(false), closedByView: false }; // (closedByView: the view closed it — a dismissal)
    // Digits + Enter as components/pin-pad.js confirm(): the submit awaited; resolved → closed unlocked; rejected → its leave.
    entry.type = async (pin) => {
      try {
        await options.submit(pin);
        close(true);
      } catch (error) {
        if (options.leave?.(error) === true) close(false);
      }
    };
    ui.pads.push(entry);
    return { closed, close: () => { entry.closedByView = true; close(false); } };
  };
}

/** Every lit TemplateResult in a rendered value, a repeat() directive's items expanded through its template — called NOW, as lit
 *  calls it while it renders (so a case reads what the view drew, never what it would draw later). */
function templatesIn(value, out = []) {
  if (Array.isArray(value)) {
    for (const item of value) templatesIn(item, out);
    return out;
  }
  if (!value || typeof value !== 'object') return out;
  if (Array.isArray(value.strings) && Array.isArray(value.values)) {
    out.push(value);
    for (const item of value.values) templatesIn(item, out);
    return out;
  }
  if (value._$litDirective$ && Array.isArray(value.values)) {
    const [items, , template] = value.values;
    if (Array.isArray(items) && typeof template === 'function') items.forEach((item, index) => templatesIn(template(item, index), out));
  }
  return out;
}
/** The value bound to `name` as the template writes it ('aria-busy', '@click', 'data-focus-key'). */
function bound(template, name) {
  const at = template.strings.findIndex((text, index) => index < template.values.length && text.trimEnd().endsWith(`${name}=`));
  return at < 0 ? undefined : template.values[at];
}

/** The picker mounted as the router mounts a view (core/router.js buildCtx): its last render kept as data. */
function mount() {
  const controller = new AbortController();
  const offs = [];
  const view = { drawn: [], renders: 0, navigations: [] };
  const ctx = {
    route: { name: 'profiles' },
    params: {},
    query: {},
    signal: controller.signal,
    render(result) {
      if (controller.signal.aborted) return;
      view.drawn = templatesIn(result);
      view.renders += 1;
    },
    navigate: (...args) => view.navigations.push(args),
    back: () => view.navigations.push(['back']),
    subscribe(source, fn) {
      const off = source.subscribe(fn);
      offs.push(off);
      return off;
    },
  };
  picker.mount(ctx);
  view.unmount = () => {
    controller.abort();
    for (const off of offs) off();
  };
  return view;
}
function tile(view, key) {
  const template = view.drawn.find((node) => node.strings.some((text) => text.includes('class="profile-button"')) && bound(node, 'data-focus-key') === `profile-${key}`);
  if (!template) return undefined;
  return {
    busy: bound(template, 'aria-busy'),
    spinner: templatesIn(template.values).some((node) => node.strings.some((text) => text.includes('profile-busy'))),
    press: bound(template, '@click'),
  };
}
function button(view, text) {
  const template = view.drawn.find((node) => node.strings.some((part) => part.includes('<button class="btn')) && node.values.includes(text));
  return template ? bound(template, '@click') : null;
}

/** Cleanup only (never an assertion: a failure here would hide the case's own failing check). */
async function finish(view, shell, releases) {
  view?.unmount();
  for (const release of releases) release();
  await flush();
  if (globalThis.snacks?.shell === shell) delete globalThis.snacks;
}

// The pick's busy key must not stand through Manage (Remove acts at once). The second half (the left pick's late answer) pins the
// sweep's owner check (a pick ends only its own hold).
test('Manage profiles opened while a no-PIN pick\'s ask is held (a silent server) — the tile\'s spinner goes AT ONCE and its Remove acts at once (the confirm sheet, the fresh read); the left pick\'s late 200 is dropped and never clears the Remove\'s own busy state; the Kid removed', async () => {
  const shell = fakeShell(['kid', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    assert.equal(session.current.phase, 'profiles');
    view = mount();
    const releasePick = shell.hold('activate', 'kid');
    releases.push(releasePick);
    tile(view, 'kid').press(); // labelled without a PIN: the ask is its mint
    await flush();
    assert.deepEqual(shell.posts, ['kid'], 'the Kid asked');
    assert.equal(tile(view, 'kid').busy, 'true', 'the pick\'s spinner while its ask is out');
    button(view, 'Manage profiles')();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'false', 'Manage left the ask: its spinner goes WITH it (not when the shell call answers, ≤ 15 s)');
    assert.equal(tile(view, 'kid').spinner, false);
    const releaseRead = shell.hold('read', 'kid');
    releases.push(releaseRead);
    tile(view, 'kid').press(); // Remove
    await flush();
    assert.equal(ui.confirms.length, 1, 'Remove acts AT ONCE: the confirm sheet (never refused while the pick\'s busy key stands)');
    assert.deepEqual(shell.reads, ['kid'], 'the fresh read beside the sheet');
    ui.confirms[0].answer(true);
    await flush();
    assert.equal(tile(view, 'kid').busy, 'true', 'the Remove\'s own busy state (its read still out)');
    releasePick(); // the left pick's late 200
    await flush();
    assert.deepEqual(shell.settles, [['kid', false]], 'the left pick\'s late 200 dropped in the shell');
    assert.equal(tile(view, 'kid').busy, 'true', 'the left pick\'s late answer never clears the Remove\'s busy state (a pick ends only its own hold)');
    tile(view, 'kid').press();
    await flush();
    assert.equal(ui.confirms.length, 1, 'a second press meanwhile is refused');
    releaseRead(); // the Kid has no PIN: removed without one
    await until(() => shell.forgets.length === 1, 3000, 'the Kid forgotten');
    await flush();
    assert.deepEqual(shell.forgets, ['kid']);
    assert.equal(tile(view, 'kid'), undefined, 'the Kid removed');
    assert.equal(shell.state.activeProfileKey, null, 'nobody active: the late 200 installed nothing');
    assert.equal(session.current.activeProfileKey, null);
    assert.equal(ui.pads.length, 0, 'no pad');
    assert.deepEqual(view.navigations, [], 'the picker stays');
    assert.deepEqual(ui.toasts, [['Removed Kid from this device', { kind: 'success' }]], 'only the removal\'s word (nothing of the left pick)');
  } finally {
    await finish(view, shell, releases);
  }
});

// The tile must not follow only the ask's answer — its spinner would stay under the cancelled pad's place until the shell call
// answers.
test('the pick\'s pad over a held ask CANCELLED (the user left the pick) — the tile\'s spinner goes AT ONCE, the late answer moves nothing', async () => {
  const shell = fakeShell(['teen', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    const release = shell.hold('activate', 'teen');
    releases.push(release);
    tile(view, 'teen').press(); // labelled PIN: its pad at the design wait (ASK_WAIT_MS), over the ask still out
    await until(() => ui.pads.length === 1, 4000, 'the pad at the design wait');
    await flush();
    assert.equal(tile(view, 'teen').busy, 'true', 'under the pad: the ask still out (the design)');
    ui.pads[0].cancel();
    await flush();
    assert.equal(tile(view, 'teen').busy, 'false', 'the pad cancelled = the pick left: its spinner goes WITH it (not when the shell call answers, ≤ 15 s)');
    release(); // its late 403 pin_required
    await flush();
    assert.equal(tile(view, 'teen').busy, 'false');
    assert.equal(ui.pads.length, 1, 'no second pad');
    assert.deepEqual(ui.toasts, [], 'nothing shown');
    assert.deepEqual(view.navigations, [], 'the picker stays');
  } finally {
    await finish(view, shell, releases);
  }
});

// An abandonment from outside the view redraws it — else the left ask's spinner would stay until the shell call answers.
test('the boot\'s ask handed on to the picker and LEFT from outside it (main.js: the boot pad cancelled), and another profile asked while one is out (core/session.js ask) — the left ask\'s spinner goes AT ONCE; the pick\'s own spinner stays', async () => {
  const shell = fakeShell(['kid', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    const boot = session.ask('kid', session.current.profiles[0]).then(() => 'in', (error) => error?.code ?? 'error'); // as session.boot
    view = mount();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'true', 'the boot\'s ask handed on: its tile busy');
    session.abandonAsks('kid'); // main.js: the boot pad over it cancelled
    await flush();
    assert.equal(tile(view, 'kid').busy, 'false', 'left: its spinner goes at once (not when the shell call answers)');
    releaseKid();
    assert.equal(await boot, 'superseded');
    await flush();
    assert.equal(tile(view, 'kid').busy, 'false');
    view.unmount();

    // Another profile asked while the Kid's ask is out: the Kid's ask is left (session.ask → abandonAsks), and its spinner with it.
    const releaseKid2 = shell.hold('activate', 'kid');
    const releaseParent = shell.hold('activate', 'parent');
    releases.push(releaseKid2, releaseParent);
    const boot2 = session.ask('kid', session.current.profiles[0]).then(() => 'in', (error) => error?.code ?? 'error');
    view = mount();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'true');
    tile(view, 'parent').press();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'false', 'another profile asked: the left ask\'s spinner goes at once (not when its shell call answers)');
    assert.equal(tile(view, 'parent').busy, 'true', 'the pick\'s own spinner while its ask is out');
    releaseKid2();
    assert.equal(await boot2, 'superseded');
    releaseParent();
    await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
    assert.equal(shell.state.activeProfileKey, 'parent');
    assert.deepEqual(ui.pads, []);
    assert.deepEqual(ui.toasts, []);
  } finally {
    await finish(view, shell, releases);
  }
});

// Coverage: the router mounts the picker afresh (core/router.js) and abandonAsks deletes the entry.
test('coverage: off the picker (main.js leaves its asks) and back — a new mount shows no ask the user left; a pick asks anew', async () => {
  const shell = fakeShell(['kid', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    view = mount();
    tile(view, 'kid').press();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'true');
    view.unmount();
    session.abandonAsks(); // main.js: the route left the picker (Change server, Add profile, Back into the app)
    view = mount();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'false', 'a new mount: no ask the user left');
    releaseKid();
    await flush();
    assert.deepEqual(shell.settles, [['kid', false]], 'the left ask\'s 200 dropped');
    assert.equal(shell.state.activeProfileKey, null);
    assert.deepEqual(view.navigations, []);
  } finally {
    await finish(view, shell, releases);
  }
});

// The latest action wins: an `if (state.busyKey) return;` in profiles.js would refuse every other tile while a no-PIN pick's ask is
// out — up to the shell call's 15 s on a silent server.
test('a no-PIN pick\'s ask HELD (a silent server) — a press on ANOTHER tile takes over: the first ask is left (its spinner goes at once, its late 200 dropped in the shell), the new tile is asked and opens; a second press on the pending tile asks nothing more; a Remove in flight still refuses', async () => {
  const shell = fakeShell(['kid', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    tile(view, 'kid').press(); // labelled without a PIN: the ask is its mint (no design wait for it)
    await flush();
    assert.deepEqual(shell.posts, ['kid'], 'the Kid asked');
    tile(view, 'kid').press(); // the pending tile again: nothing more (its spinner is the busy sign)
    await flush();
    assert.deepEqual(shell.posts, ['kid'], 'a second press on the pending tile asks nothing more');
    assert.equal(tile(view, 'kid').busy, 'true');
    const releaseParent = shell.hold('activate', 'parent');
    releases.push(releaseParent);
    tile(view, 'parent').press();
    await flush();
    assert.deepEqual(shell.posts, ['kid', 'parent'], 'a press on ANOTHER tile takes over: the Parent asked (never refused while the Kid\'s ask is out)');
    assert.equal(tile(view, 'kid').busy, 'false', 'the Kid\'s ask left: its spinner goes at once');
    assert.equal(tile(view, 'parent').busy, 'true', 'the Parent\'s spinner now');
    releaseKid(); // the Kid's late 200: dropped (the user moved on)
    await flush();
    assert.equal(shell.state.activeProfileKey, null, 'the Kid\'s late answer installed nothing');
    assert.equal(tile(view, 'parent').busy, 'true', 'and never cleared the Parent\'s hold (a pick ends only its own)');
    releaseParent();
    await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
    assert.equal(session.current.phase, 'app', 'the app as the Parent');
    assert.equal(shell.state.activeProfileKey, 'parent', 'the shell agrees');
    assert.equal(ui.pads.length, 0, 'no pad');
    assert.deepEqual(ui.toasts, [], 'nothing of the left pick shown');
  } finally {
    await finish(view, shell, releases);
  }
});

// A locked branch that opened the pad straight from the lock would let any digits unlock a profile whose PIN an admin removed
// meanwhile: the server decides.
test('the LOCKED active profile (its pad cancelled) chosen again after an admin removed its PIN — decided by the server: ONE PIN-less re-mint, no pad, the app as that profile, the lock lifted and its "PIN" label gone', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'teen' });
  recorders();
  let view = null;
  try {
    await session.refresh();
    session.lock('teen', await shell.getState()); // (main.js: its pad cancelled while the shell still held its access)
    assert.equal(session.current.phase, 'profiles');
    assert.equal(session.current.locked, 'teen');
    shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = false; // the admin removed it (nothing told the device)
    view = mount();
    tile(view, 'teen').press();
    await until(() => session.current.phase === 'app' || ui.pads.length > 0, 3000, 'the app or a pad');
    await flush();
    assert.equal(ui.pads.length, 0, 'no pad: the PIN is gone (never the pad from the lock, which any digits unlock)');
    assert.deepEqual(shell.posts, ['reauth:teen'], 'ONE PIN-less re-mint (a PIN-less activate of the profile already active returns its dead token: auth.cjs activate)');
    assert.equal(session.current.phase, 'app', 'the app as the Teen');
    assert.equal(session.current.locked, null, 'the lock lifted');
    assert.equal(session.current.profiles.find((profile) => profile.key === 'teen').hasPin, false, 'its "PIN" label gone');
  } finally {
    await finish(view, shell, []);
  }
});

// Coverage: the locked profile's pad comes after the re-mint's answer (or at the design wait), never at once from the lock.
test('the locked profile that STILL has its PIN — its pad after the re-mint\'s refusal (403 pin_required: no token), its PIN takes it in; a SILENT server — the pad from the label at the design wait over the re-mint still out, its PIN waiting for that answer', async (t) => {
  const shell = fakeShell(['teen', 'parent'], { active: 'teen' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    session.lock('teen', await shell.getState());
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1, 3000, 'the pad after the refusal');
    assert.deepEqual(shell.posts, ['reauth:teen'], 'the PIN-less re-mint first, refused');
    assert.equal(shell.state.activeProfileKey, null, 'no token kept');
    await ui.pads[0].options.submit('1234');
    assert.deepEqual(shell.posts, ['reauth:teen', 'teen'], 'then the PIN\'s own activate');
    assert.equal(session.current.phase, 'app');
    assert.equal(session.current.locked, null);
    view.unmount();
    // A silent server: the pad at ASK_WAIT_MS over the re-mint still out.
    shell.state.activeProfileKey = 'teen';
    await session.refresh();
    session.lock('teen', await shell.getState());
    recorders();
    shell.posts.length = 0;
    const release = shell.hold('reauth', 'teen');
    releases.push(release);
    view = mount();
    const t0 = Date.now();
    tile(view, 'teen').press();
    await flush();
    assert.equal(ui.pads.length, 0, 'not at once');
    assert.equal(tile(view, 'teen').busy, 'true', 'the tile busy while the re-mint is out');
    await until(() => ui.pads.length === 1, 3000, 'the pad at the design wait');
    assert.ok(Date.now() - t0 >= 900, `at the design wait (${Date.now() - t0} ms)`);
    const typed = ui.pads[0].options.submit('1234');
    await flush();
    assert.deepEqual(shell.posts, ['reauth:teen'], 'the PIN waits for the re-mint\'s answer');
    release(); // its refusal
    await typed;
    assert.deepEqual(shell.posts, ['reauth:teen', 'teen'], 'then the PIN');
    assert.equal(session.current.phase, 'app');
  } finally {
    await finish(view, shell, releases);
  }
});

// Coverage: the locked re-pick's re-mint with a take-over. A locked profile labelled WITHOUT a PIN waits for its re-mint (its
// mint); another tile's press takes over, and the re-mint's late answer shows nothing and commits nothing.
test('a locked profile labelled without a PIN, its re-mint HELD — a press on another tile takes over (asked, the app as that profile); the late re-mint answer moves nothing (no pad, no commit)', async () => {
  const shell = fakeShell(['kid', 'parent'], { active: 'kid' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    session.lock('kid', await shell.getState());
    view = mount();
    const release = shell.hold('reauth', 'kid');
    releases.push(release);
    tile(view, 'kid').press();
    await flush();
    assert.equal(tile(view, 'kid').busy, 'true', 'the re-mint out: the tile busy');
    tile(view, 'parent').press();
    await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
    assert.equal(tile(view, 'kid')?.busy ?? 'false', 'false', 'the re-mint\'s spinner gone with the take-over');
    release(); // the Kid's re-mint answers late
    await flush();
    await flush();
    assert.equal(session.current.activeProfileKey, 'parent', 'the app stays on the Parent');
    assert.equal(ui.pads.length, 0, 'no pad');
    assert.deepEqual(ui.toasts, [], 'nothing shown');
  } finally {
    await finish(view, shell, releases);
  }
});

// The unlock's held pad has a cancel → leave (as a pick's pad has): a session.unlock that committed whenever the lock stood would let a
// CANCELLED pad still open the app when the re-mint answered 200. Both orders: the late answer AFTER the cancel, and BEFORE it.
test('the locked profile\'s re-mint HELD past the design wait, its pad CANCELLED — (after) the late 200 commits nothing: the picker stays, still locked; (before) the 200 before the cancel dismisses the untouched pad and opens the app', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'teen' });
  recorders();
  const releases = [];
  let view = null;
  try {
    // (The fake's `hasPin` is both the shell's label and the server's PIN: it is changed only once the press has read the label.)
    const removed = () => { shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = false; }; // an admin removed it
    await session.refresh();
    session.lock('teen', await shell.getState());
    let release = shell.hold('reauth', 'teen');
    releases.push(release);
    view = mount();
    tile(view, 'teen').press();
    await flush();
    removed();
    await until(() => ui.pads.length === 1, 3000, 'the label\'s pad at the design wait');
    ui.pads[0].cancel();
    await flush();
    release();
    await flush();
    await flush();
    assert.equal(session.current.phase, 'profiles', '(after) the late 200 commits nothing: the picker stays (the app never opens under the cancelled pad)');
    assert.equal(session.current.locked, 'teen', '(after) still locked');
    assert.equal(tile(view, 'teen').busy, 'false', '(after) no spinner');
    view.unmount();
    recorders();
    shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = true;
    await session.refresh();
    session.lock('teen', await shell.getState());
    release = shell.hold('reauth', 'teen');
    releases.push(release);
    view = mount();
    tile(view, 'teen').press();
    await flush();
    removed();
    await until(() => ui.pads.length === 1, 3000, 'the pad');
    release();
    await until(() => session.current.phase === 'app', 3000, '(before) the app');
    assert.equal(session.current.locked, null, '(before) the lock lifted');
  } finally {
    await finish(view, shell, releases);
  }
});

// Manage leaves the unlock too, not the asks only — else its hold would stand: every Remove refused and its pad over Manage at the
// design wait. Both orders.
test('Manage profiles opened while the locked profile\'s re-mint is out — (after) its hold ends at once (the tile free, no pad over Manage at the design wait, Remove acts at once) and its late refusal opens nothing; (before) the refusal before Manage brings its pad', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'teen' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    session.lock('teen', await shell.getState());
    const release = shell.hold('reauth', 'teen');
    releases.push(release);
    view = mount();
    tile(view, 'teen').press();
    await flush();
    button(view, 'Manage profiles')();
    await flush();
    assert.equal(tile(view, 'teen').busy, 'false', '(after) the unlock\'s spinner goes with Manage (its hold never stands)');
    await new Promise((resolve) => setTimeout(resolve, 1200));
    assert.equal(ui.pads.length, 0, '(after) no pad over Manage at the design wait');
    tile(view, 'parent').press(); // Remove
    await flush();
    assert.equal(ui.confirms.length, 1, '(after) Remove acts at once');
    ui.confirms[0].answer(false);
    release(); // the re-mint's late refusal (the PIN kept)
    await flush();
    await flush();
    assert.equal(ui.pads.length, 0, '(after) its late answer opens no pad');
    assert.equal(session.current.phase, 'profiles');
    view.unmount();
    recorders();
    shell.state.activeProfileKey = 'teen';
    await session.refresh();
    session.lock('teen', await shell.getState());
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1, 3000, '(before) the refusal\'s pad');
    assert.equal(button(view, 'Manage profiles') !== null, true);
  } finally {
    await finish(view, shell, releases);
  }
});

// main.js's route change must abandon the unlock too, not the asks only: else the unlock still commits the app (a 200) or refreshes
// into the picker's phase (a refusal), and main.js pulls the Add profile / Change server form back. Both orders.
test('the picker LEFT (Add profile / Change server: main.js abandons the asks on the route change) while the locked profile\'s re-mint is out — (after) its late answer commits NOTHING, a 200 or a refusal; (before) the 200 before the leave opens the app', async () => {
  const shell = fakeShell(['kid', 'parent'], { active: 'kid' });
  recorders();
  const releases = [];
  let view = null;
  try {
    for (const answer of ['200', 'refusal']) {
      shell.state.activeProfileKey = 'kid';
      shell.state.profiles.find((profile) => profile.key === 'kid').hasPin = answer === 'refusal';
      await session.refresh();
      session.lock('kid', await shell.getState());
      const release = shell.hold('reauth', 'kid');
      releases.push(release);
      view = mount();
      tile(view, 'kid').press();
      await flush();
      view.unmount();
      session.abandonAsks(); // (main.js: router 'change' away from the picker)
      let commits = 0;
      const off = session.state.subscribe(() => { commits += 1; });
      release();
      await flush();
      await flush();
      off();
      assert.equal(commits, 0, `(after, ${answer}) the left re-mint's late answer commits nothing (not ${answer === '200' ? 'the app' : 'its refresh'} — the form pulled back)`);
      assert.equal(session.current.locked, 'kid', `(after, ${answer}) the lock as it was`);
    }
    shell.state.activeProfileKey = 'kid';
    shell.state.profiles.find((profile) => profile.key === 'kid').hasPin = false;
    await session.refresh();
    session.lock('kid', await shell.getState());
    const release = shell.hold('reauth', 'kid');
    releases.push(release);
    view = mount();
    tile(view, 'kid').press();
    await flush();
    release();
    await until(() => session.current.phase === 'app', 3000, '(before) the app');
  } finally {
    await finish(view, shell, releases);
  }
});

// (The fake answers as the shell does: a re-mint's 200 after another choice is `superseded` — electron/auth.cjs, and in
// tests/shell-accounts.test.cjs the case "a re-mint the user LEFT installs nothing …"; here the renderer's abandonment is the second
// guard, so a renderer without it passes too.) The take-over in BOTH orders (the take-over case above released only after).
test('take-over in BOTH orders — the locked profile\'s re-mint answers 200 BEFORE the other profile\'s commit (the natural order: it was sent first) and AFTER it — the app as the profile pressed LAST, never the left one; no pad; one POST each', async () => {
  const shell = fakeShell(['kid', 'parent'], { active: 'kid' });
  recorders();
  const releases = [];
  let view = null;
  try {
    for (const order of ['before', 'after']) {
      shell.state.activeProfileKey = 'kid';
      shell.posts.length = 0;
      await session.refresh();
      session.lock('kid', await shell.getState());
      const releaseKid = shell.hold('reauth', 'kid');
      const releaseParent = shell.hold('activate', 'parent');
      releases.push(releaseKid, releaseParent);
      view = mount();
      tile(view, 'kid').press();
      await flush();
      tile(view, 'parent').press();
      await flush();
      assert.equal(tile(view, 'kid').busy, 'false', `(${order}) the take-over: the Kid's spinner gone`);
      if (order === 'before') {
        releaseKid();
        await flush();
        await flush();
        assert.equal(session.current.phase, 'profiles', '(before) the Kid\'s late 200 commits nothing while the Parent\'s ask is out');
        releaseParent();
        await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
      } else {
        releaseParent();
        await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
        releaseKid();
        await flush();
        await flush();
      }
      assert.equal(session.current.activeProfileKey, 'parent', `(${order}) the app as the Parent`);
      assert.equal(session.current.phase, 'app');
      assert.equal(ui.pads.length, 0, `(${order}) no pad`);
      assert.deepEqual(shell.posts, ['reauth:kid', 'parent'], `(${order}) the left re-mint's POST + the Parent's ask`);
      view.unmount();
    }
  } finally {
    await finish(view, shell, releases);
  }
});

// A lock can outlive the shell's access (a renewal's 403 that landed once its pad was cancelled — main.js handleAuthRequired leaves a
// locked profile to the picker). A re-pick that re-minted would find no access: { ok: false } at once, NOTHING sent — the pad from
// that earlier answer, which any digits unlock after an admin's removal.
test('a lock the shell no longer backs (its access ended after the lock) — the re-pick is an ordinary pick, asked of the server: ONE PIN-less ask → its pad on pin_required; the PIN removed meanwhile → in, no pad', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'teen' });
  recorders();
  let view = null;
  try {
    await session.refresh();
    session.lock('teen', await shell.getState());
    shell.state.activeProfileKey = null; // the renewal's 403 landed after the lock: the shell's access ended (nothing re-read)
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1 || session.current.phase === 'app', 3000, 'an answer shown');
    assert.deepEqual(shell.posts, ['teen'], 'asked of the server: ONE PIN-less ask (never the pad from the earlier answer with nothing asked)');
    assert.equal(ui.pads.length, 1, 'its pad on pin_required');
    view.unmount();
    recorders();
    shell.posts.length = 0;
    shell.state.activeProfileKey = 'teen';
    await session.refresh();
    session.lock('teen', await shell.getState());
    shell.state.activeProfileKey = null;
    shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = false; // and an admin removed its PIN
    view = mount();
    tile(view, 'teen').press();
    await until(() => session.current.phase === 'app' || ui.pads.length > 0, 3000, 'the app');
    assert.equal(ui.pads.length, 0, 'no pad: the PIN is gone');
    assert.deepEqual(shell.posts, ['teen'], 'ONE PIN-less ask');
    assert.equal(session.current.activeProfileKey, 'teen', 'in');
  } finally {
    await finish(view, shell, []);
  }
});

// The OTHER order of the pick's held-answer cases above (every held-answer case runs in BOTH orders): (1) the pick's pad over a held
// ask, its answer BEFORE any leave — the other order of "the pick's pad over a held ask CANCELLED" (the late answer after the cancel).
// (2) a take-over, the left ask's late 200 AFTER the other profile's commit — the other order of the take-over case's "late 200 before
// the Parent's commit".
test('both orders: (1) the pick\'s pad over a held ask — its answer BEFORE any leave: (1a) a 403 keeps the untouched pad and its PIN takes the profile in; (1b) a 200 (the PIN removed) dismisses the untouched pad and the app opens; (2) a take-over — the left ask\'s late 200 AFTER the other profile\'s commit moves nothing', async () => {
  const shell = fakeShell(['teen', 'kid', 'parent']);
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    let release = shell.hold('activate', 'teen');
    releases.push(release);
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1, 4000, '(1a) the pad at the design wait');
    release(); // its 403 lands while the pad is untouched
    await flush();
    assert.equal(ui.pads.length, 1, '(1a) the late 403 keeps the untouched pad (one pad)');
    assert.equal(ui.pads[0].closedByView, false, '(1a) not dismissed');
    await ui.pads[0].options.submit('1234');
    assert.equal(session.current.activeProfileKey, 'teen', '(1a) its PIN takes the Teen in');
    view.unmount();
    recorders();
    shell.state.activeProfileKey = null;
    await session.refresh();
    release = shell.hold('activate', 'teen');
    releases.push(release);
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1, 4000, '(1b) the pad at the design wait');
    shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = false; // removed on the server (the label already read)
    release(); // its 200 lands while the pad is untouched
    await until(() => session.current.activeProfileKey === 'teen', 3000, '(1b) the app as the Teen');
    await flush();
    assert.equal(ui.pads[0].closedByView, true, '(1b) the untouched pad dismissed');
    assert.equal(ui.pads.length, 1, '(1b) no second pad');
    view.unmount();
    recorders();
    shell.state.activeProfileKey = null;
    await session.refresh();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    view = mount();
    tile(view, 'kid').press(); // labelled without a PIN: its ask held
    await flush();
    tile(view, 'parent').press(); // the take-over (its ask answered at once)
    await until(() => session.current.activeProfileKey === 'parent', 3000, '(2) the Parent in');
    releaseKid(); // the left Kid's late 200 AFTER the Parent's commit
    await flush();
    await flush();
    assert.equal(session.current.activeProfileKey, 'parent', '(2) the left ask\'s late 200 after the commit moves nothing');
    assert.equal(shell.state.activeProfileKey, 'parent', '(2) the shell agrees');
    assert.equal(ui.pads.length, 0, '(2) no pad');
  } finally {
    await finish(view, shell, releases);
  }
});

// A take-over is session.ask's — the new pick REGISTERED first, then the pending one left with its drop AT ONCE (the shell hears the
// leave before the left ask's answer) — so a take-over is no chain end (no leaveSwitch), and the left ask's late 200 installs nothing.
test('the take-over: the pending pick left with its drop at once, the new one registered first — no chain end; the late 200 installs nothing', async () => {
  const shell = fakeShell(['kid', 'parent', 'teen'], { active: 'teen' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    tile(view, 'kid').press();
    await flush();
    const releaseParent = shell.hold('activate', 'parent');
    releases.push(releaseParent);
    tile(view, 'parent').press();
    await flush();
    assert.deepEqual(shell.settles, [['kid', false]], 'the Kid\'s activation dropped at the take-over, before its answer');
    assert.deepEqual(shell.switchLeaves, [], 'a take-over is no chain end (no leaveSwitch)');
    assert.equal(tile(view, 'kid').busy, 'false');
    releaseKid();
    await flush();
    assert.equal(shell.state.activeProfileKey, 'teen', 'the Kid\'s late 200 installed nothing');
    releaseParent();
    await until(() => session.current.activeProfileKey === 'parent', 3000, 'the Parent in');
    assert.deepEqual(shell.switchLeaves, [], 'taken: no chain end');
    assert.equal(ui.pads.length, 0);
  } finally {
    await finish(view, shell, releases);
  }
});

// A press that asks NOTHING while a pick is pending (the unlocked in-use tile → Home; a signed-out tile → its sign-in): the pending
// pick is LEFT at the press itself, its drop sent synchronously — never later at the route guard, where its 200 could still claim and
// open the app.
test('a press that asks nothing (the in-use tile, a signed-out tile) leaves the pending pick AT the press: its drop sent synchronously', async () => {
  for (const [label, press, keys] of [
    ['the unlocked in-use tile', 'parent', ['kid', 'parent']],
    ['a signed-out tile', 'gone', ['kid', 'parent', 'gone']],
  ]) {
    PROFILES.gone = { key: 'gone', displayName: 'Gone', hasPin: false, remembered: false };
    const shell = fakeShell(keys, { active: 'parent' });
    recorders();
    const releases = [];
    let view = null;
    try {
      await session.refresh();
      view = mount();
      releases.push(shell.hold('activate', 'kid'));
      tile(view, 'kid').press();
      await flush();
      assert.deepEqual(shell.settles, [], `${label}: the Kid pending`);
      tile(view, press).press(); // (synchronously, before any await)
      assert.deepEqual(shell.settles, [['kid', false]], `${label}: the pending pick left with its drop AT the press`);
      await flush();
      assert.equal(shell.posts.filter((key) => key === press).length, 0, `${label}: nothing asked for it`);
    } finally {
      delete PROFILES.gone;
      await finish(view, shell, releases);
    }
  }
});

// The LOCKED in-use tile's re-pick (`locked === K`) DOES ask (session.unlock → session.ask with relock), so its press over a pending
// pick is a TAKE-OVER (register first: a take-over never empties the slot), never a chain end. Three legs together: the pending
// pick's activation dropped AT the press, 0 leaveSwitch before the unlock's answer (no chain end mid-take-over), and the pending
// pick's late 200 landing DURING the lock's re-read (profiles.js `await session.refresh()` before the unlock) installs nothing.
test('the LOCKED in-use tile pressed over a pending pick is a take-over: the drop AT the press, no chain end before the unlock\'s answer, the left pick\'s late 200 during the lock\'s re-read installs nothing', async () => {
  const shell = fakeShell(['kid', 'teen'], { active: 'teen' });
  shell.state.profiles.find((profile) => profile.key === 'teen').hasPin = false; // (labelled and answered PIN-less: no pad leg here)
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    session.lock('teen', await shell.getState()); // (main.js: its pad cancelled while the shell still held its access)
    view = mount();
    const releaseKid = shell.hold('activate', 'kid');
    releases.push(releaseKid);
    tile(view, 'kid').press();
    await flush();
    assert.deepEqual(shell.settles, [], 'the Kid pending');
    // The lock's re-read (the press's `await session.refresh()`) held, and the re-mint held.
    const getState = shell.getState;
    let releaseRead = null;
    shell.getState = () => new Promise((resolve) => { releaseRead = resolve; }).then(() => { shell.getState = getState; return getState(); });
    releases.push(() => releaseRead?.());
    releases.push(shell.hold('reauth', 'teen'));
    tile(view, 'teen').press(); // (synchronously, before any await)
    assert.deepEqual(shell.settles, [['kid', false]], 'the Kid\'s activation dropped AT the press');
    assert.deepEqual(shell.switchLeaves, [], 'the locked re-pick asks — no chain end at the press');
    releaseKid(); // the Kid's 200 lands DURING the lock's re-read
    await flush();
    assert.equal(shell.state.activeProfileKey, 'teen', 'the Kid\'s late 200 installed nothing');
    assert.notEqual(session.current.activeProfileKey, 'kid');
    assert.deepEqual(shell.switchLeaves, [], 'no chain end during the re-read');
    releaseRead();
    await flush();
    assert.ok(shell.posts.includes('reauth:teen'), 'the unlock\'s PIN-less re-mint is out');
    assert.deepEqual(shell.switchLeaves, [], 'no chain end before the unlock\'s answer');
    releases.at(-1)(); // the re-mint answers: the PIN is gone → in
    await until(() => session.current.locked === null && session.current.activeProfileKey === 'teen', 3000, 'the lock lifted');
    assert.deepEqual(shell.switchLeaves, [], 'taken: no chain end');
    assert.equal(ui.pads.length, 0);
  } finally {
    await finish(view, shell, releases);
  }
});

// ---- The picker's three pad sites through core/auth-pad.js -----------------------------------------------------------------------

// Every auth pad mounts in #layer-modal at PRIORITY.MODAL (500) — never in #layer-overlay at DIALOG (300), under a MODAL in-use pad and
// the player (a PiP film's layer takes the keys). ONE test per site, so a failing leg never hides the next; each pad found by its OWNER,
// with the profile's name.
for (const site of ['pin_required pick pad', 'held pick pad', 'Remove pad']) {
  test(`openAuthPad at the picker's ${site}: in #layer-modal at PRIORITY.MODAL, owned by Teen`, async () => {
    const shell = fakeShell(['teen', 'parent']);
    recorders();
    const releases = [];
    let view = null;
    try {
      await session.refresh();
      view = mount();
      if (site === 'held pick pad') releases.push(shell.hold('activate', 'teen'));
      if (site === 'Remove pad') {
        button(view, 'Manage profiles')();
        await flush();
      }
      tile(view, 'teen').press();
      if (site === 'Remove pad') {
        await until(() => ui.confirms.length === 1, 2000, 'the confirm sheet');
        ui.confirms[0].answer(true);
      }
      await until(() => ui.pads.length === 1, 4000, `${site}: its pad`);
      const { options } = ui.pads[0];
      assert.equal(options.container?.id, 'layer-modal', `${site}: #layer-modal (never #layer-overlay)`);
      assert.equal(options.priority, 500, `${site}: PRIORITY.MODAL (never DIALOG 300)`);
      assert.equal(options.profile?.key, 'teen', `${site}: the pad's owner is Teen (a pad is found by its owner)`);
      assert.equal(options.profile?.displayName, 'Teen', `${site}: the owner's name`);
    } finally {
      await finish(view, shell, releases);
    }
  });
}

// At the pick site: the pin_required pad's entry is KEPT (the pad stage) and its pad's close decides — cancelled → the entry LEFT
// (one chain end: afterUser's leaveSwitch); unlocked → taken (none). An entry dropped at pin_required, under a raw openPinPad, would
// send no close at the cancel.
test('the pick\'s pin_required pad: cancelled → its kept entry LEFT, ONE leaveSwitch; then its PIN taken → the app, no second close', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'parent' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 1, 4000, 'the pad on pin_required');
    assert.deepEqual(shell.switchLeaves, [], 'the pad stage is no chain end');
    assert.equal(tile(view, 'teen').busy, 'false', 'no spinner under the kept entry\'s pad (its ask is answered)');
    ui.pads[0].cancel();
    await flush();
    assert.equal(shell.switchLeaves.length, 1, 'the cancel LEFT the pick: its chain\'s one close (afterUser)');
    tile(view, 'teen').press();
    await until(() => ui.pads.length === 2, 4000, 'the pad again');
    await ui.pads[1].type('1111');
    await flush();
    assert.equal(session.current.activeProfileKey, 'teen', 'the PIN\'s take');
    assert.equal(shell.switchLeaves.length, 1, 'taken: no second close');
    assert.equal(session.asking('teen'), null, 'no entry left in the slot');
  } finally {
    await finish(view, shell, releases);
  }
});

// The Remove pad over a LATE read (profiles-model.js), digits typed (its held submit waits on the read), then Escape; the read then
// says no PIN is needed — nothing is removed (a held submit that lived on past its pad would admit → forget: the Teen removed after the
// cancel). The Remove entry's cancel ends its chain once.
test('the Remove pad over a late read: digits typed, Escape, the read says no PIN — NOTHING removed; one close', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'parent' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    button(view, 'Manage profiles')();
    await flush();
    const releaseRead = shell.hold('read', 'teen');
    releases.push(releaseRead);
    tile(view, 'teen').press();
    await until(() => ui.confirms.length === 1, 2000, 'the confirm sheet');
    ui.confirms[0].answer(true);
    await until(() => ui.pads.length === 1, 4000, 'the held Remove pad at the design wait');
    const typed = ui.pads[0].type('9999'); // (held on the read)
    await flush();
    ui.pads[0].cancel(); // Escape
    await flush();
    shell.state.profiles.find((p) => p.key === 'teen').hasPin = false; // (an admin removed the PIN: the read says none is needed)
    releaseRead();
    await typed;
    await flush();
    await new Promise((resolve) => setTimeout(resolve, 50));
    await flush();
    assert.deepEqual(shell.forgets, [], 'a cancelled Remove removes nothing (the held submit died with its pad)');
    assert.ok(shell.state.profiles.some((p) => p.key === 'teen'), 'the Teen stays');
    assert.equal(shell.switchLeaves.length, 1, 'the Remove entry\'s cancel: its chain\'s one close');
  } finally {
    await finish(view, shell, releases);
  }
});

// At the Remove site, its PIN (unlocked → taken): the Remove entry (session.intent('remove')) ends with its take — removed, no entry
// left in the slot (a zombie would hold the next press's chain), no un-taken close.
test('the Remove pad\'s PIN (unlocked): the Teen removed, its Remove entry ENDED (no zombie in the user slot), no close', async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'parent' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    button(view, 'Manage profiles')();
    await flush();
    tile(view, 'teen').press();
    await until(() => ui.confirms.length === 1, 2000, 'the confirm sheet');
    ui.confirms[0].answer(true);
    await until(() => ui.pads.length === 1, 4000, 'the Remove pad');
    await ui.pads[0].type('1111');
    await until(() => shell.forgets.length === 1, 3000, 'the Teen forgotten');
    await flush();
    assert.equal(session.asking('teen'), null, 'the Remove entry ended with its take');
    assert.deepEqual(shell.switchLeaves, [], 'a taken Remove sends no un-taken close');
  } finally {
    await finish(view, shell, releases);
  }
});

// ---- The locked re-pick's take-over chain, its UN-taken ends. The quiet leave empties the user slot during the lock's re-read; the unlock's ask then starts the chain object anew.
// Whatever the shape, the WHOLE take-over chain (the Kid's pick + the Teen's re-pick) closes with exactly ONE leaveSwitch, and nothing is
// left live in the registry. Legs: the re-mint refused (the PIN kept) then Escape on its pad, with the Kid's late 200 in both orders;
// Manage opened during the lock's re-read.
test('the locked re-pick\'s take-over chain ending UN-taken — the re-mint refused then Escape (the Kid\'s late 200 in both orders), and Manage during the re-read — exactly ONE leaveSwitch for the whole chain, no live entry after', async () => {
  for (const leg of ['refused, the Kid\'s 200 during the re-read', 'refused, the Kid\'s 200 after the refusal', 'Manage during the re-read']) {
    const shell = fakeShell(['kid', 'teen'], { active: 'teen' });
    recorders();
    const releases = [];
    let view = null;
    try {
      await session.refresh();
      session.lock('teen', await shell.getState()); // (main.js: its pad cancelled while the shell still held its access)
      view = mount();
      const releaseKid = shell.hold('activate', 'kid');
      releases.push(releaseKid);
      tile(view, 'kid').press();
      await flush();
      const getState = shell.getState;
      let releaseRead = null;
      shell.getState = () => new Promise((resolve) => { releaseRead = resolve; }).then(() => { shell.getState = getState; return getState(); });
      releases.push(() => releaseRead?.());
      const releaseRemint = shell.hold('reauth', 'teen');
      releases.push(releaseRemint);
      tile(view, 'teen').press(); // the take-over: the Kid left quietly AT the press (its drop), the lock re-read (held)
      assert.deepEqual(shell.settles, [['kid', false]], `${leg}: the Kid's drop at the press`);
      if (leg === 'Manage during the re-read') {
        button(view, 'Manage profiles')();
        await flush();
      }
      if (leg === 'refused, the Kid\'s 200 during the re-read') releaseKid();
      releaseRead();
      await flush();
      releaseRemint(); // the Teen's PIN is kept: refused (403 pin_required → nobody active)
      await flush();
      await flush();
      if (leg === 'refused, the Kid\'s 200 after the refusal') releaseKid();
      await flush();
      for (const pad of ui.pads) pad.cancel(); // Escape on whatever pad the refusal brought
      await flush();
      await flush();
      assert.equal(shell.switchLeaves.length, 1, `${leg}: exactly ONE leaveSwitch for the whole take-over chain (${JSON.stringify(shell.switchLeaves)})`);
      assert.equal(session.asking('kid'), null, `${leg}: no live Kid entry`);
      assert.equal(session.asking('teen'), null, `${leg}: no live Teen entry`);
      assert.notEqual(shell.state.activeProfileKey, 'kid', `${leg}: the Kid's late 200 installed nothing`);
    } finally {
      await finish(view, shell, releases);
    }
  }
});

// The REAL picker and the REAL session.js, with the exact strings shown (the items below are this case's checks).
// A CURRENT pick's mint answered `superseded` by the SHELL (nobody left it: auth.cjs stillChosen after a server fact) is re-read: K listed and
// signed in → switch_failed with NO message, so the caller's own fallback is what shows — item 3: the toast "Couldn’t switch to ⟨K⟩." (the
// shown text is toast.js toastError's `error.message || fallback`), on a pad "Couldn’t unlock this profile." (pin-pad-model.js `failed`) with
// the pad KEPT; never "Another choice was made meanwhile."; item 2: unlisted → "⟨K⟩ can’t be used on this device any more." once and the
// pad CLOSED by its leave (item 6); item 1: signed out → sign-in with reason=expired, once; item 4: afterUser's ONE leaveSwitch, sent by
// the discharge of the profile in use; item 5: 0 extra POST (no re-ask).
const { failed: padFailed, createPinState: createPadState } = await import('../../renderer/js/components/pin-pad-model.js');
const toastText = (args) => (args[0] instanceof Error || (args[0] && typeof args[0] === 'object') ? (args[0].message || args[1]) : args[0]);
const recordCloses = (shell) => {
  const real = shell.leaveSwitch;
  shell.closesBy = [];
  shell.leaveSwitch = async (...args) => {
    shell.closesBy.push(session.renewalOf?.(session.current.activeProfileKey)?.kind ?? null);
    return real(...args);
  };
};
const supersedeOnce = (shell, key, { withPin = false, fact = null } = {}) => {
  const real = shell.activate;
  let done = false;
  shell.activate = async (k, pin, options) => {
    if (k === key && !done && (withPin ? pin !== undefined && pin !== null : true)) {
      done = true;
      shell.posts.push(k);
      fact?.(shell);
      throw { code: 'superseded', message: 'Another choice was made meanwhile.' }; // (the shell's stillChosen in auth.cjs)
    }
    return real(k, pin, options);
  };
};

test('a CURRENT pick answered `superseded` by the shell — listed and signed in → exactly "Couldn’t switch to Kid." once; unlisted → exactly "Kid can’t be used on this device any more." once; one POST, afterUser\'s one close by the Parent\'s discharge, the tile usable', async () => {
  for (const leg of ['listed', 'unlisted']) {
    const shell = fakeShell(['kid', 'parent'], { active: 'parent' });
    recorders();
    recordCloses(shell);
    supersedeOnce(shell, 'kid', { fact: leg === 'unlisted' ? (sh) => { sh.state.profiles = sh.state.profiles.filter((p) => p.key !== 'kid'); } : null });
    let view = null;
    try {
      await session.refresh();
      view = mount();
      tile(view, 'kid').press();
      await until(() => ui.toasts.length > 0, 4000, `${leg}: the word`);
      await flush();
      const want = leg === 'listed' ? 'Couldn’t switch to Kid.' : 'Kid can’t be used on this device any more.';
      assert.deepEqual(ui.toasts.map(toastText), [want], `${leg}: item ${leg === 'listed' ? 3 : 2} — exactly ONE word, the exact text`);
      assert.equal(shell.posts.filter((k) => k === 'kid').length, 1, `${leg}: item 5 — exactly one POST for Kid (no re-ask)`);
      assert.deepEqual(shell.closesBy, ['discharge'], `${leg}: item 4 — afterUser's ONE leaveSwitch, sent by the Parent's discharge (the profile in use)`);
      assert.equal(ui.pads.length, 0, `${leg}: no pad`);
      if (leg === 'listed') assert.equal(tile(view, 'kid').busy, 'false', `${leg}: the tile usable at once`);
      else assert.equal(tile(view, 'kid'), undefined, `${leg}: the re-listed picker (no Kid tile)`);
    } finally {
      await finish(view, shell, []);
    }
  }
});

test('the pad\'s own PIN answered `superseded` by the shell — listed and signed in → the pad KEPT with exactly "Couldn’t unlock this profile."; unlisted → the pad CLOSED by its leave and exactly "Teen can’t be used on this device any more." once; signed out → the pad CLOSED, sign-in with reason=expired', async () => {
  for (const leg of ['listed', 'unlisted', 'signed out']) {
    const shell = fakeShell(['teen', 'parent'], { active: 'parent' });
    recorders();
    recordCloses(shell);
    const fact = leg === 'unlisted' ? (sh) => { sh.state.profiles = sh.state.profiles.filter((p) => p.key !== 'teen'); }
      : leg === 'signed out' ? (sh) => { sh.state.profiles = sh.state.profiles.map((p) => (p.key === 'teen' ? { ...p, remembered: false } : p)); } : null;
    supersedeOnce(shell, 'teen', { withPin: true, fact });
    let view = null;
    try {
      await session.refresh();
      view = mount();
      tile(view, 'teen').press();
      await until(() => ui.pads.length === 1, 4000, `${leg}: the pad on pin_required`);
      const pad = ui.pads[0];
      let closed = false;
      const error = await pad.options.submit('1111').then(() => null, (e) => e); // (the pad's submit, as pin-pad.js runs it)
      if (error && pad.options.leave?.(error) === true) closed = true; // (the pad's way out: closed by its leave)
      await flush();
      await flush();
      assert.ok(error, `${leg}: precondition — the pad's PIN was refused`);
      assert.equal(shell.posts.filter((k) => k === 'teen').length, 2, `${leg}: item 5 — the ask and the PIN: no re-ask`);
      if (leg === 'listed') {
        assert.equal(closed, false, `${leg}: item 6 — switch_failed is NOT a way out: the pad is KEPT`);
        assert.equal(padFailed(createPadState(), error, 0).message, 'Couldn’t unlock this profile.', `${leg}: item 3 — the pad shows exactly "Couldn’t unlock this profile." (never the shell's "Another choice was made meanwhile.")`);
        assert.deepEqual(ui.toasts.map(toastText), [], `${leg}: no toast (the pad carries the word)`);
      } else {
        assert.equal(closed, true, `${leg}: item 6 — the pad CLOSED by its leave (a pad is never a dead end)`);
        if (leg === 'unlisted') assert.deepEqual(ui.toasts.map(toastText), ['Teen can’t be used on this device any more.'], `${leg}: item 2 — exactly ONE word, the exact text`);
        else {
          assert.deepEqual(ui.toasts.map(toastText), [], `${leg}: no toast (sign-in's screen carries the word)`);
          const signin = view.navigations.filter((n) => n[0] === '/connect' && n[1]?.query?.reason === 'expired');
          assert.equal(signin.length, 1, `${leg}: item 1 — sign-in with reason=expired, once`);
        }
      }
    } finally {
      await finish(view, shell, []);
    }
  }
});

// The Remove pad's `leave` (views/profiles.js's openAuthPad line). The Remove PIN answered 403 forbidden (this device may no longer
// use the profile: the shell relists it away) or 401 needs_auth (its sign-in ended): no PIN can mend either, so the pad CLOSES — never a dead end
// (profiles-model.js removeProfile) — and the removal the user confirmed goes on without a PIN: "Removed Teen from this device" once; needs_auth
// then lands sign-in with the device-end word (reason=expired). Without the leave, the pad stays up.
for (const answer of ['forbidden', 'needs_auth']) test(`the Remove pad's PIN answered ${answer} — the pad CLOSES (its leave: no PIN can mend it) and the confirmed removal goes on without a PIN, once`, async () => {
  const shell = fakeShell(['teen', 'parent'], { active: 'parent' });
  recorders();
  const releases = [];
  let view = null;
  try {
    await session.refresh();
    view = mount();
    const activate = shell.activate;
    // (As auth.cjs answers the Remove's PIN check: 403 forbidden → the shell relists the profile away; 401 → its sign-in forgotten, listed signed out.)
    shell.activate = async (key, pin, options) => {
      if (key !== 'teen' || !pin) return activate(key, pin, options);
      shell.posts.push('teen:pin');
      if (answer === 'forbidden') {
        shell.state.profiles = shell.state.profiles.filter((profile) => profile.key !== 'teen');
        throw { code: 'forbidden', message: 'This device cannot use that profile.' };
      }
      shell.state.profiles = shell.state.profiles.map((profile) => (profile.key === 'teen' ? { ...profile, remembered: false } : profile));
      throw { code: 'needs_auth', message: 'Sign in again to use this profile.' };
    };
    button(view, 'Manage profiles')();
    await flush();
    tile(view, 'teen').press();
    await until(() => ui.confirms.length === 1, 2000, 'the confirm sheet');
    ui.confirms[0].answer(true);
    await until(() => ui.pads.length === 1, 4000, 'the Remove pad');
    await ui.pads[0].type('1111');
    await until(() => shell.forgets.length === 1, 2000, `${answer}: the pad closed by its leave and the confirmed removal went on (else a dead-end pad)`);
    await flush();
    assert.equal(ui.pads.length, 1, `${answer}: one pad, never a second`);
    assert.equal(shell.posts.filter((x) => x === 'teen:pin').length, 1, `${answer}: one PIN check`);
    assert.deepEqual(shell.forgets, ['teen'], `${answer}: the Teen forgotten once, without a PIN`);
    const removed = ui.toasts.filter((x) => typeof x[0] === 'string' && x[0] === 'Removed Teen from this device').length;
    assert.equal(removed, 1, `${answer}: exactly one "Removed Teen from this device"`);
    const signIn = view.navigations.filter(([to, options]) => to === '/connect' && options?.query?.step === 'signin' && options?.query?.reason === 'expired').length;
    assert.equal(signIn, answer === 'needs_auth' ? 1 : 0, `${answer}: ${answer === 'needs_auth' ? 'sign-in with the device-end word, once' : 'no sign-in'}`);
    assert.equal(session.asking('teen'), null, `${answer}: the Remove entry ended`);
  } finally {
    await finish(view, shell, releases);
  }
});
