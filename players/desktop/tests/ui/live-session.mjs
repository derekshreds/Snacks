// A real-Electron session against a running Snacks server for tests/ui/live.test.mjs: the app
// signed in through tests/ui/launch.mjs, trusted key input over CDP, focus snapshots, a per-frame sampler (two lit, focus
// on <body>) and the sweep's focus-ring rule. Nothing here reads or prints a secret beyond passing it to launch().
//
//   SNACKS_TEST_SERVER   loopback Snacks server with the media-server module, e.g. http://127.0.0.1:7570
//   SNACKS_TEST_USER / SNACKS_TEST_PASSWORD   a household account (the demo sign-in path accepts loopback servers only)
//   SNACKS_TEST_PIN      optional: the PIN of a restricted household profile (the restricted mid-play case)
//   SNACKS_TEST_ADMIN_KEY optional: the server's admin API key (the restricted mid-play case restricts that profile mid-play)

import { launch } from './launch.mjs';

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export function liveConfig(env = process.env) {
  const server = env.SNACKS_TEST_SERVER?.replace(/\/+$/, '') || null;
  return {
    server,
    user: env.SNACKS_TEST_USER || null,
    password: env.SNACKS_TEST_PASSWORD || null,
    pin: env.SNACKS_TEST_PIN || null,
    adminKey: env.SNACKS_TEST_ADMIN_KEY || null,
    skip: !server ? 'set SNACKS_TEST_SERVER (and SNACKS_TEST_USER / SNACKS_TEST_PASSWORD) to run the live UI suite'
      : !env.SNACKS_TEST_USER || !env.SNACKS_TEST_PASSWORD ? 'SNACKS_TEST_USER and SNACKS_TEST_PASSWORD are needed with SNACKS_TEST_SERVER' : false,
  };
}

const KEYS = {
  ArrowUp: { code: 'ArrowUp', vk: 38 }, ArrowDown: { code: 'ArrowDown', vk: 40 },
  ArrowLeft: { code: 'ArrowLeft', vk: 37 }, ArrowRight: { code: 'ArrowRight', vk: 39 },
  Enter: { code: 'Enter', vk: 13, text: '\r' }, Escape: { code: 'Escape', vk: 27 }, Tab: { code: 'Tab', vk: 9 },
  ' ': { code: 'Space', vk: 32, text: ' ' },
};

/** Opens the app signed in as the configured account (1920×1080 CSS px, desktop), Home loaded. */
export async function openLive(config, { width = 1920, height = 1080 } = {}) {
  const app = await launch({ serverUrl: config.server, username: config.user, password: config.password, size: { width, height }, deviceScaleFactor: 1, timeout: 90_000 });
  const { page } = app;
  const cdp = await page.context().newCDPSession(page);
  const s = {
    app, page, cdp,
    async keyDown(key, { repeat = false } = {}) {
      const def = KEYS[key];
      await cdp.send('Input.dispatchKeyEvent', { type: def.text ? 'keyDown' : 'rawKeyDown', key, code: def.code, windowsVirtualKeyCode: def.vk, nativeVirtualKeyCode: def.vk, autoRepeat: repeat, ...(def.text ? { text: def.text, unmodifiedText: def.text } : {}) });
    },
    async keyUp(key) {
      const def = KEYS[key];
      await cdp.send('Input.dispatchKeyEvent', { type: 'keyUp', key, code: def.code, windowsVirtualKeyCode: def.vk, nativeVirtualKeyCode: def.vk });
    },
    /** One press, then `settle` ms. */
    async tap(key, settle = 350) {
      await s.keyDown(key);
      await sleep(40);
      await s.keyUp(key);
      await sleep(settle);
    },
    /** A held key with auto-repeat (`interval` ms) for `ms`. */
    async hold(key, ms, { delay = 500, interval = 90 } = {}) {
      const started = Date.now();
      await s.keyDown(key);
      await sleep(delay);
      while (Date.now() - started < ms) {
        await s.keyDown(key, { repeat: true });
        await sleep(interval);
      }
      await s.keyUp(key);
    },
    async goto(hash, selector, settle = 600) {
      await page.evaluate((h) => { if (location.hash !== h) location.hash = h; }, hash);
      // Dispose the handle: a kept ElementHandle keeps its element — and the whole view once it is detached — alive.
      if (selector) await (await page.waitForSelector(selector, { timeout: 30_000 }))?.dispose();
      await sleep(settle);
    },
    /** TV mode (and reduced motion) as Settings sets them: the shell's device prefs. */
    async device(prefs) {
      await page.evaluate((device) => import('/js/core/shell.js').then(({ shell }) => shell.prefs.set({ device })), prefs);
      if ('tvMode' in prefs) await page.waitForFunction((want) => document.documentElement.hasAttribute('data-tv') === want, Boolean(prefs.tvMode), { timeout: 8000 });
      await sleep(400);
    },
    snap: () => page.evaluate(snapInPage),
    sampler: {
      start: () => page.evaluate(startSampler),
      stop: () => page.evaluate(stopSampler),
    },
    /** The sweep's ring rule on the focused element (an outline, or a hard non-inset box-shadow spread). */
    ring: () => page.evaluate(ringInPage),
    api: (path) => page.evaluate((p) => fetch(`/api/media/v1${p}`).then(async (r) => ({ status: r.status, body: r.ok ? await r.json() : null })), path),
    close: () => app.close(),
  };
  await page.waitForFunction(() => location.hash.startsWith('#/home') && document.querySelector('[data-home="stage"] .tile'), null, { timeout: 90_000 });
  await sleep(2000);
  return s;
}

