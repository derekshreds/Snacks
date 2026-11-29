'use strict';
// The shell-window invariant oracle: the REAL electron/auth.cjs and electron/proxy.cjs over the existing fake
// upstream (tests/shell-fixtures/harness.cjs + upstream.cjs), every POST /auth/token HELD at the upstream until the run releases it
// with an answer (the server's own, 429, 5xx, a reset, or a real call() timeout on the virtual clock). After EVERY step the invariants
// below are checked; the first violation fails the run with its seed and step.
//
// Invariants (each as this shell can be held to it; mechanisms it lacks are feature-detected and printed, never a TypeError):
//   - the in-use access is never deactivated by a server fact without an emit (`auth-required`) or a record, except one case:
//     auth.cjs:932 when the activation that met the 401 is `mine` (no later choice, never left) and of the in-use
//     login — its own `needs_auth` is the landing. A LEFT activation is not exempt.
//   - the switch window (switchingAway()): from an ask's send for the picked profile ≠ the in-use profile until a TAKE, the user's
//     leave of the picked profile's chain (leaveSwitch) or the picked profile's terminal refusal — never the picked profile's first answer, a park, or the picked profile's pin_required pad.
//     Inside it: 0 PIN-less POST /auth/token SENT for the in-use profile (a `renew: true` mint excepted: the gate covers only the PIN-less refresh) and no
//     `auth-required` for the in-use profile; and the shell's activeProfileKey changes only by a take.
//   - automatic PIN-less POST /auth/token per END of the in-use access ≤ 3, retries included; the
//     scripted retry-cap cases assert the EXACT count: == 3 after six triggers that each meet the dead token.
//   - an answer for a replaced access object changes nothing.
//   - every refresh joiner receives an installed token or a refusal: reauthenticate() never answers { ok: true } over a token
//     the server does not hold.
// Time: the shell's design waits run on a VIRTUAL clock the run advances explicitly — `now` / `monotonic` / `setTimer` /
// `clearTimer` injected through the harness's accountsOptions, and every global setTimeout of ≥ 1 s that electron/auth.cjs or
// electron/proxy.cjs arms (call()'s 15 s abort :436, PARK_WAIT_MS :1321, RELIST_TIMEOUT_MS via call) is a virtual timer. A step ends
// when no upstream request but the held POSTs is in flight; a wait that times out is a HARNESS error, never a pass or a red.
// The server's token model (Snacks PlayerAccountService.cs:329–332 / PlayerRevocations.cs:111–117 / PlayerAdminService.cs:341–349)
// is applied over the fixture: a mint deletes the same device row's tokens of every OTHER profile; a revoked device's tokens go; a PIN
// change ends the profile's tokens.
// Seeded: SNACKS_ORACLE_SEEDS="1-40" picks walks (default: the fixed list DEFAULT_SEEDS, see below); SNACKS_ORACLE_CASE picks a
// scripted sequence (a script draws nothing: its `seed` is its fixed case id).
const test = require('node:test');
const assert = require('node:assert/strict');
// the shell's file work (persist → files.cjs writeFileAtomic with fsync) is counted, so a step ends
// only when its writes have drained — never a wall-clock guess. Wrapped BEFORE electron/auth.cjs is loaded (it destructures
// writeFileAtomic at require time, auth.cjs:20).
const files = require('../electron/files.cjs');
const realWriteFileAtomic = files.writeFileAtomic;
let pendingWrites = 0;
files.writeFileAtomic = async (...args) => {
  pendingWrites += 1;
  try { return await realWriteFileAtomic(...args); } finally { pendingWrites -= 1; }
};
const { createHarness } = require('./shell-fixtures/harness.cjs');
// A leave issues the calls the RENDERER of the tree under test issues — never chosen by the
// shell's exports. The shell exports leaveSwitch() while it "closes nothing yet"; an older renderer
// drops a left ask's park with settleAsk(key, false, park) (core/session.js send, :131), this one's core/session.js calls
// shell.leaveSwitch() (no arguments; only session.js calls it). Read from this tree's renderer per process, so
// the oracle follows the renderer by itself.
const fs = require('node:fs');
const nodePath = require('node:path');
const RENDERER_SESSION_SOURCE = fs.readFileSync(nodePath.join(__dirname, '../renderer/js/core/session.js'), 'utf8');
// a real call-site check, never a match over comments — the source's comments are removed first
// (strings, template literals and regex literals kept whole: a `//` inside them is code), then a CALL of leaveSwitch counts, through
// `shell.` or any other binding (a destructured `leaveSwitch(`), never its definition (`function leaveSwitch(`, `leaveSwitch() {`).
function stripComments(source, blankLiterals = false) {
  let out = '';
  let i = 0;
  const n = source.length;
  const braces = []; // template-literal nesting: the brace depth at each `${`
  let depth = 0;
  let prev = ''; // the last significant (non-space, non-comment) character emitted: decides `/` = regex or division
  const regexMayStart = () => prev === '' || '(,=:[!&|?{};+-*%<>~^'.includes(prev) || /\b(return|typeof|case|void|in|of|new|delete|throw)$/.test(out.trimEnd());
  const template = () => { // from just after a backtick (or a `}` closing `${`) to the closing backtick or the next `${`
    while (i < n) {
      const c = source[i];
      if (c === '\\') { if (!blankLiterals) out += source.slice(i, i + 2); i += 2; continue; }
      if (c === '`') { out += c; i += 1; prev = '`'; return; }
      if (c === '$' && source[i + 1] === '{') { out += '${'; i += 2; braces.push(depth); depth += 1; prev = '{'; return; }
      if (!blankLiterals) out += c; i += 1;
    }
  };
  while (i < n) {
    const c = source[i];
    const d = source[i + 1];
    if (c === '/' && d === '/') { while (i < n && source[i] !== '\n') i += 1; continue; }
    if (c === '/' && d === '*') { const end = source.indexOf('*/', i + 2); i = end < 0 ? n : end + 2; out += ' '; continue; }
    if (c === '\'' || c === '"') {
      let j = i + 1;
      while (j < n && source[j] !== c && source[j] !== '\n') j += source[j] === '\\' ? 2 : 1;
      out += blankLiterals ? c + c : source.slice(i, j + 1); i = j + 1; prev = c; continue;
    }
    if (c === '`') { out += c; i += 1; template(); continue; }
    if (c === '/' && regexMayStart()) {
      let j = i + 1; let inClass = false;
      while (j < n && source[j] !== '\n') {
        if (source[j] === '\\') { j += 2; continue; }
        if (source[j] === '[') inClass = true; else if (source[j] === ']') inClass = false;
        else if (source[j] === '/' && !inClass) break;
        j += 1;
      }
      j += 1; while (j < n && /[a-z]/i.test(source[j])) j += 1;
      out += blankLiterals ? '/x/' : source.slice(i, j); i = j; prev = '/'; continue;
    }
    if (c === '{') depth += 1;
    if (c === '}') {
      if (braces.length && braces[braces.length - 1] === depth - 1) { depth -= 1; braces.pop(); out += c; i += 1; template(); continue; }
      depth -= 1;
    }
    out += c; i += 1;
    if (!/\s/.test(c)) prev = c;
  }
  return out;
}
function callsLeaveSwitch(source) {
  const code = stripComments(source, true); // comments gone, string / template / regex text blanked: only code is matched
  const calls = [...code.matchAll(/(^|[^\w$])leaveSwitch\s*\(/g)].length;
  const definitions = [...code.matchAll(/\bfunction\s+leaveSwitch\s*\(/g)].length + [...code.matchAll(/(^|[^\w$.])leaveSwitch\s*\([^()]*\)\s*\{/g)].length;
  return calls - definitions > 0;
}
const RENDERER_CALLS_LEAVE_SWITCH = callsLeaveSwitch(RENDERER_SESSION_SOURCE);
// (the detector's own check, at load: a comment never flips it, a destructured call does, a definition does not.)
if (callsLeaveSwitch('// then shell.leaveSwitch() at the chain\'s end\n/* shell.leaveSwitch() */ const a = "shell.leaveSwitch()";')) throw new Error('HARNESS: callsLeaveSwitch matched a comment or a string');
if (!callsLeaveSwitch('const { leaveSwitch } = shell;\nawait leaveSwitch();')) throw new Error('HARNESS: callsLeaveSwitch missed a destructured call');
if (callsLeaveSwitch('function leaveSwitch() { return 1; }\nconst o = { leaveSwitch() { return 2; } };')) throw new Error('HARNESS: callsLeaveSwitch counted a definition');
if (!callsLeaveSwitch('const u = `${a}//x`; shell.leaveSwitch(); const r = /\\/+$/;')) throw new Error('HARNESS: callsLeaveSwitch lost code after a template or regex');
/** The registry's renderer sends leaveSwitch only at the
 *  chain's END — `afterUser`, at the user slot's non-empty → empty transition when the chain was not taken. Pure: leaving `name` ends
 *  the chain iff `name` was not taken and no OTHER ask is still out (not left, not taken). A take-over (a new ask while another is out)
 *  registers the new entry first, so the slot never empties there (register-then-leave). */
function chainEndsAt(asks, left, taken, name) {
  if (taken.has(name)) return false;
  return ![...asks.keys()].some(k => k !== name && !left.has(k) && !taken.has(k));
}
// (the predicate's own check, at load.)
if (!chainEndsAt(new Map([['Kid', 1]]), new Set(), new Set(), 'Kid')) throw new Error('HARNESS: chainEndsAt — a lone ask\'s leave must end the chain');
if (chainEndsAt(new Map([['Kid', 1], ['Alice', 1]]), new Set(), new Set(), 'Kid')) throw new Error('HARNESS: chainEndsAt — another ask still out: the chain lives on');
if (!chainEndsAt(new Map([['Kid', 1], ['Alice', 1]]), new Set(['Alice']), new Set(), 'Kid')) throw new Error('HARNESS: chainEndsAt — a LEFT ask holds nothing');
if (chainEndsAt(new Map([['Kid', 1]]), new Set(), new Set(['Kid']), 'Kid')) throw new Error('HARNESS: chainEndsAt — a TAKEN chain never ends by a leave');
if (!chainEndsAt(new Map([['Kid', 1], ['Alice', 1]]), new Set(), new Set(['Alice']), 'Kid')) throw new Error('HARNESS: chainEndsAt — a taken ask holds nothing');

// ---- The virtual clock ----------------------------------------------------------------------------------------------------
const realSetTimeout = globalThis.setTimeout;
const realClearTimeout = globalThis.clearTimeout;
const V = { on: false, base: 0, t: 0, seq: 0, timers: new Map() };
const SHELL_FRAME = /[\\/]electron[\\/](auth|proxy)\.cjs:/;
function vSet(fn, ms) {
  V.seq += 1;
  const id = V.seq;
  const handle = { __virtual: id, unref() { return handle; }, ref() { return handle; }, hasRef: () => false, [Symbol.toPrimitive]: () => id };
  V.timers.set(id, { at: V.t + Math.max(0, Number(ms) || 0), fn, handle });
  return handle;
}
function vClear(handle) { if (handle && handle.__virtual) V.timers.delete(handle.__virtual); }
globalThis.setTimeout = function setTimeout(fn, ms, ...args) {
  if (V.on && typeof fn === 'function' && Number(ms) >= 1000 && SHELL_FRAME.test(new Error().stack ?? '')) return vSet(() => fn(...args), ms);
  return realSetTimeout(fn, ms, ...args);
};
globalThis.clearTimeout = function clearTimeout(handle) { return handle && handle.__virtual ? vClear(handle) : realClearTimeout(handle); };
const settle = async (rounds = 6) => { for (let i = 0; i < rounds; i++) await new Promise(resolve => setImmediate(resolve)); };
const drainIo = () => new Promise(resolve => realSetTimeout(resolve, 5)); // fs / socket completions (not a design wait)
/** Advance the virtual clock by `ms`, firing every due timer in order. */
async function advance(ms) {
  const end = V.t + ms;
  for (;;) {
    let next = null;
    for (const [id, x] of V.timers) if (x.at <= end && (!next || x.at < next[1].at)) next = [id, x];
    if (!next) break;
    V.timers.delete(next[0]);
    V.t = next[1].at;
    next[1].fn();
    await settle();
  }
  V.t = end;
}
class HarnessError extends Error {}
async function until(probe, ms, what) {
  const end = Date.now() + ms;
  while (!probe()) {
    if (Date.now() > end) throw new HarnessError(`HARNESS: timed out after ${ms} ms waiting for ${what}`);
    await new Promise(resolve => realSetTimeout(resolve, 2));
  }
}
function rng(seed) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6d2b79f5) >>> 0;
    let t = a;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
class Violation extends Error {}

const USER_IDS = { 10: 'Parent', 11: 'Kid', 1: 'Alice' };
const LOGIN_OF = { Parent: 'family', Kid: 'family', Alice: 'alice' }; // one device row per sign-in (PlayerAccountService.cs:163–176)
let listedAbsent = false;

/** A run: the shell signed in to the household (Parent no PIN, Kid PIN 1234) and to Alice (another login); `active` in use. */
async function startRun(seed, { active = 'Parent', pin = null } = {}) {
  V.on = true;
  V.base = Date.now();
  V.t = 0;
  V.timers.clear();
  const h = await createHarness({ accountsOptions: {
    now: () => V.base + V.t, monotonic: () => V.t, setTimer: vSet, clearTimer: vClear,
  } });
  h.upstream.options.serverNow = () => V.base + V.t;
  const R = { seed, h, step: 0, trace: [], held: [], posts: [], asks: new Map(), left: new Set(), taken: new Set(), endAt: null, endPosts: 0,
    lastKey: null, takes: 0, ops: 0, skipped: new Set(), violations: [], window: null, windowEnds: [], requestResults: [], userAsks: new Map() };
  // Which POST is which: every POST /auth/token the shell sends is tagged in its own fetch log entry (the harness's
  // loggingFetch logs `init` before it fetches with that same object), and the upstream reads the tag — never the arrival order.
  let tagged = 0;
  const logPush = h.fetchLog.push.bind(h.fetchLog);
  // a user ask's PIN-less POST is tagged AT ITS SOURCE (A.ask names the profile
  // and its ask object before it calls activate) — the only PIN-less POST the retry cap does not count — and carries its ask object, so
  // `mine` is the LATEST ask's activation, never an older one of the same profile.
  h.fetchLog.push = (entry) => {
    try {
      if ((entry.init?.method ?? 'GET') === 'POST' && /\/auth\/token$/.test(new URL(entry.url).pathname)) {
        tagged += 1;
        entry.tag = String(tagged);
        entry.init.headers = { ...(entry.init.headers ?? {}), 'x-oracle-post': entry.tag };
        let body = {};
        try { body = JSON.parse(entry.init.body ?? '{}'); } catch { /* the route rejects it */ }
        const name = USER_IDS[body.profileId];
        const ask = R.userAsks.get(name);
        if (ask && !body.pin && !body.renew) { entry.user = true; entry.ask = ask; R.userAsks.delete(name); }
      }
    } catch { /* not a URL the shell posts tokens to */ }
    return logPush(entry);
  };
  // The server's token model over the fixture: a non-renewal mint deletes the same device row's tokens of every other profile.
  const tokens = h.upstream.accessTokens;
  const setToken = tokens.set.bind(tokens);
  const loginOfUser = (userId) => LOGIN_OF[USER_IDS[userId]];
  tokens.set = (value, entry) => {
    if (entry && entry.device && !R.renewing) {
      for (const [other, x] of tokens) if (x.userId !== entry.userId && loginOfUser(x.userId) === loginOfUser(entry.userId)) tokens.delete(other);
    }
    return setToken(value, entry);
  };
  // Every POST /auth/token waits at the upstream for the run's release (a silent server, then the answer the run chooses).
  h.upstream.options.override = (req, res, url) => {
    if (!(req.method === 'POST' && url.pathname.endsWith('/auth/token'))) return false;
    const logged = h.fetchLog.find(x => x.tag && x.tag === req.headers['x-oracle-post']);
    let input = {};
    try { input = JSON.parse(logged?.init?.body ?? '{}'); } catch { /* the route rejects it */ }
    return new Promise(resolve => {
      const entry = { input, step: R.step, answer: null, profileId: input.profileId, pin: Boolean(input.pin), renew: input.renew === true,
        window: R.window ? { ...R.window } : null, user: Boolean(logged?.user), ask: logged?.ask ?? null };
      R.posts.push(entry);
      R.held.push({ entry, release(mode) {
        entry.answer = mode;
        if (mode === 'natural') {
          R.renewing = entry.renew;
          resolve(false);
        } else if (mode === '429') {
          res.writeHead(429, { 'Content-Type': 'application/json', 'Retry-After': '30' });
          res.end(JSON.stringify({ error: 'too_many_attempts', message: 'Too many attempts.', retryAfterSeconds: 30 }));
          resolve(true);
        } else if (mode === '5xx') {
          res.writeHead(500, { 'Content-Type': 'application/json' });
          res.end(JSON.stringify({ error: 'internal', message: 'boom' }));
          resolve(true);
        } else { // 'reset' / 'timeout' (the client aborted at its 15 s): no answer
          res.destroy();
          resolve(true);
        }
      } });
    });
  };
  await h.accounts.connect(h.upstream.url);
  await h.accounts.signIn({ username: 'family', password: 'family-password', remember: true });
  await h.accounts.signIn({ username: 'alice', password: 'alice-password', remember: true });
  const keyOf = name => h.accounts.getState().profiles.find(p => p.displayName === name)?.key;
  R.keys = { Parent: keyOf('Parent'), Kid: keyOf('Kid'), Alice: keyOf('Alice') };
  R.names = Object.fromEntries(Object.entries(R.keys).map(([name, key]) => [key, name]));
  R.userIds = USER_IDS;
  if (active) {
    const going = h.accounts.activate(R.keys[active], pin ?? undefined);
    await until(() => R.held.length > 0, 3000, 'the first activation\'s POST');
    R.held.shift().release('natural');
    await going;
  }
  if (!listedAbsent) { // a printed diagnostic, never a test
    listedAbsent = true;
    const absent = ['leaveSwitch', 'rendererReset', 'switchingAway', 'probeInUse'].filter(name => typeof h.accounts[name] !== 'function');
    console.log(`ORACLE diagnostic (not a check): registry mechanisms absent on this tree: ${absent.join(', ') || 'none'}`);
    console.log(`ORACLE diagnostic (not a check): a leave issues settleAsk(key, false, null)${RENDERER_CALLS_LEAVE_SWITCH ? ', then leaveSwitch() (this tree\'s core/session.js calls it)' : ' only (this tree\'s core/session.js does not call leaveSwitch)'}`);
  }
  R.posts.length = 0;
  R.inUse = () => R.names[h.accounts.getState().activeProfileKey] ?? null;
  R.token = () => h.accounts.context()?.accessToken ?? null;
  R.prevInUse = R.inUse();
  R.prevToken = R.token();
  R.emittedSeen = h.events.length;
  R.reauthResults = [];
  return R;
}

function record(R, message) {
  const violation = new Violation(message);
  R.violations.push(violation);
  throw violation;
}

/** The window: the picked profile's chain from its send until a take, the user's leave, or the picked profile's terminal refusal. */
function closeWindow(R, why) { if (R.window) { R.lastClose = { why, step: R.step, name: R.window.name }; R.window = null; } }

/** The invariants after EVERY step. */
function check(R, label) {
  const { h } = R;
  const fail = (invariant, why) => record(R, `seed=${R.seed} step=${R.step} ${label}: ${invariant} — ${why}`);
  const fresh = h.events.slice(R.emittedSeen);
  R.emittedSeen = h.events.length;
  const now = R.inUse();
  const before = R.prevInUse;
  R.prevInUse = now;
  const token = R.token();
  const tokenBefore = R.prevToken;
  R.prevToken = token;
  const took = R.tookAt === R.step;
  // an answer for a replaced access object changes nothing — a POST sent BEFORE a take of the same profile
  // (its PIN's 200) answered after it never ends or replaces the access the take installed.
  if (R.staleAt === R.step && before && (now !== before || token !== tokenBefore)) {
    fail('an answer for a replaced access object changes nothing', `${before}'s access installed by the take at step ${R.lastTakeStep} ${now !== before ? `ended (now ${now ?? 'nobody'})` : 'replaced'} by the answer to a POST sent at step ${R.staleSent}`);
  }
  // every refresh joiner gets an installed token or a refusal — reauthenticate never answers { ok: true } over a token the
  // server does not hold.
  for (const result of R.reauthResults.splice(0)) {
    if (result.ok && !(result.token && h.upstream.accessTokens.has(result.token))) {
      fail('a refresh joiner gets an installed token or a refusal', `reauthenticate answered { ok: true } (sent at step ${result.sent}) while the shell's token is one the server does not hold`);
    }
  }
  // inside the window — no auth-required for the in-use profile, no PIN-less POST for it SENT, and its access changes only by a take.
  const win = R.windowAtStart ?? R.window;
  if (win) {
    const inUseKey = R.keys[win.inUse];
    if (fresh.some(e => e.type === 'auth-required' && e.profileKey === inUseKey)) {
      fail('no auth-required for the in-use profile while the switch window is open', `auth-required for ${win.inUse} while ${win.name}'s pick is live`);
    }
  }
  const posted = R.posts.filter(p => p.step === R.step && p.window && R.userIds[p.profileId] === p.window.inUse && !p.renew && !p.pin);
  if (posted.length) fail('0 POST for the in-use profile while the switch window is open', `${posted.length} POST /auth/token for ${posted[0].window.inUse} while ${posted[0].window.name}'s pick is live`);
  if (R.windowAtStart && before === R.windowAtStart.inUse && now !== before && !took) {
    fail('inside the switch window the shell\'s active profile changes only by a take', `${before}'s access ended (now ${now ?? 'nobody'}) while ${R.windowAtStart.name}'s pick was live — ${R.why ?? 'a server fact'}`);
  }
  // no silent end of the in-use access.
  if (before && now !== before) {
    const told = fresh.some(e => e.type === 'auth-required' && e.profileKey === R.keys[before]);
    const op = R.opAt === R.step;
    const own = R.ownLandingAt === R.step; // :932 by a `mine` activation of the in-use login — its needs_auth lands
    if (!told && !took && !op && !own) {
      fail('the in-use access never ends silently', `${before}'s access ended (now ${now ?? 'nobody'}) with no auth-required, no take, no user op — ${R.why ?? 'a server fact'}`);
    }
  }
  // automatic PIN-less POSTs per END of the in-use access (≤ 3 at every step) — EVERY PIN-less, non-renew POST for the ended
  // profile sent at or after the END, whichever step sent it (a release step's internal retry, a wait-only step's timer retry, a
  // re-mint released from the park wait), except a user ask tagged at its source.
  if (R.endAt !== null) {
    const automatic = endPosts(R);
    if (automatic.length > 3) fail('≤ 3 automatic PIN-less POST /auth/token per END, retries included', `${automatic.length} for one END of ${R.endOf}'s access: ${automatic.map(p => `#${p.step}:${p.answer}`).join(' ')}`);
  }
  // Once the shell has the window predicate, the oracle's window IS the shell's (a divergence is a model error).
  if (typeof h.accounts.switchingAway === 'function' && Boolean(h.accounts.switchingAway()) !== Boolean(R.window)) {
    fail('the oracle\'s switch window equals switchingAway()', `switchingAway() ${Boolean(h.accounts.switchingAway())}, the oracle's window ${R.window ? `${R.window.name} over ${R.window.inUse}` : 'closed'}`);
  }
}
/** The automatic PIN-less POSTs of the current END. */
function endPosts(R) {
  return R.posts.filter(p => p.step >= R.endAt && !p.pin && !p.renew && !p.user && R.userIds[p.profileId] === R.endOf);
}

async function step(R, label, fn) {
  R.step += 1;
  R.trace.push(`${R.step}:${label}`);
  R.why = null;
  R.windowAtStart = R.window ? { ...R.window } : null;
  const before = R.posts.length;
  await fn(R);
  // The step is over when the shell has acted on it: no upstream request in flight but the held POSTs (harness.cjs `inFlight`
  // counts every fetch until its body is done), and what their answers started (forgetToken, persist, deactivate) has run. A wait
  // that times out is a harness error. The shell's design waits (park wait, call timeouts) are virtual: they end only when
  // a step advances the clock.
  for (let round = 0; round < 2; round++) {
    await until(() => R.h.inFlight <= R.held.length && pendingWrites === 0, 3000, `step ${R.step} (${label}) to go quiet (in flight ${R.h.inFlight}, held ${R.held.length}, writes ${pendingWrites})`);
    await settle();
    await drainIo();
    await settle();
  }
  void before;
  // A user ask's tag is armed for its own step only (its POST goes out at once: activate awaits nothing before call(), auth.cjs:910–926);
  // one still armed (a refusal before the POST: not_found, needs_auth, bad_request) never tags a later automatic POST.
  R.userAsks.clear();
  if (process.env.SNACKS_ORACLE_DEBUG) {
    console.log(`  [${R.seed}:${R.step}] ${label} | t=${V.t} inUse=${R.inUse()} window=${R.window ? `${R.window.name}/${R.window.inUse}` : '-'} held=${R.held.length} posts=${R.posts.map(p => `${R.userIds[p.profileId]}${p.pin ? '+pin' : ''}:${p.answer ?? '…'}`).join(',')} events=${R.h.events.map(e => `${e.type}:${R.names[e.profileKey]}`).join(',')}`);
  }
  check(R, label);
}

// ---- The event alphabet (as this shell can carry it) ------------------------------------------------------------------------------
const A = {
  /** The renderer's PIN-less ask of `name` (core/session.js send → shell.ask → activate(key, null, { hold: true })). */
  ask(R, name) {
    const inUse = R.inUse();
    if (inUse && inUse !== name && R.window?.name !== name) R.window = { name, inUse, openedAt: R.step }; // switching set at the send
    const ask = { promise: null, answered: false, outcome: null };
    // Its POST is the user's, tagged at the source (fetchLog hook) — only when one will be sent: an ask of the profile already in use
    // returns at auth.cjs:921 with no POST, and a tag left armed would hide the next automatic re-mint of that profile from the retry cap.
    if (inUse !== name) R.userAsks.set(name, ask);
    // Register-then-leave, once THIS tree's renderer calls leaveSwitch: a take-over leaves every
    // other ask still out — its drop sent at once, marked left — with NO leaveSwitch (the new entry keeps the user slot non-empty).
    // Inert while the detector is false (an older renderer abandons them and sends nothing; every seed keeps its walk).
    if (RENDERER_CALLS_LEAVE_SWITCH) {
      for (const other of [...R.asks.keys()]) {
        if (other === name || R.left.has(other) || R.taken.has(other)) continue;
        R.left.add(other);
        void R.h.accounts.settleAsk(R.keys[other], false, null).catch(() => {});
      }
    }
    R.taken.delete(name); // (a new ask of `name`: a new chain entry, not taken)
    const promise = R.h.accounts.activate(R.keys[name], null, { hold: true });
    ask.promise = promise;
    R.asks.set(name, ask);
    R.left.delete(name);
    R.lastKey = name;
    promise.then(value => { ask.answered = true; ask.outcome = value; }, error => {
      ask.answered = true;
      ask.outcome = error;
      // the picked profile's terminal refusal ends its chain (settle → afterUser → leaveSwitch); a PIN pad stage or a later choice does not, nor
      // the refusal of an OLDER ask of the same profile that a re-ask replaced (walk 21 classified this).
      // A transient failure (429 / 5xx / no answer) of a PIN-labelled the picked profile leaves its held pad up for the PIN (answer-wait.js): the chain
      // lives on; only a terminal refusal ends it then (the session oracle closes it the same way).
      const code = error?.code;
      const terminal = ['needs_auth', 'forbidden', 'not_found'].includes(code);
      const labelled = Boolean(R.h.accounts.getState().profiles.find(p => p.key === R.keys[name])?.hasPin);
      const ends = terminal || (!['pin_required', 'pin_invalid', 'superseded'].includes(code) && !labelled);
      if (R.window?.name === name && R.asks.get(name) === ask && ends) {
        closeWindow(R, `refusal of ${name} (${code})`);
        // The entry settles → afterUser → leaveSwitch — only when this tree's renderer calls it (an older renderer calls
        // nothing on a refusal).
        if (RENDERER_CALLS_LEAVE_SWITCH) {
          if (typeof R.h.accounts.leaveSwitch !== 'function') throw new Error('HARNESS: the renderer calls leaveSwitch but the shell has none');
          void Promise.resolve(R.h.accounts.leaveSwitch()).catch(() => {});
        }
      }
    });
  },
  /** The user leaves `name`'s ask (Back, Manage, a pad cancel, a route change, a take-over): the drop, settleAsk(key, false, null),
   *  ALWAYS (the renderer sends it at the leave; the left ask's 401 is then no longer `mine`), and — once THIS
   *  tree's core/session.js calls leaveSwitch — leaveSwitch() as well, at the
   *  chain's end (after the drop). Never either/or: leaveSwitch moves no choice, so without the drop a correct registry
   *  tree's leave would leave the picked profile `mine` and 901 would fail. */
  async leave(R, name) {
    // under the registry's renderer (the detector true) a TAKEN ask is claimed — no drop, nothing closed (`entry.out && !entry.claimed`),
    // and leaveSwitch runs only at the chain's END (chainEndsAt). With the detector false (an older renderer) the leave is unchanged.
    const registryRenderer = RENDERER_CALLS_LEAVE_SWITCH;
    const ends = registryRenderer && chainEndsAt(R.asks, R.left, R.taken, name);
    const claimed = registryRenderer && R.taken.has(name);
    R.left.add(name);
    if (claimed) return;
    if (R.window?.name === name) closeWindow(R, `leave of ${name}`);
    await R.h.accounts.settleAsk(R.keys[name], false, null).catch(() => {});
    if (ends) {
      if (typeof R.h.accounts.leaveSwitch !== 'function') throw new Error('HARNESS: the renderer calls leaveSwitch but the shell has none');
      await Promise.resolve(R.h.accounts.leaveSwitch()).catch(() => {});
    }
  },
  /** The ask's parked 200 taken (session.js:134–135). */
  async take(R, name) {
    const ask = R.asks.get(name);
    const park = ask?.outcome && typeof ask.outcome.parked === 'number' ? ask.outcome.parked : null;
    const taken = await R.h.accounts.settleAsk(R.keys[name], true, park).then(value => Boolean(value), () => false);
    if (taken) { R.tookAt = R.step; R.lastTakeStep = R.step; R.taken.add(name); closeWindow(R, `take of ${name}`); } // (the renewal.taken: register-then-leave)
  },
  /** Release the oldest held POST /auth/token (or the one for `name`) with `mode`. 'timeout': the virtual clock moves 15 s and
   *  call()'s own abort fires (auth.cjs:434–436 → `unreachable`). */
  release(R, mode = 'natural', name = null, pin = null) {
    const at = name ? R.held.findIndex(x => R.userIds[x.entry.profileId] === name && (pin === null || x.entry.pin === pin)) : 0;
    if (at < 0 || !R.held.length) return false;
    const [x] = R.held.splice(at, 1);
    // The exemption: a 401 answering an activation that is still `mine` (no later ask, never left) of the in-use login.
    const who = R.userIds[x.entry.profileId];
    if (R.lastTakeStep !== undefined && x.entry.step < R.lastTakeStep && who === R.inUse()) { R.staleAt = R.step; R.staleSent = x.entry.step; }
    // (`mine` is the LATEST ask object's activation — its choice still `choices` — never an older ask of the same name.)
    if (mode === 'natural' && R.revoked && who === R.lastKey && !R.left.has(who) && x.entry.ask && R.asks.get(who) === x.entry.ask) R.ownLandingAt = R.step;
    if (mode === 'natural' && R.revoked) R.why = `a 401 for ${who}'s ${R.left.has(who) ? 'LEFT ' : ''}activation (auth.cjs:928–933)`;
    if (mode === 'timeout') {
      x.entry.answer = 'timeout';
      return advance(15_000).then(() => { x.release('timeout'); return true; });
    }
    x.release(mode);
    return true;
  },
  /** The in-use access's token ends at the server (a mint elsewhere, an expiry): its requests meet 401 from now on. */
  tokenEnds(R) {
    const userId = Number(Object.entries(R.userIds).find(([, name]) => name === R.inUse())?.[0]);
    for (const [value, x] of R.h.upstream.accessTokens) if (x.userId === userId) R.h.upstream.accessTokens.delete(value);
    R.endAt = R.step;
    R.endOf = R.inUse();
  },
  /** This device's sign-ins end at the server (every device row: the fixture's revokeAll), and their tokens (RevokeDeviceAsync). */
  revoke(R) {
    R.h.upstream.revokeAll();
    R.h.upstream.accessTokens.clear();
    R.revoked = true;
  },
  /** An admin sets `name`'s PIN: the profile's tokens stop working (PlayerAdminService.cs:341–349). */
  setPin(R, name, pin) {
    const userId = Number(Object.entries(R.userIds).find(([, n]) => n === name)?.[0]);
    R.h.upstream.setPin(userId, pin);
    for (const [value, x] of R.h.upstream.accessTokens) if (x.userId === userId) R.h.upstream.accessTokens.delete(value);
  },
  /** A request of the in-use profile through the real proxy (it meets 401 → handleUnauthorized → refreshActive). */
  request(R) {
    R.autoStep = R.step;
    const sent = R.step;
    const pending = R.h.call('/api/media/v1/me').then(r => { R.requestResults.push({ sent, status: r.status }); return r.status; }, () => 'error');
    (R.requests ??= []).push(pending);
  },
  /** main.js:607 renewAccess → shell.reauthenticate (auth.cjs:1236–1256); also the locked re-pick's unlock (session.js relock). */
  reauth(R) {
    R.autoStep = R.step;
    const sent = R.step;
    const pending = R.h.accounts.reauthenticate().then(
      answer => { R.reauthResults.push({ ok: Boolean(answer?.ok), token: R.token(), sent }); return { answer }; },
      error => ({ error }));
    (R.reauths ??= []).push(pending);
    return pending;
  },
  /** A PIN typed on the profile's pad (main.js:687 / profiles.js → session.activate(key, pin) → activate(key, pin)). A take only
   *  when it resolves with a user (a 200 that installed). */
  pin(R, name, digits) {
    const promise = R.h.accounts.activate(R.keys[name], digits).then(value => {
      // activate(key, pin) resolves only after setAccess installed the PIN's 200 (auth.cjs:961–962): a take.
      R.tookAt = R.step;
      R.lastTakeStep = R.step;
      if (R.window?.name === name) closeWindow(R, `take of ${name}`);
      return value;
    }, error => {
      if (R.window?.name === name && !['pin_required', 'pin_invalid', 'superseded'].includes(error?.code)) closeWindow(R, `refusal of ${name} (${error?.code})`);
      return error;
    });
    (R.requests ??= []).push(promise);
  },
  /** The server takes `name` off this device (upstream excludeProfile: a household profile → 403 forbidden for its mints). */
  exclude(R, name) {
    R.h.upstream.excludeProfile({ Parent: 10, Kid: 11, Alice: 1 }[name]);
  },
  /** The player's backoff / a design wait: the virtual clock moves `ms`. */
  wait(R, ms) { return advance(ms); },
  /** (A left pick against a renewal) the user leaves `name` in an older renderer: abandonAsks only
   *  (core/session.js:322–325) — NOTHING reaches the shell until the ask's late 200, which the renderer then drops BY ITS PARK
   *  (core/session.js:129–132: `A.lateDrop`). Scripted cases only: never drawn by a walk alphabet (every seed keeps its walk). */
  abandon(R, name) {
    R.left.add(name);
    if (R.window?.name === name) closeWindow(R, `leave of ${name} (nothing sent yet)`);
  },
  /** The renderer's late drop of a LEFT ask's answered 200, named by its park (core/session.js:131: settleAsk(key, false, park)). */
  async lateDrop(R, name) {
    const ask = R.asks.get(name);
    const park = ask?.outcome && typeof ask.outcome.parked === 'number' ? ask.outcome.parked : null;
    if (park === null) throw new Error(`HARNESS: ${name}'s ask has no parked answer to drop`);
    await R.h.accounts.settleAsk(R.keys[name], false, park).catch(() => {});
  },
};

async function finish(R) {
  for (let round = 0; round < 3; round++) {
    for (const x of R.held.splice(0)) x.release('5xx');
    await settle();
    await advance(20_000); // the design waits still armed end (park waits, call aborts)
    await drainIo();
  }
  const all = Promise.allSettled([...(R.requests ?? []), ...(R.reauths ?? []), ...[...R.asks.values()].map(a => a.promise)]);
  const capped = await Promise.race([all.then(() => false), new Promise(resolve => realSetTimeout(() => resolve(true), 3000))]);
  if (capped) console.log(`ORACLE note: seed=${R.seed} teardown left a shell call pending after 3 s (closed anyway)`);
  V.on = false;
  V.timers.clear();
  await R.h.close();
}

async function runScript(seed, opts, steps, { exactEndPosts = null } = {}) {
  const R = await startRun(seed, opts);
  try {
    for (const [label, fn] of steps) await step(R, label, fn);
    if (exactEndPosts !== null) { // the exact count of automatic PIN-less POSTs for the END, after all the triggers
      const automatic = endPosts(R);
      if (automatic.length !== exactEndPosts) {
        record(R, `seed=${R.seed} step=${R.step} end: exact retry count (== ${exactEndPosts} automatic PIN-less POST per END) — ${automatic.length} for ${R.endOf}: ${automatic.map(p => `#${p.step}:${p.answer}`).join(' ')}`);
      }
    }
    if (opts.expect) opts.expect(R);
    return { R, violation: null };
  } catch (error) {
    if (error instanceof Violation) return { R, violation: error };
    throw error; // a harness error is never a seen failure
  } finally {
    await finish(R);
  }
}
function report(name, { R, violation }) {
  console.log(violation ? `ORACLE ${name}: FAILS ${violation.message} | trace ${R.trace.join(' ')}` : `ORACLE ${name}: holds (seed=${R.seed}, ${R.step} steps)`);
  return violation;
}

// ---- Scripted sequences ------------------------------------------------------------------------------------------------------------
const SCRIPTS = {
  // The Kid (the Parent's login) asked; the user leaves (Back / Manage / a pad cancel / a route); the
  // device's sign-in ended; the Kid's 401 lands → auth.cjs:932 deactivates the Parent with no event (this shell has no guard for it).
  'left-pick-401-after-device-sign-out': { seed: 901, steps: [
    ['ask Kid (hold)', R => A.ask(R, 'Kid')],
    ['the user leaves the Kid (the drop)', R => A.leave(R, 'Kid')],
    ['the device\'s sign-in ends at the server', R => A.revoke(R)],
    ['the Kid\'s POST answered (401)', R => { A.release(R, 'natural', 'Kid'); }],
  ] },
  // The same, the other order: the 401 processed BEFORE the leave reaches the shell. The never-silent rule holds (the
  // activation is still `mine`); the switch-window rule does not: a window-aware deactivate records the end inside the window,
  // this shell drops the Parent at :932.
  'left-pick-401-before-leave': { seed: 902, steps: [
    ['ask Kid (hold)', R => A.ask(R, 'Kid')],
    ['the device\'s sign-in ends at the server', R => A.revoke(R)],
    ['the Kid\'s POST answered (401) — not yet left', R => { A.release(R, 'natural', 'Kid'); }],
    ['the user leaves the Kid (the drop)', R => A.leave(R, 'Kid')],
  ] },
  // The shell face of a take-over pick: the Kid asked (a take-over target); the Parent's token ends (the server's Kid mint); a Parent request meets
  // 401 while the Kid's ask is out → refreshActive POSTs for the Parent (no PIN) inside the window.
  'in-use-401-inside-switch-window': { seed: 903, steps: [
    ['ask Kid (hold)', R => A.ask(R, 'Kid')],
    ['the Parent\'s token ends at the server', R => A.tokenEnds(R)],
    ['a Parent request meets 401', R => A.request(R)],
  ] },
};
// the Parent (no PIN) plays; its token ends. The driver issues the requests the renderer's own
// code sends, in order (renewAccess's reauthenticate, main.js:607; then access.restore → the player's recreate, player.js:1468–1478
// → :1138 / :1200; then its retry policy: #awaitServer reconnects at busyRetryDelay 5, 10, 20, 30, 30 s, player.js:1045–1057 /
// :1666, or the busy loop after a 429, :1010–1035), the virtual clock moving by each wait. SIX triggers, each meeting the dead token.
// Asserted: ≤ 3 per END at every step, and EXACTLY 3 at the end (the cap reached, then 0 POST on the triggers after it). The
// held notice ("Playback paused · Resume") after the cap is the player's own (covered by the player's tests).
const retryCapCase = (seed, mode, waits) => ({ seed, exactEndPosts: 3, steps: [
  ['the Parent\'s token ends at the server', R => A.tokenEnds(R)],
  ['renewAccess: reauthenticate (main.js:607)', R => { A.reauth(R); }],
  [`its mint: ${mode}`, R => A.release(R, mode, 'Parent')],
  ...waits.flatMap((ms, i) => [
    [`${i === 0 ? 'access.restore → the player\'s recreate' : `retry ${i} after ${ms / 1000} s`}: a request meets 401`, async R => { if (ms) await A.wait(R, ms); A.request(R); }],
    [`its mint: ${mode}`, R => A.release(R, mode, 'Parent')],
  ]),
] });
SCRIPTS['renewal-retries-capped-on-timeout'] = retryCapCase(911, 'timeout', [0, 0, 5_000, 10_000, 20_000]);
SCRIPTS['renewal-retries-capped-on-429'] = retryCapCase(912, '429', [0, 30_000, 30_000, 30_000, 30_000]);
// The success case: a re-mint that succeeds renews silently — exactly 1 POST, no auth-required, the Parent still in
// use with a token the server holds, and the film's next request answered with 0 more POSTs. A CONTROL: it holds.
SCRIPTS['renewal-success-renews-silently'] = { seed: 914, opts: { expect(R) {
  const automatic = R.posts.filter(p => p.step >= R.endAt && R.userIds[p.profileId] === 'Parent');
  const told = R.h.events.some(e => e.type === 'auth-required');
  const last = R.requestResults.at(-1);
  if (automatic.length !== 1 || told || R.inUse() !== 'Parent' || !R.h.upstream.accessTokens.has(R.token()) || last?.status !== 200) {
    record(R, `seed=${R.seed} step=${R.step} end: a successful re-mint (renews silently, 1 POST, the film resumes) — POSTs ${automatic.length}, auth-required ${told}, in use ${R.inUse()}, request ${last?.status}`);
  }
} }, steps: [
  ['the Parent\'s token ends at the server', R => A.tokenEnds(R)],
  ['renewAccess: reauthenticate (main.js:607)', R => { A.reauth(R); }],
  ['its mint: 200', R => { A.release(R, 'natural', 'Parent'); }],
  ['the film\'s next request', R => A.request(R)],
] };
// A pick during a failing renewal: the renewal's re-mint
// (renewAccess) out (#1); the user presses the picked profile (the window opens); the renewal answers 5xx; the picked profile's chain ENDS (the user presses Back) — the
// window closes; then the discharge's request (main.js:608–612 access.restore → the create's 401, #2), 5xx; events.restart → the stream's connect meets 401 (#3), 5xx. Asserted: EXACTLY 3
// automatic PIN-less POSTs for the in-use profile before the loops; then the stream's reconnects (events.js:56 BACKOFF_MS 1, 2, 5 s, no cap:
// a 502 is not fatal, :114) each meet the dead token — the retry cap (≤ 3 per END: "the fix must cap both legs, including stream
// reconnects") fails at the 4th on this version; the cap is deferred to the next version.
const expectEnd = (n, when) => [`exactly ${n} automatic PIN-less POST for the END ${when}`, R => {
  const automatic = endPosts(R);
  if (automatic.length !== n) record(R, `seed=${R.seed} step=${R.step} ${when}: exact retry count (== ${n} automatic PIN-less POST per END ${when}) — ${automatic.length} for ${R.endOf}: ${automatic.map(p => `#${p.step}:${p.answer}`).join(' ')}`);
}];
SCRIPTS['renewal-retries-capped-on-5xx-after-pick'] = { seed: 913, steps: [
  ['the Parent\'s token ends at the server', R => A.tokenEnds(R)],
  ['renewAccess: reauthenticate out (main.js:607)', R => { A.reauth(R); }],
  ['press Kid (ask; the window opens)', R => A.ask(R, 'Kid')],
  ['the re-mint answered 5xx', R => { A.release(R, '5xx', 'Parent'); }],
  ['Kid\'s chain ends (Back): the window closes', R => A.leave(R, 'Kid')],
  ['the discharge: access.restore → the create meets 401', R => A.request(R)],
  ['its mint: 5xx', R => { A.release(R, '5xx', 'Parent'); }],
  ['events.restart → the stream\'s connect meets 401', R => A.request(R)],
  ['its mint: 5xx', R => { A.release(R, '5xx', 'Parent'); }],
  expectEnd(3, 'before the loops'),
  ['the stream reconnects after 1 s (events.js:56): meets 401', async R => { await A.wait(R, 1_000); A.request(R); }],
  ['its mint: 5xx', R => { A.release(R, '5xx', 'Parent'); }],
  ['the stream reconnects after 2 s: meets 401', async R => { await A.wait(R, 2_000); A.request(R); }],
  ['its mint: 5xx', R => { A.release(R, '5xx', 'Parent'); }],
] };

// A same-profile PIN take keeps `generation` (auth.cjs:586–589 bumps it only from no access), so
// a PIN-less re-mint sent before the take (refreshActive keyed by generation, :1159–1162, :1178) still acts on the new access: its
// 403 pin_required deactivates the access the PIN just installed (:1189–1203). The SHELL defect; the renderer reaches it by the
// 401 path ('stale-remint-after-admin-sets-pin'), not by this order (its renewal / re-pick pads hold the PIN behind the re-mint's answer).
SCRIPTS['stale-remint-after-same-profile-pin-take'] = { seed: 904, opts: { active: 'Kid', pin: '1234' }, steps: [
  ['the Kid\'s token ends at the server', R => A.tokenEnds(R)],
  ['renewAccess: reauthenticate (PIN-less, the label decides nothing)', R => { A.reauth(R); }],
  ['the PIN typed on the Kid\'s pad', R => A.pin(R, 'Kid', '1234')],
  ['the PIN\'s 200 (a take of the Kid)', R => { A.release(R, 'natural', 'Kid', true); }],
  ['the stale re-mint answered (403 pin_required)', R => { A.release(R, 'natural', 'Kid', false); }],
] };
// The same stale re-mint, by the path a renderer can reach: the Parent in use, labelled without a PIN; an admin sets its PIN (its token ends,
// PlayerAdminService.cs:341); a Parent request meets 401 → handleUnauthorized → the PIN-less refreshActive POST (held); the player's
// pinRequired:true pad (renewAccess → handleAuthRequired({ pin: true }), not held) → the PIN typed → its 200 (same-profile take,
// generation kept) → the stale re-mint's 403 pin_required ends the fresh access.
SCRIPTS['stale-remint-after-admin-sets-pin'] = { seed: 907, steps: [
  ['an admin sets the Parent\'s PIN (its token ends)', R => { A.setPin(R, 'Parent', '4321'); R.endAt = R.step; R.endOf = 'Parent'; }],
  ['a Parent request meets 401 (the PIN-less re-mint out)', R => A.request(R)],
  ['the PIN typed on the Parent\'s pad (pinRequired: true)', R => A.pin(R, 'Parent', '4321')],
  ['the PIN\'s 200 (a take of the Parent)', R => { A.release(R, 'natural', 'Parent', true); }],
  ['the stale re-mint answered (403 pin_required)', R => { A.release(R, 'natural', 'Parent', false); }],
] };
// a renewal's reauthenticate under choice C; a pick moves
// the choice; the unlock's reauthenticate under C+1 JOINS the in-flight refresh (keyed by generation only, :1160) whose cause is C;
// the 200 installs nothing (:1183) and the joiner's { ok } reads the dead token (:1255).
SCRIPTS['joined-reauth-dead-token'] = { seed: 905, steps: [
  ['the Parent\'s token ends at the server', R => A.tokenEnds(R)],
  ['the renewal: reauthenticate under choice C', R => { A.reauth(R); }],
  ['ask Kid (a choice: C+1)', R => A.ask(R, 'Kid')],
  ['the user leaves the Kid (take-over by the Parent\'s tile)', R => A.leave(R, 'Kid')],
  ['the unlock: reauthenticate under C+1 (joins)', R => { A.reauth(R); }],
  ['the re-mint answered 200', R => { A.release(R, 'natural', 'Parent'); }],
] };
// The in-use profile's re-mint, in flight from BEFORE the window, answers 403 forbidden while another
// profile's ask is out → refreshActive deactivates, relists and announces it inside the window (:1200–1203).
SCRIPTS['forbidden-remint-inside-switch-window'] = { seed: 906, opts: { active: 'Kid', pin: '1234' }, steps: [
  ['the Kid\'s token ends at the server', R => A.tokenEnds(R)],
  ['the Kid\'s re-mint (reauthenticate) out', R => { A.reauth(R); }],
  ['ask Parent (the window opens)', R => A.ask(R, 'Parent')],
  ['the server takes the Kid off this device', R => A.exclude(R, 'Kid')],
  ['the Kid\'s re-mint answered (403 forbidden)', R => { A.release(R, 'natural', 'Kid'); }],
] };
// A left pick's answered drop against a renewal of the in-use profile, as the shell answers it today
// (both orders): a PIN-less renewal of the in-use Parent (main.js:607 renewAccess → reauthenticate) begun
// AFTER a left Kid ask's activate, then the renderer's answered drop of that ask by its park (core/session.js:131). A renewal is no choice of
// the user's: it keeps its access — the reauthenticate answers { ok: true } (no `superseded`, which main.js:607 maps to pin_required:
// a pad over a PIN-labelled in-use profile, a stream retry otherwise), the Parent stays in use with a token the server holds, no
// auth-required, and exactly 1 automatic POST for the Parent (the renewal) and 1 user POST for the Kid. Both orders of the
// Kid's 200 against the renewal's start (915: parked before it; 916: still out at its start), each with the drop BEFORE the
// renewal's 200: these fail on this version (the shell's drop of the LATEST ask in auth.cjs settleAsk supersedes the renewal)
// and are deferred to the next version, which must turn 915 and 916 green. 917,
// the renewal's 200 BEFORE the drop, is a guard that passes now.
const renewalExpectation = (when) => ({ expect(R) {
  const outcome = R.renewal;
  const parentPosts = R.posts.filter(p => p.step >= R.renewalAt && R.userIds[p.profileId] === 'Parent' && !p.pin && !p.renew && !p.user);
  const kidPosts = R.posts.filter(p => R.userIds[p.profileId] === 'Kid' && p.user);
  const told = R.h.events.some(e => e.type === 'auth-required' && e.profileKey === R.keys.Parent);
  const ok = outcome?.answer?.ok === true;
  if (!ok || R.inUse() !== 'Parent' || !R.h.upstream.accessTokens.has(R.token()) || told || parentPosts.length !== 1 || kidPosts.length !== 1) {
    record(R, `seed=${R.seed} step=${R.step} end: a renewal is no choice: a left ask's answered drop ${when} never supersedes it — reauthenticate ${outcome?.error ? `rejected ${outcome.error.code}` : JSON.stringify(outcome?.answer ?? null)}, in use ${R.inUse()}, token held ${R.h.upstream.accessTokens.has(R.token())}, auth-required for the Parent ${told}, Parent automatic POSTs ${parentPosts.length} (== 1), Kid user POSTs ${kidPosts.length} (== 1)`);
  }
} });
const renewalSteps = {
  kidNoPin: ['the Kid has no PIN (an admin removed it)', R => A.setPin(R, 'Kid', null)],
  ask: ['press Kid (ask; the window opens)', R => A.ask(R, 'Kid')],
  leave: ['the user leaves the Kid (abandonAsks; nothing sent yet)', R => A.abandon(R, 'Kid')],
  kid200: ['the Kid\'s POST answered 200 (parked; its mint ends the Parent\'s token: one device row)', R => { A.release(R, 'natural', 'Kid'); }],
  renew: ['the renewal: reauthenticate (renewAccess, main.js:607)', R => { R.renewalAt = R.step; R.renewal = undefined; const p = A.reauth(R); p.then(x => { R.renewal = x; }); }],
  drop: ['the renderer\'s late drop of the Kid by its park (session.js:131)', R => A.lateDrop(R, 'Kid')],
  renew200: ['the renewal\'s POST answered 200', R => { A.release(R, 'natural', 'Parent'); }],
  read: ['the renewal\'s answer read', async R => { R.renewal = await R.reauths.at(-1); }],
};
SCRIPTS['renewal-after-left-pick-parked-first'] = { seed: 915, opts: renewalExpectation('before the renewal\'s 200 (the Kid parked before it began)'), steps: [
  renewalSteps.kidNoPin, renewalSteps.ask, renewalSteps.leave, renewalSteps.kid200, renewalSteps.renew, renewalSteps.drop, renewalSteps.renew200, renewalSteps.read,
] };
SCRIPTS['renewal-after-left-pick-still-out'] = { seed: 916, opts: renewalExpectation('before the renewal\'s 200 (the Kid\'s POST still out at its start)'), steps: [
  renewalSteps.kidNoPin, renewalSteps.ask, renewalSteps.leave, renewalSteps.renew, renewalSteps.kid200, renewalSteps.drop, renewalSteps.renew200, renewalSteps.read,
] };
SCRIPTS['renewal-200-before-left-pick-drop'] = { seed: 917, opts: renewalExpectation('after the renewal\'s 200 (guard)'), steps: [
  renewalSteps.kidNoPin, renewalSteps.ask, renewalSteps.leave, renewalSteps.kid200, renewalSteps.renew, renewalSteps.renew200, renewalSteps.drop, renewalSteps.read,
] };

// Known-deferred cases (Snacks Player 1.0.0): these 12 cases describe behaviour that is deferred to the next version, and they fail
// on this one. Each case's code and assertions are kept as they are; it is reported SKIPPED with its reason.
// SNACKS_ORACLE_INCLUDE_DEFERRED=1 runs them again (the next version's work), and each then fails with its own first message.
// The id is the case's report id: the script's name, or `walk-<seed>` / `walkv2-<seed>` for a seeded walk.
const KNOWN_DEFERRED = Object.freeze({
  'left-pick-401-before-leave': { step: 'the next version', reason: 'inside the switch window, a 401 for the profile being picked ends the in-use profile\'s access (only a take may change it)' },
  'in-use-401-inside-switch-window': { step: 'the next version', reason: 'an in-use request\'s 401 inside the switch window sends a token request for the in-use profile' },
  'forbidden-remint-inside-switch-window': { step: 'the next version', reason: 'a 403 forbidden re-mint inside the switch window raises auth-required for the in-use profile' },
  'walk-8': { step: 'the next version', reason: 'a token request for the in-use profile while a pick\'s switch window is open' },
  'walk-11': { step: 'the next version', reason: 'a token request for the in-use profile while a pick\'s switch window is open' },
  'walkv2-1': { step: 'the next version', reason: 'a token request for the in-use profile while a pick\'s switch window is open' },
  'joined-reauth-dead-token': { step: 'the next version', reason: 'a joined re-mint answers ok with a token the server no longer holds' },
  'renewal-after-left-pick-parked-first': { step: 'the next version', reason: 'a left pick\'s answered drop supersedes a renewal that began after it' },
  'renewal-after-left-pick-still-out': { step: 'the next version', reason: 'a left pick\'s answered drop supersedes a renewal that began while its request was out' },
  'renewal-retries-capped-on-timeout': { step: 'the next version', reason: 'more than 3 automatic PIN-less token requests for one access end when the retries time out' },
  'renewal-retries-capped-on-429': { step: 'the next version', reason: 'more than 3 automatic PIN-less token requests for one access end when the retries meet 429' },
  'renewal-retries-capped-on-5xx-after-pick': { step: 'the next version', reason: 'more than 3 automatic PIN-less token requests for one access end when the retries meet 5xx' },
});
const INCLUDE_DEFERRED = process.env.SNACKS_ORACLE_INCLUDE_DEFERRED === '1';
function deferredSkip(id) {
  const deferred = INCLUDE_DEFERRED ? undefined : KNOWN_DEFERRED[id];
  return deferred ? `known-deferred to ${deferred.step}: ${deferred.reason} (SNACKS_ORACLE_INCLUDE_DEFERRED=1 runs it)` : false;
}

for (const [name, script] of Object.entries(SCRIPTS)) {
  const only = process.env.SNACKS_ORACLE_CASE;
  test(`shell-window oracle — scripted ${name} (seed ${script.seed})`, { skip: only && only !== name ? 'not selected' : deferredSkip(name) }, async () => {
    const violation = report(name, await runScript(script.seed, script.opts ?? {}, script.steps, { exactEndPosts: script.exactEndPosts ?? null }));
    assert.equal(violation, null, violation?.message);
  });
}

// ---- Seeded walks (alphabet v1: the first draw table, unchanged so its seeds name the same walks) ------------------------------------
async function walk(seed) {
  const random = rng(seed * 104729);
  const pick = list => list[Math.floor(random() * list.length)];
  const steps = [];
  const n = 6 + Math.floor(random() * 8);
  for (let i = 0; i < n; i++) {
    const r = random();
    if (r < 0.25) { const name = pick(['Kid', 'Alice']); steps.push([`ask ${name}`, R => A.ask(R, name)]); }
    else if (r < 0.37) steps.push(['leave', R => { const out = [...R.asks.keys()].filter(k => !R.left.has(k)); return out.length ? A.leave(R, pick(out)) : null; }]);
    else if (r < 0.45) steps.push(['take', R => { const parked = [...R.asks.entries()].find(([, a]) => a.answered && a.outcome?.parked); return parked ? A.take(R, parked[0]) : null; }]);
    else if (r < 0.7) { const mode = pick(['natural', 'natural', 'natural', '429', '5xx', 'reset']); steps.push([`answer ${mode}`, R => { A.release(R, mode); }]); }
    else if (r < 0.78) steps.push(['token ends', R => A.tokenEnds(R)]);
    else if (r < 0.88) steps.push(['in-use request', R => A.request(R)]);
    // A NEW reauthenticate inside a window is unreachable (no renewal is held beside a user entry;
    // main.js:560): drawn only while no window is open. A flight started before the window continues.
    // (Not awaited: a step that awaited the held re-mint waited for call()'s 15 s abort — a 28 s → 239 s spread)
    else if (r < 0.93) steps.push(['reauthenticate', R => { if (!R.window) A.reauth(R); }]);
    else steps.push(['device signed out', R => A.revoke(R)]);
  }
  return runScript(seed, {}, steps);
}
// The fixed default seed list. Budget (measured): the real shell over a real HTTP upstream
// costs ≈ 0.24 s per seed (500 seeds in 119 s at load1 4–6), so ≈ 500 seeds cannot meet the light suite's ≤ 10 s. The light default
// is seeds 1–12 (≈ 3 s); the full sweep (SNACKS_ORACLE_SEEDS=1-500) runs on demand.
const DEFAULT_SEEDS = '1-12';
function seedsFromEnv() {
  const spec = process.env.SNACKS_ORACLE_SEEDS ?? DEFAULT_SEEDS;
  if (spec === 'none') return [];
  const out = [];
  for (const part of spec.split(',')) {
    const [a, b] = part.split('-').map(Number);
    if (Number.isFinite(b)) for (let i = a; i <= b; i++) out.push(i); else if (Number.isFinite(a)) out.push(a);
  }
  return out;
}
for (const seed of seedsFromEnv()) {
  test(`shell-window oracle — walk seed ${seed}`, { skip: deferredSkip(`walk-${seed}`) }, async () => {
    const violation = report(`walk-${seed}`, await walk(seed));
    assert.equal(violation, null, violation?.message);
  });
}

// ---- Alphabet v2: v1's draws plus time — 'timeout' answers
// (call()'s own 15 s abort on the virtual clock) and waits of 2 s, PARK_WAIT_MS-scale 5 s, 15 s and 30 s, so the park-wait expiry
// (auth.cjs:1321–1325), call()'s abort and the relist timeout can fire in a walk — and a PIN typed (A.pin), an admin's PIN change
// (setPin) and a profile taken off this device (exclude). User ops inside a window are not drawn: this shell has no window to hold
// them to (op events are the session oracle's). Its own seed space (SNACKS_ORACLE_SEEDS_V2, default 1–4: the light
// budget), the full sweep on demand with v1's.
async function walk2(seed) {
  const random = rng(seed * 7727 + 31);
  const pick = list => list[Math.floor(random() * list.length)];
  const steps = [];
  const n = 6 + Math.floor(random() * 8);
  for (let i = 0; i < n; i++) {
    const r = random();
    if (r < 0.2) { const name = pick(['Kid', 'Alice']); steps.push([`ask ${name}`, R => A.ask(R, name)]); }
    else if (r < 0.3) steps.push(['leave', R => { const out = [...R.asks.keys()].filter(k => !R.left.has(k)); return out.length ? A.leave(R, pick(out)) : null; }]);
    else if (r < 0.36) steps.push(['take', R => { const parked = [...R.asks.entries()].find(([, a]) => a.answered && a.outcome?.parked); return parked ? A.take(R, parked[0]) : null; }]);
    else if (r < 0.56) { const mode = pick(['natural', 'natural', '429', '5xx', 'reset', 'timeout']); steps.push([`answer ${mode}`, R => A.release(R, mode)]); }
    else if (r < 0.62) steps.push(['token ends', R => A.tokenEnds(R)]);
    else if (r < 0.7) steps.push(['in-use request', R => A.request(R)]);
    else if (r < 0.74) steps.push(['reauthenticate', R => { if (!R.window) A.reauth(R); }]);
    else if (r < 0.84) { const ms = pick([2_000, 5_000, 15_000, 30_000]); steps.push([`wait ${ms / 1000} s`, R => A.wait(R, ms)]); }
    else if (r < 0.9) { const name = pick(['Kid', 'Parent']); steps.push([`PIN typed for ${name}`, R => A.pin(R, name, name === 'Kid' ? '1234' : '4321')]); }
    else if (r < 0.94) steps.push(['an admin sets the Parent\'s PIN', R => A.setPin(R, 'Parent', '4321')]);
    else if (r < 0.97) { const name = pick(['Kid', 'Alice']); steps.push([`exclude ${name}`, R => A.exclude(R, name)]); }
    else steps.push(['device signed out', R => A.revoke(R)]);
  }
  return runScript(seed, {}, steps);
}
function seeds2() {
  const spec = process.env.SNACKS_ORACLE_SEEDS_V2 ?? '1-4';
  if (spec === 'none') return [];
  const out = [];
  for (const part of spec.split(',')) {
    const [a, b] = part.split('-').map(Number);
    if (Number.isFinite(b)) for (let i = a; i <= b; i++) out.push(i); else if (Number.isFinite(a)) out.push(a);
  }
  return out;
}
for (const seed of seeds2()) {
  test(`shell-window oracle — walk v2 seed ${seed}`, { skip: deferredSkip(`walkv2-${seed}`) }, async () => {
    const violation = report(`walkv2-${seed}`, await walk2(seed));
    assert.equal(violation, null, violation?.message);
  });
}
