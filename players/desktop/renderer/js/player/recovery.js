// Playback error recovery policy: try to recover before showing an error. DOM-free, unit-tested.
//
// The engine normalizes every hls.js ERROR / <video> error into
//   { source: 'hls' | 'video', type: 'network' | 'media' | 'mux' | 'other', fatal, status, details }
// and asks the policy what to do. Actions:
//   { action: 'ignore' }                        non-fatal; hls.js retries by itself
//   { action: 'recreate', reason }              the session is gone (409 source_changed / 404) or re-attaching the
//                                               media did not help (reason 'media'): new session at the position
//   { action: 'probeGone' }                     410 on a segment or playlist: hls.js never sees why, so a progress
//                                               report asks the server (its 410 names the reason, see goneAction)
//   { action: 'auth' }                          401/403 reached the renderer: the shell asks for sign-in
//   { action: 'burnInUnavailable' }             422 on a segment: the burned-in subtitle can't be made (terminal)
//   { action: 'startLoad', delayMs }            fatal network error: restart loading after a backoff
//   { action: 'recoverMedia' }                  media error: hls.recoverMediaError() — a fresh MediaSource, so
//                                               everything buffered is flushed and refilled from the playhead
//   { action: 'swapAudio' }                     second media error: swapAudioCodec() + recoverMediaError()
//   { action: 'resume' }                        hls.js re-attached the media itself (mediaSourceRequiresReset,
//                                               e.g. after CHUNK_DEMUXER_ERROR_APPEND_FAILED): keep playing
//   { action: 'lowerLevel' }                    drop to a lower rung, then keep going
//   { action: 'reload' }                        tear down the engine and load again at the position
//   { action: 'probeSession' }                  Direct Play failed: check whether the session still lives
//   { action: 'fallback' }                      Direct Play cannot decode: new session without Direct Play
//   { action: 'fail', lowerAvailable }          give up: show the error with Retry (and "Try a lower quality")
//   { action: 'busy', kind }                    a segment or playlist answered while the server is busy (kind
//                                               'capacity': 503, e.g. no cluster node free to encode) or away
//                                               (kind 'unreachable': the shell's 502/504): hls.js keeps retrying
//                                               (createRetryRule); the player says so once the picture waits for
//                                               it. Auto may step down for a 503 (capacity-model.js), never this
//                                               policy's lower-rung lock
//   { action: 'reconnect' }                     the server stayed unreachable past the grace: wait for it calmly and
//                                               continue on a new session at the position (as for a 410 shutdown)
// Counters reset after a stretch of healthy playback (healthy() is called as fragments buffer). Every
// recovery that re-attaches or reloads the media leaves the element paused; the player resumes it when
// the viewer had been playing (intent-model.js).

import { POLL_MAX_MS } from './fragment-loader.js';

const NETWORK_BACKOFF_MS = [1000, 2000, 4000];
const HEALTHY_RESET_MS = 20_000;

// ---- Retries while the server is busy or away ----------------------------------------------------------------------
// A segment the server can't make in time answers 503 capacity after holding the request ~20 s (the Player API) — with a
// cluster that encodes only on nodes, that is every segment while no node is free. The request is asked again, for as
// long as the server keeps answering (its own hold paces the retries); giving up never helps. A lower rung, though,
// may need other encoders (a mixed cluster: only a VideoToolbox node makes an HEVC top rung, a software node the H.264
// rungs below it), so for a main video segment the rule first tells `onCapacity` (engine.js), which in Auto may move the
// retry to a lower rung (capacity-model.js); a playlist, an audio segment, a locked rung and the bottom rung are simply
// asked again. When the server is away (the shell's proxy answers 502/504 `unreachable`), hls.js keeps asking for
// UNREACHABLE_GRACE_MS — a restart that comes back within it continues on the same pipeline (the old session then
// answers 404 and is recreated) — and only then gives up, which the policy turns into a calm reconnect.

export const UNREACHABLE_GRACE_MS = 45_000;
const BUSY_STATUS = 503;
const UNREACHABLE_STATUSES = new Set([502, 504]);

/** What an error status means for retrying: 'capacity' | 'unreachable' | null. */
export function busyKind(status) {
  const code = Number(status) || 0;
  if (code === BUSY_STATUS) return 'capacity';
  if (UNREACHABLE_STATUSES.has(code)) return 'unreachable';
  return null;
}

