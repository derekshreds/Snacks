// Renewed profile access in the player and the burn-in refusal's words:
// recovery.js goneAfterAccess, createAccessWindow, classifyCreateError({ afterAccess }), burnInText, and the
// hold → restore → 410 sequence through the real session reporter. Run: node --test tests/renderer/
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSessionClient } from '../../renderer/js/player/session.js';
import { goneAction, goneAfterAccess, createAccessWindow, AFTER_ACCESS_MS, classifyCreateError, burnInText, accessReasonKnown, noteSessionAnswer, noteServerFeatures, createRecoveryPolicy, tokenRevokedOf, accessRecreateWait, signedOutKnown } from '../../renderer/js/player/recovery.js';
import { capacityAnswerOf } from '../../renderer/js/player/engine.js';
import { POLL_MAX_MS } from '../../renderer/js/player/fragment-loader.js';

const flush = () => new Promise((resolve) => setImmediate(resolve));

function fakeApi() {
  const calls = [];
  const make = (method) => (path, body, options) => {
    let resolve;
    let reject;
    const promise = new Promise((res, rej) => {
      resolve = res;
      reject = rej;
    });
    calls.push({ method, path, body: method === 'del' ? undefined : body, options: method === 'del' ? body : options, resolve, reject });
    return promise;
  };
  return { calls, post: make('post'), patch: make('patch'), del: make('del') };
}

const gone = (reason) => Object.assign(new Error('session_expired'), { code: 'session_expired', status: 410, body: { reason } });

test('goneAfterAccess: right after renewed access a "revoked" end recreates silently; otherwise as goneAction', () => {
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true), { kind: 'recreate', reason: 'access' });
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', false), { kind: 'revoked' }, 'no renewed access: stopped from another device');
  for (const [code, reason] of [['session_expired', 'expired'], ['session_expired', 'admin'], ['source_changed', null], ['not_found', null], ['session_expired', 'shutdown'], ['session_expired', 'disabled']]) {
    assert.deepEqual(goneAfterAccess(code, reason, true), goneAction(code, reason), `${code}/${reason} is unchanged by the window`);
  }
});

test('KID flow: a session ended `access` is made again at once for a profile without a PIN or when the server kept the token; a PIN profile whose token the change revoked waits for its PIN (never a create before it); one on a server that does not say waits a short grace', () => {
  assert.equal(accessRecreateWait({ tokenRevoked: true, needsPin: true }), 'auth', 'revoked + PIN: a create now is a certain 401');
  assert.equal(accessRecreateWait({ tokenRevoked: null, needsPin: true }), 'grace', 'an older server: the grace for auth.revoked');
  assert.equal(accessRecreateWait({ needsPin: true }), 'grace');
  assert.equal(accessRecreateWait({ tokenRevoked: false, needsPin: true }), 'now', 'the save-refused path said outright: the token lives');
  for (const tokenRevoked of [false, null]) assert.equal(accessRecreateWait({ tokenRevoked, needsPin: false }), 'now', `no PIN (${tokenRevoked}): at once — the proxy's silent refresh retries the 401`);
  assert.equal(accessRecreateWait(), 'now');
  // A revoked token is never met with a create first — the server's `pinRequired` decides at once, whatever the cached
  // hasPin says; without it the cached hasPin decides how long to wait for the auth flow (never a create either way).
  for (const needsPin of [true, false]) {
    assert.equal(accessRecreateWait({ tokenRevoked: true, pinRequired: true, needsPin }), 'pin', `pinRequired: the pad at once (cached hasPin ${needsPin})`);
    assert.equal(accessRecreateWait({ tokenRevoked: true, pinRequired: false, needsPin }), 'reauth', `no PIN now: a silent re-authentication (cached hasPin ${needsPin})`);
    assert.equal(accessRecreateWait({ tokenRevoked: false, pinRequired: true, needsPin }), 'now', 'pinRequired means nothing beside a live token');
  }
  assert.equal(accessRecreateWait({ tokenRevoked: true, needsPin: false }), 'auth-grace', 'revoked, no PIN cached, the server not saying: the grace for auth.revoked, then the auth flow (no create)');
  assert.equal(accessRecreateWait({ tokenRevoked: null, pinRequired: true, needsPin: false }), 'now', 'an older server: pinRequired is never read without tokenRevoked');
  // `tokenRevoked` (on session.ended or a 410) read by presence: a boolean, else unknown.
  assert.equal(tokenRevokedOf({ sessionId: 'ps_x', reason: 'access', tokenRevoked: true }), true);
  assert.equal(tokenRevokedOf({ error: 'session_expired', reason: 'access', tokenRevoked: false }), false);
  for (const source of [{ reason: 'access' }, { tokenRevoked: 'true' }, { tokenRevoked: 1 }, { tokenRevoked: null }, null, undefined, 'x']) assert.equal(tokenRevokedOf(source), null, JSON.stringify(source));
});

