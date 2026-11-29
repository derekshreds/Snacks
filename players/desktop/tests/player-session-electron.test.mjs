// The player's session lifecycle against the server's rules, in real Electron against the in-process fake of
// the media API (tests/shell-fixtures/media-api.cjs: a lease renewed only by progress, a sweeper that ends a lapsed
// session with session.ended {expired}, 410 on an ended session). What the fake saw is the evidence: sessions, progress,
// PATCHes, DELETEs, reads of the title.
//   Progress renews the lease while playing, every heartbeatSeconds · a lapse its event never told, found by a 410 on
//   progress: a new session at this device's place with its version and tracks, after asking the server · a lapsed lease
//   while another device played on — its write landing while this device's last save was still being answered, or with
//   the server's clock behind this device's: the offer, never this device's stale playhead · a PATCH that meets a 410
//   makes the replacement session, with the quality chosen then · session.ended for another session is not this one's;
//   for this one, the stopped card · the idle release: the viewer's pause arms it, playing disarms it, a later pause counts
//   from itself; it lets a paused session go without a position, and Play then offers what another device stored.
// Each case is its own title. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilPlaying, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

// Heartbeat 2 s (the reporter's floor) and a 5 s lease: three lease periods fit in a short case; the sweeper every 0.5 s.
const api = createMediaApi({ heartbeatSeconds: 2, leaseMs: 5000, sweepMs: 500 });
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
let app;
let player;
const clock = (seconds) => `${Math.floor(seconds / 60)}:${String(Math.floor(seconds % 60)).padStart(2, '0')}`;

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

/** Until the app holds `position` as the title's stored position (the userState.changed event reached it). */
const untilStored = (itemId, position) => until(async () => {
  const stored = await player.stored(itemId);
  return stored && Math.abs(stored.positionSeconds - position) < 0.01 ? stored : null;
}, { timeout: 5000, label: `item ${itemId} stored at ${position} in the app` });

/** Until a POST /playback/sessions after `since` for `itemId`. */
const untilCreate = (since, itemId) => until(() => api.rows('create').find((row) => row.at >= since && row.body?.itemId === itemId), { timeout: 10_000, label: `a create for ${itemId}` });

const ended = (sessionId) => api.rows('event').filter((row) => row.name === 'session.ended' && row.data.sessionId === sessionId);

