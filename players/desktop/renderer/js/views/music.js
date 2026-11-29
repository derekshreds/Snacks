// #/music, #/music/albums, #/music/artists (ctx.props.tab = home | albums | artists).
//
// Home: Recently played (GET /home row `recent-music`), Recently added albums, Artists, and a few
// genre rows picked from the album facets. Albums / Artists: sparse full-length grids
// (<snacks-grid>) with a sort menu (?sort=), updated in place when the sort changes.
// Compact header: title + section tabs + count/sort on one line. The tabs are one segmented control
// (a sliding platter); entering them lands on the selected section (zone `music-tabs`).

import { html, nothing, repeat } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { playIntent } from './playback.js';
import { formatCount } from '../core/format.js';
import { openMenu } from '../components/menu.js';
import { platterFor } from '../core/platter.js';
import { icon } from '../components/icons.js';
import { emptyState, errorState } from '../components/empty-state.js';
import { skeletonShelf } from '../components/skeleton.js';
import { albumCard, artistCard } from '../components/album-card.js';
import '../components/shelf.js';
import '../components/grid.js';

const TABS = [
  { id: 'home', label: 'Home', href: '#/music' },
  { id: 'albums', label: 'Albums', href: '#/music/albums' },
  { id: 'artists', label: 'Artists', href: '#/music/artists' },
];

const SORTS = {
  albums: [
    { id: 'title', label: 'Title', query: { sort: 'title', order: 'asc' } },
    { id: 'added', label: 'Recently added', query: { sort: 'added', order: 'desc' } },
    { id: 'played', label: 'Recently played', query: { sort: 'lastPlayed', order: 'desc' } },
    { id: 'year', label: 'Release year', query: { sort: 'year', order: 'desc' } },
  ],
  artists: [
    { id: 'title', label: 'Name', query: { sort: 'title', order: 'asc' } },
    { id: 'played', label: 'Recently played', query: { sort: 'lastPlayed', order: 'desc' } },
    { id: 'added', label: 'Recently added', query: { sort: 'added', order: 'desc' } },
  ],
};

const PAGE = 60;
const GENRE_ROWS = 3;

/** A seed that changes once a day, so "random" rows are stable across back navigation. */
function daySeed() {
  const now = new Date();
  return now.getFullYear() * 1000 + Math.floor((now - new Date(now.getFullYear(), 0, 0)) / 86_400_000);
}

function titleCase(text) {
  return String(text).replace(/\b\p{L}/gu, (letter) => letter.toUpperCase());
}

// ---- Header ------------------------------------------------------------------------------------

/** The section tabs' sliding platter (the shared segmented-control look): every render of a music page syncs it. */
function render(ctx, template) {
  ctx.render(template);
  if (!ctx.tabsPlatter) {
    ctx.tabsPlatter = platterFor(() => ctx.root.querySelector('.music-tabs'), (nav) => ({
      orientation: 'horizontal',
      items: () => [...nav.querySelectorAll('.music-tab')],
      selected: () => nav.querySelector('.music-tab[aria-current="page"]'),
    }));
    ctx.onCleanup(() => ctx.tabsPlatter.destroy());
  }
  ctx.tabsPlatter();
}

function header(ctx, tab, extra = nothing) {
  return html`<header class="page-header music-header">
    <div class="music-header-main">
      <h1 class="page-title">Music</h1>
      <nav class="music-tabs" aria-label="Music sections" data-focus-zone="row" data-focus-zone-key="music-tabs" data-focus-memory="off">
        ${TABS.map((entry) => html`<a class="music-tab" data-look="platter-item" href=${entry.href} data-focus-key=${`music-tab:${entry.id}`}
            aria-current=${entry.id === tab ? 'page' : nothing} ?data-focus-entry=${entry.id === tab}
            ?data-autofocus=${entry.id === tab && tab !== 'home'}>${entry.label}</a>`)}
      </nav>
    </div>
    ${extra}
  </header>`;
}

// ---- Home --------------------------------------------------------------------------------------

function shelf({ id, title, items, variant = 'square', href = null, eager = false }) {
  const render = variant === 'artist'
    ? (item, index) => artistCard(item, { focusKey: `${id}:${item.id}`, eager: eager && index < 8 })
    : (item, index) => albumCard(item, { focusKey: `${id}:${item.id}`, eager: eager && index < 8 });
  return html`<snacks-shelf .heading=${title} .items=${items} .variant=${variant} .rowId=${id} .href=${href}
      .renderItem=${render} .eager=${eager}></snacks-shelf>`;
}

