// Sign-in for a returning profile (views/connect-model.js): its user name prefilled, focus on Password.
import test from 'node:test';
import assert from 'node:assert/strict';
import { signInAutofocus, prefillUsername } from '../../renderer/js/views/connect-model.js';
import * as connectModel from '../../renderer/js/views/connect-model.js';

test('initial focus: Password for a returning profile, User name otherwise', () => {
  assert.equal(signInAutofocus({ key: 'pa', displayName: 'Household Adult' }), 'password');
  assert.equal(signInAutofocus(null), 'username');
  assert.equal(signInAutofocus(undefined), 'username');
});

test('the hint fills an empty user name only, and only with a plausible one', () => {
  assert.equal(prefillUsername({ username: 'household-adult' }), 'household-adult');
  assert.equal(prefillUsername({ username: '  household-adult ' }, ''), 'household-adult');
  assert.equal(prefillUsername({ username: 'household-adult' }, 'typed-first'), 'typed-first', 'never over what was typed');
  assert.equal(prefillUsername(null), '');
  assert.equal(prefillUsername({ username: 42 }), '');
  assert.equal(prefillUsername({ username: 'a'.repeat(65) }), '');
  assert.equal(prefillUsername({ username: 'bad\nname' }), '');
});

// handOffNotice. The behavioural control is the Electron case in
// tests/player-signout-electron.test.mjs, the case where a pick's ask meets a 401 (the device's sign-in ended): sign-in with the
// device-end word as a neutral notice, no field marked invalid (never the word as a field error, the password field aria-invalid).
test('a hand-off to sign-in because this device\'s sign-in ended says the app\'s one device-end word as a NOTICE (never an error); any other hand-off says nothing', () => {
  const { handOffNotice, DEVICE_END_WORD } = connectModel;
  assert.equal(DEVICE_END_WORD, 'Your session on this device ended. Sign in again to continue.', 'the one string');
  assert.equal(handOffNotice('expired'), DEVICE_END_WORD);
  for (const other of [undefined, null, '', 'signout', 'EXPIRED']) assert.equal(handOffNotice(other), null, String(other));
});

