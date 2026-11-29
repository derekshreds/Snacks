// <snacks-mini-player>: the music dock on every app screen: an opaque elevated bar (no
// backdrop blur) whose controls take the shared button recipe; the cover is a tile that lifts.
//
// - Mounted once by main.js (music/index.js mountDock). Hidden when the queue is empty and on bare
//   routes (connect, profiles, Now Playing).
// - Reserves layout space: its height feeds --dock-h on <html> (ResizeObserver), which the view
//   outlet's bottom padding, scroll-padding, toasts and focus.js's reveal all honour, so it never
//   covers focused content.
// - One focus row marked [data-focus-chrome]: Down reaches it only after the last content row and always
//   lands on Play/Pause (a control bar: no memory, so it never reopens on Close); Up returns to the content.
// - Time updates patch two text nodes and one custom property; everything else re-renders
//   through lit on track/status/queue/volume changes.

import { Component, defineComponent, html, nothing } from '../core/render.js';
import { formatClock } from '../core/format.js';
import { pickArtwork } from '../core/images.js';
import { currentElement, revealElement } from '../core/focus.js';
import { music, openNowPlaying } from '../music/player.js';
import '../music/slider.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';
import { titleHue } from '../views/home-reasons.js';

const REPEAT_LABEL = { off: 'Repeat off', all: 'Repeat all', one: 'Repeat one' };

function artistLink(track) {
  const artist = track.grandparent;
  const name = track.artistName || artist?.title;
  if (!name) return nothing;
  return artist?.id && artist.title !== 'Various Artists' && name === artist.title
    ? html`<a class="link-quiet mini-link" data-look="link" href=${`#/artist/${artist.id}`} data-focus-skip>${name}</a>`
    : html`<span>${name}</span>`;
}

class SnacksMiniPlayer extends Component {
  #resize = null;
  #timeText = '';

