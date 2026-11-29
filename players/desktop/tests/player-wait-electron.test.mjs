// The waiting screens' row and focus (and the no-figure node stall), in real Electron against the in-process fake
// (tests/shell-fixtures/media-api.cjs). The owner's Back decision: the lone Back in a wait is never focused by itself (OK never
// quits), the first arrow reaches it; "Try now · Back": Try focused (OK = Try now), and after Try now the focus is on the stage
// (OK pauses) — never on a Back.
//   · before the first frame, the picture held unanswered → "Try now · Back": reach Try by the minimal path (an arrow on
//     TV / Tab on desktop, only while Try is not focused), OK (Try now), OK → the film still open and paused, the focus on
//     the stage, no frame with the focus on a Back (a second OK must not quit the film)
//   · the same row with NO key after Play: Try focused when it comes; desktop arrows from the stage reach Try (not Tab alone)
//   · Back-alone rows (a master `preparing` before the first frame; a rung `preparing` mid-play), keyboard and remote: OK
//     before and after the row comes → the film stays open, OK pauses, the first arrow reaches Back
//   · a `preparing` run with NO X-Snacks-Ready-In (a stale node) for over 2 minutes of the page's clock: "Taking longer than
//     usual…" at the run's first answer + 60 s (40 s promise + 20 s), never a number
// Desktop runs set keyboard modality the way a viewer does: a key on Home before Play. Needs ffmpeg.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let player;
let cdp;

before(async () => {
  if (skip) return;
  await api.start();
  app = await openApp(api);
  player = playerPage(app.page);
  cdp = await app.page.context().newCDPSession(app.page);
  // The 'healthy' gate (the last case): while globalThis.__dropHealthy is set, the engine's 'healthy' never reaches the player — the
  // event race the playhead fallback covers. Installed before the first play (the player makes its engine then); off otherwise.
  // Also read there, never changed: the page-clock time of each master `503` the engine reports (globalThis.__masterAnswers) — a
  // master's answer reaches the player through the engine's 'error', not the loader's capacity answers (player.js answers).
  await app.page.evaluate(async () => {
    const { VideoEngine } = await import('/js/player/engine.js');
    const on = VideoEngine.prototype.on;
    globalThis.__droppedHealthy = 0;
    globalThis.__masterAnswers = [];
    const counted = new WeakSet(); // (one time per answer, whatever the number of listeners)
    const noteMaster = (error) => {
      if (!error || typeof error !== 'object' || counted.has(error) || error.status !== 503 || !/manifest/i.test(String(error.details ?? ''))) return;
      counted.add(error);
      globalThis.__masterAnswers?.push(performance.now());
    };
    VideoEngine.prototype.on = function gated(type, fn) {
      if (type === 'error') return on.call(this, type, (error, ...rest) => { noteMaster(error); return fn(error, ...rest); });
      return on.call(this, type, type === 'healthy' ? (...args) => { if (globalThis.__dropHealthy) globalThis.__droppedHealthy++; else fn(...args); } : fn);
    };
  });
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const BACKS = new Set(['player:back', 'player:wait-back']);
const keyOf = () => app.page.evaluate(() => {
  const a = document.activeElement;
  if (a?.classList?.contains('player-stage')) return 'stage';
  return a?.dataset?.focusKey ?? a?.tagName ?? null;
});
const row = () => app.page.evaluate(() => [...document.querySelectorAll('.player-wait-actions button')].map((b) => b.dataset.focusKey));
const VK = { ArrowUp: 38, ArrowDown: 40, ArrowLeft: 37, ArrowRight: 39, Enter: 13, Escape: 27 };
/** A remote's key (TV mode): a raw key through CDP, as the D-pad sends it. */
async function remote(key) {
  await cdp.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key, code: key, windowsVirtualKeyCode: VK[key], nativeVirtualKeyCode: VK[key] });
  await cdp.send('Input.dispatchKeyEvent', { type: 'keyUp', key, code: key, windowsVirtualKeyCode: VK[key], nativeVirtualKeyCode: VK[key] });
}
const press = (tv, key) => (tv ? remote(key) : app.page.keyboard.press(key));
/** Every frame from now: where the focus is (read back with frames()). */
const watchFrames = () => app.page.evaluate(() => {
  const keys = [];
  globalThis.__waitFrames = keys;
  const take = () => {
    if (globalThis.__waitFrames !== keys) return;
    const a = document.activeElement;
    keys.push(a?.classList?.contains('player-stage') ? 'stage' : a?.dataset?.focusKey ?? a?.tagName ?? null);
    requestAnimationFrame(take);
  };
  requestAnimationFrame(take);
});
const frames = () => app.page.evaluate(() => { const k = globalThis.__waitFrames ?? []; globalThis.__waitFrames = null; return k; });

