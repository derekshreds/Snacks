// What the player says while it waits for the server, and the restart bridge (player/status-model.js):
// two sentence-case lines (what happens, what to expect), always "your Snacks server", no " · " joins; the line under
// the ring only while the picture waits; a restart keeps playing the buffer and switches when it is low.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  STATUS, createBusyStatus, spoken, statusLines, busyLine, canBridge, switchDue, probeDelayMs,
  BRIDGE_MIN_S, SWITCH_AHEAD_S, BUSY_FRESH_MS, WAIT_ACTIONS_MS, RECONNECT_GIVE_UP_MS, preparingStatus, PREPARING_CARD_MS, sameStatus,
} from '../../renderer/js/player/status-model.js';
import { classifyCreateError } from '../../renderer/js/player/recovery.js';

test('copy: two calm lines, sentence case, "your Snacks server", never joined with " · "', () => {
  const all = [...Object.values(STATUS), createBusyStatus(18)];
  for (const status of all) {
    for (const line of [status.title, status.text].filter(Boolean)) {
      assert.doesNotMatch(line, / · /, line);
      assert.match(line, /^[A-Z]/, `sentence case: ${line}`);
      assert.doesNotMatch(line, /\byour server\b/i, `always "your Snacks server": ${line}`);
    }
  }
  assert.deepEqual(STATUS.restarting, { title: 'Your Snacks server is restarting', text: 'Playback continues by itself' });
  assert.equal(STATUS.capacity.title, 'Waiting for your Snacks encoders', 'true whether they are busy or offline (the server does not say yet)');
  assert.deepEqual(createBusyStatus(18), { title: 'Your Snacks server is busy', text: 'Trying again in 18 s' });
  assert.equal(spoken(STATUS.restarting), 'Your Snacks server is restarting. Playback continues by itself.');
  assert.equal(spoken(STATUS.starting), 'Starting.');
  assert.equal(spoken(null), '');
  assert.deepEqual(statusLines('Starting…'), { title: 'Starting…', text: null });
  assert.deepEqual(statusLines(STATUS.away), STATUS.away);
  assert.equal(statusLines(null), null);
});

test('the line under the ring: only while the picture waits, never over a card or another state\'s line', () => {
  const now = 100_000;
  assert.equal(busyLine({ buffering: false, busy: { kind: 'capacity', at: now } , now }), null, 'a buffer playing goes without a word');
  assert.equal(busyLine({ buffering: true, blocked: true, busy: { kind: 'capacity', at: now }, now }), null, 'a card or a held reconnect owns it');
  assert.equal(busyLine({ buffering: true, busy: { kind: 'capacity', at: now }, now }), STATUS.capacity);
  assert.equal(busyLine({ buffering: true, busy: { kind: 'unreachable', at: now }, now }), STATUS.unreachable);
  assert.equal(busyLine({ buffering: true, busy: { kind: 'capacity', at: now - BUSY_FRESH_MS }, now }), null, 'an old answer explains nothing');
  assert.equal(busyLine({ buffering: true, long: true, now }), STATUS.wait, 'a long wait before any answer');
  const countdown = createBusyStatus(5);
  assert.equal(busyLine({ buffering: true, current: countdown, own: null, busy: { kind: 'capacity', at: now }, now }), null, 'the create countdown is left alone');
  assert.equal(busyLine({ buffering: true, current: STATUS.wait, own: STATUS.wait, busy: { kind: 'capacity', at: now }, now }), STATUS.capacity, 'its own line moves on');
  assert.equal(busyLine({ buffering: true, current: STATUS.capacity, own: STATUS.capacity, busy: { kind: 'capacity', at: now }, now }), null, 'already up');
  assert.equal(busyLine({ buffering: true, bridge: STATUS.restarting, busy: { kind: 'capacity', at: now }, now }), STATUS.restarting, 'a bridged restart whose buffer ran dry');
});

