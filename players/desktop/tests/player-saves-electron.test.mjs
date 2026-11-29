// What the player reports and leaves with, and the cards on coming back, against the server's save rules, in real Electron against the in-process fake of the media API (tests/shell-fixtures/media-api.cjs: progress saved
// the way PlaybackSession.ShouldSaveProgress and SaveAsync do — due by state or after 2 s, nothing within 1 s of the last
// write, nothing under 10 s unless it completes, completion at 90 % or the credits — and DELETE with a position under the
// same rules). What the fake saw and stored is the evidence.
//   Progress: the start, the pause and a seek reported at once; the heartbeat every heartbeatSeconds while playing,
//   paused and buffering, and an immediate report starts its interval again; the stop leaves with the position · a stop
//   just past 10 s after starting under it, and one within a second of a report the server did not write, still carry
//   the position (the server stored neither report) · at the credits marker the title completes (no optimistic resume
//   point after it) and Up Next shows there · the offer on coming back after the idle release: a title finished on
//   another device offers its next episode first, a movie "Watch from" only, and a device at the credits resumes there.
// Each case is its own title. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilPlaying, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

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
  await player.installClocks(); // the idle release's 20 minutes, through the player's own arming
  // The OS controls' play and pause (Media Session): a pause that always pauses, a play that always plays — the save-rule
  // cases step the player with them, whatever the play intent was a moment before.
  await player.hookMediaSession();
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const creates = (itemId, since = 0) => api.rows('create').filter((row) => row.at >= since && row.body?.itemId === itemId);
const near = (a, b, slack) => Math.abs(a - b) < slack;

test('progress: the start, the pause and a seek at once; the heartbeat every heartbeatSeconds while playing, paused and buffering, an immediate report starting its interval again; the stop leaves with the position', { skip, timeout: 90_000 }, async () => {
  api.options.heartbeatSeconds = 3; // this session's (the create's answer carries it)
  const heartbeat = 3000;
  try {
    await player.play(113, 20);
    const a = await untilPlaying(player, 113, 20.05);
    const firstFrameAt = Date.now();
    const rows = () => api.rows('progress', a.sessionId);
    // The start: reported with the first frame, not left to the first heartbeat.
    const start = await until(() => rows().find((row) => row.body?.state === 'playing'), { timeout: heartbeat + 2000, label: 'the start reported' });
    assert.ok(start.at - firstFrameAt < heartbeat - 2000, `at the start (${start.at - firstFrameAt} ms after the first frame; heartbeat ${heartbeat} ms)`);
    // Playing on: the heartbeat, every interval (never faster, never skipped). The start's own reports (immediate, each
    // starting the interval again; a loaded start makes more of them) end where the first report a full interval after its
    // predecessor comes — the first heartbeat.
    const heartbeatAt = () => {
      const list = rows();
      return list.findIndex((row, i) => i > 0 && row.body?.state === 'playing' && list[i - 1].body?.state === 'playing' && row.at - list[i - 1].at >= heartbeat - 300);
    };
    await until(() => heartbeatAt() > 0, { timeout: 3 * heartbeat, interval: 50, label: 'the first heartbeat' });
    const settled = rows()[heartbeatAt()].at;
    await until(() => rows().filter((row) => row.at >= settled && row.body?.state === 'playing').length >= 2, { timeout: 3 * heartbeat, interval: 50, label: 'the next heartbeat' });
    const playing = rows().filter((row) => row.at >= settled && row.body?.state === 'playing');
    const gaps = playing.slice(1).map((row, index) => row.at - playing[index].at);
    assert.ok(playing.length >= 2, `heartbeats came (${playing.length} reports)`);
    assert.ok(gaps.every((gap) => gap >= heartbeat - 300 && gap < 2 * heartbeat - 300), `every heartbeat: never faster, none skipped (${gaps})`);
    // The viewer's pause a third of the way into an interval: reported at once (a pause left to the next heartbeat would come
    // 2 s later, past the 1.5 s bound; a pause in the middle of the interval would let that pass by a hair),
    // and the interval starts again from it (left running, the next heartbeat would come 2 s after the pause, not 3).
    const count = rows().length;
    const beat = await until(() => (rows().length > count ? rows().at(-1) : null), { timeout: heartbeat + 3000, interval: 20, label: 'a heartbeat' });
    await until(() => Date.now() - beat.at >= heartbeat / 3, { interval: 10, label: 'a third of the interval' });
    const paused = Date.now();
    await player.toggle();
    const pause = await until(() => rows().find((row) => row.at >= paused && row.body?.state === 'paused'), { timeout: 3000, label: 'the pause reported' });
    assert.ok(pause.at - paused < 1500, `at once (${pause.at - paused} ms)`);
    // Paused, the heartbeat goes on (the lease), its interval counted from the pause's report.
    const pausedBeat = await until(() => rows().find((row) => row.at > pause.at && row.body?.state === 'paused'), { timeout: heartbeat + 3000, interval: 20, label: 'a heartbeat while paused' });
    assert.ok(pausedBeat.at - pause.at >= heartbeat - 300, `the interval started again at the pause (${pausedBeat.at - pause.at} ms after it, the heartbeat before it ${pause.at - beat.at} ms before)`);
    assert.ok(pausedBeat.at - pause.at < 2 * heartbeat - 300, `and the heartbeat goes on while paused (${pausedBeat.at - pause.at} ms)`);
    // A seek while paused: reported when it starts, at the new place, and once more when it settles.
    const target = Math.round(pause.body.positionSeconds) + 30;
    const seeked = Date.now();
    await player.seekTo(target);
    const at = await until(() => rows().find((row) => row.at >= seeked && Math.abs(row.body?.positionSeconds - target) < 0.6), { timeout: 3000, label: 'the seek reported' });
    assert.ok(at.at - seeked < 1500, `at once (${at.at - seeked} ms)`);
    await until(() => rows().filter((row) => row.at >= seeked && Math.abs(row.body?.positionSeconds - target) < 0.6).length >= 2, { timeout: 3000, label: 'the settled seek reported' });
    // Playing, then a seek whose bytes the server holds for 10 s: the picture waits, and the heartbeat says so.
    await player.toggle();
    await until(async () => (await player.state()).elementPlaying, { label: 'playing again' });
    api.setSeekShape({ fastBytes: 0, holdMs: 10_000, slowBytes: 0, slowBps: 1 });
    const far = target + 40;
    await player.seekTo(far);
    const waiting = Date.now();
    // The bytes are held 10 s: within it, two heartbeats while the picture waits.
    await until(() => rows().filter((row) => row.at >= waiting + 500 && row.body?.state === 'buffering').length >= 2, { timeout: 9000, interval: 50, label: 'two heartbeats while buffering' });
    const buffering = rows().filter((row) => row.at >= waiting + 500 && row.body?.state === 'buffering');
    const spacing = buffering.slice(1).map((row, index) => row.at - buffering[index].at);
    assert.ok(buffering.length >= 2, `heartbeats while buffering (${JSON.stringify(rows().filter((row) => row.at >= waiting).map((row) => [row.at - waiting, row.body?.state]))})`);
    assert.ok(spacing.every((gap) => gap >= heartbeat - 300 && gap < 2 * heartbeat - 300), `every heartbeat: never faster, none skipped (${spacing})`);
    api.setSeekShape(null);
    await until(async () => { const st = await player.state(); return st.elementPlaying && st.t > far; }, { timeout: 10_000, label: 'playing at the far place' });
    // The stop, more than a second after the last report: DELETE with where this device is (it moved since the server's
    // last write), which the server stores.
    const position = await until(async () => {
      const st = await player.state();
      const last = rows().filter((row) => row.status === 200).at(-1);
      return st.t - last.body.positionSeconds >= 1.2 && Date.now() - last.at < heartbeat - 600 ? st.t : null;
    }, { timeout: 10_000, interval: 25, label: 'a second past the last report' });
    await player.close();
    const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the DELETE' });
    assert.ok(near(del.positionSeconds, position, 0.8), `with the position (${del.positionSeconds} vs ${position})`);
    assert.ok(near(api.stateOf(113).positionSeconds, del.positionSeconds, 0.01), 'stored by the server');
  } finally {
    api.options.heartbeatSeconds = 10;
    api.setSeekShape(null);
    await player.close();
  }
});