async function setTv(on) {
  await app.page.evaluate((tv) => { if (tv) document.documentElement.setAttribute('data-tv', ''); else document.documentElement.removeAttribute('data-tv'); }, on);
}
/** Home first, then (desktop) a key there — keyboard modality as a viewer's — then Play. */
async function start(tv, itemId, at) {
  await player.close();
  await app.page.evaluate(() => { location.hash = '#/home'; });
  await sleep(400);
  await setTv(tv);
  if (!tv) await app.page.keyboard.press('Tab');
  await player.play(itemId, at);
}
// The titles: the held-segment cases play recordings (HLS only: the server transcodes them to one rung, so busySegments holds
// their segments — a Direct Play file has none); the held-master cases play titles with an AC-3 French track under the French
// preference (a Direct Stream, whose ladder has the Original the master waits for: masterBusy holds only such a master).
const MASTER_HELD = [122, 123, 124];
async function reset() {
  api.busySegments(false);
  api.setCapacity(169, null);
  for (const itemId of MASTER_HELD) api.masterBusy(itemId, { count: 0 });
  api.setPreferences({ audioLanguage: null });
  await frames().catch(() => {});
  await player.close();
  await setTv(false);
  await sleep(500);
}
/** The held master answers (masterBusy rows) of one title's sessions. */
const mastersOf = (itemId) => api.rows('masterBusy').filter((row) => api.session(row.sessionId)?.itemId === itemId);
/** The held segment answers (busy rows) of one title's sessions. */
const heldSegmentsOf = (itemId) => api.rows('busy').filter((row) => api.session(row.sessionId)?.itemId === itemId);
/** Before the first frame, the picture's segments held unanswered (a recording: its HLS segments are the ones held): the hold
 *  engaged (asserted, so the case can never pass without it), the server's line, then "Try now · Back". */
async function heldBeforeFirstFrame(tv, itemId) {
  api.busySegments(true, { holdMs: 120_000 });
  await start(tv, itemId, 0);
  await until(() => heldSegmentsOf(itemId).length > 0, { timeout: 20_000, interval: 50, label: 'the hold engaged: a segment of this title held at the server' });
  const held = await untilState(player, (s) => s.itemId === itemId && !s.firstFrame && s.loadingText?.title === 'Waiting for your Snacks server', { timeout: 20_000, interval: 50, label: 'the server\'s line before the first frame' });
  assert.notEqual(held.method, 'directPlay', 'an HLS session (its segments are what the server holds)');
  assert.ok(heldSegmentsOf(itemId).some((row) => row.sessionId === held.sessionId && !row.answeredAt), 'the session\'s segment still held unanswered while the line shows');
  await until(async () => (await row()).length === 2, { timeout: 15_000, interval: 50, label: '"Try now · Back"' });
}
/** Before the first frame, the master held `preparing` with no figure (a Direct Stream: the French AC-3 track under the French
 *  preference): the hold engaged (asserted), then the master's preparing line. */
async function masterHeldBeforeFirstFrame(tv, itemId, { count, holdMs }) {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  api.masterBusy(itemId, { count, holdMs, reason: 'preparing', readyIn: null });
  await start(tv, itemId, 0);
  await until(() => mastersOf(itemId).length > 0, { timeout: 20_000, interval: 50, label: 'the hold engaged: the title\'s master held at the server' });
  const s = await untilState(player, (st) => st.itemId === itemId && Boolean(st.method), { timeout: 10_000, interval: 50, label: 'the session made' });
  assert.equal(s.method, 'directStream', 'a Direct Stream (its master waits for the Original)');
  assert.equal(s.firstFrame, false, 'before the first frame');
}

