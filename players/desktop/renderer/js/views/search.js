// Search (#/search?q=): a full-screen search page opened from anywhere with / or ⌘K / Ctrl+K.
// Instant results (150 ms debounce, the previous request aborted, late responses dropped) grouped as
// Movies, TV Shows, Episodes, Artists, Albums, Songs — one keyboard/remote row per group (↓ from the
// field enters the results). Recent searches per profile when the field is empty. Esc clears the
// field first, then goes back to where search was opened (scroll and focus restored by the router).
// Look: the field is the shared text-field recipe drawn on its box (.search-box, the input's
// data-current-host): it inverts to a white field with dark text and caret when current. Down from the field
// lands on the first result (data-focus-entry on the first tile of every group, Netflix / Apple TV), and each
// result row remembers its place. No spinner: a pending query dims the previous results.

import { html, nothing, live, ref, createRef } from '../core/render.js';
import { api } from '../core/api.js';
import { session } from '../core/session.js';
import { shell } from '../core/shell.js';
import { icon } from '../components/icons.js';
import { openItemMenu, toggleMyList } from '../components/item-menu.js';
import { cardFor, landscapeCard } from '../components/card.js';
import { emptyState, errorState } from '../components/empty-state.js';
import { skeletonShelf } from '../components/skeleton.js';
import { searchKeypad } from '../components/search-keypad.js';
import { musicCard } from '../components/album-card.js';
import { openTrackMenu } from '../music/menus.js';
import { focusFirst } from '../core/focus.js';
import { isTv } from '../core/ui-prefs.js';
import '../components/shelf.js';
import { createRecentSearches, createSearchController, normalizeQuery, SEARCH_TYPES, visibleGroups } from './search-model.js';
import { episodeHref } from './detail-model.js';
import { playItem, playMusic } from './playback.js';

const VARIANTS = { movie: 'poster', show: 'poster', episode: 'landscape', artist: 'artist', album: 'square', track: 'square' };
const MAX_LENGTH = 200;


function storage() {
  try {
    return globalThis.localStorage ?? null;
  } catch {
    return null;
  }
}