test('restart bridge: keep playing from 4 s buffered (HLS only), switch once the buffer is down to 4 s or a seek left it', () => {
  assert.equal(BRIDGE_MIN_S, 4);
  assert.equal(canBridge({ kind: 'hls', bufferAhead: 23.1 }), true, '23 s buffered: play it (holding the frame froze for 35 s)');
  assert.equal(canBridge({ kind: 'hls', bufferAhead: 2 }), false, 'too little: hold the frame and say so at once');
  assert.equal(canBridge({ kind: 'native', bufferAhead: 30 }), false, 'Direct Play reads ranges of the gone session');
  assert.equal(canBridge({ kind: 'hls', bufferAhead: 30, ended: true }), false);
  assert.equal(switchDue({ bufferAhead: 20 }), false, 'the new session waits in the wings');
  assert.equal(switchDue({ bufferAhead: SWITCH_AHEAD_S }), true);
  assert.equal(switchDue({ bufferAhead: 0 }), true);
  assert.equal(switchDue({ bufferAhead: 20, seeking: true }), true, 'a seek out of the buffer loads the new session at once');
});

test('waiting for the server: a GET /server every ~2 s (±20 %), "Try now" after 10 s, the card after 3 min', () => {
  assert.equal(probeDelayMs(() => 0), 1600);
  assert.equal(probeDelayMs(() => 0.5), 2000);
  assert.equal(probeDelayMs(() => 0.999999), 2400);
  assert.equal(WAIT_ACTIONS_MS, 10_000);
  assert.equal(RECONNECT_GIVE_UP_MS, 180_000);
});

// ---- The capacity reasons (`preparing` among them) -----------------------------------------------------------------

test('preparing: "Preparing this part of the video…" with the server\'s estimate counted down, no number without one; its card after 10 min', () => {
  assert.deepEqual(preparingStatus(40), { title: 'Preparing this part of the video…', text: 'About 40 s' });
  assert.deepEqual(preparingStatus(40, 12_400), { title: 'Preparing this part of the video…', text: 'About 28 s' });
  assert.deepEqual(preparingStatus(5, 9_000), { title: 'Preparing this part of the video…', text: 'About 1 s' }, 'never below 1 while it is still prepared');
  assert.deepEqual(preparingStatus(null), { title: 'Preparing this part of the video…', text: null }, 'no estimate: no number');
  assert.equal(PREPARING_CARD_MS, 600_000);
  const busy = { kind: 'preparing', reason: 'preparing', at: 1000, readyInSeconds: 30 };
  assert.deepEqual(busyLine({ buffering: true, busy, now: 6000 }), { title: 'Preparing this part of the video…', text: 'About 25 s' });
  assert.equal(busyLine({ buffering: false, busy, now: 6000 }), null, 'only while the picture waits');
  const shown = busyLine({ buffering: true, busy, now: 6000 });
  assert.equal(busyLine({ buffering: true, busy, now: 6400, current: shown, own: shown }), null, 'the same second: nothing to change');
  assert.ok(sameStatus(shown, { ...shown }));
  assert.notEqual(busyLine({ buffering: true, busy, now: 7000, current: shown, own: shown }), null, 'the next second: the countdown moves');
  assert.equal(spoken(preparingStatus(null)), 'Preparing this part of the video.');
});

test('reasons: no encoder online reads "encoders are offline", at create and while playing; busy and no reason stay "busy"', () => {
  assert.deepEqual(createBusyStatus(5, undefined, 'no_encoder'), { title: "Your Snacks server's encoders are offline", text: 'Trying again in 5 s' });
  assert.deepEqual(createBusyStatus(5, undefined, 'busy'), { title: 'Your Snacks server is busy', text: 'Trying again in 5 s' });
  assert.deepEqual(createBusyStatus(5), { title: 'Your Snacks server is busy', text: 'Trying again in 5 s' }, 'an older server: as before');
  assert.equal(busyLine({ buffering: true, busy: { kind: 'capacity', reason: 'no_encoder', at: 0 }, now: 1 }), STATUS.offline);
  assert.equal(busyLine({ buffering: true, busy: { kind: 'capacity', reason: 'busy', at: 0 }, now: 1 }), STATUS.capacity);
  assert.equal(busyLine({ buffering: true, busy: { kind: 'capacity', at: 0 }, now: 1 }), STATUS.capacity);
  const error = (body) => ({ code: 'capacity', retryAfterSeconds: 5, body: { error: 'capacity', retryAfterSeconds: 5, ...body } });
  assert.deepEqual(classifyCreateError(error({ reason: 'no_encoder' })), { kind: 'capacity', retryAfterSeconds: 5, reason: 'no_encoder' });
  assert.deepEqual(classifyCreateError(error({ reason: 'busy' })), { kind: 'capacity', retryAfterSeconds: 5, reason: 'busy' });
  assert.deepEqual(classifyCreateError(error({})), { kind: 'capacity', retryAfterSeconds: 5 });
  assert.deepEqual(classifyCreateError({ code: 'too_many_attempts', retryAfterSeconds: 3, body: { reason: 'busy' } }), { kind: 'capacity', retryAfterSeconds: 3 }, 'a 429 has no capacity reason');
});