test('a stop just past 10 s after a seek under it: the DELETE carries the position, which the server stores — it wrote none of the reports under 10 s (MinimumResumeSeconds)', { skip, timeout: 60_000 }, async () => {
  api.options.heartbeatSeconds = 3; // this session's: a paused heartbeat comes 3 s after the last report
  api.setContract({ progressEcho: false }); // the fake is the current server by default; the player's own mirror of the server's save rules is what this case checks: a server that does not say what it stored (`progressEcho` off)
  try {
    // Stored at 1:42 (the session starts there, its mark); the viewer pauses, goes back near the start, then stops at
    // 0:10.1. Every step is the player's own (a pause, a seek): nothing depends on how fast the picture plays.
    api.writeState(141, { positionSeconds: 102.3, completed: false, lastPlayedAt: api.iso(Date.now() - 3_600_000) });
    await player.play(141);
    const a = await untilPlaying(player, 141, 97);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 200 && row.saved), { label: 'the start written' });
    // Paused first, then back to 0:09.6 while paused: the place is the seek's own, exact however late the pause takes hold
    // (with the seek first, a pause landing late under load would let the playhead run on past 10 s).
    assert.equal(await player.mediaSession('pause'), true);
    await until(() => api.rows('progress', a.sessionId).find((row) => row.body?.state === 'paused' && row.status === 200), { label: 'the pause reported' });
    const sought = Date.now();
    await player.seekTo(9.6);
    await untilState(player, (st) => st.paused && near(st.t, 9.6, 0.05) && st.ahead >= 1, { label: 'paused at 0:09.6, 0:10.1 buffered' });
    // The paused heartbeat at 0:09.6 — due (the server's interval has passed), not written (under 10 s) — and on to 0:10.1
    // at once: its reports are in the same state inside the interval that heartbeat began, not due. (Starting the
    // interval with a heartbeat keeps this precondition from depending on how long the seeks took.)
    const at96 = () => api.rows('progress', a.sessionId).filter((row) => row.at >= sought && row.status === 200 && near(row.body.positionSeconds, 9.6, 0.05));
    await until(() => at96().length >= 2, { label: 'the move and its confirmation reported' });
    const beat = await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= sought && row.status === 200 && row.due && near(row.body.positionSeconds, 9.6, 0.05) && Date.now() - row.at < 500), { interval: 20, timeout: 10_000, label: 'the paused heartbeat at 0:09.6' });
    await player.seekTo(10.1);
    const under = api.rows('progress', a.sessionId).filter((row) => row.at >= sought && row.at <= beat.at && row.status === 200);
    assert.ok(under.length >= 2 && under.every((row) => row.body.positionSeconds < 10 && row.body.state === 'paused' && !row.saved), `none written: under 10 s (the precondition; ${JSON.stringify(under.map((row) => [row.body.positionSeconds, row.body.state, row.saved]))})`);
    const moved = () => api.rows('progress', a.sessionId).filter((row) => row.at > beat.at && row.status === 200 && near(row.body.positionSeconds, 10.1, 0.2)).slice(0, 2);
    await until(() => moved().length === 2, { label: 'the seek and its confirmation reported' });
    const on = moved();
    assert.ok(on.every((row) => row.due === false), `not due: the same state inside the interval (the precondition; ${JSON.stringify(on.map((row) => [row.body.positionSeconds, row.at - beat.at, row.due]))})`);
    await player.close();
    const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the DELETE' });
    assert.ok(del.positionSeconds !== null && near(del.positionSeconds, 10.1, 0.2), `with the position (${del.positionSeconds})`);
    assert.ok(near(api.stateOf(141).positionSeconds, 10.1, 0.2), `the server keeps 0:10, not the old place (${api.stateOf(141).positionSeconds})`);
  } finally {
    api.setContract(api.NEW_SERVER);
    api.options.heartbeatSeconds = 10;
    await player.close();
  }
});