test('access window: opened on restore, closed by the first report the server takes, or after 15 s', () => {
  let clock = 1000;
  const window = createAccessWindow({ now: () => clock });
  assert.equal(window.active, false);
  window.open();
  assert.equal(window.active, true);
  clock += AFTER_ACCESS_MS - 1;
  assert.equal(window.active, true);
  clock += 1;
  assert.equal(window.active, false, 'closes by itself');
  window.open();
  window.ok();
  assert.equal(window.active, false, 'the session lives on renewed access');
});

/**
 * The player's chain, DOM-free: #hold (no session.ended came) → #onAccessRestored opens the window and #reload reports at
 * once → that report's 410 revoked → #gone → goneAfterAccess. The reporter is the real one; onOk is the player's
 * #reportTaken (window.ok()).
 */
function accessChain() {
  const api = fakeApi();
  let clock = 0;
  const window = createAccessWindow({ now: () => clock });
  const decisions = [];
  const client = createSessionClient({ api, setTimer: () => 0, clearTimer: () => {} });
  const reload = () => {
    const reporter = client.reporter({ sessionId: 'ps_kidsession1', heartbeatSeconds: 10 }, {
      snapshot: () => ({ positionSeconds: 31, state: 'playing' }),
      onGone: (code, why) => decisions.push(goneAfterAccess(code, why, window.active)),
      onOk: () => window.ok(),
    });
    reporter.report();
    return reporter;
  };
  return { api, window, decisions, reload, advance: (ms) => { clock += ms; } };
}

test('hold → restore → 410 revoked (session.ended lost): a new session for the access change, never the "another device" card', async () => {
  const chain = accessChain();
  // The PIN pad came up without session.ended (the hold's resume is the same session reloaded), and the kid entered the PIN.
  chain.window.open();
  chain.reload();
  assert.equal(chain.api.calls[0].path, '/playback/sessions/ps_kidsession1/progress');
  chain.api.calls[0].reject(gone('revoked'));
  await flush();
  assert.deepEqual(chain.decisions, [{ kind: 'recreate', reason: 'access' }]);
});

test('hold → restore → the session lived (2xx) → a later 410 revoked is another device again: the card', async () => {
  const chain = accessChain();
  chain.window.open();
  const reporter = chain.reload();
  chain.api.calls[0].resolve({ expiresAt: 'x' });
  await flush();
  assert.equal(chain.window.active, false, 'the first report the server took closes the window');
  reporter.report();
  chain.api.calls[1].reject(gone('revoked'));
  await flush();
  assert.deepEqual(chain.decisions, [{ kind: 'revoked' }]);
});

test('hold → restore → a 410 revoked more than 15 s later is not taken for the access change', async () => {
  const chain = accessChain();
  chain.window.open();
  chain.advance(AFTER_ACCESS_MS + 1);
  chain.reload();
  chain.api.calls[0].reject(gone('revoked'));
  await flush();
  assert.deepEqual(chain.decisions, [{ kind: 'revoked' }]);
});

