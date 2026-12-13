// #/artist/:id — artist page: hero from the artist's photo (fetched online) or the server-generated composite (a 2×2
// mosaic of album covers) at its exact width, over its blurred, ambient-tinted copy; Play (top songs) / Shuffle
// (every song from their albums); Top songs (5, expandable; one sliding row highlight); Albums; About (the biography
// fetched online, four lines with More / Less right under the text, then the credits its licence asks for, each opening its source page);
// Appears on. Route topbar 'overlay': the hero runs under the transparent top bar.
//
// Focus zones: `artist-actions` (entry Play) → `top-tracks` → the album shelves (About's toggle and credits between them).

import { html, nothing, vars } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { shell } from '../core/shell.js';
import { isTv } from '../core/ui-prefs.js';
import { playIntent } from './playback.js';
import { ambientVars, pickArtwork } from '../core/images.js';
import { formatCount } from '../core/format.js';
import { artwork } from '../components/artwork.js';
import { icon } from '../components/icons.js';
import { errorState } from '../components/empty-state.js';
import { skeletonLines } from '../components/skeleton.js';
import { albumCard, coverImage, heroCoverBox, redrawOnResize } from '../components/album-card.js';
import { playItem, playTracks } from '../music/player.js';
import { openArtistMenu, openQueueMenu } from '../music/menus.js';
import '../components/track-list.js';
import '../components/shelf.js';

const TOP_PREVIEW = 5;

function genresOf(artist) {
  const genres = artist.genres?.length ? artist.genres : [...new Set((artist.albums ?? []).flatMap((album) => album.genres ?? []))];
  return genres.slice(0, 3).map((genre) => genre.replace(/\b\p{L}/gu, (letter) => letter.toUpperCase()));
}

function heroSkeleton() {
  return html`<section class="music-hero artist-hero" aria-busy="true">
    <div class="music-hero-inner">
      <div class="music-cover artist-portrait"><div class="skeleton skeleton-art-square skeleton-round"></div></div>
      <div class="music-hero-info">
        <div class="skeleton skeleton-title music-skeleton-title"></div>
        ${skeletonLines(2)}
      </div>
    </div>
  </section>`;
}

function hero(artist) {
  const albums = artist.albums ?? [];
  const top = artist.topTracks ?? [];
  const genres = genresOf(artist);
  const context = { type: 'artist', id: artist.id, title: artist.title };
  return html`<section class="music-hero artist-hero" ${vars(ambientVars(artist.artwork?.colors))}>
    <div class="music-hero-backdrop" aria-hidden="true">${artwork(pickArtwork(artist, 'cover'), 'tiny', { eager: true })}</div>
    <div class="music-hero-inner">
      <div class="music-cover artist-portrait">${coverImage(artist, { cssWidth: heroCoverBox(), alt: artist.title, className: 'music-cover-art', round: true })}</div>
      <div class="music-hero-info">
        <div class="music-eyebrow">Artist</div>
        <h1 class="music-title">${artist.title}</h1>
        <div class="meta-line music-meta">
          ${albums.length ? html`<span>${formatCount(albums.length, 'album')}</span>` : nothing}
          ${artist.appearsOn?.length ? html`<span>Appears on ${formatCount(artist.appearsOn.length, 'album')}</span>` : nothing}
          ${genres.length ? html`<span>${genres.join(', ')}</span>` : nothing}
        </div>
        <div class="music-actions" data-focus-zone="row" data-focus-zone-key="artist-actions" data-focus-memory="off">
          <button class="btn btn-primary btn-lg" data-look="platter" data-autofocus data-focus-entry data-focus-key="artist:play" ?disabled=${!top.length && !albums.length}
              @click=${() => (top.length ? playTracks(top, { startIndex: 0, shuffle: false, context }) : playItem(artist, { shuffle: false }))}>
            ${icon('play')}<span>Play</span></button>
          <button class="btn btn-secondary btn-lg" data-look="platter" data-focus-key="artist:shuffle" ?disabled=${!top.length && !albums.length}
              @click=${() => playItem(artist, { shuffle: true })}>${icon('shuffle')}<span>Shuffle</span></button>
          <button class="btn btn-secondary btn-lg" data-look="platter" data-focus-key="artist:queue" aria-haspopup="menu" ?disabled=${!top.length}
              @click=${(event) => openQueueMenu(artist, event.currentTarget)}>${icon('queue')}<span>Queue</span>${icon('chevron-down')}</button>
          <button class="btn btn-secondary btn-lg btn-icon" data-look="platter" data-focus-key="artist:more" aria-label="More options" aria-haspopup="menu"
              @click=${(event) => openArtistMenu(artist, event.currentTarget)}>${icon('more')}</button>
        </div>
      </div>
    </div>
  </section>`;
}

/** A credit the biography's or photo's licence asks for: a button opening its source page (plain text on a TV). */
function credit(label, url, focusKey) {
  if (!url || isTv()) return html`<span class="music-about-credit">${label}</span>`;
  return html`<button class="btn btn-ghost btn-sm music-about-credit" data-look="platter" data-focus-key=${focusKey}
      @click=${() => shell.openCredit(url).catch(() => {})}><span>${label}</span>${icon('external')}</button>`;
}

/**
 * About: the biography (four lines; More / Less under its last line when it runs longer), then "From Wikipedia · CC BY-SA 4.0" and, for a
 * Wikimedia Commons photo, "Photo: <author>, <licence>". Nothing without a biography.
 */
