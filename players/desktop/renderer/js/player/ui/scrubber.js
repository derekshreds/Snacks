// <snacks-scrubber>: the player's timeline. Buffered range, played fill, chapter ticks, hover/drag
// time tooltip with a trickplay thumbnail and the chapter title. Seeks once, on release.
//
//   <snacks-scrubber .duration=${s} .chapters=${[…]} .manifest=${trickplay} .onSeek=${(t) => …}
//       .onDragChange=${(dragging) => …} .onSheetGone=${(url) => …}></snacks-scrubber>
//   scrubber.setTime(t)        fast path (every frame; CSSOM only, no template work)
//   scrubber.setPreview(t)     keyboard/remote scrub preview (null hides it)
//
// The element itself is the focusable slider (role=slider); the player's key handler moves the
// keyboard preview, so no key handling lives here.
//
// The thumbnail's box comes from the manifest's own tile size (trickplay.js trickBox): 1:1 on device pixels when that is
// near the box the layout wants (640 px tiles at DPR 2 → 320 CSS px), else an exact reduction — never an upscale — and
// every tile edge on a whole device pixel, so the neighbouring tile never bleeds in. A sheet that fails to decode (a 404:
// the server replaced the set) is reported once through onSheetGone; the player reads the session's manifest again.

import { Component, defineComponent, html, nothing, repeat, vars } from '../../core/render.js';
import { formatClock } from '../../core/format.js';
import { snapToDevice } from '../../core/motion.js';
import { tileAt, preloadSheet, sheetReady, sheetBytes, focusSheet, trickBox, sheetGroup } from '../trickplay.js';

class Scrubber extends Component {
  static props = ['duration', 'chapters', 'manifest', 'onSeek', 'onDragChange', 'onSheetGone'];

  #time = 0;
  #shownSecond = -1;
  #pointer = null; // { id, dragging }
  #hoverTime = null;
  #keyPreview = null;
  #previewTile = null;
  #box = null; // { key, width, height } the thumbnail box for this manifest, window and density
  #gone = { manifest: null, urls: new Set() }; // sheets of this manifest already reported gone (once each)
  #previewDy = 0; // the vertical nudge that puts the thumbnail on the device grid

