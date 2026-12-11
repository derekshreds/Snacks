// The player controller's wiring in real Electron against an in-process fake of the media API: what
// player.js passes into controller-model.js and does with its answers, seen from the server's side — the sessions it
// creates, the progress it reports, the PATCHes and DELETEs it sends. tests/renderer/player-controller.test.mjs covers
// the decisions; this covers the call sites. The lease, lapse, idle release, session.ended routing and PATCH-410 cases
// are in tests/player-session-electron.test.mjs and tests/player-ended-electron.test.mjs, the choices across a replaced
// session in tests/player-recreate-electron.test.mjs, progress and the save rules in tests/player-saves-electron.test.mjs,
// the slow-link cap in tests/player-cap-electron.test.mjs, tests/player-stall-electron.test.mjs and
// tests/player-meter-electron.test.mjs.
//   Another device's write: a playing title keeps its session (also one resumed from the OS controls — the PiP window's
//   button, media keys); a paused one lets it go without a position, unless the write is older than this title's start
//   · waits right after seeks are the seeks', not the link's: no slow-link cap · the
//   stopped card follows another device and its first action resumes there; this device's own save is not another
//   device's; a title finished elsewhere offers the next episode first · the track choice carried into the next
//   title, subtitles Off included: matched after the create with two versions, named in the create with one; reset for a
//   title chosen in the app · a release asked while a
//   server restart is bridged lets nothing go.
// The fake (tests/shell-fixtures/media-api.cjs) listens on 127.0.0.1; the app keeps every shell setting (sandbox,
// isolation, CSP, the proxy's allow-list) and its own temporary profile. Needs ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilPlaying, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');

const api = createMediaApi();
const skip = api ? false : 'ffmpeg is needed to generate the synthetic test media';
const iso = (ms) => api.iso(ms); // the server's clock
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

/** Until the app holds `position` as the title's stored position (the userState.changed event reached it). */
const untilStored = (itemId, position) => until(async () => {
  const stored = await player.stored(itemId);
  return stored && Math.abs(stored.positionSeconds - position) < 0.01 ? stored : null;
}, { timeout: 5000, label: `item ${itemId} stored at ${position} in the app` });

/** Until a POST /playback/sessions after `since` (for `itemId` when given). */
const untilCreate = (since, itemId = null) => until(() => api.rows('create').find((row) => row.at >= since && (itemId === null || row.body?.itemId === itemId)), { timeout: 10_000, label: `a create${itemId ? ` for ${itemId}` : ''}` });

test('another device\'s write: a playing title keeps its session; a paused one lets it go without a position, unless the write predates this title', { skip, timeout: 90_000 }, async () => {
  try {
    assert.equal(await player.hookMediaSession(), true, 'Media Session is there to hook');
    // Playing: another device's write moves the title on; this device is watching, so it keeps its session.
    await player.play(101, 20);
    const a = await untilPlaying(player, 101, 20.3);
    api.writeState(101, { positionSeconds: 80, completed: false, lastPlayedAt: iso(Date.now()) });
    await untilStored(101, 80);
    await sleep(600);
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'a playing title is not let go');
    assert.equal((await player.state()).released, null);

    // Paused by the viewer, then played from the OS controls (Media Session 'play': the Picture-in-Picture window's
    // button, a media key, Now Playing): playing again, so a write is still not a takeover.
    await player.toggle();
    await until(async () => (await player.state()).paused, { label: 'paused' });
    assert.equal(await player.mediaSession('play'), true, 'the app handles the OS play control');
    await until(async () => { const st = await player.state(); return !st.paused && st.elementPlaying; }, { label: 'playing again from the OS controls' });
    api.writeState(101, { positionSeconds: 85, completed: false, lastPlayedAt: iso(Date.now()) });
    await untilStored(101, 85);
    await sleep(600);
    assert.deepEqual(api.rows('delete', a.sessionId), [], 'a title resumed from the OS controls is not let go either');
    assert.equal((await player.state()).released, null);
    await player.close();

    // A fresh start, paused by the viewer.
    const started = Date.now();
    await player.play(101, 20);
    const b = await untilPlaying(player, 101, 20.3);
    await player.toggle();
    await until(async () => (await player.state()).paused, { label: 'paused' });
    await until(() => api.rows('progress', b.sessionId).some((row) => row.body?.state === 'paused'), { label: 'the pause reported' });
    // A write from before this title started (announced late): not a takeover.
    api.writeState(101, { positionSeconds: 70, completed: false, lastPlayedAt: iso(started - 60_000) });
    await untilStored(101, 70);
    await sleep(600);
    assert.deepEqual(api.rows('delete', b.sessionId), [], 'a write older than this title\'s start is not another device taking over');
    assert.equal((await player.state()).released, null);
    // Another device watches on now: the paused session goes, without this device's stale position, and reports stop.
    api.writeState(101, { positionSeconds: 90, completed: false, lastPlayedAt: iso(Date.now()) });
    const deleted = await until(() => api.rows('delete', b.sessionId)[0], { timeout: 5000, label: 'the paused session let go' });
    assert.equal(deleted.positionSeconds, null, 'the DELETE carries no position: what the other device stored stands');
    assert.equal((await player.state()).released?.reason, 'takeover');
    await sleep(1200);
    assert.deepEqual(api.rows('progress', b.sessionId).filter((row) => row.at > deleted.at), [], 'no progress after the release');
    assert.equal(api.stateOf(101).positionSeconds, 90, 'the server keeps the other device\'s position');
  } finally {
    await player.close();
  }
});

