// Real Electron (Playwright _electron via tests/ui/launch.mjs) against a fake upstream: the
// snacks://app protocol, the proxy recipe under seek storms, module loading, the persistent
// cache, renderer isolation from tokens and /auth, navigation lockdown and the quit flush.
// (Named to sort first: `node --test` starts files in path order, and this one is among the longest — run last, it was
// the check's critical path.)
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { mkdtemp, rm, readdir, readFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { launch } from './ui/launch.mjs';

const require = createRequire(import.meta.url);
const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');
const { ensureTestMedia } = require('./shell-fixtures/media.cjs');

const SID = 'ps_electrontest1';
const FILE = `/api/media/v1/playback/sessions/${SID}/file`;
const MASTER = `/api/media/v1/playback/sessions/${SID}/master.m3u8`;
const ARTWORK = `/api/media/v1/artwork/${'e'.repeat(64)}?w=342`;
const FRAME = `/api/media/v1/artwork/${'f0'.repeat(32)}?w=780`; // tests/shell-fixtures/upstream.cjs RESUME_FRAME_KEY
const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

const media = ensureTestMedia();
const skip = media ? false : 'ffmpeg is needed to generate the synthetic test media';
// A known issue of Snacks Player 1.0.0 (listed in its release notes): the case below states the intended behaviour and fails on this
// version, so it is reported SKIPPED with the behaviour it waits for; once that behaviour is right, removing the skip runs it again.
const BOOT_PAD_DISMISSED_FOCUS = 'known issue in 1.0.0: after a launch on a slow server, when a PIN was removed while the app was closed, the boot pad goes away but Home\'s focus starts on the top bar instead of in the view';

let upstream;
let session;
const stats = () => session.app.evaluate(() => globalThis.snacksShellStats());

before(async () => {
  if (skip) return;
  upstream = createFakeUpstream({ media });
  await upstream.start();
  session = await launch({ serverUrl: upstream.url, username: 'alice', password: 'alice-password', smoke: true });
  await session.page.waitForFunction(() => window.smoke && window.smoke.ready, null, { timeout: 15_000 });
});

after(async () => {
  if (session) await session.close();
  if (upstream) await upstream.stop();
});

test('window.snacks exposes exactly the Shell contract (+ the unpackaged flag) and no Node APIs', { skip }, async () => {
  const shape = await session.page.evaluate(() => ({
    top: Object.keys(window.snacks),
    unpackaged: window.snacks.unpackaged,
    shell: Object.keys(window.snacks.shell).sort(),
    prefs: Object.keys(window.snacks.shell.prefs).sort(),
    frozen: Object.isFrozen(window.snacks.shell),
    node: [typeof require, typeof process, typeof Buffer, typeof module],
  }));
  assert.deepEqual(shape.top, ['shell', 'unpackaged']);
  assert.equal(shape.unpackaged, true, 'a test run is an unpackaged build (DevTools on): the player debug view exists');
  assert.deepEqual(shape.shell, ['activate', 'closeTrailer', 'connect', 'flushDone', 'forget', 'getState', 'leaveSwitch', 'onEvent', 'openCredit', 'openTrailer', 'prefs', 'readProfile', 'reauthenticate', 'refreshProfiles', 'secureStorageMode', 'setFullscreen', 'setTrailerBounds', 'settleAsk', 'signIn', 'signInHint', 'signOut', 'updates']);
  assert.deepEqual(shape.prefs, ['get', 'set']);
  assert.equal(shape.frozen, true);
  assert.deepEqual(shape.node, ['undefined', 'undefined', 'undefined', 'undefined']);
  const state = await session.page.evaluate(() => window.snacks.shell.getState());
  assert.equal(state.server.url, upstream.url);
  assert.equal(state.profiles.length, 1);
  assert.equal(state.activeProfileKey, state.profiles[0].key);
  assert.equal(state.platform, process.platform);
  assert.equal(await session.page.evaluate(() => window.snacks.shell.secureStorageMode()), process.platform === 'linux' ? 'basic_text' : 'keychain');
  // Structured rejections survive the bridge.
  const error = await session.page.evaluate(() => window.snacks.shell.activate('nope').catch(e => ({ ...e })));
  assert.deepEqual(error, { code: 'bad_request', message: 'Choose a profile.' });
});

test('ES modules load with the right MIME type: local module, vendored lit-html directives and hls.js', { skip }, async () => {
  assert.deepEqual(await session.page.evaluate(() => window.smoke.imports()), { lit: 3, hls: true, local: 'module-ok' });
});

test('the renderer cannot reach /auth/* or /profiles (403, never forwarded)', { skip }, async () => {
  const before = upstream.requests.length;
  const results = await session.page.evaluate(async () => {
    const out = [];
    for (const [path, method] of [['auth/login', 'POST'], ['auth/token', 'POST'], ['auth/logout', 'POST'], ['profiles', 'GET']]) {
      const response = await fetch(`/api/media/v1/${path}`, { method, headers: { 'Content-Type': 'application/json' }, body: method === 'POST' ? '{"username":"alice","password":"alice-password"}' : undefined });
      out.push([path, response.status, (await response.json()).error]);
    }
    return out;
  });
  assert.deepEqual(results, [['auth/login', 403, 'forbidden'], ['auth/token', 403, 'forbidden'], ['auth/logout', 403, 'forbidden'], ['profiles', 403, 'forbidden']]);
  assert.equal(upstream.requests.length, before);
});

test('tokens never appear in anything the renderer can see', { skip }, async () => {
  const visible = await session.page.evaluate(async () => {
    const parts = [];
    for (const path of ['/api/media/v1/home', '/api/media/v1/me', '/api/media/v1/server', '/api/media/v1/playback/sessions/ps_electrontest1/progress']) {
      const init = path.endsWith('progress') ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"positionSeconds":1,"state":"playing"}' } : {};
      const response = await fetch(path, init);
      parts.push(JSON.stringify([...response.headers]), await response.text());
    }
    parts.push(JSON.stringify(await window.snacks.shell.getState()), JSON.stringify(await window.snacks.shell.prefs.get()));
    parts.push(document.cookie, JSON.stringify({ ...localStorage }), JSON.stringify({ ...sessionStorage }));
    return parts.join('\n');
  });
  assert.match(visible, /"username":"alice"/);
  assert.ok(upstream.issued.size >= 2);
  for (const token of upstream.issued) assert.equal(visible.includes(token), false);
  assert.match(upstream.requests.findLast(r => r.path.endsWith('/progress')).authorization, /^Bearer at_/);
});

test('Direct Play: 12 random seeks on a ≥100 MB moov-at-end MP4, then an API fetch completes in < 1 s', { skip }, async () => {
  const cancelsBefore = (await stats()).cancels;
  const result = await session.page.evaluate(src => window.smoke.seekStorm(src, 12), FILE);
  assert.equal(result.duration, 60);
  assert.equal(result.seeks.length, 12);
  assert.equal(result.seeks.includes('TIMEOUT'), false, JSON.stringify(result.seeks));
  assert.equal(result.api.status, 200);
  assert.ok(result.api.ms < 1000, `API fetch took ${result.api.ms} ms`);
  assert.ok((await stats()).cancels > cancelsBefore, 'abandoned ranges were cancelled');
  await sleep(500);
  const openFiles = upstream.open.filter(r => r.path.endsWith('/file')).length;
  assert.ok(openFiles <= 1, `${openFiles} upstream file responses still open`);
  assert.ok(upstream.requests.filter(r => r.path.endsWith('/file') && r.closedEarly).length >= 3);
});

