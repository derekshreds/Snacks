// <snacks-now-playing>: full-screen music player.
//
//   html`<snacks-now-playing .queueOpen=${bool} .onClose=${fn} .onToggleQueue=${fn}></snacks-now-playing>`
//
// The cover at its exact width (views/music-model.js) over a blurred, ambient-tinted copy of the artwork;
// title, artist and album links; scrubber with elapsed/remaining; shuffle · previous · play · next · repeat
// (the player's icon language: glyphs white over the scrim, the white platter when current, a 4 px accent dot
// under a toggle that is on); volume; and the queue panel. Time updates patch the scrubber and two labels only.
//
// Focus: rows top to bottom `np-header` → `np-byline` → `np-scrubber` → `np-transport` (entry Play,
// memory off) → `np-volume`; with the queue open, Right from any of them enters `np-queue` (at the panel's own
// roving row: the queue remembers its row itself) and Left from the queue returns to Play. Up/Down leave the
// scrubber (it seeks with Left/Right).

import { Component, defineComponent, html, keyed, nothing, vars } from '../core/render.js';
import { formatClock } from '../core/format.js';
import { ambientVars, pickArtwork } from '../core/images.js';
import { music } from '../music/player.js';
import '../music/slider.js';
import { nowPlayingCoverWidth } from '../views/music-model.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';
import { emptyState } from './empty-state.js';
import { coverImage } from './album-card.js';
import './queue-panel.js';

const REPEAT_LABEL = { off: 'Repeat off', all: 'Repeat all', one: 'Repeat one' };

function contextLink(context) {
  if (!context?.id || !context.title) return nothing;
  const href = context.type === 'artist' ? `#/artist/${context.id}` : context.type === 'album' ? `#/album/${context.id}` : null;
  return html`<span class="np-context-label">Playing from</span>${href
    ? html`<a class="link-quiet np-context-link" data-look="link" data-focus-key="np:context" href=${href}>${context.title}</a>`
    : html`<span class="np-context-link">${context.title}</span>`}`;
}

class SnacksNowPlaying extends Component {
  static props = ['queueOpen', 'onClose', 'onToggleQueue'];

  #scrubbing = null; // value while dragging the scrubber
  #resizeFrame = 0;

  connected() {
    this.classList.add('now-playing');
    this.subscribe(music, (reasons) => {
      if (reasons.size === 1 && reasons.has('time')) this.#updateTime();
      else this.requestUpdate();
    });
    // The cover asks for the width its box has now: re-render after a resize (rAF-coalesced).
    this.listen(window, 'resize', () => {
      if (this.#resizeFrame) return;
      this.#resizeFrame = requestAnimationFrame(() => {
        this.#resizeFrame = 0;
        this.requestUpdate();
      });
    }, { passive: true });
    this.onCleanup(() => cancelAnimationFrame(this.#resizeFrame));
  }

  /** Time-only change: scrubber value + labels. */
  #updateTime() {
    const scrubber = this.querySelector('.np-scrubber');
    if (scrubber) {
      scrubber.max = music.duration;
      scrubber.value = music.position;
    }
    this.#labels(this.#scrubbing ?? music.position);
  }

