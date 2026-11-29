// Playback session client (create body, heartbeat/progress coalescing, gone sessions, DELETE on
// close), reload decisions after PATCH, and the error-recovery policy.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createSessionClient, createBody, sessionPath, needsReload, startPositionFor, RESUME_PREROLL_SECONDS, createSeekReports, SEEK_SETTLE_MS } from '../../renderer/js/player/session.js';
import { createRecoveryPolicy, classifyCreateError, busyRetryDelay, UNPLAYABLE_CODES, goneAction } from '../../renderer/js/player/recovery.js';
import { createPlayability } from '../../renderer/js/core/playability.js';

const flush = () => new Promise((resolve) => setImmediate(resolve));

/** Fake api whose calls resolve only when the test says so. */
function fakeApi() {
  const calls = [];
  const make = (method) => (path, body, options) => {
    let resolve;
    let reject;
    const promise = new Promise((res, rej) => {
      resolve = res;
      reject = rej;
    });
    const call = { method, path, body, options, resolve, reject };
    if (method === 'del') {
      call.options = body;
      call.body = undefined;
    }
    calls.push(call);
    return promise;
  };
  return { calls, post: make('post'), patch: make('patch'), del: make('del') };
}

/** Manual timers: run() fires everything due. */
function fakeTimers() {
  let nextId = 1;
  const timers = new Map();
  return {
    setTimer: (fn, ms) => {
      const id = nextId++;
      timers.set(id, { fn, ms });
      return id;
    },
    clearTimer: (id) => timers.delete(id),
    get pending() {
      return [...timers.values()];
    },
    fireAll() {
      const due = [...timers.entries()];
      timers.clear();
      for (const [, timer] of due) timer.fn();
    },
  };
}

const goneError = (code, status) => Object.assign(new Error(code), { code, status });

test('create body: nulls mean "server decides", positions rounded, quality defaults to auto', () => {
  const profile = { directPlay: {} };
  assert.deepEqual(createBody({ itemId: 42, profile }), {
    itemId: 42, versionId: null, startPositionSeconds: null, audioIndex: null, subtitleId: null, quality: 'auto', maxBitrate: null, profile,
  });
  const body = createBody({ itemId: 1, versionId: 7, startPositionSeconds: 812.123456, audioIndex: 2, subtitleId: 'off', quality: '720', maxBitrate: 4e6, profile });
  assert.equal(body.startPositionSeconds, 812.123);
  assert.equal(body.subtitleId, 'off');
  assert.equal(body.quality, '720');
  assert.equal(createBody({ itemId: 1, startPositionSeconds: Number.NaN, profile }).startPositionSeconds, null);
  assert.equal(createBody({ itemId: 1, startPositionSeconds: 0, profile }).startPositionSeconds, 0);
});

test('start position: resume backs up 5 s; Restart, explicit starts and recreates are exact', () => {
  assert.equal(RESUME_PREROLL_SECONDS, 5);
  const saved = { startPositionSeconds: 2579 };
  assert.equal(startPositionFor(saved, { requested: null }), 2574, 'resume per user state gets the pre-roll');
  assert.equal(startPositionFor(saved), 2574);
  assert.equal(startPositionFor({ startPositionSeconds: 3 }, { requested: null }), 0, 'never before 0');
  assert.equal(startPositionFor({ startPositionSeconds: null }, { requested: null }), 0);
  assert.equal(startPositionFor({ startPositionSeconds: 0 }, { requested: 0 }), 0, 'Restart starts at 0');
  assert.equal(startPositionFor({ startPositionSeconds: 812 }, { requested: 812 }), 812, 'an explicit start is exact');
  assert.equal(startPositionFor(saved, { recreate: true, position: 61.25, requested: 61.25 }), 61.25, 'a recreate continues exactly');
});

test('session paths reject anything that is not a session id', () => {
  assert.equal(sessionPath('ps_abcdef123'), '/playback/sessions/ps_abcdef123');
  assert.throws(() => sessionPath('../auth/login'));
  assert.throws(() => sessionPath('short'));
  assert.throws(() => sessionPath('ps_a/b/c/d/e'));
});

test('reporter: heartbeat every heartbeatSeconds, payload from the snapshot', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  let position = 100.123456;
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, {
    snapshot: () => ({ positionSeconds: position, state: 'playing', variantId: 720, bufferedSeconds: 31.26 }),
  });
  reporter.start();
  assert.equal(timers.pending.length, 1);
  assert.equal(timers.pending[0].ms, 10_000);
  timers.fireAll();
  assert.equal(api.calls.length, 1);
  assert.equal(api.calls[0].path, '/playback/sessions/ps_session01/progress');
  assert.deepEqual(api.calls[0].body, { positionSeconds: 100.123, state: 'playing', variantId: '720', bufferedSeconds: 31.3 });
  assert.equal(timers.pending.length, 1, 'the next heartbeat is scheduled');
  api.calls[0].resolve({ expiresAt: 'x' });
  await flush();
  position = 200;
  timers.fireAll();
  assert.equal(api.calls[1].body.positionSeconds, 200);
});

