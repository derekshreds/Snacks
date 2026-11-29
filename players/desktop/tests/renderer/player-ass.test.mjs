// Styled ASS subtitles: renderer/js/player/ass-renderer.js against a fake JASSUB class and a fake fetch —
// the options JASSUB is built with, the header that decides plain tracks, fonts in the file's order with failures left
// out, aborts and replacement that leave nothing behind, clear() / destroy(), and the vendored files the URLs name.
import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { createAssRenderer } from '../../renderer/js/player/ass-renderer.js';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
// A regression that leaves a load pending fails here at once instead of hanging the run.
const LIMIT = { timeout: 5_000 };
const SID = 'ps_abcdefgh1234';
const BASE = `/api/media/v1/playback/sessions/${SID}`;
const ASS_URL = `${BASE}/subtitles/e3.ass`;
const FONTS_URL = `${BASE}/fonts`;
const SCRIPT = '[Script Info]\nScriptType: v4.00+\n\n[Events]\nDialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,{\\pos(10,10)}Sign\n';

const flush = async (times = 4) => {
  for (let i = 0; i < times; i++) await new Promise((resolve) => setImmediate(resolve));
};
const deferred = () => {
  let resolve;
  let reject;
  const promise = new Promise((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
};
const hang = () => new Promise(() => {});
const abortError = () => new DOMException('aborted', 'AbortError');
const isAbort = (error) => error?.name === 'AbortError';

const script = (styled, init = {}) => new Response(SCRIPT, {
  status: 200,
  headers: { 'Content-Type': 'text/x-ssa; charset=utf-8', ...(styled === undefined ? {} : { 'X-Snacks-Subtitle-Styled': String(styled) }) },
  ...init,
});
const fontBytes = (n) => new Uint8Array([0, 1, 0, 0, n, n, n]);
const font = (n, type = 'font/ttf') => new Response(fontBytes(n), { status: 200, headers: { 'Content-Type': type } });
const fontList = (count) => Response.json({
  fonts: Array.from({ length: count }, (_, i) => ({ name: `f${i}.ttf`, contentType: 'font/ttf', size: 7, url: `${FONTS_URL}/${i}` })),
});
const envelope = (status, extra = {}) => new Response(JSON.stringify({ error: 'x', message: 'x' }), { status, headers: { 'Content-Type': 'application/json', ...extra } });

// ── fakes ───────────────────────────────────────────────────────────────────────────────────
let restoreFetch = null;
test.afterEach(() => {
  restoreFetch?.();
  restoreFetch = null;
});

/** Replaces globalThis.fetch: `handler(url, init)` answers (a Response, a promise of one, or a throw); aborts reject. */
function installFetch(handler) {
  const calls = [];
  const original = globalThis.fetch;
  globalThis.fetch = (url, init = {}) => {
    calls.push({ url, init });
    if (init.signal?.aborted) return Promise.reject(abortError());
    return new Promise((resolve, reject) => {
      init.signal?.addEventListener('abort', () => reject(abortError()), { once: true });
      Promise.resolve().then(() => handler(url, init)).then(resolve, reject);
    });
  };
  restoreFetch = () => { globalThis.fetch = original; };
  return calls;
}

function fakeVideo() {
  return { overlays: [], requestVideoFrameCallback() { return 1; } };
}

/** A JASSUB stand-in: records its options, "inserts" its canvas after the video, and has a worker and ready like JASSUB 2. */
function fakeJassub({ ready } = {}) {
  const instances = [];
  let loads = 0;
  class FakeJassub {
    constructor(opts) {
      this.opts = opts;
      this.destroyed = 0;
      this._worker = {
        terminated: 0,
        listeners: new Map(),
        addEventListener(type, fn) { this.listeners.set(type, fn); },
        removeEventListener(type, fn) { if (this.listeners.get(type) === fn) this.listeners.delete(type); },
        terminate() { this.terminated++; },
        emit(type) { this.listeners.get(type)?.(new Event(type)); },
      };
      this.ready = ready ? ready(this) : Promise.resolve();
      opts.video.overlays.push(this);
      instances.push(this);
    }

    async destroy() {
      this.destroyed++;
      const at = this.opts.video.overlays.indexOf(this);
      if (at >= 0) this.opts.video.overlays.splice(at, 1);
      await this.ready;
    }
  }
  return {
    instances,
    get loads() { return loads; },
    loadJassub: async () => {
      loads++;
      return FakeJassub;
    },
  };
}

const ended = (instance) => instance.destroyed > 0 && instance._worker.terminated > 0;

// ── tests ───────────────────────────────────────────────────────────────────────────────────
test('a styled track: JASSUB gets the video, the script text, the vendored worker and wasm URLs, the fonts in file order and the fallback', LIMIT, async () => {
  const pending = Array.from({ length: 6 }, deferred);
  const calls = installFetch((url) => {
    if (url === ASS_URL) return script(true);
    if (url === FONTS_URL) return fontList(6);
    const n = Number(url.slice(`${FONTS_URL}/`.length));
    return pending[n].promise.then(() => font(n));
  });
  const video = fakeVideo();
  const jassub = fakeJassub();
  const ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  const loading = ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true });
  await flush();
  // Fonts land out of order (4 at a time); JASSUB still gets them in the file's order.
  for (const n of [3, 1, 0, 2]) { pending[n].resolve(); await flush(); }
  for (const n of [5, 4]) { pending[n].resolve(); await flush(); }
  assert.deepEqual(await loading, { active: true, styled: true, fonts: 6 });
  assert.equal(ass.active, true);
  assert.equal(jassub.instances.length, 1);
  const { opts } = jassub.instances[0];
  assert.equal(opts.video, video);
  assert.equal(opts.subContent, SCRIPT, 'the fetched script, not a URL the worker would fetch again');
  assert.equal('subUrl' in opts, false);
  assert.equal('canvas' in opts, false, 'JASSUB makes its own canvas and hands it to its worker (OffscreenCanvas)');
  assert.equal(opts.workerUrl, 'snacks://app/vendor/jassub/worker/worker.js');
  assert.equal(opts.wasmUrl, 'snacks://app/vendor/jassub/wasm/jassub-worker.wasm');
  assert.equal(opts.modernWasmUrl, 'snacks://app/vendor/jassub/wasm/jassub-worker-modern.wasm');
  assert.deepEqual(opts.fonts.map((bytes) => [...bytes]), [0, 1, 2, 3, 4, 5].map((n) => [...fontBytes(n)]));
  assert.ok(opts.fonts.every((bytes) => bytes instanceof Uint8Array));
  assert.deepEqual(opts.availableFonts, { 'liberation sans': 'snacks://app/vendor/jassub/default.woff2' });
  assert.equal(opts.defaultFont, 'liberation sans');
  assert.equal(opts.queryFonts, false, 'no system fonts, never Google Fonts');
  const first = calls[0];
  assert.equal(first.url, ASS_URL);
  assert.equal(first.init.cache, 'no-store');
  assert.equal(first.init.credentials, 'same-origin');
  assert.equal(first.init.headers.Accept, 'text/x-ssa');
  assert.equal(calls.filter((call) => call.url.startsWith(`${FONTS_URL}/`)).length, 6);
});

