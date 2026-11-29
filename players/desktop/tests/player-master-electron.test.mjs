// A master's `503 capacity` names what its Original's init answered — `preparing` with its estimate, or `no_encoder` — in
// real Electron with the real hls.js against the in-process fake of the media API (tests/shell-fixtures/media-api.cjs
// masterBusy; a Direct Stream, whose ladder has the Original). Pinned here: a master `no_encoder` run ends on the OFFLINE
// card, never the busy card's copy · a viewer who pauses while the master is prepared gets the paused picture once it is
// served with no "Preparing…" line left over it (the master's wait ends with its first fragment) · the master's preparing
// card counts its ten minutes from when the picture started waiting, not from the preparing run · the master's FIRST
// `preparing` answer is heard, with its line (as against a busy server). The preparing line and the busy master's card live
// here, not in tests/player-stall-electron.test.mjs (a file of its own for `check:player`'s balance). Each case is its own
// title (122–124, 145, 146, 195: titles with an AC-3 French track, so the French preference makes a Direct Stream). Needs
// ffmpeg for the synthetic media.
import test, { before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { openApp, playerPage, until, untilState, sleep } from './shell-fixtures/player-wiring.mjs';

const require = createRequire(import.meta.url);
const { createMediaApi } = require('./shell-fixtures/media-api.cjs');
const { STATUS } = await import('../renderer/js/player/status-model.js');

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

// ---- A master's 503 naming its Original's init answer: the preparing line and the busy master's card ----

/** The held master answers (masterBusy rows) of one title's sessions. */
const mastersOf = (itemId) => api.rows('masterBusy').filter((row) => api.session(row.sessionId)?.itemId === itemId);

test('a master answered `preparing` for its Original\'s init shows "Preparing this part of the video… About N s" — never the busy line, and no busy card after 150 s of it; the title plays once the master is served', { skip, timeout: 120_000 }, async () => {
  await player.installClocks();
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    api.masterBusy(195, { count: 3, holdMs: 300, reason: 'preparing', readyIn: 30 });
    await player.play(195, 0);
    const line = await untilState(player, (s) => s.itemId === 195 && s.loadingText, { timeout: 20_000, interval: 50, label: 'the line while the master is prepared' });
    assert.equal(line.loadingText.title, 'Preparing this part of the video…', `the server's own reason (${JSON.stringify(line.loadingText)})`);
    assert.match(line.loadingText.text ?? '', /^About \d+ s$/, 'with its estimate');
    assert.equal(line.message, null);
    // 151 s on the page's clock: a busy run would have its card at the next answer; a preparing wait has ten minutes.
    const answered = mastersOf(195).length;
    await player.advance({ mono: 151_000 });
    await until(() => mastersOf(195).length > answered, { timeout: 20_000, label: 'another preparing answer' });
    const st = await untilState(player, (s) => s.itemId === 195 && ((s.firstFrame && s.elementPlaying) || s.message), { timeout: 30_000, interval: 50, label: 'playing once the master is served (or a card)' });
    assert.equal(st.message, null, `no busy card (${JSON.stringify(st.message)})`);
    assert.equal(st.method, 'directStream');
    assert.ok(mastersOf(195).every((row) => row.reason === 'preparing'), 'every master answer was `preparing` (the precondition)');
  } finally {
    api.masterBusy(195, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

test('a master the server holds and answers 503 busy (its Original\'s init was not ready within the 6 s bound): the busy line, no card for a few answers — then the title plays; a run of 150 s of them with the picture waiting ends in the card (on the path hls.js still sees)', { skip, timeout: 90_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    api.masterBusy(146, { count: 2, holdMs: 300 });
    await player.play(146, 0);
    const cards = [];
    const st = await untilState(player, (s) => {
      if (s.message) cards.push(s.message.title);
      return s.itemId === 146 && s.method === 'directStream' && s.firstFrame && s.elementPlaying;
    }, { timeout: 20_000, interval: 50, label: 'playing once the master is answered' });
    assert.deepEqual(cards, [], 'no card for the busy answers');
    assert.equal(st.message, null);
    assert.equal(mastersOf(146).length, 2, 'both busy answers came (the precondition)');
  } finally {
    await player.close();
  }
  await player.installClocks();
  try {
    api.masterBusy(145, { count: 1_000, holdMs: 300 });
    await player.play(145, 0);
    // hls.js gives up on the master's first 503 (never asked again inside hls.js: recovery.js's rule for the master — otherwise
    // hls.js asks it twice and the first answer goes unheard); the player says why while the picture waits, and loads it again.
    const line = await untilState(player, (s) => s.itemId === 145 && s.loadingText, { timeout: 20_000, label: 'the busy line' });
    assert.equal(line.message, null);
    assert.equal(mastersOf(145).length, 1, 'the line came with the FIRST busy answer (the master answered busy: the precondition)');
    await player.advance({ mono: 151_000 });
    const card = await untilState(player, (s) => s.itemId === 145 && s.message, { timeout: 20_000, label: 'the card after 150 s of busy answers' });
    assert.equal(card.message.title, "Your Snacks server can't make this video right now");
  } finally {
    api.masterBusy(145, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

// ---- A master's `no_encoder` answer: the OFFLINE card ----

test('a master whose Original\'s init answers `no_encoder` (the master\'s 503 names it) shows "encoders are offline" while the picture waits, and after 150 s of those answers ends on the OFFLINE card — never the busy card\'s "can\'t make this video" copy', { skip, timeout: 90_000 }, async () => {
  await player.installClocks(); // the 150 s of the busy run, on the page's monotonic clock
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    api.masterBusy(122, { count: 1_000, holdMs: 300, reason: 'no_encoder' });
    await player.play(122, 0);
    const line = await untilState(player, (s) => s.itemId === 122 && s.loadingText, { timeout: 20_000, label: 'the line while the master waits' });
    assert.equal(line.message, null, 'no card at the first answers');
    assert.equal(line.loadingText.title, STATUS.offline.title, `the encoders-offline line (${JSON.stringify(line.loadingText)})`);
    assert.ok(api.rows('masterBusy').some((row) => api.session(row.sessionId)?.itemId === 122 && row.reason === 'no_encoder'), 'the master answered `no_encoder` (the precondition)');
    await player.advance({ mono: 151_000 });
    const card = await untilState(player, (s) => s.itemId === 122 && s.message, { timeout: 20_000, label: 'the card after 150 s of answers' });
    assert.equal(card.message.title, STATUS.offline.title, `the offline card (${JSON.stringify(card.message)})`);
    assert.doesNotMatch(card.message.title, /can't make this video/, 'not the busy card');
  } finally {
    api.masterBusy(122, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

// ---- A master's preparing wait: its line ends with it, and its card counts from the picture's wait ----

/** Every masterBusy answer the fake gave a title's sessions (answered ones). */
const masterAnswers = (itemId) => api.rows('masterBusy').filter((row) => row.answeredAt && api.session(row.sessionId)?.itemId === itemId);
const PREPARING_LINE = 'Preparing this part of the video…';

test('a viewer who pauses while the master is prepared gets the picture, paused, once it is served — and no "Preparing…" line left over it (the master\'s wait ends with its first fragment, not only when the element plays); Play then plays, no card', { skip, timeout: 90_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    api.masterBusy(123, { count: 2, holdMs: 300, reason: 'preparing', readyIn: 3 });
    await player.play(123, 0);
    await untilState(player, (s) => s.itemId === 123 && s.sessionId, { timeout: 20_000, label: 'the session made' });
    await player.toggle(); // the viewer pauses while the master is prepared
    await untilState(player, (s) => s.itemId === 123 && s.loadingText?.title === PREPARING_LINE, { timeout: 20_000, interval: 50, label: 'the preparing line' });
    await until(() => masterAnswers(123).length === 2, { timeout: 20_000, label: 'both preparing answers (the precondition)' });
    const ready = await untilState(player, (s) => s.itemId === 123 && s.firstFrame && s.paused && !s.elementPlaying && !s.loadingText, { timeout: 30_000, label: 'the picture ready behind the pause, no line left over it' });
    assert.equal(ready.message, null);
    await player.toggle();
    const playing = await untilState(player, (s) => s.itemId === 123 && (s.elementPlaying || s.message), { timeout: 20_000, label: 'playing on Play' });
    assert.equal(playing.message, null, 'no card');
  } finally {
    api.masterBusy(123, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

test('the master\'s preparing card counts its ten minutes from when the PICTURE started waiting, not from the preparing run — a prefetch answered `preparing` for ten minutes while the buffer played, then the session loaded again (the PIN pad\'s hold and its reload) and its master prepared: "Preparing…", never the card at once', { skip, timeout: 120_000 }, async () => {
  await player.installClocks(); // the ten minutes, on the page's monotonic clock
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    // From 0:20 on both renditions are being prepared (an hour's lead, no estimate): the first of those segments is asked as
    // a prefetch while the picture plays what is buffered before it — the preparing run begins with the picture playing.
    const preparing = { reason: 'preparing', leadMs: 3_600_000, estimate: false, answerAfterMs: 500, fromSegment: 10 };
    api.setCapacity(124, { orig: preparing, 360: preparing });
    await player.play(124, 0);
    await untilState(player, (st) => st.itemId === 124 && st.firstFrame && st.elementPlaying, { timeout: 30_000, label: 'playing' });
    await until(async () => (await player.state()).answers.some((x) => x.reason === 'preparing'), { timeout: 20_000, label: 'a prefetch answered preparing' });
    assert.equal((await player.state()).elementPlaying, true, 'the buffer still plays (the precondition)');
    await player.advance({ mono: 600_000 }); // ten minutes of that run
    assert.equal((await player.state()).message, null, 'no card while the picture plays (the loader\'s path)');
    // The profile's access renewed (what main.js does around the PIN pad: core/access.js) and the session loaded again: its
    // master is prepared now (the prefetch's rule lifted: the reload's segments are served).
    api.setCapacity(124, null);
    api.masterBusy(124, { count: 2, holdMs: 300, reason: 'preparing', readyIn: 3 });
    await app.page.evaluate(() => import('/js/core/access.js').then(({ access }) => { access.hold({ pin: true }); access.restore(); }));
    await until(() => masterAnswers(124).length >= 1, { timeout: 20_000, label: 'the reload\'s master prepared' });
    const line = await untilState(player, (s) => s.itemId === 124 && (s.message || s.loadingText?.title === PREPARING_LINE), { timeout: 20_000, interval: 50, label: 'the preparing line (or a card)' });
    assert.equal(line.message, null, `no card: the picture has waited seconds, not ten minutes (${JSON.stringify(line.message)})`);
    await until(() => masterAnswers(124).length >= 2, { timeout: 20_000, label: 'both preparing answers of the reload' });
    const back = await untilState(player, (s) => s.itemId === 124 && (s.message || (s.firstFrame && s.elementPlaying)), { timeout: 30_000, label: 'playing once the master is served (or a card)' });
    assert.equal(back.message, null, `no card at all (${JSON.stringify(back.message)})`);
  } finally {
    api.setCapacity(124, null);
    api.masterBusy(124, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

// ---- The master's first answer is heard ----

test('the master\'s FIRST `preparing` answer brings its line — never the second one, and never "Waiting for your Snacks server" before it (hls.js\'s own master policy would ask the first 503 again without a word: the line would come 6 s late, after the generic one)', { skip, timeout: 90_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  const titles = new Set();
  const note = (s) => { if (s.loadingText?.title) titles.add(s.loadingText.title); return s; };
  try {
    // As a real server does: it holds each master for its 5 s bound and answers `preparing` with no estimate (Retry-After 1).
    api.masterBusy(125, { count: 2, holdMs: 5_000, reason: 'preparing' });
    await player.play(125, 0);
    await untilState(player, (s) => note(s).itemId === 125 && (s.message || s.loadingText?.title === PREPARING_LINE), { timeout: 30_000, interval: 50, label: 'the preparing line (or a card)' });
    const heard = masterAnswers(125).length;
    assert.equal(heard, 1, `the line came with the FIRST master answer (${heard} answered when it came)`);
    const st = await untilState(player, (s) => note(s).itemId === 125 && ((s.firstFrame && s.elementPlaying) || s.message), { timeout: 30_000, interval: 50, label: 'playing once the master is served (or a card)' });
    assert.equal(st.message, null, `no card (${JSON.stringify(st.message)})`);
    assert.equal(masterAnswers(125).length, 2, 'both masters were answered `preparing` (the precondition)');
    assert.ok(mastersOf(125).every((row) => row.reason === 'preparing'));
    assert.deepEqual([...titles], [PREPARING_LINE], `only the preparing line while the master was prepared (${[...titles].join(' | ')})`);
  } finally {
    api.masterBusy(125, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

// ---- The audio rendition apart (the stub's separate `EXT-X-MEDIA TYPE=AUDIO`) and the master's preparing wait against the
// slow-link meter ----

test('with the audio rendition apart, a seek into a part whose PICTURE is being prepared keeps "Preparing this part of the video…" while the audio fragment of that place buffers — an audio fragment never ends the picture\'s wait (its line and run); played once the picture is served', { skip, timeout: 120_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  api.setAudioRendition(173, true, { delayMs: 1200 }); // its audio answered after the picture's first answer
  try {
    await player.play(173, 0);
    await untilState(player, (s) => s.itemId === 173 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    const id = (await player.state()).sessionId;
    assert.ok(api.rows('audio', id).length > 0, 'its audio comes from the separate rendition (the precondition)');
    const preparing = { reason: 'preparing', leadMs: 3_600_000, answerAfterMs: 0, fromSegment: 20 };
    api.setCapacity(173, { orig: preparing, 360: preparing });
    const asked = api.rows('audio', id).length;
    await player.seekTo(50); // segment 25: its picture is being prepared, its audio is not
    await untilState(player, (s) => s.itemId === 173 && s.loadingText?.title === PREPARING_LINE, { timeout: 20_000, interval: 50, label: 'the line for the picture\'s wait' });
    // Every frame from the line on, across the audio fragment's answer and append: one sample 600 ms after it would miss a
    // line ended by the fragment and set again by the picture's next `preparing` answer a moment later.
    await app.page.evaluate(() => {
      const samples = [];
      globalThis.__preparingSamples = samples;
      const take = () => { if (globalThis.__preparingSamples === samples) samples.push({ title: globalThis.snacksPlayerDebug.state.loadingText?.title ?? null, run: globalThis.snacksPlayerDebug.preparingRun }); };
      const frame = () => { take(); if (globalThis.__preparingSamples === samples) requestAnimationFrame(frame); };
      requestAnimationFrame(frame);
      globalThis.__preparingSamplesTimer = setInterval(take, 16); // a throttled frame clock still samples
    });
    await until(() => api.rows('audio', id).slice(asked).some((row) => row.answeredAt && /\/2[45]\.m4s$/.test(row.path)), { timeout: 15_000, label: 'the audio fragment of that place answered' });
    await sleep(600); // appended and buffered by hls.js
    const samples = await app.page.evaluate(() => { const taken = globalThis.__preparingSamples; globalThis.__preparingSamples = null; clearInterval(globalThis.__preparingSamplesTimer); return taken; });
    assert.ok(samples.length >= 30, `sampled every frame (${samples.length})`);
    const off = samples.filter((sample) => sample.title !== PREPARING_LINE);
    assert.deepEqual(off, [], `the line never left while the picture waited (${samples.length} samples)`);
    // … nor did its run start again (the preparing card's ten minutes count from the run's first answer).
    const runs = [...new Set(samples.map((sample) => sample.run))];
    assert.equal(runs.length, 1, `the preparing run's start unchanged across the audio fragment (${JSON.stringify(runs)})`);
    assert.ok(Number.isFinite(runs[0]), 'a run in progress');
    const st = await player.state();
    assert.equal(st.loadingText?.title, PREPARING_LINE, `the line stays while the picture waits (${JSON.stringify(st.loadingText)})`);
    assert.equal(st.message, null);
    api.setCapacity(173, null);
    const back = await untilState(player, (s) => s.itemId === 173 && (s.message || (s.elementPlaying && !s.loadingText)), { timeout: 40_000, label: 'playing once the picture is served' });
    assert.equal(back.message, null, 'no card');
  } finally {
    api.setCapacity(173, null);
    api.setAudioRendition(173, false);
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

test('a master\'s `preparing` answer excuses the picture\'s wait from the slow-link meter — mid-title, past the reload\'s 15 s, after a pause and Play made a wait that counted: from that answer on it is the server\'s (`by: capacity`), never the link\'s', { skip, timeout: 120_000 }, async () => {
  await player.installClocks();
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  try {
    await player.play(174, 0);
    await untilState(player, (s) => s.itemId === 174 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    // The session loads again (the PIN pad's hold and its reload): its master is held 6 s, then answered `preparing`.
    api.masterBusy(174, { count: 2, holdMs: 6000, reason: 'preparing', readyIn: 30 });
    await app.page.evaluate(() => import('/js/core/access.js').then(({ access }) => { access.hold({ pin: true }); access.restore(); }));
    await untilState(player, (s) => s.stall?.current, { timeout: 5000, interval: 25, label: 'the reload\'s wait (excused: a start)' });
    await player.advance({ mono: 15_100 }); // past the reload's 15 s (MEDIA_BUSY_MS)
    await player.toggle(); // the viewer pauses: that wait ends
    await untilState(player, (s) => s.paused, { timeout: 3000, interval: 25, label: 'paused' });
    await player.toggle(); // and plays: a new wait, nothing to excuse it yet (no answer, no seek, no fresh load)
    const counting = await untilState(player, (s) => s.stall?.current, { timeout: 3000, interval: 25, label: 'the new wait' });
    assert.equal(masterAnswers(174).length, 0, 'the master not answered yet (the precondition)');
    assert.equal(counting.stall.current.excused, false, `a counting wait (the precondition): ${JSON.stringify(counting.stall.current)}`);
    await until(() => masterAnswers(174).length >= 1, { timeout: 15_000, label: 'the master\'s first `preparing` answer' });
    const excused = await untilState(player, (s) => s.loadingText?.title === PREPARING_LINE, { timeout: 5000, interval: 25, label: 'its line' });
    assert.deepEqual([excused.stall.current?.excused, excused.stall.current?.by], [true, 'capacity'], `the server's wait from its answer on (${JSON.stringify(excused.stall.current)})`);
    assert.equal(excused.stall.tally.ms, 0, 'nothing counted for the link');
  } finally {
    api.masterBusy(174, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

// ---- The picture's wait outlives the element's 'playing' ----

/** Samples the line, the ring and the picture's wait (debug) on every frame (and every 16 ms, for a throttled frame clock)
 *  until `stop()`; `mark(tag)` takes one at once, tagged. */
async function sampleEveryFrame(page, key) {
  await page.evaluate((name) => {
    const samples = [];
    globalThis[name] = samples;
    const take = (tag = null) => {
      if (globalThis[name] !== samples) return;
      const d = globalThis.snacksPlayerDebug;
      const wait = d.pictureWait;
      samples.push({ tag, title: d.state.loadingText?.title ?? null, text: d.state.loadingText?.text ?? null, ring: Boolean(d.state.buffering), from: wait?.from ?? null, hold: Boolean(wait?.hold), run: d.preparingRun });
    };
    globalThis[`${name}Take`] = take;
    const frame = () => { take(); if (globalThis[name] === samples) requestAnimationFrame(frame); };
    requestAnimationFrame(frame);
    globalThis[`${name}Timer`] = setInterval(take, 16);
  }, key);
  return () => page.evaluate((name) => { const taken = globalThis[name]; globalThis[name] = null; clearInterval(globalThis[`${name}Timer`]); return taken; }, key);
}

test('the element\'s \'canplay\' and \'playing\' while the picture is still being prepared — the audio rendition\'s fragment of that place buffered, nothing playable at the playhead — keep the ring and "Preparing this part of the video…" on every frame (never a frozen frame with no line); both go once the picture is served and plays', { skip, timeout: 120_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  api.setAudioRendition(196, true, { delayMs: 1200 }); // its audio answered after the picture's first answer
  // From 0:40 on the picture is being prepared (an hour's lead): set before the play, so no segment of it is buffered early.
  const preparing = { reason: 'preparing', leadMs: 3_600_000, answerAfterMs: 0, fromSegment: 20 };
  api.setCapacity(196, { orig: preparing, 360: preparing });
  try {
    await player.play(196, 0);
    await untilState(player, (s) => s.itemId === 196 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    const id = (await player.state()).sessionId;
    assert.ok(api.rows('audio', id).length > 0, 'its audio comes from the separate rendition (the precondition)');
    const asked = api.rows('audio', id).length;
    await player.seekTo(50); // segment 25: its picture is being prepared, its audio is not
    await untilState(player, (s) => s.itemId === 196 && s.loadingText?.title === PREPARING_LINE, { timeout: 20_000, interval: 50, label: 'the line for the picture\'s wait' });
    const stop = await sampleEveryFrame(app.page, '__framesA');
    await until(() => api.rows('audio', id).slice(asked).some((row) => row.answeredAt && /\/2[45]\.m4s$/.test(row.path)), { timeout: 15_000, label: 'the audio fragment of that place answered' });
    await sleep(600); // appended and buffered by hls.js
    // What the element can do here (the audio fragment's 'healthy' → play() → 'playing', which must not clear the line): it
    // says so here, deterministically, with the picture still missing at the playhead.
    const said = await app.page.evaluate(() => {
      const v = document.querySelector('video.player-video');
      const at = v.currentTime;
      let ahead = 0;
      for (let i = 0; i < v.buffered.length; i += 1) if (v.buffered.start(i) <= at + 0.1 && v.buffered.end(i) > at) ahead = v.buffered.end(i) - at;
      for (const type of ['canplay', 'playing']) { v.dispatchEvent(new Event(type)); globalThis.__framesATake(type); }
      return { at, ahead, readyState: v.readyState };
    });
    assert.ok(said.ahead < 0.5, `nothing playable at the playhead (the precondition): ${JSON.stringify(said)}`);
    await sleep(600);
    const samples = await stop();
    assert.ok(samples.length >= 30, `sampled every frame (${samples.length})`);
    const off = samples.filter((sample) => sample.title !== PREPARING_LINE || !sample.ring);
    assert.deepEqual(off, [], `the line and the ring never left while the picture waited (${samples.length} samples)`);
    assert.equal([...new Set(samples.map((sample) => sample.run))].length, 1, 'the preparing run unchanged');
    // (Secondary — the decision point, not a control: the element's 'playing' began the picture's hold.)
    assert.ok(samples.some((sample) => sample.tag === 'playing' && sample.hold && sample.from === 'video'), 'the hold began at \'playing\'');
    api.setCapacity(196, null);
    const back = await untilState(player, (s) => s.itemId === 196 && (s.message || (s.elementPlaying && !s.loadingText && s.t > 50.5)), { timeout: 40_000, label: 'playing once the picture is served' });
    assert.equal(back.message, null, 'no card');
    const settled = await until(() => app.page.evaluate(() => { const d = globalThis.snacksPlayerDebug; return !d.state.buffering && !d.pictureWait?.hold ? true : null; }), { timeout: 5000, label: 'the ring and the hold gone once the picture plays' });
    assert.equal(settled, true);
  } finally {
    api.setCapacity(196, null);
    api.setAudioRendition(196, false);
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

test('the audio rendition answered `preparing` after the picture — its fragment, served a moment later, never ends the PICTURE\'s wait (the wait stays the picture\'s, not the latest answer\'s kind, or the audio fragment would clear the line until the picture\'s next answer); the line counts the picture\'s estimate, not the audio\'s smaller one (the standing-estimate rule)', { skip, timeout: 120_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream, whose ladder has the Original
  // The audio of 0:50 on: answered `preparing` (5 s) once, 1.2 s after the picture's answer, then served (Retry-After 3).
  api.setAudioRendition(197, true, { delayMs: 1200, preparing: { count: 1, fromSegment: 25, readyIn: 5 } });
  // The picture from 0:40 on: a 90 s lead (estimate ~85 s at the seek; Retry-After 10: its next answer ~10 s later).
  const preparing = { reason: 'preparing', leadMs: 90_000, answerAfterMs: 0, fromSegment: 20 };
  api.setCapacity(197, { orig: preparing, 360: preparing });
  try {
    await player.play(197, 0);
    await untilState(player, (s) => s.itemId === 197 && s.firstFrame && s.elementPlaying, { timeout: 30_000, label: 'playing' });
    const id = (await player.state()).sessionId;
    const asked = api.rows('audio', id).length;
    await player.seekTo(50); // segment 25: the picture and (once) the audio are being prepared
    await untilState(player, (s) => s.itemId === 197 && s.loadingText?.title === PREPARING_LINE, { timeout: 20_000, interval: 50, label: 'the line for the picture\'s wait' });
    const stop = await sampleEveryFrame(app.page, '__framesB');
    const audioRows = () => api.rows('audio', id).slice(asked).filter((row) => /\/2[45]\.m4s$/.test(row.path));
    const prepared = await until(() => audioRows().find((row) => row.reason === 'preparing' && row.answeredAt) ?? null, { timeout: 15_000, label: 'the audio\'s own `preparing` answer' });
    const heard = await untilState(player, (s) => s.answers.some((answer) => answer.kind === 'audio' && answer.reason === 'preparing'), { timeout: 5000, interval: 25, label: 'the player heard it' });
    // The picture's estimate still stands (~85 s), the audio's 5 s is not the line's figure.
    const figure = Number(/^About (\d+) s$/.exec(heard.loadingText?.text ?? '')?.[1]);
    assert.ok(figure >= 60, `the line counts the picture's estimate, not the audio's 5 s (${JSON.stringify(heard.loadingText)})`);
    // That same fragment served after its answer (an earlier one of the new place may have been served before it).
    await until(() => audioRows().some((row) => row.path === prepared.path && !row.reason && row.answeredAt > prepared.answeredAt), { timeout: 15_000, label: 'the audio fragment served' });
    // Appended and buffered by hls.js: the audio's 'healthy' — sampled for 4 s more while the picture still waits (its next answer
    // is ~10 s away), so a wait ended by the audio fragment shows as frames without the line (600 ms is too short to catch it).
    await sleep(4000);
    const pictureAnswers = api.rows('capacity', id).filter((row) => row.variant !== 'audio' && row.answeredAt).length;
    const samples = await stop();
    assert.ok(samples.length >= 30, `sampled every frame (${samples.length})`);
    const off = samples.filter((sample) => sample.title !== PREPARING_LINE);
    assert.deepEqual(off, [], `the line never left while the picture waited (${samples.length} samples, ${pictureAnswers} picture answers)`);
    // (Secondary — the decision point, not a control: from the audio's answer on, the wait stayed the picture's.)
    assert.ok(samples.every((sample) => sample.from === 'video'), `the wait stayed the picture's (${[...new Set(samples.map((sample) => sample.from))].join(', ')})`);
    api.setCapacity(197, null);
    const back = await untilState(player, (s) => s.itemId === 197 && (s.message || (s.elementPlaying && !s.loadingText && s.t > 50.5)), { timeout: 40_000, label: 'playing once the picture is served' });
    assert.equal(back.message, null, 'no card');
  } finally {
    api.setCapacity(197, null);
    api.setAudioRendition(197, false);
    api.setPreferences({ audioLanguage: null });
    await player.close();
  }
});

test('BEFORE the first frame (the owner\'s call): a master prepared for minutes before any picture — after 10 s of its answered line the loading screen offers Back alone, NOT focused: OK never quits the film; the first arrow press (a desktop key; the remote\'s D-pad through CDP) focuses Back with no other stop; Enter on it, Escape and the remote\'s GoBack each leave the player', { skip, timeout: 180_000 }, async () => {
  api.setPreferences({ audioLanguage: 'fre' }); // the AC-3 track: a Direct Stream whose master names its Original
  const cdp = await app.page.context().newCDPSession(app.page);
  const press = async (key, code, vk) => {
    await cdp.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk });
    await cdp.send('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode: vk, nativeVirtualKeyCode: vk });
  };
  const keyOf = () => app.page.evaluate(() => document.activeElement?.dataset?.focusKey ?? document.activeElement?.tagName ?? null);
  const row = () => app.page.evaluate(() => [...document.querySelectorAll('.player-loading .player-wait-actions button')].map((b) => ({ key: b.dataset.focusKey, primary: b.classList.contains('btn-primary'), entry: b.hasAttribute('data-focus-entry'), autofocus: b.hasAttribute('data-autofocus'), visible: b.checkVisibility?.() ?? true })));
  try {
    for (const [leg, tv, arrow, leave] of [['desktop: Enter on Back', false, 'page', 'enter'], ['remote: Escape', true, 'cdp', 'escape'], ['remote: GoBack', true, 'cdp', 'goback']]) {
      api.masterBusy(175, { count: 200, holdMs: 1000, reason: 'preparing' }); // no figure: no number
      await app.page.evaluate((on) => { if (on) document.documentElement.setAttribute('data-tv', ''); else document.documentElement.removeAttribute('data-tv'); document.documentElement.dataset.input = 'keyboard'; }, tv);
      await player.play(175, 0);
      const line = await untilState(player, (s) => s.itemId === 175 && s.loadingText?.title === 'Preparing this part of the video…', { timeout: 20_000, interval: 50, label: `${leg}: the line before any picture` });
      assert.equal(line.firstFrame, false, `${leg}: before the first frame`);
      await until(async () => (await row()).length === 1, { timeout: 16_000, interval: 50, label: `${leg}: Back on the loading screen after 10 s` });
      assert.deepEqual(await row(), [{ key: 'player:wait-back', primary: true, entry: true, autofocus: false, visible: true }], `${leg}: Back alone, visible, not focused by itself`);
      assert.notEqual(await keyOf(), 'player:wait-back', `${leg}: the focus is not on Back`);
      // OK with nothing focused: never quits.
      if (tv) await press('Enter', 'Enter', 13); else await app.page.keyboard.press('Enter');
      await sleep(500);
      assert.equal((await player.state()).open, true, `${leg}: OK did not quit the film`);
      assert.notEqual(await keyOf(), 'player:wait-back', `${leg}: OK did not move the focus onto Back`);
      // The first arrow press: Back, no other stop on the way.
      await app.page.evaluate(() => {
        const keys = [];
        globalThis.__playerFocusFrames = keys;
        const frame = () => { if (globalThis.__playerFocusFrames !== keys) return; keys.push(document.activeElement?.dataset?.focusKey ?? document.activeElement?.tagName ?? null); requestAnimationFrame(frame); };
        requestAnimationFrame(frame);
      });
      if (arrow === 'cdp') await press('ArrowDown', 'ArrowDown', 40); else await app.page.keyboard.press('ArrowDown');
      await until(async () => (await keyOf()) === 'player:wait-back', { timeout: 2000, interval: 16, label: `${leg}: the first arrow press focuses Back` });
      await sleep(250);
      const stops = [...new Set(await app.page.evaluate(() => { const taken = globalThis.__playerFocusFrames; globalThis.__playerFocusFrames = null; return taken; }))];
      assert.deepEqual(stops.filter((key) => key !== 'player:wait-back' && /^player:/.test(key ?? '')), [], `${leg}: no other control lit on the way (${JSON.stringify(stops)})`);
      assert.equal((await player.state()).open, true);
      if (leave === 'enter') await app.page.keyboard.press('Enter');
      else if (leave === 'escape') await press('Escape', 'Escape', 27);
      else await press('GoBack', 'BrowserBack', 166);
      await untilState(player, (s) => !s.open, { timeout: 5000, interval: 25, label: `${leg}: the player closed` });
      api.masterBusy(175, { count: 0 });
      await sleep(500);
    }
  } finally {
    api.masterBusy(175, { count: 0 });
    api.setPreferences({ audioLanguage: null });
    await app.page.evaluate(() => { document.documentElement.removeAttribute('data-tv'); delete document.documentElement.dataset.input; }).catch(() => {});
    await cdp.detach().catch(() => {});
    await player.close();
  }
});
