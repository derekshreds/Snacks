// Detail page header (movie / show / episode route): the Home panel's language on a page
// — a native-aspect picture behind a fixed title box (logo or display type), the facts line, one status
// line in the title's colour, progress, the premise, the people, and the action row. Plain template (no element
// cost); the page root carries the ambient and title colours (vars()).
//
//   detailHeader({ title, picture: { path, width, height } | null, logo, logoTone, kicker, facts: [{ kind, text }],
//                  status: { text } | null, progress: { fraction, label } | null, overview, people, actions: tpl,
//                  notice: tpl })
//   detailHeaderSkeleton()   the same boxes, no data (no layout shift when the item arrives)
//
// Picture: one eager <img> at snapUp(1.02 × window width × DPR) — the Home stage's request, so a title
// opened from Home shows the picture it already decoded — capped by the original's width, laid out at its own aspect
// (never cover-cropped) and never drawn wider than the file at 1:1 device px (right-anchored; the left feather and the
// text scrim take the rest). Textless art is preferred (views/detail-model.js headerBackdrop).
// Title box: the logo contained bottom-left (core/images.js logoFit, Home's rule), as on the TV: a title with a logo always
// shows it; only none at all, or one that will not load, shows the title in display type in the same box and baseline
// (sized in buckets by title length).

import { html, nothing, vars } from '../core/render.js';
import { logoFit } from '../core/images.js';
import { pictureRequest, titleSize } from '../views/detail-model.js';
import { artwork } from './artwork.js';
import { icon } from './icons.js';

// The title logo's real file width is read from a plain decode of the chosen file (an srcset image's naturalWidth
// is density-corrected); a logo too small to fill 60 % of its box gives way to the title in display type.
const logoSizes = new Map(); // currentSrc → Promise<{ w, h } | null>

function fileSize(src) {
  let entry = logoSizes.get(src);
  if (!entry) {
    const probe = new Image();
    probe.src = src;
    entry = probe.decode().then(() => ({ w: probe.naturalWidth, h: probe.naturalHeight }), () => null);
    logoSizes.set(src, entry);
    if (logoSizes.size > 60) logoSizes.delete(logoSizes.keys().next().value);
  }
  return entry;
}

const logoPolicy = {
  capture: true, // load does not bubble
  handleEvent(event) {
    const image = event.target;
    if (!image?.classList?.contains('detail-logo')) return;
    const src = image.currentSrc || image.src;
    fileSize(src).then((size) => {
      if (!image.isConnected || (image.currentSrc || image.src) !== src) return;
      // Measure the slot itself, not the previous logo's cap or a hidden box.
      image.removeAttribute('data-small');
      image.style.removeProperty('--logo-max');
      const box = image.getBoundingClientRect();
      const fit = size && logoFit({ boxW: box.width, boxH: box.height, fileW: size.w, fileH: size.h, dpr: globalThis.devicePixelRatio || 1 });
      image.toggleAttribute('data-small', !fit);
      if (fit) image.style.setProperty('--logo-max', `${fit.width}px`);
      image.toggleAttribute('data-fitted', true);
    });
  },
};

// Pictures already shown this session (the Home stage, a previous visit) appear at once instead of fading in again.
const shownPictures = new Set();

function onPicture(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-loaded', true);
  if (shownPictures.size < 400) shownPictures.add(image.getAttribute('src'));
}

function picture(art) {
  const dpr = globalThis.devicePixelRatio || 1;
  const request = art?.path ? pictureRequest(art.path, { boxW: 1.02 * (globalThis.innerWidth || 1920), dpr, fileW: art.width }) : null;
  if (!request) return html`<div class="detail-backdrop-empty"></div>`;
  const style = {};
  if (art.width && art.height) style['--art-ratio'] = `${art.width} / ${art.height}`;
  // Never wider than the file at 1:1 device px (a 3414 px original stays 3414 device px at any window size).
  if (request.width) style['--art-max'] = `${Math.floor(request.width / dpr)}px`;
  const narrow = Boolean(request.width) && request.width / dpr < (globalThis.innerWidth || 0) - 1;
  return html`<img class="art detail-backdrop-art" src=${request.url} alt="" decoding="async" fetchpriority="high" draggable="false"
    ?data-shown=${shownPictures.has(request.url)} ?data-narrow=${narrow} ${vars(style)} @load=${onPicture}
    @error=${(event) => event.currentTarget.toggleAttribute('data-failed', true)}>`;
}

function titleBlock(title, logo, logoTone) {
  const size = titleSize(title);
  // A title that has a logo shows it (as on the TV), whatever its ink: only no logo at all, or one that will not load, is text.
  if (!logo) return html`<h1 class="detail-title-box"><span class="detail-title" data-size=${size}>${title}</span></h1>`;
  // The logo is decorative to assistive tech: the heading text (visually hidden unless the logo gives way, see
  // detail.css) names it, so a broken or too-small logo still shows the title in the same box.
  return html`<h1 class="detail-title-box" @load=${logoPolicy}>
    ${artwork(logo, 'logo', { className: 'detail-logo', fit: 'contain', eager: true })}<span class="detail-title detail-logo-text" data-size=${size}>${title}</span>
  </h1>`;
}

