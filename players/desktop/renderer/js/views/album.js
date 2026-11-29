// #/album/:id — album page: the cover at its exact width over an
// ambient backdrop tinted from artwork.colors, year · songs · duration · genres, Play / Shuffle / Queue / More,
// a disc-grouped track list with one sliding row highlight and the current-track equalizer, then "More by
// <artist>". Route topbar 'overlay': the hero runs under the transparent top bar.
//
// Focus zones: `album-actions` (entry Play) → `tracks` (entry: the playing track when it is on this album) →
// the "More by" shelf. Up from the actions reaches the artist link, then the top bar.

import { html, nothing, vars } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { playIntent } from './playback.js';
import { ambientVars, pickArtwork } from '../core/images.js';
import { formatCount, formatDuration } from '../core/format.js';
import { artwork } from '../components/artwork.js';
import { icon } from '../components/icons.js';
import { errorState } from '../components/empty-state.js';
import { skeletonLines } from '../components/skeleton.js';
import { openMenu } from '../components/menu.js';
import { albumCard, coverImage, heroCoverBox, redrawOnResize } from '../components/album-card.js';
import { playTracks, enqueue } from '../music/player.js';
import { openAlbumMenu } from '../music/menus.js';
import '../components/track-list.js';
import '../components/shelf.js';

const VARIOUS = 'Various Artists';

function totalDuration(album) {
  if (typeof album.totalDurationSeconds === 'number') return album.totalDurationSeconds;
  return (album.tracks ?? []).reduce((sum, track) => sum + (track.durationSeconds ?? 0), 0);
}

function queueMenu(album, anchor) {
  const context = { label: `“${album.title}”` };
  openMenu({
    anchor,
    label: 'Queue',
    items: [
      { label: 'Play next', icon: 'next', onSelect: () => enqueue(album.tracks, { next: true, label: context.label }) },
      { label: 'Add to queue', icon: 'queue', onSelect: () => enqueue(album.tracks, { label: context.label }) },
    ],
    align: 'start',
  });
}

function heroSkeleton() {
  return html`<section class="music-hero album-hero" aria-busy="true">
    <div class="music-hero-inner">
      <div class="music-cover album-cover"><div class="skeleton skeleton-art-square"></div></div>
      <div class="music-hero-info">
        <div class="skeleton skeleton-title music-skeleton-title"></div>
        ${skeletonLines(3)}
      </div>
    </div>
  </section>`;
}

function hero(album) {
  const artist = album.artist ?? album.parent;
  const compilation = artist?.title === VARIOUS;
  const tracks = album.tracks ?? [];
  const context = { type: 'album', id: album.id, title: album.title };
  const genres = (album.genres ?? []).slice(0, 2).map((genre) => genre.replace(/\b\p{L}/gu, (letter) => letter.toUpperCase()));
  return html`<section class="music-hero album-hero" ${vars(ambientVars(album.artwork?.colors))}>
    <div class="music-hero-backdrop" aria-hidden="true">${artwork(pickArtwork(album, 'cover'), 'tiny', { eager: true })}</div>
    <div class="music-hero-inner">
      <div class="music-cover album-cover">${coverImage(album, { cssWidth: heroCoverBox(), alt: `${album.title} cover`, className: 'music-cover-art' })}</div>
      <div class="music-hero-info">
        <div class="music-eyebrow">${compilation ? 'Compilation' : 'Album'}</div>
        <h1 class="music-title">${album.title}</h1>
        ${artist?.title
          ? html`<div class="music-hero-artist">${artist.id && !compilation
            ? html`<a class="link music-artist-link" data-look="link" href=${`#/artist/${artist.id}`} data-focus-key="album:artist">${artist.title}</a>`
            : html`<span>${artist.title}</span>`}</div>`
          : nothing}
        <div class="meta-line music-meta">
          ${album.year ? html`<span>${album.year}</span>` : nothing}
          <span>${formatCount(tracks.length, 'song')}</span>
          ${totalDuration(album) ? html`<span>${formatDuration(totalDuration(album))}</span>` : nothing}
          ${genres.length ? html`<span>${genres.join(', ')}</span>` : nothing}
        </div>
        <div class="music-actions" data-focus-zone="row" data-focus-zone-key="album-actions" data-focus-memory="off">
          <button class="btn btn-primary btn-lg" data-look="platter" data-autofocus data-focus-entry data-focus-key="album:play" ?disabled=${!tracks.length}
              @click=${() => playTracks(tracks, { startIndex: 0, shuffle: false, context })}>${icon('play')}<span>Play</span></button>
          <button class="btn btn-secondary btn-lg" data-look="platter" data-focus-key="album:shuffle" ?disabled=${!tracks.length}
              @click=${() => playTracks(tracks, { shuffle: true, context })}>${icon('shuffle')}<span>Shuffle</span></button>
          <button class="btn btn-secondary btn-lg" data-look="platter" data-focus-key="album:queue" aria-haspopup="menu" ?disabled=${!tracks.length}
              @click=${(event) => queueMenu(album, event.currentTarget)}>${icon('queue')}<span>Queue</span>${icon('chevron-down')}</button>
          <button class="btn btn-secondary btn-lg btn-icon" data-look="platter" data-focus-key="album:more" aria-label="More options" aria-haspopup="menu"
              @click=${(event) => openAlbumMenu(album, event.currentTarget)}>${icon('more')}</button>
        </div>
      </div>
    </div>
  </section>`;
}

