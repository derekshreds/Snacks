'use strict';
// Proxies allow-listed snacks://app/api/media/v1/… requests to the connected Snacks server,
// injecting the active profile's access token. The renderer never sees a token.
//
// Mandatory recipe (measured on Electron 43): every upstream body is handed to
// Chromium wrapped in `new ReadableStream({ pull, cancel() { abort upstream } })`. Without the
// cancel wrapper, abandoned open-ended Range responses keep their upstream sockets busy and the
// app deadlocks after ~5 seeks (6 sockets per server).
//
// Measured limitation: protocol.handle gives no signal when the renderer abandons a request
// *before* the response is returned (request.signal never fires). hls.js keeps at most one
// request in flight per loader — one media-fragment loader and one init-segment loader per
// stream (video / audio), each aborting its previous request before the next — so a newer
// request for the same session + loader supersedes an older one still waiting for upstream
// headers (on-demand segments can be held ~20 s server-side): the older upstream fetch is
// aborted to free its socket and its (already abandoned) renderer request gets a 503.
//
// Playback sessions the renderer opened are remembered: the id of every successful
// POST /playback/sessions, with the server and profile it belongs to, until the renderer DELETEs it or the server ends it
// (a 410 from any of its routes, a 404 from its PATCH / progress — a server that no longer
// knows it — or its `session.ended` event on the event stream, read as it passes through; the player does not DELETE a
// session the server ended, and a PIN profile's token is renewed only while one is live).
// When the renderer crashes it cannot end them, so main calls releaseSessions(): each one still owned
// by the active profile is DELETEd without positionSeconds (the last progress report, at most
// heartbeatSeconds old, is the resume point), which frees the stream slot and the encoder at once
// instead of after the 60 s lease.

const {
  API_PREFIX, KINDS, SEG, isBlockedPath, matchRoute, isPlainApiPath, validateQuery,
  isValidRange, isJsonContentType, isAllowedType, validatePlaylist, PRINTABLE,
} = require('./routes.cjs');

const MAX_REQUEST_BODY = 64 * 1024;
const MAX_ERROR_BODY = 64 * 1024;
const REFRESH_SKEW_MS = 60_000;

// Added to every proxied response: a server response must never become active content.
const SECURE_HEADERS = Object.freeze({
  'X-Content-Type-Options': 'nosniff',
  'Content-Security-Policy': "default-src 'none'; sandbox",
  'Referrer-Policy': 'no-referrer',
});
const FORWARDED_RESPONSE_HEADERS = ['content-length', 'content-range', 'accept-ranges', 'etag', 'retry-after'];
// Segments and inits: who made the segment (`X-Snacks-Producer: local | node-…`) and, on a
// `503 capacity` `preparing` answer, the server's estimate in seconds (`X-Snacks-Ready-In`) — and the master's
// 503, which names its Original's init answer with that estimate header (the server's PlaybackController.cs).
const SEGMENT_RESPONSE_HEADERS = ['x-snacks-producer', 'x-snacks-ready-in'];
// ASS scripts only: whether the script is styled (`X-Snacks-Subtitle-Styled: true | false`; nothing else passes).
const STYLED_HEADER = 'x-snacks-subtitle-styled';
const CACHE_CONTROL = /^[A-Za-z0-9 ,=_-]{1,128}$/;
const MAX_TRACKED_SESSIONS = 16;
// A position-bearing progress report already on its way when the access ends (a sign-out, a revoke, a profile switch) is given
// this long to be answered before it is aborted: the server saves a report it
// has received before it answers the end's 410, so the viewer's last position is kept.
const KEEP_REPORT_MS = 2000;
// The event stream is read for `session.ended` as it passes: a line longer than this is skipped, not buffered.
const MAX_EVENT_LINE = 64 * 1024;

function jsonError(status, code, message, extra = {}) {
  const headers = { ...SECURE_HEADERS, 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' };
  const body = { error: code, message };
  if (extra.retryAfterSeconds !== undefined) {
    headers['Retry-After'] = String(extra.retryAfterSeconds);
    body.retryAfterSeconds = extra.retryAfterSeconds;
  }
  return new Response(JSON.stringify(body), { status, headers });
}

// Codes for upstream error responses that did not carry a JSON error envelope.
function codeForStatus(status) {
  return { 400: 'bad_request', 401: 'unauthorized', 403: 'forbidden', 404: 'not_found', 410: 'session_expired', 429: 'stream_limit', 503: 'capacity' }[status] || 'bad_response';
}

// Maps a rejected upstream fetch to a renderer-visible error.
function networkError(error, reason) {
  if (reason === 'superseded') return jsonError(503, 'capacity', 'A newer request replaced this one.', { retryAfterSeconds: 0 });
  if (reason === 'timeout') return jsonError(504, 'unreachable', 'The Snacks server took too long to respond.');
  if (reason === 'profile') return jsonError(409, 'profile_changed', 'The active profile changed.');
  const message = String(error && error.message || '');
  if (/Redirect was cancelled/i.test(message) || /redirect/i.test(message)) return jsonError(502, 'bad_response', 'The Snacks server tried to redirect this request.');
  if (/ERR_(CERT|SSL)_|ERR_BAD_SSL|ERR_CERT/i.test(message)) return jsonError(502, 'tls', "The server's HTTPS certificate could not be verified.");
  return jsonError(502, 'unreachable', "Couldn't reach your Snacks server.");
}

// One upstream request (and its retries). Aborting it frees the upstream socket immediately.
class Flight {
  constructor(profileKey) {
    this.ac = new AbortController();
    this.reason = null;
    this.profileKey = profileKey;
    this.timers = new Set();
  }
  abort(reason) {
    if (!this.reason) this.reason = reason;
    this.ac.abort();
  }
  timer(ms, reason) {
    if (!ms) return null;
    const t = setTimeout(() => this.abort(reason), ms);
    t.unref?.(); // never keep the process alive for an unread body
    this.timers.add(t);
    return t;
  }
  clear(t) {
    if (t) { clearTimeout(t); this.timers.delete(t); }
  }
  dispose() {
    for (const t of this.timers) clearTimeout(t);
    this.timers.clear();
  }
}

async function readLimited(stream, maxBytes) {
  if (!stream) return new Uint8Array(0);
  const reader = stream.getReader();
  const chunks = [];
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > maxBytes) {
      await reader.cancel().catch(() => {});
      return null;
    }
    chunks.push(value);
  }
  const out = new Uint8Array(total);
  let offset = 0;
  for (const chunk of chunks) { out.set(chunk, offset); offset += chunk.byteLength; }
  return out;
}

