// The Home decision panel: fixed slots on the left of the stage that say what the
// current title is, why it is here, how long it takes ("ends 10:42 PM"), where you are in it, its premise, who is
// in it, and what you can do. Slots never move: each is absolutely placed from views/home-geometry.js and keeps
// its box when empty, so nothing in the panel jumps between titles.
//
// Beats (driven by views/home.js through the IntentClock):
//   glance(model)    in the key's frame: title (text, or a logo already decoded), facts, reason, progress, the premise,
//                    the people and the action labels swap together; new text rises 4 px and goes 0.6 → 1 in 140 ms
//                    (no fade-out first; nothing of the previous title stays under the new name)
//   consider(model)  words the card did not carry fade in; the logo crossfades in once it decodes, however late,
//                    while its title is still shown (at most one file px per CSS px: core/images.js logoFit)
//   quiet(on)        travel: every slot fades out within 90 ms and stays empty (the words live at the tile)
//   stepBack(on)     Taste: people → 0, overview → 0.85, actions → 0.6 (and back, eased or at once)
// The actions are one row zone ("home-actions", entry = Play/Resume) rendered with lit and bound to the item the
// panel shows, so Play always plays the title described. Not a live region (travel would be an audio storm).

import { html, nothing, render } from '../core/render.js';
import { artUrl, snapUp, logoFit } from '../core/images.js';
import { reducedMotion } from '../core/motion.js';
import { icon } from './icons.js';

const EASE_OUT = 'cubic-bezier(0.22, 1, 0.36, 1)';
const T_TEXT_IN = 140;
const T_LATE_IN = 200;
const STEP_RETURN_MS = 320; // home.css: the return from Taste takes 300 ms

const logoCache = new Map(); // url → { image, ready }

function decodedLogo(url) {
  let entry = logoCache.get(url);
  if (!entry) {
    const image = new Image();
    image.decoding = 'async';
    image.alt = '';
    image.draggable = false;
    image.src = url;
    entry = { image, ready: image.decode().then(() => true, () => false) };
    logoCache.set(url, entry);
    if (logoCache.size > 40) logoCache.delete(logoCache.keys().next().value);
  }
  return entry;
}

function slot(className, tag = 'div') {
  const element = document.createElement(tag);
  element.className = `stage-slot ${className}`;
  return element;
}

/**
 * Text rises into place (whole px, ending at transform: none so text is never in a moved layer at rest). One Animation per
 * slot and motion mode, made once and replayed from its start (making three new animations per Home key cost
 * ≈ 7 % of its handler).
 */
const rises = new WeakMap(); // slot element → { reduced, animation }
function rise(element) {
  const reduced = reducedMotion();
  let entry = rises.get(element);
  if (!entry || entry.reduced !== reduced) {
    entry?.animation.cancel();
    const animation = reduced
      ? element.animate([{ opacity: 0.6 }, { opacity: 1 }], { duration: 100, easing: EASE_OUT })
      : element.animate([{ opacity: 0.6, transform: 'translate3d(0, 4px, 0)' }, { opacity: 1, transform: 'none' }], { duration: T_TEXT_IN, easing: EASE_OUT });
    rises.set(element, { reduced, animation });
    return;
  }
  entry.animation.currentTime = 0;
  entry.animation.play();
}

