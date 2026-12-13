// <snacks-track-list>: album track lists and artist top tracks.
//
//   html`<snacks-track-list .tracks=${album.tracks} .variant=${'album'} .albumArtist=${artistName}
//          .context=${{ type: 'album', id, title }} .zoneKey=${'tracks'}></snacks-track-list>`
//   variant 'album'  number column, disc headers when the album has more than one disc, per-track
//                    artist only when it differs from the album artist (compilations, features)
//   variant 'top'    cover thumbnails, album column, numbered 1…n
//   .limit           show only the first n rows (the view toggles it)
//   .zoneKey         the focus zone's key ('tracks' on an album, 'top-tracks' on an artist)
//
// Rows are buttons in one focus column (Enter plays from that track; on the current track it
// toggles play/pause). Entering the column lands on the playing track when it is in the list. The
// row actions are pointer-only; keyboard and remote open the same menu with the context-menu key or
// a long press of OK. Only engine track/status changes re-render (the equalizer marks the current
// track), never time updates.
//
// Focus look (the list-row look): one soft row fill slides between rows (core/platter.js, transform
// only, equal row heights), the row's number gives way to a play glyph and its text brightens. The
// fill also stays on a row while the pointer is on that row's "more" button (the row is a
// data-current-host), so it never blinks off between the row and its button.

import { Component, defineComponent, html, nothing, repeat } from '../core/render.js';
import { formatClock, joinMeta } from '../core/format.js';
import { pickArtwork } from '../core/images.js';
import { currentElement } from '../core/focus.js';
import { platterFor } from '../core/platter.js';
import { music, playTracks, queueItem } from '../music/player.js';
import { openTrackMenu } from '../music/menus.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';
import { equalizer } from './album-card.js';
import { discGroups } from '../music/layout.js';

export { discGroups };

class SnacksTrackList extends Component {
  static props = ['tracks', 'variant', 'albumArtist', 'context', 'limit', 'focusPrefix', 'zoneKey'];

  #currentId = null;
  #state = null;
  #highlight = null;

  connected() {
    this.classList.add('track-list');
    this.#sync();
    this.subscribe(music, (reasons) => {
      if (!reasons.has('track') && !reasons.has('status') && !reasons.has('queue')) return;
      const previous = this.#currentId;
      if (!this.#sync()) return;
      // Only lists showing the old or the new current track need to change.
      if (this.tracks?.some((track) => track.id === previous || track.id === this.#currentId)) this.requestUpdate();
    });
    // The sliding row fill: rows are its items; while the pointer is on a row's "more" button the fill
    // rests on that row (the button is current, so the platter shows its "selected" place).
    this.#highlight = platterFor(() => this.querySelector('.track-list-body'), (body) => ({
      orientation: 'vertical',
      className: 'platter--row',
      items: () => [...body.querySelectorAll('.track-main')],
      selected: () => {
        const element = currentElement();
        return element && body.contains(element) ? element.closest('.track-row')?.querySelector('.track-main') ?? null : null;
      },
    }));
    this.onCleanup(() => this.#highlight.destroy());
  }

  /** Reads the current track + play state; true when either changed. */
  #sync() {
    const id = music.visible && music.status !== 'idle' ? music.track?.id ?? null : null;
    const state = music.isPlaying() ? 'playing' : 'paused';
    const changed = id !== this.#currentId || state !== this.#state;
    this.#currentId = id;
    this.#state = state;
    return changed;
  }

  updated() {
    this.classList.toggle('track-list--top', this.variant === 'top');
    this.#highlight?.();
  }

