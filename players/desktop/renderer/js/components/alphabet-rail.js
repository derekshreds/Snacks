// <snacks-alphabet-rail>: # A–Z jump rail beside a title-sorted grid (offsets from GET /items/index).
// Letters without titles are dimmed and skipped by the remote. The current letter (aria-current) is
// set by the view from what is on screen.
//
//   html`<snacks-alphabet-rail .entries=${railEntries(index)} .current=${'D'}
//          .onJump=${(entry, viaKeyboard) => grid.scrollToIndex(entry.offset, { focus: viaKeyboard })}></snacks-alphabet-rail>`
//
// Look: one sliding platter (core/platter.js) — a grey circle behind the letter on screen that
// slides to the current letter and turns white while the rail holds focus (keyboard, remote, or the pointer
// over a letter); that letter's label turns dark. Every slot is the same whole, even number of CSS px
// (browse-model.js railLayout), taken from the rail's own box by a ResizeObserver: no layout reads per render.
// Focus (zone key `alpha`): reached from the grid by beam; entering always lands on the letter on screen (memory
// off + data-focus-entry), Left goes back to the grid at the nearest row.

import { Component, defineComponent, html, vars } from '../core/render.js';
import { platterFor } from '../core/platter.js';
import { ALPHABET, railLayout } from '../views/browse-model.js';

class SnacksAlphabetRail extends Component {
  static props = ['entries', 'current', 'onJump'];

  #layout = null; // { slot, length } in CSS px; null until measured, or when the window is too short for it
  #measured = false;
  #platter = platterFor(() => this.querySelector('.alphabet-rail-list'), (list) => ({
    orientation: 'vertical',
    className: 'alphabet-rail-platter',
    items: () => [...list.querySelectorAll('.alphabet-rail-letter')],
    selected: () => list.querySelector('.alphabet-rail-letter[aria-current="true"]'),
  }));

  connected() {
    this.classList.add('alphabet-rail');
    this.setAttribute('role', 'navigation');
    this.setAttribute('aria-label', 'Jump to letter');
    // The rail's height comes from CSS (the window minus the chrome); the slot follows it in whole even px.
    const observer = new ResizeObserver(([entry]) => {
      const next = railLayout(entry.contentRect.height, (this.entries ?? []).length || ALPHABET.length);
      if (this.#measured && next?.slot === this.#layout?.slot) return;
      this.#measured = true;
      this.#layout = next;
      this.requestUpdate();
    });
    observer.observe(this);
    this.onCleanup(() => {
      observer.disconnect();
      this.#platter.destroy();
    });
  }

  updated() {
    this.#platter();
  }

  #jump(entry, event) {
    if (!entry.enabled) return;
    // detail === 0: activated from the keyboard/remote (Enter/Space), so the grid takes focus too.
    this.onJump?.(entry, event.detail === 0);
  }

  render() {
    const entries = this.entries ?? [];
    const layout = this.#layout;
    return html`<div class="alphabet-rail-list" data-focus-zone="column" data-focus-zone-key="alpha" data-focus-left="grid"
        data-focus-memory="off" ?hidden=${this.#measured && !layout} ${vars(layout ? { '--rail-slot': `${layout.slot}px` } : {})}>
      ${entries.map((entry) => html`<button class="alphabet-rail-letter" data-look="platter-item"
          aria-current=${entry.letter === this.current ? 'true' : 'false'} ?data-focus-entry=${entry.letter === this.current}
          aria-disabled=${entry.enabled ? 'false' : 'true'} tabindex=${entry.enabled ? '0' : '-1'} ?data-focus-skip=${!entry.enabled}
          aria-label=${entry.letter === '#' ? 'Numbers and symbols' : `${entry.letter}, ${entry.enabled ? `${entry.count} titles` : 'no titles'}`}
          @click=${(event) => this.#jump(entry, event)}>${entry.letter}</button>`)}
    </div>`;
  }
}

defineComponent('snacks-alphabet-rail', SnacksAlphabetRail);
export { SnacksAlphabetRail };
