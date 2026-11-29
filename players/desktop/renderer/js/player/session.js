// Playback session client (the Player API's playback sessions). DOM-free: the API and timers are injected, so the
// heartbeat, coalescing and expiry handling are unit-tested in node.
//
//   const client = createSessionClient({ api });
//   const session = await client.acquire(body, { wanted });   // null (and released) if no longer wanted
//   const reporter = client.reporter(session, { snapshot, onGone });
//   reporter.start();              // POST …/progress every heartbeatSeconds (lease renewal + resume point)
//   reporter.report();             // immediately (pause, seek, resume) — coalesced, never more than one in flight
//   await reporter.end(position);  // DELETE …[?positionSeconds=] (frees the stream; the position only when it moved)
//
// snapshot() → { positionSeconds, state: 'playing'|'paused'|'buffering', variantId?, bufferedSeconds? }
// onGone(reason, why, { tokenRevoked }) fires when the server says the session no longer exists (410 session_expired,
// 409 source_changed, 404) so the player can transparently recreate it at the current position; `why`
// is the 410's `reason` when the server says why it ended (null from a server that does not), `tokenRevoked` the 410's
// word on this device's token for `access` / `revoked` ends (null when it has none).
// onOk(payload, { saved, stored, sentAt, serverAt }) fires for every report the server took (2xx). `stored` mirrors the
// server's write rule — true (written), false (not written) or null (the server's stamps cannot tell) — and `saved` is
// `stored === true`: never a write the server did not make, never one ruled out that it made. Written =
// due (ShouldSaveProgress: the first, a state other than the previous report's, or ≥ 2 s on the server's clock after its
// last due one — told from the answers' stamps, dueOnServer; a second of margin on this device's clock when an answer
// has none) and a position SaveAsync writes (≥ 1 s from the session's mark — its last write, or its start — and ≥ 10 s
// unless it completes: ≥ 90 % or at / past the credits), over every mark the server may hold after undecided reports
// (writesOver). So the reporter knows the last position the server *stored* from this device, and which of its reports
// the server can have written at all. `sentAt`: when the report left (this device's clock). `serverAt`: the server's own clock when it took the report
// — its answer's `expiresAt` less the 60 s lease (PlaybackSessionManager.Renew renews the lease before the write, which
// stamps `lastPlayedAt` on the same clock), null when the answer has none. Another device's write after it is newer than
// this one on the server's clock whatever this device's clock says (compared with this device's clock, a server 2 s
// behind would make a stale playhead look newer; and a stamp taken when the answer arrived would count a write made in
// between as older).
//
// Release rule: a DELETE carries positionSeconds only when the playhead moved at least
// MOVED_SECONDS since the last position the server stored from this session (or nothing was stored yet). A paused,
// idle or woken device then frees its stream without writing its stale playhead over another device's newer progress.

import { endFacts } from '../core/access.js';

/** The session lease: 60 s, and only progress renews it (the server's PlaybackSessionOptions.Lease, PlaybackSession.cs).
 *  A session answer that names its lease (`leaseSeconds`, sent by newer servers) is read instead (leaseOf). */
export const LEASE_MS = 60_000;

/** The lease of a session answer in ms: its `leaseSeconds` when the server names it, else the standard 60 s. */
export function leaseOf(session) {
  const seconds = Number(session?.leaseSeconds);
  return Number.isFinite(seconds) && seconds > 0 ? seconds * 1000 : LEASE_MS;
}

/** The server's clock when it renewed the lease that ends at `expiresAt` (ms since the epoch), or null. */
export function serverTime(expiresAt, leaseMs = LEASE_MS) {
  const end = Date.parse(expiresAt ?? '');
  return Number.isFinite(end) ? end - leaseMs : null;
}

/**
 * The server's clock of an answer: its own `serverTime` when it sends one (newer servers do, on progress and create
 * answers), else `expiresAt` less the session's lease. Null without either.
 */
