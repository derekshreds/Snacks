// Edge cases of session replacement and lapses, and of the changes held across them, in real Electron against the in-process
// fake of the media API (tests/shell-fixtures/media-api.cjs, heartbeat 2 s, lease 5 s). Each case drives the real player to
// the behaviour it pins:
//   two changes held while the session is replaced: the later wins · a quality held while a lapse is checked goes into the
//   create · an image subtitle (burn-in) chosen then too · a refused audio PATCH puts state and panel back · the
//   idle timer that fires while the wall clock is short of its due re-arms, never releases early · an admin stop of the
//   410-replaced session, arriving late, stops the replacement · a lost userState.changed: the lapse's fresh read decides ·
//   the version retry keeps the viewer's tracks · a client-side lock after the replacement made when a quality PATCH meets
//   the end is what the next 410 asks · a refused quality PATCH is not asked again by the next lapse · a quality chosen
//   during a plain recreate is applied and the panel says so.
// Each case is its own title (173–184). Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi({ heartbeatSeconds: 2, leaseMs: 5000, sweepMs: 500 });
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

const creates = (itemId, since = 0) => api.rows('create').filter((row) => row.at >= since && row.body?.itemId === itemId);
const untilReplaced = (old, label = 'the replacement playing') => untilState(player, (s) => s.sessionId && s.sessionId !== old && s.firstFrame && s.elementPlaying, { timeout: 20_000, label });

function reset() {
  api.releaseProgress();
  api.dropEvents([]);
  api.delays.create = 0;
  api.delays.item = 0;
}

/** A panel's rows ({ label, hint, checked }) as the viewer sees them: `open` is the player handler that opens it. */
async function panel(open, button) {
  await app.page.evaluate(([name, label]) => import('/js/player/player.js').then((m) => m.getPlayer().h[name](document.querySelector(`.player-bottom button[aria-label="${label}"]`) ?? document.body)), [open, button]);
  const rows = await until(() => app.page.evaluate(() => {
    const options = [...document.querySelectorAll('.player-option')].filter((o) => !o.closest('[data-closing], [inert]'));
    return options.length ? options.map((o) => ({ label: o.querySelector('.player-option-label')?.textContent.trim() ?? o.textContent.replace(/\s+/g, ' ').trim(), hint: o.querySelector('.player-option-hint')?.textContent.trim() ?? null, checked: o.getAttribute('aria-checked') === 'true' })) : null;
  }), { timeout: 5000, label: 'the panel' });
  await app.page.evaluate(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
  await until(() => app.page.evaluate(() => !document.querySelector('.player-option')), { timeout: 3000, label: 'the panel gone' });
  return rows;
}

/** The session ends unseen (its event lost); the lapse is checked with the server, slowly (2 s), before the replacement. */
async function lapseChecked(itemId, sessionId) {
  api.dropEvents(['session.ended']);
  api.delays.item = 2000;
  const ended = Date.now();
  api.endSession(sessionId, 'expired', { silent: true });
  const read = await until(() => api.rows('item').find((row) => row.itemId === itemId && row.at >= ended), { timeout: 8000, label: 'the lapse checked with the server' });
  assert.deepEqual(creates(itemId, ended), [], 'the replacement waits for that answer (the precondition)');
  return { ended, read };
}

test('two changes held while a plain recreate replaces the session: the later one is what the replacement gets', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(173, 20);
    const a = await untilPlaying(player, 173, 20.3);
    api.delays.create = 4000;
    const restarted = Date.now();
    api.restart();
    const recreate = await until(() => creates(173, restarted)[0], { timeout: 8000, label: 'the replacement\'s create on its way' });
    assert.equal(recreate.body.audioIndex, 1, 'it left with English (the precondition)');
    await player.pickTrack('Audio', 'French');
    await untilState(player, (s) => s.audioIndex === 2, { timeout: 5000, label: 'French chosen (held for the replacement)' });
    await player.pickTrack('Audio', 'English');
    const b = await untilReplaced(a.sessionId);
    await sleep(1500);
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= restarted && row.body?.audioIndex === 2).map((row) => row.body), [], 'French, overruled, is never asked');
    const st = await player.state();
    assert.equal(st.sessionId, b.sessionId);
    assert.equal(st.audioIndex, 1, 'English plays: the later choice');
    assert.equal(api.session(b.sessionId).audioIndex, 1);
  } finally {
    reset();
    await player.close();
  }
});

