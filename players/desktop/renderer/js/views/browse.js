// Movies / TV Shows (#/movies, #/shows): sticky filter bar (sort + facets), item count, the sparse
// full-length poster grid (pages filled by IntersectionObserver) and, for title sort, an alphabet
// rail fed by GET /items/index. Filters live in the hash query (back/forward and reloads restore
// them); changing one replaces the history entry and updates the view in place (no remount).

import { html, nothing } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { formatNumber } from '../core/format.js';
import { chromeInsets } from '../core/focus.js';
import { isEditable } from '../core/keys.js';
import { isTv } from '../core/ui-prefs.js';
import { icon } from '../components/icons.js';
import { openItemMenu, toggleMyList } from '../components/item-menu.js';
import { emptyState, errorState } from '../components/empty-state.js';
import { skeletonCard } from '../components/skeleton.js';
import { filterBar } from '../components/filter-bar.js';
import { gridErrorToast } from '../components/grid.js';
import '../components/alphabet-rail.js';
import {
  apiQuery, clearFilters, filtersKey, filtersToQuery, hasActiveFilters, indexQuery, letterForKey, nouns, parseFilters,
  railEntries, randomSeed,
} from './browse-model.js';
import { playItem } from './playback.js';

const PAGE = 60;
const RAIL_MIN_TOTAL = 40; // a rail on a handful of titles is noise
const TRACK_REACH = 10_000_000; // px above the viewport the letter tracker's root box extends


