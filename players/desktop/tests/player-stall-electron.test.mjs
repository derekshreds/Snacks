// The slow-link cap around a session that is going away, in real Electron against the in-process
// fake of the media API (tests/shell-fixtures/media-api.cjs): the cap is asked of the session that plays, never of one
// being replaced or behind a card, and the one ask per title is not spent on a session that turned out to be gone.
//   A stall that comes due while a replacement session is being made asks nothing of the old one, and leaves the ask for
//   the replacement · no cap while a card shows, though the waits go on under it and the link reads slow · waits while the
//   server answers busy (503 capacity) are the server's: no cap though the link reads slow, and after 150 s of them with
//   the picture waiting, the card that says so. (A master's 503 naming its Original's init answer — a `preparing` master's
//   line, a busy master's card — is in tests/player-master-electron.test.mjs.) A cap PATCH
//   that meets a 410 spends nothing: tests/player-cap-electron.test.mjs (its link cases); waits after seeks:
//   tests/player-wiring-electron.test.mjs.
// The single-variant HLS cases (a recording the server transcodes to one 360 rung) keep the engine's fragment
// estimate across a halt, so the link reads slow under a recreate or a card and only the player's own guards hold the cap
// back; a Direct Play reading starts again with the new file. The cap file (tests/player-cap-electron.test.mjs, its link cases) has the
// cap's value and the capped stream. Each case is its own title. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { STALL_WAITS, STALL_WAIT_MS } = await import('../renderer/js/player/stall-model.js');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let player;

before(async () => {
  if (skip) return;
  await api.start();
  app = await openApp(api);
  player = playerPage(app.page);
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

function reset() {
  api.setLink({ bps: null });
  api.setSeekShape(null);
  api.busySegments(false);
  api.delays.create = 0;
}

const stalledBy = (tally) => tally.count >= STALL_WAITS || tally.ms >= STALL_WAIT_MS;

/** Until `itemId` waits for the link in a wait that counts, measured slow, short of a stall. */
const untilSlowWait = (itemId) => until(async () => {
  const s = await player.state();
  return s.itemId === itemId && s.firstFrame && s.elementWaiting && s.stall?.slow && s.stall.tally.ms >= 1200 && !stalledBy(s.stall.tally) && !s.stall.asked ? s : null;
}, { timeout: 30_000, interval: 100, label: 'a counting wait of the link, measured slow, short of a stall' });

test('a stall that comes due while the session is being replaced asks nothing of the old one, and leaves the ask for the replacement', { skip, timeout: 60_000 }, async () => {
  try {
    // One HLS rung of 1.6 Mb/s over an 800 kb/s link: 2 s segments take 4 s, the picture waits about 2 s in each 4.
    api.setLink({ bps: 800_000, hls: true });
    await player.play(118, 0);
    const first = await untilSlowWait(118);
    // The server ends the session; the replacement's create takes 6 s: the waits make a stall meanwhile.
    api.delays.create = 6000;
    api.endSession(first.sessionId, 'expired');
    const due = await until(async () => {
      const s = await player.state();
      return s.sessionId === first.sessionId && stalledBy(s.stall.tally) && s.stall.slow ? s : null;
    }, { timeout: 15_000, interval: 200, label: 'a stall due and the link slow while the old session is being replaced' });
    const second = await until(async () => { const s = await player.state(); return s.sessionId && s.sessionId !== first.sessionId ? s : null; }, { timeout: 15_000, label: 'the replacement adopted' });
    api.delays.create = 0;
    assert.ok(due.stall.slow, 'the precondition: measured slow with the stall due');
    assert.deepEqual(api.rows('patch', first.sessionId).map((row) => row.body), [], 'no PATCH of the session being replaced');
    assert.equal(second.stall.asked, false, 'the one ask is left for the replacement');
  } finally {
    await player.close();
    reset();
  }
});

test('no cap while a card shows, though the waits go on under it, add up to a stall and the link reads slow', { skip, timeout: 60_000 }, async () => {
  try {
    api.setLink({ bps: 800_000, hls: true });
    const started = Date.now();
    await player.play(117, 0);
    const waiting = await untilSlowWait(117);
    // The server ends the session; its replacement finds the file offline: the error card shows while the picture waits.
    api.failNext('create', 409, { error: 'media_unavailable', message: 'The file is offline.' });
    api.endSession(waiting.sessionId, 'expired');
    await until(async () => { const s = await player.state(); return s.message?.kind === 'error' ? s : null; }, { timeout: 10_000, label: 'the error card' });
    const under = await until(async () => { const s = await player.state(); return s.message?.kind === 'error' && stalledBy(s.stall.tally) && s.stall.slow ? s : null; }, { timeout: 15_000, interval: 200, label: 'the waits a stall and the link slow under the card' });
    await sleep(1500);
    assert.equal((await player.state()).message?.kind, 'error', 'the card still shows');
    assert.ok(under.stall.slow, 'the precondition');
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= started).map((row) => row.body), [], 'no cap while the card shows');
  } finally {
    await player.close();
    reset();
  }
});