test('create after renewed access: not_found reads "outside this profile\'s limits", otherwise "removed"', () => {
  const notFound = Object.assign(new Error('Not found.'), { code: 'not_found', status: 404, body: {} });
  const after = classifyCreateError(notFound, { afterAccess: true });
  assert.equal(after.kind, 'fatal');
  assert.equal(after.title, "This title isn't available on this profile");
  assert.equal(after.message, "Its rating or library is outside this profile's limits now.");
  assert.equal(after.retryable, false, 'Back only');
  const plain = classifyCreateError(notFound);
  assert.equal(plain.title, "This title isn't available anymore");
  assert.equal(plain.message, 'It may have been removed from your library.');
  assert.equal(classifyCreateError(Object.assign(new Error('x'), { code: 'media_unavailable' }), { afterAccess: true }).title, "This title isn't available right now", 'only not_found changes');
  const merged = classifyCreateError(Object.assign(new Error('x'), { code: 'not_found', body: { mergedInto: 7 } }), { afterAccess: true });
  assert.deepEqual(merged, { kind: 'merged', itemId: 7 }, 'a merge is still followed');
});

test('burn-in refusal words: the server\'s sentence when it sent one, else the player\'s own', () => {
  const fallback = "These subtitles can't be shown right now, so they're off.";
  const server = 'This image subtitle cannot be burned in on this server; choose a text subtitle or none.';
  assert.equal(burnInText({ code: 'subtitle_burnin_unavailable', message: server }, fallback), server);
  assert.equal(burnInText({ code: 'subtitle_burnin_unavailable', message: '  ' }, fallback), fallback);
  assert.equal(burnInText({ code: 'subtitle_burnin_unavailable' }, fallback), fallback);
  assert.equal(burnInText(null, fallback), fallback, 'a segment 422 carries no sentence');
  assert.equal(burnInText({ code: 'bad_request', message: 'Nope.' }, fallback), fallback, 'only the burn-in refusal');
  assert.deepEqual(classifyCreateError({ code: 'subtitle_burnin_unavailable', message: server }), { kind: 'burnin', message: server });
});

test('a server that names access changes (`access`) — a new session at the position, and `revoked` then means stopped elsewhere, no timing guess', () => {
  accessReasonKnown({ reset: true });
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true), { kind: 'recreate', reason: 'access' }, 'an older server: the 15 s guess');
  assert.equal(accessReasonKnown(), false);
  assert.deepEqual(goneAction('session_expired', 'access'), { kind: 'recreate', reason: 'access' });
  assert.equal(accessReasonKnown(), true, 'seen once');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true), { kind: 'revoked' }, 'from then on `revoked` is another device');
  assert.deepEqual(goneAfterAccess('session_expired', 'access', false), { kind: 'recreate', reason: 'access' });
  accessReasonKnown({ reset: true });
});

test('the `access` reason per server: `access` seen from one server leaves another (an older one connected later in the same page) on the 15 s guess', () => {
  accessReasonKnown({ reset: true });
  const newer = 'http://snacks-new.local:7000/';
  const older = 'http://snacks-old.local:7000/';
  assert.deepEqual(goneAction('session_expired', 'access', newer), { kind: 'recreate', reason: 'access' });
  assert.equal(accessReasonKnown({ server: newer }), true);
  assert.equal(accessReasonKnown({ server: older }), false, 'only the server that said it');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true, newer), { kind: 'revoked' }, 'the newer server: `revoked` at its word');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true, older), { kind: 'recreate', reason: 'access' }, 'the older server: still the 15 s guess');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', false, older), { kind: 'revoked' }, 'outside the window: stopped elsewhere, as ever');
  accessReasonKnown({ reset: true });
});

test('the `access` reason known from the first session: a session answer that names its lease (`leaseSeconds`, from the same server contract as `access`) makes `revoked` mean what it says on that server at once — before any `access` was seen; an answer without it keeps the 15 s guess', () => {
  accessReasonKnown({ reset: true });
  const leased = 'http://snacks-leased.local:7000/';
  const older = 'http://snacks-old.local:7000/';
  noteSessionAnswer({ sessionId: 'ps_a', leaseSeconds: 60, expiresAt: '2026-11-09T12:00:00Z' }, leased);
  noteSessionAnswer({ sessionId: 'ps_b', expiresAt: '2026-11-09T12:00:00Z' }, older);
  noteSessionAnswer({ sessionId: 'ps_c', leaseSeconds: null }, older);
  assert.equal(accessReasonKnown({ server: leased }), true, 'known from the session answer');
  assert.equal(accessReasonKnown({ server: older }), false, 'no lease named: unknown');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true, leased), { kind: 'revoked' }, 'stopped from another device, right after an access renewal');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true, older), { kind: 'recreate', reason: 'access' }, 'the older server: the 15 s guess');
  accessReasonKnown({ reset: true });
});

