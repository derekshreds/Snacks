'use strict';
// Server connection, sign-in, household profiles and tokens.
//
// Rules:
// - Refresh tokens are device credentials: kept in memory and, when remembered, persisted with
//   safeStorage in userData/credentials/<loginId>.bin (mode 0600, atomic), keyed by
//   (server URL, signed-in user id) and bound to them inside the encrypted payload.
// - Access tokens live in memory only. Switching profile discards the previous one (the server
//   has no single-token revocation endpoint), so switching back to a PIN profile re-asks the PIN.
// - PINs are forwarded to /auth/token once and never stored or logged.
// - A 401 on a non-PIN profile refreshes silently once; PIN profiles get an `auth-required`
//   event instead. PIN profiles always re-prompt after a restart (no access token survives).

const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const { ShellError } = require('./errors.cjs');
const { normalizeServerUrl } = require('./security.cjs');
const { writeFileAtomic, readJsonFile, createQueue, ensurePrivateDir } = require('./files.cjs');

const STATE_FILE = 'accounts.json';
const CREDENTIALS_DIR = 'credentials';
const MAX_STATE_BYTES = 256 * 1024;
const MAX_RESPONSE_BYTES = 1024 * 1024;
const REFRESH_SKEW_MS = 60_000;
// Renewal while watching: the renewal timer re-reads the clocks at least this often, so a sleep or a clock
// jump never leaves it on a stale reading; a wall clock that moved this much more (or less) than the monotonic one between
// two readings jumped.
const RENEW_CHECK_MS = 30_000;
const CLOCK_JUMP_MS = 2_000;
// The least a renewal must add to the token's end to count as one (the server is to refuse one that adds < 1 min).
const RENEW_MIN_GAIN_MS = 60_000;
// A renewal whose transient refusal (429 / 5xx, unreachable) waits past the token's end is asked once more this long
// before that end — giving up showed the PIN pad while the film PLAYED.
const LAST_TRY_MS = 3000;
// A wait for the runtime cap's estimate (the create's duration against the server's timeline end) errs this much late.
const RUNTIME_TOLERANCE_MS = 120_000;
// A 'profile' end's re-list of what the device may still use (GET /profiles): the renderer's next read of the profiles
// waits for it at most this long (a slower or failed answer: the ended profile is dropped). Re-lists
// chain (each waits for the one before, relist()), so n 'profile' ends in a row on a silent server wait at most n times this:
// two ends ≈ 8 s — bounded, never a hang.
const RELIST_TIMEOUT_MS = 4000;
// One mint per end (a double silent re-authentication was seen under load): an end is minted for once. A mint
// covers the end it was made for for this long — a later word of that end (a second report's 410, its event behind a 401) asks
// nothing more; a mint a 401 of no session's request made covers the end word that follows it within this time.
const REMINT_FRESH_MS = 8000;
// How long a 401 of the profile being left waits for another profile's parked 200 to be settled: the renderer
// settles it in the same turn as its answer lands — a bound only for a renderer that never does.
const PARK_WAIT_MS = 2000;
// The per-login wait after a 429 that gives no Retry-After (a default when it is absent: a reverse proxy's 429 — the
// Snacks server always sends retryAfterSeconds): retryRenewal's first backoff (5 s).
const MINT_WAIT_DEFAULT_MS = 5000;
// The cap on that per-login wait: a login's wait never runs past 5 minutes from the 429 that set it — a larger Retry-After (a
// misconfigured proxy) is clamped, so it cannot hold that login's automatic re-mints until the app restarts.
const MINT_WAIT_MAX_MS = 5 * 60 * 1000;

/**
 * The PIN renewal rule: what the server
 * says in GET /server `features.pinRenewal`, validated member by member. A server before it sends no such member: the
 * built-in rule, which is that server's default — playing required, a 10-minute window, a 0.5 s advance, a 60 s least gain,
 * asked REFRESH_SKEW_MS before the token's end, no known lifetime, horizon or runtime cap (`advertised: false`). A member
 * that is absent, of the wrong type or out of range falls back to the built-in value (null: not known — no prediction is
 * made from it).
 */
const BUILTIN_RENEWAL_RULE = Object.freeze({
  advertised: false, requiresPlaying: true, playingWindowMinutes: 10, advanceSeconds: 0.5, renewedLifetimeMinutes: null,
  horizonHours: null, minimumExtensionSeconds: RENEW_MIN_GAIN_MS / 1000, capToRuntime: false, runtimeSlackMinutes: null,
});
function parseRenewalRule(features) {
  const raw = features && typeof features === 'object' ? features.pinRenewal : null;
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return BUILTIN_RENEWAL_RULE;
  const number = (value, min, max) => (typeof value === 'number' && Number.isFinite(value) && value >= min && value <= max ? value : null);
  const flag = (value) => (typeof value === 'boolean' ? value : null);
  const builtin = BUILTIN_RENEWAL_RULE;
  return Object.freeze({
    advertised: true,
    requiresPlaying: flag(raw.requiresPlaying) ?? builtin.requiresPlaying,
    playingWindowMinutes: number(raw.playingWindowMinutes, 0.01, 1440) ?? builtin.playingWindowMinutes,
    advanceSeconds: number(raw.advanceSeconds, 0, 60) ?? builtin.advanceSeconds,
    renewedLifetimeMinutes: number(raw.renewedLifetimeMinutes, 0.01, 525_600) ?? null,
    horizonHours: number(raw.horizonHours, 0.01, 87_600) ?? null,
    minimumExtensionSeconds: number(raw.minimumExtensionSeconds, 0, 86_400) ?? builtin.minimumExtensionSeconds,
    capToRuntime: flag(raw.capToRuntime) ?? false,
    runtimeSlackMinutes: number(raw.runtimeSlackMinutes, 0, 10_080) ?? null,
  });
}
const sameRule = (a, b) => Object.keys(BUILTIN_RENEWAL_RULE).every((key) => a[key] === b[key]);
const TOKEN = /^[\x21-\x7e]{16,4096}$/;
const ERROR_CODE = /^[a-z_]{1,64}$/;
const PROFILE_KEY = /^p[0-9a-f]{32}$/;

// ── Small validators ────────────────────────────────────────────────────────────────────────
function cleanString(value, max) {
  if (typeof value !== 'string') return '';
  const trimmed = value.trim();
  return trimmed.length <= max && !/[\u0000-\u001f\u007f]/.test(trimmed) ? trimmed : '';
}

function initialsOf(name) {
  return name.split(/\s+/).filter(Boolean).slice(0, 2).map(part => [...part][0]).join('').toUpperCase() || '?';
}

// Only known, validated fields of a server User reach state or the renderer.
function sanitizeUser(raw) {
  if (!raw || typeof raw !== 'object') return null;
  if (!Number.isSafeInteger(raw.id) || raw.id <= 0) return null;
  const username = cleanString(raw.username, 64);
  if (!username) return null;
  const displayName = cleanString(raw.displayName, 128) || username;
  const avatar = raw.avatar && typeof raw.avatar === 'object' ? raw.avatar : {};
  return {
    id: raw.id,
    username,
    displayName,
    hasPin: raw.hasPin === true,
    // The PIN's length when the server knows it (the pad unlocks as its last digit is typed), else null.
    pinLength: raw.hasPin === true && Number.isSafeInteger(raw.pinLength) && raw.pinLength >= 4 && raw.pinLength <= 8 ? raw.pinLength : null,
    restricted: raw.restricted === true,
    avatar: {
      color: /^#[0-9a-fA-F]{6}$/.test(avatar.color || '') ? avatar.color : '#5b6b84',
      initials: cleanString(avatar.initials, 3) || initialsOf(displayName),
    },
  };
}

function digestId(prefix, serverUrl, userId) {
  return prefix + crypto.createHash('sha256').update(`${prefix}\n${serverUrl}\n${userId}`).digest('hex').slice(0, 32);
}
const profileKeyFor = (serverUrl, userId) => digestId('p', serverUrl, userId);
const loginIdFor = (serverUrl, userId) => digestId('l', serverUrl, userId);

function displayUrl(serverUrl) {
  return serverUrl.replace(/\/$/, '');
}

function defaultDeviceName() {
  const host = cleanString(os.hostname().replace(/\.local$/i, ''), 64);
  return host || 'Snacks desktop';
}

// ── Upstream calls (auth endpoints never pass through the renderer proxy) ────────────────────
function mapNetworkError(error, timedOut) {
  const message = String(error && error.message || '');
  if (timedOut) return new ShellError('unreachable', 'The Snacks server did not respond in time.');
  if (/redirect/i.test(message)) return new ShellError('unreachable', 'The server redirected the request. Enter its final address.');
  if (/ERR_(CERT|SSL)_|ERR_BAD_SSL|ERR_CERT/i.test(message)) return new ShellError('tls', "The server's HTTPS certificate isn't trusted by this device.");
  if (/ERR_UNSAFE_PORT/i.test(message)) return new ShellError('unreachable', 'That port is blocked for safety. Run Snacks on a different port.');
  if (/ERR_NAME_NOT_RESOLVED|ENOTFOUND/i.test(message)) return new ShellError('unreachable', "That server address couldn't be found.");
  return new ShellError('unreachable', "Couldn't reach that server. Check the address and that Snacks is running.");
}

async function readBounded(response) {
  const reader = response.body && response.body.getReader();
  if (!reader) return '';
  const decoder = new TextDecoder();
  let text = '';
  let total = 0;
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    total += value.byteLength;
    if (total > MAX_RESPONSE_BYTES) {
      await reader.cancel().catch(() => {});
      throw new ShellError('bad_response', 'The server response was too large.');
    }
    text += decoder.decode(value, { stream: true });
  }
  return text + decoder.decode();
}

const MESSAGES = {
  unauthorized: 'The username or password is incorrect.',
  pin_required: 'Enter the PIN for this profile.',
  pin_invalid: "That PIN isn't right.",
  device_limit: 'This account has reached its device limit. Remove a device on the server and try again.',
  server_disabled: 'The media server is turned off on this Snacks server.',
  forbidden: "This profile can't be used here.",
  bad_request: 'Check the details and try again.',
  capacity: 'The server is busy. Try again in a moment.',
  too_many_attempts: 'Too many attempts. Wait a moment and try again.',
};

