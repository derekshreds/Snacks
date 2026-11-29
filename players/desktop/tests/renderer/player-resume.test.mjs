// Other devices: the release rule (a DELETE writes only a playhead that moved since the last
// stored report), resumePoint, takenOver and the paused-idle timer. Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSessionClient, dueByServer, writesPosition, completesAt, positionMoved, serverTime, SAVE_INTERVAL_MS, LEASE_MS } from '../../renderer/js/player/session.js';
import { resumePoint, takenOver, nearEnd, createIdleRelease, ELSEWHERE_SECONDS, IDLE_PAUSED_MS, IDLE_HIDDEN_MS } from '../../renderer/js/player/resume-point.js';

const flush = () => new Promise((resolve) => setImmediate(resolve));

function fakeApi() {
  const calls = [];
  const make = (method) => (path, body, options) => {
    let resolve;
    const promise = new Promise((res) => {
      resolve = res;
    });
    calls.push({ method, path, body: method === 'del' ? undefined : body, options: method === 'del' ? body : options, resolve });
    return promise;
  };
  return { calls, post: make('post'), patch: make('patch'), del: make('del') };
}

function reporterWith({ position, state = 'paused', clock, session = {} }) {
  const api = fakeApi();
  const client = createSessionClient({ api, setTimer: () => 0, clearTimer: () => {} });
  const snap = { positionSeconds: position, state };
  const oks = [];
  const reporter = client.reporter({ sessionId: 'ps_laptop0001', heartbeatSeconds: 10, ...session }, {
    snapshot: () => ({ ...snap }),
    onOk: (payload, info) => oks.push({ position: payload.positionSeconds, saved: info.saved, sentAt: info.sentAt, ...(info.serverAt !== null ? { serverAt: info.serverAt } : {}) }),
    now: () => clock.t,
  });
  return { api, reporter, snap, oks };
}

test('server write rule mirrored, never claiming a write the server did not make: due, ≥ 1 s from the mark, ≥ 10 s or completing', () => {
  // Due (ShouldSaveProgress): the first, a state other than the previous report's, or ≥ 3 s (2 s + margin) after it.
  assert.equal(dueByServer(null, 'playing', 0), true);
  const previous = { state: 'playing', at: 1000, uncertain: false };
  assert.equal(dueByServer(previous, 'paused', 1001), true, 'a pause is due at once');
  assert.equal(dueByServer(previous, 'playing', 1000 + SAVE_INTERVAL_MS - 1), false, 'too soon in the same state');
  assert.equal(dueByServer(previous, 'playing', 1000 + SAVE_INTERVAL_MS), true);
  assert.equal(dueByServer({ ...previous, uncertain: true }, 'paused', 1500), false, 'after an unanswered report only the interval tells');
  // Written (SaveAsync): ≥ 1 s from the mark (the last write, or the session's start), ≥ 10 s unless it completes.
  assert.equal(writesPosition(102.3, 9.64), false, 'under the 10 s minimum');
  assert.equal(writesPosition(102.3, 10.07), true);
  assert.equal(writesPosition(40, 40.9), false, 'within 1 s of the mark: unchanged');
  assert.equal(writesPosition(40, 41), true, 'exactly 1 s is written (the server compares < 1.0)');
  assert.equal(writesPosition(null, 12), true, 'no mark known: written');
  assert.equal(writesPosition(0, 9.5, { durationSeconds: 10 }), true, 'a short title completes under 10 s');
  assert.equal(writesPosition(0, 8, { durationSeconds: 120, creditsStartSeconds: 7.5 }), true, 'at the credits it completes');
  assert.equal(completesAt(108, { durationSeconds: 120 }), true);
  assert.equal(completesAt(107.9, { durationSeconds: 120 }), false);
  assert.equal(completesAt(100, { durationSeconds: 120, creditsStartSeconds: 100 }), true);
  // The server's clock when it took a report: its expiresAt less the 60 s lease.
  assert.equal(LEASE_MS, 60_000);
  assert.equal(serverTime('2026-11-07T10:01:00.250Z'), Date.parse('2026-11-07T10:00:00.250Z'));
  assert.equal(serverTime(undefined), null);
  const saved = { positionSeconds: 10, state: 'playing', at: 1000 };
  assert.equal(positionMoved(null, 12), true, 'nothing stored yet: write');
  assert.equal(positionMoved(saved, 10.9), false);
  assert.equal(positionMoved(saved, 11), true);
  assert.equal(positionMoved(saved, null), false, 'null never writes');
});