test('waitEndedBy: a wait ends with a fragment of what was waiting — the picture\'s (`main`) for a video wait and for a master\'s (a separate audio rendition\'s fragment buffers while the picture still waits); an audio wait with an audio fragment; no wait, or a fragment the engine does not name, ends it', async () => {
  const { waitEndedBy } = await import('../../renderer/js/player/status-model.js');
  assert.equal(waitEndedBy('master', 'audio'), false, 'the master was served, but the picture still waits');
  assert.equal(waitEndedBy('master', 'subtitle'), false);
  assert.equal(waitEndedBy('master', 'main'), true, 'the picture flows');
  assert.equal(waitEndedBy('video', 'audio'), false, 'an audio fragment never ends a video wait');
  assert.equal(waitEndedBy('video', 'main'), true);
  assert.equal(waitEndedBy('audio', 'audio'), true);
  assert.equal(waitEndedBy('audio', 'main'), false, 'nor the other way round');
  assert.equal(waitEndedBy(null, 'audio'), true, 'no wait');
  assert.equal(waitEndedBy('master', null), true, 'a fragment the engine does not name (a Direct Play file\'s progress)');
});

// ---- The picture's wait outlives the element's 'playing'; the link's line; the preparing overrun; the wait's row ----

test('a long wait whose fragment answered (headers in) and trickles in says the connection is slow — "Lowering the quality…" on a ladder Auto can step down, the single-variant line when it cannot; "Waiting for your Snacks server" only for a server that has not answered', () => {
  const now = 100_000;
  const lower = busyLine({ buffering: true, long: true, link: 'lower', now });
  assert.deepEqual(lower, { title: 'Your connection is slower than this quality needs', text: 'Lowering the quality to keep playing' }, 'the link, not the server (the live run said "Waiting for your Snacks server" with the bytes trickling)');
  assert.deepEqual(busyLine({ buffering: true, long: true, link: 'slow', now }), { title: 'Your connection is slower than this video needs', text: 'Playback continues as it arrives' }, 'no lower rung (locked, or the bottom one)');
  assert.equal(busyLine({ buffering: true, long: true, link: null, now }), STATUS.wait, 'no answer yet: the server\'s wait');
  assert.equal(busyLine({ buffering: true, link: 'lower', now }), null, 'not before the wait has gone long (a short wait goes without a word)');
  assert.deepEqual(busyLine({ buffering: true, current: STATUS.wait, own: STATUS.wait, link: 'lower', now }), lower, 'the server\'s line already up becomes the link\'s once the bytes trickle');
  assert.equal(busyLine({ buffering: true, long: true, link: 'lower', busy: { kind: 'capacity', at: now }, now }), STATUS.capacity, 'a fresh 503 still names the server\'s wait');
  assert.equal(busyLine({ buffering: false, long: true, link: 'lower', now }), null, 'only while the picture waits');
  for (const line of [lower.title, lower.text]) assert.match(line, /^[A-Z]/);
});

