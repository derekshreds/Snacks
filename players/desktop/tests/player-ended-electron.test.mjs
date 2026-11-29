// How the player's session starts and ends against the server's rules, in real Electron against
// the in-process fake of the media API (tests/shell-fixtures/media-api.cjs: a lease renewed only by progress, a sweeper
// that ends a lapsed session, 410 on an ended session, DELETE of an ended session saving a late position, the server's own
// clock). What the fake saw is the evidence: creates, progress, DELETEs, reads of the title.
//   A play asks the server to resume (no version, no start), with the profile's quality and this device's profile; an
//   explicit start is sent as asked · a lapse while paused keeps the pause: with nothing newer elsewhere a new session at
//   the paused place, still paused; with another device moved on, no session and no card until Play, which offers both ·
//   after a 410 replaced the session, a stop made elsewhere whose session.ended comes late stops the replacement; another
//   session's end, or the old one's expiry, does not · this session's session.ended shows its reason's card (admin,
//   source_changed) or, expired, a new session after asking · with the server's clock ahead, a write from before this
//   title is still no takeover · another device's write at a place this paused device only reported, or stored and left
//   since, is never its own (a takeover; after a lapse, no silent resume); its own stored write is its own · a
//   stop after the session ended unseen still carries the position, which the server keeps.
// Each case is its own title. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilPlaying, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

// Heartbeat 2 s and a 5 s lease; the sweeper every 0.5 s.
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
const untilStored = (itemId, position) => until(async () => {
  const stored = await player.stored(itemId);
  return stored && Math.abs(stored.positionSeconds - position) < 0.01 ? stored : null;
}, { timeout: 5000, label: `item ${itemId} stored at ${position} in the app` });
const gone410 = (sessionId) => until(() => api.rows('progress', sessionId).find((row) => row.status === 410), { timeout: 15_000, interval: 50, label: `a 410 on ${sessionId}'s progress` });

function reset() {
  api.releaseProgress();
  api.dropEvents([]);
  api.setSkew(0);
}

test('a play asks the server to resume — no version, no start — with the profile\'s quality and this device\'s profile, and starts a little before the stored place; an explicit start is sent as asked', { skip, timeout: 60_000 }, async () => {
  try {
    api.writeState(139, { positionSeconds: 50, completed: false, lastPlayedAt: api.iso(Date.now() - 3_600_000) });
    const asked = Date.now();
    await player.play(139);
    const create = await until(() => creates(139, asked)[0], { label: 'the create' });
    const { profile, ...body } = create.body;
    assert.deepEqual(body, { itemId: 139, versionId: null, startPositionSeconds: null, audioIndex: null, subtitleId: null, quality: 'auto', maxBitrate: null }, 'resume, the server picks the version and the tracks');
    assert.ok(profile?.directPlay?.containers?.includes('mp4') && profile.directPlay.videoCodecs?.includes('h264') && profile.directPlay.audioCodecs?.includes('aac'), `this device's Direct Play (${JSON.stringify(profile?.directPlay)})`);
    assert.ok(profile.mse?.videoCodecs?.some((entry) => entry.codec === 'h264') && typeof profile.audioTrackSwitching === 'boolean', 'its MSE and track switching');
    const first = await untilPlaying(player, 139, 0);
    assert.ok(first.t >= 44.5 && first.t < 47.5, `the resume starts 5 s before the stored 50 s (${first.t})`);
    await player.close();
    const again = Date.now();
    await player.play(139, 33);
    const explicit = await until(() => creates(139, again)[0], { label: 'the second create' });
    assert.equal(explicit.body.startPositionSeconds, 33, 'an explicit start as asked');
    const st = await untilPlaying(player, 139, 0);
    assert.ok(st.t >= 33 && st.t < 35.5, `played from there (${st.t})`);
    await player.close();
    // The profile's quality and bitrate preferences go into the create.
    await app.page.evaluate(() => import('/js/core/shell.js').then((m) => m.shell.prefs.set({ profile: { quality: '720', maxBitrate: 5_000_000 } })));
    const third = Date.now();
    await player.play(139, 20);
    const preferred = await until(() => creates(139, third)[0], { label: 'the create with the preferences' });
    assert.deepEqual([preferred.body.quality, preferred.body.maxBitrate], ['720', 5_000_000], 'the profile\'s quality and bitrate cap');
  } finally {
    await app.page.evaluate(() => import('/js/core/shell.js').then((m) => m.shell.prefs.set({ profile: { quality: 'auto', maxBitrate: null } }))).catch(() => {});
    reset();
    await player.close();
  }
});

