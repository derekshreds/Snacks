'use strict';
// In-app trailers (electron/trailer.cjs): URL and bounds validation, and the isolated
// WebContentsView's lockdown, driven with fake Electron objects.
const test = require('node:test');
const assert = require('node:assert/strict');
const {
  createTrailerPlayer, embedUrl, isTrailerKey, isAllowedTrailerRequest, isYouTubeDocument, isEmbedPage, watchLinkVideoId, isRect, normalizeBounds,
  TRAILER_PARTITION, REFERRER, WEBRTC_POLICY,
} = require('../electron/trailer.cjs');

const ID = 'U2Qp5pL3ovA';

test('embed URL: youtube-nocookie only, built from a validated 11-character id', () => {
  assert.equal(isTrailerKey(ID), true);
  for (const bad of ['', 'short', 'U2Qp5pL3ovA&x=1', '../../etc/x', 42, null]) assert.equal(isTrailerKey(bad), false);
  const url = new URL(embedUrl(ID));
  assert.equal(url.origin, 'https://www.youtube-nocookie.com');
  assert.equal(url.pathname, `/embed/${ID}`);
  assert.equal(url.searchParams.get('autoplay'), '1');
  assert.equal(url.searchParams.get('fs'), '0', 'no HTML fullscreen inside the view');
  assert.throws(() => embedUrl('https://evil.test'));
  assert.match(REFERRER, /^https:\/\/com\.snacks\.player\/$/);
});

// What real trailers request (a census of their frames) is allowed; Google's user-content hosts are not.
const REQUESTS = [
  [`https://www.youtube-nocookie.com/embed/${ID}`, true], ['https://www.youtube-nocookie.com/youtubei/v1/player', true],
  ['https://www.youtube.com/s/player/base.js', true], ['https://consent.youtube.com/m?continue=x', true], ['https://youtube.com/', true],
  ['https://rr3---sn-abc.googlevideo.com/videoplayback?x=1', true], ['https://i.ytimg.com/vi/x/hq.jpg', true], ['https://yt3.ggpht.com/a/x', true],
  ['https://fonts.gstatic.com/s/roboto.woff2', true], ['https://www.gstatic.com/x.js', true], ['https://www.google.com/js/th/x.js', true],
  ['https://jnn-pa.googleapis.com/x', true],
  // Exfiltration sinks and attacker-hostable content under the hosts the old suffix list allowed.
  ['https://storage.googleapis.com/bucket/x.html', false], ['https://docs.google.com/forms/d/x/formResponse', false],
  ['https://sites.google.com/view/x', false], ['https://script.google.com/macros/s/x/exec', false], ['https://accounts.google.com/', false],
  ['https://googleapis.com/', false], ['https://www.googleapis.com/x', false], ['https://lh3.googleusercontent.com/x', false],
  ['https://s.ytimg.com/x', false], ['https://ggpht.com/', false], ['https://maps.gstatic.com/x', false], ['https://google.com/', false],
  // Shape: https only, no credentials, no port, no look-alikes.
  [`http://www.youtube-nocookie.com/embed/${ID}`, false], ['https://evil.test/', false], ['https://youtube.com.evil.test/', false],
  ['https://notyoutube.com/', false], ['https://evilgooglevideo.com/', false], ['https://user:pw@www.youtube.com/', false],
  ['https://www.youtube.com:8443/', false], ['snacks://app/api/media/v1/items', false], ['file:///etc/passwd', false],
  ['wss://www.youtube.com/', false], ['not a url', false],
];

test('request allow-list: YouTube document hosts, the googlevideo CDN and an exact list of helper hosts', () => {
  for (const [url, allowed] of REQUESTS) assert.equal(isAllowedTrailerRequest(url), allowed, url);
});