test('waits while the server answers busy are the server\'s: no cap though the link reads slow; after 150 s of them with the picture waiting, the card says so', { skip, timeout: 60_000 }, async () => {
  await player.installClocks(); // the 150 s of the busy card, on the page's monotonic clock
  try {
    api.setLink({ bps: 800_000, hls: true });
    const started = Date.now();
    await player.play(156, 0);
    await until(async () => { const s = await player.state(); return s.itemId === 156 && s.firstFrame ? s : null; }, { timeout: 20_000, label: 'the first frame' });
    // From now on no encoder can make the next parts: every segment request is held 4 s (as the server holds it, up to
    // ~20 s), then answered 503 capacity, and hls.js keeps asking. The buffer runs dry first: the picture is already
    // waiting when the first busy answer comes.
    const busy = Date.now();
    api.busySegments(true, { holdMs: 4000 });
    await until(async () => {
      const first = api.rows('busy').find((row) => row.at >= busy);
      return first && !first.answeredAt && (await player.state()).elementWaiting;
    }, { timeout: 20_000, interval: 50, label: 'the picture waiting before the first busy answer (the precondition)' });
    const answersBefore = (await player.state()).answers.length;
    const firstAnswer = await until(() => api.rows('busy').find((row) => row.at >= busy && row.answeredAt), { timeout: 20_000, label: 'the first busy answer' });
    // The player took it (its card, if any, comes as it does).
    const taken = await untilState(player, (s) => s.answers.length > answersBefore, { timeout: 10_000, label: 'the busy answer taken' });
    assert.equal(taken.message, null, 'no card at the first busy answer');
    // Long enough for the waits to make a stall had they counted (6 s of waiting): no cap, none counted.
    await sleep(Math.max(0, 6500 - (Date.now() - firstAnswer.answeredAt)));
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= started).map((row) => row.body), [], 'no cap: the waits are the server\'s');
    let st = await player.state();
    assert.equal(st.stall.tally.count, 0, `none of those waits counted (${JSON.stringify(st.stall.tally)})`);
    assert.equal(st.stall.asked, false);
    assert.equal(st.message, null, 'no card yet');
    const waiting = await until(async () => { const s = await player.state(); return s.elementWaiting && s.stall?.slow ? s : null; }, { timeout: 15_000, interval: 200, label: 'the picture waiting, the link reading slow (the precondition)' });
    // 150 s of it (the page's clock moves on): the next busy answer brings the card.
    await player.advance({ mono: 151_000 });
    const card = await untilState(player, (s) => s.message?.kind === 'error', { timeout: 10_000, label: 'the busy card' });
    assert.match(card.message.title, /can't make this video/);
    assert.ok(waiting.sessionId === card.sessionId, 'the same session');
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= started).map((row) => row.body), [], 'still no cap');
  } finally {
    await player.close();
    reset();
  }
});

