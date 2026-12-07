'use strict';
// IPC handlers behind window.snacks.shell: sender checks, argument validation, error envelopes,
// and the quit-flush coordinator.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { registerIpc, CHANNELS } = require('../electron/ipc.cjs');
const { createFlushCoordinator } = require('../electron/lifecycle.cjs');
const { ShellError } = require('../electron/errors.cjs');

const KEY = 'p' + '0'.repeat(32);

function setup({ clearHttpCache, profilesSettled = null, getState = null, accountsOverride = {} } = {}) {
  const handlers = new Map();
  const listeners = new Map();
  const ipcMain = { handle: (channel, fn) => handlers.set(channel, fn), on: (channel, fn) => listeners.set(channel, fn) };
  const mainFrame = { url: 'snacks://app/' };
  const webContents = { mainFrame };
  const window = { webContents, isDestroyed: () => false };
  const calls = [];
  const accounts = {
    getState: getState ?? (() => ({ activeProfileKey: KEY })),
    ...(profilesSettled ? { profilesSettled } : {}),
    connect: async url => { if (url === 'http://boom') throw new Error('/secret/path'); calls.push(['connect', url]); return { url }; },
    signIn: async input => { calls.push(['signIn', input]); return { key: KEY }; },
    activate: async (key, pin, options) => { calls.push(options?.hold ? ['activate', key, pin, options] : ['activate', key, pin]); if (pin === '0000') throw new ShellError('pin_invalid', 'Wrong PIN.', 30); return { id: 1 }; },
    settleAsk: async (key, take) => { calls.push(['settleAsk', key, take]); return take ? { id: 1 } : null; },
    reauthenticate: async () => { calls.push(['reauthenticate']); return { ok: true }; },
    signOut: async key => { calls.push(['signOut', key]); },
    forget: async key => { calls.push(['forget', key]); },
    signInHint: key => { calls.push(['signInHint', key]); return { username: 'alice' }; },
    readProfile: async key => { calls.push(['readProfile', key]); return { key, hasPin: false, remembered: true }; },
    secureStorageMode: () => 'keychain',
    ...accountsOverride,
  };
  const prefs = { get: key => ({ key }), set: async (partial, key) => { calls.push(['prefs.set', partial, key]); return {}; }, removeProfile: async key => { calls.push(['prefs.remove', key]); } };
  const flush = { done: () => calls.push(['flush.done']), setListening: value => calls.push(['listening', value]) };
  const opened = [];
  const trailer = {
    open: (key, rect) => calls.push(['trailer.open', key, rect]),
    setBounds: rect => { calls.push(['trailer.bounds', rect]); return true; },
    close: (reason, options) => { calls.push(['trailer.close', reason, options]); return true; },
  };
  registerIpc({
    ipcMain, getWindow: () => window, accounts, prefs, flush,
    setFullscreen: value => calls.push(['fullscreen', value]),
    openExternal: async url => opened.push(url),
    trailer,
    clearHttpCache: clearHttpCache ?? (async () => { calls.push(['cache.clear']); }),
  });
  const trusted = { sender: webContents, senderFrame: mainFrame };
  const invoke = (channel, ...args) => handlers.get(channel)(trusted, ...args);
  return { handlers, listeners, invoke, calls, opened, trusted, webContents };
}

test('every shell method has a handler and untrusted senders are refused', async () => {
  const { handlers, calls } = setup();
  // (leaveSwitch is in the contract too: no arguments)
  const expected = ['getState', 'connect', 'signIn', 'activate', 'settleAsk', 'leaveSwitch', 'reauthenticate', 'signOut', 'forget', 'signInHint', 'readProfile', 'refreshProfiles', 'prefsGet', 'prefsSet', 'setFullscreen', 'openTrailer', 'openCredit', 'setTrailerBounds', 'closeTrailer', 'secureStorageMode', 'updateState', 'updateRestart', 'updateDownload'];
  assert.deepEqual([...handlers.keys()].sort(), expected.map(name => CHANNELS[name]).sort());
  const foreign = { sender: {}, senderFrame: { url: 'snacks://app/' } };
  for (const channel of handlers.keys()) {
    assert.deepEqual(await handlers.get(channel)(foreign, 'x'), { ok: false, error: { code: 'forbidden', message: 'This window may not use the Snacks shell.' } });
  }
  assert.deepEqual(calls, []);
});