test('a quality chosen while a lapse is checked goes into the replacement\'s create: Original on a recording', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(181, 10);
    const a = await untilPlaying(player, 181, 10.3);
    assert.equal(a.method, 'transcode', 'a recording: no Original in its master (the precondition)');
    const { read } = await lapseChecked(181, a.sessionId);
    await player.pickQuality('Original');
    const create = await until(() => creates(181, read.at)[0], { timeout: 8000, label: 'the replacement' });
    assert.equal(create.body.quality, 'original', `the held quality is in the create (${create.body.quality})`);
    assert.deepEqual(api.rows('patch', a.sessionId), [], 'nothing PATCHed to the session being replaced');
  } finally {
    reset();
    await player.close();
  }
});

test('an image subtitle chosen while a lapse is checked goes into the create, which burns it in', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(171, 20);
    const a = await untilPlaying(player, 171, 20.3);
    assert.equal(a.method, 'directPlay');
    const { read } = await lapseChecked(171, a.sessionId);
    await player.pickSubtitleId('pgs1');
    const create = await until(() => creates(171, read.at)[0], { timeout: 8000, label: 'the replacement' });
    assert.equal(create.body.subtitleId, 'pgs1', `the burned-in track is in the create (${create.body.subtitleId})`);
    const b = await untilReplaced(a.sessionId);
    assert.equal(b.method, 'transcode', 'burned in by the server');
    assert.equal(b.subtitleId, 'pgs1');
    const rows = await panel('openTracks', 'Audio and subtitles');
    const pgs = rows.find((row) => row.label.startsWith('English (PGS)'));
    assert.ok(pgs?.checked, `the PGS row is checked (${JSON.stringify(rows)})`);
    assert.equal(pgs.hint, 'Burned in');
  } finally {
    reset();
    await player.close();
  }
});

test('a refused audio PATCH puts the state and the Audio panel back on the track that plays', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(174, 20);
    const a = await untilPlaying(player, 174, 20.3);
    assert.equal(a.audioIndex, 1);
    api.failNext('patch', 500, { error: 'server_error', message: 'Something went wrong.' });
    await player.pickTrack('Audio', 'French');
    await until(() => api.rows('patch', a.sessionId)[0]?.status === 500, { timeout: 8000, label: 'the PATCH refused' });
    // The refusal puts the track that plays back (when its answer is in): no fixed wait for it.
    const st = await untilState(player, (s) => s.audioIndex === 1, { timeout: 8000, label: 'English again' });
    assert.equal(st.audioIndex, 1, 'English again');
    const rows = await panel('openTracks', 'Audio and subtitles');
    assert.ok(rows.find((row) => row.label.startsWith('English'))?.checked, `English checked (${JSON.stringify(rows.slice(0, 3))})`);
    assert.equal(rows.find((row) => row.label.startsWith('French'))?.checked, false);
  } finally {
    reset();
    await player.close();
  }
});

test('the idle timer firing while the wall clock is still short of its due re-arms, and releases only once due', { skip, timeout: 60_000 }, async () => {
  await player.installClocks();
  try {
    await player.play(175, 20);
    const a = await untilPlaying(player, 175, 20.3);
    await player.toggle(); // the viewer's pause arms the idle release (20 min)
    await untilState(player, (s) => s.paused, { label: 'paused' });
    const idle = await until(async () => (await player.longTimers()).find((t) => t.ms >= 19 * 60_000) ?? null, { timeout: 5000, label: 'the idle timer armed' });
    assert.ok(idle.dueIn > 19 * 60_000);
    // 19.5 minutes pass on the wall clock and the timer fires now, 30 s early (a timer may fire a little early or a clock
    // step may move it): re-armed, nothing let go.
    await player.advance({ wall: 19.5 * 60_000 });
    await app.page.evaluate(() => {
      const clocks = globalThis.__clocks;
      const [id, timer] = [...clocks.long.entries()].sort((x, y) => x[1].due - y[1].due)[0];
      clocks.long.delete(id);
      clocks.realClear(id);
      timer.fn(...timer.rest);
    });
    await sleep(800);
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'not released 30 s early');
    const st = await player.state();
    assert.equal(st.released, null);
    // Due now (the visibility path re-arms and finds it due): released without a position.
    await player.advance({ wall: 31_000 });
    await player.idleDue(0);
    const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'released once due' });
    assert.equal(del.positionSeconds ?? null, null);
  } finally {
    reset();
    await player.close();
  }
});

