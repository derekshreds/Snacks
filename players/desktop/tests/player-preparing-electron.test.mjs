// The server's `preparing` answers, in real Electron with the real hls.js against
// the in-process fake of the media API (tests/shell-fixtures/media-api.cjs; its far-keyframe 1080p film has a real ladder of
// renditions, 1080 / 720 / 480, and scripted answers per rung, as the server gives them — PlaybackController Outcome,
// PlaybackScheduler.Requests): on the top rung's init and segment the player keeps the rung (no step-down, no 8 s first-byte
// rule), asks again at each Retry-After from inside its loader — so the server's lead goes on (its poll window never lapses)
// — says "Preparing this part of the video… About N s", never the busy line or card, and its first picture is that rung ·
// a `preparing` wait that keeps the picture waiting 10 minutes ends in a card, counted from when the picture started
// waiting (the master's: tests/player-master-electron.test.mjs).
// (The capacity cases are split by theme into player-capacity-, player-preparing- and player-noencoder-electron.test.mjs: in
// one file they would be the whole of `check:player`'s wall time.)
// Each case is its own title (161, 166, 168). Needs ffmpeg for the synthetic media.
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

const variantOf = (path) => /^\/video\/([^/]+)\//.exec(path)?.[1] ?? null;
const videoRows = (kind, sessionId) => api.rows(kind, sessionId).filter((row) => row.path?.startsWith('/video/'));