test('the URLs JASSUB is given name files prepare-assets vendors, and the vendored graph has no polyfill and no bare imports', LIMIT, async () => {
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  const video = fakeVideo();
  const jassub = fakeJassub();
  await createAssRenderer({ video, loadJassub: jassub.loadJassub }).load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true });
  const { opts } = jassub.instances[0];
  for (const url of [opts.workerUrl, opts.wasmUrl, opts.modernWasmUrl, ...Object.values(opts.availableFonts)]) {
    const file = `${ROOT}renderer/${url.slice('snacks://app/'.length)}`;
    assert.ok(existsSync(file), `${url} is vendored`);
  }
  const source = readFileSync(`${ROOT}renderer/js/player/ass-renderer.js`, 'utf8');
  assert.match(source, /import\('\.\.\/\.\.\/vendor\/jassub\/jassub\.js'\)/);
  const main = readFileSync(`${ROOT}renderer/vendor/jassub/jassub.js`, 'utf8');
  assert.doesNotMatch(main, /^import 'rvfc-polyfill'/m, 'rvfc-polyfill (GPL-3.0) is not vendored');
  for (const file of ['jassub.js', 'debug.js', 'worker/worker.js']) {
    const text = readFileSync(`${ROOT}renderer/vendor/jassub/${file}`, 'utf8');
    for (const [, specifier] of text.matchAll(/^\s*import\s[^;'"]*?from\s*['"]([^'"]+)['"]/gm)) assert.match(specifier, /^\.\.?\//, `${file}: ${specifier}`);
  }
});

