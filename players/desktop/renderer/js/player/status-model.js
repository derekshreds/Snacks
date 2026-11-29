// What the player says while it waits for the server, and when it keeps playing through a restart.
// DOM-free, unit-tested; player.js owns the timers and the session.
//
// Copy (sentence case, two lines: what is happening, then what the viewer can expect; always "your Snacks server"):
// the status is drawn under the buffering ring (chrome.js), and said once to screen readers (`spoken`).
//
// Restart bridge: when the server goes away while media is buffered (410 shutdown, or the shell's 502/504 past the
// retry grace), the picture keeps playing what it has — the old session's loads stop, nothing more is asked of it —
// while the player waits for the server (a GET /server every ~2 s, jittered) and asks for the replacement session as
// soon as it answers. The new session is loaded once the buffer is down to `SWITCH_AHEAD_S` (engine.load() starts from
// an empty element: switching while a lot is buffered would only throw it away), or at once when a seek left the buffer.
// The waiting line shows only when the buffer runs dry; after `WAIT_ACTIONS_MS` of a visible wait the viewer gets
// "Try now · Back".

/** { title, text } status lines. */
export const STATUS = Object.freeze({
  starting: { title: 'Starting…', text: null },
  // A segment answered 503 `busy` (or with no reason): every encoder that could make it is occupied.
  capacity: { title: 'Waiting for your Snacks encoders', text: 'Playback continues by itself when one is free' },
  // `no_encoder`: no encoder that can make this video is online (on a create, or every rung of a session).
  offline: { title: "Your Snacks server's encoders are offline", text: 'Playback continues by itself when one is back' },
  unreachable: { title: 'Reconnecting to your Snacks server', text: 'Playback continues by itself' },
  wait: { title: 'Waiting for your Snacks server', text: 'Playback continues by itself' },
  restarting: { title: 'Your Snacks server is restarting', text: 'Playback continues by itself' },
  away: { title: "Can't reach your Snacks server", text: 'Playback continues by itself once it answers' },
  reconnecting: { title: 'Reconnecting to your Snacks server', text: 'Playback continues in a moment' },
  // The link can't carry a single-variant video (HDR passthrough, Direct Play; stall-model.js): the server is not the one
  // keeping the picture waiting.
  slow: { title: 'Your connection is slower than this video needs', text: 'Playback continues as it arrives' },
  // The server answered (the fragment's headers are in) and its bytes trickle in, on a ladder Auto can step down: the link,
  // not the server — and the next part comes on a lower rung.
  slowLower: { title: 'Your connection is slower than this quality needs', text: 'Lowering the quality to keep playing' },
});

/**
 * The create retry's line with its countdown (503 capacity / 429 at create), by the answer's reason:
 * `no_encoder` — no playback encoder is online ("encoders are offline"); `busy`, none (an older server) or a 429 —
 * "Your Snacks server is busy".
 */
export function createBusyStatus(seconds, formatWait = (value) => `${value} s`, reason = null) {
  const title = reason === 'no_encoder' ? "Your Snacks server's encoders are offline" : 'Your Snacks server is busy';
  return { title, text: `Trying again in ${formatWait(seconds)}` };
}

/**
 * The line while a segment is being prepared (503 `preparing`: the server decodes from a keyframe minutes
 * back, or reads the file's keyframe index first): "Preparing this part of the video…" and, when the server gave an
 * estimate, "About N s" (counted down from the answer; never below 1). No estimate (the decode is not advancing), no
 * number. `overrun`: the wait went PREPARING_OVERRUN_MS past what the server first promised (preparingOverrun) — no number,
 * "Taking longer than usual…" (the server re-anchors its figure on every answer, so a countdown that restarts at
 * "About 39 s" every poll would never end).
 */
export function preparingStatus(readyInSeconds = null, elapsedMs = 0, overrun = false) {
  if (overrun) return { title: 'Preparing this part of the video…', text: 'Taking longer than usual…' };
  const left = Number.isFinite(readyInSeconds) ? Math.max(1, Math.ceil(readyInSeconds - Math.max(0, elapsedMs) / 1000)) : null;
  return { title: 'Preparing this part of the video…', text: left === null ? null : `About ${left} s` };
}

/** A `preparing` wait this long with the picture waiting ends in the card, as a busy run does after BUSY_CARD_MS. */
export const PREPARING_CARD_MS = 600_000;

