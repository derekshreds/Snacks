// <snacks-shelf>: a titled horizontal row of cards.
// - Keyed by item id (repeat), so updates patch in place and the row keeps its offset.
// - An owned track (core/track.js): the row moves by one transform animation the
//   focus engine drives — never native/smooth scrolling or scroll-snap. The viewport clips, so Tab can't
//   scroll it either. Horizontal wheel / trackpad moves it 1:1 and settles on an item boundary.
// - Arrows appear only on hover with a fine pointer (html[data-input="pointer"]), only when the row can
//   move that way, and sit inside the row's own box (never over the hero); they page by the visible count.
// - It is a focus zone ("row", data-focus-zone-key="shelf:<rowId>") inside a focus section, so arrow keys
//   and the remote work and the heading stays visible when a card is focused. Lane 1 (focus-model.js
//   trackStep): the current card keeps both neighbours fully in view while a held arrow runs. A row with a browse target
//   ends with a "See all" tile inside the zone (reachable by keys); the header link is the pointer's shortcut.
//
//   html`<snacks-shelf .heading=${row.title} .items=${row.items} .variant=${'poster'} .rowId=${row.id}
//          .href=${'#/movies'} .cardOptions=${{ onPlay, onMenu }}></snacks-shelf>`
//   .renderItem=${(item, index) => template}  overrides the card template.
//   .items = undefined renders a skeleton row.

import { Component, defineComponent, html, nothing, repeat } from '../core/render.js';
import { userState } from '../core/store.js';
import { attachTrack } from '../core/track.js';
import { cardFor } from './card.js';
import { icon } from './icons.js';
import { skeletonCards } from './skeleton.js';

class SnacksShelf extends Component {
  static props = ['heading', 'items', 'variant', 'rowId', 'href', 'hrefLabel', 'cardOptions', 'renderItem', 'eager'];

  #track = null;
  #trackElement = null;

  connected() {
    this.classList.add('shelf');
    // Re-render when any item's user state changes (cards read the Map).
    this.subscribe(userState, (ids) => {
      if (this.items?.some((item) => ids.has(item.id))) this.requestUpdate();
    });
  }

  updated() {
    this.classList.toggle('shelf--landscape', this.variant === 'landscape');
    this.classList.toggle('shelf--square', this.variant === 'square');
    this.classList.toggle('shelf--artist', this.variant === 'artist');
    this.toggleAttribute('data-focus-section', true);
    const track = this.querySelector(':scope > .shelf-viewport > .shelf-track');
    if (track !== this.#trackElement) {
      this.#track?.destroy();
      this.#trackElement = track;
      this.#track = track ? attachTrack({
        host: this,
        viewport: track.parentElement,
        track,
        items: () => [...track.children].filter((element) => element.classList.contains('shelf-item')),
      }) : null;
    } else {
      this.#track?.invalidate();
    }
  }

  disconnected() {
    this.#track?.destroy();
    this.#track = null;
    this.#trackElement = null;
  }

  #page(direction) {
    this.#track?.page(direction);
  }

  #seeAll(variant, rowId) {
    if (!this.href || !this.items?.length) return nothing;
    const label = this.hrefLabel ?? 'See all';
    return html`<div role="listitem" class="shelf-item shelf-item--more">
      <a class="card-link see-all" data-look="tile" href=${this.href} data-focus-key="${rowId}:see-all" aria-label="${label}: ${this.heading ?? ''}">
        <div class="card-art see-all-art see-all-art--${variant}"><span class="see-all-label">${label}</span>${icon('chevron-right')}</div>
      </a>
    </div>`;
  }

  render() {
    const variant = this.variant ?? 'poster';
    const items = this.items;
    const options = this.cardOptions ?? {};
    const rowId = this.rowId ?? 'row';
    const renderItem = this.renderItem
      ?? ((item, index) => cardFor(item, variant, { ...options, focusKey: `${rowId}:${item.id}`, eager: this.eager && index < 8 }));
    const headingId = `shelf-${rowId}`;
    return html`
      ${this.heading ? html`<header class="shelf-header">
        <h2 class="shelf-title" id=${headingId}>${this.heading}</h2>
        ${this.href ? html`<a class="shelf-more" href=${this.href} tabindex="-1" data-focus-skip>${this.hrefLabel ?? 'See all'}${icon('chevron-right')}</a>` : nothing}
      </header>` : nothing}
      <div class="shelf-viewport" data-track-viewport>
        <button class="shelf-arrow" data-dir="prev" tabindex="-1" data-focus-skip aria-label="Scroll left" @click=${() => this.#page(-1)}>${icon('chevron-left')}</button>
        <div class="shelf-track" role="list" aria-labelledby=${this.heading ? headingId : nothing} data-focus-zone="row" data-focus-track
            data-focus-lane="1" data-focus-collection data-focus-scroller data-focus-zone-key="shelf:${rowId}">
          ${items
            ? repeat(items, (item) => item.id, (item, index) => html`<div role="listitem" class="shelf-item">${renderItem(item, index)}</div>`)
            : skeletonCards(variant, 8)}
          ${this.#seeAll(variant, rowId)}
        </div>
        <button class="shelf-arrow" data-dir="next" tabindex="-1" data-focus-skip aria-label="Scroll right" @click=${() => this.#page(1)}>${icon('chevron-right')}</button>
      </div>`;
  }
}

defineComponent('snacks-shelf', SnacksShelf);
export { SnacksShelf };
