'use strict';
// In-app trailers. The renderer draws the overlay chrome (dim backdrop, title, close
// button, a 16:9 stage) and asks main to place a YouTube embed over the stage. The embed runs in its
// own WebContentsView, isolated from the app:
//   - its own in-memory partition (no "persist:": cookies and storage die with the app) with
//     deny-all permissions, no downloads, and https requests only to the hosts a YouTube embed uses: YouTube's
//     document hosts (youtube.com, youtube-nocookie.com, any subdomain, for consent redirects), the googlevideo.com
//     CDN, and an exact list of helper hosts (thumbnails, fonts, player scripts) — not Google's user-content hosts
//     (storage.googleapis.com, docs/sites/script.google.com, accounts.google.com), which could carry data out or host
//     attacker content;
//   - no WebRTC over UDP: webRequest never sees ICE (STUN/TURN) traffic, so the view's IP handling policy is
//     disable_non_proxied_udp (WebRTC may still reach a TURN server over TCP, which the request filter
//     does not see either). Removing RTCPeerConnection from the page would not do: a fresh iframe brings its own;
//   - subframes only on YouTube's document hosts (real embeds use none);
//   - sandboxed, context-isolated, no preload, no dialogs; top-level navigation stays on the embed
//     (main-frame redirects only to YouTube's own hosts); new windows are denied, except one YouTube
//     watch link per trailer, which opens in the system browser through the same narrow trailerUrl()
//     the old button used (and closes the in-app trailer);
//   - Escape / Backspace / BrowserBack pressed inside the embed close it (the app can't see them).
// The app renderer keeps frame-src 'none' and its own request lockdown (security.cjs).

const { trailerUrl } = require('./security.cjs');

const TRAILER_PARTITION = 'snacks-trailer';
const EMBED_HOST = 'www.youtube-nocookie.com';
// YouTube refuses embeds that arrive without a Referer (player error 153); native apps identify
// themselves with their app id as an https origin.
const REFERRER = 'https://com.snacks.player/';
// The hosts real trailers were seen to use (one frame on www.youtube-nocookie.com, no subframes, requests to exactly
// these hosts). YouTube may change them: tests/shell-trailer.test.cjs keeps that list as the regression check.
const DOCUMENT_SUFFIXES = Object.freeze(['youtube-nocookie.com', 'youtube.com']);
const MEDIA_SUFFIXES = Object.freeze(['googlevideo.com']);
const HELPER_HOSTS = Object.freeze([
  'i.ytimg.com', 'yt3.ggpht.com', 'fonts.gstatic.com', 'www.gstatic.com', 'www.google.com', 'jnn-pa.googleapis.com',
]);
const WEBRTC_POLICY = 'disable_non_proxied_udp';
const VIDEO_ID = /^[A-Za-z0-9_-]{11}$/;
const BACK_KEYS = new Set(['Escape', 'Backspace', 'BrowserBack', 'GoBack']);
const MIN_WIDTH = 160;
const MIN_HEIGHT = 90;
const RECT_KEYS = ['x', 'y', 'width', 'height'];

function isTrailerKey(value) {
  return typeof value === 'string' && VIDEO_ID.test(value);
}

function embedUrl(videoId) {
  if (!isTrailerKey(videoId)) throw new Error('Invalid trailer identifier.');
  const params = new URLSearchParams({ autoplay: '1', playsinline: '1', rel: '0', iv_load_policy: '3', fs: '0' });
  return `https://${EMBED_HOST}/embed/${videoId}?${params}`;
}

function parse(value) {
  try {
    return new URL(value);
  } catch {
    return null;
  }
}

/** The host of a plain https URL (no credentials, no port), lower-cased, else null. */
function httpsHost(value) {
  const url = parse(value);
  if (!url || url.protocol !== 'https:' || url.username || url.password || url.port) return null;
  return url.hostname.toLowerCase();
}

const underSuffix = (host, suffixes) => suffixes.some(suffix => host === suffix || host.endsWith(`.${suffix}`));

/** Requests the trailer partition lets through: https to YouTube's own hosts, its video CDN, or an exact helper host. */
function isAllowedTrailerRequest(value) {
  const host = httpsHost(value);
  return Boolean(host) && (underSuffix(host, DOCUMENT_SUFFIXES) || underSuffix(host, MEDIA_SUFFIXES) || HELPER_HOSTS.includes(host));
}