for (const tv of [true, false]) {
  const where = tv ? 'TV (remote)' : 'desktop (keyboard)';
  const titles = tv ? { tryNow: 157, focused: 158 } : { tryNow: 159, focused: 181 }; // recordings, one per case
  test(`${where}: before the first frame, Try now then OK — the film stays open and paused, the focus on the stage, never a frame on a Back`, { skip, timeout: 90_000 }, async () => {
    try {
      await heldBeforeFirstFrame(tv, titles.tryNow);
      await watchFrames();
      if ((await keyOf()) !== 'player:wait-try') await press(tv, tv ? 'ArrowUp' : 'Tab'); // the minimal path to Try
      await until(async () => (await keyOf()) === 'player:wait-try', { timeout: 3000, interval: 25, label: 'Try focused' });
      await press(tv, 'Enter'); // Try now
      await sleep(1500);
      const afterTry = await keyOf();
      await press(tv, 'Enter'); // a viewer who sees nothing happen presses OK again
      await sleep(1500);
      const seen = await frames();
      const s = await player.state();
      assert.equal(s.open, true, `the film is still open (a second OK never quits it; the focus after Try now: ${afterTry})`);
      assert.equal(afterTry, 'stage', 'after Try now the focus is on the stage');
      assert.equal(s.paused, true, 'the second OK paused');
      assert.deepEqual(seen.filter((key) => BACKS.has(key)), [], `no frame had the focus on a Back (${seen.length} frames)`);
    } finally { await reset(); }
  });

  test(`${where}: before the first frame, "Try now · Back" comes with Try focused — no key pressed after Play`, { skip, timeout: 90_000 }, async () => {
    try {
      await heldBeforeFirstFrame(tv, titles.focused);
      await sleep(300);
      assert.equal(await keyOf(), 'player:wait-try', 'Try focused when the row comes');
    } finally { await reset(); }
  });
}

