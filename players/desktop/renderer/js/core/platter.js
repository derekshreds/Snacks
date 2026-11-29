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

import { onCurrentChange, currentElement } from './focus.js';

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
      if (!placed || placed.h !== box.h || placed.y !== box.y) {
        platter.style.top = `${box.y}px`;
        platter.style.height = `${box.h}px`;
        platter.style.setProperty('--cap', `${box.h / 2}px`);
      }
      const cap = box.h / 2;
      const [start, mid, end] = parts;
      start.style.transform = `translate3d(${box.x}px, 0, 0)`;
      mid.style.transform = `translate3d(${box.x + cap}px, 0, 0) scaleX(${Math.max(0, box.w - 2 * cap)})`;
      end.style.transform = `translate3d(${box.x + box.w - cap}px, 0, 0)`;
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

  function settle(instant = false) {
    const active = currentElement();
    if (contains(active)) return place(active, { lit: true, instant });
    const rest = selected();
    if (rest && contains(rest)) return place(rest, { lit: false, instant });
    return hide();
  }

  // A move elsewhere on the page leaves a platter resting on its selected option alone: no geometry read (offset*
  // after the engine's attribute writes would force a style recalc in the key's task). The
  // selected option itself only changes on a render, and its owner calls update() then.
  const off = onCurrentChange((element, previous) => {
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