test('a preparing run that has gone PREPARING_OVERRUN_MS past what it first promised drops the number — "Taking longer than usual…" — although each answer re-anchors "About 40 s"; before that, the countdown; no figure, no number', () => {
  // Live (Ready-In 40 on every answer): "About 39 s" at 30 s and again at 2 min. The run's first answer at 6 s promised 46 s.
  const due = 46_000;
  const answer = (at) => ({ kind: 'preparing', reason: 'preparing', at, readyInSeconds: 40, due });
  assert.deepEqual(busyLine({ buffering: true, busy: answer(36_000), now: 36_500 }), { title: 'Preparing this part of the video…', text: 'About 40 s' }, 'within the margin: the server\'s figure');
  assert.deepEqual(busyLine({ buffering: true, busy: answer(120_000), now: 120_500 }), { title: 'Preparing this part of the video…', text: 'Taking longer than usual…' }, '74 s past the promise: no number');
  assert.deepEqual(busyLine({ buffering: true, busy: answer(60_000), now: 66_000 }).text, 'Taking longer than usual…', 'from 20 s past it');
  assert.deepEqual(busyLine({ buffering: true, busy: answer(60_000), now: 65_900 }).text, 'About 35 s', '19.9 s past it: still the figure');
  assert.deepEqual(busyLine({ buffering: true, busy: { kind: 'preparing', at: 290_000, readyInSeconds: null, due: null }, now: 300_000 }), { title: 'Preparing this part of the video…', text: null }, 'no figure ever: no number, no "longer than usual"');
  assert.deepEqual(preparingStatus(40, 0, true), { title: 'Preparing this part of the video…', text: 'Taking longer than usual…' });
  assert.equal(spoken(preparingStatus(40, 0, true)), 'Preparing this part of the video. Taking longer than usual.');
});

test('preparingDue: the run\'s first figure sets the promise, its companions (within PREPARING_FORM_MS of the run\'s start) may move it later, any later answer only nearer; no figure keeps it', async () => {
  const { preparingDue, preparingOverrun, PREPARING_OVERRUN_MS, PREPARING_FORM_MS } = await import('../../renderer/js/player/status-model.js');
  assert.equal(PREPARING_OVERRUN_MS, 20_000);
  assert.equal(PREPARING_FORM_MS, 3000, 'player.js\'s standing-estimate window');
  const first = preparingDue(null, { at: 6000, estimate: 40, runAt: 6000 });
  assert.equal(first, 46_000);
  assert.equal(preparingDue(first, { at: 7000, estimate: 41, runAt: 6000 }), 48_000, 'the init and its segment a moment apart: the line\'s later figure');
  assert.equal(preparingDue(first, { at: 16_000, estimate: 40, runAt: 6000 }), 46_000, 'a later poll re-anchoring upward does not move it');
  assert.equal(preparingDue(first, { at: 16_000, estimate: 10, runAt: 6000 }), 26_000, 'progress brings it nearer');
  assert.equal(preparingDue(first, { at: 16_000, estimate: null, runAt: 6000 }), 46_000, 'an answer with no figure keeps it');
  assert.equal(preparingDue(null, { at: 16_000, estimate: null, runAt: 6000 }), null, 'no figure yet');
  assert.equal(preparingDue(null, { at: 30_000, estimate: 30, runAt: 6000 }), 60_000, 'the first figure of a run that had none (the index read, then a decode)');
  assert.equal(preparingOverrun(46_000, 66_000), true);
  assert.equal(preparingOverrun(46_000, 65_999), false);
  assert.equal(preparingOverrun(null, 1e9), false);
});

