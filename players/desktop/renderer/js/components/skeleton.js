// Loading placeholders that match the real layout box-for-box (no layout shift on arrival).
//   skeletonCards('poster' | 'landscape' | 'square' | 'artist', count)
//   skeletonCell(variant)  one-element placeholder for the sparse grid's pending cells
//   skeletonShelf(variant, { title: true })
//   skeletonLines(count)
//   skeletonHero()

import { html, nothing } from '../core/render.js';

const ART_CLASS = { poster: 'skeleton-art-poster', landscape: 'skeleton-art-landscape', square: 'skeleton-art-square', artist: 'skeleton-art-square' };

export function skeletonCard(variant = 'poster') {
  const round = variant === 'artist';
  return html`<div class="card card--skeleton" aria-hidden="true">
    <div class="skeleton ${ART_CLASS[variant] ?? ART_CLASS.poster} ${round ? 'skeleton-round' : ''}"></div>
    <div class="card-body"><div class="skeleton skeleton-line"></div><div class="skeleton skeleton-line short"></div></div>
  </div>`;
}

/**
 * skeletonCard()'s exact box (art + caption) as ONE element, painted by its pseudo-elements: the sparse
 * grid renders thousands of pending cells, and six elements plus three shimmer layers each made
 * entering a 3,200-title grid cost a 65–85 ms frame. No shimmer: off-screen cells are never
 * painted, and on-screen ones fill within a page load.
 */
export function skeletonCell(variant = 'poster') {
  return html`<div class="card card--skeleton skeleton-cell skeleton-cell--${variant}" aria-hidden="true"></div>`;
}

export function skeletonCards(variant = 'poster', count = 8) {
  return Array.from({ length: count }, () => html`<div class="shelf-item">${skeletonCard(variant)}</div>`);
}

export function skeletonShelf(variant = 'poster', { title = true } = {}) {
  return html`<section class="shelf shelf--${variant} skeleton-shelf" aria-hidden="true">
    ${title ? html`<header class="shelf-header"><div class="skeleton skeleton-title"></div></header>` : nothing}
    <div class="shelf-viewport"><div class="shelf-track">${skeletonCards(variant, 9)}</div></div>
  </section>`;
}

export function skeletonLines(count = 3) {
  return Array.from({ length: count }, (_, index) => html`<div class="skeleton skeleton-line ${index === count - 1 ? 'short' : ''}"></div>`);
}

export function skeletonHero() {
  return html`<div class="skeleton skeleton-hero" aria-hidden="true"></div>`;
}