export function answerTime(answer, leaseMs = LEASE_MS) {
  const own = Date.parse(answer?.serverTime ?? '');
  return Number.isFinite(own) ? own : serverTime(answer?.expiresAt, leaseMs);
}

const SESSION_ID = /^[A-Za-z0-9_-]{8,128}$/;
const GONE = new Set(['session_expired', 'source_changed', 'not_found']);

const round = (value) => Math.max(0, Math.round((Number(value) || 0) * 1000) / 1000);

export function sessionPath(sessionId) {
  if (!SESSION_ID.test(String(sessionId))) throw new TypeError('Invalid playback session id');
  return `/playback/sessions/${sessionId}`;
}

/** How far a resume backs up so the viewer gets a little context. */
export const RESUME_PREROLL_SECONDS = 5;

/**
 * Where playback starts once a session is adopted:
 *   - a recreate continues exactly where the old session was (`position`);
 *   - an explicit start (`requested`: Restart = 0, Up Next's chosen episode start) is honoured as the
 *     server echoed it;
 *   - a resume per the user's state (`requested` null) starts RESUME_PREROLL_SECONDS early.
 */
export function startPositionFor(session, { recreate = false, position = null, requested = null } = {}) {
  if (recreate && Number.isFinite(position)) return Math.max(0, position);
  const start = Math.max(0, Number(session?.startPositionSeconds) || 0);
  if (requested !== null && requested !== undefined) return start;
  return Math.max(0, start - RESUME_PREROLL_SECONDS);
}

/** Quiet time after the last `seeked` before the settled position is confirmed (a storm ends with one report). */
export const SEEK_SETTLE_MS = 400;

/**
 * Seek reporting (the Player API asks for progress "immediately on pause/seek"). The report leaves on
 * `seeking`, carrying the target time, so the server moves its encode window before the first
 * segment request of the new position arrives (instead of inferring the seek from that request).
 * Once the seek settles, one debounced follow-up confirms where playback really is: a seek storm or
 * a scrub drag ends with a single confirmation. `report` is the session reporter's report(), which
 * already coalesces to one request in flight plus one queued.
 */
export function createSeekReports({ report, setTimer = (fn, ms) => setTimeout(fn, ms), clearTimer = (id) => clearTimeout(id), settleMs = SEEK_SETTLE_MS }) {
  let timer = null;
  const cancel = () => {
    clearTimer(timer);
    timer = null;
  };
  return {
    seeking() {
      cancel();
      report();
    },
    seeked() {
      cancel();
      timer = setTimer(() => {
        timer = null;
        report();
      }, settleMs);
    },
    cancel,
  };
}

/**
 * Switching titles (Up Next, the next episode, another play): the new session is asked for once the old one's DELETE
 * settles, but never later than `waitMs` (a slow server must not hold the next title). Resolves when it may go.
 */
export function afterRelease(released, { waitMs = 1500, setTimer = (fn, ms) => setTimeout(fn, ms) } = {}) {
  if (!released) return Promise.resolve();
  return Promise.race([Promise.resolve(released).then(() => {}, () => {}), new Promise((resolve) => setTimer(resolve, waitMs))]);
}

/** The server's due interval for reports in one state (PlaybackSession.ProgressSaveInterval, 2 s), plus a second of margin:
 *  a report counted due here is one the server took as due, whatever the network did to their spacing. */
export const SAVE_INTERVAL_MS = 3000;
/** The server's unchanged rule (a position this close to where the session last wrote or started writes nothing),
 *  and the release rule. */
export const MOVED_SECONDS = 1;
/** PlaybackSessionOptions.MinimumResumeSeconds: no position under this is stored unless it completes. */
export const MIN_RESUME_SECONDS = 10;
/** PlaybackRules.CompletionFraction. */
const COMPLETION_FRACTION = 0.9;

/**
 * Whether the server took a report as due (ShouldSaveProgress), never claiming one it did not: the first report, a
 * state other than the previous report's (every report between the server's last due one and now had that one's state),
 * or one at least SAVE_INTERVAL_MS after the previous report. `previous`: { state, at, uncertain } — the last report that
 * reached the server; `uncertain`: it may not have (an error answer), so only the interval counts.
 */
