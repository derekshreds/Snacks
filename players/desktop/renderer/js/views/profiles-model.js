// "Who's watching?" → Manage profiles → Remove, as data. DOM-free; views/profiles.js supplies the
// confirm sheet, the PIN pad and the session.
//
// A PIN profile is only removed from this device with its PIN, as Netflix and Disney+ ask for a locked profile's PIN
// before it can be edited or deleted: otherwise anyone at the picker (where Switch profile leaves the household)
// could remove the adult's profile and its device preferences. The exceptions are the active profile while it is
// unlocked (whoever is using it already got past its PIN) and a signed-out profile (the device holds no sign-in to
// check a PIN with; getting it back needs the password anyway).
//
// Whether it has a PIN is the server's answer at the Remove press, not the label the picker was drawn with: an admin may
// have removed the PIN since (the label would show a pad that any digits satisfy — the server ignores a PIN for a profile
// with none) or set one (the label would remove it without its PIN). deps.readProfile is GET /profiles with the device's refresh token (auth.cjs readProfile): a read that
// mints nothing and leaves the active profile's access alone (verifying a PIN does neither: it activates). It runs beside the
// confirm sheet, only where a PIN could be asked; the label decides only when the server cannot say (fails closed).

import { ASK_WAIT_MS, within, outcomeOf, padOverPending } from '../core/answer-wait.js';

/**
 * True when removing `profile` must ask for its PIN first. `current`: the session's { activeProfileKey, locked }.
 * `listed: false` (the fresh read): the server no longer lets this device use it — any PIN would be refused, so none is asked.
 */
export function removalNeedsPin(profile, current = {}) {
  if (!profile?.hasPin || profile.remembered === false || profile.listed === false) return false;
  const unlockedActive = profile.key === current.activeProfileKey && current.locked !== profile.key;
  return !unlockedActive;
}

/**
 * Confirm, then (when needed) the PIN pad, then remove. The pad's submit removes: a wrong PIN rejects inside the pad
 * (it shakes and stays open) and nothing is removed; cancelling the pad removes nothing.
 *   deps.current()                  the session's current state
 *   deps.confirm(profile)           → Promise<boolean>
 *   deps.readProfile(key)           → Promise<facts | null> (the server's list now; null when it cannot say)
 *   deps.askPin(profile, submit, leave, dismissible) → Promise<boolean> (true once submit resolved; false: cancelled, left, or
 *                                   dismissed — `dismissible(close)` hands the model the pad's close)
 *   deps.forget(key, { pin }?)      → Promise
 * Resolves 'removed' | 'removed-signed-out' (removed after the pad's PIN met a 401: the sign-in ended) | 'cancelled'; rejects
 * with forget's error on the path without a PIN.
 *
 * The pad is never a dead end: a PIN answered 403 forbidden (this device may no longer use the
 * profile — the shell has already dropped it) or 401 needs_auth (its sign-in ended) cannot be mended by any PIN, and no PIN
 * is needed any more (nothing to check one with; the device cannot use the profile) — the pad closes (`leave`) and the
 * removal the user confirmed goes on without a PIN. A wrong PIN still stays on the pad.
 */
export async function removeProfile(profile, { current, confirm, readProfile, askPin, forget }) {
  const mayAsk = typeof readProfile === 'function' && removalNeedsPin({ ...profile, hasPin: true }, current());
  const reading = mayAsk ? Promise.resolve().then(() => readProfile(profile.key)).catch(() => null) : null;
  if (!(await confirm(profile))) return 'cancelled';
  // The read is waited for at most ASK_WAIT_MS after the confirm (on a silent server it would take its own 4 s bound, plus
  // 4 s per re-list in flight before it, with only the tile's spinner on screen).
  // Unanswered by then, the cached label decides (fails closed: a PIN profile gets its pad) and the read still out is followed.
  const early = reading ? await within(outcomeOf(reading), ASK_WAIT_MS) : null;
  const late = reading && !early ? reading : null;
  const facts = early?.ok ? early.value : null;
  const target = facts && typeof facts === 'object' ? { ...profile, ...facts } : profile;
  if (removalNeedsPin(target, current())) {
    let refused = null;
    const leave = (error) => {
      if (error?.code !== 'forbidden' && error?.code !== 'needs_auth') return false;
      refused = error;
      return true;
    };
    // The read still out (`late`): no PIN goes anywhere before it answers — "no PIN needed" (removed / unlisted / signed out)
    // removes without one (nothing minted, the active profile's access untouched), else the PIN is checked as before; and a pad
    // nobody has typed into is dismissed when the read says no PIN is needed (answer-wait.js padOverPending).
    let dismissed = false;
    const noPinNeeded = (outcome) => {
      const value = outcome?.ok ? outcome.value : null;
      return Boolean(value && typeof value === 'object') && !removalNeedsPin({ ...profile, ...value }, current());
    };
    const held = late ? padOverPending(outcomeOf(late), {
      decide: (outcome) => (noPinNeeded(outcome) ? 'in' : 'pin'),
      send: (pin) => forget(profile.key, { pin }),
      admit: () => forget(profile.key),
    }) : null;
    const follow = held ? (close) => held.follow({ dismiss: () => { dismissed = true; close(); }, leave: () => false }) : undefined;
    const unlocked = await askPin(target, held ? held.submit : (pin) => forget(profile.key, { pin }), leave, follow);
    if (!unlocked) held?.cancel(); // (the pad closed: a PIN typed on it and held for the read dies with it, never sent later)
    if (unlocked) return 'removed';
    if (!refused && !dismissed) return 'cancelled';
    await forget(profile.key);
    // A 401 on the pad (its sign-in ended — a device end): the removal is done, then the user goes where a pick answered 401 goes —
    // sign-in with the device-end word (views/profiles.js).
    return refused?.code === 'needs_auth' ? 'removed-signed-out' : 'removed';
  }
  await forget(profile.key);
  return 'removed';
}
