// The reporter's mirror of the server's progress rules (session.js), driven against a model of the
// REAL server's progress path — the stamp is the lease renewal (PlaybackSessionService.cs:1028, ms-truncated in expiresAt),
// ShouldSaveProgress reads the clock again δ later (:1039 → PlaybackSession.cs:353–362: the first report, a state other than
// the last due one's, or ≥ 2 s after the last DUE report), SaveAsync writes nothing within 1 s of the session's mark or under
// 10 s unless it completes (PlaybackSessionService and the user-state save), the mark moves only on a real write. The progress
// sequences below are assertions, plus the release rule over every mark and the exact answers the server can give
// (`stored`, `lastPlayedAt`, `serverTime`, and the session's `leaseSeconds`).
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSessionClient, releaseWrites, leaseOf, answerTime, serverTime, LEASE_MS, STAMP_SLACK_MS } from '../../renderer/js/player/session.js';

const BASE = 1_700_000_000_000;

/**
 * Runs `steps` ({ kind, t, pos, state, delta?, fail? }) through the real reporter against the server model; `end` (a
 * position) then releases the session. Returns { rows: [{ ...step, mirror, saved, truth }], del, server, reporter }.
 */
async function run(steps, { start = 20, duration = 7200, lease = LEASE_MS, exact = false, leaseSeconds, end } = {}) {
  const server = { lastDueAt: null, lastDueState: null, mark: start, writes: [] };
  let clock = BASE;
  let current = null;
  let del = undefined;
  const api = {
    post: async (path, payload) => {
      const step = current;
      const r = Math.trunc(clock);
      const d = r + (step.delta ?? 0);
      const due = server.lastDueAt === null || server.lastDueState !== payload.state || d - server.lastDueAt >= 2000;
      let wrote = false;
      if (due) {
        server.lastDueAt = d;
        server.lastDueState = payload.state;
        const pos = payload.positionSeconds;
        // `refuse`: the save fails (the server answers 200 `stored: false`; the mark stays).
        if (!step.refuse && !(Math.abs(pos - server.mark) < 1) && (pos >= 10 || pos >= 0.9 * duration)) {
          wrote = true;
          server.mark = pos;
          server.writes.push({ pos, at: d });
        }
      }
      step.truth = { due, wrote };
      if (step.fail) throw Object.assign(new Error('network'), { code: 'unreachable' });
      const answer = { expiresAt: new Date(r + lease).toISOString() };
      if (exact) Object.assign(answer, { stored: wrote, serverTime: new Date(r).toISOString(), ...(wrote ? { lastPlayedAt: new Date(d + 1).toISOString() } : {}) });
      return answer;
    },
    del: async (path, options) => {
      del = options?.query ?? null;
      if (del) server.mark = Math.abs(del.positionSeconds - server.mark) < 1 ? server.mark : del.positionSeconds;
      return {};
    },
  };
  const client = createSessionClient({ api, setTimer: () => 0, clearTimer: () => {} });
  let snap = { positionSeconds: start, state: 'playing' };
  let device = 1_000;
  const rows = [];
  const reporter = client.reporter({ sessionId: 'ps_mirror0000000000000001', startPositionSeconds: start, durationSeconds: duration, heartbeatSeconds: 10, ...(leaseSeconds ? { leaseSeconds } : {}) }, {
    snapshot: () => snap,
    now: () => device,
    onOk: (payload, info) => Object.assign(rows.at(-1), { mirror: info.stored, saved: info.saved, exact: info.exact, wroteAt: info.wroteAt, serverAt: info.serverAt }),
  });
  for (const step of steps) {
    clock = BASE + step.t;
    device = 1_000 + step.t;
    snap = { positionSeconds: step.pos, state: step.state };
    current = { ...step };
    rows.push(current);
    await reporter.report().catch(() => {});
  }
  if (end !== undefined) await reporter.end(end);
  return { rows, del, server, reporter };
}

const hb = (t, pos, state = 'playing') => ({ kind: 'heartbeat', t, pos, state });