  #play(index) {
    const track = this.tracks[index];
    if (track.id === this.#currentId) {
      music.toggle();
      return;
    }
    playTracks(this.tracks, { startIndex: index, context: this.context ?? null });
  }

  #menu(track, index, anchor) {
    openTrackMenu(track, anchor, { onPlay: () => this.#play(index) });
  }

  #row(track, index, number) {
    const variant = this.variant ?? 'album';
    const current = track.id === this.#currentId;
    const artist = track.artistName && track.artistName !== this.albumArtist ? track.artistName : null;
    const duration = formatClock(track.durationSeconds);
    const label = joinMeta([current ? (this.#state === 'playing' ? 'Now playing' : 'Paused') : null, track.title, artist ?? (variant === 'top' ? track.parent?.title : null), duration], ', ');
    const onMenu = (event) => {
      event.preventDefault();
      this.#menu(track, index, event.currentTarget.querySelector('.track-main') ?? event.currentTarget);
    };
    return html`<div class="track-row" role="listitem" data-context data-current-host ?data-playing=${current} ?data-unavailable=${track.available === false}
        @contextmenu=${onMenu} @snacks-context=${onMenu}>
      <button class="track-main" data-look="row" data-focus-key=${`${this.focusPrefix ?? 'track'}-${track.id}`} aria-label=${label}
          ?data-focus-entry=${current} aria-current=${current ? 'true' : nothing} @click=${() => this.#play(index)}>
        <span class="track-num" aria-hidden="true">
          <span class="track-num-text">${number}</span>
          ${icon('play', { className: 'track-num-play' })}
          ${current ? equalizer('track-eq') : nothing}
        </span>
        ${variant === 'top' ? html`<span class="track-cover" aria-hidden="true">${artwork(pickArtwork(track, 'square'), 'coverThumb', { fallbackIcon: 'music' })}</span>` : nothing}
        <span class="track-text">
          <span class="track-title">${track.title || 'Untitled track'}</span>
          ${artist ? html`<span class="track-artist">${artist}</span>` : nothing}
        </span>
        ${variant === 'top' ? html`<span class="track-album">${track.parent?.title ?? ''}</span>` : nothing}
        <span class="track-duration">${duration}</span>
      </button>
      <div class="track-more">
        <button class="btn btn-ghost btn-icon" tabindex="-1" data-focus-skip title="Play next" aria-label="Play next: ${track.title}"
            ?disabled=${track.available === false} @click=${() => queueItem(track, { next: true })}>${icon('next')}</button>
        <button class="btn btn-ghost btn-icon" tabindex="-1" data-focus-skip title="Add to queue" aria-label="Add to queue: ${track.title}"
            ?disabled=${track.available === false} @click=${() => queueItem(track)}>${icon('plus')}</button>
        <button class="btn btn-ghost btn-icon" tabindex="-1" data-focus-skip aria-haspopup="menu" aria-label="More options for ${track.title}"
            @click=${(event) => this.#menu(track, index, event.currentTarget)}>${icon('more')}</button>
      </div>
    </div>`;
  }

  render() {
    const tracks = this.tracks ?? [];
    const limit = Number.isInteger(this.limit) ? this.limit : tracks.length;
    const zoneKey = this.zoneKey ?? 'tracks';
    if ((this.variant ?? 'album') === 'album') {
      const groups = discGroups(tracks.slice(0, limit));
      const multiDisc = groups.length > 1;
      return html`<div class="track-list-body" data-focus-zone="column" data-focus-zone-key=${zoneKey}>
        ${repeat(groups, (group) => group.disc, (group) => html`
          ${multiDisc ? html`<h3 class="track-disc">${icon('music')}<span>Disc ${group.disc}</span></h3>` : nothing}
          <div class="track-rows" role="list" aria-label=${multiDisc ? `Disc ${group.disc}` : 'Tracks'}>
            ${repeat(group.rows, (row) => row.track.id, (row) => this.#row(row.track, row.index, row.track.index ?? row.index + 1))}
          </div>`)}
      </div>`;
    }
    const rows = tracks.slice(0, limit);
    return html`<div class="track-list-body" data-focus-zone="column" data-focus-zone-key=${zoneKey}>
      <div class="track-rows" role="list" aria-label="Top songs">
        ${repeat(rows, (track) => track.id, (track, index) => this.#row(track, index, index + 1))}
      </div>
    </div>`;
  }
}

defineComponent('snacks-track-list', SnacksTrackList);
export { SnacksTrackList };