test('reporter: reports while one is in flight coalesce into exactly one follow-up with fresh values', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  let position = 1;
  let state = 'playing';
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: position, state }) });
  reporter.report();
  position = 2;
  state = 'paused';
  reporter.report();
  position = 3;
  reporter.report();
  assert.equal(api.calls.length, 1, 'only one request in flight');
  api.calls[0].resolve({});
  await flush();
  assert.equal(api.calls.length, 2);
  assert.deepEqual(api.calls[1].body, { positionSeconds: 3, state: 'paused' });
  api.calls[1].resolve({});
  await flush();
  assert.equal(api.calls.length, 2);
});

test('reporter: a heartbeat due while a report is on the wire is not queued behind it — the next one goes an interval after its answer (otherwise two reports go milliseconds apart under load)', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  let position = 1;
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 2 }, { snapshot: () => ({ positionSeconds: position, state: 'playing' }) });
  reporter.start();
  timers.fireAll(); // a heartbeat leaves …
  assert.equal(api.calls.length, 1);
  position = 3;
  timers.fireAll(); // … and is still on the wire when the next one comes due
  assert.equal(api.calls.length, 1, 'nothing more while it travels');
  assert.equal(timers.pending.length, 0, 'the beat waits for the answer');
  api.calls[0].resolve({});
  await flush();
  assert.equal(api.calls.length, 1, 'no second report right behind the first');
  assert.equal(timers.pending.length, 1, 'the next heartbeat is armed by the answer');
  assert.equal(timers.pending[0].ms, 2000, 'an interval after it');
  position = 5;
  timers.fireAll();
  assert.equal(api.calls.length, 2);
  assert.equal(api.calls[1].body.positionSeconds, 5);
  // A pause while a beat is on the wire still leaves right after it (fresh state), and the beat that came due meanwhile
  // counts from that report.
  timers.fireAll();
  reporter.report();
  assert.equal(timers.pending.length, 1, 'report() re-arms the interval');
  api.calls[1].resolve({});
  await flush();
  assert.equal(api.calls.length, 3, 'the queued report went');
  assert.equal(timers.pending.length, 1, 'one heartbeat armed, not two');
  // A heartbeat whose answer fails still re-arms (the next beat retries).
  timers.fireAll();
  api.calls[2].resolve({});
  await flush();
  timers.fireAll();
  assert.equal(api.calls.length, 4);
  timers.fireAll();
  api.calls[3].reject(Object.assign(new Error('offline'), { code: 'network' }));
  await flush();
  assert.equal(timers.pending.length, 1, 'armed again after a failed answer');
  reporter.stop();
});

test('seek reports: the report leaves on seeking with the target, one debounced confirmation after seeked', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  let position = 10;
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: position, state: 'buffering' }) });
  const seekTimers = fakeTimers();
  const seeks = createSeekReports({ report: () => reporter.report(), setTimer: seekTimers.setTimer, clearTimer: seekTimers.clearTimer });
  // The player sets currentTime (= the snapshot's position) before the element fires 'seeking'.
  position = 150;
  seeks.seeking();
  assert.equal(api.calls.length, 1, 'reported at once, before any data of the new position');
  assert.deepEqual(api.calls[0].body, { positionSeconds: 150, state: 'buffering' });
  assert.equal(seekTimers.pending.length, 0, 'no confirmation is scheduled before the seek settles');
  api.calls[0].resolve({});
  await flush();
  seeks.seeked();
  assert.equal(seekTimers.pending.length, 1);
  assert.equal(seekTimers.pending[0].ms, SEEK_SETTLE_MS);
  seekTimers.fireAll();
  assert.equal(api.calls.length, 2, 'one confirmation once settled');
  assert.equal(api.calls[1].body.positionSeconds, 150);
});