test('the stopped card follows another device: its first action resumes where that device got to', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(102, 20);
    const a = await untilPlaying(player, 102, 20.3);
    // Another device stops this one ("Stop one to watch here").
    api.endSession(a.sessionId, 'revoked');
    let st = await until(async () => { const s = await player.state(); return s.message?.kind === 'ended' ? s : null; }, { timeout: 8000, label: 'the stopped card' });
    assert.equal(st.message.choice, 'local', `nothing newer elsewhere yet: Resume here (${JSON.stringify(st.message)})`);
    // It plays on and stops at 75 s: the card follows.
    api.writeState(102, { positionSeconds: 75, completed: false, lastPlayedAt: iso(Date.now()) });
    st = await until(async () => { const s = await player.state(); return s.message?.choice === 'elsewhere' ? s : null; }, { timeout: 5000, label: 'the card refreshed to the other device\'s position' });
    assert.equal(st.message.actions[0], 'Resume from 1:15', JSON.stringify(st.message));
    const pressed = Date.now();
    await player.pressAction(0);
    const create = await untilCreate(pressed, 102);
    assert.ok(Math.abs(create.body.startPositionSeconds - 75) < 1, `the first action resumes at the other device's 75 s (got ${create.body.startPositionSeconds})`);
  } finally {
    await player.close();
  }
});

test('the stopped card counts this device\'s own save as its own: Resume continues where this device is', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(103, 20);
    const a = await untilPlaying(player, 103, 21.6);
    // Paused: the server saves the position and echoes it. Then a scrub while paused, inside the server's save
    // interval: not saved (PlaybackSession.ShouldSaveProgress), so the stored position stays this device's last save.
    await player.toggle();
    const saved = await until(() => api.rows('progress', a.sessionId).find((row) => row.saved && row.body?.state === 'paused'), { timeout: 5000, interval: 25, label: 'the pause saved' });
    const target = Math.round(saved.body.positionSeconds) + 30;
    await player.seekTo(target);
    await until(async () => Math.abs((await player.state()).t - target) < 0.5, { label: 'scrubbed' });
    await untilStored(103, saved.body.positionSeconds);
    const seekReports = api.rows('progress', a.sessionId).filter((row) => row.at > saved.at);
    assert.ok(seekReports.length >= 1 && seekReports.every((row) => !row.saved && row.at - saved.at < 2000), `the scrub's reports came inside the save interval, unsaved (${JSON.stringify(seekReports.map((row) => [row.at - saved.at, row.saved]))})`);
    // Another device stops this one before its next heartbeat.
    api.endSession(a.sessionId, 'revoked');
    const st = await until(async () => { const s = await player.state(); return s.message?.kind === 'ended' ? s : null; }, { timeout: 8000, label: 'the stopped card' });
    assert.equal(api.stateOf(103).positionSeconds, saved.body.positionSeconds, 'the server still has this device\'s pause');
    assert.equal(st.message.choice, 'local', `this device's own save is not "watched elsewhere" (${JSON.stringify(st.message)})`);
    const pressed = Date.now();
    await player.pressAction(0);
    const create = await untilCreate(pressed, 103);
    assert.ok(Math.abs(create.body.startPositionSeconds - target) < 1, `Resume continues at the scrubbed ${target} s (got ${create.body.startPositionSeconds})`);
  } finally {
    await player.close();
  }
});

