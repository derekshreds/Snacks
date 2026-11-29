// Self-update (electron/updater.cjs, electron/update-model.cjs): the check is on by default and automatic updates are
// opt-in; nothing downloads or installs on a build that cannot replace itself; "Restart" lets the page flush first.
const test = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { createUpdater } = require('../electron/updater.cjs');
const { selfUpdateSupport, checkPlan, RELEASES_URL } = require('../electron/update-model.cjs');

const SUPPORTED = Object.freeze({ supported: true, reason: null });
const UNSUPPORTED = Object.freeze({ supported: false, reason: 'Linux tar.gz build' });
const DEFAULT_PREFS = { device: { updateCheck: true, autoUpdate: false } };

/** electron-updater's autoUpdater as far as updater.cjs uses it. */
function fakeAutoUpdater({ onCheck } = {}) {
  const emitter = new EventEmitter();
  emitter.checks = 0;
  emitter.installed = null;
  emitter.checkForUpdates = async () => {
    emitter.checks += 1;
    await onCheck?.(emitter);
    return null;
  };
  emitter.quitAndInstall = (isSilent, isForceRunAfter) => { emitter.installed = { isSilent, isForceRunAfter }; };
  return emitter;
}

function harness({ prefs = DEFAULT_PREFS, support = SUPPORTED, onCheck } = {}) {
  const autoUpdater = fakeAutoUpdater({ onCheck });
  const sent = [];
  const order = [];
  const updater = createUpdater({
    autoUpdater,
    getPrefs: () => prefs,
    send: (event) => sent.push(event),
    support,
    beforeInstall: async () => { order.push('flush'); },
    setTimer: () => 1,
    clearTimer: () => {},
  });
  const origInstall = autoUpdater.quitAndInstall;
  autoUpdater.quitAndInstall = (...args) => { order.push('install'); origInstall(...args); };
  return { autoUpdater, sent, order, updater };
}

test('the check is on and automatic updates are off by default: it only looks', async () => {
  assert.equal(checkPlan({ prefs: DEFAULT_PREFS, support: SUPPORTED }), 'notify');
  const { autoUpdater, updater, sent } = harness({
    onCheck: (u) => u.emit('update-available', { version: '1.1.0' }),
  });
  assert.equal(await updater.check(), 'notify');
  assert.equal(autoUpdater.checks, 1);
  assert.equal(autoUpdater.autoDownload, false, 'nothing downloads unless the user turned automatic updates on');
  assert.equal(updater.getState().status, 'available');
  assert.equal(updater.getState().version, '1.1.0');
  assert.ok(sent.every((event) => event.type === 'update'));
});

test('with the check off nothing is asked at all', async () => {
  const { autoUpdater, updater } = harness({ prefs: { device: { updateCheck: false, autoUpdate: true } } });
  assert.equal(await updater.check(), 'none');
  assert.equal(autoUpdater.checks, 0);
});

test('automatic updates download in the background, then Restart flushes the page before installing', async () => {
  const { autoUpdater, updater, order } = harness({
    prefs: { device: { updateCheck: true, autoUpdate: true } },
    onCheck: (u) => {
      u.emit('update-available', { version: '1.1.0' });
      u.emit('download-progress', { percent: 41.6 });
      u.emit('update-downloaded', { version: '1.1.0' });
    },
  });
  assert.equal(await updater.check(), 'download');
  assert.equal(autoUpdater.autoDownload, true);
  assert.equal(autoUpdater.autoInstallOnAppQuit, true);
  assert.equal(updater.getState().status, 'ready');
  assert.equal(await updater.restart(), true);
  assert.deepEqual(order, ['flush', 'install']);
  assert.deepEqual(autoUpdater.installed, { isSilent: true, isForceRunAfter: true });
  assert.equal(await updater.check(), 'download');
  assert.equal(autoUpdater.checks, 1, 'no further checks once installing');
});