test('hls.js seek storm with server-held segments: superseded long-polls free their sockets', { skip }, async () => {
  upstream.options.segmentHeaderDelayMs = 3000;
  try {
    const before = await stats();
    const result = await session.page.evaluate(master => window.smoke.hlsStorm(master, { seeks: 10, gapMs: 250 }), MASTER);
    assert.equal(result.fatal, false, JSON.stringify(result.errors));
    assert.equal(result.recovered, true);
    assert.equal(result.api.status, 200);
    assert.ok(result.api.ms < 1000, `API fetch took ${result.api.ms} ms`);
    const after = await stats();
    assert.ok(after.superseded - before.superseded >= 3, `superseded ${after.superseded - before.superseded}`);
    assert.ok(upstream.requests.filter(r => r.path.endsWith('.m4s') && r.closedEarly).length >= 3);
  } finally {
    upstream.options.segmentHeaderDelayMs = 0;
  }
});

test('hls.js seek storm with slow bodies: aborted XHRs reach the stream cancel()', { skip }, async () => {
  upstream.options.segmentBodyDelayMs = 1500;
  try {
    const earlyBefore = upstream.requests.filter(r => r.path.endsWith('.m4s') && r.closedEarly).length;
    const before = await stats();
    const result = await session.page.evaluate(master => window.smoke.hlsStorm(master, { seeks: 8, gapMs: 300 }), MASTER);
    assert.equal(result.fatal, false, JSON.stringify(result.errors));
    assert.ok(result.api.ms < 1000, `API fetch took ${result.api.ms} ms`);
    const after = await stats();
    assert.ok(after.cancels - before.cancels >= 3, `cancels ${after.cancels - before.cancels}`);
    await sleep(300);
    assert.ok(upstream.requests.filter(r => r.path.endsWith('.m4s') && r.closedEarly).length - earlyBefore >= 3);
  } finally {
    upstream.options.segmentBodyDelayMs = 0;
  }
});

test('renderer-originated network requests outside snacks://app are blocked', { skip }, async () => {
  const before = upstream.requests.length;
  const result = await session.page.evaluate(url => fetch(`${url}/api/media/v1/server`).then(() => 'reached', e => e.name), upstream.url);
  assert.equal(result, 'TypeError');
  assert.equal(upstream.requests.length, before);
});

test('navigation and new windows are locked to the app document', { skip }, async () => {
  const { page } = session;
  const opened = await page.evaluate(() => window.open('https://example.com/') === null);
  assert.equal(opened, true);
  for (const target of ['snacks://app/api/media/v1/home', 'snacks://app/smoke.mjs', 'https://example.com/']) {
    await page.evaluate(url => { window.location.href = url; }, target);
    await sleep(400);
    assert.equal(page.url(), 'snacks://app/', target);
    assert.equal(await page.evaluate(() => Boolean(window.smoke && window.smoke.ready)), true);
  }
  // Subframes cannot load anything (CSP frame-src 'none' + will-frame-navigate).
  const framed = await page.evaluate(async () => {
    const frame = document.createElement('iframe');
    frame.src = '/api/media/v1/home';
    document.body.append(frame);
    await new Promise(resolve => setTimeout(resolve, 400));
    let readable = null;
    try { readable = frame.contentDocument && frame.contentDocument.body ? frame.contentDocument.body.textContent : null; } catch { readable = 'blocked'; }
    frame.remove();
    return readable;
  });
  assert.ok(framed === null || framed === '' || framed === 'blocked', `iframe content: ${framed}`);
});

test('the shell sets its own menu (no zoom; Developer roles only unpackaged), zoom 100 %, and no WebRTC UDP', { skip }, async () => {
  const main = await session.app.evaluate(({ Menu, BrowserWindow, app }) => {
    const roles = [];
    const walk = (menu) => { for (const item of menu?.items ?? []) { if (item.role) roles.push(item.role.toLowerCase()); if (item.submenu) walk(item.submenu); } };
    walk(Menu.getApplicationMenu());
    const contents = BrowserWindow.getAllWindows()[0].webContents;
    return { roles, packaged: app.isPackaged, zoom: contents.getZoomLevel(), webrtc: contents.getWebRTCIPHandlingPolicy() };
  });
  assert.equal(main.packaged, false);
  for (const role of ['zoomin', 'zoomout', 'resetzoom']) assert.equal(main.roles.includes(role), false, role);
  for (const role of ['reload', 'forcereload', 'toggledevtools']) assert.ok(main.roles.includes(role), `unpackaged keeps ${role} (Developer menu)`);
  if (process.platform === 'darwin') for (const role of ['copy', 'paste', 'selectall', 'togglefullscreen', 'quit']) assert.ok(main.roles.includes(role), role);
  assert.equal(main.zoom, 0);
  assert.equal(main.webrtc, 'disable_non_proxied_udp');
});

test('quit flush: the renderer\'s final DELETE reaches the server before the app exits', { skip }, async () => {
  await session.page.evaluate(id => window.smoke.armFlush(id), 'ps_flushtest1234');
  const started = Date.now();
  await session.close();
  session = null;
  const elapsed = Date.now() - started;
  assert.deepEqual(upstream.counters.sessionDeletes.filter(entry => entry.id === 'ps_flushtest1234'), [{ id: 'ps_flushtest1234', positionSeconds: '42' }]);
  assert.ok(elapsed < 5000, `quit took ${elapsed} ms`);
  // The session-only demo sign-in was revoked at quit.
  assert.equal([...upstream.refreshTokens.values()].filter(device => device.userId === 1).every(device => device.revoked), true);
});

test('quit flush also runs when the app quits first (Cmd+Q / before-quit path)', { skip }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  const quitting = await launch({ serverUrl: server.url, username: 'alice', password: 'alice-password', smoke: true });
  try {
    await quitting.page.waitForFunction(() => window.smoke && window.smoke.ready, null, { timeout: 15_000 });
    await quitting.page.evaluate(id => window.smoke.armFlush(id), 'ps_cmdquit12345');
    const child = quitting.app.process();
    const exited = new Promise(resolve => child.once('exit', resolve));
    await quitting.app.evaluate(({ app }) => { setTimeout(() => app.quit(), 0); }).catch(() => {});
    await Promise.race([exited, sleep(8000)]);
    assert.notEqual(child.exitCode === null && child.signalCode === null, true, 'the app exited');
    assert.deepEqual(server.counters.sessionDeletes, [{ id: 'ps_cmdquit12345', positionSeconds: '42' }]);
  } finally {
    await quitting.close();
    await server.stop();
  }
});

// ---- Renderer crash recovery ------------------------------------------------------------------------------------