// Converts a non-2xx auth response into a ShellError with the server's code (never its text).
function serverError(status, data, headers) {
  const code = data && ERROR_CODE.test(data.error || '') ? data.error : status === 401 ? 'unauthorized' : status === 403 ? 'forbidden' : 'bad_response';
  const header = headers && headers.get('retry-after');
  let retry = data && Number.isFinite(data.retryAfterSeconds) ? data.retryAfterSeconds : header ? Number(header) : undefined;
  if (!Number.isFinite(retry) || retry < 0) retry = undefined;
  return new ShellError(code, MESSAGES[code] || 'The Snacks server could not complete this request.', retry);
}

// ── Credential store (safeStorage-encrypted refresh tokens) ─────────────────────────────────
function createCredentialStore({ directory, safeStorage, platform = process.platform }) {
  function mode() {
    try {
      if (!safeStorage || !safeStorage.isEncryptionAvailable()) return 'unavailable';
      if (platform === 'linux' && typeof safeStorage.getSelectedStorageBackend === 'function') {
        const backend = safeStorage.getSelectedStorageBackend();
        if (backend === 'basic_text' || backend === 'unknown') return 'basic_text';
      }
      return 'keychain';
    } catch {
      return 'unavailable';
    }
  }
  const fileFor = id => path.join(directory, `${id}.bin`);

  async function save(id, payload) {
    if (mode() === 'unavailable') throw new ShellError('unavailable', 'Secure storage is not available on this device.');
    const encrypted = safeStorage.encryptString(JSON.stringify({ v: 1, ...payload }));
    await ensurePrivateDir(directory);
    await writeFileAtomic(fileFor(id), encrypted, 0o600);
  }

  async function load(id, expected) {
    let bytes;
    try { bytes = await fs.readFile(fileFor(id)); } catch { return null; }
    try {
      const payload = JSON.parse(safeStorage.decryptString(bytes));
      // The payload is bound to its server and user; a swapped file is discarded.
      if (payload.v !== 1 || payload.serverUrl !== expected.serverUrl || payload.userId !== expected.userId || !TOKEN.test(payload.refreshToken || '')) throw new Error('mismatch');
      return payload.refreshToken;
    } catch {
      await remove(id);
      return null;
    }
  }

  async function remove(id) {
    await fs.rm(fileFor(id), { force: true }).catch(() => {});
  }

  return { mode, save, load, remove };
}

// ── Accounts ────────────────────────────────────────────────────────────────────────────────
/**
 * @param {object} deps
 * @param {string} deps.dataDir           userData directory
 * @param {Function} deps.fetch           upstream fetch (ses.fetch)
 * @param {object} deps.credentials       createCredentialStore(...)
 * @param {Function} deps.emit            sends { type, … } shell events to the renderer
 * @param {Function} [deps.onDeactivate]  called when the active profile goes away (abort in-flight requests)
 */