test('a stop at exactly 0:10.0 and at 0:09.99: the server writes 10.0 (MinimumResumeSeconds is a floor, not a bar) — the DELETE then needs no position; 9.99 it does not write — the DELETE carries it', { skip, timeout: 90_000 }, async () => {
  api.options.heartbeatSeconds = 3;
  api.setContract({ progressEcho: false }); // the fake is the current server by default; the mirror of MinimumResumeSeconds is what this case checks: a server that does not say what it stored (`progressEcho` off)
  try {
    for (const [itemId, at, written] of [[150, 10, true], [151, 9.99, false]]) {
      api.writeState(itemId, { positionSeconds: 102.3, completed: false, lastPlayedAt: api.iso(Date.now() - 3_600_000) });
      await player.play(itemId);
      const a = await untilPlaying(player, itemId, 97);
      await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 200 && row.saved), { label: 'the start written' });
      assert.equal(await player.mediaSession('pause'), true);
      await until(() => api.rows('progress', a.sessionId).find((row) => row.body?.state === 'paused' && row.status === 200), { label: 'the pause reported' });
      const before = api.stateOf(itemId).positionSeconds; // the place written before the move (the start, or the pause)
      const sought = Date.now();
      await player.seekTo(at);
      await untilState(player, (st) => st.paused && near(st.t, at, 0.005), { label: `paused at ${at}` });
      // The paused heartbeat there, due on the server: written at 10.0, not at 9.99.
      const beat = await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= sought && row.status === 200 && row.due && near(row.body.positionSeconds, at, 0.005)), { interval: 20, timeout: 10_000, label: `the due heartbeat at ${at}` });
      assert.equal(Boolean(beat.saved), written, `the server ${written ? 'writes' : 'does not write'} ${at} (the precondition)`);
      const taken = await until(async () => (await app.page.evaluate(() => globalThis.snacksPlayerDebug.taken)).find((report) => near(report.positionSeconds, at, 0.005) && report.stored !== null && report.at >= beat.at - 2000), { timeout: 5000, label: 'the heartbeat\'s answer taken' });
      assert.equal(taken.stored, written, `the player\'s mirror of the server\'s rule: ${at} ${written ? 'written' : 'not written'}`);
      await player.close();
      const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the DELETE' });
      if (written) assert.equal(del.positionSeconds, null, `10.0 is stored already: the DELETE carries no position (${del.positionSeconds})`);
      else assert.ok(near(del.positionSeconds, at, 0.01), `9.99 is not stored: the DELETE carries it (${del.positionSeconds})`);
      assert.ok(near(api.stateOf(itemId).positionSeconds, written ? at : before, 0.01), `the server keeps ${written ? at : `the old place ${before}`} (${api.stateOf(itemId).positionSeconds})`);
    }
  } finally {
    api.setContract(api.NEW_SERVER);
    api.options.heartbeatSeconds = 10;
    await player.close();
  }
});