test('a wait the server being away (502 / 504 on segments, hls.js asking again) answers is the server\'s too: it never counts toward a stall (a 503 is answered in the loader, so this is the path the engine\'s busy errors still take)', { skip, timeout: 120_000 }, async () => {
  // One 1.6 Mb/s rung over an 800 kb/s link: 2 s segments take 4 s, the picture waits about 2 s in each 4 (the link's own
  // waits). From the first frame on, ONE segment request is held 2.5 s and answered 502; hls.js asks it again a second
  // later and is served. The picture waits from about 2 s after that request (its segment's media is spent) until the
  // retry's bytes play: a wait that began before the 502. The 502's answer must excuse it — and the case reads WHAT excused
  // it (stall-model.js `by`): another rule, a segment without a first byte for 4 s (SERVER_HOLD_MS), may excuse it too when
  // the retry comes late, and alone it would hide a missing 502 excuse on all but a loaded machine. The precondition depends on how much hls.js had buffered at the first
  // frame, so the case sets it up on up to three titles of its own; every assertion is made on the first that meets it.
  const attempt = async (itemId) => {
    api.setLink({ bps: 800_000, hls: true });
    const started = Date.now();
    await player.play(itemId, 0);
    await until(async () => { const s = await player.state(); return s.itemId === itemId && s.firstFrame ? s : null; }, { timeout: 20_000, label: 'the first frame' });
    const away = Date.now();
    api.busySegments(true, { holdMs: 2500, status: 502, count: 1 });
    const first = await until(() => api.rows('busy').find((row) => row.at >= away), { timeout: 20_000, interval: 25, label: 'the held request' });
    let pre = null; // the player as it waits, before the 502 is answered
    const waitedFirst = await until(async () => {
      if (first.answeredAt) return 'answered';
      const s = await player.state();
      if (s.elementWaiting && s.stall.current && !first.answeredAt) { pre = s; return 'waiting'; }
      return null;
    }, { timeout: 20_000, interval: 25, label: 'waiting or answered' });
    await until(() => first.answeredAt, { timeout: 20_000, interval: 25, label: 'the 502' });
    const before = await player.state();
    const capped = api.rows('patch').some((row) => row.at >= started);
    if (waitedFirst !== 'waiting' || capped || before.stall.asked) return { met: false, why: `${waitedFirst}${capped ? ', capped by the link first' : ''}` };
    // A wait already explained before the 502 (when it began: a load still busy) does not test the 502's own excuse.
    if (pre.stall.current.excused) return { met: false, why: `the wait was explained before the 502 (${pre.stall.current.by})` };
    await until(() => api.rows('hls').find((row) => row.at > first.at && row.path === first.path), { timeout: 20_000, interval: 25, label: 'the request asked again' });
    // The wait ends when the retry's bytes play.
    const st = await untilState(player, (s) => s.elementPlaying && !s.elementWaiting, { timeout: 20_000, interval: 50, label: 'playing again' });
    return { met: true, before: before.stall.tally, waitStart: pre.stall.current.start, st, started };
  };
  const misses = [];
  try {
    for (const itemId of [158, 159, 157]) {
      const run = await attempt(itemId);
      if (!run.met) {
        misses.push(`${itemId}: ${run.why}`);
        await player.close();
        reset();
        continue;
      }
      assert.equal(run.st.stall.tally.count, run.before.count, `the server's wait did not count (${JSON.stringify(run.before)} → ${JSON.stringify(run.st.stall.tally)})`);
      // The tally counts a wait under way unless it was excused (stall-model.js tally): sampled after the 502, the count alone
      // cannot tell an excused wait from one that goes on counting — its time can. The wait went on a second or more after the 502; none of it may have counted.
      assert.ok(run.st.stall.tally.ms <= run.before.ms + 250, `nor its time (${run.before.ms} → ${run.st.stall.tally.ms} ms)`);
      // And it was the 502's answer that excused it, not the 4 s server-hold rule (whichever came first is kept).
      const wait = run.st.stall.waits.find((w) => w.start === run.waitStart) ?? (run.st.stall.current?.start === run.waitStart ? run.st.stall.current : null);
      assert.ok(wait, `the wait under way at the 502 (${JSON.stringify({ start: run.waitStart, waits: run.st.stall.waits })})`);
      assert.equal(wait.by, 'busy', `excused by the server's answer itself (${JSON.stringify(wait)})`);
      assert.equal(run.st.stall.asked, false);
      assert.deepEqual(api.rows('patch').filter((row) => row.at >= run.started).map((row) => row.body), [], 'no cap');
      return;
    }
    assert.fail(`the precondition was not met on any title (${misses.join('; ')})`);
  } finally {
    await player.close();
    reset();
  }
});

