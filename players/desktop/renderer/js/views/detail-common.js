// Building blocks shared by the movie, show and episode pages: the detail loader (redirects for merged ids and wrong
// types), the header's decision information (the Home panel's facts, status line and people),
// the action-row buttons (My List, watched, Trailer, More), About, technical details, and the cast and "More like
// this" rows.

import { html, nothing } from '../core/render.js';
import { store, userState } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { hrefFor, hrefForPerson } from '../core/routes.js';
import { ambientVars, pickArtwork } from '../core/images.js';
import { formatDate, formatList } from '../core/format.js';
import { icon } from '../components/icons.js';
import { openMenu } from '../components/menu.js';
import { toggleMyList, toggleWatched, openItemMenu } from '../components/item-menu.js';
import { isWatched } from '../components/card.js';
import { errorState } from '../components/empty-state.js';
import { actionButton, detailSection } from '../components/detail-header.js';
import { openTrailerOverlay } from '../components/trailer-overlay.js';
import { factsParts, hueColors, titleColors, titleHue } from './home-reasons.js';
import { homeQuery } from './home-model.js';
import {
  creditGroups, headerBackdrop, localDay, peopleLine, statusLine, techSections, trailerKey, withHomeEvidence, withShowYears,
} from './detail-model.js';
import { playItem } from './playback.js';
import '../components/shelf.js';

/**
 * Loads /items/{id} for a detail route: cached data renders at once (draw(peek)), revalidations and
 * SSE invalidations redraw in place, and a merged id or a different type redirects (replace).
 * Resolves with the item, or null after rendering an error state / redirecting.
 */
export async function loadDetail(ctx, { types, draw, renderError }) {
  const id = Number(ctx.params.id);
  if (!Number.isInteger(id) || id <= 0) {
    renderError(Object.assign(new Error('Not found'), { code: 'not_found' }));
    return null;
  }
  const resource = store.item(id);
  const accept = (data) => {
    if (!data) return false;
    if (!types.includes(data.type)) {
      const href = hrefFor(data);
      if (href) ctx.navigate(href.slice(1), { replace: true });
      return false;
    }
    return true;
  };
  const cached = resource.peek();
  if (accept(cached)) draw(cached);
  else draw(undefined);
  ctx.subscribe(resource, (data) => {
    if (accept(data)) draw(data);
  });
  try {
    const data = await resource.load({ signal: ctx.signal });
    if (!accept(data)) return null;
    draw(data);
    return data;
  } catch (error) {
    if (isAbortError(error)) return null;
    const mergedInto = error?.body?.mergedInto;
    if (error?.code === 'not_found' && Number.isInteger(mergedInto)) {
      ctx.navigate(`${ctx.route.path.replace(/\/\d+$/, '')}/${mergedInto}`, { replace: true });
      return null;
    }
    renderError(error, () => resource.load({ force: true }).then(draw, () => {}));
    return null;
  }
}

export function detailError(ctx, error, retry) {
  ctx.render(html`<div class="page detail-error">${errorState(error, { onRetry: retry })}</div>`);
}

// ---- Header ---------------------------------------------------------------------------------------------

/** The title's evidence card from the cached /home response, if Home has loaded it (never fetched for this page). */
function homeCard(id) {
  const data = store.resource('/home', homeQuery()).peek();
  if (!data) return null;
  for (const card of data.featured ?? []) if (card?.id === id && !card.evidenceFrom) return card;
  for (const row of data.rows ?? []) for (const card of row.items ?? []) if (card?.id === id && !card.evidenceFrom) return card;
  return null;
}

/**
 * Page-root custom properties: the ambient glow (artwork.colors) and the title's own colour for the status line
 * (OKLCH-clamped like the Home panel's reason line; a title with no colours takes its typographic hue).
 */
export function pageVars(item) {
  const colors = item?.artwork?.colors ?? item?.grandparent?.artwork?.colors;
  const palette = colors ? titleColors(colors) : hueColors(titleHue(item?.title));
  return { ...ambientVars(colors), '--title-accent': palette.accent };
}

/**
 * Everything the header shows about a title, in the Home panel's words: facts (genres · years · length · ends ·
 * rating · ★ · badges), one status line, the people line, the picture and the logo.
 *   next / nextState: a show's NextUp episode and its user state.
 */
export function headerModel(item, { state = userState.of(item), next = null, nextState = null, now = new Date() } = {}) {
  const evidence = withShowYears(withHomeEvidence(item, homeCard(item.id), state));
  return {
    facts: factsParts(evidence, { state, evidence: item, now }),
    status: statusLine(item, { state, next, nextState, now }),
    people: peopleLine(item),
    picture: headerBackdrop(item),
    logo: pickArtwork(item, 'logo'),
    logoTone: item.artwork?.logo ? item.artwork.logoTone ?? null : item.grandparent?.artwork?.logoTone ?? null,
  };
}

/** The premise: the overview, else the tagline (the Home panel's rule). */
export const premiseOf = (item) => item?.overview || item?.tagline || null;

// ---- Action row -------------------------------------------------------------------------------------------

/** My List (icon; fixed size, so the row never shifts and focus stays put when it toggles). */
export function listButton(item) {
  const listed = Boolean(userState.of(item)?.inMyList);
  return actionButton({
    icon: listed ? 'check' : 'plus', hint: listed ? 'In My List' : 'My List', ariaLabel: listed ? 'Remove from My List' : 'Add to My List',
    pressed: listed, key: 'mylist', extraClass: 'detail-toggle', onClick: () => toggleMyList(item),
  });
}

