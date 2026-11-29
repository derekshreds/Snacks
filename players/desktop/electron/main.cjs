'use strict';
// Snacks desktop player — Electron main process. Serves the renderer at snacks://app and proxies
// the Player API to the connected Snacks server (replaces the retired SnacksPlayer.Host).

const { app, dialog, ipcMain, Menu, powerMonitor, protocol, session, shell, safeStorage, WebContentsView } = require('electron');
const path = require('node:path');
const fs = require('node:fs');

const { readConfig } = require('./config.cjs');
const { PARTITION, PLAYBACK_PARTITION, APP_ORIGIN, registerScheme, createRequestHandler, installProtocol } = require('./protocol.cjs');
const { createStaticHandler } = require('./static.cjs');
const { createProxy } = require('./proxy.cjs');
const { createAccounts, createCredentialStore } = require('./auth.cjs');
const { createPrefs } = require('./prefs.cjs');
const { registerIpc, CHANNELS } = require('./ipc.cjs');
const { createFlushCoordinator } = require('./lifecycle.cjs');
const { createMainWindow } = require('./window.cjs');
const { applySessionLockdown, applyWindowLockdown, debuggingSwitches } = require('./security.cjs');
const { createTrailerPlayer } = require('./trailer.cjs');
const { buildMenuTemplate } = require('./menu.cjs');
const { createCrashRecovery } = require('./recovery.cjs');
const { createUpdater, detectSupport, loadAutoUpdater } = require('./updater.cjs');

// A packaged build never runs with a debugger attached (the fuses also disable Node's --inspect): any
// spelling Chromium accepts, and whatever Chromium itself parsed.
const refusedSwitches = app.isPackaged ? debuggingSwitches(process.argv, { hasSwitch: name => app.commandLine.hasSwitch(name) }) : [];
if (refusedSwitches.length) {
  console.error('Snacks Player does not accept debugging switches.');
  app.exit(1);
}

app.setName('Snacks Player');
const config = readConfig(process.env, { isPackaged: app.isPackaged });
// Distinct storage and instance lock from the Snacks transcoder ("Snacks"). The folder keeps its pre-1.0 name, so existing
// installs keep their settings and window state.
app.setPath('userData', config.dataDir || path.join(app.getPath('appData'), 'SnacksPlayer'));
registerScheme(protocol);

const RENDERER_DIR = path.join(__dirname, '..', 'renderer');
const SMOKE_DIR = path.join(__dirname, 'smoke');

let window = null;
let accounts = null;
let flush = null;
let recovery = null;
let quitting = null; // Promise while the quit sequence runs
let quitReady = false;
let windowFlushed = false;
let updater = null;

function sendEvent(payload) {
  if (window && !window.isDestroyed()) window.webContents.send(CHANNELS.event, payload);
}

async function demoSignIn(demo) {
  try {
    await accounts.connect(demo.serverUrl);
    if (demo.password) await accounts.signIn({ username: demo.username, password: demo.password, remember: false });
  } catch (error) {
    // Codes only: never log URLs, credentials or server text.
    console.error(`Demo sign-in failed (${error && error.code || 'error'}).`);
  }
}

// Renderer crash past the reload cap, or a page hung for 10 s (recovery.cjs): ask before reloading again.
async function nativeRecoveryPrompt({ cause, signal }) {
  if (!window || window.isDestroyed()) return 'quit';
  const hang = cause === 'hang';
  const { response } = await dialog.showMessageBox(window, {
    type: 'warning',
    message: hang ? 'Snacks Player isn’t responding' : 'Snacks Player stopped unexpectedly',
    detail: hang ? 'Reload it to continue, or quit.' : 'It stopped several times in the last minute. Reload it to try again, or quit.',
    buttons: ['Reload', 'Quit'],
    defaultId: 0,
    cancelId: 0,
    noLink: true,
    signal,
  });
  return response === 1 ? 'quit' : 'reload';
}

// Hidden test windows have nobody to answer a dialog: the prompt waits for globalThis.snacksShellRecovery.answer().
function createTestPrompt() {
  const asked = [];
  let answer = null;
  return {
    prompt: ({ cause, signal }) => new Promise(resolve => {
      asked.push(cause);
      answer = resolve;
      signal.addEventListener('abort', () => resolve(null), { once: true });
    }),
    asked,
    answer: choice => { if (answer) answer(choice); answer = null; },
  };
}