export function createPanel(host, { geometry }) {
  let stepReturn = 0;
  let g = geometry;
  const aside = document.createElement('aside');
  aside.className = 'stage-panel';
  aside.setAttribute('aria-label', 'Selected title');
  const title = slot('stage-title');
  const titleText = document.createElement('h2');
  titleText.className = 'stage-title-text';
  const logos = [document.createElement('div'), document.createElement('div')].map((element) => {
    element.className = 'stage-logo';
    element.setAttribute('aria-hidden', 'true');
    return element;
  });
  title.append(titleText, ...logos);
  const facts = slot('stage-facts');
  const reason = slot('stage-reason');
  const reasonText = document.createElement('span');
  reasonText.className = 'stage-reason-text';
  reason.append(reasonText);
  const progress = slot('stage-progress');
  const progressBar = document.createElement('div');
  progressBar.className = 'stage-progress-bar';
  const progressTime = document.createElement('span');
  progressTime.className = 'stage-progress-time';
  const progressTicks = document.createElement('span');
  progressTicks.className = 'stage-progress-ticks';
  progressTicks.setAttribute('aria-hidden', 'true');
  progressBar.append(progressTicks);
  progress.append(progressBar, progressTime);
  const overview = slot('stage-overview', 'p');
  const people = slot('stage-people', 'p');
  // Server text in any script (overviews may be Arabic, Hebrew …): the paragraph takes its own direction.
  overview.dir = 'auto';
  people.dir = 'auto';
  const actions = slot('stage-actions');
  actions.dataset.focusZone = 'row';
  actions.dataset.focusZoneKey = 'home-actions';
  actions.dataset.focusUp = 'topbar';
  actions.dataset.focusMemory = 'off';
  actions.setAttribute('role', 'group');
  actions.setAttribute('aria-label', 'Actions');
  const chip = document.createElement('span');
  chip.className = 'stage-preview-chip';
  chip.setAttribute('aria-hidden', 'true');
  aside.append(title, facts, reason, progress, overview, people, actions);
  host.append(aside);

  let shownId = null;
  let logoFront = 0;
  let logoUrl = null;
  let lastFacts = '';
  let lastReason = null;
  let lastTitle = '';
  let lastTicks = '';

  // ---- Facts line (one line; overflow is decided by the caller with fitFacts + measure()) ----
  const canvas = typeof OffscreenCanvas === 'function' ? new OffscreenCanvas(8, 8) : document.createElement('canvas');
  const context = canvas.getContext('2d');
  const fontFor = (px, weight) => `${weight} ${px}px -apple-system, BlinkMacSystemFont, "SF Pro Text", "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif`;

  /** Width in px of a facts line (canvas text metrics: no layout read). */
  function measure(parts) {
    context.font = fontFor(g.facts.fs, 500);
    const separator = context.measureText(' · ').width;
    let width = 0;
    for (const [index, part] of parts.entries()) {
      const chipped = part.kind === 'rating' || part.kind === 'badge';
      if (chipped) context.font = fontFor(Math.round(g.facts.fs * 0.72), 700);
      width += context.measureText(part.text).width + (chipped ? Math.round(g.facts.fs * 0.9) : 0);
      if (chipped) context.font = fontFor(g.facts.fs, 500);
      if (index) width += separator;
    }
    return width;
  }

  // Fact spans are kept and rewritten in place (class and text), the unused ones hidden at the end of the line: a Home key
  // used to remove and re-create 5–6 spans, which cost time on every key. The star glyph is one kept element, moved in and out.
  const factSpans = [];
  const starGlyph = document.createElement('span');
  starGlyph.className = 'fact-star';
  starGlyph.textContent = '★';

  function renderFacts(parts) {
    const key = parts.map((part) => `${part.kind}:${part.text}`).join('|');
    if (key === lastFacts) return false;
    lastFacts = key;
    while (factSpans.length < parts.length) {
      const span = document.createElement('span');
      span.hidden = true;
      factSpans.push(span);
      facts.insertBefore(span, chip.isConnected && chip.parentNode === facts ? chip : null);
    }
    factSpans.forEach((span, index) => {
      const part = parts[index];
      if (!part) {
        if (!span.hidden) span.hidden = true;
        return;
      }
      const chipped = part.kind === 'rating' || part.kind === 'badge';
      const className = `stage-fact stage-fact--${part.kind}${chipped ? ' fact-chip' : ''}`;
      if (span.className !== className) span.className = className;
      // The rating's ★ in the rating gold, like the title pages (one star colour everywhere).
      const star = part.kind === 'stars' ? /^★\s*/.exec(part.text) : null;
      if (star) span.replaceChildren(starGlyph, ` ${part.text.slice(star[0].length)}`);
      else if (span.firstChild !== span.lastChild || span.textContent !== part.text) span.textContent = part.text;
      if (span.hidden) span.hidden = false;
    });
    return true;
  }

  /**
   * The premise and the people of `model`. A slot whose words change rises with the rest of the title's words
   * (`animate`: a new title) or fades in from empty (late words); words that did not change are left alone.
   */
  function fillLower(model, { animate }) {
    const lines = g.overview.lines;
    overview.style.setProperty('--lines', String(Math.max(1, lines)));
    for (const [element, text] of [[overview, lines ? model.overview ?? '' : ''], [people, g.people.shown ? model.people ?? '' : '']]) {
      const was = element.textContent;
      const state = text ? 'in' : 'out';
      if (was !== text) element.textContent = text;
      if (element.dataset.state !== state) element.dataset.state = state;
      if (!animate || !text || was === text || reducedMotion()) continue;
      if (was) rise(element);
      else element.animate([{ opacity: 0 }, { opacity: 1 }], { duration: T_LATE_IN, easing: EASE_OUT });
    }
  }

  function hideLogo() {
    for (const element of logos) element.style.opacity = '0';
    delete title.dataset.logo;
    logoUrl = null;
  }

  /** The logo image box: contained in the title box, bottom-left, never wider than its served width allows. */
  function fitLogo(image) {
    return logoFit({ boxW: g.title.w, boxH: g.title.h, fileW: image.naturalWidth, fileH: image.naturalHeight, dpr: globalThis.devicePixelRatio || 1 });
  }

  // One <img> per logo slot and URL, kept (a few): a Home key used to clone the decoded image every time, which was slow.
  const slotImages = logos.map(() => new Map()); // url → img, per slot
  function slotImage(slotIndex, image, url) {
    const cache = slotImages[slotIndex];
    let element = cache.get(url);
    if (!element) {
      element = image.cloneNode();
      cache.set(url, element);
      if (cache.size > 12) cache.delete(cache.keys().next().value);
    }
    return element;
  }

  function showLogo(image, url, { animate }) {
    const box = fitLogo(image);
    if (!box) return false;
    const next = logos[1 - logoFront];
    const prev = logos[logoFront];
    const clone = slotImage(1 - logoFront, image, url);
    const width = `${box.width}px`;
    const height = `${box.height}px`;
    if (clone.style.width !== width) clone.style.width = width;
    if (clone.style.height !== height) clone.style.height = height;
    if (next.firstChild !== clone || next.childNodes.length !== 1) next.replaceChildren(clone);
    next.style.opacity = '1';
    prev.style.opacity = '0';
    if (animate && !reducedMotion()) {
      next.animate([{ opacity: 0 }, { opacity: 1 }], { duration: 160, easing: EASE_OUT });
      if (title.dataset.logo) prev.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 160, easing: EASE_OUT });
      else titleText.animate([{ opacity: 1 }, { opacity: 0 }], { duration: 160, easing: EASE_OUT });
    }
    logoFront = 1 - logoFront;
    title.dataset.logo = '';
    logoUrl = url;
    return true;
  }

  const logoUrlFor = (path) => (path ? artUrl(path, snapUp(g.title.w * (globalThis.devicePixelRatio || 1))) : null);

  // The actions re-render only when what they show changes (ids, labels, icons, pressed): a Home key between two titles
  // with the same set touches nothing. Clicks go through a stable handler per action id to the shown model's own
  // onSelect, so Play always plays the title described.
  let actionsKey = null;
  const actionHandlers = new Map(); // action id → the shown model's onSelect
  const handlerFor = new Map(); // action id → stable click handler
  const clickFor = (id) => {
    let handler = handlerFor.get(id);
    if (!handler) {
      handler = (event) => actionHandlers.get(id)?.(event);
      handlerFor.set(id, handler);
    }
    return handler;
  };
  function renderActions(model) {
    const list = model?.actions ?? [];
    actionHandlers.clear();
    for (const action of list) actionHandlers.set(action.id, action.onSelect);
    const key = list.map((action) => [action.id, action.label ?? '', action.aria ?? '', action.icon ?? '', action.primary ? 1 : 0, action.pressed ?? ''].join('\u0001')).join('\u0002');
    if (key === actionsKey) return;
    actionsKey = key;
    render(html`${list.map((action, index) => html`<button class="btn btn-lg stage-action ${action.primary ? 'btn-primary' : 'btn-secondary'} ${action.label ? '' : 'btn-icon'}"
        data-look="platter" data-focus-key="home:${action.id}" ?data-focus-entry=${index === 0}
        aria-label=${action.aria ?? action.label ?? nothing} aria-pressed=${action.pressed === undefined ? nothing : String(action.pressed)}
        @click=${clickFor(action.id)}>${icon(action.icon)}${action.label ? html`<span>${action.label}</span>` : nothing}</button>`)}`, actions);
  }

  return {
    element: aside,
    actionsZone: actions,
    measure,

    /** Glance: the words of the new current title, in this frame. */
    glance(model, { logoWarm = false } = {}) {
      const changed = model.id !== shownId;
      shownId = model.id;
      aside.dataset.itemId = String(model.id ?? '');
      aside.dataset.kind = model.rowKind ?? '';
      // Title (text, display type; a logo only when it is already decoded and large enough).
      if (model.title !== lastTitle) {
        lastTitle = model.title;
        titleText.textContent = model.title;
        title.style.setProperty('--title-fs', `${model.titleSize}px`);
      }
      const url = logoUrlFor(model.logoPath);
      if (url !== logoUrl) {
        const entry = url && logoWarm ? logoCache.get(url) : null;
        if (!(entry?.image.complete && entry.image.naturalWidth && showLogo(entry.image, url, { animate: false }))) hideLogo();
      }
      titleText.style.opacity = title.dataset.logo !== undefined ? '0' : '';
      if (renderFacts(model.facts) && changed) rise(facts);
      const reasonKey = model.reason?.text ?? '';
      if (reasonKey !== lastReason) {
        lastReason = reasonKey;
        reasonText.textContent = reasonKey;
        reason.dataset.kind = model.reason?.kind ?? '';
        reason.toggleAttribute('data-empty', !reasonKey);
        if (reasonKey) rise(reason);
      }
      if (changed) rise(title);
      // Progress: a hairline (or, on Continue rows, a stage timeline with the time).
      const fraction = model.progress ?? 0;
      progress.toggleAttribute('data-empty', !(fraction > 0));
      progress.style.setProperty('--progress', fraction.toFixed(4));
      progress.toggleAttribute('data-timeline', Boolean(model.timeline));
      progressTime.textContent = model.timeline ?? '';
      // Chapter ticks on the Continue timeline (the card's `chapters`): static marks, placed by a custom property.
      const ticks = (model.ticks ?? []).join(',');
      if (ticks !== lastTicks) {
        lastTicks = ticks;
        progressTicks.replaceChildren(...(model.ticks ?? []).map((fraction) => {
          const tick = document.createElement('i');
          tick.className = 'stage-progress-tick';
          tick.style.setProperty('--at', String(fraction));
          return tick;
        }));
      }
      // Overview / people: the new title's, with its name, on the same rise (the card carries them): never the previous
      // title's words under the new name, never a blank that fills in later.
      fillLower(model, { animate: changed });
      renderActions(model);
    },

    /** Consider: words the card did not carry (an older server's /items/{id}) come in; the logo comes in once it
     *  decodes. Words already shown stay as they are (a refresh of the same title moves nothing). */
    consider(model, { isCurrent = () => true } = {}) {
      if (model.id !== shownId) return;
      fillLower(model, { animate: true });
      renderActions(model);
      const url = logoUrlFor(model.logoPath);
      if (!url || url === logoUrl) return;
      const entry = decodedLogo(url);
      entry.ready.then((ok) => {
        if (!ok || !isCurrent() || model.id !== shownId || logoUrl === url) return;
        // However late it decodes, the logo replaces the display-type title while its title is still the one shown (a
        // title that has a logo always shows it); the crossfade is the same either way.
        showLogo(entry.image, url, { animate: true });
      });
    },

    /** Updates the actions only (My List toggled, evidence brought a trailer). */
    actions: renderActions,

    /** Logos of nearby titles, fetched and decoded ahead (Consider). */
    prefetchLogos(paths) {
      for (const path of paths) {
        const url = logoUrlFor(path);
        if (url) decodedLogo(url);
      }
    },

    isLogoWarm(path) {
      const entry = logoCache.get(logoUrlFor(path));
      return Boolean(entry?.image.complete && entry.image.naturalWidth);
    },

    /** The title's accent, for the reason line (set on that slot alone: a custom property set higher up would
     *  restyle the whole stage on every key). */
    tint(accent) {
      if (accent && reason.style.getPropertyValue('--stage-accent') !== accent) reason.style.setProperty('--stage-accent', accent);
    },

    /** A row with no reasons or progress: those slots close (title and facts sit right above the premise). */
    collapse(on) {
      if (aside.hasAttribute('data-collapse') !== on) aside.toggleAttribute('data-collapse', on);
    },

    /** Travel: the panel is quiet (every slot → 0 in 90 ms). */
    quiet(on) {
      aside.toggleAttribute('data-quiet', on);
    },

    /**
     * Taste: the panel steps back so the preview carries the stage. `ease` (leaving Taste without a key: the clip's end,
     * a pointer move) returns over 300 ms (data-step-return); a key's Glance returns at once (its words are the key's).
     */
    stepBack(on, { ease = false, cancel = false } = {}) {
      const was = aside.hasAttribute('data-step-back');
      if (!on && !was && !cancel) return; // already back (a return still running keeps running)
      if (was !== on) aside.toggleAttribute('data-step-back', on);
      const returning = !on && was && ease;
      clearTimeout(stepReturn);
      if (aside.hasAttribute('data-step-return') !== returning) aside.toggleAttribute('data-step-return', returning);
      if (returning) stepReturn = setTimeout(() => aside.removeAttribute('data-step-return'), STEP_RETURN_MS);
    },

    /** The preview chip at the end of the facts line: "Preview · 0:12 left · muted". */
    previewChip(text) {
      if (!text) {
        chip.remove();
        return;
      }
      chip.textContent = text;
      if (!chip.isConnected) facts.append(chip);
    },

    resize(geometry) {
      g = geometry;
      lastFacts = '';
    },
  };
}