test('seek reports: a seek storm reports every target as it starts and confirms only after the last one settles', async () => {
  const sent = [];
  const timers = fakeTimers();
  let target = 0;
  const seeks = createSeekReports({ report: () => sent.push(target), setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  for (const next of [30, 90, 60, 120]) {
    target = next;
    seeks.seeking();
    seeks.seeked();
  }
  assert.deepEqual(sent, [30, 90, 60, 120]);
  assert.equal(timers.pending.length, 1, 'earlier confirmations were replaced');
  timers.fireAll();
  assert.deepEqual(sent, [30, 90, 60, 120, 120]);
  // A title change drops a pending confirmation.
  seeks.seeked();
  seeks.cancel();
  assert.equal(timers.pending.length, 0);
});

test('reporter: a gone session (410 / 409 source_changed / 404) stops reporting and calls onGone once', async () => {
  for (const [code, status] of [['session_expired', 410], ['source_changed', 409], ['not_found', 404]]) {
    const api = fakeApi();
    const timers = fakeTimers();
    const gone = [];
    const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
    const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 5 }), onGone: (reason) => gone.push(reason) });
    reporter.start();
    reporter.report();
    api.calls[0].reject(goneError(code, status));
    await flush();
    assert.deepEqual(gone, [code]);
    assert.equal(reporter.ended, true);
    assert.equal(timers.pending.length, 0, 'no heartbeat after the session is gone');
    reporter.report();
    assert.equal(api.calls.length, 1);
    // Nothing to release: end() does not DELETE a session the server already dropped.
    assert.equal(await reporter.end(5), false);
    assert.equal(api.calls.length, 1);
  }
});

test('reporter: a 410 hands on its reason and its word on this device\'s token (`tokenRevoked`; `pinRequired` beside a true) — null when the server says nothing', async () => {
  const cases = [
    [{ reason: 'access', tokenRevoked: true }, ['session_expired', 'access', { tokenRevoked: true, pinRequired: null, signedOut: null }]],
    [{ reason: 'access', tokenRevoked: true, pinRequired: true }, ['session_expired', 'access', { tokenRevoked: true, pinRequired: true, signedOut: null }]],
    [{ reason: 'revoked', tokenRevoked: true, pinRequired: false }, ['session_expired', 'revoked', { tokenRevoked: true, pinRequired: false, signedOut: null }]],
    [{ reason: 'access', tokenRevoked: false, pinRequired: true }, ['session_expired', 'access', { tokenRevoked: false, pinRequired: null, signedOut: null }]],
    [{ reason: 'access' }, ['session_expired', 'access', { tokenRevoked: null, pinRequired: null, signedOut: null }]],
    [{ reason: 'expired', tokenRevoked: 'yes' }, ['session_expired', 'expired', { tokenRevoked: null, pinRequired: null, signedOut: null }]],
    // `signedOut` beside a true — and then no pinRequired; an unknown value is "device".
    [{ reason: 'revoked', tokenRevoked: true, signedOut: 'device' }, ['session_expired', 'revoked', { tokenRevoked: true, pinRequired: null, signedOut: 'device' }]],
    [{ reason: 'access', tokenRevoked: true, signedOut: 'profile' }, ['session_expired', 'access', { tokenRevoked: true, pinRequired: null, signedOut: 'profile' }]],
    [{ reason: 'revoked', tokenRevoked: true, signedOut: 'elsewhere', pinRequired: true }, ['session_expired', 'revoked', { tokenRevoked: true, pinRequired: null, signedOut: 'device' }]],
  ];
  for (const [body, expected] of cases) {
    const api = fakeApi();
    const timers = fakeTimers();
    const gone = [];
    const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
    const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 5 }), onGone: (...args) => gone.push(args) });
    reporter.report();
    api.calls[0].reject(Object.assign(goneError('session_expired', 410), { body }));
    await flush();
    assert.deepEqual(gone, [expected], JSON.stringify(body));
  }
});

test('reporter: transient failures go to onError and the heartbeat keeps going', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const errors = [];
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 5 }), onError: (error) => errors.push(error.code) });
  reporter.start();
  timers.fireAll();
  api.calls[0].reject(goneError('unreachable', 0));
  await flush();
  assert.deepEqual(errors, ['unreachable']);
  assert.equal(reporter.ended, false);
  assert.equal(timers.pending.length, 1);
  // Aborts are silent.
  timers.fireAll();
  api.calls[1].reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
  await flush();
  assert.deepEqual(errors, ['unreachable']);
});

test('reporter: end() aborts a heartbeat still in flight (it could land after the DELETE)', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 7 }), onError: () => assert.fail('aborts are silent') });
  reporter.report();
  const signal = api.calls[0].options.signal;
  assert.equal(signal.aborted, false);
  reporter.end(7);
  assert.equal(signal.aborted, true);
  api.calls[0].reject(Object.assign(new Error('aborted'), { name: 'AbortError' }));
  await flush();
  assert.equal(api.calls.length, 2, 'only the DELETE follows');
});

test('reporter: end() DELETEs once with the final position and never rejects', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 1 }) });
  reporter.start();
  const first = reporter.end(1234.56789);
  const second = reporter.end(99);
  assert.equal(first, second, 'idempotent');
  assert.equal(timers.pending.length, 0);
  assert.equal(api.calls.length, 1);
  assert.equal(api.calls[0].method, 'del');
  assert.equal(api.calls[0].path, '/playback/sessions/ps_session01');
  assert.deepEqual(api.calls[0].options, { query: { positionSeconds: 1234.568 } });
  api.calls[0].reject(new Error('offline'));
  assert.equal(await first, false);
  reporter.report();
  assert.equal(api.calls.length, 1, 'no progress after end');
});

