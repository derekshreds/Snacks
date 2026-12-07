'use strict';
// window.snacks.shell — exactly the Shell contract. Sandboxed preload: only the
// 'electron' module is available, so channel names are inlined (they mirror ipc.cjs CHANNELS).

const { contextBridge, ipcRenderer } = require('electron');

const GENERIC = 'Something went wrong. Please try again.';
// 'auth-asking': the shell asks for the in-use profile's token renewal without a PIN. Passed through; no shell code sends it yet.
// 'update': the self-update state (updater.cjs) changed.
const EVENT_TYPES = new Set(['auth-required', 'auth-asking', 'flush-request', 'fullscreen', 'trailer', 'update']);

function toError(error) {
  const plain = {
    code: error && typeof error.code === 'string' ? error.code : 'internal',
    message: error && typeof error.message === 'string' ? error.message : GENERIC,
  };
  if (error && Number.isFinite(error.retryAfterSeconds)) plain.retryAfterSeconds = error.retryAfterSeconds;
  return Object.freeze(plain);
}

// Only plain numbers cross for the trailer stage rect (main validates them again).
function rect(value) {
  return value && typeof value === 'object'
    ? { x: value.x, y: value.y, width: value.width, height: value.height }
    : null;
}

function invoke(channel, ...args) {
  return ipcRenderer.invoke(channel, ...args).then(
    result => (result && result.ok === true ? result.value : Promise.reject(toError(result && result.error))),
    () => Promise.reject(toError(null)),
  );
}

let announcedListener = false;
function onEvent(callback) {
  if (typeof callback !== 'function') throw new TypeError('onEvent expects a function.');
  const listener = (_event, payload) => {
    if (payload && typeof payload === 'object' && EVENT_TYPES.has(payload.type)) callback({ ...payload });
  };
  ipcRenderer.on('snacks:event', listener);
  // Main only waits for a quit flush when the page can hear the request.
  if (!announcedListener) {
    announcedListener = true;
    ipcRenderer.send('snacks:listening');
  }
  return () => ipcRenderer.removeListener('snacks:event', listener);
}

const shell = Object.freeze({
  getState: () => invoke('snacks:get-state'),
  connect: url => invoke('snacks:connect', url),
  signIn: credentials => invoke('snacks:sign-in', credentials && typeof credentials === 'object'
    ? { username: credentials.username, password: credentials.password, remember: credentials.remember === true }
    : credentials),
  // Passed through unchanged: the IPC's own validation (ipc.cjs validateActivateOptions: none, or exactly
  // { hold: true } and never with a PIN; settleAsk's park) refuses a wrong shape `bad_request` — never rewritten here into another call.
  activate: (profileKey, pin, options) => (options === undefined
    ? invoke('snacks:activate', profileKey, pin === undefined ? null : pin)
    : invoke('snacks:activate', profileKey, pin === undefined ? null : pin, options)),
  settleAsk: (profileKey, take, park) => (park === undefined
    ? invoke('snacks:settle-ask', profileKey, take)
    : invoke('snacks:settle-ask', profileKey, take, park)),
  leaveSwitch: () => invoke('snacks:leave-switch'), // (no arguments)
  reauthenticate: () => invoke('snacks:reauthenticate'),
  signOut: profileKey => invoke('snacks:sign-out', profileKey),
  forget: profileKey => invoke('snacks:forget', profileKey),
  signInHint: profileKey => invoke('snacks:sign-in-hint', profileKey),
  readProfile: profileKey => invoke('snacks:read-profile', profileKey),
  refreshProfiles: () => invoke('snacks:refresh-profiles'), // (no arguments)
  prefs: Object.freeze({
    get: () => invoke('snacks:prefs-get'),
    set: partial => invoke('snacks:prefs-set', partial),
  }),
  onEvent,
  flushDone: () => {
    ipcRenderer.send('snacks:flush-done');
    return Promise.resolve();
  },
  setFullscreen: value => invoke('snacks:set-fullscreen', value),
  openTrailer: (youtubeKey, stage) => (stage === undefined
    ? invoke('snacks:open-trailer', youtubeKey)
    : invoke('snacks:open-trailer', youtubeKey, rect(stage))),
  openCredit: url => invoke('snacks:open-credit', typeof url === 'string' ? url : ''),
  setTrailerBounds: stage => invoke('snacks:trailer-bounds', rect(stage)),
  closeTrailer: () => invoke('snacks:trailer-close'),
  secureStorageMode: () => invoke('snacks:secure-storage-mode'),
  // Self-update (updater.cjs): its state, "Restart" into a downloaded update, the releases page. No arguments cross.
  updates: Object.freeze({
    getState: () => invoke('snacks:update-state'),
    restart: () => invoke('snacks:update-restart'),
    download: () => invoke('snacks:update-download'),
  }),
});

// An unpackaged build (npm start, tests: window.cjs passes the flag only with DevTools on) — the renderer's debug views
// are for its test drivers only.
const unpackaged = Array.isArray(process.argv) && process.argv.includes('--snacks-unpackaged');

contextBridge.exposeInMainWorld('snacks', Object.freeze({ shell, unpackaged }));