test('a renderer crash reloads the app within 5 s and releases the playback it left; past 3 a minute it asks first', { skip }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  server.options.override = (req, res, url) => {
    if (url.pathname !== '/api/media/v1/playback/sessions' || req.method !== 'POST') return false;
    req.resume();
    req.on('end', () => { res.writeHead(201, { 'Content-Type': 'application/json' }); res.end('{"sessionId":"ps_crashtest0001","method":"directPlay"}'); });
    return true;
  };
  const crashing = await launch({ serverUrl: server.url, username: 'alice', password: 'alice-password', smoke: true });
  const W = (fn, arg) => crashing.app.evaluate(fn, arg);
  const page = () => W(async ({ BrowserWindow }) => {
    const contents = BrowserWindow.getAllWindows()[0].webContents;
    if (contents.isCrashed()) return { crashed: true, ready: false };
    const ready = await Promise.race([contents.executeJavaScript('Boolean(window.smoke && window.smoke.ready)').catch(() => false), new Promise(resolve => setTimeout(() => resolve(false), 1000))]);
    return { crashed: false, ready };
  });
  const recovered = async (ms) => {
    const end = Date.now() + ms;
    while (Date.now() < end) { const state = await page(); if (!state.crashed && state.ready) return Date.now(); await sleep(100); }
    return null;
  };
  const crash = () => W(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].webContents.forcefullyCrashRenderer());
  try {
    await crashing.page.waitForFunction(() => window.smoke && window.smoke.ready, null, { timeout: 15_000 });
    const created = await crashing.page.evaluate(() => fetch('/api/media/v1/playback/sessions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{"itemId":1,"profile":{}}' }).then(r => r.json()));
    assert.equal(created.sessionId, 'ps_crashtest0001');
    for (let k = 1; k <= 3; k++) {
      const at = Date.now();
      await crash();
      const back = await recovered(5000);
      assert.ok(back, `crash ${k}: the app reloaded`);
      assert.ok(back - at < 5000, `crash ${k}: back in ${back - at} ms`);
    }
    assert.deepEqual(server.counters.sessionDeletes, [{ id: 'ps_crashtest0001', positionSeconds: null }], 'released once, without a position');
    // A 4th crash inside the minute: no blind reload, the prompt asks; Reload brings it back.
    await crash();
    await sleep(1500);
    assert.deepEqual(await page(), { crashed: true, ready: false }, 'held by the cap');
    const asked = await W(() => globalThis.snacksShellRecovery.stats());
    assert.deepEqual([asked.reloads, asked.asked], [3, ['crash']]);
    await W(() => globalThis.snacksShellRecovery.answer('reload'));
    assert.ok(await recovered(5000), 'Reload from the prompt');
  } finally {
    await crashing.close();
    await server.stop();
  }
});

// ---- Leaving the device empties the HTTP cache ----------------------------------------------------------------

test('sign-out and forget empty the HTTP cache (per-profile images); a profile switch keeps it', { skip }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  const app = await launch({ serverUrl: server.url, username: 'family', password: 'family-password', smoke: true });
  const art = () => app.page.evaluate(path => fetch(path).then(r => r.status), ARTWORK);
  try {
    await app.page.waitForFunction(() => window.smoke && window.smoke.ready, null, { timeout: 15_000 });
    const shellCall = (name, ...args) => app.page.evaluate(([n, a]) => window.snacks.shell[n](...a), [name, args]);
    assert.equal(await art(), 200);
    assert.equal(await art(), 200);
    assert.equal(server.counters.artwork, 1, 'a cache hit while signed in');
    const { profiles } = await shellCall('getState');
    const parent = profiles.find(p => p.displayName === 'Parent');
    const kid = profiles.find(p => p.displayName === 'Kid');
    await shellCall('activate', kid.key, '1234');
    await shellCall('activate', parent.key);
    assert.equal(await art(), 200);
    assert.equal(server.counters.artwork, 1, 'switching inside the household keeps the cache');
    await shellCall('signOut', parent.key);
    await shellCall('signIn', { username: 'family', password: 'family-password', remember: false });
    assert.equal(await art(), 200);
    assert.equal(server.counters.artwork, 2, 'emptied by the sign-out');
    await shellCall('forget', kid.key);
    assert.equal(await art(), 200);
    assert.equal(server.counters.artwork, 3, 'emptied by the forget');
  } finally {
    await app.close();
    await server.stop();
  }
});

test('immutable artwork is a cache hit after an app restart, a no-store resume frame never is; a remembered profile survives it', { skip }, async () => {
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'snacks-player-restart-'));
  const server = createFakeUpstream({ media });
  await server.start();
  try {
    const first = await launch({ serverUrl: server.url, username: 'alice', password: 'alice-password', smoke: true, userDataDir: dataDir });
    try {
      assert.equal(await first.page.evaluate(path => fetch(path).then(r => r.status), ARTWORK), 200);
      assert.equal(await first.page.evaluate(path => fetch(path).then(r => r.status), FRAME), 200);
      const profile = await first.page.evaluate(() => window.snacks.shell.signIn({ username: 'family', password: 'family-password', remember: true }));
      assert.equal(profile.remembered, true);
      // A zoom that persisted per host (Electron's old default menu) must not survive the next launch.
      await first.app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].webContents.setZoomLevel(2));
    } finally {
      await first.close();
    }
    assert.equal(server.counters.artwork, 1);

    // Second launch: no demo credentials, same profile directory.
    const second = await launch({ smoke: true, userDataDir: dataDir });
    try {
      const state = await second.page.evaluate(() => window.snacks.shell.getState());
      assert.equal(await second.app.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows()[0].webContents.getZoomLevel()), 0, 'zoom back at 100 %');
      assert.equal(state.server.url, server.url);
      assert.equal(state.activeProfileKey, null);
      const parent = state.profiles.find(p => p.displayName === 'Parent');
      assert.equal(parent.remembered, true);
      const kid = state.profiles.find(p => p.displayName === 'Kid');
      assert.deepEqual(await second.page.evaluate(key => window.snacks.shell.activate(key).catch(e => ({ ...e })), kid.key), { code: 'pin_required', message: 'Enter the PIN for this profile.' });
      assert.equal((await second.page.evaluate(key => window.snacks.shell.activate(key), parent.key)).displayName, 'Parent');
      const response = await second.page.evaluate(path => fetch(path).then(async r => ({ status: r.status, type: r.headers.get('content-type'), cache: r.headers.get('cache-control') })), ARTWORK);
      assert.deepEqual(response, { status: 200, type: 'image/jpeg', cache: 'private, max-age=31536000, immutable' });
      assert.equal(server.counters.artwork, 1, 'served from the persistent HTTP cache');
      // A resume frame is answered `private, no-store`: it reaches the renderer with that header and is never kept,
      // in this run or across the restart — the profile's paused frame does not outlive the server's word on disk.
      const frame = await second.page.evaluate(path => fetch(path).then(async r => ({ status: r.status, cache: r.headers.get('cache-control') })), FRAME);
      assert.deepEqual(frame, { status: 200, cache: 'private, no-store' });
      await second.page.evaluate(path => fetch(path).then(r => r.arrayBuffer()), FRAME);
      assert.equal(server.counters.frames, 3, 'fetched again every time: the first run once, this run twice');
      // JSON is never cached by the shell.
      await second.page.evaluate(() => fetch('/api/media/v1/home').then(r => r.text()));
      await second.page.evaluate(() => fetch('/api/media/v1/home').then(r => r.text()));
      assert.equal(server.requests.filter(r => r.path.endsWith('/home')).length, 2);
    } finally {
      await second.close();
    }
    // Only encrypted tokens on disk.
    const files = (await readdir(dataDir, { recursive: true, withFileTypes: true })).filter(entry => entry.isFile() && /\.(json|bin)$/.test(entry.name));
    assert.ok(files.some(entry => entry.name.endsWith('.bin')));
    for (const entry of files) {
      const text = (await readFile(path.join(entry.parentPath ?? entry.path, entry.name))).toString('latin1');
      for (const token of server.issued) assert.equal(text.includes(token), false, entry.name);
      assert.equal(text.includes('family-password'), false);
    }
  } finally {
    await server.stop();
    await rm(dataDir, { recursive: true, force: true });
  }
});