test('a stop within a second of a report the server did not write (unchanged since its last write): the DELETE still carries the position', { skip, timeout: 60_000 }, async () => {
  api.setContract({ progressEcho: false }); // the fake is the current server by default; the mirror of the 1 s rule (nothing written within 1 s of the last write) is what this case checks: a server that does not say what it stored (`progressEcho` off)
  try {
    await player.play(142, 30);
    const a = await untilPlaying(player, 142, 30.3);
    // 1.5 s past the start (the session's mark): the pause's report is a write (more than 1 s from it).
    await untilState(player, (s) => s.t >= 31.5, { timeout: 8000, label: '1.5 s past the start' });
    assert.equal(await player.mediaSession('pause'), true);
    const pause = await until(() => api.rows('progress', a.sessionId).find((row) => row.body?.state === 'paused' && row.status === 200), { label: 'the pause reported' });
    assert.equal(pause.saved, true, 'the pause written (the precondition)');
    const written = pause.body.positionSeconds;
    // 0.5 s on while paused (its reports: the same state, inside the interval — not due); Play and pause again at once:
    // both due (changed states), both within 1 s of the last write — the server writes neither.
    await player.seekTo(written + 0.5);
    await until(async () => near((await player.state()).t, written + 0.5, 0.1), { label: 'moved 0.5 s' });
    // That seek's own report (paused, not due) answered before the play: the play's report is one of its own.
    await until(() => api.rows('progress', a.sessionId).some((row) => row.at > pause.at && row.status === 200 && near(row.body?.positionSeconds, written + 0.5, 0.2)), { label: 'the seek reported' });
    const played = Date.now();
    assert.equal(await player.mediaSession('play'), true);
    const report = await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= played && row.body?.state === 'playing' && row.status === 200), { label: 'the play reported' });
    assert.equal(await player.mediaSession('pause'), true);
    const again = await until(() => api.rows('progress', a.sessionId).find((row) => row.at > report.at && row.body?.state === 'paused' && row.status === 200), { label: 'the pause reported again' });
    assert.ok(report.due && !report.saved && again.due && !again.saved, `due, not written: unchanged (the precondition; ${JSON.stringify([[report.body.positionSeconds, report.due, report.saved], [again.body.positionSeconds, again.due, again.saved], written])})`);
    // 1.3 s from the last write, paused: its report not due (the same state, inside the interval).
    await player.seekTo(written + 1.3);
    const on = await until(() => api.rows('progress', a.sessionId).find((row) => row.at > again.at && row.status === 200 && near(row.body.positionSeconds, written + 1.3, 0.2)), { label: 'the seek reported' });
    assert.equal(on.due, false, 'not due (the precondition)');
    await player.close();
    const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the DELETE' });
    assert.ok(del.positionSeconds !== null && near(del.positionSeconds, written + 1.3, 0.2), `with the position (${del.positionSeconds} vs ${written + 1.3})`);
    assert.ok(near(api.stateOf(142).positionSeconds, written + 1.3, 0.2), `stored (${api.stateOf(142).positionSeconds}; the last write was ${written})`);
  } finally {
    api.setContract(api.NEW_SERVER);
    await player.close();
  }
});

test('the credits marker: Up Next shows at the credits, not at the last 30 s; a report there completes the title, and no resume point is kept after it (PlaybackRules)', { skip, timeout: 60_000 }, async () => {
  try {
    // Episode 2: credits at 100 s of 120 (its last 30 s start at 90).
    await player.play(212, 93);
    const a = await untilPlaying(player, 212, 93.2);
    await until(async () => (await player.state()).t >= 98, { timeout: 10_000, label: 'just before the credits' });
    assert.equal((await player.state()).endOverlay, 'none', 'no Up Next before the credits');
    const shown = await untilState(player, (s) => s.endOverlay === 'up-next', { timeout: 6000, interval: 50, label: 'Up Next' });
    assert.ok(shown.t >= 99.9, `at the credits (${shown.t})`);
    await player.toggle(); // paused at the credits: the countdown stops, the pause's report completes the title
    const pause = await until(() => api.rows('progress', a.sessionId).find((row) => row.body?.state === 'paused' && row.status === 200), { label: 'the pause reported' });
    assert.ok(pause.body.positionSeconds >= 100 && pause.saved, 'written at the credits (the precondition)');
    assert.deepEqual([api.stateOf(212).completed, api.stateOf(212).positionSeconds, api.stateOf(212).playCount], [true, 0, 1], 'completed on the server');
    await until(async () => (await player.stored(212))?.completed === true, { label: 'the completion in the app' });
    await player.close();
    await until(() => api.rows('delete', a.sessionId)[0]?.status === 204, { timeout: 8000, label: 'the stop answered' });
    const stored = await player.stored(212);
    assert.deepEqual([stored.completed, stored.positionSeconds], [true, 0], `no resume point after the credits (${JSON.stringify(stored)})`);
  } finally {
    await player.close();
  }
});

/** Plays `itemId` from `at`, pauses, and lets the idle release come due: the session goes without a position. */
async function idleRelease(itemId, at) {
  await player.play(itemId, at);
  const a = await untilPlaying(player, itemId, at + 0.3);
  await player.toggle();
  // Paused, then put back at `at` while paused: the place is the seek's own, however late the pause took hold under load
  // (it has landed 1.6 s late at load ~100).
  await untilState(player, (s) => s.paused, { label: 'paused' });
  const sought = Date.now();
  await player.seekTo(at);
  await untilState(player, (s) => s.paused && near(s.t, at, 0.05), { label: `paused at ${at}` });
  await until(() => api.rows('progress', a.sessionId).some((row) => row.at >= sought && row.body?.state === 'paused' && near(row.body.positionSeconds, at, 0.05) && row.status === 200), { label: 'the pause reported at its place' });
  await until(async () => (await player.longTimers()).length === 1, { label: 'the idle release armed' });
  assert.equal(await player.fireLong(), true);
  await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the idle release' });
  await untilState(player, (s) => s.released?.reason === 'idle', { label: 'released' });
  return a;
}

