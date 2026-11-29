// Sign-in step decisions, as data. DOM-free; views/connect.js renders them.
//
// "Who's watching?" sends a signed-out profile to sign-in with ?profile=<key>. That profile's user name is known to the
// shell (signInHint), so the form starts filled in and focused on Password: one field to type, which matters most
// with a TV remote (OK on Password opens the on-screen keyboard there).

/** The field that takes the initial focus: Password for a returning profile, else User name. */
export function signInAutofocus(returning) {
  return returning ? 'password' : 'username';
}

/** The user name to show once the shell's hint arrives: the hint fills an empty field only, never what was typed. */
export function prefillUsername(hint, typed = '') {
  if (typed) return typed;
  const name = typeof hint?.username === 'string' ? hint.username.trim() : '';
  return name && name.length <= 64 && !/[\u0000-\u001f\u007f]/.test(name) ? name : '';
}

/** The app's one device-end word (main.js endAccess): one event, so one string wherever it is shown. */
export const DEVICE_END_WORD = 'Your session on this device ended. Sign in again to continue.';

/**
 * What a hand-off to sign-in says (`reason` from the route): `expired` — this device's sign-in ended — the device-end word as a
 * NEUTRAL notice, not a field error (as an error it would show the red alert and mark the untouched password field invalid
 * and red before anything was typed). → the notice, or null. Never an
 * error: a field is marked invalid only by a sign-in that failed.
 */
export function handOffNotice(reason) {
  return reason === 'expired' ? DEVICE_END_WORD : null;
}