/** Documents (the top frame's consent pages, any subframe) YouTube may route the embed through: its own hosts only. */
function isYouTubeDocument(value) {
  const host = httpsHost(value);
  return Boolean(host) && underSuffix(host, DOCUMENT_SUFFIXES);
}

/** The embed page for this video (any query): the only top-level document the view may show. */
function isEmbedPage(value, videoId) {
  const url = parse(value);
  return Boolean(url && url.protocol === 'https:' && url.hostname === EMBED_HOST && !url.port && url.pathname === `/embed/${videoId}`);
}

/** "Watch on YouTube" / title links inside the embed → their video id, or null. */
function watchLinkVideoId(value) {
  const url = parse(value);
  if (!url || url.protocol !== 'https:' || url.username || url.password || url.port) return null;
  let id = null;
  if (/^(www\.|m\.)?youtube\.com$/.test(url.hostname) && url.pathname === '/watch') id = url.searchParams.get('v');
  else if (url.hostname === 'youtu.be') id = url.pathname.slice(1);
  return isTrailerKey(id) ? id : null;
}

/** Shape check for a renderer-supplied rect: exactly { x, y, width, height }, finite numbers. */
function isRect(value) {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return false;
  const keys = Object.keys(value);
  return keys.length === RECT_KEYS.length && RECT_KEYS.every(key => keys.includes(key)
    && typeof value[key] === 'number' && Number.isFinite(value[key]) && Math.abs(value[key]) <= 100_000);
}

/**
 * Renderer rect (CSS px) → integer bounds (DIP) clamped inside the window's content area, or null
 * when it isn't a rect or what remains is too small to play a video in.
 */
function normalizeBounds(value, contentSize, zoom = 1) {
  if (!isRect(value) || !contentSize) return null;
  const scale = Number.isFinite(zoom) && zoom > 0 ? zoom : 1;
  const x = Math.min(Math.max(0, Math.round(value.x * scale)), contentSize.width);
  const y = Math.min(Math.max(0, Math.round(value.y * scale)), contentSize.height);
  const width = Math.min(Math.round((value.x + value.width) * scale), contentSize.width) - x;
  const height = Math.min(Math.round((value.y + value.height) * scale), contentSize.height) - y;
  if (width < MIN_WIDTH || height < MIN_HEIGHT) return null;
  return { x, y, width, height };
}

function applyTrailerSessionLockdown(ses) {
  ses.setPermissionRequestHandler((_contents, _permission, callback) => callback(false));
  ses.setPermissionCheckHandler(() => false);
  if (typeof ses.setDevicePermissionHandler === 'function') ses.setDevicePermissionHandler(() => false);
  ses.on('will-download', event => event.preventDefault());
  ses.webRequest.onBeforeRequest({ urls: ['<all_urls>'] }, (details, callback) => {
    callback({ cancel: !isAllowedTrailerRequest(details.url) });
  });
}

/**
 * @param {object} deps
 * @param {() => import('electron').BrowserWindow | null} deps.getWindow
 * @param {(url: string) => Promise<void>} deps.openExternal
 * @param {(event: object) => void} deps.sendEvent     shell event to the renderer
 * @param {{ WebContentsView: Function, session: object }} deps.electron
 */