test('release rule: a paused device\'s DELETE carries no position; one that played on since its last stored report does', async () => {
  const clock = { t: 0 };
  const paused = reporterWith({ position: 1804.149, clock });
  paused.reporter.report(); // the pause report
  clock.t = 650; // its answer comes back later: the server wrote it in between
  paused.api.calls[0].resolve({ expiresAt: '2026-11-07T10:01:00.000Z' });
  await flush();
  assert.deepEqual(paused.oks, [{ position: 1804.149, saved: true, sentAt: 0, serverAt: Date.parse('2026-11-07T10:00:00.000Z') }], 'stamped with when it left, and with the server\'s own clock when it took it');
  assert.equal(paused.reporter.saved.positionSeconds, 1804.149);
  paused.reporter.end(1804.149);
  assert.equal(paused.api.calls[1].method, 'del');
  assert.equal(paused.api.calls[1].options, undefined, 'close of a paused player: no stale position over another device\'s progress');

  const played = reporterWith({ position: 100, state: 'playing', clock });
  played.reporter.report();
  played.api.calls[0].resolve({});
  await flush();
  played.reporter.end(130.25);
  assert.deepEqual(played.api.calls[1].options, { query: { positionSeconds: 130.25 } }, 'it moved: the final position is saved');
});

test('release rule: a report the server did not store (too soon after the last, same state) does not count as stored', async () => {
  const clock = { t: 0 };
  const r = reporterWith({ position: 100, state: 'playing', clock });
  r.reporter.report();
  r.api.calls[0].resolve({});
  await flush();
  clock.t = 1000; // a second later, same state: the server skips its write
  r.snap.positionSeconds = 101.5;
  r.reporter.report();
  r.api.calls[1].resolve({});
  await flush();
  assert.deepEqual(r.oks.map((ok) => ok.saved), [true, false]);
  assert.equal(r.reporter.saved.positionSeconds, 100, 'the stored one is still the first');
  r.reporter.end(101.5);
  assert.deepEqual(r.api.calls[2].options, { query: { positionSeconds: 101.5 } }, 'so the release writes the position');
});

test('the reporter claims only writes the server makes: its first mark is the session\'s start; nothing under 10 s; nothing within 1 s of the last write — so a stop just past them still writes', async () => {
  // As seen live: stored 1:42 (the session's start), the viewer seeks to 0:09.3, plays, stops at 0:10.07.
  const clock = { t: 0 };
  const seeked = reporterWith({ position: 97.3, state: 'playing', clock, session: { startPositionSeconds: 102.3, durationSeconds: 120 } });
  seeked.reporter.report();
  seeked.api.calls[0].resolve({});
  await flush();
  clock.t = 5000;
  Object.assign(seeked.snap, { positionSeconds: 9.3, state: 'buffering' });
  seeked.reporter.report();
  seeked.api.calls[1].resolve({});
  await flush();
  clock.t = 5400;
  Object.assign(seeked.snap, { positionSeconds: 9.64, state: 'playing' });
  seeked.reporter.report();
  seeked.api.calls[2].resolve({});
  await flush();
  assert.deepEqual(seeked.oks.map((ok) => ok.saved), [true, false, false], 'written: 97.3 (5 s from the start); not: 9.3 and 9.64 (under 10 s)');
  seeked.reporter.end(10.07);
  assert.deepEqual(seeked.api.calls[3].options, { query: { positionSeconds: 10.07 } }, 'the stop at 0:10 carries its position');
  // Unchanged: a pause written at 31 (1 s from the start at 30), then Play at 31.9 — due, but within 1 s of that write.
  const u = reporterWith({ position: 31, state: 'paused', clock: { t: 0 }, session: { startPositionSeconds: 30, durationSeconds: 120 } });
  u.reporter.report();
  u.api.calls[0].resolve({});
  await flush();
  Object.assign(u.snap, { positionSeconds: 31.9, state: 'playing' });
  u.reporter.report();
  u.api.calls[1].resolve({});
  await flush();
  assert.deepEqual(u.oks.map((ok) => ok.saved), [true, false]);
  assert.equal(u.reporter.saved.positionSeconds, 31, 'the last write is still the pause');
  u.reporter.end(32.2);
  assert.deepEqual(u.api.calls[2].options, { query: { positionSeconds: 32.2 } }, '1.2 s from the last write: written');
  // The first report, at the credits: it completes the title, so it is written although it is under 10 s.
  const credits = reporterWith({ position: 8, state: 'playing', clock: { t: 0 }, session: { startPositionSeconds: 0, durationSeconds: 120, markers: { creditsStartSeconds: 7.5 } } });
  credits.reporter.report();
  credits.api.calls[0].resolve({});
  await flush();
  assert.deepEqual(credits.oks.map((ok) => ok.saved), [true], 'under 10 s, but at the credits: it completes, so it is written');
});