test('a title finished on another device: the stopped card offers the next episode first', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(211, 20);
    const a = await untilPlaying(player, 211, 20.3);
    // The start's reports are in (the next is the 10 s heartbeat): the other device's completion is the newer write.
    await until(() => {
      const reports = api.rows('progress', a.sessionId);
      return reports.some((row) => row.body?.state === 'playing') && Date.now() - reports.at(-1).at > 500;
    }, { label: 'the start\'s reports in' });
    api.writeState(211, { positionSeconds: 0, completed: true, lastPlayedAt: iso(Date.now()) });
    await until(async () => (await player.stored(211))?.completed === true, { timeout: 5000, label: 'the completion in the app' });
    api.endSession(a.sessionId, 'revoked');
    const st = await until(async () => { const s = await player.state(); return s.message?.kind === 'ended' ? s : null; }, { timeout: 8000, label: 'the stopped card' });
    assert.equal(st.message.choice, 'finished', JSON.stringify(st.message));
    assert.equal(st.message.actions[0], 'Play next episode', `the next episode first (${JSON.stringify(st.message.actions)})`);
    const pressed = Date.now();
    await player.pressAction(0);
    await untilCreate(pressed, 212);
  } finally {
    await player.close();
  }
});

test('the audio and subtitles chosen carry into the next episode — subtitles Off too — matched after the create with two versions, named in it with one; a title chosen in the app starts from the profile\'s preferences again', { skip, timeout: 90_000 }, async () => {
  // The profile wants French subtitles always: the server turns them on in every create that names none.
  api.setPreferences({ subtitleMode: 'always', subtitleLanguage: 'fre' });
  const tracks = (st) => [st.audioLanguage, st.subtitleLanguage];
  const untilTracks = (itemId, audio, subtitles) => until(async () => { const s = await player.state(); return s.itemId === itemId && s.firstFrame && s.audioLanguage === audio && s.subtitleLanguage === subtitles ? s : null; }, { timeout: 10_000, label: `item ${itemId}: ${audio} audio, ${subtitles ?? 'no'} subtitles` });
  try {
    await player.play(211, 20);
    const one = await untilPlaying(player, 211, 20.3);
    assert.deepEqual(tracks(one), ['eng', 'fre'], 'the preferences\' French subtitles (the precondition)');
    await player.pickTrack('Audio', 'French');
    await player.pickTrack('Subtitles', 'Off');
    await untilTracks(211, 'fre', null);
    // Episode 2 has two versions: the create cannot name the tracks by index; the choice is matched on its session —
    // Off included: the server's French subtitles go.
    let boundary = Date.now();
    await player.playNext();
    const two = await untilCreate(boundary, 212);
    assert.deepEqual([two.body.audioIndex ?? null, two.body.subtitleId ?? null], [null, null], 'two versions: nothing named by index');
    await untilTracks(212, 'fre', null);
    // Episode 3 has one version: the create names the matched tracks, Off as 'off'.
    boundary = Date.now();
    await player.playNext();
    const three = await untilCreate(boundary, 213);
    assert.deepEqual({ versionId: three.body.versionId, audioIndex: three.body.audioIndex, subtitleId: three.body.subtitleId }, { versionId: 2131, audioIndex: 2, subtitleId: 'off' }, JSON.stringify(three.body));
    await untilTracks(213, 'fre', null);
    await player.pickTrack('Subtitles', 'French');
    await untilTracks(213, 'fre', 'fre');
    boundary = Date.now();
    await player.playNext();
    const four = await untilCreate(boundary, 214);
    assert.deepEqual({ versionId: four.body.versionId, audioIndex: four.body.audioIndex, subtitleId: four.body.subtitleId }, { versionId: 2141, audioIndex: 2, subtitleId: 'fr1' });
    await untilTracks(214, 'fre', 'fre');
    // A title chosen in the app: the profile's preferences again, and the next episode from it carries nothing.
    boundary = Date.now();
    await player.play(211, 30);
    const chosen = await untilCreate(boundary, 211);
    assert.deepEqual([chosen.body.audioIndex, chosen.body.subtitleId], [null, null]);
    await untilTracks(211, 'eng', 'fre');
    boundary = Date.now();
    await player.playNext();
    await untilCreate(boundary, 212);
    await untilTracks(212, 'eng', 'fre');
    await sleep(1500); // a carried choice would be switched by now
    assert.deepEqual(tracks(await player.state()), ['eng', 'fre'], 'nothing carried from before the app\'s choice');
  } finally {
    api.setPreferences({ subtitleMode: 'foreign', subtitleLanguage: null });
    await player.close();
  }
});

