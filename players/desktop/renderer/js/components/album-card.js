// Music cards for shelves and sparse grids, plus the music surfaces' cover image.
//   albumCard(album, opts)   square cover, "Artist · Year", hover Play + More, now-playing badge
//   artistCard(artist, opts) round composite portrait (server-made 2×2 album mosaic)
//   equalizer()              the animated "now playing" bars (also used by track lists)
//   coverImage(item, opts)   one eager cover at the exact width its box needs (album / artist hero, Now Playing)
//   heroCoverBox()           the album / artist hero cover's CSS width right now (music.css --music-cover-w)
//   redrawOnResize(ctx, fn)  re-render a view when the window size changes (rAF-coalesced), so covers re-request
//
// Box geometry matches skeletonCard('square'|'artist') exactly (same .card/.card-art/.card-body
// structure), so <snacks-grid>'s row-height estimate and scroll restore stay exact. Missing art is a
// typographic tile (the title on its own stable hue with a music glyph), never a blank box.
//
// The now-playing badge is not a re-render: cards carry data-album-id, and one subscription toggles
// [data-now-playing] on the (at most two) affected cards when the current album changes; the
// equalizer's paused state follows <html data-music-state>.

import { html, nothing, vars } from '../core/render.js';
import { ambientVars, artUrl, pickArtwork } from '../core/images.js';
import { joinMeta, initials } from '../core/format.js';
import { music, playItem } from '../music/player.js';
import { openAlbumMenu, openArtistMenu } from '../music/menus.js';
import { titleHue, avatarHue } from '../views/home-reasons.js';
import { coverRequestWidth, heroCoverWidth } from '../views/music-model.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';

/** Four animated bars; static under reduced motion or while paused. */
export function equalizer(className = '') {
  return html`<span class="eq ${className}" aria-hidden="true"><i></i><i></i><i></i><i></i></span>`;
}

// ---- Cover image (eager single image) ----------------------------------------------------------------
// artwork()'s srcset serves lazy grids; a hero cover is one known box, so it asks for exactly
// snapUp(box × devicePixelRatio) (the server sends the original when it is smaller: it never upscales). Covers
// already shown this session appear at once on a re-mount (no fade-in replay on Back).

const shownCovers = new Set();

function onCoverLoad(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-loaded', true);
  if (shownCovers.size < 500) shownCovers.add(image.getAttribute('src'));
}

function onCoverError(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-failed', true);
  image.parentElement?.querySelector('.art-fallback')?.removeAttribute('hidden');
}

/**
 * coverImage(item, { cssWidth, alt, className, round })
 *   cssWidth   the box's CSS width (views/music-model.js mirrors the CSS); the request is that × devicePixelRatio
 *   round      artist portraits: the fallback tile carries no glyph, just the name
 */
export function coverImage(item, { cssWidth, alt = '', className = '', round = false } = {}) {
  const path = pickArtwork(item, 'cover');
  const title = item?.title ?? '';
  const width = coverRequestWidth({ cssWidth, dpr: globalThis.devicePixelRatio || 1 });
  const src = artUrl(path, width);
  // Round (an artist): the initials, like a person's circle; the name is already beside or under it.
  const fallback = round
    ? html`<div class="art-fallback art-initials" ?hidden=${Boolean(src)} aria-hidden="true" ${vars({ '--type-h': avatarHue(title) })}>${initials(title)}</div>`
    : html`<div class="art-fallback art-type" ?hidden=${Boolean(src)} aria-hidden="true" ${vars({ '--type-h': titleHue(title) })}>
    <span class="art-type-title">${title}</span>${icon('music', { className: 'art-type-glyph' })}</div>`;
  if (!src) return fallback;
  return html`<img class="art ${className}" src=${src} alt=${alt} ?data-shown=${shownCovers.has(src)} decoding="async" loading="eager"
      fetchpriority="high" draggable="false" @load=${onCoverLoad} @error=${onCoverError}>${fallback}`;
}

/** The hero cover's CSS width right now (music.css --music-cover-w, mirrored by views/music-model.js). */
export function heroCoverBox() {
  const rootPx = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
  return heroCoverWidth({ viewportWidth: window.innerWidth, rootPx });
}

/** Re-renders a view after a window resize (rAF-coalesced): its covers then ask for the width the new box needs. */
export function redrawOnResize(ctx, redraw) {
  let frame = 0;
  ctx.listen(window, 'resize', () => {
    if (frame) return;
    frame = requestAnimationFrame(() => {
      frame = 0;
      redraw();
    });
  }, { passive: true });
  ctx.onCleanup(() => cancelAnimationFrame(frame));
}

// ---- Now-playing state shared by every music surface -------------------------------------------

let markedAlbum = null;

function currentAlbumId() {
  return music.visible && music.status !== 'idle' ? music.track?.parent?.id ?? null : null;
}

