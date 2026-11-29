// core/answer-wait.js: a screen's wait for a server answer the
// cached facts can stand in for — bounded (ASK_WAIT_MS), and the answer still out followed by the pad the cached label opened.
import test from 'node:test';
import assert from 'node:assert/strict';
import { ASK_WAIT_MS, outcomeOf, within, askVerdict, padOverPending } from '../../renderer/js/core/answer-wait.js';
import * as answerWait from '../../renderer/js/core/answer-wait.js';

const flush = async () => { for (let i = 0; i < 20; i++) await new Promise((resolve) => setImmediate(resolve)); };
const deferred = () => { let resolve; let reject; const promise = new Promise((a, b) => { resolve = a; reject = b; }); return { promise, resolve, reject }; };

test('ASK_WAIT_MS is 1 s: ~7× the slowest normal answer measured in the app under load (141 ms), inside the owner\'s 1–2 s start', () => {
  assert.equal(ASK_WAIT_MS, 1000);
});

test('within: the outcome when it settles inside the wait (value or error, never a rejection), null when it does not', async (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const quick = deferred();
  let got = 'pending';
  within(outcomeOf(quick.promise), 1000).then((value) => { got = value; });
  t.mock.timers.tick(999);
  quick.reject({ code: 'pin_required' });
  await flush();
  assert.deepEqual(got, { ok: false, error: { code: 'pin_required' } });
  const silent = deferred();
  got = 'pending';
  within(outcomeOf(silent.promise), 1000).then((value) => { got = value; });
  await flush();
  t.mock.timers.tick(1000);
  await flush();
  assert.equal(got, null, 'still out at the wait: null');
});

test('askVerdict keys the way out on the error CODE: only 403 forbidden and 401 needs_auth leave; a wrong PIN, pin_required, 429 too_many_attempts, no answer and a 5xx keep the pad (the PIN decides); a 200 is in', () => {
  assert.equal(askVerdict({ ok: true, value: { id: 1 } }), 'in');
  assert.equal(askVerdict({ ok: false, error: { code: 'forbidden', status: 403 } }), 'out');
  assert.equal(askVerdict({ ok: false, error: { code: 'needs_auth', status: 401 } }), 'out');
  for (const error of [
    { code: 'pin_required', status: 403 }, // the same status as forbidden: the CODE decides
    { code: 'pin_invalid', status: 403 },
    { code: 'too_many_attempts', status: 429, retryAfterSeconds: 6 },
    { code: 'unreachable' }, // no answer (the shell call's timeout)
    { code: 'internal', status: 500 },
    { status: 401 }, // a bare status with no code is not a way out
    { status: 403 },
  ]) assert.equal(askVerdict({ ok: false, error }), 'pin', JSON.stringify(error));
});

test('padOverPending: the PIN waits for the answer still out — in → admitted, nothing sent; out → its error (the pad\'s way out); pin → sent; untouched, the pad follows the answer (in → dismissed, out → leave, then closed; pin → stays) and a pad being typed into is left to its submit', async () => {
  const run = async (outcome, { type }) => {
    const pending = deferred();
    const log = [];
    const held = padOverPending(outcomeOf(pending.promise), {
      decide: askVerdict,
      send: async (pin) => { log.push(['send', pin]); return 'sent'; },
      admit: async () => { log.push(['admit']); return 'admitted'; },
    });
    held.follow({ dismiss: () => log.push(['dismiss']), close: () => log.push(['close']), leave: (error) => { log.push(['leave', error.code]); return true; } });
    let typed = null;
    if (type) typed = held.submit('2468').then((value) => ({ value }), (error) => ({ error: error.code }));
    await flush();
    assert.deepEqual(log, [], 'nothing before the answer');
    if (outcome.ok) pending.resolve(outcome.value); else pending.reject(outcome.error);
    await flush();
    return { log, typed: typed ? await typed : null };
  };
  assert.deepEqual(await run({ ok: true, value: { id: 1 } }, { type: true }), { log: [['admit']], typed: { value: 'admitted' } }, 'typed, in: no PIN sent');
  assert.deepEqual(await run({ ok: false, error: { code: 'forbidden' } }, { type: true }), { log: [], typed: { error: 'forbidden' } }, 'typed, out: the error for the pad\'s leave');
  assert.deepEqual(await run({ ok: false, error: { code: 'pin_required' } }, { type: true }), { log: [['send', '2468']], typed: { value: 'sent' } }, 'typed, pin: sent once the answer is in');
  assert.deepEqual(await run({ ok: true, value: { id: 1 } }, { type: false }), { log: [['dismiss']], typed: null }, 'untouched, in: dismissed');
  assert.deepEqual(await run({ ok: false, error: { code: 'needs_auth' } }, { type: false }), { log: [['leave', 'needs_auth'], ['close']], typed: null }, 'untouched, out: its way out');
  assert.deepEqual(await run({ ok: false, error: { code: 'too_many_attempts' } }, { type: false }), { log: [], typed: null }, 'untouched, pin: the pad stays');
});

