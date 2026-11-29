// Test helpers for the shell smoke page. Exposed as window.smoke for Playwright evaluate().

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

function waitFor(target, event, ms) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error(`timeout waiting for ${event}`)), ms);
    target.addEventListener(event, () => { clearTimeout(timer); resolve(); }, { once: true });
  });
}

// Times a small API request; reports 'STALLED' when it can't complete within 8 s.
async function timeApiFetch(path = '/api/media/v1/home') {
  const started = performance.now();
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), 8000);
  try {
    const response = await fetch(path, { signal: controller.signal });
    await response.arrayBuffer();
    return { ms: Math.round(performance.now() - started), status: response.status };
  } catch (error) {
    return { ms: null, status: `STALLED ${error.name}` };
  } finally {
    clearTimeout(timer);
  }
}

// Deterministic pseudo-random seek targets.
function* targets(seed, count, duration) {
  let x = seed;
  for (let i = 0; i < count; i++) {
    x = (x * 1103515245 + 12345) % 2147483648;
    yield 1 + (x % Math.max(1, Math.floor(duration - 3)));
  }
}

// The player's own loader (renderer/js/player/hls-loader.js), so these tests run the hls.js file production loads.
async function shippedHls() {
  const { loadHls } = await import('/js/player/hls-loader.js');
  return loadHls();
}

const smoke = {
  ready: true,
  events: [],

  async imports() {
    const out = {};
    const { html, render } = await import('/vendor/lit-html/lit-html.js');
    const { repeat } = await import('/vendor/lit-html/directives/repeat.js');
    render(html`<ul>${repeat(['a', 'b', 'c'], item => item, item => html`<li>${item}</li>`)}</ul>`, document.getElementById('lit'));
    out.lit = document.querySelectorAll('#lit li').length;
    // hls.js exactly as the player loads it: renderer/js/player/hls-loader.js → the classic build at /vendor/hls.min.js
    // (the one file prepare-assets ships), served from the renderer root behind this page's own.
    const Hls = await shippedHls();
    out.hls = typeof Hls === 'function' && Hls === globalThis.Hls && Hls.isSupported();
    const local = await import('/smoke-module.mjs');
    out.local = local.value;
    return out;
  },

  async fetchText(path, init = {}) {
    const response = await fetch(path, init);
    return { status: response.status, headers: Object.fromEntries(response.headers), text: await response.text() };
  },

  // Direct Play seek storm: random seeks, then an API request must still be fast.
  async seekStorm(src, count = 12) {
    const video = document.getElementById('video');
    video.preload = 'auto';
    video.src = src;
    await waitFor(video, 'loadedmetadata', 15000);
    await video.play().catch(() => {});
    const seeks = [];
    for (const target of targets(7, count, video.duration)) {
      const started = performance.now();
      video.currentTime = target;
      try {
        await waitFor(video, 'seeked', 10000);
        seeks.push(Math.round(performance.now() - started));
      } catch {
        seeks.push('TIMEOUT');
      }
    }
    const api = await timeApiFetch();
    const duration = video.duration;
    video.pause();
    video.removeAttribute('src');
    video.load();
    return { duration, seeks, api };
  },

  // hls.js seek storm: rapid seeks abort in-flight fragment loads; then an API request must be fast. The shipped build
  // (hls-loader.js), as in production.
  async hlsStorm(masterUrl, { seeks = 10, gapMs = 250 } = {}) {
    const Hls = await shippedHls();
    const video = document.getElementById('video');
    // enableWorker as production (engine.js hlsConfig): the classic build's inline blob: worker, under the app's CSP.
    const hls = new Hls({ enableWorker: true, fragLoadPolicy: { default: { maxTimeToFirstByteMs: 30000, maxLoadTimeMs: 60000, timeoutRetry: { maxNumRetry: 2, retryDelayMs: 0, maxRetryDelayMs: 0 }, errorRetry: { maxNumRetry: 6, retryDelayMs: 500, maxRetryDelayMs: 4000 } } } });
    const errors = [];
    hls.on(Hls.Events.ERROR, (_event, data) => errors.push(`${data.details}${data.fatal ? ':FATAL' : ''}`));
    hls.loadSource(masterUrl);
    hls.attachMedia(video);
    await waitFor(video, 'loadedmetadata', 30000);
    await video.play().catch(() => {});
    const duration = video.duration;
    for (const target of targets(11, seeks, duration)) {
      video.currentTime = target;
      await sleep(gapMs);
    }
    const api = await timeApiFetch();
    // Playback must still recover after the storm.
    const final = Math.min(duration - 4, 20);
    video.currentTime = final;
    let recovered = false;
    try {
      await waitFor(video, 'seeked', 30000);
      recovered = true;
    } catch { /* reported below */ }
    const state = { duration, api, recovered, currentTime: video.currentTime, errors: errors.slice(0, 50), fatal: errors.some(e => e.endsWith(':FATAL')) };
    hls.destroy();
    return state;
  },

  // Arms the quit flush: on flush-request, end the playback session, then acknowledge.
  armFlush(sessionId) {
    window.snacks.shell.onEvent(async event => {
      smoke.events.push(event.type);
      if (event.type !== 'flush-request') return;
      await fetch(`/api/media/v1/playback/sessions/${sessionId}?positionSeconds=42`, { method: 'DELETE', keepalive: true }).catch(() => {});
      await window.snacks.shell.flushDone();
    });
    return true;
  },

  listen() {
    window.snacks.shell.onEvent(event => smoke.events.push(event));
    return true;
  },

  // The app's focus engine, key router and hash router over static views (see focus-fixture.mjs). Exposes
  // window.fx; mounted once per page.
  async focusFixture() {
    const { focusFixture } = await import('/focus-fixture.mjs');
    await focusFixture().ready();
    return true;
  },
};

window.smoke = smoke;
document.getElementById('status').textContent = 'ready';
