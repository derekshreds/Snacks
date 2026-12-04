'use strict';
// A tiny fake Snacks server (Player API v1 subset) for shell tests. Listens on 127.0.0.1:0.
//
// Accounts: alice / alice-password (id 1, no PIN); family / family-password (household-scoped:
// Parent id 10 without PIN, Kid id 11 with PIN 1234, restricted).
// Every request is recorded (method, path, selected headers, whether the client hung up early).
// Tests can install `override(req, res, url)` to script special responses.

const http = require('node:http');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const API = '/api/media/v1/';
const USERS = {
  1: { id: 1, username: 'alice', displayName: 'Alice', hasPin: false, restricted: false, avatar: { color: '#d9a25b', initials: 'A' } },
  10: { id: 10, username: 'family', displayName: 'Parent', hasPin: false, restricted: false, avatar: { color: '#3b82f6', initials: 'P' } },
  11: { id: 11, username: 'kid', displayName: 'Kid', hasPin: true, pinLength: 4, restricted: true, avatar: { color: '#22c55e', initials: 'K' } },
};
const LOGINS = {
  alice: { password: 'alice-password', userId: 1, household: null },
  family: { password: 'family-password', userId: 10, household: [10, 11] },
};
const PINS = { 11: '1234' };
const ARTWORK_BYTES = Buffer.from('/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDAoKCgoKDBALDAwMDBAQDA4PEA8ODAwTExQUExMcGxsbHCAgICAgICAgICD/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==', 'base64');

/** The artwork key the fake answers as a resume frame (`private, no-store`). */
const RESUME_FRAME_KEY = 'f0'.repeat(32);