function syncNowPlaying() {
  const root = document.documentElement;
  const state = !music.visible || music.status === 'idle' ? null : music.isPlaying() ? 'playing' : 'paused';
  if (state) root.dataset.musicState = state;
  else delete root.dataset.musicState;
  const album = currentAlbumId();
  if (album === markedAlbum) return;
  for (const id of [markedAlbum, album]) {
    if (id === null) continue;
    for (const card of document.querySelectorAll(`.album-card[data-album-id="${id}"]`)) card.toggleAttribute('data-now-playing', id === album);
  }
  markedAlbum = album;
}

music.subscribe((reasons) => {
  if (reasons.has('track') || reasons.has('status') || reasons.has('queue')) syncNowPlaying();
});

// ---- Cards ---------------------------------------------------------------------------------------

function menuHandler(item, open) {
  return (event) => {
    event.preventDefault();
    open(item, event.currentTarget.querySelector('.card-link') ?? event.currentTarget);
  };
}

/**
 * Album card. opts: focusKey, eager, subtitle, href.
 * Click opens the album; the hover Play button plays it; right-click / long-press / More opens the menu.
 */
export function albumCard(item, opts = {}) {
  const title = item.title || 'Unknown album';
  const subtitle = opts.subtitle ?? joinMeta([item.parent?.title, item.year]);
  const href = opts.href ?? `#/album/${item.id}`;
  const menu = menuHandler(item, openAlbumMenu);
  const play = (event) => {
    event.preventDefault();
    event.stopPropagation();
    playItem(item, { shuffle: false });
  };
  const more = (event) => {
    event.preventDefault();
    event.stopPropagation();
    openAlbumMenu(item, event.currentTarget);
  };
  return html`<article class="card card--square album-card" data-album-id=${item.id} data-context
      ?data-now-playing=${currentAlbumId() === item.id} @contextmenu=${menu} @snacks-context=${menu}>
    <a class="card-link" data-look="tile" href=${href} data-focus-key=${opts.focusKey ?? `item-${item.id}`}
        aria-label=${joinMeta([title, subtitle], ', ')}>
      <div class="card-art" ${vars(ambientVars(item.artwork?.colors))}>
        ${artwork(pickArtwork(item, 'square'), 'square', { fallback: title, typeHue: titleHue(title), typeGlyph: 'music', eager: opts.eager })}
        <span class="album-card-badge" aria-hidden="true">${equalizer()}</span>
      </div>
      <div class="card-body">
        <div class="card-title">${title}</div>
        ${subtitle ? html`<div class="card-subtitle">${subtitle}</div>` : nothing}
      </div>
    </a>
    <div class="card-actions-box"><div class="card-actions">
      <button class="btn btn-primary btn-icon" tabindex="-1" data-focus-skip aria-label="Play ${title}" @click=${play}>${icon('play')}</button>
      <button class="btn btn-secondary btn-icon" tabindex="-1" data-focus-skip aria-label="More options for ${title}" @click=${more}>${icon('more')}</button>
    </div></div>
  </article>`;
}

/**
 * Artist card (round). opts: focusKey, eager, subtitle. The same box as squareCard({ round: true }) (the grid's
 * estimate and skeletons match); missing art is the artist's initials in a circle of their own hue (the name is the
 * caption under it, so the circle never repeats it), the same fallback as a person's.
 */
export function artistCard(item, opts = {}) {
  const title = item.title || 'Unknown artist';
  const subtitle = opts.subtitle ?? '';
  const menu = menuHandler(item, openArtistMenu);
  const more = (event) => {
    event.preventDefault();
    event.stopPropagation();
    openArtistMenu(item, event.currentTarget);
  };
  return html`<article class="card card--artist artist-card" data-context @contextmenu=${menu} @snacks-context=${menu}>
    <a class="card-link" data-look="tile" href=${opts.href ?? `#/artist/${item.id}`} data-focus-key=${opts.focusKey ?? `item-${item.id}`}
        aria-label=${joinMeta([title, subtitle], ', ')}>
      <div class="card-art" ${vars(ambientVars(item.artwork?.colors))}>
        ${artwork(pickArtwork(item, 'square'), 'square', { fallback: initials(title), initials: true, typeHue: avatarHue(title), eager: opts.eager })}
      </div>
      <div class="card-body">
        <div class="card-title">${title}</div>
        ${subtitle ? html`<div class="card-subtitle">${subtitle}</div>` : nothing}
      </div>
    </a>
    <div class="card-actions-box"><div class="card-actions">
      <button class="btn btn-secondary btn-icon" tabindex="-1" data-focus-skip aria-haspopup="menu"
          aria-label="More options for ${title}" @click=${more}>${icon('more')}</button>
    </div></div>
  </article>`;
}

/** Variant dispatcher for shelves/grids: 'square' → album, 'artist' → artist. */
export function musicCard(item, variant, opts) {
  return item.type === 'artist' || variant === 'artist' ? artistCard(item, opts) : albumCard(item, opts);
}