export function dueByServer(previous, state, at) {
  if (!previous) return true;
  if (at - previous.at >= SAVE_INTERVAL_MS) return true;
  return !previous.uncertain && previous.state !== state;
}

/** PlaybackSession.ProgressSaveInterval, on the server's own clock. */
export const SERVER_SAVE_INTERVAL_MS = 2000;
/**
 * How far from SERVER_SAVE_INTERVAL_MS an interval between two reports' server stamps must be to tell the server's
 * verdict: the stamp an answer carries is the lease renewal's clock read (Renew, in the server's PlaybackSessionManager.cs),
 * the rule compares a second read made after the engine's bookkeeping (ShouldSaveProgress(_manager.Now),
 * in PlaybackSessionService.cs), and both are sent cut to the millisecond (UtcDateTimeConverter). Measured over
 * 78 trials on a heavily loaded machine: the due verdict follows the stamps' 2.000 s exactly, δ ≤ 2 ms. 100 ms is 50×
 * that and keeps the undecided band narrow (1.9–2.1 s), and with it the residual of own-write recognition there; a server
 * that names the writer or says what it stored needs no band at all.
 */
export const STAMP_SLACK_MS = 100;

/**
 * ShouldSaveProgress (the server's PlaybackSession.cs) on the server's own clock — true (due), false (not due) or null (its
 * stamps cannot tell). `previous`: the last report that reached the server ({ state, uncertain }: an error answer may or
 * may not have reached it); `at`: this report's server stamp; `due`: { at, latest } — the stamp of the last report the
 * server certainly took as due and of the latest it may have taken since (null: none; NaN: one without a stamp). The
 * server's own last due report is one of those, and its interval runs from that report.
 */
export function dueOnServer(previous, state, at, due) {
  if (!previous) return true;
  if (!previous.uncertain && previous.state !== state) return true;
  if (!Number.isFinite(at) || !due || !Number.isFinite(due.at)) return null;
  const latest = due.latest ?? due.at;
  if (at - latest >= SERVER_SAVE_INTERVAL_MS + STAMP_SLACK_MS) return true;
  // Every later candidate is nearer than the certain one; an unanswered report may have changed the server's state.
  if (!previous.uncertain && at - due.at < SERVER_SAVE_INTERVAL_MS - STAMP_SLACK_MS) return false;
  return null;
}

/** Whether `position` completes the title (PlaybackRules.IsComplete: ≥ 90 % of the duration, or at / past the credits). */
export function completesAt(position, { durationSeconds = 0, creditsStartSeconds = null } = {}) {
  const at = Number(position);
  const duration = Number(durationSeconds) || 0;
  const credits = Number(creditsStartSeconds) || 0;
  return (duration > 0 && at >= COMPLETION_FRACTION * duration) || (credits > 0 && at >= credits);
}

/**
 * Whether a due report at `position` is written (SaveAsync): at least MOVED_SECONDS from the session's mark (its last
 * write, or its start; null = unknown: written), and at least MIN_RESUME_SECONDS unless it completes.
 */
export function writesPosition(mark, position, rules = {}) {
  const at = Number(position);
  if (!Number.isFinite(at)) return false;
  if (mark !== null && mark !== undefined && Math.abs(at - Number(mark)) < MOVED_SECONDS) return false;
  return at >= MIN_RESUME_SECONDS || completesAt(at, rules);
}

/**
 * writesPosition over every mark the server may hold (its last write, or start, that this device knows, and the positions
 * of reports it may have written since): true when the report writes over each, false over none, else null.
 */
export function writesOver(marks, position, rules = {}) {
  const each = marks.map((mark) => writesPosition(mark, position, rules));
  return each.every(Boolean) ? true : each.some(Boolean) ? null : false;
}