test('acquire: closing before the create resolves still releases the session (no ghost streams)', async () => {
  const api = fakeApi();
  const client = createSessionClient({ api });
  let open = true;
  const pending = client.acquire({ itemId: 13 }, { wanted: () => open });
  assert.equal(api.calls.length, 1);
  assert.equal(api.calls[0].method, 'post');
  assert.equal(api.calls[0].path, '/playback/sessions');
  assert.equal(api.calls[0].options, undefined, 'the create carries no abort signal');
  open = false; // Esc while the POST is still on the wire
  api.calls[0].resolve({ sessionId: 'ps_ghost0001', startPositionSeconds: 2579.25 });
  assert.equal(await pending, null, 'nobody gets the unwanted session');
  assert.equal(api.calls.length, 2);
  assert.equal(api.calls[1].method, 'del');
  assert.equal(api.calls[1].path, '/playback/sessions/ps_ghost0001');
  assert.equal(api.calls[1].options, undefined, 'no position: nothing of it was watched, the resume point stays as it is');
});

test('acquire: a wanted session is returned untouched; errors reject without a DELETE', async () => {
  const api = fakeApi();
  const client = createSessionClient({ api });
  const ok = client.acquire({ itemId: 1 }, { wanted: () => true });
  api.calls[0].resolve({ sessionId: 'ps_session01', startPositionSeconds: 0 });
  assert.deepEqual(await ok, { sessionId: 'ps_session01', startPositionSeconds: 0 });
  const failed = client.acquire({ itemId: 1 }, { wanted: () => false });
  api.calls[1].reject(goneError('stream_limit', 429));
  await assert.rejects(failed, (error) => error.code === 'stream_limit');
  assert.equal(api.calls.length, 2, 'nothing to release when the create failed');
});

test('acquire keeps the create answer\'s Server-Timing and its time beside the session, off its fields (Playback info\'s "Session start" row)', async () => {
  const headers = new Map([['server-timing', 'proxy;dur=0.8, upstream;dur=52.1, create;dur=48.3']]);
  const calls = [];
  const api = { request: async (method, path, options) => { calls.push({ method, path, options }); return { status: 201, data: { sessionId: 'ps_session01', startPositionSeconds: 0 }, headers: { get: (name) => headers.get(name.toLowerCase()) ?? null } }; } };
  const client = createSessionClient({ api });
  const session = await client.acquire({ itemId: 1 }, { wanted: () => true });
  assert.deepEqual(calls, [{ method: 'POST', path: '/playback/sessions', options: { body: { itemId: 1 } } }], 'the same create, no abort signal');
  assert.deepEqual(session, { sessionId: 'ps_session01', startPositionSeconds: 0 }, 'the session\'s own fields untouched');
  assert.equal(session.createTiming.header, 'proxy;dur=0.8, upstream;dur=52.1, create;dur=48.3');
  assert.ok(Number.isFinite(session.createTiming.totalMs) && session.createTiming.totalMs >= 0);
  assert.equal(Object.keys(session).includes('createTiming'), false, 'not enumerable: never sent back or stored');
  // An api without request() (older fakes): the plain create, a timing without a header.
  const plain = fakeApi();
  const pending = createSessionClient({ api: plain }).acquire({ itemId: 2 }, { wanted: () => true });
  plain.calls[0].resolve({ sessionId: 'ps_session02', startPositionSeconds: 0 });
  assert.equal((await pending).createTiming.header, null);
});

test('amend: an unwanted answer releases only a replacement session, never the original', async () => {
  const api = fakeApi();
  const client = createSessionClient({ api });
  let open = true;
  const same = client.amend('ps_session01', { subtitleId: 'e4', positionSeconds: 61.5 }, { wanted: () => open });
  assert.equal(api.calls[0].method, 'patch');
  assert.equal(api.calls[0].options, undefined, 'the PATCH carries no abort signal');
  open = false;
  api.calls[0].resolve({ sessionId: 'ps_session01' });
  assert.equal(await same, null);
  assert.equal(api.calls.length, 1, 'the original session is the caller’s to end (no double DELETE)');

  const replaced = client.amend('ps_session01', { subtitleId: 'e4', positionSeconds: 61.5 }, { wanted: () => open });
  api.calls[1].resolve({ sessionId: 'ps_session02' });
  assert.equal(await replaced, null);
  assert.equal(api.calls[2].method, 'del');
  assert.equal(api.calls[2].path, '/playback/sessions/ps_session02');
  assert.equal(api.calls[2].options, undefined, 'the replacement nobody watched is let go without a position');

  open = true;
  const kept = client.amend('ps_session01', { quality: 'original', positionSeconds: 3 }, { wanted: () => open });
  api.calls[3].resolve({ sessionId: 'ps_session03' });
  assert.deepEqual(await kept, { sessionId: 'ps_session03' });
  assert.equal(api.calls.length, 4);
});

