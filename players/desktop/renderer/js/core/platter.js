// Sliding highlight: one platter per group of options — the top bar's route tabs,
// segmented controls, menus, the Settings nav, player panels. It rests (grey) behind the selected option
// and slides to the current one, where it turns into the white platter; the item's own label turns dark.
// It moves by transform only (200 ms --ease-slide): exactly one indicator, never a pill plus a ring.
//
//   const platter = attachPlatter(container, {
//     orientation: 'horizontal',                  // pill: two caps translate, the middle scales (solid, lossless)
//     items: () => [...container.querySelectorAll('.topbar-link')],
//     selected: () => container.querySelector('[aria-current="page"]'),   // null: hidden when not current
//   });
//   platter.update();   // after a render (the selected option may have changed)
//   platter.destroy();
//
//   const sync = platterFor(() => root.querySelector('.season-tabs'), { orientation: 'horizontal', items, selected });
//   sync();              // after every render: attaches to a new container, else updates; sync.destroy() on cleanup
// The container must be the items' offset parent (position: relative). CSS: components.css "Platter".
// The platter follows the keyboard and the remote only. The pointer's hover never moves it: the hovered option is tinted
// where it is (data-platter-hover, faded in and out in place) and the platter stays on the selected option, so nothing
// slides after the mouse or back to the selected option when the mouse leaves.

import { onCurrentChange, currentElement } from './focus.js';

/** The horizontal pill's middle piece's own width (components.css .platter-part--mid), scaled to the gap between the caps. */
const MID_BASE = 4;

export function attachPlatter(container, { orientation = 'vertical', items, selected = () => null, className = '' } = {}) {
  const platter = document.createElement('span');
  platter.className = `platter platter--${orientation}${className ? ` ${className}` : ''}`;
  platter.setAttribute('aria-hidden', 'true');
  const parts = orientation === 'horizontal'
    ? ['start', 'mid', 'end'].map((name) => {
      const part = document.createElement('span');
      part.className = `platter-part platter-part--${name}`;
      platter.append(part);
      return part;
    })
    : [];
  platter.toggleAttribute('data-hidden', true);
  container.prepend(platter);

  let placed = null; // { x, y, w, h }
  let shownOn = null;

  function geometry(target) {
    return { x: target.offsetLeft, y: target.offsetTop, w: target.offsetWidth, h: target.offsetHeight };
  }

  function place(target, { lit, instant }) {
    const box = geometry(target);
    if (!box.w || !box.h) return hide();
    const wasHidden = platter.hasAttribute('data-hidden');
    // Appearing, or a size change (the bar's height never animates): jump there without a slide.
    const jump = instant || wasHidden || !placed || placed.h !== box.h;
    platter.toggleAttribute('data-instant', jump);
    if (orientation === 'horizontal') {
      // The three pieces meet on whole device pixels: a half-pixel cap (an odd height) at DPR 1 or 1.5 left a lighter
      // overlap or a dark gap between the caps and the middle (a pill in visible segments).
      const dpr = globalThis.devicePixelRatio || 1;
      const snap = (value) => Math.round(value * dpr) / dpr;
      const cap = snap(box.h / 2);
      const x = snap(box.x);
      const w = snap(box.w);
      if (!placed || placed.h !== box.h || placed.y !== box.y || placed.cap !== cap) {
        platter.style.top = `${box.y}px`;
        platter.style.height = `${box.h}px`;
        platter.style.setProperty('--cap', `${cap}px`);
      }
      box.cap = cap;
      const [start, mid, end] = parts;
      start.style.transform = `translate3d(${x}px, 0, 0)`;
      // (The middle's base is MID_BASE px, whole device pixels at every common DPR: a 1 px base is 1.5 device px at 150 %,
      // rasterised at 2 and then stretched, which drew the middle a third too wide over the end cap.)
      mid.style.transform = `translate3d(${x + cap}px, 0, 0) scaleX(${Math.max(0, w - 2 * cap) / MID_BASE})`;
      end.style.transform = `translate3d(${x + w - cap}px, 0, 0)`;
    } else {
      if (!placed || placed.w !== box.w || placed.h !== box.h) {
        platter.style.width = `${box.w}px`;
        platter.style.height = `${box.h}px`;
      }
      platter.style.transform = `translate3d(${box.x}px, ${box.y}px, 0)`;
    }
    placed = box;
    shownOn = target;
    platter.toggleAttribute('data-lit', Boolean(lit));
    platter.removeAttribute('data-hidden');
    if (jump) {
      // One frame without transitions, then slides again.
      requestAnimationFrame(() => requestAnimationFrame(() => platter.removeAttribute('data-instant')));
    }
  }

  function hide() {
    platter.toggleAttribute('data-hidden', true);
    platter.removeAttribute('data-lit');
    shownOn = null;
  }

  function contains(element) {
    return Boolean(element && container.contains(element) && items().includes(element));
  }

  /** The current option, unless the pointer made it current (a hover: tinted in place, the platter stays). */
  const followed = (element) => contains(element) && element.dataset.currentSource !== 'pointer';

  function settle(instant = false) {
    const active = currentElement();
    if (followed(active)) return place(active, { lit: true, instant });
    const rest = selected();
    if (rest && contains(rest)) return place(rest, { lit: false, instant });
    return hide();
  }

  // A move elsewhere on the page leaves a platter resting on its selected option alone: no geometry read (offset*
  // after the engine's attribute writes would force a style recalc in the key's task). The
  // selected option itself only changes on a render, and its owner calls update() then.
  let hovered = null;
  const off = onCurrentChange((element, previous) => {
    if (hovered && hovered !== element) {
      hovered.removeAttribute('data-platter-hover');
      hovered = null;
    }
    if (contains(element) && !followed(element)) {
      element.setAttribute('data-platter-hover', '');
      element.setAttribute('data-platter-item', orientation); // (kept: its tint fades out in place, in its shape)
      hovered = element;
      if (platter.hasAttribute('data-lit') || (shownOn && !shownOn.isConnected)) settle();
      return;
    }
    if (contains(element)) place(element, { lit: true });
    else if (contains(previous) || platter.hasAttribute('data-lit') || (shownOn && !shownOn.isConnected)) settle();
  });

  // Fonts and layout can move the options after the first placement (e.g. the bar's labels).
  const resize = new ResizeObserver(() => {
    placed = null;
    settle(true);
  });
  resize.observe(container);

  settle(true);
  return {
    element: platter,
    update: (instant = false) => settle(instant),
    destroy() {
      off();
      hovered?.removeAttribute('data-platter-hover');
      resize.disconnect();
      platter.remove();
    },
  };
}

/**
 * One platter on whichever container `find()` returns after a (re-)render: a new container gets a new platter
 * (the old one is destroyed), the same one is updated. `options(container)` → attachPlatter options.
 */
export function platterFor(find, options) {
  let platter = null;
  let container = null;
  const sync = () => {
    const next = find() ?? null;
    if (next === container) {
      platter?.update();
      return;
    }
    platter?.destroy();
    container = next;
    platter = next ? attachPlatter(next, options(next)) : null;
  };
  sync.destroy = () => {
    platter?.destroy();
    platter = null;
    container = null;
  };
  return sync;
}