test('the profile\'s preferred audio language on a title played directly whose default track is another: the element itself plays the French track, the session\'s; with no preference, the file\'s default English', { skip, timeout: 60_000 }, async () => {
  // The element's own enabled tracks (AudioVideoTracks, which the shell turns on), by their place in the file.
  const enabled = () => app.page.evaluate(() => {
    const tracks = document.querySelector('video.player-video')?.audioTracks;
    return tracks?.length ? Array.from({ length: tracks.length }, (_, i) => i).filter((i) => tracks[i].enabled) : null;
  });
  const playing = async (itemId) => {
    const st = await untilPlaying(player, itemId, 0.3);
    assert.equal(st.method, 'directPlay', `item ${itemId}: the file itself (the precondition)`);
    return { language: st.audioLanguage, enabled: await until(enabled, { timeout: 5000, label: `item ${itemId}: the element's audio tracks` }) };
  };
  api.setPreferences({ audioLanguage: 'fre' });
  try {
    await player.play(104, 0);
    assert.deepEqual(await playing(104), { language: 'fre', enabled: [1] }, 'the French track (the file\'s second), not its default');
  } finally {
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
  try {
    await player.play(106, 0);
    assert.deepEqual(await playing(106), { language: 'eng', enabled: [0] }, 'the file\'s default English');
  } finally {
    await player.close();
  }
});

test('a release asked while a server restart is bridged lets nothing go: the waiting replacement session stays', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(107, 0);
    const a = await until(async () => { const s = await player.state(); return s.itemId === 107 && s.firstFrame && s.method !== 'directPlay' && /\/master\.m3u8$/.test(s.playbackUrl ?? '') && s.ahead >= 8 ? s : null; }, { timeout: 20_000, label: 'HLS buffered 8 s ahead' });
    // The pause's report meets the server shutting down: the buffer bridges the restart; the replacement session waits.
    api.failNext('progress', 410, { error: 'session_expired', message: 'The server is shutting down.', reason: 'shutdown' }, ({ session }) => session.sessionId === a.sessionId);
    await player.toggle();
    const bridged = await until(async () => { const s = await player.state(); return s.bridge?.bridging && s.bridge.pending ? s : null; }, { timeout: 10_000, label: 'a bridge with a replacement session waiting' });
    const pending = bridged.bridge.pending;
    // The idle release comes due now (the clock moved 21 min while paused): a bridge is busy, so nothing is let go.
    await app.page.evaluate(async () => {
      const real = Date.now;
      Date.now = () => real.call(Date) + 21 * 60_000;
      try {
        document.dispatchEvent(new Event('visibilitychange'));
        await new Promise((resolve) => setTimeout(resolve, 60));
      } finally {
        Date.now = real;
      }
    });
    await sleep(1200);
    const st = await player.state();
    assert.deepEqual(api.rows('delete', pending), [], 'the replacement session is not deleted');
    assert.equal(st.released, null, 'not released');
    assert.equal(st.bridge.pending, pending, 'it still waits in the wings');
  } finally {
    await player.close();
  }
});