test('styled undefined: X-Snacks-Subtitle-Styled decides — false starts nothing, true and an absent header render', LIMIT, async () => {
  for (const [header, expected] of [[false, { active: false, styled: false, fonts: 0 }], [true, { active: true, styled: true, fonts: 2 }], [undefined, { active: true, styled: null, fonts: 2 }]]) {
    const calls = installFetch((url) => (url === ASS_URL ? script(header) : url === FONTS_URL ? fontList(2) : font(Number(url.at(-1)))));
    const video = fakeVideo();
    const jassub = fakeJassub();
    const ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
    assert.deepEqual(await ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL }), expected, `header ${header}`);
    assert.equal(ass.active, expected.active);
    assert.equal(jassub.instances.length, expected.active ? 1 : 0);
    if (!expected.active) {
      assert.equal(jassub.loads, 0, 'a plain track never loads JASSUB');
      assert.deepEqual(calls.map((call) => call.url), [ASS_URL], 'nor its fonts');
      assert.equal(video.overlays.length, 0);
    } else {
      assert.equal(calls[1].url, FONTS_URL, 'fonts only once the header says styled');
    }
    restoreFetch();
  }
});

test('styled false: nothing is fetched and JASSUB never starts; the overlay of an earlier load is removed', LIMIT, async () => {
  const calls = installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  const video = fakeVideo();
  const jassub = fakeJassub();
  const ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  await ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true });
  const before = calls.length;
  assert.deepEqual(await ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: false }), { active: false, styled: false, fonts: 0 });
  assert.equal(calls.length, before, 'no request');
  assert.equal(jassub.instances.length, 1);
  assert.ok(ended(jassub.instances[0]));
  assert.equal(video.overlays.length, 0);
  assert.equal(ass.active, false);
});

test('font failures never stop the subtitles: a failed list is no fonts; a 404, a non-font type or a network error is left out, order kept', LIMIT, async () => {
  installFetch((url) => {
    if (url === ASS_URL) return script(true);
    if (url === FONTS_URL) return fontList(7);
    const n = Number(url.at(-1));
    if (n === 1) return envelope(404);
    if (n === 2) return new Response('<html>', { status: 200, headers: { 'Content-Type': 'text/html' } });
    if (n === 3) throw new TypeError('Failed to fetch');
    if (n === 4) return new Response(new Uint8Array(0), { status: 200, headers: { 'Content-Type': 'font/ttf' } });
    if (n === 5) return new Response(fontBytes(5), { status: 404, headers: { 'Content-Type': 'font/ttf' } });
    return font(n, n === 6 ? 'font/woff2' : 'font/ttf');
  });
  const jassub = fakeJassub();
  const ass = createAssRenderer({ video: fakeVideo(), loadJassub: jassub.loadJassub });
  assert.deepEqual(await ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true }), { active: true, styled: true, fonts: 2 });
  assert.deepEqual(jassub.instances[0].opts.fonts.map((bytes) => [...bytes]), [[...fontBytes(0)], [...fontBytes(6)]]);

  for (const answer of [() => envelope(503, { 'Retry-After': '10' }), () => new Response('not json', { status: 200 }), () => { throw new TypeError('offline'); }, () => Response.json({ fonts: 'x' })]) {
    restoreFetch();
    installFetch((url) => (url === ASS_URL ? script(true) : answer()));
    const other = fakeJassub();
    const r = await createAssRenderer({ video: fakeVideo(), loadJassub: other.loadJassub }).load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true });
    assert.deepEqual(r, { active: true, styled: true, fonts: 0 });
    assert.deepEqual(other.instances[0].opts.fonts, []);
  }
  restoreFetch();
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(9)));
  const none = fakeJassub();
  assert.equal((await createAssRenderer({ video: fakeVideo(), loadJassub: none.loadJassub }).load({ assUrl: ASS_URL, styled: true })).fonts, 0, 'no fontsUrl: no list fetched');
});