// ---- A slow link on a ladder: the start's line and the start's rung ----

/** This renderer's link readings (player/link-memory.js): forgotten, so a case starts as a fresh app would. A product without
 *  link memory (the module absent) has nothing to forget — tolerated, so a control on it fails at the case's own checks, not
 *  here by absence. */
const forgetLink = () => app.page.evaluate(() => import('/js/player/link-memory.js').then((m) => m.linkMemory.forget(), () => null));
/** The reading kept for the signed-in server, or null; `{ absent: true }` on a product without link memory. */
const linkReading = () => app.page.evaluate(() => Promise.all([import('/js/player/link-memory.js'), import('/js/core/session.js')])
  .then(([memory, session]) => memory.linkMemory.recall(session.session.current?.server?.url ?? null), () => ({ absent: true })));
const SLOW_LADDER = { title: 'Your connection is slower than this quality needs', text: 'Lowering the quality to keep playing' };
/** The picture's wait gets its line only once it has gone on this long without an answer (player.js LONG_WAIT_MS, not exported). */
const LONG_WAIT_MS = 8000;
/** A first frame this long after Play leaves no doubt that the wait passed the gate (the wait starts a moment after Play). */
const PAST_THE_GATE_MS = LONG_WAIT_MS + 2000;
/** The 1080 rung's first fragment (~375 kB) alone over ~250 kb/s: a start that steps down has its first frame sooner than this. */
const WHOLE_1080_FRAGMENT_MS = 12_000;

/**
 * Plays `itemId` from 0 and samples the start until its first frame (or a card), then on to LONG_WAIT_MS + 1.5 s after Play when
 * the frame came sooner: every line shown under the ring (`{ at, title, text, link }`, `at` ms after Play, `link` the player's
 * debug view of the link's part), the first frame's time and its state.
 */
async function slowStart(itemId) {
  const lines = [];
  const look = async (started) => {
    const s = await player.state();
    const title = s.loadingText?.title ?? null;
    if (title && lines.at(-1)?.title !== title) {
      const link = await app.page.evaluate(() => globalThis.snacksPlayerDebug.pictureWait?.link ?? null);
      lines.push({ at: Date.now() - started, title, text: s.loadingText.text ?? null, link });
    }
    return s;
  };
  const started = Date.now();
  await player.play(itemId, 0);
  let st = null;
  for (;;) {
    const s = await look(started);
    if (s.itemId === itemId && ((s.firstFrame && s.elementPlaying) || s.message)) { st = s; break; }
    if (Date.now() - started > 60_000) throw new Error(`timed out after 60000 ms waiting for the first frame; lines ${JSON.stringify(lines)}`);
    await sleep(50);
  }
  const firstFrameMs = Date.now() - started;
  const linesAtFirstFrame = lines.length;
  // A first frame before the gate: the wait's timer must not put a line up after it (no stale line over a playing picture).
  while (Date.now() - started < LONG_WAIT_MS + 1500) {
    await look(started);
    await sleep(100);
  }
  return { st, firstFrameMs, lines, linesAtFirstFrame, after: await player.state() };
}

/**
 * The slow link's line is gated: it comes only once the picture's wait passes LONG_WAIT_MS, and then it is the link's —
 * "Lowering the quality…" — never the server's or the no-ladder one. A first frame before the gate: no line at all, and none
 * after it.
 */
