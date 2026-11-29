// Contract members the player consumes with feature detection: the writer on userState.changed, the progress answer's own
// write stamp, `leaseSeconds` and the `access` end reason — in real Electron against the in-process fake of the media API
// with each one turned on (tests/shell-fixtures/media-api.cjs setContract; this file starts every case from an older server
// without these members — OLD_SERVER — while the fake is the current server by default):
//   the writer on userState.changed: another device's write at the very place this paused device reported is a takeover,
//   whatever the mirror says; this device's own write is its own even when the report's answer was lost and on a file
//   whose container starts later (StoreOffset) · `leaseSeconds`: a 90 s lease read as 90 s (the 60 s constant would
//   misplace every stamp by 30 s and miss a takeover) · `access`: a session ended by an access change is replaced at the
//   position, without a card.
// Each case is its own title (170, 185–189; 189 also for the cases that learn whether the server names access changes).
// Needs ffmpeg for the synthetic media.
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
  reset(); // every case turns its member on over an older server without them (the fake is the current server by default)
});

after(async () => {
  if (app) await app.close();
  if (api) await api.stop();
});

const creates = (itemId, since = 0) => api.rows('create').filter((row) => row.at >= since && row.body?.itemId === itemId);
const OFF = api?.OLD_SERVER;

function reset() {
  api.setContract(OFF);
  api.releaseProgress();
  api.dropEvents([]);
  api.delays.create = 0;
  api.delays.item = 0;
}

/** Paused at `at` with a stored report there (the precondition of every takeover case). */
async function pausedStored(itemId, at) {
  await player.play(itemId, at);
  // More than a second from the start (the session's mark): the pause report is a write.
  const a = await untilPlaying(player, itemId, at + 1.6);
  await player.toggle();
  await untilState(player, (s) => s.paused, { label: 'paused' });
  await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.state === 'paused' && row.status === 200), { timeout: 8000, label: 'the pause reported' });
  return a;
}

test('another device\'s write at exactly a place this device reported while the server\'s word on that report was unknown is never taken for its own — after a lapse, no silent resume over it', { skip, timeout: 60_000 }, async () => {
  api.setContract({ writerEcho: true });
  try {
    const a = await pausedStored(185, 30);
    // The server's save interval (2 s, ShouldSaveProgress) over since the pause's report: the next report it takes is due.
    const pauseRow = api.rows('progress', a.sessionId).findLast((row) => row.body?.state === 'paused' && row.status === 200);
    await until(() => Date.now() >= pauseRow.at + 2000, { label: 'the save interval over' });
    // A report that fails: the mirror no longer knows the server's save interval, so the next ones are undecided for it.
    api.failNext('progress', 500, { error: 'server_error', message: 'Something went wrong.' }, ({ session }) => session.sessionId === a.sessionId);
    await player.seekTo(40);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 500), { timeout: 5000, label: 'the failed report' });
    await player.seekTo(60);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.positionSeconds === 60 && row.saved), { timeout: 5000, label: 'the server writes 1:00' });
    // The seek's confirmation, at 1:00 too: a report there the mirror cannot decide (the precondition).
    const taken = await until(async () => {
      const list = await app.page.evaluate(() => globalThis.snacksPlayerDebug.taken);
      return list.some((report) => report.positionSeconds === 60 && report.stored === null) ? list : null;
    }, { timeout: 8000, label: 'a report at 1:00 the mirror cannot decide (the precondition)' });
    assert.ok(taken.some((report) => report.positionSeconds === 60 && report.stored === null), `a report at 1:00 the mirror cannot decide (the precondition): ${JSON.stringify(taken.slice(-3))}`);
    // Another device writes exactly 1:00 now, inside that report's window; this device then moves on and its lease lapses.
    api.writeState(185, { positionSeconds: 60 });
    // The other device's write reached the app (its userState.changed) before this device moves.
    await until(() => app.page.evaluate(() => import('/js/core/store.js').then((m) => m.userState.get(185)?.positionSeconds)).then((p) => p === 60), { timeout: 5000, label: 'the other device\'s write in the app' });
    await player.seekTo(25);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.body?.positionSeconds === 25), { timeout: 5000, label: 'the move reported' });
    const lapsedAt = Date.now();
    api.holdProgress(9000, { fail: true });
    const st = await untilState(player, (s) => s.released, { timeout: 15_000, label: 'let go after the lapse' });
    assert.equal(st.released.reason, 'lapsed', 'another device moved on: no session until Play');
    assert.deepEqual(api.rows('create').filter((row) => row.at >= lapsedAt && row.body?.itemId === 185).map((row) => row.body.startPositionSeconds), [], 'no silent new session at 0:25 over the other device\'s 1:00');
  } finally {
    reset();
    await player.close();
  }
});

