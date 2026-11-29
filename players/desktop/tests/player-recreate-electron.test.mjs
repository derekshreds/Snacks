// The viewer's choices across a session being replaced, in real Electron against the in-process fake of
// the media API (tests/shell-fixtures/media-api.cjs: the server's PATCH and create rules, a lease renewed by progress, 410
// on an ended session, 404 for one a restarted server forgot, 404 not_found for a version it no longer has). What the
// fake saw is the evidence: creates, PATCHes, the sessions' tracks.
//   A PATCH that meets a 410 makes the replacement with the choices of that moment — the audio track that PATCH asked
//   for, the subtitles and quality on screen · nothing is ever PATCHed to a session being replaced — a change made then
//   goes into the replacement's create when that is still to leave (a lapse being checked with the server), else to the
//   replacement once it plays (a plain recreate, a version retry) · a recreate whose version is gone retries on the
//   title's default version instead of "This title isn't available anymore" · a numeric quality chosen as its PATCH meets
//   the 410 is the replacement's · the session is being replaced until its replacement plays: through the
//   version retry and a busy server's back-off, which is kept.
// Titles 122–125, 145 and 146 have a French track no device direct-plays (AC-3): choosing it on Direct Play is a PATCH,
// which the server answers with HLS. Title 160 is a 1080p file: its Direct Play session offers 720p and 480p as PATCH
// rows. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilPlaying, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

// Heartbeat 2 s and a 5 s lease (the reporter's floor; a lapse within a short case); the sweeper every 0.5 s.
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
const choices = (row) => ({ versionId: row.body.versionId, audioIndex: row.body.audioIndex, subtitleId: row.body.subtitleId, quality: row.body.quality });
/** Until the player plays a session other than `old` (its first frame, the element playing). */
const untilReplaced = (old, label = 'the replacement playing') => untilState(player, (s) => s.sessionId && s.sessionId !== old && s.firstFrame && s.elementPlaying, { timeout: 20_000, label });

function reset() {
  api.releaseProgress();
  api.dropEvents([]);
  api.delays.create = 0;
  api.delays.item = 0;
}

/** The Quality panel's rows as the viewer sees them ({ label, hint, checked }); closed again, and gone (its fade over). */
async function qualityPanel() {
  await app.page.evaluate(() => import('/js/player/player.js').then((m) => m.getPlayer().h.openQuality(document.querySelector('.player-bottom button[aria-label="Quality"]') ?? document.body)));
  const rows = await until(() => app.page.evaluate(() => {
    const options = [...document.querySelectorAll('.player-option')].filter((o) => !o.closest('[data-closing], [inert]'));
    return options.length ? options.map((o) => ({ label: o.querySelector('.player-option-label')?.textContent.trim() ?? '', hint: o.querySelector('.player-option-hint')?.textContent.trim() ?? null, checked: o.getAttribute('aria-checked') === 'true' })) : null;
  }), { timeout: 5000, label: 'the Quality panel' });
  await app.page.evaluate(() => import('/js/player/ui/popover.js').then((m) => m.closePlayerPopover()));
  await until(() => app.page.evaluate(() => !document.querySelector('.player-option')), { timeout: 3000, label: 'the Quality panel gone' });
  return rows;
}