test('GET /server `features.accessEndReason: true` says it outright — known for that server before any session; a server without the member (never `false`) stays on the leaseSeconds fallback', () => {
  accessReasonKnown({ reset: true });
  const flagged = 'http://snacks-flagged.local:7000/';
  const leased = 'http://snacks-leased.local:7000/';
  noteServerFeatures({ directPlay: true, music: true, cluster: false, accessEndReason: true }, flagged);
  assert.equal(accessReasonKnown({ server: flagged }), true, 'the explicit flag');
  assert.deepEqual(goneAfterAccess('session_expired', 'revoked', true, flagged), { kind: 'revoked' }, '`revoked` at its word there');
  for (const features of [{ directPlay: true, music: true }, { accessEndReason: 'true' }, { accessEndReason: 1 }, null, undefined, 'x']) noteServerFeatures(features, leased);
  assert.equal(accessReasonKnown({ server: leased }), false, 'no flag (or not literally true): nothing learnt from features');
  noteSessionAnswer({ sessionId: 'ps_x', leaseSeconds: 60 }, leased);
  assert.equal(accessReasonKnown({ server: leased }), true, 'the leaseSeconds fallback still works for a server without the flag');
  accessReasonKnown({ reset: true });
});

test('a master\'s 503 names its Original\'s init answer — reason, estimate (body or X-Snacks-Ready-In), Retry-After — read off the answer and carried into the decision; the reload waits the Retry-After', () => {
  const xhr = (status, body, headers = {}) => ({ status, responseText: JSON.stringify(body), getResponseHeader: (name) => headers[name.toLowerCase()] ?? null });
  assert.deepEqual(capacityAnswerOf(xhr(503, { error: 'capacity', reason: 'preparing', retryAfterSeconds: 7, readyInSeconds: 9 }, { 'retry-after': '7', 'x-snacks-ready-in': '9' })), { reason: 'preparing', readyInSeconds: 9, retryAfterSeconds: 7 });
  assert.deepEqual(capacityAnswerOf(xhr(503, { error: 'capacity', reason: 'preparing', retryAfterSeconds: 5 }, { 'retry-after': '5' })), { reason: 'preparing', readyInSeconds: null, retryAfterSeconds: 5 }, 'no estimate: none');
  assert.deepEqual(capacityAnswerOf(xhr(503, { error: 'capacity', reason: 'busy', retryAfterSeconds: 2 }, { 'retry-after': '2' })), { reason: 'busy', readyInSeconds: null, retryAfterSeconds: 2 });
  assert.deepEqual(capacityAnswerOf({ status: 503, responseText: 'not json', getResponseHeader: () => { throw new Error('gone'); } }), { reason: null, readyInSeconds: null, retryAfterSeconds: null }, 'never throws');
  assert.deepEqual(capacityAnswerOf(null), { reason: null, readyInSeconds: null, retryAfterSeconds: null });
  const policy = createRecoveryPolicy();
  const capacity = { reason: 'preparing', readyInSeconds: 9, retryAfterSeconds: 7 };
  assert.deepEqual(policy.decide({ source: 'hls', type: 'network', fatal: false, status: 503, details: 'manifestLoadError', capacity }), { action: 'busy', kind: 'capacity', reason: 'preparing', readyInSeconds: 9, retryAfterSeconds: 7 });
  assert.deepEqual(policy.decide({ source: 'hls', type: 'network', fatal: true, status: 503, details: 'manifestLoadError', capacity }), { action: 'startLoad', delayMs: 7000, kind: 'capacity', reason: 'preparing', readyInSeconds: 9, retryAfterSeconds: 7 }, 'reloaded after its Retry-After');
  assert.deepEqual(policy.decide({ source: 'hls', type: 'network', fatal: true, status: 503, details: 'manifestLoadError' }), { action: 'startLoad', delayMs: 2000, kind: 'capacity' }, 'an older server: as before');
  assert.deepEqual(policy.decide({ source: 'hls', type: 'network', fatal: false, status: 503, details: 'x', capacity: { reason: 'nonsense', readyInSeconds: -1, retryAfterSeconds: 'x' } }), { action: 'busy', kind: 'capacity' }, 'malformed members dropped');
});

