// Popover menu anchored to a control (opaque e3 panel, role=menu) with one sliding highlight
// (core/platter.js): the current row sits on a white platter that slides between rows.
//
//   const menu = openMenu({
//     anchor: buttonElement,
//     label: 'Sort by',
//     items: [
//       { label: 'Date added', checked: true, onSelect: () => … },
//       { kind: 'separator' },
//       { kind: 'label', label: 'Danger zone' },
//       { label: 'Sign out', icon: 'sign-out', danger: true, onSelect: … },
//     ],
//     header: html`…`,            // optional template above the items (account menu)
//     align: 'end' | 'start',     // horizontal alignment to the anchor
//     container, priority,        // the player mounts menus inside its own layer (PRIORITY.PLAYER + 10)
//   });
//   menu.close();
// Keys: ↑/↓ move and wrap (the focus engine, through the move scheduler: data-focus-zone="column"
// data-focus-wrap), Home/End, Enter/Space select, Esc/Back closes and returns focus to the anchor.
// Opened by a held key (Enter keydown, TV long-press OK), it ignores that key until key-up, so the opening press never selects.

import { html, nothing, render } from '../core/render.js';
import { keys, PRIORITY } from '../core/keys.js';
import { focusElement } from '../core/focus.js';
import { attachPlatter } from '../core/platter.js';
import { reducedMotion } from '../core/motion.js';
import { icon } from './icons.js';

let openInstance = null;