test('a build that cannot replace itself never downloads or installs, even with automatic updates on', async () => {
  const { autoUpdater, updater, order } = harness({
    prefs: { device: { updateCheck: true, autoUpdate: true } },
    support: UNSUPPORTED,
    onCheck: (u) => u.emit('update-available', { version: '1.1.0' }),
  });
  assert.equal(autoUpdater.autoInstallOnAppQuit, false);
  assert.equal(await updater.check(), 'notify');
  assert.equal(autoUpdater.autoDownload, false);
  assert.equal(updater.getState().status, 'available');
  assert.equal(updater.getState().selfUpdate, false);
  assert.equal(updater.getState().releaseUrl, RELEASES_URL);
  assert.equal(await updater.restart(), false);
  assert.deepEqual(order, []);
});

test('an offline check is quiet and the next one tries again', async () => {
  let fail = true;
  const { autoUpdater, updater } = harness({
    onCheck: (u) => { if (fail) { u.emit('error', new Error('net::ERR_INTERNET_DISCONNECTED\nstack')); throw new Error('offline'); } },
  });
  await updater.check();
  assert.equal(updater.getState().status, 'error');
  assert.equal(updater.getState().error, 'net::ERR_INTERNET_DISCONNECTED');
  fail = false;
  await updater.check();
  assert.equal(autoUpdater.checks, 2);
});

test('which builds can replace themselves', () => {
  const base = { isPackaged: true, appImage: false, packageType: null, macSigned: false, windowsSelfUpdate: false };
  assert.deepEqual(selfUpdateSupport({ ...base, isPackaged: false, platform: 'darwin' }), { supported: false, reason: 'development run' });
  assert.equal(selfUpdateSupport({ ...base, platform: 'linux', appImage: true }).supported, true);
  assert.equal(selfUpdateSupport({ ...base, platform: 'linux', packageType: 'deb' }).supported, true);
  assert.deepEqual(selfUpdateSupport({ ...base, platform: 'linux' }), { supported: false, reason: 'Linux tar.gz build' });
  assert.deepEqual(selfUpdateSupport({ ...base, platform: 'darwin' }), { supported: false, reason: 'this Mac build is not signed' });
  assert.equal(selfUpdateSupport({ ...base, platform: 'darwin', macSigned: true }).supported, true);
  assert.deepEqual(selfUpdateSupport({ ...base, platform: 'win32' }), { supported: false, reason: 'Windows build' },
    'package.json snacksUpdater.windowsSelfUpdate is the switch');
  assert.deepEqual(selfUpdateSupport({ ...base, platform: 'win32', windowsSelfUpdate: true }), { supported: false, reason: 'this Windows build is not signed' },
    'a development or unsigned build gets the notice only');
  assert.deepEqual(selfUpdateSupport({ ...base, platform: 'win32', windowsSelfUpdate: true, windowsSigned: true }), { supported: true, reason: null, needsElevation: false });
  assert.equal(selfUpdateSupport({ ...base, platform: 'win32', windowsSelfUpdate: true, windowsSigned: true, needsElevation: true }).needsElevation, true);
});

/** A Windows harness: the NSIS updater's verification hook, an injectable elevated start and quit. */
function windowsHarness({ support, started }) {
  const autoUpdater = fakeAutoUpdater();
  autoUpdater.verifySignature = async () => null;   // electron-updater's: accepts everything without a publisherName
  autoUpdater.installerPath = 'C:\\Users\\me\\AppData\\Local\\snacks-player-updater\\pending\\Snacks-Player-Setup-1.1.0.exe';
  const order = [];
  const verified = [];
  const updater = createUpdater({
    autoUpdater,
    getPrefs: () => DEFAULT_PREFS,
    send: () => {},
    support,
    beforeInstall: async () => { order.push('flush'); },
    setTimer: () => 1,
    clearTimer: () => {},
    platform: 'win32',
    windows: {
      verify: async (_names, file) => { verified.push(file); return 'signed by another certificate'; },
      startElevated: async (file, args) => { order.push(`elevate ${args.join(' ')}`); return started ? { started: true, reason: null } : { started: false, reason: "Windows did not get an administrator's OK to install the update" }; },
      quit: () => order.push('quit'),
    },
  });
  autoUpdater.quitAndInstall = () => order.push('quitAndInstall');
  return { autoUpdater, updater, order, verified };
}