test('needsReload: only changes that alter the media reload the engine', () => {
  const base = {
    sessionId: 'ps_session01', method: 'directStream', playbackUrl: '/m.m3u8',
    variants: [{ id: 'orig' }, { id: '720' }],
    audioTracks: [{ index: 1, selected: true }, { index: 2, selected: false }],
    subtitleTracks: [{ id: 'e3', imageBased: false, selected: false }, { id: 'p1', imageBased: true, selected: false }],
  };
  const clone = () => structuredClone(base);
  assert.equal(needsReload(base, clone()), false);
  assert.equal(needsReload(base, { ...clone(), playbackUrl: '/file' }), true);
  assert.equal(needsReload(base, { ...clone(), method: 'transcode' }), true);
  assert.equal(needsReload(base, { ...clone(), variants: [{ id: '720' }] }), true);
  const audio = clone();
  audio.audioTracks[0].selected = false;
  audio.audioTracks[1].selected = true;
  assert.equal(needsReload(base, audio), true);
  const text = clone();
  text.subtitleTracks[0].selected = true;
  assert.equal(needsReload(base, text), false, 'text subtitles are rendered client-side');
  const burn = clone();
  burn.subtitleTracks[1].selected = true;
  assert.equal(needsReload(base, burn), true, 'burn-in changes the video');
  assert.equal(needsReload(null, base), true);
});

// ---- Recovery policy -------------------------------------------------------------------------

const hlsError = (type, extra = {}) => ({ source: 'hls', type, fatal: true, status: 0, details: 'x', ...extra });

test('recovery: gone sessions act even on non-fatal errors (a 410 asks the server why); auth goes to the shell', () => {
  const policy = createRecoveryPolicy();
  assert.deepEqual(policy.decide(hlsError('network', { fatal: false, status: 410 })), { action: 'probeGone' }, 'hls.js never sees the 410 body');
  assert.deepEqual(policy.decide(hlsError('network', { status: 409 })), { action: 'recreate', reason: 'source_changed' });
  assert.deepEqual(policy.decide(hlsError('network', { status: 401 })), { action: 'auth' });
  assert.deepEqual(policy.decide(hlsError('network', { status: 403 })), { action: 'auth' });
  assert.deepEqual(policy.decide(hlsError('media', { fatal: false })), { action: 'ignore' });
});

test('recovery: fatal network errors back off, then lower the rung, then fail', () => {
  const policy = createRecoveryPolicy();
  const ctx = { canLowerLevel: true };
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'startLoad', delayMs: 1000 });
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'startLoad', delayMs: 2000 });
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'startLoad', delayMs: 4000 });
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'lowerLevel' });
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'lowerLevel' });
  assert.deepEqual(policy.decide(hlsError('network'), ctx), { action: 'fail', lowerAvailable: false });
  const bottom = createRecoveryPolicy();
  for (let i = 0; i < 3; i += 1) bottom.decide(hlsError('network'), { canLowerLevel: false });
  assert.deepEqual(bottom.decide(hlsError('network'), { canLowerLevel: false }), { action: 'fail', lowerAvailable: false });
});

test('recovery: fatal media errors re-attach (flush), swap audio, then one new session, lower, fail', () => {
  const policy = createRecoveryPolicy();
  const ctx = { canLowerLevel: true };
  const actions = Array.from({ length: 7 }, () => policy.decide(hlsError('media'), ctx));
  assert.deepEqual(actions.map((entry) => entry.action), ['recoverMedia', 'swapAudio', 'recreate', 'lowerLevel', 'lowerLevel', 'fail', 'fail']);
  assert.equal(actions[2].reason, 'media', 'the new session releases the old one (it still lives)');
  const bottom = createRecoveryPolicy();
  assert.deepEqual(Array.from({ length: 4 }, () => bottom.decide(hlsError('media'), { canLowerLevel: false }).action), ['recoverMedia', 'swapAudio', 'recreate', 'fail']);
});