test('waits right after a seek are the seek\'s, not the link\'s: none counts toward a stall, no cap', { skip, timeout: 60_000 }, async () => {
  try {
    api.setSeekShape(null);
    await player.play(105, 0);
    const a = await untilPlaying(player, 105, 1);
    // From now on a request that starts past byte 0 (a seek's) sends 150 kB at once (the key frame and half a second),
    // nothing for 1.2 s, 200 kB at 1 Mb/s, then the rest at once: the picture waits ≈ 0.5 s after each seek, ≥ 1 s long.
    api.setSeekShape({ fastBytes: 150_000, holdMs: 1200, slowBytes: 200_000, slowBps: 1_000_000 });
    let waited = 0;
    for (const target of [90, 50, 110, 70]) {
      await player.seekTo(target);
      const end = Date.now() + 2800;
      while (Date.now() < end) {
        await sleep(200);
        if ((await player.state()).elementWaiting) waited += 1;
      }
    }
    const st = await player.state();
    assert.equal(st.itemId, 105);
    assert.ok(waited >= 4, `the picture waited after the seeks (${waited} samples): the case means something`);
    assert.deepEqual(api.rows('patch', a.sessionId).map((row) => row.body), [], 'no cap after seeks');
    assert.equal(st.stall.asked, false);
    assert.equal(st.stall.tally.count, 0, 'none of those waits counted');
  } finally {
    await player.close();
    api.setSeekShape(null);
  }
});

test('the PIN renewal in the real shell (main.cjs): a PIN profile with no playback session is not renewed; with one open its token is renewed at expiresAt − 60 s, and not after the server ended that session', { skip, timeout: 60_000 }, async () => {
  const auth = api.auth;
  const renewals = () => api.authCounters.renewals + api.authCounters.renewalsRefused;
  const page = app.page;
  const before = { pinRenewal: auth.pinRenewal, liveSession: auth.liveSession, accessTtlMs: auth.accessTtlMs };
  // The kid profile's tokens live 61.5 s here: its renewal is due 1.5 s after each PIN. Heartbeats every 2 s: the shell renews
  // only while the film plays (an advancing report — the owner's decision), and the first one advances 2 s after the start.
  Object.assign(auth, { pinRenewal: true, liveSession: () => true, accessTtlMs: 61_500 });
  const heartbeat = api.options.heartbeatSeconds;
  api.options.heartbeatSeconds = 2;
  const unlockKid = () => page.evaluate(async () => {
    const shell = window.snacks.shell;
    let kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    if (!kid) {
      await shell.signIn({ username: 'family', password: 'family-password', remember: false });
      kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    }
    await shell.activate(kid.key, '1234');
    return kid.key;
  });
  const backToAlice = () => page.evaluate(async () => {
    const shell = window.snacks.shell;
    const alice = (await shell.getState()).profiles.find((p) => p.displayName === 'Alice');
    await shell.activate(alice.key);
  });
  try {
    await unlockKid();
    await sleep(3500);
    assert.equal(renewals(), 0, 'no playback session: the timer at expiresAt − 60 s asked nothing');
    await player.play(101, 5);
    await untilState(player, (s) => s.firstFrame && s.sessionId, { timeout: 20_000, label: 'the kid\'s title playing' });
    await unlockKid(); // a fresh 61.5 s token while the session is open
    await until(() => renewals() >= 1, { timeout: 8000, label: 'the renewal while the session is live' });
    assert.equal(api.authCounters.renewals, 1, 'renewed (the server would)');
    const st = await player.state();
    api.endSession(st.sessionId, 'admin'); // the server ends it: session.ended {admin}; the player does not DELETE it
    await untilState(player, (s) => s.message || !s.sessionId || s.sessionId !== st.sessionId, { timeout: 10_000, label: 'the player heard the end' });
    const count = renewals();
    await unlockKid();
    await sleep(3500);
    assert.equal(renewals(), count, 'the server ended the session: nothing renewed for it');
  } finally {
    Object.assign(auth, before);
    api.options.heartbeatSeconds = heartbeat;
    await player.close();
    await backToAlice().catch(() => {});
  }
});

