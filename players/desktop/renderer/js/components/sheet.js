// Modal sheet/dialog (an opaque e3 panel). Not a native modal <dialog>: native modals make everything else
// inert, including toasts, which must stay above dialogs and the player. Instead the sheet
// pushes a keys.js layer, which makes lower layers inert, keeps the arrows inside it, closes on Back and
// restores focus on close.
//
//   const sheet = openSheet({
//     title: 'Sign in',
//     size: 'sm' | 'md' | 'lg',
//     render: (sheet) => html`…`,          // called on open and on sheet.update()
//     footer: (sheet) => html`…`,          // optional sticky footer
//     dismissible: true,                   // Esc / Back / backdrop / close button
//     showClose: true,                     // the pointer's close button (never in the focus order)
//     onClose: (result) => {},
//     container, priority,                 // the player passes its own layer + PRIORITY.PLAYER + 10
//     onKey: (event, info) => boolean,     // extra keys while open (e.g. the PIN pad's digits)
//     initialFocus: (sheetElement) => el,  // else [data-autofocus], else the first control
//     vars: { '--profile-color': '#…' },   // custom properties on the panel (the PIN pad's profile wash)
//   });
//   sheet.update(); sheet.close(result); await sheet.closed;
//
//   const ok = await confirmDialog({ title, message, confirmLabel, cancelLabel, destructive });
//
// Motion: the panel rises 16 px and fades in with its scrim (--t-sheet, 220 ms); it closes with a
// 120 ms fade (--t-panel-out). Reduced motion: no rise, no delay. Initial focus goes through the focus engine
// (focusElement), so the highlight shows at once after a key and waits for the first arrow after the pointer.

import { html, nothing, render, vars as cssVars } from '../core/render.js';
import { keys, PRIORITY } from '../core/keys.js';
import { focusElement, focusFirst } from '../core/focus.js';
import { reducedMotion } from '../core/motion.js';
import { icon } from './icons.js';

/** The close fade (--t-panel-out, 120 ms) plus a frame: the panel leaves the DOM once it is invisible. */
const CLOSE_MS = 140;

let sequence = 0;
const openSheets = new Set();

function updateScrollLock() {
  document.documentElement.toggleAttribute('data-scroll-locked', openSheets.size > 0);
}

export function openSheet({
  title = '',
  label,
  size = 'md',
  render: renderBody,
  footer,
  dismissible = true,
  onClose,
  container,
  priority = PRIORITY.DIALOG,
  onKey,
  className = '',
  showClose = true,
  initialFocus,
  vars = null,
} = {}) {
  const host = container ?? document.getElementById('layer-overlay');
  const root = document.createElement('div');
  root.className = 'sheet-root';
  host.append(root);
  const titleId = `sheet-title-${++sequence}`;

  let closed = false;
  let resolveClosed;
  const closedPromise = new Promise((resolve) => {
    resolveClosed = resolve;
  });

  const api = {
    get element() {
      return root.querySelector('.sheet');
    },
    update: () => draw(),
    close,
    closed: closedPromise,
    get isOpen() {
      return !closed;
    },
  };

  function draw() {
    if (closed) return;
    render(html`
      <div class="sheet-backdrop" @click=${() => dismissible && close()}></div>
      <section class="sheet sheet--${size} ${className}" role="dialog" aria-modal="true" ${cssVars(vars ?? {})}
          aria-labelledby=${title ? titleId : nothing} aria-label=${!title && label ? label : nothing}>
        ${title || (showClose && dismissible) ? html`<header class="sheet-header">
          ${title ? html`<h2 class="sheet-title" id=${titleId}>${title}</h2>` : html`<span class="spacer"></span>`}
          ${showClose && dismissible ? html`<button class="btn btn-icon sheet-close" aria-label="Close" data-focus-skip @click=${() => close()}>${icon('close')}</button>` : nothing}
        </header>` : nothing}
        <div class="sheet-body">${renderBody?.(api) ?? nothing}</div>
        ${footer ? html`<footer class="sheet-footer">${footer(api)}</footer>` : nothing}
      </section>`, root);
  }

  function close(result) {
    if (closed) return;
    closed = true;
    openSheets.delete(api);
    updateScrollLock();
    layer.pop();
    const finish = () => {
      render(nothing, root);
      root.remove();
    };
    if (reducedMotion()) finish();
    else {
      root.toggleAttribute('data-closing', true);
      setTimeout(finish, CLOSE_MS);
    }
    try {
      onClose?.(result);
    } finally {
      resolveClosed(result);
    }
  }

  draw();
  openSheets.add(api);
  updateScrollLock();

  const layer = keys.pushLayer({
    name: 'sheet',
    priority,
    element: root,
    onKey: onKey ? (event, info) => onKey(event, info, api) : null,
    onBack: () => {
      if (dismissible) close();
      return true;
    },
  });

  requestAnimationFrame(() => {
    if (closed) return;
    const sheet = root.querySelector('.sheet');
    const target = typeof initialFocus === 'function' ? initialFocus(sheet) : sheet?.querySelector('[data-autofocus]');
    if (!(target && focusElement(target, { reveal: false }))) focusFirst(sheet);
  });

  return api;
}

/**
 * Promise<boolean> confirmation dialog. A destructive confirm (Sign out, Remove) starts on Cancel — the safe
 * choice is the default, so a stray OK never destroys anything (HIG); otherwise it starts on the confirm button.
 */
export function confirmDialog({ title, message, confirmLabel = 'OK', cancelLabel = 'Cancel', destructive = false, container, priority } = {}) {
  let confirmed = false;
  const sheet = openSheet({
    title,
    size: 'sm',
    container,
    priority,
    className: 'sheet--confirm',
    showClose: false,
    render: () => html`<p class="sheet-message">${message}</p>`,
    footer: (api) => html`<div class="sheet-actions" data-focus-zone="row" data-focus-zone-key="sheet-actions" data-focus-memory="off">
      <button class="btn btn-secondary" ?data-autofocus=${destructive} @click=${() => api.close()}>${cancelLabel}</button>
      <button class="btn ${destructive ? 'btn-danger' : 'btn-primary'}" ?data-autofocus=${!destructive} @click=${() => {
        confirmed = true;
        api.close();
      }}>${confirmLabel}</button>
    </div>`,
  });
  return sheet.closed.then(() => confirmed);
}
