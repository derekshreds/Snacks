// Home's stage in real Electron against the in-process fake of the media API (the stage is frozen — no fetch, decode or
// swap — while the window is hidden, blurred, or the player is open). A Continue title with
// a trickplay reference and a resume frame is on the stage with its "Previously" strip; another device moves it on.
//   Blurred: the picture and the strip stay as they are, and the stage fetches nothing of the new stop (the rail's Continue
//   tile, not part of the stage, repaints its own art) · focused again: the
//   picture and the strip are the new stop's, swapped in one frame each — no crossfade, no fade, the strip's opacity never
//   dips (neither a blink nor a crossfade at focus) · focused, another device's write swaps the strip's frames in
//   place: it never fades (the blink at each save, PiP with the main window focused) · a relayout keeps "Previously": a
//   resize (focused, or blurred and then focused), the dock in and out, TV mode on and off — the strip stays on screen, or
//   comes back, at the new geometry with no frame without it and no fade (otherwise a relayout hides it until the
//   next title).
// The fake's /home (setHome), its artwork and trickplay routes; blur and focus are the window's own events, as a second
// monitor's click away and back fire them; the window's size is the shell's (BrowserWindow.setContentSize); the dock's
// height and TV mode are the two signals Home's relayout reads (html's --dock-h, which the mini player writes, and
// data-tv, which main.js writes from the prefs). Needs ffmpeg (the fake's media).
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import crypto from 'node:crypto';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const API = '/api/media/v1/';
const hex = () => crypto.randomBytes(32).toString('hex');
const FRAME_A = `${API}artwork/${hex()}`;
const FRAME_B = `${API}artwork/${hex()}`;
const FRAME_C = `${API}artwork/${hex()}`;
const SHEET = `${API}trickplay/${hex()}.jpg`;
const iso = (ms) => new Date(ms).toISOString();

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let page;
let launched;

/** The Continue card of title 120, as /home lists it: a trickplay reference (100 tiles of 10 s on one sheet). */
function card(state) {
  const { versions: _v, media: _m, cast: _c, crew: _cr, trailers: _t, related: _r, chapters: _ch, ...summary } = api.items.get(120);
  return {
    ...summary,
    userState: state,
    trickplay: { intervalSeconds: 10, tileWidth: 320, tileHeight: 180, columns: 10, rows: 10, sheets: [SHEET], timeOffsetSeconds: 0 },
  };
}

