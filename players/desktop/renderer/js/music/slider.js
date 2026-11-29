// <snacks-slider>: accessible slider for the music scrubber and volume (role=slider, pointer drag
// with capture, keyboard steps, hover preview). Light DOM, no style attributes (CSS custom
// properties via CSSOM only).
//
//   html`<snacks-slider class="np-scrubber" .label=${'Seek'} .max=${duration} .value=${position}
//          .step=${5} .format=${formatClock} .onInput=${(v) => …} .onChange=${(v) => …}></snacks-slider>`
//
// Keys (handled on the element; preventDefault so keys.js skips them): ←/→ step, PageUp/PageDown
// ×6, Home/End. ↑/↓ adjust on desktop but are left to spatial navigation in TV mode, so the remote
// can always leave a slider; `.spatialVertical = true` leaves them to spatial navigation everywhere
// (a slider inside a stack of control rows, like Now Playing, where ↑/↓ must move between the rows).

import { Component, defineComponent, html, nothing } from '../core/render.js';

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));

class SnacksSlider extends Component {
  static props = ['value', 'max', 'step', 'label', 'format', 'disabled', 'onInput', 'onChange', 'hoverPreview', 'spatialVertical'];

  #dragValue = null;
  #hoverFraction = null;
  #pointerId = null;

  connected() {
    this.setAttribute('role', 'slider');
    if (!this.hasAttribute('tabindex')) this.tabIndex = 0;
    this.listen(this, 'pointerdown', (event) => this.#onPointerDown(event));
    this.listen(this, 'pointermove', (event) => this.#onPointerMove(event));
    this.listen(this, 'pointerup', (event) => this.#onPointerUp(event));
    this.listen(this, 'pointercancel', () => this.#endDrag(false));
    this.listen(this, 'lostpointercapture', () => this.#endDrag(true));
    this.listen(this, 'pointerleave', () => {
      this.#hoverFraction = null;
      this.removeAttribute('data-hover');
    });
    this.listen(this, 'keydown', (event) => this.#onKey(event));
  }

  get #max() {
    return Number.isFinite(this.max) && this.max > 0 ? this.max : 0;
  }

  /** The value shown: the drag position while dragging, else the bound value. */
  get displayValue() {
    return this.#dragValue ?? clamp(Number(this.value) || 0, 0, this.#max);
  }

  get dragging() {
    return this.#dragValue !== null;
  }

  #fractionAt(clientX) {
    const rect = this.querySelector('.slider-track')?.getBoundingClientRect() ?? this.getBoundingClientRect();
    return rect.width > 0 ? clamp((clientX - rect.left) / rect.width, 0, 1) : 0;
  }

  #onPointerDown(event) {
    if (this.disabled || !this.#max || event.button > 0) return;
    event.preventDefault();
    this.focus({ preventScroll: true });
    this.#pointerId = event.pointerId;
    try {
      this.setPointerCapture(event.pointerId);
    } catch {
      /* synthetic events can't capture */
    }
    this.toggleAttribute('data-dragging', true);
    this.#dragValue = this.#fractionAt(event.clientX) * this.#max;
    this.onInput?.(this.#dragValue);
    this.requestUpdate();
  }

  #onPointerMove(event) {
    const fraction = this.#fractionAt(event.clientX);
    if (this.#dragValue !== null && event.pointerId === this.#pointerId) {
      this.#dragValue = fraction * this.#max;
      this.onInput?.(this.#dragValue);
      this.requestUpdate();
      return;
    }
    if (this.hoverPreview && event.pointerType === 'mouse' && this.#max) {
      this.#hoverFraction = fraction;
      this.toggleAttribute('data-hover', true);
      this.requestUpdate();
    }
  }

  #onPointerUp(event) {
    if (event.pointerId !== this.#pointerId) return;
    this.#dragValue = this.#fractionAt(event.clientX) * this.#max;
    this.#endDrag(true);
  }

  #endDrag(commit) {
    if (this.#dragValue === null) return;
    const value = this.#dragValue;
    this.#dragValue = null;
    this.#pointerId = null;
    this.removeAttribute('data-dragging');
    if (commit) this.onChange?.(value);
    this.requestUpdate();
  }

  #onKey(event) {
    if (this.disabled || !this.#max || event.altKey || event.metaKey || event.ctrlKey) return;
    const spatial = document.documentElement.hasAttribute('data-tv') || Boolean(this.spatialVertical); // ↑/↓ leave the slider
    const step = Number(this.step) > 0 ? Number(this.step) : this.#max / 20;
    const current = clamp(Number(this.value) || 0, 0, this.#max);
    let next = null;
    switch (event.key) {
      case 'ArrowLeft': next = current - step; break;
      case 'ArrowRight': next = current + step; break;
      case 'ArrowDown': if (!spatial) next = current - step; break;
      case 'ArrowUp': if (!spatial) next = current + step; break;
      case 'PageDown': next = current - step * 6; break;
      case 'PageUp': next = current + step * 6; break;
      case 'Home': next = 0; break;
      case 'End': next = this.#max; break;
      default: break;
    }
    if (next === null) return;
    event.preventDefault();
    const value = clamp(next, 0, this.#max);
    this.onInput?.(value);
    this.onChange?.(value);
  }

  updated() {
    const max = this.#max;
    const value = this.displayValue;
    const fraction = max ? value / max : 0;
    this.style.setProperty('--value', fraction.toFixed(5));
    if (this.#hoverFraction !== null) this.style.setProperty('--hover', this.#hoverFraction.toFixed(5));
    this.setAttribute('aria-label', this.label ?? 'Slider');
    this.setAttribute('aria-valuemin', '0');
    this.setAttribute('aria-valuemax', String(Math.round(max)));
    this.setAttribute('aria-valuenow', String(Math.round(value)));
    const text = this.format ? this.format(value, max) : null;
    if (text) this.setAttribute('aria-valuetext', text);
    else this.removeAttribute('aria-valuetext');
    this.toggleAttribute('aria-disabled', Boolean(this.disabled));
  }

  render() {
    const hover = this.hoverPreview && this.#hoverFraction !== null && this.format
      ? html`<span class="slider-tooltip" aria-hidden="true">${this.format(this.#hoverFraction * this.#max, this.#max)}</span>`
      : nothing;
    return html`<span class="slider-track" aria-hidden="true">
      <span class="slider-fill"></span>
      <span class="slider-thumb"></span>
    </span>${hover}`;
  }
}

defineComponent('snacks-slider', SnacksSlider);
export { SnacksSlider };
