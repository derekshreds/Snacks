// Popover panels inside the player (Audio & Subtitles, Quality, Speed): opaque e3 surfaces whose option
// lists carry one sliding highlight each (core/platter.js, the menu recipe): rows of equal
// height, the checked one bold with the accent check at its end. A panel opens rising 4 px from its
// button (player.css) and closes with a 120 ms fade (none under reduced motion).
//
// They live in the player's popover container (a sibling of the stage, so they stay interactive
// while the stage is inert under them) and push their own keys.js layer above the player. Back and
// Esc close them — also in fullscreen, where keys.js would otherwise only leave fullscreen.
//
//   const panel = openPlayerPopover({
//     container, anchor, label, className,
//     render: (panel) => html`…`,   // called on open and on panel.update()
//     onClose: () => {},
//   });

import { html, render, nothing } from '../../core/render.js';
import { keys, PRIORITY } from '../../core/keys.js';
import { focusElement, focusFirst, moveFocus } from '../../core/focus.js';
import { attachPlatter } from '../../core/platter.js';
import { reducedMotion } from '../../core/motion.js';
import { icon } from '../../components/icons.js';

/** The closing fade: menus, popovers and player panels all close with a 120 ms opacity fade. */
const CLOSE_MS = 120;

let current = null;

export function closePlayerPopover() {
  current?.close({ restoreFocus: false });
}

export function openPlayerPopover({ container, anchor, label = 'Options', className = '', render: renderBody, onClose, initialFocus } = {}) {
  current?.close({ restoreFocus: false });
  const root = document.createElement('div');
  root.className = 'player-popover-root';
  container.append(root);
  const controller = new AbortController();
  let closed = false;
  const platters = new Map(); // option list → sliding highlight

  const api = {
    get element() {
      return root.querySelector('.player-popover');
    },
    update: () => draw(),
    close,
    get isOpen() {
      return !closed;
    },
  };

  function draw() {
    if (closed) return;
    render(html`<div class="player-popover ${className}" role="dialog" aria-label=${label}>${renderBody?.(api) ?? nothing}</div>`, root);
    for (const [list, platter] of platters) {
      if (!list.isConnected) {
        platter.destroy();
        platters.delete(list);
      }
    }
    for (const list of root.querySelectorAll('.player-panel-list')) {
      if (platters.has(list)) platters.get(list).update();
      else platters.set(list, attachPlatter(list, { orientation: 'vertical', className: 'platter--menu', items: () => [...list.querySelectorAll('.player-option:not([disabled])')] }));
    }
  }

  function close({ restoreFocus = true } = {}) {
    if (closed) return;
    closed = true;
    controller.abort();
    layer.pop({ restoreFocus });
    if (current === api) current = null;
    onClose?.();
    // Inert at once (keys and pointer are done with it); the panel fades out, then goes.
    root.inert = true;
    const finish = () => {
      for (const platter of platters.values()) platter.destroy();
      platters.clear();
      render(nothing, root);
      root.remove();
    };
    const panel = api.element;
    if (!panel || reducedMotion()) {
      finish();
      return;
    }
    panel.toggleAttribute('data-closing', true);
    setTimeout(finish, CLOSE_MS);
  }

  function position() {
    const panel = api.element;
    if (!panel) return;
    const box = container.getBoundingClientRect();
    const rect = anchor?.getBoundingClientRect?.() ?? { right: box.right - 24, top: box.bottom - 96, left: box.right - 24 };
    const width = panel.offsetWidth;
    const height = panel.offsetHeight;
    const gap = 14;
    // A panel of the control bar opens above the whole bar (timeline included), never over the scrubber.
    const above = anchor?.closest?.('.player-bottom')?.getBoundingClientRect().top ?? rect.top;
    const left = Math.min(Math.max(16, rect.right - width + 8), box.width - width - 16);
    const top = Math.max(16, Math.min(rect.top, above) - height - gap);
    panel.style.left = `${Math.round(left)}px`;
    panel.style.top = `${Math.round(top)}px`;
  }

  draw();
  position();
  keys.armHeld(); // opened by a held OK / Enter: that key does nothing here until it is released

  const layer = keys.pushLayer({
    name: 'player-popover',
    priority: PRIORITY.PLAYER + 10,
    element: root,
    onBack: () => {
      close();
      return true;
    },
    onBackInFullscreen: () => {
      close();
      return true;
    },
    onKey(event, info) {
      const direction = { ArrowUp: 'up', ArrowDown: 'down', ArrowLeft: 'left', ArrowRight: 'right' }[info.key];
      if (direction) {
        // Focus outside the panel (e.g. a click elsewhere blurred it): start from its initial item.
        if (!root.contains(document.activeElement)) focusInitial();
        else moveFocus(direction, root);
        return true; // never let arrows leak to the player (seek) while a panel is open
      }
      if (info.key === 'Tab') return false;
      // Player shortcuts that make sense with a panel open.
      return false;
    },
  });

  root.addEventListener('pointerdown', (event) => {
    if (!api.element?.contains(event.target)) close({ restoreFocus: false });
  }, { signal: controller.signal });
  window.addEventListener('resize', () => position(), { signal: controller.signal });

  function focusInitial() {
    if (closed || !api.element) return;
    const target = initialFocus?.(api.element) ?? api.element.querySelector('[aria-checked="true"]') ?? null;
    if (!(target && focusElement(target, { reveal: false }))) focusFirst(api.element);
  }

  // Synchronously, after the layer captured the opener for focus return: a key pressed right after
  // opening already lands in the panel.
  focusInitial();

  current = api;
  return api;
}

/** A selectable row (role=menuitemradio) used by every player panel: label, hint, and the check at its end. */
export function optionRow({ label, hint = null, checked = false, disabled = false, onSelect, key }) {
  return html`<button class="player-option" data-look="platter-item" role="menuitemradio" aria-checked=${String(checked)} ?disabled=${disabled}
      data-option=${key ?? nothing} data-focus-key=${key ? `player-panel:${key}` : nothing} @click=${() => onSelect?.()}>
    <span class="player-option-label">${label}</span>
    ${hint ? html`<span class="player-option-hint">${hint}</span>` : nothing}
    <span class="player-option-check" aria-hidden="true">${checked ? icon('check') : nothing}</span>
  </button>`;
}