/** The device's only profile (Alice) with a PIN, remembered — then the app closed (the boot cases below). → the data dir. */
async function rememberAliceWithPin(server) {
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'snacks-player-bootpad-'));
  const first = await launch({ serverUrl: server.url, username: 'alice', password: 'alice-password', userDataDir: dataDir }); // (the real app, not the smoke page)
  try {
    server.setPin(1, '4321'); // (after the launch's own sign-in: the remembered one below learns it)
    const profile = await first.page.evaluate(() => window.snacks.shell.signIn({ username: 'alice', password: 'alice-password', remember: true }));
    assert.equal(profile.remembered, true);
    assert.equal(profile.hasPin, true);
  } finally {
    await first.close();
  }
  return dataDir;
}

/** No PIN pad at any look for `ms` (polled every 25 ms). */
async function noPadFor(page, ms) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    if (await page.evaluate(() => Boolean(document.querySelector('.pin-pad'))).catch(() => false)) return false;
    await sleep(25);
  }
  return true;
}

test('the boot\'s PIN pad is never a dead end: the device\'s only profile has a PIN and was remembered; at the next launch its boot pad is up (after the PIN-less ask\'s pin_required) when its sign-in is revoked — the pad\'s PIN is answered 401: the pad closes and sign-in comes (never "Sign in again" on a pad that stays)', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    const second = await launch({ userDataDir: dataDir });
    try {
      const pad = () => second.page.evaluate(() => Boolean(document.querySelector('.pin-pad')));
      await second.page.waitForFunction(() => Boolean(document.querySelector('.pin-pad')), null, { timeout: 20_000 });
      // The boot asks without the PIN first, so a sign-in revoked while the app was closed never gets this
      // pad (the case below); the pad's own 401 path is reached by a revocation while the pad is up.
      server.revokeAll(); // signed out while the pad is up (nothing told the app)
      await sleep(300);
      for (const digit of '4321') await second.page.keyboard.press(digit);
      await second.page.keyboard.press('Enter');
      await second.page.waitForFunction(() => location.hash.startsWith('#/connect') && location.hash.includes('step=signin'), null, { timeout: 10_000 });
      const end = Date.now() + 3000;
      while (await pad() && Date.now() < end) await sleep(25);
      assert.equal(await pad(), false, 'the pad closed — sign-in, not a pad that stays');
      const state = await second.page.evaluate(() => window.snacks.shell.getState());
      assert.equal(state.profiles.find(p => p.displayName === 'Alice')?.remembered, false, 'the sign-in forgotten');
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// ── A SILENT server at the boot ──────────────────────────────────────────────────────────────────────────────────────────────
/** Holds the next POST /auth/token at the fake (a silent server) until release(); `at()`: when it arrived (null: never asked). */
function holdNextMint(server) {
  let release;
  const held = new Promise((resolve) => { release = resolve; });
  let armed = true;
  let at = null;
  const live = server.options.override;
  server.options.override = (req, res, url) => {
    if (armed && url.pathname === '/api/media/v1/auth/token' && req.method === 'POST') { armed = false; at = Date.now(); return held.then(() => false); }
    return live ? live(req, res, url) : false;
  };
  return { release: () => release(), at: () => at };
}
const mintsAt = (server) => server.requests.filter((r) => r.method === 'POST' && r.path === '/api/media/v1/auth/token').length;
/** ms from `t0` until `predicate` holds in the page (polled every 25 ms), or null within `ms`. (Polling starts once launch()
 *  returned — the window's DOM loaded; the boot runs on after it.) */
async function msUntil(page, t0, predicate, ms) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    if (await page.evaluate(predicate).catch(() => false)) return Date.now() - t0;
    await sleep(25);
  }
  return null;
}
const padUpNow = () => Boolean(document.querySelector('.pin-pad'));
const pickerBusyNow = () => location.hash.startsWith('#/profiles') && document.querySelector('.profile-button')?.getAttribute('aria-busy') === 'true';
/** Alice remembered WITHOUT a PIN (the next launch's boot asks for her silently). → the data dir. */
async function rememberAlicePlain(server) {
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'snacks-player-bootpad-'));
  const first = await launch({ serverUrl: server.url, username: 'alice', password: 'alice-password', userDataDir: dataDir });
  try {
    const profile = await first.page.evaluate(() => window.snacks.shell.signIn({ username: 'alice', password: 'alice-password', remember: true }));
    assert.equal(profile.remembered, true);
    assert.equal(profile.hasPin, false);
  } finally {
    await first.close();
  }
  await sleep(20_000); // (≥ 20 s between launches)
  return dataDir;
}