async function mountHome(ctx) {
  const seed = daySeed();
  const home = store.resource('/home');
  const added = store.resource('/items', { type: 'album', sort: 'added', order: 'desc', take: 24 });
  const artists = store.resource('/items', { type: 'artist', sort: 'random', seed, take: 24 });
  const genreResources = new Map();

  const genresOf = (data) => (data?.facets?.genres ?? []).slice(0, GENRE_ROWS).map((entry) => entry.name);
  const genreResource = (name) => {
    if (!genreResources.has(name)) genreResources.set(name, store.resource('/items', { type: 'album', genre: name, sort: 'random', seed, take: 20 }));
    return genreResources.get(name);
  };

  const draw = () => {
    const recent = home.peek()?.rows?.find((row) => row.id === 'recent-music')?.items;
    const addedData = added.peek();
    const artistData = artists.peek();
    const empty = addedData && addedData.total === 0;
    render(ctx, html`<div class="page music-page">
      ${header(ctx, 'home')}
      ${empty
        ? emptyState({
          icon: 'music',
          title: 'No music yet',
          body: 'Add a music library in Snacks → Media Server → Libraries. Albums appear here as they are scanned.',
        })
        : html`<div class="music-rows">
          ${recent === undefined && !home.loaded ? skeletonShelf('square') : recent?.length
            ? shelf({ id: 'recent-music', title: 'Recently played', items: recent, eager: true })
            : nothing}
          ${shelf({ id: 'recent-albums', title: 'Recently added', items: addedData?.items, href: '#/music/albums?sort=added', eager: !recent?.length })}
          ${shelf({ id: 'artists', title: 'Artists', items: artistData?.items, variant: 'artist', href: '#/music/artists' })}
          ${repeat(genresOf(addedData), (name) => name, (name) => shelf({ id: `genre-${name}`, title: titleCase(name), items: genreResource(name).peek()?.items }))}
        </div>`}
    </div>`);
  };

  draw();
  for (const resource of [home, added, artists]) ctx.subscribe(resource, draw);
  try {
    await Promise.all([home, added, artists].map((resource) => resource.load({ signal: ctx.signal }).then(draw)));
    // Genre rows after the first screen is in.
    await Promise.all(genresOf(added.peek()).map((name) => {
      const resource = genreResource(name);
      ctx.subscribe(resource, draw);
      return resource.load({ signal: ctx.signal }).then(draw);
    }));
  } catch (error) {
    if (isAbortError(error)) return;
    if (!added.peek()) {
      render(ctx, html`<div class="page music-page">${header(ctx, 'home')}${errorState(error, { onRetry: () => ctx.navigate('/music', { replace: true }) })}</div>`);
    }
  }
}

// ---- Albums / Artists grids -------------------------------------------------------------------------

function sortFor(tab, query) {
  const list = SORTS[tab];
  return list.find((entry) => entry.id === query.sort) ?? list[0];
}

function listQuery(tab, sort) {
  return { type: tab === 'albums' ? 'album' : 'artist', ...sort.query };
}

function openSortMenu(ctx, tab, anchor) {
  const current = sortFor(tab, ctx.query);
  openMenu({
    anchor,
    label: 'Sort by',
    header: html`<div class="menu-label">Sort by</div>`,
    items: SORTS[tab].map((entry) => ({
      label: entry.label,
      checked: entry.id === current.id,
      onSelect: () => ctx.navigate(`/music/${tab}`, { query: entry.id === SORTS[tab][0].id ? {} : { sort: entry.id }, replace: true }),
    })),
    align: 'end',
  });
}

// Stable card renderers: <snacks-grid> keeps a page's cells while its guard keys (renderItem among
// them) are unchanged, so an inline arrow per draw would re-render every page on every draw.
const renderArtistCell = (item) => artistCard(item);
const renderAlbumCell = (item) => albumCard(item);

function drawGrid(ctx, tab, data) {
  const sort = sortFor(tab, ctx.query);
  const query = listQuery(tab, sort);
  const variant = tab === 'albums' ? 'square' : 'artist';
  const toolbar = html`<div class="music-toolbar">
    <span class="music-count" aria-live="polite">${data ? formatCount(data.total, tab === 'albums' ? 'album' : 'artist') : ''}</span>
    <button class="select-button music-sort" data-look="platter" data-focus-key="music:sort" aria-haspopup="menu" @click=${(event) => openSortMenu(ctx, tab, event.currentTarget)}>
      <span>${sort.label}</span>${icon('chevron-down')}
    </button>
  </div>`;
  const body = !data
    ? html`<snacks-grid .total=${PAGE} .pageSize=${PAGE} .variant=${variant} .gridKey=${'loading'}></snacks-grid>`
    : data.total === 0
      ? emptyState({ icon: 'music', title: tab === 'albums' ? 'No albums yet' : 'No artists yet', body: 'Music appears here once a music library has been scanned.' })
      : html`<snacks-grid .total=${data.total} .pageSize=${PAGE} .variant=${variant} .initialItems=${data.items}
          .gridKey=${`${tab}:${sort.id}`}
          .renderItem=${variant === 'artist' ? renderArtistCell : renderAlbumCell}
          .fetchPage=${(skip, take, signal) => store.resource('/items', { ...query, skip, take }).load({ signal }).then((page) => page.items)}></snacks-grid>`;
  render(ctx, html`<div class="page music-page music-page--grid">
    ${header(ctx, tab, toolbar)}
    ${body}
  </div>`);
}

async function mountGrid(ctx, tab) {
  const sort = sortFor(tab, ctx.query);
  const resource = store.resource('/items', { ...listQuery(tab, sort), skip: 0, take: PAGE });
  const token = (ctx.gridToken = (ctx.gridToken ?? 0) + 1);
  drawGrid(ctx, tab, resource.peek());
  try {
    const data = await resource.load({ signal: ctx.signal });
    if (token === ctx.gridToken) drawGrid(ctx, tab, data);
  } catch (error) {
    if (isAbortError(error) || token !== ctx.gridToken) return;
    render(ctx, html`<div class="page music-page">${header(ctx, tab)}${errorState(error, { onRetry: () => mountGrid(ctx, tab) })}</div>`);
  }
}

// ---- View --------------------------------------------------------------------------------------------

export default {
  title: (ctx) => ({ home: 'Music', albums: 'Albums', artists: 'Artists' }[ctx.props.tab] ?? 'Music'),

  mount(ctx) {
    ctx.onCleanup(playIntent({ video: false })); // the audio path, warmed for its first track
    const tab = ctx.props.tab ?? 'home';
    return tab === 'home' ? mountHome(ctx) : mountGrid(ctx, tab);
  },

  /** A new ?sort= re-renders the grid in place (scroll to top; the toolbar keeps focus). */
  update(ctx) {
    const tab = ctx.props.tab ?? 'home';
    if (tab === 'home') return true;
    window.scrollTo({ top: 0, behavior: 'instant' });
    mountGrid(ctx, tab);
    return true;
  },
};