/** Facts in the Home panel's order (views/home-reasons.js factsParts): content rating and tech badges are chips. */
function factsLine(facts) {
  if (!facts?.length) return nothing;
  return html`<div class="meta-line detail-meta">
    ${facts.map((part) => {
      if (part.kind === 'rating' || part.kind === 'badge') return html`<span class="badge fact-chip">${part.text}</span>`;
      if (part.kind === 'stars') return html`<span class="detail-score">${icon('star', { fill: true })}${part.text.replace(/^★\s*/, '')}</span>`;
      return html`<span class=${part.kind === 'ends' ? 'detail-ends' : ''}>${part.text}</span>`;
    })}
  </div>`;
}

export function detailHeader({
  title, picture: art = null, logo = null, logoTone = null, kicker = null, facts = [], status = null, progress = null,
  overview = null, people = null, actions = nothing, notice = null,
} = {}) {
  return html`<header class="detail-hero">
    <div class="detail-backdrop" aria-hidden="true">${picture(art)}</div>
    <div class="detail-hero-content">
      ${kicker ? html`<div class="detail-kicker">${kicker}</div>` : nothing}
      ${titleBlock(title, logo, logoTone)}
      ${factsLine(facts)}
      ${status?.text ? html`<p class="detail-status"><span>${status.text}</span></p>` : nothing}
      ${progress && progress.fraction > 0 ? html`<div class="detail-progress">
        <div class="progress" role="progressbar" aria-label="Watched" aria-valuemin="0" aria-valuemax="100"
          aria-valuenow=${Math.round(progress.fraction * 100)} ${vars({ '--progress': progress.fraction.toFixed(4) })}></div>
        ${progress.label ? html`<span>${progress.label}</span>` : nothing}
      </div>` : nothing}
      ${notice ?? nothing}
      ${overview ? html`<p class="detail-overview" dir="auto">${overview}</p>` : nothing}
      ${people ? html`<p class="detail-people" dir="auto">${people}</p>` : nothing}
      <div class="detail-actions" data-focus-zone="row" data-focus-zone-key="detail-actions" data-focus-up="topbar" data-focus-scroll="top">${actions}</div>
    </div>
  </header>`;
}

/**
 * An action-row button with the shared button recipe (components.css: rest platter, white current platter, dark
 * label). Icon-only buttons carry a quiet label under them that shows while they are current (tvOS-style), so a
 * keyboard or remote user always knows what the circle does; `aria-label` names it for assistive tech.
 *   actionButton({ icon, label, hint, primary, pressed, key, onClick, autofocus, disabled, extraClass })
 */
export function actionButton({
  icon: name, label = null, hint = null, ariaLabel = null, primary = false, pressed = null, key, onClick, autofocus = false,
  disabled = false, extraClass = '', popup = false,
}) {
  const iconOnly = !label;
  return html`<button class="btn ${primary ? 'btn-primary' : 'btn-secondary'} btn-lg ${iconOnly ? 'btn-icon detail-icon-action' : ''} ${extraClass}"
      data-look="platter" data-focus-key=${key} ?data-autofocus=${autofocus} ?data-focus-entry=${primary}
      aria-pressed=${pressed === null ? nothing : pressed ? 'true' : 'false'} aria-label=${ariaLabel ?? (iconOnly ? hint : nothing) ?? nothing}
      aria-disabled=${disabled ? 'true' : 'false'} aria-haspopup=${popup ? 'menu' : nothing} @click=${onClick}>
    ${icon(name)}${label ? html`<span>${label}</span>` : nothing}
    ${iconOnly && hint ? html`<span class="detail-action-hint" aria-hidden="true">${hint}</span>` : nothing}
  </button>`;
}

export function detailHeaderSkeleton() {
  return html`<header class="detail-hero detail-hero--loading" aria-hidden="true">
    <div class="detail-backdrop"><div class="detail-backdrop-empty"></div></div>
    <div class="detail-hero-content">
      <div class="detail-title-box"><div class="skeleton detail-skeleton-title"></div></div>
      <div class="skeleton skeleton-line detail-skeleton-meta"></div>
      <div class="detail-skeleton-overview">
        <div class="skeleton skeleton-line"></div><div class="skeleton skeleton-line"></div><div class="skeleton skeleton-line short"></div>
      </div>
      <div class="detail-actions"><div class="skeleton detail-skeleton-button"></div><div class="skeleton detail-skeleton-button short"></div></div>
    </div>
  </header>`;
}

/** Section wrapper below the header: <section class="detail-section"><h2>…</h2>…</section>. */
export function detailSection(heading, body, { id, className = '' } = {}) {
  if (!body || body === nothing) return nothing;
  return html`<section class="detail-section ${className}" id=${id ?? nothing} data-focus-section>
    ${heading ? html`<h2 class="detail-section-title">${heading}</h2>` : nothing}
    ${body}
  </section>`;
}