  #labels(position) {
    const duration = music.duration;
    const elapsed = this.querySelector('.np-elapsed');
    const remaining = this.querySelector('.np-remaining');
    if (elapsed) elapsed.textContent = formatClock(position);
    if (remaining) remaining.textContent = duration > 0 ? `-${formatClock(Math.max(0, duration - position))}` : '';
  }

  updated() {
    this.#labels(this.#scrubbing ?? music.position);
  }

  render() {
    const track = music.track;
    if (!music.visible || !track) {
      return html`<div class="np np--empty">
        <header class="np-header" data-focus-zone="row" data-focus-zone-key="np-header">
          <button class="btn btn-secondary btn-icon np-close" data-look="platter" data-focus-key="np:close" aria-label="Close Now Playing"
              @click=${() => this.onClose?.()}>${icon('chevron-down')}</button>
        </header>
        <div class="np-empty">${emptyState({
          icon: 'music',
          title: 'Nothing is playing',
          body: 'Pick an album or an artist and press play. Your queue shows up here.',
          actions: html`<a class="btn btn-primary" data-look="platter" href="#/music" data-autofocus>${icon('music')}<span>Browse music</span></a>`,
        })}</div>
      </div>`;
    }

    const queue = music.queue;
    const status = music.status;
    const playing = music.isPlaying();
    const loading = playing && (status === 'loading' || music.buffering);
    const album = track.parent;
    const artist = track.grandparent;
    const artistName = track.artistName || artist?.title || '';
    const cover = pickArtwork(track, 'cover');
    const colors = track.artwork?.colors ?? album?.artwork?.colors ?? null;
    const volumeIcon = music.muted || music.volume === 0 ? 'muted' : 'volume';
    const artistHref = artist?.id && artist.title !== 'Various Artists' && artistName === artist.title ? `#/artist/${artist.id}` : null;
    const hasByline = Boolean(artistHref || album?.id);
    const right = this.queueOpen ? 'np-queue' : nothing;
    const coverWidth = nowPlayingCoverWidth({ viewportWidth: window.innerWidth, viewportHeight: window.innerHeight, queueOpen: Boolean(this.queueOpen) });

    return html`<div class="np" ?data-queue-open=${this.queueOpen} ${vars(ambientVars(colors))}>
      <div class="np-backdrop" aria-hidden="true">
        ${keyed(cover ?? 'none', html`${artwork(cover, 'tiny', { eager: true })}`)}
      </div>
      <header class="np-header" data-focus-zone="row" data-focus-zone-key="np-header" data-focus-down=${hasByline ? 'np-byline' : 'np-scrubber'}>
        <button class="btn btn-secondary btn-icon np-close" data-look="platter" data-focus-key="np:close" aria-label="Close Now Playing"
            @click=${() => this.onClose?.()}>${icon('chevron-down')}</button>
        <div class="np-context">${contextLink(queue.context)}</div>
        <button class="btn btn-secondary np-queue-toggle" data-look="platter" data-focus-key="np:queue-toggle" aria-pressed=${this.queueOpen ? 'true' : 'false'}
            @click=${() => this.onToggleQueue?.()}>${icon('queue')}<span>Queue</span></button>
      </header>
      <div class="np-body">
        <div class="np-main" ?data-focus-open-ends=${this.queueOpen}>
          <div class="np-cover">
            ${keyed(cover ?? `none-${track.id}`, html`<div class="np-cover-art">${coverImage({ ...track, title: album?.title ?? track.title }, {
              cssWidth: coverWidth, alt: album?.title ? `${album.title} cover` : '', className: 'np-cover-img',
            })}</div>`)}
          </div>
          <div class="np-info">
            <div class="np-status" aria-live="polite">${status === 'error' ? html`${icon('alert')}${music.error}` : loading ? 'Loading…' : playing ? 'Now playing' : 'Paused'}</div>
            <h1 class="np-title">${track.title || 'Untitled track'}</h1>
            <div class="np-byline" data-focus-zone="row" data-focus-zone-key="np-byline" data-focus-right=${right}>
              ${artistHref ? html`<a class="link-quiet np-link" data-look="link" data-focus-key="np:artist" href=${artistHref}>${artistName}</a>` : html`<span>${artistName}</span>`}
              ${album?.id ? html`<span class="np-dot" aria-hidden="true">·</span><a class="link-quiet np-link np-link-album" data-look="link" data-focus-key="np:album" href=${`#/album/${album.id}`}>${album.title}</a>` : nothing}
            </div>
            <div class="np-scrub" data-focus-zone="row" data-focus-zone-key="np-scrubber">
              <snacks-slider class="music-slider np-scrubber" data-look="slider" data-focus-key="np:seek" .label=${'Seek'} .max=${music.duration} .value=${music.position} .step=${5}
                  .spatialVertical=${true} .hoverPreview=${true} .format=${(value, max) => `${formatClock(value)} of ${formatClock(max)}`}
                  .onInput=${(value) => { this.#scrubbing = value; this.#labels(value); }}
                  .onChange=${(value) => { this.#scrubbing = null; music.seekTo(value); }}></snacks-slider>
              <div class="np-times" aria-hidden="true"><span class="np-elapsed"></span><span class="np-remaining"></span></div>
            </div>
            <div class="np-transport" data-focus-zone="row" data-focus-zone-key="np-transport" data-focus-memory="off" data-focus-right=${right}>
              <button class="btn btn-ghost btn-icon np-btn" data-look="platter" data-focus-key="np:shuffle" aria-label="Shuffle" aria-pressed=${queue.shuffle ? 'true' : 'false'}
                  @click=${() => music.toggleShuffle()}>${icon('shuffle')}<span class="toggle-dot" aria-hidden="true"></span></button>
              <button class="btn btn-ghost btn-icon np-btn np-skip" data-look="platter" data-focus-key="np:previous" aria-label="Previous track" @click=${() => music.previous()}>${icon('previous')}</button>
              <button class="btn btn-primary btn-icon np-play" data-look="platter" data-focus-key="np:play" data-autofocus data-focus-entry
                  aria-label=${status === 'error' ? 'Try again' : playing ? 'Pause' : 'Play'} aria-busy=${loading ? 'true' : 'false'} @click=${() => music.toggle()}>
                ${loading ? html`<span class="spinner" aria-hidden="true"></span>` : nothing}
                ${icon(status === 'error' ? 'refresh' : playing ? 'pause' : 'play')}
              </button>
              <button class="btn btn-ghost btn-icon np-btn np-skip" data-look="platter" data-focus-key="np:next" aria-label="Next track" ?disabled=${!queue.peekNext({ auto: false })}
                  @click=${() => music.next()}>${icon('next')}</button>
              <button class="btn btn-ghost btn-icon np-btn" data-look="platter" data-focus-key="np:repeat" aria-label=${REPEAT_LABEL[queue.repeat]} aria-pressed=${queue.repeat === 'off' ? 'false' : 'true'}
                  @click=${() => music.cycleRepeat()}>${icon(queue.repeat === 'one' ? 'repeat-one' : 'repeat')}<span class="toggle-dot" aria-hidden="true"></span></button>
            </div>
            <div class="np-volume" data-focus-zone="row" data-focus-zone-key="np-volume" data-focus-right=${right}>
              <button class="btn btn-ghost btn-icon np-btn" data-look="platter" data-focus-key="np:mute" aria-label=${music.muted ? 'Unmute' : 'Mute'} aria-pressed=${music.muted ? 'true' : 'false'}
                  @click=${() => music.setMuted(!music.muted)}>${icon(volumeIcon)}</button>
              <snacks-slider class="music-slider np-volume-slider" data-look="slider" data-focus-key="np:volume" .label=${'Volume'} .max=${1} .step=${0.05}
                  .spatialVertical=${true} .value=${music.muted ? 0 : music.volume} .format=${(value) => `${Math.round(value * 100)}%`}
                  .onInput=${(value) => music.setVolume(value)}></snacks-slider>
            </div>
          </div>
        </div>
        ${this.queueOpen ? html`<aside class="np-queue" aria-label="Queue" data-focus-zone="column" data-focus-zone-key="np-queue" data-focus-memory="off" data-focus-left="np-transport">
          <snacks-queue-panel></snacks-queue-panel></aside>` : nothing}
      </div>
    </div>`;
  }
}

defineComponent('snacks-now-playing', SnacksNowPlaying);
export { SnacksNowPlaying };