/**
 * @param {object} deps
 * @param {(url: string, init: object) => Promise<Response>} deps.fetch  upstream fetch (ses.fetch in Electron)
 * @param {object} deps.session  auth surface: context(), ensureFresh(ctx), handleUnauthorized(ctx)
 * @param {object} [deps.limits]  per-kind overrides of KINDS (tests shorten timeouts)
 */
/**
 * Reads `session.ended` events out of an event stream's bytes as they pass (text/event-stream: `event:` and `data:` lines, a
 * blank line ends an event) and hands each ended session id to `onEnded`; `auth.revoked` events to `onRevoked`.
 * Never changes the bytes.
 */
function createEndedScanner(onEnded, onRevoked = null) {
  const decoder = new TextDecoder('utf-8');
  let line = '';
  let skipping = false;
  let event = '';
  let data = [];
  const endLine = (text) => {
    if (text === '') {
      if (event === 'session.ended' && data.length) {
        try {
          const ended = JSON.parse(data.join('\n'));
          const id = ended?.sessionId;
          if (typeof id === 'string' && SEG.session.test(id)) onEnded(id, ended);
        } catch { /* not this event's shape */ }
      } else if (event === 'auth.revoked' && onRevoked) {
        try { onRevoked(JSON.parse(data.join('\n') || 'null')); } catch { /* not this event's shape */ }
      }
      event = '';
      data = [];
    } else if (text.startsWith('event:')) event = text.slice(6).trim();
    else if (text.startsWith('data:')) data.push(text.slice(5).replace(/^ /, ''));
  };
  let afterCr = false; // a CRLF split across two chunks is one line end
  return (bytes) => {
    const text = decoder.decode(bytes, { stream: true });
    for (let i = 0; i < text.length; i++) {
      const c = text[i];
      const crlf = c === '\n' && afterCr;
      afterCr = c === '\r';
      if (crlf) continue;
      if (c === '\n' || c === '\r') {
        if (!skipping) endLine(line);
        line = '';
        skipping = false;
        continue;
      }
      if (skipping) continue;
      line += c;
      if (line.length > MAX_EVENT_LINE) { line = ''; skipping = true; event = ''; data = []; }
    }
  };
}

/**
 * The routes whose upstream requests take the playback connections (`playbackFetch`, for a fast start): the session's own
 * (create, PATCH / DELETE, progress, the master, playlists, inits, segments, the file, subtitles, fonts, the trickplay
 * manifest) and music's playback (a track's stream and its play report — a
 * track started while an album grid loads never waits for a socket its artwork holds). Everything else — browse JSON,
 * artwork, previews, trickplay sheets, the event stream — takes the app's.
 */
const MUSIC_PLAYBACK_ROUTES = new Set(['item.stream', 'item.played']);
const isPlaybackRoute = (route) => route.name.startsWith('playback.') || MUSIC_PLAYBACK_ROUTES.has(route.name);

/** `Server-Timing` of a playback answer (shown in Playback info): ms in the shell before the request went upstream,
 *  and from then until the server's headers (the connection, the network, the server) — then the server's own entries, as
 *  it sent them (the server's PlaybackController names its own time, `create;dur=…` on a create, which the proxy must
 *  pass on): each `name;dur=…` entry of a token name, never one named like the proxy's own, at most 8,
 *  printable, the whole header within 512 characters. */
const TIMING_ENTRY = /^[A-Za-z0-9_.-]{1,32}(;\s*(dur=[0-9]{1,9}(\.[0-9]{1,3})?|desc=("[ -!#-~]{0,64}"|[A-Za-z0-9_.-]{1,64})))*$/;
function serverTiming(enteredAt, sentAt, headersAt, upstreamHeader = null) {
  const ms = (value) => Math.max(0, Math.round(value * 10) / 10);
  const own = `proxy;dur=${ms(sentAt - enteredAt)}, upstream;dur=${ms(headersAt - sentAt)}`;
  const server = String(upstreamHeader ?? '').split(',').map((entry) => entry.trim())
    .filter((entry) => entry && TIMING_ENTRY.test(entry) && !/^(proxy|upstream)(;|$)/i.test(entry)).slice(0, 8);
  const all = [own, ...server].join(', ');
  return PRINTABLE.test(all) ? all : own; // PRINTABLE: printable ASCII, 512 characters at most
}