// A PIN profile's access token can't be refreshed without its PIN. While a playback session of it is live,
// the shell renews it instead at expiresAt − REFRESH_SKEW_MS (renewal while watching): `POST /auth/token` `{ refreshToken,
// profileId, renew: true }` with the still-valid access token as the bearer. A server that
// does not renew (an older one, or no live session there) answers 403 pin_required as before: the token then lapses and the
// next 401 asks for the PIN, as it always did — the re-lock is only deferred while something plays.
//
// The renewal is due on the SERVER's clock (a device 60 s or more behind would renew after the
// server-side expiry, i.e. the PIN pad mid-film). Its estimate: the ms-precise `serverTime` of a session answer (fed by the
// proxy) and, coarser, the `Date` header of every answer; the timer re-reads it at least every RENEW_CHECK_MS,
// asks the server's clock again (GET /server) when the device's wall clock jumped, and renews at once after a sleep that
// ended inside the window (main.cjs: powerMonitor `resume` → resumed()).
function createAccounts({ dataDir, fetch: fetchUpstream, credentials, emit = () => {}, onDeactivate = () => {},
  deviceName = defaultDeviceName(), platform = process.platform, appVersion = '0.0.0', now = () => Date.now(),
  monotonic = () => performance.now(),
  hasLiveSession = () => false, hasSession = () => false, playbackEndsAt = () => null, setTimer = setTimeout, clearTimer = clearTimeout }) {
  const stateFile = path.join(dataDir, STATE_FILE);
  const persistQueue = createQueue();
  let state = { version: 1, server: null, logins: [], profiles: [], lastProfileKey: null };
  const refreshTokens = new Map(); // loginId → refresh token (this session)
  let access = null;               // { serverUrl, profileKey, token, expiresAt, generation }
  let generation = 0;
  let refreshing = null;           // { generation, promise }
  let renewing = null;             // { generation, promise } (the renewal while watching)
  let renewTimer = null;
  let authRequiredGeneration = -1;
  let relisting = null;            // the re-list of a 'profile' end in flight (relist, profilesSettled)
  // The wait after a 429, PER LOGIN: the server's token-request bucket is one PlayerDevice row per sign-in (the server's
  // PlayerAccountService.cs), so the wait is the login's — no AUTOMATIC re-mint (refreshActive) of a profile of that login
  // before this monotonic time. Set by ANY 429 from POST /auth/token on that login (refreshActive, renewPin, activate) and
  // never shortened by a later 429 (noteMintWait), but capped at MINT_WAIT_MAX_MS from now and cleared by a successful
  // sign-in of that login, a new device row. The user's asks and PINs are not gated.
  const mintNotBefore = new Map(); // loginId → monotonic ms
  // ("Shares the login" is a FACT the renderer reads. Each stored login gets an opaque token
  // for this run — equality only, never the stored login id (the credentials-file key) and never stored.)
  const loginGroups = new Map(); // loginId → an opaque per-run token
  const groupOf = (loginId) => {
    if (!loginGroups.has(loginId)) loginGroups.set(loginId, crypto.randomUUID());
    return loginGroups.get(loginId);
  };
  // The user's latest choice: every activate, sign-in, connect, forget and sign-out takes the next number, and an
  // activation's 200 is installed only while its number is still the latest —
  // an answer that lands after the user chose something else installs nothing (`superseded`): the access in use is left as it was.
  // `parked`: an ASK's 200 (activate with `hold`: the renderer's PIN-less ask, core/session.js) is never installed by itself; it
  // waits for the renderer to settle it (settleAsk) — taken while the user still waits for that profile, else dropped.
  let choices = 0;
  // `latest`: the activation that took the latest choice — set right after its nextChoice(). settleAsk's drop of THAT
  // activation (and of no other park) is the user's leave reaching the shell: a new choice.
  let latest = null;               // { choice, profileKey }
  let parked = null;               // { choice, profileKey, serverUrl, loginId, refreshToken, token, expiresAt, user }
  // The park in place ends (taken, dropped, or a later choice): what waits on it — a 401 of the profile being left — goes on.
  let parkOver = Promise.resolve();
  let endPark = () => {};
  function armPark() {
    endPark();
    parkOver = new Promise((resolve) => { endPark = resolve; });
  }
  function unpark() {
    parked = null;
    endPark();
  }
  // The connected server's renewal rule (parseRenewalRule), from its latest GET /server answer: the shell's own (connect, a
  // clock re-read, the re-read after a refused renewal) and the renderer's, which the proxy hands over (noteServerFeatures;
  // the player asks at each playback create, beside it).
  let renewal = { serverUrl: null, rule: BUILTIN_RENEWAL_RULE };
  let ruleReading = null;
  // The server's clock: server − device wall clock (ms), whether a ms-precise reading set it and whether the server set it at
  // all (until its first reading the estimate is the device's own clock); the wall and monotonic clocks of the last look (a
  // jump of the wall clock without time passing shows as their difference).
  let clock = { offset: 0, precise: false, fromServer: false, wallAt: now(), monoAt: monotonic() };
  // A coarse reading that disagreed with a server-set estimate by CLOCK_JUMP_MS or more, waiting for a second one (below).
  let pendingReading = null;
  const serverNow = () => now() + clock.offset;

  /** The rule the connected server renews by (the built-in one until it said, or for an older server that never says). */
  function renewalRule() {
    return state.server && renewal.serverUrl === state.server.url ? renewal.rule : BUILTIN_RENEWAL_RULE;
  }

  /** A GET /server answer's `features` from `serverUrl`: its renewal rule from now on. A change re-times the renewal and
   *  lifts a refusal it may have caused — the server's 403 (renewBlocked) or one the old rule predicted (renewPredicted: a
   *  raised horizon, capToRuntime turned off) — so a renewal it stopped is
   *  asked again when due: one ask, not a storm (the same rule read again changes nothing). */
  function noteServerFeatures(features, serverUrl = state.server?.url ?? null) {
    if (!serverUrl || !state.server || serverUrl !== state.server.url) return;
    const next = parseRenewalRule(features);
    const before = renewalRule();
    renewal = { serverUrl, rule: next };
    if (sameRule(before, next) || !access) return;
    access.renewBlocked = false;
    liftPrediction();
    if (!renewing) armRenewal();
  }

  /** A renewal refusal the rule predicted (renewalPossible) is the rule's, not the server's: lifted when what it was
   *  predicted from changes — the rule, or what plays (a new playback session: capToRuntime's title end). */
  function liftPrediction() {
    if (!access || !access.renewPredicted) return false;
    access.renewPredicted = false;
    access.renewRefused = false;
    return true;
  }

  /** The proxy tracked a new playback session of the active profile (a new title or place): a renewal refusal the rule
   *  predicted from what played before is judged again, and the renewal re-timed. */
  function playbackStarted() {
    if (liftPrediction() && !renewing) armRenewal();
  }

  /** Reads GET /server again for its rule (after a renewal it expected was refused); single flight, never throws. */
  function readRule() {
    const server = state.server;
    if (!server || ruleReading) return ruleReading ?? Promise.resolve();
    ruleReading = call(server.url, 'server', { timeoutMs: 5000 }).catch(() => {}).finally(() => { ruleReading = null; });
    return ruleReading;
  }

  /**
   * How long before the token's end its renewal is asked: REFRESH_SKEW_MS — but never earlier than the server can grant one
   * (a renewal mints now + renewedLifetimeMinutes and must add minimumExtensionSeconds to the bearer's end,
   * so it can be granted only in the token's last renewedLifetimeMinutes − minimumExtensionSeconds; a 2 s margin for the
   * clock's estimate).
   */
  function renewSkewMs() {
    const rule = renewalRule();
    if (rule.renewedLifetimeMinutes === null) return REFRESH_SKEW_MS;
    const grantable = grantWindowMs() - 2000;
    return Math.max(1000, Math.min(REFRESH_SKEW_MS, grantable));
  }

  /** How long before the token's end a renewal can be granted at all (renewedLifetimeMinutes − minimumExtensionSeconds;
   *  Infinity when the rule names no lifetime). Not more than nothing (a
   *  renewed lifetime no longer than the least extension): no renewal can ever be granted (renewalPossible). */
  function grantWindowMs() {
    const rule = renewalRule();
    if (rule.renewedLifetimeMinutes === null) return Infinity;
    return rule.renewedLifetimeMinutes * 60_000 - rule.minimumExtensionSeconds * 1000;
  }

  /** The least a renewal must add to the token's end (the server's minimumExtensionSeconds; more than nothing). */
  const minimumGainMs = () => Math.max(1, renewalRule().minimumExtensionSeconds * 1000);

  /**
   * Whether a renewal of the active token can still be granted, as far as the rule tells: its new end is
   * at most the chain's horizon (the PIN's entry + horizonHours) and, with capToRuntime, the playing title's straight-through
   * end + runtimeSlackMinutes — at least the least gain past the token's end, or the PIN is due at that end and nothing is
   * asked (no renewal it knows will fail). Estimates err late (the anchor is taken when the PIN's answer
   * arrived; the runtime end with RUNTIME_TOLERANCE_MS), so a renewal the server would grant is never left out.
   */
  function renewalPossible() {
    if (!access || !Number.isFinite(access.expiresAt)) return false;
    if (!(grantWindowMs() > 0)) return false; // the server can grant none, whenever it is asked
    const rule = renewalRule();
    let limit = Infinity;
    if (rule.horizonHours !== null && Number.isFinite(access.anchor)) limit = Math.min(limit, access.anchor + rule.horizonHours * 3_600_000);
    if (rule.capToRuntime && rule.runtimeSlackMinutes !== null) {
      const ends = Number(playbackEndsAt());
      if (Number.isFinite(ends)) limit = Math.min(limit, ends + RUNTIME_TOLERANCE_MS + rule.runtimeSlackMinutes * 60_000);
    }
    return limit - access.expiresAt >= minimumGainMs();
  }

  /** A reading of the server's clock (`serverMs`) taken at the device's `atMs`. A coarse one (the Date header's whole
   *  seconds, ±1 s) changes the estimate only when it disagrees with it by more than CLOCK_JUMP_MS: it corrects a clock
   *  that is off, and never blurs one that is right (the device's own, or a precise reading). Such a jump of an estimate the
   *  server already set is implausible from ONE answer (a replayed answer's stale
   *  Date can move it by days): it is taken only when a second, independent reading agrees with it within CLOCK_JUMP_MS — a
   *  server whose clock really moved, or a device whose wall clock jumped, keeps saying so on every answer. `trusted`: a
   *  deliberate re-read of the server's clock (resyncClock, after the device's own clock jumped or slept) is taken at once. */
  function noteServerClock(serverMs, { precise = true, atMs = now(), trusted = false } = {}) {
    if (!Number.isFinite(serverMs) || !Number.isFinite(atMs)) return;
    const offset = serverMs - atMs;
    if (!precise) {
      if (Math.abs(offset - clock.offset) < CLOCK_JUMP_MS) {
        pendingReading = null;
        clock.fromServer = true; // the server agrees with the estimate: from now on it is the server's
        return;
      }
      if (clock.fromServer && !trusted && !(pendingReading && Math.abs(offset - pendingReading.offset) < CLOCK_JUMP_MS)) {
        pendingReading = { offset };
        return;
      }
    }
    pendingReading = null;
    clock = { offset, precise, fromServer: true, wallAt: now(), monoAt: monotonic() };
  }

  /** The Date header of an answer: its whole second, read as the middle of that second. */
  function noteDateHeader(headers, atMs, { trusted = false } = {}) {
    const value = headers && typeof headers.get === 'function' ? headers.get('date') : null;
    const at = value ? Date.parse(value) : NaN;
    if (Number.isFinite(at)) noteServerClock(at + 500, { precise: false, atMs, trusted });
  }

  /** True when the device's wall clock moved CLOCK_JUMP_MS more or less than the monotonic one since the last look. */
  function clockJumped() {
    const wall = now();
    const mono = monotonic();
    const drift = (wall - clock.wallAt) - (mono - clock.monoAt);
    clock.wallAt = wall;
    clock.monoAt = mono;
    return Math.abs(drift) > CLOCK_JUMP_MS;
  }

  /** Reads the server's clock again (its Date header): after a clock jump or a sleep. Never throws. */
  async function resyncClock() {
    const server = state.server;
    if (!server) return;
    try { await call(server.url, 'server', { timeoutMs: 5000, trustClock: true }); } catch { /* the old estimate stands */ }
    clock.wallAt = now();
    clock.monoAt = monotonic();
  }

  async function call(serverUrl, subpath, { method = 'GET', body, bearer, timeoutMs = 15_000, trustClock = false } = {}) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    try {
      const headers = { Accept: 'application/json' };
      if (body !== undefined) headers['Content-Type'] = 'application/json';
      if (bearer) headers.Authorization = `Bearer ${bearer}`;
      const sentAt = now();
      const response = await fetchUpstream(new URL(`api/media/v1/${subpath}`, serverUrl).href, {
        method, headers, body: body === undefined ? undefined : JSON.stringify(body),
        signal: controller.signal, redirect: 'manual', credentials: 'omit', cache: 'no-store',
      });
      noteDateHeader(response.headers, (sentAt + now()) / 2, { trusted: trustClock });
      if (response.status === 0 || (response.status >= 300 && response.status < 400)) {
        response.body?.cancel().catch(() => {});
        throw new ShellError('unreachable', 'The server redirected the request. Enter its final address.');
      }
      const text = await readBounded(response);
      let data = null;
      if (text) {
        try { data = JSON.parse(text); } catch { data = null; }
      }
      // The server's renewal rule, from every GET /server it answers (connect, clock re-reads, readRule).
      if (subpath === 'server' && response.status === 200 && data && typeof data === 'object') noteServerFeatures(data.features, serverUrl);
      return { status: response.status, data, headers: response.headers };
    } catch (error) {
      if (error instanceof ShellError) throw error;
      throw mapNetworkError(error, controller.signal.aborted);
    } finally {
      clearTimeout(timer);
    }
  }

  // Best-effort device revocation (sign-out, replaced logins, session-only logins at quit).
  async function logoutQuietly(serverUrl, refreshToken, timeoutMs = 5000) {
    try { await call(serverUrl, 'auth/logout', { method: 'POST', bearer: refreshToken, timeoutMs }); } catch { /* best effort */ }
  }

  // ── Persistence ───────────────────────────────────────────────────────────────────────────
  function persist() {
    const snapshot = JSON.stringify(state);
    return persistQueue(() => writeFileAtomic(stateFile, snapshot, 0o600));
  }

  function loadState(raw) {
    const next = { version: 1, server: null, logins: [], profiles: [], lastProfileKey: null };
    if (!raw || typeof raw !== 'object' || raw.version !== 1) return next;
    try {
      if (raw.server && typeof raw.server === 'object') {
        const url = normalizeServerUrl(raw.server.url);
        next.server = { url, name: cleanString(raw.server.name, 128) || 'Snacks', version: cleanString(raw.server.version, 64) };
      }
    } catch { next.server = null; }
    for (const login of Array.isArray(raw.logins) ? raw.logins : []) {
      if (!login || typeof login.serverUrl !== 'string' || !Number.isSafeInteger(login.userId)) continue;
      const id = loginIdFor(login.serverUrl, login.userId);
      if (id !== login.id) continue;
      next.logins.push({ id, serverUrl: login.serverUrl, userId: login.userId, householdScoped: login.householdScoped === true, remembered: login.remembered === true });
    }
    for (const profile of Array.isArray(raw.profiles) ? raw.profiles : []) {
      const user = sanitizeUser({ ...profile, id: profile && profile.userId });
      if (!user || !next.logins.some(login => login.id === profile.loginId)) continue;
      const key = profileKeyFor(profile.serverUrl, user.id);
      if (key !== profile.key) continue;
      next.profiles.push(toStoredProfile(user, profile.serverUrl, profile.loginId));
    }
    if (next.profiles.some(profile => profile.key === raw.lastProfileKey)) next.lastProfileKey = raw.lastProfileKey;
    return next;
  }

  function toStoredProfile(user, serverUrl, loginId) {
    return {
      key: profileKeyFor(serverUrl, user.id), loginId, serverUrl, userId: user.id, username: user.username,
      displayName: user.displayName, avatar: user.avatar, hasPin: user.hasPin, pinLength: user.pinLength, restricted: user.restricted,
    };
  }

  async function init() {
    state = loadState(await readJsonFile(stateFile, MAX_STATE_BYTES));
    for (const login of state.logins) {
      if (!login.remembered) continue;
      const token = await credentials.load(login.id, { serverUrl: login.serverUrl, userId: login.userId });
      if (token) refreshTokens.set(login.id, token);
      else login.remembered = false;
    }
  }

  // ── Views ─────────────────────────────────────────────────────────────────────────────────
  const findProfile = key => state.profiles.find(profile => profile.key === key && state.server && profile.serverUrl === state.server.url);
  const findLogin = id => state.logins.find(login => login.id === id);

  // remembered: the login is signed in on this device now (it has a refresh token). sessionOnly: signed in now without
  // "Remember me", so it ends at quit (shutdown) — the renderer clears that profile's data on its quit flush.
  function publicProfile(profile) {
    const signedIn = refreshTokens.has(profile.loginId);
    return {
      key: profile.key, userId: profile.userId, displayName: profile.displayName, avatar: { ...profile.avatar },
      hasPin: profile.hasPin, pinLength: profile.hasPin ? profile.pinLength ?? null : null, restricted: profile.restricted, remembered: signedIn,
      sessionOnly: signedIn && findLogin(profile.loginId)?.remembered !== true,
      loginGroup: groupOf(profile.loginId), // (equal exactly for the profiles of one sign-in on this device)
    };
  }

  function publicUser(profile) {
    return {
      id: profile.userId, username: profile.username, displayName: profile.displayName,
      hasPin: profile.hasPin, pinLength: profile.hasPin ? profile.pinLength ?? null : null, restricted: profile.restricted, avatar: { ...profile.avatar },
    };
  }

  function getState() {
    const server = state.server;
    const active = access && server && access.serverUrl === server.url ? access.profileKey : null;
    return {
      server: server ? { url: displayUrl(server.url), name: server.name, version: server.version } : null,
      profiles: server ? state.profiles.filter(profile => profile.serverUrl === server.url).map(publicProfile) : [],
      activeProfileKey: active,
      platform,
      appVersion,
    };
  }

  function secureStorageMode() {
    return credentials.mode();
  }

  // ── Active profile ────────────────────────────────────────────────────────────────────────
  /** A new choice of the user's: earlier activations' answers and a parked ask are moot from now on. */
  function nextChoice() {
    unpark();
    choices += 1;
    return choices;
  }

  /** True while an activation begun as `choice` is still the user's latest choice, on the same server, for a profile and a sign-in
   *  this device still has. */
  function stillChosen(choice, serverUrl, profileKey, loginId, refreshToken) {
    return choice === choices && state.server?.url === serverUrl && Boolean(findProfile(profileKey))
      && refreshTokens.get(loginId) === refreshToken;
  }

  const superseded = () => new ShellError('superseded', 'Another choice was made meanwhile.');

  function deactivate() {
    if (!access) return;
    access = null;
    generation++;
    disarmRenewal();
    onDeactivate('profile');
  }

  /** `anchor`: when the PIN was entered (a PIN-verified token; the server's clock as its answer arrived) — the renewal chain's
   *  start, which its horizon counts from; a renewal keeps it. */
  function setAccess(profile, token, expiresAt, anchor = null) {
    if (access && access.profileKey !== profile.key) deactivate();
    if (!access) generation++;
    access = { serverUrl: profile.serverUrl, profileKey: profile.key, token, expiresAt, generation, renewRefused: false, anchor };
    state.lastProfileKey = profile.key;
    armRenewal();
  }

  // ── A PIN profile's token renewed while it plays ──────────────────────────────────────────
  function disarmRenewal() {
    if (renewTimer) clearTimer(renewTimer);
    renewTimer = null;
  }

  /**
   * At expiresAt − REFRESH_SKEW_MS on the server's clock: renew a PIN profile's token when a playback session is live (else
   * let it lapse). The timer looks again at least every RENEW_CHECK_MS (a jumped wall clock re-reads the server's first).
   */
  function armRenewal() {
    disarmRenewal();
    if (!access || !access.expiresAt) return;
    const profile = findProfile(access.profileKey);
    if (!profile || !profile.hasPin) return;
    const forGeneration = access.generation;
    // A token that is already inside the window (a server with short tokens) is renewed half-way through what it has left,
    // never in a loop.
    const left = access.expiresAt - serverNow();
    const due = left - renewSkewMs();
    const final = due <= RENEW_CHECK_MS;
    let delay = Math.min(RENEW_CHECK_MS, Math.max(0, due));
    if (due < 0) delay = Math.max(1000, left / 2);
    renewTimer = setTimer(() => {
      renewTimer = null;
      if (!access || access.generation !== forGeneration) return;
      if (clockJumped()) {
        void resyncClock().then(() => { if (access && access.generation === forGeneration) armRenewal(); });
        return;
      }
      if (!final) {
        armRenewal();
        return;
      }
      if (access && access.generation === forGeneration && hasLiveSession()) renewPin(forGeneration).catch(() => {});
      else if (access && access.generation === forGeneration && hasSession() && access.ruleReadFor !== access.token) {
        // Not renewed now — the film paused while the rule asks for playing, or the rule predicts a refusal: the rule
        // is read again ONCE for this token before the token is let go. An admin who
        // turned `requiresPlaying` off (or raised a limit) since the last read is learnt here — no event says so — and the
        // changed rule re-times the renewal at once (noteServerFeatures), so a paused viewer is not shown a pad the server
        // would not ask for. The same rule read again changes nothing: the PIN at the token's end, as before.
        access.ruleReadFor = access.token;
        void readRule();
      }
    }, delay);
    renewTimer?.unref?.();
  }

  /**
   * The proxy saw the film advance (a `playing` progress report past the previous one that the server took; `resumed`: the
   * report before it did not advance — a pause, a stall, the start). A refusal while it was not playing is lifted when it
   * plays again; inside the renewal window the renewal is asked now (the timer may have come and gone while it was paused).
   */
  function playbackAdvanced({ resumed = false } = {}) {
    if (!access) return;
    if (access.renewBlocked && resumed) access.renewBlocked = false;
    const profile = findProfile(access.profileKey);
    const inWindow = access.expiresAt && access.expiresAt - serverNow() <= renewSkewMs() && access.expiresAt > serverNow();
    if (profile?.hasPin && inWindow && !access.renewRefused && !access.renewBlocked && !renewing && hasLiveSession()) {
      void renewPin(access.generation).catch(() => {});
    }
  }

  /** The device woke from sleep (main.cjs, powerMonitor `resume`): read the server's clock again, then renew at once when the
   *  token is inside its window (the timer stood still while it slept). */
  function resumed() {
    if (!access) return Promise.resolve();
    const forGeneration = access.generation;
    return resyncClock().then(async () => {
      if (!access || access.generation !== forGeneration) return;
      const profile = findProfile(access.profileKey);
      const inWindow = access.expiresAt && access.expiresAt - serverNow() <= renewSkewMs();
      if (profile?.hasPin && inWindow && hasLiveSession()) await renewPin(forGeneration).catch(() => {});
      else armRenewal();
    });
  }

  /** Single-flight renewal of the active PIN profile's still-valid token; a refusal is kept for that token. */
  function renewPin(forGeneration) {
    if (renewing && renewing.generation === forGeneration) return renewing.promise;
    const task = (async () => {
      if (!access || access.generation !== forGeneration || access.renewRefused || access.renewBlocked) return context();
      const profile = findProfile(access.profileKey);
      const refreshToken = profile && refreshTokens.get(profile.loginId);
      if (!profile || !profile.hasPin || !refreshToken || !access.expiresAt || access.expiresAt <= serverNow()) return context();
      // A renewal the rule says cannot be granted (past the horizon, the runtime cap, no grant window): not asked — the PIN at
      // the token's end. The rule's prediction, not the server's word: lifted when the rule or what plays changes.
      if (!renewalPossible()) {
        access.renewRefused = true;
        access.renewPredicted = true;
        disarmRenewal();
        // Read once for this token before it is let go: a limit raised since lifts the prediction.
        if (access.ruleReadFor !== access.token) {
          access.ruleReadFor = access.token;
          void readRule();
        }
        return context();
      }
      // A transient failure's wait still running (429 / 5xx / unreachable): every proxied request in the window would ask
      // again (ensureFresh) and spend the device's token budget; the retry timer asks once it is over.
      if (access.renewNotBefore && serverNow() < access.renewNotBefore - 50) {
        if (!renewTimer) {
          // (A re-arm — a clock jump, a wake — cleared the retry's timer: it is set again for the rest of the wait.)
          renewTimer = setTimer(() => {
            renewTimer = null;
            if (access?.generation === forGeneration && hasLiveSession()) void renewPin(forGeneration).catch(() => {});
          }, access.renewNotBefore - serverNow());
          renewTimer?.unref?.();
        }
        return context();
      }
      const before = access.token;
      const expiredBefore = access.expiresAt;
      let answer;
      try {
        answer = await call(profile.serverUrl, 'auth/token', {
          method: 'POST', body: { refreshToken, profileId: profile.userId, renew: true }, bearer: before,
        });
      } catch {
        // Unreachable or timed out: transient — asked again while the token lasts.
        if (access && access.generation === forGeneration && access.token === before) retryRenewal(forGeneration, null);
        return context();
      }
      const { status, data, headers } = answer;
      noteMintWait(profile.loginId, status, data, headers); // a renewal's 429 sets its login's wait — before the identity return
      if (!access || access.generation !== forGeneration || access.token !== before) return context();
      if (status === 200 && data && TOKEN.test(data.accessToken || '')) {
        access.token = data.accessToken;
        access.expiresAt = parseExpiry(data.expiresAt);
        access.renewNotBefore = 0;
        access.renewFailures = 0;
        access.lastTry = false;
        // A renewal that does not move the token's end by at least RENEW_MIN_GAIN_MS is the chain's last (the server keeps
        // PIN entry + 24 h RenewedExpiry as the anchor's horizon and answers every renewal 200 with the same expiresAt; a
        // later server will answer 403 then): renewal is over — never asked again, the PIN pad comes at the token's end as it
        // always did (re-asking it before every request in the last minute spent the device's budget, and the PIN entry due
        // at the horizon met a 429).
        if (!(Number.isFinite(access.expiresAt) && Number.isFinite(expiredBefore) && access.expiresAt - expiredBefore >= minimumGainMs())) {
          access.renewRefused = true;
          disarmRenewal();
          return context();
        }
        armRenewal();
        return context();
      }
      if (status === 429 || status >= 500) {
        // The device's token-request budget spent for now (every /auth/token call spends one), or a server
        // error: transient, not a refusal — asked again after its Retry-After (or a backoff) while the token lasts.
        retryRenewal(forGeneration, serverError(status, data, headers).retryAfterSeconds);
        return context();
      }
      if (status === 401) {
        // The device's sign-in ended (revoked, signed out): as on any 401 — its refresh token forgotten, sign in again.
        await forgetToken(profile.loginId);
        if (access && access.generation === forGeneration) {
          deactivate();
          requireAuth(profile.key);
        }
        return context();
      }
      // 403 pin_required: no renewal now (the server renews only while the film plays — PinRenewalRequiresPlaying — and an
      // older server or the 24 h horizon never). Not final: it holds until the film advances
      // again after a stop (playbackAdvanced with `resumed`), so a viewer who paused and plays on before the token ends is
      // renewed; while it plays on without a stop nothing is asked again (no storm on a server that never renews). If the
      // token ends first, it lapses as it always did and the PIN pad comes with its 401.
      if (status === 403) {
        access.renewBlocked = true;
        // A renewal the shell asked only because its rule said it would be granted: the server's rule may have changed (an
        // admin's save — no event says so): read it again; a changed rule re-times it. (Read
        // for this token: the renewal time's own read is not asked again.)
        access.ruleReadFor = access.token;
        void readRule();
        return context();
      }
      // Any other refusal: final for this token.
      access.renewRefused = true;
      return context();
    })();
    const entry = { generation: forGeneration, promise: task };
    renewing = entry;
    task.finally(() => { if (renewing === entry) renewing = null; }).catch(() => {});
    return task;
  }

  /**
   * A renewal that failed for now (429, 5xx, unreachable): asked again after `retryAfterSeconds` (the server's) or a backoff
   * (5 s, doubling, at most RENEW_CHECK_MS), only while a playback session is live and only when that is before the token's
   * end — else renewal is over and the PIN pad comes at its end, as it always did.
   */
  function retryRenewal(forGeneration, retryAfterSeconds) {
    if (!access || access.generation !== forGeneration) return;
    access.renewFailures = (access.renewFailures ?? 0) + 1;
    let waitMs = Number.isFinite(retryAfterSeconds) && retryAfterSeconds > 0
      ? retryAfterSeconds * 1000
      : Math.min(RENEW_CHECK_MS, 5000 * 2 ** (access.renewFailures - 1));
    if (serverNow() + waitMs >= access.expiresAt - 1000) {
      // The wait reaches past the token's end: giving up showed the
      // PIN pad at that end WHILE PLAYING. Asked once more LAST_TRY_MS before it instead; only that last try failing too
      // gives renewal up (the pad at the end, as it always came).
      const last = access.expiresAt - LAST_TRY_MS - serverNow();
      if (access.lastTry || last < 250) {
        access.renewRefused = true;
        disarmRenewal();
        return;
      }
      access.lastTry = true;
      waitMs = last;
    }
    access.renewNotBefore = serverNow() + waitMs;
    disarmRenewal();
    renewTimer = setTimer(() => {
      renewTimer = null;
      if (access?.generation === forGeneration && hasLiveSession()) void renewPin(forGeneration).catch(() => {});
    }, waitMs);
    renewTimer?.unref?.();
  }

  /** `signedOut`: the end said no token can be minted for the profile here — 'device' (sign in again) or
   *  'profile' (the picker); the renderer goes there, never to a PIN pad. */
  function requireAuth(profileKey, { signedOut = null } = {}) {
    if (authRequiredGeneration === generation) return;
    authRequiredGeneration = generation;
    emit({ type: 'auth-required', profileKey, ...(signedOut ? { signedOut } : {}) });
  }

  function parseExpiry(value) {
    const time = typeof value === 'string' ? Date.parse(value) : NaN;
    return Number.isFinite(time) ? time : null;
  }

  // ── Shell contract operations ─────────────────────────────────────────────────────────────
  async function connect(input) {
    const serverUrl = normalizeServerUrl(input);
    const { status, data } = await call(serverUrl, 'server', { timeoutMs: 10_000 });
    if (status === 404 && data && data.error === 'server_disabled') throw new ShellError('server_disabled', MESSAGES.server_disabled);
    if (status !== 200 || !data || typeof data !== 'object' || data.apiVersion !== 1) {
      throw new ShellError('not_snacks', "This address isn't a Snacks media server, or it needs an update.");
    }
    const info = { url: serverUrl, name: cleanString(data.name, 128) || 'Snacks', version: cleanString(data.version, 64) };
    nextChoice();
    if (!state.server || state.server.url !== serverUrl) deactivate();
    state.server = info;
    noteServerFeatures(data.features, serverUrl); // its renewal rule (asked before it was the connected server)
    await persist();
    const mediaServer = data.mediaServer && typeof data.mediaServer === 'object' ? data.mediaServer : {};
    return { url: displayUrl(serverUrl), name: info.name, version: info.version, mediaServer: { accountsConfigured: mediaServer.accountsConfigured === true } };
  }

  function requireServer() {
    if (!state.server) throw new ShellError('needs_auth', 'Connect to a Snacks server first.');
    return state.server;
  }

  async function signIn(input) {
    const server = requireServer();
    const username = cleanString(input && input.username, 64);
    const password = input && typeof input.password === 'string' ? input.password : '';
    if (!username || !password || password.length > 1024) throw new ShellError('bad_request', 'Enter your Snacks username and password.');
    const remember = input.remember === true;

    const { status, data, headers } = await call(server.url, 'auth/login', {
      method: 'POST', body: { username, password, deviceName, platform },
    });
    if (status !== 200) throw serverError(status, data, headers);
    const refreshToken = data && TOKEN.test(data.refreshToken || '') ? data.refreshToken : null;
    const user = sanitizeUser(data && data.user);
    if (!refreshToken || !user) {
      if (refreshToken) void logoutQuietly(server.url, refreshToken);
      throw new ShellError('bad_response', 'The server returned an invalid sign-in response.');
    }
    const accessToken = data.accessToken != null && TOKEN.test(data.accessToken) ? data.accessToken : null;
    const householdScoped = data.householdScoped === true;
    nextChoice();

    let users = [user];
    if (householdScoped) {
      try {
        const listed = await call(server.url, 'profiles', { bearer: refreshToken });
        if (listed.status === 200 && listed.data && Array.isArray(listed.data.items)) {
          const household = listed.data.items.slice(0, 50).map(sanitizeUser).filter(Boolean);
          users = [user, ...household.filter(other => other.id !== user.id)];
        }
      } catch { /* the signed-in profile alone still works */ }
    }

    const loginId = loginIdFor(server.url, user.id);
    mintNotBefore.delete(loginId); // the per-login 429 wait: a successful sign-in is a NEW device row on the server — its wait cleared
    const previous = refreshTokens.get(loginId);
    if (previous && previous !== refreshToken) void logoutQuietly(server.url, previous);
    refreshTokens.set(loginId, refreshToken);
    let remembered = false;
    if (remember && credentials.mode() !== 'unavailable') {
      try {
        await credentials.save(loginId, { serverUrl: server.url, userId: user.id, refreshToken });
        remembered = true;
      } catch { remembered = false; }
    }
    if (!remembered) await credentials.remove(loginId);

    const login = { id: loginId, serverUrl: server.url, userId: user.id, householdScoped, remembered };
    state.logins = [...state.logins.filter(other => other.id !== loginId), login];
    const keep = new Set(users.map(other => profileKeyFor(server.url, other.id)));
    state.profiles = [
      ...state.profiles.filter(profile => !keep.has(profile.key) && profile.loginId !== loginId),
      ...users.map(other => toStoredProfile(other, server.url, loginId)),
    ];
    const profile = state.profiles.find(entry => entry.key === profileKeyFor(server.url, user.id));
    if (accessToken && !user.hasPin) setAccess(profile, accessToken, parseExpiry(data.expiresAt));
    await persist();
    return publicProfile(profile);
  }

  /**
   * `hold`: the renderer's PIN-less ask — a 200 is PARKED, not installed, until settleAsk(profileKey, take).
   * Any answer that lands after a later choice of the user's (choices: activate, sign-in, connect, forget, sign-out) installs nothing
   * and rejects `superseded` — the access in use is left as it was. A 401 or 403's facts (the sign-in forgotten, the re-list) are the
   * server's and stand either way.
   */
  async function activate(profileKey, pin, { hold = false } = {}) {
    if (typeof profileKey !== 'string' || !PROFILE_KEY.test(profileKey)) throw new ShellError('bad_request', 'Choose a profile.');
    if (pin !== undefined && pin !== null && (typeof pin !== 'string' || !/^[0-9]{4,8}$/.test(pin))) {
      throw new ShellError('bad_request', 'Enter a PIN of 4 to 8 digits.');
    }
    const server = requireServer();
    const profile = findProfile(profileKey);
    if (!profile) throw new ShellError('not_found', 'This profile is no longer on this device.');
    const choice = nextChoice();
    latest = { choice, profileKey }; // (see `latest`: the user's leave drops this activation at once)
    // Already active: nothing to do — unless a PIN is given, which re-mints the access token (the
    // server ended it, e.g. auth.revoked {reason: "profile"} after a restriction or PIN change).
    if (access && access.profileKey === profileKey && access.serverUrl === server.url && !pin) return publicUser(profile);
    const refreshToken = refreshTokens.get(profile.loginId);
    if (!refreshToken) throw new ShellError('needs_auth', 'Sign in to use this profile.');

    const body = { refreshToken, profileId: profile.userId };
    if (pin) body.pin = pin;
    const { status, data, headers } = await call(server.url, 'auth/token', { method: 'POST', body });
    if (status === 401) {
      await forgetToken(profile.loginId);
      // The device's sign-in ended: an access of that sign-in is dead with it — ended, so nothing more goes upstream
      // with its token on the way to sign-in.
      // Only the user's CURRENT activation ends it here. A LEFT one keeps the
      // in-use access (the sign-in's facts stand: forgotten above); the in-use profile meets the end through its own next 401.
      if (choice === choices)
      if (access && findProfile(access.profileKey)?.loginId === profile.loginId) deactivate();
      throw new ShellError('needs_auth', 'Sign in again to use this profile.');
    }
    // 403 forbidden: this device may no longer use the profile (a PIN pad's PIN, or a
    // household kid browsing with no session to carry `signedOut`): its access ends if active, and the device's list is read
    // again before the answer is given, so the picker the renderer goes to no longer offers it.
    if (status === 403 && data?.error === 'forbidden') await relist(profileKey);
    // A 403 pin_required is the server's own word that the profile has a PIN — the
    // label follows the answer (persisted), whatever was chosen since; nothing is installed. The next pick pads at ASK_WAIT_MS.
    // (The write is not awaited — a failed persist never replaces the server's 403 pin_required; the label stays in
    // memory and the next persist writes it. persist()'s queue already handles every write's rejection, files.cjs createQueue.)
    if (status === 403 && data?.error === 'pin_required') { const labelled = findProfile(profileKey); if (labelled && !labelled.hasPin) { labelled.hasPin = true; void persist().catch(() => {}); } }
    noteMintWait(profile.loginId, status, data, headers); // the user's 429 sets the login's wait (it never gates the user)
    if (status !== 200) throw serverError(status, data, headers);
    const accessToken = data && TOKEN.test(data.accessToken || '') ? data.accessToken : null;
    const user = sanitizeUser(data && data.user);
    if (!accessToken || !user || user.id !== profile.userId) throw new ShellError('bad_response', 'The server returned an invalid profile response.');
    // The server's facts about the profile stand whatever the user chose since (its label follows: no "PIN protected" once it has
    // none) — for a profile this device still has on the connected server.
    const stored = findProfile(profileKey);
    if (stored) Object.assign(stored, toStoredProfile(user, stored.serverUrl, stored.loginId));
    // A later choice since this one began: its 200 installs nothing (a profile switch, another server, the profile removed).
    if (!stillChosen(choice, server.url, profileKey, profile.loginId, refreshToken)) {
      if (stored) await persist();
      throw superseded();
    }
    if (hold) {
      parked = { choice, profileKey, serverUrl: server.url, loginId: profile.loginId, refreshToken, token: accessToken, expiresAt: parseExpiry(data.expiresAt), user };
      armPark(); // (what waits on the park's end — a 401 of the profile being left — waits on this one)
      void persist(); // (not awaited — a failed write never replaces the park's answer; the next persist writes it)
      // `parked`: the park's identity — settleAsk takes or drops
      // only the park it names, so a LEFT ask's late drop can never discard a re-pick's park of the same profile.
      return { ...publicUser(stored), parked: choice };
    }

    Object.assign(profile, toStoredProfile(user, profile.serverUrl, profile.loginId));
    setAccess(profile, accessToken, parseExpiry(data.expiresAt), pin ? serverNow() : null);
    await persist();
    return publicUser(profile);
  }

  /**
   * The renderer settles an ask's parked 200. `take`: install it — only while it is still the user's latest
   * choice (nothing chosen since, the same server, the profile and its sign-in still here), else `superseded`. Not `take`: dropped,
   * nothing installed (its one POST /auth/token was spent). An ask that found its profile already active settles as a no-op.
   */
  async function settleAsk(profileKey, take, park = null) {
    // `park`: the identity the ask's answer carried (`parked`) — only that park is taken or dropped; null: the profile's park.
    const held = parked && parked.profileKey === profileKey && (park === null || parked.choice === park) ? parked : null;
    if (held) unpark();
    // A leave reaches the shell: the renderer's drop of the LATEST activation is the user's leave — a new choice, so its
    // answer still out installs and parks nothing. Never for another park (a left ask's named drop after a re-pick's activate).
    if (!take && latest?.profileKey === profileKey && latest.choice === choices && (park === null || park === latest.choice)) nextChoice();
    if (!take) return null;
    if (!held) {
      if (access && access.profileKey === profileKey && state.server && access.serverUrl === state.server.url) return publicUser(findProfile(profileKey));
      throw superseded();
    }
    const profile = findProfile(profileKey);
    if (!profile || !stillChosen(held.choice, held.serverUrl, profileKey, held.loginId, held.refreshToken)) throw superseded();
    Object.assign(profile, toStoredProfile(held.user, profile.serverUrl, profile.loginId));
    setAccess(profile, held.token, held.expiresAt, null);
    await persist();
    return publicUser(profile);
  }

  /**
   * The renderer's switch chain ended (IPC `snacks:leave-switch`, no arguments). The shell keeps no switch window, so it
   * closes nothing yet: it reads the access as it is.
   */
  function leaveSwitch() {
    return { key: access?.profileKey ?? null, held: Boolean(access), outcome: 'none' };
  }

  /**
   * The page that asked is gone: main.cjs calls this at a main-frame navigation's start,
   * at its commit and when the render process is gone. A reset is a leave of everything: a new choice — every activation still
   * out installs and parks nothing, the park is dropped. No switch window to close yet.
   */
  function rendererReset() {
    nextChoice();
  }

  async function forgetToken(loginId) {
    refreshTokens.delete(loginId);
    await credentials.remove(loginId);
    const login = findLogin(loginId);
    if (login && login.remembered) { login.remembered = false; await persist(); }
  }

  async function revokeLogin(login) {
    const token = refreshTokens.get(login.id);
    await forgetToken(login.id);
    if (token) await logoutQuietly(login.serverUrl, token);
  }

  async function signOut(profileKey) {
    const profile = findProfile(profileKey);
    if (!profile) throw new ShellError('not_found', 'This profile is no longer on this device.');
    nextChoice();
    const login = findLogin(profile.loginId);
    const affected = state.profiles.filter(other => other.loginId === profile.loginId).map(other => other.key);
    if (access && affected.includes(access.profileKey)) deactivate();
    if (login) await revokeLogin(login);
    await persist();
  }

  /**
   * Sign-in prefill for "Who's watching?" → a signed-out profile: that profile's user name, and only while
   * this device holds no sign-in for it. getState() never lists user names.
   */
  function signInHint(profileKey) {
    const profile = typeof profileKey === 'string' ? findProfile(profileKey) : null;
    if (!profile || refreshTokens.has(profile.loginId)) return null;
    return { username: profile.username };
  }

  async function forget(profileKey) {
    const profile = findProfile(profileKey);
    if (!profile) return;
    nextChoice();
    if (access && access.profileKey === profileKey) deactivate();
    state.profiles = state.profiles.filter(other => other.key !== profileKey);
    if (state.lastProfileKey === profileKey) state.lastProfileKey = null;
    const login = findLogin(profile.loginId);
    if (login && !state.profiles.some(other => other.loginId === login.id)) {
      await revokeLogin(login);
      state.logins = state.logins.filter(other => other.id !== login.id);
    }
    await persist();
  }

  /**
   * A 'profile' end: `signedOut: "profile"`, or a
   * mint answered `403 forbidden` — this device may no longer use `profileKey`. Its access ends if it is the active one, and GET
   * /profiles with the device's refresh token says what the device can still use (the server's guidance: "drop the profile and show the
   * profile picker"). The server lists exactly what it mints (Snacks PlayerAccountService.ProfilesAsync's filter is MintAsync's 403
   * forbidden test: enabled, and the device's own profile or a household profile on a household device), so the list decides:
   *   - a profile of that sign-in the list does not name is dropped from this device (the picker never offers a PIN pad no PIN
   *     can unlock); one it names stays, with the facts it gives (usable after all — e.g. re-enabled meanwhile — so a pad for
   *     it can succeed);
   *   - 401: the device's sign-in ended (its refresh token forgotten — the picker says "Signed out", choosing it is sign-in);
   *   - no answer (unreachable, slow, malformed): the ended profile is dropped — unless it is the sign-in's own profile, which
   *     a failed read never removes (choosing it asks the server again; its answer routes as above).
   * Single flight per call; never throws. profilesSettled(): the renderer's next read of the profiles waits for it (ipc.cjs).
   */
  function relist(profileKey) {
    const profile = findProfile(profileKey);
    if (access && access.profileKey === profileKey) deactivate();
    if (!profile) return relisting ?? Promise.resolve();
    const before = relisting;
    const task = (async () => {
      await before;
      const login = findLogin(profile.loginId);
      const refreshToken = refreshTokens.get(profile.loginId);
      let listed = null;
      if (refreshToken) {
        try {
          const answer = await call(profile.serverUrl, 'profiles', { bearer: refreshToken, timeoutMs: RELIST_TIMEOUT_MS });
          if (answer.status === 401) {
            await forgetToken(profile.loginId);
            return;
          }
          if (answer.status === 200 && Array.isArray(answer.data?.items)) listed = answer.data.items.slice(0, 50).map(sanitizeUser).filter(Boolean);
        } catch { /* unreachable or timed out: the ended profile alone is dropped */ }
      }
      const listedIds = listed ? new Map(listed.map(user => [user.id, user])) : null;
      const drop = new Set();
      for (const other of state.profiles) {
        if (other.loginId !== profile.loginId || other.serverUrl !== profile.serverUrl) continue;
        if (listedIds) {
          const user = listedIds.get(other.userId);
          if (user) Object.assign(other, toStoredProfile(user, other.serverUrl, other.loginId));
          else drop.add(other.key);
        } else if (other.key === profileKey && !(login && login.userId === other.userId)) drop.add(other.key);
      }
      if (!drop.size && !listedIds) return;
      if (access && drop.has(access.profileKey)) deactivate();
      state.profiles = state.profiles.filter(other => !drop.has(other.key));
      if (drop.has(state.lastProfileKey)) state.lastProfileKey = null;
      // A sign-in left with no profile has no tile to sign it out — revoked
      // and removed as forget() does (its refresh token forgotten, its credentials file removed, the server's device list
      // shrinks). The server's sign-out is not waited for: the renderer's read waits for this re-list (bounded above).
      if (login && !state.profiles.some(other => other.loginId === login.id)) {
        const token = refreshTokens.get(login.id);
        await forgetToken(login.id);
        if (token) void logoutQuietly(login.serverUrl, token);
        state.logins = state.logins.filter(other => other.id !== login.id);
      }
      await persist();
    })().catch(() => {});
    const entry = task.finally(() => { if (relisting === entry) relisting = null; });
    relisting = entry;
    return entry;
  }

  /**
   * The picker's read of what the server lists NOW for each household sign-in on this server (GET /profiles with its refresh token:
   * a read, nothing minted). A household profile created, or made a household profile, since the sign-in is offered at once; the
   * profiles already here take the server's facts (name, avatar, PIN). Nothing is dropped here: a profile the server stopped
   * listing goes the way it always has, when its mint is refused (relist). A 401 forgets the sign-in, as relist does. Chained with
   * relist (profilesSettled waits for it); never throws; a sign-in the server does not answer for keeps its profiles as they were.
   */
  function relistHousehold() {
    const server = state.server;
    if (!server) return relisting ?? Promise.resolve();
    const before = relisting;
    const task = (async () => {
      await before;
      let changed = false;
      for (const login of state.logins.filter(other => other.serverUrl === server.url && other.householdScoped)) {
        const refreshToken = refreshTokens.get(login.id);
        if (!refreshToken) continue;
        let listed = null;
        try {
          const answer = await call(login.serverUrl, 'profiles', { bearer: refreshToken, timeoutMs: RELIST_TIMEOUT_MS });
          if (answer.status === 401) {
            await forgetToken(login.id);
            changed = true;
            continue;
          }
          if (answer.status === 200 && Array.isArray(answer.data?.items)) listed = answer.data.items.slice(0, 50).map(sanitizeUser).filter(Boolean);
        } catch { /* unreachable or timed out: this sign-in's profiles stay as they were */ }
        if (!listed) continue;
        for (const user of listed) {
          const key = profileKeyFor(login.serverUrl, user.id);
          const stored = state.profiles.find(other => other.key === key);
          if (!stored) state.profiles.push(toStoredProfile(user, login.serverUrl, login.id));
          else if (stored.loginId === login.id) Object.assign(stored, toStoredProfile(user, login.serverUrl, login.id));
          else continue; // (another sign-in on this device holds that profile: left to it)
          changed = true;
        }
      }
      if (changed) await persist();
    })().catch(() => {});
    const entry = task.finally(() => { if (relisting === entry) relisting = null; });
    relisting = entry;
    return entry;
  }

  /** The re-list of a 'profile' end in flight (relist), or nothing: what the renderer reads next is the device's list after it. */
  function profilesSettled() {
    return relisting ?? Promise.resolve();
  }

  /**
   * What the server says of one profile NOW, for a decision the cached facts must not make (Manage profiles → Remove asks
   * a PIN only of a profile that has one). GET /profiles with the device's refresh token: a read — it mints nothing (no POST
   * /auth/token, so not the device's token budget either) and leaves every access as it is (verifying a PIN instead would
   * activate the profile and end the active one's). Resolves the profile's public facts (stored, so the label follows), or:
   *   - `listed: false` — the server no longer lets this device use it (nothing dropped here: the caller decides);
   *   - `remembered: false` — the device's sign-in ended (401): its refresh token forgotten, as every 401 of it is; no access
   *     is ended here (the server already refuses that sign-in's tokens);
   *   - null — no profile, no sign-in, or no usable answer (unreachable, slow — the re-list's bound —, malformed): the caller
   *     keeps what it knew. Never throws.
   */
  async function readProfile(profileKey) {
    await profilesSettled();
    const known = findProfile(profileKey);
    const deviceToken = known ? refreshTokens.get(known.loginId) : null;
    if (!deviceToken) return null;
    let reply;
    try {
      reply = await call(known.serverUrl, 'profiles', { bearer: deviceToken, timeoutMs: RELIST_TIMEOUT_MS });
    } catch {
      return null;
    }
    const profile = findProfile(profileKey); // (read again: a re-list may have dropped it meanwhile)
    if (!profile || profile.loginId !== known.loginId) return null;
    if (reply.status === 401) {
      if (refreshTokens.get(profile.loginId) === deviceToken) await forgetToken(profile.loginId);
      return publicProfile(profile);
    }
    const items = reply.status === 200 && Array.isArray(reply.data?.items) ? reply.data.items.slice(0, 50) : null;
    if (!items) return null;
    const user = items.map(sanitizeUser).find(other => other && other.id === profile.userId);
    if (!user) return { ...publicProfile(profile), listed: false };
    Object.assign(profile, toStoredProfile(user, profile.serverUrl, profile.loginId));
    await persist();
    return publicProfile(profile);
  }

  // ── Proxy session surface ─────────────────────────────────────────────────────────────────
  function context() {
    if (!state.server) return null;
    const valid = access && access.serverUrl === state.server.url;
    return {
      serverUrl: state.server.url,
      profileKey: valid ? access.profileKey : null,
      accessToken: valid ? access.token : null,
      expiresAt: valid ? access.expiresAt : null,
      generation: valid ? access.generation : generation,
    };
  }

  // The per-login wait: a 429 from POST /auth/token on `loginId` — its wait is the later of the one already set and
  // this answer's Retry-After (MINT_WAIT_DEFAULT_MS when it gives none): a late or stale answer never shortens it; the result is
  // capped at MINT_WAIT_MAX_MS from now.
  function noteMintWait(loginId, status, data, headers) {
    if (status !== 429 || !loginId) return;
    const seconds = serverError(status, data, headers).retryAfterSeconds;
    const until = monotonic() + (Number.isFinite(seconds) ? seconds * 1000 : MINT_WAIT_DEFAULT_MS);
    mintNotBefore.set(loginId, Math.max(mintNotBefore.get(loginId) ?? 0, until));
    if (mintNotBefore.get(loginId) > monotonic() + MINT_WAIT_MAX_MS) mintNotBefore.set(loginId, monotonic() + MINT_WAIT_MAX_MS); // (the cap)
  }

  // Single-flight refresh of the active (non-PIN) profile's access token.
  function refreshActive(forGeneration, after401, cause = null) {
    // Access identity: the single flight is the access OBJECT's. A same-profile take keeps the generation
    // (setAccess) with a new object, which never joins the replaced object's flight (that flight's answer is ignored, below).
    if (refreshing && refreshing.access !== access) refreshing = null;
    if (refreshing && refreshing.generation === forGeneration) return refreshing.promise;
    const task = (async () => {
      if (!access || access.generation !== forGeneration) return context();
      const asked = access; // (access identity: the object this re-mint is for)
      const profile = findProfile(access.profileKey);
      const refreshToken = profile && refreshTokens.get(profile.loginId);
      // `reauth` (reauthenticate) asks WITHOUT the PIN whatever the cached label — call-scoped: the label is never written for it;
      // only the answer writes it, below.
      if (!profile || (profile.hasPin && !cause?.reauth) || !refreshToken) {
        if (after401) {
          const key = access.profileKey;
          deactivate();
          requireAuth(key);
        }
        return context();
      }
      // Inside a 429's per-login wait an automatic re-mint is refused locally — 0 POST, too_many_attempts with the time left.
      const loginWait = mintNotBefore.get(profile.loginId) ?? 0; // (this login's wait)
      if (monotonic() < loginWait) throw new ShellError('too_many_attempts', MESSAGES.too_many_attempts, Math.ceil((loginWait - monotonic()) / 1000));
      const { status, data, headers } = await call(profile.serverUrl, 'auth/token', {
        method: 'POST', body: { refreshToken, profileId: profile.userId },
      });
      // The login's 429 wait is set whatever access object or generation the 429 answers — before the identity
      // returns below (the server's bucket is the sign-in's device row, not one access object's).
      noteMintWait(profile.loginId, status, data, headers);
      if (!access || access.generation !== forGeneration) return context();
      if (access !== asked) return context(); // access identity: an answer for a replaced access object changes nothing
      if (status === 200 && data && TOKEN.test(data.accessToken || '')) {
        if (profile.hasPin) { profile.hasPin = false; void persist(); } // minted WITHOUT its PIN: it has none (the server's answer)
        // A re-mint the user LEFT — another choice of theirs since it began (an ask, a sign-in, connect, forget, sign-out) — installs
        // nothing, as an ask's 200 (stillChosen): choice-bound, not only generation-bound (reauthenticate says `superseded`).
        if (cause?.reauth && cause.choice !== choices) return context();
        access.token = data.accessToken;
        access.expiresAt = parseExpiry(data.expiresAt);
        if (after401) noteRemint(cause); // (minted because the token in use was found dead: one mint per end)
        return context();
      }
      if (status === 401 || status === 403) {
        // Device revoked (401) or a PIN was added since (403 pin_required): remember the PIN so the
        // renderer asks for it instead of a sign-in. 403 forbidden: this device may no longer use the profile (the
        // server's guidance: "403 forbidden → the picker", the discovery mint of the 401-first order) — the renderer goes to the
        // picker, never to a PIN pad no PIN can unlock.
        // The access ends in the same step as the answer is learnt: a session end's hint still on its way (a 410's
        // `pinRequired: false` from before the PIN was set) can no longer undo the PIN this answer just taught — it finds the
        // access ended (noteAccessEnd is generation-bound). Persisting comes after.
        const forgotten = status === 401 ? forgetToken(profile.loginId) : null; // (the sign-in is dropped from memory at once)
        const learnt = status === 403 && data && data.error === 'pin_required' && !profile.hasPin;
        if (learnt) profile.hasPin = true;
        const forbidden = status === 403 && data?.error === 'forbidden';
        deactivate();
        if (forbidden) void relist(profile.key); // (the device's list read again — the picker drops what it cannot use)
        requireAuth(profile.key, { signedOut: forbidden ? 'profile' : null });
        if (forgotten) await forgotten;
        if (learnt) void persist(); // (not awaited — a failed write never replaces the answer already given)
        return context();
      }
      throw serverError(status, data, headers);
    })();
    const entry = { generation: forGeneration, promise: task };
    entry.access = access; // (access identity: keyed by the object it was asked for)
    refreshing = entry;
    task.finally(() => { if (refreshing === entry) refreshing = null; }).catch(() => {});
    return task;
  }

  // Called by the proxy before each authenticated request.
  async function ensureFresh(ctx) {
    if (!access || access.generation !== ctx.generation || !access.expiresAt) return ctx;
    const profile = findProfile(access.profileKey);
    if (!profile) return ctx;
    // (A PIN profile's renewal is asked when the server's rule can grant it: renewSkewMs.)
    if (access.expiresAt - serverNow() > (profile.hasPin ? renewSkewMs() : REFRESH_SKEW_MS)) return ctx;
    // Another profile's 200 parked: no refresh of the profile being left — its token is the switch's past.
    if (parked && parked.profileKey !== access.profileKey) return ctx;
    // PIN profiles: renewed while a playback session is live; otherwise the 401 triggers the PIN pad.
    if (profile.hasPin) return hasLiveSession() && !access.renewRefused && !access.renewBlocked ? renewPin(ctx.generation).catch(() => ctx) : ctx;
    return refreshActive(ctx.generation, false);
  }

  /**
   * The renderer knows the active profile's token is gone and that the profile has no PIN (a `session.ended` /
   * 410 with `tokenRevoked: true, pinRequired: false`): mint a new one
   * silently now, instead of a request bound to meet its 401 first. A profile that needs its PIN (or a PIN added since: 403
   * pin_required), or a device whose sign-in ended (401), gets `auth-required` as on any 401. → { ok }: a token is in place.
   */
  async function reauthenticate() {
    if (!access) return { ok: false };
    const forGeneration = access.generation;
    // The renderer asks this for a profile it holds PIN-less now — the server said so (`pinRequired: false`) — or whose end said
    // nothing: the shell's cached `hasPin` is not a reason to refuse (a PIN removed while it played would show a PIN pad
    // that any digits unlocked). The ask is CALL-SCOPED (refreshActive's `reauth`): the cached label is not touched before
    // the server answers — a 200 says no PIN, a 403 pin_required says the PIN (the PIN pad) — so a lock taken, a mint
    // skipped or a mint that throws meanwhile leaves the label as it was (it is never
    // cleared or stored BEFORE the mint).
    // An end already re-minted for (one mint per end): the token in use was minted by a silent
    // re-authentication after the last end of this access the shell saw (a second report of that ended session, sent before the
    // mint, met its 410 after it and asked again) — nothing to mint. An end the shell did not see still meets the dead token's
    // 401 on the next request, which mints then (handleUnauthorized): never a renewal lost, at worst one request later.
    if (access.lastEnd && access.mintedFor === access.lastEnd && monotonic() - access.mintedAt < REMINT_FRESH_MS) return { ok: true };
    // Choice-bound: the user's choices move on while it is out (another tile taken over, a sign-in, a connect — never a
    // renewal: it is no choice); its 200 then installs nothing (refreshActive) and it rejects `superseded`, as an ask's late 200 does.
    const choice = choices;
    const ctx = await refreshActive(forGeneration, true, { reauth: true, choice });
    if (choice !== choices && access && access.generation === forGeneration) throw superseded();
    return { ok: Boolean(ctx?.accessToken) && Boolean(access) && access.generation === forGeneration };
  }

  /**
   * The server said the active profile has a PIN now (a `session.ended` with `tokenRevoked: true, pinRequired:
   * true`, read off its event stream by the proxy): kept, so the dead token's next 401 asks for the PIN (auth-required) with no
   * silent refresh bound to meet `403 pin_required` first.
   */
  function notePinRequired(profileKey) {
    const profile = typeof profileKey === 'string' ? findProfile(profileKey) : null;
    // `pinSaid`: the server's own word, kept on THIS access object (access identity) BEFORE the label's early return below —
    // so it is kept even when the label already says PIN. No code reads it yet; it is meant to stop any POST after that word.
    if (profile && access && access.profileKey === profileKey) access.pinSaid = true;
    if (!profile || profile.hasPin || !access || access.profileKey !== profileKey) return;
    profile.hasPin = true;
    void persist();
  }

  /**
   * What an end of the active profile's access said, read by the proxy as it passed: a `session.ended` on the event
   * stream, or a `410 session_expired` envelope — the
   * latter often before the stream says anything, so the shell knows before a request of the page meets the dead token's 401.
   * `ctx`: the context the response was asked with; it speaks for that generation of access only (a 410 of a token already
   * replaced — the profile signed in again — says nothing of the new one). `own`: the end is of this device's own session
   * (a 410 it was answered, or a session the proxy created): `signedOut` speaks for the SESSION'S device, so only then is it
   * taken.
   *   signedOut 'device' (or any value but 'profile'): the device's sign-in ended — its refresh token is forgotten (POST
   *     /auth/token answers 401 for every profile now), the access ended, and the renderer is told (auth-required with
   *     `signedOut`): sign-in, no PIN pad, no silent refresh;
   *   signedOut 'profile': the device is signed in but may no longer mint this profile: the access ended, the renderer told
   *     (the picker);
   *   pinRequired true / false: the profile has a PIN now or not (notePinRequired, or its mirror) — the dead token's next 401
   *     asks for the PIN or mints silently, with no request bound to be refused first.
   */
  function noteAccessEnd(ctx, facts, { own = false, stream = false, sessionId = null } = {}) {
    if (!access || !ctx || ctx.generation !== access.generation || access.profileKey !== ctx.profileKey) return;
    if (!facts || facts.tokenRevoked !== true) return;
    const profile = findProfile(access.profileKey);
    if (!profile) return;
    if (own) noteEndWord(sessionId);
    const said = typeof facts.signedOut === 'string' && facts.signedOut ? (facts.signedOut === 'profile' ? 'profile' : 'device') : null;
    if (said) {
      if (!own) return; // another device's end: it says nothing of this device (nor a pinRequired it voids)
      if (said === 'device') void forgetToken(profile.loginId).catch(() => {});
      const key = profile.key;
      deactivate();
      // 'profile': the device's list read again — the profile dropped unless the server still lists it.
      if (said === 'profile') void relist(key);
      requireAuth(key, { signedOut: said });
      return;
    }
    if (facts.pinRequired === true) notePinRequired(profile.key);
    else if (facts.pinRequired === false && profile.hasPin) {
      profile.hasPin = false;
      void persist();
    }
  }

  // Called by the proxy when upstream answered 401 with ctx's token.
  async function handleUnauthorized(ctx, { sessionId = null } = {}) {
    if (!access || access.generation !== ctx.generation) return context();
    if (access.token !== ctx.accessToken) return context(); // another request already refreshed
    // Another profile's 200 PARKED: the server's mint of it
    // ended this profile's token, and the switch is about to replace this access — a 401 now is the switch's own: no re-mint of the
    // profile being left (it would end the parked token) and no auth-required (its pad over the switch). It waits for the park to
    // end (the renderer settles it at once; bounded): taken → this access is gone (context(): the request is refused locally);
    // dropped → the profile is still the user's, and its own 401 path goes on.
    if (parked && parked.profileKey !== access.profileKey) {
      let timer = null;
      await Promise.race([parkOver, new Promise((resolve) => { timer = setTimeout(resolve, PARK_WAIT_MS); timer.unref?.(); })]);
      clearTimeout(timer);
      if (!access || access.generation !== ctx.generation || access.token !== ctx.accessToken) return context();
      if (parked && parked.profileKey !== access.profileKey) return context(); // still parked (bounded): nothing minted, nothing asked
    }
    if (typeof sessionId === 'string') noteEndWord(sessionId); // (a session's request meeting the dead token: a word of its end)
    return refreshActive(ctx.generation, true, { sessionId });
  }

  /** One mint per end: a word of an end of this access (an own `tokenRevoked: true` end, or a session's request meeting the dead token's 401) —
   *  for `sessionId` ('?' when none is named). A mint a 401 of no session's request made moments before covers it. */
  function noteEndWord(sessionId) {
    if (!access) return;
    const id = typeof sessionId === 'string' ? sessionId : '?';
    if (access.lastEnd === id) {
      // A word of the end already noted (without this, the page-then-session order minted twice per end) — a session's
      // 401 that joined a page 401's mint still out noted it before that mint's cover existed. The
      // cover the mint left applies to it now (the end was minted for), and is used up: a NEW end after it still mints.
      if (Number.isFinite(access.coverAt) && monotonic() - access.coverAt < REMINT_FRESH_MS) {
        access.mintedFor = id;
        access.mintedAt = access.coverAt;
      }
      access.coverAt = undefined;
      return;
    }
    access.lastEnd = id;
    if (Number.isFinite(access.coverAt) && monotonic() - access.coverAt < REMINT_FRESH_MS) {
      access.mintedFor = id;
      access.mintedAt = access.coverAt;
    }
    access.coverAt = undefined;
  }

  /** One mint per end: a token minted because the one in use was found dead: for the end last noted (a re-authentication the renderer asked,
   *  or a session's 401), or — a 401 of no session's request — for the end word that follows it moments later. */
  function noteRemint(cause) {
    if (!access) return;
    if (cause?.reauth || typeof cause?.sessionId === 'string') {
      access.mintedFor = access.lastEnd;
      access.mintedAt = monotonic();
    } else access.coverAt = monotonic();
  }

  // Quit: revoke session-only (not remembered) devices so their tokens don't linger server-side.
  async function shutdown(timeoutMs = 2000) {
    const pending = state.logins.filter(login => !login.remembered && refreshTokens.has(login.id))
      .map(login => logoutQuietly(login.serverUrl, refreshTokens.get(login.id), timeoutMs));
    await Promise.race([Promise.all(pending), new Promise(resolve => setTimeout(resolve, timeoutMs).unref?.())]);
    refreshTokens.clear();
    access = null;
    disarmRenewal();
    await persistQueue(() => Promise.resolve());
  }

  return {
    init, getState, secureStorageMode, connect, signIn, activate, settleAsk, signOut, forget, signInHint, profilesSettled, readProfile, relistHousehold,
    context, ensureFresh, handleUnauthorized, shutdown, reauthenticate, notePinRequired, noteAccessEnd, playbackStarted,
    leaveSwitch, rendererReset, // (the renderer's switch end and page reset)
    // The renewal's clock: the proxy's readings of the server's clock; the OS's wake from sleep. serverNow: the
    // estimate itself (the proxy times the server's 10-minute playing window on it).
    noteServerClock, noteDateHeader, serverNow, resumed, playbackAdvanced,
    // The server's PIN renewal rule: read from GET /server answers (the proxy hands the
    // renderer's over); the proxy's playing() follows it.
    noteServerFeatures, renewalRule,
    get lastProfileKey() { return state.lastProfileKey; },
  };
}

module.exports = { createAccounts, createCredentialStore, sanitizeUser, profileKeyFor, loginIdFor, PROFILE_KEY, parseRenewalRule, BUILTIN_RENEWAL_RULE };