/** The server's figure is dropped once the wait has gone this far past the time it first promised (it re-anchors its
 *  figure on every answer, so the countdown alone would never run out). */
export const PREPARING_OVERRUN_MS = 20_000;
/** A preparing run's promise is formed by its first answers, this close together (a rung's init and its segment, or the
 *  picture's and the audio's, answer within a moment: player.js's standing-estimate window). */
export const PREPARING_FORM_MS = 3000;

/**
 * The time (ms, the caller's clock) a preparing run's countdown promised, after an answer at `at` whose line figure is
 * `estimate` (seconds, the standing-estimate rule applied; null: no figure) in a run that began at `runAt`: the run's first
 * figure sets it, and the answers forming that first figure (within PREPARING_FORM_MS of the run's start) may move it
 * later; any later answer may only bring it nearer — X-Snacks-Ready-In is the server's estimate NOW, so a figure that keeps
 * re-anchoring upward on each poll does not move the promise. No figure yet: null.
 */
export function preparingDue(due, { at, estimate = null, runAt = at } = {}) {
  if (!Number.isFinite(estimate)) return Number.isFinite(due) ? due : null;
  const deadline = at + estimate * 1000;
  if (!Number.isFinite(due)) return deadline;
  return at - runAt < PREPARING_FORM_MS ? Math.max(due, deadline) : Math.min(due, deadline);
}

/**
 * What a preparing run promises when its server sends no figure at all (a stale cluster node that withholds X-Snacks-Ready-In
 * otherwise left "Preparing this part of the video…" unchanged for over two minutes in a live run). X-Snacks-Ready-In is
 * the server's estimate when it has measured the decode, absent when unknown: no figure is no promise from the server,
 * so the player keeps its own — 40 s from the
 * run's first answer, the figure the live preparing runs first sent, so a figureless wait says "Taking longer than usual…"
 * when a 40 s figure's run would (+60 s), still with no number. A figure that comes later is the server's and replaces it.
 */
export const PREPARING_PROMISE_MS = 40_000;

/** Whether a preparing wait has overrun its promise by PREPARING_OVERRUN_MS at `now`: `due` (preparingDue: the server's
 *  figure), or — no figure yet in the run that began at `runAt` — runAt + PREPARING_PROMISE_MS. */
export function preparingOverrun(due, now, runAt = null) {
  const promised = Number.isFinite(due) ? due : Number.isFinite(runAt) ? runAt + PREPARING_PROMISE_MS : NaN;
  return Number.isFinite(promised) && now - promised >= PREPARING_OVERRUN_MS;
}

/**
 * Whether a fragment of `type` that just buffered (hls.js's 'main' | 'audio' | 'subtitle'; null when the engine does not say:
 * a Direct Play file's progress) ends the picture's wait for `waitedFor` (the busy answer's `from`: 'master' | 'video' |
 * 'audio' …; null: no wait). A wait ends with a fragment of what was waiting: the picture's (`main`) for a video wait AND for a
 * master's — the master was served once the picture flows, while a separate audio rendition's fragment may buffer as the
 * picture still waits (so any other fragment must not end a master's wait).
 */
export function waitEndedBy(waitedFor, type) {
  if (!type || !waitedFor) return true;
  return type === (waitedFor === 'video' || waitedFor === 'master' ? 'main' : waitedFor);
}

/** Whether a busy answer's `from` is the picture's: a main segment or init ('video'), or the master (its Original's init). */
export function pictureKind(from) {
  return from === 'video' || from === 'master';
}

/**
 * What an open wait is for after an answer from `kind` ('master' | 'video' | 'audio' | 'other'), the wait so far being for
 * `open` (the open busy answer's `from`; null: none): the picture's wait stays the picture's — an audio rendition's answer
 * while the picture waits must not make the audio's fragment end it (taking the LATEST answer's kind as `from` would let
 * it) — and any other answer names its own kind.
 */
export function waitFrom(open, kind) {
  return pictureKind(open) && !pictureKind(kind) ? open : kind;
}

/** The playhead moved this far (s) since the element first said it played: the picture plays. */
export const PLAYHEAD_MOVED_S = 0.25;
/** This much (s) buffered at the playhead — audio AND picture: the element's `buffered` is what every track holds. */
export const PICTURE_AHEAD_S = 0.5;