// ---- Page functions (serialized into the renderer) ----------------------------------------------------------------

function snapInPage() {
  const info = (el) => {
    if (!el) return null;
    if (el === document.body) return 'BODY';
    const r = el.getBoundingClientRect();
    return {
      key: el.closest('[data-focus-key]')?.dataset.focusKey ?? null, label: (el.getAttribute('aria-label') || el.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 40),
      top: Math.round(r.top), bottom: Math.round(r.bottom), left: Math.round(r.left), right: Math.round(r.right),
      onScreen: r.bottom > 0 && r.top < innerHeight && r.right > 0 && r.left < innerWidth,
    };
  };
  const lit = [...document.querySelectorAll('[data-current]')];
  return { hash: location.hash, input: document.documentElement.dataset.input ?? null, scrollY: Math.round(scrollY), active: info(document.activeElement), lit: lit.length, current: info(lit[0]), activeIsLit: lit.length === 1 && lit[0] === document.activeElement };
}

function startSampler() {
  const record = { frames: 0, twoLit: 0, body: 0, bodyAt: [] };
  window.__liveSampler = record;
  const t0 = performance.now();
  const tick = () => {
    if (window.__liveSampler !== record) return;
    record.frames += 1;
    if (document.querySelectorAll('[data-current]').length > 1) record.twoLit += 1;
    const a = document.activeElement;
    if (!a || a === document.body) {
      record.body += 1;
      if (record.bodyAt.length < 5) record.bodyAt.push(Math.round(performance.now() - t0));
    }
    requestAnimationFrame(tick);
  };
  requestAnimationFrame(tick);
  return true;
}

function stopSampler() {
  const record = window.__liveSampler ?? null;
  window.__liveSampler = null;
  return record;
}

function ringInPage() {
  const el = document.activeElement;
  if (!el || el === document.body) return null;
  const cs = getComputedStyle(el);
  const outline = cs.outlineStyle !== 'none' && parseFloat(cs.outlineWidth) > 0;
  let hard = false;
  for (const part of (cs.boxShadow || 'none').split(/,(?![^(]*\))/)) {
    if (part.trim() === 'none' || part.includes('inset')) continue;
    const nums = (part.replace(/rgba?\([^)]*\)/g, '').match(/-?\d+(?:\.\d+)?px/g) ?? []).map(parseFloat);
    if ((nums[2] ?? 0) === 0 && (nums[3] ?? 0) > 0) hard = true;
  }
  return { ring: outline || hard, key: el.closest('[data-focus-key]')?.dataset.focusKey ?? el.tagName, outline: outline ? `${cs.outlineWidth} ${cs.outlineStyle}` : null, boxShadow: hard ? cs.boxShadow : null };
}
