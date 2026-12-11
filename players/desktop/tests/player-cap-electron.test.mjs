// The slow-link cap's answers, in real Electron against the in-process fake of the media API
// (tests/shell-fixtures/media-api.cjs: Direct Play files over a scripted link; a PATCH { maxBitrate } decided again the
// way the server does — a cap at or above the copied video plus its audio is a Direct Stream, below it a transcode).
//   A cap the server refuses (an error answer) is not asked again for this title, though the stall goes on · a cap between
//   the file's copy rate and its bitrate is a Direct Stream under the same session, which the player adopts from the
//   position · busy answers (503 capacity) while the picture still plays from its buffer bring no card, however long they
//   go on (the busy card's guard; its timing and the waits it excuses: tests/player-stall-electron.test.mjs). The cap's
//   value, timing and the transcode answer: the link cases at the end.
// Each case is its own title and its own link. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, untilPlaying, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { STALL_WAITS, STALL_WAIT_MS } = await import('../renderer/js/player/stall-model.js');

const api = createMediaApi();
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

const stalledBy = (tally) => tally.count >= STALL_WAITS || tally.ms >= STALL_WAIT_MS;

function fastLink() {
  api.setLink({ bps: null });
  api.setSeekShape(null);
  api.busySegments(false);
}

test('a cap the server refuses is not asked again for this title, though the stall goes on: one PATCH', { skip, timeout: 60_000 }, async () => {
  const link = 1_000_000;
  try {
    api.setLink({ bps: link, freeBytes: 400_000 });
    api.failNext('patch', 500, { error: 'internal', message: 'Something went wrong.' });
    await player.play(135, 0);
    const asked = await until(async () => { const s = await player.state(); return s.stall?.asked ? s : null; }, { timeout: 30_000, interval: 100, label: 'the cap asked' });
    const first = await until(() => api.rows('patch', asked.sessionId)[0], { timeout: 5000, label: 'the PATCH at the fake' });
    assert.equal(first.status, 500, 'refused');
    // The waits go on on the same slow link, a stall each second: the cap is still not asked again.
    await sleep(6000);
    const st = await player.state();
    assert.equal(api.rows('patch', asked.sessionId).length, 1, `one PATCH (${JSON.stringify(api.rows('patch', asked.sessionId).map((row) => row.status))})`);
    assert.equal(st.sessionId, asked.sessionId);
    assert.equal(st.method, 'directPlay', 'still the session it was');
    assert.ok(stalledBy(st.stall.tally) && st.stall.slow, `still a stall on a slow link (the precondition; ${JSON.stringify(st.stall)})`);
  } finally {
    await player.close();
    fastLink();
  }
});

test('a cap between the file\'s copy rate and its bitrate is a Direct Stream under the same session: the player adopts it and plays on from the position', { skip, timeout: 60_000 }, async (t) => {
  const link = 1_000_000;
  try {
    // A 2.3 Mb/s file whose copied video averages 0.5 Mb/s (its other tracks carry the rest).
    api.setLink({ bps: link, freeBytes: 400_000 });
    await player.play(121, 0);
    const asked = await until(async () => { const s = await player.state(); return s.stall?.asked ? s : null; }, { timeout: 30_000, interval: 100, label: 'the cap asked' });
    const patch = await until(() => api.rows('patch', asked.sessionId)[0], { timeout: 5000, label: 'the PATCH at the fake' });
    t.diagnostic(`cap ${patch.body.maxBitrate} b/s (${(patch.body.maxBitrate / link).toFixed(3)} × the link)`);
    assert.ok(patch.body.maxBitrate >= 0.6 * link && patch.body.maxBitrate <= 0.95 * link, `the cap is 0.6–0.95 × the link (${patch.body.maxBitrate})`);
    assert.equal(patch.answered, 'directStream', 'the server streams the copy under that cap');
    const switched = await until(async () => {
      const s = await player.state();
      return s.sessionId === asked.sessionId && s.method === 'directStream' && /\/master\.m3u8$/.test(s.playbackUrl ?? '') && s.elementPlaying ? s : null;
    }, { timeout: 15_000, interval: 100, label: 'the Direct Stream playing under the same session' });
    assert.ok(api.rows('hls', asked.sessionId).some((row) => row.path === '/master.m3u8'), 'its master was loaded');
    assert.ok(switched.t >= patch.body.positionSeconds - 0.5, `it plays on from the position (${switched.t} vs ${patch.body.positionSeconds})`);
    assert.equal(switched.cap, patch.body.maxBitrate, 'the cap is kept for this title');
    await sleep(1500);
    assert.equal(api.rows('patch', asked.sessionId).length, 1, 'one PATCH');
    assert.equal(api.rows('create').filter((row) => row.body?.itemId === 121).length, 1, 'no new session');
  } finally {
    await player.close();
    fastLink();
  }
});