test('a lapse while paused keeps the pause: nothing newer elsewhere — a new session at the paused place, still paused; another device moved on — no session and no card until Play, which offers both places', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(128, 20);
    const a = await untilPlaying(player, 128, 20.3);
    await player.toggle();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.state === 'paused'), { label: 'the pause reported' });
    const pausedAt = (await player.state()).t;
    // The device sleeps: its reports reach nothing, the lease lapses and its event is lost.
    api.dropEvents(['session.ended']);
    api.holdProgress(7000);
    const gone = await gone410(a.sessionId);
    const create = await until(() => creates(128, gone.answeredAt)[0], { timeout: 10_000, label: 'the replacement' });
    assert.ok(api.rows('item').some((row) => row.itemId === 128 && row.at >= gone.answeredAt && row.at <= create.at), 'the stored state read first');
    assert.ok(Math.abs(create.body.startPositionSeconds - pausedAt) < 0.5, `at the paused place (${create.body.startPositionSeconds} vs ${pausedAt})`);
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.firstFrame, { timeout: 15_000, label: 'the replacement adopted' });
    await sleep(1500);
    let st = await player.state();
    assert.equal(st.sessionId, b.sessionId);
    assert.ok(st.paused && !st.elementPlaying, `still paused: no auto-play (${JSON.stringify({ paused: st.paused, playing: st.elementPlaying })})`);
    assert.equal(st.message, null, 'no card');
    // It sleeps again, hearing nothing; meanwhile another device watches on to 1:10.
    api.dropEvents(['session.ended', 'userState.changed']);
    api.holdProgress(7000);
    // Every report sent before the hold answered: the other device's write is newer than all of them.
    await until(() => api.rows('progress', b.sessionId).filter((row) => !row.held).every((row) => row.status !== undefined), { label: 'the reports before the hold answered' });
    api.writeState(128, { positionSeconds: 70, completed: false, lastPlayedAt: api.iso() });
    const gone2 = await gone410(b.sessionId);
    await sleep(1500);
    st = await player.state();
    assert.equal(st.message, null, 'no card while paused: the viewer is not watching');
    assert.equal(st.released?.reason, 'lapsed', 'the session let go of, the frame kept');
    assert.ok(st.paused, 'still paused');
    assert.deepEqual(creates(128, gone2.answeredAt), [], 'no session until Play');
    api.dropEvents([]);
    // Play: the server is asked, and both places are offered.
    const played = Date.now();
    await player.toggle();
    const card = await untilState(player, (s) => s.message?.kind === 'resume', { timeout: 8000, label: 'the offer' });
    assert.ok(api.rows('item').some((row) => row.itemId === 128 && row.at >= played), 'the stored state read on Play');
    assert.equal(card.message.actions[0], 'Resume from 1:10', JSON.stringify(card.message.actions));
    assert.deepEqual(creates(128, played), [], 'no session until a place is chosen');
  } finally {
    reset();
    await player.close();
  }
});

