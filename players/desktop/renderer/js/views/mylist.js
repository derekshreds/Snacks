// My List (#/list?type=show&sort=title): movies and shows the profile saved, newest first by default.
// Data: GET /items?inMyList=true&type=movie,show&sort=listAdded&order=desc.
// Show cards carry the "N new" badge from userState.newLeafCount. Removing a title (card menu, detail
// page, another device via SSE) invalidates the subscribed first page; the grid swaps it in place.
// The two segmented controls (type, sort) are radio groups on the shared segmented recipe: one sliding platter
// each (core/platter.js), grey under the chosen option and white under the current one. They form the page's
// filter row (zone "filter-bar": Down → the grid, Up from the grid's first row → back here).

import { html } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { formatCount } from '../core/format.js';
import { icon } from '../components/icons.js';
import { openItemMenu, toggleMyList } from '../components/item-menu.js';
import { emptyState, errorState } from '../components/empty-state.js';
import { skeletonCard } from '../components/skeleton.js';
import { gridErrorToast } from '../components/grid.js';
import { platterFor } from '../core/platter.js';
import { isTv } from '../core/ui-prefs.js';
import { playItem } from './playback.js';

const PAGE = 60;
const TYPES = [
  { value: null, label: 'All', api: 'movie,show' },
  { value: 'movie', label: 'Movies', api: 'movie' },
  { value: 'show', label: 'TV Shows', api: 'show' },
];
const SORTS = [
  { value: null, label: 'Recently added', sort: 'listAdded', order: 'desc' },
  { value: 'title', label: 'Title', sort: 'title', order: 'asc' },
];


function parse(query) {
  return {
    type: TYPES.find((entry) => entry.value === query.type) ?? TYPES[0],
    sort: SORTS.find((entry) => entry.value === query.sort) ?? SORTS[0],
  };
}

function createList(ctx) {
  const view = { filters: parse(ctx.query), data: undefined, error: null };
  let off = null;
  let generation = 0;

  const apiQuery = () => ({ inMyList: 'true', type: view.filters.type.api, sort: view.filters.sort.sort, order: view.filters.sort.order });
  const fetchPage = (skip, take, signal, { refresh = false } = {}) => store.resource('/items', { ...apiQuery(), skip, take })
    .load({ signal, force: refresh }).then((result) => result?.items ?? []);
  const onGridError = gridErrorToast('titles');
  const cardOptions = {
    onToggleList: toggleMyList,
    onMenu: (item, anchor) => openItemMenu(item, anchor, { onPlay: (_target, menuItem) => playItem(menuItem) }),
  };

  // One sliding platter per segmented group, re-synced after every render.
  const platters = ['type', 'sort'].map((group) => platterFor(() => ctx.root.querySelector(`.segmented[data-group="${group}"]`), (element) => ({
    orientation: 'horizontal',
    items: () => [...element.querySelectorAll('button')],
    selected: () => element.querySelector('button[aria-checked="true"]'),
  })));

  const go = (patch) => {
    const next = { type: view.filters.type.value, sort: view.filters.sort.value, ...patch };
    ctx.navigate(ctx.route.path, { replace: true, query: next });
  };

  async function load() {
    const token = ++generation;
    off?.();
    const first = store.resource('/items', { ...apiQuery(), skip: 0, take: PAGE });
    view.data = first.peek();
    view.error = null;
    draw();
    off = first.subscribe((data) => {
      if (token !== generation || !data) return;
      view.data = data;
      draw();
    });
    try {
      const data = await first.load({ signal: ctx.signal });
      if (token !== generation) return;
      view.data = data;
      draw();
    } catch (error) {
      if (isAbortError(error) || token !== generation) return;
      view.error = error;
      draw();
    }
  }

  function segmented(options, current, key, label) {
    return html`<div class="segmented" role="radiogroup" aria-label=${label} data-group=${key}>
      ${options.map((option) => html`<button role="radio" data-look="platter-item" aria-checked=${option === current ? 'true' : 'false'}
          ?data-focus-entry=${option === current && key === 'type'} @click=${() => go({ [key]: option.value })}>${option.label}</button>`)}
    </div>`;
  }

  function body() {
    if (view.error) return errorState(view.error, { onRetry: () => load() });
    const data = view.data;
    if (!data) return html`<div class="sparse-grid sparse-grid--poster">${Array.from({ length: 12 }, () => html`<div class="grid-cell">${skeletonCard('poster')}</div>`)}</div>`;
    if (!data.total) {
      const filtered = view.filters.type.value !== null;
      return emptyState({
        icon: 'bookmark',
        title: filtered ? `No ${view.filters.type.label.toLowerCase()} in your list` : 'Your list is empty',
        body: 'Add movies and shows with the + button on any title, and they will wait for you here.',
        actions: html`<a class="btn btn-primary" href="#/movies" data-autofocus>${icon('film')}<span>Browse movies</span></a>
          <a class="btn btn-secondary" href="#/shows">${icon('tv')}<span>Browse TV shows</span></a>`,
      });
    }
    return html`<snacks-grid class="mylist-grid" .total=${data.total} .pageSize=${PAGE} .variant=${'poster'} .initialItems=${data.items}
      .gridKey=${JSON.stringify(apiQuery())} .fetchPage=${fetchPage} .cardOptions=${cardOptions} .autofocusFirst=${isTv()}
      .upZone=${'filter-bar'} @grid-error=${onGridError}></snacks-grid>`;
  }

  function draw() {
    const total = view.data?.total;
    ctx.render(html`<div class="page mylist">
      <header class="page-header mylist-header">
        <div>
          <h1 class="page-title">My List</h1>
          <p class="page-subtitle">${total === undefined ? ' ' : formatCount(total, 'title')}</p>
        </div>
        <div class="cluster mylist-controls" data-focus-zone="row" data-focus-zone-key="filter-bar" data-focus-down="grid">
          ${segmented(TYPES, view.filters.type, 'type', 'Show')}
          ${segmented(SORTS, view.filters.sort, 'sort', 'Sort by')}
        </div>
      </header>
      ${body()}
    </div>`);
    for (const sync of platters) sync();
  }

  return {
    async start() {
      ctx.onCleanup(() => {
        off?.();
        for (const sync of platters) sync.destroy();
      });
      await load();
    },
    applyQuery(query) {
      const next = parse(query);
      if (next.type === view.filters.type && next.sort === view.filters.sort) return;
      view.filters = next;
      load();
    },
  };
}

export default {
  title: 'My List',

  async mount(ctx) {
    const list = createList(ctx);
    ctx.page = list;
    await list.start();
  },

  update(ctx) {
    if (!ctx.page) return false;
    ctx.page.applyQuery(ctx.query);
    return true;
  },
};