test('release rule: end(null) never writes (another device took over, idle)', async () => {
  const clock = { t: 0 };
  const r = reporterWith({ position: 50, clock });
  r.reporter.end(null);
  assert.equal(r.api.calls[0].method, 'del');
  assert.equal(r.api.calls[0].options, undefined);
});

test('resumePoint: this device continues unless another device wrote later and elsewhere', () => {
  const saved = { positionSeconds: 1804, at: Date.parse('2026-11-05T10:00:00Z') };
  const since = Date.parse('2026-11-05T09:30:00Z');
  const tv = { positionSeconds: 3000, completed: false, lastPlayedAt: '2026-11-05T10:20:00Z' };
  assert.deepEqual(resumePoint({ local: 1804, stored: tv, saved, since }), { kind: 'elsewhere', position: 3000, local: 1804 });
  assert.deepEqual(resumePoint({ local: 1804, stored: null, saved, since }), { kind: 'local', position: 1804 });
  // Its own write (whatever the clocks say): local — even when the server's clock runs ahead and this device played on
  // since without a stored report (offline).
  assert.equal(resumePoint({ local: 1804, stored: { ...tv, positionSeconds: 1804.6 }, saved, since }).kind, 'local');
  assert.equal(resumePoint({ local: 1900, stored: { positionSeconds: 1804.3, completed: false, lastPlayedAt: '2026-11-05T10:00:03Z' }, saved, since }).kind, 'local');
  // Older than this device's last stored report: local.
  assert.equal(resumePoint({ local: 1804, stored: { ...tv, lastPlayedAt: '2026-11-05T09:59:00Z' }, saved, since }).kind, 'local');
  // Within ELSEWHERE_SECONDS: local.
  assert.equal(resumePoint({ local: 1804, stored: { ...tv, positionSeconds: 1804 + ELSEWHERE_SECONDS }, saved, since }).kind, 'local');
  // Nothing saved yet: newer than when this device's session started.
  assert.equal(resumePoint({ local: 1804, stored: tv, saved: null, since }).kind, 'elsewhere');
  assert.equal(resumePoint({ local: 1804, stored: { ...tv, lastPlayedAt: '2026-11-05T09:00:00Z' }, saved: null, since }).kind, 'local');
  // Finished elsewhere.
  assert.deepEqual(resumePoint({ local: 1804, stored: { positionSeconds: 0, completed: true, lastPlayedAt: '2026-11-05T10:20:00Z' }, saved, since }), { kind: 'finished', local: 1804 });
  assert.equal(resumePoint({ local: 7460, stored: { positionSeconds: 0, completed: true, lastPlayedAt: '2026-11-05T10:20:00Z' }, saved, since, nearEnd: true }).kind, 'local', 'its own completion at the end');
});