test('busy answers while the picture still plays from its buffer bring no card, however long they go on', { skip, timeout: 60_000 }, async () => {
  await player.installClocks(); // 150 s of busy answers, on the page's monotonic clock
  try {
    // A recording (one HLS rung) over a link twice its rate: the buffer grows ahead.
    api.setLink({ bps: 3_200_000, hls: true });
    await player.play(157, 0);
    await untilState(player, (s) => s.itemId === 157 && s.firstFrame && s.elementPlaying && s.ahead >= 4, { timeout: 20_000, label: 'playing, 4 s buffered ahead' });
    const busy = Date.now();
    api.busySegments(true);
    await until(() => api.rows('busy').filter((row) => row.at >= busy).length >= 1, { timeout: 10_000, label: 'the server answering busy' });
    // 150 s of it (the page's clock moves on), the picture still playing what it has: the next busy answers bring no card.
    await player.advance({ mono: 151_000 });
    const after = api.rows('busy').length;
    const seen = (await player.state()).answers.length;
    await until(() => api.rows('busy').length >= after + 1, { timeout: 10_000, label: 'a busy answer after the 150 s' });
    // The player took that answer (its card, if any, comes as it does).
    const st = await untilState(player, (s) => s.answers.length > seen, { timeout: 10_000, label: 'the answer taken' });
    assert.equal(st.message, null, 'no card while the picture plays');
    assert.ok(st.elementPlaying && st.ahead > 0, `still playing from the buffer (the precondition; ahead ${st.ahead})`);
  } finally {
    await player.close();
    fastLink();
  }
});

// ---- The link cases (in this file for one app launch fewer). The slow-link cap's wiring: the real media element's
// waits, the player's growth meter and stall model, the PATCH it sends, and what it does with the server's answer — a
// capped session is a transcode under the same sessionId with a new playbackUrl (PlaybackSessionService), which
// the player reloads at the position: Direct Play over a link slower than the file — one PATCH { maxBitrate } at 0.6–0.95 ×
// the link, asked only once the waits add up to a stall, then the capped stream plays on from the position · a cap PATCH
// that meets a 410 (the session ended and its event was lost) spends nothing: the replacement is capped.

test('the audio track playing stays through the cap\'s new stream: French, switched in the player over the file\'s default English, is named in the PATCH and plays on in the capped stream', { skip, timeout: 60_000 }, async () => {
  const link = 1_000_000;
  api.setAudioRendition(137, true); // its capped stream's audio as renditions of their own, one per track
  try {
    api.setLink({ bps: link, freeBytes: 400_000 });
    await player.play(137, 0);
    const a = await untilPlaying(player, 137, 0);
    assert.equal(a.method, 'directPlay', 'the file itself (the precondition)');
    // French: the file's own second track, switched in the player (no PATCH: the server still sends English).
    await player.pickTrack('Audio', 'French');
    await untilState(player, (s) => s.audioLanguage === 'fre', { timeout: 5000, label: 'French chosen' });
    assert.deepEqual(api.rows('patch', a.sessionId), [], 'switched in the player, nothing asked (the precondition)');
    const patch = await until(() => api.rows('patch', a.sessionId)[0], { timeout: 30_000, interval: 100, label: 'the cap\'s PATCH' });
    assert.ok(patch.body.maxBitrate > 0, `the cap (${JSON.stringify(patch.body)})`);
    assert.equal(patch.body.audioIndex, 2, `the PATCH names the track playing, French (${JSON.stringify(patch.body)})`);
    const switched = await until(async () => {
      const s = await player.state();
      return s.sessionId === a.sessionId && s.method === 'transcode' && s.elementPlaying ? s : null;
    }, { timeout: 15_000, interval: 100, label: 'the capped stream playing' });
    assert.equal(switched.audioLanguage, 'fre', 'French plays on');
    assert.equal(api.session(a.sessionId).audioIndex, 2, 'the server\'s new stream carries French');
    const renditions = api.rows('hls', a.sessionId).map((row) => row.path).filter((path) => path.startsWith('/audio/'));
    assert.ok(renditions.length && renditions.every((path) => path.startsWith('/audio/2/')), `only the French rendition was loaded (${renditions})`);
  } finally {
    await player.close();
    api.setAudioRendition(137, false);
    fastLink();
  }
});