test('back after the idle release, a title finished on another device: Play offers its next episode first', { skip, timeout: 60_000 }, async () => {
  try {
    await idleRelease(213, 20);
    api.writeState(213, { positionSeconds: 0, completed: true, lastPlayedAt: api.iso() });
    await until(async () => (await player.stored(213))?.completed === true, { label: 'the completion in the app' });
    await player.toggle();
    const card = await untilState(player, (s) => s.message?.kind === 'resume', { timeout: 8000, label: 'the offer' });
    assert.equal(card.message.choice, 'finished');
    assert.deepEqual(card.message.actions.map((label) => label.replace(/\d+:\d+/, 'X')), ['Play next episode', 'Watch from X', 'Back']);
    const pressed = Date.now();
    await player.pressAction(0);
    await until(() => creates(214, pressed)[0], { label: 'the next episode' });
  } finally {
    await player.close();
  }
});

test('back after the idle release, a movie finished on another device: Play offers to watch it again here, and no next episode', { skip, timeout: 60_000 }, async () => {
  try {
    await idleRelease(144, 20);
    api.writeState(144, { positionSeconds: 0, completed: true, lastPlayedAt: api.iso() });
    await until(async () => (await player.stored(144))?.completed === true, { label: 'the completion in the app' });
    await player.toggle();
    const card = await untilState(player, (s) => s.message?.kind === 'resume', { timeout: 8000, label: 'the offer' });
    assert.equal(card.message.choice, 'finished');
    assert.equal(card.message.title, 'Finished on another device');
    assert.deepEqual(card.message.actions.map((label) => label.replace(/\d+:\d+/, 'X')), ['Watch from X', 'Back']);
  } finally {
    await player.close();
  }
});

test('back after the idle release at the credits, the title completed: its completion is this device\'s own, so Play resumes here, no card (nearEnd)', { skip, timeout: 60_000 }, async () => {
  try {
    // Credits at 100 s of 120: this device paused at 101 s, past them (90 % would be 108 s).
    await idleRelease(127, 101);
    api.writeState(127, { positionSeconds: 0, completed: true, lastPlayedAt: api.iso() });
    await until(async () => (await player.stored(127))?.completed === true, { label: 'the completion in the app' });
    const played = Date.now();
    await player.toggle();
    const create = await until(() => creates(127, played)[0], { timeout: 8000, label: 'resumed here' });
    assert.ok(near(create.body.startPositionSeconds, 101, 1.5), `at this device's place (${create.body.startPositionSeconds})`);
    assert.equal((await player.state()).message, null, 'no card');
  } finally {
    await player.close();
  }
});

// ── The profile switch's save ────────────────────────────────────────────
/** The family's profile `name` active (signed in afresh when needed), on Home. */
async function asFamily(name, pin = null) {
  await app.page.evaluate(async ([who, digits]) => {
    const { session } = await import('/js/core/session.js');
    const find = () => session.current.profiles.find((p) => p.displayName === who);
    if (!find() || find().remembered === false) await session.signIn({ username: 'family', password: 'family-password', remember: false });
    await session.activate(find().key, digits ?? undefined);
  }, [name, pin]);
  await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('#layer-modal .pin-pad'), null, { timeout: 20_000 });
}

/** Each switch case starts with every stream slot of the fake free: a switch leaves the left profile's session to the server
 *  (the shell answers its late DELETE itself), and the real server ends it with the switch's mint (`access`) — this fake does
 *  not, so the sessions earlier cases' switches left would fill its MAX_STREAMS. The player is closed between cases: every session
 *  the fake still holds live is ended here as the server would have ended it (`access`; nothing published, no token touched),
 *  and their count is logged. */
function freeStreams(label) {
  const left = api.liveSessions();
  console.log(`# ${label}: sessions the fake still held live before the case: ${left.length}`);
  for (const sessionId of left) api.endSession(sessionId, 'access', { silent: true, tokenRevoked: false });
  assert.deepEqual(api.liveSessions(), [], 'every stream slot free at the start of the case');
}