test('arguments are validated in main before reaching accounts', async () => {
  const { invoke, calls } = setup();
  const rejected = async (channel, ...args) => {
    const result = await invoke(channel, ...args);
    assert.equal(result.ok, false, `${channel} ${JSON.stringify(args)}`);
    assert.equal(result.error.code, 'bad_request');
  };
  await rejected(CHANNELS.connect, 42);
  await rejected(CHANNELS.connect, 'x'.repeat(2049));
  await rejected(CHANNELS.signIn, { username: 'a', password: 'b', remember: 'yes' });
  await rejected(CHANNELS.signIn, { username: 'a', password: 'b', admin: true });
  await rejected(CHANNELS.signIn, { username: 'a'.repeat(65), password: 'b' });
  await rejected(CHANNELS.signIn, { username: 'a', password: '' });
  await rejected(CHANNELS.signIn, 'alice');
  await rejected(CHANNELS.activate, 'not-a-key');
  await rejected(CHANNELS.activate, KEY, '12');
  await rejected(CHANNELS.activate, KEY, 1234);
  // activate's options are none or exactly { hold: true }, never with a PIN; settleAsk takes a boolean.
  await rejected(CHANNELS.activate, KEY, null, { hold: 'yes' });
  await rejected(CHANNELS.activate, KEY, null, { hold: true, extra: 1 });
  await rejected(CHANNELS.activate, KEY, null, [true]);
  await rejected(CHANNELS.activate, KEY, '1234', { hold: true });
  await rejected(CHANNELS.settleAsk, 'alice', true);
  await rejected(CHANNELS.settleAsk, KEY, 'true');
  await rejected(CHANNELS.settleAsk, KEY);
  await rejected(CHANNELS.signOut, '../etc');
  await rejected(CHANNELS.forget, null);
  await rejected(CHANNELS.signInHint, 'alice');
  await rejected(CHANNELS.readProfile, 'alice');
  await rejected(CHANNELS.readProfile, 42);
  await rejected(CHANNELS.setFullscreen, 'true');
  await rejected(CHANNELS.openTrailer, 'https://evil.test');
  await rejected(CHANNELS.openTrailer, 'Abc123_-xyz&evil=1');
  await rejected(CHANNELS.openTrailer, 'Abc123_-xyz', { x: 0, y: 0, width: 400 });
  await rejected(CHANNELS.openTrailer, 'Abc123_-xyz', { x: 0, y: 0, width: 400, height: 225, url: 'https://evil.test' });
  await rejected(CHANNELS.openTrailer, 'Abc123_-xyz', 'https://evil.test');
  // Credit links: only Wikipedia articles, Commons file pages and fanart.tv artist pages, https, nothing appended.
  for (const url of ['https://evil.test/wiki/Radiohead', 'http://en.wikipedia.org/wiki/Radiohead', 'https://en.wikipedia.org/w/index.php',
    'https://en.wikipedia.org/wiki/Radiohead?x=1', 'https://en.wikipedia.org/wiki/Radiohead#top', 'https://user@en.wikipedia.org/wiki/Radiohead',
    'https://en.wikipedia.org:8443/wiki/Radiohead', 'https://en.wikipedia.org.evil.test/wiki/Radiohead', 'https://commons.wikimedia.org/wiki/Radiohead',
    'https://fanart.tv/artist/radiohead', 'javascript:alert(1)', 'file:///etc/passwd', 'x'.repeat(2049), 42, null]) {
    await rejected(CHANNELS.openCredit, url);
  }
  await rejected(CHANNELS.setTrailerBounds, { x: '0', y: 0, width: 400, height: 225 });
  await rejected(CHANNELS.setTrailerBounds, null);
  await rejected(CHANNELS.prefsSet, { device: { blob: 'x'.repeat(70 * 1024) } });
  assert.deepEqual(calls, []);
});