/**
 * Whether the element's 'playing' (or 'canplay', or a 'seeked' with data) ends the picture's wait — its ring and its line
 * (an audio fragment's 'healthy' plays the element, whose 'playing' would otherwise clear the line of a picture still
 * being prepared — a frozen frame with no ring and no line until the next 503). True unless the open wait
 * is the picture's (`waitedFor`, pictureKind) AND no main fragment has buffered since the picture's wait began
 * (`mainBufferedAt` ≥ `waitAt`; null: never / unknown) AND less than PICTURE_AHEAD_S is buffered at the playhead (`aheadS`)
 * AND the playhead has moved less than PLAYHEAD_MOVED_S since the element first said so (`movedS`).
 */
export function playingEndsWait({ waitedFor = null, waitAt = null, mainBufferedAt = null, aheadS = 0, movedS = 0 } = {}) {
  if (!pictureKind(waitedFor)) return true;
  if (Number.isFinite(mainBufferedAt) && Number.isFinite(waitAt) && mainBufferedAt >= waitAt) return true;
  if (aheadS >= PICTURE_AHEAD_S) return true;
  return movedS >= PLAYHEAD_MOVED_S;
}

/** What screen readers hear once per spell: the two lines as sentences. */
export function spoken(status) {
  if (!status) return '';
  const sentence = (value) => (value ? `${value.replace(/[.…]+$/, '')}.` : '');
  return [sentence(status.title), sentence(status.text)].filter(Boolean).join(' ');
}

/** A status as lines: a plain string (older callers) is its own title. */
export function statusLines(value) {
  if (!value) return null;
  if (typeof value === 'string') return { title: value, text: null };
  return value.title ? { title: value.title, text: value.text ?? null } : null;
}

// ---- The line under the ring while the picture waits ---------------------------------------------------------------

/** A segment answer this old no longer explains a wait (the server holds a request ~20 s; hls.js waits ≤ 8 s more). */
export const BUSY_FRESH_MS = 45_000;

/**
 * Which status the waiting picture gets (player.js #showBusy), or null to leave the line as it is:
 *   - only while the picture waits (`buffering`), never over a card, a held reconnect or a stopped session (`blocked`);
 *   - never over a line another state owns (`current` set and not the one this put up, `own`);
 *   - a restart bridged with the buffer: the bridge's line (`bridge`) once the buffer ran dry;
 *   - a fresh segment answer from a busy (503) or unreachable server: that kind's line — `preparing` (busy.kind, with
 *     busy.readyInSeconds) "Preparing this part of the video… About N s" ("Taking longer than usual…" once the run went
 *     PREPARING_OVERRUN_MS past what it promised: busy.due, or with no figure busy.runAt + PREPARING_PROMISE_MS), `no_encoder` (busy.reason) "encoders are offline", else
 *     "Waiting for your Snacks encoders";
 *   - `slow` (a single-variant video on a link measured slower than it, stall-model.js): "Your connection is slower than
 *     this video needs", at once (Direct Play waits are shorter than LONG_WAIT_MS);
 *   - `long` (the wait went on LONG_WAIT_MS without an answer) or a line already up: `link` — the server answered and the
 *     bytes trickle in (stall-model.js linkBound) — 'lower': "Your connection is slower than this quality needs ·
 *     Lowering the quality…" (Auto has a lower rung), 'slow': the single-variant line (it has none); else "Waiting for your
 *     Snacks server" (a server that has not answered).
 */
export function busyLine({ buffering = false, blocked = false, current = null, own = null, bridge = null, busy = null, now = 0, long = false, slow = false, link = null } = {}) {
  if (blocked || !buffering) return null;
  if (current && current !== own) return null;
  const fresh = busy && now - busy.at < BUSY_FRESH_MS ? busy.kind : null;
  const waited = long || Boolean(own);
  const line = bridge ?? (fresh === 'preparing' ? preparingStatus(busy.readyInSeconds ?? null, now - busy.at, preparingOverrun(busy.due, now, busy.runAt))
    : fresh === 'capacity' ? (busy.reason === 'no_encoder' ? STATUS.offline : STATUS.capacity)
      : fresh === 'unreachable' ? STATUS.unreachable
        : slow ? STATUS.slow
          : waited && link ? (link === 'lower' ? STATUS.slowLower : STATUS.slow)
            : waited ? STATUS.wait : null);
  return line && !sameStatus(line, current) ? line : null;
}

