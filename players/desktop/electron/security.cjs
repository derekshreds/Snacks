'use strict';
// Window, navigation, session and input lockdown.
// Pure helpers here are unit-tested; the apply* functions wire them onto Electron objects.

const { ShellError } = require('./errors.cjs');

const APP_ORIGIN = 'snacks://app';

// True when `value` is on the application origin: the snacks://app scheme, nothing else (the
// retired .NET Host's http://127.0.0.1:port origin is gone with it).
function isAppUrl(value, origin = APP_ORIGIN) {
  let url;
  let base;
  try { url = new URL(value); base = new URL(origin); } catch { return false; }
  if (url.username || url.password) return false;
  if (url.protocol !== base.protocol || url.host !== base.host) return false;
  return url.protocol === 'snacks:' && url.host === 'app';
}

// Top-level documents may only be the app itself: "/", "/index.html" or an extensionless
// single-page route — never an API response or a static asset.
function isAppDocumentUrl(value) {
  if (!isAppUrl(value)) return false;
  const { pathname } = new URL(value);
  if (pathname === '/' || pathname === '/index.html') return true;
  if (pathname === '/api' || pathname.startsWith('/api/') || /[%\\]/.test(pathname)) return false;
  const last = pathname.split('/').pop();
  return /^[A-Za-z0-9_-]*$/.test(last) && !pathname.split('/').some(part => part.startsWith('.'));
}

function trustedSender(event, window, origin = APP_ORIGIN) {
  return Boolean(window && !window.isDestroyed() && event && event.sender === window.webContents
    && event.senderFrame && event.senderFrame === window.webContents.mainFrame && isAppUrl(event.senderFrame.url, origin));
}

function trailerUrl(videoId) {
  if (typeof videoId !== 'string' || !/^[A-Za-z0-9_-]{11}$/.test(videoId)) throw new Error('Invalid trailer identifier.');
  return 'https://www.youtube.com/watch?v=' + videoId;
}

// The pages a music credit links to, opened in the system browser (licences ask for a link to the source): a Wikipedia
// article (https://<lang>.wikipedia.org/wiki/…), a Wikimedia Commons file page (https://commons.wikimedia.org/wiki/File:…)
// or a fanart.tv artist page (https://fanart.tv/artist/<MusicBrainz id>). Nothing else: no other host, scheme, port,
// credentials, query or fragment. Returns the canonical URL.
function creditUrl(value) {
  if (typeof value !== 'string' || !value || value.length > 2048 || /[\s\\]/.test(value)) throw new Error('Invalid credit link.');
  let url;
  try { url = new URL(value); } catch { throw new Error('Invalid credit link.'); }
  if (url.protocol !== 'https:' || url.username || url.password || url.port || url.search || url.hash) throw new Error('Invalid credit link.');
  const path = url.pathname;
  // (An article title may hold a slash: https://en.wikipedia.org/wiki/AC/DC. The parser already removed dot segments.)
  const ok = (/^[a-z]{2,3}(-[a-z]+)?\.wikipedia\.org$/.test(url.hostname) && /^\/wiki\/.+$/.test(path))
    || (url.hostname === 'commons.wikimedia.org' && /^\/wiki\/File:[^/]+$/.test(path))
    || (url.hostname === 'fanart.tv' && /^\/artist\/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(path));
  if (!ok) throw new Error('Invalid credit link.');
  return url.href;
}