  connected() {
    this.setAttribute('role', 'slider');
    this.setAttribute('tabindex', '0');
    this.dataset.look = 'slider'; // the slider look: the track thickens and the knob appears when current
    this.setAttribute('aria-label', 'Seek');
    this.setAttribute('aria-valuemin', '0');
    this.classList.add('scrubber');
    this.listen(this, 'pointerdown', (event) => this.#onPointerDown(event));
    this.listen(this, 'pointermove', (event) => this.#onPointerMove(event));
    this.listen(this, 'pointerup', (event) => this.#onPointerUp(event));
    this.listen(this, 'pointercancel', () => this.#endDrag(false));
    this.listen(this, 'pointerleave', () => {
      if (!this.#pointer) this.#setHover(null);
    });
    this.listen(this, 'lostpointercapture', () => this.#endDrag(false));
  }

  render() {
    const duration = this.duration > 0 ? this.duration : 0;
    const ticks = duration ? (this.chapters ?? []).filter((chapter) => chapter.startSeconds > 1 && chapter.startSeconds < duration - 1) : [];
    return html`
      <div class="scrubber-track">
        <div class="scrubber-buffered"></div>
        <div class="scrubber-hover"></div>
        <div class="scrubber-played"></div>
        ${repeat(ticks, (chapter) => chapter.startSeconds, (chapter) => html`<span class="scrubber-tick" ${vars({ '--at': chapter.startSeconds / duration })}></span>`)}
      </div>
      <div class="scrubber-thumb"></div>
      <div class="scrubber-preview" aria-hidden="true" hidden>
        ${this.manifest ? html`<div class="trick"><img class="trick-sheet" alt="" draggable="false" decoding="async"></div>` : nothing}
        <div class="scrubber-preview-label"><span class="scrubber-preview-chapter"></span><span class="scrubber-preview-time tabular"></span></div>
      </div>`;
  }

  updated() {
    this.setAttribute('aria-valuemax', String(Math.round(this.duration || 0)));
    this.#paint(true);
  }

  /** Playback position (fast path). */
  setTime(t) {
    this.#time = Number.isFinite(t) ? t : 0;
    this.#paint(false);
  }

  /** Buffered ranges of the media element → the range around the playhead. */
  setBuffered(start, end) {
    const duration = this.duration || 0;
    if (!duration) return;
    this.style.setProperty('--buffer-start', String(Math.max(0, start / duration)));
    this.style.setProperty('--buffer-end', String(Math.min(1, end / duration)));
  }

  /** Keyboard/remote preview position, or null. */
  setPreview(t) {
    this.#keyPreview = Number.isFinite(t) ? t : null;
    this.toggleAttribute('data-scrubbing', this.#keyPreview !== null);
    this.#showPreview(this.#keyPreview);
    this.#paint(true);
  }

  get dragging() {
    return Boolean(this.#pointer?.dragging);
  }

  #fraction(t) {
    const duration = this.duration || 0;
    return duration ? Math.min(1, Math.max(0, t / duration)) : 0;
  }

  #timeAt(clientX) {
    const rect = this.getBoundingClientRect();
    const x = Math.min(rect.width, Math.max(0, clientX - rect.left));
    return rect.width ? (x / rect.width) * (this.duration || 0) : 0;
  }

  #paint(force) {
    const shown = this.#keyPreview ?? (this.#pointer?.dragging ? this.#hoverTime : null) ?? this.#time;
    this.style.setProperty('--played', String(this.#fraction(shown)));
    const second = Math.floor(shown);
    if (force || second !== this.#shownSecond) {
      this.#shownSecond = second;
      this.setAttribute('aria-valuenow', String(second));
      this.setAttribute('aria-valuetext', `${formatClock(shown)} of ${formatClock(this.duration || 0)}`);
    }
  }

  // ---- Pointer -------------------------------------------------------------------------------

  #onPointerDown(event) {
    if (event.button !== 0 || !this.duration) return;
    event.preventDefault();
    this.setPointerCapture(event.pointerId);
    this.#pointer = { id: event.pointerId, dragging: true };
    this.toggleAttribute('data-dragging', true);
    this.onDragChange?.(true);
    this.#setHover(this.#timeAt(event.clientX));
    this.#paint(true);
  }

  #onPointerMove(event) {
    if (!this.duration) return;
    this.#setHover(this.#timeAt(event.clientX));
    if (this.#pointer?.dragging) this.#paint(true);
  }

  #onPointerUp(event) {
    if (!this.#pointer?.dragging) return;
    const t = this.#timeAt(event.clientX);
    this.#endDrag(true, t);
  }

  #endDrag(commit, t = this.#hoverTime) {
    if (!this.#pointer) return;
    const { id } = this.#pointer;
    this.#pointer = null;
    this.removeAttribute('data-dragging');
    if (this.hasPointerCapture?.(id)) this.releasePointerCapture(id);
    if (commit && Number.isFinite(t)) {
      this.#time = t;
      this.onSeek?.(t);
    }
    this.onDragChange?.(false);
    if (!this.matches(':hover')) this.#setHover(null);
    this.#paint(true);
  }

  #setHover(t) {
    this.#hoverTime = t;
    this.style.setProperty('--hover', String(t === null ? 0 : this.#fraction(t)));
    this.toggleAttribute('data-hovering', t !== null);
    if (this.#keyPreview === null) this.#showPreview(t);
  }

  // ---- Tooltip + trickplay -----------------------------------------------------------------

  #showPreview(t) {
    const preview = this.querySelector('.scrubber-preview');
    if (!preview) return;
    if (t === null || !this.duration) {
      preview.hidden = true;
      return;
    }
    preview.hidden = false;
    preview.querySelector('.scrubber-preview-time').textContent = formatClock(t);
    const chapter = (this.chapters ?? []).find((entry) => t >= entry.startSeconds && t < entry.endSeconds);
    const chapterElement = preview.querySelector('.scrubber-preview-chapter');
    chapterElement.textContent = chapter?.title ?? '';
    chapterElement.hidden = !chapter?.title;
    this.#showTile(preview, t);

    // Keep the tooltip inside the track, centred on t, with the thumbnail's top-left on the device pixel grid: a tile
    // between device pixels is resampled (soft at any density). One layout read per move, as before.
    const dpr = globalThis.devicePixelRatio || 1;
    const track = this.getBoundingClientRect();
    const box = preview.getBoundingClientRect();
    const frame = preview.querySelector('.trick:not([hidden])');
    const inner = frame ? frame.getBoundingClientRect() : box;
    const offsetX = inner.left - box.left;
    const offsetY = inner.top - box.top;
    const half = box.width / 2;
    const left = Math.min(track.width - half, Math.max(half, this.#fraction(t) * track.width)) - half;
    const x = snapToDevice(track.left + left + offsetX, dpr) - track.left - offsetX;
    const top = box.top - this.#previewDy + offsetY;
    this.#previewDy = snapToDevice(top, dpr) - top;
    preview.style.setProperty('--preview-x', `${x.toFixed(3)}px`);
    preview.style.setProperty('--preview-y', `${this.#previewDy.toFixed(3)}px`);
  }

  /** A sheet failed to decode: told to the player once per sheet and manifest (it re-reads the manifest). */
  #sheetGone(manifest, url) {
    if (this.#gone.manifest !== manifest) this.#gone = { manifest, urls: new Set() };
    if (this.#gone.urls.has(url)) return;
    this.#gone.urls.add(url);
    this.onSheetGone?.(url);
  }

  /** The thumbnail box in CSS px: about the layout's clamp(11rem, 16vw, 20rem), on the tile's own pixel grid. */
  #boxFor(tile) {
    const dpr = globalThis.devicePixelRatio || 1;
    const key = `${tile.tileWidth}x${tile.tileHeight}@${dpr}/${innerWidth}`;
    if (this.#box?.key !== key) {
      const rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
      const target = Math.min(Math.max(11 * rem, 0.16 * innerWidth), 20 * rem);
      this.#box = { key, ...trickBox({ tileWidth: tile.tileWidth, tileHeight: tile.tileHeight, dpr, target }) };
    }
    return this.#box;
  }

  #showTile(preview, t) {
    const frame = preview.querySelector('.trick');
    if (!frame) return;
    const tile = tileAt(this.manifest, t);
    if (!tile) {
      frame.hidden = true;
      return;
    }
    frame.hidden = false;
    const box = this.#boxFor(tile);
    frame.style.setProperty('--trick-w', `${box.width}px`);
    frame.style.setProperty('--trick-h', `${box.height}px`);
    const image = frame.querySelector('.trick-sheet');
    const apply = () => {
      if (image.getAttribute('src') !== tile.url) image.setAttribute('src', tile.url);
      image.style.setProperty('--sheet-w', `${tile.columns * box.width}px`);
      image.style.setProperty('--sheet-h', `${tile.rows * box.height}px`);
      image.style.setProperty('--sheet-x', `${-tile.column * box.width}px`);
      image.style.setProperty('--sheet-y', `${-tile.row * box.height}px`);
      frame.toggleAttribute('data-ready', true);
    };
    this.#previewTile = tile;
    const group = sheetGroup(this.manifest);
    focusSheet(tile.sheet, group);
    if (sheetReady(tile.url)) {
      apply();
    } else {
      frame.removeAttribute('data-ready');
      const manifest = this.manifest;
      preloadSheet(tile.url, { sheet: tile.sheet, bytes: sheetBytes(manifest), group }).then((ok) => {
        if (ok && this.#previewTile === tile) apply();
        else if (!ok) this.#sheetGone(manifest, tile.url);
      });
    }
  }
}

defineComponent('snacks-scrubber', Scrubber);
