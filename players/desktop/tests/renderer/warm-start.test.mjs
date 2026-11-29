// The idle-time warm-up of the first title after launch (player/warm-start.js): one step per idle period, everything it made let go of, a video-only clip, and a play
// that stops it at once — the step in flight included. Driven against fakes of the browser pieces it touches (the idle
// callback, hls.js, <video>, MediaSource, object URLs), each case on a fresh copy of the module (it runs once per page).
import test from 'node:test';
import assert from 'node:assert/strict';

let copies = 0;
const fresh = () => import(new URL(`../../renderer/js/player/warm-start.js?copy=${++copies}`, import.meta.url));
const flush = async (n = 6) => { for (let i = 0; i < n; i += 1) await new Promise((resolve) => setImmediate(resolve)); };
const within = (promise, ms, label) => {
  let timer;
  const late = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error(`${label}: not within ${ms} ms`)), ms); });
  return Promise.race([promise, late]).finally(() => clearTimeout(timer));
};
/** Until `probe()` holds, checked at every turn of the event loop — at most `ms` (then the case fails an assertion: a failing
 *  case never spins, and what it waited for not happening in time is the defect, not an error of the test). */
async function waitFor(probe, ms, label) {
  const end = performance.now() + ms;
  while (!probe()) {
    if (performance.now() > end) assert.fail(`${label}: not within ${ms} ms`);
    await new Promise((resolve) => setImmediate(resolve));
  }
}

/** Fakes for one case: `log` records what the module did, in order. */
function browser(t, { holdAppend = false, holdFrame = false } = {}) {
  const log = [];
  const env = { log, appended: null, source: null, video: null };
  class FakeSourceBuffer extends EventTarget {
    appendBuffer(bytes) {
      env.appended = bytes;
      log.push('append');
      if (!holdAppend) setTimeout(() => this.dispatchEvent(new Event('updateend')), 1);
    }
  }
  class FakeMediaSource extends EventTarget {
    static isTypeSupported(type) { return /^video\/mp4; codecs="avc1\.[0-9a-f]{6}(, mp4a\.40\.2)?"$/.test(type); }
    constructor() { super(); env.source = this; log.push('MediaSource'); }
    addSourceBuffer(type) { log.push(`addSourceBuffer ${type}`); return new FakeSourceBuffer(); }
  }
  class FakeVideo extends EventTarget {
    set src(value) { this.current = value; log.push('src'); setTimeout(() => env.source.dispatchEvent(new Event('sourceopen')), 1); }
    get src() { return this.current ?? ''; }
    removeAttribute(name) { log.push(`removeAttribute ${name}`); if (name === 'src') this.current = null; }
    load() { log.push('load'); }
    pause() { log.push('pause'); }
    play() { log.push('play'); if (!holdFrame) setTimeout(() => this.frame?.(), 1); return Promise.resolve(); }
    requestVideoFrameCallback(fn) { this.frame = fn; }
  }
  const saved = { MediaSource: globalThis.MediaSource, document: globalThis.document, create: URL.createObjectURL, revoke: URL.revokeObjectURL };
  globalThis.MediaSource = FakeMediaSource;
  globalThis.document = { createElement: (tag) => { log.push(`createElement ${tag}`); env.video = new FakeVideo(); return env.video; } };
  URL.createObjectURL = () => { log.push('createObjectURL'); return 'blob:warm-clip'; };
  URL.revokeObjectURL = (url) => log.push(`revokeObjectURL ${url}`);
  t.after(() => {
    globalThis.MediaSource = saved.MediaSource;
    globalThis.document = saved.document;
    URL.createObjectURL = saved.create;
    URL.revokeObjectURL = saved.revoke;
  });
  // hls.js: its import, its instances.
  env.hls = { imports: 0, made: 0, destroyed: 0 };
  env.Hls = class { constructor() { env.hls.made += 1; log.push('new Hls'); } destroy() { env.hls.destroyed += 1; log.push('hls.destroy'); } };
  env.loadHls = () => { env.hls.imports += 1; log.push('loadHls'); return Promise.resolve(env.Hls); };
  // The idle callback, by hand: each step waits for one.
  env.idles = [];
  env.idle = (fn) => { env.idles.push(fn); log.push('idle?'); };
  env.runIdle = async () => { const fn = env.idles.shift(); assert.ok(fn, 'a step waits for an idle period'); fn(); await flush(); };
  return env;
}