test('the element\'s \'playing\' ends the picture\'s wait only once the picture flows — a main fragment since the wait began, data at the playhead, or the playhead moving; any other wait as before. An audio answer after the picture\'s leaves the wait the picture\'s', async () => {
  const { playingEndsWait, waitFrom, pictureKind, PLAYHEAD_MOVED_S, PICTURE_AHEAD_S } = await import('../../renderer/js/player/status-model.js');
  const held = { waitedFor: 'video', waitAt: 1000, mainBufferedAt: 400, aheadS: 0, movedS: 0 };
  assert.equal(playingEndsWait(held), false, 'the audio fragment played the element; the picture is still prepared (its line stays up meanwhile)');
  assert.equal(playingEndsWait({ ...held, waitedFor: 'master' }), false, 'a master\'s wait is the picture\'s too');
  assert.equal(playingEndsWait({ ...held, mainBufferedAt: 1000 }), true, 'a main fragment since the wait began');
  assert.equal(playingEndsWait({ ...held, mainBufferedAt: null }), false, 'none ever');
  assert.equal(playingEndsWait({ ...held, waitAt: null }), false, 'a wait whose start is unknown ends by the picture itself');
  assert.equal(playingEndsWait({ ...held, aheadS: PICTURE_AHEAD_S }), true, 'audio and picture at the playhead (a seek inside the buffer while a prefetch is prepared)');
  assert.equal(playingEndsWait({ ...held, aheadS: 0.4 }), false);
  assert.equal(playingEndsWait({ ...held, movedS: PLAYHEAD_MOVED_S }), true, 'the playhead moves: it plays');
  assert.equal(playingEndsWait({ ...held, movedS: 0.2 }), false);
  for (const waitedFor of ['audio', 'other', null]) assert.equal(playingEndsWait({ ...held, waitedFor }), true, `${waitedFor}: as before`);
  assert.equal(playingEndsWait(), true);
  assert.equal(waitFrom('video', 'audio'), 'video', 'the audio\'s 503 after the picture\'s');
  assert.equal(waitFrom('master', 'audio'), 'master');
  assert.equal(waitFrom('video', 'other'), 'video');
  assert.equal(waitFrom('audio', 'video'), 'video', 'the picture\'s answer makes it the picture\'s');
  assert.equal(waitFrom('master', 'video'), 'video');
  assert.equal(waitFrom(null, 'audio'), 'audio', 'no wait open: the answer\'s own');
  assert.equal(waitFrom('audio', 'audio'), 'audio');
  assert.deepEqual(['video', 'master', 'audio', 'other', null].map(pictureKind), [true, true, false, false, false]);
});

test('the wait\'s row offers Back alone where asking again would not help — encoders busy or offline, a part being prepared, the link — and "Try now · Back" for a server that has not answered; nothing for a bridged restart', async () => {
  const { busyWaitActions } = await import('../../renderer/js/player/status-model.js');
  const preparing = { kind: 'preparing', at: 0 };
  assert.equal(busyWaitActions({ line: preparingStatus(40), busy: preparing }), 'back', 'minutes of a preparing wait had no action at all');
  assert.equal(busyWaitActions({ line: preparingStatus(null), busy: preparing }), 'back');
  for (const line of [STATUS.capacity, STATUS.offline, STATUS.slow, STATUS.slowLower]) assert.equal(busyWaitActions({ line, busy: null }), 'back', line.title);
  assert.equal(busyWaitActions({ line: STATUS.wait, busy: null }), 'try');
  assert.equal(busyWaitActions({ line: STATUS.unreachable, busy: { kind: 'unreachable', at: 0 } }), 'try', 'Try now reconnects at once');
  assert.equal(busyWaitActions({ line: STATUS.restarting, busy: preparing, bridging: true }), null, 'a bridged restart has its own');
  assert.equal(busyWaitActions(), 'try');
});

test('the wait row (the owner\'s call): "Try now · Back" — Try the entry, primary, focused (OK = Try now); Back alone — the entry and primary but NEVER focused by itself (a remote\'s OK must never quit the film); the first arrow from the stage goes to the lone Back, nothing else does', async () => {
  const { waitRow, waitArrowToBack } = await import('../../renderer/js/player/status-model.js');
  assert.deepEqual(waitRow(null), []);
  assert.deepEqual(waitRow({ onTry: () => {} }), [
    { key: 'player:wait-try', primary: true, entry: true, autofocus: true },
    { key: 'player:wait-back', primary: false, entry: false, autofocus: false },
  ]);
  assert.deepEqual(waitRow({ onTry: null }), [{ key: 'player:wait-back', primary: true, entry: true, autofocus: false }], 'Back alone: not autofocused');
  const lone = { onTry: null };
  for (const key of ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight']) assert.equal(waitArrowToBack({ key, focus: 'stage', waitActions: lone }), true, key);
  assert.equal(waitArrowToBack({ key: 'Enter', focus: 'stage', waitActions: lone }), false, 'OK is never Back');
  assert.equal(waitArrowToBack({ key: ' ', focus: 'stage', waitActions: lone }), false);
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'card', waitActions: lone }), false, 'already on the row: arrows as usual');
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'control', waitActions: lone }), false);
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'stage', waitActions: { onTry: () => {} } }), false, 'with Try: Try has the focus already');
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'stage', waitActions: null }), false, 'no row');
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'stage', waitActions: lone, blocking: true }), false, 'a card is up');
  assert.equal(waitArrowToBack({ key: 'ArrowDown', focus: 'stage', waitActions: lone, modifiers: true }), false);
});

