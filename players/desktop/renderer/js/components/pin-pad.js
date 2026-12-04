// PIN pad for PIN-protected profiles (4–8 digits). Hardware digits, Backspace and Enter work, and
// the on-screen keys are a 3×4 grid zone for the remote. When the profile carries its PIN's length (pinLength), the
// pad unlocks as the last digit goes in, by keyboard or by key, and has no Unlock key; without it, Unlock / Enter submit.
//
//   const pin = openPinPad({
//     profile,                                   // { displayName, avatar, pinLength? }
//     submit: (digits) => session.activate(profile.key, digits),  // resolve = unlocked; reject ShellError
//   });
//   await pin.closed → true when unlocked, false when cancelled
// Errors: pin_invalid shakes the dots and says so; retryAfterSeconds (a PIN lockout or 429 too_many_attempts)
// locks the pad with a countdown. State and key rules: components/pin-pad-model.js.
// `leave(error)` → true: a failure no PIN can mend (the device's sign-in ended: needs_auth; the device may no longer use the
// profile: forbidden) closes the pad (closed → false) instead of showing it there — the caller takes the user where it can
// ("Sign in again to use this profile." on a pad that stayed up would be a dead end). A pad closed while its submit was
// out shows nothing of the answer.
//
// Look (the key recipe): resting platter circles, the white platter on the current key, pressed 0.94. Unlock is the
// pad's primary: a brighter resting platter, never white unless it is current (one white key, ever). Keys that
// cannot act are dimmed but stay focusable (aria-disabled), so focus never drops to <body> after a miss. The
// sheet is washed in the profile's own colour, the light the picker's tile carried.

import { html, nothing } from '../core/render.js';
import { safeColor } from '../core/images.js';
import { formatClock } from '../core/format.js';
import { openSheet } from './sheet.js';
import { avatar } from './avatar.js';
import { icon } from './icons.js';
import {
  createPinState, press as pressDigit, erase as eraseDigit, canSubmit, complete, submitted, failed, tick, keyStates, lockSeconds, PIN_MIN,
} from './pin-pad-model.js';

// After a PIN of known length unlocks on its last digit, an Enter pressed out of habit lands on whatever the app shows next
// (Home's lit title would play or open): it is swallowed for this long after the pad closes.
const ENTER_GRACE_MS = 600;

/** Swallows the next Enter (not a held repeat) for `ms`: ahead of the app's own key handling (capture, default prevented). */
function swallowEnter(ms) {
  const until = performance.now() + ms;
  const stop = () => window.removeEventListener('keydown', eat, true);
  function eat(event) {
    if (performance.now() > until) return stop();
    if (event.key !== 'Enter') return;
    event.preventDefault();
    event.stopPropagation();
    stop();
  }
  window.addEventListener('keydown', eat, true);
  setTimeout(stop, ms);
}