test('one step per idle period: nothing of the warm-up runs before its idle callback', async (t) => {
  const env = browser(t);
  const { warmStart, warmStartOutcome } = await fresh();
  const done = warmStart({ loadHls: env.loadHls, idle: env.idle, signal: new AbortController().signal });
  await flush();
  assert.deepEqual([env.hls.imports, env.idles.length], [0, 1], 'waiting for the first idle period: hls.js not even imported');
  await env.runIdle();
  assert.deepEqual([env.hls.imports, env.hls.made, env.idles.length], [1, 0, 1], 'imported; the instance waits for the next idle period');
  await env.runIdle();
  assert.deepEqual([env.hls.made, env.hls.destroyed, env.idles.length], [1, 1, 1], 'one instance made and dropped; the clip waits for the next');
  assert.equal(env.log.includes('createElement video'), false, 'no media work yet');
  await env.runIdle();
  const result = await within(done, 2000, 'the clip played');
  assert.equal(result.hls, true);
  assert.equal(result.media, true);
  assert.ok(Number.isFinite(result.firstFrameMs));
  assert.deepEqual(warmStartOutcome(), result);
});

test('it lets go of everything it made: hls.js\'s instance destroyed, the element\'s source removed and reloaded, the object URL revoked', async (t) => {
  const env = browser(t);
  const { warmStart } = await fresh();
  const done = warmStart({ loadHls: env.loadHls, idle: (fn) => setTimeout(fn, 0), signal: new AbortController().signal });
  const result = await within(done, 2000, 'the warm-up');
  assert.equal(result.media, true);
  assert.equal(env.hls.destroyed, env.hls.made, 'every hls.js instance destroyed (its transmuxer worker with it)');
  const tail = env.log.slice(env.log.indexOf('play'));
  for (const step of ['pause', 'removeAttribute src', 'load', 'revokeObjectURL blob:warm-clip']) assert.ok(tail.includes(step), `released: ${step}`);
  assert.equal(env.video.src, '', 'the element holds no MediaSource');
});

test('the clip is video only — one H.264 SourceBuffer, no audio track — so the warm-up never starts Chromium\'s audio service', async (t) => {
  const env = browser(t);
  const { warmStart } = await fresh();
  await within(warmStart({ loadHls: env.loadHls, idle: (fn) => setTimeout(fn, 0), signal: new AbortController().signal }), 2000, 'the warm-up');
  assert.deepEqual(env.log.filter((line) => line.startsWith('addSourceBuffer')), ['addSourceBuffer video/mp4; codecs="avc1.640028"']);
  const text = Buffer.from(env.appended).toString('latin1');
  assert.equal((text.match(/trak/g) ?? []).length, 1, 'one track');
  assert.ok(text.includes('vide') && text.includes('avc1'), 'an H.264 video track');
  for (const audio of ['soun', 'mp4a', 'smhd']) assert.equal(text.includes(audio), false, `no ${audio} box`);
});

test('a play stops it at once, whatever step is in flight: the idle wait, the hls.js import, the append, the first frame — and the element is let go of at once', async (t) => {
  // (a) Waiting for its first idle period.
  {
    const env = browser(t);
    const { warmStart, warmStartOutcome } = await fresh();
    const stop = new AbortController();
    const done = warmStart({ loadHls: env.loadHls, idle: env.idle, signal: stop.signal });
    await flush();
    stop.abort();
    const result = await within(done, 200, 'stopped in the idle wait');
    assert.equal(result.aborted, true);
    assert.equal(env.hls.imports, 0, 'nothing imported');
    assert.deepEqual(warmStartOutcome(), result, 'the outcome says it was stopped');
  }
  // (b) The hls.js import in flight: not waited for (the player's own load uses it).
  {
    const env = browser(t);
    const { warmStart } = await fresh();
    const stop = new AbortController();
    let resolveImport;
    const done = warmStart({ loadHls: () => { env.hls.imports += 1; return new Promise((resolve) => { resolveImport = resolve; }); }, idle: (fn) => setTimeout(fn, 0), signal: stop.signal });
    while (!env.hls.imports) await flush(1);
    stop.abort();
    const result = await within(done, 200, 'stopped during the import');
    assert.equal(result.aborted, true);
    resolveImport(env.Hls);
    await flush();
    assert.equal(env.hls.made, 0, 'no instance made after the play');
  }
  // (c) Mid-append, and (d) waiting for the clip's first frame: torn down now, not after the 5 s frame timeout.
  for (const hold of ['holdAppend', 'holdFrame']) {
    const env = browser(t, { [hold]: true });
    const { warmStart } = await fresh();
    const stop = new AbortController();
    const done = warmStart({ loadHls: env.loadHls, idle: (fn) => setTimeout(fn, 0), signal: stop.signal });
    const mark = hold === 'holdAppend' ? 'append' : 'play';
    while (!env.log.includes(mark)) await flush(1);
    const at = performance.now();
    stop.abort();
    const result = await within(done, 300, `stopped ${hold === 'holdAppend' ? 'mid-append' : 'before the first frame'}`);
    assert.equal(result.aborted, true);
    assert.ok(performance.now() - at < 300);
    const tail = env.log.slice(env.log.indexOf(mark));
    for (const step of ['removeAttribute src', 'load', 'revokeObjectURL blob:warm-clip']) assert.ok(tail.includes(step), `${hold}: released (${step})`);
    if (hold === 'holdAppend') assert.equal(env.log.includes('play'), false, 'the clip never played');
  }
});