test('progress renews the lease while playing, every heartbeatSeconds; a lapse whose event was lost, found by a 410 on progress, asks the server, then continues on a new session at this device\'s place, its version and tracks kept', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(108, 20);
    const a = await untilPlaying(player, 108, 20.3);
    // A lease and a half of playing: the heartbeats keep the session (the server would end it after 5 s without one).
    await sleep(7500);
    let st = await player.state();
    assert.equal(st.sessionId, a.sessionId, 'the same session');
    assert.deepEqual(ended(a.sessionId), [], 'never lapsed');
    // The start's own reports (the reporter's first, the play event's: immediate, each restarting the interval) are not
    // heartbeats, and a loaded start can make more of them (a third can come right after the second). The heartbeats
    // begin with the first report a full interval after its predecessor; from there, every report of a film that plays on is
    // one — read between consecutive reports that are both `playing` (a stall's buffering report and the play report after
    // it are immediate ones, not heartbeats).
    const reports = api.rows('progress', a.sessionId).filter((row) => !row.held);
    const first = reports.findIndex((row, i) => i > 0 && row.body?.state === 'playing' && reports[i - 1].body?.state === 'playing' && row.at - reports[i - 1].at >= 1700);
    assert.ok(first > 0, `a heartbeat came (${reports.map((row) => row.at - reports[0].at)})`);
    const gaps = reports.slice(first + 1).map((row, i) => [reports[first + i], row]).filter(([prev, row]) => prev.body?.state === 'playing' && row.body?.state === 'playing').map(([prev, row]) => row.at - prev.at);
    assert.ok(gaps.length >= 2, `heartbeats renewed it (${gaps.length + 1})`);
    assert.ok(gaps.every((gap) => gap >= 1700 && gap < 3700), `every heartbeatSeconds (2 s): never faster, none skipped (${gaps})`);
    // The device sleeps / its link drops for 12 s: its reports reach nothing, the lease lapses, the server ends the
    // session — and its session.ended is lost: the first the player hears of it is a held report's 410. It played on
    // meanwhile: more than 10 s past its last write, which only the server's echo of that write tells is its own.
    api.dropEvents(['session.ended']);
    api.holdProgress(12_000);
    const gone = await until(() => api.rows('progress', a.sessionId).find((row) => row.status === 410), { timeout: 20_000, interval: 50, label: 'a 410 on progress' });
    assert.ok(ended(a.sessionId).every((row) => row.lost), 'the event never reached the app');
    // Where this device was when it heard of it: its last report (held or not) plus the time played since.
    const last = api.rows('progress', a.sessionId).filter((row) => row.at <= gone.answeredAt && row.body?.state === 'playing').at(-1);
    const local = last.body.positionSeconds + (gone.answeredAt - last.at) / 1000;
    assert.ok(local - api.stateOf(108).positionSeconds > 10, `the playhead more than 10 s past this device's last write (the precondition: ${local.toFixed(1)} vs ${api.stateOf(108).positionSeconds})`);
    // Nothing newer elsewhere: a new session where this device is, once the server was asked what it stored.
    const outcome = await until(async () => {
      const made = api.rows('create').find((row) => row.at >= gone.answeredAt && row.body?.itemId === 108);
      if (made) return { create: made };
      const card = (await player.state()).message;
      return card ? { card } : null;
    }, { timeout: 10_000, label: 'the replacement (or a card)' });
    assert.equal(outcome.card, undefined, `no card: nothing newer elsewhere — the stored place is this device's own write (${JSON.stringify(outcome.card)})`);
    const { create } = outcome;
    assert.ok(api.rows('item').some((row) => row.itemId === 108 && row.at >= gone.answeredAt && row.at <= create.at), 'the stored state read first');
    assert.ok(Math.abs(create.body.startPositionSeconds - local) < 2.5, `at this device's place (${create.body.startPositionSeconds} vs ${local.toFixed(2)})`);
    assert.deepEqual({ versionId: create.body.versionId, audioIndex: create.body.audioIndex, subtitleId: create.body.subtitleId }, { versionId: 1081, audioIndex: 1, subtitleId: 'off' }, 'its version and tracks');
    await until(async () => { const s = await player.state(); return s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying ? s : null; }, { timeout: 15_000, label: 'playing on the new session' });
    st = await player.state();
    assert.equal(st.message, null, 'no card: nothing to choose');
  } finally {
    api.dropEvents([]);
    api.releaseProgress();
    api.delays.progressAnswer = 0;
    await player.close();
  }
});

test('a lapsed lease while another device played on: the player offers both places and never resumes at its stale playhead, even when that write landed while this device\'s last save was being answered', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(109, 20);
    const a = await untilPlaying(player, 109, 20.3);
    // Paused, moved on 30 s, played again: the play's report is a changed state at a new place, so the server writes it
    // at once (and this device knows it did). It is stored on arrival and answered 4 s later (a slow way back, long enough for a busy test machine to write in between); another
    // device writes in between: on the server, that write is the newer one.
    await player.toggle();
    await until(async () => (await player.state()).paused, { label: 'paused' });
    const target = Math.round((await player.state()).t) + 30;
    const sought = Date.now();
    await player.seekTo(target);
    await until(async () => Math.abs((await player.state()).t - target) < 0.5, { label: 'moved on' });
    // The move's report answered (the seek is reported while paused) before the slow way back begins.
    await until(() => api.rows('progress', a.sessionId).some((row) => row.at >= sought && row.status === 200 && Math.abs(row.body.positionSeconds - target) < 1), { label: 'the move reported' });
    const release = api.holdAnswers(); // the answers wait until this case lets them go: no guess at the machine's speed
    try {
      const played = Date.now();
      await player.toggle();
      // The play's report: a changed state at a new place, stored on arrival (a paused heartbeat sent just before the
      // toggle took hold is not it).
      const saved = await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= played && row.body?.state !== 'paused'), { timeout: 5000, label: 'the play reported' });
      assert.ok(saved.saved, `the play's report was stored on arrival (the precondition: ${JSON.stringify({ saved: saved.saved, state: saved.body?.state })})`);
      api.writeState(109, { positionSeconds: 70, completed: false, lastPlayedAt: api.iso() });
      assert.equal(saved.status, undefined, 'the write came before that save\'s answer (the precondition: it is still held)');
    } finally {
      release();
    }
    // Then the device sleeps / loses its link: the lease lapses.
    api.holdProgress(8000);
    await until(() => ended(a.sessionId)[0], { timeout: 12_000, interval: 100, label: 'the lease lapsed' });
    const lapsed = ended(a.sessionId)[0];
    const card = await untilState(player, (s) => s.message?.kind === 'resume' || api.rows('create').some((row) => row.at >= lapsed.at && row.body?.itemId === 109), { timeout: 10_000, label: 'the offer (or a new session)' });
    assert.deepEqual(api.rows('create').filter((row) => row.at >= lapsed.at && row.body?.itemId === 109).map((row) => row.body.startPositionSeconds), [], 'no session at the stale playhead');
    assert.equal(card.message.choice, 'elsewhere', JSON.stringify(card.message));
    assert.equal(card.message.actions[0], 'Resume from 1:10', `the other device's place first (${JSON.stringify(card.message.actions)})`);
    assert.ok(api.rows('item').some((row) => row.itemId === 109 && row.at >= lapsed.at), 'the stored state was read');
    assert.deepEqual(api.rows('create').filter((row) => row.at >= lapsed.at && row.body?.itemId === 109), [], 'no session at the stale playhead');
    const pressed = Date.now();
    await player.pressAction(0);
    const create = await until(() => api.rows('create').find((row) => row.at >= pressed && row.body?.itemId === 109), { timeout: 10_000, label: 'the chosen resume' });
    assert.ok(Math.abs(create.body.startPositionSeconds - 70) < 1, `at the other device's 70 s (${create.body.startPositionSeconds})`);
  } finally {
    api.releaseProgress();
    api.delays.progressAnswer = 0;
    await player.close();
  }
});