test('the account calls take the playback connections in the real shell (main.cjs, for start time): a profile\'s token is asked there, never on the app\'s artwork pool; waking from sleep re-reads the server\'s clock there at once (powerMonitor `resume` → accounts.resumed)', { skip, timeout: 60_000 }, async () => {
  const page = app.page;
  // Both partitions' fetch, wrapped in the main process (main.cjs calls them through the Session objects it holds).
  await app.app.evaluate(({ session }) => {
    globalThis.__fetches = [];
    for (const [name, partition] of [['playback', 'snacks-playback'], ['app', 'persist:snacks-player']]) {
      const ses = session.fromPartition(partition);
      const own = ses.fetch.bind(ses);
      ses.fetch = (url, init) => { globalThis.__fetches.push([name, new URL(String(url)).pathname]); return own(url, init); };
    }
  });
  const fetches = () => app.app.evaluate(() => globalThis.__fetches.slice());
  try {
    await page.evaluate(async () => {
      const shell = window.snacks.shell;
      let kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
      if (!kid) {
        await shell.signIn({ username: 'family', password: 'family-password', remember: false });
        kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
      }
      await shell.activate(kid.key, '1234');
    });
    // (The renderer's own GET /server goes through the proxy, on the app's pool: only the shell's account calls are judged.)
    const account = (await fetches()).filter(([, path]) => /\/api\/media\/v1\/(auth\/|profiles$)/.test(path));
    assert.ok(account.some(([pool, path]) => pool === 'playback' && path.endsWith('/auth/token')), `the token asked on the playback connections (${JSON.stringify(account)})`);
    assert.deepEqual(account.filter(([pool]) => pool !== 'playback'), [], 'no account call on the app\'s pool');
    // The OS says the device woke up: the server's clock is read again at once (the renewal timer stood still meanwhile).
    const before = (await fetches()).length;
    await app.app.evaluate(({ powerMonitor }) => { powerMonitor.emit('resume'); });
    const reread = await until(async () => (await fetches()).slice(before).find(([, path]) => path.endsWith('/api/media/v1/server')), { timeout: 5000, label: 'GET /server on waking' });
    assert.equal(reread[0], 'playback', 'on the playback connections');
  } finally {
    await app.app.evaluate(({ session }) => {
      for (const partition of ['snacks-playback', 'persist:snacks-player']) delete session.fromPartition(partition).fetch;
    }).catch(() => {});
    await page.evaluate(async () => {
      const shell = window.snacks.shell;
      const alice = (await shell.getState()).profiles.find((p) => p.displayName === 'Alice');
      const { session } = await import('/js/core/session.js');
      await session.activate(alice.key);
    }).catch(() => {});
  }
});

