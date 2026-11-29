// <snacks-queue-panel>: the Now Playing queue (windowed, targeted updates).
//
// - "Now playing" (the current entry) plus "Up next" (upcoming entries). Only the rows inside the
//   panel's own scroll viewport (+ overscan) are in the DOM; rows have a fixed height
//   (--queue-row-h) and are placed with a transform from their index, so a queue of thousands
//   costs the same as a queue of ten. Re-renders only on queue/track changes, never on time.
// - Reorder: drag a row (pointer), Alt+↑/↓ (keyboard), or the long-press-OK menu (TV).
//   Remove: the row's × (on the lit row), Delete/Backspace, or the menu.
// - Keys are handled on the list itself (roving tabindex, preventDefault), so keys.js's spatial
//   navigation only takes over when focus leaves the list (Up from the first row, Left/Right).
//   ↑/↓ go through a move scheduler with the column caps: one move per frame, held keys
//   capped at 12 → 18 rows/s, nothing after key-up; the list scrolls by a spring (the target row plus
//   one neighbour in view, three under a held key), never by jumps.
// - Focus look (the list-row look): one row fill (.queue-highlight) slides to the lit row by the
//   same index maths as the rows (transform only). The lit row is the one holding the current item
//   (the row, or its × under the pointer). With the pointer, the roving tabindex follows the hovered
//   row, so the engine makes it current like any other control (one highlight, never a hover look).

import { Component, defineComponent, html, nothing, repeat, vars } from '../core/render.js';
import { formatClock, formatDuration, formatCount, keyNames } from '../core/format.js';
import { session } from '../core/session.js';
import { pickArtwork } from '../core/images.js';
import { currentElement, onCurrentChange, setCurrent } from '../core/focus.js';
import { createMoveScheduler, CAPS } from '../core/move-scheduler.js';
import { createElementScrollTween, TAU } from '../core/motion.js';
import { music } from '../music/player.js';
import { queueRevealTop } from '../views/music-model.js';
import { openMenu } from './menu.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';
import { equalizer } from './album-card.js';
import { visibleRange, dragSlot } from '../music/layout.js';

export { visibleRange, dragSlot };

const DRAG_THRESHOLD = 5; // px of vertical movement before a press becomes a drag

function byline(track) {
  return track.artistName || track.grandparent?.title || '';
}

const pointerInput = () => document.documentElement.dataset.input === 'pointer';

class SnacksQueuePanel extends Component {
  #rowHeight = 0;
  #viewport = 0;
  #scrollTop = 0;
  #focusPos = 0; // roving tabindex position within "Up next"
  #focusPending = false;
  #drag = null; // { key, from, to, started, startY, clientY, startScroll, pointerId, dy, row }
  #resize = null;
  #autoScroll = 0;
  #tween = null;
  #scheduler = createMoveScheduler({ commit: (direction, info) => this.#step(direction, info), capFor: () => CAPS.column });

  connected() {
    this.classList.add('queue-panel');
    this.subscribe(music, (reasons) => {
      if (reasons.has('queue') || reasons.has('track')) this.requestUpdate();
    });
    this.onCleanup(onCurrentChange(() => this.#paintHighlight()));
    this.#resize = new ResizeObserver(() => this.#measure());
    this.onCleanup(() => {
      this.#resize.disconnect();
      this.#scheduler.cancel();
      this.#tween?.stop();
      cancelAnimationFrame(this.#autoScroll);
    });
  }

  get #total() {
    const { index, length } = music.queue;
    return Math.max(0, length - index - 1);
  }

  #entryAt(position) {
    const { entries, index } = music.queue;
    return entries[index + 1 + position] ?? null;
  }

  #scroller() {
    return this.querySelector('.queue-scroll');
  }

