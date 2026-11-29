'use strict';
/**
 * Whether the Linux AppImage runs without Chromium's sandbox, for a one-time note.
 *
 * The same file is electron-app/linux-sandbox.js (the Snacks server app) and players/desktop/electron/linux-sandbox.cjs
 * (Snacks Player); keep them identical.
 *
 * electron-builder's AppImage launcher (AppRun) adds --no-sandbox by itself when the system blocks the unprivileged user
 * namespaces Chromium's sandbox needs — which Ubuntu 24.04 and later do with AppArmor for any app without a profile.
 * The app then starts normally and says once, without blocking, that it runs unsandboxed and how to get the sandboxed
 * setup (the .deb, which installs an AppArmor profile, or the AppArmor one-liner in the README). The apps never add
 * --no-sandbox themselves; a host where the sandbox works never sees the note.
 */

/**
 * True when the note applies. Pure.
 * @param {{ platform: string, appImage: boolean, noSandbox: boolean }} input
 */
function runsUnsandboxed({ platform, appImage, noSandbox }) {
  return platform === 'linux' && Boolean(appImage) && Boolean(noSandbox);
}

/** The running app's answer: the AppImage's APPIMAGE variable and the --no-sandbox switch AppRun passed. */
function detectUnsandboxed({ app, env = process.env, platform = process.platform }) {
  return runsUnsandboxed({ platform, appImage: Boolean(env.APPIMAGE), noSandbox: app.commandLine.hasSwitch('no-sandbox') });
}

module.exports = { runsUnsandboxed, detectUnsandboxed };