test('after a 410 replaced the session, a stop made elsewhere whose session.ended arrives late stops the replacement; another session\'s end or the old one\'s expiry does not', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(131, 20);
    const a = await untilPlaying(player, 131, 20.3);
    const other = api.openSession(131); // another device of this profile plays this title too
    // A 410 that does not say why: the session is replaced at once.
    api.failNext('progress', 410, { error: 'session_expired', message: 'This playback session has ended.' }, ({ session }) => session.sessionId === a.sessionId);
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying, { timeout: 15_000, label: 'the replacement playing' });
    // Within the window: another device's session is stopped from elsewhere — not this one's.
    api.endSession(other, 'revoked');
    await sleep(1300); // longer than the stopped card's grace (1 s)
    let st = await player.state();
    assert.equal(st.sessionId, b.sessionId);
    assert.equal(st.message, null, 'another session\'s end is not this one\'s');
    assert.equal(st.elementPlaying, true);
    // The old session's own end, as an expiry: no stop made on purpose.
    api.push('session.ended', { sessionId: a.sessionId, reason: 'expired' });
    await sleep(800);
    st = await player.state();
    assert.ok(st.sessionId === b.sessionId && st.message === null && st.elementPlaying, 'the old one\'s expiry changes nothing');
    assert.deepEqual(api.rows('delete', b.sessionId), [], 'the replacement kept');
    // The late word: the old session was stopped from another device — the replacement must not play on.
    api.push('session.ended', { sessionId: a.sessionId, reason: 'revoked' });
    await until(() => api.rows('delete', b.sessionId)[0], { timeout: 5000, label: 'the replacement let go' });
    const card = await untilState(player, (s) => s.message?.kind === 'ended', { timeout: 8000, label: 'the stopped card' });
    assert.match(card.message.title, /another device/);
  } finally {
    reset();
    await player.close();
  }
});

test('this session\'s session.ended shows its reason: admin — stopped by the server, Resume; source_changed — the title changed, Restart at the same point on its current version; expired — a new session after asking the server', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(132, 20);
    const a = await untilPlaying(player, 132, 20.3);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.state === 'playing' && row.status === 200), { label: 'a report' });
    api.endSession(a.sessionId, 'admin');
    const stoppedAt = api.rows('progress', a.sessionId).at(-1);
    const where = stoppedAt.body.positionSeconds + (Date.now() - stoppedAt.at) / 1000;
    let card = await untilState(player, (s) => s.message?.kind === 'ended', { timeout: 8000, label: 'the admin card' });
    assert.match(card.message.title, /stopped by the server/);
    assert.equal(card.message.actions[0], 'Resume');
    let pressed = Date.now();
    await player.pressAction(0);
    const resumed = await until(() => creates(132, pressed)[0], { label: 'Resume' });
    assert.ok(Math.abs(resumed.body.startPositionSeconds - where) < 1.5, `resumed where it stopped (${resumed.body.startPositionSeconds} vs ${where.toFixed(2)})`);
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying, { timeout: 15_000, label: 'playing again' });
    api.endSession(b.sessionId, 'source_changed');
    card = await untilState(player, (s) => s.message?.kind === 'ended', { timeout: 8000, label: 'the changed-file card' });
    assert.match(card.message.title, /changed on your server/);
    assert.match(card.message.actions[0], /^Restart from /);
    pressed = Date.now();
    await player.pressAction(0);
    const restarted = await until(() => creates(132, pressed)[0], { label: 'Restart' });
    assert.equal(restarted.body.versionId, null, 'the file changed: the server picks the version');
    const c = await untilState(player, (s) => s.sessionId && s.sessionId !== b.sessionId && s.elementPlaying, { timeout: 15_000, label: 'playing the changed file' });
    const expired = Date.now();
    api.endSession(c.sessionId, 'expired');
    const create = await until(() => creates(132, expired)[0], { timeout: 10_000, label: 'the replacement' });
    assert.ok(api.rows('item').some((row) => row.itemId === 132 && row.at >= expired && row.at <= create.at), 'the stored state read first');
    await untilState(player, (s) => s.sessionId && s.sessionId !== c.sessionId && s.elementPlaying && !s.message, { timeout: 15_000, label: 'playing on, no card' });
  } finally {
    reset();
    await player.close();
  }
});

test('with the server\'s clock 3 s ahead of this device\'s, a write from before this title started is still not a takeover; one made now is', { skip, timeout: 60_000 }, async () => {
  api.setSkew(3000);
  try {
    const started = Date.now();
    await player.play(134, 20);
    const a = await untilPlaying(player, 134, 20.3);
    await player.toggle();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.state === 'paused'), { label: 'the pause reported' });
    // Another device's write from 1 s before this title started (the server's clock), announced late.
    const before = api.writeState(134, { positionSeconds: 70, completed: false, lastPlayedAt: api.iso(started - 1000) });
    assert.ok(Date.parse(before.lastPlayedAt) > started, 'on this device\'s clock it looks newer than the title\'s start (the precondition)');
    await untilStored(134, 70);
    await sleep(600);
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'not another device taking over');
    assert.equal((await player.state()).released, null);
    // Another device watches on now: the paused session goes, without a position.
    api.writeState(134, { positionSeconds: 90, completed: false, lastPlayedAt: api.iso() });
    const deleted = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the paused session let go' });
    assert.equal(deleted.positionSeconds, null);
    assert.equal((await player.state()).released?.reason, 'takeover');
  } finally {
    reset();
    await player.close();
  }
});