test('abort: a load aborted while fetching the script, the fonts or starting JASSUB rejects with AbortError and leaves nothing behind', LIMIT, async () => {
  // While the script is fetched.
  installFetch(() => hang());
  let jassub = fakeJassub();
  let video = fakeVideo();
  let ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  let controller = new AbortController();
  let loading = ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true, signal: controller.signal });
  await flush();
  controller.abort();
  await assert.rejects(loading, isAbort);
  assert.equal(jassub.instances.length, 0);
  assert.equal(ass.active, false);
  restoreFetch();

  // While the fonts are fetched (header-decided track): the font requests are aborted too.
  const calls = installFetch((url) => (url === ASS_URL ? script(true) : url === FONTS_URL ? fontList(2) : hang()));
  jassub = fakeJassub();
  ass = createAssRenderer({ video: fakeVideo(), loadJassub: jassub.loadJassub });
  controller = new AbortController();
  loading = ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, signal: controller.signal });
  await flush();
  assert.equal(calls.filter((call) => call.url.startsWith(`${FONTS_URL}/`)).length, 2);
  controller.abort();
  await assert.rejects(loading, isAbort);
  assert.equal(jassub.instances.length, 0);
  assert.ok(calls.every((call) => call.init.signal.aborted));
  restoreFetch();

  // While JASSUB starts (its worker compiling libass): the canvas goes and the worker is terminated.
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  jassub = fakeJassub({ ready: () => hang() });
  video = fakeVideo();
  ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  controller = new AbortController();
  loading = ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true, signal: controller.signal });
  await flush();
  assert.equal(video.overlays.length, 1, 'constructed');
  controller.abort();
  await assert.rejects(loading, isAbort);
  assert.ok(ended(jassub.instances[0]), 'destroyed and its worker terminated');
  assert.equal(video.overlays.length, 0);
  assert.equal(ass.active, false);
  restoreFetch();

  // Already aborted: nothing starts.
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  jassub = fakeJassub();
  await assert.rejects(createAssRenderer({ video: fakeVideo(), loadJassub: jassub.loadJassub }).load({ assUrl: ASS_URL, styled: true, signal: AbortSignal.abort() }), isAbort);
  assert.equal(jassub.instances.length, 0);
});

test('a second load replaces the first: an active overlay is ended, a load still starting rejects with AbortError', LIMIT, async () => {
  installFetch((url) => (url === ASS_URL || url === `${BASE}/subtitles/e4.ass` ? script(true) : fontList(0)));
  const video = fakeVideo();
  let ready = 0;
  const gates = [deferred(), deferred(), deferred()];
  const jassub = fakeJassub({ ready: () => gates[ready++].promise });
  const ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  const one = ass.load({ assUrl: ASS_URL, styled: true });
  await flush();
  gates[0].resolve();
  assert.equal((await one).active, true);
  const two = ass.load({ assUrl: `${BASE}/subtitles/e4.ass`, styled: true });
  assert.ok(ended(jassub.instances[0]), 'the first overlay is ended at once');
  await flush();
  const three = ass.load({ assUrl: ASS_URL, styled: true });
  await assert.rejects(two, isAbort, 'the second, still starting, is replaced');
  assert.ok(ended(jassub.instances[1]));
  await flush();
  gates[2].resolve();
  assert.deepEqual(await three, { active: true, styled: true, fonts: 0 });
  assert.deepEqual(video.overlays, [jassub.instances[2]], 'one overlay: the last');
  assert.equal(ass.active, true);
});