async function start() {
  // Before any window exists, so Electron's default menu (Reload, DevTools, Zoom) never applies.
  const template = buildMenuTemplate({ platform: process.platform, isPackaged: app.isPackaged, appName: app.getName() });
  Menu.setApplicationMenu(template ? Menu.buildFromTemplate(template) : null);

  const userData = app.getPath('userData');
  const ses = session.fromPartition(PARTITION);
  applySessionLockdown(ses);
  const upstreamFetch = (url, init) => ses.fetch(url, init);
  // Playback and token requests: their own connections to the server (protocol.cjs PLAYBACK_PARTITION, for a fast start).
  const playbackSes = session.fromPartition(PLAYBACK_PARTITION);
  applySessionLockdown(playbackSes);
  const playbackFetch = (url, init) => playbackSes.fetch(url, init);

  let proxy = null;
  accounts = createAccounts({
    dataDir: userData,
    // Tokens gate every playback request (the proxy waits for a refresh or a renewal): on the playback connections too.
    fetch: playbackFetch,
    credentials: createCredentialStore({ directory: path.join(userData, 'credentials'), safeStorage }),
    emit: sendEvent,
    onDeactivate: reason => proxy && proxy.abortAll(reason),
    appVersion: app.getVersion(),
    // Renewal while watching: a PIN profile's token is renewed while one of the renderer's playback sessions is open (the
    // proxy tracks them) and its film is being watched. Renew only while it plays — a stall or another wait of the picture
    // counts as playing, as the server counts it; paused, the token ends and the PIN pad comes over the player, which picks
    // up at the exact place after it: proxy.playing().
    hasLiveSession: () => Boolean(proxy && proxy.trackedSessions().length > 0) && proxy.playing(),
    // A playback session open at all, playing or not (a paused one's rule is read again at the renewal time).
    hasSession: () => Boolean(proxy && proxy.trackedSessions().length > 0),
    // For the server's capToRuntime rule: the end of what the live sessions play, so a renewal the cap refuses is never asked.
    playbackEndsAt: () => (proxy ? proxy.endsAt() : null),
  });
  proxy = createProxy({ fetch: upstreamFetch, playbackFetch, session: accounts });
  // Renewal while watching, after a sleep: the renewal timer stood still; renew at once inside the window.
  powerMonitor.on('resume', () => { void accounts.resumed(); });
  // Test builds expose request counters (no URLs or tokens) to Playwright's main-process evaluate.
  if (config.smoke) globalThis.snacksShellStats = () => proxy.stats();
  const prefs = createPrefs({ dataDir: userData });
  await Promise.all([accounts.init(), prefs.load()]);

  const roots = config.smoke ? [SMOKE_DIR, RENDERER_DIR] : [RENDERER_DIR];
  if (!roots.some(root => fs.existsSync(path.join(root, 'index.html')))) {
    throw new Error('The player interface is missing. Run npm start from players/desktop.');
  }
  installProtocol(ses, createRequestHandler({ serveStatic: createStaticHandler({ roots }), proxy }));

  flush = createFlushCoordinator({ send: sendEvent });
  const openExternal = url => shell.openExternal(url);
  const trailer = createTrailerPlayer({ getWindow: () => window, openExternal, sendEvent, electron: { WebContentsView, session } });
  // Self-update (updater.cjs): an unpackaged run (npm start, tests) never checks. "Restart" lets the page flush first.
  updater = createUpdater({
    autoUpdater: loadAutoUpdater({ app }),
    getPrefs: () => prefs.get(null),
    send: sendEvent,
    support: detectSupport({ app }),
    beforeInstall: () => prepareQuit(),
    // The AppImage started without Chromium's sandbox (linux-sandbox.cjs): the renderer says so once.
    unsandboxed: require('./linux-sandbox.cjs').detectUnsandboxed({ app }),
  });
  registerIpc({
    ipcMain,
    getWindow: () => window,
    accounts,
    prefs,
    flush,
    setFullscreen: value => { if (window && !window.isDestroyed()) window.setFullScreen(value); },
    openExternal,
    trailer,
    // Sign-out and "Remove from this device" leave nothing of the profile in the HTTP cache: resume
    // frames are per-profile images cached as private, max-age=1y. In-household switches keep it.
    clearHttpCache: () => Promise.all([ses.clearCache(), playbackSes.clearCache()]),
    updater,
  });

  if (config.demo) await demoSignIn(config.demo);

  window = await createMainWindow({ session: ses, dataDir: userData, mode: config.windowMode, devTools: !app.isPackaged });
  applyWindowLockdown(window);
  const contents = window.webContents;
  const testPrompt = config.windowMode === 'hidden' ? createTestPrompt() : null;
  recovery = createCrashRecovery({
    reload: () => { if (window && !window.isDestroyed()) contents.reload(); },
    crashRenderer: () => { if (window && !window.isDestroyed()) contents.forcefullyCrashRenderer(); },
    isCrashed: () => Boolean(window && !window.isDestroyed() && contents.isCrashed()),
    prompt: testPrompt ? testPrompt.prompt : nativeRecoveryPrompt,
    quit: () => app.quit(),
    isQuitting: () => Boolean(quitting) || quitReady || !window || window.isDestroyed(),
  });
  // Test launches (hidden window) read the recovery counters and answer its prompt from Playwright's main-process
  // evaluate; nothing in a renderer can reach a main-process global.
  if (testPrompt) {
    globalThis.snacksShellRecovery = Object.freeze({
      stats: () => ({ ...recovery.stats(), asked: [...testPrompt.asked] }),
      answer: choice => testPrompt.answer(choice),
    });
  }
  // A reload or crash loses the page's event subscription; it re-announces when it subscribes.
  contents.on('did-start-navigation', details => {
    if (!details.isMainFrame || details.isSameDocument) return;
    flush.setListening(false);
    trailer.close('navigated', { notify: false }); // the overlay it belonged to is gone
    accounts.rendererReset(); // the page that asked is leaving: a leave of everything
  });
  // The new document committed (main frame; did-navigate is the main frame's, cross-document): its asks start afresh.
  contents.on('did-navigate', () => {
    accounts.rendererReset();
  });
  // A crash: end the playback the page can no longer end, then reload it (≤ 3 a minute, then ask).
  contents.on('render-process-gone', (_event, details) => {
    flush.setListening(false);
    trailer.close('navigated', { notify: false });
    accounts.rendererReset(); // the page that asked is gone
    const reason = details && details.reason;
    if (reason !== 'clean-exit') void proxy.releaseSessions().then(count => recovery.noteReleased(count), () => {});
    recovery.gone(reason);
  });
  window.on('unresponsive', () => recovery.unresponsive());
  window.on('responsive', () => recovery.responsive());
  contents.on('before-input-event', (event, input) => {
    if (input.type === 'keyDown' && input.key === 'F11') {
      event.preventDefault();
      window.setFullScreen(!window.isFullScreen());
    }
  });
  window.on('enter-full-screen', () => sendEvent({ type: 'fullscreen', value: true }));
  window.on('leave-full-screen', () => sendEvent({ type: 'fullscreen', value: false }));
  window.on('close', event => {
    if (quitReady || windowFlushed) return;
    event.preventDefault();
    void flush.request().then(() => {
      windowFlushed = true;
      if (window && !window.isDestroyed()) window.close();
    });
  });
  window.on('closed', () => {
    trailer.close('navigated', { notify: false });
    recovery.dispose();
    window = null;
  });
  await window.loadURL(`${APP_ORIGIN}/`);
  // Zoom was Electron's default menu's (persisted per host in the partition): a profile zoomed before the menu
  // went away comes back at 100 %.
  if (window && !window.isDestroyed()) contents.setZoomLevel(0);
  updater.start();
}

// Quit: let the renderer flush (≤ 3 s), revoke session-only devices, then exit.
function prepareQuit() {
  if (!quitting) {
    quitting = (async () => {
      if (flush && window && !window.isDestroyed() && !windowFlushed) {
        await flush.request();
        windowFlushed = true;
      }
      if (accounts) await accounts.shutdown(2000).catch(() => {});
    })();
  }
  return quitting;
}

if (refusedSwitches.length) {
  // Exiting (above).
} else if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (!window) return;
    if (window.isMinimized()) window.restore();
    window.show();
    window.focus();
  });
  app.on('before-quit', event => {
    if (quitReady) return;
    event.preventDefault();
    void prepareQuit().finally(() => {
      quitReady = true;
      app.quit();
    });
  });
  app.on('window-all-closed', () => app.quit());
  app.whenReady().then(start).catch(error => {
    const message = error && error.message ? error.message : 'Unknown error.';
    // Headless test launches must not block on a modal dialog.
    if (config.windowMode === 'shown') dialog.showErrorBox('Snacks Player could not start', message);
    else console.error(`Snacks Player could not start: ${message}`);
    quitReady = true;
    app.quit();
  });
}