  connected() {
    this.classList.add('mini-player');
    this.subscribe(music, (reasons) => {
      if (reasons.size === 1 && reasons.has('time')) this.#updateTime();
      else this.requestUpdate();
    });
    // Height → --dock-h (0 while hidden or display:none on bare routes). When the dock appears over the item
    // that is current by keyboard or remote (music started from a row near the bottom), that item is revealed.
    const root = document.documentElement;
    this.#resize = new ResizeObserver(() => {
      const height = this.hidden ? 0 : this.getBoundingClientRect().height;
      const appeared = height > 0 && !root.hasAttribute('data-dock');
      root.style.setProperty('--dock-h', `${Math.round(height)}px`);
      root.toggleAttribute('data-dock', height > 0);
      const current = appeared && root.dataset.input !== 'pointer' ? currentElement() : null;
      if (current && !this.contains(current) && current.getBoundingClientRect().bottom > window.innerHeight - height) revealElement(current);
    });
    this.#resize.observe(this);
    this.onCleanup(() => {
      this.#resize.disconnect();
      root.style.setProperty('--dock-h', '0px');
      root.removeAttribute('data-dock');
    });
  }

  /**
   * Time-only change: progress hairline + the time texts, no template diff. The time spans are
   * static in the template (no lit bindings inside), so writing their text never fights lit.
   */
  #updateTime(force = false) {
    const duration = music.duration;
    const position = music.position;
    this.style.setProperty('--progress', duration > 0 ? Math.min(1, position / duration).toFixed(5) : '0');
    const elapsed = formatClock(position);
    const total = formatClock(duration);
    const text = `${elapsed}|${total}`;
    if (!force && text === this.#timeText) return;
    this.#timeText = text;
    const time = this.querySelector('.mini-time');
    if (!time) return;
    time.querySelector('.mini-elapsed').textContent = elapsed;
    time.querySelector('.mini-total').textContent = total;
    time.setAttribute('aria-label', `${elapsed} of ${total}`);
  }

  updated() {
    this.#updateTime(true);
  }

  render() {
    const track = music.track;
    const visible = music.visible && Boolean(track);
    this.hidden = !visible;
    if (!visible) return nothing;
    const status = music.status;
    const playing = music.isPlaying();
    const loading = status === 'loading' || music.buffering;
    const queue = music.queue;
    const album = track.parent;
    const volumeIcon = music.muted || music.volume === 0 ? 'muted' : 'volume';
    return html`<div class="mini-bar" role="region" aria-label="Music player" data-focus-zone="row" data-focus-zone-key="dock" data-focus-memory="off" data-focus-chrome>
      <div class="mini-progress" aria-hidden="true"></div>
      <div class="mini-now">
        <button class="mini-cover" data-look="tile" data-focus-key="dock:cover" aria-label=${`Open Now Playing: ${track.title}`} @click=${() => openNowPlaying()}>
          <span class="mini-cover-art">${artwork(pickArtwork(track, 'square'), 'avatar', { fallback: track.title || '', typeHue: titleHue(track.title), typeGlyph: 'music' })}</span>
          <span class="mini-cover-hint" aria-hidden="true">${icon('chevron-up')}</span>
        </button>
        <div class="mini-meta">
          <button class="mini-title" data-look="link" tabindex="-1" data-focus-skip @click=${() => openNowPlaying()}>${track.title || 'Untitled track'}</button>
          <div class="mini-sub">
            ${status === 'error'
              ? html`<span class="mini-error" role="status">${icon('alert')}${music.error}</span>`
              : html`${artistLink(track)}${album?.id ? html`<span class="mini-dot" aria-hidden="true">·</span><a class="link-quiet mini-link" data-look="link" href=${`#/album/${album.id}`} data-focus-skip>${album.title}</a>` : nothing}`}
          </div>
        </div>
      </div>
      <div class="mini-transport">
        <button class="btn btn-ghost btn-icon mini-btn" data-look="platter" data-focus-key="dock:previous" aria-label="Previous track" @click=${() => music.previous()}>${icon('previous')}</button>
        <button class="btn btn-primary btn-icon mini-play" data-look="platter" data-focus-key="dock:play" data-focus-entry aria-label=${status === 'error' ? 'Try again' : playing ? 'Pause' : 'Play'}
            aria-busy=${loading && playing ? 'true' : 'false'} @click=${() => music.toggle()}>
          ${loading && playing ? html`<span class="spinner" aria-hidden="true"></span>` : nothing}
          ${icon(status === 'error' ? 'refresh' : playing ? 'pause' : 'play')}
        </button>
        <button class="btn btn-ghost btn-icon mini-btn" data-look="platter" data-focus-key="dock:next" aria-label="Next track" ?disabled=${!queue.peekNext({ auto: false })}
            @click=${() => music.next()}>${icon('next')}</button>
      </div>
      <div class="mini-extras">
        <span class="mini-time" role="timer"><span class="mini-elapsed"></span><span class="mini-time-sep" aria-hidden="true">/</span><span class="mini-total"></span></span>
        <button class="btn btn-ghost btn-icon mini-btn mini-optional" data-look="platter" data-focus-key="dock:shuffle" aria-label="Shuffle" aria-pressed=${queue.shuffle ? 'true' : 'false'}
            @click=${() => music.toggleShuffle()}>${icon('shuffle')}<span class="toggle-dot" aria-hidden="true"></span></button>
        <button class="btn btn-ghost btn-icon mini-btn mini-optional" data-look="platter" data-focus-key="dock:repeat" aria-label=${REPEAT_LABEL[queue.repeat]} aria-pressed=${queue.repeat === 'off' ? 'false' : 'true'}
            @click=${() => music.cycleRepeat()}>${icon(queue.repeat === 'one' ? 'repeat-one' : 'repeat')}<span class="toggle-dot" aria-hidden="true"></span></button>
        <div class="mini-volume">
          <button class="btn btn-ghost btn-icon mini-btn" data-look="platter" data-focus-key="dock:mute" aria-label=${music.muted ? 'Unmute' : 'Mute'} aria-pressed=${music.muted ? 'true' : 'false'}
              @click=${() => music.setMuted(!music.muted)}>${icon(volumeIcon)}</button>
          <snacks-slider class="music-slider mini-volume-slider" data-look="slider" data-focus-skip .label=${'Volume'} .max=${1} .step=${0.05}
              .value=${music.muted ? 0 : music.volume} .format=${(value) => `${Math.round(value * 100)}%`}
              .onInput=${(value) => music.setVolume(value)}></snacks-slider>
        </div>
        <button class="btn btn-ghost btn-icon mini-btn" data-look="platter" data-focus-key="dock:queue" aria-label="Queue" @click=${() => openNowPlaying({ queue: true })}>${icon('queue')}</button>
        <button class="btn btn-ghost btn-icon mini-btn mini-close" data-look="platter" data-focus-key="dock:close" aria-label="Close player" @click=${() => music.close()}>${icon('close')}</button>
      </div>
    </div>`;
  }
}

defineComponent('snacks-mini-player', SnacksMiniPlayer);
export { SnacksMiniPlayer };