test('recovery: CHUNK_DEMUXER_ERROR_APPEND_FAILED — the element error re-attaches; hls.js resetting by itself resumes, and escalates when it repeats', () => {
  // The element's own decode error (engine: details mediaElementError, fatal) → re-attach the media.
  const policy = createRecoveryPolicy();
  const element = hlsError('media', { details: 'mediaElementError: PipelineStatus::CHUNK_DEMUXER_ERROR_APPEND_FAILED: Failed to prepare video sample for decode' });
  assert.equal(policy.decide(element).action, 'recoverMedia');
  // hls.js noticed at its next append and reset the MediaSource itself (not fatal): only resume.
  const self = { source: 'hls', type: 'media', fatal: false, status: 0, details: 'mediaSourceRequiresReset' };
  const fresh = createRecoveryPolicy();
  assert.equal(fresh.decide(self).action, 'resume');
  assert.equal(fresh.decide(self).action, 'resume');
  assert.deepEqual(fresh.decide(self), { action: 'recreate', reason: 'media' }, 'resetting did not hold: a new session');
  // Other non-fatal media errors stay hls.js's business.
  assert.equal(createRecoveryPolicy().decide({ ...self, details: 'bufferStalledError' }).action, 'ignore');
});

test('recovery: 422 on a segment is a burned-in subtitle the server can\'t make (terminal)', () => {
  const policy = createRecoveryPolicy();
  assert.deepEqual(policy.decide(hlsError('network', { fatal: false, status: 422, details: 'fragLoadError' })), { action: 'burnInUnavailable' });
  assert.deepEqual(policy.decide(hlsError('network', { status: 422 })), { action: 'burnInUnavailable' });
  assert.deepEqual(classifyCreateError({ code: 'subtitle_burnin_unavailable', status: 422, message: 'Not now.' }), { kind: 'burnin', message: 'Not now.' });
});

test('gone sessions by reason: expired / deleted / none recreate silently, the others say why', () => {
  assert.deepEqual(goneAction('session_expired', 'expired'), { kind: 'recreate', reason: 'session_expired' });
  assert.deepEqual(goneAction('session_expired', 'deleted'), { kind: 'recreate', reason: 'session_expired' });
  assert.deepEqual(goneAction('session_expired', null), { kind: 'recreate', reason: 'session_expired' }, 'hls.js or an older server: no reason');
  assert.deepEqual(goneAction('session_expired', 'something_new'), { kind: 'recreate', reason: 'session_expired' }, 'forward compatible');
  assert.deepEqual(goneAction('session_expired', 'revoked'), { kind: 'revoked' });
  assert.deepEqual(goneAction('session_expired', 'source_changed'), { kind: 'ended', reason: 'source_changed' });
  assert.deepEqual(goneAction('session_expired', 'admin'), { kind: 'ended', reason: 'admin' });
  assert.deepEqual(goneAction('session_expired', 'disabled'), { kind: 'ended', reason: 'server_disabled' });
  assert.deepEqual(goneAction('session_expired', 'shutdown'), { kind: 'reconnect' });
  assert.deepEqual(goneAction('source_changed', null), { kind: 'ended', reason: 'source_changed' }, '409');
  assert.deepEqual(goneAction('not_found', null), { kind: 'recreate', reason: 'not_found' }, '404: the server restarted');
});

test('recovery: unknown session (404) gets one fresh session; other errors one reload', () => {
  const policy = createRecoveryPolicy();
  assert.deepEqual(policy.decide(hlsError('network', { status: 404 })), { action: 'recreate', reason: 'not_found' });
  assert.equal(policy.decide(hlsError('network', { status: 404 }), { canLowerLevel: true }).action, 'fail');
  const other = createRecoveryPolicy();
  assert.equal(other.decide(hlsError('mux')).action, 'reload');
  assert.deepEqual(other.decide(hlsError('other'), { canLowerLevel: false }), { action: 'fail', lowerAvailable: false });
});

test('recovery: Direct Play retries network twice, then probes the session (decode → fallback path)', () => {
  const policy = createRecoveryPolicy();
  const video = (type) => ({ source: 'video', type, fatal: true, status: 0 });
  assert.equal(policy.decide(video('network')).action, 'reload');
  assert.equal(policy.decide(video('network')).action, 'reload');
  assert.equal(policy.decide(video('network')).action, 'probeSession');
  assert.equal(createRecoveryPolicy().decide(video('media')).action, 'probeSession');
  assert.equal(createRecoveryPolicy().decide(video('unsupported')).action, 'probeSession');
});

test('recovery: counters reset after 20 s of healthy playback', () => {
  let now = 0;
  const policy = createRecoveryPolicy({ now: () => now });
  assert.equal(policy.decide(hlsError('media')).action, 'recoverMedia');
  now = 5_000;
  policy.healthy();
  assert.equal(policy.decide(hlsError('media')).action, 'swapAudio', 'not quiet long enough');
  now = 30_000;
  policy.healthy();
  assert.equal(policy.decide(hlsError('media')).action, 'recoverMedia');
  policy.reset();
  assert.equal(policy.decide(hlsError('media')).action, 'recoverMedia');
});