export function openMenu({ anchor, items, label = 'Menu', header = null, align = 'end', placement = 'bottom', container, priority = PRIORITY.DIALOG, className = '', onClose } = {}) {
  openInstance?.close({ restoreFocus: false });
  const host = container ?? document.getElementById('layer-overlay');
  const root = document.createElement('div');
  root.className = 'menu-root';
  host.append(root);

  let closed = false;
  let platter = null;
  const controller = new AbortController();
  const { signal } = controller;

  function close({ restoreFocus = true } = {}) {
    if (closed) return;
    closed = true;
    controller.abort();
    platter?.destroy();
    layer.pop({ restoreFocus });
    if (openInstance === instance) openInstance = null;
    const menu = root.querySelector('.menu');
    const finish = () => {
      render(nothing, root);
      root.remove();
    };
    // Closing fades (--t-panel-out, 120 ms); reduced motion (the OS or the app setting) removes it at once.
    if (menu && !reducedMotion()) {
      menu.toggleAttribute('data-closing', true);
      setTimeout(finish, 130);
    } else {
      finish();
    }
    onClose?.();
  }

  function select(item) {
    if (item.disabled) return;
    close({ restoreFocus: true });
    item.onSelect?.();
  }

  const entries = items.filter(Boolean);
  const zoneKey = `menu:${String(label).toLowerCase().replace(/[^a-z0-9]+/g, '-')}`;
  const template = html`<div class="menu ${className}" role="menu" aria-label=${label} data-focus-zone="column" data-focus-wrap
      data-focus-zone-key=${zoneKey} data-focus-memory="off">
    ${header ?? nothing}
    ${entries.map((item) => {
      if (item.kind === 'separator') return html`<div class="menu-separator" role="separator"></div>`;
      if (item.kind === 'label') return html`<div class="menu-label" role="presentation">${item.label}</div>`;
      const radio = typeof item.checked === 'boolean';
      return html`<button class="menu-item ${item.danger ? 'menu-item--danger' : ''}" role=${radio ? 'menuitemradio' : 'menuitem'}
          data-look="platter-item" aria-checked=${radio ? String(item.checked) : nothing} aria-disabled=${item.disabled ? 'true' : nothing}
          ?data-focus-entry=${radio && item.checked} tabindex="-1" @click=${() => select(item)}>
        ${radio ? html`<span class="menu-item-check">${item.checked ? icon('check') : nothing}</span>` : item.icon ? icon(item.icon) : nothing}
        <span class="menu-item-label">${item.label}</span>
        ${item.hint ? html`<span class="menu-item-hint">${item.hint}</span>` : nothing}
      </button>`;
    })}
  </div>`;
  render(template, root);
  const menu = root.querySelector('.menu');
  const buttons = () => [...menu.querySelectorAll('.menu-item:not([aria-disabled="true"])')];

  // Position against the anchor, flipping/clamping to stay on screen.
  function position() {
    const rect = anchor?.getBoundingClientRect?.() ?? { left: innerWidth / 2, right: innerWidth / 2, top: innerHeight / 2, bottom: innerHeight / 2 };
    const box = menu.getBoundingClientRect();
    const gap = 8;
    let top = placement === 'top' ? rect.top - box.height - gap : rect.bottom + gap;
    if (top + box.height > innerHeight - 12) top = Math.max(12, rect.top - box.height - gap);
    if (top < 12) top = 12;
    let left = align === 'start' ? rect.left : rect.right - box.width;
    left = Math.min(Math.max(12, left), innerWidth - box.width - 12);
    menu.style.left = `${Math.round(left)}px`;
    menu.style.top = `${Math.round(top)}px`;
    menu.style.setProperty('--menu-origin', `${align === 'start' ? 'left' : 'right'} ${top < rect.top ? 'bottom' : 'top'}`);
    // Opening rises 4 px away from the anchor's side (below: down from it; above: up from it), no scale.
    menu.dataset.side = top < rect.top ? 'above' : 'below';
  }
  position();

  const layer = keys.pushLayer({
    name: 'menu',
    priority,
    element: root,
    onBack: () => {
      close();
      return true;
    },
    onKey(event, info) {
      const list = buttons();
      // ↑/↓ fall through to the focus engine (wrap; one move per frame; repeat caps).
      if (info.key === 'Home') return focusElement(list[0]);
      if (info.key === 'End') return focusElement(list[list.length - 1]);
      if (info.key === 'Tab') {
        close();
        return true;
      }
      // Left/Right close the menu (it is a vertical list).
      if (info.key === 'ArrowLeft' || info.key === 'ArrowRight') return true;
      return false;
    },
  });

  root.addEventListener('pointerdown', (event) => {
    if (!menu.contains(event.target)) close();
  }, { signal });
  window.addEventListener('resize', () => close({ restoreFocus: false }), { signal });
  // Close when the page scrolls the anchor away (not on incidental scroll events).
  const anchorTop = anchor?.getBoundingClientRect?.().top ?? 0;
  window.addEventListener('scroll', () => {
    const top = anchor?.getBoundingClientRect?.().top ?? 0;
    if (Math.abs(top - anchorTop) > 24) close({ restoreFocus: false });
  }, { signal, passive: true, capture: true });

  // A key still held from opening the menu (Enter keydown, a TV long press) does nothing until released.
  keys.armHeld();
  platter = attachPlatter(menu, { orientation: 'vertical', items: buttons, className: 'platter--menu' });

  // Focus the checked item, else the first — in this task, straight from the opener: the layer just made the page
  // inert, and Chromium takes focus off an inert element in a task of its own, so focusing a frame later let the page
  // sit on <body> for that frame now and then (seen with a TV long-press OK on a Home tile). The
  // opener's key was handled (default prevented) and is armed above, so it cannot activate the item it lands on.
  const initial = buttons().find((button) => button.getAttribute('aria-checked') === 'true') ?? buttons()[0];
  initial?.focus({ preventScroll: true });
  // The checked item wholly inside the menu's own scroller, however the menu was opened: a keyboard open got there through
  // the engine's reveal (focusin), a pointer open left it below the fold and the first arrow lit a cut row.
  // The menu is position: fixed, so only its own list scrolls; the page stays where it is.
  initial?.scrollIntoView?.({ block: 'nearest', inline: 'nearest', behavior: 'instant' });

  const instance = { close, element: menu };
  openInstance = instance;
  return instance;
}