/** Whether a release at `position` must write it: a real position that moved since the last stored one (or none was). */
export function positionMoved(saved, position) {
  if (position === null || position === undefined || !Number.isFinite(Number(position))) return false;
  if (!saved) return true;
  return Math.abs(Number(position) - Number(saved.positionSeconds)) >= MOVED_SECONDS;
}

/**
 * The release rule over every mark the server may hold: a DELETE writes `position` unless it is within
 * MOVED_SECONDS of each of them — the last write this device knows (or the start) and every report the server may have
 * written since — and always when more were sent than are followed (`lost`). A report the server wrote although the mirror
 * could not tell (an undecided one) moved the server's mark: the playhead's place must then go with the DELETE, or the
 * resume point is that abandoned report's (for example a skip to 1:30 and back, then a stop: the server kept 1:30).
 * The server's own unchanged rule (PlaybackSessionService) drops a redundant one.
 */
export function releaseWrites(marks, position, lost = false) {
  if (position === null || position === undefined || !Number.isFinite(Number(position))) return false;
  if (lost) return true;
  return marks.some((mark) => mark === null || mark === undefined || Math.abs(Number(position) - Number(mark)) >= MOVED_SECONDS);
}

/** Request body for POST /playback/sessions. */
export function createBody({ itemId, versionId = null, startPositionSeconds = null, audioIndex = null, subtitleId = null, quality = 'auto', maxBitrate = null, profile }) {
  return {
    itemId,
    versionId: versionId ?? null,
    startPositionSeconds: Number.isFinite(startPositionSeconds) ? round(startPositionSeconds) : null,
    audioIndex: audioIndex ?? null,
    subtitleId: subtitleId ?? null,
    quality: quality || 'auto',
    maxBitrate: maxBitrate ?? null,
    profile,
  };
}