test('create errors: 422 shows the server sentence, 429 too_many_attempts waits like capacity, merges follow', () => {
  for (const code of ['hdr_tonemap_unavailable', 'transcode_unavailable', 'no_video', 'dolby_vision_p5_unsupported']) {
    assert.ok(UNPLAYABLE_CODES.has(code));
    const result = classifyCreateError({ code, status: 422, message: 'This HDR version needs tone mapping for this display.' });
    assert.equal(result.kind, 'unplayable', code);
    assert.equal(result.retryable, false, code);
    assert.equal(result.message, 'This HDR version needs tone mapping for this display.');
  }
  assert.match(classifyCreateError({ code: 'no_video', message: '' }).message, /cannot play/);
  assert.deepEqual(classifyCreateError({ code: 'too_many_attempts', retryAfterSeconds: 1 }), { kind: 'capacity', retryAfterSeconds: 1 });
  assert.deepEqual(classifyCreateError({ code: 'not_found', body: { mergedInto: 77 } }), { kind: 'merged', itemId: 77 });
});

test('busy retries back off from Retry-After, doubling, capped at 30 s', () => {
  assert.deepEqual([0, 1, 2, 3, 4, 5].map((attempt) => busyRetryDelay(2, attempt)), [2, 4, 8, 16, 30, 30]);
  assert.equal(busyRetryDelay(undefined, 0), 5);
  assert.equal(busyRetryDelay(0.2, 0), 1);
  // Never sooner than the server asked: Retry-After 60 → 60 s, not the 30 s backoff cap.
  assert.deepEqual([0, 1, 2].map((attempt) => busyRetryDelay(60, attempt)), [60, 60, 60]);
  assert.equal(busyRetryDelay(45, 0), 45);
});

test('playability: device-specific answers are kept per item and version, announced, and cleared', () => {
  const book = createPlayability();
  const seen = [];
  const off = book.subscribe((id) => seen.push(id));
  book.record(42, null, { code: 'no_video', message: 'This version has no playable video stream.' });
  book.record(42, 7, { code: 'hdr_tonemap_unavailable', message: 'Needs tone mapping.' });
  assert.deepEqual(book.of(42), { code: 'no_video', message: 'This version has no playable video stream.' });
  assert.equal(book.of(42, 7).code, 'hdr_tonemap_unavailable');
  assert.equal(book.of(42, 8), null);
  book.record('x', null, { code: 'no_video' });
  book.clear();
  assert.equal(book.of(42), null);
  off();
  book.record(1, null, { code: 'no_video' });
  assert.deepEqual(seen, [42, 42, null]);
});