const SERVER_WAIT = 'Waiting for your Snacks server';
const NO_LADDER = 'Your connection is slower than this video needs';
const WAIT_LINES = new Set([SLOW_LADDER.title, SERVER_WAIT, NO_LADDER]);
function assertGatedLine({ firstFrameMs, lines, linesAtFirstFrame, after }) {
  const said = JSON.stringify(lines);
  const waits = lines.filter((line) => WAIT_LINES.has(line.title));
  assert.ok(!waits.some((line) => line.title === SERVER_WAIT), `never the server's line while the bytes trickled (the server answered): ${said}`);
  assert.ok(!waits.some((line) => line.title === NO_LADDER), `never the no-ladder line on a ladder: ${said}`);
  for (const line of waits) assert.ok(line.at >= LONG_WAIT_MS, `the wait's line only once the wait passed the ${LONG_WAIT_MS} ms gate (${said})`);
  if (firstFrameMs < LONG_WAIT_MS) {
    assert.deepEqual(waits, [], `the first frame at ${firstFrameMs} ms, before the gate: no wait line, then or after it (${said})`);
    assert.ok(!WAIT_LINES.has(after.loadingText?.title), `no stale line over the playing picture (${JSON.stringify(after.loadingText)})`);
  } else if (firstFrameMs >= PAST_THE_GATE_MS) {
    const before = lines.slice(0, linesAtFirstFrame).filter((line) => WAIT_LINES.has(line.title));
    assert.ok(before.length > 0, `the first frame at ${firstFrameMs} ms, past the gate: the link's line came before it (${said})`);
    assert.deepEqual({ title: before[0].title, text: before[0].text }, SLOW_LADDER, `the link's line: Auto lowers the quality (${said})`);
    assert.equal(before[0].link, 'lower', `Auto has lower rungs (debug; secondary): ${said}`);
  }
  // (A first frame between the gate and PAST_THE_GATE_MS: the line may or may not have come; any that did is checked above.)
}

test('on a slow link with a ladder, a start whose first fragment answered at once and trickles in: Auto steps down to the lower rung at once (the measured rate the ABR\'s estimate), and the start\'s line, if the wait passes the long-wait gate, is the link\'s — "Lowering the quality…" — never "Waiting for your Snacks server" (the server answered); a first frame before the gate leaves no line', { skip, timeout: 90_000 }, async () => {
  await forgetLink(); // Auto starts on the top rung, as on a first play
  try {
    // ~250 kb/s from the first byte: the 1080 rung's first fragment (~375 kB) would take ~12 s, its headers come at once.
    api.setLink({ bps: 250_000, hls: true });
    const run = await slowStart(198);
    const { st, firstFrameMs } = run;
    assert.equal(st.message, null);
    const id = st.sessionId;
    assert.ok(api.rows('hls', id).some((row) => /\/video\/1080\/.*\/0\.m4s$/.test(row.path)), 'the 1080 rung\'s first fragment asked (the precondition: a first play)');
    const debug = await app.page.evaluate(() => globalThis.snacksPlayerDebug.pictureWait ?? null);
    assert.deepEqual([debug?.slowStart?.from, debug?.slowStart?.to], ['1080', '480'], `the step down to the lower rung (debug: ${JSON.stringify(debug?.slowStart)})`);
    assert.equal(debug.slowStart.estimate, debug.slowStart.bps, 'the ABR\'s estimate = the measured rate');
    assert.equal(st.quality.playing, '480', `the first frame on the lower rung — ${firstFrameMs} ms`);
    assert.ok(firstFrameMs < WHOLE_1080_FRAGMENT_MS, `the first frame sooner than the whole 1080 fragment would take (${firstFrameMs} ms)`);
    assertGatedLine(run);
    console.log(`# slow start's line: first frame ${firstFrameMs} ms; lines ${JSON.stringify(run.lines)}`);
  } finally {
    reset();
    await forgetLink();
    await player.close();
  }
});