test('the master\'s reload after a fatal `503 capacity` waits its Retry-After bounded as the loader bounds a segment\'s (POLL_MAX_MS, 30 s): the busy line and card are decided only when an answer comes, so a Retry-After of an hour must not hold the start that long', () => {
  assert.equal(POLL_MAX_MS, 30_000, 'the loader\'s bound');
  const reload = (retryAfterSeconds, reason = 'busy') => createRecoveryPolicy().decide({ source: 'hls', type: 'network', fatal: true, status: 503, details: 'manifestLoadError', capacity: { reason, retryAfterSeconds } });
  assert.deepEqual(reload(3600), { action: 'startLoad', delayMs: POLL_MAX_MS, kind: 'capacity', reason: 'busy', retryAfterSeconds: 3600 }, 'an hour: 30 s');
  assert.equal(reload(31).delayMs, 30_000, 'just past the bound: the bound');
  assert.equal(reload(30).delayMs, 30_000, 'at the bound');
  assert.equal(reload(29).delayMs, 29_000, 'inside it: as the server said');
  assert.equal(reload(0.2).delayMs, 1000, 'never sooner than 1 s');
  assert.equal(reload(86_400, 'preparing').delayMs, 30_000, 'a `preparing` master too');
  assert.equal(reload(1e12, 'no_encoder').delayMs, 30_000, 'nonsense: the bound');
});

test('`signedOut` feature detection: `features.accessEndSignedOut: true` is followed per server from its latest GET /server — anything else (absent, false, a string, malformed features) is a server before it; on a server with the flag a `tokenRevoked: true` with neither `pinRequired` nor `signedOut` is renewed now by the cached hasPin (\'renew\', no wait for auth.revoked), elsewhere the waits for the auth flow stay', () => {
  signedOutKnown({ reset: true });
  const a = 'http://a.example:6767';
  const b = 'http://b.example:6767';
  noteServerFeatures({ accessEndReason: true, accessEndSignedOut: true }, a);
  assert.equal(signedOutKnown({ server: a }), true);
  assert.equal(signedOutKnown({ server: b }), false, 'per server');
  for (const features of [{ accessEndSignedOut: 'true' }, { accessEndSignedOut: 1 }, { accessEndSignedOut: false }, {}, null, 'yes']) {
    noteServerFeatures({ accessEndSignedOut: true }, b);
    noteServerFeatures(features, b);
    assert.equal(signedOutKnown({ server: b }), false, `${JSON.stringify(features)}: a server before it (its latest answer)`);
  }
  assert.equal(signedOutKnown({ server: a }), true, 'the other server untouched');
  assert.equal(accessRecreateWait({ tokenRevoked: true, needsPin: true, saysSignedOut: true }), 'renew');
  assert.equal(accessRecreateWait({ tokenRevoked: true, needsPin: false, saysSignedOut: true }), 'renew');
  assert.equal(accessRecreateWait({ tokenRevoked: true, needsPin: true, saysSignedOut: false }), 'auth', 'a server before it: wait for the auth flow');
  assert.equal(accessRecreateWait({ tokenRevoked: true, pinRequired: true, saysSignedOut: true }), 'pin');
  assert.equal(accessRecreateWait({ tokenRevoked: true, pinRequired: false, saysSignedOut: true }), 'reauth');
  assert.equal(accessRecreateWait({ tokenRevoked: false, saysSignedOut: true }), 'now');
  assert.equal(accessRecreateWait({ tokenRevoked: null, needsPin: true, saysSignedOut: true }), 'grace', 'no tokenRevoked: the flag says nothing of it');
  signedOutKnown({ reset: true });
});