for (const [from, to, toPin, fromPin] of [['Parent', 'Kid', '1234', null], ['Kid', 'Parent', null, '1234']]) {
  test(`a switch from ${from} to ${to} while the film plays — the save under ${from}'s token goes out BEFORE the switch's mint (the playhead within ~1 s), nothing of ${from}'s session reaches the server after it (the late DELETE answered by the shell), no pad and no other mint`, { skip, timeout: 120_000 }, async () => {
    try {
      freeStreams(`switch ${from} → ${to}`);
      api.auth.tokenBudget = false;
      await asFamily(from, fromPin);
      await player.play(102, 30);
      const a = await untilPlaying(player, 102, 30.3);
      await sleep(2500);
      const start = api.requests.length;
      const switchedAt = Date.now();
      const result = await app.page.evaluate(async ([who, digits]) => {
        const { session } = await import('/js/core/session.js');
        const v = document.querySelector('video.player-video');
        const playhead = v ? v.currentTime : null;
        const key = session.current.profiles.find((p) => p.displayName === who).key;
        const t0 = performance.now();
        try { await session.activate(key, digits ?? undefined); return { ok: true, playhead, ms: performance.now() - t0 }; } catch (error) { return { ok: false, code: error?.code ?? String(error), playhead }; }
      }, [to, toPin]);
      assert.equal(result.ok, true, `the switch (${JSON.stringify(result)})`);
      await sleep(2500); // the player closes as the switch commits; a late request of the old session would show here
      const mints = api.requests.slice(start).filter((r) => r.method === 'POST' && r.path === '/api/media/v1/auth/token');
      assert.equal(mints.length, 1, `one mint: the switch's (no pad, no extra mint for ${from})`);
      const mintAt = mints[0].at;
      const saves = api.rows('progress', a.sessionId).filter((row) => row.at >= switchedAt && row.at <= mintAt);
      assert.ok(saves.length >= 1, `a report of ${from}'s session went out between the switch and its mint (not only the DELETE, after the mint)`);
      const last = saves.at(-1);
      assert.ok(Math.abs(Number(last.body?.positionSeconds) - result.playhead) <= 1.0, `the save carries the playhead (${last.body?.positionSeconds} vs ${result.playhead})`);
      // Stored, not only sent: the server's last write before the mint is within ~1 s of the playhead (its save rules: moved ≥ 1 s,
      // past 10 s; without the save before the mint, up to a heartbeat is lost).
      const written = api.rows('progress', a.sessionId).filter((row) => row.saved && row.at <= mintAt).at(-1);
      assert.ok(written && Math.abs(Number(written.body?.positionSeconds) - result.playhead) <= 1.2, `stored − playhead within ~1 s (${written?.body?.positionSeconds} vs ${result.playhead})`);
      const late = api.requests.slice(start).filter((r) => r.path.includes(a.sessionId) && r.at > mintAt);
      assert.deepEqual(late.map((r) => `${r.method} ${r.path}`), [], `nothing of ${from}'s session after the mint (under ${to}'s token)`);
      assert.equal(await app.page.evaluate(() => Boolean(document.querySelector('.pin-pad'))), false, 'no pad (in any layer)');
      console.log(`# switch save ${from}→${to}: switch wait ${Math.round(result.ms)} ms; save ${last.body?.positionSeconds} s vs playhead ${result.playhead}`);
    } finally {
      await player.close();
      await app.page.evaluate(async () => {
        const { session } = await import('/js/core/session.js');
        const alice = session.current.profiles.find((p) => p.displayName === 'Alice');
        if (alice) await session.activate(alice.key).catch(() => {});
      }).catch(() => {});
    }
  });
}

test('at the Electron level: a progress report of the Parent\'s session kept across a switch to the Kid whose answer is a 401 — its refresh lands after the switch — is never sent again under the Kid\'s token', { skip, timeout: 120_000 }, async () => {
  const orig = api.auth.override;
  try {
    freeStreams('a switch from the Parent\'s film');
    api.auth.tokenBudget = false;
    await asFamily('Parent');
    await player.play(102, 30);
    const a = await untilPlaying(player, 102, 30.3);
    let held = null;
    const seen = [];
    api.auth.override = async (req, res, url) => {
      if (req.method === 'POST' && url.pathname === `/api/media/v1/playback/sessions/${a.sessionId}/progress`) {
        seen.push({ at: Date.now(), auth: req.headers.authorization || '' });
        if (!held) {
          let release;
          held = { gate: new Promise((resolve) => { release = resolve; }), release };
          await held.gate;
          res.writeHead(401, { 'Content-Type': 'application/json' });
          res.end('{"error":"unauthorized","message":"Access token invalid or expired."}');
          return true;
        }
      }
      return orig(req, res, url);
    };
    await until(() => held, { timeout: 15_000, interval: 20, label: 'a report of the Parent\'s session held at the server' });
    const parentAuth = seen[0].auth;
    const switching = app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const kid = session.current.profiles.find((p) => p.displayName === 'Kid');
      return session.activate(kid.key, '1234').then(() => 'ok', (error) => error?.code ?? 'error');
    });
    await until(() => api.requests.some((r) => r.method === 'POST' && r.path === '/api/media/v1/auth/token' && r.at >= seen[0].at), { timeout: 5000, interval: 20, label: 'the switch\'s mint' });
    await sleep(200);
    held.release(); // the kept report's answer: 401, after the switch
    assert.equal(await switching, 'ok');
    await sleep(2500);
    const kidSends = seen.filter((row) => row.auth && row.auth !== parentAuth);
    assert.deepEqual(kidSends.map((row) => row.at), [], 'the Parent\'s report never sent under the Kid\'s token');
  } finally {
    api.auth.override = orig;
    await player.close();
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const alice = session.current.profiles.find((p) => p.displayName === 'Alice');
      if (alice) await session.activate(alice.key).catch(() => {});
    }).catch(() => {});
  }
});