function createProxy({ fetch: fetchUpstream, playbackFetch = fetchUpstream, session, limits = {} }) {
  const kindFor = name => ({ ...KINDS[name], ...(limits[name] || {}) });
  const inflight = new Set();
  const pendingStreams = new Map(); // supersede key → Flight still waiting for headers
  const playbackSessions = new Map(); // session id → { serverUrl, profileKey } (see header comment)
  // Who made each session this proxy saw created: kept after the session is untracked (its DELETE,
  // a 410, a switch), so a late request for it is still known as the profile left's; bounded, oldest first.
  const sessionOwners = new Map();
  const MAX_SESSION_OWNERS = 64;
  const stats = { requests: 0, cancels: 0, superseded: 0, timeouts: 0, refreshed: 0 };
  // What the renderer's live playback sessions recorded on the server, so a PIN profile's token is renewed only while its film
  // plays, by the server's own rule for renewing while the film plays: per session { mark, state, seq, advancing, advancingAt }.
  // `mark` is the position the session last RECORDED, as the
  // server keeps it: its start position (the create answer's `startPositionSeconds`) until a report, then its previous
  // report's of any state, or a PATCH's `positionSeconds`. A report is ADVANCING when its state is `playing` and its position
  // is more than the rule's advanceSeconds (0.5 built in) past that mark. A create answer without `startPositionSeconds` (never
  // on this contract) leaves no mark: its first report then advances nothing — the stricter side, the second report does.
  // The shell asks a renewal while the latest report of a live session is not `paused` (a viewer's pause locks) and an
  // advancing report of a live session lies within the rule's playing window — the server's
  // PinRenewalPlayingWindowMinutes (10) on the server's clock (accounts' estimate; stamped when the report was sent, so the
  // shell's count never runs behind the server's). A picture that waits (`buffering`: a seek, a stall, a `preparing` wait)
  // is still a film the viewer is watching: renewed as the server renews it. Rows live exactly as long as their session is
  // tracked (DELETE, a 410 / 404, `session.ended`, releaseSessions drop both): an ended session's reports count for nothing.
  // The window, the advance and whether a paused film renews at all are the SERVER's rule (accounts' renewalRule(): GET
  // /server `features.pinRenewal`), the built-in values only for a server that does not say — `requiresPlaying: false` (the
  // admin's switch) renews any live session, paused or not.
  const reports = new Map();
  const BUILTIN_RULE = { requiresPlaying: true, playingWindowMinutes: 10, advanceSeconds: 0.5 };
  const rule = () => session.renewalRule?.() ?? BUILTIN_RULE;
  let reportSeq = 0;
  const serverClock = () => {
    const at = session.serverNow?.();
    return Number.isFinite(at) ? at : Date.now();
  };

  function untrack(id) {
    playbackSessions.delete(id);
    reports.delete(id);
  }

  /** A position the session recorded without a report (a PATCH's `positionSeconds`). */
  function noteMark(id, position) {
    const entry = reports.get(id);
    if (entry && Number.isFinite(position)) entry.mark = position;
  }

  /** A PATCH answer (2xx, the session's full answer): its `serverTime` read as the create's is, and a session
   *  the answer names under another id (the contract lets a PATCH replace it; the renderer follows the new id) tracked
   *  under that id from now on — its owner and what it recorded carried over, so the film it plays is still "playing". */
  function notePatched(id, bytes) {
    let answer = null;
    try { answer = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes)); } catch { return; }
    if (typeof answer?.serverTime === 'string') session.noteServerClock?.(Date.parse(answer.serverTime));
    const next = answer?.sessionId;
    if (typeof next !== 'string' || next === id || !SEG.session.test(next) || !playbackSessions.has(id)) return;
    const owner = playbackSessions.get(id);
    const entry = reports.get(id);
    untrack(id);
    untrack(next);
    playbackSessions.set(next, owner);
    sessionOwners.delete(next);
    sessionOwners.set(next, owner); // (the renamed session is the same profile's)
    while (sessionOwners.size > MAX_SESSION_OWNERS) sessionOwners.delete(sessionOwners.keys().next().value);
    if (entry) reports.set(next, entry);
  }

  /** A progress report the server took (2xx), sent at `sentAt` on the server's clock. */
  function noteReport(id, report, sentAt) {
    const entry = reports.get(id);
    if (!entry) return; // a session the proxy no longer tracks: it plays nothing
    const position = Number(report?.positionSeconds);
    const advancing = report?.state === 'playing' && Number.isFinite(position) && Number.isFinite(entry.mark) && position > entry.mark + rule().advanceSeconds;
    const resumed = !entry.advancing;
    if (Number.isFinite(position)) entry.mark = position;
    entry.state = typeof report?.state === 'string' ? report.state : null;
    entry.seq = ++reportSeq;
    entry.advancing = advancing;
    if (advancing) entry.advancingAt = sentAt;
    if (advancing) session.playbackAdvanced?.({ resumed });
  }

  /** Whether the film is being watched as the server counts it (see `reports`): the latest report of a live session is not
   *  `paused`, and one of them advanced within the server's window. */
  function playing() {
    const { requiresPlaying, playingWindowMinutes } = rule();
    let latest = null;
    let advancedAt = -Infinity;
    let live = false;
    for (const [id, entry] of reports) {
      if (!playbackSessions.has(id)) continue;
      live = true;
      if (entry.seq && (!latest || entry.seq > latest.seq)) latest = entry;
      if (entry.advancingAt !== null && entry.advancingAt > advancedAt) advancedAt = entry.advancingAt;
    }
    if (!requiresPlaying) return live; // the server renews any live session, paused or not
    if (!latest || latest.state === 'paused') return false;
    return serverClock() - advancedAt <= playingWindowMinutes * 60_000;
  }

  /** The latest end, on the server's clock, of the titles the live sessions play, watched straight through from where each
   *  started (the create's start and duration; the server's capToRuntime) — null when none is known. */
  function endsAt() {
    let latest = null;
    for (const [id, entry] of reports) {
      if (playbackSessions.has(id) && Number.isFinite(entry.endsAt) && (latest === null || entry.endsAt > latest)) latest = entry.endsAt;
    }
    return latest;
  }

  function trackSession(bytes, ctx) {
    let id = null;
    let serverTime = null;
    let start = null;
    let duration = null;
    try { ({ sessionId: id, serverTime, startPositionSeconds: start, durationSeconds: duration } = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes))); } catch { return; }
    // The server's clock, to the ms: the renewal while watching is due on it (auth.cjs).
    if (typeof serverTime === 'string') session.noteServerClock?.(Date.parse(serverTime));
    if (typeof id !== 'string' || !SEG.session.test(id)) return;
    // Other sessions still live keep counting until they end (the server counts every live session of the profile).
    untrack(id);
    playbackSessions.set(id, { serverUrl: ctx.serverUrl, profileKey: ctx.profileKey });
    sessionOwners.delete(id);
    sessionOwners.set(id, { serverUrl: ctx.serverUrl, profileKey: ctx.profileKey });
    while (sessionOwners.size > MAX_SESSION_OWNERS) sessionOwners.delete(sessionOwners.keys().next().value);
    // What plays changed (a new title or place): a renewal refusal the rule predicted is judged again (auth.cjs).
    session.playbackStarted?.();
    const startedAt = typeof serverTime === 'string' && Number.isFinite(Date.parse(serverTime)) ? Date.parse(serverTime) : serverClock();
    const left = Number.isFinite(duration) && duration > 0 ? Math.max(0, duration - (Number.isFinite(start) ? start : 0)) : NaN;
    reports.set(id, { mark: typeof start === 'number' && Number.isFinite(start) ? start : null, state: null, seq: 0, advancing: false, advancingAt: null,
      endsAt: Number.isFinite(left) ? startedAt + left * 1000 : null });
    while (playbackSessions.size > MAX_TRACKED_SESSIONS) untrack(playbackSessions.keys().next().value);
  }

  // Wraps an upstream body so Chromium's cancel() aborts the upstream fetch (see header comment).
  // endOnProfileChange: an open event stream ends cleanly (instead of erroring) when the active
  // profile goes away, so the renderer sees end-of-stream rather than a network failure
  // ("Failed to load resource: net::ERR_FAILED") on every profile switch, sign-out or auth-required.
  function wrapBody(body, flight, { maxBytes = Infinity, idleMs = 0, endOnProfileChange = false, onBytes = null }, done) {
    const reader = body.getReader();
    let total = 0;
    let finished = false;
    const finish = () => {
      if (finished) return;
      finished = true;
      done();
    };
    return new ReadableStream({
      async pull(controller) {
        let idle = null;
        try {
          if (idleMs) idle = flight.timer(idleMs, 'timeout');
          const { done: end, value } = await reader.read();
          flight.clear(idle);
          if (end) { finish(); controller.close(); return; }
          total += value.byteLength;
          if (total > maxBytes) throw new Error('The server response exceeded its size limit.');
          if (onBytes) onBytes(value);
          controller.enqueue(value);
        } catch (error) {
          flight.clear(idle);
          if (endOnProfileChange && flight.reason === 'profile') {
            finish();
            controller.close();
            return;
          }
          if (flight.reason === 'timeout') stats.timeouts++;
          flight.abort('error');
          finish();
          controller.error(error);
        }
      },
      cancel() {
        stats.cancels++;
        flight.abort('cancelled');
        reader.cancel().catch(() => {});
        finish();
      },
    });
  }

  function bytesResponse(bytes, status, headers, flight, done) {
    // Buffered bodies (playlists) still go through a cancellable stream for uniformity.
    let sent = false;
    const body = new ReadableStream({
      pull(controller) {
        if (!sent) { sent = true; controller.enqueue(bytes); }
        controller.close();
        done();
      },
      cancel() { flight.abort('cancelled'); done(); },
    });
    return new Response(body, { status, headers });
  }

  async function handle(request) {
    stats.requests++;
    const enteredAt = performance.now();
    const url = new URL(request.url);
    const method = request.method.toUpperCase();

    if (!isPlainApiPath(url.pathname)) return jsonError(404, 'not_found', 'This resource does not exist.');
    const subpath = url.pathname.slice(API_PREFIX.length);
    if (isBlockedPath(subpath)) return jsonError(403, 'forbidden', 'Sign-in and profiles are handled by the Snacks app.');
    const origin = request.headers.get('origin');
    if (origin && origin !== 'snacks://app') return jsonError(403, 'forbidden', 'Cross-origin requests are not allowed.');

    const match = matchRoute(method, subpath);
    if (match.error === 'method_not_allowed') return jsonError(405, 'bad_request', 'This method is not allowed here.');
    if (!match.route) return jsonError(404, 'not_found', 'This resource does not exist.');
    const { route, params } = match;
    const kind = kindFor(route.kind);
    // The profile a tracked session was made for: a request for it is checked below.
    const sessionOwner = route.session || route.name === 'playback.session' || route.name === 'playback.progress' ? sessionOwners.get(params[0]) : undefined;
    // The renderer ended this session (whatever the answer: a failed DELETE is covered by the lease): it plays no more.
    if (route.name === 'playback.session' && method === 'DELETE') untrack(params[0]);

    const query = validateQuery(route, url.searchParams);
    if (query.error) return jsonError(400, 'bad_request', query.error);

    // Forward only Range, Accept, If-None-Match and a JSON Content-Type. Everything else
    // (cookies, Authorization, X-Forwarded-*, …) is dropped; main sets Authorization.
    const headers = new Headers();
    const range = request.headers.get('range');
    if (range !== null) {
      if (!kind.range) return jsonError(400, 'bad_request', 'Byte ranges are not supported here.');
      if (!isValidRange(range)) return jsonError(400, 'bad_request', 'Only a single byte range is supported.');
      headers.set('Range', range);
    }
    const accept = request.headers.get('accept');
    if (accept && PRINTABLE.test(accept)) headers.set('Accept', accept);
    const ifNoneMatch = request.headers.get('if-none-match');
    if (ifNoneMatch && PRINTABLE.test(ifNoneMatch)) headers.set('If-None-Match', ifNoneMatch);

    let body = null;
    let report = null; // a progress report's { state, positionSeconds } (noteReport), or a PATCH's body (noteMark)
    if (['POST', 'PUT', 'PATCH'].includes(method)) {
      const raw = await readLimited(request.body, MAX_REQUEST_BODY);
      if (raw === null) return jsonError(413, 'bad_request', 'The request body is too large.');
      if (raw.byteLength > 0) {
        if (!route.body) return jsonError(400, 'bad_request', 'This request does not take a body.');
        if (!isJsonContentType(request.headers.get('content-type'))) return jsonError(415, 'bad_request', 'Send JSON request bodies only.');
        try { JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(raw)); }
        catch { return jsonError(400, 'bad_request', 'The request body is not valid JSON.'); }
        headers.set('Content-Type', 'application/json');
        body = raw;
        if (route.name === 'playback.progress' || route.name === 'playback.session') {
          try { report = JSON.parse(new TextDecoder('utf-8').decode(raw)); } catch { report = null; }
        }
      } else if (route.body === 'json') {
        return jsonError(400, 'bad_request', 'This request needs a JSON body.');
      }
    } else if (request.body) {
      const raw = await readLimited(request.body, MAX_REQUEST_BODY);
      if (raw === null || raw.byteLength > 0) return jsonError(400, 'bad_request', 'This request does not take a body.');
    }

    let ctx = session.context();
    if (!ctx || !ctx.serverUrl) return jsonError(503, 'unreachable', 'No Snacks server is connected.');
    // A session tracked for another profile than the active one — the profile
    // left at a switch, whose mint ended that session on the server — is answered here (its DELETE, report, PATCH, a segment):
    // nothing to save, and nothing of the profile left ever goes out under the new profile's token.
    // (Only while ANOTHER profile is active: with no access at all the session's own profile is still the one it belongs to — a
    // paused PIN lapse, its pad up — and its requests get the 401 below as before; a 404 would end its session in the player.)
    if (sessionOwner && ctx.profileKey && (sessionOwner.profileKey !== ctx.profileKey || sessionOwner.serverUrl !== ctx.serverUrl)) {
      return jsonError(404, 'not_found', 'This playback session has ended.');
    }
    if (route.auth && !ctx.accessToken) return jsonError(401, 'unauthorized', 'Choose a profile to continue.');
    if (route.auth) {
      const asked = ctx;
      try { ctx = await session.ensureFresh(ctx); }
      catch (error) { return jsonError(502, error.code || 'unreachable', error.message || "Couldn't reach your Snacks server."); }
      if (!ctx || !ctx.accessToken) return jsonError(401, 'unauthorized', 'Sign in again to continue.');
      // The access changed while this request waited for its token's refresh
      // (a profile switch, the same profile activated again): it is the profile left's request — refused as abortAll refuses
      // that profile's requests in flight, never sent under the new access's token.
      if (ctx.profileKey !== asked.profileKey || ctx.generation !== asked.generation) return networkError(null, 'profile');
    }

    const flight = new Flight(ctx.profileKey);
    // (A progress report with a position: abortAll lets it finish first, KEEP_REPORT_MS at most.)
    flight.report = route.name === 'playback.progress' && method === 'POST' && Number.isFinite(Number(report?.positionSeconds));
    inflight.add(flight);
    let released = false;
    let supersedeKey = null;
    const release = () => {
      if (released) return;
      released = true;
      flight.dispose();
      inflight.delete(flight);
      if (supersedeKey && pendingStreams.get(supersedeKey) === flight) pendingStreams.delete(supersedeKey);
    };
    if (route.supersede) {
      supersedeKey = `${ctx.serverUrl}\n${params[0]}\n${route.supersede}`;
      const older = pendingStreams.get(supersedeKey);
      if (older) { stats.superseded++; older.abort('superseded'); }
      pendingStreams.set(supersedeKey, flight);
    }
    const total = flight.timer(kind.totalMs, 'timeout');

    const fetchFor = isPlaybackRoute(route) ? playbackFetch : fetchUpstream;
    let sentAt = 0;
    const sentClock = report ? serverClock() : null; // when a progress report left, on the server's clock (playing())
    try {
      let upstream;
      for (let attempt = 0; ; attempt++) {
        const upstreamUrl = new URL(`api/media/v1/${subpath}${query.query ? `?${query.query}` : ''}`, ctx.serverUrl);
        // Tokens are bound to the origin that issued them.
        if (!upstreamUrl.href.startsWith(ctx.serverUrl + 'api/media/v1/')) throw new Error('Upstream URL escaped its server.');
        if (route.auth) headers.set('Authorization', `Bearer ${ctx.accessToken}`);
        else headers.delete('Authorization');
        const headerTimer = flight.timer(kind.headersMs, 'timeout');
        sentAt = performance.now();
        try {
          upstream = await fetchFor(upstreamUrl.href, {
            method, headers, body, signal: flight.ac.signal,
            redirect: 'manual', credentials: 'omit', cache: kind.cache,
          });
        } finally {
          flight.clear(headerTimer);
        }
        if (upstream.status !== 401 || !route.auth || attempt > 0) break;
        // Access token rejected: refresh once (non-PIN profiles) and retry, else auth-required.
        upstream.body?.cancel().catch(() => {});
        let next = null;
        try { next = await session.handleUnauthorized(ctx, { sessionId: route.session || route.name === 'playback.session' || route.name === 'playback.progress' ? params[0] : null }); }
        catch (error) { release(); return jsonError(502, error.code || 'unreachable', error.message || "Couldn't reach your Snacks server."); }
        // No usable token (PIN profile, revoked device, profile switched): the renderer re-auths.
        if (!next || !next.accessToken || next.profileKey !== ctx.profileKey) {
          release();
          return jsonError(401, 'unauthorized', 'Sign in again to continue.');
        }
        if (flight.reason) { release(); return networkError(null, flight.reason); }
        stats.refreshed++;
        ctx = next;
      }
      if (supersedeKey && pendingStreams.get(supersedeKey) === flight) pendingStreams.delete(supersedeKey);
      const timing = isPlaybackRoute(route) ? serverTiming(enteredAt, sentAt, performance.now(), upstream.headers.get('server-timing')) : null;
      return await respond(upstream, { route, kind, method, params, url, flight, release, total, ctx, timing, report, sentClock });
    } catch (error) {
      const reason = flight.reason;
      if (reason === 'timeout') stats.timeouts++;
      release();
      return networkError(error, reason);
    }
  }

  async function respond(upstream, { route, kind, method, params, url, flight, release, total, ctx, timing = null, report = null, sentClock = null }) {
    const status = upstream.status;
    // A progress report the server took: what the film is doing (a PIN profile's token renews only while it plays); a
    // PATCH's position.
    if (report && status >= 200 && status < 300 && route.name === 'playback.progress') noteReport(params[0], report, sentClock);
    if (report && status >= 200 && status < 300 && route.name === 'playback.session' && method === 'PATCH') noteMark(params[0], Number(report.positionSeconds));
    // The server's clock (for that renewal): only from answers the server made just now. An image or a preview may come
    // from the HTTP cache (cache: 'default'), which replays the answer's ORIGINAL Date — days old; every other kind is
    // fetched no-store. (auth.cjs also holds back a lone reading that jumps the estimate.)
    if (kind.cache === 'no-store') session.noteDateHeader?.(upstream.headers);
    // The server ended this session: any of its routes answers 410; its PATCH or progress answers 404 when the
    // server no longer knows it (a restart). A 404 of one of its files (a segment, a subtitle) is not an end.
    if (status === 410 && (route.session || route.name === 'playback.session' || route.name === 'playback.progress')) untrack(params[0]);
    if (status === 404 && (route.name === 'playback.session' || route.name === 'playback.progress')) untrack(params[0]);
    // Redirects are refused (Chromium usually throws for redirect:'manual'; be strict anyway).
    if (status === 0 || upstream.type === 'opaqueredirect' || (status >= 300 && status < 400 && status !== 304)) {
      upstream.body?.cancel().catch(() => {});
      release();
      return jsonError(502, 'bad_response', 'The Snacks server tried to redirect this request.');
    }
    const headers = new Headers(SECURE_HEADERS);
    if (timing) headers.set('Server-Timing', timing);
    for (const name of FORWARDED_RESPONSE_HEADERS) {
      const value = upstream.headers.get(name);
      if (value !== null && PRINTABLE.test(value)) headers.set(name, value);
    }
    // (The master's: its 503 only, and the estimate only — it names no producer.)
    const segmentHeaders = route.kind === 'segment' ? SEGMENT_RESPONSE_HEADERS : route.name === 'playback.master' && status === 503 ? ['x-snacks-ready-in'] : [];
    for (const name of segmentHeaders) {
      const value = upstream.headers.get(name);
      if (value !== null && value.length <= 80 && PRINTABLE.test(value)) headers.set(name, value);
    }
    if (route.kind === 'ass') {
      const styled = upstream.headers.get(STYLED_HEADER);
      if (styled === 'true' || styled === 'false') headers.set(STYLED_HEADER, styled);
    }
    // The fetch layer already decoded gzip/br bodies, so the upstream length no longer applies.
    const encoding = upstream.headers.get('content-encoding');
    const encoded = Boolean(encoding && encoding.trim().toLowerCase() !== 'identity');
    if (encoded) headers.delete('content-length');
    const contentType = upstream.headers.get('content-type');
    const noBody = method === 'HEAD' || status === 204 || status === 304 || status === 416;

    if (status >= 400 && status !== 416) {
      // Error envelopes pass through (bounded) so the renderer can branch on `error` codes.
      headers.delete('content-range');
      headers.delete('accept-ranges');
      // A session's 410: its envelope says what the
      // end did to the token this request carried — the shell notes it before the renderer reads it (a held request's 410
      // can be the first word of the end: a request of the page that meets the dead token's 401 then asks for the PIN, or
      // nothing at all after a sign-out, instead of a silent refresh bound to be refused).
      if (status === 410 && (route.session || route.name === 'playback.session' || route.name === 'playback.progress') && !noBody
        && (isJsonContentType(contentType) || /^application\/json/i.test(contentType || ''))) {
        let bytes;
        try { bytes = await readLimited(upstream.body, MAX_ERROR_BODY); }
        catch (error) { release(); return networkError(error, flight.reason); }
        if (!bytes) { release(); return jsonError(502, 'bad_response', 'The server response is too large.'); }
        try {
          const envelope = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes));
          if (envelope && typeof envelope === 'object') session.noteAccessEnd?.(ctx, envelope, { own: true, sessionId: params[0] });
        } catch { /* not JSON: passed on as it came */ }
        headers.set('Content-Type', 'application/json; charset=utf-8');
        headers.set('Cache-Control', 'no-store');
        headers.set('Content-Length', String(bytes.byteLength));
        return bytesResponse(bytes, status, headers, flight, release);
      }
      if (noBody || !isJsonContentType(contentType) && !/^application\/json/i.test(contentType || '')) {
        upstream.body?.cancel().catch(() => {});
        release();
        const header = upstream.headers.get('retry-after');
        const retry = header ? Number(header) : NaN;
        return jsonError(status, codeForStatus(status), 'The Snacks server could not complete this request.',
          Number.isFinite(retry) && retry >= 0 ? { retryAfterSeconds: retry } : {});
      }
      headers.set('Content-Type', 'application/json; charset=utf-8');
      headers.set('Cache-Control', 'no-store');
      headers.delete('content-length');
      flight.clear(total);
      return new Response(wrapBody(upstream.body, flight, { maxBytes: MAX_ERROR_BODY, idleMs: 30_000 }, release), { status, headers });
    }

    if (noBody) {
      upstream.body?.cancel().catch(() => {});
      release();
      if (method === 'HEAD' && status < 300 && contentType) {
        if (!isAllowedType(route.kind, contentType)) return jsonError(502, 'bad_response', 'The server returned an unexpected response.');
        headers.set('Content-Type', contentType);
      }
      if (method !== 'HEAD') headers.delete('content-length');
      headers.set('Cache-Control', 'no-store');
      return new Response(null, { status, headers });
    }

    if (!isAllowedType(route.kind, contentType)) {
      upstream.body?.cancel().catch(() => {});
      release();
      return jsonError(502, 'bad_response', 'The server returned an unexpected response.');
    }
    headers.set('Content-Type', contentType);
    const cacheControl = upstream.headers.get('cache-control');
    headers.set('Cache-Control', kind.passCacheControl && cacheControl && CACHE_CONTROL.test(cacheControl) ? cacheControl : 'no-store');

    // Size caps: refuse early on declared lengths, enforce while streaming.
    const maxBytes = kind.maxBytes ?? Infinity;
    const declared = encoded ? NaN : Number(upstream.headers.get('content-length'));
    const rangeTotal = Number((/\/([0-9]+)$/.exec(upstream.headers.get('content-range') || '') || [])[1]);
    if ((Number.isFinite(declared) && declared > maxBytes) || (route.kind === 'preview' && Number.isFinite(rangeTotal) && rangeTotal > maxBytes)) {
      upstream.body?.cancel().catch(() => {});
      release();
      return jsonError(502, 'bad_response', 'The server response is too large.');
    }

    // A PATCH's answer: buffered too (a small JSON answer) — it may name the session under a new id (notePatched).
    if (route.name === 'playback.session' && method === 'PATCH' && status >= 200 && status < 300) {
      let bytes;
      try { bytes = await readLimited(upstream.body, maxBytes); }
      catch (error) { release(); return networkError(error, flight.reason); }
      if (!bytes) { release(); return jsonError(502, 'bad_response', 'The server response is too large.'); }
      notePatched(params[0], bytes);
      headers.set('Content-Length', String(bytes.byteLength));
      return bytesResponse(bytes, status, headers, flight, release);
    }

    // GET /server: buffered (a small JSON answer) — its `features` carry the server's renewal rule (the player asks it at
    // each playback create, beside the create; accounts follows it).
    if (route.name === 'server' && status === 200) {
      let bytes;
      try { bytes = await readLimited(upstream.body, maxBytes); }
      catch (error) { release(); return networkError(error, flight.reason); }
      if (!bytes) { release(); return jsonError(502, 'bad_response', 'The server response is too large.'); }
      try { session.noteServerFeatures?.(JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(bytes))?.features, ctx.serverUrl); } catch { /* not JSON: the renderer says so */ }
      headers.set('Content-Length', String(bytes.byteLength));
      return bytesResponse(bytes, status, headers, flight, release);
    }

    // A new playback session: buffered (a small JSON answer) to remember its id for releaseSessions().
    if (route.name === 'playback.create') {
      let bytes;
      try { bytes = await readLimited(upstream.body, maxBytes); }
      catch (error) { release(); return networkError(error, flight.reason); }
      if (!bytes) { release(); return jsonError(502, 'bad_response', 'The server response is too large.'); }
      trackSession(bytes, ctx);
      headers.set('Content-Length', String(bytes.byteLength));
      return bytesResponse(bytes, status, headers, flight, release);
    }

    if (kind.playlist) {
      let bytes;
      try { bytes = await readLimited(upstream.body, maxBytes); }
      catch (error) { release(); return networkError(error, flight.reason); }
      if (!bytes) { release(); return jsonError(502, 'bad_response', 'The playback playlist is too large.'); }
      let text;
      try { text = new TextDecoder('utf-8', { fatal: true }).decode(bytes); }
      catch { release(); return jsonError(502, 'bad_response', 'The playback playlist is not valid text.'); }
      const problem = validatePlaylist(text, url.pathname, params[0]);
      if (problem) { release(); return jsonError(502, 'bad_response', problem); }
      headers.set('Content-Length', String(bytes.byteLength));
      return bytesResponse(bytes, status, headers, flight, release);
    }

    if (!upstream.body) { release(); return new Response(null, { status, headers }); }
    const endOnProfileChange = route.kind === 'sse';
    // A session end that says what it did to the token (`pinRequired`, or `signedOut`, beside
    // `tokenRevoked: true`): the shell learns it at once, so a request of this page that meets the dead token's 401 asks for
    // the PIN, mints silently, or (signed out) asks nothing — never a silent refresh bound to be refused. `signedOut` speaks
    // for the session's device: taken only for a session
    // this proxy created for the stream's profile (asked before it is untracked). The shell is told after this chunk is
    // handed on (a sign-out ends the access, which ends this stream: never mid-read).
    const onBytes = route.kind === 'sse' ? createEndedScanner((id, ended) => {
      const owner = playbackSessions.get(id);
      const own = Boolean(owner) && owner.profileKey === ctx.profileKey && owner.serverUrl === ctx.serverUrl;
      untrack(id);
      if (ended?.tokenRevoked === true) queueMicrotask(() => session.noteAccessEnd?.(ctx, ended, { own, stream: true, sessionId: id }));
    }, (revoked) => {
      // This device's own stream says its sign-in ended (auth.revoked {device} — an older server says it
      // only here, its session end pairing `pinRequired` with it): the shell learns it as it passes too —
      // the device's sign-in forgotten, the access ended — so nothing more goes upstream with the dead token while the
      // renderer takes the user to sign-in. Only the explicit reason: a reasonless one is the renderer's to read.
      if (revoked?.reason === 'device') queueMicrotask(() => session.noteAccessEnd?.(ctx, { tokenRevoked: true, signedOut: 'device' }, { own: true, stream: true }));
    }) : null;
    return new Response(wrapBody(upstream.body, flight, { maxBytes, idleMs: kind.idleMs, endOnProfileChange, onBytes }, release), { status, headers });
  }

  // Aborts every in-flight upstream request (profile switch, sign-out, server change) — a position-bearing progress report already
  // on its way only after KEEP_REPORT_MS unless answered by then: the rest end at once (the event stream too).
  // Its answer speaks for an access that has ended: a 401 is not refreshed (handleUnauthorized is generation-bound) and its 410
  // is not noted (noteAccessEnd is too); the renderer's player has closed by then.
  function abortAll(reason = 'profile') {
    for (const flight of inflight) {
      if (flight.report && !flight.reason) flight.timer(KEEP_REPORT_MS, reason);
      else flight.abort(reason);
    }
  }

  /**
   * Ends the playback sessions the renderer can no longer end (it crashed): DELETE without positionSeconds
   * for each one the active profile on the connected server owns; the others are forgotten (their profile's
   * token is gone, so the lease ends them). Resolves to the number of DELETEs sent.
   */
  async function releaseSessions() {
    const ctx = session.context();
    const owned = [];
    for (const [id, owner] of playbackSessions) {
      if (ctx && ctx.accessToken && owner.serverUrl === ctx.serverUrl && owner.profileKey === ctx.profileKey) owned.push(id);
    }
    playbackSessions.clear();
    reports.clear();
    await Promise.all(owned.map(id => handle(new Request(`snacks://app${API_PREFIX}playback/sessions/${id}`, { method: 'DELETE' }))
      .then(response => response.arrayBuffer())
      .catch(() => {})));
    return owned.length;
  }

  return {
    handle, abortAll, releaseSessions,
    trackedSessions: () => [...playbackSessions.keys()],
    playing,
    endsAt,
    stats: () => ({ ...stats, inflight: inflight.size, trackedSessions: playbackSessions.size }),
  };
}

module.exports = { createProxy, createEndedScanner, isPlaybackRoute, jsonError, SECURE_HEADERS, REFRESH_SKEW_MS };
