// The link meter behind the slow-link cap, in real Electron against the in-process fake of the media API
// (tests/shell-fixtures/media-api.cjs: Direct Play files over a scripted link). The meter reads the buffered end's growth
// over a slow spell; what it must not read is the buffer moving for other reasons. The cap's value is the evidence.
//   A seek in a slow spell starts the reading again: the cap is the link's, not the seek's jump · the viewer's pause in a
//   slow spell starts it again too: what the buffer did while paused (here the link was fast a moment) is not the spell's
//   · a new spell after a minute of healthy playing reads the link afresh, not averaged with the healthy minute · a load
//   the player starts (after an access hold) starts it again: the hold is not the link's.
// Each case is its own title and its own link. The page's monotonic clock is under the test's hand (the stall window's
// minute). Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState } from './shell-fixtures/player-wiring.mjs';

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
  await player.installClocks();
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const stalledBy = (tally) => tally.count >= STALL_WAITS || tally.ms >= STALL_WAIT_MS;
const link = 1_000_000;

/**
 * Begins a slow spell on `itemId` for certain: a 300 kb/s link makes its first counting wait ≈ 5 s long, so the meter
 * anchors a second into it (its debug view) — the player looks once a second — short of a stall (one wait, under 6 s).
 * Then `next` (bit/s, just under the file's 2.3 Mb/s) plays on with the buffer draining slowly: a long stretch of playing
 * inside the spell (its wait counted, in the window), for the event under test.
 */
async function beginSpell(itemId, next = 2_000_000) {
  api.setLink({ bps: 300_000, freeBytes: 300_000 });
  await player.play(itemId, 0);
  await untilState(player, (s) => s.itemId === itemId && s.firstFrame && s.stall?.anchored && !stalledBy(s.stall.tally) && !s.stall.asked,
    { timeout: 30_000, interval: 50, label: 'a slow spell begun (the meter anchored), short of a stall' });
  api.setLink({ bps: next });
  return untilState(player, (s) => s.itemId === itemId && s.elementPlaying && s.stall?.anchored && s.stall.tally.count >= 1 && !stalledBy(s.stall.tally) && !s.stall.asked,
    { timeout: 30_000, interval: 50, label: 'playing between the waits of the spell, short of a stall' });
}

/** The cap the player asks (its PATCH). */
async function capOf(t, label) {
  const asked = await until(async () => { const s = await player.state(); return s.stall?.asked ? s : null; }, { timeout: 30_000, interval: 100, label: `the cap asked (${label})` });
  const patch = await until(() => api.rows('patch', asked.sessionId)[0], { timeout: 5000, label: 'the PATCH at the fake' });
  t.diagnostic(`${label}: cap ${patch.body.maxBitrate} b/s (${(patch.body.maxBitrate / link).toFixed(3)} × the link)`);
  return patch.body.maxBitrate;
}

test('a seek in a slow spell starts the link\'s reading again: the cap is the link\'s, not the seek\'s jump', { skip, timeout: 60_000 }, async (t) => {
  try {
    const between = await beginSpell(136);
    // 25 s ahead, past the buffer, on a 1 Mb/s link: the buffered end jumps; the waits after the seek are the seek's for
    // 2 s, then the link's — in the same spell (the wait before is in the window), so only the seek's own restart keeps
    // the jump (and the slower start) out of the reading.
    api.setLink({ bps: link });
    await player.seekTo(between.t + 25);
    const cap = await capOf(t, 'after the seek');
    assert.ok(cap >= 0.6 * link && cap <= 0.95 * link, `0.6–0.95 × the link (${cap})`);
  } finally {
    await player.close();
    api.setLink({ bps: null });
  }
});

test('the viewer\'s pause in a slow spell starts the link\'s reading again: what the buffer did while paused is not the spell\'s', { skip, timeout: 60_000 }, async (t) => {
  try {
    await beginSpell(137);
    // The viewer pauses; meanwhile the link is fast for a second (the buffer grows ≈ 2.5 s of the file), then 1 Mb/s.
    await player.toggle();
    await until(async () => (await player.state()).paused, { label: 'paused' });
    api.setLink({ bps: 6_000_000 });
    await new Promise((resolve) => setTimeout(resolve, 1000));
    api.setLink({ bps: link });
    await player.toggle();
    const cap = await capOf(t, 'after the pause');
    assert.ok(cap >= 0.6 * link && cap <= 0.95 * link, `0.6–0.95 × the link (${cap})`);
  } finally {
    await player.close();
    api.setLink({ bps: null });
  }
});

test('a new slow spell after a minute of healthy playing reads the link afresh, not averaged with that minute', { skip, timeout: 90_000 }, async (t) => {
  try {
    // A first spell, begun (the meter anchored), its wait counted, short of a stall.
    await beginSpell(138);
    // The link recovers (3 Mb/s, more than the file's 2.3): playing again, for a minute (the page's clock moves on).
    api.setLink({ bps: 3_000_000 });
    await until(async () => { const s = await player.state(); return s.elementPlaying && s.ahead >= 1.5 ? s : null; }, { timeout: 20_000, label: 'healthy again' });
    await player.advance({ mono: 61_000 });
    const healthy = await player.state();
    assert.equal(healthy.stall.tally.ms, 0, 'the first spell is out of the stall window (the precondition)');
    // Slow again: a new spell, read on its own.
    api.setLink({ bps: link });
    const cap = await capOf(t, 'the new spell');
    assert.ok(cap >= 0.6 * link && cap <= 0.95 * link, `0.6–0.95 × the link (${cap})`);
  } finally {
    await player.close();
    api.setLink({ bps: null });
  }
});

test('a load the player starts after an access hold in a slow spell starts the link\'s reading again: the hold\'s seconds are not the link\'s', { skip, timeout: 90_000 }, async (t) => {
  const access = (call) => app.page.evaluate((name) => import('/js/core/access.js').then((m) => { m.access[name]({ pin: true }); }), call);
  try {
    const between = await beginSpell(149);
    // The profile's access is renewed through the PIN pad while the spell goes on (a silent refresh does not touch a live
    // session): the session halts, then reloads at its place (no new session). The hold lasts 25 s by the page's clock — inside the stall window, so the spell's wait before it still
    // counts and the waits after it belong to the same spell (no fresh spell would start the reading again by itself).
    await access('hold');
    await untilState(player, (s) => s.paused && !s.elementPlaying, { label: 'held' });
    await player.advance({ mono: 25_000 });
    api.setLink({ bps: link });
    await access('restore');
    const back = await untilState(player, (s) => s.elementPlaying && s.t > between.t, { timeout: 20_000, label: 'playing again after the hold' });
    assert.equal(back.sessionId, between.sessionId, 'the same session, reloaded (the precondition)');
    assert.ok(back.stall.tally.count >= 1, `the spell's wait before the hold still in the window (the precondition; ${JSON.stringify(back.stall.tally)})`);
    const cap = await capOf(t, 'after the hold');
    assert.ok(cap >= 0.6 * link && cap <= 0.95 * link, `0.6–0.95 × the link (${cap})`);
  } finally {
    await player.close();
    api.setLink({ bps: null });
  }
});