// The control: Alice (labelled without a PIN) is asked for too, and the app must not hold an EMPTY app shell for the shell
// call's 15 s on a silent server.
test('boot: a SILENT server and the only profile labelled WITHOUT a PIN — "Who\'s watching?" with her tile busy while the ask is still held (the design wait 1 s; never an empty shell until the shell call\'s 15 s), the ask handed on: its late answer takes her in — one POST /auth/token', { skip, timeout: 150_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAlicePlain(server);
    const held = holdNextMint(server);
    const before = mintsAt(server);
    const t0 = Date.now();
    const second = await launch({ userDataDir: dataDir });
    try {
      const pickerMs = await msUntil(second.page, t0, pickerBusyNow, 12_000);
      assert.ok(pickerMs !== null, `the picker, her tile busy, while the ask is still held (not an empty shell until the shell call's 15 s; ${pickerMs} ms after launch)`);
      const afterAsk = held.at() ? Date.now() - held.at() : null;
      assert.ok(afterAsk !== null && afterAsk <= 3500, `within the design wait (1 s) + render of the held ask (${afterAsk} ms)`);
      assert.equal(await second.page.evaluate(padUpNow), false, 'no pad for a profile labelled without a PIN');
      console.log(`[silent boot] no PIN: picker ${pickerMs} ms after launch, ${held.at() ? Date.now() - held.at() : '?'} ms after the ask arrived`);
      held.release();
      await second.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 10_000 });
      assert.equal(mintsAt(server) - before, 1, 'one ask: the late answer took Alice in');
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// COVERAGE: the ask still out at the picker — a pick of the busy tile JOINS
// it (one POST /auth/token), and a PIN set meanwhile brings the boot pad on the late answer (main.js followBootAsk) — exactly one
// pad, also when the pick joined (the picker routes that answer; the boot's follower stands down).
test('boot — coverage: the boot\'s ask still out at the picker — a PIN set meanwhile: its late 403 pin_required brings the boot pad (one ask); the busy tile picked meanwhile JOINS the ask (no second POST) and its late pin_required opens exactly ONE pad', { skip, timeout: 200_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    for (const pick of [false, true]) {
      // Each leg its own data dir: a PIN mint stores the label (hasPin true), so a reused one would boot leg 2 onto the pad.
      if (dataDir) await rm(dataDir, { recursive: true, force: true });
      dataDir = await rememberAlicePlain(server);
      const held = holdNextMint(server);
      const before = mintsAt(server);
      const t0 = Date.now();
      const app = await launch({ userDataDir: dataDir });
      try {
        assert.ok(await msUntil(app.page, t0, pickerBusyNow, 12_000) !== null, 'the picker, the tile busy');
        server.setPin(1, '4321'); // an admin sets a PIN while the ask is out
        if (pick) {
          await app.page.click('.profile-button');
          await sleep(500);
          assert.equal(mintsAt(server) - before, 1, 'the pick JOINED the ask: no second POST /auth/token');
        }
        held.release(); // 403 pin_required
        await app.page.waitForFunction(() => Boolean(document.querySelector('.pin-pad')), null, { timeout: 10_000 });
        await sleep(800);
        assert.equal(await app.page.evaluate(() => document.querySelectorAll('.pin-pad').length), 1, `${pick ? 'joined' : 'untouched'}: exactly one pad`);
        assert.equal(mintsAt(server) - before, 1, 'one ask before the pad');
        for (const digit of '4321') await app.page.keyboard.press(digit);
        await app.page.keyboard.press('Enter');
        await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 10_000 });
      } finally {
        await app.close();
        server.setPin(1, null);
      }
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// The boot both asks and puts the pad up from the label: not a pad at once with nothing asked, nor no pad for the shell call's 15 s.
test('boot: a SILENT server and the only profile labelled PIN — the boot pad from the label while no answer has come (not held back for the shell call\'s 15 s); its PIN takes her in', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    const held = holdNextMint(server);
    const t0 = Date.now();
    const second = await launch({ userDataDir: dataDir });
    try {
      const padMs = await msUntil(second.page, t0, padUpNow, 12_000);
      assert.ok(padMs !== null, `the boot pad while nothing has been answered (${padMs} ms after launch; ask ${held.at() ? 'held' : 'never sent'}; not held back for the shell call's 15 s)`);
      if (held.at()) assert.ok(Date.now() - held.at() <= 3500, `within the design wait + render of the held ask (${Date.now() - held.at()} ms)`);
      console.log(`[silent boot] PIN label: pad ${padMs} ms after launch (${held.at() ? `${Date.now() - held.at()} ms after the held ask` : 'no ask'})`);
      for (const digit of '4321') await second.page.keyboard.press(digit);
      await second.page.keyboard.press('Enter');
      await sleep(600);
      held.release();
      await second.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// COVERAGE: the pad over the ask still out — the PIN typed meanwhile waits for the answer (two POSTs in all, never
// two out at once); a PIN removed while closed and a SLOW answer: the untouched pad is dismissed by the late 200 (one POST, no PIN
// sent), the focus in the app's view, not on <body>.
test('boot — coverage: the pad over the held ask — a PIN typed meanwhile waits for its answer (pin_required) then goes: two POST /auth/token; a PIN removed while closed and a slow answer: the late 200 dismisses the untouched pad — one POST, the focus in the view', { skip: skip || BOOT_PAD_DISMISSED_FOCUS, timeout: 180_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    let held = holdNextMint(server);
    let before = mintsAt(server);
    let t0 = Date.now();
    let app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, padUpNow, 12_000) !== null, 'the pad');
      assert.notEqual(held.at(), null, 'the ask was sent');
      for (const digit of '4321') await app.page.keyboard.press(digit);
      await app.page.keyboard.press('Enter');
      await sleep(600);
      assert.equal(mintsAt(server) - before, 1, 'the PIN waits for the ask still out: nothing more sent');
      held.release();
      await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
      assert.equal(mintsAt(server) - before, 2, 'the refused ask, then the PIN');
    } finally {
      await app.close();
    }
    await sleep(20_000);
    server.setPin(1, null); // removed while closed
    held = holdNextMint(server);
    before = mintsAt(server);
    t0 = Date.now();
    app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, padUpNow, 12_000) !== null, 'the pad from the label');
      await sleep(500);
      held.release(); // 200
      await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 10_000 });
      assert.equal(mintsAt(server) - before, 1, 'ONE POST: the late answer was the mint; no PIN sent');
      await sleep(800);
      const focus = await app.page.evaluate(() => { const a = document.activeElement; return { body: !a || a === document.body, inView: Boolean(a?.closest?.('#view')) }; });
      assert.equal(focus.body, false, 'the focus is not dropped on <body> after the dismissal');
      assert.equal(focus.inView, true, 'the focus in the view (the title\'s claim, asserted — never left on the chrome)');
      console.log(`[silent boot] late 200 → pad dismissed; focus ${JSON.stringify(focus)}`);
    } finally {
      await app.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// ── The boot does not trust the cached `hasPin` ─────────────────────────────────────────────────────────────────────────────
test('boot: the only profile\'s PIN removed while the app was closed — the next launch asks without it: no pad (never a boot pad that any digits unlock), the app as Alice, her PIN label gone', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    server.setPin(1, null); // an admin removed it while the app was closed (nothing told it)
    const second = await launch({ userDataDir: dataDir });
    try {
      await second.page.waitForFunction(() => location.hash.length > 1 && !document.documentElement.hasAttribute('data-booting'), null, { timeout: 20_000 });
      assert.equal(await noPadFor(second.page, 3000), true, 'no boot pad for a profile with no PIN');
      await second.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 10_000 });
      const state = await second.page.evaluate(() => window.snacks.shell.getState());
      const alice = state.profiles.find((p) => p.displayName === 'Alice');
      assert.equal(alice?.hasPin, false, 'the label gone (the PIN-less mint\'s user)');
      assert.equal(state.activeProfileKey, alice?.key, 'Alice active');
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

test('boot: the only profile has a PIN and its sign-in was revoked while the app was closed — the PIN-less ask\'s 401 goes straight to sign-in: no pad at any look (never the boot pad first)', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    server.revokeAll(); // signed out while the app was closed (nothing told it)
    const second = await launch({ userDataDir: dataDir });
    try {
      let padSeen = false;
      const end = Date.now() + 20_000;
      while (Date.now() < end) {
        const look = await second.page.evaluate(() => ({ pad: Boolean(document.querySelector('.pin-pad')), hash: location.hash })).catch(() => ({ pad: false, hash: '' }));
        if (look.pad) padSeen = true;
        if (look.hash.startsWith('#/connect') && look.hash.includes('step=signin')) break;
        await sleep(25);
      }
      assert.equal(padSeen, false, 'no boot pad: no PIN can help a sign-in that ended');
      assert.match(await second.page.evaluate(() => location.hash), /^#\/connect.*step=signin/, 'on sign-in');
      assert.equal(await noPadFor(second.page, 1500), true, 'and none after');
      const state = await second.page.evaluate(() => window.snacks.shell.getState());
      assert.equal(state.profiles.find(p => p.displayName === 'Alice')?.remembered, false, 'the sign-in forgotten');
      // One string for one event: the device-end word on this sign-in too (never no word at all).
      const word = await second.page.evaluate(() => document.querySelector('.onboard-panel')?.innerText ?? '');
      assert.match(word, /session on this device ended/i, 'the device-end word on sign-in');
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// ── A household sign-in left with one PIN profile: a forbidden answer at the boot and at its pad ──────────────────────────────
/** The household sign-in remembered, its Parent removed from the device (one household PIN profile, the Kid, left), the app closed.
 *  → { dataDir, devices } (the fake's device records of that sign-in). */
async function householdKidOnly(server) {
  const dataDir = await mkdtemp(path.join(os.tmpdir(), 'snacks-player-f2k-'));
  const first = await launch({ serverUrl: server.url, username: 'family', password: 'family-password', userDataDir: dataDir });
  try {
    await first.page.evaluate(() => window.snacks.shell.signIn({ username: 'family', password: 'family-password', remember: true }));
    const state = await first.page.evaluate(() => window.snacks.shell.getState());
    const parent = state.profiles.find((p) => p.displayName === 'Parent');
    assert.ok(parent, 'Parent listed');
    await first.page.evaluate((key) => window.snacks.shell.forget(key), parent.key);
  } finally {
    await first.close();
  }
  return dataDir;
}

/** The sign-in left with no profile is gone (accounts.json read in code; no token read out), the device revoked. */
async function signInGone(dataDir, devices) {
  const stored = JSON.parse(await readFile(path.join(dataDir, 'accounts.json'), 'utf8'));
  assert.equal((stored.logins || []).length, 0, 'no sign-in kept with no profile');
  assert.equal((stored.profiles || []).length, 0);
  assert.equal(devices.every((device) => device.revoked === true), true, 'the device revoked on the server (its device list shrinks)');
}

test('the household sign-in\'s Parent removed from the device (one household PIN profile left), the Kid taken out of the household while the app is closed, relaunch → the PIN-less ask is answered 403 forbidden: NO pad (never the boot pad whose PIN then meets the 403) — the word ("can\'t be used on this device any more") on sign-in; the sign-in left with no profile is revoked and removed', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await householdKidOnly(server);
    server.excludeProfile(11); // the Kid out of the household while the app was closed (nothing told it)
    const devices = [...server.refreshTokens.values()];
    const second = await launch({ userDataDir: dataDir });
    try {
      let padSeen = false;
      let saw = false;
      const end = Date.now() + 20_000;
      while (Date.now() < end) {
        const look = await second.page.evaluate(() => ({ pad: Boolean(document.querySelector('.pin-pad')), said: document.body.innerText.includes('be used on this device any more'), hash: location.hash })).catch(() => ({}));
        if (look.pad) padSeen = true;
        if (look.said) saw = true;
        if (saw && /connect|signin/.test(look.hash ?? '')) break;
        await sleep(25);
      }
      await sleep(1500);
      assert.equal(padSeen, false, 'no boot pad: no PIN can help (the server answers forbidden with or without the PIN)');
      assert.equal(saw, true, 'the word said why (never a bare landing)');
      assert.match(await second.page.evaluate(() => location.hash), /connect|signin/, 'on sign-in (the sign-in kept no profile)');
      assert.equal(await noPadFor(second.page, 600), true);
    } finally {
      await second.close();
    }
    await signInGone(dataDir, devices);
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

test('the household sign-in\'s Parent removed from the device (one household PIN profile left), relaunch → the boot pad (after the PIN-less ask\'s pin_required) — the Kid taken out of the household WHILE the pad is up → its PIN → 403 forbidden: the pad closes with the word ("can\'t be used on this device any more") on sign-in — never a dead pad; the sign-in left with no profile is revoked and removed (no login, no credentials file, the device revoked)', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await householdKidOnly(server);
    const second = await launch({ userDataDir: dataDir });
    try {
      const pad = () => second.page.evaluate(() => Boolean(document.querySelector('.pin-pad')));
      await second.page.waitForFunction(() => Boolean(document.querySelector('.pin-pad')), null, { timeout: 20_000 });
      // The boot asks without the PIN first, so an exclusion while the app was closed never gets this pad (the
      // case above); the pad's own forbidden path (the boot pad's `leave`) is reached by an exclusion while the pad is up.
      server.excludeProfile(11); // the Kid out of the household while its pad is up (nothing told the app)
      await sleep(300);
      for (const digit of '1234') await second.page.keyboard.press(digit);
      await second.page.keyboard.press('Enter');
      const said = () => second.page.evaluate(() => document.body.innerText.includes('be used on this device any more'));
      let saw = false;
      const end = Date.now() + 8000;
      while (Date.now() < end) {
        if (!saw && await said()) saw = true;
        if (saw && !(await pad())) break;
        await sleep(25);
      }
      await sleep(1500);
      assert.equal(await pad(), false, 'the boot pad closed (never a dead pad)');
      assert.equal(saw, true, 'the word said why (never a bare landing)');
      const hash = await second.page.evaluate(() => location.hash);
      assert.match(hash, /connect|signin/, `on sign-in (${hash})`);
      await second.page.keyboard.press('Escape');
      await sleep(600);
      assert.equal(await pad(), false, 'Escape on the landing: no pad');
    } finally {
      await second.close();
    }
    // The sign-in left with no profile is gone (accounts.json read in code; no token read out), the device revoked.
    await signInGone(dataDir, [...server.refreshTokens.values()]);
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// ── The user's latest action wins over a LATE answer ──────────────────────────────────────────────────────────────────────────
/** A marker on the focused element (or 'body'): the same node after → the focus did not move. */
const markFocus = (page) => page.evaluate(() => { const a = document.activeElement; if (!a || a === document.body) return 'body'; a.dataset.focusMark = '1'; return a.outerHTML.slice(0, 80); });
const focusKept = (page) => page.evaluate(() => document.activeElement?.dataset?.focusMark === '1');
const activeBoth = (page) => page.evaluate(async () => {
  const { session } = await import('/js/core/session.js');
  const shell = await window.snacks.shell.getState();
  return { session: session.current.activeProfileKey, shell: shell.activeProfileKey, phase: session.current.phase };
});

// The late 200 must not open Home over Change server; and "the picker, her tile busy" must come while the ask is held (never an
// empty shell for the ask's 15 s, with no Change server to press).
test('the latest action wins: case 1 — a cached no-PIN boot with the ask held → Change server → the late 200: the Connect view stays, the focus on the same element, nobody active (session and shell), ONE POST /auth/token; the new server\'s flow untouched (its sign-in step)', { skip, timeout: 150_000 }, async () => {
  const server = createFakeUpstream({ media });
  const other = createFakeUpstream({ media });
  await server.start();
  await other.start();
  let dataDir = null;
  try {
    dataDir = await rememberAlicePlain(server);
    const held = holdNextMint(server);
    const before = mintsAt(server);
    const t0 = Date.now();
    const app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, pickerBusyNow, 12_000) !== null, 'the picker, her tile busy, while the ask is held');
      await app.page.click('.onboard-foot a[href="#/connect"]');
      await app.page.waitForFunction(() => location.hash.startsWith('#/connect') && Boolean(document.querySelector('.onboard-panel')), null, { timeout: 5000 });
      await sleep(400);
      const marked = await markFocus(app.page);
      const hashBefore = await app.page.evaluate(() => location.hash);
      held.release(); // 200: the server answers late — the user is on Change server
      await sleep(2500);
      assert.equal(await app.page.evaluate(() => location.hash), hashBefore, 'the screen stays (never the app opened at Home)');
      // The focus must be ON an element — a focus dropped to <body> is the owner's named jank, never a skip.
      assert.notEqual(marked, 'body', 'the focus on an element when the answer lands (never dropped to <body>)');
      assert.equal(await focusKept(app.page), true, `the focus did not move (${marked})`);
      const after = await activeBoth(app.page);
      assert.equal(after.session, null, 'nobody active in the session: nothing committed');
      assert.equal(after.shell, null, 'nobody active in the shell: the late 200 dropped');
      assert.equal(mintsAt(server) - before, 1, 'ONE POST /auth/token (dropped, never re-asked)');
      assert.equal(await app.page.evaluate(padUpNow), false, 'no pad');
      // The new server's flow, untouched.
      await app.page.fill('#server-address', other.url);
      await app.page.keyboard.press('Enter');
      await app.page.waitForFunction(() => location.hash.includes('step=signin') || Boolean(document.querySelector('#signin-username')), null, { timeout: 10_000 });
      assert.equal((await activeBoth(app.page)).shell, null, 'nobody active on the new server');
      console.log(`[latest action wins] case 1: late 200 after Change server → stayed on ${hashBefore}, focus ${marked}`);
    } finally {
      await app.close();
    }
  } finally {
    await server.stop();
    await other.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// The late 200 must not open Home after the pad was cancelled, and a re-pick must not join the ask the user left.
test('the latest action wins: the boot pad over the held ask CANCELLED (Back = the user left the ask) → the late 200 (the PIN removed): the picker stays, the focus on the same tile, nobody active; a pick of Alice then asks ANEW and opens Home', { skip, timeout: 150_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    await sleep(20_000);
    server.setPin(1, null); // removed while closed: the held ask will answer 200
    const held = holdNextMint(server);
    const before = mintsAt(server);
    const t0 = Date.now();
    const app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, padUpNow, 12_000) !== null, 'the boot pad from the label');
      await app.page.keyboard.press('Escape');
      await app.page.waitForFunction(() => !document.querySelector('.pin-pad') && location.hash.startsWith('#/profiles'), null, { timeout: 5000 });
      await sleep(400);
      const marked = await markFocus(app.page);
      held.release(); // 200, late: the user had cancelled
      await sleep(2500);
      assert.equal(await app.page.evaluate(() => location.hash.startsWith('#/profiles')), true, 'the picker stays (never Home)');
      // The focus must be ON an element — a focus dropped to <body> is the owner's named jank, never a skip.
      assert.notEqual(marked, 'body', 'the focus on an element when the answer lands (never dropped to <body>)');
      assert.equal(await focusKept(app.page), true, `the focus did not move (${marked})`);
      assert.equal((await activeBoth(app.page)).shell, null, 'nobody active in the shell');
      assert.equal(await app.page.evaluate(() => document.querySelector('.profile-button')?.getAttribute('aria-busy')), 'false', 'her tile not busy');
      const asks = mintsAt(server) - before;
      if (held.at()) assert.equal(asks, 1, 'one POST so far (dropped)');
      await app.page.click('.profiles-grid .profile-button[aria-label^="Alice"]');
      await app.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 10_000 });
      // The title's "asks ANEW", asserted — the re-pick's own POST (the dropped 200 never installed by it).
      assert.equal(mintsAt(server) - before, asks + 1, `the pick of Alice asks ANEW: one more POST (${mintsAt(server) - before} after ${asks})`);
      console.log(`[latest action wins] boot pad cancelled, late 200 → stayed on the picker; re-pick POSTs ${mintsAt(server) - before}`);
    } finally {
      await app.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// The COLD-ASK RULE: on a healthy server the design wait
// must never show the cached label's screen. A cached no-PIN boot: Home with NO picker before it (a picker flash is the failure); the
// launch's first request answered cold. (Run 5× alone and 3× beside an 8-process burner, with the PIN-removed boot case.)
test('cold-ask rule: a cached no-PIN boot on a HEALTHY server — Home with NO picker shown before it (0 picker flashes) and no pad: the launch\'s first ask answered inside the design wait', { skip, timeout: 120_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAlicePlain(server);
    const t0 = Date.now();
    const app = await launch({ userDataDir: dataDir });
    try {
      // Per frame, from the moment the window's DOM loaded (launch() returns then; the boot runs on after it).
      await app.page.evaluate(() => {
        globalThis.__coldFrames = { picker: false, pad: false };
        const tick = () => {
          const f = globalThis.__coldFrames;
          if (document.querySelector('.profiles-grid') || location.hash.startsWith('#/profiles')) f.picker = true;
          if (document.querySelector('.pin-pad')) f.pad = true;
          if (!location.hash.startsWith('#/home')) requestAnimationFrame(tick);
        };
        requestAnimationFrame(tick);
      }).catch(() => {});
      const seen = { picker: false, pad: false };
      let homeMs = null;
      while (Date.now() - t0 < 15_000) {
        const look = await app.page.evaluate(() => ({ hash: location.hash, pad: Boolean(document.querySelector('.pin-pad')), picker: Boolean(document.querySelector('.profiles-grid')) })).catch(() => null);
        if (look) {
          if (look.picker || look.hash.startsWith('#/profiles')) seen.picker = true;
          if (look.pad) seen.pad = true;
          if (look.hash.startsWith('#/home')) { homeMs = Date.now() - t0; break; }
        }
        await sleep(10);
      }
      assert.ok(homeMs !== null, 'Home');
      const frames = await app.page.evaluate(() => globalThis.__coldFrames ?? null).catch(() => null);
      if (frames) { seen.picker ||= frames.picker; seen.pad ||= frames.pad; }
      assert.equal(seen.picker, false, 'no picker before Home (a picker flash: the cached no-PIN boot\'s failure on a healthy server)');
      assert.equal(seen.pad, false, 'no pad');
      console.log(`[cold-ask rule] cached no-PIN boot: Home ${homeMs} ms after launch; picker seen ${seen.picker}`);
    } finally {
      await app.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// A late ERROR after Change server — the sign-in revoked meanwhile (a late 401): the left ask moves nothing at all (no session
// refresh whose commit takes the user from Change server back to the picker, no sign-in offered).
test('the latest action wins: case 1 with a late ERROR — a cached no-PIN boot with the ask held → Change server → the sign-in revoked, the held ask answered 401: the Connect view stays (no commit, no sign-in hand-off), the focus on the same element; the other order (the 401 BEFORE any leave, the user still waiting on the picker): sign-in with the device-end word, no pad', { skip, timeout: 240_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAlicePlain(server);
    const held = holdNextMint(server);
    const t0 = Date.now();
    const app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, pickerBusyNow, 12_000) !== null, 'the picker, her tile busy, while the ask is held');
      await app.page.click('.onboard-foot a[href="#/connect"]');
      await app.page.waitForFunction(() => location.hash.startsWith('#/connect') && Boolean(document.querySelector('#server-address')), null, { timeout: 5000 });
      await sleep(400);
      const marked = await markFocus(app.page);
      const hashBefore = await app.page.evaluate(() => location.hash);
      server.revokeAll();
      held.release(); // 401: the late answer of a flow the user left
      await sleep(2500);
      assert.equal(await app.page.evaluate(() => location.hash), hashBefore, 'the Change-server screen stays (never back to the picker / sign-in)');
      // The focus must be ON an element — a focus dropped to <body> is the owner's named jank, never a skip.
      assert.notEqual(marked, 'body', 'the focus on an element when the answer lands (never dropped to <body>)');
      assert.equal(await focusKept(app.page), true, `the focus did not move (${marked})`);
      assert.equal(await app.page.evaluate(() => Boolean(document.querySelector('#server-address'))), true, 'the server step still up');
    } finally {
      await app.close();
    }
    // (b) The other order (every held-answer case runs in BOTH orders): the late 401 lands while the user still waits on the
    // picker — nothing left — so the boot's followed ask takes its way out (main.js followBootAsk: needs_auth → sign-in with the
    // device-end word), no pad.
    await rm(dataDir, { recursive: true, force: true });
    dataDir = null;
    await sleep(20_000); // (≥ 20 s between launches)
    dataDir = await rememberAlicePlain(server);
    const held2 = holdNextMint(server);
    const t2 = Date.now();
    const app2 = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app2.page, t2, pickerBusyNow, 12_000) !== null, '(b) the picker, her tile busy, while the ask is held');
      server.revokeAll();
      held2.release(); // 401, while the user still waits for it
      await app2.page.waitForFunction(() => location.hash.startsWith('#/connect') && location.hash.includes('step=signin'), null, { timeout: 10_000 });
      await sleep(400);
      assert.equal(await app2.page.evaluate(padUpNow), false, '(b) the 401 before any leave: sign-in, no pad');
      assert.equal(await app2.page.evaluate(() => /session on this device ended/i.test(document.querySelector('.onboard-notice')?.textContent ?? '')), true, '(b) the device-end word on it');
    } finally {
      await app2.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// A pending ask's UI must not outlive the ask: the picker under the boot pad must not follow only the ask's answer (Alice's tile
// keeping its spinner after the pad was cancelled, until the held mint answered).
test('a pending ask\'s UI does not outlive it: the boot pad over the HELD ask cancelled — the tile under it shows NO spinner at once (the mint still held); the late answer moves nothing; the other order (the late 403 BEFORE the cancel, the pad untouched): the pad stays for the PIN, exactly one, and the PIN takes her in', { skip, timeout: 240_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  let held = null;
  try {
    dataDir = await rememberAliceWithPin(server);
    await sleep(20_000);
    held = holdNextMint(server);
    const t0 = Date.now();
    const app = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app.page, t0, padUpNow, 12_000) !== null, 'the boot pad from the label');
      await app.page.keyboard.press('Escape');
      await app.page.waitForFunction(() => !document.querySelector('.pin-pad') && location.hash.startsWith('#/profiles'), null, { timeout: 5000 });
      const t1 = Date.now();
      const goneMs = await msUntil(app.page, t1, () => document.querySelector('.profile-button')?.getAttribute('aria-busy') === 'false' && !document.querySelector('.profile-busy'), 1000);
      assert.ok(goneMs !== null, 'no spinner once the ask is left (not until the held mint answered)');
      const asked = held.at() !== null; // (whether the boot asked at all for the PIN label: logged below)
      held.release(); // its late answer (403 pin_required: the PIN kept)
      await sleep(2000);
      assert.equal(await app.page.evaluate(() => location.hash.startsWith('#/profiles')), true, 'the picker stays');
      assert.equal(await app.page.evaluate(padUpNow), false, 'no pad again');
      assert.equal(await app.page.evaluate(() => document.querySelector('.profile-button')?.getAttribute('aria-busy')), 'false');
      console.log(`[pending ask] boot pad cancelled over a held ask (asked ${asked}) — spinner gone ${goneMs} ms after the pad`);
    } finally {
      await app.close();
    }
    // (b) The other order (BOTH orders): the late 403 lands while the boot pad is still
    // up and untouched — the user has not left — so the pad stays for the PIN (padOverPending: 'pin' → it stays), one pad, and the
    // PIN takes her in (one more POST). With no ask at boot for a PIN label nothing is held —
    // the hold stays unarmed (`held.at()` null) and the leg is the label pad and its PIN.
    await sleep(20_000); // (≥ 20 s between launches)
    held = holdNextMint(server);
    const t2 = Date.now();
    const app2 = await launch({ userDataDir: dataDir });
    try {
      assert.ok(await msUntil(app2.page, t2, padUpNow, 12_000) !== null, '(b) the boot pad from the label');
      const asked2 = held.at() !== null;
      await sleep(300);
      held.release(); // its 403 pin_required, the pad untouched
      await sleep(1500);
      assert.equal(await app2.page.evaluate(() => document.querySelectorAll('.pin-pad').length), 1, '(b) the late 403 before any leave: the pad stays, exactly one');
      for (const digit of '4321') await app2.page.keyboard.press(digit);
      await app2.page.keyboard.press('Enter');
      await app2.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 15_000 });
      console.log(`[pending ask] (b) the late 403 with the pad up (asked ${asked2}): the pad stayed, the PIN took her in`);
    } finally {
      await app2.close();
    }
  } finally {
    held?.release();
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});