test('a play before the warm-up began: it never starts; and it runs once per page', async (t) => {
  const env = browser(t);
  const { warmStart, stopWarmStart } = await fresh();
  stopWarmStart();
  const result = await within(warmStart({ loadHls: env.loadHls, idle: env.idle }), 200, 'nothing to do');
  assert.equal(result.aborted, true);
  assert.equal(result.stoppedBy, 'play', 'stopped by a play (views/playback.js)');
  assert.deepEqual([env.hls.imports, env.idles.length], [0, 0]);
  const again = await fresh();
  const env2 = browser(t);
  const first = again.warmStart({ loadHls: env2.loadHls, idle: (fn) => setTimeout(fn, 0), signal: new AbortController().signal });
  assert.equal(again.warmStart({ loadHls: env2.loadHls }), first, 'the same run');
  await within(first, 2000, 'the warm-up');
  assert.equal(env2.hls.imports, 1);
});

test('the app\'s own idle gate is a real one: each step waits for requestIdleCallback (a 4 s timeout), not the next task — nothing runs while the page is busy with a key', async (t) => {
  const env = browser(t);
  const asked = [];
  const saved = globalThis.requestIdleCallback;
  globalThis.requestIdleCallback = (fn, options) => { asked.push({ fn, options }); return asked.length; };
  t.after(() => { globalThis.requestIdleCallback = saved; });
  const { warmStart } = await fresh();
  const done = warmStart({ loadHls: env.loadHls, signal: new AbortController().signal }); // no `idle`: main.js's call
  for (let i = 0; i < 3; i += 1) await new Promise((resolve) => setTimeout(resolve, 20)); // tasks go by; no idle period comes
  assert.equal(env.hls.imports, 0, 'nothing before an idle period, however many tasks pass');
  assert.deepEqual(asked.map((a) => a.options), [{ timeout: 4000 }], 'one idle callback asked, with its 4 s timeout');
  asked.shift().fn();
  await flush();
  assert.equal(env.hls.imports, 1, 'the first step in its idle period');
  for (let step = 0; step < 4 && asked.length; step += 1) { asked.shift().fn(); await flush(); }
  await within(done, 2000, 'the warm-up');
});

test('without requestIdleCallback the gate is a 50 ms timer, never the next task', async (t) => {
  const env = browser(t);
  const saved = globalThis.requestIdleCallback;
  delete globalThis.requestIdleCallback;
  t.after(() => { if (saved) globalThis.requestIdleCallback = saved; });
  const { warmStart } = await fresh();
  const started = performance.now();
  const done = warmStart({ loadHls: env.loadHls, signal: new AbortController().signal });
  await new Promise((resolve) => setTimeout(resolve, 0));
  await flush();
  assert.equal(env.hls.imports, 0, 'not at the next task');
  await waitFor(() => env.hls.imports, 3000, 'the first step');
  assert.ok(performance.now() - started >= 45, `after ~50 ms (${Math.round(performance.now() - started)} ms)`);
  await within(done, 3000, 'the warm-up');
});

// ---- The audio path, on intent --------------------------------------------------------------------------------------