test('another device\'s write at exactly a place this paused device reported but the server never stored is never its own — a takeover, or after a lapse no silent resume — nor is one at a place it stored and left since; a place it stored is its own', { skip, timeout: 90_000 }, async () => {
  const answered = (sessionId) => api.rows('progress', sessionId).filter((row) => row.status === 200);
  /** The element paused and every report of the session answered: the state a seek starts from (not a fixed
   *  sleep before each seek). */
  const settled = async (sessionId) => {
    await untilState(player, (s) => s.paused && !s.elementPlaying, { label: 'paused' });
    await until(() => api.rows('progress', sessionId).every((row) => row.status !== undefined), { label: 'no report on its way' });
  };
  /** Plays `itemId` from 0:20 and pauses: the session, once the pause report is answered. */
  const paused = async (itemId) => {
    await player.play(itemId, 20);
    const a = await untilPlaying(player, itemId, 20.3);
    await player.toggle();
    await until(() => answered(a.sessionId).some((row) => row.body?.state === 'paused'), { label: 'the pause reported' });
    return a;
  };
  /** A paused seek to `target`: its report, answered. */
  const seek = async (sessionId, target) => {
    const since = Date.now();
    await player.seekTo(target);
    return until(() => answered(sessionId).find((row) => row.at >= since && row.body?.positionSeconds === target), { label: `the report at ${target}` });
  };
  /** The paused heartbeat that stores `target` (due 2 s after the seek there), and its echo in the app. */
  const stored = async (sessionId, itemId, target) => {
    const row = await until(() => answered(sessionId).find((r) => r.saved && r.body?.positionSeconds === target), { timeout: 6000, label: `${target} stored` });
    await untilStored(itemId, target);
    return row;
  };
  const takenOver = async (sessionId) => {
    const deleted = await until(() => api.rows('delete', sessionId)[0], { timeout: 5000, label: 'the paused session let go' });
    assert.equal(deleted.positionSeconds, null, 'without a position');
    assert.equal((await player.state()).released?.reason, 'takeover');
  };
  api.setContract({ writerEcho: false, progressEcho: false }); // the fake is the current server by default: the position and time rules are what this case checks: a server that names no writer and says nothing of what it stored
  try {
    // Reported, never stored: within a second of the pause report a seek to exactly 1:00 (not due on the server: it
    // stored nothing), then to 0:25, which the next paused heartbeat stores. Another device then writes exactly 1:00.
    const a = await paused(151);
    await settled(a.sessionId);
    const at60 = await seek(a.sessionId, 60);
    assert.deepEqual([at60.due, at60.saved], [false, false], 'the report at 1:00 was not written (the precondition)');
    await settled(a.sessionId);
    await seek(a.sessionId, 25);
    await stored(a.sessionId, 151, 25);
    api.writeState(151, { positionSeconds: 60, completed: false, lastPlayedAt: api.iso() });
    await takenOver(a.sessionId);
    await player.close();

    // Reported, never stored, and another device writes exactly there while this one is still there (no takeover: the
    // same place); then this one moves to 0:25 and its lease lapses: what the server holds is the other device's, newer
    // than anything this one stored — no silent resume at 0:25, the session let go until Play (which offers both).
    const e = await paused(154);
    await settled(e.sessionId);
    const there = await seek(e.sessionId, 60);
    assert.deepEqual([there.due, there.saved], [false, false], 'the report at 1:00 was not written (the precondition)');
    api.writeState(154, { positionSeconds: 60, completed: false, lastPlayedAt: api.iso() });
    await untilStored(154, 60);
    assert.deepEqual(api.rows('delete', e.sessionId), [], 'not a takeover while at the same place');
    api.endSession(e.sessionId, 'expired', { silent: true });
    const ended = Date.now();
    await player.seekTo(25);
    const outcome = await until(async () => {
      const made = creates(154, ended)[0];
      if (made) return { made };
      const released = (await player.state()).released;
      return released ? { released } : null;
    }, { timeout: 10_000, label: 'a release (or a replacement)' });
    assert.equal(outcome.made, undefined, `no replacement at this device's stale place over the other device's write (${JSON.stringify(outcome.made?.body?.startPositionSeconds)})`);
    assert.equal(outcome.released.reason, 'lapsed');
    await player.close();

    // Stored, then left: 1:00 stored by its paused heartbeat, then 0:25 stored too. Another device then writes exactly 1:00.
    const b = await paused(152);
    await settled(b.sessionId);
    await seek(b.sessionId, 60);
    await stored(b.sessionId, 152, 60);
    await settled(b.sessionId);
    await seek(b.sessionId, 25);
    await stored(b.sessionId, 152, 25);
    api.writeState(152, { positionSeconds: 60, completed: false, lastPlayedAt: api.iso() });
    await takenOver(b.sessionId);
    await player.close();

    // Its own: 1:00 stored by its paused heartbeat, then a seek back to 0:25 the server hears of only as the 410 of a lapse
    // (nothing newer elsewhere): a new session at 0:25, still paused, no card — not "another device moved on".
    const c = await paused(153);
    await settled(c.sessionId);
    await seek(c.sessionId, 60);
    await stored(c.sessionId, 153, 60);
    await settled(c.sessionId); // ended with no report of it on its way: the next one meets the 410
    api.endSession(c.sessionId, 'expired', { silent: true });
    const lapsed = Date.now();
    await player.seekTo(25);
    const create = await until(async () => creates(153, lapsed)[0] ?? ((await player.state()).released ? { released: (await player.state()).released } : null), { timeout: 10_000, label: 'the replacement (or a release)' });
    assert.equal(create.released, undefined, `the stored 1:00 is this device's own write: no release (${JSON.stringify(create.released)})`);
    assert.ok(Math.abs(create.body.startPositionSeconds - 25) < 0.5, `at the paused place (${create.body.startPositionSeconds})`);
    const d = await untilState(player, (s) => s.sessionId && s.sessionId !== c.sessionId && s.firstFrame, { timeout: 15_000, label: 'the replacement adopted' });
    assert.ok(d.paused && d.message === null, `still paused, no card (${JSON.stringify({ paused: d.paused, message: d.message })})`);
  } finally {
    api.setContract(api.NEW_SERVER);
    reset();
    await player.close();
  }
});

