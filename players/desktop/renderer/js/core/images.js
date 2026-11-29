// Artwork URL builder. DOM-free; the <img> template lives in components/artwork.js.
//
// Artwork paths are server-relative `/api/media/v1/artwork/<sha256>` and accept ?w= from a fixed
// set. Each slot maps to a set of widths and a `sizes` hint matching the CSS card geometry, so the
// browser picks a correctly sized file for the slot and device pixel ratio.
// `sizes` never reaches the browser in rem: `sizes` always resolves rem at 16 px while the
// layout's root steps to 17/19/24 px (TV 18–32.4), so rem hints under-requested art at 1.5× and 1×. They are
// converted to px with the live root size, and lazy images lead with `auto` (the laid-out width).

export const ART_WIDTHS = [32, 92, 185, 342, 500, 780, 1280, 1920, 2560, 3840];
const ART_PATH = /^\/api\/media\/v1\/[A-Za-z0-9_\-./]+$/;

/** Slot definitions: candidate widths + the `sizes` attribute (desktop / TV). */
export const SLOTS = {
  poster: {
    widths: [185, 342, 500, 780],
    sizes: '(min-width: 2400px) 12vw, (min-width: 1280px) 14vw, (min-width: 900px) 18vw, 26vw',
    tvSizes: '(min-width: 1280px) 16vw, 20vw',
  },
  landscape: {
    widths: [342, 500, 780, 1280],
    sizes: '(min-width: 2400px) 19vw, (min-width: 1280px) 27vw, (min-width: 900px) 31vw, 46vw',
    tvSizes: '30vw',
  },
  square: {
    widths: [185, 342, 500, 780],
    sizes: '(min-width: 2400px) 12vw, (min-width: 1280px) 14vw, (min-width: 900px) 18vw, 26vw',
    tvSizes: '(min-width: 1280px) 16vw, 20vw',
  },
  thumb: {
    widths: [342, 500, 780],
    sizes: '(min-width: 1280px) 18rem, 40vw',
    tvSizes: '24rem',
  },
  backdrop: {
    widths: [780, 1280, 1920, 2560, 3840],
    sizes: '100vw',
    tvSizes: '100vw',
  },
  logo: {
    widths: [342, 500, 780, 1280],
    sizes: '(min-width: 1280px) 30rem, 70vw',
    tvSizes: '36rem',
  },
  cover: {
    widths: [342, 500, 780, 1280],
    sizes: '(min-width: 1280px) 28vw, 70vw',
    tvSizes: '30vw',
  },
  // Cast and crew circles: on TV a circle needs ~410 device px and the originals are 421 px wide (measured: the server
  // sends min(w, original) for w=500), so the set reaches 500 (with a smaller set the TV circles were under-requested).
  portrait: {
    widths: [92, 185, 342, 500],
    sizes: '8rem',
    tvSizes: '10rem',
  },
  avatar: {
    widths: [92, 185],
    sizes: '4rem',
    tvSizes: '5rem',
  },
  // Deliberately tiny (blurred backdrops: the album / artist hero, Now Playing's field): never more than 92 px.
  tiny: {
    widths: [32, 92],
    sizes: '3rem',
    tvSizes: '3rem',
  },
  // Track and queue cover thumbnails: the box is round(2.75rem, 2px), 64 CSS px at the TV
  // root of 23 px = 128 device px at 2×, so the set reaches 342; `sizes` is the box (rem → px at the live root), never
  // `auto` (measured: Chromium resolved `auto` for these lazy thumbs to the window's width and fetched 342 for 66 px).
  coverThumb: {
    widths: [92, 185, 342],
    sizes: '2.75rem',
    tvSizes: '2.75rem',
    auto: false,
  },
};

export function isArtPath(path) {
  return typeof path === 'string' && ART_PATH.test(path) && !path.includes('..');
}

/** Smallest allowed width ≥ `width` (or the largest). */
export function snapWidth(width) {
  return ART_WIDTHS.find((candidate) => candidate >= width) ?? ART_WIDTHS[ART_WIDTHS.length - 1];
}

/** Device width to request for a box: snapUp(boxCssWidth × devicePixelRatio). */
export const snapUp = snapWidth;

/** A `sizes` hint with every rem length converted to px at the root size `rem` (px). */
export function sizesInPx(sizes, rem = 16) {
  return String(sizes).replace(/(\d*\.?\d+)rem\b/g, (_, value) => `${Math.round(Number(value) * rem)}px`);
}