test('the audio path is warmed on intent only — nothing without one; an intent waits for an idle period, then a muted element plays the clip WITH its AAC track (one muxed SourceBuffer) to its first frame and lets go of everything; once done, never again for the page', async (t) => {
  const env = browser(t);
  const { warmAudioIntent, warmAudioOutcome } = await fresh();
  await flush();
  assert.equal(env.log.length, 0, 'no intent: nothing at all (an idle Home)');
  const release = warmAudioIntent({ idle: env.idle });
  await flush();
  assert.deepEqual([env.idles.length, env.log.includes('createElement video')], [1, false], 'waiting for an idle period: no element yet (never in the way of the first paint)');
  await env.runIdle();
  await waitFor(() => warmAudioOutcome(), 2000, 'the audio warm-up');
  const outcome = warmAudioOutcome();
  assert.equal(outcome.audio, true);
  assert.ok(Number.isFinite(outcome.firstFrameMs));
  assert.deepEqual(env.log.filter((line) => line.startsWith('addSourceBuffer')), ['addSourceBuffer video/mp4; codecs="avc1.640028, mp4a.40.2"'], 'one SourceBuffer, both tracks');
  const text = Buffer.from(env.appended).toString('latin1');
  assert.equal((text.match(/trak/g) ?? []).length, 2, 'two tracks');
  for (const audio of ['soun', 'mp4a']) assert.ok(text.includes(audio), `an AAC audio track (${audio})`);
  const tail = env.log.slice(env.log.indexOf('play'));
  for (const step of ['pause', 'removeAttribute src', 'load', 'revokeObjectURL blob:warm-clip']) assert.ok(tail.includes(step), `released at once: ${step}`);
  release();
  const before = env.log.length;
  const again = warmAudioIntent({ idle: env.idle });
  await flush();
  assert.equal(env.log.length, before, 'done for the page: a later intent asks nothing');
  again();
});

test('leaving lets go: the last intent\'s release stops a run still waiting for its idle period or mid-decode — its element let go of at once — and the next intent starts it again; another intent still held keeps it running', async (t) => {
  // (a) Released while it waits for its idle period: nothing was made.
  {
    const env = browser(t);
    const { warmAudioIntent, warmAudioOutcome } = await fresh();
    const release = warmAudioIntent({ idle: env.idle });
    await flush();
    release();
    await flush();
    assert.equal(warmAudioOutcome()?.aborted, true);
    assert.equal(env.log.includes('createElement video'), false, 'no element ever made');
    // A new intent starts it again, and it runs.
    const next = warmAudioIntent({ idle: env.idle });
    await flush();
    assert.equal(env.idles.length, 2, 'asked for an idle period again');
    env.idles.shift();
    await env.runIdle();
    await waitFor(() => warmAudioOutcome()?.audio, 2000, 'the second run');
    next();
  }
  // (b) Released mid-decode (waiting for its first frame): torn down at once.
  {
    const env = browser(t, { holdFrame: true });
    const { warmAudioIntent, warmAudioOutcome } = await fresh();
    const detail = warmAudioIntent({ idle: (fn) => setTimeout(fn, 0) });
    const music = warmAudioIntent({ idle: (fn) => setTimeout(fn, 0) });
    await waitFor(() => env.log.includes('play'), 2000, 'the clip playing');
    detail();
    await flush();
    assert.equal(warmAudioOutcome(), null, 'another intent still held: it runs on');
    assert.equal(env.log.includes('removeAttribute src'), false);
    music();
    await waitFor(() => warmAudioOutcome(), 300, 'stopped at once');
    assert.equal(warmAudioOutcome().aborted, true);
    const tail = env.log.slice(env.log.indexOf('play'));
    for (const step of ['removeAttribute src', 'load', 'revokeObjectURL blob:warm-clip']) assert.ok(tail.includes(step), `released: ${step}`);
  }
});

test('a play stops the audio warm-up as it stops the video one, and after a play no intent starts it (the play started the audio service itself)', async (t) => {
  const env = browser(t, { holdFrame: true });
  const { warmAudioIntent, warmAudioOutcome, stopWarmStart } = await fresh();
  const release = warmAudioIntent({ idle: (fn) => setTimeout(fn, 0) });
  await waitFor(() => env.log.includes('play'), 2000, 'the clip playing');
  stopWarmStart();
  await waitFor(() => warmAudioOutcome(), 300, 'stopped by the play');
  assert.equal(warmAudioOutcome().aborted, true);
  release();
  const before = env.log.length;
  const later = warmAudioIntent({ idle: env.idle });
  await flush();
  assert.deepEqual([env.log.length, env.idles.length], [before, 0], 'after a play: nothing');
  later();
});
