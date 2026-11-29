// Status banner (offline, reconnecting, library preparing). An overlay under the top bar, out of the page's flow: opening
// or closing it moves nothing — no layout shift, no scroll (in the sticky chrome's flow it used to push the page
// down 46 px, and scroll anchoring moved the window with it). It fades in (opacity, and a short translate unless motion
// is reduced) and never covers the focused element: a banner that would sits above the dock instead, and moves
// there (or back) when focus goes under it. The focus engine reads it as chrome (focus.js chromeInsets), so keys reveal
// nothing under it. Its container is a polite live region, there before any message, so each banner is announced.
//
//   setBanner({ id: 'offline', kind: 'warning', message: html`…`, meter: 0.4, action: { label: 'Retry', onSelect } })
//   clearBanner('offline')
// Highest-priority banner wins: error > warning > info.

import { html, nothing, render, vars } from '../core/render.js';
import { currentElement, onCurrentChange } from '../core/focus.js';
import { icon } from './icons.js';

const banners = new Map();
/** A focus move's reveal (the focus engine's page glide) is over by then. */
const PLACE_SETTLE_MS = 500;
const RANK = { error: 3, warning: 2, info: 1 };
let slot = null;

export function mountBannerSlot(element) {
  slot = element;
  slot.dataset.place = 'top';
  // The live region exists before any message (a region inserted with its text is not announced everywhere).
  render(html`<div class="banner-clip" role="status" aria-live="polite"></div>`, slot);
  // Its height reserves room for focus moves only (scroll-padding / scroll-margin, focus.js): never for layout.
  new ResizeObserver(publishHeight).observe(slot);
  // Once a focus move's reveal is over (the engine's page glide; it already keeps what it reveals clear of the banner, which
  // it reads as chrome — this is the safety net for focus set by other means).
  let timer = null;
  const later = () => {
    clearTimeout(timer);
    timer = setTimeout(placeAway, PLACE_SETTLE_MS);
  };
  document.addEventListener('focusin', later, true);
  onCurrentChange(later);
  draw();
}

/** The element the viewer is on: the engine's highlight, else the document's focus. */
function focused() {
  const element = currentElement() ?? document.activeElement;
  return element && element !== document.body && element !== document.documentElement ? element : null;
}

/** Pixels of `rect` inside the band [top, bottom) of the window. */
const overlap = (rect, top, bottom) => Math.max(0, Math.min(rect.bottom, bottom) - Math.max(rect.top, top));

/** The band the banner covers at `place`, from its own height. */
function band(place) {
  const height = slot.querySelector('.banner')?.getBoundingClientRect().height ?? 0;
  if (place === 'bottom') {
    const dock = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--dock-h')) || 0;
    return { top: innerHeight - dock - height, bottom: innerHeight - dock };
  }
  const chrome = slot.parentElement?.getBoundingClientRect().bottom ?? 0;
  return { top: chrome, bottom: chrome + height };
}

/** Puts an open banner where it does not cover the focused element (top unless that covers it more than the bottom). */
function placeAway() {
  if (!slot || !slot.hasAttribute('data-open')) return;
  const element = focused();
  if (!element) return;
  const rect = element.getBoundingClientRect();
  const here = slot.dataset.place === 'bottom' ? 'bottom' : 'top';
  const there = here === 'top' ? 'bottom' : 'top';
  const a = band(here);
  const coveredHere = overlap(rect, a.top, a.bottom);
  if (!coveredHere) return;
  const b = band(there);
  if (overlap(rect, b.top, b.bottom) < coveredHere) {
    slot.dataset.place = there;
    publishHeight();
  }
}

function publishHeight() {
  if (!slot) return;
  const open = slot.hasAttribute('data-open');
  const height = open ? slot.querySelector('.banner')?.getBoundingClientRect().height ?? 0 : 0;
  const root = document.documentElement.style;
  root.setProperty('--banner-h', `${slot.dataset.place === 'bottom' ? 0 : height}px`);
  root.setProperty('--banner-bottom-h', `${slot.dataset.place === 'bottom' ? height : 0}px`);
}

function draw() {
  if (!slot) return;
  const current = [...banners.values()].sort((a, b) => (RANK[b.kind] ?? 0) - (RANK[a.kind] ?? 0))[0] ?? null;
  const wasOpen = slot.hasAttribute('data-open');
  if (current && !wasOpen) slot.dataset.place = 'top';
  slot.toggleAttribute('data-open', Boolean(current));
  render(current ? html`<div class="banner banner--${current.kind}">
    ${icon(current.icon ?? (current.kind === 'info' ? 'sparkles' : 'alert'))}
    <div class="banner-message">${current.message}</div>
    ${typeof current.meter === 'number' ? html`<div class="progress banner-meter" role="progressbar" aria-valuemin="0" aria-valuemax="100"
        aria-valuenow=${Math.round(current.meter * 100)} ${vars({ '--progress': current.meter.toFixed(3) })}></div>` : nothing}
    ${current.action ? html`<button class="btn btn-secondary btn-sm" @click=${current.action.onSelect}>${current.action.label}</button>` : nothing}
  </div>` : nothing, slot.querySelector('.banner-clip'));
  if (current && !wasOpen) placeAway();
  publishHeight();
}

export function setBanner(banner) {
  banners.set(banner.id, { kind: 'info', ...banner });
  draw();
}

export function clearBanner(id) {
  if (banners.delete(id)) draw();
}