test('a preparing run whose server never sends a figure (X-Snacks-Ready-In withheld: a stale node; each answer held 5 s, Retry-After 1) says "Taking longer than usual…" at +60 s (the run\'s start + a 40 s promise + the 20 s overrun) and never a number; a run whose server said 40 s keeps its own promise (the line at +60 s, not at +59.9 s); before the line, "Preparing this part of the video…" alone', async () => {
  const { busyLine, preparingDue } = await import('../../renderer/js/player/status-model.js');
  const run = (figure) => {
    let shown = null;
    let due = null;
    let overrunAt = null;
    const texts = new Set();
    for (let now = 0; now <= 150_000; now += 100) {
      const at = now - (now % 6000); // the latest answer (one every 6 s: held 5 s, Retry-After 1)
      due = preparingDue(due, { at, estimate: figure === null ? null : Math.max(1, figure - at / 1000), runAt: 0 });
      const busy = { kind: 'preparing', at, readyInSeconds: figure === null ? null : Math.max(1, figure - at / 1000), reason: 'preparing', from: 'video', due, runAt: 0 };
      const line = busyLine({ buffering: true, busy, now, current: shown, own: shown, long: now >= 10_000 });
      if (line) shown = line;
      texts.add(shown?.text ?? null);
      if (overrunAt === null && shown?.text === 'Taking longer than usual…') overrunAt = now;
    }
    return { overrunAt, texts: [...texts] };
  };
  const none = run(null);
  assert.equal(none.overrunAt, 60_000, `no figure: "Taking longer than usual…" at +60 s, never later (got ${none.overrunAt})`);
  assert.deepEqual(none.texts.filter(text => text !== null && text !== 'Taking longer than usual…'), [], 'no number the server did not send');
  const forty = run(40);
  assert.equal(forty.overrunAt, 60_000, 'a figure of 40: the overrun at +60 s, unchanged');
});

test('waitArrowToTry — before the first frame, with the focus on the stage and a "Try now · Back" row, each arrow (no modifier) reaches Try; never mid-play (the stage keeps its seek and volume arrows), never for a lone Back (waitArrowToBack\'s), never over a card or with a modifier', async () => {
  const { waitArrowToTry, waitArrowToBack } = await import('../../renderer/js/player/status-model.js');
  const row = { onTry: () => {} };
  for (const key of ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight']) {
    assert.equal(waitArrowToTry({ key, focus: 'stage', waitActions: row, firstFrame: false }), true, `${key} before the first frame`);
    assert.equal(waitArrowToTry({ key, focus: 'stage', waitActions: row, firstFrame: true }), false, `${key} mid-play`);
  }
  assert.equal(waitArrowToTry({ key: 'ArrowUp', focus: 'stage', waitActions: { onTry: null }, firstFrame: false }), false, 'a lone Back');
  assert.equal(waitArrowToBack({ key: 'ArrowUp', focus: 'stage', waitActions: { onTry: null } }), true, '(waitArrowToBack keeps it)');
  assert.equal(waitArrowToTry({ key: 'ArrowUp', focus: 'card', waitActions: row, firstFrame: false }), false, 'the focus already in the row');
  assert.equal(waitArrowToTry({ key: 'ArrowUp', focus: 'stage', waitActions: row, firstFrame: false, modifiers: true }), false);
  assert.equal(waitArrowToTry({ key: 'ArrowUp', focus: 'stage', waitActions: row, firstFrame: false, blocking: true }), false);
  assert.equal(waitArrowToTry({ key: 'Enter', focus: 'stage', waitActions: row, firstFrame: false }), false, 'OK is the stage\'s (it pauses)');
  assert.equal(waitArrowToTry({ key: 'ArrowUp', focus: 'stage', waitActions: null, firstFrame: false }), false, 'no row');
});
