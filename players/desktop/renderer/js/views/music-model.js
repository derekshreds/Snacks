// Music geometry and queue maths (DOM-free; tests/renderer/music-model.test.mjs).
//
//   heroCoverWidth({ viewportWidth, rootPx })                       album / artist cover box (CSS px)
//   nowPlayingCoverWidth({ viewportWidth, viewportHeight, queueOpen })  Now Playing cover box (CSS px)
//   coverRequestWidth({ cssWidth, dpr })                             ?w= for an eager single cover
//   queueRevealTop({ index, direction, ahead, rowHeight, viewportHeight, scrollTop, total })   queue scroll target
//
// The cover boxes mirror css/music.css (--music-cover-w, --np-cover-w): both round to even CSS px, so a box lands
// on whole device pixels at 1×, 1.5× and 2×, and the file requested for it is never smaller than the box needs.

import { snapUp } from '../core/images.js';

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
/** CSS round(<value>, 2px): nearest even pixel, halves up. */
const even = (px) => Math.round(px / 2) * 2;

/** music.css .music-hero --music-cover-w: round(clamp(11rem, 21vw, 19rem), 2px); ≤ 760 px wide: round(min(16rem, 70vw), 2px). */
export function heroCoverWidth({ viewportWidth, rootPx = 16 }) {
  if (viewportWidth <= 760) return even(Math.min(16 * rootPx, 0.7 * viewportWidth));
  return even(clamp(0.21 * viewportWidth, 11 * rootPx, 19 * rootPx));
}

/**
 * music.css .np --np-cover-w: round(min(56vh, 36vw), 2px); queue open round(min(52vh, 28vw), 2px);
 * ≤ 1000 px wide round(min(38vh, 60vw), 2px); ≤ 640 px tall round(min(48vh, 30vw), 2px) (the later rule wins).
 */
export function nowPlayingCoverWidth({ viewportWidth, viewportHeight, queueOpen = false }) {
  const vw = viewportWidth / 100;
  const vh = viewportHeight / 100;
  if (viewportHeight <= 640) return even(Math.min(48 * vh, 30 * vw));
  if (viewportWidth <= 1000) return even(Math.min(38 * vh, 60 * vw));
  return queueOpen ? even(Math.min(52 * vh, 28 * vw)) : even(Math.min(56 * vh, 36 * vw));
}

/** The ?w= for an eager single cover: snapUp(box × devicePixelRatio) (the server never upscales). */
export function coverRequestWidth({ cssWidth, dpr = 1 }) {
  return snapUp(Math.ceil(Math.max(1, cssWidth) * (dpr > 0 ? dpr : 1)));
}

/**
 * Queue panel reveal (the focus engine's long-column rule): the smallest scroll that shows row `index` plus `ahead` neighbours in
 * the direction of travel (direction −1 up, +1 down, 0 none), clamped to the list; whole pixels. One neighbour for
 * a single step; a held key passes three: the scroll spring (τ 30 ms) trails a run of 18 steps/s by up to 1.6 rows
 * right after each step, plus a frame or two when the machine is busy, and the focused row must never leave the list.
 */
export function queueRevealTop({ index, direction = 0, ahead = 1, rowHeight, viewportHeight, scrollTop = 0, total }) {
  if (!(rowHeight > 0) || !(viewportHeight > 0) || !(total > 0)) return Math.max(0, Math.round(scrollTop));
  const lead = clamp(index + Math.sign(direction) * Math.max(0, ahead), 0, total - 1);
  const top = Math.min(index, lead) * rowHeight;
  const bottom = (Math.max(index, lead) + 1) * rowHeight;
  const max = Math.max(0, total * rowHeight - viewportHeight);
  let next = scrollTop;
  if (bottom - top > viewportHeight) next = index * rowHeight;
  else if (top < scrollTop) next = top;
  else if (bottom > scrollTop + viewportHeight) next = bottom - viewportHeight;
  return Math.round(clamp(next, 0, max));
}
