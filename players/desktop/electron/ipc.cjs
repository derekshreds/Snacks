'use strict';
// IPC handlers behind window.snacks.shell (the Shell contract). Every call is checked to come from
// the application's main frame on snacks://app, and every argument is validated here (main is
// authoritative; the preload only does cheap type checks).
//
// Handlers answer { ok: true, value } or { ok: false, error: { code, message, retryAfterSeconds? } }
// so structured errors survive the IPC boundary; the preload turns the latter into a rejection.

const { ShellError, toPlainError } = require('./errors.cjs');
const { trustedSender, trailerUrl, creditUrl } = require('./security.cjs');
const { isRect } = require('./trailer.cjs');
const { PROFILE_KEY } = require('./auth.cjs');

const CHANNELS = Object.freeze({
  getState: 'snacks:get-state',
  connect: 'snacks:connect',
  signIn: 'snacks:sign-in',
  activate: 'snacks:activate',
  settleAsk: 'snacks:settle-ask',
  leaveSwitch: 'snacks:leave-switch',
  reauthenticate: 'snacks:reauthenticate',
  signOut: 'snacks:sign-out',
  forget: 'snacks:forget',
  signInHint: 'snacks:sign-in-hint',
  readProfile: 'snacks:read-profile',
  refreshProfiles: 'snacks:refresh-profiles',
  prefsGet: 'snacks:prefs-get',
  prefsSet: 'snacks:prefs-set',
  setFullscreen: 'snacks:set-fullscreen',
  openTrailer: 'snacks:open-trailer',
  openCredit: 'snacks:open-credit',
  setTrailerBounds: 'snacks:trailer-bounds',
  closeTrailer: 'snacks:trailer-close',
  secureStorageMode: 'snacks:secure-storage-mode',
  updateState: 'snacks:update-state',
  updateRestart: 'snacks:update-restart',
  updateDownload: 'snacks:update-download',
  flushDone: 'snacks:flush-done',
  listening: 'snacks:listening',
  event: 'snacks:event',
});

const bad = message => new ShellError('bad_request', message);

function requireProfileKey(value) {
  if (typeof value !== 'string' || !PROFILE_KEY.test(value)) throw bad('Choose a profile.');
  return value;
}

function validateSignIn(input) {
  if (!input || typeof input !== 'object' || Array.isArray(input)) throw bad('Enter your Snacks username and password.');
  const keys = Object.keys(input);
  if (keys.some(key => !['username', 'password', 'remember'].includes(key))) throw bad('Unexpected sign-in field.');
  const { username, password, remember } = input;
  if (typeof username !== 'string' || !username.trim() || username.trim().length > 64 || /[\u0000-\u001f\u007f]/.test(username)) throw bad('Enter a username of up to 64 characters.');
  if (typeof password !== 'string' || !password || password.length > 1024) throw bad('Enter your password.');
  if (remember !== undefined && typeof remember !== 'boolean') throw bad('"remember" must be true or false.');
  return { username, password, remember: remember === true };
}

function validatePin(pin) {
  if (pin === undefined || pin === null) return undefined;
  if (typeof pin !== 'string' || !/^[0-9]{4,8}$/.test(pin)) throw bad('Enter a PIN of 4 to 8 digits.');
  return pin;
}

// activate's options: none, or exactly { hold: true } — the
// renderer's PIN-less ask, whose 200 the shell parks until settleAsk (never with a PIN).
function validateActivateOptions(options, pin) {
  if (options === undefined || options === null) return {};
  if (typeof options !== 'object' || Array.isArray(options) || Object.keys(options).join() !== 'hold' || options.hold !== true) {
    throw bad('Unknown activation options.');
  }
  if (pin !== undefined) throw bad('An ask is made without a PIN.');
  return { hold: true };
}