// Server address rules (ported from PlayerSecurity.NormalizeServerUrl): http/https only, host
// required, no credentials, query or fragment, ≤ 2048 characters. Returns the canonical base
// URL with a trailing slash (a reverse-proxy sub-path is kept).
function normalizeServerUrl(value) {
  const fail = () => new ShellError('bad_request', 'Enter an HTTP or HTTPS server address without credentials, a query, or a fragment.');
  if (typeof value !== 'string') throw fail();
  const trimmed = value.trim();
  // Raw-string checks first: the URL parser would silently normalise dot segments away.
  if (!trimmed || trimmed.length > 2048 || /[\s?#\\]/.test(trimmed) || /\/\.\.?(\/|$)/.test(trimmed)) throw fail();
  let url;
  try { url = new URL(trimmed); } catch { throw fail(); }
  if (!['http:', 'https:'].includes(url.protocol) || !url.hostname || url.username || url.password || url.search || url.hash) throw fail();
  if (url.pathname.split('/').some(part => part === '.' || part === '..') || /%2f|%5c/i.test(url.pathname)) throw fail();
  const base = url.href.replace(/\/+$/, '');
  return base + '/';
}

function isLoopbackServer(value) {
  try {
    const url = new URL(value);
    return ['http:', 'https:'].includes(url.protocol) && ['127.0.0.1', '[::1]', 'localhost'].includes(url.hostname);
  } catch { return false; }
}

// Debugger switches a packaged build refuses: Chromium's remote debugging (a DevTools protocol port or
// pipe on the app page) and Node's inspector in main (where safeStorage would decrypt the remembered sign-ins). The
// EnableNodeCliInspectArguments fuse already makes Node ignore --inspect*; main refuses them all before anything
// starts. Unpackaged runs keep them: the Playwright launcher (tests/ui/launch.mjs) depends on them.
// Chromium reads a switch spelled `--name`, `-name` and, on Windows, `/name` alike, and no fuse covers remote debugging
// (`-remote-debugging-port=N` opens a DevTools endpoint past a check for `--` only). So the argv check takes every
// spelling, and main also asks Chromium's own parser (app.commandLine.hasSwitch), whatever form reached it.
const DEBUG_NAME = '(remote-debugging-(port|pipe|address)|inspect(-brk)?(-node)?|inspect-port|inspect-publish-uid|debug(-brk)?)(=|$)';
const DEBUG_SWITCH = new RegExp(`^--?${DEBUG_NAME}`, 'i');
const DEBUG_SWITCH_WIN32 = new RegExp(`^(--?|/)${DEBUG_NAME}`, 'i'); // '/' only on Windows: elsewhere it starts a path
const CHROMIUM_DEBUG_SWITCHES = ['remote-debugging-port', 'remote-debugging-pipe', 'remote-debugging-address'];

/**
 * The debugging switches in `argv` (and, given `hasSwitch` — app.commandLine.hasSwitch — those Chromium parsed, as
 * `--name`). `platform` decides whether `/name` is a switch.
 */
function debuggingSwitches(argv, { platform = process.platform, hasSwitch = null } = {}) {
  const pattern = platform === 'win32' ? DEBUG_SWITCH_WIN32 : DEBUG_SWITCH;
  const found = (Array.isArray(argv) ? argv : []).filter(arg => typeof arg === 'string' && pattern.test(arg));
  if (typeof hasSwitch === 'function') {
    for (const name of CHROMIUM_DEBUG_SWITCHES) {
      let parsed = false;
      try { parsed = hasSwitch(name) === true; } catch { parsed = false; }
      const listed = found.some(arg => arg.replace(/^(--?|\/)/, '').toLowerCase().split('=')[0] === name);
      if (parsed && !listed) found.push(`--${name}`);
    }
  }
  return found;
}

// ── Electron wiring ─────────────────────────────────────────────────────────────────────────

// Deny-all permissions except fullscreen for the app origin; no downloads; renderer-originated
// http(s)/ws requests are cancelled (the renderer talks to snacks://app only — main's own
// ses.fetch upstream requests have no webContents and pass).
function applySessionLockdown(ses) {
  ses.setPermissionRequestHandler((_contents, permission, callback, details) => {
    callback(permission === 'fullscreen' && isAppUrl(details && details.requestingUrl || ''));
  });
  ses.setPermissionCheckHandler((_contents, permission, requestingOrigin) => permission === 'fullscreen' && isAppUrl(requestingOrigin || ''));
  if (typeof ses.setDevicePermissionHandler === 'function') ses.setDevicePermissionHandler(() => false);
  ses.on('will-download', event => event.preventDefault());
  ses.webRequest.onBeforeRequest({ urls: ['http://*/*', 'https://*/*', 'ws://*/*', 'wss://*/*'] }, (details, callback) => {
    callback({ cancel: details.webContentsId !== undefined && details.webContentsId !== null });
  });
}

function applyWindowLockdown(window) {
  const contents = window.webContents;
  contents.setWindowOpenHandler(() => ({ action: 'deny' }));
  contents.on('will-navigate', (event, url) => { if (!isAppDocumentUrl(url)) event.preventDefault(); });
  contents.on('will-redirect', (event, url) => { if (!isAppDocumentUrl(url)) event.preventDefault(); });
  // No subframes at all (the CSP also sets frame-src 'none').
  contents.on('will-frame-navigate', event => { if (!event.isMainFrame) event.preventDefault(); });
  contents.on('will-attach-webview', event => event.preventDefault());
}

module.exports = {
  APP_ORIGIN, isAppUrl, isAppDocumentUrl, trustedSender, trailerUrl, creditUrl, normalizeServerUrl, isLoopbackServer,
  debuggingSwitches, applySessionLockdown, applyWindowLockdown,
};