test('Direct Play over a 1 Mb/s link: one maxBitrate cap at 0.6–0.95 × the link, asked once the waits make a stall; the capped stream plays on from there', { skip, timeout: 60_000 }, async (t) => {
  const link = 1_000_000;
  try {
    // A 2.3 Mb/s file; the first 400 kB arrive at once (the first frame), the rest at 1 Mb/s.
    api.setLink({ bps: link, freeBytes: 400_000 });
    await player.play(104, 0);
    const asked = await until(async () => { const s = await player.state(); return s.stall?.asked ? s : null; }, { timeout: 30_000, interval: 100, label: 'the cap asked' });
    // Timing: never before the waits that count add up to a stall (two waits of ≥ 1 s, or 6 s of waiting, in a minute) —
    // the tally the player held when it asked (its debug view; the waits after are the capped stream's reload's).
    assert.ok(stalledBy(asked.stall.askedTally), `asked only once the waits made a stall (${JSON.stringify(asked.stall.askedTally)})`);
    const patches = () => api.rows('patch', asked.sessionId);
    await until(() => patches().length >= 1, { timeout: 5000, label: 'the PATCH at the fake' });
    const patch = patches()[0];
    // The value: what the link carries, with margin — under the link (a cap at or above it can never help), not so far
    // under it that the picture drops for nothing.
    const cap = patch.body.maxBitrate;
    t.diagnostic(`cap ${cap} b/s (${(cap / link).toFixed(3)} × the link) at ${patch.body.positionSeconds} s; the file ${api.media.bitrate} b/s; tally ${JSON.stringify(asked.stall.tally)}`);
    assert.ok(api.media.bitrate > 1.1 * link, 'the file needs more than the link');
    assert.ok(cap >= 0.6 * link && cap <= 0.95 * link, `the cap is 0.6–0.95 × the 1 Mb/s link (${cap})`);
    assert.ok(Number.isFinite(patch.body.positionSeconds), 'with the position');
    // The server's answer: the same session, now a transcode under the cap at a new URL; the player reloads it there.
    assert.equal(patch.answered, 'transcode', 'the fake decided again');
    const switched = await until(async () => {
      const s = await player.state();
      return s.sessionId === asked.sessionId && s.method === 'transcode' && /\/master\.m3u8$/.test(s.playbackUrl ?? '') && s.elementPlaying ? s : null;
    }, { timeout: 15_000, interval: 100, label: 'the capped stream playing under the same session' });
    assert.ok(api.rows('hls', asked.sessionId).some((row) => row.path === '/master.m3u8'), 'the capped master was loaded');
    assert.ok(switched.t >= patch.body.positionSeconds - 0.5, `it plays on from the position (${switched.t} vs ${patch.body.positionSeconds})`);
    assert.equal(switched.cap, cap, 'the cap is kept for this title (a replacement session carries it)');
    await sleep(2500); // the capped stream plays on: never a second ask
    assert.equal(patches().length, 1, `exactly one PATCH (${JSON.stringify(patches().map((row) => row.body))})`);
    assert.deepEqual(api.rows('create').filter((row) => row.body?.itemId === 104).length, 1, 'no new session: the PATCH changed this one');
  } finally {
    await player.close();
    fastLink();
  }
});

test('a cap PATCH that meets a 410 spends nothing: the replacement session is capped when it stalls', { skip, timeout: 60_000 }, async (t) => {
  const link = 1_000_000;
  try {
    api.setLink({ bps: link, freeBytes: 400_000 });
    await player.play(115, 0);
    const first = await until(async () => {
      const s = await player.state();
      return s.itemId === 115 && s.firstFrame && s.elementWaiting && s.stall.tally.ms > 0 && !stalledBy(s.stall.tally) ? s : null;
    }, { timeout: 30_000, interval: 100, label: 'a counting wait of the link' });
    // The server ends the session and its event is lost: the cap's PATCH is the first to hear of it (410 expired) — the
    // reports reach nothing meanwhile, so none can hear of it first however the machine paces the heartbeat and the stall.
    api.holdProgress(60_000);
    api.endSession(first.sessionId, 'expired', { silent: true });
    const gone = await until(() => api.rows('patch', first.sessionId)[0], { timeout: 20_000, interval: 200, label: 'the cap asked of the ended session' });
    api.releaseProgress();
    const fresh = await until(async () => { const s = await player.state(); return s.sessionId && s.sessionId !== first.sessionId ? s : null; }, { timeout: 15_000, label: 'the replacement adopted' });
    const capped = await until(() => api.rows('patch', fresh.sessionId)[0], { timeout: 30_000, interval: 200, label: 'the replacement capped (the one ask was not spent on the gone session)' });
    t.diagnostic(`gone ${gone.body.maxBitrate} b/s; replacement ${capped.body.maxBitrate} b/s`);
    assert.ok(capped.at > gone.at);
    assert.ok(capped.body.maxBitrate >= 0.6 * link && capped.body.maxBitrate <= 0.95 * link, `the replacement's own reading of the link (${capped.body.maxBitrate})`);
    await sleep(1500);
    assert.equal(api.rows('patch', fresh.sessionId).length, 1, 'once');
  } finally {
    await player.close();
    fastLink();
  }
});