/** artUrl("/api/media/v1/artwork/ab12", 400) → "/api/media/v1/artwork/ab12?w=500"; null when invalid. */
export function artUrl(path, width) {
  if (!isArtPath(path)) return null;
  return `${path}?w=${snapWidth(width)}`;
}

/**
 * { src, srcset, sizes } for a slot, or null when there is no usable artwork.
 *   rem: the root font size in px (sizes are converted from rem); lazy: lead with `sizes="auto"`, which
 *   Chromium resolves to the image's laid-out width for loading="lazy" images (the px list is the fallback).
 */
export function artSources(path, slot = 'poster', { tv = false, rem = 16, lazy = false } = {}) {
  if (!isArtPath(path)) return null;
  const spec = SLOTS[slot] ?? SLOTS.poster;
  const srcset = spec.widths.map((width) => `${path}?w=${width} ${width}w`).join(', ');
  const src = `${path}?w=${spec.widths[Math.min(1, spec.widths.length - 1)]}`;
  const sizes = sizesInPx(tv ? spec.tvSizes : spec.sizes, rem);
  return { src, srcset, sizes: lazy && spec.auto !== false ? `auto, ${sizes}` : sizes };
}

/** Picks the best path for a card given an ItemSummary and a slot. */
export function pickArtwork(item, slot) {
  const art = item?.artwork ?? {};
  const parentArt = item?.parent?.artwork ?? {};
  const grandArt = item?.grandparent?.artwork ?? {};
  switch (slot) {
    case 'landscape':
      // Contract fallback for episodes: thumb → grandparent backdrop → grandparent poster.
      if (item?.type === 'episode') return art.thumb ?? grandArt.backdrop ?? parentArt.backdrop ?? grandArt.poster ?? null;
      return art.backdrop ?? art.thumb ?? art.poster ?? null;
    case 'thumb':
      return art.thumb ?? parentArt.backdrop ?? grandArt.backdrop ?? art.backdrop ?? null;
    case 'backdrop':
      return art.backdrop ?? grandArt.backdrop ?? parentArt.backdrop ?? null;
    case 'logo':
      return art.logo ?? (item?.type === 'episode' || item?.type === 'season' ? grandArt.logo ?? parentArt.logo : null) ?? null;
    case 'square':
    case 'cover':
      return art.poster ?? art.thumb ?? parentArt.poster ?? null;
    case 'poster':
    default:
      if (item?.type === 'episode') return grandArt.poster ?? art.poster ?? null;
      if (item?.type === 'season') return art.poster ?? parentArt.poster ?? null;
      return art.poster ?? null;
  }
}

const HEX = /^#(?:[0-9a-f]{3}|[0-9a-f]{6})$/i;

/**
 * CSS custom properties for ambient color from artwork.colors (server-computed at ingest).
 * Only valid hex colors pass through; use with the vars() directive (CSSOM, CSP-safe).
 */
export function ambientVars(colors) {
  const vars = {};
  if (colors && HEX.test(colors.background ?? '')) vars['--ambient-bg'] = colors.background;
  if (colors && HEX.test(colors.accent ?? '')) vars['--ambient-accent'] = colors.accent;
  return vars;
}

/** Validates a color for avatars and similar (falls back when invalid). */
export function safeColor(color, fallback = '#6a2bd9') {
  return HEX.test(color ?? '') ? color : fallback;
}

// ---- Title logos: never upscaled on a 4K screen -----------------------------------------------------

/** A logo drawn under this share of its box at 1:1 device px reads as a mistake: the display-type title shows. */
export const LOGO_MIN_SHARE = 0.6;

/**
 * Where a title logo of `fileW`×`fileH` real pixels is drawn in a box of `boxW`×`boxH` CSS px at `dpr`: contained,
 * never wider than its file at 1:1 device px. Returns { width, height } in CSS px, or null when the largest
 * crisp drawing would fill less than LOGO_MIN_SHARE of the contained width (show the title as text instead).
 * Home's decision panel and the detail header share this rule.
 */
export function logoFit({ boxW, boxH, fileW, fileH, dpr = 1 }) {
  if (!(fileW > 0 && fileH > 0 && boxW > 0 && boxH > 0)) return null;
  const aspect = fileW / fileH;
  const containW = Math.min(boxW, boxH * aspect);
  const width = Math.min(containW, fileW / (dpr || 1));
  if (width < containW * LOGO_MIN_SHARE) return null;
  return { width: Math.round(width), height: Math.round(width / aspect) };
}