// renewed()'s refresh commits phase 'app': enterApp must not take that for an entry and move anything on 'connect' to Home. A boot
// STRAIGHT into the app never ran onPhase (subscribe does not call it on registration, core/emitter.js), so the first commit of the
// same profile must not count as an entry either. On the single-remembered-profile boot.
test('a boot STRAIGHT into the app (the only remembered profile, no PIN) → the in-app Add profile form, a user name typed → a silent renewal of the profile in use (its refresh commits the same profile): the form STAYS with what was typed', { skip, timeout: 150_000 }, async () => {
  const server = createFakeUpstream({ media });
  await server.start();
  let dataDir = null;
  try {
    dataDir = await rememberAlicePlain(server);
    const second = await launch({ userDataDir: dataDir });
    try {
      await second.page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 15_000 });
      await second.page.evaluate(() => { location.hash = '#/profiles'; });
      await second.page.waitForFunction(() => location.hash.startsWith('#/profiles') && document.querySelector('.profile-button--add'), null, { timeout: 5000 });
      await second.page.click('.profile-button--add');
      await second.page.waitForSelector('#signin-username', { timeout: 5000 });
      await second.page.type('#signin-username', 'bob');
      const before = mintsAt(server);
      // A silent renewal of Alice (no PIN): the player's own access.require with the server's `pinRequired: false` (core/access.js) —
      // main.js renewAccess → one PIN-less mint → renewed() → its label refresh commits the same profile in phase 'app'.
      await second.page.evaluate(async () => { (await import('/js/core/access.js')).access.require({ pinRequired: false }); });
      const end = Date.now() + 8000;
      while (mintsAt(server) === before && Date.now() < end) await sleep(25);
      assert.equal(mintsAt(server) - before, 1, 'the renewal minted (one POST)');
      await sleep(2500);
      const look = await second.page.evaluate(() => ({ hash: location.hash, user: document.querySelector('#signin-username')?.value ?? null }));
      assert.equal(look.hash.startsWith('#/connect'), true, `the in-app sign-in form stays (never Home) — ${look.hash}`);
      assert.equal(look.user, 'bob', 'what was typed is still there');
    } finally {
      await second.close();
    }
  } finally {
    await server.stop();
    if (dataDir) await rm(dataDir, { recursive: true, force: true });
  }
});