test('with the server\'s clock 2.5 s behind this device\'s, a lapse while another device played on still offers both places, never the stale playhead', { skip, timeout: 60_000 }, async () => {
  api.setSkew(-2500);
  api.setContract(api.OLD_SERVER); // the fake is the current server by default: the clock from expiresAt − the lease (session.js) is what this case checks: an older server without these members (no serverTime, no leaseSeconds)
  try {
    await player.play(133, 20);
    const a = await untilPlaying(player, 133, 20.3);
    await player.toggle();
    await until(async () => (await player.state()).paused, { label: 'paused' });
    const target = Math.round((await player.state()).t) + 30;
    const seekAt = Date.now();
    await player.seekTo(target);
    await until(async () => Math.abs((await player.state()).t - target) < 0.5, { label: 'moved on' });
    // The seek's own report (paused, at the target) answered before the play: the play's report is then a report of its own.
    await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= seekAt && row.status === 200 && Math.abs(row.body?.positionSeconds - target) < 1), { timeout: 8000, label: 'the seek reported' });
    const played = Date.now();
    await player.toggle();
    // This device's latest save at the new place: the play's report (a changed state) — or, when the seek's report was
    // already stored there (it came 2 s or more after the pause's, which a loaded machine makes likely: then the play's is
    // within 1 s of that mark and writes nothing), the first heartbeat past it. Either is a write of this device's,
    // answered at once (the play's report alone would fail this precondition on a loaded machine).
    const saved = await until(() => api.rows('progress', a.sessionId).find((row) => row.at >= played && row.status === 200 && row.saved), { timeout: 8000, label: 'a save at the new place' });
    assert.ok(saved.saved, 'stored (the precondition)');
    // The other device's write comes after that save on the server's clock.
    await until(() => Date.now() > saved.at, { label: 'a moment after the save' });
    // Another device goes back to 12 s before this device's save (more than 10 s from its playhead, and 12 s is not this
    // device's own write, which is within 2 s of its save), after it; on the server's clock its write is the newer one,
    // on this device's it looks 2.2 s older than that save.
    const other = api.writeState(133, { positionSeconds: saved.body.positionSeconds - 12, completed: false, lastPlayedAt: api.iso() });
    assert.ok(Date.parse(other.lastPlayedAt) < saved.at, 'on this device\'s clock the other write looks older (the precondition)');
    api.holdProgress(8000);
    await until(() => ended(a.sessionId)[0], { timeout: 12_000, interval: 100, label: 'the lease lapsed' });
    const lapsed = ended(a.sessionId)[0];
    // On a failure from here: what the server saw (a failure at the stale-playhead check would otherwise leave no record of
    // why): the session's progress rows, the creates, and the title's state reads
    // (#freshChoice's read, capped at 3 s, player.js) with their times against the lapse.
    const dump = (label) => console.log(`# DIAG player-session skewed lapse ${label} ${JSON.stringify({
      lapsedAt: lapsed.at, savedAt: saved.at, savedPosition: saved.body?.positionSeconds, other: other.positionSeconds,
      progress: api.rows('progress', a.sessionId).map((row) => ({ at: row.at - lapsed.at, status: row.status ?? null, saved: row.saved, position: row.body?.positionSeconds, state: row.body?.state })),
      creates: api.rows('create').filter((row) => row.body?.itemId === 133).map((row) => ({ at: row.at - lapsed.at, start: row.body?.startPositionSeconds })),
      stateReads: api.requests.filter((row) => row.method === 'GET' && /\/items\/133(\?|$)|\/me\/state|userState/.test(row.path)).map((row) => ({ at: row.at - lapsed.at, path: row.path, done: row.done })),
    })}`);
    let card;
    try {
      card = await untilState(player, (s) => s.message?.kind === 'resume' || api.rows('create').some((row) => row.at >= lapsed.at && row.body?.itemId === 133), { timeout: 10_000, label: 'the offer (or a new session)' });
      assert.deepEqual(api.rows('create').filter((row) => row.at >= lapsed.at && row.body?.itemId === 133).map((row) => row.body.startPositionSeconds), [], 'no session at the stale playhead');
    } catch (error) {
      dump('FAILED');
      throw error;
    }
    assert.equal(card.message.choice, 'elsewhere', JSON.stringify(card.message));
    assert.equal(card.message.actions[0], `Resume from ${clock(saved.body.positionSeconds - 12)}`, JSON.stringify(card.message.actions));
    assert.deepEqual(api.rows('create').filter((row) => row.at >= lapsed.at && row.body?.itemId === 133), [], 'no session at the stale playhead');
  } finally {
    api.setContract(api.NEW_SERVER);
    api.setSkew(0);
    api.releaseProgress();
    await player.close();
  }
});

