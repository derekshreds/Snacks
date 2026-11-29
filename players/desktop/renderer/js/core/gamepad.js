// Game controllers as TV remotes (ported from the previous player's remote-nav.mjs): while TV mode is
// on and a pad is connected, the D-pad / left stick move focus, A is OK, B is Back and Start is
// play/pause. Buttons become synthetic key events on the focused element, so keys.js arbitration,
// spatial navigation, the player keymap and TV long-press OK all behave exactly as with a remote.
//
//   installGamepad({ isTvMode })
// Polls with requestAnimationFrame only while a pad is connected and the window is visible.

const BUTTONS = [
  [12, 'ArrowUp'], [13, 'ArrowDown'], [14, 'ArrowLeft'], [15, 'ArrowRight'],
  [0, 'Enter'], [1, 'Escape'], [9, 'MediaPlayPause'],
];
const STICK_THRESHOLD = 0.6;
// Held direction: first repeat after 300 ms, then every 120 ms, accelerating
// linearly to 70 ms between 1 s and 2 s of hold. The move scheduler's caps still apply on top.
export const FIRST_REPEAT_MS = 300;
const REPEAT_SLOW_MS = 120;
const REPEAT_FAST_MS = 70;
const ACCELERATE_FROM_MS = 1000;
const ACCELERATE_TO_MS = 2000;

/** Pure: the gap before the next synthetic repeat, after the direction has been held `heldMs`. */
export function repeatInterval(heldMs) {
  if (heldMs <= ACCELERATE_FROM_MS) return REPEAT_SLOW_MS;
  if (heldMs >= ACCELERATE_TO_MS) return REPEAT_FAST_MS;
  const t = (heldMs - ACCELERATE_FROM_MS) / (ACCELERATE_TO_MS - ACCELERATE_FROM_MS);
  return Math.round(REPEAT_SLOW_MS + (REPEAT_FAST_MS - REPEAT_SLOW_MS) * t);
}

/** Pure: which logical key a pad state presses (D-pad and buttons first, then the left stick). */
export function pressedKey(pad, threshold = STICK_THRESHOLD) {
  for (const [index, key] of BUTTONS) if (pad.buttons?.[index]?.pressed) return key;
  const [x = 0, y = 0] = pad.axes ?? [];
  if (Math.abs(x) < threshold && Math.abs(y) < threshold) return null;
  if (Math.abs(x) > Math.abs(y)) return x > 0 ? 'ArrowRight' : 'ArrowLeft';
  return y > 0 ? 'ArrowDown' : 'ArrowUp';
}

function send(type, key, repeat = false) {
  const target = document.activeElement ?? document.body;
  const event = new KeyboardEvent(type, { key, code: key, bubbles: true, cancelable: true, repeat });
  target.dispatchEvent(event);
  // Synthetic Enter never activates a button or link by itself: click when no handler took it
  // (keys.js holds Enter on [data-context] for long-press and prevents default; it clicks on keyup).
  if (type === 'keydown' && key === 'Enter' && !repeat && !event.defaultPrevented) target.click?.();
}

export function installGamepad({ isTvMode, win = window } = {}) {
  if (typeof win.navigator?.getGamepads !== 'function') return () => {};
  let polling = false;
  let held = null; // { key, next, since }

  function release() {
    if (held) send('keyup', held.key);
    held = null;
  }

  function loop() {
    const pads = [...(win.navigator.getGamepads() ?? [])].filter(Boolean);
    if (!pads.length) {
      release();
      polling = false;
      return;
    }
    if (isTvMode() && !win.document.hidden) {
      const key = pressedKey(pads[0]);
      const now = performance.now();
      if (!key) {
        release();
      } else if (!held || held.key !== key) {
        release();
        send('keydown', key);
        held = { key, next: now + FIRST_REPEAT_MS, since: now };
      } else if (key.startsWith('Arrow') && now >= held.next) {
        send('keydown', key, true);
        held.next = now + repeatInterval(now - held.since);
      }
    } else {
      release();
    }
    win.requestAnimationFrame(loop);
  }

  function start() {
    if (polling) return;
    polling = true;
    win.requestAnimationFrame(loop);
  }

  win.addEventListener('gamepadconnected', start);
  if ([...(win.navigator.getGamepads() ?? [])].some(Boolean)) start();
  return () => win.removeEventListener('gamepadconnected', start);
}