test('valid calls reach their targets and errors keep only code, message and retryAfterSeconds', async () => {
  const { invoke, calls, opened } = setup();
  assert.deepEqual(await invoke(CHANNELS.signIn, { username: 'alice', password: 'pw', remember: true }), { ok: true, value: { key: KEY } });
  assert.deepEqual(await invoke(CHANNELS.activate, KEY, '0000'), { ok: false, error: { code: 'pin_invalid', message: 'Wrong PIN.', retryAfterSeconds: 30 } });
  assert.deepEqual(await invoke(CHANNELS.activate, KEY, null), { ok: true, value: { id: 1 } });
  assert.deepEqual(await invoke(CHANNELS.forget, KEY), { ok: true, value: null });
  assert.deepEqual(await invoke(CHANNELS.setFullscreen, true), { ok: true, value: true });
  assert.deepEqual(await invoke(CHANNELS.openTrailer, 'Abc123_-xyz'), { ok: true, value: null });
  const stage = { x: 120, y: 100, width: 1040, height: 585 };
  assert.deepEqual(await invoke(CHANNELS.openTrailer, 'Abc123_-xyz', null), { ok: true, value: null }, 'null stage = system browser');
  assert.deepEqual(await invoke(CHANNELS.openTrailer, 'Abc123_-xyz', stage), { ok: true, value: null });
  assert.deepEqual(await invoke(CHANNELS.setTrailerBounds, stage), { ok: true, value: true });
  assert.deepEqual(await invoke(CHANNELS.closeTrailer), { ok: true, value: true });
  assert.deepEqual(await invoke(CHANNELS.prefsGet), { ok: true, value: { key: KEY } });
  assert.deepEqual(await invoke(CHANNELS.secureStorageMode), { ok: true, value: 'keychain' });
  assert.deepEqual(await invoke(CHANNELS.openCredit, 'https://en.wikipedia.org/wiki/Radiohead'), { ok: true, value: null });
  assert.deepEqual(await invoke(CHANNELS.openCredit, 'https://commons.wikimedia.org/wiki/File:RadioheadO2211125_composite.jpg'), { ok: true, value: null });
  assert.deepEqual(await invoke(CHANNELS.openCredit, 'https://fanart.tv/artist/a74b1b7f-71a5-4011-9441-d0b5e4122711'), { ok: true, value: null });
  assert.deepEqual(opened, ['https://www.youtube.com/watch?v=Abc123_-xyz', 'https://www.youtube.com/watch?v=Abc123_-xyz', 'https://en.wikipedia.org/wiki/Radiohead',
    'https://commons.wikimedia.org/wiki/File:RadioheadO2211125_composite.jpg', 'https://fanart.tv/artist/a74b1b7f-71a5-4011-9441-d0b5e4122711']);
  assert.deepEqual(calls.map(call => call[0]), ['signIn', 'activate', 'activate', 'forget', 'prefs.remove', 'cache.clear', 'fullscreen', 'trailer.open', 'trailer.bounds', 'trailer.close']);
  assert.deepEqual(calls.find(call => call[0] === 'trailer.open'), ['trailer.open', 'Abc123_-xyz', stage]);
  assert.deepEqual(calls.find(call => call[0] === 'trailer.close'), ['trailer.close', 'app', { notify: false }], 'the renderer closed it: no echo event');
  // Unexpected exceptions never leak their message.
  assert.deepEqual(await invoke(CHANNELS.connect, 'http://boom'), { ok: false, error: { code: 'internal', message: 'Something went wrong. Please try again.' } });
});

test('sign-out and forget clear the HTTP cache after the account change; profile switches do not', async () => {
  const { invoke, calls } = setup();
  assert.deepEqual(await invoke(CHANNELS.activate, KEY, null), { ok: true, value: { id: 1 } });
  assert.deepEqual(await invoke(CHANNELS.signIn, { username: 'alice', password: 'pw' }), { ok: true, value: { key: KEY } });
  assert.equal(calls.some(call => call[0] === 'cache.clear'), false, 'in-household switches and sign-ins keep the cache');
  calls.length = 0;
  assert.deepEqual(await invoke(CHANNELS.signOut, KEY), { ok: true, value: null });
  assert.deepEqual(calls, [['signOut', KEY], ['cache.clear']], 'cleared after the sign-out');
  calls.length = 0;
  assert.deepEqual(await invoke(CHANNELS.forget, KEY), { ok: true, value: null });
  assert.deepEqual(calls, [['forget', KEY], ['prefs.remove', KEY], ['cache.clear']]);
  // A cache that fails to clear does not turn a completed sign-out into an error.
  const failing = setup({ clearHttpCache: async () => { throw new Error('disk'); } });
  assert.deepEqual(await failing.invoke(CHANNELS.signOut, KEY), { ok: true, value: null });
  assert.deepEqual(failing.calls, [['signOut', KEY]]);
});