test('mirror: the server\'s own 10 s heartbeats are decided — every one written, none undecided', async () => {
  const { rows } = await run([hb(0, 20), hb(10_000, 30), hb(20_000, 40), hb(30_000, 50)]);
  assert.deepEqual(rows.map((row) => row.mirror), [false, true, true, true], 'the first is at the start (the mark): nothing to write');
  assert.deepEqual(rows.map((row) => row.truth.wrote), [false, true, true, true]);
});

test('mirror: a paused seek 2.0 s after the pause (undecided, written) — the first due heartbeat there settles every mark', async () => {
  const { rows, reporter } = await run([
    hb(0, 20), { kind: 'pause', t: 5000, pos: 25, state: 'paused' }, { kind: 'seek', t: 7000, pos: 600, state: 'paused' },
    hb(17_000, 600, 'paused'), hb(27_000, 600, 'paused'), hb(37_000, 600, 'paused'),
  ]);
  assert.equal(rows[2].mirror, null, 'the seek is in the undecided band (2 s ± slack)');
  assert.equal(rows[2].truth.wrote, true, 'the server wrote it');
  assert.equal(rows[3].mirror, null, 'the first paused heartbeat there: the server may hold 25 or 600');
  assert.deepEqual(rows.slice(4).map((row) => row.mirror), [false, false], 'after a due report at 600, the mark is 600 either way: decided (unchanged)');
  assert.deepEqual(reporter.marks, { marks: [600], lost: false }, 'marks collapsed, never grows while paused there');
});

test('mirror: an undecided report the server wrote moved its mark — the stop carries the position back (the abandoned skip is not the resume point)', async () => {
  const { rows, del, server } = await run([
    hb(0, 20), { kind: 'pause', t: 5000, pos: 30, state: 'paused' }, { kind: 'seek', t: 7050, pos: 600, state: 'paused' },
    { kind: 'seek', t: 7500, pos: 30.4, state: 'paused' },
  ], { end: 30.4 });
  assert.equal(rows[2].mirror, null);
  assert.equal(rows[2].truth.wrote, true, 'the server wrote the skip to 10:00');
  assert.equal(rows[3].truth.due, false, 'the skip back was not due');
  assert.deepEqual(del, { positionSeconds: 30.4 }, 'the DELETE carries where the viewer is');
  assert.equal(server.mark, 30.4, 'the server keeps where the viewer stopped');
});

test('release rule over every mark: nothing moved from any of them → no position; moved from one → the position; lost track → the position', () => {
  assert.equal(releaseWrites([30, 30.4], 30.2), false, 'within 1 s of each mark the server may hold');
  assert.equal(releaseWrites([30, 600], 30.4), true);
  assert.equal(releaseWrites([30], 30.4), false, 'the paused device that never moved writes nothing');
  assert.equal(releaseWrites([null], 12), true, 'a mark it does not know');
  assert.equal(releaseWrites([30], 30.2, true), true, 'more undecided reports than are followed');
  assert.equal(releaseWrites([30], null), false, 'no position: never one');
});

test('mirror: paused seeks 1.5–2.5 s apart with the server\'s two clock reads up to 99 ms apart — no certain verdict is wrong', async () => {
  // Deterministic spacing and δ over the band (δ was measured at ≤ 2 ms; the slack covers STAMP_SLACK_MS of it).
  const gaps = [1500, 1730, 1840, 1890, 1910, 1960, 2000, 2040, 2090, 2110, 2160, 2270, 2390, 2500, 1610, 1999, 2001, 2250, 1750];
  const deltas = [0, 2, 20, 40, 60, 80, 99, 0, 2, 98];
  let wrong = 0;
  let decided = 0;
  for (let k = 0; k < deltas.length; k += 1) {
    const steps = [hb(0, 20), { kind: 'pause', t: 5000, pos: 30, state: 'paused' }];
    let t = 5000;
    let pos = 30;
    for (let i = 0; i < gaps.length; i += 1) {
      t += gaps[(i + k) % gaps.length];
      pos += 15;
      steps.push({ kind: 'seek', t, pos, state: 'paused', delta: deltas[(i + k) % deltas.length] });
    }
    const { rows } = await run(steps);
    for (const row of rows.slice(2)) {
      if (row.mirror === null) continue;
      decided += 1;
      if (row.mirror !== row.truth.wrote) wrong += 1;
    }
  }
  assert.ok(STAMP_SLACK_MS >= 100, `the slack covers the δ modelled here (${STAMP_SLACK_MS} ms)`);
  assert.equal(wrong, 0, 'never "written" for a report the server did not write, nor the reverse');
  assert.ok(decided > 60, `most reports are decided (${decided})`);
});

