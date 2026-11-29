'use strict';
// The main window: hardened webPreferences and remembered bounds (userData/window-state.json).

const path = require('node:path');
const { BrowserWindow, screen } = require('electron');
const { writeFileAtomic, readJsonFile } = require('./files.cjs');

const MIN_WIDTH = 900;
const MIN_HEIGHT = 620;
const DEFAULT_BOUNDS = { width: 1440, height: 940 };
const WEBRTC_POLICY = 'disable_non_proxied_udp';

function isNumber(value) {
  return Number.isInteger(value) && Math.abs(value) < 100_000;
}

// Restores saved bounds only when they still intersect a connected display.
async function loadWindowState(file) {
  const raw = await readJsonFile(file, 4096);
  if (!raw || !isNumber(raw.width) || !isNumber(raw.height)) return { bounds: DEFAULT_BOUNDS, maximized: false };
  const bounds = { width: Math.max(MIN_WIDTH, raw.width), height: Math.max(MIN_HEIGHT, raw.height) };
  if (isNumber(raw.x) && isNumber(raw.y)) {
    const visible = screen.getAllDisplays().some(({ workArea: area }) =>
      raw.x < area.x + area.width && raw.x + bounds.width > area.x && raw.y < area.y + area.height && raw.y + bounds.height > area.y);
    if (visible) Object.assign(bounds, { x: raw.x, y: raw.y });
  }
  return { bounds, maximized: raw.maximized === true };
}

function saveWindowState(file, window) {
  if (window.isDestroyed()) return Promise.resolve();
  const { x, y, width, height } = window.getNormalBounds();
  const state = { x, y, width, height, maximized: window.isMaximized() };
  return writeFileAtomic(file, JSON.stringify(state), 0o600).catch(() => {});
}

/**
 * @param {object} options
 * @param {import('electron').Session} options.session
 * @param {string} options.dataDir
 * @param {'shown'|'hidden'|'offscreen'} options.mode
 * @param {boolean} [options.devTools]  false in packaged builds; Playwright drives CDP, not DevTools
 */
async function createMainWindow({ session, dataDir, mode = 'shown', devTools = true }) {
  const stateFile = path.join(dataDir, 'window-state.json');
  const saved = await loadWindowState(stateFile);
  const offscreen = mode === 'offscreen' ? { x: -20000, y: -20000 } : {};
  const window = new BrowserWindow({
    ...saved.bounds,
    ...offscreen,
    minWidth: MIN_WIDTH,
    minHeight: MIN_HEIGHT,
    backgroundColor: '#090b0e',
    title: 'Snacks Player',
    show: false,
    autoHideMenuBar: true,
    icon: path.join(__dirname, 'icons', process.platform === 'win32' ? 'snacks.ico' : 'snacks.png'),
    webPreferences: webPreferencesFor({ session, devTools }),
  });
  // No WebRTC traffic outside a proxy: the request lockdown never sees ICE, and the app makes no calls.
  window.webContents.setWebRTCIPHandlingPolicy(WEBRTC_POLICY);
  if (mode === 'shown') {
    window.once('ready-to-show', () => {
      if (saved.maximized) window.maximize();
      window.show();
    });
  } else if (mode === 'offscreen') {
    window.once('ready-to-show', () => window.showInactive());
  }
  // Only remember real interactive sessions.
  if (mode === 'shown') window.on('close', () => { void saveWindowState(stateFile, window); });
  return window;
}

/**
 * The main window's hardened webPreferences. `devTools` is false in packaged builds; only an unpackaged build (npm start,
 * tests) tells its preload so (`--snacks-unpackaged`), which is what lets the renderer expose its player debug view
 * (`snacksPlayerDebug`, test drivers only), so a packaged build never exposes it.
 */
function webPreferencesFor({ session, devTools = true }) {
  return {
    preload: path.join(__dirname, 'preload.cjs'),
    session,
    nodeIntegration: false,
    contextIsolation: true,
    sandbox: true,
    webSecurity: true,
    allowRunningInsecureContent: false,
    webviewTag: false,
    navigateOnDragDrop: false,
    spellcheck: false,
    devTools,
    backgroundThrottling: false,
    // Exposes HTMLMediaElement.audioTracks (Direct Play audio switching).
    enableBlinkFeatures: 'AudioVideoTracks',
    additionalArguments: devTools ? [UNPACKAGED_FLAG] : [],
  };
}

const UNPACKAGED_FLAG = '--snacks-unpackaged';

module.exports = { createMainWindow, loadWindowState, webPreferencesFor, WEBRTC_POLICY, UNPACKAGED_FLAG };