before(async () => {
  if (skip) return;
  await api.start();
  api.writeState(120, { positionSeconds: 300, completed: false, lastPlayedAt: iso(Date.now() - 3_600_000), resumeFrame: FRAME_A });
  api.setHome(() => ({ featured: [], rows: [{ id: 'continue', title: 'Continue Watching', kind: 'continue', items: [card(api.stateOf(120))] }], viewer: 1 }));
  // Device scale 1: the 1920 px resume frame fills this stage, so it is the stage's picture (at 2× a 1280 px stage shows
  // the title's own picture instead: home-model.js pickupPicture, STAGE_MIN_FILL), and the strip has its room.
  launched = await openApp(api, { size: { width: 1280, height: 720 }, deviceScaleFactor: 1 });
  app = launched;
  page = app.page;
  // Home is entered again once the window has its size: a window that settles its size after Home landed relayouts the
  // stage, and the relayout hides "Previously" until the next title (a known gap; under load the hidden test
  // window can take seconds to settle).
  await until(() => page.evaluate(() => innerWidth === 1280 && innerHeight === 720), { timeout: 20_000, label: 'the window at its size' });
  await sleep(1500);
  await page.evaluate(() => { location.hash = '#/settings'; });
  await page.waitForFunction(() => location.hash.startsWith('#/settings') && Boolean(document.querySelector('#view .settings-nav')), null, { timeout: 20_000 });
  await page.evaluate(() => { location.hash = '#/home'; });
  await page.waitForFunction(() => location.hash.startsWith('#/home') && Boolean(document.querySelector('[data-home="stage"]')), null, { timeout: 20_000 });
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

/** The stage as the viewer sees it: the front picture's URL, the strip's stop and every running opacity animation. */
const look = () => page.evaluate(() => {
  const layers = [...document.querySelectorAll('[data-home="stage"] .stage-art .stage-layer')];
  const front = layers.find((layer) => getComputedStyle(layer).opacity === '1');
  const strip = document.querySelector('.stage-filmstrip');
  const opacityAnimations = (element) => (element?.getAnimations?.() ?? []).filter((a) => a.playState === 'running' && a.effect?.getKeyframes?.().some((k) => 'opacity' in k)).length;
  return {
    front: front?.querySelector('img')?.getAttribute('src') ?? null,
    layers: layers.map((layer) => getComputedStyle(layer).opacity),
    stripShown: Boolean(strip && !strip.hidden),
    stop: strip?.querySelector('[data-stop] .stage-filmstrip-time')?.textContent ?? null,
    stripOpacity: strip ? getComputedStyle(strip).opacity : null,
    animations: opacityAnimations(strip) + layers.reduce((n, layer) => n + opacityAnimations(layer), 0),
  };
});

/** Requests for `path` at the size `query` asks (the stage's own; the rail's Continue tile shows the frame too, at its size). */
const requestsFor = (path, query) => api.requests.filter((row) => row.path === path && row.query === query).length;

test('a blurred window\'s stage stays as it is and fetches nothing of a change; on focus the picture and the strip are current at once, with no fade', { skip, timeout: 60_000 }, async () => {
  // The landing title settles: its resume frame on the stage and its strip ending at 5:00.
  let seen = null;
  const shown = await until(async () => { const s = (seen = await look()); return s.stripShown && s.stop === '5:00' && s.front?.includes(FRAME_A.slice(-64)) ? s : null; }, { timeout: 20_000, label: 'the stage with frame A and the strip at 5:00' })
    .catch((error) => { throw new Error(`${error.message}; last ${JSON.stringify(seen)}`); });
  assert.ok(shown.front, 'shown');
  await until(async () => (await look()).animations === 0, { timeout: 5000, label: 'the landing\'s fades done' });
  await sleep(500);
  // The window loses focus (a click on another monitor), and another device plays the title on to 10:00 (a new frame).
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  const stageSize = new URL(shown.front, 'http://stage').search; // the stage's picture size (?w=…)
  const before = requestsFor(FRAME_B, stageSize);
  api.writeState(120, { positionSeconds: 600, completed: false, lastPlayedAt: iso(Date.now()), resumeFrame: FRAME_B });
  await until(() => page.evaluate(() => import('/js/core/store.js').then((m) => m.userState.get(120)?.positionSeconds === 600)), { timeout: 5000, label: 'the change in the app' });
  await sleep(1500);
  const blurred = await look();
  assert.equal(blurred.stop, '5:00', 'the strip is not rebuilt while blurred');
  assert.ok(blurred.front?.includes(FRAME_A.slice(-64)), 'nor the picture swapped');
  assert.equal(requestsFor(FRAME_B, stageSize), before, 'the stage does not fetch the new frame while blurred');
  assert.equal(blurred.animations, 0);
  // Focus: sample every frame until both are the new stop's.
  await page.evaluate(() => {
    const samples = [];
    globalThis.__stageSamples = samples;
    const t0 = performance.now();
    const strip = document.querySelector('.stage-filmstrip');
    const layers = [...document.querySelectorAll('[data-home="stage"] .stage-art .stage-layer')];
    const tick = () => {
      const anim = (el) => (el.getAnimations?.() ?? []).filter((a) => a.playState === 'running' && a.effect?.getKeyframes?.().some((k) => 'opacity' in k)).length;
      samples.push({ t: Math.round(performance.now() - t0), strip: getComputedStyle(strip).opacity, layers: layers.map((l) => getComputedStyle(l).opacity), anim: anim(strip) + layers.reduce((n, l) => n + anim(l), 0), stop: strip.querySelector('[data-stop] .stage-filmstrip-time')?.textContent ?? null });
      if (performance.now() - t0 < 4000) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
    window.dispatchEvent(new Event('focus'));
  });
  const current = await until(async () => { const s = await look(); return s.stop === '10:00' && s.front?.includes(FRAME_B.slice(-64)) ? s : null; }, { timeout: 8000, label: 'the strip at 10:00 and frame B on the stage' });
  await sleep(600);
  const samples = await page.evaluate(() => globalThis.__stageSamples);
  assert.ok(samples.length > 10, `sampled (${samples.length} frames)`);
  assert.deepEqual(samples.filter((s) => s.anim > 0).map((s) => s.t), [], 'no fade or crossfade runs after focus');
  assert.ok(samples.every((s) => s.strip === '1'), `the strip never dips (${[...new Set(samples.map((s) => s.strip))]})`);
  const between = samples.filter((s) => s.layers.some((o) => o !== '0' && o !== '1'));
  assert.deepEqual(between.map((s) => s.layers), [], 'the picture swaps in one frame: no layer is ever half-faded');
  assert.equal(current.animations, 0);
  assert.equal(requestsFor(FRAME_B, stageSize) > before, true, 'fetched once focused');
});

/** The strip as the viewer sees it, per frame: shown, opacity, running opacity animations, its stop, its frames' width,
 *  its bottom, and whether its frames are the ones marked (markFrames: not rebuilt since). Installed in the page once (the
 *  app's CSP allows no eval there). */
const installLook = () => page.evaluate(() => {
  globalThis.__stripLook ??= () => {
    const strip = document.querySelector('.stage-filmstrip');
    const anim = (strip?.getAnimations?.() ?? []).filter((a) => a.playState === 'running' && a.effect?.getKeyframes?.().some((k) => 'opacity' in k)).length;
    const picture = strip?.querySelector('.stage-filmstrip-picture');
    return {
      shown: Boolean(strip && !strip.hidden), opacity: strip ? getComputedStyle(strip).opacity : null, anim,
      stop: strip?.querySelector('[data-stop] .stage-filmstrip-time')?.textContent ?? null,
      frameW: picture?.style.getPropertyValue('--frame-w') ?? null, bottom: strip?.style.getPropertyValue('--strip-bottom') ?? null,
      marked: Boolean(strip?.querySelector('.stage-filmstrip-frames')?.firstElementChild?.__marked),
    };
  };
});
const stripLook = async () => {
  await installLook();
  return page.evaluate(() => globalThis.__stripLook());
};
/** Samples the strip every frame for `ms` (from now): read back with stripSamples(). */
const sampleStrip = async (ms) => {
  await installLook();
  await page.evaluate((span) => {
    const samples = [];
    globalThis.__stripSamples = samples;
    const t0 = performance.now();
    const tick = () => {
      samples.push({ t: Math.round(performance.now() - t0), ...globalThis.__stripLook() });
      if (performance.now() - t0 < span) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  }, ms);
  // Running before the test acts: the change lands inside the sampled frames.
  await until(() => page.evaluate(() => (globalThis.__stripSamples?.length ?? 0) >= 2), { timeout: 3000, interval: 20, label: 'the strip sampled' });
};
const stripSamples = () => page.evaluate(() => globalThis.__stripSamples ?? []);
/** Marks the strip's current frames (a rebuild replaces them). */
const markFrames = () => page.evaluate(() => {
  const first = document.querySelector('.stage-filmstrip .stage-filmstrip-frames')?.firstElementChild;
  if (first) first.__marked = true;
  return Boolean(first);
});
/** The strip's frame width at a window size, by Home's own geometry. */
const frameWidthAt = (width, height, dockH = 0) => page.evaluate(({ w, h, d }) => import('/js/views/home-geometry.js')
  .then((m) => `${m.homeGeometry({ width: w, height: h, tv: false, dockH: d }).filmstrip.w}px`), { w: width, h: height, d: dockH });
const resizeTo = async (width, height) => {
  await launched.setSize(width, height);
  await until(() => page.evaluate(({ w, h }) => innerWidth === w && innerHeight === h, { w: width, h: height }), { timeout: 10_000, label: `the window at ${width}×${height}` });
};
/** Every sample from `from` ms on: shown, at opacity 1, with no opacity animation (no frame without the strip, no fade). */
const steady = (samples, label) => {
  assert.ok(samples.length > 5, `${label}: sampled (${samples.length} frames)`);
  assert.deepEqual(samples.filter((x) => !x.shown).map((x) => x.t), [], `${label}: no frame without the strip`);
  assert.deepEqual(samples.filter((x) => x.opacity !== '1').map((x) => [x.t, x.opacity]), [], `${label}: opacity 1 in every frame`);
  assert.deepEqual(samples.filter((x) => x.anim > 0).map((x) => x.t), [], `${label}: no fade`);
};

test('focused: another device\'s write swaps the strip\'s frames in place — it never fades or blinks (no blink at each save)', { skip, timeout: 30_000 }, async () => {
  await until(async () => { const s = await stripLook(); return s.shown && s.stop === '10:00' && s.anim === 0; }, { timeout: 8000, label: 'the strip at 10:00, settled' });
  await sampleStrip(2500);
  api.writeState(120, { positionSeconds: 900, completed: false, lastPlayedAt: iso(Date.now()), resumeFrame: FRAME_C });
  await until(async () => (await stripLook()).stop === '15:00', { timeout: 6000, label: 'the strip at 15:00' });
  await sleep(500);
  steady(await stripSamples(), 'the in-place swap');
  assert.ok((await stripSamples()).some((x) => x.stop === '10:00'), 'sampled before the swap too');
});

test('a resize keeps "Previously": focused, it is shown at the new geometry with no frame without it; blurred, it stays as it is and is shown at the new geometry in one frame at focus', { skip, timeout: 40_000 }, async () => {
  const narrow = await frameWidthAt(1280, 720);
  const wide = await frameWidthAt(1440, 810);
  assert.notEqual(narrow, wide, `the two sizes have different frames (${narrow}, ${wide}): the case means something`);
  assert.equal((await stripLook()).frameW, narrow);
  // Focused: wider.
  await sampleStrip(2500);
  await resizeTo(1440, 810);
  await until(async () => (await stripLook()).frameW === wide, { timeout: 6000, label: `the strip's frames at ${wide}` });
  await sleep(400);
  steady(await stripSamples(), 'the focused resize');
  assert.equal((await stripLook()).stop, '15:00');
  // Blurred: back to the first size. Nothing is rebuilt while blurred: the strip stays (its frames the old ones).
  await page.evaluate(() => window.dispatchEvent(new Event('blur')));
  assert.equal(await markFrames(), true);
  await resizeTo(1280, 720);
  await sleep(800);
  const blurred = await stripLook();
  assert.equal(blurred.shown, true, 'blurred: the strip stays on screen');
  assert.equal(blurred.marked, true, 'blurred: its frames are not rebuilt');
  // Focus: the strip at the new geometry at once, never hidden, never faded.
  await sampleStrip(2000);
  await page.evaluate(() => window.dispatchEvent(new Event('focus')));
  await until(async () => { const s = await stripLook(); return s.frameW === narrow && !s.marked; }, { timeout: 6000, label: `the strip rebuilt at ${narrow} after focus` });
  await sleep(400);
  steady(await stripSamples(), 'the thaw after a blurred resize');
});

test('the dock in and out and TV mode on and off keep "Previously" at Home\'s geometry, with no fade', { skip, timeout: 40_000 }, async () => {
  const root = (fn, arg) => page.evaluate(fn, arg);
  await until(async () => { const s = await stripLook(); return s.shown && s.anim === 0; }, { timeout: 6000, label: 'the strip shown' });
  const bottom = (await stripLook()).bottom;
  // The dock comes (music starts: the mini player writes --dock-h), then goes.
  await markFrames();
  await sampleStrip(2000);
  await root(() => document.documentElement.style.setProperty('--dock-h', '89px'));
  await until(async () => { const s = await stripLook(); return s.bottom !== bottom && !s.marked; }, { timeout: 6000, label: 'the strip at the dock\'s geometry' });
  await sleep(300);
  steady(await stripSamples(), 'the dock in');
  await markFrames();
  await sampleStrip(2000);
  await root(() => document.documentElement.style.setProperty('--dock-h', '0px'));
  await until(async () => { const s = await stripLook(); return s.bottom === bottom && !s.marked; }, { timeout: 6000, label: 'the strip back at its geometry' });
  await sleep(300);
  steady(await stripSamples(), 'the dock out');
  // TV mode on: no strip (a pointer shortcut the remote can't reach); off again: it comes back at once, without a fade.
  await root(() => document.documentElement.toggleAttribute('data-tv', true));
  await until(async () => !(await stripLook()).shown, { timeout: 6000, label: 'no strip in TV mode' });
  await sampleStrip(2000);
  await root(() => document.documentElement.toggleAttribute('data-tv', false));
  await until(async () => (await stripLook()).shown, { timeout: 6000, label: 'the strip back after TV mode' });
  await sleep(400);
  const samples = (await stripSamples()).filter((x) => x.shown);
  assert.ok(samples.length > 5, `sampled the strip back (${samples.length} frames)`);
  assert.deepEqual(samples.filter((x) => x.opacity !== '1').map((x) => [x.t, x.opacity]), [], 'back from TV mode: opacity 1 from its first frame');
  assert.deepEqual(samples.filter((x) => x.anim > 0).map((x) => x.t), [], 'back from TV mode: no fade-in');
  assert.equal((await stripLook()).stop, '15:00');
});

test('a resume frame is never kept (the server answers it private, no-store): every load of the stage\'s frame goes to the server — the shell\'s cache keeps nothing of it — while ordinary artwork is a cache hit (the decoded pictures the stage keeps for Back are forgotten at a profile switch, stage.js)', { skip, timeout: 40_000 }, async () => {
  const front = await until(async () => (await look()).front, { timeout: 10_000, label: 'the stage\'s picture' });
  const url = new URL(front, 'snacks://app/');
  assert.ok([FRAME_A, FRAME_B, FRAME_C].includes(url.pathname), `the stage shows a resume frame (the precondition): ${url.pathname}`);
  const load = (path) => page.evaluate((p) => fetch(p).then(async (r) => ({ status: r.status, cache: r.headers.get('cache-control'), bytes: (await r.arrayBuffer()).byteLength })), path);
  const frameRows = () => api.rows('frame').filter((row) => `${API}${row.path}` === url.pathname).length;
  const before = frameRows();
  const first = await load(`${url.pathname}${url.search}`);
  assert.deepEqual({ status: first.status, cache: first.cache }, { status: 200, cache: 'private, no-store' }, 'the shell passes the server\'s word');
  await load(`${url.pathname}${url.search}`);
  assert.equal(frameRows(), before + 2, 'both loads went to the server');
  // A poster (content-addressed, immutable): the second load is the shell's cache.
  const poster = `${API}artwork/${'d'.repeat(64)}?w=342`;
  const asked = () => api.rows('artwork').filter((row) => row.path === `artwork/${'d'.repeat(64)}`).length;
  await load(poster);
  await load(poster);
  assert.equal(asked(), 1, 'immutable artwork: asked once');
});

test('the first title after a launch is warmed in idle time: hls.js loaded and one instance made, a 64×36 clip decoded to its first frame through MediaSource — before any Play', { skip, timeout: 40_000 }, async () => {
  const outcome = await until(() => page.evaluate(() => import('/js/player/warm-start.js').then((m) => m.warmStartOutcome())), { timeout: 30_000, label: 'the warm-up done in idle time after boot' });
  assert.equal(outcome.hls, true, 'hls.js imported and constructed once');
  assert.equal(outcome.media, true, 'the media pipeline ran to a first frame');
  assert.ok(Number.isFinite(outcome.firstFrameMs), `its first frame (${outcome.firstFrameMs} ms)`);
  assert.equal(await page.evaluate(() => typeof globalThis.Hls), 'function');
  // Its clip is video only: Chromium's audio service is never started for it. (Nothing in this file plays sound before
  // this case.) A started service shows within a moment of the clip's first frame and then stays
  // for as long as the app runs (30–33 MB measured): looked for over 1.5 s after the warm-up ended.
  const services = async () => (await launched.app.evaluate(({ app: electronApp }) => electronApp.getAppMetrics().map((m) => m.serviceName ?? m.name ?? ''))).filter((name) => /audio/i.test(name));
  const seen = new Set();
  const until15 = Date.now() + 1500;
  while (Date.now() < until15) {
    for (const name of await services()) seen.add(name);
    await sleep(250);
  }
  assert.deepEqual([...seen], [], 'no audio service started by the warm-up');
});

test('a play stops the warm-up at once — from the moment Play is pressed (views/playback.js), before the player module loads; the player\'s own entry stops it too', { skip, timeout: 90_000 }, async () => {
  // Each try is a fresh page (a reload: the warm-up is scheduled again 1.5 s after boot) on which the play starts at once.
  // A play only stops a warm-up that has not finished — checked in the same task as the play, so it is either not started
  // or suspended at one of its steps, both of which the stop ends; a page whose warm-up already finished (a slow evaluate)
  // is tried again, never judged.
  const tryEntry = async (entry) => {
    for (let attempt = 0; attempt < 5; attempt += 1) {
      await page.reload();
      await page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 60_000 });
      const started = await page.evaluate(async (which) => {
        const warm = await import('/js/player/warm-start.js');
        const module = which === 'playback' ? await import('/js/views/playback.js') : await import('/js/player/index.js');
        if (warm.warmStartOutcome() !== null) return false; // finished already: not this page
        void module.play({ itemId: 103, startPositionSeconds: 0 });
        return true;
      }, entry);
      if (!started) continue;
      const outcome = await until(() => page.evaluate(() => import('/js/player/warm-start.js').then((m) => m.warmStartOutcome())), { timeout: 30_000, label: 'the warm-up over' });
      await page.evaluate(() => import('/js/player/index.js').then((m) => m.close())).catch(() => {});
      return outcome;
    }
    throw new Error(`the warm-up finished before the play on 5 fresh pages (${entry})`);
  };
  const viaPlay = await tryEntry('playback');
  assert.equal(viaPlay.aborted, true, `stopped (${JSON.stringify(viaPlay)})`);
  assert.equal(viaPlay.stoppedBy, 'play', 'by the play itself, before the player module loaded');
  assert.equal(viaPlay.media, false, 'its clip never played to the end');
  const viaPlayer = await tryEntry('player');
  assert.equal(viaPlayer.aborted, true, `stopped (${JSON.stringify(viaPlayer)})`);
  assert.equal(viaPlayer.stoppedBy, 'player');
  assert.equal(viaPlayer.media, false);
});

test('every play stops the warm-up at the press: a card\'s, a menu\'s or Continue\'s Play (views/playback.js playItem) while a show\'s episode is still being resolved, a music play (playMusic), and the music module\'s own entries — playTracks (album and artist pages) and playItem (an album card\'s Play, the music menus, an artist\'s Shuffle) before its tracks resolve — not when the player module loads', { skip, timeout: 150_000 }, async () => {
  // As the case above: each try a fresh page on which the warm-up has not finished when Play is pressed. The show's item read
  // is held 6 s (the episode cannot be resolved before then; the fake models no music, so its album read is held too and then
  // answers 404, which the app says): the warm-up must be over — stopped by the press — while that read is still out. A
  // warm-up not over within 4.5 s of the press, or over without `aborted`, was not stopped by it: an assertion says so.
  const tryEntry = async (entry) => {
    for (let attempt = 0; attempt < 5; attempt += 1) {
      await page.reload();
      await page.waitForFunction(() => location.hash.startsWith('#/home'), null, { timeout: 60_000 });
      const reads = api.rows('item').length;
      api.delays.item = 6000;
      try {
        const pressed = await page.evaluate(async (which) => {
          const warm = await import('/js/player/warm-start.js');
          const playback = await import('/js/views/playback.js');
          if (warm.warmStartOutcome() !== null) return false; // finished already: not this page
          if (which === 'item') void playback.playItem({ id: 200, type: 'show', title: 'Wiring Show' });
          else if (which === 'music') void playback.playMusic({ id: 990_001, type: 'album', title: 'An album' });
          // An album card's Play (components/album-card.js) and the music menus call the music module's playItem directly:
          // not through playMusic, which stops the warm-up itself first.
          else if (which === 'album') void import('/js/music/player.js').then((m) => m.playItem({ id: 990_001, type: 'album', title: 'An album' }, { shuffle: false }));
          else void import('/js/music/player.js').then((m) => m.playTracks([{ id: 990_002, type: 'track', title: 'A track' }]));
          return true;
        }, entry);
        if (!pressed) continue;
        // Not over within 4.5 s of the press (null): not stopped by it — judged by the assertions below, not a timeout.
        const outcome = await until(() => page.evaluate(() => import('/js/player/warm-start.js').then((m) => m.warmStartOutcome())), { timeout: 4500, interval: 50, label: `the warm-up over (${entry})` }).catch(() => null);
        const held = api.rows('item').slice(reads);
        if (outcome && entry !== 'tracks') assert.ok(held.length >= 1 && held.every((row) => !row.answeredAt), `${entry}: the item read still out when the warm-up was over (the precondition)`);
        return outcome;
      } finally {
        api.delays.item = 0;
        await page.evaluate(() => import('/js/player/index.js').then((m) => m.close())).catch(() => {});
      }
    }
    throw new Error(`the warm-up finished before the press on 5 fresh pages (${entry})`);
  };
  const viaItem = await tryEntry('item');
  assert.equal(viaItem?.aborted, true, `playItem: stopped (${JSON.stringify(viaItem)})`);
  assert.equal(viaItem.stoppedBy, 'play', 'by the press, before the episode was resolved');
  assert.equal(viaItem.media, false);
  const viaMusic = await tryEntry('music');
  assert.equal(viaMusic?.aborted, true, `playMusic: stopped (${JSON.stringify(viaMusic)})`);
  assert.equal(viaMusic.stoppedBy, 'play');
  assert.equal(viaMusic.media, false);
  // The music module's own entries (album / artist pages, track lists, album cards and the music menus call them
  // directly): they stop the warm-up too — playItem at once, while the album it resolves is still being read.
  const viaAlbum = await tryEntry('album');
  assert.equal(viaAlbum?.aborted, true, `music/player.js playItem: stopped (${JSON.stringify(viaAlbum)})`);
  assert.equal(viaAlbum.stoppedBy, 'music', 'by the music module\'s own entry, before the album was resolved');
  assert.equal(viaAlbum.media, false);
  const viaTracks = await tryEntry('tracks');
  assert.equal(viaTracks?.aborted, true, `music/player.js playTracks: stopped (${JSON.stringify(viaTracks)})`);
  assert.equal(viaTracks.stoppedBy, 'music');
  assert.equal(viaTracks.media, false);
});

test('the audio path is warmed on intent: nothing on an idle Home; Play / Resume RESTING focused on the stage warms it in an idle moment — a pass through does not — and the audio service is up for the first play; opening Detail warms it too', { skip, timeout: 120_000 }, async () => {
  const outcome = () => page.evaluate(() => import('/js/player/warm-start.js').then((m) => m.warmAudioOutcome()));
  const services = async () => (await launched.app.evaluate(({ app: electronApp }) => electronApp.getAppMetrics().map((m) => m.serviceName ?? m.name ?? ''))).filter((name) => /audio/i.test(name));
  // A fresh page each time (the audio warm-up runs once per page).
  const fresh = async () => {
    await page.reload();
    await page.waitForFunction(() => location.hash.startsWith('#/home') && document.querySelector('[data-home="stage"] [data-focus-key="home:play"]'), null, { timeout: 60_000 });
  };
  // The stage's actions show at a window with room for them (at 1280×720 the panel leaves its lower slots out:
  // `data-no-lower`), and are reached as a viewer reaches them: Up from the first row.
  await resizeTo(1920, 1080);
  const focused = () => page.evaluate(() => document.activeElement?.dataset?.focusKey ?? null);
  // A pass through Play (Up, then on to Details within a moment): nothing. The pass's real length is measured in the page
  // (focus in and out of Play); a pass a loaded machine stretched to the dwell or past it says nothing either way — tried
  // again on a fresh page.
  let pass = null;
  for (let attempt = 0; attempt < 3 && !pass; attempt += 1) {
    await fresh();
    await until(() => page.evaluate(() => !document.querySelector('.home-stage[data-no-lower]') && getComputedStyle(document.querySelector('[data-focus-key="home:play"]').closest('[data-focus-zone]')).display !== 'none'), { timeout: 10_000, label: 'the stage\'s actions shown (the precondition)' });
    await sleep(4000);
    assert.equal(await outcome(), null, 'an idle Home: nothing');
    await page.evaluate(() => {
      const play = document.querySelector('[data-focus-key="home:play"]');
      window.__pass = {};
      play.addEventListener('focus', () => { window.__pass.in ??= performance.now(); });
      play.addEventListener('blur', () => { window.__pass.out ??= performance.now(); });
    });
    await page.keyboard.press('ArrowUp');
    await until(async () => (await focused()) === 'home:play', { timeout: 5000, interval: 20, label: 'Play focused by Up from the rail' });
    // The frame after the zone's entry (the focus engine settles it there), then on.
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
    await page.keyboard.press('ArrowRight');
    await until(async () => (await focused()) !== 'home:play', { timeout: 5000, interval: 20, label: 'on past Play' });
    const rest = await page.evaluate(() => window.__pass.out - window.__pass.in);
    await sleep(1200);
    if (rest < 250) pass = { rest, outcome: await outcome() };
  }
  assert.ok(pass, 'a pass through Play shorter than the dwell, on one of 3 fresh pages (the precondition)');
  assert.equal(pass.outcome, null, `a pass through Play (${Math.round(pass.rest)} ms on it): nothing`);
  // Back to Play, resting there: warmed, in an idle moment after the dwell.
  await page.keyboard.press('ArrowLeft');
  await until(async () => (await focused()) === 'home:play', { timeout: 5000, interval: 20, label: 'Play focused again' });
  const rested = await until(outcome, { timeout: 10_000, label: 'the audio warm-up after Play rested' });
  assert.equal(rested.audio, true, `warmed (${JSON.stringify(rested)})`);
  assert.ok(Number.isFinite(rested.firstFrameMs));
  const seen = await until(async () => { const s = await services(); return s.length ? s : null; }, { timeout: 5000, interval: 250, label: 'the audio service up' });
  assert.ok(seen.length >= 1, 'the audio service is up for the first play');
  // Detail: on a fresh page, opening it warms the path.
  await fresh();
  await page.evaluate(() => { location.hash = '#/movie/120'; });
  const viaDetail = await until(outcome, { timeout: 10_000, label: 'the audio warm-up on Detail' });
  assert.equal(viaDetail.audio, true, `warmed (${JSON.stringify(viaDetail)})`);
  await page.evaluate(() => { location.hash = '#/home'; });
  await page.waitForFunction(() => location.hash.startsWith('#/home') && document.querySelector('[data-home="stage"]'), null, { timeout: 20_000 });
  await resizeTo(1280, 720);
});

/** The audio warm-up's last run on this page (warm-start.js warmAudioOutcome), or null. */
const audioOutcome = () => page.evaluate(() => import('/js/player/warm-start.js').then((m) => m.warmAudioOutcome()));
/** A fresh page on Home (a reload: the audio warm-up runs once per page, and a play ends it for the page). */
const freshHome = async () => {
  await page.reload();
  await page.waitForFunction(() => location.hash.startsWith('#/home') && Boolean(document.querySelector('[data-home="stage"]')), null, { timeout: 60_000 });
};
/** Navigates to `hash` and waits until the router is on `route` with `ready` drawn (a selector in the view, or null). */
const goTo = async (hash, route, ready = null) => {
  await page.evaluate((h) => { location.hash = h; }, hash);
  await page.waitForFunction(({ h, r, sel }) => location.hash.startsWith(h) && globalThis.snacksDebug?.router.current?.name === r && (!sel || Boolean(document.querySelector(sel))), { h: hash, r: route, sel: ready }, { timeout: 20_000 });
};
const goHome = () => goTo('#/home', 'home', '[data-home="stage"]');
/**
 * Holds every idle callback the page asks for from now on (requestIdleCallback, which warm-start.js reads at each step):
 * a run of the audio warm-up stays in its idle step — "before the idle step" — for as long as the case needs. Each held
 * request is marked when it is the audio warm-up's (warmAudioIntent on its stack). releaseIdle() hands them all to the
 * real one and ends the hold (the page's other idle work only runs late).
 */
const holdIdle = () => page.evaluate(() => {
  if (globalThis.__idleHold) return;
  const real = globalThis.requestIdleCallback;
  const held = [];
  globalThis.__idleHold = { real, held };
  globalThis.requestIdleCallback = (fn, options) => {
    const limit = Error.stackTraceLimit;
    Error.stackTraceLimit = 50;
    const stack = new Error('idle').stack ?? '';
    Error.stackTraceLimit = limit;
    held.push({ fn, options, audio: /\bwarmAudioIntent\b/.test(stack) });
    return 0;
  };
});
const releaseIdle = () => page.evaluate(() => {
  const hold = globalThis.__idleHold;
  if (!hold) return;
  globalThis.__idleHold = null;
  globalThis.requestIdleCallback = hold.real;
  for (const { fn, options } of hold.held.splice(0)) hold.real.call(globalThis, fn, options);
}).catch(() => {});
/** The audio warm-up asked for its idle period and waits in it (held). */
const audioWaitsForIdle = () => page.evaluate(() => Boolean(globalThis.__idleHold?.held.some((request) => request.audio)));

test('an album page warms the audio path for its first track (views/album.js playIntent({ video: false })) — in an idle moment after it opens, whether or not the album can be read', { skip, timeout: 60_000 }, async () => {
  await freshHome();
  try {
    assert.equal(await audioOutcome(), null, 'a fresh page: not warmed yet (the precondition)');
    // (The fake models no music: the album's read answers 404 and the page says so. Its intent is placed as it opens.)
    await goTo('#/album/990001', 'album', '#view .album-page, #view .music-error');
    const warmed = await until(audioOutcome, { timeout: 10_000, label: 'the audio warm-up on the album page' }).catch(() => null);
    assert.equal(warmed?.audio, true, `the album page warmed the audio path (${JSON.stringify(warmed)})`);
    assert.ok(Number.isFinite(warmed.firstFrameMs));
  } finally {
    await goHome();
  }
});

test('leaving Detail before the audio warm-up\'s idle period lets go of its intent: the run is stopped before it began — it never runs once Detail is gone (views/movie.js ctx.onCleanup(playIntent()))', { skip, timeout: 60_000 }, async () => {
  await freshHome();
  try {
    assert.equal(await audioOutcome(), null, 'a fresh page: not warmed yet (the precondition)');
    await holdIdle();
    await goTo('#/movie/120', 'movie');
    await until(audioWaitsForIdle, { timeout: 10_000, label: 'Detail\'s intent: its run waiting for an idle period (the precondition)' });
    assert.equal(await audioOutcome(), null, 'not run yet (the precondition)');
    await goTo('#/settings', 'settings', '#view .settings-nav');
    const left = await until(audioOutcome, { timeout: 3000, interval: 50, label: 'the run over once Detail went' }).catch(() => null);
    assert.equal(left?.aborted, true, `leaving Detail stopped the run in its idle step (${JSON.stringify(left)})`);
    assert.equal(left.audio, false, 'nothing played');
    // Its idle period comes now: the stopped run stays stopped.
    await releaseIdle();
    await sleep(1500);
    assert.deepEqual(await audioOutcome(), left, 'no run after Detail went');
  } finally {
    await releaseIdle();
    await goHome();
  }
});

test('Home\'s teardown lets go of Play\'s intent by itself: Play / Resume rested on the stage (the intent), then Home remounted under it (router.reload: no focus is parked first, so no focusout reaches the stage) — the run is stopped before its idle period (views/home.js ctx.onCleanup(endAudioIntent))', { skip, timeout: 90_000 }, async () => {
  const focused = () => page.evaluate(() => document.activeElement?.dataset?.focusKey ?? null);
  // The stage's actions need the room of a large window (as the warmed-on-intent case above).
  await resizeTo(1920, 1080);
  try {
    await freshHome();
    await page.waitForFunction(() => document.querySelector('[data-home="stage"] [data-focus-key="home:play"]'), null, { timeout: 60_000 });
    await until(() => page.evaluate(() => {
      const play = document.querySelector('[data-focus-key="home:play"]');
      return Boolean(play) && !document.querySelector('.home-stage[data-no-lower]') && getComputedStyle(play.closest('[data-focus-zone]')).display !== 'none';
    }), { timeout: 10_000, label: 'the stage\'s actions shown (the precondition)' });
    // Home's landing focus on the rail before Up (the warmed-on-intent case gives it 4 s); the press below is the real gate.
    await until(async () => { const key = await focused(); return Boolean(key) && key !== 'home:play'; }, { timeout: 10_000, label: 'Home\'s landing focus' }).catch(() => {});
    assert.equal(await audioOutcome(), null, 'a fresh page: not warmed yet (the precondition)');
    await holdIdle();
    await page.keyboard.press('ArrowUp');
    await until(async () => (await focused()) === 'home:play', { timeout: 5000, interval: 20, label: 'Play focused by Up from the rail' });
    await until(audioWaitsForIdle, { timeout: 5000, label: 'Play rested: its intent taken, the run waiting for an idle period (the precondition)' });
    assert.equal(await audioOutcome(), null, 'not run yet (the precondition)');
    assert.equal(await focused(), 'home:play', 'Play still focused as Home goes (the precondition)');
    // Home torn down and mounted again with Play focused: the router's remount of the current route (router.reload, as the
    // error page's Retry calls it). Unlike a navigation (main.js swap → focus-wiring.js swapWithFocus, whose focus park on
    // the outlet is a focusout of Play that lets go first), it parks no focus: only Home's own cleanup can let go.
    await page.evaluate(async () => { await globalThis.snacksDebug.router.reload(); });
    const left = await until(audioOutcome, { timeout: 3000, interval: 50, label: 'the run over once Home went' }).catch(() => null);
    assert.equal(left?.aborted, true, `Home's teardown stopped the run in its idle step (${JSON.stringify(left)})`);
    assert.equal(left.audio, false, 'nothing played');
  } finally {
    await releaseIdle();
    await goHome().catch(() => {});
    await resizeTo(1280, 720);
  }
});

/** The GET /home requests the app made so far. */
const homeGets = () => api.requests.filter((row) => row.method === 'GET' && row.path === `${API}home`);
/** /home settled: no read out, and none started for `ms` (what a close, a mount, a commit or a resume frame reads is over). */
const quietHome = (ms = 2000) => until(async () => {
  const before = homeGets().length;
  await sleep(ms);
  const rows = homeGets();
  return rows.length === before && rows.every((row) => row.done);
}, { timeout: 20_000, interval: 0, label: '/home settled' });
/** Asks for store.revalidateAll() (an in-player PIN unlock's, as main.js enterApp; items / library changes alike) until a
 *  /home read follows, at most `ms`: true when one did — asked again while a read already out would only be joined. */
const invalidationReadsHome = async (ms = 6000) => {
  const before = homeGets().length;
  return until(async () => {
    await page.evaluate(() => import('/js/core/store.js').then((m) => m.store.revalidateAll()));
    return homeGets().length > before;
  }, { timeout: ms, interval: 500, label: 'a /home read for revalidateAll' }).catch(() => false);
};

test('under the player Home holds /home\'s re-read for an in-player PIN unlock (main.js enterApp: store.revalidateAll) and for a catalog change of a title it shows (items.changed) — the resumed title\'s first commit (a title entering Continue) is the one read, the close reads it once more, and after the close an invalidation reads it again: the hold went with the player (no second /home within 3 s of the unlock)', { skip, timeout: 120_000 }, async () => {
  const player = playerPage(page);
  const homeReads = () => api.requests.filter((row) => row.method === 'GET' && row.path === `${API}home`).length;
  try {
    await player.play(111, 0);
    await untilState(player, (s) => s.itemId === 111 && s.firstFrame, { timeout: 20_000, label: 'the player open over Home' });
    assert.ok(await page.evaluate(() => document.documentElement.hasAttribute('data-player-open') && location.hash.startsWith('#/home')), 'over Home (the precondition)');
    await sleep(1200); // past the store's coalescing second since any read
    const open = homeReads();
    // The PIN unlock's refresh of everything cached (enterApp): /home is under the player — held.
    await page.evaluate(() => import('/js/core/store.js').then((m) => m.store.revalidateAll()));
    await sleep(2500);
    assert.equal(homeReads(), open, 'the unlock\'s revalidateAll reads no /home under the player');
    // A catalog change of the title /home shows (items.changed {ids}: a cold server's catalog jobs) — held too.
    await page.evaluate(() => import('/js/core/store.js').then((m) => {
      globalThis.__itemsChanged = 0;
      globalThis.__itemsChangedOff = m.store.on('itemsChanged', () => { globalThis.__itemsChanged += 1; });
    }));
    api.push('items.changed', { ids: [120] });
    await until(() => page.evaluate(() => globalThis.__itemsChanged > 0), { timeout: 5000, label: 'items.changed reached the app' });
    await sleep(1500);
    assert.equal(homeReads(), open, 'items.changed of the title /home shows reads no /home under the player');
    // The resumed session's first commit: a title not on /home (a new Continue card) — read, held or not.
    api.writeState(114, { positionSeconds: 30, completed: false }); // (under 90 % of its 120 s: still in progress)
    await until(() => player.stored(114).then((st) => st?.positionSeconds === 30), { timeout: 5000, label: 'the change reached the app' });
    await until(() => homeReads() > open, { timeout: 5000, label: 'the commit\'s read' });
    await sleep(2500);
    assert.equal(homeReads(), open + 1, 'one /home after the unlock: the commit\'s');
    await player.close();
    await until(() => homeReads() > open + 1, { timeout: 5000, label: 'the close reads /home' });
    await sleep(1500);
    assert.equal(homeReads(), open + 2, 'and one at the close');
    // The close let go of the hold (views/home.js holdHomeReads(open)): an invalidation reads /home again, as on a Home
    // nothing covers. (The close's own read above is a direct revalidate(), which no hold stops.)
    await quietHome();
    assert.equal(await invalidationReadsHome(), true, 'after the close revalidateAll reads /home: the hold went with the player');
  } finally {
    await page.evaluate(() => globalThis.__itemsChangedOff?.()).catch(() => {});
    await player.close();
    api.clearState(114);
  }
});

test('Home leaving while the player is open lets go of its hold on /home: back on Home after the close, an invalidation (store.revalidateAll — an in-player PIN unlock\'s; items / library changes alike) reads /home again — no hold is left behind on the list (views/home.js ctx.onCleanup(() => holdHomeReads(false)))', { skip, timeout: 90_000 }, async () => {
  const player = playerPage(page);
  const covered = () => page.evaluate(() => document.documentElement.hasAttribute('data-player-open'));
  try {
    await goHome();
    await player.play(112, 0);
    await untilState(player, (s) => s.itemId === 112 && s.firstFrame, { timeout: 20_000, label: 'the player open over Home' });
    assert.ok(await covered(), 'the player covers Home (the precondition)');
    // Home goes while the player covers it (it holds /home's reads meanwhile).
    await goTo('#/settings', 'settings', '#view .settings-nav');
    assert.ok(await covered(), 'the player still open as Home went (the precondition)');
    await player.close();
    await until(async () => !(await covered()), { timeout: 10_000, label: 'the player closed' });
    // Back on Home, nothing covering it: an invalidation reads /home as on any uncovered Home.
    await goHome();
    await quietHome();
    assert.equal(await invalidationReadsHome(), true, 'back on Home revalidateAll reads /home: the Home that went under the player left no hold');
  } finally {
    await player.close();
    await goHome().catch(() => {});
  }
});