test('mirror: an answer lost for a report the server took as due and wrote — the next one is not claimed written', async () => {
  const { rows, reporter } = await run([
    hb(0, 20), { kind: 'pause', t: 5000, pos: 30, state: 'paused' }, { kind: 'seek', t: 7100, pos: 300, state: 'paused', fail: true },
    { kind: 'seek', t: 8000, pos: 400, state: 'paused' },
  ]);
  assert.equal(rows[2].truth.wrote, true);
  assert.equal(rows[3].truth.wrote, false, 'not due on the server: 0.9 s after the lost one');
  assert.notEqual(rows[3].mirror, true, 'never claimed written');
  assert.equal(reporter.saved.positionSeconds, 30, '`saved` stays the last certain write');
});

test('a server that says what each report wrote is taken at its word — the band has no undecided report, and the write\'s lastPlayedAt comes with it', async () => {
  const { rows } = await run([
    hb(0, 20), { kind: 'pause', t: 5000, pos: 25, state: 'paused' }, { kind: 'seek', t: 7000, pos: 600, state: 'paused' },
    { kind: 'seek', t: 8800, pos: 650, state: 'paused' }, hb(18_800, 650, 'paused'),
  ], { exact: true });
  assert.deepEqual(rows.map((row) => row.mirror), rows.map((row) => row.truth.wrote), 'exactly the server\'s writes');
  assert.ok(rows.every((row) => row.exact === true));
  assert.equal(rows[2].wroteAt, BASE + 7000 + 1, 'the write\'s own stamp');
  assert.equal(rows[3].wroteAt, null, 'nothing written, no stamp');
  assert.equal(rows[0].serverAt, BASE, 'serverTime is the server\'s clock');
});

test('a report the mirror\'s rules call written that the server answers `stored: false` (its save failed) leaves no mark behind — the stop next to it still carries its position', async () => {
  const { rows, del, server } = await run([hb(0, 20), { ...hb(10_000, 30), refuse: true }], { exact: true, end: 30.4 });
  assert.equal(rows[1].truth.due, true, 'the server took it as due (the precondition: the mirror\'s rules say written)');
  assert.equal(rows[1].truth.wrote, false, 'and wrote nothing');
  assert.equal(rows[1].mirror, false, 'stored: false, taken at its word');
  assert.deepEqual(del, { positionSeconds: 30.4 }, 'the DELETE carries where the viewer is: no mark at 0:30 was kept');
  assert.equal(server.mark, 30.4, 'the server keeps where the viewer stopped');
});

test('a session that names its lease — the server\'s clock is expiresAt less that lease, not the contract\'s 60 s', async () => {
  assert.equal(leaseOf({ leaseSeconds: 90 }), 90_000);
  assert.equal(leaseOf({}), LEASE_MS);
  assert.equal(leaseOf({ leaseSeconds: 0 }), LEASE_MS);
  assert.equal(answerTime({ serverTime: '2026-11-08T10:00:00.250Z', expiresAt: '2026-11-08T10:01:30.000Z' }), Date.parse('2026-11-08T10:00:00.250Z'), 'its own clock first');
  assert.equal(answerTime({ expiresAt: '2026-11-08T10:01:30.000Z' }, 90_000), Date.parse('2026-11-08T10:00:00.000Z'));
  assert.equal(serverTime('2026-11-08T10:01:00.000Z'), Date.parse('2026-11-08T10:00:00.000Z'));
  const { rows } = await run([hb(0, 20), hb(10_000, 30)], { lease: 90_000, leaseSeconds: 90 });
  assert.equal(rows[0].serverAt, BASE, 'a 90 s lease read as 90 s');
  const wrong = await run([hb(0, 20)], { lease: 90_000 });
  assert.equal(wrong.rows[0].serverAt, BASE + 30_000, 'without leaseSeconds a 90 s lease is misread by 30 s (why leaseSeconds exists)');
});
