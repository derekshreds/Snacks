// The server's `no_encoder` answers, in real Electron with the real
// hls.js against the in-process fake of the media API (tests/shell-fixtures/media-api.cjs; its far-keyframe 1080p film has a
// real ladder of renditions, 1080 / 720 / 480, and scripted answers per rung): `no_encoder` removes the rung at once, the
// Quality panel no longer lists it; on every rung, the "encoders offline" card · on every rung while playing, no dead end:
// "encoders are offline · Trying again in N s", the session made again by itself, Try now offered — each re-make waiting
// longer (5, 10, 20 s), a new episode after the video flowed starting at 5 s again (the master's `no_encoder` card:
// tests/player-master-electron.test.mjs).
// (The capacity cases are split by theme into player-capacity-, player-preparing- and player-noencoder-electron.test.mjs: in
// one file they would be the whole of `check:player`'s wall time.)
// Each case is its own title (163, 164, 167, 191, 192). Needs ffmpeg for the synthetic media.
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

/** The Quality panel's row labels, as the viewer sees them. */
async function qualityRows() {
  await app.page.evaluate(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openQuality(document.querySelector('.player-bottom button[aria-label="Quality"]') ?? document.body)));
  const rows = await until(() => app.page.evaluate(() => {
    const options = [...document.querySelectorAll('.player-option')].filter((x) => !x.closest('[data-closing],[inert]'));
    return options.length ? options.map((x) => x.textContent.replace(/\s+/g, ' ').trim()) : null;
  }), { timeout: 5000, label: 'the Quality panel' });
  await app.page.evaluate(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
  return rows;
}

test('no_encoder: the rung leaves the session at once, the Quality panel no longer offers it; on every rung, the "encoders offline" card', { skip, timeout: 90_000 }, async () => {
  api.setCapacity(163, { 1080: { reason: 'no_encoder' } });
  try {
    await player.play(163, 0);
    const s = await untilState(player, (st) => st.itemId === 163 && st.firstFrame && st.elementPlaying, { timeout: 20_000, label: 'playing without the 1080' });
    assert.deepEqual(s.removedRungs, ['1080']);
    assert.deepEqual(s.levels, ['480', '720'], 'hls.js no longer has the rung');
    assert.deepEqual(s.steps.map(({ reason }) => reason), ['no_encoder']);
    // The step-down's target is the rung below, at once (what Auto then plays is hls.js's estimate: on a heavily loaded
    // machine it can choose 480 next).
    assert.equal(s.levels[s.steps[0].to], '720', 'stepped down to the rung below, at once');
    assert.ok(['720', '480'].includes(s.quality.playing), `playing what is left (${s.quality.playing})`);
    const rows = await qualityRows();
    assert.ok(!rows.some((row) => row.startsWith('1080p')), `no 1080p row: ${rows.join(' | ')}`);
    assert.ok(rows.some((row) => row.startsWith('720p')) && rows.some((row) => row.startsWith('480p')));
    const answered = videoRows('capacity', s.sessionId).filter((row) => variantOf(row.path) === '1080');
    assert.ok(answered.length >= 1);
    const after = videoRows('hls', s.sessionId).filter((row) => variantOf(row.path) === '1080' && row.at > answered.at(-1).answeredAt + 50);
    assert.deepEqual(after.map((row) => row.path), [], 'never asked again');
  } finally {
    api.setCapacity(163, null);
    await player.close();
  }
  // On every rung: the session is made again by itself while encoding may come back (its own case below);
  // after 10 minutes of that, the card (Try again · Back).
  await player.installClocks();
  api.setCapacity(164, { 1080: { reason: 'no_encoder' }, 720: { reason: 'no_encoder' }, 480: { reason: 'no_encoder' } });
  try {
    await player.play(164, 0);
    await untilState(player, (s) => s.itemId === 164 && /Trying again in/.test(s.loadingText?.text ?? ''), { timeout: 20_000, label: 'the countdown, no card' });
    await player.advance({ mono: 601_000 });
    const card = await untilState(player, (s) => s.itemId === 164 && s.message, { timeout: 40_000, label: 'the card' });
    assert.equal(card.message.title, "Your Snacks server's encoders are offline");
  } finally {
    api.setCapacity(164, null);
    await player.close();
  }
});