test('a rung being prepared is kept: polled at each Retry-After from the loader, "Preparing… About N s" on screen, no step-down, first picture on that rung', { skip, timeout: 90_000 }, async () => {
  // The top rung's producer decodes a 26 s lead (a start far from the film's only keyframe); the server answers its init
  // and segment `preparing` after 5 s (PreparingAnswerAfter), each with Retry-After = its estimate (2–10 s), and holds a
  // request that it will answer within its hold (6 s here, 20 s on the server) — so: answers at 5 s and 20 s, the
  // segment at 26 s.
  api.setCapacity(161, { 1080: { reason: 'preparing', leadMs: 26_000, holdMs: 6_000 } });
  try {
    const started = Date.now();
    await player.play(161, 0);
    const prepared = await untilState(player, (s) => s.itemId === 161 && s.loadingText?.title === 'Preparing this part of the video…', { timeout: 15_000, label: 'the preparing line' });
    assert.match(prepared.loadingText.text ?? '', /^About \d+ s$/, 'with the server\'s estimate');
    // The 8 s first-byte rule would have left the rung by now with nothing buffered.
    await sleep(Math.max(0, started + 9_500 - Date.now()));
    const waiting = await player.state();
    assert.deepEqual(waiting.steps, [], 'no step-down while the rung is prepared');
    assert.equal(waiting.message, null, 'no card');
    const s = await untilState(player, (st) => st.itemId === 161 && st.firstFrame && st.elementPlaying, { timeout: 40_000, label: 'the first picture' });
    assert.equal(s.quality.playing, '1080', 'its first picture is the rung it waited for');
    assert.deepEqual(s.steps, []);
    assert.equal(s.loadingText, null, 'the line goes once the picture plays');
    const sessionId = s.sessionId;
    const answers = videoRows('capacity', sessionId);
    assert.ok(answers.length >= 2 && answers.every((row) => row.reason === 'preparing' && variantOf(row.path) === '1080'), `preparing answers of the 1080 only: ${JSON.stringify(answers.map((row) => [row.path, row.reason]))}`);
    assert.ok(answers.some((row) => /init\.mp4$/.test(row.path)) && answers.some((row) => /\.m4s$/.test(row.path)), 'its init and its segment both');
    assert.equal(videoRows('hls', sessionId).filter((row) => /\/(720|480)\//.test(row.path) && !/index\.m3u8$/.test(row.path)).length, 0, 'no lower rung was asked');
    // Each poll came at its answer's Retry-After (within the window), so the server's lead was never lost.
    const lead = api.leadsOf(sessionId)['1080'];
    assert.equal(lead.restarts, 0, 'the lead decoded once, start to end');
    for (const row of answers) {
      const next = api.rows('hls', sessionId).find((r) => r.path === row.path && r.at >= row.answeredAt);
      assert.ok(next, `asked again after ${row.path}`);
      const gap = next.at - row.answeredAt;
      assert.ok(gap >= row.retryAfter * 1000 - 300 && gap <= row.retryAfter * 1000 + 1250, `polled at Retry-After ${row.retryAfter} s (${gap} ms)`);
    }
    // hls.js never saw these answers: its error controller holds nothing against the rung.
    const fragmentErrors = await app.page.evaluate(() => globalThis.snacksPlayerDebug.hls.levels.map((level) => level.fragmentError));
    assert.deepEqual(fragmentErrors, [0, 0, 0]);
  } finally {
    api.setCapacity(161, null);
    await player.close();
  }
});

test('a preparing wait that keeps the picture waiting 10 minutes ends in a card (Try again · Back), never the busy card before', { skip, timeout: 90_000 }, async () => {
  await player.installClocks();
  api.setCapacity(166, { 1080: { reason: 'preparing', leadMs: 3_600_000, estimate: false, answerAfterMs: 1_000 } });
  try {
    await player.play(166, 0);
    const line = await untilState(player, (s) => s.itemId === 166 && s.loadingText?.title === 'Preparing this part of the video…', { timeout: 15_000, label: 'the preparing line' });
    assert.equal(line.loadingText.text, null, 'no estimate, no number');
    // 9 minutes on the page's clock: still the line, no card (a busy run would have had its card after 150 s).
    await player.advance({ mono: 540_000 });
    await until(async () => (await player.state()).answers.length >= 2, { timeout: 15_000, label: 'another answer' });
    const nine = await player.state();
    assert.equal(nine.message, null);
    assert.equal(nine.loadingText?.title, 'Preparing this part of the video…');
    await player.advance({ mono: 61_000 });
    const card = await untilState(player, (s) => s.itemId === 166 && s.message, { timeout: 15_000, label: 'the card after 10 min' });
    assert.equal(card.message.title, 'This part of the video is taking too long to prepare');
  } finally {
    api.setCapacity(166, null);
    await player.close();
  }
});

test('the preparing card counts from when the picture started waiting: a prefetch answered `preparing` for minutes while the buffer played brings no card when the picture then stops', { skip, timeout: 120_000 }, async () => {
  await player.installClocks();
  try {
    // From 0:20 on every rung is being prepared (an hour's lead, no estimate): the first of those segments is asked as a
    // prefetch while the picture plays what is buffered before it.
    const preparing = { reason: 'preparing', leadMs: 3_600_000, estimate: false, answerAfterMs: 500, fromSegment: 10 };
    api.setCapacity(168, { 1080: preparing, 720: preparing, 480: preparing });
    await player.play(168, 0);
    await untilState(player, (st) => st.itemId === 168 && st.firstFrame && st.elementPlaying, { timeout: 30_000, label: 'playing' });
    await until(async () => (await player.state()).answers.some((x) => x.reason === 'preparing'), { timeout: 20_000, label: 'a prefetch answered preparing' });
    const playing = await player.state();
    assert.equal(playing.elementPlaying, true, 'the buffer still plays (the precondition)');
    // Ten minutes of that while the buffer plays (the page's clock), then the picture stops: the buffer is spent (a seek
    // inside what is buffered, near its end: no new request, only less to play).
    await player.advance({ mono: 600_000 });
    await until(async () => (await player.state()).answers.length >= playing.answers.length + 1, { timeout: 15_000, label: 'another preparing answer' });
    const end = await app.page.evaluate(() => { const v = document.querySelector('video.player-video'); return v.buffered.length ? v.buffered.end(v.buffered.length - 1) : 0; });
    assert.ok(end >= 10, `buffered to ${end} s (the precondition)`);
    await player.seekTo(end - 1.5);
    // (A card at once — the run's minutes counted — ends this wait too, and the assertion below names it.)
    const stopped = await untilState(player, (st) => (st.elementWaiting && st.loadingText) || st.message, { timeout: 30_000, label: 'the picture waiting on the preparing' });
    const answersAt = stopped.answers.length;
    await until(async () => { const st = await player.state(); return st.message || st.answers.length >= answersAt + 2; }, { timeout: 30_000, label: 'two more answers with the picture waiting (or a card)' });
    assert.equal((await player.state()).message, null, 'no card a moment into the picture\'s wait, whatever the prefetch\'s minutes');
    // Ten minutes of the picture waiting: the card.
    await player.advance({ mono: 601_000 });
    const card = await untilState(player, (st) => st.itemId === 168 && st.message, { timeout: 20_000, label: 'the card after 10 min of the picture waiting' });
    assert.equal(card.message.title, 'This part of the video is taking too long to prepare');
  } finally {
    api.setCapacity(168, null);
    await player.close();
  }
});

// ---- The preparing wait's row, its focus and its overrun ----

test('under a preparing wait the row offers Back alone — never "Try now" (a fresh session would start the decode again) — focused by keyboard and remote, taking the focus from a "Try now" that leaves (no focus lost); a wait that overruns what the server promised drops the number: "Taking longer than usual…"; Back closes the player', { skip, timeout: 150_000 }, async () => {
  await player.installClocks();
  try {
    await player.play(169, 0);
    await untilState(player, (s) => s.itemId === 169 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    // The 1080 rung locked: no step-down while the server holds the request without a word (the 8 s first-byte rule is Auto's).
    await player.pickQuality('1080p');
    await untilState(player, (s) => s.quality.locked === '1080', { timeout: 10_000, label: 'the 1080 rung locked' });
    await app.page.evaluate(() => { document.documentElement.dataset.input = 'keyboard'; });
    // From 1:20 on the 1080 rung is being prepared from a 45 s lead; each request is held 25 s before its answer — so: the
    // server's line with "Try now · Back" first, then `preparing` with ~20 s.
    api.setCapacity(169, { 1080: { reason: 'preparing', leadMs: 45_000, answerAfterMs: 25_000, fromSegment: 40 } });
    await player.seekTo(100); // segment 50
    const keyOf = () => app.page.evaluate(() => document.activeElement?.dataset?.focusKey ?? document.activeElement?.tagName ?? null);
    const row = () => app.page.evaluate(() => [...document.querySelectorAll('.player-wait-actions button')].map((b) => ({ key: b.dataset.focusKey, primary: b.classList.contains('btn-primary'), entry: b.hasAttribute('data-focus-entry'), autofocus: b.hasAttribute('data-autofocus') })));
    await untilState(player, (s) => s.itemId === 169 && s.loadingText?.title === 'Waiting for your Snacks server', { timeout: 15_000, interval: 50, label: 'the server\'s line (no answer yet)' });
    await until(async () => (await row()).length === 2, { timeout: 15_000, interval: 50, label: '"Try now · Back" after 10 s of it' });
    assert.equal(await keyOf(), 'player:wait-try', 'Try now has the focus (keyboard; OK = Try now)');
    // Every frame from here to the answer: where the focus is.
    await app.page.evaluate(() => {
      const keys = [];
      globalThis.__focusFrames = keys;
      const take = () => { if (globalThis.__focusFrames === keys) keys.push(document.activeElement?.dataset?.focusKey ?? document.activeElement?.tagName ?? null); };
      const frame = () => { take(); if (globalThis.__focusFrames === keys) requestAnimationFrame(frame); };
      requestAnimationFrame(frame);
      globalThis.__focusFramesTimer = setInterval(take, 16);
    });
    const prepared = await untilState(player, (s) => s.itemId === 169 && s.loadingText?.title === 'Preparing this part of the video…', { timeout: 30_000, interval: 50, label: 'the `preparing` answer' });
    assert.match(prepared.loadingText.text ?? '', /^About \d+ s$/, 'the server\'s figure, at first');
    await until(async () => (await row()).length === 1, { timeout: 3000, interval: 25, label: 'Try now withdrawn' });
    await sleep(300);
    const keys = await app.page.evaluate(() => { const taken = globalThis.__focusFrames; globalThis.__focusFrames = null; clearInterval(globalThis.__focusFramesTimer); return taken; });
    assert.deepEqual(await row(), [{ key: 'player:wait-back', primary: true, entry: true, autofocus: false }], 'Back alone: the row\'s entry and primary — never focused by itself (the owner\'s call: OK must never quit the film)');
    assert.notEqual(await keyOf(), 'player:wait-back', 'the focus did NOT go to Back');
    assert.deepEqual(keys.filter((key) => key === 'player:wait-back'), [], `Back never had the focus by itself (${keys.length} frames)`);
    // The overrun: 41 s on the page's clock past the answer (it is still fresh: < 45 s) — 21 s past the 20 s it promised.
    await player.advance({ mono: 41_000 });
    const longer = await untilState(player, (s) => s.loadingText?.text === 'Taking longer than usual…' || s.message, { timeout: 5000, interval: 50, label: 'the number dropped' });
    assert.deepEqual(longer.loadingText, { title: 'Preparing this part of the video…', text: 'Taking longer than usual…' }, 'not "About 1 s" for ever');
    assert.equal(longer.message, null);
    assert.deepEqual(await row(), [{ key: 'player:wait-back', primary: true, entry: true, autofocus: false }], 'still Back alone');
    // OK with nothing focused: the film stays (a toggle, never Back).
    await app.page.keyboard.press('Enter');
    await sleep(500);
    assert.equal((await player.state()).open, true, 'OK did not quit the film');
    assert.notEqual(await keyOf(), 'player:wait-back');
    // The remote (TV mode, a D-pad press through CDP): the first arrow press reaches Back — no other stop on the way.
    await app.page.evaluate(() => document.documentElement.setAttribute('data-tv', ''));
    const cdp = await app.page.context().newCDPSession(app.page);
    await app.page.evaluate(() => {
      const keys = [];
      globalThis.__dpadFrames = keys;
      const take = () => { if (globalThis.__dpadFrames === keys) keys.push(document.activeElement?.dataset?.focusKey ?? document.activeElement?.tagName ?? null); };
      const frame = () => { take(); if (globalThis.__dpadFrames === keys) requestAnimationFrame(frame); };
      requestAnimationFrame(frame);
    });
    await cdp.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40, nativeVirtualKeyCode: 40 });
    await cdp.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40, nativeVirtualKeyCode: 40 });
    await until(async () => (await keyOf()) === 'player:wait-back', { timeout: 2000, interval: 16, label: 'the first D-pad press: Back' });
    await sleep(300);
    const path = await app.page.evaluate(() => { const taken = globalThis.__dpadFrames; globalThis.__dpadFrames = null; return taken; });
    const stops = [...new Set(path)];
    assert.deepEqual(stops.filter((key) => key !== 'player:wait-back' && /^player:/.test(key ?? '')), [], `no other player control lit on the way (${JSON.stringify(stops)})`);
    assert.equal((await player.state()).open, true, 'the arrow only moved the focus');
    await app.page.evaluate(() => document.documentElement.removeAttribute('data-tv'));
    await cdp.detach().catch(() => {});
    assert.equal(await keyOf(), 'player:wait-back', 'the focus stayed where the arrow put it');
    await app.page.keyboard.press('Enter'); // OK on Back, now that the viewer put the focus there
    await untilState(player, (s) => !s.open, { timeout: 5000, label: 'the player closed' });
  } finally {
    api.setCapacity(169, null);
    await app.page.evaluate(() => { delete document.documentElement.dataset.input; });
    await player.close();
  }
});