function about(ctx, artist) {
  const text = artist.overview?.trim();
  if (!text) return nothing;
  const source = artist.credits?.overview;
  const photo = artist.credits?.poster?.source === 'Wikimedia Commons' ? artist.credits.poster : null;
  const open = Boolean(ctx.state.aboutOpen);
  const toggle = open || Boolean(ctx.state.aboutClamped);
  return html`<section class="music-section music-about" data-focus-section aria-labelledby="artist-about">
    <header class="section-header"><h2 class="section-title" id="artist-about">About</h2></header>
    <p class="music-about-text" id="artist-about-text" ?data-open=${open}>${text}</p>
    ${toggle ? html`<div class="music-about-toggle" data-focus-zone="row" data-focus-zone-key="artist-about-toggle">
      <button class="btn btn-ghost btn-sm" data-look="platter" data-focus-key="artist:about-toggle" aria-expanded=${open ? 'true' : 'false'}
          aria-controls="artist-about-text" @click=${() => { ctx.state.aboutOpen = !open; ctx.redraw(); }}>${open ? 'Less' : 'More'}</button>
    </div>` : nothing}
    ${source || photo ? html`<div class="music-about-credits" data-focus-zone="row" data-focus-zone-key="artist-about-credits">
      ${source ? credit(`From ${source.source}${source.license ? ` · ${source.license}` : ''}`, source.url, 'artist:about-source') : nothing}
      ${photo ? credit(`Photo: ${[photo.author, photo.license].filter(Boolean).join(', ')}`, photo.url, 'artist:about-photo') : nothing}
    </div>` : nothing}
  </section>`;
}

/** Whether the biography runs past its four lines (the toggle shows only then); measured after each draw. */
function measureAbout(ctx) {
  requestAnimationFrame(() => {
    if (ctx.signal?.aborted) return; // the page was left meanwhile
    const text = ctx.root?.querySelector('#artist-about-text');
    if (!text || ctx.state.aboutOpen) return;
    const clamped = text.scrollHeight - text.clientHeight > 1;
    if (clamped === Boolean(ctx.state.aboutClamped)) return;
    ctx.state.aboutClamped = clamped;
    ctx.redraw();
  });
}

function page(ctx, artist) {
  const top = artist.topTracks ?? [];
  const expanded = Boolean(ctx.state.expanded);
  const context = { type: 'artist', id: artist.id, title: artist.title };
  const albumShelf = (id, title, items, subtitle) => html`<snacks-shelf .heading=${title} .items=${items} .variant=${'square'} .rowId=${id}
      .renderItem=${(item) => albumCard(item, { focusKey: `${id}:${item.id}`, subtitle: subtitle(item) })}></snacks-shelf>`;
  return html`<div class="music-detail artist-page">
    ${hero(artist)}
    ${top.length ? html`<section class="music-section music-top" data-focus-section aria-labelledby="artist-top">
      <header class="section-header"><h2 class="section-title" id="artist-top">Top songs</h2>
        ${top.length > TOP_PREVIEW ? html`<button class="btn btn-ghost btn-sm" data-look="platter" data-focus-key="artist:top-toggle" aria-expanded=${expanded ? 'true' : 'false'}
            @click=${() => { ctx.state.expanded = !expanded; ctx.redraw(); }}>${expanded ? 'Show less' : `Show all ${top.length}`}</button>` : nothing}
      </header>
      <snacks-track-list .tracks=${top} .variant=${'top'} .limit=${expanded ? top.length : TOP_PREVIEW} .context=${context}
          .focusPrefix=${'top'} .zoneKey=${'top-tracks'}></snacks-track-list>
    </section>` : nothing}
    ${artist.albums?.length ? albumShelf('albums', 'Albums', artist.albums, (item) => (item.year ? String(item.year) : '')) : nothing}
    ${about(ctx, artist)}
    ${artist.appearsOn?.length ? albumShelf('appears-on', 'Appears on', artist.appearsOn, (item) => item.parent?.title ?? '') : nothing}
  </div>`;
}

export default {
  title: (ctx) => store.item(Number(ctx.params.id)).peek()?.title ?? 'Artist',

  snapshot(ctx) {
    return { expanded: Boolean(ctx.state?.expanded), aboutOpen: Boolean(ctx.state?.aboutOpen) };
  },

  async mount(ctx) {
    ctx.onCleanup(playIntent({ video: false })); // the audio path, warmed for its first track
    const id = Number(ctx.params.id);
    const resource = store.item(id);
    ctx.state = { expanded: Boolean(ctx.restored?.expanded), aboutOpen: Boolean(ctx.restored?.aboutOpen), aboutClamped: false };
    const draw = (artist) => {
      if (!artist) {
        ctx.render(html`<div class="music-detail artist-page">${heroSkeleton()}</div>`);
        return;
      }
      ctx.setTitle(artist.title);
      ctx.render(page(ctx, artist));
      if (artist.overview) measureAbout(ctx);
    };
    ctx.redraw = () => draw(resource.peek());
    draw(resource.peek());
    ctx.subscribe(resource, draw);
    redrawOnResize(ctx, ctx.redraw);
    try {
      draw(await resource.load({ signal: ctx.signal }));
    } catch (error) {
      if (isAbortError(error)) return;
      ctx.render(html`<div class="page music-page music-error">${errorState(error, { onRetry: () => ctx.navigate(`/artist/${id}`, { replace: true }) })}</div>`);
    }
  },
};