test('the owner\'s PIN lock: paused, a PIN profile is not renewed; its token ends and the next request brings the PIN pad over the player (focus in the pad); after the PIN the film is where it was — paused at the same place, the same session or one made there, no card', { skip, timeout: 120_000 }, async () => {
  const auth = api.auth;
  const page = app.page;
  const before = { pinRenewal: auth.pinRenewal, liveSession: auth.liveSession, accessTtlMs: auth.accessTtlMs, renewWhilePlaying: auth.renewWhilePlaying };
  const heartbeat = api.options.heartbeatSeconds;
  // A 12 s token, the server renewing only while the film plays, heartbeats every 2 s.
  Object.assign(auth, { pinRenewal: true, liveSession: () => true, renewWhilePlaying: true, accessTtlMs: 12_000 });
  api.options.heartbeatSeconds = 2;
  const renewals = () => api.authCounters.renewals + api.authCounters.renewalsRefused;
  const r0 = renewals();
  // The kid unlocked the PIN pad's way (the renderer's session): the renderer knows who is active.
  await page.evaluate(async () => {
    const shell = window.snacks.shell;
    let kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    if (!kid) {
      await shell.signIn({ username: 'family', password: 'family-password', remember: false });
      kid = (await shell.getState()).profiles.find((p) => p.displayName === 'Kid');
    }
    const { session } = await import('/js/core/session.js');
    // From Alice (whatever an earlier case left active in the renderer), so the PIN mints a fresh 12 s token.
    const alice = (await shell.getState()).profiles.find((p) => p.displayName === 'Alice');
    if (alice) await session.activate(alice.key);
    await session.activate(kid.key, '1234');
  });
  try {
    await player.play(101, 5);
    await untilState(player, (s) => s.firstFrame && s.elementPlaying && s.sessionId, { timeout: 20_000, label: 'the kid\'s title playing' });
    await player.toggle(); // paused at once: no advancing report yet
    const paused = await untilState(player, (s) => s.paused && !s.elementPlaying, { timeout: 5000, label: 'paused' });
    const creates = api.rows('create').length;
    await until(() => page.evaluate(() => Boolean(document.querySelector('#layer-modal .pin-pad'))), { timeout: 40_000, interval: 100, label: 'the PIN pad after the token ended' });
    // The sheet gives the pad the keyboard in the frame after it is inserted (sheet.js): read it once that frame has run —
    // two of the page's own frames later — not at the first sight of the pad, which can come before it (a hidden window
    // under load runs that frame late).
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
    const pad = await page.evaluate(() => {
      const el = document.querySelector('#layer-modal .pin-pad');
      const active = document.activeElement;
      return { focusInPad: Boolean(el && active && el.contains(active)), focused: active?.className?.toString?.() ?? '', playerOpen: document.querySelector('[data-player-open]') !== null, hash: location.hash };
    });
    assert.equal(renewals(), r0, 'paused: nothing asked');
    assert.ok(pad.focusInPad, `the pad has the keyboard by its first frame (${pad.focused})`);
    assert.ok(pad.playerOpen, 'over the player: no navigation away');
    assert.equal((await player.state()).message, null, 'no card under the pad');
    const pinAt = api.requests.length;
    for (const digit of '1234') await page.keyboard.press(digit);
    await page.keyboard.press('Enter');
    const back = await untilState(player, (s) => s.sessionId && s.firstFrame && !s.message, { timeout: 20_000, label: 'the film back after the PIN' });
    await until(() => page.evaluate(() => !document.querySelector('#layer-modal .pin-pad')), { timeout: 5000, label: 'the pad gone' });
    await sleep(1000);
    const st = await player.state();
    assert.equal(st.paused, true, 'still paused: the viewer paused it');
    // The unlock listens again and refreshes the cache once (enterApp): never twice.
    const after = api.requests.slice(pinAt).filter((row) => row.method === 'GET');
    for (const path of new Set(after.map((row) => row.path).filter((p) => /\/api\/media\/v1\/(events|home)$/.test(p)))) {
      assert.ok(after.filter((row) => row.path === path).length <= 1, `${path} asked once after the PIN (${after.filter((row) => row.path === path).length})`);
    }
    assert.ok(Math.abs(st.t - paused.t) < 0.25, `at the paused place (${st.t} vs ${paused.t})`);
    assert.equal(st.message, null, 'no card, no resume prompt');
    const made = api.rows('create').slice(creates);
    assert.ok(made.length <= 1, `no duplicate session (${made.length} creates)`);
    if (made.length) assert.ok(Math.abs(made[0].body.startPositionSeconds - paused.t) < 0.5, `the new session made at the paused place (${made[0].body.startPositionSeconds})`);
    else assert.equal(back.sessionId, paused.sessionId, 'the same session');
    // Exactly one live session of this film on the server: the one the player plays (a session made after the PIN
    // while the paused one is still live must not leave two, the old one holding a stream slot until its lease ends).
    const mine = new Set([paused.sessionId, ...made.map((row) => row.sessionId)]);
    assert.deepEqual(api.liveSessions().filter((id) => mine.has(id)), [st.sessionId], 'one live session: the one playing');
  } finally {
    Object.assign(auth, before);
    api.options.heartbeatSeconds = heartbeat;
    await player.close();
    await page.evaluate(async () => {
      const shell = window.snacks.shell;
      const alice = (await shell.getState()).profiles.find((p) => p.displayName === 'Alice');
      const { session } = await import('/js/core/session.js');
      await session.activate(alice.key);
    }).catch(() => {});
  }
});

