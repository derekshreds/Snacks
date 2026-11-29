// Owned horizontal tracks: every shelf row moves by one transform animation that
// the focus engine owns — never native or smooth scrolling, never scroll-snap. The viewport clips
// (overflow: clip, so neither Tab nor a script can scroll it); the track is translated by −offset.
//
//   const track = attachTrack({ host, viewport, track: trackElement, items: () => [...listitems] });
//   track.step(fromIndex, toIndex, { repeat })   keyboard: one pitch at most, lane / anchor slot (focus-model.js)
//   track.reveal(index, { instant })             Tab / restore / entry: only when the item is out of view
//   track.anchorAt(index)                        pointer hover: the next arrow keeps this slot
//   track.page(±1)                               pointer paging arrows: by the visible count
//   track.scrollTo(offset, { tau })              one spring to an offset (Home Back rewinds a row)
//   track.snapshot() / track.restore(state)      route snapshots (offset + anchor), instant
//   track.shows(index)                           whether an item is inside the window (focus.js trusts zone memory then)
//   trackOf(element)                             the track an element (zone, item, descendant) belongs to
//
// Geometry (pitch, gutter, item width, viewport width) is measured once per layout change (ResizeObserver,
// item count) and kept, so a keyboard step reads no layout. Offsets rest on whole multiples of the pitch,
// and the pitch is even CSS px (components.css), so resting positions are whole device pixels at DPR 1,
// 1.5 and 2. Horizontal wheel / trackpad deltas move it 1:1; 140 ms after the gesture it settles on the
// nearest item boundary. host[data-at-start] / host[data-at-end] drive the pointer paging arrows.

import { createTrackDriver, snapToDevice, TAU } from './motion.js';
import { trackStep, trackReveal, trackMaxOffset, nearestBoundary, slotOf } from './focus-model.js';

const registry = new WeakMap(); // track element → controller
const WHEEL_SETTLE_MS = 140;

/** The track controller for an element inside (or being) a registered track, or null. */
export function trackOf(element) {
  const track = element?.closest?.('[data-focus-track]');
  return track ? registry.get(track) ?? null : null;
}

