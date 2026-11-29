// Launches the real Snacks Electron app under Playwright for UI checks, screenshots and shell
// tests.
//
//   import { launch } from './tests/ui/launch.mjs';
//   const { app, page, close, setSize } = await launch({ serverUrl: 'http://127.0.0.1:17700', username: 'demo', password: '…' });
//   await setSize(1920, 1080);
//   await page.screenshot({ path: 'home.png' });
//   await close();
//
// Every launch strips ELECTRON_RUN_AS_NODE and any inherited SNACKS_PLAYER_* variables, uses its
// own temporary userData directory unless `userDataDir` is given (reuse it to test restarts), and
// keeps the window hidden by default. On macOS `--use-mock-keychain` keeps safeStorage away from
// the login keychain (tests only; `npm start` never passes it).

import { createRequire } from 'node:module';
import { mkdtemp, rm } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const { _electron } = require('playwright-core');

export const ROOT = fileURLToPath(new URL('../..', import.meta.url));

// In plain Node, require('electron') resolves to the Electron binary path.
export function electronExecutable() {
  return require('electron');
}

/**
 * @param {object} [options]
 * @param {string} [options.serverUrl]     loopback Snacks (or mock) server to auto-connect to
 * @param {string} [options.username]      auto sign-in account (default "demo" when a password is given)
 * @param {string} [options.password]
 * @param {string} [options.userDataDir]   reuse a profile directory (default: fresh temp dir)
 * @param {boolean} [options.keepUserData] keep the temp profile after close()
 * @param {'hidden'|'offscreen'|'shown'} [options.window]  default 'hidden'
 * @param {boolean} [options.smoke]        serve the shell smoke page instead of renderer/index.html
 * @param {{width:number,height:number}} [options.size]  initial content size
 * @param {Record<string,string>} [options.env]  extra environment variables
 * @param {number} [options.deviceScaleFactor]  e.g. 1 for pixel-exact screenshots on Retina displays
 * @param {boolean} [options.mockKeychain] default true
 * @param {number} [options.timeout]       launch timeout in ms (default 30 s)
 * @returns {Promise<{ app, page, close: () => Promise<void>, setSize: (w:number,h:number) => Promise<void>, userDataDir: string }>}
 */
export async function launch(options = {}) {
  const {
    serverUrl, username, password, userDataDir, keepUserData = false, window = 'hidden', smoke = false,
    size, env = {}, mockKeychain = true, timeout = 30_000, args = [], deviceScaleFactor,
  } = options;
  const ownsDir = !userDataDir;
  const dataDir = userDataDir || await mkdtemp(path.join(os.tmpdir(), 'snacks-player-ui-'));

  const childEnv = {};
  for (const [key, value] of Object.entries(process.env)) {
    if (key === 'ELECTRON_RUN_AS_NODE' || key.startsWith('SNACKS_PLAYER_') || value === undefined) continue;
    childEnv[key] = value;
  }
  childEnv.SNACKS_PLAYER_DATA_DIR = dataDir;
  if (serverUrl) childEnv.SNACKS_PLAYER_DEMO_SERVER_URL = serverUrl;
  if (username) childEnv.SNACKS_PLAYER_DEMO_USERNAME = username;
  if (password) childEnv.SNACKS_PLAYER_DEMO_PASSWORD = password;
  if (window !== 'shown') childEnv.SNACKS_PLAYER_WINDOW = window;
  if (smoke) childEnv.SNACKS_PLAYER_SMOKE = '1';
  for (const [key, value] of Object.entries(env)) if (value !== undefined && value !== null) childEnv[key] = String(value);

  // Test runs never play sound through the speakers.
  const switches = ['--mute-audio'];
  if (mockKeychain && process.platform === 'darwin') switches.push('--use-mock-keychain');
  if (mockKeychain && process.platform === 'linux') switches.push('--password-store=basic');
  if (deviceScaleFactor) switches.push(`--force-device-scale-factor=${Number(deviceScaleFactor)}`);

  const app = await _electron.launch({
    executablePath: electronExecutable(),
    args: [...switches, ROOT, ...args],
    env: childEnv,
    cwd: ROOT,
    timeout,
  });
  let page;
  try {
    page = await app.firstWindow({ timeout });
    await page.waitForLoadState('domcontentloaded');
  } catch (error) {
    await app.close().catch(() => {});
    if (ownsDir && !keepUserData) await rm(dataDir, { recursive: true, force: true });
    throw error;
  }

  async function setSize(width, height) {
    await app.evaluate(({ BrowserWindow }, wanted) => {
      const [win] = BrowserWindow.getAllWindows();
      win.setContentSize(wanted.width, wanted.height);
    }, { width, height });
  }
  if (size) await setSize(size.width, size.height);

  let closed = false;
  async function close() {
    if (closed) return;
    closed = true;
    // An app that already quit by itself (Cmd+Q path) leaves Playwright without a process handle.
    let child = null;
    try { child = app.process(); } catch { /* already gone */ }
    const running = () => Boolean(child) && child.exitCode === null && child.signalCode === null;
    // Playwright starts Electron as the leader of its own process group (processLauncher.js `detached` on POSIX): its GPU,
    // network, renderer and utility helpers are in that group, and they hold the write ends of the child's stdout/stderr.
    const closedStdio = new Promise(resolve => {
      if (!child || (child.stdout?.destroyed !== false && child.stderr?.destroyed !== false)) resolve();
      else child.once('close', resolve);
    });
    const timeout = (ms) => new Promise(resolve => { const timer = setTimeout(resolve, ms); timer.unref?.(); });
    await Promise.race([app.close().catch(() => {}), timeout(10_000)]);
    // A quit that did not end in time (a loaded machine): the WHOLE group goes, by its leader's PID — never the main
    // process alone, which leaves the helpers orphaned with the pipes open, so this test file's process (and `node --test`)
    // never exits; it also disarms Playwright's own group kill, which it skips once the child is marked killed. A helper
    // that outlived a clean quit goes the same way.
    const settled = await Promise.race([closedStdio.then(() => true), timeout(running() ? 0 : 2_000).then(() => false)]);
    if (child?.pid && (running() || !settled)) {
      try { process.kill(-child.pid, 'SIGKILL'); } catch { /* the group is already gone */ }
    }
    await Promise.race([closedStdio, timeout(5_000)]);
    // Our ends of the pipes, whatever still holds the others: nothing of this launch keeps the test process alive.
    child?.stdout?.destroy();
    child?.stderr?.destroy();
    if (ownsDir && !keepUserData) await rm(dataDir, { recursive: true, force: true }).catch(() => {});
  }

  return { app, page, close, setSize, userDataDir: dataDir };
}