test('this device\'s own write is its own when the report\'s answer was lost, and on a file that starts at 1.5 s — the lapse resumes here, no card', { skip, timeout: 90_000 }, async () => {
  api.setContract({ writerEcho: true });
  try {
    for (const itemId of [186, 170]) {
      await player.play(itemId, 20);
      const a = await untilPlaying(player, itemId, 20.3);
      await until(() => api.rows('progress', a.sessionId).some((row) => row.saved), { timeout: 8000, label: 'a stored report' });
      // Played on 1.5 s past the latest write (a heartbeat may have written since): the pause's report is then a write of its
      // own (1 s from the mark).
      await untilState(player, (s) => s.t >= api.rows('progress', a.sessionId).findLast((row) => row.saved).body.positionSeconds + 1.5, { timeout: 8000, label: 'played on past the stored place' });
      // The pause's report is stored and announced, but its answer never comes back; the lease then lapses (5 s).
      api.holdProgress(9000, { store: true });
      await player.toggle();
      const lost = await until(() => api.rows('progress', a.sessionId).find((row) => row.answerLost && row.saved), { timeout: 8000, label: 'a stored report whose answer is lost' });
      const stored = api.stateOf(itemId);
      if (itemId === 170) assert.equal(Math.round((lost.body.positionSeconds - stored.positionSeconds) * 1000) / 1000, 1.5, 'stored as position − 1.5 s (StoreOffset, the precondition)');
      // Paused through the lapse: nothing newer elsewhere (the stored place is this device's own) — a new session at the
      // paused place, still paused, no card; without the writer this would be "Watched on another device".
      const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId, { timeout: 20_000, label: 'a new session after the lapse' });
      await sleep(800);
      const st = await player.state();
      assert.equal(st.message, null, `no "Watched on another device" card for its own progress (${itemId})`);
      assert.equal(st.released, null, 'not let go: resumed here');
      assert.equal(b.paused, true, 'still paused');
      api.releaseProgress();
      await player.close();
      await until(async () => !(await player.state()).open, { label: 'closed' });
    }
  } finally {
    reset();
    await player.close();
  }
});

test('a session that names a 90 s lease — the server\'s clock is read with it, so another device\'s write right after this pause is a takeover', { skip, timeout: 60_000 }, async () => {
  api.setContract({ leaseEcho: 90 });
  try {
    const a = await pausedStored(187, 30);
    // Every report of this device answered: the write that follows is after the last of them.
    await until(() => api.rows('progress', a.sessionId).every((row) => row.status !== undefined), { label: 'no report on its way' });
    await until(() => Date.now() > api.rows('progress', a.sessionId).at(-1).at, { label: 'a moment after it' });
    api.writeState(187, { positionSeconds: 61 }); // now, after this device's last report
    await until(() => api.rows('delete', a.sessionId)[0], { timeout: 5000, label: 'let go: the other device\'s write is the newer one' });
    const st = await player.state();
    assert.equal(st.released?.reason, 'takeover');
  } finally {
    reset();
    await player.close();
  }
});

test('a session ended for an access change (`access`) is replaced at the position at once, with no card', { skip, timeout: 60_000 }, async () => {
  api.setContract({ accessReason: true });
  try {
    await player.play(188, 20);
    const a = await untilPlaying(player, 188, 20.3);
    const since = Date.now();
    api.endSession(a.sessionId, 'access');
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying, { timeout: 15_000, label: 'the replacement playing' });
    assert.equal(b.message, null, 'no "stopped" card');
    const create = creates(188, since)[0];
    assert.ok(Math.abs(create.body.startPositionSeconds - a.t) < 4, `at the position (${create.body.startPositionSeconds} vs ${a.t})`);
  } finally {
    reset();
    await player.close();
  }
});