test('navigation: only this video\'s embed page; watch links map to an id for the system browser', () => {
  assert.equal(isEmbedPage(`https://www.youtube-nocookie.com/embed/${ID}?autoplay=1`, ID), true);
  assert.equal(isEmbedPage('https://www.youtube-nocookie.com/embed/AAAAAAAAAAA', ID), false);
  assert.equal(isEmbedPage(`https://www.youtube.com/embed/${ID}`, ID), false);
  assert.equal(watchLinkVideoId(`https://www.youtube.com/watch?v=${ID}&t=3`), ID);
  assert.equal(watchLinkVideoId(`https://youtu.be/${ID}`), ID);
  assert.equal(watchLinkVideoId('https://www.youtube.com/watch?v=bad'), null);
  assert.equal(watchLinkVideoId(`https://evil.test/watch?v=${ID}`), null);
  assert.equal(watchLinkVideoId(`http://www.youtube.com/watch?v=${ID}`), null);
  assert.equal(isYouTubeDocument('https://consent.youtube.com/m?continue=x'), true);
  assert.equal(isYouTubeDocument(`https://www.youtube-nocookie.com/embed/${ID}`), true);
  for (const bad of ['https://www.google.com/', 'https://i.ytimg.com/x.jpg', 'http://www.youtube.com/', 'https://youtube.com.evil.test/',
    'https://storage.googleapis.com/x', 'about:blank']) assert.equal(isYouTubeDocument(bad), false, bad);
});

test('bounds: exactly { x, y, width, height } of finite numbers, clamped into the window, scaled by zoom', () => {
  assert.equal(isRect({ x: 1, y: 2, width: 3, height: 4 }), true);
  for (const bad of [null, [], { x: 1, y: 2, width: 3 }, { x: 1, y: 2, width: 3, height: 4, extra: 1 }, { x: '1', y: 2, width: 3, height: 4 },
    { x: Number.NaN, y: 2, width: 3, height: 4 }, { x: 1e9, y: 2, width: 3, height: 4 }]) assert.equal(isRect(bad), false, JSON.stringify(bad));
  const content = { width: 1280, height: 720 };
  assert.deepEqual(normalizeBounds({ x: 120.4, y: 100.6, width: 1040, height: 585 }, content), { x: 120, y: 101, width: 1040, height: 585 });
  assert.deepEqual(normalizeBounds({ x: -50, y: 600, width: 2000, height: 400 }, content), { x: 0, y: 600, width: 1280, height: 120 }, 'clamped to the content area');
  assert.deepEqual(normalizeBounds({ x: 100, y: 100, width: 400, height: 225 }, content, 1.5), { x: 150, y: 150, width: 600, height: 338 });
  assert.equal(normalizeBounds({ x: 1200, y: 700, width: 400, height: 225 }, content), null, 'too small after clamping');
  assert.equal(normalizeBounds({ x: 0, y: 0, width: 100, height: 50 }, content), null);
});

// ---- Controller with fake Electron ------------------------------------------------------------

function fakeElectron() {
  const sessions = new Map();
  const views = [];
  class FakeContents {
    constructor() {
      this.handlers = new Map();
      this.loaded = null;
      this.closed = false;
      this.focused = 0;
      this.openHandler = null;
      this.log = [];
    }
    setWebRTCIPHandlingPolicy(policy) { this.log.push(['webrtc', policy]); }
    on(name, fn) { this.handlers.set(name, fn); }
    setWindowOpenHandler(fn) { this.openHandler = fn; }
    loadURL(url, options) { this.log.push(['load', url]); this.loaded = { url, options }; return Promise.resolve(); }
    focus() { this.focused += 1; }
    isDestroyed() { return this.closed; }
    close() { this.closed = true; }
    fire(name, ...args) {
      const event = { prevented: false, preventDefault() { this.prevented = true; } };
      this.handlers.get(name)?.(event, ...args);
      return event;
    }
  }
  class WebContentsView {
    constructor(options) {
      this.options = options;
      this.webContents = new FakeContents();
      this.bounds = null;
      this.background = null;
      views.push(this);
    }
    setBounds(bounds) { this.bounds = bounds; }
    setBackgroundColor(color) { this.background = color; }
  }
  const session = {
    fromPartition(name) {
      if (!sessions.has(name)) {
        const ses = {
          name,
          requestHandler: null,
          checkHandler: null,
          deviceHandler: null,
          downloads: null,
          beforeRequest: null,
          setPermissionRequestHandler(fn) { this.requestHandler = fn; },
          setPermissionCheckHandler(fn) { this.checkHandler = fn; },
          setDevicePermissionHandler(fn) { this.deviceHandler = fn; },
          on(name, fn) { if (name === 'will-download') this.downloads = fn; },
          webRequest: { onBeforeRequest(filter, fn) { ses.beforeRequest = { filter, fn }; } },
        };
        sessions.set(name, ses);
      }
      return sessions.get(name);
    },
  };
  return { electron: { WebContentsView, session }, views, sessions };
}

