// Player keyboard / remote map. DOM-free, unit-tested.
//
// keys.js hands the player layer every keydown first; returning an action here means "handled"
// (keys.js then calls preventDefault, so a focused button is never activated by Space).
// Returning null lets the default happen: Enter activates the focused control, arrows move focus
// between controls (TV), Tab moves focus.
//
// ctx: {
//   tv: boolean,               TV mode (remote)
//   controlsVisible: boolean,
//   blocking: boolean,         an error / stream-limit / "Are you still watching?" card is up: keys
//                              belong to its buttons (only F and I still work)
//   focus: 'stage'             nothing in the chrome is focused
//        | 'scrubber' | 'volume'
//        | 'control'           a chrome button (top bar / control row / stats close)
//        | 'card'              a button on the Up Next card (several buttons side by side)
//        | 'pill'              Skip Intro / Skip Credits (a single button)
//        | 'dialog'            a button on a blocking card
// }
// Actions: toggle | showControls | scrub:-1 | scrub:1 | seek:-10 | seek:10 | volume:1 | volume:-1 |
//          mute | fullscreen | subtitles | next | stats | tracks | percent:N | speed:1 | speed:-1

const BUTTON_FOCUS = new Set(['control', 'card', 'pill', 'dialog']);

export function playerAction(event, ctx) {
  const { key } = event;
  if (event.metaKey || event.ctrlKey || event.altKey) return null; // app/OS shortcuts pass through
  const lower = key.length === 1 ? key.toLowerCase() : key;
  const { tv = false, controlsVisible = false, blocking = false } = ctx;
  const focus = ctx.focus ?? 'stage';

  if (blocking) {
    if (lower === 'f') return 'fullscreen';
    if (lower === 'i') return 'stats';
    return null;
  }

  switch (lower) {
    case ' ':
    case 'k':
      return 'toggle';
    case 'Enter':
      if (BUTTON_FOCUS.has(focus)) return null; // activate the focused button
      if (tv && !controlsVisible) return 'showControls'; // OK on a hidden UI brings it up
      return 'toggle';
    case 'ArrowLeft':
    case 'ArrowRight': {
      const dir = lower === 'ArrowLeft' ? -1 : 1;
      if (focus === 'volume') return dir < 0 ? 'volume:-1' : 'volume:1';
      // TV: with the controls up (or on the Up Next card), arrows move between buttons.
      if (tv && (focus === 'card' || (controlsVisible && focus === 'control'))) return null;
      // Desktop: arrows always seek, whatever is focused.
      return dir < 0 ? 'scrub:-1' : 'scrub:1';
    }
    case 'ArrowUp':
    case 'ArrowDown': {
      const up = lower === 'ArrowUp';
      if (tv) {
        if (!controlsVisible && focus !== 'card') return up ? 'tracks' : 'showControls';
        return null; // spatial navigation inside the controls
      }
      return up ? 'volume:1' : 'volume:-1';
    }
    case 'j':
      return 'seek:-10';
    case 'l':
      return 'seek:10';
    case 'm':
      return 'mute';
    case 'f':
      return 'fullscreen';
    case 'c':
      return 'subtitles';
    case 'n':
      return 'next';
    case 'i':
      return 'stats';
    case '<':
      return 'speed:-1';
    case '>':
      return 'speed:1';
    default:
      if (/^[0-9]$/.test(key)) return `percent:${Number(key) * 10}`;
      return null;
  }
}