test('Windows: every download is checked against the app\'s own certificate, even without a publisherName', async () => {
  const { autoUpdater, verified } = windowsHarness({ support: { supported: true, reason: null, needsElevation: false }, started: true });
  assert.equal(await autoUpdater.verifySignature('C:\\t\\Snacks-Player-Setup-1.1.0.exe'), 'signed by another certificate');
  assert.deepEqual(verified, ['C:\\t\\Snacks-Player-Setup-1.1.0.exe']);
});

test('Windows per-user install: Restart installs like the other platforms', async () => {
  const { autoUpdater, updater, order } = windowsHarness({ support: { supported: true, reason: null, needsElevation: false }, started: true });
  assert.equal(autoUpdater.autoInstallOnAppQuit, true);
  autoUpdater.emit('update-downloaded', { version: '1.1.0' });
  assert.equal(await updater.restart(), true);
  assert.deepEqual(order, ['flush', 'quitAndInstall']);
});

test('Windows all-users install: the Player quits only after the elevated installer started, and stays up when refused', async () => {
  const refused = windowsHarness({ support: { supported: true, reason: null, needsElevation: true }, started: false });
  assert.equal(refused.autoUpdater.autoInstallOnAppQuit, false, 'a quit never raises an administrator prompt');
  refused.autoUpdater.emit('update-downloaded', { version: '1.1.0' });
  assert.equal(await refused.updater.restart(), false);
  assert.deepEqual(refused.order, ['elevate --updated /S --force-run'], 'no flush, no quit: the Player keeps running');
  assert.equal(refused.updater.getState().status, 'ready');
  assert.match(refused.updater.getState().error, /administrator's OK.*click Restart/);

  const approved = windowsHarness({ support: { supported: true, reason: null, needsElevation: true }, started: true });
  approved.autoUpdater.emit('update-downloaded', { version: '1.1.0' });
  assert.equal(await approved.updater.restart(), true);
  assert.deepEqual(approved.order, ['elevate --updated /S --force-run', 'flush', 'quit']);
});

test('the Player reads the "player" channel of the Snacks releases, never the server app\'s files', () => {
  const pkg = require('../package.json');
  assert.deepEqual(pkg.build.publish, [{ provider: 'github', owner: 'derekshreds', repo: 'Snacks', channel: 'player', releaseType: 'draft' }]);
  assert.equal(pkg.snacksUpdater.windowsSelfUpdate, true);
  assert.deepEqual(pkg.snacksUpdater.windowsSignerThumbprints, []);
  assert.ok(pkg.build.mac.target.includes('zip'), 'macOS self-update needs the .zip beside the DMG');
});

test('an AppImage started without Chromium\'s sandbox tells the renderer, which notes it once per install', () => {
  const plain = createUpdater({ autoUpdater: null, getPrefs: () => DEFAULT_PREFS, send: () => {}, support: SUPPORTED, setTimer: () => 1, clearTimer: () => {} });
  assert.equal(plain.getState().unsandboxed, false);
  const noted = createUpdater({ autoUpdater: null, getPrefs: () => DEFAULT_PREFS, send: () => {}, support: SUPPORTED, setTimer: () => 1, clearTimer: () => {}, unsandboxed: true });
  assert.equal(noted.getState().unsandboxed, true);
  const prefs = require('../electron/prefs.cjs');
  assert.ok(Object.keys(prefs).length > 0);
});
