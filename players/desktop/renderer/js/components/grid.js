// <snacks-grid>: sparse full-length grid.
// Renders `total` lightweight cells up front (aspect boxes with content-visibility:auto) and fills
// pages by index as cells approach the viewport (IntersectionObserver). Every loaded card stays in
// the DOM and focusable, the alphabet rail is scrollToIndex(), and scroll restore is plain scrollY.
//
//   html`<snacks-grid .total=${result.total} .pageSize=${60} .variant=${'poster'}
//          .initialItems=${result.items}
//          .fetchPage=${(skip, take, signal) => store.resource('/items', { ...filters, skip, take }).load({ signal }).then((r) => r.items)}
//          .cardOptions=${{ onMenu }} .gridKey=${filtersKey}></snacks-grid>`
//   Change .gridKey to reset (new filters/sort). Optional .renderItem=${(item, index) => template}.
//   A new .initialItems array under the same key (the view's first-page resource revalidated after an
//   SSE event or a mutation) replaces page 0 in place and refreshes the other loaded pages in the
//   background (fetchPage gets { refresh: true } as its 4th argument; no skeleton flash).
//   .autofocusFirst marks the first card data-autofocus (TV mode lands in the content, not the toolbar).
//   .upZone names the zone Up from the first row goes to (data-focus-up, e.g. the browse 'filter-bar'); without
//   it the engine leaves by beam.
//   A page that fails to load dispatches a bubbling 'grid-error' ({ page, error }); its cells stay
//   skeletons until grid.retryFailed() (views offer it as a toast action).
//   Relayouts (window resize, fullscreen, TV mode) keep the user's place: the focused card, or else the
//   first row under the sticky toolbar, is scrolled back to where it was (grid-anchor.js).
//   Cells render in per-page chunks behind guard(): a page arriving (or a user-state change in it)
//   re-renders that page's cells only, never all `total` of them (on the 3,200-title grid every
//   page fill used to re-render and re-observe 3,200 cells, which dropped frames while scrolling).
//   A new grid creates its cells over a few tasks (3,200 cells together with the view's
//   mount were one 51–57 ms task on revisits): the first pages with the view, then — once the router
//   has restored the scroll position — every page down to the rows on screen, then the rest. Until
//   then a tail box holds the missing rows at their exact height, so the page is full length from the
//   start. 'grid-complete' fires once every cell exists (views that watch cells, e.g. the A–Z rail).

import { Component, defineComponent, html, nothing, repeat, guard, vars } from '../core/render.js';
import { userState } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { cardFor } from './card.js';
import { skeletonCard, skeletonCell } from './skeleton.js';
import { toast } from './toast.js';
import { captureAnchor, restoreScroll, anchorViewportY, layoutChanged, nearRange } from './grid-anchor.js';
import { focusElement, pageTweenEcho } from '../core/focus.js';

/** '@grid-error' handler for views: one toast (deduplicated) whose Retry reloads the failed pages. */
export function gridErrorToast(noun = 'titles') {
  return (event) => {
    const grid = event.currentTarget;
    toast(`Couldn't load more ${noun}.`, {
      kind: 'error',
      id: 'grid-error',
      action: { label: 'Retry', onSelect: () => grid.retryFailed?.() },
    });
  };
}

const NO_OPTIONS = Object.freeze({}); // a stable guard key when no .cardOptions are given
const FIRST_PAGES = 2; // created with the grid (the top rows of a fresh visit)
const GROW_CELLS = 1200; // created per later task

class SnacksGrid extends Component {
  static props = ['total', 'pageSize', 'variant', 'fetchPage', 'initialItems', 'cardOptions', 'renderItem', 'gridKey', 'autofocusFirst', 'upZone'];