test('desktop: with the row shown and the focus on the stage (put there by script: document.querySelector(".player-stage").focus()), each arrow reaches Try (not Tab alone)', { skip, timeout: 90_000 }, async () => {
  try {
    await heldBeforeFirstFrame(false, 182);
    const reached = {};
    for (const key of ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight']) {
      await app.page.evaluate(() => document.querySelector('.player-stage')?.focus({ preventScroll: true }));
      await until(async () => (await keyOf()) === 'stage', { timeout: 2000, interval: 25, label: 'the stage focused' });
      await app.page.keyboard.press(key);
      await sleep(300);
      reached[key] = await keyOf();
    }
    const toTry = Object.entries(reached).filter(([, key]) => key === 'player:wait-try').map(([key]) => key);
    assert.ok(toTry.length >= 1, `at least one arrow reaches Try (${JSON.stringify(reached)})`);
    assert.deepEqual(toTry, ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'], `every arrow reaches Try (${JSON.stringify(reached)})`);
    assert.equal((await player.state()).open, true);
  } finally { await reset(); }
});

/** OK before the Back-alone row comes and after it; the film stays open, OK pauses, and the first arrow reaches Back. */
async function backAloneChecks(tv, label) {
  await press(tv, 'Enter');
  await sleep(600);
  assert.equal((await player.state()).open, true, `${label}: OK before the row did not quit`);
  await until(async () => JSON.stringify(await row()) === JSON.stringify(['player:wait-back']), { timeout: 20_000, interval: 50, label: `${label}: Back alone` });
  await sleep(400);
  await watchFrames();
  assert.notEqual(await keyOf(), 'player:wait-back', `${label}: Back not focused by itself`);
  const pausedBefore = (await player.state()).paused;
  await press(tv, 'Enter');
  await sleep(600);
  const s = await player.state();
  assert.equal(s.open, true, `${label}: OK after the row did not quit`);
  assert.notEqual(s.paused, pausedBefore, `${label}: OK toggled play / pause`);
  const seen = await frames();
  assert.deepEqual(seen.filter((key) => key === 'player:wait-back'), [], `${label}: Back never focused by itself (${seen.length} frames)`);
  await press(tv, 'ArrowDown');
  await until(async () => (await keyOf()) === 'player:wait-back', { timeout: 2000, interval: 16, label: `${label}: the first arrow reaches Back` });
}

for (const tv of [true, false]) {
  const where = tv ? 'TV (remote)' : 'desktop (keyboard)';
  test(`${where}: a Back-alone row BEFORE the first frame (the master \`preparing\`, no figure) — OK before and after it never quits, the first arrow reaches Back`, { skip, timeout: 120_000 }, async () => {
    try {
      const itemId = tv ? MASTER_HELD[0] : MASTER_HELD[1];
      await masterHeldBeforeFirstFrame(tv, itemId, { count: 40, holdMs: 4000 });
      await untilState(player, (s) => s.itemId === itemId && !s.firstFrame && s.loadingText?.title === 'Preparing this part of the video…', { timeout: 20_000, interval: 50, label: 'the master\'s preparing line' });
      await backAloneChecks(tv, 'before the first frame');
      assert.equal((await player.state()).firstFrame, false, 'still before the first frame: the master held throughout');
    } finally { await reset(); }
  });

  test(`${where}: a Back-alone row MID-PLAY (a rung \`preparing\`, no figure) — OK before and after it never quits, the first arrow reaches Back`, { skip, timeout: 120_000 }, async () => {
    try {
      await start(tv, 169, 0);
      await untilState(player, (s) => s.itemId === 169 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
      await player.pickQuality('1080p');
      await untilState(player, (s) => s.quality.locked === '1080', { timeout: 10_000, label: 'the 1080 rung locked' });
      if (!tv) await app.page.evaluate(() => { document.documentElement.dataset.input = 'keyboard'; });
      api.setCapacity(169, { 1080: { reason: 'preparing', leadMs: 600_000, answerAfterMs: 4000, estimate: false, fromSegment: 40 } });
      await player.seekTo(100);
      await untilState(player, (s) => s.loadingText?.title === 'Preparing this part of the video…' || s.loadingText?.title === 'Waiting for your Snacks server', { timeout: 20_000, interval: 50, label: 'the wait\'s line' });
      await backAloneChecks(tv, 'mid-play');
    } finally { await reset(); }
  });
}

/** A no-figure run: drive the page's clock on in 3 s steps per ~0.9 s real (answers keep coming in real time, every ~6–10 s: ≤ ~33 s of page
 *  clock apart, inside BUSY_FRESH_MS 45 s) and read the line against the run's start. The line is re-read at each answer, so it
 *  turns at the first answer at or after +60 s. `answerTimes`: the page-clock times of the run's preparing answers — a rung's
 *  segments: the loader's capacity answers (player.js answers); a master: the engine's master 503s (__masterAnswers). */
const loaderPreparing = async () => (await player.state()).answers.filter((a) => a.reason === 'preparing').map((a) => a.at);
const masterPreparing = () => app.page.evaluate(() => [...(globalThis.__masterAnswers ?? [])]);
async function noFigureRun(label, answerTimes = loaderPreparing) {
  const runAt = await until(async () => (await answerTimes())[0] ?? null, { timeout: 20_000, interval: 50, label: `${label}: the first preparing answer` });
  const lines = [];
  let overrunAt = null;
  for (let step = 0; step < 45; step++) {
    await sleep(900);
    const s = await player.state();
    const now = await app.page.evaluate(() => performance.now());
    const text = s.loadingText?.text ?? null;
    lines.push({ at: Math.round(now - runAt), title: s.loadingText?.title ?? null, text });
    assert.equal(s.message, null, `${label}: no card (the 10-minute card stays the last bound)`);
    if (overrunAt === null && text === 'Taking longer than usual…') overrunAt = now - runAt;
    await player.advance({ mono: 3000 });
  }
  const numbers = lines.filter((l) => /\d/.test(l.text ?? ''));
  assert.deepEqual(numbers, [], `${label}: never a number the server did not send`);
  assert.ok(overrunAt !== null, `${label}: "Taking longer than usual…" came (${JSON.stringify(lines.slice(-3))})`);
  const answers = (await answerTimes()).map((at) => at - runAt);
  const firstAfter = answers.find((at) => at >= 60_000);
  assert.ok(overrunAt >= 59_500, `${label}: not before the run's start + 60 s (${Math.round(overrunAt)} ms)`);
  assert.ok(firstAfter !== undefined && overrunAt <= firstAfter + 3500, `${label}: at the first answer at or after +60 s (${Math.round(overrunAt)} ms; that answer at ${firstAfter} ms)`);
  const before = lines.filter((l) => l.at < 59_500 && l.text === 'Taking longer than usual…');
  assert.deepEqual(before, [], `${label}: not before +60 s`);
  assert.ok(lines.at(-1).at >= 120_000, `${label}: over 2 minutes of the page's clock (${lines.at(-1).at} ms)`);
  assert.deepEqual(await row(), ['player:wait-back'], `${label}: Back alone`);
  assert.notEqual(await keyOf(), 'player:wait-back', `${label}: never focused by itself`);
}

test('the no-figure node stall, mid-play: a rung `preparing` with no X-Snacks-Ready-In for over 2 minutes says "Taking longer than usual…" at the run\'s start + 60 s, never a number, Back alone and unfocused', { skip, timeout: 150_000 }, async () => {
  try {
    await player.installClocks();
    await start(false, 169, 0);
    await untilState(player, (s) => s.itemId === 169 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    await player.pickQuality('1080p');
    await untilState(player, (s) => s.quality.locked === '1080', { timeout: 10_000, label: 'the 1080 rung locked' });
    api.setCapacity(169, { 1080: { reason: 'preparing', leadMs: 3_600_000, answerAfterMs: 5000, estimate: false, fromSegment: 40 } }); // no figure: the fake's Retry-After is then 5 s (~10 s real per answer)
    await player.seekTo(100);
    await noFigureRun('mid-play');
  } finally { await reset(); }
});

test('the no-figure node stall, before the first frame: the master `preparing` with no figure for over 2 minutes says "Taking longer than usual…" at the run\'s start + 60 s, never a number', { skip, timeout: 150_000 }, async () => {
  try {
    await player.installClocks();
    await app.page.evaluate(() => { globalThis.__masterAnswers = []; });
    await masterHeldBeforeFirstFrame(false, MASTER_HELD[2], { count: 200, holdMs: 5000 });
    // The run's first answer at the fake, then the same answer as the engine reported it (the page's record): a hold that never
    // answers and a record that never fills fail apart, each by name.
    await until(() => mastersOf(MASTER_HELD[2]).some((row) => row.answeredAt), { timeout: 20_000, interval: 50, label: 'the master\'s first preparing answer sent by the fake' });
    await until(async () => (await masterPreparing()).length > 0, { timeout: 5000, interval: 50, label: 'the master\'s 503 reported by the engine (the page\'s record of the run\'s answers)' });
    await noFigureRun('before the first frame', masterPreparing);
    assert.equal((await player.state()).firstFrame, false, 'still before the first frame: the master held throughout');
    const answered = mastersOf(MASTER_HELD[2]).filter((row) => row.answeredAt);
    assert.ok(answered.length > 0 && answered.every((row) => row.reason === 'preparing'), `every master answer \`preparing\` (the precondition): ${answered.length} answered`);
  } finally { await reset(); }
});

test('the playhead releases the picture\'s hold when the engine\'s \'healthy\' is missed (the event race) — a mid-play preparing wait ends, its fragment plays, and the line and ring go once the playhead moves', { skip, timeout: 120_000 }, async () => {
  try {
    await start(false, 169, 0);
    await untilState(player, (s) => s.itemId === 169 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    await player.pickQuality('1080p');
    await untilState(player, (s) => s.quality.locked === '1080', { timeout: 10_000, label: 'the 1080 rung locked' });
    api.setCapacity(169, { 1080: { reason: 'preparing', leadMs: 600_000, answerAfterMs: 3000, estimate: false, fromSegment: 40 } });
    await player.seekTo(100);
    await untilState(player, (s) => s.loadingText?.title === 'Preparing this part of the video…', { timeout: 20_000, interval: 50, label: 'the preparing line (the hold on)' });
    await app.page.evaluate(() => { globalThis.__dropHealthy = true; });
    api.setCapacity(169, null); // the part is ready: its fragments answer
    const t0 = Date.now();
    const s = await untilState(player, (st) => st.elementPlaying && !st.loadingText && st.t > 100.5, { timeout: 20_000, interval: 50, label: 'the line gone over a playing picture (the playhead\'s release)' });
    assert.equal(s.message, null);
    assert.ok(await app.page.evaluate(() => globalThis.__droppedHealthy) > 0, 'the gate engaged (the player\'s engine was made after it: player.js getPlayer is lazy)');
    console.log(`# the playhead's release: ${Date.now() - t0} ms after the answer`);
  } finally {
    await app.page.evaluate(() => { globalThis.__dropHealthy = false; }).catch(() => {});
    await reset();
  }
});