/**
 * @param {object} deps
 * @param {object} deps.ipcMain
 * @param {() => import('electron').BrowserWindow | null} deps.getWindow
 * @param {object} deps.accounts       createAccounts(...)
 * @param {object} deps.prefs          createPrefs(...)
 * @param {object} deps.flush          createFlushCoordinator(...)
 * @param {(value: boolean) => void} deps.setFullscreen
 * @param {(url: string) => Promise<void>} deps.openExternal
 * @param {object} [deps.trailer]      createTrailerPlayer(...) — in-app trailers; without it they open externally
 * @param {() => Promise<void>} [deps.clearHttpCache]  the partition's HTTP cache, cleared after a sign-out or a forget
 * @param {object} [deps.updater]     createUpdater(...) — self-update (updater.cjs); without it the update calls answer null
 */
function registerIpc({ ipcMain, getWindow, accounts, prefs, flush, setFullscreen, openExternal, trailer = null, clearHttpCache = async () => {}, updater = null }) {
  const handle = (channel, fn) => {
    ipcMain.handle(channel, async (event, ...args) => {
      if (!trustedSender(event, getWindow())) return { ok: false, error: { code: 'forbidden', message: 'This window may not use the Snacks shell.' } };
      try {
        const value = await fn(...args);
        return { ok: true, value: value === undefined ? null : value };
      } catch (error) {
        return { ok: false, error: toPlainError(error) };
      }
    });
  };
  const activeKey = () => accounts.getState().activeProfileKey;

  // After a 'profile' end the shell reads the device's profiles again (auth.cjs relist): the renderer's
  // read waits for that answer (bounded by its timeout), so the picker it draws never offers the profile that just ended.
  handle(CHANNELS.getState, async () => {
    await accounts.profilesSettled?.();
    return accounts.getState();
  });
  handle(CHANNELS.connect, url => {
    if (typeof url !== 'string' || url.length > 2048) throw bad('Enter a server address.');
    return accounts.connect(url);
  });
  handle(CHANNELS.signIn, input => accounts.signIn(validateSignIn(input)));
  handle(CHANNELS.activate, (profileKey, pin, options) => {
    const key = requireProfileKey(profileKey);
    const checked = validatePin(pin);
    return accounts.activate(key, checked, validateActivateOptions(options, checked));
  });
  // An ask's parked 200 taken (installed, unless the user chose something else since: `superseded`) or dropped.
  // `park`: the identity the ask's answer carried (`parked`, a positive integer) — only that park is settled;
  // none (absent or null): the profile's park.
  handle(CHANNELS.settleAsk, (profileKey, take, park) => {
    const key = requireProfileKey(profileKey);
    if (typeof take !== 'boolean') throw bad('Take the answer or drop it.');
    if (park !== undefined && park !== null && !(Number.isSafeInteger(park) && park > 0)) throw bad('Unknown ask.');
    return accounts.settleAsk(key, take, park ?? null);
  });
  // The renderer's switch chain ended: NO arguments — anything else is refused.
  handle(CHANNELS.leaveSwitch, (...args) => {
    if (args.length) throw bad('Leave the switch with no arguments.');
    return accounts.leaveSwitch();
  });
  // The active profile's token was revoked and it has no PIN: a new one minted silently (no arguments).
  handle(CHANNELS.reauthenticate, () => accounts.reauthenticate());
  // Leaving the device (sign-out, forget) also empties the HTTP cache. Current servers answer resume frames `private,
  // no-store` and the proxy passes that header on (the image kind keeps the server's Cache-Control), so
  // Chromium never keeps them; the clear stays for frames an older server answered `immutable`. Profile switches inside
  // the household keep the cache. A cache that fails to clear does not undo the sign-out.
  const clearCache = () => Promise.resolve().then(clearHttpCache).catch(() => {});
  handle(CHANNELS.signOut, async profileKey => {
    await accounts.signOut(requireProfileKey(profileKey));
    await clearCache();
  });
  handle(CHANNELS.forget, async profileKey => {
    const key = requireProfileKey(profileKey);
    await accounts.forget(key);
    await prefs.removeProfile(key);
    await clearCache();
  });
  // The user name to prefill when a signed-out profile signs in again, else null.
  handle(CHANNELS.signInHint, profileKey => accounts.signInHint(requireProfileKey(profileKey)));
  // One profile's facts as the server lists them now (GET /profiles: nothing minted, no access ended) — Manage profiles →
  // Remove decides on them whether to ask a PIN. null: the server could not say.
  handle(CHANNELS.readProfile, profileKey => accounts.readProfile(requireProfileKey(profileKey)));
  // The picker's fresh read of the household profiles the server lists now (a profile created or made household since the sign-in
  // shows at once). No arguments; answers the state after it.
  handle(CHANNELS.refreshProfiles, async () => {
    await accounts.relistHousehold?.();
    return accounts.getState();
  });
  handle(CHANNELS.prefsGet, () => prefs.get(activeKey()));
  handle(CHANNELS.prefsSet, async partial => {
    let size;
    try { size = Buffer.byteLength(JSON.stringify(partial) || ''); } catch { throw bad('Preferences must be plain data.'); }
    if (size > 64 * 1024) throw bad('These preferences exceed the device storage limit.');
    const saved = await prefs.set(partial, activeKey());
    // Switching the update check or automatic updates on looks for an update now.
    const device = partial && typeof partial === 'object' ? partial.device : null;
    if (updater && device && typeof device === 'object' && (device.updateCheck === true || device.autoUpdate === true)) void updater.check();
    return saved;
  });
  handle(CHANNELS.setFullscreen, value => {
    if (typeof value !== 'boolean') throw bad('Fullscreen must be true or false.');
    setFullscreen(value);
    return value;
  });
  // openTrailer(key) opens the YouTube page in the system browser (the fallback the overlay offers);
  // openTrailer(key, rect) plays it in-app over the overlay's stage (trailer.cjs).
  handle(CHANNELS.openTrailer, async (key, rect) => {
    let url;
    try { url = trailerUrl(key); } catch { throw bad('This trailer is not available.'); }
    if (rect === undefined || rect === null) {
      await openExternal(url);
      return;
    }
    if (!isRect(rect)) throw bad('Trailer bounds must be { x, y, width, height }.');
    if (!trailer) throw new ShellError('unavailable', 'Trailers can only open in the browser here.');
    try { trailer.open(key, rect); } catch { throw new ShellError('unavailable', "The trailer couldn't open here."); }
  });
  // A music credit's source page (a Wikipedia article, a Commons file page, a fanart.tv artist page) in the system
  // browser; any other URL is refused here (security.cjs creditUrl).
  handle(CHANNELS.openCredit, async value => {
    let url;
    try { url = creditUrl(value); } catch { throw bad('This link is not available.'); }
    await openExternal(url);
  });
  handle(CHANNELS.setTrailerBounds, rect => {
    if (!isRect(rect)) throw bad('Trailer bounds must be { x, y, width, height }.');
    return trailer ? trailer.setBounds(rect) : false;
  });
  handle(CHANNELS.closeTrailer, () => (trailer ? trailer.close('app', { notify: false }) : false));
  handle(CHANNELS.secureStorageMode, () => accounts.secureStorageMode());
  // Self-update: its state, "Restart" into a downloaded update, and the releases page (a fixed URL; the renderer
  // chooses nothing) for a build that cannot update itself. No arguments.
  handle(CHANNELS.updateState, () => (updater ? updater.getState() : null));
  handle(CHANNELS.updateRestart, () => (updater ? updater.restart() : false));
  handle(CHANNELS.updateDownload, async () => {
    if (!updater) return false;
    await openExternal(updater.getState().releaseUrl);
    return true;
  });

  ipcMain.on(CHANNELS.flushDone, event => { if (trustedSender(event, getWindow())) flush.done(); });
  ipcMain.on(CHANNELS.listening, event => { if (trustedSender(event, getWindow())) flush.setListening(true); });
}

module.exports = { registerIpc, CHANNELS, validateSignIn, validatePin };
