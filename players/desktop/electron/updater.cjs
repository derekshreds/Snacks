'use strict';
// Snacks Player self-update (electron-updater; rules in update-model.cjs).
//
// Checks the latest Snacks release at start-up and every 4 hours while "Check for updates" is on (device preference,
// on by default). With "Install updates automatically" (off by default) and a build that can replace itself, the update
// is downloaded in the background and the renderer offers "Update ready — Restart"; otherwise it only hears that a
// newer version exists, with the releases page to download it from. Nothing identifying is sent: a generic
// User-Agent, no cookies (electron-updater's own requests).
//
// createUpdater({ autoUpdater, getPrefs, send, support, beforeInstall, setTimer, clearTimer }) → { start, check, getState,
//   restart, stop }. `autoUpdater` is electron-updater's (main.cjs picks one that can at least check on every build, the
//   Linux tar.gz included); everything is injectable for tests.

const path = require('node:path');
const fs = require('node:fs');
const { spawnSync } = require('node:child_process');
const { checkPlan, initialState, selfUpdateSupport, FIRST_CHECK_MS, CHECK_EVERY_MS } = require('./update-model.cjs');
const windowsSignature = require('./windows-signature.cjs');

/** package.json "snacksUpdater" (windowsSelfUpdate, windowsSignerThumbprints). */
function updaterConfig() {
  try {
    const c = require('../package.json').snacksUpdater || {};
    return {
      windowsSelfUpdate: c.windowsSelfUpdate === true,
      windowsSignerThumbprints: Array.isArray(c.windowsSignerThumbprints) ? c.windowsSignerThumbprints : [],
    };
  } catch {
    return { windowsSelfUpdate: false, windowsSignerThumbprints: [] };
  }
}

/** This build's self-update support (update-model.cjs selfUpdateSupport), read from the running app. */
function detectSupport({ app, env = process.env, platform = process.platform, resourcesPath = process.resourcesPath }) {
  let packageType = null;
  let macSigned = false;
  let windowsSelfUpdate = false;
  let windowsSigned = false;
  let needsElevation = false;
  if (platform === 'linux' && !env.APPIMAGE) {
    try { packageType = fs.readFileSync(path.join(resourcesPath, 'package-type'), 'utf8').trim(); } catch { /* a tar.gz has none */ }
  }
  if (platform === 'darwin' && app.isPackaged) {
    // Snacks Player.app/Contents/MacOS/Snacks Player → the bundle. Squirrel.Mac installs only Developer ID-signed updates.
    const bundle = path.resolve(path.dirname(process.execPath), '..', '..');
    try {
      const result = spawnSync('/usr/bin/codesign', ['-dv', '--verbose=2', bundle], { encoding: 'utf8', timeout: 15000 });
      macSigned = /Authority=Developer ID Application/.test(`${result.stdout || ''}${result.stderr || ''}`);
    } catch { /* unsigned */ }
  }
  if (platform === 'win32' && app.isPackaged) {
    windowsSelfUpdate = updaterConfig().windowsSelfUpdate;
    // Signed at all (a development build is not), and installed for all users (Program Files: needs elevation)?
    windowsSigned = windowsSelfUpdate && windowsSignature.readSignerSync(process.execPath).signed;
    needsElevation = windowsSigned && windowsSignature.installNeedsElevation(path.dirname(process.execPath));
  }
  return selfUpdateSupport({ platform, isPackaged: app.isPackaged, appImage: Boolean(env.APPIMAGE), packageType, macSigned, windowsSelfUpdate, windowsSigned, needsElevation });
}

/**
 * electron-updater's updater for this build, or null (an unpackaged run never checks). Its default on Linux is the
 * AppImage updater, which does nothing outside an AppImage, so a tar.gz checks through the .deb updater: it only looks
 * there (createUpdater never downloads or installs where the build cannot replace itself).
 */
function loadAutoUpdater({ app, env = process.env, platform = process.platform }) {
  if (!app.isPackaged) return null;
  try {
    const updater = require('electron-updater');
    if (platform === 'linux' && !env.APPIMAGE) {
      let packageType = null;
      try { packageType = fs.readFileSync(path.join(process.resourcesPath, 'package-type'), 'utf8').trim(); } catch { /* tar.gz */ }
      if (packageType !== 'deb') return new updater.DebUpdater();
    }
    return updater.autoUpdater;
  } catch (error) {
    // A packaging fault (the module missing from app.asar): no updates, and say so in the log.
    console.error(`[updater] electron-updater unavailable: ${error && error.message ? error.message : error}`);
    return null;
  }
}

/**
 * @param {object} deps
 * @param {object} [deps.windows]  Windows only: { verify, startElevated, quit } — the installer signature check
 *   (windows-signature.cjs createInstallerVerifier), the elevated start, and the app's quit; injectable for tests.
 */