test('an admin stop of the session a 410 replaced, arriving late, stops the replacement — "stopped by the server"', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(176, 20);
    const a = await untilPlaying(player, 176, 20.3);
    api.failNext('progress', 410, { error: 'session_expired', message: 'This playback session has ended.' }, ({ session }) => session.sessionId === a.sessionId);
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying, { timeout: 15_000, label: 'the replacement playing' });
    api.push('session.ended', { sessionId: a.sessionId, reason: 'admin' });
    await until(() => api.rows('delete', b.sessionId)[0], { timeout: 5000, label: 'the replacement let go' });
    const card = await untilState(player, (s) => s.message?.kind === 'ended', { timeout: 8000, label: 'the stopped card' });
    assert.match(card.message.title, /server/i, card.message.title);
  } finally {
    reset();
    await player.close();
  }
});

test('another device\'s write whose userState.changed was lost: the lapse\'s fresh read of the title decides — both places offered, never a silent resume', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(177, 20);
    const a = await untilPlaying(player, 177, 20.3);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.saved), { timeout: 8000, label: 'a stored report' });
    await player.toggle();
    await untilState(player, (s) => s.paused, { label: 'paused' });
    api.dropEvents(['userState.changed', 'session.ended']);
    api.writeState(177, { positionSeconds: 60 }); // the other device watched on to 1:00; its event never arrives
    const stored = await player.stored(177);
    assert.notEqual(stored?.positionSeconds, 60, 'the app has not heard of it (the precondition)');
    const since = Date.now();
    api.endSession(a.sessionId, 'expired', { silent: true });
    // Paused: the lapse found another device moved on (the fresh read) — no session and no card until Play.
    const released = await untilState(player, (s) => s.released, { timeout: 15_000, label: 'let go after the lapse' });
    assert.equal(released.released.reason, 'lapsed', 'not a silent new session at the stale place');
    assert.deepEqual(creates(177, since), [], 'no replacement made');
    await player.toggle(); // Play: the offer
    const card = await untilState(player, (s) => s.message && s.message.actions.some((label) => /1:00/.test(label)), { timeout: 15_000, label: 'the offer' });
    assert.ok(card.message.actions.some((label) => /1:00/.test(label)), `"Resume from 1:00" offered (${card.message.actions.join(' · ')})`);
  } finally {
    reset();
    await player.close();
  }
});

test('the version retry keeps the viewer\'s tracks: French chosen before the file was replaced is in the retry, and plays', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(178, 20);
    const a = await untilPlaying(player, 178, 20.3);
    await player.pickTrack('Audio', 'French');
    await untilState(player, (s) => s.audioLanguage === 'fre' && s.elementPlaying, { timeout: 15_000, label: 'French playing (the precondition)' });
    const playing = await player.state();
    api.replaceVersion(178, 1781, 1789);
    const restarted = Date.now();
    api.restart();
    const retry = await until(() => creates(178, restarted)[1], { timeout: 10_000, label: 'the retry on the default version' });
    assert.equal(creates(178, restarted)[0].status, 404, 'the old version is gone (the precondition)');
    assert.equal(retry.body.versionId, null);
    assert.equal(retry.body.audioIndex, 2, `the retry carries French (${JSON.stringify(retry.body)})`);
    await untilState(player, (s) => s.sessionId && s.sessionId !== playing.sessionId && s.audioLanguage === 'fre' && s.elementPlaying, { timeout: 20_000, label: 'French on the new version' });
  } finally {
    reset();
    await player.close();
  }
});