test('a stop after the session ended unseen: the DELETE carries where this device stopped, the server answers 204 and keeps that late position', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(143, 20);
    const a = await untilPlaying(player, 143, 20.3);
    // A heartbeat stored (a write ≥ 1 s from the start).
    await until(() => api.rows('progress', a.sessionId).some((row) => row.saved), { timeout: 8000, label: 'a stored heartbeat' });
    // The server ends the session; the device hears nothing (its event lost, its reports held).
    api.dropEvents(['session.ended']);
    api.holdProgress(20_000);
    api.endSession(a.sessionId, 'expired', { silent: true });
    const endedAt = (await player.state()).t;
    await untilState(player, (s) => s.t >= endedAt + 2.5, { timeout: 10_000, label: 'it played on 2.5 s' });
    const position = (await player.state()).t;
    await player.close();
    const del = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the DELETE' });
    assert.equal(del.ended, 'expired', 'the session had ended (the precondition)');
    assert.ok(Math.abs(del.positionSeconds - position) < 0.6, `with the position (${del.positionSeconds} vs ${position})`);
    assert.equal(del.status, 204);
    assert.equal(del.saved, true, 'the late position written');
    assert.ok(Math.abs(api.stateOf(143).positionSeconds - del.positionSeconds) < 0.01, 'the server keeps it');
  } finally {
    reset();
    await player.close();
  }
});