test('no_encoder on every rung while playing: no dead end — "encoders are offline · Trying again in N s", the session made again by itself, Try now offered meanwhile; it plays again once encoding is back, with no press', { skip, timeout: 120_000 }, async () => {
  try {
    await player.play(167, 0);
    const a = await untilState(player, (st) => st.itemId === 167 && st.firstFrame && st.elementPlaying, { timeout: 20_000, label: 'playing' });
    // Encoding goes offline: every rung answers no_encoder, and a create would be refused the same way (admission).
    api.setAdmission({ reason: 'no_encoder', retryAfter: 5 });
    api.setCapacity(167, { 1080: { reason: 'no_encoder' }, 720: { reason: 'no_encoder' }, 480: { reason: 'no_encoder' } });
    await player.seekTo(150); // past what is buffered: the next requests meet it
    const cards = [];
    const waiting = await untilState(player, (st) => {
      if (st.message) cards.push(st.message.title);
      return st.loadingText && /encoders are offline/i.test(st.loadingText.title) && /Trying again in \d+ s/.test(st.loadingText.text ?? '');
    }, { timeout: 20_000, interval: 50, label: 'the offline line with its countdown' });
    assert.deepEqual(cards, [], 'no card: it tries again by itself');
    assert.equal(waiting.message, null);
    const ended = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the session that can make nothing ended' });
    // With its position: the DELETE carries it, unless the seek's own report had already stored it there (the release rule
    // leaves out a position the server holds, so the DELETE's alone would fail whenever the seek's report was stored
    // first). Either way the server holds the place the picture waited at.
    const stored = api.rows('progress', a.sessionId).filter((row) => row.at <= ended.at && row.saved).at(-1);
    const kept = Number.isFinite(ended.positionSeconds) ? ended.positionSeconds : stored?.body?.positionSeconds;
    assert.ok(Number.isFinite(ended.positionSeconds) || Math.abs(stored?.body?.positionSeconds - 150) < 2, `the DELETE with its position, or the seek's report stored there (${JSON.stringify({ delete: ended.positionSeconds, stored: stored?.body })})`);
    assert.ok(Math.abs(kept - 150) < 2, `the place the picture waited at (${kept})`);
    assert.ok(Math.abs(api.stateOf(167).positionSeconds - 150) < 2, `stored on the server (${api.stateOf(167).positionSeconds})`);
    // A re-create while encoding is still off is refused (503 no_encoder): the countdown goes on.
    await until(() => api.rows('create').some((row) => row.at > a.t && row.body?.itemId === 167 && row.status === 503 && row.reason === 'no_encoder'), { timeout: 20_000, label: 'a re-create refused while offline' });
    await until(() => app.page.evaluate(() => Boolean(document.querySelector('.player-wait-actions button'))), { timeout: 20_000, label: 'Try now offered meanwhile' });
    assert.equal((await player.state()).message, null);
    // Encoding is back: the next attempt plays, without a press.
    api.setAdmission(null);
    api.setCapacity(167, null);
    const back = await untilState(player, (st) => st.itemId === 167 && st.sessionId !== a.sessionId && st.elementPlaying && st.t > 150, { timeout: 45_000, label: 'playing again by itself' });
    assert.equal(back.message, null);
  } finally {
    api.setAdmission(null);
    api.setCapacity(167, null);
    await player.close();
  }
});

// ---- The no_encoder recovery's details: the backoff, and a new episode ----

const NO_ENCODER = { 1080: { reason: 'no_encoder' }, 720: { reason: 'no_encoder' }, 480: { reason: 'no_encoder' } };
/** The countdown's number on screen ("Trying again in N s"), or null. */
const countdown = (st) => Number(/Trying again in (\d+) s/.exec(st?.loadingText?.text ?? '')?.[1] ?? NaN);

test('no_encoder on every rung, encoders not back: each automatic re-make waits longer — 5 s, then 10, then 20 (the countdown backs off, recovery.js busyRetryDelay)', { skip, timeout: 120_000 }, async () => {
  try {
    // Every rung of every session answers no_encoder; a create is admitted (the server lists the title), so each re-make is
    // a session that meets it again: a new spell of the same run, its countdown the next step of the backoff.
    api.setCapacity(191, NO_ENCODER);
    await player.play(191, 0);
    const starts = []; // the first number of each countdown (a countdown counts down; a higher number is a new one)
    let last = NaN;
    await untilState(player, (st) => {
      const n = countdown(st);
      if (Number.isFinite(n) && !(n <= last)) starts.push(n);
      if (Number.isFinite(n)) last = n;
      assert.equal(st.message, null, `no card meanwhile (${JSON.stringify(st.message)})`);
      return starts.length >= 3;
    }, { timeout: 60_000, interval: 100, label: 'three countdowns' });
    // (A poll can miss a countdown's first second on a loaded machine: each start is read as "more than the step before".)
    assert.ok(starts[0] >= 4 && starts[0] <= 5, `the first: 5 s (${starts})`);
    assert.ok(starts[1] > 5 && starts[1] <= 10, `the second: 10 s (${starts})`);
    assert.ok(starts[2] > 10 && starts[2] <= 20, `the third: 20 s (${starts})`);
    assert.ok(api.rows('create').filter((row) => row.body?.itemId === 191 && row.status === 200).length >= 3, 'each one a re-made session');
  } finally {
    api.setCapacity(191, null);
    await player.close();
  }
});

test('no_encoder again after the video flowed is a new episode: its countdown starts at 5 s again and its 10 minutes count from then, not from the first episode\'s start', { skip, timeout: 120_000 }, async () => {
  await player.installClocks();
  try {
    api.setCapacity(192, NO_ENCODER);
    await player.play(192, 0);
    await untilState(player, (st) => Number.isFinite(countdown(st)), { timeout: 20_000, label: 'the first episode\'s countdown' });
    api.setCapacity(192, null); // encoding is back: the countdown's re-make plays, the video flows
    await untilState(player, (st) => st.itemId === 192 && st.firstFrame && st.elementPlaying && !Number.isFinite(countdown(st)), { timeout: 30_000, label: 'playing again' });
    // Eleven minutes on the page's clock: more than the 10 minutes after which the FIRST episode would end in the card.
    await player.advance({ mono: 660_000 });
    api.setCapacity(192, NO_ENCODER);
    await player.seekTo(150); // past what is buffered: the next requests meet it
    // (The countdown runs on the session that met it, ended and halted until the re-make: the same session id as before.)
    const second = await untilState(player, (st) => Number.isFinite(countdown(st)) || st.message, { timeout: 30_000, label: 'the second episode\'s countdown (or a card)' });
    assert.equal(second.message, null, 'no card: a new episode, not the first one\'s ten minutes');
    assert.ok(countdown(second) <= 5, `its countdown starts at 5 s again (${second.loadingText?.text})`);
  } finally {
    api.setCapacity(192, null);
    await player.close();
  }
});