test('after the replacement made when a quality PATCH meets the end, a client-side lock on its 480p rung is what the next 410 asks; a refused 720 PATCH is not asked again by the next lapse', { skip, timeout: 90_000 }, async () => {
  try {
    await player.play(183, 20);
    const a = await untilPlaying(player, 183, 20.3);
    // The PATCH must be what meets the end: the 2 s heartbeat's report races it — on a loaded machine the menu's 720p can
    // take longer than a heartbeat, so the report meets the 410 first and the plain replacement (Auto, then the held
    // quality's PATCH of 720) fails this precondition ('auto' !== '720'). Reports are held (unanswered, as a link that
    // delays them) until the PATCH has met the end — not longer: the replacement's own reports must renew its 5 s lease.
    api.holdProgress(60_000);
    api.endSession(a.sessionId, 'expired', { silent: true });
    api.dropEvents(['session.ended']);
    await player.pickQuality('720p');
    await until(() => api.rows('patch', a.sessionId)[0]?.status === 410, { timeout: 15_000, label: 'the PATCH met the end' });
    api.releaseProgress();
    const b = await untilReplaced(a.sessionId);
    assert.equal(creates(183).at(-1).body.quality, '720', 'the replacement made when the PATCH met the end (the precondition)');
    assert.equal(b.method, 'transcode');
    await player.pickQuality('480p'); // a rung of this master: a client-side lock, no PATCH
    await untilState(player, (s) => s.quality.locked === '358', { timeout: 8000, label: 'locked on 358' });
    const before = Date.now();
    api.endSession(b.sessionId, 'expired', { silent: true });
    const next = await until(() => creates(183, before)[0], { timeout: 15_000, label: 'the next replacement' });
    assert.equal(next.body.quality, '480', `the lock's class (${next.body.quality})`);
  } finally {
    reset();
    await player.close();
  }
  try {
    await player.play(184, 20);
    const c = await untilPlaying(player, 184, 20.3);
    api.failNext('patch', 500, { error: 'server_error', message: 'Something went wrong.' });
    await player.pickQuality('720p');
    await until(() => api.rows('patch', c.sessionId)[0]?.status === 500, { timeout: 8000, label: 'the 720 PATCH refused' });
    // The refusal restores the quality the server confirmed (Auto) once its answer is in: then the session ends.
    await untilState(player, (s) => s.quality.auto === true && s.quality.locked === null, { timeout: 8000, label: 'back on Auto after the refusal' });
    const since = Date.now();
    api.dropEvents(['session.ended']);
    api.endSession(c.sessionId, 'expired', { silent: true });
    const next = await until(() => creates(184, since)[0], { timeout: 15_000, label: 'the replacement' });
    assert.equal(next.body.quality, 'auto', `the refused 720 is not asked again (${next.body.quality})`);
  } finally {
    reset();
    await player.close();
  }
});

test('a quality chosen while a plain recreate is on its way is applied to the replacement, and the panel says so', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(160, 20);
    const a = await untilPlaying(player, 160, 20.3);
    assert.equal(a.method, 'directPlay');
    api.delays.create = 3000;
    const restarted = Date.now();
    api.restart();
    await until(() => creates(160, restarted)[0], { timeout: 8000, label: 'the replacement\'s create on its way' });
    await player.pickQuality('720p');
    const b = await untilReplaced(a.sessionId);
    const patch = await until(() => api.rows('patch', b.sessionId)[0], { timeout: 8000, label: 'the held quality asked of the replacement' });
    assert.equal(patch.body.quality, '720');
    await untilState(player, (s) => s.method === 'transcode' && s.elementPlaying, { timeout: 15_000, label: 'the 720p transcode playing' });
    const rows = await panel('openQuality', 'Quality');
    assert.deepEqual(rows.filter((row) => row.checked).map((row) => row.label), ['720p'], `720p checked, not Auto (${JSON.stringify(rows)})`);
  } finally {
    reset();
    await player.close();
  }
});