function setup() {
  const fake = fakeElectron();
  const children = new Set();
  const mainContents = { focused: 0, focus() { this.focused += 1; }, getZoomFactor: () => 1 };
  const window = {
    destroyed: false,
    isDestroyed() { return this.destroyed; },
    getContentSize: () => [1280, 720],
    webContents: mainContents,
    contentView: { addChildView: (view) => children.add(view), removeChildView: (view) => children.delete(view) },
  };
  const events = [];
  const opened = [];
  const player = createTrailerPlayer({ getWindow: () => window, openExternal: async (url) => opened.push(url), sendEvent: (event) => events.push(event), electron: fake.electron });
  return { player, window, children, events, opened, mainContents, ...fake };
}

const stage = { x: 120, y: 100, width: 1040, height: 585 };

test('open: an isolated, locked-down view over the stage, loading the embed with a referrer', () => {
  const { player, views, sessions, children } = setup();
  assert.deepEqual(player.open(ID, stage), { x: 120, y: 100, width: 1040, height: 585 });
  assert.equal(player.isOpen, true);
  const [view] = views;
  assert.ok(children.has(view));
  const prefs = view.options.webPreferences;
  assert.equal(prefs.session.name, TRAILER_PARTITION, 'its own partition');
  assert.equal(TRAILER_PARTITION.startsWith('persist:'), false, 'in-memory: nothing persists');
  assert.equal(prefs.preload, undefined, 'no preload: the page gets no bridge');
  assert.equal(prefs.sandbox, true);
  assert.equal(prefs.contextIsolation, true);
  assert.equal(prefs.nodeIntegration, false);
  assert.equal(prefs.webSecurity, true);
  assert.equal(prefs.disableDialogs, true);
  assert.equal(view.webContents.loaded.url, embedUrl(ID));
  assert.deepEqual(view.webContents.loaded.options, { httpReferrer: REFERRER });
  assert.equal(view.webContents.focused, 1, 'keys go to the embed');
  // No WebRTC UDP outside a proxy: webRequest never sees ICE traffic. Set before anything loads.
  assert.equal(WEBRTC_POLICY, 'disable_non_proxied_udp');
  assert.deepEqual(view.webContents.log, [['webrtc', 'disable_non_proxied_udp'], ['load', embedUrl(ID)]]);

  const ses = sessions.get(TRAILER_PARTITION);
  let granted = null;
  ses.requestHandler(null, 'media', (value) => { granted = value; });
  assert.equal(granted, false, 'deny-all permissions');
  assert.equal(ses.checkHandler(null, 'fullscreen'), false);
  assert.equal(ses.deviceHandler(), false);
  const download = { prevented: false, preventDefault() { this.prevented = true; } };
  ses.downloads(download);
  assert.equal(download.prevented, true);
  const verdict = (url) => {
    let result = null;
    ses.beforeRequest.fn({ url }, (value) => { result = value; });
    return result.cancel;
  };
  assert.equal(verdict('https://i.ytimg.com/a.jpg'), false);
  assert.equal(verdict('https://evil.test/'), true);
  assert.equal(verdict('http://www.youtube.com/'), true);
});

test('lockdown: navigation pinned, redirects narrowed, new windows denied', () => {
  const { player, views, opened } = setup();
  player.open(ID, stage);
  const contents = views[0].webContents;
  assert.equal(contents.fire('will-navigate', `https://www.youtube-nocookie.com/embed/${ID}?autoplay=1&x=2`).prevented, false);
  assert.equal(contents.fire('will-navigate', 'https://evil.test/').prevented, true);
  assert.deepEqual(contents.openHandler({ url: 'https://evil.test/' }), { action: 'deny' });
  assert.deepEqual(opened, [], 'nothing but a YouTube watch link leaves for the browser');
  // Navigation redirects (main frame or subframe; subresources go through the request filter): YouTube's own hosts only.
  assert.equal(contents.fire('will-redirect', 'https://evil.test/').prevented, true);
  assert.equal(contents.fire('will-redirect', 'https://i.ytimg.com/x.jpg', false, false).prevented, true, 'a subframe document never lands on a helper host');
  assert.equal(contents.fire('will-redirect', 'https://consent.youtube.com/x', false, true).prevented, false);
  assert.equal(contents.fire('will-redirect', 'https://www.google.com/search?q=x', false, true).prevented, true);
  // Subframes: YouTube document hosts only — not Google user content, not a helper host, not about:blank.
  const frame = (url) => {
    const event = { isMainFrame: false, url, prevented: false, preventDefault() { this.prevented = true; } };
    contents.handlers.get('will-frame-navigate')(event);
    return event.prevented;
  };
  for (const url of ['https://evil.test/', 'https://storage.googleapis.com/b/x.html', 'https://docs.google.com/forms/x', 'https://www.google.com/', 'https://i.ytimg.com/x', 'about:blank']) {
    assert.equal(frame(url), true, url);
  }
  for (const url of [`https://www.youtube-nocookie.com/embed/${ID}`, 'https://consent.youtube.com/x']) assert.equal(frame(url), false, url);
  assert.equal(contents.fire('will-attach-webview').prevented, true);
  contents.fire('did-navigate', `https://www.youtube-nocookie.com/embed/${ID}?autoplay=1`);
  assert.equal(player.isOpen, true);
  contents.fire('did-navigate', 'https://www.google.com/');
  assert.equal(player.isOpen, false, 'a top frame that ends up elsewhere closes the trailer');
});