export function createSessionClient({
  api,
  setTimer = (fn, ms) => setTimeout(fn, ms),
  clearTimer = (id) => clearTimeout(id),
} = {}) {
  /**
   * DELETE for a session nobody is watching (best effort, never rejects). Nothing of it was watched, so it carries no
   * position: the resume point stays exactly as it is (a stale start position written back would overwrite another
   * device's progress).
   */
  const release = (session) => {
    if (!SESSION_ID.test(String(session?.sessionId))) return Promise.resolve(false);
    return api.del(sessionPath(session.sessionId)).then(() => true, () => false);
  };

  return {
    create: (body, { signal } = {}) => api.post('/playback/sessions', body, { signal }),
    patch: (sessionId, body, { signal } = {}) => api.patch(sessionPath(sessionId), body, { signal }),
    release,

    /**
     * POST /playback/sessions that can't leak a server lease. The request is deliberately not
     * abortable: once sent, the server allocates the session whether or not we read the answer, and
     * only the answer tells us its id. If `wanted()` is false by the time it lands (the player was
     * closed or switched titles meanwhile), the session is released at once and null is returned.
     * Errors reject as usual (callers check wanted() before showing them).
     */
    async acquire(body, { wanted = () => true } = {}) {
      // With the answer's `Server-Timing` (for the "Session start" row of Playback info): the shell's
      // proxy and upstream parts and the server's own `create;dur=` — kept off the session's own fields (not enumerable).
      const startedAt = typeof performance !== 'undefined' ? performance.now() : Date.now();
      let session;
      let timing = null;
      if (typeof api.request === 'function') {
        const answer = await api.request('POST', '/playback/sessions', { body });
        session = answer?.data ?? null;
        timing = answer?.headers?.get?.('Server-Timing') ?? null;
      } else {
        session = await api.post('/playback/sessions', body);
      }
      const totalMs = (typeof performance !== 'undefined' ? performance.now() : Date.now()) - startedAt;
      if (session && typeof session === 'object') Object.defineProperty(session, 'createTiming', { value: { header: timing, totalMs }, enumerable: false, configurable: true });
      if (wanted()) return session;
      void release(session);
      return null;
    },

    /**
     * PATCH whose answer may name a replacement session (a different sessionId). Like acquire(), it
     * is not abortable; if nobody wants the answer any more, a replacement session is released (the
     * original one is the caller's to end) and null is returned.
     */
    async amend(sessionId, body, { wanted = () => true } = {}) {
      const session = await api.patch(sessionPath(sessionId), body);
      if (wanted()) return session;
      if (session?.sessionId && session.sessionId !== sessionId) void release(session);
      return null;
    },

    /** Heartbeat/progress reporter for one live session. */
    reporter(session, { snapshot, onGone = () => {}, onError = () => {}, onOk = () => {}, now = () => Date.now() }) {
      const path = sessionPath(session.sessionId);
      const leaseMs = leaseOf(session);
      const intervalMs = Math.max(2, Number(session.heartbeatSeconds) || 10) * 1000;
      let timer = null;
      let inFlight = null;
      let inFlightController = null; // aborted by end(): the DELETE carries the final position
      let pending = false;
      let beatAfterAnswer = false; // a heartbeat came due while a report was on the wire (tick)
      let ended = false;
      let endPromise = null;
      let lastSent = null;
      let saved = null; // { positionSeconds, state, at }: the last report the server stored (its rule mirrored)
      let previous = null; // { state, at, uncertain }: the last report that reached the server (dueByServer)
      // The server's write rule's inputs: the session's mark (its start until it writes) — with the positions of reports
      // it may have written since (undecided), every mark it may hold — and the completion rule.
      const begun = session.startPositionSeconds;
      let marks = [begun !== null && begun !== undefined && Number.isFinite(Number(begun)) ? Math.max(0, Number(begun)) : null];
      let marksLost = false; // more undecided writes than are followed: only the 10 s rule still tells
      // The server stamps of the last report it certainly took as due and of the latest it may have since (dueOnServer).
      let due = { at: NaN, latest: null };
      const rules = { durationSeconds: Number(session.durationSeconds) || 0, creditsStartSeconds: Number(session.markers?.creditsStartSeconds) || null };
      /** ShouldSaveProgress for a report that reached the server: on its stamps; without them on this device's clock, a
       *  second of margin (dueByServer), which can tell "due" but never "not due". */
      function dueOf(state, sentAt, serverAt) {
        const server = dueOnServer(previous, state, serverAt, due);
        if (server !== null || (Number.isFinite(serverAt) && Number.isFinite(due.at))) return server;
        return dueByServer(previous, state, sentAt) ? true : null;
      }
      /** A report that may have been written: the server's mark may be its position from now on. */
      function mayHaveWritten(position) {
        if (marks.length >= 32) marksLost = true;
        else marks = [...marks, position];
      }
      /** The server's verdict on a report that reached it — written: true, false, or null (undecided). */
      function verdict(payload, sentAt, serverAt) {
        const dueNow = dueOf(payload.state, sentAt, serverAt);
        const writes = dueNow === false ? false
          : marksLost ? (writesPosition(null, payload.positionSeconds, rules) ? null : false)
            : writesOver(marks, payload.positionSeconds, rules);
        if (dueNow === true) due = { at: serverAt, latest: null };
        else if (dueNow === null) due = { ...due, latest: Number.isFinite(serverAt) ? serverAt : NaN };
        if (dueNow === true && writes === true) {
          marks = [payload.positionSeconds];
          marksLost = false;
        } else if (writes !== false) mayHaveWritten(payload.positionSeconds);
        return dueNow === false || writes === false ? false : dueNow === true && writes === true ? true : null;
      }
      /**
       * The server said what the report wrote (`stored`, sent by newer servers): the mirror follows the answer, exactly —
       * both ways. Written: its position is the server's mark. Not written: whatever the mirror's verdict made of it (a mark
       * the server may hold, or — guessed written — the only mark) is undone (a save that failed, or the 10 s / completion
       * rules on a file with a start offset, answer `stored: false` where the mirror's rules said written, and a stale mark
       * left behind would keep a later stop from carrying its position).
       */
      function told(payload, serverAt, wrote, before) {
        if (wrote) {
          marks = [payload.positionSeconds];
          marksLost = false;
          due = { at: serverAt, latest: null };
        } else {
          marks = before.marks;
          marksLost = before.marksLost;
        }
      }
      /**
       * After a report the server certainly took as due, every mark it may hold collapses (otherwise, after one undecided
       * write the mirror would stay undecided at that place for good while paused there). For each mark m
       * it may have held, a due report at X wrote X (|X − m| ≥ 1 s) or left m (within 1 s of X) — so the marks are now X and
       * those already within 1 s of it. Not under the 10 s rule (nothing written there): the marks stand.
       */
      function settle(payload, dueNow, mirrored) {
        if (dueNow !== true || mirrored !== null || marksLost) return;
        const at = payload.positionSeconds;
        if (!writesPosition(null, at, rules)) return;
        const near = marks.filter((mark) => mark !== null && mark !== undefined && Math.abs(Number(mark) - at) < MOVED_SECONDS && mark !== at);
        marks = [at, ...near];
      }

      function schedule() {
        clearTimer(timer);
        timer = ended ? null : setTimer(tick, intervalMs);
      }

      function tick() {
        timer = null;
        // A report still on the wire renews the lease when it gets there: a heartbeat queued behind it would follow it to
        // the server milliseconds later (two reports at once whenever the wire is slow). The next one goes an interval
        // after its answer instead.
        if (inFlight) {
          beatAfterAnswer = true;
          return;
        }
        send();
        schedule();
      }

      function body() {
        const snap = snapshot() ?? {};
        const payload = { positionSeconds: round(snap.positionSeconds), state: snap.state ?? 'playing' };
        if (snap.variantId) payload.variantId = String(snap.variantId);
        if (Number.isFinite(snap.bufferedSeconds)) payload.bufferedSeconds = Math.round(snap.bufferedSeconds * 10) / 10;
        return payload;
      }

      function send() {
        if (ended) return Promise.resolve();
        if (inFlight) {
          pending = true; // one more report with fresh values once this one lands
          return inFlight;
        }
        const payload = body();
        lastSent = payload;
        const sentAt = now();
        const controller = new AbortController();
        inFlightController = controller;
        inFlight = api.post(`${path}/progress`, payload, { signal: controller.signal })
          .then((answer) => {
            if (ended) return;
            const serverAt = answerTime(answer, leaseMs);
            const dueBefore = dueOf(payload.state, sentAt, serverAt);
            const before = { marks, marksLost };
            const mirrored = verdict(payload, sentAt, serverAt);
            // A server that says what it wrote (`stored`, and the write's `lastPlayedAt`) is taken at its
            // word; the mirror of its rules stays for the ones that do not.
            const exact = typeof answer?.stored === 'boolean';
            const stored = exact ? answer.stored : mirrored;
            if (exact) told(payload, serverAt, stored, before);
            else settle(payload, dueBefore, mirrored);
            previous = { state: payload.state, at: sentAt, uncertain: false };
            if (stored === true) saved = { positionSeconds: payload.positionSeconds, state: payload.state, at: sentAt };
            const wroteAt = exact && stored ? Date.parse(answer.lastPlayedAt ?? '') : NaN;
            onOk(payload, { saved: stored === true, stored, sentAt, serverAt, exact, wroteAt: Number.isFinite(wroteAt) ? wroteAt : null });
          })
          .catch((error) => {
            if (ended) return;
            // It may have reached the server, which then took its state and restarted its interval — and wrote it.
            if (error?.name !== 'AbortError') {
              if (!marksLost && writesOver(marks, payload.positionSeconds, rules) !== false) mayHaveWritten(payload.positionSeconds);
              due = { ...due, latest: NaN };
              previous = { state: payload.state, at: sentAt, uncertain: true };
            }
            if (GONE.has(error?.code)) {
              ended = true;
              clearTimer(timer);
              // What the 410 says of the token this report carried: `tokenRevoked`, and beside it a true `pinRequired` or
              // `signedOut` — read the same way as every other end (core/access.js endFacts).
              onGone(error.code, typeof error.body?.reason === 'string' ? error.body.reason : null, endFacts(error.body));
            } else if (error?.name !== 'AbortError') {
              onError(error); // transient (network, 5xx): the next heartbeat retries
            }
          })
          .finally(() => {
            inFlight = null;
            if (inFlightController === controller) inFlightController = null;
            const beat = beatAfterAnswer;
            beatAfterAnswer = false;
            if (pending && !ended) {
              pending = false;
              send();
            }
            if (beat && !ended && timer === null) schedule();
          });
        return inFlight;
      }

      return {
        get sessionId() {
          return session.sessionId;
        },
        get lastSent() {
          return lastSent;
        },
        /** The last position the server stored from this session ({ positionSeconds, state, at }), or null. */
        get saved() {
          return saved;
        },
        /** Every mark the server may hold (the last known write or the start, then undecided reports) and whether some
         *  were lost: the mirror's state, for the release rule and tests. */
        get marks() {
          return { marks: [...marks], lost: marksLost };
        },
        get ended() {
          return ended;
        },
        start() {
          if (!ended) schedule();
        },
        /** Immediate report (pause, play, seek). Restarts the heartbeat interval. */
        report() {
          const promise = send();
          schedule();
          return promise;
        },
        /**
         * The final save before a profile switch: the report on the wire is let
         * land (never aborted — end() aborts it, a DELETE following it), then one more with the playhead now, under the same
         * (the left profile's) token. The session stays open: a switch that fails (a wrong PIN) leaves the film playing on it;
         * one that commits ends it on the server, and the player's later DELETE is answered by the shell (nothing to save).
         * Resolves true when a report was sent; never rejects.
         */
        async save() {
          if (ended) return false;
          if (inFlight) await inFlight.catch(() => {});
          if (ended) return false;
          await send().catch(() => {});
          return !ended;
        },
        /** Stops reporting without telling the server (the session is already gone). */
        stop() {
          ended = true;
          clearTimer(timer);
          timer = null;
        },
        /**
         * Release: DELETE, with ?positionSeconds= only when the playhead moved since the server's last stored report
         * (positionMoved); `null` never sends one (another device took over, an idle release). Idempotent; never rejects.
         */
        end(positionSeconds) {
          if (endPromise) return endPromise;
          const wasEnded = ended;
          ended = true;
          clearTimer(timer);
          timer = null;
          if (wasEnded) {
            endPromise = Promise.resolve(false);
            return endPromise;
          }
          // A heartbeat still on the wire could reach the server after the DELETE (→ 410).
          inFlightController?.abort();
          const final = releaseWrites(marks, positionSeconds, marksLost) ? { query: { positionSeconds: round(positionSeconds) } } : undefined;
          endPromise = (final ? api.del(path, final) : api.del(path)).then(() => true, () => false);
          return endPromise;
        },
      };
    },
  };
}

/**
 * True when a PATCH response needs the engine reloaded: the URL, method, rung set or selected
 * tracks changed (the mock and server may change the master's content without changing its URL).
 */
export function needsReload(before, after) {
  if (!before || !after) return true;
  if (before.playbackUrl !== after.playbackUrl || before.method !== after.method || before.sessionId !== after.sessionId) return true;
  const ids = (list, key) => (list ?? []).map((entry) => entry[key]).join('|');
  if (ids(before.variants, 'id') !== ids(after.variants, 'id')) return true;
  const selected = (list, key) => (list ?? []).find((entry) => entry.selected)?.[key] ?? null;
  if (selected(before.audioTracks, 'index') !== selected(after.audioTracks, 'index')) return true;
  // Burn-in (image subtitles) changes the video itself.
  const burned = (session) => (session.subtitleTracks ?? []).find((track) => track.selected && track.imageBased)?.id ?? null;
  return burned(before) !== burned(after);
}
