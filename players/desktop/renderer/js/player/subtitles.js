// Subtitle overlay: our own renderer for WebVTT cues (no native <track>), so size, background and
// position follow the user's settings and the cues lift above the controls when they are visible.
//
//   const overlay = new SubtitleOverlay(element);
//   await overlay.load(track.url, { signal });   // fetch + parse (server-relative /api/media/v1 URL)
//   overlay.update(video.currentTime);           // every frame; re-renders only when the cue set changes
//   overlay.setAppearance({ size, background }); // shell prefs (subtitleSize / subtitleBackground)
//   overlay.clear();

import { html, render, nothing, repeat } from '../core/render.js';
import { apiUrl } from '../core/api.js';
import { parseVtt, createCueIndex, cueSetKey } from './vtt.js';

const SIZES = new Set(['small', 'medium', 'large', 'xlarge']);
const BACKGROUNDS = new Set(['none', 'shadow', 'box']);
const SAFE_CLASS = /^[A-Za-z0-9_-]{1,32}$/;

/** AST node → template (text only ever lands in text nodes; no markup injection possible). */
function node(entry) {
  switch (entry.type) {
    case 'text':
      return entry.value;
    case 'br':
      return html`<br>`;
    case 'i':
      return html`<i>${entry.children.map(node)}</i>`;
    case 'b':
      return html`<b>${entry.children.map(node)}</b>`;
    case 'u':
      return html`<u>${entry.children.map(node)}</u>`;
    case 'ruby':
      return html`<ruby>${entry.children.map(node)}</ruby>`;
    case 'rt':
      return html`<rt>${entry.children.map(node)}</rt>`;
    case 'lang':
      return html`<span lang=${entry.annotation ?? nothing}>${entry.children.map(node)}</span>`;
    case 'c':
    case 'v': {
      const classes = (entry.classes ?? []).filter((name) => SAFE_CLASS.test(name)).map((name) => `cue-${name}`).join(' ');
      return html`<span class=${classes || nothing}>${entry.children.map(node)}</span>`;
    }
    default:
      return entry.children ? entry.children.map(node) : nothing;
  }
}

function cueTemplate(cue) {
  const { align, position, size } = cue.settings;
  // Horizontal placement from position/size only when the cue asks for it (signs, speaker sides).
  const offset = position !== null && position !== undefined && Math.abs(position - 50) > 5;
  return html`<div class="sub-cue" data-align=${align} ?data-offset=${offset}>
    <span class="sub-text">${cue.nodes.map(node)}</span>
  </div>`;
}

export class SubtitleOverlay {
  #element;
  #index = null;
  #key = '';
  #url = null;
  #controller = null;

  constructor(element) {
    this.#element = element;
    element.classList.add('player-subs');
    element.setAttribute('aria-live', 'off');
    this.#draw([]);
  }

  get url() {
    return this.#url;
  }

  get cueCount() {
    return this.#index?.size ?? 0;
  }

  /**
   * Fetches and parses a VTT track. Rejects on network/HTTP errors with { status, retryAfterSeconds }
   * (503 = still converting, 404 = this track can't be converted; the caller decides) and forgets the
   * URL so the same track can be tried again.
   */
  async load(url, { signal } = {}) {
    this.clear();
    this.#url = url;
    const controller = new AbortController();
    this.#controller = controller;
    const abort = () => controller.abort();
    signal?.addEventListener('abort', abort, { once: true });
    try {
      // Not api.get(): that negotiates JSON. The URL is validated as an API path by apiUrl().
      const response = await fetch(apiUrl(url), { signal: controller.signal, credentials: 'same-origin', cache: 'no-store', headers: { Accept: 'text/vtt' } });
      if (!response.ok) {
        const retry = Number(response.headers.get('Retry-After'));
        throw Object.assign(new Error(`Subtitles failed to load (${response.status}).`), { status: response.status, retryAfterSeconds: Number.isFinite(retry) ? retry : null });
      }
      const text = await response.text();
      if (this.#controller !== controller) return;
      this.#index = createCueIndex(parseVtt(text));
      this.#key = '';
    } catch (error) {
      if (this.#controller === controller) this.#url = null;
      throw error;
    } finally {
      signal?.removeEventListener('abort', abort);
    }
  }

  clear() {
    this.#controller?.abort();
    this.#controller = null;
    this.#url = null;
    this.#index = null;
    if (this.#key !== '') {
      this.#key = '';
      this.#draw([]);
    }
  }

  /** Shows the cues active at t. Cheap when nothing changed (called every frame). */
  update(t) {
    const active = this.#index ? this.#index.at(t) : [];
    const key = cueSetKey(active);
    if (key === this.#key) return;
    this.#key = key;
    this.#draw(active);
  }

  setAppearance({ size, background } = {}) {
    this.#element.dataset.size = SIZES.has(size) ? size : 'medium';
    this.#element.dataset.background = BACKGROUNDS.has(background) ? background : 'shadow';
  }

  #draw(active) {
    const top = active.filter((cue) => cue.settings.snap === 'top');
    const middle = active.filter((cue) => cue.settings.snap === 'middle');
    const bottom = active.filter((cue) => cue.settings.snap === 'bottom');
    render(html`
      <div class="sub-region sub-region--top">${repeat(top, (cue) => cue.order, cueTemplate)}</div>
      <div class="sub-region sub-region--middle">${repeat(middle, (cue) => cue.order, cueTemplate)}</div>
      <div class="sub-region sub-region--bottom">${repeat(bottom, (cue) => cue.order, cueTemplate)}</div>`, this.#element);
  }
}