test('create errors: capacity retries itself, stream limit lists sessions, others get designed copy', () => {
  assert.deepEqual(classifyCreateError({ code: 'capacity', retryAfterSeconds: 7 }), { kind: 'capacity', retryAfterSeconds: 7 });
  assert.equal(classifyCreateError({ code: 'capacity', retryAfterSeconds: 120 }).retryAfterSeconds, 120);
  assert.equal(classifyCreateError({ code: 'capacity', retryAfterSeconds: 86400 }).retryAfterSeconds, 600);
  assert.equal(classifyCreateError({ code: 'capacity' }).retryAfterSeconds, 5);
  const limit = classifyCreateError({ code: 'stream_limit', message: 'Too many', body: { activeSessions: [{ sessionId: 'ps_x' }] } });
  assert.equal(limit.kind, 'stream_limit');
  assert.equal(limit.activeSessions.length, 1);
  assert.deepEqual(classifyCreateError({ code: 'stream_limit', body: null }).activeSessions, []);
  assert.equal(classifyCreateError({ code: 'unauthorized' }).kind, 'auth');
  assert.equal(classifyCreateError({ code: 'pin_required' }).kind, 'auth');
  const unavailable = classifyCreateError({ code: 'media_unavailable' });
  assert.equal(unavailable.kind, 'fatal');
  assert.equal(unavailable.retryable, true);
  assert.match(unavailable.title, /isn't available right now/);
  assert.equal(classifyCreateError({ code: 'dolby_vision_p5_unsupported' }).retryable, false);
  assert.equal(classifyCreateError({ code: 'not_found' }).retryable, false);
  assert.equal(classifyCreateError({ code: 'not_found', body: { mergedInto: 'x' } }).kind, 'fatal', 'only a real id counts');
  const unknown = classifyCreateError({ code: 'server_error', message: 'Boom.' });
  assert.equal(unknown.message, 'Boom.');
  assert.equal(classifyCreateError(undefined).code, 'unknown');
});

test('switching titles: the next create waits for the old DELETE, at most 1.5 s, and a failed DELETE does not hold it', async () => {
  const { afterRelease } = await import('../../renderer/js/player/session.js');
  const timers = [];
  const setTimer = (fn, ms) => timers.push({ fn, ms });
  let settled = false;
  let release;
  const released = new Promise((resolve) => { release = resolve; });
  afterRelease(released, { waitMs: 1500, setTimer }).then(() => { settled = true; });
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(settled, false, 'the DELETE is still on its way');
  assert.equal(timers[0].ms, 1500);
  release(true);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(settled, true, 'released: go');

  let late = false;
  afterRelease(new Promise(() => {}), { waitMs: 1500, setTimer }).then(() => { late = true; });
  timers[1].fn();
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(late, true, 'a slow server: go after 1.5 s anyway');

  let failed = false;
  afterRelease(Promise.reject(new Error('503')), { setTimer }).then(() => { failed = true; });
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(failed, true, 'a failed DELETE does not hold the next title');
  await afterRelease(null);
});

test('a report in flight when its session ends (on the current server such a report ALWAYS meets the 410 with what the end said) — 410 first: handed on ONCE, with its `signedOut` / `pinRequired`, and nothing more is reported (the end heard later finds the player halted or closed); the end heard first (the player halts: stop()): the late 410 is not handed on at all — one way out either way', async () => {
  for (const body of [
    { error: 'session_expired', reason: 'revoked', tokenRevoked: true, signedOut: 'device' },
    { error: 'session_expired', reason: 'access', tokenRevoked: true, signedOut: 'profile' },
    { error: 'session_expired', reason: 'access', tokenRevoked: true, pinRequired: true },
    { error: 'session_expired', reason: 'access', tokenRevoked: true }, // a profile switch on this device
  ]) {
    // 410 first.
    let api = fakeApi();
    let timers = fakeTimers();
    let gone = [];
    let client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
    let reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 5, state: 'playing' }), onGone: (...args) => gone.push(args) });
    reporter.report();
    api.calls[0].reject(Object.assign(goneError('session_expired', 410), { body }));
    await flush();
    assert.equal(gone.length, 1, `${JSON.stringify(body)}: handed on once`);
    assert.deepEqual(gone[0][2], { tokenRevoked: true, pinRequired: body.pinRequired ?? null, signedOut: body.signedOut ?? null });
    reporter.report();
    timers.fireAll();
    await flush();
    assert.equal(api.calls.length, 1, 'nothing more reported after the 410');
    // The end heard first: the player halts the session (stop()) while the report is still on the wire.
    api = fakeApi();
    timers = fakeTimers();
    gone = [];
    client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
    reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: 5, state: 'playing' }), onGone: (...args) => gone.push(args) });
    reporter.report();
    reporter.stop();
    api.calls[0].reject(Object.assign(goneError('session_expired', 410), { body }));
    await flush();
    assert.deepEqual(gone, [], `${JSON.stringify(body)}: the late 410 of a halted session is not handed on`);
  }
});

test('reporter.save() —the save before a profile switch: a report on the wire is let land (never aborted), then one more with the playhead now; the session stays open (heartbeats go on: a wrong PIN leaves the film playing on it); nothing once ended', async () => {
  const api = fakeApi();
  const timers = fakeTimers();
  const client = createSessionClient({ api, setTimer: timers.setTimer, clearTimer: timers.clearTimer });
  let position = 30;
  const reporter = client.reporter({ sessionId: 'ps_session01', heartbeatSeconds: 10 }, { snapshot: () => ({ positionSeconds: position, state: 'playing' }) });
  reporter.start();
  timers.fireAll(); // a heartbeat on the wire
  assert.equal(api.calls.length, 1);
  position = 37.25;
  let done = false;
  const saving = reporter.save().then((value) => { done = value; });
  await flush();
  assert.equal(api.calls[0].options?.signal?.aborted ?? false, false, 'the report on the wire is not aborted');
  assert.equal(api.calls.length, 1, 'the next report waits for its answer');
  api.calls[0].resolve({});
  await flush();
  assert.equal(api.calls.length, 2, 'then one more');
  assert.equal(api.calls[1].path, '/playback/sessions/ps_session01/progress');
  assert.equal(api.calls[1].body.positionSeconds, 37.25, 'with the playhead now');
  assert.equal(done, false, 'resolved only once that report is answered');
  api.calls[1].resolve({});
  await saving;
  assert.equal(done, true);
  assert.equal(reporter.ended, false, 'the session stays open');
  assert.equal(api.calls.filter((call) => call.method === 'del').length, 0, 'no DELETE');
  const ending = reporter.end(40);
  api.calls.at(-1).resolve(null); // the DELETE answered
  await ending;
  assert.equal(reporter.ended, true);
  assert.equal(await reporter.save(), false, 'nothing once ended');
});