export function openPinPad({ profile, submit, leave = null, title = null, prompt = 'Enter your PIN', container, priority } = {}) {
  let pin = createPinState({ length: profile?.pinLength });
  let lockTimer = null;
  let shakeToken = 0;
  let unlocked = false;
  // Typed on a hardware keyboard → Enter submits. With a remote, OK presses the focused key instead.
  let typed = false;

  const now = () => Date.now();

  /** A miss: the dots shake (restarted on the next frame, so a second miss shakes again) and the message shows. */
  function shake() {
    shakeToken += 1;
    const pad = sheet.element?.querySelector('.pin-pad');
    if (!pad) return;
    pad.removeAttribute('data-error');
    requestAnimationFrame(() => pad.setAttribute('data-error', String(shakeToken)));
  }

  // One timer while locked: the countdown redraws each second and the keys come back when it ends.
  function watchLock() {
    clearInterval(lockTimer);
    if (!lockSeconds(pin, now())) return;
    lockTimer = setInterval(() => {
      pin = tick(pin, now());
      if (!lockSeconds(pin, now())) clearInterval(lockTimer);
      sheet.update();
    }, 1000);
  }

  async function confirm({ auto = false } = {}) {
    if (!canSubmit(pin, now())) return;
    const digits = pin.digits;
    pin = submitted(pin);
    sheet.update();
    try {
      await submit(digits);
      unlocked = true;
      sheet.close(true);
      if (auto) swallowEnter(ENTER_GRACE_MS);
    } catch (failure) {
      if (!sheet.isOpen) return; // closed meanwhile (the user was taken elsewhere)
      if (leave?.(failure) === true) {
        sheet.close(false);
        return;
      }
      pin = failed(pin, failure, now());
      sheet.update();
      watchLock();
      shake();
    }
  }

  function press(digit) {
    const before = pin;
    pin = pressDigit(pin, digit, now());
    sheet.update();
    // The last digit of a PIN of known length: it unlocks at once (one try per whole PIN, as Unlock was).
    if (pin !== before && complete(pin)) confirm({ auto: true });
  }

  function erase() {
    pin = eraseDigit(pin);
    sheet.update();
  }

  const key = (label, onClick, { className = '', aria, state, entry = false } = {}) =>
    html`<button class="pin-key ${className}" data-look="platter" aria-label=${aria ?? label} aria-disabled=${state.dim ? 'true' : 'false'}
      ?data-focus-entry=${entry} data-focus-key=${`pin:${aria ?? label}`} @click=${() => { if (!state.inactive) onClick(); }}>${label}</button>`;

  const sheet = openSheet({
    title: title ?? '',
    label: `PIN for ${profile?.displayName ?? 'profile'}`,
    size: 'sm',
    container,
    priority,
    className: 'sheet--pin',
    vars: { '--profile-color': safeColor(profile?.avatar?.color) },
    onClose: () => clearInterval(lockTimer),
    onKey(event, info) {
      if (/^[0-9]$/.test(info.key)) {
        typed = true;
        press(info.key);
        return true;
      }
      // keys.js reports Backspace outside text fields as the logical 'Back'; on the pad it erases a
      // digit (Escape / the remote's Back still dismiss the sheet).
      if (event.key === 'Backspace' || info.key === 'Delete') {
        erase();
        return true;
      }
      if (info.key === 'Enter' && (typed || !document.activeElement?.classList.contains('pin-key'))) {
        confirm();
        return true;
      }
      if (info.key.startsWith('Arrow')) typed = false;
      return false;
    },
    render: () => {
      const at = now();
      const keys = keyStates(pin, at);
      const seconds = lockSeconds(pin, at);
      const dots = pin.length ?? Math.max(PIN_MIN, pin.digits.length);
      return html`<div class="pin-pad" aria-busy=${pin.busy ? 'true' : 'false'} ?data-locked=${seconds > 0}>
        <div class="pin-pad-header">
          ${profile ? html`<span class="pin-pad-avatar">${avatar(profile, { size: 'lg' })}</span>` : icon('lock')}
          ${profile ? html`<div class="pin-pad-name">${profile.displayName}</div>` : nothing}
          <div class="pin-pad-prompt">${prompt}</div>
        </div>
        <div class="pin-dots" role="img" aria-label="${pin.digits.length} digits entered">
          ${Array.from({ length: dots }, (_, index) => html`<span class="pin-dot" ?data-filled=${index < pin.digits.length}></span>`)}
        </div>
        <div class="pin-status">
          <div class="pin-message" role="alert">${pin.message}</div>
          <!-- The countdown is not a live region: the alert above is announced once, not every second. -->
          ${seconds ? html`<div class="pin-countdown">Try again in <span class="tabular">${formatClock(seconds)}</span></div>` : nothing}
        </div>
        <!-- A PIN of known length: [ (empty) 0 ⌫ ], moved through by position (the empty cell would put a column count off by
             one); otherwise [ ⌫ 0 Unlock ] by columns. -->
        <div class="pin-keys" data-focus-zone="grid" data-focus-cols=${pin.length ? nothing : '3'} data-focus-zone-key="pin-pad" data-focus-memory="off">
          ${['1', '2', '3', '4', '5', '6', '7', '8', '9'].map((digit) => key(digit, () => press(digit), { state: keys.digit, entry: digit === '1' }))}
          ${pin.length ? html`<span class="pin-key-gap" aria-hidden="true">${pin.busy ? html`<span class="spinner"></span>` : nothing}</span>`
            : key(icon('backspace'), erase, { className: 'pin-key--quiet', aria: 'Delete', state: keys.erase })}
          ${key('0', () => press('0'), { state: keys.digit })}
          ${pin.length ? key(icon('backspace'), erase, { className: 'pin-key--quiet', aria: 'Delete', state: keys.erase })
            : key(pin.busy ? html`<span class="spinner"></span>` : icon('arrow-right'), confirm, { className: 'pin-key--ok', aria: 'Unlock', state: keys.submit })}
        </div>
      </div>`;
    },
    initialFocus: (element) => element?.querySelector('.pin-key'),
  });

  return { closed: sheet.closed.then(() => unlocked), close: () => sheet.close(false) };
}