  #pages = new Map(); // page index → items[]
  #pending = new Map(); // page index → AbortController
  #failed = new Set();
  #observer = null;
  #sizeObserver = null;
  #sizer = null;
  #key = undefined;
  #initial = undefined;
  #pageList = []; // page indices 0..pageCount-1 (the chunks render() repeats over)
  #versions = new Map(); // page index → bumped when a user-state change touches the page (guard key)
  #observed = new Map(); // page index → { count, stride } of a pending page whose sentinel cells are IntersectionObserved
  #firstOptions = null; // memoized { ...cardOptions, autofocus } for index 0 (stable guard key)
  #focusIndex = null; // index to focus once its page arrives (alphabet jump from the keyboard)
  #layout = null; // last measured geometry (grid-anchor.js): what the user is looking at
  #lastScrollY = 0; // scrollY that goes with #layout (frozen while a window resize lands)
  #resizing = false;
  #resizeTimer = 0;
  #limit = Infinity; // pages whose cells exist (a new grid grows to all of them over a few tasks)
  #growTimer = 0;
  #tailLayout = null; // the geometry the tail box was sized for
  #complete = true; // false while a new grid is still creating its cells

  connected() {
    this.subscribe(userState, (ids) => {
      let touched = false;
      for (const [page, items] of this.#pages) {
        if (!items.some((item) => ids.has(item.id))) continue;
        this.#versions.set(page, (this.#versions.get(page) ?? 0) + 1);
        touched = true;
      }
      if (touched) this.requestUpdate();
    });
    this.#observer = new IntersectionObserver((entries) => this.#onIntersect(entries), { rootMargin: '120% 0px' });
    // The hidden sizer cell tracks the real cell height (column width, TV mode, font scale); the grid
    // itself reports column-count changes. Callbacks run after layout and before paint, so the place
    // is restored without a visible jump.
    this.#sizeObserver = new ResizeObserver((entries) => {
      for (const entry of entries) {
        // The same measurement as updated()'s (borderBoxSize can differ by a 1/64 px snap, and any
        // rewrite of --grid-cell-h restyles every cell).
        if (entry.target === this.#sizer) this.#setCellHeight(entry.target.getBoundingClientRect().height);
      }
      this.#relayout();
    });
    this.#lastScrollY = window.scrollY;
    // Only a number is recorded here. A window resize can clamp scrollY during layout before the observers run; the
    // clamp's scroll event must not overwrite the pre-resize position. While the focus engine's page tween scrolls (a
    // held arrow), each scroll event is the echo of the offset it wrote: that number is taken as it is, with no
    // window.scrollY read, which forced a style + layout of the grid in frames the key had dirtied. The
    // tween's last write (it stops moving then) and every other scroll (wheel, scrollbar, the alphabet jump) read it.
    this.listen(window, 'scroll', () => {
      if (this.#resizing) return;
      this.#lastScrollY = pageTweenEcho() ?? window.scrollY;
    }, { passive: true });
    this.listen(window, 'resize', () => {
      this.#resizing = true;
      clearTimeout(this.#resizeTimer);
      // A task runs after the frame that dispatched 'resize' (and its observers) has rendered.
      this.#resizeTimer = setTimeout(() => {
        this.#resizing = false;
        this.#lastScrollY = window.scrollY;
      }, 0);
    });
    this.onCleanup(() => {
      clearTimeout(this.#resizeTimer);
      clearTimeout(this.#growTimer);
      cancelAnimationFrame(this.#forgetFrame);
      this.#sizeObserver.disconnect();
      this.#sizer = null;
      this.#observer.disconnect();
      for (const controller of this.#pending.values()) controller.abort();
      this.#pending.clear();
    });
  }

  get #size() {
    return Math.max(1, this.pageSize ?? 60);
  }

  /** Item at index, or undefined while its page is not loaded. */
  itemAt(index) {
    return this.#pages.get(Math.floor(index / this.#size))?.[index % this.#size];
  }

  /** The cell element at `index` (null when it does not exist yet). No selector search over the grid. */
  cellAt(index) {
    const cell = this.#sizer?.parentElement?.children[index + 1] ?? null;
    return cell && Number(cell.dataset.index) === index ? cell : null;
  }

  /** Scrolls a cell into view (alphabet rail) and loads its page. */
  scrollToIndex(index, { focus = false } = {}) {
    if (Math.floor(index / this.#size) >= this.#limit) this.#finishGrowth();
    const cell = this.cellAt(index);
    if (!cell) return;
    const top = cell.getBoundingClientRect().top + window.scrollY;
    const header = document.querySelector('.app-chrome');
    const sticky = this.closest('.view')?.querySelector('[data-sticky-toolbar]');
    const offset = (header?.getBoundingClientRect().height ?? 0) + (sticky?.getBoundingClientRect().height ?? 0) + 16;
    window.scrollTo({ top: Math.max(0, top - offset), behavior: 'instant' });
    this.#load(Math.floor(index / this.#size));
    this.#focusIndex = focus ? index : null;
    if (focus) requestAnimationFrame(() => this.#focusPending());
  }

  /** Re-requests pages whose last load failed (a 'grid-error' toast's Retry). */
  retryFailed() {
    for (const page of [...this.#failed]) this.#load(page);
  }

  /** Focuses the jump target once its card exists (its page may still be loading). */
  #focusPending() {
    if (this.#focusIndex === null) return;
    const target = this.querySelector(`.grid-cell[data-index="${this.#focusIndex}"]:not([data-pending]) :is(a[href], button)`);
    if (!target) return;
    this.#focusIndex = null;
    // Through the engine (data-current, zone memory, the look shown at once); scrollToIndex already placed the
    // row, so the engine does not scroll again.
    focusElement(target, { reveal: false, source: 'key' });
  }

  #reset() {
    for (const controller of this.#pending.values()) controller.abort();
    this.#pending.clear();
    this.#pages.clear();
    this.#failed.clear();
    this.#observed.clear(); // every cell is pending again
    this.#focusIndex = null;
    if (this.initialItems?.length) this.#pages.set(0, this.initialItems);
  }

  /** Same result set, fresh data: page 0 swaps in place; other loaded pages refetch in the background. */
  #refresh() {
    if (this.initialItems) this.#pages.set(0, this.initialItems);
    const total = Math.max(0, this.total ?? 0);
    for (const page of [...this.#pages.keys()]) {
      if (page === 0) continue;
      if (page * this.#size >= total) {
        this.#pages.delete(page);
        continue;
      }
      this.#pending.get(page)?.abort();
      this.#pending.delete(page);
      this.#load(page, { refresh: true, keep: true });
    }
  }

  #onIntersect(entries) {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      const index = Number(entry.target.dataset.index);
      this.#load(Math.floor(index / this.#size));
    }
  }

  async #load(page, { refresh = false, keep = false } = {}) {
    if ((this.#pages.has(page) && !keep) || this.#pending.has(page) || !this.fetchPage) return;
    if (page * this.#size >= (this.total ?? 0)) return;
    const controller = new AbortController();
    const signal = AbortSignal.any([controller.signal, this.signal]);
    this.#pending.set(page, controller);
    try {
      const items = await this.fetchPage(page * this.#size, this.#size, signal, { refresh });
      if (signal.aborted) return;
      this.#pages.set(page, items ?? []);
      this.#failed.delete(page);
      this.requestUpdate();
    } catch (error) {
      if (!isAbortError(error)) {
        this.#failed.add(page);
        this.dispatchEvent(new CustomEvent('grid-error', { detail: { page, error }, bubbles: true }));
      }
    } finally {
      if (this.#pending.get(page) === controller) this.#pending.delete(page);
    }
  }

  willUpdate() {
    if (this.gridKey !== this.#key) {
      this.#key = this.gridKey;
      this.#initial = this.initialItems;
      this.#reset();
    } else if (this.initialItems !== this.#initial) {
      this.#initial = this.initialItems;
      this.#refresh();
    }
    const pageCount = Math.ceil(Math.max(0, this.total ?? 0) / this.#size);
    if (this.#pageList.length !== pageCount) this.#pageList = Array.from({ length: pageCount }, (_, i) => i);
  }

  update() {
    this.willUpdate();
    if (!this.#sizer && this.#pageList.length) {
      // First render: lay out the sizer alone and measure it (updated()), so the cells are created
      // with the real --grid-cell-h. Writing it after thousands of cells exist restyles every one of
      // them, and the next layout read pays for it (20–45 ms forced recalcs on the 3,200-title grid).
      const pages = this.#pageList;
      this.#pageList = [];
      super.update();
      this.#pageList = pages;
      // The geometry the tail box needs (columns, row pitch); layout is fresh after the measurement.
      this.#tailLayout = pages.length > FIRST_PAGES ? this.#measure() : null;
      if (this.#tailLayout) {
        this.#limit = FIRST_PAGES;
        this.#complete = false;
      }
    }
    super.update();
  }

  get #growing() {
    return this.#limit < this.#pageList.length;
  }

  /** Next task: every page down to the rows on screen (a restored scroll position), at least GROW_CELLS more. */
  #scheduleGrowth() {
    if (this.#growTimer || !this.#growing) return;
    this.#growTimer = setTimeout(() => {
      this.#growTimer = 0;
      if (!this.mounted || !this.#growing) return;
      const layout = this.#measure();
      let target = this.#limit + Math.max(1, Math.round(GROW_CELLS / this.#size));
      if (layout) {
        const bottomRow = Math.floor((window.scrollY + layout.viewport - layout.top) / layout.pitch) + 1;
        target = Math.max(target, Math.floor(((bottomRow + 1) * layout.columns) / this.#size) + 1);
      }
      this.#limit = target >= this.#pageList.length ? Infinity : target;
      this.requestUpdate();
    }, 0);
  }

  /** Every cell now (a relayout or a jump needs real cells). */
  #finishGrowth() {
    if (!this.#growing) return;
    clearTimeout(this.#growTimer);
    this.#growTimer = 0;
    this.#limit = Infinity;
    this.update();
  }

  /** The rows of pages not created yet, at the height they will have (their cells' pitch). */
  #tail(total) {
    const layout = this.#tailLayout;
    const shown = Math.min(total, this.#limit * this.#size);
    if (!layout || shown >= total) return null;
    const rows = Math.ceil(total / layout.columns) - Math.ceil(shown / layout.columns);
    return rows > 0 ? rows * layout.pitch - (layout.pitch - layout.cellHeight) : null;
  }

  updated() {
    const sizer = this.querySelector(':scope > .sparse-grid > .grid-sizer');
    this.#observePages(sizer?.parentElement);
    if (this.#growing) this.#scheduleGrowth();
    else if (!this.#complete) {
      this.#complete = true;
      this.#tailLayout = null;
      this.dispatchEvent(new CustomEvent('grid-complete'));
    }
    if (sizer && sizer !== this.#sizer) {
      if (this.#sizer) this.#sizeObserver.unobserve(this.#sizer);
      this.#sizer = sizer;
      this.#sizeObserver.observe(sizer);
      this.#sizeObserver.observe(sizer.parentElement);
      // Measure now too: the observer reports after layout, but the router may restore scrollY first.
      this.#setCellHeight(sizer.getBoundingClientRect().height);
    }
    this.#focusPending();
  }

  /**
   * Observes sentinel cells of unloaded pages and stops observing pages that arrived. Only pages whose state changed are
   * touched (O(pages) per update, O(pageSize) per change), not every cell of the grid. A pending page is watched by its
   * first and last cell and one cell every `stride` between, whole rows no further apart than the observer's margin
   * (120 % of the window), so a page still starts loading as soon as any of its rows comes that close — as when every
   * pending cell was observed (that was ≈ 2,600 targets on 3,200 titles; now a few per page).
   */
  #observePages(grid) {
    if (!grid) return;
    const cells = grid.children; // [sizer, cell 0, cell 1, …]: comment markers aren't elements
    const total = Math.max(0, this.total ?? 0);
    const stride = this.#stride(grid);
    for (const page of this.#pageList) {
      if (page >= this.#limit) break; // not created yet
      const first = page * this.#size;
      const count = Math.min(total, first + this.#size) - first;
      const loaded = this.#pages.has(page);
      const seen = this.#observed.get(page);
      if (loaded ? !seen : seen?.count === count && seen.stride === stride) continue;
      if (seen) for (let index = first; index < first + count; index++) if (cells[index + 1]) this.#observer.unobserve(cells[index + 1]);
      if (loaded) {
        this.#observed.delete(page);
        continue;
      }
      for (let index = first; index < first + count; index += stride) if (cells[index + 1]) this.#observer.observe(cells[index + 1]);
      if (cells[first + count]) this.#observer.observe(cells[first + count]); // the page's last cell
      this.#observed.set(page, { count, stride });
    }
  }

  /** Cells between a pending page's sentinels: whole rows, no more than the observer's margin (1.2 windows) apart. */
  #stride(grid) {
    const columns = Number(grid.dataset.focusCols) || 1;
    const pitch = this.#layout?.pitch ?? this.#tailLayout?.pitch ?? 0;
    const rows = pitch > 0 ? Math.max(1, Math.floor((1.2 * window.innerHeight) / pitch)) : 1;
    return columns * rows;
  }

  #setCellHeight(height) {
    // Rewriting the custom property restyles every cell (it is inherited), so sub-pixel noise is not a
    // change: the same sizer reads up to 1/32 px apart across layouts, and cells in one row differ by
    // that much with their column. Real relayouts (resize, TV mode) move it by whole pixels.
    if (!(height > 0) || Math.abs(height - this.#cellHeight) < 0.1) return;
    this.#cellHeight = height;
    this.style.setProperty('--grid-cell-h', `${height}px`);
  }

  #cellHeight = 0;

  /** Geometry for grid-anchor.js, or null while the grid isn't laid out. Reads layout. */
  #measure() {
    const grid = this.#sizer?.parentElement;
    if (!grid?.isConnected) return null;
    const style = getComputedStyle(grid);
    const columns = style.gridTemplateColumns.split(' ').filter((track) => track && track !== 'none').length;
    const cellHeight = this.#sizer.getBoundingClientRect().height;
    if (!columns || !(cellHeight > 0) || grid.offsetWidth === 0) return null;
    // Grid moves are index arithmetic in the focus engine: it needs the columns, and the row pitch
    // (entering the grid and the reveal lane are computed from it, with no card rects to measure).
    if (grid.dataset.focusCols !== String(columns)) grid.dataset.focusCols = String(columns);
    const pitch = String(Math.round((cellHeight + (parseFloat(style.rowGap) || 0)) * 100) / 100);
    if (grid.dataset.focusPitch !== pitch) grid.dataset.focusPitch = pitch;
    // Document y from offsets: unlike getBoundingClientRect it ignores the view's enter transform.
    let top = 0;
    for (let node = grid; node; node = node.offsetParent) top += node.offsetTop;
    const header = document.querySelector('.app-chrome');
    const sticky = this.closest('.view')?.querySelector('[data-sticky-toolbar]');
    const root = document.documentElement;
    return {
      columns,
      cellHeight,
      pitch: cellHeight + (parseFloat(style.rowGap) || 0),
      top,
      stickyBottom: (header?.getBoundingClientRect().height ?? 0) + (sticky?.getBoundingClientRect().height ?? 0),
      viewport: window.innerHeight,
      bottomInset: parseFloat(getComputedStyle(root).getPropertyValue('--dock-h')) || 0,
    };
  }

  /** After a relayout: scroll the anchor (focused card, else first visible row) back into place. */
  #relayout() {
    const before = this.#layout;
    let after = this.#measure();
    if (!after) return;
    // The tail box was sized for the first render's columns and row pitch: on other ones, create every
    // cell before finding the user's place.
    const tail = this.#tailLayout;
    if (this.#growing && tail && (tail.columns !== after.columns || Math.abs(tail.pitch - after.pitch) > 0.5)) {
      this.#finishGrowth();
      after = this.#measure() ?? after;
    }
    this.#layout = after;
    // The sentinels of pending pages follow the new rows (their spacing is in whole rows).
    this.#observePages(this.#sizer?.parentElement);
    if (!layoutChanged(before, after)) return;
    const focused = document.activeElement?.closest?.('.grid-cell');
    const focusIndex = focused && this.contains(focused) ? Number(focused.dataset.index) : null;
    const anchor = captureAnchor(before, this.#lastScrollY, focusIndex);
    if (before.columns !== after.columns || Math.abs(before.pitch - after.pitch) > 0.5) {
      this.#forgetSizes(nearRange(after, anchor?.index ?? 0));
      after = this.#measure() ?? after;
      this.#layout = after;
    }
    const top = restoreScroll(anchor, after);
    if (top === null) return;
    window.scrollTo({ top, behavior: 'instant' });
    // Rows next to the anchor may keep their old height until they render: measure and correct.
    const cell = this.querySelector(`.grid-cell[data-index="${anchor.index}"]`);
    const error = cell ? cell.getBoundingClientRect().top - anchorViewportY(anchor, after) : 0;
    if (Math.abs(error) > 1) window.scrollBy({ top: error, behavior: 'instant' });
    this.#lastScrollY = window.scrollY;
  }

  /**
   * content-visibility:auto implies contain-intrinsic-size:auto, so a skipped cell keeps the height it
   * last rendered at: after a resize every row already scrolled past would stay at the old height and
   * scrollY would stop mapping to rows. For a couple of frames, cells away from the anchor switch to
   * content-visibility:hidden ([data-relayout]), which makes the browser drop those remembered sizes.
   * They are off screen before and after, so nothing visibly changes.
   */
  #forgetSizes({ first, last }) {
    for (const cell of this.querySelectorAll('.grid-cell')) {
      const index = Number(cell.dataset.index);
      cell.toggleAttribute('data-relayout', index < first || index > last);
    }
    cancelAnimationFrame(this.#forgetFrame);
    this.#forgetFrame = requestAnimationFrame(() => {
      this.#forgetFrame = requestAnimationFrame(() => {
        this.#forgetFrame = 0;
        for (const cell of this.querySelectorAll('.grid-cell[data-relayout]')) cell.removeAttribute('data-relayout');
      });
    });
  }

  #forgetFrame = 0;

  /** The cells of one page (a guard()ed chunk). */
  #pageCells(page, variant, renderItem) {
    const items = this.#pages.get(page);
    const first = page * this.#size;
    const count = Math.min(Math.max(0, this.total ?? 0), first + this.#size) - first;
    const cells = new Array(count);
    for (let offset = 0; offset < count; offset++) {
      // One template for both states keeps each cell element stable when its page arrives, so
      // observers (page fill, the browse view's letter tracking) and focus never see it replaced.
      const index = first + offset;
      const item = items?.[offset];
      cells[offset] = html`<div class="grid-cell" role="listitem" data-current-host data-index=${index} ?data-pending=${!item} aria-busy=${item ? 'false' : 'true'}>${item ? renderItem(item, index) : skeletonCell(variant)}</div>`;
    }
    return cells;
  }

  render() {
    const variant = this.variant ?? 'poster';
    const options = this.cardOptions ?? NO_OPTIONS;
    if (this.autofocusFirst) {
      if (this.#firstOptions?.base !== options) this.#firstOptions = { base: options, value: { ...options, autofocus: true } };
    } else {
      this.#firstOptions = null;
    }
    const first = this.#firstOptions?.value ?? options;
    const custom = this.renderItem;
    const renderItem = custom ?? ((item, index) => cardFor(item, variant, index === 0 ? first : options));
    const total = Math.max(0, this.total ?? 0);
    const pages = this.#growing ? this.#pageList.slice(0, this.#limit) : this.#pageList;
    const tail = this.#growing ? this.#tail(total) : null;
    // .grid-sizer: an invisible, never-skipped skeleton in column 1 whose height feeds the cells'
    // contain-intrinsic-size (--grid-cell-h). Rows skipped by content-visibility must be exactly as
    // tall as rendered rows, or scrollY stops mapping to the same row (scroll restore, alphabet rail).
    // Custom renderItem templates must keep the skeleton's box height (cards do).
    // A page chunk re-renders only when one of its guard keys changes: its items (page arrived or was
    // refreshed), its user-state version, its cell count (total changed), or the card templates.
    return html`<div class="sparse-grid sparse-grid--${variant}" role="list" data-focus-zone="grid" data-focus-zone-key="grid" data-focus-collection
        data-focus-up=${this.upZone ?? nothing}>
      <div class="grid-sizer" aria-hidden="true" inert>${skeletonCard(variant)}</div>
      ${repeat(pages, (page) => page, (page) => guard(
        [this.#pages.get(page), this.#versions.get(page) ?? 0, Math.min(total - page * this.#size, this.#size), variant, custom, options, first],
        () => this.#pageCells(page, variant, renderItem),
      ))}
      ${tail ? html`<div class="grid-tail" aria-hidden="true" ${vars({ '--tail-h': `${tail}px` })}></div>` : nothing}
    </div>`;
  }
}

defineComponent('snacks-grid', SnacksGrid);
export { SnacksGrid };