test('a PATCH that meets a 410 (the session ended, its event lost) makes the replacement session at the playhead, with the quality chosen then', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(119, 10);
    const a = await untilPlaying(player, 119, 10.5);
    api.endSession(a.sessionId, 'expired', { silent: true });
    // The heartbeats reach nothing for a while (so only the PATCH can learn the session is gone), and the viewer asks for
    // the Original: a quality the server makes, so the player asks it (PATCH).
    api.holdProgress(10_000);
    const asked = Date.now();
    await player.pickQuality('Original');
    const patch = await until(() => api.rows('patch', a.sessionId).find((row) => row.at >= asked), { timeout: 5000, label: 'the PATCH' });
    assert.equal(patch.body.quality, 'original', JSON.stringify(patch.body));
    const local = patch.body.positionSeconds;
    const create = await until(() => api.rows('create').find((row) => row.at >= patch.at && row.body?.itemId === 119), { timeout: 5000, label: 'the replacement after the 410' });
    assert.ok(create.at - patch.at < 2500, `made by the PATCH's 410 (${create.at - patch.at} ms after it; a held heartbeat is answered ≥ 8 s after)`);
    assert.ok(Math.abs(create.body.startPositionSeconds - local) < 4, `at the playhead (${create.body.startPositionSeconds} vs ${local})`);
    assert.equal(create.body.quality, 'original', 'the quality the viewer chose at that moment');
    await until(async () => { const s = await player.state(); return s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying ? s : null; }, { timeout: 15_000, label: 'playing on the replacement' });
    assert.equal((await player.state()).message, null, 'no card');
  } finally {
    api.releaseProgress();
    api.delays.progressAnswer = 0;
    await player.close();
  }
});