/**
 * What the wait's row offers once its line has been on screen WAIT_ACTIONS_MS (player.js #offerWaitActions): 'try' —
 * "Try now · Back" (OK asks the server again at once); 'back' — Back alone, where asking again would not help: the
 * server answered (its encoders are busy or offline, it is preparing the part — a fresh session would only start that
 * decode again) or the link is the cause (so even minutes of a preparing wait still offer a way out);
 * null — a bridged restart has its own.
 */
export function busyWaitActions({ line = null, busy = null, bridging = false } = {}) {
  if (bridging) return null;
  const answered = line === STATUS.capacity || line === STATUS.slow || line === STATUS.slowLower || line === STATUS.offline || busy?.kind === 'preparing';
  return answered ? 'back' : 'try';
}

/**
 * The wait row's buttons (chrome.js), in order: "Try now · Back" — Try the row's entry, primary and focused for the keyboard
 * and the remote (OK = Try now) — or Back alone: the row's entry and primary, but NEVER focused by itself (a remote's OK
 * must never quit the film). The first arrow press reaches
 * it (waitArrowToBack); the remote's Back key, Escape and GoBack leave the player as they always did.
 */
export function waitRow(waitActions) {
  if (!waitActions) return [];
  const tryNow = Boolean(waitActions.onTry);
  return [
    ...(tryNow ? [{ key: 'player:wait-try', primary: true, entry: true, autofocus: true }] : []),
    { key: 'player:wait-back', primary: !tryNow, entry: !tryNow, autofocus: false },
  ];
}

/**
 * Whether a key press goes to the wait row's lone Back (player.js #onKey): an arrow with no modifier, nothing of the player
 * focused (the stage), no card up, and Back the row's only button. The first press focuses it — no jump before it, nothing
 * else moved; the presses after it do what arrows do there.
 */
export function waitArrowToBack({ key = '', modifiers = false, focus = 'stage', waitActions = null, blocking = false } = {}) {
  return !modifiers && !blocking && focus === 'stage' && /^Arrow(Up|Down|Left|Right)$/.test(key) && Boolean(waitActions) && !waitActions.onTry;
}

/**
 * Before the first frame, a "Try now · Back" row with the focus on the stage (not on the row: a pointer click there): the first
 * arrow press focuses Try, the row's entry (the stage's desktop arrows seek and change the volume, so otherwise no arrow
 * would reach the row before the first frame). Mid-play the stage keeps its arrows (the row's
 * Try is focused when it comes: the 'wait' focus request).
 */
export function waitArrowToTry({ key = '', modifiers = false, focus = 'stage', waitActions = null, blocking = false, firstFrame = true } = {}) {
  return !modifiers && !blocking && !firstFrame && focus === 'stage' && /^Arrow(Up|Down|Left|Right)$/.test(key) && Boolean(waitActions?.onTry);
}

/** Two status lines that read the same (a preparing line is made afresh for every second of its countdown). */
export function sameStatus(a, b) {
  if (a === b) return true;
  return Boolean(a && b && typeof a === 'object' && typeof b === 'object' && a.title === b.title && (a.text ?? null) === (b.text ?? null));
}

// ---- Restart bridge ----------------------------------------------------------------------------------------------

/** Keep playing the buffer through a restart from this much ahead (less: hold the frame and say so at once). */
export const BRIDGE_MIN_S = 4;
/** Load the replacement session once the buffer is down to this. */
export const SWITCH_AHEAD_S = 4;
/** "Try now · Back" after this long of a visible wait. */
export const WAIT_ACTIONS_MS = 10_000;
/** Without an answer for this long, the wait ends in the card (Try again · Back). */
export const RECONNECT_GIVE_UP_MS = 180_000;

/** Whether the player keeps playing what is buffered while the server is away (HLS only: Direct Play reads ranges). */
export function canBridge({ kind, bufferAhead = 0, ended = false } = {}) {
  return kind === 'hls' && !ended && bufferAhead >= BRIDGE_MIN_S;
}

/** Whether a replacement session waiting in the wings should be loaded now. */
export function switchDue({ bufferAhead = 0, seeking = false } = {}) {
  return seeking || bufferAhead <= SWITCH_AHEAD_S;
}

/** The next GET /server probe: ~2 s, ±20 % jitter (many players reconnecting to one server don't arrive together). */
export function probeDelayMs(random = Math.random) {
  return Math.round(2000 * (0.8 + 0.4 * random()));
}