test('askVerdict / padOverPending: an ask the user LEFT (`superseded`) is \'gone\' — its pad, untouched, is neither dismissed nor sent away (nothing moves); a PIN typed on it is NEVER sent: submit throws the superseded error, which the pad\'s leave closes quietly', async () => {
  const gone = { ok: false, error: { code: 'superseded', message: 'Another choice was made meanwhile.' } };
  assert.equal(askVerdict(gone), 'gone');
  const sent = [];
  const held = padOverPending(Promise.resolve(gone), { decide: askVerdict, send: (pin) => { sent.push(pin); return 'sent'; } });
  await assert.rejects(held.submit('2468'), (error) => error?.code === 'superseded');
  assert.deepEqual(sent, [], 'the PIN never sent');
  const moves = [];
  const untouched = padOverPending(Promise.resolve(gone), { decide: askVerdict, send: () => 'sent' });
  untouched.follow({ dismiss: () => moves.push('dismiss'), leave: () => { moves.push('leave'); return true; }, close: () => moves.push('close') });
  await new Promise((resolve) => setImmediate(resolve));
  assert.deepEqual(moves, [], 'nothing moves');
});

// padOverRenewal / renewalOutcome. The behavioural control is the Electron case in tests/player-signout-electron.test.mjs, the
// case where the Kid (a PIN profile) is paused and its PIN-less renewal mint is held by a silent server: the PIN pad at the design
// wait while the mint is still held. Without it, a renewal's PIN-less mint for a profile labelled with a PIN waits for the shell
// call's 15 s under a PIN hold showing nothing (no pad while the mint is held).
test('padOverRenewal — a renewal\'s PIN-less mint for a PIN-labelled profile still out at ASK_WAIT_MS gets its pad then (not at 999 ms), over the mint; answered in time, or no longer this renewal\'s, no pad here', async (t) => {
  const { padOverRenewal } = answerWait;
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const opened = [];
  const options = (extra = {}) => ({ key: 'kid', readState: async () => ({ profiles: [{ key: 'kid', remembered: true }] }), send: async () => 'sent', open: (held) => opened.push(held), ...extra });
  // Silent: the pad at the design wait.
  const silent = deferred();
  const first = padOverRenewal(silent.promise, options());
  await flush();
  t.mock.timers.tick(ASK_WAIT_MS - 1);
  await flush();
  assert.equal(opened.length, 0, 'not before the design wait');
  t.mock.timers.tick(1);
  await flush();
  assert.equal(opened.length, 1, 'the pad at ASK_WAIT_MS, the mint still out (never left until its answer, ≤ 15 s)');
  assert.equal(await first, opened[0]);
  // Answered in time (any answer): no pad from here — the shell's auth-required brings it, or the renewal is in.
  for (const settle of [(d) => d.resolve({ ok: false }), (d) => d.resolve({ ok: true }), (d) => d.reject({ code: 'unreachable' })]) {
    const quick = deferred();
    const run = padOverRenewal(quick.promise, options());
    await flush();
    t.mock.timers.tick(ASK_WAIT_MS - 1);
    settle(quick);
    await flush();
    t.mock.timers.tick(5);
    assert.equal(await run, null);
  }
  assert.equal(opened.length, 1, 'no pad for a mint answered within the wait');
  // No longer this renewal's at the design wait (another pad up, the access ended, another profile active): no pad.
  const left = deferred();
  const gone = padOverRenewal(left.promise, options({ still: () => false }));
  await flush();
  t.mock.timers.tick(ASK_WAIT_MS);
  assert.equal(await gone, null);
  assert.equal(opened.length, 1);
});

