// Browse filter bar: one compact sticky toolbar — title + count, Sort (with direction),
// and facet menus (Genre, Decade, Rating, Quality + HDR, Watched, Library). Active facets show their
// value on the button and a Clear button appears. Facet counts come from the first page's `facets`.
//
//   filterBar({ title, count, type, state, facets, libraries, onChange: (nextState) => … })
// The bar is a focus row (remote: Left/Right across controls) and is marked data-sticky-toolbar, which
// grid.js accounts for when jumping to an index.
// Every control is a chip on the platter (data-look="platter"): rest = the translucent platter,
// an active filter = the grey selected platter with its value as the label, current = the white platter with
// a dark label (fill and label fade together). Down goes to the grid (zone "grid"), Up from its first row
// comes back here (grid.js).

import { html, nothing } from '../core/render.js';
import { formatNumber } from '../core/format.js';
import {
  sortOptions, sortLabel, orderLabel, defaultOrder, withFilter, clearFilters, hasActiveFilters, decadeLabel, watchedLabel,
  WATCHED_OPTIONS, RESOLUTIONS, randomSeed,
} from '../views/browse-model.js';
import { openMenu } from './menu.js';
import { icon } from './icons.js';

const countHint = (count) => (typeof count === 'number' ? formatNumber(count) : undefined);

function sortMenu(anchor, { type, state, onChange }) {
  const items = sortOptions(type).map((option) => ({
    label: option.label,
    checked: state.sort === option.value,
    onSelect: () => onChange(withFilter(state, 'sort', option.value)),
  }));
  if (state.sort === 'random') {
    items.push({ kind: 'separator' }, { label: 'Shuffle again', icon: 'shuffle', onSelect: () => onChange({ ...state, seed: randomSeed() }) });
  } else {
    const other = state.order === 'asc' ? 'desc' : 'asc';
    items.push(
      { kind: 'separator' },
      { label: orderLabel(state.sort, state.order), checked: true, onSelect: () => {} },
      { label: orderLabel(state.sort, other), checked: false, onSelect: () => onChange({ ...state, order: other }) },
    );
  }
  openMenu({ anchor, label: 'Sort by', items, align: 'start', className: 'filter-menu' });
}

function facetMenu(anchor, { label, allLabel, current, options, onPick }) {
  const items = [{ label: allLabel, checked: current === null || current === undefined, onSelect: () => onPick(null) }];
  if (options.length) items.push({ kind: 'separator' });
  for (const option of options) {
    items.push({ label: option.label, hint: countHint(option.count), checked: option.value === current, onSelect: () => onPick(option.value) });
  }
  openMenu({ anchor, label, items, align: 'start', className: 'filter-menu filter-menu--scroll' });
}

/** Ensures the selected value is listed even when the current facets don't include it. */
function withCurrent(options, current, label) {
  if (current === null || current === undefined || options.some((option) => option.value === current)) return options;
  return [{ value: current, label: label(current), count: undefined }, ...options];
}

function filterButton({ label, value, active, onOpen, id }) {
  return html`<button class="chip filter-chip" data-look="platter" data-filter=${id} aria-haspopup="menu" aria-pressed=${active ? 'true' : 'false'}
      @click=${(event) => onOpen(event.currentTarget)}>
    <span class="filter-chip-label">${active ? value : label}</span>${icon('chevron-down')}
  </button>`;
}

