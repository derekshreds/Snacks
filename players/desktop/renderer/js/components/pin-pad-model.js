// PIN pad state (components/pin-pad.js), DOM-free (tests/renderer/pin-pad-model.test.mjs).
//
// The pad's keys never leave the focus order: a key that cannot act right now (a digit while the pad is full or
// locked, Delete with nothing typed, Unlock before the minimum length) is *inactive* — dimmed and ignored, but
// still focusable — so the remote's 3 × 4 grid stays a real grid and a wrong PIN never drops focus to <body>
// (a `disabled` button loses focus). While a submit is in flight every key is ignored without dimming.
//
//   let pin = createPinState({ length })  (length: the PIN's length when the server knows it, else null)
//   pin = press(pin, '4', now)            erase(pin)            canSubmit(pin, now)       complete(pin)
//   pin = submitted(pin)                  pin = failed(pin, error, now)       pin = tick(pin, now)
//   keyStates(pin, now) → { digit, erase, submit }   each { inactive (ignored), dim (drawn inactive) }
// With a known length the pad takes no more digits than the PIN has and unlocks as the last one is typed (complete):
// it has no Unlock key. Without one (a PIN set before the server kept its length) Unlock submits, as before.
//   lockSeconds(pin, now) → whole seconds left in a lockout (0 when not locked)

export const PIN_MIN = 4;
export const PIN_MAX = 8;

export const PIN_MESSAGES = Object.freeze({
  wrong: 'That PIN didn’t match. Try again.',
  locked: 'Too many tries.',
  failed: 'Couldn’t unlock this profile.',
});

/** A PIN length the pad can trust (4–8), else null. */
export function pinLengthOf(value) {
  return Number.isSafeInteger(value) && value >= PIN_MIN && value <= PIN_MAX ? value : null;
}

export function createPinState({ length = null } = {}) {
  return { digits: '', message: '', busy: false, lockedUntil: 0, length: pinLengthOf(length), misses: 0 };
}

/** The most digits the pad takes: the PIN's own length when known. */
const maxDigits = (state) => state.length ?? PIN_MAX;

/** Every digit of a PIN of known length is in: the pad submits by itself. */
export function complete(state) {
  return state.length !== null && state.length !== undefined && state.digits.length === state.length;
}

export const isLocked = (state, now) => now < state.lockedUntil;

/** Whole seconds left in a lockout, rounded up (the countdown shows 0:01 until it ends), 0 when not locked. */
export function lockSeconds(state, now) {
  return isLocked(state, now) ? Math.ceil((state.lockedUntil - now) / 1000) : 0;
}

export function press(state, digit, now) {
  if (!/^[0-9]$/.test(digit) || state.busy || isLocked(state, now) || state.digits.length >= maxDigits(state)) return state;
  // Typing again after a miss clears its message (no digit is taken while locked, so a lockout's message stays).
  return { ...state, digits: state.digits + digit, message: '' };
}

export function erase(state) {
  if (state.busy || !state.digits) return state;
  return { ...state, digits: state.digits.slice(0, -1) };
}

export function canSubmit(state, now) {
  const enough = state.length ? state.digits.length === state.length : state.digits.length >= PIN_MIN;
  return !state.busy && !isLocked(state, now) && enough;
}

export function submitted(state) {
  return { ...state, busy: true };
}

/**
 * A submit failed. A lockout (pin_invalid / pin_required with retryAfterSeconds, or the device's 429
 * too_many_attempts) locks the pad and counts down; a plain miss says so; anything else shows the server's message.
 */
export function failed(state, error, now) {
  // Two misses in a row at a known length: the PIN may have been changed to another length since this device learnt it, so
  // the pad takes any 4–8 digits and Unlock again (one typo keeps the pad unlocking at the last digit).
  const miss = error?.code === 'pin_invalid' || error?.code === 'pin_required';
  const misses = miss ? (state.misses ?? 0) + 1 : state.misses ?? 0;
  const length = state.length && misses >= 2 ? null : state.length;
  const next = { ...state, digits: '', busy: false, misses, length };
  const seconds = Number(error?.retryAfterSeconds);
  if (Number.isFinite(seconds) && seconds > 0) return { ...next, lockedUntil: now + seconds * 1000, message: PIN_MESSAGES.locked };
  if (error?.code === 'pin_invalid' || error?.code === 'pin_required') return { ...next, message: PIN_MESSAGES.wrong };
  return { ...next, message: error?.message || PIN_MESSAGES.failed };
}

/** The clock moved: a lockout that has ended clears its message. */
export function tick(state, now) {
  if (state.lockedUntil && !isLocked(state, now)) return { ...state, lockedUntil: 0, message: state.message === PIN_MESSAGES.locked ? '' : state.message };
  return state;
}

/** Which keys act right now (`inactive`) and which are drawn inactive (`dim`; never just because a submit is in flight). */
export function keyStates(state, now) {
  const locked = isLocked(state, now);
  const digitDim = locked || state.digits.length >= maxDigits(state);
  const eraseDim = !state.digits;
  const submitDim = locked || state.digits.length < PIN_MIN;
  return {
    digit: { dim: digitDim, inactive: digitDim || state.busy },
    erase: { dim: eraseDim, inactive: eraseDim || state.busy },
    submit: { dim: submitDim, inactive: submitDim || state.busy },
  };
}