test('clear() removes the overlay and ends the worker (a later load works); destroy() does too and refuses later loads', LIMIT, async () => {
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  const video = fakeVideo();
  const jassub = fakeJassub();
  const ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  await ass.load({ assUrl: ASS_URL, styled: true });
  ass.clear();
  assert.equal(ass.active, false);
  assert.ok(ended(jassub.instances[0]));
  assert.equal(video.overlays.length, 0);
  ass.clear(); // idempotent
  assert.equal(jassub.instances[0].destroyed, 1);
  assert.equal((await ass.load({ assUrl: ASS_URL, styled: true })).active, true);
  ass.destroy();
  assert.ok(ended(jassub.instances[1]));
  assert.equal(video.overlays.length, 0);
  assert.equal(ass.active, false);
  await assert.rejects(ass.load({ assUrl: ASS_URL, styled: true }), /destroyed/);
  assert.equal(jassub.instances.length, 2);

  // clear() during a load: it rejects with AbortError and nothing is left.
  restoreFetch();
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  const slow = fakeJassub({ ready: () => hang() });
  const other = createAssRenderer({ video, loadJassub: slow.loadJassub });
  const loading = other.load({ assUrl: ASS_URL, styled: true });
  await flush();
  other.clear();
  await assert.rejects(loading, isAbort);
  assert.ok(ended(slow.instances[0]));
  assert.equal(video.overlays.length, 0);
});

test('failures reject so the caller shows the WebVTT: HTTP errors with status and Retry-After, a worker that cannot start, no frame callbacks', LIMIT, async () => {
  // 503 while extracting (Retry-After), 404 for good (none); fonts fetched alongside are aborted.
  const calls = installFetch((url) => (url === ASS_URL ? envelope(503, { 'Retry-After': '10' }) : url === FONTS_URL ? fontList(1) : hang()));
  let jassub = fakeJassub();
  let ass = createAssRenderer({ video: fakeVideo(), loadJassub: jassub.loadJassub });
  await assert.rejects(ass.load({ assUrl: ASS_URL, fontsUrl: FONTS_URL, styled: true }), (error) => error.status === 503 && error.retryAfterSeconds === 10);
  assert.equal(jassub.instances.length, 0);
  await flush();
  assert.ok(calls.filter((call) => call.url !== ASS_URL).every((call) => call.init.signal.aborted), 'nothing left downloading');
  restoreFetch();
  installFetch(() => envelope(404));
  await assert.rejects(ass.load({ assUrl: ASS_URL }), (error) => error.status === 404 && error.retryAfterSeconds === null);
  assert.equal(ass.active, false);
  restoreFetch();

  // The worker fails to start (WebAssembly refused, module missing): rejected, canvas removed, worker ended.
  installFetch((url) => (url === ASS_URL ? script(true) : fontList(0)));
  jassub = fakeJassub({ ready: () => Promise.reject(new Error('CompileError: wasm refused')) });
  const video = fakeVideo();
  ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  await assert.rejects(ass.load({ assUrl: ASS_URL, styled: true }), /wasm refused/);
  assert.ok(ended(jassub.instances[0]));
  assert.equal(video.overlays.length, 0);
  assert.equal(ass.active, false);
  jassub = fakeJassub({ ready: () => hang() });
  ass = createAssRenderer({ video, loadJassub: jassub.loadJassub });
  const loading = ass.load({ assUrl: ASS_URL, styled: true });
  await flush();
  jassub.instances[0]._worker.emit('error');
  await assert.rejects(loading, /could not start/);
  assert.ok(ended(jassub.instances[0]));
  assert.equal(video.overlays.length, 0);

  // The vendored build has no requestVideoFrameCallback polyfill: without it nothing is fetched or started.
  restoreFetch();
  const none = installFetch(() => script(true));
  jassub = fakeJassub();
  await assert.rejects(createAssRenderer({ video: {}, loadJassub: jassub.loadJassub }).load({ assUrl: ASS_URL, styled: true }), /requestVideoFrameCallback/);
  assert.equal(none.length, 0);
  assert.equal(jassub.instances.length, 0);
  // A URL that is not an API path is refused before any request.
  restoreFetch();
  const hostile = installFetch(() => script(true));
  await assert.rejects(createAssRenderer({ video: fakeVideo(), loadJassub: jassub.loadJassub }).load({ assUrl: 'https://evil.test/x.ass', styled: true }), TypeError);
  assert.equal(hostile.length, 0);
});
