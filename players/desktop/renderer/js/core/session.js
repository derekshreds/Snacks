// Session state machine on top of the shell (connect → sign in → choose profile → app). DOM-free.
//
// phase:
//   'booting'   before the first shell.getState()
//   'connect'   no server yet (or the user is changing servers) — views/connect.js
//   'signin'    server known, nobody signed in on this device — views/connect.js (sign-in step)
//   'profiles'  "Who's watching?" — views/profiles.js (also while the active profile is locked)
//   'app'       a profile is active — the library UI
// The renderer never sees tokens: every transition is a shell call.
//
// locked: the active profile whose access the server ended and whose PIN pad was cancelled. The shell
// still holds its dead token (no request has met a 401 yet), so the app stays
// closed: the picker asks for the PIN, and only an activate() with it opens the app again.

import { observable } from './emitter.js';
import { shell } from './shell.js';
import { ASK_WAIT_MS, within, outcomeOf } from './answer-wait.js';

const initial = {
  phase: 'booting',
  server: null,
  profiles: [],
  activeProfileKey: null,
  platform: null,
  appVersion: null,
  /** Set when connect/sign-in should open a specific step (e.g. 'signin' after "Add profile"). */
  intent: null,
  /** Result of the last successful shell.connect() (the Connect view's "no accounts yet" step reads it). */
  connectInfo: null,
  /** Profile key of the active profile while it is locked (see above), else null. */
  locked: null,
  /** Why sign-in is shown: 'expired' — this device's sign-in just ended (a POST /auth/token answered 401) — the sign-in
   *  screen says so with the app's device-end word (views/connect.js). */
  signInReason: null,
  /** A commit made BEHIND the user: a lock or a refresh after a cancelled in-use pad. main.js's onPhase
   *  then leaves an open form (/connect: Add profile, Change server) where it is; the picker shows when the user leaves it. */
  behind: false,
};