test('signInHint passes a validated profile key through and returns the shell\'s answer', async () => {
  const { invoke, calls } = setup();
  assert.deepEqual(await invoke(CHANNELS.signInHint, KEY), { ok: true, value: { username: 'alice' } });
  assert.deepEqual(calls, [['signInHint', KEY]]);
});

test('readProfile passes a validated profile key through and returns the shell\'s answer — Manage profiles → Remove asks the server whether a PIN is due; no cache is cleared (nothing left the device)', async () => {
  const { invoke, calls } = setup();
  assert.deepEqual(await invoke(CHANNELS.readProfile, KEY), { ok: true, value: { key: KEY, hasPin: false, remembered: true } });
  assert.deepEqual(calls, [['readProfile', KEY]]);
});

test('flushDone and listening notifications are accepted only from the app frame', () => {
  const { listeners, calls, trusted } = setup();
  listeners.get(CHANNELS.flushDone)({ sender: {}, senderFrame: {} });
  listeners.get(CHANNELS.listening)({ sender: {}, senderFrame: {} });
  assert.deepEqual(calls, []);
  listeners.get(CHANNELS.listening)(trusted);
  listeners.get(CHANNELS.flushDone)(trusted);
  assert.deepEqual(calls, [['listening', true], ['flush.done']]);
});

test('quit flush: skipped without a listener, resolved by flushDone, bounded by its timeout', async () => {
  const sent = [];
  const flush = createFlushCoordinator({ send: event => sent.push(event), timeoutMs: 80 });
  assert.equal(await flush.request(), 'skipped');
  flush.setListening(true);
  const pending = flush.request();
  assert.equal(flush.request(), pending, 'single flight');
  flush.done();
  assert.equal(await pending, 'done');
  assert.deepEqual(sent, [{ type: 'flush-request' }]);
  const started = Date.now();
  assert.equal(await flush.request(), 'timeout');
  assert.ok(Date.now() - started >= 70);
});

