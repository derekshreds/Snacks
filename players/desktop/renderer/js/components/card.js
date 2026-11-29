// Card variants (plain lit templates, no per-card element cost — a 3k-cell grid stays cheap).
//
//   posterCard(item, opts)     2:3 movies/shows (progress, watched check, "N new" badge)
//   landscapeCard(item, opts)  16:9 Continue watching / Up next ("S2 · E4 · 23m left" + progress)
//   squareCard(item, opts)     1:1 albums; { round: true } for artists
//   episodeRow(item, opts)     show page episode list row
//   cardFor(item, variant, opts)
//
// opts:
//   href        override the detail link (default hrefFor(item))
//   focusKey    stable key for focus restore (default `item-<id>`; shelves prefix their row id)
//   onPlay(item)              shows a play affordance (hover button / row click)
//   onMenu(item, anchorEl)    context menu: right-click, TV long-press OK, and the hover "more" button
//   onToggleList(item)        hover "+ My List" quick action
//   subtitle    override the subtitle text
//   eager       load artwork eagerly (first visible row)
//   autofocus   mark the card link data-autofocus (initial focus target in TV mode)
//   playOnClick (landscape) activating the card plays instead of opening the detail page
// Cards read user state from the Map (userState.of), so StateChange/SSE updates patch in place.

import { html, nothing, vars } from '../core/render.js';
import { userState } from '../core/store.js';
import { hrefFor } from '../core/routes.js';
import { pickArtwork, ambientVars } from '../core/images.js';
import {
  episodeCode, formatRemaining, formatRuntime, itemSubtitle, itemTitle, joinMeta, progressFraction, relativeDate, formatDuration,
} from '../core/format.js';
import { artwork } from './artwork.js';
import { localDay } from '../views/detail-model.js';
import { titleHue, playedSeconds } from '../views/home-reasons.js';
import { icon } from './icons.js';

// ---- State helpers (exported for views) ----------------------------------------------

/** 0..1 resume progress for a leaf item; 0 when not started or completed. */
export function leafProgress(item, state = userState.of(item)) {
  if (!state || state.completed) return 0;
  return progressFraction(state.positionSeconds, playedSeconds(item, state)); // against the runtime of the version played
}

/** Watched: leaves use completed; containers compare leaf counts. */
export function isWatched(item, state = userState.of(item)) {
  if (!state) return false;
  if (typeof state.leafCount === 'number' && state.leafCount > 0) return (state.watchedLeafCount ?? 0) >= state.leafCount;
  return Boolean(state.completed);
}

export function inMyList(item, state = userState.of(item)) {
  return Boolean(state?.inMyList);
}

// ---- Shared pieces -------------------------------------------------------------------

function contextHandler(item, opts) {
  if (!opts.onMenu) return null;
  return (event) => {
    event.preventDefault();
    opts.onMenu(item, event.currentTarget.querySelector('.card-link, .episode-row') ?? event.currentTarget);
  };
}

function progressBar(fraction, className = 'card-progress') {
  return html`<div class="progress ${className}" role="progressbar" aria-label="Watched" aria-valuemin="0" aria-valuemax="100"
    aria-valuenow=${Math.round(fraction * 100)} ${vars({ '--progress': fraction.toFixed(4) })}></div>`;
}

function corner(item, state) {
  const fresh = state?.newLeafCount;
  if (fresh) return html`<div class="card-corner"><span class="badge badge-new">${fresh} new</span></div>`;
  if (isWatched(item, state)) return html`<div class="card-corner"><span class="card-watched" title="Watched">${icon('check')}</span></div>`;
  return nothing;
}

function quickActions(item, opts, state) {
  if (!opts.onPlay && !opts.onToggleList && !opts.onMenu) return nothing;
  const listed = inMyList(item, state);
  const stop = (fn) => (event) => {
    event.preventDefault();
    event.stopPropagation();
    fn(item, event.currentTarget);
  };
  return html`<div class="card-actions-box"><div class="card-actions">
    ${opts.onPlay ? html`<button class="btn btn-primary btn-icon" tabindex="-1" data-focus-skip aria-label="Play ${item.title}" @click=${stop(opts.onPlay)}>${icon('play')}</button>` : nothing}
    ${opts.onToggleList ? html`<button class="btn btn-secondary btn-icon" tabindex="-1" data-focus-skip aria-pressed=${listed ? 'true' : 'false'}
        aria-label=${listed ? 'Remove from My List' : 'Add to My List'} @click=${stop(opts.onToggleList)}>${icon(listed ? 'check' : 'plus')}</button>` : nothing}
    ${opts.onMenu ? html`<button class="btn btn-secondary btn-icon" tabindex="-1" data-focus-skip aria-label="More options" @click=${stop(opts.onMenu)}>${icon('more')}</button>` : nothing}
  </div></div>`;
}