/** Server address entry: adds http:// when missing and validates like the shell does. Returns { url } or { error }. */
export function normalizeServerUrl(input) {
  let value = String(input ?? '').trim();
  if (!value) return { error: 'Enter your Snacks server address.' };
  if (!/^[a-z][a-z0-9+.-]*:\/\//i.test(value)) value = `http://${value}`;
  let url;
  try {
    url = new URL(value);
  } catch {
    return { error: 'That doesn’t look like an address. Try something like http://192.168.1.20:6767.' };
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return { error: 'Use an http:// or https:// address.' };
  if (!url.hostname) return { error: 'The address needs a host name or IP address.' };
  if (url.username || url.password) return { error: 'Leave the user name and password out of the address — you’ll sign in next.' };
  if (url.search || url.hash) return { error: 'Use just the server address, without ? or # parts.' };
  const normalized = `${url.protocol}//${url.host}${url.pathname.replace(/\/+$/, '')}`;
  if (normalized.length > 2048) return { error: 'That address is too long.' };
  return { url: normalized };
}

// What the renderer keeps per profile in the partition's Local Storage: recent searches
// (views/search.js) and the music queue (music/storage.js). It goes when the profile leaves this device: signed out
// (with every household profile that sign-in brought) or removed — and, whatever ended the sign-in (a session-only login
// after a restart, a keychain that lost its token, the server revoking the device), no profile listed as signed out
// (remembered: false) keeps any (commit() enforces it on every shell state; a session-only login's data also
// goes on the quit flush, clearSessionOnly).
export const PROFILE_DATA_KEYS = Object.freeze([
  (key) => `snacks.recentSearches.${key}`,
  (key) => `snacks.music.queue.v1:${key}`,
]);

/** Removes a profile's renderer data (exported for tests). Storage can be missing or throw: never fatal. */
export function clearProfileData(profileKey, storage = globalThis.localStorage) {
  if (!profileKey || !storage) return;
  for (const keyFor of PROFILE_DATA_KEYS) {
    try {
      storage.removeItem(keyFor(profileKey));
    } catch {
      /* storage disabled */
    }
  }
}

/** Pure: which phase a shell state implies (exported for tests). */
export function phaseFor(state, intent = null) {
  if (!state?.server) return 'connect';
  if (intent === 'connect') return 'connect';
  if (intent === 'signin') return 'signin';
  if (state.activeProfileKey && state.locked !== state.activeProfileKey
    && state.profiles?.some((profile) => profile.key === state.activeProfileKey)) return 'app';
  if (!state.profiles?.length) return 'signin';
  return 'profiles';
}

/** How long a profile switch waits for the open video's final save under the profile it leaves. */
export const SWITCH_SAVE_MS = 1000;

function createSession() {
  const state = observable({ ...initial });
  let activating = null; // profile key of an activate() in flight
  // WHICH activation holds `activating`: only that one — or its ask's abandonment — clears it, so a left ask's late answer never
  // clears the mark of a re-pick of the same profile still in flight (cleared by key, an end of the profile in use during that
  // switch would be renewed — main.js speaksForActive / handleRevoked — instead of ignored).
  let activatingRun = null;
  // Work that must finish under the active profile's token before a switch mints another's: the player's final save of its open
  // session. Each: () => Promise | null (null: nothing to save — the switch is not delayed by a tick).
  const beforeSwitch = new Set();
  // The PIN-less asks out (session.ask): profile key → { key, profile, promise, sent, joined, abandoned, claimed }; `sent` marks the
  // ask as sent (its ASK_WAIT_MS wait starts then), `abandoned` / `claimed` as left by the user or claimed by its take.
  const asks = new Map();
  // The registry. `asks` is the USER slot: a new pick leaves every other user entry, so it keeps
  // ONE live entry (kinds 'boot', 'pick'; a claimed pick may stand beside its successor until its take lands). `renewal` is the
  // renewal slot (≤ 1 live entry: 'renew', 'discharge'). `owed`: the in-use profile's need noted while a user entry was live, a LEVEL
  // ({ key, pin: true | null, end: 'device' | 'profile' | null }: an end beats a renew, `device` beats `profile`, a PIN beats none).
  // `chain`: the user chain, from the slot's empty → live transition to its live → empty one: `inUseAtStart` (the committed in-use key
  // then; null when nothing was in use or it was LOCKED, a locked profile is not in use) and the chain's latest key.
  let renewal = null;
  let owed = null;
  let chain = null;
  // The pad of the user entry whose own end is ending the chain, while it is still up (conclude: the Remove pad mid-submit, a pad closed
  // by its own answer): the chain's discharge settles only once it is closed, so its pad never mounts over that one (one pad at a time).
  let chainPad = null;
  // main.js's ports (`configure`, wired once by main.js): renewed (access back: resume, refresh, revalidate), har (the in-use pad),
  // endAccess (the access ended: sign-in or the picker), renew (a discharge's one PIN-less re-mint), restore (nothing owed, or a failed
  // reply with no PIN: the player's own hold released), refresh (the defensive commit when the switch's close finds nothing held).
  // Unwired, an outcome ends its entry.
  const ports = {};
  const quietly = (fn) => { try { fn(); } catch { /* (the leave goes on) */ } };
  const needOf = (key, word) => ({ key, pin: word === 'pin' ? true : null, end: word === 'device' || word === 'profile' ? word : null });
  function mergeNeed(a, b) {
    if (!a || !b) return a ?? b ?? null;
    return { key: a.key ?? b.key, pin: a.pin || b.pin ? true : null, end: a.end === 'device' || b.end === 'device' ? 'device' : a.end ?? b.end ?? null };
  }
  // A shell call's answer to the renderer error code → the chain's end: forbidden → a profile end, needs_auth / unauthorized → a
  // device end, any other failure → failed. pin_required: no end, the pad stage (null). A `superseded` reaches here only for an entry nobody
  // LEFT (`done` skips a left one): its take was refused after its claim — an un-taken end, 'failed' like any other refusal.
  const endOf = (error) => (error?.code === 'forbidden' ? 'profile'
    : error?.code === 'needs_auth' || error?.code === 'unauthorized' ? 'device'
      : error?.code === 'pin_required' ? null : 'failed');
  function entryFor(kind, key, profile, slot) {
    let markOver = null;
    const over = new Promise((resolve) => { markOver = resolve; });
    return { kind, key, profile, slot, promise: null, over, markOver: () => markOver(), joined: false, abandoned: false, claimed: false, out: null,
      pad: null, held: null, padWanted: false, quietKind: null, closing: null, replied: false, ended: false, renewedOnce: false };
  }
  // An entry that ends by its own outcome (not left): out of its slot, what shows it pending goes.
  function endEntry(entry) {
    entry.ended = true;
    if (renewal === entry) renewal = null;
    entry.markOver();
  }
  // run(entry, fn): the one answer gate of a registry entry's shell call (`send` below is its mint form). Left meanwhile, its
  // answer moves nothing: `superseded`.
  async function run(entry, fn) {
    let answer;
    try {
      answer = await fn();
    } catch (error) {
      throw entry.abandoned ? superseded() : error;
    }
    if (entry.abandoned) throw superseded();
    return answer;
  }
  // The chain's end: at the user slot's live → empty transition, ONCE. 'in': taken (`owed` is
  // moot); null: the pad stage, the chain goes on under its pad; else afterUser(end).
  function chainEnd(end) {
    if (asks.size || !chain) return;
    if (end === 'in') {
      chain = null;
      owed = null;
      return;
    }
    if (end === null) return;
    afterUser(end);
  }
  // afterUser(end): a chain that ends un-taken sends its OWN shell.leaveSwitch() (no joining: each chain end closes its own window).
  // Something in use when the chain began (`inUseAtStart`): a NEW discharge for it in the renewal slot, with `padWanted` (its PIN
  // label or an owed PIN) and `quietKind` ('device': the chain's own 401 ended the in-use profile's login too; 'profile': its own end
  // was this profile's word); the reply, merged with `owed`, settles the discharge once and `owed` is then null. Nothing in use (or
  // LOCKED): no discharge, the reply dropped.
  function afterUser(end) {
    const ended = chain;
    chain = null;
    // (An end latched — main.js's accessEnded, read through configure — makes NO discharge: the close is still sent, its reply
    // dropped; endAccess's landing is the one landing.)
    const key = ports.endLatched?.() ? null : ended?.inUseAtStart ?? null;
    if (!key) owed = null; // (nothing in use, so no discharge reads a need — none outlives the chain, and the reply is dropped)
    if (!key) {
      shell.leaveSwitch().catch(() => {});
      return null;
    }
    // A live renewal entry for the in-use profile already stands: its pad IS that profile's outcome. The chain still sends its OWN
    // leaveSwitch but makes no discharge over it — the renewal entry stays the slot's entry and its pad's owner (a discharge written
    // over the slot would orphan it: padOwner blind, commit's keep-the-key clause resting on nothing); only the reply's END acts on it.
    const standing = renewal && !renewal.abandoned && !renewal.ended && renewal.key === key ? renewal : null;
    if (standing) {
      shell.leaveSwitch().then((reply) => {
        const carried = owed; // (read at the reply, as a discharge's merge: the renewal's pad answers a PIN or a renew)
        owed = null;
        const outcome = dischargeOutcome(carried, reply);
        if (outcome === 'device' || outcome === 'profile') settle(standing, outcome);
      }, () => { owed = null; });
      return standing;
    }
    const profile = state.get().profiles.find((candidate) => candidate.key === key) ?? null;
    const discharge = entryFor('discharge', key, profile, 'renewal');
    discharge.padWanted = Boolean(profile?.hasPin || owed?.pin);
    // (A REMOVE chain that sent no mint — only Remove entries, no POST /auth/token by any of them: its discharge wants no held pad at
    // ASK_WAIT_MS (main.js heldDischargePad) unless a PIN is owed or a mint for the in-use profile is out; `padWanted` is otherwise
    // unchanged. The same holds when the chain's last pad is still closing (`chainPad`: the Remove pad's admit path) — the wait for
    // that close (`after`, below) still comes first, so an owed PIN's pad mounts only once it closed.)
    discharge.noMintRemove = !ended.mixed && !ended.minted;
    // (Quiet is KIND-EXACT and suppresses only a DUPLICATE word. 'profile': the re-pick's own end was this profile's word. 'device':
    // only when the in-use profile shares the chain's login — the chain's own 401 forgot that profile's sign-in with it (the shell then
    // lists it signed out). The renderer sees no logins: the shell's state, read HERE at the chain's end and sent before the
    // discharge's leaveSwitch (so it answers first), says it; until it answers the device end is not quiet (a word too many at worst,
    // never a landing too few). Another login's 401 leaves the in-use profile signed in: its own later end is a second END, with its
    // own word.)
    discharge.quietKind = end === 'profile' && ended.key === key ? 'profile' : null;
    // ("Shares the login" is a FACT, never inferred: a device end is quiet only when the in-use profile and the chain's key are in ONE
    // login group — getState's opaque `loginGroup` (electron/auth.cjs), read from the shell's state the renderer holds, at the chain's
    // end; a missing group is never shared. It replaces two inference reads (the in-use profile listed signed out; the discharge's
    // reply held:false), which ANOTHER login's end met too: a second END lost its word.)
    const groupOf = (candidateKey) => state.get().profiles.find((candidate) => candidate.key === candidateKey)?.loginGroup ?? null;
    if (end === 'device' && groupOf(key) !== null && groupOf(key) === groupOf(ended.key)) discharge.quietKind = 'device';
    // (main.js's `discharge` port mounts the discharge's HELD pad at ASK_WAIT_MS over its FINAL outcome — the leaveSwitch reply, then
    // the PIN-less re-mint if one runs. `final` resolves ONCE with 'in' | 'pin' (the pad follows it: dismissed, or it stays for the
    // PIN); an end needs none — endAccess's leaveAll closes the pad; a LEFT discharge's pad closes with it, its held submit cancelled.)
    let finalize = null;
    discharge.final = new Promise((resolve) => { finalize = resolve; });
    discharge.finalize = (word) => {
      if (!finalize) return;
      discharge.finalOutcome = word;
      finalize(word);
      finalize = null;
    };
    discharge.after = chainPad; // (the chain's last pad still closing — the outcome waits for it: one pad at a time)
    chainPad = null;
    if (discharge.after) {
      // (A PIN or end word FOLDED into the discharge meanwhile waits for that close too — never a pad over the closing pad, nor
      // endAccess's landing under it. Registered first, so at the close the folded need settles before the reply's own settle, which
      // then settles nothing new: the pad, or endAccess, is the outcome.)
      const closed = () => {
        // (The discharge LEFT meanwhile — a new pick took over and left it with owe — takes nothing at the close: `owed` is then the
        // NEW chain's, and settle does nothing for a left discharge, so taking it here would lose that need.)
        if (discharge.abandoned || discharge.ended) return;
        discharge.after = null;
        const need = discharge.afterNeed;
        discharge.afterNeed = null;
        if (!need) return;
        // (The folded need settles MERGED with the chain's own — the reply's need and answer once it is in, else `owed`, taken here —
        // ONCE, never apart: a device end beats a profile end, so a device end lands with one word.)
        if (discharge.replied) {
          settle(discharge, dischargeOutcome(mergeNeed(need, discharge.replyNeed ?? null), discharge.reply ?? null));
          return;
        }
        const carried = owed;
        owed = null;
        settle(discharge, dischargeOutcome(mergeNeed(need, carried), null));
      };
      discharge.after.then(closed, closed);
    }
    renewal = discharge;
    discharge.closing = run(discharge, () => shell.leaveSwitch()).then((reply) => {
      discharge.replied = true;
      // (The in-use profile's access gone — held:false — under the chain's own DEVICE end, whose landing is sign-in: that profile's
      // end, silent or a PROFILE end said and owed, merges UNDER that end (device beats profile), so the discharge says no second word
      // and lands nothing after the sign-in landing. Only that profile's own owed DEVICE end — another login's — speaks.)
      if (reply?.held === false && end === 'device' && owed?.end !== 'device' && discharge.quietKind === null) discharge.quietKind = 'device';
      // (The other way round: a quiet device end is the FACT — the in-use profile is in the chain's login group, whose sign-in the
      // chain's own device end says is gone — so that profile's END is that end even while the shell still holds its dead token (a
      // silent forget: the reply held:true, for its key). The discharge lands it QUIET (the chain's sign-in is the one landing;
      // endAccess latches, so the profile's own later word adds none).)
      if (reply?.held === true && discharge.quietKind === 'device') owed = mergeNeed(owed, needOf(key, 'device'));
      // (The in-use profile's access gone with the chain's own 401 on its login IS its device END, even with no word for it — merged
      // here, so the discharge lands it as one (a quiet endAccess after the chain's sign-in), never the defensive commit of the picker
      // after that landing.)
      if (reply?.held === false && discharge.quietKind === 'device') owed = mergeNeed(owed, needOf(key, 'device'));
      const need = mergeNeed(owed, null);
      owed = null;
      discharge.replyNeed = need; // (read by the `after` close's merge)
      discharge.reply = reply;
      const outcome = dischargeOutcome(need, reply);
      if (discharge.after) discharge.after.then(() => settle(discharge, outcome), () => settle(discharge, outcome));
      else settle(discharge, outcome);
    }, (error) => {
      if (error?.code === 'superseded') return; // left by a press (the new pick carried its need: `owed` stands)
      discharge.replied = true;
      // (The shell's leaveSwitch closes nothing yet — it only reads the access — so its failure says nothing about the in-use
      // profile's token: the owed need decides as at a reply — restore when nothing is owed, never the failed reply's pad for a PIN
      // label. Once the shell keeps a real switch window, that pad belongs here again.)
      const carried = owed;
      owed = null;
      settle(discharge, dischargeOutcome(carried, null));
    });
    ports.discharge?.(discharge); // (main.js: its held pad at ASK_WAIT_MS while the reply is out)
    return discharge;
  }
  // merge(owed, reply) → the discharge's ONE outcome: an owed or replied end (device beats profile), then a PIN, the access back
  // (in), an owed renew (one PIN-less re-mint, the server decides) while the access is held, a failure, else
  // 'none' (the shell holds the access: restore) or the defensive commit ('defensive': nothing held, and no end or PIN owed —
  // unreachable once the shell owns the switch window and records an end met inside it).
  function dischargeOutcome(need, reply) {
    const outcome = reply?.outcome ?? 'none';
    if (need?.end === 'device' || outcome === 'device') return 'device';
    if (need?.end === 'profile' || outcome === 'profile') return 'profile';
    if (need?.pin || outcome === 'pin') return 'pin';
    if (outcome === 'installed') return 'in';
    if (need && reply?.held !== false) return 'renew'; // (nothing held: an owed renew falls through to the defensive commit, never the re-mint)
    if (outcome === 'failed') return 'failed';
    return reply?.held === false ? 'defensive' : 'none';
  }
  // settle(entry, outcome): ONE outcome per entry. 'in' → renewed() at most once, never after a pad; 'pin' → its pad (the har port,
  // idempotent); an end → endAccess(kind, { quiet }) (it latches once, and leaves all); 'failed' → a PIN-labelled entry's pad
  // (fails closed, 0 POST), else the player's own hold released; 'renew' → one PIN-less re-mint; 'none' → restore; 'defensive' → the
  // entry leaves its slot BEFORE the defensive refresh (so commit can never keep a held film with no pad). An outcome with no pad and
  // no call left ends the entry.
  function settle(entry, outcome) {
    if (!entry || entry.abandoned || entry.ended) return;
    // (ONE outcome per entry: once its pad was asked for — the har branch below, or a pad mounted on it (auth-pad's `padAsked`; the
    // in-use pad's opener takes a live discharge through renewalOf) — the pad is the outcome. Only an end acts (endAccess closes the
    // pad); every later reply or word settles nothing new. The discharge's held pad (ports.discharge) refines this while it waits.)
    // (A discharge with its HELD pad up, for every leaveSwitch reply, re-mint answer or PIN word: until its final outcome is told, the
    // held pad is not the outcome, it waits for it. 'renew' → the re-mint UNDER the held pad (its answer is then the final outcome);
    // 'defensive' → leave the discharge FIRST (the pad closes, commit keeps nothing), then the defensive refresh; 'in' (renewed once) /
    // 'none' (nothing owed) → the pad follows `in` (dismissed: the pad's unlocked path is the one release — no restore beside it; the
    // pad's close ends the discharge); 'pin' / 'failed' → it stays for the PIN, and a later reply or word settles nothing new (the
    // guard below). An end goes on to endAccess below.)
    if (entry.kind === 'discharge' && entry.held && entry.finalize && entry.finalOutcome === undefined && outcome !== 'device' && outcome !== 'profile') {
      if (outcome === 'renew') {
        ports.renew?.(entry);
        return;
      }
      if (outcome === 'defensive') {
        api.leave(entry);
        ports.refresh?.();
        return;
      }
      if (outcome === 'in' && !entry.renewedOnce) { entry.renewedOnce = true; ports.renewed?.(entry); } // (renewed once: ≤ 1 renewed() per entry)
      if (outcome === 'none') entry.unrenewed = true; // (nothing renewed under the held pad — its dismissal revalidates once)
      entry.finalize(outcome === 'in' || outcome === 'none' ? 'in' : 'pin');
      return;
    }
    if (entry.padAsked && outcome !== 'device' && outcome !== 'profile') return;
    if (outcome === 'pin' || (outcome === 'failed' && entry.padWanted)) {
      if (ports.har) {
        entry.padWanted = true;
        entry.padAsked = true; // (a pad was asked for — a leave with owe carries its PIN, never a renew, even before the pad mounts)
        entry.finalize?.('pin'); // (a discharge's held pad mounting after this — its opener still in its await — stays for the PIN)
        entry.padOutcome = true; // (this pad IS the entry's outcome — a later {ok: true} re-mint answer is ignored)
        ports.har(entry);
        return;
      }
    } else if (outcome === 'renew') {
      if (ports.renew) {
        ports.renew(entry);
        return;
      }
    } else if (outcome === 'in') {
      if (entry.pad) return; // (its pad is the outcome: dismissed as unlocked)
      if (!entry.renewedOnce) {
        entry.renewedOnce = true;
        ports.renewed?.(entry);
      }
    } else if (outcome === 'device' || outcome === 'profile') {
      // (endAccess FIRST, while the entry is still current — its leaveAll leaves it and closes its pad (the leave, then the end: a pad
      // stays over the way out); ended after, the fallback with no endAccess port wired.)
      ports.endAccess?.(outcome, { quiet: entry.quietKind === outcome }); // (quiet is kind-exact)
      endEntry(entry);
      return;
    } else if (outcome === 'defensive') {
      endEntry(entry);
      // (One landing, no defensive commit after it. The reply said the shell holds nothing; the defensive commit runs only while
      // the screen still shows this key in use — checked after one shell read, which answers after any
      // landing's read already out (in order), so a chain's own landing that showed the shell's facts is never followed by a second commit.)
      shell.getState().then(() => {
        if (state.get().activeProfileKey === entry.key) ports.refresh?.();
      }, () => ports.refresh?.());
      return;
    } else {
      ports.restore?.();
    }
    endEntry(entry);
  }
  // fold(entry, word): a word for the key of the live renewal-slot entry. A PIN word → its pad (the har port); an end → settle;
  // a renew word → for a discharge whose leaveSwitch reply is still out, a renew merged into `owed` (read by the reply's merge: the
  // re-mint, never the restore); else nothing more (that call's `in`, or that pad, is the outcome).
  function fold(entry, word) {
    if ((word === 'pin' || word === 'device' || word === 'profile') && entry.after) entry.afterNeed = mergeNeed(entry.afterNeed, needOf(entry.key, word)); // (the chain's last pad still closing — the word waits for it)
    else if (word === 'pin' || word === 'device' || word === 'profile') settle(entry, word);
    else if (entry.kind === 'discharge' && !entry.replied) owed = mergeNeed(owed, needOf(entry.key, 'renew'));
    return 'fold';
  }
  // keeps(key, shellState): the renderer keeps the in-use key on a nobody-commit only while a live renewal-slot entry for it
  // wants a pad AND the shell still lists that profile signed in (the screen shows that profile's own pad, never past the server's
  // sign-in fact).
  function keeps(key, shellState) {
    return Boolean(key && renewal && !renewal.abandoned && !renewal.ended && renewal.key === key && renewal.padWanted
      && shellState?.profiles?.some((profile) => profile.key === key && profile.remembered !== false));
  }
  const superseded = () => Object.assign(new Error('Another choice was made meanwhile.'), { code: 'superseded' });
  // reread: a `superseded` the SHELL returned for an entry nobody LEFT (auth.cjs stillChosen: the profile gone, or its sign-in token
  // changed meanwhile) is re-read, never routed as a left answer: ONE getState (it settles a relist in flight first) → left
  // meanwhile: superseded (as run gives it); unlisted → forbidden; signed out → needs_auth; else a plain failure with NO message of its
  // own (the caller's own fallback shows — "Couldn’t switch to ⟨name⟩.", "Couldn’t unlock this profile." — the user made no other choice).
  // No re-ask (0 POST). A `superseded` the renderer threw for a LEFT entry's late answer, or a mint with no registry entry, is passed
  // on as it is.
  async function reread(profileKey, entry, error) {
    if (error?.code !== 'superseded' || !entry || entry.abandoned) return error;
    const facts = await shell.getState().catch(() => null);
    if (entry.abandoned) return superseded();
    const listed = facts?.profiles?.find((candidate) => candidate.key === profileKey) ?? null;
    if (facts && !listed) return Object.assign(new Error('This device cannot use that profile.'), { code: 'forbidden' });
    if (listed?.remembered === false) return Object.assign(new Error('Sign in again to use this profile.'), { code: 'needs_auth' });
    return Object.assign(new Error(''), { code: 'switch_failed' });
  }
  // take: ONE helper for every take of a user entry — at the take it is `taken` and claimed (abandonAsks and a new pick skip it
  // until its own end) and `owed` is null; while it is live, inUseNeed ignores every
  // word for the key the take replaced (its commit is coming — enterApp(other) or leaveApp releases the film). Callers: activate's
  // take (its commit follows at once) and forget's PIN path right after the mint (no commit of its own: forget's one commit after
  // shell.forget).
  function take(entry) {
    if (!entry || entry.abandoned || entry.ended) return;
    entry.taken = true;
    entry.claimed = true;
    owed = null;
  }
  // storesEnd: the user entry that keeps an END word for its own key until its commit — live, un-abandoned,
  // TAKEN, and never a Remove (inUseNeed's store; main.js's other-key drop excepted for exactly that key).
  const storesEnd = (entry) => Boolean(entry?.taken && !entry.abandoned && entry.kind !== 'remove');
  // endAtCommit: the END a TAKEN pick entry's commit lands in place of itself (relock's and activate's commit): its stored END
  // (`endAfterTake`, kept by inUseNeed) merged with its commit read's own (read only for a live un-abandoned taken pick entry: the
  // picked profile unlisted → 'profile'; listed, signed out and NOT held → 'device'), device beating profile — else null: the plain
  // commit. The picked profile held (a silent forget: the next 401 lands it), or listed, signed in and not held: null. "Signed out"
  // alone is no trigger.
  function endAtCommit(entry, facts) {
    const stored = entry?.endAfterTake ?? null;
    let read = null;
    if (storesEnd(entry) && !entry.ended && Array.isArray(facts?.profiles)) {
      const listed = facts.profiles.find((candidate) => candidate.key === entry.key) ?? null;
      read = !listed ? 'profile' : listed.remembered === false && facts.activeProfileKey !== entry.key ? 'device' : null;
    }
    return stored === 'device' || read === 'device' ? 'device' : stored ?? read;
  }
  // The registry entry a mint of `profileKey` answers for (reread reads it): the ask; else the key's live user entry (a kept pad
  // stage, the Remove's); else its live renewal-slot entry (the in-use pad's PIN: the renewal or the discharge).
  const entryOf = (profileKey, ask) => ask ?? asks.get(profileKey) ?? (renewal && renewal.key === profileKey ? renewal : null);
  // The activation itself, after the switch save. An ask is SENT here — its ASK_WAIT_MS wait starts now (`sent`; never during the
  // save) — and the shell PARKS its 200: taken only while the user still waits for that
  // profile; left meanwhile (`abandoned`: the picker left, Manage, the pad over it cancelled, another profile picked) it is dropped —
  // the user's latest action wins: the screen, the focus and the shell's access stay as the user left them.
  async function send(profileKey, pin, ask) {
    if (!ask) return shell.activate(profileKey, pin);
    ask.markSent();
    // Left during the switch save: never sent (no mint the user no longer wants — the server's would end the access in use).
    if (ask.abandoned) throw superseded();
    let user;
    try {
      user = await shell.ask(profileKey);
    } catch (error) {
      // A left ask's late REFUSAL moves nothing either (no pad, no sign-in, no word): every follower reads `superseded` ('gone').
      // (The shell has kept the server's facts: a forgotten sign-in, a re-list.)
      if (ask.abandoned) throw superseded();
      throw error;
    }
    // The park this answer names (`parked`): settled by its identity, so this ask's late
    // drop can never discard a re-pick's park of the same profile (its 200 parked meanwhile).
    const park = Number.isSafeInteger(user?.parked) && user.parked > 0 ? user.parked : null;
    if (ask.abandoned) {
      shell.settleAsk(profileKey, false, park).catch(() => {});
      throw superseded();
    }
    ask.claimed = true;
    await shell.settleAsk(profileKey, true, park);
    return user;
  }
  // The LOCKED profile's PIN-less re-mint (session.unlock), run as that profile's ASK, since outside the asks nothing could leave
  // it: left like any ask — another tile taken over, the pad over it cancelled, Manage, the picker left (abandonAsks) — it commits nothing, not even a refusal's refresh,
  // so its late answer moves nothing (`superseded`; the shell installs nothing either — electron/auth.cjs reauthenticate).
  async function relock(profileKey, entry) {
    entry.markSent();
    const answer = await shell.reauthenticate().catch((error) => { throw entry.abandoned ? superseded() : error; });
    if (entry.abandoned) throw superseded();
    entry.claimed = true; // (answered while still the user's: what follows is the app opening, or the picker's pad)
    if (state.get().locked !== profileKey) return answer;
    if (answer?.ok) {
      take(entry); // (the same-key take — `taken`, claimed and `owed` cleared at the take)
      const facts = await shell.getState();
      // (An END word for this profile between the take and this commit — acted ONCE, endAccess with its word and its landing, in place
      // of the app; never the app over an ended access, never the word dropped. Merged with this commit read's own END.)
      const end = endAtCommit(entry, facts);
      if (end && ports.endAccess) ports.endAccess(end, { quiet: false, key: profileKey, attempt: !entry.abandoned }); // (`attempt`: a LIVE entry's own attempt)
      else commit(facts, null, { locked: null });
    } else await refresh().catch(() => {});
    return answer;
  }
  function settleBeforeSwitch() {
    const pending = [...beforeSwitch].map((task) => { try { return task(); } catch { return null; } })
      .filter((value) => value && typeof value.then === 'function');
    if (!pending.length) return null;
    let timer = null;
    return Promise.race([Promise.all(pending.map((value) => value.catch(() => {}))), new Promise((resolve) => { timer = setTimeout(resolve, SWITCH_SAVE_MS); })])
      .finally(() => clearTimeout(timer));
  }

  function commit(shellState, intent = null, extra = {}) {
    const previous = state.get();
    const server = shellState?.server ?? null;
    // The pad clause: the shell reports nobody in use, but the in-use profile's own pad is up or due (a live renewal-slot entry for it
    // that wants a pad) and the shell still lists it signed in → the renderer keeps it (the paused film kept for its PIN).
    const kept = !shellState?.activeProfileKey && keeps(previous.activeProfileKey, shellState) ? previous.activeProfileKey : null;
    const next = {
      ...previous,
      server,
      profiles: shellState?.profiles ?? [],
      activeProfileKey: shellState?.activeProfileKey ?? kept,
      behind: false, // (only a commit behind the user says otherwise — lock, the cancelled pad's refresh)
      platform: shellState?.platform ?? null,
      appVersion: shellState?.appVersion ?? null,
      intent,
      // Connect info only describes the server it came from.
      connectInfo: server && previous.connectInfo?.url === server.url ? previous.connectInfo : null,
      signInReason: null, // (only the commit that shows sign-in for an end carries it)
      ...extra,
    };
    // A lock only means something while the shell still reports that profile active.
    if (next.locked && next.locked !== next.activeProfileKey) next.locked = null;
    next.phase = phaseFor(next, intent);
    state.set(next);
    // After the set: subscribers (the music player) save the outgoing profile's data on this commit.
    for (const profile of next.profiles) if (profile.remembered === false) clearProfileData(profile.key);
    return next;
  }

  async function refresh(intent = null, extra = {}) {
    const facts = await shell.getState();
    // (`intent` may be read from the very state it commits — a pick's device-end landing, views/profiles.js)
    return commit(facts, typeof intent === 'function' ? intent(facts) : intent, extra);
  }

  const api = {
    state,
    get current() {
      return state.get();
    },
    get activeProfile() {
      const { profiles, activeProfileKey } = state.get();
      return profiles.find((profile) => profile.key === activeProfileKey) ?? null;
    },
    refresh,

    /**
     * The profile an activate() in flight is switching to (null otherwise). While it runs, the shell
     * may already have ended the previous profile's token, whose event stream then reports it.
     */
    get activating() {
      return activating;
    },

    /**
     * Boot decision: a single remembered profile skips the picker. Returns the phase plus, when auto-activation hit a PIN,
     * the profile that needs one (`pinFor`), or, when no PIN can help, `ended` { kind: 'profile' | 'device', profile }.
     *
     * The profile is asked for WITHOUT its PIN first, whatever the cached label says (else a PIN an admin removed while the app
     * was closed would still get the boot pad, and any digits would unlock it). The pad comes on the server's `pin_required` (no
     * token is kept: a profile that has a PIN is never activated silently — the server refuses it). `403 forbidden` (the device may no longer use the profile; the server
     * answers it with or without the PIN) and a sign-in that ended (`needs_auth`) are not a pad's business: the shell's state is
     * read again (it re-listed / forgot the sign-in before answering) and main.js says why on the picker or sign-in.
     */
    async boot() {
      const current = await refresh();
      if (current.phase !== 'profiles') return { phase: current.phase };
      const remembered = current.profiles.filter((profile) => profile.remembered !== false);
      if (current.profiles.length === 1 && remembered.length === 1) {
        const [only] = current.profiles;
        // The ask is the server's answer, but the boot waits for it at most ASK_WAIT_MS (a silent server would otherwise hold an
        // empty app shell for the shell call's 15 s). Unanswered by then, the cached label decides — the pad for a cached PIN
        // (fails closed), else the picker — and the ask, still out, is handed on (`waiting`: main.js follows its answer; a pick of the tile joins it — never a second ask).
        const asking = this.ask(only.key, only, null, 'boot');
        const waiting = this.asking(only.key);
        await waiting?.sent; // the ASK_WAIT_MS wait runs from the ask's send
        if (!(await within(outcomeOf(asking), ASK_WAIT_MS))) return { phase: 'profiles', pinFor: only.hasPin ? only : null, waiting };
        try {
          await asking;
          return { phase: 'app' };
        } catch (error) {
          // (The entry is KEPT in its pad stage and handed on — the boot pad opens over IT, openAuthPad(waiting): one pad per entry.)
          if (error?.code === 'pin_required') return { phase: 'profiles', pinFor: only, waiting };
          const kind = error?.code === 'forbidden' ? 'profile'
            : error?.code === 'needs_auth' || error?.code === 'unauthorized' ? 'device' : null;
          if (!kind) return { phase: 'profiles' };
          const next = await refresh().catch(() => state.get());
          return { phase: next.phase, ended: { kind, profile: only } };
        }
      }
      return { phase: 'profiles' };
    },

    async connect(url) {
      this.leaveAll(); // (a user op that changes the shell's identity leaves every entry first — no afterUser, `owed` cleared)
      const info = await shell.connect(url);
      const shellState = await shell.getState();
      // One commit with the final intent: phase subscribers navigate on every commit, and an
      // intermediate phase would remount the Connect view mid-flow.
      // No player accounts yet: stay on Connect (it explains what to do). Otherwise sign in,
      // unless this device already has profiles for the server.
      const intent = info?.mediaServer?.accountsConfigured === false ? 'connect'
        : !shellState?.profiles?.length ? 'signin'
          : null;
      commit(shellState, intent, { connectInfo: info ? { ...info, url: shellState?.server?.url ?? info.url } : null });
      return info;
    },

    async signIn(credentials) {
      const profile = await shell.signIn(credentials);
      const next = await refresh();
      // Sign-in may add several household profiles; activate the signed-in one when it needs no PIN.
      if (next.phase === 'profiles' && profile?.key && !profile.hasPin && next.profiles.length === 1) {
        await this.activate(profile.key);
      }
      return profile;
    },

    /**
     * A profile's PIN-less ask — activate WITHOUT its PIN: the boot's, a pick's. Single flight per profile: an ask while one is
     * out JOINS it (no second POST /auth/token) and marks it `joined`, so whoever handed the first one on stands down and the joiner routes the answer. `profile`: carried for that follower. `run`:
     * what the ask sends (the locked profile's re-mint, unlock below); else the PIN-less activate.
     */
    ask(profileKey, profile = null, run = null, kind = 'pick') {
      // (A kept pad-stage entry of this profile is never joined — its ask is answered: it is left, quietly, and a new one asked. Its
      // pad is up and modal, so a press cannot reach here: defensive.)
      if (asks.get(profileKey)?.stage === 'pad') this.leave(asks.get(profileKey), { quiet: true });
      const out = asks.get(profileKey);
      if (out) {
        out.joined = true;
        return out.promise;
      }
      let markSent = null;
      const sent = new Promise((resolve) => { markSent = resolve; });
      // `over` (a pending ask's UI must not outlive the ask): resolves when the ask is no longer the user's — answered, failed, or LEFT (abandonAsks) — so what shows it pending (views/profiles.js: the
      // tile's spinner, the pick's busy hold) ends with it, never later at the shell call's answer (≤ 15 s on a silent server).
      const entry = Object.assign(entryFor(kind, profileKey, profile, 'user'), { sent });
      const markOver = entry.markOver;
      // `out`: the activation this entry SENT and that has not answered — its leave drops it at once. (A locked profile's re-mint
      // sends no activation: nothing to drop.)
      entry.markSent = () => {
        if (!run) entry.out = profileKey;
        markSent();
      };
      const done = (end) => {
        markSent(); // (an ask that failed before it was sent: nothing waits on it any more)
        markOver();
        entry.out = null;
        // A CLAIMED entry — its 200 answered, its take refused — is never kept, with or without a pad: no PIN can reach that take
        // (askVerdict reads it 'gone'), so it ends un-taken below ('failed': the chain's close follows), and its pad, which no live
        // entry would own any more, closes with it.
        if (entry.claimed && end === 'failed' && entry.pad?.open) { const dead = entry.pad; entry.pad = null; quietly(() => dead.close?.()); }
        // The pad stage: pin_required KEEPS the entry — its view opens its pad over it (openAuthPad) — and so
        // does a 429 / 5xx / timeout for an entry whose pad is already up (the pad stays, fails closed). A kept entry ends only
        // through its pad (the pad close's leave, its answer's way out) or its PIN's take — never padless.
        if (!entry.abandoned && (end === null || (end === 'failed' && entry.pad?.open))) {
          entry.stage = 'pad';
          return;
        }
        entry.ended = true;
        if (asks.get(profileKey) === entry) asks.delete(profileKey);
        // An un-taken end of the chain's own call (an end, or a failure) → afterUser FIRST (this handler runs before the view's
        // own landing, which awaits the promise later); a 200 → taken. Left: its leave was the chain's step.
        if (!entry.abandoned) chainEnd(end);
      };
      // The user's latest action wins — the NEW entry is registered FIRST, then every other user entry still out is left
      // (its activation dropped at once) and a live renewal-slot entry is left with `owe` (its need carried). So a take-over never
      // empties the slot: no chain end mid-chain. The chain begins at the slot's empty → live transition (`inUseAtStart`).
      if (!asks.size || !chain) {
        const { activeProfileKey, locked } = state.get();
        // (An ended profile is not in use either — null while main.js's end latch is set, read through configure.)
        chain = { inUseAtStart: activeProfileKey && locked !== activeProfileKey && !ports.endLatched?.() ? activeProfileKey : null, key: profileKey };
      }
      chain.key = profileKey;
      chain.mixed = true; // (a pick or boot entry joined — never a no-mint REMOVE chain)
      asks.set(profileKey, entry);
      for (const other of [...asks.values()]) if (other !== entry && !other.claimed) this.leave(other);
      if (renewal) this.leave(renewal, { owe: true });
      entry.promise = run ? run(entry) : this.activate(profileKey, undefined, { ask: entry });
      entry.promise.then((answer) => done(answer?.ok === false ? 'failed' : 'in'), (error) => done(endOf(error)));
      return entry.promise;
    },

    /** The PIN-less ask of `profileKey` still out — { key, profile, promise, sent, over, joined } — else null (none, or the user left it).
     *  A KEPT entry (its pad stage, `stage: 'pad'`: answered pin_required, or its pad up through a failure; a Remove's) is returned too:
     *  it is live until its pad ends it. */
    asking(profileKey) {
      return asks.get(profileKey) ?? null;
    },

    /**
     * The user left these PIN-less asks' flow — the picker left (main.js), Manage opened or the pad over the ask cancelled (views/profiles.js, main.js), another profile asked (ask above).
     * `only`: that profile's ask alone. Their answers, when they land, move nothing: a 200 is dropped in the shell (never installed),
     * an error is not routed (no pad, no sign-in, no word). A pick of the profile again asks anew (the old answer stays silent).
     */
    abandonAsks(only = null) {
      for (const entry of [...asks.values()]) {
        if (entry.claimed || (only !== null && entry.key !== only)) continue;
        this.leave(entry);
      }
    },

    /**
     * leave(entry, { owe }): the ONLY writer of `abandoned`. The entry's pad closes (the pad's close handler then sees `abandoned`),
     * its held submit dies with it, what shows it pending goes, and an activation it sent that has not answered is DROPPED at once
     * (the shell hears every leave as a choice — that activation's 200 installs and parks nothing, its 401 keeps the profile in use).
     * A user entry leaves the slot; the slot emptied, the chain not taken → afterUser('left') — except with `quiet` (no chain end):
     * leaveAll() and the user ops, the LOCKED in-use tile's take-over leave of a pending pick (views/profiles.js: its chain goes on
     * into the re-pick's own ask), and ask()'s leave of a kept pad-stage entry of the same key (unreachable while its modal pad is up).
     * A renewal-slot entry leaves its slot, with `owe` its need carried into `owed`: its PIN when a pad was asked for (auth-pad's
     * refusal of a second pad, or settle's har branch: a discharge or a folded PIN word), a renew for a renewal made for a 'renew' word.
     */
    leave(entry, { owe = false, quiet = false } = {}) {
      if (!entry || entry.abandoned) return;
      entry.abandoned = true;
      try {
        if (entry.out && !entry.claimed) shell.settleAsk(entry.out, false, null).catch(() => {});
        quietly(() => entry.pad?.close?.()); // (a pad's or a held submit's own failure never keeps a LEFT entry in its slot)
        quietly(() => entry.held?.cancel?.());
      } finally {
        if (activatingRun === entry) {
          activating = null;
          activatingRun = null;
        }
        entry.markOver(); // what shows it pending goes with it
      }
      if (entry.slot === 'renewal') {
        if (renewal === entry) renewal = null;
        // (A requester whose pad was asked for — a renewal-slot entry auth-pad refused because another pad was up — owes its PIN, never
        // a renew. The other cases — a folded PIN word, a discharge settled `pin` and left by a new pick while its pad's opener awaits —
        // set `padAsked` in settle's har branch, so they owe their PIN here too.)
        if (owe && entry.padAsked) owed = mergeNeed(owed, needOf(entry.key, 'pin'));
        else if (owe && entry.kind === 'renew') owed = mergeNeed(owed, needOf(entry.key, 'renew'));
        else if (!owe && !quiet && entry.kind === 'discharge' && !entry.replied && owed?.key === entry.key) {
          // (Never drop the chain's carried need: a discharge left WITHOUT owe while its reply is out — the user cancelled its held
          // pad, and the cancelled-pad path (the lock, or the picker) runs next — takes the chain's carried need with it, never left in
          // `owed`. An owed END still lands as the discharge's reply would have settled it (endAccess with its `quiet`; the
          // cancelled-pad path then stops at the latch); a renew or a PIN is moot under that path's own landing.)
          const carried = owed;
          owed = null;
          if (carried.end && !ports.endLatched?.()) ports.endAccess?.(carried.end, { quiet: entry.quietKind === carried.end }); // (quiet is kind-exact)
        }
        return;
      }
      if (asks.get(entry.key) === entry) asks.delete(entry.key);
      if (!quiet) chainEnd('left');
    },

    /** leaveAll(): every entry left, `owed` cleared — endAccess, and the user ops that end the in-use access (Sign out of its
     *  login, Remove of it, connect). endAccess's leaveAll (an end latched: main.js latches before it) ends an emptied, un-taken
     *  user chain through its one closer, afterUser('ended') — its own leaveSwitch, no discharge while latched. A user op's leaveAll (no
     *  latch) runs no afterUser. */
    leaveAll() {
      const live = asks.size > 0 && chain !== null;
      for (const entry of [...asks.values()]) this.leave(entry, { quiet: true });
      if (renewal) this.leave(renewal, { quiet: true });
      owed = null;
      if (live && ports.endLatched?.()) afterUser('ended');
      chain = null;
    },

    /** afterUser(end): the user chain's end, run by the registry itself at the slot's live → empty transition (exported for the
     *  tests: a second call with no chain still sends its own leaveSwitch). → the discharge, or null. */
    afterUser: (end) => afterUser(end),

    /** keeps(key, shellState): whether a nobody-commit keeps the in-use key (see keeps above). */
    keeps: (key, shellState) => keeps(key, shellState),

    /** inUseNeed(key, word): the ONE entry for an in-use profile's word ('renew' | 'pin' | 'device' |
     *  'profile') → main.js's dispatcher branch: 'ignore' (the key is LOCKED: not in use), 'owe' (a user entry is live: the word merged
     *  into `owed` — no pad, no POST, no landing), 'fold' (into the live renewal-slot entry for the key), else 'act'. */
    inUseNeed(key, word) {
      // The first check. A LOCKED key is not in use: with no user entry live, its `device` end acts (endAccess 'device': sign-in with
      // the one word, in main.js's order), every other word, and every word while a user entry is live, is ignored. An end LATCHED
      // (main.js's accessEnded, through configure): an end word acts (endAccess dedupes, or a `device` escalates), a renew or PIN word is
      // ignored (the renewal and the in-use pad both check !accessEnded) — never owed, so no locked or latched key holds the player
      // (main.js's hold runs after this check).
      // (A live, un-abandoned TAKEN pick entry of this key — the LOCKED key's own re-pick (relock, the picked profile is the one in
      // use) or activate's ask or kept pad entry (the picked profile in use or not) — keeps an END word for its OWN key between the
      // take and its commit, one writer (device beats profile), and that commit acts it ONCE through endAccess in place of itself
      // (endAtCommit): never dropped, never the app over the ended access. A renew or PIN word is not kept. A REMOVE entry never keeps
      // one: the taken-entry ignore below stands — nothing acts it, forget's own commit lands the Remove.)
      const self = key ? asks.get(key) : null;
      if (storesEnd(self) && (word === 'device' || word === 'profile')) {
        self.endAfterTake = word === 'device' || self.endAfterTake === 'device' ? 'device' : 'profile';
        return 'ignore';
      }
      if (key && state.get().locked === key) return word === 'device' && !asks.size ? 'act' : 'ignore';
      if (ports.endLatched?.()) return word === 'device' || word === 'profile' ? 'act' : 'ignore';
      // (The taken-entry ignore below stands for every word EXCEPT a `device` END for the replaced key whose login group (getState's
      // opaque `loginGroup` — the FACT) equals a live TAKEN pick entry's key's: that login is gone with it, so the entry stores it as it
      // stores its own END (device beats profile) and its commit acts it through endAccess in place of itself. Another login's device
      // END stays moot; a Remove entry never stores (storesEnd).)
      if (word === 'device' && key) {
        const groupOf = (candidateKey) => state.get().profiles.find((candidate) => candidate.key === candidateKey)?.loginGroup ?? null;
        const taker = [...asks.values()].find((entry) => storesEnd(entry) && entry.key !== key && groupOf(key) !== null && groupOf(key) === groupOf(entry.key));
        if (taker) {
          taker.endAfterTake = 'device';
          return 'ignore';
        }
      }
      // (A TAKEN user entry of another profile is live — its take replaced this key's access and its commit is coming → ignored, never owed.)
      if ([...asks.values()].some((entry) => entry.taken && entry.key !== key)) return 'ignore';
      if (asks.size) {
        owed = mergeNeed(owed, needOf(key, word));
        return 'owe';
      }
      if (renewal && renewal.key === key) return fold(renewal, word);
      return 'act';
    },

    /** renew(key, { padWanted, padAsked }): the in-use profile's renewal entry in the renewal slot (an acted renew word) → that entry.
     *  `padAsked`: the entry is made for an acted PIN word (auth-required for a PIN, a require with pin: true, or auth.revoked for the
     *  profile with its PIN hint) — its pad is its outcome from the start, so a leave with owe during the in-use pad opener's getState
     *  await carries its PIN, never a renew. */
    renew(key, { padWanted = false, padAsked = false } = {}) {
      if (renewal && renewal.key === key && !renewal.abandoned) return renewal;
      if (renewal) this.leave(renewal);
      renewal = entryFor('renew', key, state.get().profiles.find((profile) => profile.key === key) ?? null, 'renewal');
      renewal.padWanted = padWanted;
      if (padAsked) renewal.padAsked = true;
      return renewal;
    },
    /** takenPick(key): a live TAKEN pick entry of `key` keeps its own END until its commit (main.js's
     *  other-key drop is excepted for exactly that key). */
    takenPick: (key) => storesEnd(key ? asks.get(key) : null),
    /** The renewal-slot entry of `key` (null: none live). */
    renewalOf: (key) => (renewal && renewal.key === key && !renewal.abandoned ? renewal : null),
    /** leaveRenewal(key): enterApp leaves a renewal of another key — another profile entered, so a renewal-slot
     *  entry of any other key (its re-mint, its pad) is moot: LEFT, no owe (that profile is no longer in use; its answer moves nothing). */
    leaveRenewal(key) {
      if (renewal && renewal.key !== key) this.leave(renewal);
    },
    /** isCurrent(entry): the entry is LIVE — in its slot, neither left nor ended (auth-pad's refusal and the in-use pad opener's checks). */
    isCurrent: (entry) => Boolean(entry && !entry.abandoned && !entry.ended
      && (entry.slot === 'renewal' ? renewal === entry : asks.get(entry.key) === entry)),
    /** mayMountInUse(entry): the in-use pad's opener may still mount this entry's pad — no pad yet, and the entry is live (main.js
     *  adds `!accessEnded`; checked before and again after the opener's getState await). */
    mayMountInUse: (entry) => Boolean(entry && !entry.pad && api.isCurrent(entry)),
    /** The live entry whose auth pad is up, else null (auth-pad's refusal reads it: one pad, the intent's own). */
    padOwner() {
      for (const entry of [...asks.values(), renewal]) if (entry?.pad?.open && api.isCurrent(entry)) return entry;
      return null;
    },
    /**
     * conclude(entry, outcome): a pad's entry ENDS by its own outcome — 'in' (its PIN taken: the take ended it; the Remove
     * done) or the error its pad's answer gave, no PIN able to help (needs_auth → 'device', forbidden → 'profile', else 'failed').
     * Out of its slot; a user entry's chain then ends once (taken on 'in': `owed` cleared; afterUser on any other end). Left or
     * ended already: nothing.
     */
    conclude(entry, outcome) {
      if (!entry || entry.abandoned || entry.ended) return;
      if (outcome === 'in') entry.finalize?.('in'); // (a discharge's re-mint answered 200: its final outcome — its held pad follows `in`)
      entry.ended = true;
      entry.out = null;
      entry.markOver();
      if (entry.slot === 'renewal') {
        if (renewal === entry) renewal = null;
        return;
      }
      if (asks.get(entry.key) === entry) asks.delete(entry.key);
      chainPad = entry.pad?.open ? entry.pad.closed : null; // (its pad still up: the discharge's outcome waits for its close — one pad at a time)
      chainEnd(outcome === 'in' ? 'in' : endOf(outcome) ?? 'failed');
      chainPad = null;
    },
    /**
     * intent(kind, profile): a user-slot entry for an intent with no ask of its own — 'remove' (Manage profiles → Remove:
     * its pad over the fresh read, its PIN's check). Registered FIRST, then every other user entry left and a live renewal-slot
     * entry left with its need owed (as a new pick does: no chain end mid-take-over). Its pad stage from the start (it sends no
     * activation).
     */
    intent(kind, profile) {
      const key = profile?.key ?? profile;
      const entry = Object.assign(entryFor(kind, key, typeof profile === 'object' ? profile : null, 'user'), { stage: 'pad' });
      const others = [...asks.values()];
      if (!asks.size || !chain) {
        const { activeProfileKey, locked } = state.get();
        chain = { inUseAtStart: activeProfileKey && locked !== activeProfileKey && !ports.endLatched?.() ? activeProfileKey : null, key }; // (an ended profile is not in use)
      }
      chain.key = key;
      if (kind !== 'remove') chain.mixed = true; // (only Remove entries make a REMOVE chain)
      asks.set(key, entry);
      for (const other of others) if (other !== entry && !other.claimed) this.leave(other);
      if (renewal) this.leave(renewal, { owe: true });
      return entry;
    },
    /** endLatch(): main.js's end latch, its kind ('device' | 'profile') or null — read through configure. */
    endLatch: () => ports.endLatch?.() ?? null,
    /** The in-use profile's owed need (a copy; null: none). */
    get owed() {
      return owed ? { ...owed } : null;
    },
    run: (entry, fn) => run(entry, fn),
    settle: (entry, outcome) => settle(entry, outcome),
    /** main.js's ports, wired once: { renewed, har, endAccess, renew, restore, refresh, discharge } and its reader `endLatched`
     *  (main.js's end latch, `accessEnded !== null`). A later call replaces the named ports (the unit cases reset them). */
    configure(given) {
      Object.assign(ports, given);
    },

    /** Registers work to finish under the active profile before a switch to another profile mints its token:
     *  the mint ends the left profile's playback session on the server, so its save must go out first. → unregister. */
    beforeSwitch(task) {
      beforeSwitch.add(task);
      return () => beforeSwitch.delete(task);
    },

    async activate(profileKey, pin, { ask = null } = {}) {
      const run = ask ?? {};
      activating = profileKey;
      activatingRun = run;
      // (reread's entry is the one this mint answers for, bound when it is SENT — a newer entry of the key (the pad left, the tile
      // pressed again) never routes a left answer — and only send's rejection is re-read, never the commit's.)
      const sentFor = entryOf(profileKey, ask);
      let sent = false;
      try {
        // A switch (another profile than the active one): the open video's final save under the OLD token first, bounded
        // (SWITCH_SAVE_MS) — never after the mint, under the new token (the server had ended the session by then).
        const active = state.get().activeProfileKey;
        const settling = active && active !== profileKey ? settleBeforeSwitch() : null;
        if (settling) await settling;
        const user = await send(profileKey, pin, ask);
        sent = true; // (from here on a rejection is not send's)
        // (A CLAIMED ask whose take endAccess's leaveAll left meanwhile commits nothing of its own — endAccess's landing is the one landing.)
        if (ask?.abandoned) throw superseded();
        // The PIN's take of a KEPT entry (the pad stage's take): claimed NOW — before the commit, whose route change (main.js:
        // the picker left → abandonAsks) must never leave a taken entry — and ended after it. (A renewal-slot entry's take is ended by its
        // pad: auth-pad's close handler on `unlocked`. A shell park for PIN mints would make this the pad's own `owner()` take.)
        const kept = !ask && pin && asks.get(profileKey)?.stage === 'pad' ? asks.get(profileKey) : null;
        if (kept && !kept.abandoned && !kept.ended) kept.claimed = true;
        take(ask ?? kept); // (the take: `taken`, claimed and `owed` cleared before its commit below)
        // With a PIN the shell minted a new access token: the profile is no longer locked. (Without
        // one it returns early for the profile already active, dead token and all.)
        try {
          const facts = await shell.getState();
          // (A TAKEN pick entry's END — kept by inUseNeed, or this commit read's own — lands through endAccess in place of this
          // commit, with its word, as relock's does: never the app over the ended access. endAccess's leaveAll leaves the entry; the
          // take still ends it below — no commit of its own, no word of its own.)
          const end = endAtCommit(ask ?? kept, facts);
          if (end && ports.endAccess) ports.endAccess(end, { quiet: false, key: profileKey, attempt: !(ask ?? kept).abandoned }); // (`attempt`: a LIVE entry's own attempt)
          else commit(facts, null, pin ? { locked: null } : {});
        } catch (error) {
          // (The mint answered 200 — the take happened; a failed commit read never leaves the claimed entry in the slot, where the
          // pad's close handler, abandonAsks and a new pick all skip it.)
          if (kept && kept.claimed) api.conclude(kept, 'in');
          throw error;
        }
        if (kept?.claimed) api.conclude(kept, 'in');
        // A PIN's take (the pads keep the un-parked mint; the slot already empty) ends the chain TAKEN — no afterUser; the in-use
        // need owed meanwhile is moot. (The ask's own take is its `done`: chainEnd('in').)
        if (!ask && !asks.size) {
          chain = null;
          owed = null;
        }
        return user;
      } catch (error) {
        if (sent) throw error; // (reread wraps only send's rejection)
        if (sentFor !== entryOf(profileKey, ask)) throw await reread(profileKey, sentFor, error); // (the entry bound at send)
        // (The shell's `superseded` for an entry nobody left — the ask, the key's live user entry, or its renewal-slot entry — is
        // re-read; every other rejection, and a left entry's, passes on unchanged.)
        throw await reread(profileKey, entryOf(profileKey, ask), error);
      } finally {
        if (activatingRun === run) {
          activating = null;
          activatingRun = null;
        }
      }
    },

    /**
     * Signs the profile's login out of this device, which signs out every household profile it brought. Their
     * renderer data is cleared after the commit (subscribers such as the music player save on that commit).
     */
    async signOut(profileKey = state.get().activeProfileKey) {
      if (!profileKey) return refresh();
      // Sign out of the in-use login leaves every entry first (no afterUser; `owed` cleared). (The renderer does not see logins:
      // the in-use profile's own Sign out is the case it can tell.)
      if (profileKey === state.get().activeProfileKey) this.leaveAll();
      const before = await shell.getState().catch(() => state.get());
      await shell.signOut(profileKey);
      const next = await refresh();
      const signedIn = new Set(next.profiles.filter((profile) => profile.remembered !== false).map((profile) => profile.key));
      const left = new Set([profileKey]);
      for (const profile of before?.profiles ?? []) if (profile.remembered !== false && !signedIn.has(profile.key)) left.add(profile.key);
      for (const key of left) clearProfileData(key);
      return next;
    },

    /**
     * Removes the profile from this device. With `pin` (a PIN profile other than the unlocked active one)
     * the shell first activates it with that PIN, which the server checks: a wrong PIN rejects and nothing is
     * removed. Verifying a PIN this way ends the current profile's access (minting any token does), so the device
     * lands on "Who's watching?" with nobody active — one commit, no detour through the app.
     */
    async forget(profileKey, { pin } = {}) {
      const verify = pin !== undefined;
      const run = {};
      if (profileKey === state.get().activeProfileKey && state.get().locked !== profileKey) this.leaveAll(); // (Remove of the in-use profile leaves every entry first — a LOCKED one is not in use: its Remove pad's own entry stands)
      // (The Remove pad's ADMIT path — typed over a late read that then said no PIN is needed — mints nothing, so the profile in use
      // stays in use: its Remove entry ends UN-taken here, BEFORE this removal's commit (afterUser: one leaveSwitch, the discharge —
      // commit keeps the in-use profile through it, that profile's owed need lands at the reply, its pad after the Remove pad closes).
      // Only forget's PIN path is a take (the check's mint switched the shell: the pad closes `unlocked` → 'in', `owed` cleared).)
      if (!verify && asks.get(profileKey)?.kind === 'remove') api.conclude(asks.get(profileKey), { code: 'op' });
      // Until the commit, the previous profile's stream may report its token ending: not a revocation (main.js).
      if (verify) {
        activating = profileKey;
        activatingRun = run;
      }
      let switched = false;
      const remover = verify ? entryOf(profileKey, null) : null; // (the Remove entry whose PIN mint reread re-reads)
      if (verify && chain && remover?.slot === 'user') chain.minted = true; // (the Remove's PIN check is a mint: no no-mint chain)
      try {
        if (verify) {
          // The PIN's check is a mint, which ends the profile in use's playback session on the server: a film open under another
          // profile (picture-in-picture) saves its position under the OLD token first, bounded (SWITCH_SAVE_MS) — as activate does.
          const active = state.get().activeProfileKey;
          const settling = active && active !== profileKey ? settleBeforeSwitch() : null;
          if (settling) await settling;
          await shell.activate(profileKey, pin);
          switched = true;
          take(remover?.slot === 'user' ? remover : null); // (the take, no commit of its own — forget's one commit follows)
        }
        await shell.forget(profileKey);
        const next = await refresh();
        clearProfileData(profileKey);
        if (remover?.taken) api.conclude(remover, 'in'); // (the TAKEN Remove entry ends with forget's commit — never a claimed zombie)
        return next;
      } catch (error) {
        if (switched) await refresh().catch(() => {}); // the shell did switch: show what it has
        // (Taken, then the removal failed — the entry still ends, once its pad (showing the failure) closes: it owns that pad till then;
        // never a claimed zombie.)
        if (switched && remover?.taken) {
          const closing = remover.pad?.open ? remover.pad.closed : null;
          if (closing) closing.then(() => api.conclude(remover, 'in'), () => api.conclude(remover, 'in'));
          else api.conclude(remover, 'in');
        }
        if (verify && !switched) throw await reread(profileKey, remover, error); // (its PIN mint's `superseded` is re-read)
        throw error;
      } finally {
        if (verify && activatingRun === run) {
          activating = null;
          activatingRun = null;
        }
      }
    },

    /**
     * Quit (main.js, after media.flushAll has saved what plays): the profiles of a sign-in made without "Remember me"
     * end with the app (auth.cjs shutdown revokes them), so their renderer data goes now.
     */
    clearSessionOnly(storage = globalThis.localStorage) {
      for (const profile of state.get().profiles) if (profile.sessionOnly === true) clearProfileData(profile.key, storage);
    },

    /** { username } to prefill when a signed-out profile signs in again, else null. */
    signInHint: (profileKey) => shell.signInHint(profileKey).catch(() => null),

    /**
     * One profile's facts as the server lists them now — for Manage profiles → Remove's PIN question
     * (views/profiles-model.js). The shell's GET /profiles mints nothing and ends no access; what it
     * learnt is committed (the picker's labels follow). Null when the server could not say: the caller keeps what it knew.
     */
    async readProfile(profileKey) {
      let facts = null;
      try {
        facts = await shell.readProfile(profileKey);
      } catch {
        return null;
      }
      // (A live user chain — the Remove's own — commits only its own landing; the shell stored the facts, they reach the model as
      // this return value. The un-taken end's one refresh is not this read's.)
      if (asks.size) return typeof facts === 'object' ? facts : null;
      if (facts && typeof facts === 'object') await refresh().catch(() => null);
      return facts && typeof facts === 'object' ? facts : null;
    },

    /**
     * The LOCKED active profile chosen again (never padded straight from the lock: a PIN an admin removed meanwhile would keep its
     * pad and any digits would unlock it): the server decides, by the profile's PIN-less RE-MINT (shell.reauthenticate — a
     * PIN-less activate of the profile already active returns at once with its dead token, electron/auth.cjs activate). → its { ok }. In (the PIN removed):
     * the lock lifts and the app opens, its label read again. Refused (403 pin_required: no token kept — never a renewal; a 401: the
     * sign-in forgotten): the shell's state read again — its access ended, nobody active — and the picker's pad, sign-in or word
     * follow (views/profiles.js). LEFT meanwhile — it is the profile's ask: another tile taken over, its pad cancelled, Manage, the
     * picker left — nothing is committed and it rejects `superseded` (relock above).
     */
    unlock(profileKey) {
      return this.ask(profileKey, null, (entry) => relock(profileKey, entry));
    },

    /**
     * The active profile's access ended and its PIN was not given again: close the app (phase
     * 'profiles') until activate(profileKey, pin) unlocks it. shellState: a fresh shell.getState().
     */
    lock(profileKey, shellState = state.get()) {
      return commit(shellState, null, { locked: profileKey, behind: true });
    },

    /** Navigational intents without shell calls. */
    showConnect: () => commit(state.get(), 'connect'),
    showSignIn: (reason = null) => commit(state.get(), 'signin', { signInReason: reason === 'expired' ? 'expired' : null }),
    showProfiles() {
      const current = state.get();
      state.set({ ...current, intent: null, phase: current.server ? (current.profiles.length ? 'profiles' : 'signin') : 'connect' });
    },
  };
  return api;
}

export const session = createSession();