test('the optimistic resume point is only what the server stores: a stop at 0:09.9 leaves the earlier point, a stop at 0:45.4 is 45.4, not rounded', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(179, 30);
    await untilPlaying(player, 179, 31.6);
    await player.toggle();
    await untilState(player, (s) => s.paused, { label: 'paused' });
    const first = (await player.state()).sessionId;
    const seekAt = Date.now();
    await player.seekTo(45.4);
    await until(() => api.rows('progress', first).find((row) => row.at >= seekAt && Math.abs(row.body?.positionSeconds - 45.4) < 0.05 && row.status === 200), { timeout: 8000, label: 'the seek reported' });
    // The server's own word on the stop (its echo) is lost: what the app shows is its optimistic resume point alone.
    api.dropEvents(['userState.changed']);
    await player.close();
    await until(() => api.rows('delete', first)[0]?.status === 204, { timeout: 8000, label: 'the stop answered' });
    const after45 = await player.stored(179);
    assert.equal(after45.positionSeconds, 45.4, `as the server stores it (${after45.positionSeconds})`);
    api.dropEvents([]);
    await player.play(179, 45.4);
    api.dropEvents(['userState.changed']);
    await untilPlaying(player, 179, 45.7);
    await player.toggle();
    await untilState(player, (s) => s.paused, { label: 'paused' });
    const second = (await player.state()).sessionId;
    const seek9 = Date.now();
    await player.seekTo(9.9);
    await until(() => api.rows('progress', second).find((row) => row.at >= seek9 && Math.abs(row.body?.positionSeconds - 9.9) < 0.05 && row.status === 200), { timeout: 8000, label: 'the seek reported' });
    await player.close();
    await until(() => api.rows('delete', second)[0]?.status === 204, { timeout: 8000, label: 'the stop answered' });
    const after9 = await player.stored(179);
    assert.ok(after9.positionSeconds >= 45, `under the server's 10 s minimum nothing is stored: the card keeps ${after9.positionSeconds}, not 0:09.9 / 0:10`);
  } finally {
    reset();
    await player.close();
  }
});

test('while the server holds the segment the picture waits for (its busy hold: the server answers a segment the session needs now within 6 s), the wait is the server\'s, not the link\'s: no cap on a slow link', { skip, timeout: 90_000 }, async () => {
  try {
    // 650 kb/s: under the rung's declared 843 kb/s × 1.1 (the link reads slow), over its bytes' ~0.35 Mb/s (no link waits).
    api.setLink({ bps: 650_000, hls: true });
    await player.play(180, 0);
    await untilState(player, (s) => s.itemId === 180 && s.firstFrame && s.elementPlaying && s.stall?.throughput > 0, { timeout: 20_000, label: 'playing, the link measured' });
    const measured = await player.state();
    assert.ok(measured.stall.throughput < 843_000 * 1.1, `the link reads slow against the rung (the precondition: ${Math.round(measured.stall.throughput)} b/s)`);
    const busy = Date.now();
    // The server's own hold for the segment the picture waits for (the server's NeedNowHoldBound, 6 s — the 20 s
    // SegmentWaitTimeout is a buffer-ahead request's): the picture waits most of it before the first 503 says why — still
    // past the 4 s from which the engine counts a hold as the server's (serverHoldMs).
    api.busySegments(true, { holdMs: api.NEED_NOW_HOLD_MS });
    await until(async () => (await player.state()).elementWaiting, { timeout: 30_000, label: 'the picture waiting' });
    await until(() => api.rows('busy').filter((row) => row.at >= busy && row.answeredAt).length >= 1, { timeout: 45_000, label: 'the first busy answer' });
    const st = await player.state();
    assert.equal(st.stall.slow !== undefined, true);
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= busy && row.body?.maxBitrate).map((row) => row.body), [], 'no cap asked for a held segment');
    assert.equal(st.stall.asked, false);
  } finally {
    api.busySegments(false);
    api.setLink({ bps: null });
    reset();
    await player.close();
  }
});