function createUpdater({ autoUpdater, getPrefs, send, support, beforeInstall = async () => {}, setTimer = setTimeout, clearTimer = clearTimeout,
                         platform = process.platform, windows = null, unsandboxed = false }) {
  let state = initialState(support, { unsandboxed });
  let timer = null;
  let checking = false;
  let installing = false;
  const win = platform === 'win32' ? {
    verify: windows?.verify ?? windowsSignature.createInstallerVerifier({
      allowedThumbprints: updaterConfig().windowsSignerThumbprints,
      log: (line) => console.log(`[updater] ${line}`),
    }),
    startElevated: windows?.startElevated ?? windowsSignature.startElevated,
    quit: windows?.quit ?? (() => require('electron').app.quit()),
  } : null;

  function publish(patch) {
    state = Object.freeze({ ...state, ...patch });
    try { send({ type: 'update', update: state }); } catch { /* no window yet */ }
  }

  if (autoUpdater) {
    // Windows: every download is checked against the running app's own certificate — also when app-update.yml names
    // no publisher (this build names none), where electron-updater would otherwise skip the check.
    if (win && !windowsSignature.installVerifier(autoUpdater, win.verify))
      console.error('[updater] could not install the Windows signature check; updates will fail closed');
    // A downloaded update also goes in at the next normal quit — only where the build can replace itself (elsewhere the
    // updater only looks: nothing is ever downloaded or installed), and never where installing needs an administrator's
    // OK (an all-users Windows install): a quit must not raise that prompt.
    autoUpdater.autoInstallOnAppQuit = Boolean(support.supported) && !support.needsElevation;
    autoUpdater.autoDownload = false;
    autoUpdater.allowPrerelease = false;
    autoUpdater.allowDowngrade = false;
    autoUpdater.logger = null;
    autoUpdater.requestHeaders = { 'User-Agent': 'Snacks-Player-Update-Check' };

    autoUpdater.on('update-available', (info) => {
      publish({ status: autoUpdater.autoDownload ? 'downloading' : 'available', version: info?.version ?? null, percent: autoUpdater.autoDownload ? 0 : null, error: null });
    });
    autoUpdater.on('update-not-available', () => publish({ status: 'idle', version: null, percent: null }));
    autoUpdater.on('download-progress', (progress) => publish({ status: 'downloading', percent: Math.round(progress?.percent ?? 0) }));
    autoUpdater.on('update-downloaded', (info) => publish({ status: 'ready', version: info?.version ?? state.version, percent: 100 }));
    autoUpdater.on('error', (error) => {
      // Offline, rate-limited, a release without the Player's files: quiet; the next check tries again.
      publish({ status: state.status === 'ready' ? 'ready' : 'error', error: String(error?.message || error).split('\n')[0].slice(0, 200) });
    });
  }

  async function check() {
    const plan = checkPlan({ prefs: getPrefs(), support });
    if (plan === 'none' || !autoUpdater || checking || installing || state.status === 'ready') return plan;
    checking = true;
    try {
      autoUpdater.autoDownload = plan === 'download';
      if (state.status === 'idle' || state.status === 'error') publish({ status: 'checking' });
      await autoUpdater.checkForUpdates();
    } catch {
      /* reported through the "error" event */
    } finally {
      checking = false;
    }
    return plan;
  }

  function schedule(delay) {
    if (timer) clearTimer(timer);
    timer = setTimer(() => {
      timer = null;
      void check().finally(() => schedule(CHECK_EVERY_MS));
    }, delay);
  }

  return {
    start() { schedule(FIRST_CHECK_MS); },
    check,
    getState: () => state,
    /**
     * Installs the downloaded update (the renderer's "Restart"): the page flushes first, then the app restarts into it.
     * An all-users Windows install starts the installer elevated first and quits only once it really started; a refused
     * prompt leaves the Player running with the update still ready.
     */
    async restart() {
      if (state.status !== 'ready' || !autoUpdater || !support.supported || installing) return false;
      installing = true;
      if (win && support.needsElevation) {
        // The prompt comes first: beforeInstall shuts the profile down, which must not happen if the Player stays.
        // electron-updater's own arguments for a silent update that starts the app again.
        const result = await win.startElevated(autoUpdater.installerPath, ['--updated', '/S', '--force-run'])
          .catch((error) => ({ started: false, reason: String(error?.message || error) }));
        if (!result.started) {
          installing = false;
          publish({ status: 'ready', error: `${result.reason || "Windows did not get an administrator's OK"} — click Restart to try again` });
          return false;
        }
        await beforeInstall();
        win.quit();
        return true;
      }
      await beforeInstall();
      // isSilent: no installer UI on Windows; isForceRunAfter: the Player starts again afterwards.
      autoUpdater.quitAndInstall(true, true);
      return true;
    },
    stop() { if (timer) clearTimer(timer); timer = null; },
  };
}

module.exports = { createUpdater, detectSupport, loadAutoUpdater };