// A notice set once at the mount and cleared only by a sign-in submit would stay after Change → another server (no remount:
// main.js keeps /connect?step=signin mounted for that server's 'signin' commit), and the new server's sign-in would say this
// device's session there had ended. The REAL view,
// mounted with a fake router ctx, its render read as data (as tests/renderer/profiles-picker.test.mjs); its focus and motion helpers
// are no-ops for this module's imports only (a resolve hook); the shell is a fake bridge.
test('the device-end notice belongs to the sign-in it came with — shown on that sign-in; after "Change" and a connect to another server (its sign-in follows in the same mount) no notice', async () => {
  const nodeModule = await import('node:module');
  const CONNECT = '/renderer/js/views/connect.js';
  const STUBS = {
    '../core/focus.js': 'export const focusElement = () => {};',
    '../core/motion.js': 'export const alignToDeviceGrid = () => {};',
  };
  if (typeof nodeModule.registerHooks === 'function') {
    nodeModule.registerHooks({
      resolve(specifier, context, nextResolve) {
        const stub = context.parentURL?.endsWith(CONNECT) ? STUBS[specifier] : undefined;
        if (stub) return { url: `data:text/javascript,${encodeURIComponent(stub)}`, shortCircuit: true };
        return nextResolve(specifier, context);
      },
    });
  } else {
    nodeModule.register(`data:text/javascript,${encodeURIComponent(`const STUBS = ${JSON.stringify(STUBS)};
export async function resolve(specifier, context, nextResolve) {
  const stub = context.parentURL?.endsWith(${JSON.stringify(CONNECT)}) ? STUBS[specifier] : undefined;
  if (stub) return { url: 'data:text/javascript,' + encodeURIComponent(stub), shortCircuit: true };
  return nextResolve(specifier, context);
}`)}`);
  }
  // lit-html reads a few DOM globals when it loads; nothing here renders to a DOM.
  globalThis.document ??= { createTreeWalker: () => ({}), createComment: () => ({}), createElement: () => ({}) };
  globalThis.HTMLElement ??= class {};
  globalThis.customElements ??= { define() {}, get() {} };
  globalThis.Node ??= class {};
  globalThis.window ??= globalThis;
  globalThis.requestAnimationFrame ??= () => 0;
  globalThis.cancelAnimationFrame ??= () => {};
  const state = { server: { url: 'http://192.168.1.20:6767', name: 'Home' }, profiles: [], activeProfileKey: null, platform: 'darwin', appVersion: 't' };
  const shell = {
    getState: async () => structuredClone(state),
    secureStorageMode: async () => 'keychain',
    signInHint: async () => null,
    connect: async (url) => {
      state.server = { url, name: 'Other' };
      state.profiles = [];
      return { url, name: 'Other', version: '1', mediaServer: { accountsConfigured: true } };
    },
  };
  globalThis.snacks = { shell };
  const templatesIn = (value, out = []) => {
    if (Array.isArray(value)) { for (const item of value) templatesIn(item, out); return out; }
    if (!value || typeof value !== 'object') return out;
    if (Array.isArray(value.strings) && Array.isArray(value.values)) { out.push(value); for (const item of value.values) templatesIn(item, out); }
    return out;
  };
  const bound = (template, name) => {
    const at = template.strings.findIndex((text, index) => index < template.values.length && text.trimEnd().endsWith(`${name}=`));
    return at < 0 ? undefined : template.values[at];
  };
  try {
    const { session } = await import('../../renderer/js/core/session.js');
    const { default: view } = await import('../../renderer/js/views/connect.js');
    await session.refresh();
    const controller = new AbortController();
    const drawn = { now: [] };
    const ctx = {
      route: { name: 'connect' }, params: {}, query: { step: 'signin', reason: 'expired' }, signal: controller.signal,
      root: { querySelector: () => null },
      render(result) { if (!controller.signal.aborted) drawn.now = templatesIn(result); },
      navigate() {}, back() {}, listen() {}, onCleanup() {},
      subscribe(source, fn) { return source.subscribe(fn); },
    };
    view.mount(ctx);
    const notice = () => drawn.now.some((node) => node.strings.some((text) => text.includes('onboard-notice')));
    const step = () => drawn.now.find((node) => node.strings.some((text) => text.includes('data-step=')))?.values.find((value) => typeof value === 'string' && ['signin', 'server', 'accounts'].includes(value));
    const form = () => bound(drawn.now.find((node) => node.strings.some((text) => text.includes('<form class="onboard-form"'))), '@submit');
    const flush = async () => { for (let i = 0; i < 10; i += 1) await new Promise((resolve) => setImmediate(resolve)); };
    await flush();
    assert.equal(step(), 'signin');
    assert.equal(notice(), true, 'the hand-off\'s sign-in shows the device-end notice');
    const change = drawn.now.find((node) => node.strings.some((text) => text.includes('>Change</a>')));
    bound(change, '@click')({ preventDefault() {} });
    assert.equal(step(), 'server', '"Change": the server step');
    // Type another server: the field's @input handler sets the view's address.
    const input = drawn.now.find((node) => node.strings.some((text) => text.includes('id="server-address"')));
    bound(input, '@input')({ target: { value: 'http://192.168.1.50:6767' } });
    form()({ preventDefault() {} });
    await flush();
    assert.equal(session.current.server?.url, 'http://192.168.1.50:6767', 'connected to the other server');
    assert.equal(step(), 'signin', 'its sign-in follows in the same mount (no profiles there)');
    assert.equal(notice(), false, 'a connect to another server leaves no device-end notice on ITS sign-in');
    controller.abort();
  } finally {
    delete globalThis.snacks;
  }
});