/** Typographic tile options for a card's missing art (never a blank grey box). */
function typeTile(item, title) {
  const glyph = item?.type === 'show' || item?.type === 'episode' || item?.type === 'season' ? 'tv' : item?.type === 'album' || item?.type === 'artist' ? 'music' : 'film';
  return { fallback: title, typeHue: titleHue(title), typeGlyph: glyph };
}

function accessibleLabel(...parts) {
  return parts.filter(Boolean).join(', ');
}

// ---- Variants ---------------------------------------------------------------------------

export function posterCard(item, opts = {}) {
  const state = userState.of(item);
  const fraction = leafProgress(item, state);
  const title = itemTitle(item);
  const subtitle = opts.subtitle ?? itemSubtitle(item);
  const href = opts.href ?? hrefFor(item) ?? undefined;
  return html`<article class="card card--poster" ?data-unavailable=${item.available === false} ?data-context=${Boolean(opts.onMenu)}
      @contextmenu=${contextHandler(item, opts)} @snacks-context=${contextHandler(item, opts)}>
    <a class="card-link" data-look="tile" href=${href ?? nothing} data-focus-key=${opts.focusKey ?? `item-${item.id}`} ?data-autofocus=${Boolean(opts.autofocus)}
        aria-label=${accessibleLabel(title, subtitle, isWatched(item, state) ? 'watched' : null, state?.newLeafCount ? `${state.newLeafCount} new episodes` : null)}>
      <div class="card-art" ${vars(ambientVars(item.artwork?.colors))}>
        ${artwork(pickArtwork(item, 'poster'), 'poster', { ...typeTile(item, title), eager: opts.eager })}
        ${corner(item, state)}
        ${fraction > 0 ? progressBar(fraction) : nothing}
      </div>
      ${opts.showTitle === false ? nothing : html`<div class="card-body">
        <div class="card-title">${title}</div>
        ${subtitle ? html`<div class="card-subtitle">${subtitle}</div>` : nothing}
      </div>`}
    </a>
    ${quickActions(item, opts, state)}
  </article>`;
}

/** Subtitle for Continue/Up next cards: "S2 · E4 · 23m left" or "23m left" / "1h 52m". */
export function continueSubtitle(item, state = userState.of(item)) {
  const remaining = state && !state.completed && state.positionSeconds > 0
    ? formatRemaining(state.positionSeconds, item.durationSeconds)
    : formatDuration(item.durationSeconds) || formatRuntime(item.runtimeMinutes);
  if (item.type === 'episode') return joinMeta([episodeCode(item.parentIndex, item.index), remaining]);
  return remaining;
}

export function landscapeCard(item, opts = {}) {
  const state = userState.of(item);
  const fraction = leafProgress(item, state);
  const title = itemTitle(item);
  const subtitle = opts.subtitle ?? continueSubtitle(item, state);
  const href = opts.href ?? hrefFor(item) ?? undefined;
  const artPath = pickArtwork(item, 'landscape');
  // A backdrop reads better with the title logo on it; episode stills speak for themselves.
  const showLogo = item.type !== 'episode' && artPath && artPath === item.artwork?.backdrop && item.artwork?.logo;
  return html`<article class="card card--landscape" ?data-unavailable=${item.available === false} ?data-context=${Boolean(opts.onMenu)}
      @contextmenu=${contextHandler(item, opts)} @snacks-context=${contextHandler(item, opts)}>
    <a class="card-link" data-look="tile" href=${href ?? nothing} data-focus-key=${opts.focusKey ?? `item-${item.id}`} ?data-autofocus=${Boolean(opts.autofocus)}
        aria-label=${accessibleLabel(title, subtitle)}
        @click=${opts.onPlay && opts.playOnClick ? (event) => { event.preventDefault(); opts.onPlay(item); } : null}>
      <div class="card-art" ${vars(ambientVars(item.artwork?.colors ?? item.grandparent?.artwork?.colors))}>
        ${artwork(artPath, 'landscape', { ...typeTile(item, title), eager: opts.eager })}
        ${showLogo ? artwork(item.artwork.logo, 'logo', { className: 'card-art-logo', fit: 'contain' }) : nothing}
        ${opts.onPlay ? html`<div class="card-play" aria-hidden="true"><span>${icon('play')}</span></div>` : nothing}
        ${fraction > 0 ? progressBar(fraction) : nothing}
      </div>
      <div class="card-body">
        <div class="card-title">${title}</div>
        ${subtitle ? html`<div class="card-subtitle">${subtitle}</div>` : nothing}
      </div>
    </a>
    ${opts.onMenu ? quickActions(item, { onMenu: opts.onMenu }, state) : nothing}
  </article>`;
}