test('a PATCH that meets a 410 makes the replacement with the choices of that moment: the audio track it asked for, the subtitles and quality on screen', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(122, 20);
    const a = await untilPlaying(player, 122, 20.3);
    assert.equal(a.method, 'directPlay');
    // French subtitles: text, switched by the player itself (no PATCH).
    await player.pickTrack('Subtitles', 'French');
    await until(async () => (await player.state()).subtitleLanguage === 'fre', { label: 'French subtitles' });
    // The session ends and its event is lost; the heartbeats reach nothing: only the PATCH can learn it.
    api.endSession(a.sessionId, 'expired', { silent: true });
    api.holdProgress(10_000);
    const asked = Date.now();
    await player.pickTrack('Audio', 'French'); // AC-3: not in Direct Play's playlist — the server is asked (PATCH)
    const patch = await until(() => api.rows('patch', a.sessionId).find((row) => row.at >= asked), { timeout: 5000, label: 'the audio PATCH' });
    assert.equal(patch.body.audioIndex, 2, JSON.stringify(patch.body));
    assert.equal(patch.status, 410, 'it met the ended session');
    const create = await until(() => creates(122, patch.at)[0], { timeout: 6000, label: 'the replacement after the 410' });
    assert.ok(create.at - patch.at < 2500, `made by the PATCH's 410 (${create.at - patch.at} ms after it; a held heartbeat is answered ≥ 8 s after)`);
    assert.deepEqual(choices(create), { versionId: 1221, audioIndex: 2, subtitleId: 'fr1', quality: 'auto' }, 'the choices of that moment, the French track the PATCH asked for included');
    const b = await untilReplaced(a.sessionId);
    assert.equal(b.audioIndex, 2);
    assert.equal(b.audioLanguage, 'fre', 'the replacement plays the French track');
    assert.equal(b.subtitleLanguage, 'fre');
    assert.equal(b.method, 'directStream', 'the server streams the AC-3 choice through HLS');
    assert.equal(b.message, null, 'no card');
  } finally {
    reset();
    await player.close();
  }
});

test('a numeric quality chosen as its PATCH meets a 410 makes the replacement at that quality: the create asks for 720, the replacement locks its 720p rung and the panel says so', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(160, 20);
    const a = await untilPlaying(player, 160, 20.3);
    assert.equal(a.method, 'directPlay');
    const offered = await qualityPanel();
    assert.ok(offered.some((row) => row.label === '720p' && row.hint === 'Transcoded'), `720p is a row the server makes (the precondition: ${JSON.stringify(offered)})`);
    // The session ends and its event is lost; the heartbeats reach nothing: only the PATCH can learn it.
    api.endSession(a.sessionId, 'expired', { silent: true });
    api.holdProgress(10_000);
    const asked = Date.now();
    await player.pickQuality('720p');
    const patch = await until(() => api.rows('patch', a.sessionId).find((row) => row.at >= asked), { timeout: 5000, label: 'the quality PATCH' });
    assert.deepEqual([patch.body.quality, patch.status], ['720', 410], `it asked for 720 and met the ended session (${JSON.stringify(patch.body)})`);
    const create = await until(() => creates(160, patch.at)[0], { timeout: 6000, label: 'the replacement after the 410' });
    assert.ok(create.at - patch.at < 2500, `made by the PATCH's 410 (${create.at - patch.at} ms after it; a held heartbeat is answered ≥ 8 s after)`);
    assert.equal(create.body.quality, '720', `the quality the viewer chose at that moment (${JSON.stringify(choices(create))})`);
    const b = await untilReplaced(a.sessionId);
    assert.equal(b.method, 'transcode', 'the server makes it');
    const rows = await qualityPanel();
    assert.deepEqual(rows.filter((row) => row.checked).map((row) => row.label), ['720p'], `the panel shows 720p (${JSON.stringify(rows)})`);
    assert.equal(b.message, null, 'no card');
  } finally {
    reset();
    await player.close();
  }
});