test('the debug views are an unpackaged build\'s only: this test window has snacksDebug and snacksPlayerDebug; a window with a packaged build\'s webPreferences has neither', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(101, 5);
    await untilState(player, (s) => s.firstFrame, { timeout: 20_000, label: 'playing' });
    const here = await app.page.evaluate(() => [typeof globalThis.snacksDebug, typeof globalThis.snacksPlayerDebug, window.snacks.unpackaged]);
    assert.deepEqual(here, ['object', 'object', true], 'the test build keeps them (the harness drivers read them)');
  } finally {
    await player.close();
  }
  const windowModule = new URL('../electron/window.cjs', import.meta.url).pathname;
  const packaged = await app.app.evaluate(async ({ BrowserWindow }, modulePath) => {
    const { webPreferencesFor } = process.mainModule.require(modulePath);
    const main = BrowserWindow.getAllWindows()[0];
    const win = new BrowserWindow({ show: false, webPreferences: webPreferencesFor({ session: main.webContents.session, devTools: false }) });
    try {
      await win.loadURL('snacks://app/');
      const read = () => win.webContents.executeJavaScript(`(async () => {
        const m = await import('/js/player/player.js');
        return [typeof globalThis.snacksDebug, typeof globalThis.snacksPlayerDebug, window.snacks.unpackaged, Boolean(document.querySelector('#app')), typeof m.getPlayer];
      })()`);
      return await read();
    } finally {
      win.destroy();
    }
  }, decodeURIComponent(windowModule));
  assert.deepEqual(packaged, ['undefined', 'undefined', false, true, 'function'], 'the app booted in a packaged window, with no debug view');
});

test('a change made while a bridged restart\'s replacement session waits in the wings is held and goes to the replacement once it plays — never refused as "reconnecting"', { skip, timeout: 60_000 }, async () => {
  try {
    await player.play(107, 0);
    const a = await until(async () => { const s = await player.state(); return s.itemId === 107 && s.firstFrame && s.method !== 'directPlay' && /\/master\.m3u8$/.test(s.playbackUrl ?? '') && s.ahead >= 8 ? s : null; }, { timeout: 20_000, label: 'HLS buffered 8 s ahead' });
    api.failNext('progress', 410, { error: 'session_expired', message: 'The server is shutting down.', reason: 'shutdown' }, ({ session }) => session.sessionId === a.sessionId);
    await player.toggle();
    const bridged = await until(async () => { const s = await player.state(); return s.bridge?.bridging && s.bridge.pending ? s : null; }, { timeout: 10_000, label: 'a bridge with a replacement session waiting' });
    const pending = bridged.bridge.pending;
    // Original: a change only the server can make (a PATCH), asked while the replacement waits.
    await player.pickQuality('Original');
    // Held for the replacement: the choice stands (a refusal would put the quality back, with its toast).
    await untilState(player, (s) => s.quality.locked === 'orig', { timeout: 5000, label: 'Original held' });
    const toasts = await app.page.evaluate(() => [...document.querySelectorAll('.toast, [role="status"]')].map((el) => el.textContent.trim()));
    assert.ok(!toasts.some((text) => /reconnecting/i.test(text)), `not refused (${toasts.join(' | ')})`);
    assert.deepEqual([...api.rows('patch', a.sessionId), ...api.rows('patch', pending)].map((row) => row.body), [], 'held: nothing asked of either session yet');
    // Playing on, the switch comes due; the replacement plays and gets the change.
    await player.toggle();
    await player.seekTo(40); // a seek makes the switch due at once (status-model.js switchDue: the buffer here is the whole title)
    await untilState(player, (s) => s.sessionId === pending && s.firstFrame, { timeout: 20_000, label: 'the replacement playing' });
    const patch = await until(() => api.rows('patch', pending).find((row) => row.body?.quality === 'original'), { timeout: 8000, label: 'the held change PATCHed to the replacement' });
    assert.equal(patch.status, 200);
    assert.deepEqual(api.rows('patch', a.sessionId), [], 'never to the old session');
  } finally {
    await player.close();
  }
});