/** Watched toggle. `confirm` (async → boolean) guards whole-series changes. */
export function watchedButton(item, { confirm } = {}) {
  const watched = isWatched(item);
  const onClick = async () => {
    if (confirm && !(await confirm(!watched))) return;
    toggleWatched(item);
  };
  return actionButton({
    // A check, not an eye (an eye reads as "view" or "preview"): outlined to mark, solid once watched.
    icon: watched ? 'check-circle-solid' : 'check-circle', hint: watched ? 'Watched' : 'Mark watched', ariaLabel: watched ? 'Mark as unwatched' : 'Mark as watched',
    pressed: watched, key: 'watched', extraClass: 'detail-toggle', onClick,
  });
}

/** Trailer: plays in an in-app overlay that Back closes, on desktop and in TV mode. */
export function trailerButton(trailers, title = '') {
  const key = trailerKey(trailers);
  if (!key) return nothing;
  return actionButton({ icon: 'film', label: 'Trailer', key: 'trailer', onClick: () => openTrailerOverlay({ key, title }) });
}

/** More (⋯): the page's less frequent actions in a menu; nothing to offer → no button. entries: openMenu items. */
export function moreButton(entries, { label = 'More' } = {}) {
  const items = entries.filter(Boolean);
  if (!items.length) return nothing;
  return actionButton({
    icon: 'more', hint: 'More', ariaLabel: 'More actions', key: 'more', popup: true,
    onClick: (event) => openMenu({ anchor: event.currentTarget, label, items, align: 'start' }),
  });
}

// ---- Sections below the header ------------------------------------------------------------------------------

function people(list) {
  return list.map((person, index) => {
    const href = hrefForPerson(person.personId);
    const name = href ? html`<a class="link-quiet detail-person" data-look="link" href=${href}>${person.name}</a>` : html`<span>${person.name}</span>`;
    return index ? html`, ${name}` : name;
  });
}

/** About: the tagline, then Created by, Director(s), Writers, Studio, Released, Status, Genres, Rated (empty rows omitted). */
export function aboutSection(item, { crew = item.crew, status = item.status } = {}) {
  const { directors, writers, creators } = creditGroups(crew);
  const rows = [];
  if (creators.length) rows.push(['Created by', people(creators)]);
  if (directors.length) rows.push([directors.length > 1 ? 'Directors' : 'Director', people(directors)]);
  if (writers.length) rows.push([writers.length > 1 ? 'Writers' : 'Writer', people(writers)]);
  if (item.studio) rows.push(['Studio', item.studio]);
  if (localDay(item.releaseDate)) rows.push(['Released', formatDate(localDay(item.releaseDate), new Date(0))]);
  if (status) rows.push(['Status', status]);
  if (item.genres?.length) rows.push(['Genres', formatList(item.genres)]);
  if (item.contentRating) rows.push(['Rated', item.contentRating]);
  const tagline = item.overview && item.tagline ? item.tagline : null; // without an overview the header shows it
  if (!rows.length && !tagline) return nothing;
  return detailSection('About', html`
    ${tagline ? html`<p class="detail-tagline" dir="auto">${tagline}</p>` : nothing}
    <dl class="detail-facts">
      ${rows.map(([term, value]) => html`<div class="detail-fact"><dt>${term}</dt><dd>${value}</dd></div>`)}
    </dl>`, { className: 'detail-about' });
}

/**
 * Technical details of the selected version: a disclosure row (list-row recipe: one soft fill when current, the
 * chevron turns) over Video (with HDR), Audio and Subtitle tracks, and the file. The content appears with a fade;
 * nothing animates its height.
 */
export function techDetails(version, { open = false, onToggle, versionLabel = null } = {}) {
  const sections = techSections(version);
  if (!sections.length) return nothing;
  const summary = [versionLabel ?? version?.label, sections.find((section) => section.title === 'File')?.lines[0]].filter(Boolean)[0] ?? '';
  return html`<section class="detail-section detail-tech" data-focus-section aria-label="Technical details">
    <div data-focus-zone="row" data-focus-zone-key="tech">
      <button class="row-button tech-toggle" data-look="row" data-focus-key="tech" aria-expanded=${open ? 'true' : 'false'} aria-controls="detail-tech-body"
          @click=${() => onToggle?.(!open)}>
        ${icon('info')}<span class="row-button-title">Technical details</span>
        ${summary ? html`<span class="row-button-meta">${summary}</span>` : nothing}${icon('chevron-down', { className: 'tech-chevron' })}
      </button>
    </div>
    <dl class="tech-grid" id="detail-tech-body" ?hidden=${!open}>
      ${sections.map((section) => html`<div class="tech-row"><dt>${section.title}</dt>
        <dd>${section.lines.map((line) => html`<div>${line}</div>`)}</dd></div>`)}
    </dl>
  </section>`;
}

/** "More like this" (related) row with My List and context-menu quick actions. */
export function relatedShelf(items, { heading = 'More like this', rowId = 'related' } = {}) {
  if (!items?.length) return nothing;
  const cardOptions = {
    onToggleList: toggleMyList,
    onMenu: (item, anchor) => openItemMenu(item, anchor, { onPlay: (_target, menuItem) => playItem(menuItem) }),
  };
  return html`<snacks-shelf class="detail-shelf" .heading=${heading} .items=${items} .variant=${'poster'} .rowId=${rowId}
    .cardOptions=${cardOptions}></snacks-shelf>`;
}