test('a session is being replaced until its replacement plays: a track chosen while the version retry is on its way, or during a busy server\'s back-off, is asked of the replacement — nothing to the old session, no second replacement, the back-off kept', { skip, timeout: 90_000 }, async () => {
  try {
    // The version retry: the file was replaced under a new version id and the server restarted; each create takes 2 s.
    await player.play(145, 20);
    const a = await untilPlaying(player, 145, 20.3);
    api.replaceVersion(145, 1451, 1459);
    api.delays.create = 2000;
    const restarted = Date.now();
    api.restart();
    const first = await until(() => creates(145, restarted)[0], { timeout: 8000, label: 'the replacement\'s create' });
    const retry = await until(() => creates(145, restarted)[1], { timeout: 8000, label: 'the retry on the default version' });
    assert.deepEqual([first.body.versionId, first.status, retry.body.versionId], [1451, 404, null], 'the old version gone, then the default version asked (the precondition)');
    // (The retry is on its way — its request is at the server, its answer 2 s off: the state the choice is made in.)
    await player.pickTrack('Audio', 'French');
    assert.equal(retry.status, undefined, 'chosen while the retry was on its way (the precondition)');
    const b = await untilReplaced(a.sessionId);
    assert.deepEqual(api.rows('patch', a.sessionId).map((row) => ({ body: row.body, status: row.status })), [], 'nothing PATCHed to the session being replaced');
    const patch = await until(() => api.rows('patch', b.sessionId)[0], { timeout: 6000, label: 'the change asked of the replacement' });
    assert.equal(patch.body.audioIndex, 2, JSON.stringify(patch.body));
    await untilState(player, (s) => s.sessionId === b.sessionId && s.audioLanguage === 'fre', { timeout: 15_000, label: 'French on the new version' });
    assert.deepEqual(creates(145, restarted).map((row) => [row.body.versionId, row.status]), [[1451, 404], [null, 200]], 'one replacement: its create and the retry');
    assert.equal(b.versionId, 1459);
    api.delays.create = 0;
    await player.close();

    // A busy server: the replacement's create is refused (503 capacity, Retry-After 3 s); the viewer chooses French 0.8 s
    // into the back-off.
    await player.play(146, 20);
    const c = await untilPlaying(player, 146, 20.3);
    api.failNext('create', 503, { error: 'capacity', message: 'Busy.', retryAfterSeconds: 3 });
    const restarted2 = Date.now();
    api.restart();
    const busy = await until(() => creates(146, restarted2).find((row) => row.status === 503), { timeout: 8000, label: 'the 503' });
    // Into the back-off: its countdown on screen (3 s, Retry-After) — the choice is made during it.
    await untilState(player, (s) => /Trying again in \d+ s/.test(s.loadingText?.text ?? ''), { timeout: 3000, interval: 50, label: 'the back-off\'s countdown' });
    assert.equal(creates(146, restarted2).length, 1, 'backing off (the precondition)');
    await player.pickTrack('Audio', 'French');
    const d = await untilReplaced(c.sessionId);
    assert.deepEqual(api.rows('patch', c.sessionId).map((row) => ({ body: row.body, status: row.status })), [], 'nothing PATCHed to the session being replaced');
    const made = creates(146, restarted2);
    assert.deepEqual(made.map((row) => row.status), [503, 200], 'one replacement after the back-off');
    assert.ok(made[1].at - busy.at >= 2950, `the server's back-off kept: the next create ${made[1].at - busy.at} ms after the 503 (Retry-After 3 s)`);
    const patch2 = await until(() => api.rows('patch', d.sessionId)[0], { timeout: 6000, label: 'the change asked of the replacement' });
    assert.equal(patch2.body.audioIndex, 2, JSON.stringify(patch2.body));
    await untilState(player, (s) => s.sessionId === d.sessionId && s.audioLanguage === 'fre', { timeout: 15_000, label: 'French on the replacement' });
  } finally {
    reset();
    await player.close();
  }
});

test('nothing is PATCHed to a session a plain recreate is replacing: a track chosen while the replacement is being made is asked of the replacement once it plays', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(123, 20);
    const a = await untilPlaying(player, 123, 20.3);
    // The server restarted and forgot the session: the next report's 404 recreates it at the playhead, without asking
    // (no lapse to check). Its create takes 4 s.
    api.delays.create = 4000;
    const restarted = Date.now();
    api.restart();
    const recreate = await until(() => creates(123, restarted)[0], { timeout: 8000, label: 'the replacement\'s create on its way' });
    assert.equal(recreate.body.audioIndex, 1, 'it left with the track playing then');
    await player.pickTrack('Audio', 'French');
    await sleep(800);
    assert.deepEqual(api.rows('patch', a.sessionId).map((row) => row.body), [], 'no PATCH of the session being replaced');
    const b = await untilReplaced(a.sessionId);
    const patch = await until(() => api.rows('patch', b.sessionId)[0], { timeout: 6000, label: 'the change asked of the replacement' });
    assert.equal(patch.body.audioIndex, 2, JSON.stringify(patch.body));
    await untilState(player, (s) => s.sessionId === b.sessionId && s.audioIndex === 2 && s.audioLanguage === 'fre', { timeout: 15_000, label: 'French on the replacement' });
    assert.equal(api.session(b.sessionId).audioIndex, 2, 'the server plays the French track for it');
    assert.deepEqual(api.rows('patch', a.sessionId), [], 'still nothing to the old session');
  } finally {
    reset();
    await player.close();
  }
});