test('session.ended for another session (another device\'s title) is not this one\'s: playing on; this session\'s own stops it', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(112, 20);
    const a = await untilPlaying(player, 112, 20.3);
    const before = Date.now();
    // Another device of this profile plays this title too, and is stopped from elsewhere: the server publishes its
    // session.ended to every event stream of the profile, this one's included.
    const other = api.openSession(112);
    api.endSession(other, 'revoked');
    // The event reached the app: a change written after it is in the app's user state (events arrive in order).
    api.writeState(110, { positionSeconds: 33, completed: false, lastPlayedAt: api.iso() });
    await untilStored(110, 33);
    await sleep(1600); // longer than the stopped card's grace (REVOKED_GRACE_MS 1 s)
    const st = await player.state();
    assert.equal(st.sessionId, a.sessionId, 'the same session');
    assert.equal(st.message, null, 'no card');
    assert.equal(st.elementPlaying, true, 'playing on');
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'not let go');
    assert.deepEqual(api.rows('create').filter((row) => row.at >= before && row.body?.itemId === 112), [], 'not replaced');
    // This session's own: the stopped card.
    api.endSession(a.sessionId, 'revoked');
    const card = await until(async () => { const s = await player.state(); return s.message?.kind === 'ended' ? s : null; }, { timeout: 8000, label: 'the stopped card' });
    assert.match(card.message.title, /another device/);
  } finally {
    api.releaseProgress();
    api.delays.progressAnswer = 0;
    await player.close();
  }
});

test('the idle release: the viewer\'s pause arms it, playing disarms it, a later pause counts from itself; due, it lets the session go without a position, and Play then asks the server and offers where another device got to', { skip, timeout: 60_000 }, async () => {
  // The page's clocks under the test's hand: the 20-minute timer is reached through the player's own arming.
  await player.installClocks();
  const IDLE = 20 * 60_000;
  // One timer, armed for the idle time (± 2 s), just now (within 15 s: not a leftover).
  const near = (timers) => timers.length === 1 && Math.abs(timers[0].ms - IDLE) < 2000 && timers[0].dueIn > IDLE - 15_000;
  try {
    await player.play(116, 20);
    const a = await untilPlaying(player, 116, 20.3);
    assert.deepEqual(await player.longTimers(), [], 'nothing armed while playing');
    await player.toggle();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.state === 'paused'), { label: 'the pause reported' });
    assert.ok(near(await player.longTimers()), `the pause itself armed it (${JSON.stringify(await player.longTimers())})`);
    // Playing again disarms it.
    await player.toggle();
    await until(async () => (await player.state()).elementPlaying, { label: 'playing again' });
    assert.deepEqual(await player.longTimers(), [], 'disarmed by playing');
    // 21 minutes of playing later the viewer pauses again: the idle time counts from this pause, not the first.
    await player.advance({ wall: 21 * 60_000 });
    const second = Date.now();
    await player.toggle();
    await until(() => api.rows('progress', a.sessionId).some((row) => row.at >= second && row.body?.state === 'paused'), { label: 'the second pause reported' });
    await sleep(1500);
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'a second pause does not release at once');
    assert.equal((await player.state()).released, null);
    assert.ok(near(await player.longTimers()), `armed again for 20 minutes (${JSON.stringify(await player.longTimers())})`);
    // The 20 minutes pass: the session goes without a position (what the server stored stands), no more heartbeats.
    assert.equal(await player.fireLong(), true);
    const deleted = await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'the idle release' });
    assert.equal(deleted.positionSeconds, null, 'no position: what the server stored stands');
    assert.equal((await player.state()).released?.reason, 'idle');
    await sleep(2500); // more than a heartbeat
    assert.deepEqual(api.rows('progress', a.sessionId).filter((row) => row.at > deleted.at), [], 'no heartbeat after it');
    // Meanwhile another device watched on to 60 s. Play here: the server is asked first, and both places are offered.
    api.writeState(116, { positionSeconds: 60, completed: false, lastPlayedAt: api.iso() });
    await untilStored(116, 60);
    const played = Date.now();
    await player.toggle();
    const card = await until(async () => { const s = await player.state(); return s.message?.kind === 'resume' ? s : null; }, { timeout: 8000, label: 'the offer' });
    assert.ok(api.rows('item').some((row) => row.itemId === 116 && row.at >= played), 'the stored state read first');
    assert.deepEqual(card.message.actions.slice(0, 2), ['Resume from 1:00', `Resume here from ${card.message.actions[1].replace(/^Resume here from /, '')}`]);
    assert.deepEqual(api.rows('create').filter((row) => row.at >= played && row.body?.itemId === 116), [], 'no session until a place is chosen');
    await player.pressAction(0);
    const create = await untilCreate(played, 116);
    assert.ok(Math.abs(create.body.startPositionSeconds - 60) < 1, `resumes at the other device's 60 s (${create.body.startPositionSeconds})`);
  } finally {
    api.releaseProgress();
    api.delays.progressAnswer = 0;
    await player.close();
  }
});
