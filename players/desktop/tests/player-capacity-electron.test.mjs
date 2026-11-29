// The server's capacity answers, with their reasons, in real Electron with the
// real hls.js against the in-process fake of the media API (tests/shell-fixtures/media-api.cjs; its far-keyframe 1080p film
// has a real ladder of renditions, 1080 / 720 / 480, and scripted answers per rung, as the server gives them —
// PlaybackController Outcome, PlaybackScheduler.Requests): a `busy` rung is left at once with little buffered, and Auto
// climbs back into it once its block ends (hls.js never saw an error, so it holds no penalty against the rung)
// · Playback info names the producer from X-Snacks-Producer, and splits the session start into app, server and
// the server's own create time · Try now while encoders stay off never trips the breaker of automatic re-makes · a busy
// server answering a paused film's buffer-ahead requests brings no card.
// `preparing`: tests/player-preparing-electron.test.mjs; `no_encoder`: tests/player-noencoder-electron.test.mjs.
// (The capacity cases are split by theme into player-capacity-, player-preparing- and player-noencoder-electron.test.mjs: in
// one file they would be the whole of `check:player`'s wall time.)
// Each case is its own title (162, 165, 193, 194). Needs ffmpeg for the synthetic media.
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

test('a busy rung is left at once with little buffered, and Auto climbs back into it once its block ends — hls.js holds no penalty against it', { skip, timeout: 90_000 }, async () => {
  await player.installClocks();
  api.setCapacity(162, { 1080: { reason: 'busy', holdMs: 1_500 } });
  try {
    await player.play(162, 0);
    const stepped = await untilState(player, (s) => s.itemId === 162 && s.steps.length >= 1 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'stepped down and playing' });
    assert.deepEqual(stepped.steps.map(({ reason }) => reason), ['answer']);
    assert.equal(stepped.answers[0].reason, 'busy');
    assert.notEqual(stepped.quality.playing, '1080');
    // The server can make the rung again, and its block (60 s) ends: the page's clock moves on. hls.js has ~110 s of the
    // 720 buffered (its goal on a fast link); a seek past it makes the next fragment Auto's choice at once.
    api.setCapacity(162, null);
    await player.advance({ wall: 61_000 });
    const auto = await app.page.evaluate(() => globalThis.snacksPlayerDebug.hls.nextAutoLevel);
    assert.equal(auto, 2, 'Auto chooses the 1080 again once its block ends');
    await player.seekTo(150);
    const back = await untilState(player, (s) => s.itemId === 162 && s.quality.playing === '1080', { timeout: 30_000, label: 'Auto back on the 1080' });
    assert.equal(back.message, null);
    const segments = videoRows('segment', back.sessionId).map((row) => variantOf(row.path));
    assert.ok(segments.lastIndexOf('1080') > segments.indexOf('720'), `the 1080 served again after the 720: ${segments.join(',')}`);
  } finally {
    api.setCapacity(162, null);
    await player.close();
  }
});

test('Playback info names the producer of the segment on screen from X-Snacks-Producer', { skip, timeout: 60_000 }, async () => {
  api.setCapacity(165, { producers: { 1080: 'node-1a2b3c4d', 720: 'node-1a2b3c4d', 480: 'node-1a2b3c4d' } });
  try {
    await player.play(165, 0);
    await untilState(player, (s) => s.itemId === 165 && s.firstFrame && s.elementPlaying && s.t > 1, { timeout: 20_000, label: 'playing' });
    await app.page.evaluate(() => import('/js/player/player.js').then((m) => m.getPlayer().h.toggleStats?.() ?? globalThis.snacksPlayerDebug.state));
    const made = await until(() => app.page.evaluate(() => {
      const p = globalThis.snacksPlayerDebug.state;
      if (!p.stats) return null;
      return p.statsRows?.find((row) => row.label === 'Made by')?.value ?? null;
    }), { timeout: 5000, label: 'the Made by row' });
    assert.match(made, /^node-1a2b3c4d · since \d+:\d\d$/);
  } finally {
    api.setCapacity(165, null);
    await player.close();
  }
});

test('Playback info splits the session start into app, server and the server\'s own create time (its Server-Timing through the shell\'s proxy)', { skip, timeout: 60_000 }, async () => {
  api.setCapacity(165, { producers: { 1080: 'node-1a2b3c4d', 720: 'node-1a2b3c4d', 480: 'node-1a2b3c4d' } });
  try {
    await player.play(165, 0);
    await untilState(player, (s) => s.itemId === 165 && s.firstFrame && s.elementPlaying && s.t > 1, { timeout: 20_000, label: 'playing' });
    await app.page.evaluate(() => import('/js/player/player.js').then((m) => m.getPlayer().h.toggleStats?.() ?? globalThis.snacksPlayerDebug.state));
    const rows = await until(() => app.page.evaluate(() => {
      const p = globalThis.snacksPlayerDebug.state;
      const start = p.stats ? p.statsRows?.find((row) => row.label === 'Session start')?.value : null;
      return start ? { start, master: p.statsRows.find((row) => row.label === 'Master')?.value ?? null } : null;
    }), { timeout: 5000, label: 'the Session start row' });
    assert.match(rows.start, /^answered in \d+ ms \(app \d+ · server \d+, its own: create \d+\)$/, 'the stub\'s create;dur= (PlaybackController) reached the row');
    assert.match(rows.master ?? '', /^first byte \d+ ms \(app \d+ · server \d+\)/, 'a master without the server\'s own entries: the proxy\'s split alone');
  } finally {
    api.setCapacity(165, null);
    await player.close();
  }
});

// ---- The no_encoder recovery's breaker and the busy card's guard on the loader's path ----

