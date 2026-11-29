// On-screen keyboard for TV mode (ported from the previous player). keys.js opens it when OK/Enter
// is pressed on a text field in TV mode; it edits the field in place (input events fire as if typed).
//
//   openKeyboard(inputElement)

import { html } from '../core/render.js';
import { openSheet } from './sheet.js';

const LETTERS = ['qwertyuiop', 'asdfghjkl', 'zxcvbnm'];
const SYMBOLS = ['1234567890', '@._-:/?=+', '!#$%&*()', '\'"[]{}<>', '\\|~`;,'];
const DIGITS = ['123', '456', '789', '0'];

function labelFor(input) {
  const label = input.id ? document.querySelector(`label[for="${CSS.escape(input.id)}"]`) : input.closest('label');
  return label?.textContent?.trim() || input.getAttribute('aria-label') || input.placeholder || 'Enter text';
}

export function openKeyboard(input) {
  if (!input || input.disabled || input.readOnly) return null;
  let shift = false;
  let symbols = input.type === 'url';
  const numeric = input.inputMode === 'numeric' || input.type === 'number';

  function emit() {
    input.dispatchEvent(new Event('input', { bubbles: true }));
    sheet.update();
  }

  function insert(text) {
    const start = input.selectionStart ?? input.value.length;
    const end = input.selectionEnd ?? start;
    const max = input.maxLength > 0 ? input.maxLength : 4096;
    if (input.value.length - (end - start) + text.length > max) return;
    input.setRangeText(text, start, end, 'end');
    emit();
  }

  function erase() {
    const start = input.selectionStart ?? input.value.length;
    const end = input.selectionEnd ?? start;
    input.setRangeText('', start === end ? Math.max(0, start - 1) : start, end, 'end');
    emit();
  }

  function clear() {
    input.value = '';
    emit();
  }

  const preview = () => (input.type === 'password' ? '•'.repeat(input.value.length) : input.value);
  const rows = () => (numeric ? DIGITS : symbols ? SYMBOLS : LETTERS);

  const sheet = openSheet({
    title: labelFor(input),
    size: 'lg',
    className: 'sheet--keyboard',
    onClose: () => input.focus({ preventScroll: true }),
    onKey(event, info) {
      // Hardware keyboards still work while the on-screen one is open.
      if (info.key.length === 1 && !event.metaKey && !event.ctrlKey) {
        insert(info.key);
        return true;
      }
      if (info.key === 'Backspace') {
        erase();
        return true;
      }
      return false;
    },
    render: (api) => html`<div class="osk">
      <div class="osk-preview" data-placeholder=${input.placeholder || ''}>${preview()}</div>
      <div class="osk-rows">
        ${rows().map((row, rowIndex) => html`<div class="osk-row" data-focus-zone="row">
          ${[...row].map((character) => {
            const value = shift ? character.toUpperCase() : character;
            return html`<button class="osk-key" data-look="key" ?data-autofocus=${rowIndex === 0 && character === row[0]} @click=${() => insert(value)}>${value}</button>`;
          })}
        </div>`)}
        <div class="osk-row" data-focus-zone="row">
          ${numeric ? '' : html`
            <button class="osk-key osk-key--wide" data-look="key" @click=${() => { shift = !shift; api.update(); }}>${shift ? 'abc' : 'ABC'}</button>
            <button class="osk-key osk-key--wide" data-look="key" @click=${() => { symbols = !symbols; api.update(); }}>${symbols ? 'Letters' : '123 / @'}</button>
            <button class="osk-key osk-key--wide" data-look="key" @click=${() => insert(' ')}>Space</button>`}
          <button class="osk-key osk-key--wide" data-look="key" @click=${erase}>Delete</button>
          <button class="osk-key osk-key--wide" data-look="key" @click=${clear}>Clear</button>
          <button class="osk-key osk-key--wide osk-key--primary" data-look="key" @click=${() => api.close()}>Done</button>
        </div>
      </div>
    </div>`,
  });
  return sheet;
}