// The other order of the case above (every held-answer case is tested in BOTH orders): the report's 401 lands BEFORE the switch — the
// Parent still the profile in use — so its refresh re-mints the Parent and the report is retried under the Parent; the switch comes
// after. Nothing of the Parent's session ever goes out under the Kid's token (the Kid's token read off a request of the Kid's after
// the switch).
test('the other order: a progress report of the Parent\'s session answered 401 BEFORE the switch (its refresh and its retry under the Parent), then the switch to the Kid — no report of the Parent\'s session is ever sent under the Kid\'s token', { skip, timeout: 120_000 }, async () => {
  const orig = api.auth.override;
  try {
    freeStreams('a switch from the Parent\'s film');
    api.auth.tokenBudget = false;
    await asFamily('Parent');
    await player.play(102, 30);
    const a = await untilPlaying(player, 102, 30.3);
    let held = null;
    const seen = [];
    let probe = false;
    let kidAuth = null;
    api.auth.override = async (req, res, url) => {
      if (probe && req.method === 'GET' && url.pathname === '/api/media/v1/me') kidAuth = req.headers.authorization || '';
      if (req.method === 'POST' && url.pathname === `/api/media/v1/playback/sessions/${a.sessionId}/progress`) {
        seen.push({ at: Date.now(), auth: req.headers.authorization || '' });
        if (!held) {
          let release;
          held = { gate: new Promise((resolve) => { release = resolve; }), release };
          await held.gate;
          res.writeHead(401, { 'Content-Type': 'application/json' });
          res.end('{"error":"unauthorized","message":"Access token invalid or expired."}');
          return true;
        }
      }
      return orig(req, res, url);
    };
    await until(() => held, { timeout: 15_000, interval: 20, label: '(b) a report of the Parent\'s session held at the server' });
    const parentAuth = seen[0].auth;
    held.release(); // its 401 BEFORE the switch: the Parent's own refresh, then the retry
    await until(() => seen.length >= 2, { timeout: 10_000, interval: 20, label: '(b) the report retried after the Parent\'s refresh' });
    assert.notEqual(seen[1].auth, parentAuth, '(b) the retry carries the Parent\'s refreshed token');
    const switching = app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const kid = session.current.profiles.find((p) => p.displayName === 'Kid');
      return session.activate(kid.key, '1234').then(() => 'ok', (error) => error?.code ?? 'error');
    });
    assert.equal(await switching, 'ok');
    await sleep(2500);
    probe = true;
    await app.page.evaluate(async () => { await fetch('/api/media/v1/me').catch(() => null); });
    probe = false;
    assert.ok(kidAuth && kidAuth !== parentAuth, '(b) the Kid\'s token read off its own request');
    const kidSends = seen.filter((row) => row.auth === kidAuth);
    assert.deepEqual(kidSends.map((row) => row.at), [], '(b) the Parent\'s report never sent under the Kid\'s token');
  } finally {
    api.auth.override = orig;
    await player.close();
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const alice = session.current.profiles.find((p) => p.displayName === 'Alice');
      if (alice) await session.activate(alice.key).catch(() => {});
    }).catch(() => {});
  }
});

