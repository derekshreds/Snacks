// Inline on-screen keypad for Search in TV mode: an alphabetical 6-column grid (the layout TV search
// screens use) beside the live results, so results update while the remote types. Text inputs
// elsewhere keep the modal keyboard sheet (tv-keyboard.js).
//
//   searchKeypad({ onInsert(text), onErase(), onClear() })
// Keys are plain buttons in one data-focus-zone="grid" (zone "search-keypad"); Right from the last column
// leaves the zone for the results beside it (beam), Left from the results comes back to the remembered key.
// Look (the key recipe): square keys of an even control size; a resting platter, the white platter
// fading in under the current key with a dark label, pressed scales the platter (views/search.css).

import { html } from '../core/render.js';
import { icon } from './icons.js';

const KEYS = [...'abcdefghijklmnopqrstuvwxyz1234567890'];

export function searchKeypad({ onInsert, onErase, onClear }) {
  return html`<div class="keypad" role="group" aria-label="On-screen keyboard">
    <div class="keypad-grid" data-focus-zone="grid" data-focus-zone-key="search-keypad">
      <button data-look="key" class="keypad-key keypad-key--wide" @click=${() => onInsert(' ')}><span>Space</span></button>
      <button data-look="key" class="keypad-key keypad-key--wide" @click=${onErase}>${icon('backspace')}<span>Delete</span></button>
      ${KEYS.map((character, index) => html`<button data-look="key" class="keypad-key" ?data-autofocus=${index === 0}
          @click=${() => onInsert(character)}>${character}</button>`)}
      <button data-look="key" class="keypad-key keypad-key--wide keypad-key--full" @click=${onClear}>${icon('close')}<span>Clear</span></button>
    </div>
  </div>`;
}
