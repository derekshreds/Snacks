'use strict';
// The media API fake's own rules (tests/shell-fixtures/media-api.cjs), checked over HTTP where no player case reaches them
// alone: a session keeps its quality across a PATCH that names none, image subtitles are burned in or refused by format,
// StoreOffset (PlaybackSession), a `preparing` lead is kept while its client polls inside the window and lost when it does
// not, and the contract additions are on by default — the current server — and off when a case asks for an older server
// without them (the writer, progress and lease echoes; `tokenRevoked`; `features.pinRenewal`, per-bearer `tokenRevoked`
// and `pinRequired`).
const test = require('node:test');
const assert = require('node:assert/strict');
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { createFakeUpstream } = require('./shell-fixtures/upstream.cjs');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
const PROFILE = { directPlay: { containers: ['mp4'], videoCodecs: ['h264'], audioCodecs: ['aac'] }, mse: { videoCodecs: [{ codec: 'h264', maxLevel: 52 }], audioCodecs: ['aac'] }, hdr: [], maxWidth: 3840, maxHeight: 2160, maxAudioChannels: 2, audioTrackSwitching: true };
let token;

async function call(method, path, body) {
  const response = await fetch(`${api.url}/api/media/v1/${path}`, {
    method, headers: { Authorization: `Bearer ${token}`, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined,
  });
  const text = await response.text();
  return { status: response.status, headers: response.headers, body: text ? JSON.parse(text) : null };
}
const made = [];
async function create(itemId, extra = {}) {
  const answer = await call('POST', 'playback/sessions', { itemId, startPositionSeconds: null, profile: PROFILE, ...extra });
  if (answer.body?.sessionId) made.push(answer.body.sessionId);
  return answer;
}
// Every case ends its sessions (the fake allows MAX_STREAMS live ones, as the server).
test.afterEach(async () => {
  while (made.length) await call('DELETE', `playback/sessions/${made.pop()}`);
});

test.before(async () => {
  if (skip) return;
  await api.start();
  const login = await fetch(`${api.url}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: 'alice', password: 'alice-password', deviceName: 'stub test', platform: 'darwin' }) }).then((r) => r.json());
  token = login.accessToken;
});
test.after(async () => { if (api) await api.stop(); });

test('a session keeps its quality across a PATCH that names none: the 720 transcode of a scope film stays 720', { skip }, async () => {
  const session = await create(183, { quality: '720' });
  assert.equal(session.status, 200);
  assert.equal(session.body.method, 'transcode');
  assert.deepEqual(session.body.variants.map((v) => v.id), ['536', '358']);
  const patched = await call('PATCH', `playback/sessions/${session.body.sessionId}`, { subtitleId: 'off', positionSeconds: 5 });
  assert.equal(patched.status, 200);
  assert.deepEqual(patched.body.variants.map((v) => v.id), ['536', '358'], 'still the 720 ladder');
  assert.equal(api.session(session.body.sessionId).quality, '720');
});

test('image subtitles: PGS / VobSub / DVB are burned in (a transcode, labelled by format); XSUB answers 422 with the server\'s sentence', { skip }, async () => {
  const plain = await create(171, { subtitleId: 'off' });
  assert.equal(plain.body.method, 'directPlay');
  assert.deepEqual(plain.body.subtitleTracks.filter((t) => t.imageBased).map((t) => [t.label, t.url]), [['English (PGS)', null], ['English (VobSub)', null], ['French (DVB)', null], ['German (XSUB)', null]]);
  const burned = await call('PATCH', `playback/sessions/${plain.body.sessionId}`, { subtitleId: 'vob1', positionSeconds: 5 });
  assert.equal(burned.status, 200);
  assert.equal(burned.body.method, 'transcode');
  assert.equal(burned.body.transcode.reason, 'image subtitles are burned in');
  const refused = await call('PATCH', `playback/sessions/${plain.body.sessionId}`, { subtitleId: 'xsub1', positionSeconds: 5 });
  assert.equal(refused.status, 422);
  assert.equal(refused.body.error, 'subtitle_burnin_unavailable');
  assert.match(refused.body.message, /cannot be burned in on this server/);
  assert.equal(api.session(plain.body.sessionId).subtitleId, 'vob1', 'a refused PATCH leaves the session as it was');
  const atCreate = await create(171, { subtitleId: 'xsub1' });
  assert.equal(atCreate.status, 422);
});

test('StoreOffset: a file whose container starts at 1.5 s stores position − 1.5 and starts at stored + 1.5', { skip }, async () => {
  const first = await create(170, { startPositionSeconds: 20 });
  const id = first.body.sessionId;
  assert.equal((await call('POST', `playback/sessions/${id}/progress`, { positionSeconds: 31.5, state: 'paused' })).status, 200);
  assert.equal(api.stateOf(170).positionSeconds, 30, 'stored from the container start');
  await call('DELETE', `playback/sessions/${id}`);
  made.splice(made.indexOf(id), 1);
  const again = await create(170);
  assert.equal(again.body.startPositionSeconds, 31.5, 'resumed on the playback\'s timeline');
});

test('a preparing lead goes on while its client polls inside the window (Retry-After + 1.25 s); one left decodes again; a fresh request for another rung switches', { skip, timeout: 60_000 }, async () => {
  api.setCapacity(161, { 1080: { reason: 'preparing', leadMs: 60_000, answerAfterMs: 50, holdMs: 100 }, 720: { reason: 'preparing', leadMs: 60_000, answerAfterMs: 50, holdMs: 100 } });
  try {
    const session = await create(161);
    const id = session.body.sessionId;
    const segment = (rung) => call('GET', `playback/sessions/${id}/video/${rung}/plan1/3.m4s`);
    const first = await segment('1080');
    assert.equal(first.status, 503);
    assert.equal(first.body.reason, 'preparing');
    assert.equal(first.headers.get('retry-after'), '10');
    assert.equal(Number(first.headers.get('x-snacks-ready-in')), first.body.readyInSeconds);
    const lead = api.leadsOf(id)['1080'];
    const startedAt = lead.startAt;
    await segment('1080'); // within the window: the same lead
    assert.equal(api.leadsOf(id)['1080'].startAt, startedAt);
    assert.equal(api.leadsOf(id)['1080'].restarts, 0);
    await segment('720'); // a fresh request for another rung: the client switched
    assert.equal(api.leadsOf(id)['1080'].startAt, null, 'the 1080 lead stops');
    assert.equal(api.leadsOf(id)['1080'].restarts, 1);
  } finally {
    api.setCapacity(161, null);
  }
});

test('the contract additions are off on an older server without them (OLD_SERVER) and on when a case asks: writer, stored / lastPlayedAt / serverTime, leaseSeconds; the fake is the current server by default (NEW_SERVER)', { skip }, async () => {
  const current = await create(187, { startPositionSeconds: 30 });
  assert.equal(current.body.leaseSeconds, 60, 'the default: the current server names its lease');
  const told = await call('POST', `playback/sessions/${current.body.sessionId}/progress`, { positionSeconds: 40, state: 'playing' });
  assert.deepEqual(Object.keys(told.body).sort(), ['expiresAt', 'lastPlayedAt', 'serverTime', 'stored'], 'and says what it stored');
  api.setContract(api.OLD_SERVER);
  const off = await create(185, { startPositionSeconds: 30 });
  assert.equal(off.body.leaseSeconds, undefined);
  const answer = await call('POST', `playback/sessions/${off.body.sessionId}/progress`, { positionSeconds: 40, state: 'playing' });
  assert.deepEqual(Object.keys(answer.body), ['expiresAt']);
  api.setContract({ progressEcho: true, leaseEcho: 90 });
  try {
    const on = await create(186, { startPositionSeconds: 30 });
    assert.equal(on.body.leaseSeconds, 90);
    assert.ok(Date.parse(on.body.expiresAt) - Date.parse(on.body.serverTime) >= 89_000);
    const echoed = await call('POST', `playback/sessions/${on.body.sessionId}/progress`, { positionSeconds: 40, state: 'playing' });
    assert.equal(echoed.body.stored, true);
    assert.equal(echoed.body.lastPlayedAt, api.stateOf(186).lastPlayedAt);
    const unchanged = await call('POST', `playback/sessions/${on.body.sessionId}/progress`, { positionSeconds: 40.2, state: 'paused' });
    assert.equal(unchanged.body.stored, false, 'within 1 s of the mark: nothing written');
    // progressEcho: lastPlayedAt is omitted — not null — when the report stored nothing.
    assert.equal('lastPlayedAt' in unchanged.body, false, 'lastPlayedAt omitted, not null');
    assert.deepEqual(Object.keys(unchanged.body).sort(), ['expiresAt', 'serverTime', 'stored']);
  } finally {
    api.setContract(api.NEW_SERVER);
  }
});

// ---- The fake held to the server as built: each rule as media-api.cjs models it ----

const hlsBase = async (itemId) => {
  const made = await create(itemId, { startPositionSeconds: 0 });
  assert.equal(made.status, 200);
  const master = await fetch(`${api.url}${made.body.playbackUrl}`, { headers: { Authorization: `Bearer ${token}` } }).then((r) => r.text());
  const variant = /^(video\/[^\n]+)\/index\.m3u8$/m.exec(master)[1];
  return { session: made.body, base: `${made.body.playbackUrl.replace(/master\.m3u8$/, '')}${variant}` };
};
const raw = (path) => fetch(`${api.url}${path}`, { headers: { Authorization: `Bearer ${token}` } });

test('capacity answers as the server writes them: busy with Retry-After 2 in the header and the body; preparing with Retry-After = the estimate − 2 s and X-Snacks-Ready-In; a failed production with no reason; init/{n} answered as segment n, then served with its producer', { skip, timeout: 30_000 }, async () => {
  const { session, base } = await hlsBase(107);
  api.busySegments(true);
  try {
    const busy = await raw(`${base}/3.m4s`);
    assert.equal(busy.status, 503);
    assert.equal(busy.headers.get('retry-after'), '2');
    assert.deepEqual(await busy.json(), { error: 'capacity', message: 'This part of the video is still being prepared. Try again shortly.', retryAfterSeconds: 2, reason: 'busy' });
  } finally {
    api.busySegments(false);
  }
  const variant = /video\/([^/]+)\//.exec(base)[1];
  api.setCapacity(107, { [variant]: { reason: 'preparing', leadMs: 9_000, holdMs: 1, answerAfterMs: 50 } });
  try {
    const preparing = await raw(`${base}/5.m4s`);
    assert.equal(preparing.status, 503);
    const body = await preparing.json();
    assert.equal(body.reason, 'preparing');
    assert.equal(preparing.headers.get('retry-after'), String(Math.min(10, Math.max(2, body.readyInSeconds - 2))), 'the estimate less 2 s');
    assert.equal(preparing.headers.get('x-snacks-ready-in'), String(body.readyInSeconds));
  } finally {
    api.setCapacity(107, null);
  }
  api.setCapacity(107, { [variant]: { reason: 'failed' } });
  try {
    const failed = await raw(`${base}/6.m4s`);
    assert.equal(failed.status, 503);
    assert.equal(failed.headers.get('retry-after'), '2');
    assert.equal((await failed.json()).reason, undefined, 'a failed production names no reason');
  } finally {
    api.setCapacity(107, null);
  }
  api.setCapacity(107, { producers: { [variant]: 'node-1a2b3c4d' } });
  try {
    const initN = await raw(`${base}/init/4.mp4`);
    assert.equal(initN.status, 200);
    assert.equal(initN.headers.get('content-type'), 'video/mp4');
    assert.equal(initN.headers.get('x-snacks-producer'), 'node-1a2b3c4d', 'segment n\'s producer');
    assert.equal((await raw(`${base}/init.mp4`)).headers.get('x-snacks-producer'), null, 'init.mp4 names none');
    assert.equal((await raw(`${base}/init/999.mp4`)).status, 404, 'past the last segment');
  } finally {
    api.setCapacity(107, null);
  }
  void session;
});

test('ASS as the server serves it: labels by language with the clash suffix (the last of a clash keeps the bare label), `styled` absent until the script was extracted, the extraction refused for now as 503 Retry-After 10', { skip }, async () => {
  const first = await create(172, { startPositionSeconds: 0 });
  assert.deepEqual(first.body.subtitleTracks.map((track) => [track.id, track.label, 'styled' in track, track.codec]), [
    ['ass1', 'English · ASS', false, 'ass'], ['ass2', 'English · ASS', false, 'ass'], ['ass3', 'English', false, 'ass'],
  ]);
  api.failAss(1);
  const refused = await raw(first.body.subtitleTracks[0].assUrl);
  assert.equal(refused.status, 503);
  assert.equal(refused.headers.get('retry-after'), '10');
  assert.deepEqual(await refused.json(), { error: 'capacity', message: 'The subtitles could not be extracted right now.', retryAfterSeconds: 10 });
  const script = await raw(first.body.subtitleTracks[0].assUrl);
  assert.equal(script.status, 200);
  assert.equal(script.headers.get('x-snacks-subtitle-styled'), 'true');
  const next = await create(172, { startPositionSeconds: 0 });
  assert.deepEqual(next.body.subtitleTracks.map((track) => [track.id, track.styled]), [['ass1', true], ['ass2', undefined], ['ass3', undefined]], 'extracted: styled from then on');
});

test('the writer on every entry of a session\'s write (the title and its ancestors) and absent on a write no session made; durationSeconds while in progress', { skip }, async () => {
  api.setContract({ writerEcho: true });
  try {
    const episode = await create(211, { startPositionSeconds: 30 });
    await call('POST', `playback/sessions/${episode.body.sessionId}/progress`, { positionSeconds: 45, state: 'playing' });
    const written = api.rows('event').filter((row) => row.name === 'userState.changed').at(-1).data.changed;
    assert.ok(written.length >= 2, 'the episode and its ancestors');
    assert.ok(written.every((entry) => entry.writer?.sessionId === episode.body.sessionId), JSON.stringify(written.map((entry) => entry.writer)));
    assert.equal(api.stateOf(211).durationSeconds, api.items.get(211).versions[0].durationSeconds, 'the played version\'s duration');
    api.writeState(211, { positionSeconds: 50 }, { session: false });
    const toggled = api.rows('event').filter((row) => row.name === 'userState.changed').at(-1).data.changed;
    assert.ok(toggled.every((entry) => !('writer' in entry)), 'no writer (absent, not null)');
  } finally {
    api.setContract({ writerEcho: false });
  }
});

test('under a maxBitrate cap an HDR10 source is transcoded to HDR rungs for a profile that lists hdr10 and takes 10-bit HEVC; tone-mapped SDR otherwise', { skip }, async () => {
  const hdrProfile = { ...PROFILE, hdr: ['hdr10'], mse: { videoCodecs: [{ codec: 'h264', maxLevel: 52 }, { codec: 'hevc', maxLevel: 153, maxBitDepth: 10 }], audioCodecs: ['aac'] } };
  const hdr = await create(190, { startPositionSeconds: 0, maxBitrate: 2_000_000, profile: hdrProfile });
  assert.equal(hdr.status, 200);
  assert.deepEqual(hdr.body.variants.map(({ label, codec, hdr: range }) => ({ label, codec, hdr: range })), [{ label: '480p HDR10', codec: 'hevc', hdr: 'hdr10' }]);
  const sdr = await create(190, { startPositionSeconds: 0, maxBitrate: 2_000_000 });
  assert.deepEqual(sdr.body.variants.map(({ codec, hdr: range }) => ({ codec, hdr: range })), [{ codec: 'h264', hdr: null }], 'no hdr10 in the profile: SDR');
});

// ---- More of the fake's fidelity: the need-now bound, the token budget and the renewal rule (the first report against
// the start position, PATCH / DELETE positions, live sessions only) ----

test('a segment the session needs now is answered within the 6 s bound (NeedNowHoldBound) — never held the buffer-ahead 20 s', { skip, timeout: 30_000 }, async () => {
  const { base } = await hlsBase(107);
  const variant = /video\/([^/]+)\//.exec(base)[1];
  api.setCapacity(107, { [variant]: { reason: 'busy' } }); // nothing produces it: held to the bound, then `busy`
  try {
    const started = Date.now();
    const answer = await fetch(`${api.url}${base}/0.m4s`, { headers: { Authorization: `Bearer ${token}` }, signal: AbortSignal.timeout(9000) })
      .catch((error) => ({ status: `no answer within 9 s (${error.name})` }));
    const took = Date.now() - started;
    assert.equal(answer.status, 503, 'answered — 503 busy at the bound');
    assert.ok(took >= api.NEED_NOW_HOLD_MS - 300 && took < api.NEED_NOW_HOLD_MS + 2500, `at the 6 s bound (${took} ms)`);
    assert.equal(api.NEED_NOW_HOLD_MS, 6000);
  } finally {
    api.setCapacity(107, null);
  }
});

/** A fake server of its own (no media): the kid's PIN-verified token on a device, and its renewal over HTTP. */
async function renewalServer() {
  const up = createFakeUpstream();
  await up.start();
  // A bearer valid past the window's edge; no token budget here (its own case below): the rule alone is under test.
  Object.assign(up.options, { pinRenewal: true, liveSession: () => true, renewWhilePlaying: true, accessTtlMs: 15 * 60_000, tokenBudget: false });
  const post = (path, body, bearer) => fetch(`${up.url}/api/media/v1/${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json', ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}) }, body: JSON.stringify(body) });
  const login = await post('auth/login', { username: 'family', password: 'family-password', deviceName: 'stub test', platform: 'darwin' }).then((r) => r.json());
  const kid = await post('auth/token', { refreshToken: login.refreshToken, profileId: 11, pin: '1234' }).then((r) => r.json());
  const send = (method, path, body) => fetch(`${up.url}/api/media/v1/${path}`, { method, headers: { Authorization: `Bearer ${kid.accessToken}`, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined });
  return {
    up,
    device: login.refreshToken, // this device (the renewal record's key: the bearer's device)
    report: (id, state, positionSeconds) => send('POST', `playback/sessions/${id}/progress`, { state, positionSeconds }),
    patch: (id, positionSeconds) => send('PATCH', `playback/sessions/${id}`, { positionSeconds }),
    remove: (id, positionSeconds) => send('DELETE', `playback/sessions/${id}${positionSeconds === undefined ? '' : `?positionSeconds=${positionSeconds}`}`),
    renew: () => post('auth/token', { refreshToken: login.refreshToken, profileId: 11, renew: true }, kid.accessToken).then((r) => r.status),
  };
}

test('the fake\'s renewal rule is the server\'s (renewal while playing): an advancing `playing` report — > 0.5 s past the position the session last recorded: its start before any report, its previous report of any state, a PATCH\'s or DELETE\'s position — of a LIVE session within the 10-minute window; a paused or buffering report never counts', async () => {
  const s = await renewalServer();
  try {
    // Before any report: the start position (a resume at 100).
    s.up.playback.opened('ps_resumesat1000', { userId: 11, startPosition: 100 });
    assert.equal((await s.report('ps_resumesat1000', 'playing', 100.3)).status, 200);
    assert.equal(await s.renew(), 403, '0.3 s past the start: no advance');
    assert.equal((await s.report('ps_resumesat1000', 'playing', 101)).status, 200);
    assert.equal(await s.renew(), 200, '0.7 s past its previous report: renewed');
    assert.equal((await s.remove('ps_resumesat1000', 101.2)).status, 204);
    assert.equal(await s.renew(), 403, 'its session ended (DELETE): its advance counts no more');

    // The first report alone, against the start (no earlier report needed).
    s.up.playback.opened('ps_firstreport01', { userId: 11, startPosition: 50 });
    assert.equal((await s.report('ps_firstreport01', 'playing', 51)).status, 200);
    assert.equal(await s.renew(), 200, 'the first report, 1 s past the start: renewed');
    s.up.playback.ended('ps_firstreport01'); // its lease lapsed

    // Paused and buffering reports never count; a PATCH's position is a mark.
    s.up.playback.opened('ps_pausedandpat1', { userId: 11, startPosition: 0 });
    assert.equal((await s.report('ps_pausedandpat1', 'paused', 40)).status, 200);
    assert.equal(await s.renew(), 403, 'a paused report 40 s past the start is no advance');
    assert.equal((await s.report('ps_pausedandpat1', 'buffering', 60)).status, 200);
    assert.equal(await s.renew(), 403, 'nor a buffering one');
    assert.equal((await s.patch('ps_pausedandpat1', 300)).status, 200);
    assert.equal((await s.report('ps_pausedandpat1', 'playing', 300.3)).status, 200);
    assert.equal(await s.renew(), 403, '0.3 s past the PATCH\'s position: no advance');
    assert.equal((await s.report('ps_pausedandpat1', 'playing', 301)).status, 200);
    assert.equal(await s.renew(), 200, 'past it: renewed');

    // The window: 10 minutes on the server's clock from that report.
    const real = s.up.options.serverNow;
    s.up.options.serverNow = () => real() + 9 * 60_000;
    assert.equal(await s.renew(), 200, '9 minutes later: inside the window');
    s.up.options.serverNow = () => real() + 11 * 60_000;
    assert.equal(await s.renew(), 403, '11 minutes later: outside it');
    s.up.options.serverNow = real;
  } finally { await s.up.stop(); }
});

test('the renewal record is the device\'s own, as the server keeps it ("another device\'s sessions never count"): the kid playing on one device renews that device\'s token, never the same profile\'s token on another device; a session the fake did not see made belongs to the device that reports on it, never to any', async () => {
  const s = await renewalServer();
  try {
    const post = (path, body, bearer) => fetch(`${s.up.url}/api/media/v1/${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json', ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}) }, body: JSON.stringify(body) });
    const other = await post('auth/login', { username: 'family', password: 'family-password', deviceName: 'the other device', platform: 'darwin' }).then((r) => r.json());
    const otherKid = await post('auth/token', { refreshToken: other.refreshToken, profileId: 11, pin: '1234' }).then((r) => r.json());
    const renewOther = () => post('auth/token', { refreshToken: other.refreshToken, profileId: 11, renew: true }, otherKid.accessToken).then((r) => r.status);
    // The kid plays on this device (its session made with this device's token).
    s.up.playback.opened('ps_thisdevice001', { userId: 11, device: s.device, startPosition: 0 });
    assert.equal((await s.report('ps_thisdevice001', 'playing', 5)).status, 200);
    assert.equal(await s.renew(), 200, 'this device: playing, renewed');
    assert.equal(await renewOther(), 403, 'the other device plays nothing: its token is not renewed by this device\'s film');
    s.up.playback.ended('ps_thisdevice001');
    // A session the fake did not see made (a case\'s own create answer): no device known at its open — it is bound to the device
    // whose bearer reports on it (this one) and never renews another device's token (the server keys a session on the device
    // that made it; upstream.cjs `sessionOf`).
    s.up.playback.opened('ps_unknowndev001', { userId: 11, startPosition: 0 });
    assert.equal((await s.report('ps_unknowndev001', 'playing', 5)).status, 200);
    assert.equal(await renewOther(), 403, 'bound to the device that reported on it: never another device');
    assert.equal(await s.renew(), 200, 'the reporting device: renewed');
  } finally { await s.up.stop(); }
});

test('the device\'s token-request budget is on by default, as the server runs it: burst 10, then 429 too_many_attempts with Retry-After', async () => {
  const up = createFakeUpstream();
  await up.start();
  try {
    assert.equal(up.options.tokenBudget, true);
    const post = (path, body) => fetch(`${up.url}/api/media/v1/${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const login = await post('auth/login', { username: 'alice', password: 'alice-password', deviceName: 'stub test', platform: 'darwin' }).then((r) => r.json());
    const statuses = [];
    let last = null;
    for (let i = 0; i < 11; i += 1) {
      last = await post('auth/token', { refreshToken: login.refreshToken, profileId: 1 });
      statuses.push(last.status);
    }
    assert.deepEqual(statuses, [...Array(10).fill(200), 429]);
    assert.ok(Number(last.headers.get('retry-after')) >= 1, 'with Retry-After');
    assert.equal((await last.json()).error, 'too_many_attempts');
  } finally { await up.stop(); }
});

test('the media API fake feeds that rule from its own routes: a create\'s start position, a PATCH\'s position, a report, and the session\'s end (DELETE)', { skip }, async () => {
  const saved = { ...api.auth };
  Object.assign(api.auth, { pinRenewal: true, liveSession: () => true, renewWhilePlaying: true, accessTtlMs: 15 * 60_000, tokenBudget: false });
  const post = (path, body, bearer) => fetch(`${api.url}/api/media/v1/${path}`, { method: 'POST', headers: { 'Content-Type': 'application/json', ...(bearer ? { Authorization: `Bearer ${bearer}` } : {}) }, body: JSON.stringify(body) });
  try {
    const login = await post('auth/login', { username: 'family', password: 'family-password', deviceName: 'stub test', platform: 'darwin' }).then((r) => r.json());
    const kid = await post('auth/token', { refreshToken: login.refreshToken, profileId: 11, pin: '1234' }).then((r) => r.json());
    const as = (method, path, body) => fetch(`${api.url}/api/media/v1/${path}`, { method, headers: { Authorization: `Bearer ${kid.accessToken}`, ...(body ? { 'Content-Type': 'application/json' } : {}) }, body: body ? JSON.stringify(body) : undefined }).then(async (r) => ({ status: r.status, body: r.status === 204 ? null : await r.json() }));
    const renew = () => post('auth/token', { refreshToken: login.refreshToken, profileId: 11, renew: true }, kid.accessToken).then((r) => r.status);
    const made = await as('POST', 'playback/sessions', { itemId: 185, startPositionSeconds: 30, profile: PROFILE });
    assert.equal(made.status, 200);
    const id = made.body.sessionId;
    assert.equal(made.body.startPositionSeconds, 30);
    assert.equal((await as('POST', `playback/sessions/${id}/progress`, { state: 'playing', positionSeconds: 31 })).status, 200);
    assert.equal(await renew(), 200, 'its first report, 1 s past the create\'s start: renewed');
    // The create's own bearer named the device (upstream.deviceOf): the same kid on another device is not renewed by it.
    const other = await post('auth/login', { username: 'family', password: 'family-password', deviceName: 'the other device', platform: 'darwin' }).then((r) => r.json());
    const otherKid = await post('auth/token', { refreshToken: other.refreshToken, profileId: 11, pin: '1234' }).then((r) => r.json());
    assert.equal(await post('auth/token', { refreshToken: other.refreshToken, profileId: 11, renew: true }, otherKid.accessToken).then((r) => r.status), 403, 'another device: never this device\'s film');
    assert.equal((await as('PATCH', `playback/sessions/${id}`, { positionSeconds: 70 })).status, 200);
    api.auth.serverNow = () => Date.now() + 11 * 60_000; // the earlier advance is out of the window now
    assert.equal((await as('POST', `playback/sessions/${id}/progress`, { state: 'playing', positionSeconds: 70.3 })).status, 200);
    assert.equal(await renew(), 403, '0.3 s past the PATCH\'s position: no advance');
    assert.equal((await as('POST', `playback/sessions/${id}/progress`, { state: 'playing', positionSeconds: 71 })).status, 200);
    assert.equal(await renew(), 200);
    assert.equal((await as('DELETE', `playback/sessions/${id}?positionSeconds=72`)).status, 204);
    assert.equal(await renew(), 403, 'the session ended: its advance counts no more');
  } finally {
    Object.assign(api.auth, saved);
  }
});

test('the fake: a master held for its Original\'s init names that init\'s answer — `preparing` with readyInSeconds, X-Snacks-Ready-In and Retry-After = the estimate − 2 s, or `no_encoder` / `busy` with Retry-After 2; GET /server says features.accessEndReason when asked', { skip, timeout: 30_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // a Direct Stream: its ladder has the Original
  try {
    const made = await create(195, { startPositionSeconds: 0 });
    assert.equal(made.body.method, 'directStream');
    const master = () => fetch(`${api.url}${made.body.playbackUrl}`, { headers: { Authorization: `Bearer ${token}` } });
    api.masterBusy(195, { count: 1, holdMs: 0, reason: 'preparing', readyIn: 9 });
    let r = await master();
    assert.equal(r.status, 503);
    assert.deepEqual([r.headers.get('retry-after'), r.headers.get('x-snacks-ready-in')], ['7', '9']);
    assert.deepEqual(await r.json(), { error: 'capacity', message: 'This part of the video is being prepared. Keep this quality and try again shortly.', retryAfterSeconds: 7, reason: 'preparing', readyInSeconds: 9 });
    api.masterBusy(195, { count: 1, holdMs: 0, reason: 'preparing' });
    r = await master();
    assert.deepEqual([r.headers.get('retry-after'), r.headers.get('x-snacks-ready-in'), (await r.json()).readyInSeconds], ['5', null, undefined], 'no estimate: Retry-After 5, nothing else');
    api.masterBusy(195, { count: 1, holdMs: 0, reason: 'no_encoder' });
    r = await master();
    assert.deepEqual([r.status, r.headers.get('retry-after'), (await r.json()).reason], [503, '2', 'no_encoder']);
    api.masterBusy(195, { count: 1, holdMs: 0 });
    r = await master();
    assert.deepEqual([r.headers.get('retry-after'), (await r.json()).reason], ['2', 'busy'], 'no reason scripted: busy');
    assert.equal((await master()).status, 200, 'then served');
  } finally {
    api.masterBusy(195, { count: 0 });
    api.setPreferences({ audioLanguage: null });
  }
  const features = async () => (await fetch(`${api.url}/api/media/v1/server`).then((r) => r.json())).features;
  api.setContract({ accessEndReason: false });
  assert.equal('accessEndReason' in await features(), false, 'a server without `features.accessEndReason`: no member (never false)');
  api.setContract({ accessEndReason: true });
  try {
    assert.equal((await features()).accessEndReason, true);
  } finally {
    api.setContract(api.NEW_SERVER);
  }
});

test('the fake: every create answer of the service names the server\'s own time, `Server-Timing: create;dur=<ms>` with one decimal — a refused create too; nothing else carries it', { skip }, async () => {
  const made = await create(185, { startPositionSeconds: 0 });
  assert.equal(made.status, 200);
  assert.match(made.headers.get('server-timing') ?? '', /^create;dur=\d+\.\d$/);
  api.failNext('create', 503, { error: 'capacity', message: 'Busy.', retryAfterSeconds: 2 });
  const refused = await create(185, { startPositionSeconds: 0 });
  assert.equal(refused.status, 503);
  assert.match(refused.headers.get('server-timing') ?? '', /^create;dur=\d+\.\d$/, 'the service\'s refusal: the header too');
  const master = await fetch(`${api.url}${made.body.playbackUrl}`, { headers: { Authorization: `Bearer ${token}` } });
  await master.arrayBuffer();
  assert.equal(master.headers.get('server-timing'), null, 'a master: none (the server names only the create\'s time)');
});

test('the fake: `session.ended` {access | revoked} and that session\'s 410 say `tokenRevoked` — an access change (the tokens deleted, then auth.revoked {profile}) true; the save-refused `access` end (tokens kept, no auth.revoked) and another device\'s stop (DELETE /me/sessions) false; absent for other reasons and on an older server (never null)', { skip }, async () => {
  const ended = (sessionId) => api.rows('event').filter((row) => row.name === 'session.ended' && row.data.sessionId === sessionId).map((row) => row.data);
  const revokedAfter = (since) => api.rows('event').slice(since).filter((row) => row.name === 'auth.revoked').map((row) => row.data);
  const relogin = async () => {
    const login = await fetch(`${api.url}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: 'alice', password: 'alice-password', deviceName: 'stub test', platform: 'darwin' }) }).then((r) => r.json());
    token = login.accessToken;
  };
  const progress = (sessionId) => call('POST', `playback/sessions/${sessionId}/progress`, { state: 'playing', positionSeconds: 12 });
  // A server whose 410 reports the END's `tokenRevoked` (no per-bearer answer, no `pinRequired`).
  api.setContract({ ...api.OLD_SERVER, accessReason: true, tokenRevoked: true });
  try {
    // The save-refused path: its token lives (the same bearer is still taken), nothing follows.
    let made = await create(185, { startPositionSeconds: 0 });
    let since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'access', { tokenRevoked: false });
    assert.deepEqual(ended(made.body.sessionId), [{ sessionId: made.body.sessionId, reason: 'access', tokenRevoked: false }]);
    let gone = await progress(made.body.sessionId);
    assert.deepEqual([gone.status, gone.body.reason, gone.body.tokenRevoked], [410, 'access', false], 'its 410 says the same');
    assert.deepEqual(revokedAfter(since), [], 'no auth.revoked');
    assert.equal((await call('GET', 'me')).status, 200, 'the token still works');
    // Another device's stop.
    made = await create(185, { startPositionSeconds: 0 });
    assert.equal((await call('DELETE', `me/sessions/${made.body.sessionId}`)).status, 204);
    assert.deepEqual(ended(made.body.sessionId), [{ sessionId: made.body.sessionId, reason: 'revoked', tokenRevoked: false }]);
    gone = await progress(made.body.sessionId);
    assert.deepEqual([gone.status, gone.body.reason, gone.body.tokenRevoked], [410, 'revoked', false]);
    // An expired lease: no member.
    made = await create(185, { startPositionSeconds: 0 });
    api.endSession(made.body.sessionId, 'expired');
    assert.deepEqual(ended(made.body.sessionId), [{ sessionId: made.body.sessionId, reason: 'expired' }]);
    gone = await progress(made.body.sessionId);
    assert.equal('tokenRevoked' in gone.body, false, 'expired: absent');
    // An access change: true, then the tokens are gone and auth.revoked {profile} follows (in that order).
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'access');
    const order = api.rows('event').slice(since).map((row) => [row.name, row.data]);
    assert.deepEqual(order, [['session.ended', { sessionId: made.body.sessionId, reason: 'access', tokenRevoked: true }], ['auth.revoked', { reason: 'profile' }]]);
    assert.equal((await call('GET', 'me')).status, 401, 'the token is dead');
    await relogin();
    gone = await progress(made.body.sessionId);
    assert.deepEqual([gone.status, gone.body.reason, gone.body.tokenRevoked], [410, 'access', true]);
    // An older server: no member anywhere.
    api.setContract({ tokenRevoked: false });
    made = await create(185, { startPositionSeconds: 0 });
    api.endSession(made.body.sessionId, 'access');
    await relogin();
    assert.deepEqual(ended(made.body.sessionId), [{ sessionId: made.body.sessionId, reason: 'access' }]);
    gone = await progress(made.body.sessionId);
    assert.equal('tokenRevoked' in gone.body, false, 'an older server: absent');
  } finally {
    api.setContract(api.NEW_SERVER);
    await relogin();
  }
});

// ---- The fake as the current server: `features.pinRenewal`, per-bearer `tokenRevoked`, `pinRequired` ----

test('the fake: GET /server names its renewal rule (`features.pinRenewal`, every member, from what it renews by) and an older server sends none; the renewal needs a live session of the device (always), and with `requiresPlaying` the LATEST report not paused — off, a paused film renews; `capToRuntime` caps it at the title\'s end plus the slack', { skip }, async () => {
  const features = async () => (await fetch(`${api.url}/api/media/v1/server`).then((r) => r.json())).features;
  assert.deepEqual((await features()).pinRenewal, { requiresPlaying: true, playingWindowMinutes: 10, advanceSeconds: 0.5, renewedLifetimeMinutes: 30, horizonHours: 24, minimumExtensionSeconds: 60, capToRuntime: false, runtimeSlackMinutes: 30 }, 'the default rule');
  api.auth.playingWindowMs = 2 * 60_000;
  try {
    assert.equal((await features()).pinRenewal.playingWindowMinutes, 2, 'a changed setting shows on the next GET');
  } finally { api.auth.playingWindowMs = 10 * 60_000; }
  api.setContract({ pinRenewal: false });
  try {
    assert.equal('pinRenewal' in await features(), false, 'an older server: no member');
  } finally { api.setContract(api.NEW_SERVER); }

  const s = await renewalServer();
  try {
    s.up.options.liveSession = null; // the record decides "a live session of the device"
    s.up.options.advertiseRule = true;
    assert.equal(await s.renew(), 403, 'no live session of this device: refused');
    s.up.playback.opened('ps_latestpaused1', { userId: 11, device: s.device, startPosition: 0 });
    assert.equal((await s.report('ps_latestpaused1', 'playing', 5)).status, 200);
    assert.equal(await s.renew(), 200, 'playing: renewed');
    assert.equal((await s.report('ps_latestpaused1', 'paused', 5.2)).status, 200);
    assert.equal(await s.renew(), 403, 'the latest report says paused: refused, though an advancing one is inside the window');
    s.up.options.renewWhilePlaying = false; // requiresPlaying off (the admin's switch)
    assert.equal((await fetch(`${s.up.url}/api/media/v1/server`).then((r) => r.json())).features.pinRenewal.requiresPlaying, false);
    assert.equal(await s.renew(), 200, 'requiresPlaying off: a paused live session renews');
    s.up.playback.ended('ps_latestpaused1');
    assert.equal(await s.renew(), 403, 'still a live session needed');
    s.up.playback.opened('ps_unboundsess1', { userId: 11, startPosition: 0 }); // made by no known device, never reported on
    assert.equal(await s.renew(), 403, 'a session of no known device is never this device\'s live session');
    s.up.playback.ended('ps_unboundsess1');
    s.up.options.renewWhilePlaying = true;
    // capToRuntime: the title ends 90 s from now (watched straight through), slack 0 → at most 90 s: under the bearer's
    // remaining time plus the minimum gain → refused; with 30 min of slack → granted, ending at that cap.
    s.up.options.capToRuntime = true;
    s.up.options.runtimeSlackMs = 0;
    s.up.playback.opened('ps_capped0000001', { userId: 11, device: s.device, startPosition: 0, endsAt: s.up.options.serverNow() + 90_000 });
    assert.equal((await s.report('ps_capped0000001', 'playing', 1)).status, 200);
    assert.equal(await s.renew(), 403, 'capped below the minimum gain: refused');
    s.up.options.runtimeSlackMs = 30 * 60_000;
    const before = s.up.counters.renewals;
    assert.equal(await s.renew(), 200, 'with the slack: granted');
    assert.equal(s.up.counters.renewals, before + 1);
  } finally { await s.up.stop(); }
});

test('the fake: an access change ends the session with `tokenRevoked: true` and `pinRequired`, then the tokens go and auth.revoked follows; a 410 says `tokenRevoked` of the token the REQUEST carries — true for one in flight with the dead token (and `pinRequired` beside it), false for a token minted after; a `revoked` end that revoked the token (password change, sign out everywhere) does the same; setPin sets a PIN as the admin does (hasPin, every live session ended `access` with `pinRequired: true`, the tokens, auth.revoked)', { skip }, async () => {
  const events = (since) => api.rows('event').slice(since).map((row) => [row.name, row.data]);
  const relogin = async () => {
    const login = await fetch(`${api.url}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: 'alice', password: 'alice-password', deviceName: 'stub test', platform: 'darwin' }) }).then((r) => r.json());
    token = login.accessToken;
  };
  try {
    // A report in flight (held after the auth gate) when the access change ends its session: its 410 names the dead token.
    let made = await create(185, { startPositionSeconds: 0 });
    let since = api.rows('event').length;
    api.holdProgress(60_000);
    const inFlight = call('POST', `playback/sessions/${made.body.sessionId}/progress`, { state: 'playing', positionSeconds: 12 });
    await new Promise((resolve) => setTimeout(resolve, 200));
    api.endSession(made.body.sessionId, 'access', { pinRequired: false });
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'access', tokenRevoked: true, pinRequired: false }], ['auth.revoked', { reason: 'profile' }]]);
    api.releaseProgress();
    let gone = await inFlight;
    assert.deepEqual([gone.status, gone.body.reason, gone.body.tokenRevoked, gone.body.pinRequired], [410, 'access', true, false], 'the dead bearer: true, with pinRequired');
    assert.equal((await call('GET', 'me')).status, 401, 'a new request with the dead token never reaches the session: 401');
    await relogin();
    gone = await call('POST', `playback/sessions/${made.body.sessionId}/progress`, { state: 'playing', positionSeconds: 12 });
    assert.deepEqual([gone.status, gone.body.tokenRevoked, 'pinRequired' in gone.body], [410, false, false], 'a token minted after: false, no pinRequired');
    // `revoked` with tokenRevoked: true (a credential change of the profile): the tokens go, auth.revoked follows.
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'revoked', { tokenRevoked: true, pinRequired: false });
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'revoked', tokenRevoked: true, pinRequired: false }], ['auth.revoked', { reason: 'profile' }]]);
    assert.equal((await call('GET', 'me')).status, 401, 'the token is dead');
    await relogin();
    // Sign out everywhere: the device's sign-in ends too (auth.revoked {device}).
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'revoked', { tokenRevoked: true, scope: 'device' });
    assert.deepEqual(events(since).map(([name, data]) => [name, data.reason]), [['session.ended', 'revoked'], ['auth.revoked', 'device']]);
    await relogin();
    // Another device's stop keeps the token (false) and sends nothing more.
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    assert.equal((await call('DELETE', `me/sessions/${made.body.sessionId}`)).status, 204);
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'revoked', tokenRevoked: false }]]);
    // setPin: a PIN set on the playing profile.
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.setPin(1, '4321');
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'access', tokenRevoked: true, pinRequired: true }], ['auth.revoked', { reason: 'profile' }]]);
    const login = await fetch(`${api.url}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username: 'alice', password: 'alice-password', deviceName: 'stub test', platform: 'darwin' }) }).then((r) => r.json());
    assert.equal(login.user.hasPin, true, 'the profile says it has a PIN now');
    assert.equal(login.accessToken, null, 'and no token without it');
    const silent = await fetch(`${api.url}/api/media/v1/auth/token`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ refreshToken: login.refreshToken, profileId: 1 }) });
    assert.deepEqual([silent.status, (await silent.json()).error], [403, 'pin_required']);
    // On a server without `pinRequired`: none anywhere.
    api.setPin(1, null);
    await relogin();
    api.setContract({ pinRequired: false });
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'access', { pinRequired: true });
    assert.deepEqual(events(since)[0], ['session.ended', { sessionId: made.body.sessionId, reason: 'access', tokenRevoked: true }]);
  } finally {
    api.releaseProgress();
    api.setPin(1, null);
    api.setContract(api.NEW_SERVER);
    await relogin();
  }
});

test('the fake: `signedOut` rides beside `tokenRevoked: true` on `session.ended` and the 410, never with `pinRequired`; "device" revokes the device (auth.revoked {device}, every mint 401), "profile" takes the profile off it (auth.revoked {profile}, its mint 403 forbidden, the device signed in); GET /server says `accessEndSignedOut: true`; NO_SIGNED_OUT_SERVER (a server without `signedOut`) sends `pinRequired` beside a device sign-out and no flag; failNext(\'token\') scripts the next mint', { skip }, async () => {
  const events = (since) => api.rows('event').slice(since).map((row) => [row.name, row.data]);
  const login = (username = 'alice', password = 'alice-password') => fetch(`${api.url}/api/media/v1/auth/login`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ username, password, deviceName: 'stub test', platform: 'darwin' }) }).then((r) => r.json());
  const mint = (body) => fetch(`${api.url}/api/media/v1/auth/token`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
  const features = async () => (await fetch(`${api.url}/api/media/v1/server`).then((r) => r.json())).features;
  const relogin = async () => { token = (await login()).accessToken; };
  try {
    assert.equal((await features()).accessEndSignedOut, true, 'the current server says it');
    // "device": a held report's 410 says it too; no pinRequired beside it.
    const alice = await login();
    token = alice.accessToken;
    let made = await create(185, { startPositionSeconds: 0 });
    let since = api.rows('event').length;
    api.holdProgress(60_000);
    const inFlight = call('POST', `playback/sessions/${made.body.sessionId}/progress`, { state: 'playing', positionSeconds: 12 });
    await new Promise((resolve) => setTimeout(resolve, 200));
    api.endSession(made.body.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, signedOut: 'device' });
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'revoked', tokenRevoked: true, signedOut: 'device' }], ['auth.revoked', { reason: 'device' }]]);
    api.releaseProgress();
    const gone = await inFlight;
    assert.deepEqual([gone.status, gone.body.tokenRevoked, gone.body.signedOut, 'pinRequired' in gone.body], [410, true, 'device', false]);
    assert.equal((await mint({ refreshToken: alice.refreshToken, profileId: 1 })).status, 401, 'the device signed out: every mint 401');
    // "profile": the kid on the family's device, taken off it; the device stays signed in.
    const family = await login('family', 'family-password');
    const kid = await mint({ refreshToken: family.refreshToken, profileId: 11, pin: '1234' }).then((r) => r.json());
    token = kid.accessToken;
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'access', { tokenRevoked: true, signedOut: 'profile', userId: 11 });
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'access', tokenRevoked: true, signedOut: 'profile' }], ['auth.revoked', { reason: 'profile' }]]);
    const refused = await mint({ refreshToken: family.refreshToken, profileId: 11, pin: '1234' });
    assert.deepEqual([refused.status, (await refused.json()).error], [403, 'forbidden'], 'the profile off this device, with or without its PIN');
    assert.equal((await mint({ refreshToken: family.refreshToken, profileId: 10 })).status, 200, 'the device still signed in');
    // A server without `signedOut`: pinRequired beside a device sign-out, no signedOut, no flag.
    await relogin();
    api.setContract(api.NO_SIGNED_OUT_SERVER);
    assert.equal('accessEndSignedOut' in await features(), false, 'a server without `signedOut`: no flag');
    made = await create(185, { startPositionSeconds: 0 });
    since = api.rows('event').length;
    api.endSession(made.body.sessionId, 'revoked', { tokenRevoked: true, pinRequired: true, scope: 'device', signedOut: 'device' });
    assert.deepEqual(events(since), [['session.ended', { sessionId: made.body.sessionId, reason: 'revoked', tokenRevoked: true, pinRequired: true }], ['auth.revoked', { reason: 'device' }]]);
    // failNext('token'): the next mint answered as scripted (logged), the one after by the auth fake.
    api.setContract(api.NEW_SERVER);
    const again = await login();
    api.failNext('token', 503);
    assert.equal((await mint({ refreshToken: again.refreshToken, profileId: 1 })).status, 503);
    assert.equal((await mint({ refreshToken: again.refreshToken, profileId: 1 })).status, 200);
  } finally {
    api.releaseProgress();
    api.setContract(api.NEW_SERVER);
    await relogin();
  }
});