test('an `access` end as the server sends it, then the profile\'s tokens deleted and auth.revoked {profile} — the token is renewed silently and the replacement plays at the position, with no card', { skip, timeout: 60_000 }, async () => {
  api.setContract({ accessReason: true });
  try {
    await player.play(188, 20);
    const a = await untilPlaying(player, 188, 20.3);
    const since = Date.now();
    const from = api.requests.length;
    api.endSession(a.sessionId, 'access'); // as the server does it: the end, the profile's tokens deleted, auth.revoked {profile}
    const b = await untilState(player, (s) => s.sessionId && s.sessionId !== a.sessionId && s.elementPlaying, { timeout: 20_000, label: 'the replacement playing' });
    assert.equal(b.message, null, 'no "stopped" or "paused" card');
    const create = creates(188, since).find((row) => row.status === 200) ?? creates(188, since)[0];
    assert.ok(Math.abs(create.body.startPositionSeconds - a.t) < 4, `at the position (${create.body.startPositionSeconds} vs ${a.t})`);
    const minted = api.requests.slice(from).filter((row) => row.method === 'POST' && /\/auth\/token$/.test(row.path)).length;
    assert.ok(minted >= 1, `a new access token asked silently (${minted})`);
  } finally {
    reset();
    await player.close();
  }
});

// ---- The writer / echo rules at their edges: a replaced session, an older state's writer, an exact stamp, a PATCH ----

/** Lapses the session `a` while paused: its reports reach nothing until the lease ends (5 s here). */
async function lapsePaused(sessionId) {
  const since = Date.now();
  api.holdProgress(9000, { fail: true });
  await until(() => api.session(sessionId)?.ended, { timeout: 15_000, label: 'the lease lapsed' });
  return since;
}

test('this device\'s own write by a session it has replaced since (the server forgot it: a 404 recreate), announced after the replacement, is still its own — no takeover of a paused player 30 s away', { skip, timeout: 90_000 }, async () => {
  api.setContract({ writerEcho: true });
  const LATE = 6000;
  try {
    await player.play(147, 20);
    const a = await untilPlaying(player, 147, 20.3);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.saved), { timeout: 8000, label: 'a stored report' });
    api.delays.events = LATE; // the event stream runs late: the echo of the next write comes after the replacement
    await player.seekTo(60);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.saved && Math.abs(row.body.positionSeconds - 60) < 1), { timeout: 8000, label: 'the first session writes 1:00' });
    const echo = await until(() => api.rows('event').find((row) => row.name === 'userState.changed' && row.late && row.data.changed[0].writer?.sessionId === a.sessionId && Math.abs(row.data.changed[0].userState.positionSeconds - 60) < 1), { timeout: 5000, label: 'the echo of 1:00 on its way' });
    // The viewer moves on to 1:30; the server no longer knows the first session (its next report: 404) — a new one there,
    // made without reading the stored state (only a lapse asks it).
    api.failNext('progress', 404, { error: 'not_found', message: 'No such playback session.' }, ({ session }) => session.sessionId === a.sessionId);
    await player.seekTo(90);
    const b = await untilState(player, (st) => st.sessionId && st.sessionId !== a.sessionId && st.firstFrame, { timeout: 15_000, label: 'the replacement at 1:30' });
    await player.toggle();
    await untilState(player, (st) => st.paused, { label: 'paused' });
    assert.ok(Date.now() < echo.at + LATE, 'paused before the echo arrives (the precondition)');
    // Now the first session's 1:00 write reaches the app, naming that session: this device's own, 30 s from where it is.
    await until(() => app.page.evaluate(() => import('/js/core/store.js').then((m) => m.userState.get(147)?.positionSeconds)).then((p) => Math.abs(p - 60) < 1), { timeout: LATE + 3000, label: 'the late echo applied' });
    await sleep(500);
    const st = await player.state();
    assert.equal(st.sessionId, b.sessionId, 'the replacement session stays');
    assert.equal(st.released, null, 'no takeover: the write was this device\'s own');
    assert.deepEqual(api.rows('delete', b.sessionId), [], 'not let go');
  } finally {
    api.delays.events = 0;
    reset();
    await player.close();
  }
});