test('takenOver: while paused, another device\'s write — not this device\'s own echo — takes the title over', () => {
  const since = Date.parse('2026-11-05T09:30:00Z');
  const at = '2026-11-05T10:20:00Z';
  assert.equal(takenOver({ stored: { positionSeconds: 2410, lastPlayedAt: at }, local: 1804.149, own: [1804.149], since }), true);
  assert.equal(takenOver({ stored: { positionSeconds: 1804.149, lastPlayedAt: at }, local: 1804.149, own: [1804.149], since }), false, 'the echo of its own pause report');
  assert.equal(takenOver({ stored: { positionSeconds: 1790, lastPlayedAt: at }, local: 1804.149, own: [1790, 1804.149], since }), false, 'a late echo of an earlier report of its own');
  assert.equal(takenOver({ stored: { positionSeconds: 1812, lastPlayedAt: at }, local: 1804.149, own: [], since }), false, 'within 10 s');
  assert.equal(takenOver({ stored: { positionSeconds: 2410, lastPlayedAt: '2026-11-05T09:00:00Z' }, local: 1804, own: [], since }), false, 'older than this session');
  assert.equal(takenOver({ stored: { positionSeconds: 0, completed: true, lastPlayedAt: at }, local: 1804, own: [], since }), true, 'finished elsewhere');
  assert.equal(takenOver({ stored: { positionSeconds: 0, completed: true, lastPlayedAt: at }, local: 7400, own: [], since, nearEnd: true }), false, 'paused in the credits: its own completion');
  assert.equal(takenOver({ stored: null, local: 1, own: [], since }), false);
});

test('nearEnd: the server\'s completion rule (90 % or the credits), give or take 5 s', () => {
  assert.equal(nearEnd(5395, 6000), true);
  assert.equal(nearEnd(5390, 6000), false);
  assert.equal(nearEnd(5000, 6000, 5003), true);
  assert.equal(nearEnd(100, 0), false);
});

test('idle release: 20 min paused, or 10 min hidden while paused, on a fake clock', () => {
  let clock = 0;
  const idle = createIdleRelease({ now: () => clock });
  assert.equal(idle.dueIn(), null, 'playing: nothing armed');
  idle.paused();
  assert.equal(idle.dueIn(), IDLE_PAUSED_MS);
  clock = 5 * 60_000;
  idle.hidden();
  assert.equal(idle.dueIn(), IDLE_HIDDEN_MS, 'hidden while paused: 10 min from now');
  clock += IDLE_HIDDEN_MS;
  assert.equal(idle.dueIn(), 0, 'due');
  idle.visible();
  assert.equal(idle.dueIn(), IDLE_PAUSED_MS - clock, 'shown again: the 20 min count from the pause');
  idle.playing();
  assert.equal(idle.dueIn(), null);
  // Hidden first, paused later (media keys): counted from the pause.
  clock = 0;
  idle.reset();
  idle.hidden();
  clock = 60_000;
  idle.paused();
  assert.equal(idle.dueIn(), IDLE_HIDDEN_MS);
  idle.paused(); // a second pause event does not restart the count
  clock += 1000;
  assert.equal(idle.dueIn(), IDLE_HIDDEN_MS - 1000);
});

test('resumePoint with the writer named: another device writing exactly where this one last wrote is elsewhere; this device\'s own write is its own wherever it lies', () => {
  const saved = { positionSeconds: 60, at: 1_000 };
  const stored = { positionSeconds: 60, completed: false, lastPlayedAt: new Date(5_000).toISOString() };
  assert.deepEqual(resumePoint({ local: 25, stored, saved, since: 0 }), { kind: 'local', position: 25 }, 'by place: taken for its own');
  assert.deepEqual(resumePoint({ local: 25, stored, saved, since: 0, writer: 'other' }), { kind: 'elsewhere', position: 60, local: 25 }, 'the server says another device wrote it');
  const shifted = { positionSeconds: 58.5, completed: false, lastPlayedAt: new Date(5_000).toISOString() };
  assert.deepEqual(resumePoint({ local: 25, stored: shifted, saved: { positionSeconds: 70, at: 1_000 }, since: 0, writer: 'own' }), { kind: 'local', position: 25 }, 'its own write, whatever the place (StoreOffset)');
});