export function squareCard(item, opts = {}) {
  const round = opts.round ?? item.type === 'artist';
  const title = item.title;
  const subtitle = opts.subtitle ?? itemSubtitle(item);
  const href = opts.href ?? hrefFor(item) ?? undefined;
  return html`<article class="card ${round ? 'card--artist' : 'card--square'}" ?data-context=${Boolean(opts.onMenu)}
      @contextmenu=${contextHandler(item, opts)} @snacks-context=${contextHandler(item, opts)}>
    <a class="card-link" data-look="tile" href=${href ?? nothing} data-focus-key=${opts.focusKey ?? `item-${item.id}`} ?data-autofocus=${Boolean(opts.autofocus)} aria-label=${accessibleLabel(title, subtitle)}>
      <div class="card-art" ${vars(ambientVars(item.artwork?.colors))}>
        ${artwork(pickArtwork(item, 'square'), 'square', round ? { fallback: title } : { fallbackIcon: 'music' })}
      </div>
      <div class="card-body">
        <div class="card-title">${title}</div>
        ${subtitle ? html`<div class="card-subtitle">${subtitle}</div>` : nothing}
      </div>
    </a>
    ${round ? nothing : quickActions(item, { onPlay: opts.onPlay, onMenu: opts.onMenu }, null)}
  </article>`;
}

/**
 * Episode list row. With opts.onPlay the row is a button that plays; otherwise a link to the episode.
 * opts.showOverview (default true), opts.number (default item.index).
 */
export function episodeRow(item, opts = {}) {
  const state = userState.of(item);
  const fraction = leafProgress(item, state);
  const watched = isWatched(item, state);
  const runtime = formatDuration(item.durationSeconds) || formatRuntime(item.runtimeMinutes);
  const airDay = localDay(item.releaseDate); // a calendar day, not a UTC instant
  const aired = airDay ? relativeDate(airDay) : null;
  const number = opts.number ?? item.index;
  const label = accessibleLabel(number != null ? `Episode ${number}` : null, item.title, runtime, watched ? 'watched' : null,
    fraction > 0 ? formatRemaining(state.positionSeconds, item.durationSeconds) : null);
  const body = html`
    <div class="card-art">
      ${artwork(pickArtwork(item, 'thumb'), 'thumb', { fallbackIcon: 'film' })}
      <div class="card-play" aria-hidden="true"><span>${icon('play')}</span></div>
      ${fraction > 0 ? progressBar(fraction) : nothing}
    </div>
    <div class="episode-row-body">
      <div class="episode-row-head">
        ${number != null ? html`<span class="episode-row-number">${number}</span>` : nothing}
        <span class="episode-row-title">${item.title}</span>
      </div>
      <div class="meta-line">${runtime ? html`<span>${runtime}</span>` : nothing}${aired ? html`<span>${aired}</span>` : nothing}
        ${fraction > 0 ? html`<span>${formatRemaining(state.positionSeconds, item.durationSeconds)}</span>` : nothing}</div>
      ${opts.showOverview !== false && item.overview ? html`<p class="episode-row-overview">${item.overview}</p>` : nothing}
    </div>
    <div class="episode-row-status">${watched ? html`<span class="card-watched" title="Watched">${icon('check')}</span>` : nothing}</div>`;
  const menu = contextHandler(item, opts);
  return opts.onPlay
    ? html`<button class="episode-row" data-focus-key=${opts.focusKey ?? `item-${item.id}`} aria-label=${label} ?data-context=${Boolean(opts.onMenu)}
        @click=${() => opts.onPlay(item)} @contextmenu=${menu} @snacks-context=${menu}>${body}</button>`
    : html`<a class="episode-row" href=${opts.href ?? hrefFor(item) ?? nothing} data-focus-key=${opts.focusKey ?? `item-${item.id}`} aria-label=${label}
        ?data-context=${Boolean(opts.onMenu)} @contextmenu=${menu} @snacks-context=${menu}>${body}</a>`;
}

/** Variant dispatcher used by shelves and grids. */
export function cardFor(item, variant, opts) {
  switch (variant) {
    case 'landscape': return landscapeCard(item, opts);
    case 'square': return squareCard(item, opts);
    case 'artist': return squareCard(item, { ...opts, round: true });
    default: return posterCard(item, opts);
  }
}
