// <snacks-episode-list>: a season's episodes on the show page, drawn as list rows.
// One focus column ("episodes", data-focus-lookahead="2": a held key reveals two rows ahead, so the page keeps up with
// the highlight): each row is ONE focusable — the whole row plays the episode — and one sliding
// highlight (core/platter.js, a soft --row-current fill, never inverted) moves between rows by transform; the
// current row's still lifts 0.96 → 1. The row's other actions (Mark watched, More) live in the item menu: the
// ContextMenu key / Shift+F10 / right-click on desktop, a long press of OK on TV; with the mouse, two quiet
// buttons also appear on the hovered row (pointer only, never in the focus order).
// Rows are keyed by episode id and read user state from the Map, so watched/progress changes from a
// StateChange or SSE patch the row in place (focus, the highlight and scroll stay put).
//
//   html`<snacks-episode-list .episodes=${season.episodes} .skeletonCount=${23} .highlightId=${3206} .nextId=${3207}
//          .onPlay=${(episode) => …} .onToggleWatched=${(episode) => …} .onMenu=${(episode, anchor) => …}>
//        </snacks-episode-list>`
//   .episodes = undefined renders skeleton rows (skeletonCount of them).

import { Component, defineComponent, html, nothing, repeat, vars } from '../core/render.js';
import { userState } from '../core/store.js';
import { platterFor } from '../core/platter.js';
import { ambientVars, pickArtwork } from '../core/images.js';
import { formatDuration, formatRemaining, formatRuntime, formatDate } from '../core/format.js';
import { localDay } from '../views/detail-model.js';
import { leafProgress, isWatched } from './card.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';

class SnacksEpisodeList extends Component {
  static props = ['episodes', 'skeletonCount', 'highlightId', 'nextId', 'onPlay', 'onToggleWatched', 'onMenu'];

  // The one sliding row highlight: hidden until a row is current (no "selected" rest state in a list).
  #platter = platterFor(() => this.querySelector(':scope > .episode-rows[data-focus-zone]'), (rows) => ({
    orientation: 'vertical',
    className: 'platter--row',
    items: () => [...rows.querySelectorAll(':scope > .episode > .episode-main')],
  }));

  connected() {
    this.classList.add('episode-list');
    this.subscribe(userState, (ids) => {
      if (this.episodes?.some((episode) => ids.has(episode.id))) this.requestUpdate();
    });
  }

  updated() {
    this.#platter();
  }

  disconnected() {
    this.#platter.destroy();
  }

  #row(episode) {
    const state = userState.of(episode);
    const fraction = leafProgress(episode, state);
    const watched = isWatched(episode, state);
    const runtime = formatRuntime(episode.runtimeMinutes) || formatDuration(episode.durationSeconds);
    const airDate = localDay(episode.releaseDate);
    const aired = airDate ? formatDate(airDate) : '';
    const left = fraction > 0 ? formatRemaining(state.positionSeconds, episode.durationSeconds) : '';
    const number = Number.isInteger(episode.index) ? episode.index : null;
    const unavailable = episode.available === false;
    const next = episode.id === this.nextId && !watched;
    const label = [number !== null ? `Episode ${number}` : null, episode.title, runtime, watched ? 'watched' : null, next ? 'up next' : null, left || null]
      .filter(Boolean).join(', ');
    const menu = (event) => {
      event.preventDefault();
      this.onMenu?.(episode, event.currentTarget.querySelector('.episode-main') ?? event.currentTarget);
    };
    const pointerOnly = (fn) => (event) => {
      event.stopPropagation();
      fn(event);
    };
    return html`<li class="episode" ?data-highlight=${episode.id === this.highlightId} ?data-watched=${watched}
        ?data-unavailable=${unavailable} ?data-next=${next} ?data-context=${Boolean(this.onMenu)}
        @contextmenu=${this.onMenu ? menu : null} @snacks-context=${this.onMenu ? menu : null}>
      <button class="episode-main" data-look="row" data-focus-key=${`item-${episode.id}`} aria-label=${`Play ${label}`}
          aria-keyshortcuts=${this.onMenu ? 'Shift+F10 ContextMenu Control+Enter' : nothing} @click=${() => this.onPlay?.(episode)}>
        <span class="episode-still" ${vars(ambientVars(episode.artwork?.colors ?? episode.grandparent?.artwork?.colors))}>
          ${artwork(pickArtwork(episode, 'thumb'), 'thumb', { fallbackIcon: 'film' })}
          <span class="card-play" aria-hidden="true"><span>${icon('play')}</span></span>
          ${watched ? html`<span class="episode-watched" aria-hidden="true">${icon('check')}</span>` : nothing}
          ${fraction > 0 ? html`<span class="progress episode-progress" ${vars({ '--progress': fraction.toFixed(4) })}></span>` : nothing}
        </span>
        <span class="episode-body">
          <span class="episode-head">
            ${number !== null ? html`<span class="episode-number">${number}</span>` : nothing}
            <span class="episode-title" dir="auto">${episode.title}</span>
            ${next ? html`<span class="badge episode-next">${left ? 'Resume' : 'Up next'}</span>` : nothing}
          </span>
          <span class="meta-line episode-meta">
            ${runtime ? html`<span>${runtime}</span>` : nothing}
            ${aired ? html`<span>${aired}</span>` : nothing}
            ${left ? html`<span class="episode-left">${left}</span>` : nothing}
            ${unavailable ? html`<span>Unavailable</span>` : nothing}
          </span>
          ${episode.overview ? html`<span class="episode-overview" dir="auto">${episode.overview}</span>` : nothing}
        </span>
      </button>
      ${this.onToggleWatched || this.onMenu ? html`<span class="episode-actions">
        ${this.onToggleWatched ? html`<button class="btn btn-secondary btn-icon btn-sm episode-watch" data-look="platter" tabindex="-1" data-focus-skip
            aria-pressed=${watched ? 'true' : 'false'} aria-label=${watched ? `Mark ${episode.title} as unwatched` : `Mark ${episode.title} as watched`}
            @click=${pointerOnly(() => this.onToggleWatched(episode))}>${icon(watched ? 'check-circle' : 'check')}</button>` : nothing}
        ${this.onMenu ? html`<button class="btn btn-secondary btn-icon btn-sm" data-look="platter" tabindex="-1" data-focus-skip aria-label="More options for ${episode.title}"
            aria-haspopup="menu" @click=${pointerOnly((event) => this.onMenu(episode, event.currentTarget))}>${icon('more')}</button>` : nothing}
      </span>` : nothing}
    </li>`;
  }

  render() {
    const episodes = this.episodes;
    if (!episodes) {
      const count = Math.max(1, Math.min(this.skeletonCount ?? 6, 30));
      return html`<ol class="episode-rows" aria-busy="true">${Array.from({ length: count }, () => html`<li class="episode episode--skeleton" aria-hidden="true">
        <span class="episode-main"><span class="episode-still skeleton"></span>
          <span class="episode-body"><span class="skeleton skeleton-line"></span><span class="skeleton skeleton-line short"></span>
          <span class="skeleton skeleton-line"></span></span></span></li>`)}</ol>`;
    }
    if (!episodes.length) return html`<p class="episode-empty">No episodes in this season yet.</p>`;
    return html`<ol class="episode-rows" aria-label="Episodes" data-focus-zone="column" data-focus-zone-key="episodes" data-focus-lookahead="2">${repeat(episodes, (episode) => episode.id, (episode) => this.#row(episode))}</ol>`;
  }
}

defineComponent('snacks-episode-list', SnacksEpisodeList);
export { SnacksEpisodeList };
