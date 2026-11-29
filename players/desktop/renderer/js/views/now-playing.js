// #/now-playing — the full-screen music player (route chrome 'bare': no top bar, no dock).
//   ?queue=1 opens the queue panel; otherwise it opens as the user last left it (wide screens
//   default to open). Back / Esc / the chevron close it (history back, or Music when deep-linked).
//
// Keys (only while this view is on top; never on text fields, sliders handle Left/Right):
//   Space / K play-pause · J / L −10 s / +10 s · N next · P previous · S shuffle · R repeat
//   M mute · Q queue panel. Bare arrows are spatial navigation (TV remote): the component's zones carry
//   the overrides that cross between the player controls and the queue panel.

import { html } from '../core/render.js';
import { music } from '../music/player.js';
import '../components/now-playing.js';

const QUEUE_PREF = 'snacks.music.nowPlayingQueue';

function rememberedQueueOpen() {
  try {
    const value = localStorage.getItem(QUEUE_PREF);
    if (value === '1') return true;
    if (value === '0') return false;
  } catch {
    /* storage unavailable */
  }
  return window.innerWidth >= 1400;
}

function rememberQueueOpen(open) {
  try {
    localStorage.setItem(QUEUE_PREF, open ? '1' : '0');
  } catch {
    /* ignore */
  }
}

function draw(ctx) {
  ctx.render(html`<snacks-now-playing .queueOpen=${ctx.state.queueOpen}
      .onClose=${() => close(ctx)} .onToggleQueue=${() => toggleQueue(ctx)}></snacks-now-playing>`);
}

function toggleQueue(ctx) {
  ctx.state.queueOpen = !ctx.state.queueOpen;
  rememberQueueOpen(ctx.state.queueOpen);
  draw(ctx);
}

/** History back when we came from somewhere in the app; Music when opened directly. */
function close(ctx) {
  if (ctx.route.idx > 0) ctx.back();
  else ctx.navigate('/music', { replace: true });
}

export default {
  title: 'Now Playing',

  mount(ctx) {
    ctx.state = { queueOpen: ctx.query.queue === '1' ? true : rememberedQueueOpen() };
    draw(ctx);
  },

  update(ctx) {
    if (ctx.query.queue === '1') ctx.state.queueOpen = true;
    draw(ctx);
    return true;
  },

  onBack(ctx) {
    close(ctx);
    return true;
  },

  onKey(event, ctx) {
    if (event.metaKey || event.ctrlKey || event.altKey) return false;
    switch (event.key) {
      case ' ':
      case 'k':
      case 'K':
        if (event.repeat) return true;
        music.toggle();
        return true;
      case 'j':
      case 'J':
        music.seekBy(-10);
        return true;
      case 'l':
      case 'L':
        music.seekBy(10);
        return true;
      case 'n':
      case 'N':
        music.next();
        return true;
      case 'p':
      case 'P':
        music.previous();
        return true;
      case 's':
      case 'S':
        music.toggleShuffle();
        return true;
      case 'r':
      case 'R':
        music.cycleRepeat();
        return true;
      case 'm':
      case 'M':
        music.setMuted(!music.muted);
        return true;
      case 'q':
      case 'Q':
        toggleQueue(ctx);
        return true;
      default:
        return false;
    }
  },
};