test('the preload exposes exactly the Shell contract surface (+ the unpackaged flag)', () => {
  const source = fs.readFileSync(path.join(__dirname, '..', 'electron', 'preload.cjs'), 'utf8');
  assert.match(source, /exposeInMainWorld\('snacks', Object\.freeze\(\{ shell, unpackaged \}\)\)/);
  // `unpackaged` is a boolean from the window's own argument alone (window.cjs passes it only with DevTools on).
  assert.match(source, /\nconst unpackaged = Array\.isArray\(process\.argv\) && process\.argv\.includes\('--snacks-unpackaged'\);\n/);
  for (const name of ['getState', 'connect', 'signIn', 'activate', 'settleAsk', 'leaveSwitch', 'signOut', 'forget', 'signInHint', 'readProfile', 'refreshProfiles', 'prefs', 'onEvent', 'flushDone', 'setFullscreen', 'openTrailer', 'openCredit', 'setTrailerBounds', 'closeTrailer', 'secureStorageMode']) {
    assert.match(source, new RegExp(`\\n  ${name}[,:]`), name);
  }
  for (const channel of Object.values(CHANNELS)) assert.ok(source.includes(`'${channel}'`), channel);
  assert.equal(/require\('\.\//.test(source), false, 'sandboxed preloads cannot require local files');
});

test('getState waits for a \'profile\' end\'s re-list in flight: the renderer\'s read of the profiles never shows the profile that just ended', async () => {
  let release;
  const settled = new Promise(resolve => { release = resolve; });
  let listed = ['Kid', 'Parent'];
  const { invoke } = setup({ profilesSettled: () => settled, getState: () => ({ activeProfileKey: null, profiles: listed }) });
  let answered = false;
  const read = invoke(CHANNELS.getState).then((value) => { answered = true; return value; });
  await new Promise(resolve => setTimeout(resolve, 30));
  assert.equal(answered, false, 'not before the re-list answered (at once, it would still list the Kid)');
  listed = ['Parent'];
  release();
  assert.deepEqual(await read, { ok: true, value: { activeProfileKey: null, profiles: ['Parent'] } });
});

test('ask and settleAsk: the renderer\'s PIN-less ask reaches accounts.activate with { hold: true } (its 200 parked, never installed by itself); settleAsk passes a validated key and a boolean through — take installs, drop leaves nothing', async () => {
  const { invoke, calls } = setup();
  assert.deepEqual(await invoke(CHANNELS.activate, KEY, null, { hold: true }), { ok: true, value: { id: 1 } });
  assert.deepEqual(await invoke(CHANNELS.settleAsk, KEY, true), { ok: true, value: { id: 1 } });
  assert.deepEqual(await invoke(CHANNELS.settleAsk, KEY, false), { ok: true, value: null });
  assert.deepEqual(await invoke(CHANNELS.activate, KEY, null), { ok: true, value: { id: 1 } });
  assert.deepEqual(calls, [['activate', KEY, undefined, { hold: true }], ['settleAsk', KEY, true], ['settleAsk', KEY, false], ['activate', KEY, undefined]]);
});

// settleAsk must carry the ask's identity, not only the profile (dropped at the IPC, the case FAILS at "the park's id reaches
// accounts.settleAsk"), and the preload must not rewrite activate's arguments before the IPC can validate them (a PIN with
// `{ hold: true }` silently dropped, `{ hold: 1 }` sent as a plain activate — FAILS at "the preload passes activate's and settleAsk's
// arguments through unchanged").
test('settleAsk carries the park\'s identity (a positive integer, or none) to accounts.settleAsk and refuses anything else', async () => {
  const seen = [];
  const { invoke } = setup();
  const { invoke: invokeSeen } = setup({ accountsOverride: { settleAsk: async (...args) => { seen.push(args); return null; } } });
  assert.deepEqual(await invokeSeen(CHANNELS.settleAsk, KEY, false, 7), { ok: true, value: null });
  assert.deepEqual(seen, [[KEY, false, 7]], 'the park\'s id reaches accounts.settleAsk (never dropped at the IPC)');
  for (const bad of ['7', -1, 0, 1.5, {}, true]) {
    const answer = await invoke(CHANNELS.settleAsk, KEY, true, bad);
    assert.equal(answer.ok, false, `refused: ${JSON.stringify(bad)}`);
    assert.equal(answer.error.code, 'bad_request');
  }
  assert.equal((await invoke(CHANNELS.settleAsk, KEY, true, null)).ok, true, 'none: the profile\'s park');
});

test('the preload passes activate\'s and settleAsk\'s arguments through unchanged — the IPC\'s own validation (bad_request) is what a wrong shape meets (never a PIN beside { hold: true } silently dropped, nor { hold: 1 } sent as a plain activate)', async () => {
  const { invoke } = setup();
  // The preload, run as Electron runs it (a sandboxed script: `require('electron')` only), with a recording ipcRenderer.
  const source = fs.readFileSync(path.join(__dirname, '..', 'electron', 'preload.cjs'), 'utf8');
  const invoked = [];
  let exposed = null;
  const electron = {
    contextBridge: { exposeInMainWorld: (name, api) => { exposed = api; } },
    ipcRenderer: { invoke: async (...args) => { invoked.push(args); return { ok: true, value: null }; }, on() {}, send() {}, removeListener() {} },
  };
  const vm = require('node:vm');
  vm.runInNewContext(source, { require: (name) => { if (name !== 'electron') throw new Error(name); return electron; }, process: { argv: [] }, Promise, Object, Array, Number, Set, Map, TypeError, Error, JSON, console });
  const shell = exposed.shell;
  await shell.activate(KEY, '1234', { hold: true });
  await shell.activate(KEY, undefined, { hold: 1 });
  await shell.activate(KEY, null, { hold: true });
  await shell.activate(KEY, '1234');
  await shell.settleAsk(KEY, true, 7);
  await shell.settleAsk(KEY, false);
  assert.deepEqual(invoked, [
    ['snacks:activate', KEY, '1234', { hold: true }],
    ['snacks:activate', KEY, null, { hold: 1 }],
    ['snacks:activate', KEY, null, { hold: true }],
    ['snacks:activate', KEY, '1234'],
    ['snacks:settle-ask', KEY, true, 7],
    ['snacks:settle-ask', KEY, false],
  ], 'the preload passes activate\'s and settleAsk\'s arguments through unchanged (never a PIN beside { hold: true } dropped, nor { hold: 1 } sent as a plain activate)');
  // …so the IPC refuses them (the contract: anything else rejects bad_request).
  assert.equal((await invoke(CHANNELS.activate, KEY, '1234', { hold: true })).error.code, 'bad_request');
  assert.equal((await invoke(CHANNELS.activate, KEY, null, { hold: 1 })).error.code, 'bad_request');
});

// ---- `leaveSwitch()` with its IPC (no arguments), the `auth-asking` event type (no shell code sends it yet), `rendererReset()`
// wired at start, commit and crash.

/** The preload run as Electron runs it (a sandboxed script: `require('electron')` only), with a recording ipcRenderer. */
function loadPreload() {
  const source = fs.readFileSync(path.join(__dirname, '..', 'electron', 'preload.cjs'), 'utf8');
  const invoked = [];
  const listeners = [];
  let exposed = null;
  const electron = {
    contextBridge: { exposeInMainWorld: (name, api) => { exposed = api; } },
    ipcRenderer: { invoke: async (...args) => { invoked.push(args); return { ok: true, value: null }; }, on: (channel, fn) => listeners.push([channel, fn]), send() {}, removeListener() {} },
  };
  const vm = require('node:vm');
  vm.runInNewContext(source, { require: (name) => { if (name !== 'electron') throw new Error(name); return electron; }, process: { argv: [] }, Promise, Object, Array, Number, Set, Map, TypeError, Error, JSON, console });
  return { shell: exposed.shell, invoked, listeners };
}

test('leaveSwitch: `snacks:leave-switch` reaches accounts.leaveSwitch() with NO arguments and answers its { key, held, outcome }; any argument is refused bad_request before accounts; the preload sends none', async () => {
  const seen = [];
  const { invoke } = setup({ accountsOverride: { leaveSwitch: async (...args) => { seen.push(args); return { key: KEY, held: true, outcome: 'none' }; } } });
  assert.equal(typeof CHANNELS.leaveSwitch, 'string', 'the channel exists');
  assert.deepEqual(await invoke(CHANNELS.leaveSwitch), { ok: true, value: { key: KEY, held: true, outcome: 'none' } });
  for (const extra of [[KEY], [null], [undefined, 1], [{ key: KEY }]]) {
    assert.equal((await invoke(CHANNELS.leaveSwitch, ...extra)).error?.code, 'bad_request', `refused: ${JSON.stringify(extra)}`);
  }
  assert.deepEqual(seen, [[]], 'accounts.leaveSwitch called once, with no arguments');
  const preload = loadPreload();
  await preload.shell.leaveSwitch(KEY, 'x');
  assert.deepEqual(preload.invoked, [['snacks:leave-switch']], 'the preload sends no arguments');
});

test('auth-asking: the preload lets an `auth-asking` event through to the renderer (no shell code sends it yet); an unknown type is still dropped', () => {
  const preload = loadPreload();
  const received = [];
  preload.shell.onEvent(event => received.push(event));
  const [, listener] = preload.listeners.find(([channel]) => channel === 'snacks:event');
  listener({}, { type: 'auth-asking', profileKey: KEY });
  listener({}, { type: 'not-a-shell-event', profileKey: KEY });
  // (the preload's copies are the vm context's objects: compared as plain data)
  assert.deepEqual(JSON.parse(JSON.stringify(received)), [{ type: 'auth-asking', profileKey: KEY }]);
});

test('rendererReset wiring: main.cjs calls accounts.rendererReset() in the main frame\'s did-start-navigation (start), in a main-frame did-navigate (the commit) and in render-process-gone (the crash) — a reset is a leave of everything; the Electron legs are not run here', () => {
  const source = fs.readFileSync(path.join(__dirname, '..', 'electron', 'main.cjs'), 'utf8');
  const hook = (name) => {
    const at = source.indexOf(`contents.on('${name}'`);
    return at < 0 ? '' : source.slice(at, source.indexOf('\n  });', at));
  };
  for (const name of ['did-start-navigation', 'did-navigate', 'render-process-gone']) {
    assert.match(hook(name), /accounts\.rendererReset\(\)/, `${name} resets the renderer's asks`);
  }
  assert.match(hook('did-start-navigation'), /if \(!details\.isMainFrame \|\| details\.isSameDocument\) return;[\s\S]*accounts\.rendererReset\(\)/, 'the start: the main frame, a new document only');
});
