'use strict';
// Self-update rules (electron/updater.cjs), DOM- and Electron-free (tests/shell-update.test.cjs).
//
// Releases come from github.com/derekshreds/Snacks: every Snacks release also carries the Player, and its update
// files are the "player" channel's (player.yml, player-mac.yml, player-linux.yml, player-linux-arm64.yml) beside the
// server app's latest*.yml, so the two apps never read each other's metadata (package.json build.publish).
//
//   selfUpdateSupport({ platform, isPackaged, appImage, packageType, macSigned, windowsSelfUpdate, windowsSigned, needsElevation })
//       whether this build can replace itself, and why not
//   checkPlan({ prefs, support })  what a check does: nothing, look only (notice), or look and download
//   initialState(support)          the state the renderer is told about before any check

const RELEASES_URL = 'https://github.com/derekshreds/Snacks/releases/latest';

/** Start-up check delay and the interval after it. */
const FIRST_CHECK_MS = 20 * 1000;
const CHECK_EVERY_MS = 4 * 60 * 60 * 1000;

/**
 * Whether this build can replace itself.
 *  - Windows: with package.json "snacksUpdater".windowsSelfUpdate, when the running app is signed; an update installs
 *    only when signed by the same certificate (windows-signature.cjs). A per-user install updates like the other
 *    platforms; an all-users install (needsElevation) starts the installer with an administrator's OK first and never
 *    installs at quit.
 *  - Linux: the AppImage and the .deb (which asks for an administrator password); a tar.gz cannot.
 *  - macOS: only a build signed with a Developer ID.
 */
function selfUpdateSupport({ platform, isPackaged, appImage, packageType, macSigned, windowsSelfUpdate, windowsSigned, needsElevation }) {
  if (!isPackaged) return { supported: false, reason: 'development run' };
  if (platform === 'win32') {
    if (windowsSelfUpdate !== true) return { supported: false, reason: 'Windows build' };
    if (windowsSigned !== true) return { supported: false, reason: 'this Windows build is not signed' };
    return { supported: true, reason: null, needsElevation: needsElevation === true };
  }
  if (platform === 'linux') {
    if (appImage) return { supported: true, reason: null };
    if (packageType === 'deb') return { supported: true, reason: null };
    return { supported: false, reason: 'Linux tar.gz build' };
  }
  if (platform === 'darwin') return macSigned ? { supported: true, reason: null } : { supported: false, reason: 'this Mac build is not signed' };
  return { supported: false, reason: `${platform} is not supported` };
}

/**
 * What a check does, from the device preferences (prefs.cjs: updateCheck on by default, autoUpdate opt-in, off by
 * default): 'none' with the check off; 'notify' finds out whether there is a newer version and tells the renderer;
 * 'download' also downloads it in the background (only where the build can replace itself).
 */
function checkPlan({ prefs, support }) {
  const device = prefs?.device ?? {};
  if (device.updateCheck === false) return 'none';
  return device.autoUpdate === true && support?.supported ? 'download' : 'notify';
}

/** @param {{ unsandboxed?: boolean }} [extras]  the AppImage runs without Chromium's sandbox (linux-sandbox.cjs) */
function initialState(support, extras = {}) {
  return Object.freeze({
    status: 'idle', // idle | checking | available | downloading | ready | error
    version: null,
    percent: null,
    selfUpdate: Boolean(support.supported),
    reason: support.reason ?? null,
    releaseUrl: RELEASES_URL,
    unsandboxed: extras.unsandboxed === true,
  });
}

module.exports = { selfUpdateSupport, checkPlan, initialState, RELEASES_URL, FIRST_CHECK_MS, CHECK_EVERY_MS };