test('"Watch on YouTube" opens the browser once (validated) and closes the in-app trailer', async () => {
  const { player, views, opened, events } = setup();
  player.open(ID, stage);
  const contents = views[0].webContents;
  assert.equal(contents.fire('will-navigate', `https://www.youtube.com/watch?v=${ID}`).prevented, true, 'watch pages never load in the view');
  assert.deepEqual(contents.openHandler({ url: `https://www.youtube.com/watch?v=${ID}&list=x` }), { action: 'deny' });
  assert.deepEqual(contents.openHandler({ url: `https://youtu.be/${ID}` }), { action: 'deny' });
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(opened, [`https://www.youtube.com/watch?v=${ID}`], 'once per trailer, rebuilt by trailerUrl()');
  assert.equal(player.isOpen, false);
  assert.deepEqual(events, [{ type: 'trailer', state: 'closed', reason: 'external' }]);
});

test('Escape/Back inside the embed closes it and tells the renderer; other keys pass', () => {
  const { player, views, children, events, mainContents } = setup();
  player.open(ID, stage);
  const contents = views[0].webContents;
  assert.equal(contents.fire('before-input-event', { type: 'keyDown', key: 'k' }).prevented, false);
  assert.equal(contents.fire('before-input-event', { type: 'keyUp', key: 'Escape' }).prevented, false);
  assert.equal(contents.fire('before-input-event', { type: 'keyDown', key: 'Escape' }).prevented, true);
  assert.equal(player.isOpen, false);
  assert.equal(children.size, 0, 'removed from the window');
  assert.equal(contents.closed, true, 'destroyed (stops the audio)');
  assert.deepEqual(events, [{ type: 'trailer', state: 'closed', reason: 'user' }]);
  assert.equal(mainContents.focused, 1, 'keys return to the app');
});

test('a failed load or crash closes with reason "failed"; an aborted load does not', () => {
  const { player, views, events } = setup();
  player.open(ID, stage);
  views[0].webContents.fire('did-fail-load', -3, 'ERR_ABORTED', 'x', true);
  assert.equal(player.isOpen, true);
  views[0].webContents.fire('did-fail-load', -106, 'ERR_INTERNET_DISCONNECTED', 'x', true);
  assert.equal(player.isOpen, false);
  player.open(ID, stage);
  views[1].webContents.fire('render-process-gone', {});
  assert.deepEqual(events.map((event) => event.reason), ['failed', 'failed']);
});

test('setBounds follows the stage; close from the app is silent; reopening replaces the view', () => {
  const { player, views, events, window } = setup();
  assert.equal(player.setBounds(stage), false, 'nothing open');
  player.open(ID, stage);
  assert.equal(player.setBounds({ x: 0, y: 80, width: 1280, height: 720 }), true);
  assert.deepEqual(views[0].bounds, { x: 0, y: 80, width: 1280, height: 640 });
  assert.equal(player.setBounds({ x: 0, y: 0, width: 10, height: 10 }), false, 'a bad rect is ignored');
  player.open('LY19rHKAaAg', stage);
  assert.equal(views[0].webContents.closed, true, 'the previous trailer is destroyed');
  assert.equal(player.close('app', { notify: false }), true);
  assert.equal(player.close(), false, 'idempotent');
  assert.deepEqual(events, [], 'replace and app-initiated closes are silent');
  window.destroyed = true;
  assert.throws(() => player.open(ID, stage), /No window/);
  assert.throws(() => setup().player.open('bad', stage), /Invalid trailer/);
  assert.throws(() => setup().player.open(ID, { x: 0, y: 0, width: 20, height: 20 }), /bounds/);
});