test('a writer the event stream named for an older state never decides a newer state read from /items — another device\'s write that arrived without its event is another device\'s', { skip, timeout: 90_000 }, async () => {
  api.setContract({ writerEcho: true });
  try {
    const a = await pausedStored(148, 30);
    const own = await until(() => app.page.evaluate(() => import('/js/core/store.js').then((m) => m.userState.writerOf?.(148) ?? null)), { timeout: 5000, label: 'the own write\'s writer from the event (the precondition)' });
    assert.equal(own.sessionId, a.sessionId);
    // Another device moves on to 1:30; its event never arrives here.
    api.dropEvents(['userState.changed']);
    api.writeState(148, { positionSeconds: 90 });
    const lapsedAt = await lapsePaused(a.sessionId);
    const st = await untilState(player, (s) => s.released, { timeout: 20_000, label: 'let go after the lapse' });
    assert.equal(st.released.reason, 'lapsed', 'the stored 1:30 is another device\'s: no session until Play');
    assert.deepEqual(creates(148, lapsedAt).map((row) => row.body.startPositionSeconds), [], 'no silent new session over it');
  } finally {
    reset();
    await player.close();
  }
});

test('an exact own stamp is that stamp alone — another device\'s write at this device\'s place half a second after its pause is a takeover', { skip, timeout: 60_000 }, async () => {
  api.setContract({ progressEcho: true });
  try {
    const a = await pausedStored(149, 30);
    const pause = api.rows('progress', a.sessionId).find((row) => row.body?.state === 'paused' && row.saved);
    const stamp = Date.parse(api.stateOf(149).lastPlayedAt);
    const taken = await until(async () => (await app.page.evaluate(() => globalThis.snacksPlayerDebug.taken))
      .find((report) => report.stored === true && Math.abs(report.positionSeconds - pause.body.positionSeconds) < 0.01), { timeout: 5000, label: 'the pause\'s answer taken' });
    assert.equal(taken.exact, true, 'the pause\'s answer said it wrote, and when (the precondition)');
    assert.equal(taken.wroteAt, stamp);
    // This device moves on while paused (its report < 2 s after the pause writes nothing), then another device writes where
    // this one paused, 500 ms after this device's write.
    await player.seekTo(pause.body.positionSeconds + 60);
    await until(() => api.rows('progress', a.sessionId).some((row) => row.status === 200 && row.body?.positionSeconds > pause.body.positionSeconds + 50 && !row.saved), { timeout: 5000, label: 'the move reported, not written' });
    api.writeState(149, { positionSeconds: pause.body.positionSeconds, lastPlayedAt: api.iso(stamp + 500) });
    await until(() => api.rows('delete', a.sessionId)[0], { timeout: 6000, label: 'let go: another device took over' });
    assert.equal((await player.state()).released?.reason, 'takeover');
  } finally {
    reset();
    await player.close();
  }
});