function createTrailerPlayer({ getWindow, openExternal, sendEvent, electron }) {
  let current = null; // { view, videoId }
  let trailerSession = null;

  function liveWindow() {
    const window = getWindow();
    return window && !window.isDestroyed() ? window : null;
  }

  function boundsFor(window, rect) {
    const [width, height] = window.getContentSize();
    return normalizeBounds(rect, { width, height }, window.webContents.getZoomFactor());
  }

  function lockDown(contents, videoId) {
    // "Watch on YouTube" inside the embed: the user is leaving for the browser. Honoured once per
    // trailer (page script can't open tabs in a loop), and the in-app trailer closes so it doesn't
    // keep playing underneath.
    let leftForBrowser = false;
    const external = url => {
      const id = watchLinkVideoId(url);
      if (!id || leftForBrowser) return;
      leftForBrowser = true;
      void Promise.resolve(openExternal(trailerUrl(id))).catch(() => {});
      setImmediate(() => { if (current && current.view.webContents === contents) close('external'); });
    };
    contents.setWindowOpenHandler(({ url }) => {
      external(url);
      return { action: 'deny' };
    });
    contents.on('will-navigate', (event, url) => {
      if (isEmbedPage(url, videoId)) return;
      event.preventDefault();
      external(url);
    });
    // details.url (the positional argument is the deprecated form). A navigation redirect, main frame or subframe:
    // documents stay on YouTube's hosts (subresource redirects go through the request filter).
    contents.on('will-redirect', (event, url) => {
      if (!isYouTubeDocument(event.url ?? url)) event.preventDefault();
    });
    // Belt and braces: whatever got the top frame somewhere else, the trailer is over.
    contents.on('did-navigate', (_event, url) => {
      if (!isEmbedPage(url, videoId) && !isYouTubeDocument(url)) close('failed');
    });
    // Subframes only on YouTube's document hosts: nothing frames Google user content (storage, docs, sites).
    contents.on('will-frame-navigate', event => { if (!event.isMainFrame && !isYouTubeDocument(event.url)) event.preventDefault(); });
    contents.on('will-attach-webview', event => event.preventDefault());
    contents.on('before-input-event', (event, input) => {
      if (input.type === 'keyDown' && BACK_KEYS.has(input.key)) {
        event.preventDefault();
        close('user');
      }
    });
    contents.on('did-fail-load', (_event, code, _description, _url, isMainFrame) => {
      if (isMainFrame && code !== -3) close('failed'); // -3 = aborted (superseded load)
    });
    contents.on('render-process-gone', () => close('failed'));
  }

  /** Opens (or replaces) the trailer over `rect`. Throws on bad input or a missing window. */
  function open(videoId, rect) {
    const window = liveWindow();
    if (!window) throw new Error('No window to show the trailer in.');
    if (!isTrailerKey(videoId)) throw new Error('Invalid trailer identifier.');
    const bounds = boundsFor(window, rect);
    if (!bounds) throw new Error('Invalid trailer bounds.');
    close('replaced', { notify: false });
    if (!trailerSession) {
      trailerSession = electron.session.fromPartition(TRAILER_PARTITION);
      applyTrailerSessionLockdown(trailerSession);
    }
    const view = new electron.WebContentsView({
      webPreferences: {
        session: trailerSession,
        sandbox: true,
        contextIsolation: true,
        nodeIntegration: false,
        webSecurity: true,
        allowRunningInsecureContent: false,
        webviewTag: false,
        navigateOnDragDrop: false,
        spellcheck: false,
        disableDialogs: true,
        autoplayPolicy: 'no-user-gesture-required',
      },
    });
    view.setBackgroundColor('#000000');
    view.webContents.setWebRTCIPHandlingPolicy(WEBRTC_POLICY); // before anything loads
    lockDown(view.webContents, videoId);
    window.contentView.addChildView(view);
    view.setBounds(bounds);
    current = { view, videoId };
    view.webContents.loadURL(embedUrl(videoId), { httpReferrer: REFERRER }).catch(() => {});
    view.webContents.focus();
    return bounds;
  }

  /** Moves the open trailer (window resize, fullscreen). False when nothing is open or the rect is bad. */
  function setBounds(rect) {
    const window = liveWindow();
    if (!current || !window) return false;
    const bounds = boundsFor(window, rect);
    if (!bounds) return false;
    current.view.setBounds(bounds);
    return true;
  }

  /** Removes and destroys the view (stops the audio). notify=false when the renderer asked for it. */
  function close(reason = 'user', { notify = true } = {}) {
    const entry = current;
    if (!entry) return false;
    current = null;
    const window = liveWindow();
    try {
      if (window) window.contentView.removeChildView(entry.view);
    } catch { /* window going away */ }
    try {
      if (!entry.view.webContents.isDestroyed()) entry.view.webContents.close();
    } catch { /* already gone */ }
    if (notify) sendEvent({ type: 'trailer', state: 'closed', reason });
    // Keys go back to the app (the overlay's layer restores focus to the Trailer button).
    try {
      if (window) window.webContents.focus();
    } catch { /* ignore */ }
    return true;
  }

  return {
    open,
    setBounds,
    close,
    get isOpen() {
      return current !== null;
    },
    get webContents() {
      return current ? current.view.webContents : null;
    },
  };
}

module.exports = {
  createTrailerPlayer,
  embedUrl,
  isTrailerKey,
  isAllowedTrailerRequest,
  isYouTubeDocument,
  isEmbedPage,
  watchLinkVideoId,
  isRect,
  normalizeBounds,
  TRAILER_PARTITION,
  REFERRER,
  WEBRTC_POLICY,
  HELPER_HOSTS,
};