export function filterBar({ title, count, type, state, facets, libraries = [], onChange }) {
  const set = (key) => (value) => onChange(withFilter(state, key, value));
  const genres = withCurrent((facets?.genres ?? []).map((entry) => ({ value: entry.name, label: entry.name, count: entry.count })), state.genre, (v) => v);
  const decades = withCurrent(
    [...(facets?.decades ?? [])].sort((a, b) => b.decade - a.decade).map((entry) => ({ value: entry.decade, label: decadeLabel(entry.decade), count: entry.count })),
    state.decade, decadeLabel,
  );
  const ratings = withCurrent((facets?.contentRatings ?? []).map((entry) => ({ value: entry.rating, label: entry.rating, count: entry.count })), state.contentRating, (v) => v);
  const resolutionCounts = new Map((facets?.resolutions ?? []).map((entry) => [entry.name, entry.count]));
  const typeLibraries = libraries.filter((library) => library.kind !== 'music' && (library.itemCounts?.[type] ?? 0) > 0);
  const qualityActive = Boolean(state.resolution || state.hdr);
  const qualityValue = [state.resolution, state.hdr ? 'HDR' : null].filter(Boolean).join(' · ');
  const order = state.sort === 'random' ? null : orderLabel(state.sort, state.order ?? defaultOrder(state.sort));

  const openQuality = (anchor) => {
    const items = [{ label: 'Any quality', checked: !state.resolution, onSelect: () => set('resolution')(null) }, { kind: 'separator' }];
    for (const name of RESOLUTIONS) {
      items.push({ label: name, hint: countHint(resolutionCounts.get(name)), checked: state.resolution === name, onSelect: () => set('resolution')(name) });
    }
    items.push({ kind: 'separator' }, {
      label: 'HDR only', icon: state.hdr ? 'check' : 'sparkles', hint: countHint(facets?.hdr),
      onSelect: () => set('hdr')(state.hdr ? null : true),
    });
    openMenu({ anchor, label: 'Quality', items, align: 'start', className: 'filter-menu' });
  };

  return html`<div class="filter-bar" data-sticky-toolbar role="toolbar" aria-label="${title} filters">
    <div class="filter-bar-inner" data-focus-zone="row" data-focus-zone-key="filter-bar" data-focus-down="grid">
      <div class="filter-bar-heading">
        <h1 class="filter-bar-title">${title}</h1>
        <span class="filter-bar-count" aria-live="polite">${count ?? nothing}</span>
      </div>
      <div class="filter-bar-controls" data-focus-scroll-x>
        <button class="chip filter-chip filter-chip--sort" data-look="platter" data-filter="sort" aria-haspopup="menu"
            data-focus-entry @click=${(event) => sortMenu(event.currentTarget, { type, state, onChange })}>
          ${icon(state.sort === 'random' ? 'shuffle' : 'sliders')}
          <span class="filter-chip-label">${sortLabel(state.sort)}${order ? html`<span class="filter-chip-sub">${order}</span>` : nothing}</span>
          ${icon('chevron-down')}
        </button>
        <span class="filter-bar-divider" aria-hidden="true"></span>
        ${filterButton({ id: 'genre', label: 'Genre', value: state.genre, active: Boolean(state.genre),
          onOpen: (anchor) => facetMenu(anchor, { label: 'Genre', allLabel: 'All genres', current: state.genre, options: genres, onPick: set('genre') }) })}
        ${filterButton({ id: 'decade', label: 'Decade', value: state.decade ? decadeLabel(state.decade) : '', active: Boolean(state.decade),
          onOpen: (anchor) => facetMenu(anchor, { label: 'Decade', allLabel: 'Any decade', current: state.decade, options: decades, onPick: set('decade') }) })}
        ${filterButton({ id: 'contentRating', label: 'Rating', value: state.contentRating, active: Boolean(state.contentRating),
          onOpen: (anchor) => facetMenu(anchor, { label: 'Content rating', allLabel: 'Any rating', current: state.contentRating, options: ratings, onPick: set('contentRating') }) })}
        ${filterButton({ id: 'quality', label: 'Quality', value: qualityValue, active: qualityActive, onOpen: openQuality })}
        ${filterButton({ id: 'watched', label: 'Watched', value: watchedLabel(state.watched), active: Boolean(state.watched),
          onOpen: (anchor) => facetMenu(anchor, { label: 'Watched', allLabel: 'All', current: state.watched,
            options: WATCHED_OPTIONS.filter((option) => option.value).map((option) => ({ ...option })), onPick: set('watched') }) })}
        ${typeLibraries.length > 1 ? filterButton({
          id: 'libraryId', label: 'Library', value: typeLibraries.find((lib) => lib.id === state.libraryId)?.name ?? 'Library', active: Boolean(state.libraryId),
          onOpen: (anchor) => facetMenu(anchor, { label: 'Library', allLabel: 'All libraries', current: state.libraryId,
            options: typeLibraries.map((lib) => ({ value: lib.id, label: lib.name, count: lib.itemCounts?.[type] })), onPick: set('libraryId') }),
        }) : nothing}
        ${hasActiveFilters(state) ? html`<button class="btn btn-ghost btn-sm filter-clear" data-look="platter" @click=${() => onChange(clearFilters(state))}>
          ${icon('close')}<span>Clear</span></button>` : nothing}
      </div>
    </div>
  </div>`;
}