function page(album, moreBy) {
  const artist = album.artist ?? album.parent;
  const context = { type: 'album', id: album.id, title: album.title };
  const others = moreBy?.filter((entry) => entry.id !== album.id) ?? [];
  return html`<div class="music-detail album-page">
    ${hero(album)}
    <section class="music-section music-tracks" data-focus-section aria-label="Songs">
      <snacks-track-list .tracks=${album.tracks ?? []} .variant=${'album'} .albumArtist=${artist?.title ?? null} .context=${context}
          .zoneKey=${'tracks'}></snacks-track-list>
    </section>
    ${others.length
      ? html`<snacks-shelf .heading=${`More by ${artist.title}`} .items=${others} .variant=${'square'} .rowId=${'more-by'}
          .href=${`#/artist/${artist.id}`} .renderItem=${(item) => albumCard(item, { focusKey: `more-by:${item.id}`, subtitle: item.year ? String(item.year) : '' })}></snacks-shelf>`
      : nothing}
  </div>`;
}

export default {
  title: (ctx) => store.item(Number(ctx.params.id)).peek()?.title ?? 'Album',

  async mount(ctx) {
    ctx.onCleanup(playIntent({ video: false })); // the audio path, warmed for its first track
    const id = Number(ctx.params.id);
    const resource = store.item(id);
    let moreBy = null;
    const draw = (album) => {
      if (!album) {
        ctx.render(html`<div class="music-detail album-page">${heroSkeleton()}</div>`);
        return;
      }
      ctx.setTitle(album.title);
      ctx.render(page(album, moreBy));
    };
    draw(resource.peek());
    ctx.subscribe(resource, draw);
    redrawOnResize(ctx, () => draw(resource.peek()));
    let album;
    try {
      album = await resource.load({ signal: ctx.signal });
      draw(album);
    } catch (error) {
      if (isAbortError(error)) return;
      ctx.render(html`<div class="page music-page music-error">${errorState(error, { onRetry: () => ctx.navigate(`/album/${id}`, { replace: true }) })}</div>`);
      return;
    }
    // "More by": the artist's other albums (cached for the artist page too). Not for compilations.
    const artist = album.artist ?? album.parent;
    if (artist?.id && artist.title !== VARIOUS) {
      store.item(artist.id).load({ signal: ctx.signal }).then((detail) => {
        moreBy = detail?.albums ?? [];
        draw(resource.peek());
      }, () => {});
    }
  },
};
