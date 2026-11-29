// <img> for server artwork: srcset/sizes per slot, lazy + async decode, fade-in on first load (art
// already shown this session appears at once), and a designed fallback (title on an ambient gradient) when artwork is missing or fails.
//
//   artwork(path, 'poster', { alt: item.title, fallback: item.title })
//   artwork(pickArtwork(item, 'landscape'), 'landscape', { eager: true })

import { html, nothing, ifDefined, vars } from '../core/render.js';
import { artSources } from '../core/images.js';
import { icon } from './icons.js';
import { isTv } from '../core/ui-prefs.js';

// Artwork already shown in this session is in the renderer's memory cache: a re-mounted view (Back
// to Home, a tab switch) renders it visible at once (data-shown) instead of replaying the fade-in on
// every card (without it, each return to Home blinked ~120 posters from blank). Keyed by the src attribute
// (artwork + slot); bounded by refusing new keys past the cap. The template binds data-shown and only
// onLoad sets data-loaded: when an element is reused for another src (the Now Playing cover on an
// album change), lit may drop data-shown, but data-loaded stays, so the old picture never dips to
// blank before the new one arrives.
const shown = new Set();
const SHOWN_MAX = 5000;

function onLoad(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-loaded', true);
  const src = image.getAttribute('src');
  if (src && shown.size < SHOWN_MAX) shown.add(src);
}

function onError(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-failed', true);
  image.parentElement?.querySelector('.art-fallback')?.removeAttribute('hidden');
}

// The root size steps with the window and TV mode; read once per frame, not per card (a 3,200-cell grid).
let rootCache = 0;
function rootPx() {
  if (!rootCache) {
    rootCache = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
    requestAnimationFrame(() => { rootCache = 0; });
  }
  return rootCache;
}

/**
 * artwork(path, slot, options)
 *   alt        accessible text ('' = decorative, the default — cards label their links instead)
 *   fallback   text shown when there is no artwork (null → no fallback element)
 *   fallbackIcon  icon name for the fallback instead of text
 *   eager      load immediately (hero, above-the-fold detail art)
 *   className  extra classes on the <img>
 *   fit        'cover' | 'contain'
 *   typeHue    with `fallback` text: a typographic tile — the title in display type on a two-stop
 *              gradient of this hue (views/home-reasons.js titleHue), with `typeGlyph` (film / tv / music) at its foot
 */
export function artwork(path, slot = 'poster', { alt = '', fallback = null, fallbackIcon = null, eager = false, className = '', fit = 'cover', typeHue = null, typeGlyph = null, initials = false } = {}) {
  const sources = artSources(path, slot, { tv: isTv(), rem: rootPx(), lazy: !eager });
  const typographic = typeHue !== null && fallback !== null && !fallbackIcon;
  // `initials`: a round avatar circle (artists, people) in its hue, the letters centred; else a typographic title tile.
  const fallbackTemplate = typographic && initials
    ? html`<div class="art-fallback art-initials" ?hidden=${Boolean(sources)} aria-hidden="true" ${vars({ '--type-h': typeHue })}>${fallback}</div>`
    : typographic
    ? html`<div class="art-fallback art-type" ?hidden=${Boolean(sources)} aria-hidden="true" ${vars({ '--type-h': typeHue })}><span class="art-type-title">${fallback}</span>${typeGlyph ? icon(typeGlyph, { className: 'art-type-glyph' }) : nothing}</div>`
    : fallback !== null || fallbackIcon
      ? html`<div class="art-fallback" ?hidden=${Boolean(sources)} aria-hidden="true">${fallbackIcon ? icon(fallbackIcon) : fallback}</div>`
      : nothing;
  if (!sources) return fallbackTemplate;
  return html`<img class="art ${fit === 'contain' ? 'art-contain' : ''} ${className}" ?data-shown=${shown.has(sources.src)} src=${sources.src} srcset=${sources.srcset}
      sizes=${sources.sizes} alt=${alt} loading=${eager ? 'eager' : 'lazy'} decoding="async"
      fetchpriority=${ifDefined(eager ? 'high' : undefined)} draggable="false" @load=${onLoad} @error=${onError}>${fallbackTemplate}`;
}