// ── The design wait runs from the ask's SEND ───────────────────
// The in-film switch the UI offers: the film minimised to its picture-in-picture window (player.js #enterPip: "the app becomes usable
// while the video plays in its own window"), the account menu's Switch profile → the picker, a tile clicked. The PiP window itself is
// the OS's; the case raises the video's own `enterpictureinpicture` event, which is what the player listens to (player.js).
// What it guards: a pad opened from the label at once; or the design wait started at the click, where a save held 0.9 s leaves the
// ask 0.1 s — its 200 lands after the pad came: a PAD FLASH.
test('an in-film switch (the film in picture-in-picture) to the Kid — labelled PIN, its PIN removed on the server — with the film\'s save held 0.9 s and the Kid\'s ask then answered 200 after 0.3 s: the POST /auth/token goes out only after the save was answered, NO pad ever shows (the design wait runs from the send), the Kid in with ONE POST', { skip, timeout: 120_000 }, async () => {
  const orig = api.auth.override;
  try {
    freeStreams('a switch from the Parent\'s film');
    api.auth.tokenBudget = false;
    await asFamily('Parent');
    await player.play(102, 30);
    const a = await untilPlaying(player, 102, 30.3);
    await sleep(2500);
    api.setPin(11, null, { endSessions: false }); // the label still says PIN
    let saveAnsweredAt = null;
    let mintArrivedAt = null;
    let holdSave = false;
    api.auth.override = (req, res, url) => {
      const route = orig ? () => orig(req, res, url) : () => false;
      if (holdSave && req.method === 'POST' && url.pathname === `/api/media/v1/playback/sessions/${a.sessionId}/progress`) {
        holdSave = false;
        return sleep(900).then(() => { saveAnsweredAt = Date.now(); return route(); });
      }
      if (req.method === 'POST' && url.pathname === '/api/media/v1/auth/token' && mintArrivedAt === null) {
        mintArrivedAt = Date.now();
        return sleep(300).then(route);
      }
      return route();
    };
    // Minimise the film (its PiP window), then the picker.
    await app.page.evaluate(() => document.querySelector('video.player-video')?.dispatchEvent(new Event('enterpictureinpicture')));
    await app.page.waitForFunction(() => !document.documentElement.hasAttribute('data-player-open'), null, { timeout: 5000 });
    await app.page.evaluate(() => { location.hash = '#/profiles'; });
    await app.page.waitForSelector('.profiles-grid .profile-button[aria-label^="Kid"]', { timeout: 5000 });
    holdSave = true;
    const clickedAt = Date.now();
    await app.page.click('.profiles-grid .profile-button[aria-label^="Kid"]');
    let padSeen = false;
    const end = Date.now() + 4000;
    while (Date.now() < end) {
      if (await app.page.evaluate(() => Boolean(document.querySelector('.pin-pad')))) { padSeen = true; break; }
      if (await app.page.evaluate(() => location.hash.startsWith('#/home'))) break;
      await sleep(10);
    }
    await app.page.waitForFunction(() => location.hash.startsWith('#/home') && !document.querySelector('.pin-pad'), null, { timeout: 10_000 }).catch(() => {});
    assert.equal(padSeen, false, `no pad at any look (not from the label at once; not at 1 s from the click, then dismissed — a flash). save answered +${saveAnsweredAt ? saveAnsweredAt - clickedAt : '?'} ms, ask +${mintArrivedAt ? mintArrivedAt - clickedAt : '?'} ms`);
    assert.ok(saveAnsweredAt !== null && mintArrivedAt !== null && mintArrivedAt >= saveAnsweredAt - 5, `the ask SENT after the save's answer (save +${saveAnsweredAt - clickedAt} ms, ask +${mintArrivedAt - clickedAt} ms)`);
    const mints = api.requests.filter((r) => r.method === 'POST' && r.path === '/api/media/v1/auth/token' && r.at >= clickedAt);
    assert.equal(mints.length, 1, 'ONE POST /auth/token: the ask was the mint');
    console.log(`# in-film switch: save answered +${saveAnsweredAt - clickedAt} ms, ask sent +${mintArrivedAt - clickedAt} ms, no pad`);
  } finally {
    api.auth.override = orig;
    api.setPin(11, '1234', { endSessions: false });
    await player.close();
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const alice = session.current.profiles.find((p) => p.displayName === 'Alice');
      if (alice) await session.activate(alice.key).catch(() => {});
    }).catch(() => {});
  }
});

// Remove of a PIN profile checks its PIN by MINTING it (core/session.js forget): a mint sent at once would end the film's session on the
// server before its save. The same switch save as the profile switch cases above, at the other mint site.
test('the Parent\'s film open (picture-in-picture: the in-app picker in front), Manage profiles → Remove of the Kid (a PIN profile) — the save under the Parent\'s token goes out BEFORE the PIN\'s mint (the playhead within ~1 s); nothing of the Parent\'s session after it', { skip, timeout: 90_000 }, async () => {
  try {
    freeStreams('a Remove with the Parent\'s film open');
    api.auth.tokenBudget = false;
    await asFamily('Parent');
    await player.play(102, 30);
    const a = await untilPlaying(player, 102, 30.3);
    await sleep(2500);
    const start = api.requests.length;
    const removedAt = Date.now();
    const result = await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const v = document.querySelector('video.player-video');
      const playhead = v ? v.currentTime : null;
      const key = session.current.profiles.find((p) => p.displayName === 'Kid').key;
      const t0 = performance.now();
      try { await session.forget(key, { pin: '1234' }); return { ok: true, playhead, ms: performance.now() - t0 }; } catch (error) { return { ok: false, code: error?.code ?? String(error), playhead }; }
    });
    assert.equal(result.ok, true, `the removal (${JSON.stringify(result)})`);
    await sleep(2500);
    const mints = api.requests.slice(start).filter((r) => r.method === 'POST' && r.path === '/api/media/v1/auth/token');
    assert.equal(mints.length, 1, 'one mint: the PIN\'s check');
    const mintAt = mints[0].at;
    const saves = api.rows('progress', a.sessionId).filter((row) => row.at >= removedAt && row.at <= mintAt);
    assert.ok(saves.length >= 1, 'a report of the Parent\'s session went out between the Remove and its mint');
    const last = saves.at(-1);
    assert.ok(Math.abs(Number(last.body?.positionSeconds) - result.playhead) <= 1.0, `the save carries the playhead (${last.body?.positionSeconds} vs ${result.playhead})`);
    const late = api.requests.slice(start).filter((r) => r.path.includes(a.sessionId) && r.at > mintAt);
    assert.deepEqual(late.map((r) => `${r.method} ${r.path}`), [], 'nothing of the Parent\'s session after the mint');
    console.log(`# Remove of the Kid with the Parent's film open: wait ${Math.round(result.ms)} ms; save ${last.body?.positionSeconds} s vs playhead ${result.playhead}`);
  } finally {
    await player.close();
    await app.page.evaluate(async () => {
      const { session } = await import('/js/core/session.js');
      const alice = session.current.profiles.find((p) => p.displayName === 'Alice');
      if (alice) await session.activate(alice.key).catch(() => {});
    }).catch(() => {});
  }
});