test('a track chosen while a lapse is being checked with the server goes into the replacement\'s create, and nothing is PATCHed', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(124, 20);
    const a = await untilPlaying(player, 124, 20.3);
    // The session ends and its event is lost: the next heartbeat's 410 sends the player to read the title's state (slow
    // here: 2 s) before it makes the replacement.
    api.dropEvents(['session.ended']);
    api.delays.item = 2000;
    const ended = Date.now();
    api.endSession(a.sessionId, 'expired', { silent: true });
    const read = await until(() => api.rows('item').find((row) => row.itemId === 124 && row.at >= ended), { timeout: 8000, label: 'the lapse checked with the server' });
    assert.deepEqual(creates(124, ended), [], 'the replacement waits for that answer');
    await player.pickTrack('Audio', 'French');
    await sleep(300);
    assert.deepEqual(api.rows('patch', a.sessionId).map((row) => row.body), [], 'no PATCH of the session being replaced');
    const create = await until(() => creates(124, read.at)[0], { timeout: 8000, label: 'the replacement' });
    assert.equal(create.body.audioIndex, 2, `the change is in the create (${JSON.stringify(choices(create))})`);
    const b = await untilReplaced(a.sessionId);
    assert.equal(b.audioLanguage, 'fre');
    await sleep(500);
    assert.deepEqual(api.rows('patch').filter((row) => row.at >= ended).map((row) => row.body), [], 'nothing to ask afterwards');
  } finally {
    reset();
    await player.close();
  }
});

test('a recreate whose version is gone (404 not_found) retries on the title\'s default version; a track chosen meanwhile is asked of the new session, never the old', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(125, 20);
    const a = await untilPlaying(player, 125, 20.3);
    assert.equal(a.versionId, 1251);
    // The title's file was replaced under a new version id, and the server restarted: the replacement names the old
    // version, which the server no longer has. Each create takes 1.5 s.
    api.replaceVersion(125, 1251, 1259);
    api.delays.create = 1500;
    const restarted = Date.now();
    api.restart();
    const first = await until(() => creates(125, restarted)[0], { timeout: 8000, label: 'the replacement\'s create' });
    assert.equal(first.body.versionId, 1251, 'it asks for the version it played');
    await player.pickTrack('Audio', 'French');
    const retry = await until(() => creates(125, restarted)[1], { timeout: 8000, label: 'the retry on the default version' });
    assert.equal(first.status, 404, 'the old version is gone');
    assert.equal(retry.body.versionId, null, 'the retry lets the server pick');
    const b = await untilReplaced(a.sessionId);
    assert.equal(b.versionId, 1259, 'playing the new version');
    assert.equal(b.message, null, 'no "isn\'t available anymore" card');
    const patch = await until(() => api.rows('patch', b.sessionId)[0], { timeout: 6000, label: 'the change asked of the new session' });
    assert.equal(patch.body.audioIndex, 2);
    assert.deepEqual(api.rows('patch', a.sessionId), [], 'nothing to the old session');
    await untilState(player, (s) => s.sessionId === b.sessionId && s.audioLanguage === 'fre', { timeout: 15_000, label: 'French on the new version' });
  } finally {
    reset();
    await player.close();
  }
});