test('a link this server was measured too slow for lately starts Auto on the highest rung the reading carries — not the 1080 rung that took ~10 s to its first frame — and Auto climbs back once the link is fast; a fast link starts on the top rung as before', { skip, timeout: 180_000 }, async () => {
  await forgetLink();
  const firstSegment = (id) => api.rows('segment', id)[0]?.variant ?? null;
  const startOf = async () => {
    const started = Date.now();
    await player.play(199, 0);
    const st = await untilState(player, (s) => s.itemId === 199 && ((s.firstFrame && s.elementPlaying) || s.message), { timeout: 60_000, interval: 50, label: 'the first frame' });
    assert.equal(st.message, null);
    return { id: st.sessionId, ms: Date.now() - started, seed: await app.page.evaluate(() => globalThis.snacksPlayerDebug.pictureWait?.startSeed ?? null) };
  };
  try {
    // The control: no reading, an unthrottled link — the top rung first, as before (the fast-link start).
    const fast = await startOf();
    assert.equal(firstSegment(fast.id), '1080', 'the top rung first on a fast link');
    assert.equal(fast.seed, null);
    await player.close();
    // ~2.4 Mb/s: no trusted slow reading yet (the fast run's few-ms fragments measured latency): the top rung first again,
    // and its fragments make the reading (first byte → last byte, several seconds of them). (A link that carries
    // a rung — 0.8 × 2.4 = 1.92 Mb/s carries 480's 1.5; a link that carries none is the next case.)
    api.setLink({ bps: 2_400_000, hls: true });
    const slow = await startOf();
    assert.equal(firstSegment(slow.id), '1080', 'the first slow start knows nothing yet');
    await until(() => api.rows('segment', slow.id).length >= 4, { timeout: 60_000, label: 'four fragments over the slow link' });
    const reading = await until(async () => { const r = await linkReading(); return r && (r.absent || (r.spanMs >= 1000 && r.bps < 3_000_000)) ? r : null; }, { timeout: 20_000, label: 'a trusted slow reading kept for this server' });
    await player.close();
    // The next title on the same link starts on the highest rung the reading carries: 480 (1.5 Mb/s declared ≤ 0.8 × ~2.4).
    const seeded = await startOf();
    assert.equal(firstSegment(seeded.id), '480', `seeded from the reading (${JSON.stringify(reading)})`);
    assert.deepEqual([seeded.seed?.from, seeded.seed?.to], ['1080', '480'], `the seed (debug): ${JSON.stringify(seeded.seed)}`);
    // The ABR's first estimate is the reading itself (at the Electron level: not left
    // to hls.js's default — it would climb straight back — and 0.8× applied once, by the rung choice, never again here).
    assert.equal(seeded.seed?.estimate, seeded.seed?.bps, `the ABR seeded with the reading (${JSON.stringify(seeded.seed)})`);
    assert.ok(seeded.ms < slow.ms, `the first frame sooner than the unseeded slow start (${seeded.ms} ms vs ${slow.ms} ms)`);
    // The limit lifts: Auto climbs to the top rung (the reading only seeded the start).
    api.setLink({ bps: null });
    await untilState(player, (s) => s.itemId === 199 && (s.message || s.quality.playing === '1080'), { timeout: 90_000, interval: 250, label: 'the 1080 rung on screen once the link is fast' });
    assert.equal((await player.state()).message, null);
  } finally {
    reset();
    await forgetLink();
    await player.close();
  }
});