test('the pad over a renewal follows the mint\'s late answer as a pick\'s pad does — 200 in → dismissed, nothing sent; auth-required with the sign-in forgotten (401) → its way out `needs_auth`; the profile off the list → `forbidden`; the PIN wanted (403), the state unreadable, no answer / 429 / 5xx → it stays and the PIN decides (sent once, after the answer)', async (t) => {
  const { padOverRenewal } = answerWait;
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const listed = (profile) => async () => ({ profiles: profile ? [profile] : [] });
  async function run(late, readState) {
    const mint = deferred();
    const seen = { dismissed: 0, left: [], closed: 0, sent: [] };
    let held = null;
    const pending = padOverRenewal(mint.promise, { key: 'kid', readState, send: async (pin) => { seen.sent.push(pin); return 'in with the PIN'; }, open: (pad) => { held = pad; } });
    await flush();
    t.mock.timers.tick(ASK_WAIT_MS);
    await pending;
    assert.ok(held, 'the pad over the mint');
    held.follow({ dismiss: () => { seen.dismissed += 1; }, leave: (error) => { seen.left.push(error?.code); return true; }, close: () => { seen.closed += 1; } });
    late(mint);
    await flush();
    return { seen, held };
  }
  let r = await run((m) => m.resolve({ ok: true }), listed({ key: 'kid', remembered: true }));
  assert.deepEqual([r.seen.dismissed, r.seen.left, r.seen.sent], [1, [], []], 'in without the PIN: dismissed (the film resumes), nothing sent');
  r = await run((m) => m.resolve({ ok: false }), listed({ key: 'kid', remembered: false }));
  assert.deepEqual([r.seen.dismissed, r.seen.left, r.seen.closed], [0, ['needs_auth'], 1], 'the sign-in ended (the shell forgot it before answering): its way out — sign-in (never the 401\'s auth-required swallowed by main.js under an open pad)');
  r = await run((m) => m.resolve({ ok: false }), listed(null));
  assert.deepEqual([r.seen.left, r.seen.closed], [['forbidden'], 1], 'the profile off this device\'s list: the picker');
  r = await run((m) => m.resolve({ ok: false }), listed({ key: 'kid', remembered: true }));
  assert.deepEqual([r.seen.dismissed, r.seen.left], [0, []], 'the PIN wanted (403 pin_required): the pad stays');
  assert.equal(await r.held.submit('1234'), 'in with the PIN');
  assert.deepEqual(r.seen.sent, ['1234'], 'the PIN sent once, after the answer');
  r = await run((m) => m.resolve({ ok: false }), async () => { throw new Error('the shell did not answer'); });
  assert.deepEqual([r.seen.dismissed, r.seen.left], [0, []], 'the state unreadable: fails closed (the pad stays)');
  for (const code of ['unreachable', 'too_many_attempts', 'server_error']) {
    r = await run((m) => m.reject({ code }), listed({ key: 'kid', remembered: true }));
    assert.deepEqual([r.seen.dismissed, r.seen.left], [0, []], `${code}: the pad stays (the PIN decides)`);
  }
  // A PIN typed while the mint is out waits for its answer: in → nothing sent (admitted); the PIN wanted → sent.
  const mint = deferred();
  let held = null;
  const sent = [];
  const pending = padOverRenewal(mint.promise, { key: 'kid', readState: listed({ key: 'kid', remembered: true }), send: async (pin) => { sent.push(pin); }, open: (pad) => { held = pad; } });
  await flush();
  t.mock.timers.tick(ASK_WAIT_MS);
  await pending;
  const typed = held.submit('9999');
  await flush();
  assert.deepEqual(sent, [], 'nothing sent while the mint is out (one POST /auth/token out at a time)');
  mint.resolve({ ok: true });
  await typed;
  assert.deepEqual(sent, [], 'in without it: the PIN never sent');
});

// The held pad's submit dies with its pad. Cancelled (the pad closed without a PIN), a
// submit still waiting on the pending answer sends nothing — no PIN for a 'pin' verdict, no admit for 'in' — and fails `superseded`.
test('padOverPending.cancel(): a submit waiting on the pending answer sends nothing once its pad is cancelled', async () => {
  for (const [label, outcome] of [['pin', { error: { code: 'pin_required' } }], ['in', { value: { id: 1 } }]]) {
    let resolve = null;
    const pending = new Promise((done) => { resolve = done; });
    const sent = [];
    const held = padOverPending(pending, {
      decide: (answer) => (answer.error ? 'pin' : 'in'),
      send: (pin) => { sent.push(`send:${pin}`); return 'sent'; },
      admit: () => { sent.push('admit'); return 'admitted'; },
    });
    const submitted = held.submit('2468').then((value) => value, (error) => error?.code ?? 'error');
    held.cancel?.(); // the pad closed (Escape) while the submit waited
    resolve(outcome);
    assert.equal(await submitted, 'superseded', `${label}: the cancelled submit fails superseded`);
    assert.deepEqual(sent, [], `${label}: nothing sent, nothing admitted`);
  }
});