function createSearch(ctx) {
  const input = createRef();
  const recents = createRecentSearches(storage(), `snacks.recentSearches.${session.current.activeProfileKey ?? 'default'}`);
  const view = {
    text: ctx.query.q ?? '',
    result: null, // { query, groups } for view.resultQuery
    resultQuery: '',
    pending: false,
    error: null,
    recent: recents.list(),
  };

  const controller = createSearchController({
    delay: 150,
    search: (query, signal) => api.get('/search', {
      query: { q: query, types: SEARCH_TYPES.join(','), take: 12 },
      signal: AbortSignal.any([signal, ctx.signal]),
    }),
    onPending: (query) => {
      view.pending = true;
      view.error = null;
      // Keep ?q= in step (replace: typing never adds history entries; update() keeps the view).
      if ((ctx.query.q ?? '') !== query) ctx.navigate('/search', { replace: true, query: { q: query } });
      draw();
    },
    onResult: (query, result) => {
      view.pending = false;
      view.result = result;
      view.resultQuery = query;
      if (!query && ctx.query.q) ctx.navigate('/search', { replace: true });
      draw();
    },
    onError: (query, error) => {
      view.pending = false;
      view.error = error;
      view.resultQuery = query;
      draw();
    },
  });
  ctx.onCleanup(() => controller.dispose());
  // TV mode switched in Settings (or by the shell) while Search is open: swap the layout.
  let tvLayout = isTv();
  ctx.subscribe(shell.prefs, () => {
    if (isTv() !== tvLayout) {
      tvLayout = isTv();
      draw();
    }
  });

  function remember() {
    const query = normalizeQuery(view.text);
    if (query) view.recent = recents.add(query);
  }

  function setText(value, { immediate = false } = {}) {
    view.text = value;
    controller.set(value);
    if (immediate) controller.flush();
    draw();
  }

  function clear() {
    setText('');
    input.value?.focus({ preventScroll: true });
  }

  // TV keypad / hardware typing while a key has focus: edit the end of the text (no caret on TV).
  const keypad = {
    onInsert: (text) => {
      if (view.text.length + text.length <= MAX_LENGTH) setText(view.text + text);
    },
    onErase: () => setText(view.text.slice(0, -1)),
    onClear: () => setText(''),
  };

  // Per type, built once: stable objects, so a redraw while typing never re-renders a shelf that did not change.
  const optionsByType = new Map();
  const cardOptions = (type) => {
    if (!optionsByType.has(type)) {
      optionsByType.set(type, type === 'album' || type === 'artist' || type === 'track'
        ? { onPlay: (item) => playMusic(item), onMenu: type === 'track' ? openTrackMenu : undefined }
        : {
          onToggleList: type === 'episode' ? null : toggleMyList,
          onMenu: (item, anchor) => openItemMenu(item, anchor, { onPlay: (_target, menuItem) => playItem(menuItem), list: type !== 'episode' }),
        });
    }
    return optionsByType.get(type);
  };

  // One stable template per result type (the shelf re-renders only its changed cards). The first tile of a row is
  // its entry (data-focus-entry on a display:contents wrapper): Down from the field, or into a row not visited yet,
  // lands on the first result rather than the one nearest the field's centre.
  const renderers = new Map();
  function renderFor(type) {
    if (renderers.has(type)) return renderers.get(type);
    const variant = VARIANTS[type] ?? 'poster';
    const options = cardOptions(type);
    const rowId = `search-${type}`;
    // Episodes open on their show page (season selected, episode focused) without the extra hop.
    // Albums and artists use the music cards (now-playing badge, Play next / Add to queue menu).
    const card = type === 'episode'
      ? (item) => landscapeCard(item, { ...options, focusKey: `${rowId}:${item.id}`, href: episodeHref(item) ?? undefined })
      : type === 'album' || type === 'artist'
        ? (item) => musicCard(item, variant, { focusKey: `${rowId}:${item.id}` })
        : (item) => cardFor(item, variant, { ...options, focusKey: `${rowId}:${item.id}` });
    const render = (item, index) => html`<div class="search-tile" ?data-focus-entry=${index === 0}>${card(item)}</div>`;
    renderers.set(type, render);
    return render;
  }

  function groupShelf(group) {
    return html`<snacks-shelf class="search-group" data-type=${group.type} .heading=${group.label} .items=${group.items}
      .variant=${VARIANTS[group.type] ?? 'poster'} .rowId=${`search-${group.type}`} .renderItem=${renderFor(group.type)}
      .cardOptions=${cardOptions(group.type)}></snacks-shelf>`;
  }

  function results() {
    const query = normalizeQuery(view.text);
    if (!query) {
      return view.recent.length
        ? html`<section class="search-recent" aria-label="Recent searches">
            <div class="search-recent-head">
              <h2 class="section-title">Recent searches</h2>
              <button class="btn btn-ghost btn-sm" data-look="platter" @click=${() => { view.recent = recents.clear(); draw(); }}>Clear</button>
            </div>
            <div class="search-recent-list" data-focus-zone="row" data-focus-zone-key="search-recent">
              ${view.recent.map((entry, index) => html`<span class="search-recent-chip">
                <button class="chip" data-look="platter" ?data-focus-entry=${index === 0}
                    @click=${() => { setText(entry, { immediate: true }); remember(); }}>${icon('history')}<span>${entry}</span></button>
                <button class="search-recent-remove" aria-label="Remove ${entry} from recent searches" data-focus-skip
                    @click=${() => { view.recent = recents.remove(entry); draw(); }}>${icon('close')}</button>
              </span>`)}
            </div>
          </section>`
        : emptyState({ icon: 'search', title: 'Find something to watch', body: 'Search movies, shows, episodes, artists, albums and songs.', className: 'search-hint' });
    }
    if (view.error && view.resultQuery === query) return errorState(view.error, { onRetry: () => setText(view.text, { immediate: true }) });
    const groups = visibleGroups(view.result);
    if (!view.result || (view.pending && view.resultQuery !== query && !groups.length)) {
      return html`<div class="search-loading" aria-busy="true">${skeletonShelf('poster')}${skeletonShelf('landscape')}</div>`;
    }
    if (!groups.length) {
      return emptyState({ icon: 'search', title: `No results for “${view.resultQuery}”`, body: 'Check the spelling, or try a shorter word or a different title.' });
    }
    return html`<div class="search-groups" ?data-stale=${view.pending}>${groups.map(groupShelf)}</div>`;
  }

  /** One short sentence for screen readers (the results region itself is not live: too chatty). */
  function statusText() {
    const query = normalizeQuery(view.text);
    if (!query || view.pending || view.resultQuery !== query) return '';
    if (view.error) return 'Search failed.';
    const total = visibleGroups(view.result).reduce((sum, group) => sum + group.items.length, 0);
    return total ? `${total} result${total === 1 ? '' : 's'} for ${query}` : `No results for ${query}`;
  }

  function onKeydown(event) {
    if (event.key === 'Enter') {
      controller.flush();
      remember();
    }
  }

  // The field box (.search-box) is the input's data-current-host, so it inverts with the input; the clear button
  // is its own host, so being current it lights alone (its platter) and leaves the field at rest.
  function field({ tv }) {
    const hasText = Boolean(view.text);
    // Down: the recent searches when they show (not their Clear button, which sits nearer); else the results by beam.
    return html`<div class="search-field" data-focus-zone="row" data-focus-zone-key="search-field" data-focus-down="search-recent">
      <div class="search-box" data-current-host>
        ${icon('search')}
        <input ${ref(input)} class="search-input" data-look="field" type="search" .value=${live(view.text)}
          placeholder=${tv ? 'Search' : 'Movies, shows, episodes, music'}
          aria-label="Search" autocomplete="off" autocapitalize="off" autocorrect="off" spellcheck="false" enterkeyhint="search"
          maxlength=${MAX_LENGTH} ?data-autofocus=${!tv} ?data-focus-skip=${tv} tabindex=${tv ? '-1' : '0'}
          @input=${(event) => setText(event.target.value)} @keydown=${onKeydown}>
        ${hasText && !tv
          ? html`<button class="btn btn-icon btn-sm search-clear" data-look="platter" data-current-host aria-label="Clear search"
              @click=${clear}>${icon('close')}</button>`
          : tv ? nothing : html`<kbd class="search-esc" aria-hidden="true">Esc</kbd>`}
      </div>
    </div>`;
  }

  function draw() {
    const tv = isTv();
    const resultsBlock = html`<div class="search-results" @click=${(event) => { if (event.target.closest('a[href]')) remember(); }}>
        ${results()}
      </div>
      <p class="visually-hidden" role="status">${statusText()}</p>`;
    ctx.render(tv
      // TV: keypad beside the live results (Right from the keypad enters them, Left comes back).
      ? html`<div class="search-page search-page--tv">
          <h1 class="visually-hidden">Search</h1>
          <div class="search-pad">${field({ tv })}${searchKeypad(keypad)}</div>
          <div class="search-main" data-focus-open-ends>${resultsBlock}</div>
        </div>`
      : html`<div class="search-page">
          <h1 class="visually-hidden">Search</h1>
          <div class="search-head">${field({ tv })}</div>
          ${resultsBlock}
        </div>`);
    // A re-render can remove the focused result (new query): never leave the remote without focus.
    if (tv && document.activeElement === document.body && ctx.root.isConnected) focusFirst(ctx.root);
  }

  return {
    view,
    input,
    draw,
    start() {
      draw();
      if (view.text) {
        controller.set(view.text);
        controller.flush();
      }
      // After the router's own initial focus (desktop focuses the outlet), put the caret in the field.
      // TV mode starts on the keypad instead (the router focuses its [data-autofocus] key).
      requestAnimationFrame(() => {
        if (ctx.signal.aborted || ctx.restored?.focusResults || isTv()) return;
        const element = input.value;
        if (!element) return;
        element.focus({ preventScroll: true });
        element.setSelectionRange(element.value.length, element.value.length);
      });
    },
    /** ?q= changed from outside (back/forward within the entry). */
    applyQuery(query) {
      const q = query.q ?? '';
      if (normalizeQuery(q) === controller.query) return;
      setText(q, { immediate: true });
    },
    /** TV: a hardware keyboard still types while the keypad (not the field) has focus. */
    onKey(event) {
      if (!isTv() || event.metaKey || event.ctrlKey || event.altKey || event.target === input.value) return false;
      // A keyboard's Backspace deletes while there is text (remotes send Back/Escape to leave).
      if (event.key === 'Backspace' && view.text) {
        keypad.onErase();
        return true;
      }
      if (event.key.length !== 1) return false;
      keypad.onInsert(event.key.toLowerCase());
      return true;
    },
    /** Esc: clear the field first, then leave. */
    onBack() {
      if (view.text && document.activeElement === input.value) {
        clear();
        return true;
      }
      return false;
    },
  };
}

export default {
  title: 'Search',

  mount(ctx) {
    const search = createSearch(ctx);
    ctx.page = search;
    search.start();
  },

  update(ctx) {
    if (!ctx.page) return false;
    ctx.page.applyQuery(ctx.query);
    return true;
  },

  onBack(ctx) {
    return ctx.page?.onBack() ?? false;
  },

  onKey(event, ctx) {
    return ctx.page?.onKey(event) ?? false;
  },
};