// ---- A link that carries NO rung ----
test('a link this server was lately measured at ~1 Mb/s — too slow for every rung (0.8 × 1 Mb/s < 480\'s 1.5) — starts Auto on the LOWEST rung, 480, sooner than the unseeded start on the top rung (not left on the top rung because no rung fits)', { skip, timeout: 180_000 }, async () => {
  await forgetLink();
  const firstSegment = (id) => api.rows('segment', id)[0]?.variant ?? null;
  const startOf = async () => {
    const started = Date.now();
    await player.play(199, 0);
    const st = await untilState(player, (s) => s.itemId === 199 && ((s.firstFrame && s.elementPlaying) || s.message), { timeout: 90_000, interval: 50, label: 'the first frame' });
    assert.equal(st.message, null);
    return { id: st.sessionId, ms: Date.now() - started, seed: await app.page.evaluate(() => globalThis.snacksPlayerDebug.pictureWait?.startSeed ?? null) };
  };
  try {
    api.setLink({ bps: 1_000_000, hls: true });
    const slow = await startOf();
    assert.equal(firstSegment(slow.id), '1080', 'the first slow start knows nothing yet');
    await until(() => api.rows('segment', slow.id).length >= 3, { timeout: 90_000, label: 'fragments over the slow link' });
    const reading = await until(async () => { const r = await linkReading(); return r && (r.absent || (r.spanMs >= 1000 && r.bps < 1_400_000)) ? r : null; }, { timeout: 30_000, label: 'a trusted ~1 Mb/s reading kept for this server' });
    await player.close();
    const seeded = await startOf();
    assert.equal(firstSegment(seeded.id), '480', `no rung carried: the lowest rung first, not the top rung (reading ${JSON.stringify(reading)})`);
    assert.deepEqual([seeded.seed?.from, seeded.seed?.to], ['1080', '480'], `the seed (debug): ${JSON.stringify(seeded.seed)}`);
    assert.equal(seeded.seed?.estimate, seeded.seed?.bps, `the ABR seeded with the reading (${JSON.stringify(seeded.seed)})`);
    assert.ok(seeded.ms < slow.ms, `the first frame sooner than the unseeded start (${seeded.ms} ms vs ${slow.ms} ms)`);
  } finally {
    reset();
    await forgetLink();
    await player.close();
  }
});

// ---- A slow link's start with NO trusted reading ----
test('a first-ever start (no reading) on a ~250 kb/s link — the 1080 rung\'s first fragment (~375 kB: ~12 s here) is left after its first second of bytes for 480 (the rung that rate seeds: nothing carried, the lowest ≤ 0.75 × 1080\'s bitrate), the measured rate the ABR\'s estimate; the first frame on 480 (not the whole 1080 fragment first); the start\'s line, only if its wait passes the long-wait gate, "Lowering the quality…" — never the no-ladder one mid-start', { skip, timeout: 120_000 }, async () => {
  await forgetLink(); // a first play: nothing measured
  try {
    api.setLink({ bps: 250_000, hls: true });
    const run = await slowStart(198);
    const { st, firstFrameMs } = run;
    assert.equal(st.message, null);
    const id = st.sessionId;
    assert.ok(api.rows('hls', id).some((row) => /\/video\/1080\/.*\/0\.m4s$/.test(row.path)), 'the 1080 rung\'s first fragment asked first (the precondition: no reading)');
    const debug = await app.page.evaluate(() => globalThis.snacksPlayerDebug.pictureWait ?? null);
    assert.deepEqual([debug?.slowStart?.from, debug?.slowStart?.to], ['1080', '480'], `the first-fragment watch left 1080 for 480 (debug: ${JSON.stringify(debug?.slowStart)})`);
    assert.ok(debug.slowStart.receivingMs >= 1000, 'judged on at least a second of its bytes (the trust rule of a reading)');
    assert.equal(debug.slowStart.estimate, debug.slowStart.bps, 'the ABR\'s estimate = the measured rate (as a seeded start)');
    assert.ok(debug.slowStart.bps < 600_000, `the rate measured is the link's (${debug.slowStart.bps} b/s)`);
    assert.equal(st.quality.playing, '480', `the first frame on 480, not 1080 — ${firstFrameMs} ms`);
    assert.ok(firstFrameMs < WHOLE_1080_FRAGMENT_MS, `the first frame sooner than the whole 1080 fragment would take (${firstFrameMs} ms)`);
    assertGatedLine(run);
    console.log(`# slow first start: first frame ${firstFrameMs} ms; slowStart ${JSON.stringify(debug.slowStart)}; lines ${JSON.stringify(run.lines)}`);
  } finally {
    reset();
    await forgetLink();
    await player.close();
  }
});