function createBrowse(ctx, type) {
  const words = nouns(type);
  const view = {
    state: parseFilters(ctx.query, type),
    data: undefined, // first page { items, total, facets }
    error: null,
    loading: false,
    rail: [],
    railSettled: false, // GET /items/index answered (or failed) for the current query
    current: null, // rail letter on screen
    libraries: store.resource('/libraries').peek()?.items ?? [],
  };
  let firstOff = null;
  let indexOff = null;
  let letterTracker = null;
  let trackFrame = 0;
  let generation = 0;

  const cardOptions = {
    onToggleList: toggleMyList,
    onMenu: (item, anchor) => openItemMenu(item, anchor, { onPlay: (_target, menuItem) => playItem(menuItem) }),
  };

  const onGridError = gridErrorToast(words.many);
  const onGridComplete = () => trackLetters(); // every cell exists now: watch the later letters too
  const query = () => apiQuery(view.state, type);
  const showRail = () => view.state.sort === 'title' && (view.data?.total ?? 0) >= RAIL_MIN_TOTAL && view.rail.length > 0;
  // The rail's column is reserved while the index loads: if it appeared later, the grid would narrow
  // under the user (every card resizes, and the sparse grid restyles all of its cells for the new row
  // height: a 25–45 ms forced recalc on 3,200 titles).
  const reserveRail = () => view.state.sort === 'title' && (view.data?.total ?? 0) >= RAIL_MIN_TOTAL
    && (view.rail.length > 0 || !view.railSettled);

  function fetchPage(skip, take, signal, { refresh = false } = {}) {
    return store.resource('/items', { ...query(), skip, take }).load({ signal, force: refresh }).then((result) => result?.items ?? []);
  }

  // ---- Filters ----

  function setState(next) {
    ctx.navigate(ctx.route.path, { replace: true, query: filtersToQuery(next) });
  }

  /** Query changed (filter menu, back/forward within the entry): reload the result set in place. */
  function applyQuery(nextQuery) {
    const next = parseFilters(nextQuery, type);
    if (next.sort === 'random' && next.seed === null) next.seed = randomSeed();
    const changed = filtersKey(next, type) !== filtersKey(view.state, type);
    view.state = next;
    if (!changed) {
      draw();
      return;
    }
    if (window.scrollY > 0) window.scrollTo({ top: 0, behavior: 'instant' });
    load();
  }

  // ---- Data ----

  async function load() {
    const token = ++generation;
    firstOff?.();
    indexOff?.();
    const first = store.resource('/items', { ...query(), skip: 0, take: PAGE });
    const cached = first.peek();
    view.error = null;
    view.loading = !cached;
    if (cached) view.data = cached;
    view.rail = [];
    view.railSettled = false;
    view.current = null;
    draw();
    firstOff = first.subscribe((data) => {
      if (token !== generation || !data) return;
      view.data = data;
      draw();
    });
    loadIndex(token);
    try {
      const data = await first.load({ signal: ctx.signal });
      if (token !== generation) return;
      view.data = data;
      view.loading = false;
      draw();
    } catch (error) {
      if (isAbortError(error) || token !== generation) return;
      view.error = error;
      view.loading = false;
      draw();
    }
  }

  async function loadIndex(token) {
    if (view.state.sort !== 'title') return;
    const resource = store.resource('/items/index', indexQuery(view.state, type));
    const apply = (data) => {
      if (token !== generation || !data) return;
      view.rail = railEntries(data);
      view.railSettled = true;
      draw();
      trackLetters();
    };
    if (resource.peek()) apply(resource.peek());
    indexOff = resource.subscribe(apply);
    try {
      apply(await resource.load({ signal: ctx.signal }));
    } catch {
      // The rail is optional; give its column back.
      if (token === generation && !view.railSettled) {
        view.railSettled = true;
        draw();
      }
    }
  }

  // ---- Alphabet rail ----

  function jump(entry, viaKeyboard) {
    const grid = ctx.root.querySelector('snacks-grid');
    if (!grid || !entry?.enabled) return;
    view.current = entry.letter;
    grid.scrollToIndex(entry.offset, { focus: viaKeyboard || isTv() });
    draw();
  }

  /**
   * Current letter without a scroll handler: one IntersectionObserver watches the first cell of each
   * letter. Its root box runs from far above the page down to a line just below the sticky chrome, so
   * an anchor "intersects" exactly while it sits at or above that line — every crossing (scrolling or
   * a far jump) toggles it. The current letter is the last intersecting anchor.
   */
  function trackLetters() {
    letterTracker?.disconnect();
    letterTracker = null;
    cancelAnimationFrame(trackFrame);
    if (!showRail()) return;
    trackFrame = requestAnimationFrame(() => {
      const grid = ctx.root.querySelector('snacks-grid');
      const bar = ctx.root.querySelector('[data-sticky-toolbar]');
      if (!grid || ctx.signal.aborted) return;
      const line = Math.round(chromeInsets().top + (bar?.getBoundingClientRect().height ?? 0) + 24);
      const anchors = view.rail.filter((entry) => entry.enabled);
      const above = new Set();
      const observer = new IntersectionObserver((entries) => {
        for (const entry of entries) {
          if (entry.isIntersecting) above.add(entry.target.dataset.railLetter);
          else above.delete(entry.target.dataset.railLetter);
        }
        let current = anchors[0]?.letter ?? null;
        for (const anchor of anchors) if (above.has(anchor.letter)) current = anchor.letter;
        if (current !== view.current) {
          view.current = current;
          draw();
        }
      }, { rootMargin: `${TRACK_REACH}px 0px -${Math.max(0, window.innerHeight - line)}px 0px` });
      for (const anchor of anchors) {
        // By position, not a selector search over thousands of cells. A cell the grid
        // has not created yet is picked up when it says 'grid-complete'.
        const cell = grid.cellAt(anchor.offset);
        if (!cell) continue;
        cell.dataset.railLetter = anchor.letter;
        observer.observe(cell);
      }
      letterTracker = observer;
    });
  }

  // ---- Templates ----

  function countText() {
    if (view.loading && !view.data) return '';
    const total = view.data?.total ?? 0;
    return `${formatNumber(total)} ${total === 1 ? words.one : words.many}`;
  }

  function results() {
    if (view.error) return errorState(view.error, { onRetry: () => load() });
    const data = view.data;
    if (!data) {
      return html`<div class="sparse-grid sparse-grid--poster" aria-busy="true">${Array.from({ length: 24 }, () => html`<div class="grid-cell">${skeletonCard('poster')}</div>`)}</div>`;
    }
    if (!data.total) {
      return hasActiveFilters(view.state)
        ? emptyState({
          icon: 'search',
          title: `No ${words.many} match these filters`,
          body: 'Try removing a filter or two.',
          actions: html`<button class="btn btn-primary" data-autofocus @click=${() => setState(clearFilters(view.state))}>${icon('close')}<span>Clear filters</span></button>`,
        })
        : emptyState({
          icon: type === 'show' ? 'tv' : 'film',
          title: `No ${words.many} yet`,
          body: `When a library with ${words.many} is added and scanned in Snacks → Settings → Media Server, they'll show up here.`,
        });
    }
    return html`<snacks-grid .total=${data.total} .pageSize=${PAGE} .variant=${'poster'} .initialItems=${data.items}
      .gridKey=${filtersKey(view.state, type)} .fetchPage=${fetchPage} .cardOptions=${cardOptions} .autofocusFirst=${isTv()} .upZone=${'filter-bar'}
      ?data-refreshing=${view.loading} @grid-error=${onGridError} @grid-complete=${onGridComplete}></snacks-grid>`;
  }

  function draw() {
    const rail = showRail();
    const railColumn = rail || reserveRail();
    ctx.render(html`<div class="browse" data-type=${type}>
      ${filterBar({
        title: words.title,
        count: countText(),
        type,
        state: view.state,
        facets: view.data?.facets,
        libraries: view.libraries,
        onChange: setState,
      })}
      <div class="browse-body ${railColumn ? 'browse-body--rail' : ''}">
        <div class="browse-results">${results()}</div>
        ${rail ? html`<snacks-alphabet-rail .entries=${view.rail} .current=${view.current} .onJump=${jump}></snacks-alphabet-rail>` : nothing}
      </div>
    </div>`);
  }

  return {
    view,
    applyQuery,
    jump,
    async start() {
      if (view.state.sort === 'random' && view.state.seed === null) {
        // Keep the shuffle stable across back/forward: the seed goes into the URL.
        view.state.seed = randomSeed();
        ctx.navigate(ctx.route.path, { replace: true, query: filtersToQuery(view.state) });
      }
      store.resource('/libraries').load({ signal: ctx.signal }).then((data) => {
        view.libraries = data?.items ?? [];
        draw();
      }, () => {});
      ctx.onCleanup(() => {
        firstOff?.();
        indexOff?.();
        letterTracker?.disconnect();
        cancelAnimationFrame(trackFrame);
      });
      ctx.listen(window, 'resize', () => trackLetters());
      await load();
      trackLetters();
    },
  };
}

export default {
  title: (ctx) => nouns(ctx.props.type).title,

  async mount(ctx) {
    const browse = createBrowse(ctx, ctx.props.type ?? 'movie');
    ctx.page = browse;
    await browse.start();
  },

  update(ctx) {
    if (!ctx.page) return false;
    ctx.page.applyQuery(ctx.query);
    return true;
  },

  // Typing a letter jumps there when sorted by title (desktop keyboards; TV uses the rail).
  onKey(event, ctx) {
    if (event.metaKey || event.ctrlKey || event.altKey || isEditable(event.target)) return false;
    const letter = letterForKey(event.key);
    const browse = ctx.page;
    if (!letter || !browse || browse.view.state.sort !== 'title') return false;
    const entry = browse.view.rail.find((candidate) => candidate.letter === letter);
    if (!entry?.enabled) return false;
    browse.jump(entry, true);
    return true;
  },
};