/** A main (video) segment or init URL of a session: `…/video/{variantId}/{planHash}/…` (the Player API's segment path). */
export const MAIN_VIDEO_URL = /\/video\/[^/]+\/[^/]+\/(?:init(?:\/\d+)?\.mp4|\d+\.m4s)(?:[?#]|$)/;

/**
 * hls.js `shouldRetry` for fragment, playlist and master loads (LoadPolicy.errorRetry; hlsConfig passes `load`: 'fragment' |
 * 'playlist' | 'master'): retries 503 for as long as the server answers it — a main video segment's 503 is told to
 * `onCapacity(response)` first (engine.js may move the retry to a lower rung) — an unreachable server for `graceMs` from
 * the first such answer (success() starts the grace again), everything else as hls.js would. The master's 503 is never
 * asked again inside hls.js: it gives up at once, so the player hears every one (recovery 'startLoad' loads again after
 * its Retry-After); its other answers keep hls.js's own decision.
 */
export function createRetryRule({ now = () => Date.now(), graceMs = UNREACHABLE_GRACE_MS, onCapacity = null } = {}) {
  let awaySince = null;
  const rule = {
    onCapacity,
    shouldRetry(retryConfig, retryCount, isTimeout, response, retry, load = 'fragment') {
      if (isTimeout) return retry;
      const kind = busyKind(response?.code);
      if (kind === 'capacity') {
        // A master's 503 names what its Original's init answered — the player's line, its run and its card follow every
        // one. Asked again inside hls.js's loader, an answer goes unheard: hls.js's own master policy retried the first 503
        // without a word, so in a live run a first `preparing` (at 5.7 s) left the picture on "Waiting for your Snacks
        // server" until the second (11.7 s). So the master's 503 is never retried here.
        if (load === 'master') return false;
        if (load === 'fragment' && MAIN_VIDEO_URL.test(String(response?.url ?? ''))) rule.onCapacity?.(response);
        return true;
      }
      if (load === 'master') return retry; // anything else on the master: hls.js's own decision, as before
      if (kind === 'unreachable') {
        awaySince ??= now();
        return now() - awaySince < graceMs;
      }
      return retry;
    },
    /** A fragment arrived: the server is back. */
    success() {
      awaySince = null;
    },
  };
  return rule;
}

/** The reason, estimate and Retry-After a normalized 503 error carries (engine.js `capacity`), each only when well-formed. */
function capacitySaid(error) {
  const out = {};
  const said = error?.capacity;
  if (!said || typeof said !== 'object') return out;
  if (['preparing', 'busy', 'no_encoder'].includes(said.reason)) out.reason = said.reason;
  if (Number.isFinite(said.readyInSeconds) && said.readyInSeconds >= 0) out.readyInSeconds = said.readyInSeconds;
  if (Number.isFinite(said.retryAfterSeconds) && said.retryAfterSeconds >= 0) out.retryAfterSeconds = said.retryAfterSeconds;
  return out;
}

export function createRecoveryPolicy({ now = () => Date.now() } = {}) {
  let network = 0;
  let media = 0;
  let reloads = 0;
  let recreated = 0;
  let lowered = 0;
  let directPlayNetwork = 0;
  let lastError = 0;

  function reset() {
    network = 0;
    media = 0;
    reloads = 0;
    recreated = 0;
    lowered = 0;
    directPlayNetwork = 0;
  }

  /** Called on steady progress; forgets past errors after a quiet stretch. */
  function healthy() {
    if (lastError && now() - lastError > HEALTHY_RESET_MS) {
      reset();
      lastError = 0;
    }
  }

  function lower(canLower) {
    if (canLower && lowered < 2) {
      lowered += 1;
      return { action: 'lowerLevel' };
    }
    return null;
  }

  /**
   * @param {object} error  normalized error (see header)
   * @param {object} ctx    { canLowerLevel: boolean, method: 'directPlay'|'directStream'|'transcode' }
   */
  function decide(error, ctx = {}) {
    const status = Number(error.status) || 0;
    // A gone session is never retried in place, fatal or not: hls.js would spend ~30 s retrying.
    if (status === 410) return { action: 'probeGone' };
    if (status === 409) return { action: 'recreate', reason: 'source_changed' };
    if (status === 401 || status === 403) return { action: 'auth' };
    // 422 on a segment is terminal for its rendition: a burned-in subtitle the server can't make.
    if (status === 422) return { action: 'burnInUnavailable' };
    // hls.js reset the MediaSource on its own (an append into an errored pipeline): count it like any
    // media error, so a reset that keeps failing escalates.
    const selfReset = error.type === 'media' && error.details === 'mediaSourceRequiresReset';
    // Busy (503) or away (502/504) while hls.js retries by itself (createRetryRule): say so, never escalate.
    const busy = error.source === 'hls' && error.type === 'network' ? busyKind(status) : null;
    // What a 503 said (the master's 503 names its Original's init answer — `reason` and `readyInSeconds` — and its
    // Retry-After): carried to the player, which shows the line it means (engine.js reads it off the answer).
    const said = busy === 'capacity' ? capacitySaid(error) : {};
    if (busy && !error.fatal) return { action: 'busy', kind: busy, ...said };
    if (!error.fatal && !selfReset) return { action: 'ignore' };
    if (busy === 'capacity') {
      // hls.js gave up on a 503 (the master, whose 503 the retry rule never asks again inside hls.js, so the player hears each
      // one; the server answers it while the master's Original's init is not ready): load again, without counting it; the
      // player's busy run and its card follow these answers as they follow any other busy answer. After the server's
      // Retry-After when it named one (for a `preparing` init: its estimate less 2 s), else NETWORK_BACKOFF_MS[1] — bounded
      // as the loader bounds a segment's (fragment-loader.js POLL_MAX_MS, 30 s): the busy line and its card are decided only
      // when an answer comes, so an unbounded Retry-After would hold a start on the busy line with no card for as long as it
      // said.
      const delayMs = Number.isFinite(said.retryAfterSeconds) && said.retryAfterSeconds > 0
        ? Math.min(POLL_MAX_MS, Math.max(1000, said.retryAfterSeconds * 1000)) : NETWORK_BACKOFF_MS[1];
      return { action: 'startLoad', delayMs, kind: 'capacity', ...said };
    }
    if (busy === 'unreachable') return { action: 'reconnect' };
    lastError = now();

    if (error.source === 'video') {
      // Direct Play (<video src>): MediaError codes 2 network, 3 decode, 4 not supported.
      if (error.type === 'network' && directPlayNetwork < 2) {
        directPlayNetwork += 1;
        return { action: 'reload' };
      }
      return { action: 'probeSession' };
    }

    if (status === 404) {
      // Unknown session (server restarted): one fresh session, then give up.
      if (reloads < 1) {
        reloads += 1;
        return { action: 'recreate', reason: 'not_found' };
      }
      return { action: 'fail', lowerAvailable: Boolean(ctx.canLowerLevel) };
    }

    if (error.type === 'network') {
      if (network < NETWORK_BACKOFF_MS.length) {
        const delayMs = NETWORK_BACKOFF_MS[network];
        network += 1;
        return { action: 'startLoad', delayMs };
      }
      return lower(ctx.canLowerLevel) ?? { action: 'fail', lowerAvailable: false };
    }

    if (error.type === 'media') {
      // Prefer re-attaching (a fresh MediaSource: the buffer is flushed and refilled from the playhead);
      // when that did not hold, one new session at the position (fresh segments and pipeline), then a
      // lower rung, then give up.
      media += 1;
      if (media === 1) return selfReset ? { action: 'resume' } : { action: 'recoverMedia' };
      if (media === 2) return selfReset ? { action: 'resume' } : { action: 'swapAudio' };
      if (recreated < 1) {
        recreated += 1;
        return { action: 'recreate', reason: 'media' };
      }
      const lowered_ = lower(ctx.canLowerLevel);
      if (lowered_) return lowered_;
      return { action: 'fail', lowerAvailable: false };
    }

    // mux / other / key-system errors: one clean reload, then give up.
    if (reloads < 1) {
      reloads += 1;
      return { action: 'reload' };
    }
    return { action: 'fail', lowerAvailable: Boolean(ctx.canLowerLevel) };
  }

  return { decide, healthy, reset };
}

/**
 * What a gone session means (code: 410 session_expired | 409 source_changed | 404 not_found; reason: the 410's
 * `reason` — deleted | expired | revoked | source_changed | admin | disabled | shutdown — or null when hls.js
 * or an older server gives none). Returns what the player does:
 *   { kind: 'recreate', reason }   new session at the position, without a word: the lease lapsed (expired, e.g.
 *                                  after sleep), a client deleted it, the server restarted (404), or no reason
 *   { kind: 'revoked' }            stopped from another device, or the profile's access changed (PIN, limits)
 *   { kind: 'ended', reason }      a card: 'source_changed' (restart at the same point), 'admin' (resume),
 *                                  'server_disabled' (the media server was turned off: Back)
 *   { kind: 'reconnect' }          the server is shutting down: wait for it calmly, then a new session
 */
export function goneAction(code, reason = null, server = null) {
  if (code === 'source_changed') return { kind: 'ended', reason: 'source_changed' };
  if (code === 'not_found') return { kind: 'recreate', reason: 'not_found' };
  if (reason === 'access') accessServers.add(serverKey(server));
  switch (reason) {
    case 'access':
      // The profile's access changed (a server that names access changes says `access`): a new session at the position; the
      // create checks the new access (a title the new limits hide answers 404).
      return { kind: 'recreate', reason: 'access' };
    case 'revoked':
      return { kind: 'revoked' };
    case 'source_changed':
    case 'admin':
      return { kind: 'ended', reason };
    case 'disabled':
      return { kind: 'ended', reason: 'server_disabled' };
    case 'shutdown':
      return { kind: 'reconnect' };
    default:
      // expired, deleted, none, or a reason this build doesn't know yet: the stream simply continues.
      return { kind: 'recreate', reason: 'session_expired' };
  }
}

/**
 * `tokenRevoked` of a `session.ended` event or a `410 session_expired` envelope: whether the
 * change that ended the session also revoked this device's access token for its profile — true / false when the server says,
 * null when it does not (an older server leaves the member out; feature-detected by presence, never `null` on the wire).
 */
export function tokenRevokedOf(source) {
  return typeof source?.tokenRevoked === 'boolean' ? source.tokenRevoked : null;
}

/**
 * When a session the server ended for `access` (the profile's access changed, e.g. a kid profile's new limits or a new PIN)
 * is made again — the answer depends on whether the server says the token is gone and whether the profile needs its PIN:
 *   'now'        at once with the token it has — the server says that token still validates (`tokenRevoked: false`: a
 *                save-refused end, or a request made with a token minted after the re-authentication), or an older server
 *                that does not say, for a profile without a PIN (the proxy retries the create's 401 once after a silent refresh);
 *   'pin'        the token is gone and the profile has a PIN now (`pinRequired: true`): straight to the PIN pad — no silent
 *                refresh, no create — then ONE create at the position;
 *   'reauth'     the token is gone and the profile has no PIN (`pinRequired: false`): re-authenticate silently, then ONE create;
 *   'auth'       the token is gone, the server does not say about the PIN (the change was not to the profile itself) and the
 *                cached `hasPin` says it has one: wait for the auth flow (auth.revoked → the pad); never a create before it;
 *   'auth-grace' the same for a profile without a PIN: a short grace for auth.revoked, then the auth flow — never a create first;
 *   'grace'      an older server (no `tokenRevoked`), a profile that needs its PIN: auth.revoked follows within a moment when the
 *                change revoked the token; wait a short grace for it — none: the save-refused path, whose token lives: create then.
 *   'renew'      the token is gone, the server says neither, and it is a server that would have said
 *                `signedOut` had no token been left to mint (`signedOutKnown`): renew now by the cached `hasPin` (the pad, or a
 *                silent mint) — no wait for auth.revoked.
 * `needsPin`: the active profile's cached `hasPin` (the shell's state).
 */
export function accessRecreateWait({ tokenRevoked = null, pinRequired = null, needsPin = false, saysSignedOut = false } = {}) {
  if (tokenRevoked === false) return 'now';
  if (tokenRevoked === true) {
    if (pinRequired === true) return 'pin';
    if (pinRequired === false) return 'reauth';
    if (saysSignedOut) return 'renew';
    return needsPin ? 'auth' : 'auth-grace';
  }
  return needsPin ? 'grace' : 'now';
}

/** How long after renewed profile access a "revoked" end is taken for that access change. */
export const AFTER_ACCESS_MS = 15_000;

/**
 * goneAction, just after the profile's access was renewed (`afterAccess`: a PIN unlock or a refresh continued the same
 * session). The access change itself revoked the session, and the server's session.ended for it may never have arrived
 * (lost on the first revocation after a server start, an SSE reconnect, a collapsed event burst): its 410 `revoked` then
 * comes from the reload's first report or segment. That is not "stopped from another device": a new session at the
 * position, without a word (the server re-checks access on the create: a title the new limits hide answers 404).
 */
export function goneAfterAccess(code, reason = null, afterAccess = false, server = null) {
  const action = goneAction(code, reason, server);
  // A server that names access changes `access` means what it says by `revoked`: no timing guess then.
  if (afterAccess && !accessServers.has(serverKey(server)) && action.kind === 'revoked') return { kind: 'recreate', reason: 'access' };
  return action;
}

// The servers (by the address the app is connected to) this page has seen name an access change `access`: there
// `revoked` is taken at its word. Kept per server, because a page-wide flag would lose the 15 s guess for an older server
// connected after an `access`-aware one.
const accessServers = new Set();
const serverKey = (server) => (typeof server === 'string' ? server : '');

/**
 * A session answer from `server`: one that names its lease (`leaseSeconds`) comes from a server that also names access
 * changes `access` — the server added both together, and the API feature-detects its members by presence. So `revoked` is
 * taken at its word there from the first session on, not only after the first `access` it was seen to send (otherwise the
 * 15 s timing guess would stay on until then). A server that says it outright (noteServerFeatures) needs no guess from its
 * answers at all.
 */
export function noteSessionAnswer(session, server = null) {
  if (Number.isFinite(Number(session?.leaseSeconds)) && session.leaseSeconds !== null) accessServers.add(serverKey(server));
}

/**
 * GET /server's `features`: `accessEndReason: true` is the explicit signal that the server names access changes `access`
 * — on every server that has it; older ones do not send the member (never `false`), and for them the `leaseSeconds`
 * heuristic above stays.
 */
export function noteServerFeatures(features, server = null) {
  if (features && typeof features === 'object' && features.accessEndReason === true) accessServers.add(serverKey(server));
  // `accessEndSignedOut: true` — this server says `signedOut` on every end that left
  // no token to mint here, so a `tokenRevoked: true` with neither `signedOut` nor `pinRequired` is a token it CAN mint (with
  // the cached hasPin). Followed per server from its latest answer: anything but `true` (absent, false, malformed) is a server
  // before it.
  if (features && typeof features === 'object' && features.accessEndSignedOut === true) signedOutServers.add(serverKey(server));
  else signedOutServers.delete(serverKey(server));
}

const signedOutServers = new Set();

/** Whether `server`'s latest GET /server said `accessEndSignedOut: true` (tests reset every server's). */
export function signedOutKnown({ reset = false, server = null } = {}) {
  if (reset) signedOutServers.clear();
  return signedOutServers.has(serverKey(server));
}

/** Whether `server` was seen to send an `access` reason (tests reset every server's). */
export function accessReasonKnown({ reset = false, server = null } = {}) {
  if (reset) accessServers.clear();
  return accessServers.has(serverKey(server));
}

/**
 * The window in which a "revoked" end belongs to renewed access: opened when access is restored onto the live session
 * (open), closed by the first progress report the server takes on it (ok) or after AFTER_ACCESS_MS. DOM-free.
 */
export function createAccessWindow({ now = () => Date.now(), windowMs = AFTER_ACCESS_MS } = {}) {
  let until = 0;
  return {
    open() {
      until = now() + windowMs;
    },
    ok() {
      until = 0;
    },
    close() {
      until = 0;
    },
    get active() {
      return until > 0 && now() < until;
    },
  };
}

/**
 * The words for a 422 subtitle_burnin_unavailable: the server's own sentence when it sent one (it knows why: an image
 * format it can't burn in, a broken track), else the player's `fallback`.
 */
export function burnInText(error, fallback) {
  const message = typeof error?.message === 'string' ? error.message.trim() : '';
  return error?.code === 'subtitle_burnin_unavailable' && message ? message : fallback;
}

/** 422 codes: a version this device can't play (the Player API's create errors). */
export const UNPLAYABLE_CODES = new Set(['dolby_vision_p5_unsupported', 'hdr_tonemap_unavailable', 'transcode_unavailable', 'no_video']);

/**
 * Classifies a failed POST /playback/sessions (ApiError) into what the player shows.
 *   capacity      → automatic retry after retryAfterSeconds (503 capacity, or 429 too_many_attempts
 *                   when sessions are created too fast); the player backs off and stays calm. `reason`: the 503's
 *                   additive reason ('busy' | 'no_encoder'; null when absent or a 429), for the line's words
 *   stream_limit  → list of the account's other streams with Stop
 *   merged        → the title was merged into another one (404 + mergedInto): play that one
 *   unplayable    → 422: this version can't play on this device; the server's sentence is shown
 *   burnin        → 422 subtitle_burnin_unavailable: the requested image subtitle can't be burned in (the
 *                   session is unchanged); the player asks again without it and says so
 *   auth          → the shell takes over (sign-in / PIN)
 *   fatal         → designed message + Retry/Back
 * `afterAccess`: the create follows renewed profile access (a 404 then means the new limits hide the title).
 */
export function classifyCreateError(error, { afterAccess = false } = {}) {
  const code = error?.code;
  if (code === 'capacity' || code === 'too_many_attempts') {
    const seconds = Number(error.retryAfterSeconds);
    // The server's Retry-After is honoured (bounded only against nonsense: 10 min).
    const reason = code === 'capacity' && typeof error.body?.reason === 'string' && error.body.reason ? error.body.reason : null;
    return { kind: 'capacity', retryAfterSeconds: Number.isFinite(seconds) && seconds > 0 ? Math.min(seconds, 600) : 5, ...(reason ? { reason } : {}) };
  }
  if (code === 'stream_limit') {
    const sessions = Array.isArray(error.body?.activeSessions) ? error.body.activeSessions : [];
    return { kind: 'stream_limit', activeSessions: sessions, message: error.message };
  }
  if (code === 'not_found' && Number.isSafeInteger(error.body?.mergedInto) && error.body.mergedInto > 0) {
    return { kind: 'merged', itemId: error.body.mergedInto };
  }
  if (code === 'subtitle_burnin_unavailable') return { kind: 'burnin', message: error?.message || null };
  if (UNPLAYABLE_CODES.has(code)) {
    return {
      kind: 'unplayable',
      code,
      title: "This version can't play here",
      message: error?.message || 'This version cannot play on this device.',
      retryable: false,
    };
  }
  if (code === 'unauthorized' || code === 'pin_required') return { kind: 'auth' };
  const messages = {
    media_unavailable: ["This title isn't available right now", 'The file is missing or its drive is offline on your Snacks server.'],
    not_found: ["This title isn't available anymore", 'It may have been removed from your library.'],
    server_disabled: ['The media server is turned off', 'Ask the owner of your Snacks server to turn it back on.'],
    unreachable: ["Can't reach your Snacks server", 'Check that the server is running and on the same network.'],
    bad_request: ["Couldn't start playback", error?.message || 'The server rejected the request.'],
  };
  // Right after the profile's access changed (a PIN unlock, new limits), a title that is suddenly not found is outside
  // the profile's new limits — not removed from the library.
  if (afterAccess && code === 'not_found') messages.not_found = ["This title isn't available on this profile", "Its rating or library is outside this profile's limits now."];
  const [title, message] = messages[code] ?? ["Couldn't start playback", error?.message || 'Something went wrong on the server.'];
  return { kind: 'fatal', code: code ?? 'unknown', title, message, retryable: code !== 'not_found' };
}

/**
 * Backoff for automatic retries while the server is busy: Retry-After doubling per attempt up to 30 s,
 * but never sooner than the server asked (a Retry-After of 60 waits 60 s).
 */
export function busyRetryDelay(retryAfterSeconds, attempt) {
  const base = Math.max(1, Number(retryAfterSeconds) || 5);
  return Math.max(Math.ceil(base), Math.min(30, Math.round(base * 2 ** Math.max(0, attempt))));
}