export function attachTrack({ host, viewport, track, items }) {
  const driver = createTrackDriver(track, { axis: 'x' });
  let geometry = null; // { pitch, start, width, viewport, count, max }
  let anchorSlot = null;
  let wheel = null; // { offset, timer, frame }
  let settleFrame = 0;

  const dpr = () => globalThis.devicePixelRatio || 1;
  const lane = () => Number(track.dataset.focusLane) || 0; // data-focus-lane: the slot the current item keeps

  function measure() {
    const list = items();
    const count = list.length;
    const first = list[0];
    if (!first || !viewport.isConnected) {
      geometry = { pitch: 0, start: 0, width: 0, viewport: viewport.clientWidth || 0, count: 0, max: 0 };
      return geometry;
    }
    const second = list[1];
    const width = first.offsetWidth;
    const pitch = second ? second.offsetLeft - first.offsetLeft : width;
    const start = first.offsetLeft;
    const view = viewport.clientWidth;
    const max = snapToDevice(trackMaxOffset({ count, pitch, width, start, viewport: view }), dpr());
    geometry = { pitch, start, width, viewport: view, count, max };
    return geometry;
  }

  const geo = () => geometry ?? measure();

  function edges(offset) {
    const { max } = geo();
    host.toggleAttribute('data-at-start', offset <= 0.5);
    host.toggleAttribute('data-at-end', offset >= max - 0.5);
  }

  function setOffset(offset, { tau = TAU.row, instant = false } = {}) {
    const { max } = geo();
    const target = snapToDevice(Math.min(Math.max(0, offset), max), dpr());
    if (target !== driver.target || instant) driver.set(target, { tau, instant });
    edges(target);
  }

  function indexOf(element) {
    const list = items();
    const item = element?.closest?.('[role="listitem"], .shelf-item');
    return item ? list.indexOf(item) : -1;
  }

  const controller = {
    host,
    track,
    indexOf,
    /** Re-measure after a layout change (resize, items added or removed); keeps the offset in range. */
    invalidate() {
      geometry = null;
      if (settleFrame) return;
      // Measured on the next frame, never inside a render or a key task.
      settleFrame = requestAnimationFrame(() => {
        settleFrame = 0;
        if (!viewport.isConnected) return;
        const { max } = geo();
        if (driver.target > max) setOffset(max, { instant: true });
        else edges(driver.target);
      });
    },
    get offset() {
      return driver.target;
    },
    get geometry() {
      return geo();
    },
    /** Keyboard step between adjacent items (the engine already moved focus). */
    step(from, to, { repeat = false } = {}) {
      const g = geo();
      if (!g.pitch || to < 0) return;
      // A held Left leads by one slot (focus-model.js trackStep `lead`): the item it lands on is already in view.
      const next = trackStep({ from, to, offset: driver.target, pitch: g.pitch, maxOffset: g.max, anchorSlot, lane: lane(), lead: repeat && to < from,
        viewport: g.viewport, start: g.start, width: g.width });
      anchorSlot = next.anchorSlot;
      setOffset(next.offset, { tau: repeat ? TAU.rowRepeat : TAU.row });
    },
    /** Whether item `index` is at least half inside the viewport at the offset the track rests at or is heading to (the
     *  kept geometry: no layout read once measured). Unknown geometry (nothing measured yet) counts as shown. */
    shows(index) {
      const g = geo();
      if (!g.pitch || !g.width) return true;
      if (index < 0) return false;
      const left = g.start + index * g.pitch - driver.target;
      return Math.min(left + g.width, g.viewport) - Math.max(left, 0) >= g.width / 2;
    },
    /** Focus arrived some other way: move only when the item is out of view (to the lane). */
    reveal(index, { instant = false } = {}) {
      const g = geo();
      if (!g.pitch || index < 0) return;
      const offset = trackReveal({ index, offset: driver.target, pitch: g.pitch, maxOffset: g.max, start: g.start, width: g.width, viewport: g.viewport, lane: lane() });
      if (offset !== driver.target) anchorSlot = 0;
      else anchorSlot = Math.max(0, Math.round(slotOf(index, offset, g.pitch)));
      setOffset(offset, { instant });
    },
    /** The pointer made `index` current: the next arrow keeps its slot (no multi-item lurch). */
    anchorAt(index) {
      const g = geo();
      if (!g.pitch || index < 0) return;
      anchorSlot = Math.max(0, Math.round(slotOf(index, driver.target, g.pitch)));
    },
    resetAnchor() {
      anchorSlot = null;
    },
    /** Paging arrows (pointer): by the number of whole items in view, one ~420 ms move. */
    page(direction) {
      const g = geo();
      if (!g.pitch) return;
      const visible = Math.max(1, Math.floor((g.viewport - g.start) / g.pitch));
      anchorSlot = null;
      setOffset(nearestBoundary(driver.target + direction * visible * g.pitch, g.pitch, g.max), { tau: TAU.page });
    },
    /** Moves to an offset in one spring (Home: Back rewinds a row to its start, ≈ 360 ms). */
    scrollTo(offset, { tau = TAU.page, instant = false } = {}) {
      anchorSlot = null;
      setOffset(offset, { tau, instant });
    },
    snapshot() {
      return { offset: driver.target, anchorSlot };
    },
    restore(state) {
      if (!state || !Number.isFinite(state.offset)) return;
      geometry = null;
      anchorSlot = state.anchorSlot ?? null;
      setOffset(state.offset, { instant: true });
    },
    destroy() {
      cancelAnimationFrame(settleFrame);
      resize.disconnect();
      viewport.removeEventListener('wheel', onWheel);
      registry.delete(track);
    },
  };

  // ---- Wheel / trackpad: horizontal deltas move the track 1:1, then settle on a boundary ----
  function onWheel(event) {
    const horizontal = Math.abs(event.deltaX) > Math.abs(event.deltaY);
    const delta = horizontal ? event.deltaX : event.shiftKey ? event.deltaY : 0;
    if (!delta) return; // vertical wheel scrolls the page
    const g = geo();
    if (!g.max) return;
    event.preventDefault();
    const scale = event.deltaMode === 1 ? 40 : event.deltaMode === 2 ? g.viewport : 1;
    wheel ??= { offset: driver.target, timer: 0, frame: 0 };
    wheel.offset = Math.min(Math.max(0, wheel.offset + delta * scale), g.max);
    if (!wheel.frame) {
      wheel.frame = requestAnimationFrame(() => {
        if (!wheel) return;
        wheel.frame = 0;
        setOffset(wheel.offset, { instant: true });
      });
    }
    clearTimeout(wheel.timer);
    wheel.timer = setTimeout(() => {
      const settle = wheel;
      wheel = null;
      if (!settle) return;
      cancelAnimationFrame(settle.frame);
      anchorSlot = null;
      setOffset(nearestBoundary(settle.offset, geo().pitch, geo().max), { tau: TAU.wheel });
    }, WHEEL_SETTLE_MS);
  }
  viewport.addEventListener('wheel', onWheel, { passive: false });

  const resize = new ResizeObserver(() => controller.invalidate());
  resize.observe(viewport);

  registry.set(track, controller);
  controller.invalidate();
  return controller;
}