function createFakeUpstream({ media = null } = {}) {
  const requests = [];
  const refreshTokens = new Map(); // token → { userId, household, revoked }
  const pins = { ...PINS };        // per instance: setPin() changes one profile's PIN
  // The profile as this server describes it now: `hasPin` follows setPin() (a PIN set while playing is a
  // credential change the answers must show).
  const userView = (id) => (USERS[id] ? { ...USERS[id], hasPin: Boolean(pins[id]) } : undefined);
  const accessTokens = new Map();  // token → { userId, expiresAt, pinVerified, device }
  const issued = new Set();        // every token string ever issued (leak checks)
  const open = new Set();
  const options = {
    accessTtlMs: 12 * 3600_000,
    // PIN token renewal while a session is live: `POST /auth/token` with `renew: true` and a live, PIN-verified
    // access token of that device and profile as the bearer renews it while `liveSession(userId)` says one of its playback
    // sessions is live — a token of `renewTtlMs` (RenewedAccessTokenLifetime, 30 min), never past 24 h after the
    // PIN was entered (PinRenewalHorizon; the chain's anchor). false = a server without it (an older server: 403
    // pin_required, as for any PIN profile without its PIN).
    pinRenewal: false,
    renewTtlMs: 30 * 60_000,
    pinHorizonMs: 24 * 3600_000,
    // The device's token-request budget (AttemptThrottle): every /auth/token call spends one; burst 10,
    // one more every 6 s; over it → 429 too_many_attempts with Retry-After. false: no budget (older servers had none here).
    tokenBudget: true,
    liveSession: () => false,
    // The owner's decision (renewal while playing): a renewal is granted only while a
    // LIVE session of the profile reported an ADVANCING `playing` position (a progress report more than 0.5 s past the position
    // it last recorded: its start position before any report, else its previous report of any state or a PATCH's / DELETE's
    // positionSeconds) within `playingWindowMs` (PinRenewalPlayingWindowMinutes, 10) on the server's clock; else 403
    // pin_required, never sticky. The record is `playback` below (fed by this fake's own routes and media-api.cjs's).
    // false = a server that renews without this rule.
    renewWhilePlaying: false,
    playingWindowMs: 10 * 60_000,
    // The rest of the renewal rule, as `GET /server` advertises it (`advertiseRule`:
    // `features.pinRenewal`, built from these options; false = an older server, which sends no such member). A report
    // advances when it is more than `advanceSeconds` past the mark; with `capToRuntime` a renewal also ends no later than the
    // playing title's end watched straight through from where its session started (the create's start and the version's
    // duration: playback.opened's `endsAt`) plus `runtimeSlackMs`. `renewWhilePlaying` is the rule's `requiresPlaying`.
    advanceSeconds: 0.5,
    capToRuntime: false,
    runtimeSlackMs: 30 * 60_000,
    advertiseRule: false,
    // A renewal that would not move the bearer's end by at least 1 min answers 403 pin_required (a server without the
    // playing rule: 200 with the same expiresAt at the 24 h horizon). null follows the server the case models: with
    // renewWhilePlaying 60 s, without it 0.
    minRenewGainMs: null,
    // The server's clock (ms): token expiry and the `Date` header of every answer follow it (the PIN renewal cases move it with a device
    // clock of their own).
    serverNow: () => Date.now(),
    serverFeatures: {},            // members merged into GET /server's `features` (e.g. { accessEndReason: true })
    segmentHeaderDelayMs: 0,       // hold segment responses before headers (on-demand emulation)
    segmentBodyDelayMs: 0,         // send segment headers, then stall before the body
    override: null,
  };
  // renewWhilePlaying's record of the playback sessions, exactly as the server keeps it: per session the position it last RECORDED — its start position until a report, then the
  // position of its previous progress report of ANY state, or the one a PATCH or `DELETE …?positionSeconds=` carried — and
  // the server's clock at its latest ADVANCING report (`playing`, more than 0.5 s past that recorded position). Only LIVE
  // sessions count: one that ended (DELETEd, lapsed, ended by the server) no longer lets a token be renewed. Keyed on the
  // device that made the session, as the server keeps it (another device's sessions never count): the bearer's device (its
  // access token's refresh token) at the create.
  // sessionId → { userId, device, mark, advancingAt, live, state, seq, endsAt }
  // `sessionOf`: a session this fake did not see opened (a case's own create answer), or opened without a device, belongs to
  // the device whose bearer first reports on it — never to any device. The latest report (by arrival, `seq`) of the
  // device's live sessions of the profile must not say `paused`.
  const playback = new Map();
  let reportSeq = 0;
  const sessionOf = (id, { userId = null, device = null } = {}) => {
    let entry = playback.get(id);
    if (!entry) {
      entry = { userId, device, mark: null, advancingAt: null, live: true, state: null, seq: 0, endsAt: null };
      playback.set(id, entry);
    }
    if (entry.device === null && device !== null) entry.device = device;
    if (entry.userId === null && userId !== null) entry.userId = userId;
    return entry;
  };
  /** The live sessions of `userId` the device `device` made (an entry not yet bound to a device belongs to none). */
  const liveOf = (userId, device) => [...playback.values()].filter((entry) => entry.live && entry.device !== null && entry.device === device
    && (entry.userId === null || entry.userId === userId));
  const playbackModel = {
    /** A session was created by `device` (the creating bearer's refresh token; null: any): `startPosition` is the position
     *  its create answer starts at (`startPositionSeconds`). */
    opened(id, { userId = null, device = null, startPosition = null, endsAt = null } = {}) {
      playback.set(id, { userId, device, mark: Number.isFinite(startPosition) ? startPosition : null, advancingAt: null, live: true, state: null, seq: 0,
        endsAt: Number.isFinite(endsAt) ? endsAt : null });
    },
    /** A PATCH's or a DELETE's `positionSeconds` (a position the session recorded without a report). */
    recorded(id, position) {
      if (Number.isFinite(position)) sessionOf(id).mark = position;
    },
    /** A progress report the server took (any state), by the bearer of `owner` ({ userId, device }): advancing when `playing`
     *  and more than `advanceSeconds` past the recorded position. */
    reported(id, state, position, owner = {}) {
      const entry = sessionOf(id, owner);
      if (state === 'playing' && Number.isFinite(position) && Number.isFinite(entry.mark) && position > entry.mark + options.advanceSeconds) entry.advancingAt = options.serverNow();
      if (Number.isFinite(position)) entry.mark = position;
      entry.state = typeof state === 'string' ? state : null;
      entry.seq = ++reportSeq;
    },
    /** The session ended (DELETE, its lease, the server): its reports count no more. */
    ended(id) {
      const entry = playback.get(id);
      if (entry) entry.live = false;
    },
    /** A session renamed by its own PATCH (media-api's patchNewSession). */
    renamed(from, to) {
      const entry = playback.get(from);
      if (!entry) return;
      playback.delete(from);
      playback.set(to, entry);
    },
    /** Whether a live session of `userId` made by `device` (the renewing bearer's) reported an advancing `playing` position
     *  within `playingWindowMs` — another device's never counts. */
    playing(userId, device = null) {
      const at = options.serverNow();
      const mine = liveOf(userId, device);
      const latest = mine.filter((entry) => entry.seq > 0).sort((a, b) => b.seq - a.seq)[0];
      if (latest?.state === 'paused') return false;
      return mine.some((entry) => entry.advancingAt !== null && at - entry.advancingAt <= options.playingWindowMs);
    },
    /** Whether `device` holds a live session of `userId` (a renewal's first condition, whatever the rule). */
    live(userId, device = null) {
      return liveOf(userId, device).length > 0;
    },
    /** The latest straight-through end (server clock, ms) of `device`'s live sessions of `userId` (capToRuntime), or null. */
    endsAt(userId, device = null) {
      const ends = liveOf(userId, device).map((entry) => entry.endsAt).filter(Number.isFinite);
      return ends.length ? Math.max(...ends) : null;
    },
    get sessions() { return playback; },
  };
  const counters = { artwork: 0, frames: 0, sessionDeletes: [], loginPlatforms: [], renewals: 0, renewalsRefused: 0, budgetRefused: 0 };
  const sockets = new Set();

  const token = prefix => {
    const value = `${prefix}_${crypto.randomBytes(24).toString('hex')}`;
    issued.add(value);
    return value;
  };
  const send = (res, status, body, headers = {}) => {
    const text = body === undefined ? '' : JSON.stringify(body);
    res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(text), ...headers });
    res.end(text);
  };
  const readBody = req => new Promise(resolve => {
    let text = '';
    req.on('data', chunk => { text += chunk; });
    req.on('end', () => { try { resolve(text ? JSON.parse(text) : {}); } catch { resolve(null); } });
  });
  const bearer = req => (req.headers.authorization || '').replace(/^Bearer /, '');
  const accessUser = req => {
    const entry = accessTokens.get(bearer(req));
    return entry && entry.expiresAt > options.serverNow() ? userView(entry.userId) : null;
  };
  const issueAccess = (userId, { pinVerified = false, device = null, anchor = null, ttlMs = options.accessTtlMs } = {}) => {
    const value = token('at');
    const at = options.serverNow();
    const expiresAt = at + ttlMs;
    // anchor: when the PIN was entered (a PIN-verified mint: now; a renewal: its chain's).
    accessTokens.set(value, { userId, expiresAt, pinVerified, device, anchor: pinVerified ? anchor ?? at : null });
    return { accessToken: value, expiresAt: new Date(expiresAt).toISOString() };
  };
  /** A renewal's least gain: `minRenewGainMs`, else the server the case models (with the playing rule 60 s, without it 0). */
  const minimumGainMs = () => options.minRenewGainMs ?? (options.renewWhilePlaying ? 60_000 : 0);
  /** `features.pinRenewal` as the server sends it: every member, from the options this fake renews by. */
  const renewalRule = () => ({
    requiresPlaying: Boolean(options.renewWhilePlaying),
    playingWindowMinutes: options.playingWindowMs / 60_000,
    advanceSeconds: options.advanceSeconds,
    renewedLifetimeMinutes: options.renewTtlMs / 60_000,
    horizonHours: options.pinHorizonMs / 3_600_000,
    minimumExtensionSeconds: minimumGainMs() / 1000,
    capToRuntime: Boolean(options.capToRuntime),
    runtimeSlackMinutes: options.runtimeSlackMs / 60_000,
  });
  const budgets = new Map(); // device refresh token → { tokens, at }
  /** One request of the device's budget (burst 10, one more per 6 s); the seconds to wait when it is spent, else 0. */
  const spend = (device) => {
    if (!options.tokenBudget) return 0;
    const now = options.serverNow();
    const bucket = budgets.get(device) ?? { tokens: 10, at: now };
    bucket.tokens = Math.min(10, bucket.tokens + (now - bucket.at) / 6000);
    bucket.at = now;
    budgets.set(device, bucket);
    if (bucket.tokens < 1) return Math.max(1, Math.ceil((1 - bucket.tokens) * 6));
    bucket.tokens -= 1;
    return 0;
  };

  function sendFile(req, res, file, type, extraHeaders = {}, bodyDelayMs = 0) {
    const size = fs.statSync(file).size;
    const headers = { 'Content-Type': type, 'Accept-Ranges': 'bytes', ...extraHeaders };
    const match = /^bytes=(\d*)-(\d*)$/.exec(req.headers.range || '');
    let start = 0;
    let end = size - 1;
    let status = 200;
    if (match) {
      start = match[1] === '' ? size - Number(match[2]) : Number(match[1]);
      end = match[1] !== '' && match[2] !== '' ? Math.min(Number(match[2]), size - 1) : size - 1;
      status = 206;
      headers['Content-Range'] = `bytes ${start}-${end}/${size}`;
    }
    headers['Content-Length'] = end - start + 1;
    res.writeHead(status, headers);
    if (req.method === 'HEAD') return res.end();
    const pipe = () => {
      if (res.destroyed) return;
      const stream = fs.createReadStream(file, { start, end });
      stream.on('data', chunk => { req.record.bytes += chunk.length; });
      stream.pipe(res);
      res.on('close', () => stream.destroy());
    };
    if (bodyDelayMs) {
      res.flushHeaders();
      setTimeout(pipe, bodyDelayMs);
    } else pipe();
    return undefined;
  }

  async function route(req, res, url) {
    const sub = url.pathname.slice(API.length);
    if (sub === 'server' && req.method === 'GET') {
      // `features`: a server that sends `features.accessEndReason` adds it here (ServerController) —
      // options.serverFeatures, merged. `pinRenewal`, the renewal rule (advertiseRule); serverFeatures can replace it (a malformed one, a case's).
      const rule = options.advertiseRule ? { pinRenewal: renewalRule() } : {};
      return send(res, 200, { name: 'Fake Snacks', version: '9.9.9-test', apiVersion: 1, mediaServer: { accountsConfigured: true, householdProfiles: true }, features: { music: true, ...rule, ...options.serverFeatures } });
    }
    if (sub === 'auth/login' && req.method === 'POST') {
      const input = await readBody(req);
      const login = input && LOGINS[input.username];
      if (!login || input.password !== login.password) return send(res, 401, { error: 'unauthorized', message: 'Wrong username or password.' });
      counters.loginPlatforms.push({ deviceName: input.deviceName, platform: input.platform });
      const refreshToken = token('rt');
      refreshTokens.set(refreshToken, { userId: login.userId, household: login.household, revoked: false });
      const user = userView(login.userId);
      const accessPart = user.hasPin ? { accessToken: null, expiresAt: null } : issueAccess(user.id);
      return send(res, 200, { refreshToken, ...accessPart, user, householdScoped: Boolean(login.household) });
    }
    if (sub === 'profiles' && req.method === 'GET') {
      const device = refreshTokens.get(bearer(req));
      if (!device || device.revoked) return send(res, 401, { error: 'unauthorized', message: 'Device revoked.' });
      return send(res, 200, { items: (device.household || [device.userId]).map(id => userView(id)) });
    }
    if (sub === 'auth/token' && req.method === 'POST') {
      const input = await readBody(req);
      const device = input && refreshTokens.get(input.refreshToken);
      if (!device || device.revoked) return send(res, 401, { error: 'unauthorized', message: 'Device revoked.' });
      const wait = spend(input.refreshToken);
      if (wait > 0) {
        counters.budgetRefused++;
        return send(res, 429, { error: 'too_many_attempts', message: 'Too many profile token requests from this device. Wait a moment and try again.', retryAfterSeconds: wait }, { 'Retry-After': String(wait), 'Cache-Control': 'no-store' });
      }
      const userId = input.profileId ?? device.userId;
      if (!(device.household || [device.userId]).includes(userId)) return send(res, 403, { error: 'forbidden', message: 'Not in this household.' });
      if (pins[userId] && input.renew === true && !input.pin) {
        const current = accessTokens.get(bearer(req));
        const device = current?.device ?? null;
        const playing = !options.renewWhilePlaying || playbackModel.playing(userId, device);
        // A live session of the profile on this device (always required): `liveSession` when a case scripts it, else the record.
        const live = options.liveSession ? options.liveSession(userId) : playbackModel.live(userId, device);
        const renewable = options.pinRenewal && current && current.expiresAt > options.serverNow() && current.userId === userId
          && current.pinVerified && current.device === input.refreshToken && live && playing;
        if (!renewable) {
          counters.renewalsRefused++;
          return send(res, 403, { error: 'pin_required', message: 'PIN required.' });
        }
        // RenewedExpiry: min(now + 30 min, anchor + 24 h); a chain at its horizon is refused.
        let ttlMs = Math.min(options.renewTtlMs, current.anchor + options.pinHorizonMs - options.serverNow());
        // capToRuntime: no later than the playing title's straight-through end plus the slack.
        const ends = options.capToRuntime ? playbackModel.endsAt(userId, device) : null;
        if (Number.isFinite(ends)) ttlMs = Math.min(ttlMs, ends + options.runtimeSlackMs - options.serverNow());
        if (!(ttlMs > 0)) {
          counters.renewalsRefused++;
          return send(res, 403, { error: 'pin_required', message: 'Enter the PIN for this profile.' });
        }
        const minGainMs = minimumGainMs();
        if (options.serverNow() + ttlMs - current.expiresAt < minGainMs) {
          counters.renewalsRefused++;
          return send(res, 403, { error: 'pin_required', message: 'PIN required.' });
        }
        counters.renewals++;
        return send(res, 200, { ...issueAccess(userId, { pinVerified: true, device: input.refreshToken, anchor: current.anchor, ttlMs }), user: userView(userId) });
      }
      if (pins[userId]) {
        if (!input.pin) return send(res, 403, { error: 'pin_required', message: 'PIN required.' });
        // pin_invalid carries retryAfterSeconds only while a PIN lock runs: none here.
        if (input.pin !== pins[userId]) return send(res, 403, { error: 'pin_invalid', message: 'Wrong PIN.' });
      }
      return send(res, 200, { ...issueAccess(userId, { pinVerified: Boolean(pins[userId]), device: input.refreshToken }), user: userView(userId) });
    }
    if (sub === 'auth/logout' && req.method === 'POST') {
      const device = refreshTokens.get(bearer(req));
      if (device) device.revoked = true;
      res.writeHead(204).end();
      return undefined;
    }

    // Everything below needs a valid access token.
    const user = accessUser(req);
    if (!user) return send(res, 401, { error: 'unauthorized', message: 'Access token invalid or expired.' });
    if (sub === 'home' && req.method === 'GET') return send(res, 200, { featured: [], rows: [{ id: 'mylist', title: 'My list', kind: 'posters', items: [] }], viewer: user.id }, { ETag: `"home-${user.id}"` });
    if (sub === 'me' && req.method === 'GET') return send(res, 200, user);
    // A resume frame (a second artwork-token family, answered `private, no-store`).
    if (sub === `artwork/${RESUME_FRAME_KEY}`) {
      counters.frames++;
      res.writeHead(200, { 'Content-Type': 'image/jpeg', 'Content-Length': ARTWORK_BYTES.length, 'Cache-Control': 'private, no-store' });
      return res.end(ARTWORK_BYTES);
    }
    if (/^artwork\/[0-9a-f]{64}$/.test(sub)) {
      counters.artwork++;
      res.writeHead(200, { 'Content-Type': 'image/jpeg', 'Content-Length': ARTWORK_BYTES.length, 'Cache-Control': 'private, max-age=31536000, immutable' });
      return res.end(ARTWORK_BYTES);
    }
    let m = /^playback\/sessions\/([A-Za-z0-9_-]+)(\/.*)?$/.exec(sub);
    if (m) {
      const rest = m[2] || '';
      if (!rest && req.method === 'DELETE') {
        counters.sessionDeletes.push({ id: m[1], positionSeconds: url.searchParams.get('positionSeconds') });
        const raw = url.searchParams.get('positionSeconds');
        if (raw !== null && raw !== '') playbackModel.recorded(m[1], Number(raw));
        playbackModel.ended(m[1]);
        res.writeHead(204).end();
        return undefined;
      }
      if (!rest && req.method === 'PATCH') {
        // A position the session recorded (renewWhilePlaying's mark); the answer is a minimal session view.
        const body = await readBody(req);
        playbackModel.recorded(m[1], Number(body?.positionSeconds));
        return send(res, 200, { sessionId: m[1], startPositionSeconds: Number(body?.positionSeconds) || 0 });
      }
      if (rest === '/progress' && req.method === 'POST') {
        const body = await readBody(req);
        const owner = accessTokens.get(bearer(req));
        playbackModel.reported(m[1], body?.state, Number(body?.positionSeconds), { userId: owner?.userId ?? null, device: owner?.device ?? null });
        return send(res, 200, { expiresAt: new Date(Date.now() + 60_000).toISOString(), echo: body });
      }
      if (rest === '/file' && media) return sendFile(req, res, media.bigMp4, 'video/mp4');
      if (rest === '/master.m3u8') {
        res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
        return res.end('#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-INDEPENDENT-SEGMENTS\n#EXT-X-STREAM-INF:BANDWIDTH=1800000,CODECS="avc1.64001e,mp4a.40.2",RESOLUTION=640x360\nvideo/v0/plan1/index.m3u8\n');
      }
      m = /^\/video\/v0\/plan1\/(index\.m3u8|init\.mp4|[0-9]+\.m4s)$/.exec(rest);
      if (m && media) {
        const file = path.join(media.hlsDir, m[1]);
        if (!fs.existsSync(file)) return send(res, 404, { error: 'not_found', message: 'No such segment.' });
        if (m[1] === 'index.m3u8') {
          res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
          return res.end(fs.readFileSync(file));
        }
        const type = m[1] === 'init.mp4' ? 'video/mp4' : 'video/iso.segment';
        if (options.segmentHeaderDelayMs && m[1] !== 'init.mp4') {
          await new Promise(resolve => setTimeout(resolve, options.segmentHeaderDelayMs));
          if (res.destroyed || req.record.closedEarly) return undefined;
        }
        return sendFile(req, res, file, type, {}, m[1] === 'init.mp4' ? 0 : options.segmentBodyDelayMs);
      }
    }
    return send(res, 404, { error: 'not_found', message: 'Not found.' });
  }

  const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://upstream');
    const record = {
      method: req.method, path: url.pathname, query: url.search, range: req.headers.range || null,
      authorization: req.headers.authorization || null, cookie: req.headers.cookie || null,
      forwarded: req.headers['x-forwarded-for'] || null, contentType: req.headers['content-type'] || null,
      ifNoneMatch: req.headers['if-none-match'] || null, bytes: 0, closedEarly: null, done: false,
      at: Date.now(), // when it arrived (this machine's clock: a case orders it against its own marks)
    };
    req.record = record;
    requests.push(record);
    res.setHeader('Date', new Date(options.serverNow()).toUTCString());
    open.add(record);
    res.on('close', () => {
      record.closedEarly = !res.writableFinished;
      record.done = true;
      open.delete(record);
    });
    Promise.resolve()
      .then(() => (options.override ? options.override(req, res, url) : false))
      .then(handled => (handled ? undefined : route(req, res, url)))
      .catch(() => { if (!res.headersSent) send(res, 500, { error: 'internal', message: 'boom' }); else res.destroy(); });
  });
  server.on('connection', socket => {
    sockets.add(socket);
    socket.on('close', () => sockets.delete(socket));
  });

  return {
    options,
    requests,
    counters,
    issued,
    refreshTokens,
    accessTokens,
    get open() { return [...open]; },
    url: null,
    async start() {
      await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
      this.url = `http://127.0.0.1:${server.address().port}`;
      return this.url;
    },
    async stop() {
      for (const socket of sockets) socket.destroy();
      await new Promise(resolve => server.close(resolve));
    },
    /** renewWhilePlaying's record: opened / recorded / reported / ended / renamed / playing(userId, device) / sessions. */
    playback: playbackModel,
    /** The profile an answer's bearer is (null: none, or expired). */
    userOf: accessUser,
    /** The device an answer's bearer was minted for (its refresh token; null: none, or expired) — the renewal record's key. */
    deviceOf: req => (accessUser(req) ? accessTokens.get(bearer(req))?.device ?? null : null),
    expireAccessTokens() {
      for (const entry of accessTokens.values()) entry.expiresAt = 0;
    },
    revokeAll() {
      for (const entry of refreshTokens.values()) entry.revoked = true;
    },
    /** The profile can no longer be used on any device that lists it as a household profile (`signedOut:
     *  "profile"`: disabled, deleted or out of the household): POST /auth/token for it answers 403 forbidden there. On a device
     *  it is the sign-in's OWN profile of, the device itself ends (the real server's FindDeviceAsync joins user.Enabled — it
     *  no longer finds the device, so POST /auth/token and GET /profiles with its refresh token answer 401, not a 403 that
     *  unlists the profile while the device stays signed in). */
    excludeProfile(userId) {
      for (const entry of refreshTokens.values()) {
        if (entry.userId === userId) { entry.revoked = true; continue; }
        if (Array.isArray(entry.household)) entry.household = entry.household.filter(id => id !== userId);
      }
    },
    /** `features.pinRenewal` as GET /server sends it with `advertiseRule`. */
    renewalRule,
    /** An admin adds (or clears, with null) a profile's PIN (its `hasPin` follows in every answer). */
    setPin(userId, pin) {
      if (pin) pins[userId] = pin;
      else delete pins[userId];
    },
  };
}

module.exports = { createFakeUpstream, USERS, RESUME_FRAME_KEY };
