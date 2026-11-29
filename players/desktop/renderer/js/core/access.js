// Profile access hand-off between the auth flow (main.js) and playback (player.js). DOM-free.
//
// When the active profile's access token ends while something plays (auth.revoked {profile}: its
// restrictions, PIN or household flag changed; or a request reached the renderer as auth-required),
// the server has usually ended the profile's playback sessions too (session.ended {revoked} is written
// just before auth.revoked). main.js renews access — silently for a profile without a PIN, through
// the PIN pad otherwise — and the player holds meanwhile, then picks up at the same position:
//   access.hold({ pin })   access is being renewed (pin: the PIN pad is open); nothing may create a
//                          playback session until it ends (a create would only meet a 401)
//   access.restore()       a fresh access token is in place: holders resume
//   access.drop()          access is gone (PIN cancelled): holders close
//   access.clear()         another profile became active: a renewal still pending was the previous
//                          profile's (main.js has closed its playback already); nothing is told
// access.pending → null | { pin }. Listeners: access.on('hold' | 'restore' | 'drop' | 'require', fn).
// What the server says of the token when it ends a session reaches main.js before its auth.revoked does —
//   access.noteEnd(facts)  a `session.ended` / 410 said `tokenRevoked: true` and maybe `pinRequired` (endFacts): the hint
//                          main.js's auth.revoked handling takes (takeHint) — the PIN pad at once when the profile has a PIN
//                          now, a silent re-authentication when it has none — never a /me probe or a silent refresh bound to
//                          fail first
//   access.require(facts)  the player asks main.js to renew access itself: the server said how (`pinRequired`), or its
//                          auth.revoked never came — no playback create known to meet a 401
// An end may say that no new token can be minted for the profile on the session's device — `signedOut` 'device' (sign in
// again) or 'profile' (the picker). It speaks for the SESSION'S device: only an end of this device's own session (the player's,
// or a 410 it was answered) carries it into access.require; the hint main.js keeps for auth.revoked never does (another
// device's end must not sign this one out).

import { createEmitter } from './emitter.js';

/** How long a noted end's hint stands for the auth.revoked behind it (the server sends both in the same moment). */
export const HINT_MS = 5000;

/**
 * What a `session.ended` event or a `410 session_expired` envelope says of this device's token: `tokenRevoked` true / false
 * when the server says, null when it does not; `pinRequired` true / false only beside `tokenRevoked: true` (the end changed
 * the session's own profile), null otherwise (feature-detected by presence).
 * `signedOut` only beside `tokenRevoked: true`: 'profile', or 'device' for 'device' and for any other non-empty
 * string (a later server's value: sign-in is the destination that always works); null when absent or not a string (a
 * malformed member is ignored: the flow without it never leaves a dead end either). With `signedOut` no PIN can help, so a
 * `pinRequired` beside it is not taken.
 */
export function signedOutOf(value) {
  if (typeof value !== 'string' || !value) return null;
  return value === 'profile' ? 'profile' : 'device';
}

export function endFacts(source) {
  const tokenRevoked = typeof source?.tokenRevoked === 'boolean' ? source.tokenRevoked : null;
  const signedOut = tokenRevoked === true ? signedOutOf(source?.signedOut) : null;
  const pinRequired = tokenRevoked === true && signedOut === null && typeof source?.pinRequired === 'boolean' ? source.pinRequired : null;
  return { tokenRevoked, pinRequired, signedOut };
}

/**
 * The `pin` of the hold main.js's word dispatcher (inUseWord) makes when it OWES or FOLDS a word for the profile in use (a word
 * noted while a switch is out, or merged into the live renewal): a PIN word holds as a PIN hold (as handleAuthRequired's does); a
 * renew word by renewAccess's own rule (the hold of an acted renew) — a PIN hold only when the server said nothing
 * (`pinRequired` null) and the profile is labelled with a PIN, so `pinRequired: false` holds PIN-less (the ring, then the held
 * notice). Pure.
 */
export function ownedHoldPin(word, pinRequired, labelled) {
  return word === 'pin' || (pinRequired === null && Boolean(labelled));
}

export function createAccess({ now = () => Date.now() } = {}) {
  const events = createEmitter();
  let pending = null;
  let hint = null; // { pinRequired, at }: the last end that revoked the token
  return {
    get pending() {
      return pending;
    },
    hold({ pin = false } = {}) {
      pending = { pin: Boolean(pin) || Boolean(pending?.pin) };
      events.emit('hold', pending);
    },
    restore() {
      // (A broadcast the player alone decides on — player.js acts only on its own hold — so it reaches a hold main.js never set:
      // the player's `auth` hold, a pending the viewer's Resume cleared. So it does not return early when nothing is pending.)
      pending = null;
      events.emit('restore');
    },
    drop() {
      pending = null;
      events.emit('drop');
    },
    clear() {
      pending = null;
      hint = null;
    },
    /** A session end the server said revoked the token (`tokenRevoked: true`): its `pinRequired` (or null) for main.js. */
    noteEnd(facts) {
      if (facts?.tokenRevoked === true) hint = { pinRequired: typeof facts.pinRequired === 'boolean' ? facts.pinRequired : null, at: now() };
    },
    /** The noted end's `pinRequired` — true / false, or null when none was noted within HINT_MS or it did not say — once. */
    takeHint() {
      const taken = hint && now() - hint.at <= HINT_MS ? hint.pinRequired : null;
      hint = null;
      return taken;
    },
    /** The player asks for access to be renewed now (main.js decides how: `signedOut` — sign-in or the picker, no renewal —
     *  else `pinRequired`, else the profile's cached hasPin). `signedOut` only from an end of this device's own session. */
    require(facts = {}) {
      const signedOut = signedOutOf(facts.signedOut);
      events.emit('require', { pinRequired: signedOut === null && typeof facts.pinRequired === 'boolean' ? facts.pinRequired : null, signedOut });
    },
    on: events.on,
  };
}

export const access = createAccess();