  /** The spring for the current scroller (a new list element gets a new one). */
  #scrollTween() {
    const scroller = this.#scroller();
    if (!scroller) return null;
    if (this.#tween?.element !== scroller) {
      this.#tween?.stop();
      this.#tween = createElementScrollTween(scroller);
    }
    return this.#tween;
  }

  #measure() {
    const probe = this.querySelector('.queue-measure');
    const scroller = this.#scroller();
    const rowHeight = probe?.getBoundingClientRect().height ?? 0;
    const viewport = scroller?.clientHeight ?? 0;
    if (rowHeight !== this.#rowHeight || viewport !== this.#viewport) {
      this.#rowHeight = rowHeight;
      this.#viewport = viewport;
      this.requestUpdate();
    }
  }

  #onScroll(event) {
    this.#scrollTop = event.currentTarget.scrollTop;
    const [start, end] = visibleRange(this.#scrollTop, this.#viewport, this.#rowHeight, this.#total);
    if (start !== this.#rendered[0] || end !== this.#rendered[1]) this.requestUpdate();
  }

  #rendered = [0, 0];

  // ---- Keyboard (roving focus inside the list) ------------------------------------------------

  /** Scrolls (spring) so row `position` and one neighbour in the direction of travel are in view. */
  #reveal(position, { direction = 0, repeat = false } = {}) {
    const tween = this.#scrollTween();
    if (!tween || !this.#rowHeight) return;
    const top = queueRevealTop({
      index: position, direction, ahead: repeat ? 3 : 1, rowHeight: this.#rowHeight, viewportHeight: tween.element.clientHeight, scrollTop: tween.target, total: this.#total,
    });
    tween.to(top, { tau: repeat ? TAU.scrollRepeat : TAU.scroll });
  }

  #focusRow(position, { direction = 0, repeat = false } = {}) {
    const total = this.#total;
    if (!total) return;
    this.#focusPos = Math.max(0, Math.min(total - 1, position));
    this.#reveal(this.#focusPos, { direction, repeat });
    this.#focusPending = true;
    this.requestUpdate();
  }

  /** One scheduled ↑/↓ step (the scheduler caps held keys and drops the pending step on key-up). */
  #step(direction, { repeat = false } = {}) {
    const total = this.#total;
    const delta = direction === 'down' ? 1 : -1;
    const next = Math.max(0, Math.min(total - 1, this.#focusPos + delta));
    if (next !== this.#focusPos) this.#focusRow(next, { direction: delta, repeat });
  }

  /** A row got focus (Tab, spatial navigation, a step): remember it and keep it in view (not under the pointer). */
  #onRowFocus(position) {
    this.#focusPos = position;
    if (!pointerInput()) this.#reveal(position);
  }

  /**
   * The pointer entered a row: the roving tabindex and the current item move there in this same task (before the
   * engine's own pointer handling sees a row it could not focus), so the row fill slides from row to row instead
   * of fading out and back in. DOM focus follows without scrolling, as the engine's hover does.
   */
  #onRowPointer(position, row) {
    if (!pointerInput() || this.#drag?.started || position === this.#focusPos) return;
    this.#focusPos = position;
    row.tabIndex = 0;
    setCurrent(row, { source: 'pointer' });
    row.focus({ preventScroll: true });
    this.requestUpdate();
  }

  #onListKey(event) {
    const row = event.target.closest?.('.queue-row');
    if (!row || event.metaKey || event.ctrlKey) return;
    const position = Number(row.dataset.pos);
    const entry = this.#entryAt(position);
    if (!entry) return;
    const total = this.#total;
    const handled = () => {
      event.preventDefault();
      event.stopPropagation();
    };
    switch (event.key) {
      case 'ArrowDown':
        if (event.altKey) {
          if (position < total - 1 && !event.repeat) {
            music.move(entry.key, position + 1);
            this.#announce(`Moved down to ${position + 2} of ${total}`);
            this.#focusRow(position + 1, { direction: 1 });
          }
          handled();
        } else if (position < total - 1) {
          this.#scheduler.request('down', { repeat: event.repeat, t: event.timeStamp });
          handled();
        }
        break;
      case 'ArrowUp':
        if (event.altKey) {
          if (position > 0 && !event.repeat) {
            music.move(entry.key, position - 1);
            this.#announce(`Moved up to ${position} of ${total}`);
            this.#focusRow(position - 1, { direction: -1 });
          }
          handled();
        } else if (position > 0) {
          this.#scheduler.request('up', { repeat: event.repeat, t: event.timeStamp });
          handled();
        }
        // At the first row, Up leaves the list (spatial navigation).
        break;
      case 'Home':
        this.#focusRow(0, { direction: -1 });
        handled();
        break;
      case 'End':
        this.#focusRow(total - 1, { direction: 1 });
        handled();
        break;
      case 'Delete':
      case 'Backspace':
        if (event.repeat) break;
        music.remove(entry.key);
        this.#announce(`Removed ${entry.track.title}`);
        this.#focusRow(Math.min(position, total - 2));
        handled();
        break;
      case 'Enter':
        // (Space stays play/pause, handled by the Now Playing view.)
        if (event.repeat) break;
        if (document.documentElement.hasAttribute('data-tv')) break; // OK activates on key-up, long-press OK is keys.js's
        music.jump(entry.key);
        handled();
        break;
      default:
        break;
    }
  }

  #onListKeyUp(event) {
    if (event.key === 'ArrowDown') this.#scheduler.release('down');
    else if (event.key === 'ArrowUp') this.#scheduler.release('up');
  }

  #announce(text) {
    const live = this.querySelector('.queue-live');
    if (live) live.textContent = text;
  }

  #openRowMenu(entry, position, anchor) {
    const total = this.#total;
    openMenu({
      anchor,
      label: entry.track.title,
      header: html`<div class="menu-header"><div class="menu-header-name">${entry.track.title}</div><div class="menu-header-meta">${byline(entry.track)}</div></div>`,
      items: [
        { label: 'Play now', icon: 'play', onSelect: () => music.jump(entry.key) },
        { label: 'Play next', icon: 'next', disabled: position === 0, onSelect: () => music.move(entry.key, 0) },
        { label: 'Move up', icon: 'chevron-up', disabled: position === 0, onSelect: () => { music.move(entry.key, position - 1); this.#focusRow(position - 1, { direction: -1 }); } },
        { label: 'Move down', icon: 'chevron-down', disabled: position >= total - 1, onSelect: () => { music.move(entry.key, position + 1); this.#focusRow(position + 1, { direction: 1 }); } },
        { kind: 'separator' },
        { label: 'Remove from queue', icon: 'remove', danger: true, onSelect: () => { music.remove(entry.key); this.#focusRow(Math.min(position, total - 2)); } },
      ],
      align: 'start',
    });
  }

  // ---- The row fill ----------------------------------------------------------------------------

  /** Places the one row fill on the row that holds the current item (or hides it); transform only. */
  #paintHighlight() {
    const list = this.querySelector('.queue-list');
    const mark = list?.querySelector('.queue-highlight');
    if (!mark) return;
    const element = currentElement();
    const row = element && list.contains(element) && !this.#drag?.started ? element.closest('.queue-row') : null;
    for (const lit of list.querySelectorAll('.queue-row[data-lit]')) if (lit !== row) lit.removeAttribute('data-lit');
    if (!row) {
      mark.removeAttribute('data-lit');
      return;
    }
    row.toggleAttribute('data-lit', true);
    if (!mark.hasAttribute('data-lit')) {
      // Appearing: jump to the row, fade in (never a slide from where it last was).
      mark.toggleAttribute('data-instant', true);
      requestAnimationFrame(() => requestAnimationFrame(() => mark.removeAttribute('data-instant')));
    }
    mark.style.setProperty('--hl', row.dataset.slot ?? '0');
    mark.toggleAttribute('data-lit', true);
  }

  // ---- Drag to reorder ----------------------------------------------------------------------
  //
  // The whole row is the handle: a press becomes a drag once the pointer moves a few pixels
  // (then the row captures the pointer and the click that follows is swallowed); a press that
  // doesn't move is an ordinary click (play that entry).

  #onRowPointerDown(event, entry, position) {
    if (event.button > 0 || event.pointerType === 'touch' || event.target.closest('.queue-remove')) return;
    const scroller = this.#scroller();
    this.#drag = {
      key: entry.key, from: position, to: position, pointerId: event.pointerId, started: false,
      startY: event.clientY, clientY: event.clientY, startScroll: scroller?.scrollTop ?? 0, dy: 0, row: event.currentTarget,
    };
  }

  #onRowPointerMove(event, position) {
    const drag = this.#drag;
    // A pointer that switched from the keyboard inside a row gets no pointerenter: claim the row on its first move.
    if (!drag?.started) this.#onRowPointer(position, event.currentTarget);
    if (!drag || event.pointerId !== drag.pointerId) return;
    drag.clientY = event.clientY;
    if (!drag.started) {
      if (Math.abs(event.clientY - drag.startY) < DRAG_THRESHOLD) return;
      drag.started = true;
      try {
        drag.row.setPointerCapture(event.pointerId);
      } catch {
        /* synthetic event */
      }
      this.toggleAttribute('data-dragging', true);
      this.#paintHighlight();
    }
    event.preventDefault(); // no text selection while dragging
    this.#dragTo();
    this.#edgeScroll();
  }

  #dragTo() {
    const drag = this.#drag;
    const scroller = this.#scroller();
    const scrolled = (scroller?.scrollTop ?? 0) - drag.startScroll;
    drag.dy = drag.clientY - drag.startY + scrolled;
    const to = Math.max(0, Math.min(this.#total - 1, Math.round(drag.from + drag.dy / (this.#rowHeight || 1))));
    drag.row.style.setProperty('--drag-y', `${drag.dy}px`);
    if (to !== drag.to || !drag.rendered) {
      drag.to = to;
      drag.rendered = true;
      this.requestUpdate();
    }
  }

  /** Scrolls the list while dragging near its top or bottom edge. */
  #edgeScroll() {
    cancelAnimationFrame(this.#autoScroll);
    const scroller = this.#scroller();
    const drag = this.#drag;
    if (!scroller || !drag?.started) return;
    const box = scroller.getBoundingClientRect();
    const edge = Math.min(48, box.height / 4);
    const speed = drag.clientY < box.top + edge ? -1 : drag.clientY > box.bottom - edge ? 1 : 0;
    if (!speed) return;
    this.#autoScroll = requestAnimationFrame(() => {
      if (!this.#drag?.started) return;
      scroller.scrollTop += speed * 8;
      this.#scrollTop = scroller.scrollTop;
      this.#dragTo();
      this.requestUpdate();
      this.#edgeScroll();
    });
  }

  #onRowPointerUp(event, cancelled = false) {
    const drag = this.#drag;
    if (!drag || event.pointerId !== drag.pointerId) return;
    this.#drag = null;
    if (!drag.started) return; // a plain click: the click handler plays the entry
    cancelAnimationFrame(this.#autoScroll);
    this.removeAttribute('data-dragging');
    drag.row.style.removeProperty('--drag-y');
    // The click event that follows a drag must not play the row.
    this.#swallowClick = true;
    setTimeout(() => {
      this.#swallowClick = false;
    }, 0);
    if (!cancelled && drag.to !== drag.from) music.move(drag.key, drag.to);
    else this.requestUpdate();
  }

  #swallowClick = false;

  // ---- Rendering -------------------------------------------------------------------------------

  #row(entry, position) {
    const track = entry.track;
    const drag = this.#drag?.started ? this.#drag : null;
    const slot = drag ? dragSlot(position, drag.from, drag.to) : position;
    const dragging = drag?.key === entry.key;
    const roving = position === this.#focusPos;
    const onMenu = (event) => {
      event.preventDefault();
      this.#openRowMenu(entry, position, event.currentTarget);
    };
    const onClick = (event) => {
      if (this.#swallowClick || event.target.closest('.queue-remove')) return;
      music.jump(entry.key);
    };
    return html`<div class="queue-row" role="listitem" data-look="row" data-key=${entry.key} data-pos=${position} data-slot=${slot} data-context
        tabindex=${roving ? '0' : '-1'} ?data-focus-entry=${roving} ?data-dragging=${dragging}
        aria-label=${`${track.title}, ${byline(track)}, ${formatClock(track.durationSeconds)}. ${position + 1} of ${this.#total}`}
        ${vars({ '--i': slot })} @contextmenu=${onMenu} @snacks-context=${onMenu}
        @focus=${() => this.#onRowFocus(position)} @click=${onClick} @pointerenter=${(event) => this.#onRowPointer(position, event.currentTarget)}
        @pointerdown=${(event) => this.#onRowPointerDown(event, entry, position)} @pointermove=${(event) => this.#onRowPointerMove(event, position)}
        @pointerup=${(event) => this.#onRowPointerUp(event)} @pointercancel=${(event) => this.#onRowPointerUp(event, true)}>
      <span class="queue-cover" aria-hidden="true">${artwork(pickArtwork(track, 'square'), 'coverThumb', { fallbackIcon: 'music' })}<span class="queue-grip"></span></span>
      <span class="queue-text">
        <span class="queue-title">${track.title || 'Untitled track'}</span>
        <span class="queue-artist">${byline(track)}</span>
      </span>
      <span class="queue-end">
        <span class="queue-duration">${formatClock(track.durationSeconds)}</span>
        <button class="btn btn-ghost btn-icon queue-remove" data-look="platter" tabindex="-1" data-focus-skip aria-label=${`Remove ${track.title} from the queue`}
            @click=${(event) => { event.stopPropagation(); music.remove(entry.key); }}>${icon('close')}</button>
      </span>
    </div>`;
  }

  updated() {
    if (this.#resize && !this.#observed) {
      const scroller = this.#scroller();
      const probe = this.querySelector('.queue-measure');
      if (scroller && probe) {
        this.#resize.observe(scroller);
        this.#resize.observe(probe);
        this.#observed = true;
        this.#measure();
      }
    }
    if (this.#focusPending) {
      this.#focusPending = false;
      this.querySelector(`.queue-row[data-pos="${this.#focusPos}"]`)?.focus({ preventScroll: true });
    }
    this.#paintHighlight();
  }

  #observed = false;

  render() {
    const keys = keyNames(session.current.platform);
    const queue = music.queue;
    const current = queue.current;
    const total = this.#total;
    if (this.#focusPos > Math.max(0, total - 1)) this.#focusPos = Math.max(0, total - 1);
    const [start, end] = visibleRange(this.#scrollTop, this.#viewport, this.#rowHeight, total);
    this.#rendered = [start, end];
    const positions = [];
    for (let position = start; position < end; position += 1) positions.push(position);
    // The dragged row and the focused row stay rendered even when scrolled out of the window.
    for (const keep of [this.#drag?.started ? this.#drag.from : null, this.#focusPos]) {
      if (Number.isInteger(keep) && keep < total && (keep < start || keep >= end)) positions.push(keep);
    }
    const rows = positions.map((position) => ({ position, entry: this.#entryAt(position) })).filter((row) => row.entry);
    let remaining = 0;
    for (let position = 0; position < total && position < 2000; position += 1) remaining += this.#entryAt(position)?.track.durationSeconds ?? 0;

    return html`
      <div class="queue-measure" aria-hidden="true"></div>
      <div class="queue-live visually-hidden" role="status" aria-live="polite"></div>
      ${current ? html`<section class="queue-section queue-now" aria-label="Now playing">
        <h2 class="queue-heading">Now playing</h2>
        <div class="queue-current">
          <span class="queue-cover" aria-hidden="true">${artwork(pickArtwork(current.track, 'square'), 'coverThumb', { fallbackIcon: 'music' })}${equalizer('queue-eq')}</span>
          <span class="queue-text">
            <span class="queue-title">${current.track.title || 'Untitled track'}</span>
            <span class="queue-artist">${byline(current.track)}</span>
          </span>
          <span class="queue-duration">${formatClock(current.track.durationSeconds)}</span>
        </div>
      </section>` : nothing}
      <section class="queue-section queue-upnext" aria-label="Up next">
        <header class="queue-upnext-head">
          <div>
            <h2 class="queue-heading">Up next</h2>
            <div class="queue-meta">${total ? `${formatCount(total, 'song')} · ${formatDuration(remaining)}` : 'Nothing queued'}</div>
          </div>
          ${total ? html`<button class="btn btn-ghost btn-sm queue-clear" data-look="platter" data-focus-key="queue:clear" @click=${() => music.clearUpcoming()}>Clear</button>` : nothing}
        </header>
        ${total
          ? html`<div class="queue-scroll" @scroll=${(event) => this.#onScroll(event)}>
              <div class="queue-list" role="list" aria-label="Up next" ${vars({ '--count': total })}
                  @keydown=${(event) => this.#onListKey(event)} @keyup=${(event) => this.#onListKeyUp(event)}>
                <div class="queue-highlight" aria-hidden="true"></div>
                ${repeat(rows, (row) => row.entry.key, (row) => this.#row(row.entry, row.position))}
              </div>
            </div>
            <p class="queue-hint">Drag to reorder · <kbd>${keys.alt}</kbd> + <kbd>↑</kbd><kbd>↓</kbd> moves · <kbd>${keys.delete}</kbd> removes</p>`
          : html`<p class="queue-empty">Songs you add with <strong>Play next</strong> or <strong>Add to queue</strong> show up here.</p>`}
      </section>`;
  }
}

defineComponent('snacks-queue-panel', SnacksQueuePanel);
export { SnacksQueuePanel };