test('a PATCH answer that names another session (a server that replaces it) makes that session this device\'s own too — its write, announced late, is no takeover of the paused player 30 s away', { skip, timeout: 90_000 }, async () => {
  api.setContract({ writerEcho: true });
  try {
    await player.play(171, 20);
    const a = await untilPlaying(player, 171, 20.3);
    api.options.patchNewSession = true;
    await player.pickSubtitleId('vob1'); // burned in: a PATCH
    const patch = await until(() => api.rows('patch', a.sessionId).find((row) => row.newSessionId && row.status === 200), { timeout: 8000, label: 'the PATCH answered with another session' });
    const b = await untilState(player, (s) => s.sessionId === patch.newSessionId && s.elementPlaying, { timeout: 15_000, label: 'playing on the session the PATCH named' });
    api.delays.events = 3000;
    // (Its HLS rendition is the fake's 60 s one: places within it.)
    await player.seekTo(25);
    await until(() => api.rows('progress', b.sessionId).some((row) => row.saved && Math.abs(row.body.positionSeconds - 25) < 1), { timeout: 8000, label: 'it writes 0:25' });
    await player.seekTo(55);
    await player.toggle();
    await untilState(player, (s) => s.paused && Math.abs(s.t - 55) < 2, { timeout: 8000, label: 'paused at 0:55' });
    await until(() => api.rows('event').some((row) => row.name === 'userState.changed' && row.late && row.data.changed[0].writer?.sessionId === b.sessionId && Math.abs(row.data.changed[0].userState.positionSeconds - 25) < 1), { timeout: 5000, label: 'the late echo of 0:25 sent' });
    await sleep(3500);
    const st = await player.state();
    assert.equal(st.released, null, 'no takeover: its own write');
    assert.equal(st.sessionId, b.sessionId);
  } finally {
    api.delays.events = 0;
    api.options.patchNewSession = false;
    reset();
    await player.close();
  }
});

// ---- `access` support known from the first session (player.js's call to recovery.js noteSessionAnswer, not only
// recovery.js itself) ----

test('support for the `access` end reason is known from the first session answer that names its lease (`leaseSeconds` comes with `access`): after one create on such a server the page takes a `revoked` at its word; a server without leaseSeconds keeps the timing guess', { skip, timeout: 60_000 }, async () => {
  const known = () => app.page.evaluate(async () => {
    const [{ accessReasonKnown }, { session }] = await Promise.all([import('/js/player/recovery.js'), import('/js/core/session.js')]);
    return accessReasonKnown({ server: session.current.server?.url ?? null });
  });
  try {
    api.setContract(api.OLD_SERVER);
    await app.page.evaluate(() => import('/js/player/recovery.js').then((m) => m.accessReasonKnown({ reset: true })));
    // An older server (no leaseSeconds): nothing learnt from its sessions.
    await player.play(189, 20);
    await untilPlaying(player, 189, 20.3);
    assert.equal(await known(), false, 'a session without leaseSeconds says nothing of the `access` end reason');
    await player.close();
    // A server that names its lease: its first session's answer carries `leaseSeconds`.
    api.setContract({ leaseEcho: 60 });
    await player.play(189, 20);
    const b = await untilPlaying(player, 189, 20.3);
    assert.ok(api.rows('create').some((row) => row.sessionId === b.sessionId), 'the create (the precondition)');
    assert.equal(await known(), true, 'known from that first answer, before any `access` end was ever seen');
  } finally {
    reset();
    await player.close();
  }
});

test('a server whose GET /server says `features.accessEndReason: true` is known to name access changes from the page\'s first play — before any session answer could say so (no leaseSeconds here); the leaseSeconds guess stays the fallback (the case above)', { skip, timeout: 90_000 }, async () => {
  const known = () => app.page.evaluate(async () => {
    const [{ accessReasonKnown }, { session }] = await Promise.all([import('/js/player/recovery.js'), import('/js/core/session.js')]);
    return accessReasonKnown({ server: session.current.server?.url ?? null });
  });
  try {
    api.setContract({ ...api.OLD_SERVER, accessEndReason: true });
    // A fresh page (the features are asked once per server and page, at its first create).
    await app.page.reload();
    await app.page.waitForFunction(() => location.hash.startsWith('#/home') && document.querySelector('#view'), null, { timeout: 60_000 });
    assert.equal(await known(), false, 'nothing known before a play (the precondition)');
    const from = api.requests.length;
    await player.play(189, 20);
    const b = await untilPlaying(player, 189, 20.3);
    const create = api.rows('create').find((row) => row.sessionId === b.sessionId);
    assert.ok(create, 'the create (leaseEcho off: its answer names no lease — the fallback cannot have said it)');
    await until(() => known(), { timeout: 5000, label: 'known from GET /server' });
    assert.equal(api.requests.slice(from).filter((row) => row.method === 'GET' && row.path === '/api/media/v1/server').length, 1, 'asked once');
  } finally {
    api.setContract({ accessEndReason: false });
    reset();
    await player.close();
  }
});