const NO_ENCODER = { 1080: { reason: 'no_encoder' }, 720: { reason: 'no_encoder' }, 480: { reason: 'no_encoder' } };
/** The countdown's number on screen ("Trying again in N s"), or null. */
const countdown = (st) => Number(/Trying again in (\d+) s/.exec(st?.loadingText?.text ?? '')?.[1] ?? NaN);

test('Try now, pressed whenever it is offered while encoders stay off: four re-makes within a minute never trip the breaker meant for automatic ones ("Playback keeps stopping") — each is a fresh try', { skip, timeout: 180_000 }, async () => {
  // The breaker counts re-makes within 60 s of the page's wall clock (player.js #recreate, Date.now). Try now comes only
  // under a wait 10 s on screen, so four re-makes take over a minute of real time; the page's wall clock is held still
  // across them (installClocks: set back by the real time each step took — a clock set back, nothing else moves), so all
  // four fall inside the breaker's minute on the clock it reads. Put back at the end.
  await player.installClocks();
  let held = 0;
  try {
    api.setCapacity(193, NO_ENCODER);
    const since = Date.now();
    await player.play(193, 0);
    const remade = () => api.rows('create').filter((row) => row.at >= since && row.body?.itemId === 193 && row.status === 200).length - 1;
    const pageNow = () => app.page.evaluate(() => Date.now());
    const remadeAt = [];
    let mark = Date.now();
    while (remade() < 4) {
      const before = remade();
      const pressed = await until(async () => {
        const st = await player.state();
        assert.ok(!/keeps stopping/i.test(st.message?.title ?? ''), `the breaker tripped after ${remade()} re-makes (${st.message?.title})`);
        if (remade() > before) return 'countdown';
        return app.page.evaluate(() => { const b = document.querySelector('.player-wait-actions button[data-focus-key="player:wait-try"]'); if (!b) return null; b.click(); return 'try now'; });
      }, { timeout: 40_000, interval: 100, label: 'Try now (or the countdown\'s re-make)' });
      if (pressed === 'try now') await until(() => remade() > before, { timeout: 15_000, label: 'the session made again' });
      remadeAt.push(await pageNow());
      // Hold the page's wall clock where it was at the last re-make.
      const step = Date.now() - mark;
      await player.advance({ wall: -step });
      held += step;
      mark = Date.now();
    }
    assert.ok(remadeAt.at(-1) - remadeAt[0] < 60_000, `four re-makes within a minute of the page's clock (${remadeAt.map((at) => at - remadeAt[0])}) — the precondition`);
    const st = await untilState(player, (s) => Number.isFinite(countdown(s)) || s.message, { timeout: 20_000, label: 'the next countdown (or a card)' });
    assert.equal(st.message, null, `no card: still trying by itself (${st.message?.title})`);
  } finally {
    await player.advance({ wall: held }).catch(() => {});
    api.setCapacity(193, null);
    await player.close();
  }
});

test('a busy server answering the buffer-ahead requests of a PAUSED film brings no card, however long the run — the busy card needs the picture waiting (the loader\'s path)', { skip, timeout: 120_000 }, async () => {
  await player.installClocks();
  try {
    // From 0:20 on every rung is busy (held 0.3 s, then 503 busy, Retry-After 2): what plays before it is served. The viewer
    // watches one rung (the profile's quality: 1080p, locked at the load) — a locked rung is asked again, never stepped
    // down, so the busy run goes on uninterrupted while paused (in Auto a step-down buffers a lower rung's fragments, and
    // each buffered fragment starts the run again).
    const busy = { reason: 'busy', holdMs: 300, fromSegment: 10 };
    api.setCapacity(194, { 1080: busy, 720: busy, 480: busy });
    await app.page.evaluate(() => import('/js/core/shell.js').then((m) => m.shell.prefs.set({ profile: { quality: '1080' } })));
    await player.play(194, 0);
    await untilState(player, (st) => st.itemId === 194 && st.firstFrame && st.elementPlaying, { timeout: 30_000, label: 'playing' });
    await player.toggle();
    await untilState(player, (st) => st.paused && !st.elementPlaying, { timeout: 5000, label: 'paused' });
    const first = await until(async () => { const st = await player.state(); return st.answers.some((x) => x.reason === 'busy') ? st : null; }, { timeout: 30_000, label: 'a buffer-ahead request answered busy while paused' });
    assert.equal(first.elementWaiting, false, 'the picture does not wait: the viewer paused (the precondition)');
    // More than BUSY_CARD_MS (150 s) of that run on the page's clock, then more answers — taken after the advance (an answer
    // the page took before it is not 150 s into the run).
    await player.advance({ mono: 151_000 });
    const taken = (await player.state()).answers.length;
    const seen = await until(async () => { const x = await player.state(); return x.message || x.answers.length >= taken + 2 ? x : null; }, { timeout: 20_000, label: 'two more busy answers after the 150 s (or a card)' });
    assert.equal(seen.message, null, `no card for a paused viewer (${JSON.stringify(seen.message)})`);
    const late = seen.answers.slice(taken - seen.answers.length);
    assert.ok(late.length >= 2 && late.every((x) => x.reason === 'busy'), `busy answers after the 150 s (the precondition: ${JSON.stringify(late.map((x) => x.reason))})`);
    const st = await player.state();
    assert.equal(st.message, null, `no card for a paused viewer (${JSON.stringify(st.message)})`);
    assert.equal(st.paused, true);
    assert.deepEqual(st.steps, [], 'one rung all along (the precondition)');
  } finally {
    api.setCapacity(194, null);
    await app.page.evaluate(() => import('/js/core/shell.js').then((m) => m.shell.prefs.set({ profile: { quality: 'auto' } }))).catch(() => {});
    await player.close();
  }
});
