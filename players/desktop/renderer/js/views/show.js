// Show page (#/show/:id?season=N&episode=E): the header in the Home panel's language (picture, title box, facts with
// the years and seasons, one status line — "S1 E2 · 34 min left · ends 10:42 PM" / "Next episode · S1 E2 · Half Loop" —
// the premise and the people), the action row (Play/Resume S·E from the server's NextUp episode, Trailer, My List,
// Mark watched, More), the season segmented control (one sliding platter), the season's episode list (one focus
// column, one sliding row highlight), cast & crew, More like this and About.
//
// Season switches (?season=) update in place — no remount, the tab keeps focus. Up to 7 seasons
// show as tabs (wrapping on narrow windows); longer runs get a season menu. ?episode= (the
// #/episode/:id route lands here) selects that episode's season, highlights the row and focuses it.
// The NextUp episode follows mutations: StateChange.nextEpisode for this show replaces it at once,
// and the show resource (invalidated by the StateChange) revalidates in the background.

import { html, nothing, vars } from '../core/render.js';
import { store, userState } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { actions as itemActions } from '../core/actions.js';
import { formatCount, seasonLabel, joinMeta } from '../core/format.js';
import { focusElement } from '../core/focus.js';
import { platterFor } from '../core/platter.js';
import { icon } from '../components/icons.js';
import { openMenu } from '../components/menu.js';
import { confirmDialog } from '../components/sheet.js';
import { toggleWatched, openItemMenu } from '../components/item-menu.js';
import { isWatched } from '../components/card.js';
import { toast, toastError } from '../components/toast.js';
import { actionButton, detailHeader, detailHeaderSkeleton } from '../components/detail-header.js';
import { castRow } from '../components/cast-row.js';
import '../components/episode-list.js';
import {
  loadDetail, detailError, headerModel, listButton, watchedButton, trailerButton, moreButton, aboutSection, relatedShelf, pageVars,
  premiseOf,
} from './detail-common.js';
import { defaultSeasonIndex, orderSeasons, showPlayModel } from './detail-model.js';
import { play, playIntent } from './playback.js';
import { playability } from '../core/playability.js';

// Up to this many seasons get tabs; longer runs get a season menu (tabs would wrap into a wall).
const SEASON_TABS_MAX = 7;

const toInt = (value) => (value === undefined || value === null || value === '' ? null : Number.isInteger(Number(value)) ? Number(value) : null);

function createPage(ctx) {
  const page = {
    show: undefined,
    nextOverride: undefined, // StateChange.nextEpisode for this show, until fresh show data arrives
    seasonIndex: null,
    episodes: undefined, // current season's episodes (undefined while loading)
    seasonLoad: null, // AbortController of the in-flight season load
    seasonUnsubscribe: null,
    highlightId: toInt(ctx.query.episode),
    focusPending: ctx.route.direction !== 'back' && ctx.route.direction !== 'forward' && toInt(ctx.query.episode) !== null,
  };

  const nextEpisode = () => (page.nextOverride !== undefined ? page.nextOverride : page.show?.nextEpisode ?? null);
  const seasons = () => orderSeasons(page.show?.seasons ?? []);
  const currentSeason = () => seasons().find((season) => season.index === page.seasonIndex) ?? null;

  // ---- Playback ----

  async function firstEpisode() {
    const list = seasons();
    const season = list.find((entry) => entry.index > 0) ?? list[0];
    if (!season) return null;
    if (season.index === page.seasonIndex && page.episodes?.length) return page.episodes[0];
    const data = await store.item(season.id).load({ signal: ctx.signal });
    return data?.episodes?.[0] ?? null;
  }

  async function playShow({ fromStart = false } = {}) {
    const model = showPlayModel(nextEpisode(), userState.of(nextEpisode()), userState.of(page.show));
    try {
      const first = fromStart || model.needsFirstEpisode;
      const episode = first ? await firstEpisode() : model.episode;
      if (!episode) {
        toast('There are no episodes to play yet.', { kind: 'info', id: 'no-episodes' });
        return;
      }
      play({ itemId: episode.id, startPositionSeconds: first ? 0 : null }, episode);
    } catch (error) {
      if (!isAbortError(error)) toast(error?.message || "Couldn't load the episodes.", { kind: 'error' });
    }
  }

  async function removeFromContinue(show) {
    try {
      await itemActions.removeFromContinue(show);
      toast('Removed from Continue watching', { kind: 'success' });
    } catch (error) {
      toastError(error);
    }
  }

  const playEpisode = (episode) => {
    if (episode.available === false) {
      toast(`${episode.title} isn't available right now.`, { kind: 'error', id: 'unavailable' });
      return;
    }
    play({ itemId: episode.id }, episode);
  };

  // ---- Seasons ----

  function selectSeason(index) {
    if (index === page.seasonIndex) return;
    ctx.navigate(ctx.route.path, { replace: true, query: { season: index } });
  }

  /** Loads the season's episodes (cached seasons render at once) and keeps them fresh. */
  function loadSeason(index, { signal } = {}) {
    page.seasonLoad?.abort();
    page.seasonUnsubscribe?.();
    page.seasonUnsubscribe = null;
    page.seasonIndex = index;
    const season = currentSeason();
    if (!season) {
      page.episodes = [];
      draw();
      return Promise.resolve();
    }
    const resource = store.item(season.id);
    page.episodes = resource.peek()?.episodes;
    draw();
    page.seasonUnsubscribe = resource.subscribe((data) => {
      if (page.seasonIndex !== index) return;
      page.episodes = data?.episodes ?? [];
      draw();
    });
    const controller = new AbortController();
    page.seasonLoad = controller;
    const combined = AbortSignal.any([controller.signal, signal ?? ctx.signal]);
    return resource.load({ signal: combined }).then((data) => {
      if (page.seasonIndex !== index || combined.aborted) return;
      page.episodes = data?.episodes ?? [];
      draw();
    }, (error) => {
      if (isAbortError(error) || page.seasonIndex !== index) return;
      page.episodes = [];
      draw();
      toast(error?.message || "Couldn't load this season.", { kind: 'error', id: 'season-error' });
    });
  }

  async function confirmSeries(watched) {
    const show = page.show;
    const count = userState.of(show)?.leafCount;
    return confirmDialog({
      title: watched ? `Mark ${show.title} as watched?` : `Mark ${show.title} as unwatched?`,
      message: watched
        ? `All ${count ? formatCount(count, 'episode') : 'episodes'} will be marked as watched.`
        : 'Your progress on every episode will be cleared.',
      confirmLabel: watched ? 'Mark watched' : 'Mark unwatched',
    });
  }

  // ---- Templates ----

  function openSeasonMenu(anchor) {
    openMenu({
      anchor,
      label: 'Seasons',
      align: 'start',
      className: 'filter-menu filter-menu--scroll season-menu',
      items: seasons().map((entry) => {
        const count = userState.of(entry)?.leafCount;
        return {
          label: seasonLabel(entry.index, entry.title),
          hint: count ? formatCount(count, 'episode') : undefined,
          checked: entry.index === page.seasonIndex,
          onSelect: () => selectSeason(entry.index),
        };
      }),
    });
  }

  // Seasons (the "seasons" focus zone, drawn with the shared segmented-control look): the tabs ride on one sliding platter — grey under the
  // selected season, white with a dark label under the current tab — and the zone enters at the selected season.
  // A tab carries only its name: "Season 1 3" read as "Season 13" from a sofa; the line under the bar counts episodes.
  function seasonTabs(list) {
    return html`<div class="season-tabs" role="tablist" aria-label="Seasons" data-focus-zone="row" data-focus-zone-key="seasons">
      ${list.map((entry) => {
        const selected = entry.index === page.seasonIndex;
        return html`<button class="season-tab" data-look="platter-item" role="tab" aria-selected=${selected ? 'true' : 'false'}
            ?data-focus-entry=${selected} aria-controls="season-episodes" data-focus-key=${`season-${entry.index}`} @click=${() => selectSeason(entry.index)}>
          ${seasonLabel(entry.index, entry.title)}
        </button>`;
      })}
    </div>`;
  }

  // Long runs: one select button and a season menu (the summary line under the bar counts the season's episodes).
  function seasonSelect(season) {
    return html`<div class="season-tabs season-tabs--select" data-focus-zone="row" data-focus-zone-key="seasons">
      <button class="select-button season-select" data-look="platter" data-focus-key="season-select" aria-haspopup="menu"
          aria-label=${`Season: ${season ? seasonLabel(season.index, season.title) : 'none'}. Choose a season`}
          @click=${(event) => openSeasonMenu(event.currentTarget)}>
        <span>${season ? seasonLabel(season.index, season.title) : 'Seasons'}</span>${icon('chevron-down')}
      </button>
    </div>`;
  }

  function seasonBar() {
    const list = seasons();
    if (!list.length) return nothing;
    const season = currentSeason();
    const seasonWatched = season ? isWatched(season) : false;
    return html`<div class="season-bar">
      ${list.length > SEASON_TABS_MAX ? seasonSelect(season) : seasonTabs(list)}
      ${season ? html`<div class="season-bar-actions" data-focus-zone="row" data-focus-zone-key="season-actions">
        <button class="btn btn-secondary btn-sm season-watch" data-look="platter" data-focus-key="season-watched" aria-pressed=${seasonWatched ? 'true' : 'false'}
            @click=${() => toggleWatched(season)}>
          ${icon(seasonWatched ? 'check-circle' : 'check')}<span>${seasonWatched ? 'Season watched' : 'Mark season watched'}</span>
        </button>
      </div>` : nothing}
    </div>`;
  }

  function seasonSummary() {
    const season = currentSeason();
    const state = season ? userState.of(season) : null;
    if (!state?.leafCount) return nothing;
    const left = state.leafCount - (state.watchedLeafCount ?? 0);
    return html`<p class="season-summary">${joinMeta([
      formatCount(state.leafCount, 'episode'),
      left > 0 && left < state.leafCount ? `${left} left to watch` : left === 0 ? 'All watched' : null,
      state.newLeafCount ? `${state.newLeafCount} new` : null,
    ])}</p>`;
  }

  /** A device-specific 422 from an earlier play attempt of the next episode (the server's own sentence). */
  function notice(next) {
    const blocked = next && playability.of(next.id);
    return blocked ? html`<p class="detail-notice" role="note">${icon('alert')}<span>${blocked.message}</span></p>` : nothing;
  }

  function template(show) {
    const next = nextEpisode();
    const nextState = next ? userState.of(next) : null;
    const showState = userState.of(show);
    const model = showPlayModel(next, nextState, showState);
    const started = (showState?.watchedLeafCount ?? 0) > 0 || Boolean(next && nextState?.positionSeconds > 0);
    const season = currentSeason();
    return html`<div class="detail-page detail-page--show" ${vars(pageVars(show))}>
      ${detailHeader({
        title: show.title,
        ...headerModel(show, { state: showState, next, nextState }),
        actions: html`
          ${actionButton({ icon: 'play', label: model.label, primary: true, key: 'play', autofocus: !page.focusPending, extraClass: 'detail-play', onClick: () => playShow() })}
          ${trailerButton(show.trailers, show.title)}
          ${listButton(show)}
          ${watchedButton(show, { confirm: confirmSeries })}
          ${moreButton([
            started ? { label: 'Play from the first episode', icon: 'refresh', onSelect: () => playShow({ fromStart: true }) } : null,
            started ? { label: 'Remove from Continue watching', icon: 'remove', onSelect: () => removeFromContinue(show) } : null,
          ], { label: show.title })}`,
        progress: model.resumable ? { fraction: model.fraction } : null,
        notice: notice(next),
        overview: premiseOf(show),
      })}
      <div class="detail-body">
        <section class="season-section" data-focus-section aria-label="Episodes">
          ${seasonBar()}
          ${seasonSummary()}
          <snacks-episode-list id="season-episodes" role="tabpanel" .episodes=${page.episodes}
            .skeletonCount=${(season && userState.of(season)?.leafCount) || 8} .highlightId=${page.highlightId} .nextId=${next?.id ?? null}
            .onPlay=${playEpisode} .onToggleWatched=${toggleWatched}
            .onMenu=${(episode, anchor) => openItemMenu(episode, anchor, { onPlay: () => playEpisode(episode), list: false })}>
          </snacks-episode-list>
        </section>
        ${castRow(show.cast, { crew: show.crew, rowId: 'cast' })}
        ${relatedShelf(show.related)}
        <div class="detail-columns detail-columns--single">${aboutSection(show)}</div>
      </div>
    </div>`;
  }

  // Season tabs: one sliding platter (the shared segmented-control look) — grey under the selected season, white with a dark
  // label on the current tab; so a selected season never looks lit while focus is on an episode.
  const seasonPlatter = platterFor(() => ctx.root.querySelector('.season-tabs[role="tablist"]'), (tabs) => ({
    orientation: 'horizontal',
    items: () => [...tabs.querySelectorAll('.season-tab')],
    selected: () => tabs.querySelector('.season-tab[aria-selected="true"]'),
  }));
  ctx.onCleanup(() => seasonPlatter.destroy());

  function draw() {
    if (!page.show) {
      ctx.render(html`<div class="detail-page detail-page--show">${detailHeaderSkeleton()}</div>`);
      seasonPlatter();
      return;
    }
    ctx.setTitle(page.show.title);
    ctx.render(template(page.show));
    seasonPlatter();
  }

  function focusHighlighted() {
    if (!page.focusPending || page.highlightId === null || !page.episodes) return;
    page.focusPending = false;
    const row = ctx.root.querySelector(`[data-focus-key="item-${page.highlightId}"]`);
    if (!row) return;
    // The engine reveals it by its long-column rule: no page scroll of our own.
    focusElement(row, { source: 'program' });
  }

  return {
    page,
    draw,
    loadSeason,
    focusHighlighted,
    setShow(show) {
      page.show = show;
      page.nextOverride = undefined;
    },
  };
}

export default {
  title: 'TV Show',

  async mount(ctx) {
    const view = createPage(ctx);
    const { page } = view;
    ctx.page = view;
    ctx.onCleanup(playIntent()); // the player module and the audio path, warmed for its Play
    ctx.onCleanup(() => {
      page.seasonUnsubscribe?.();
      page.seasonLoad?.abort();
    });

    // User state (header play label, My List, watched, season tabs) patches in place.
    ctx.subscribe(userState, (ids) => {
      if (!page.show) return;
      const next = page.nextOverride !== undefined ? page.nextOverride : page.show.nextEpisode;
      const watchedIds = [page.show.id, next?.id, ...(page.show.seasons ?? []).map((season) => season.id)];
      if (watchedIds.some((id) => id && ids.has(id))) view.draw();
    });
    ctx.subscribe(playability, () => {
      if (page.show) view.draw();
    });
    // NextUp follows mutations at once (the show resource revalidates behind it).
    ctx.subscribe({ subscribe: (fn) => store.on('stateChange', fn) }, (change) => {
      const next = change?.nextEpisode;
      if (!page.show || !next) return;
      if ((next.grandparent?.id ?? next.show?.id) !== page.show.id) return;
      page.nextOverride = next;
      view.draw();
    });

    let seasonReady = null;
    const show = await loadDetail(ctx, {
      types: ['show'],
      draw: (data) => {
        if (!data) {
          view.draw();
          return;
        }
        const firstShow = !page.show;
        view.setShow(data);
        const wanted = page.seasonIndex ?? defaultSeasonIndex(data.seasons, { requested: ctx.query.season, nextEpisode: data.nextEpisode });
        if (firstShow || !data.seasons?.some((season) => season.index === page.seasonIndex)) {
          seasonReady = view.loadSeason(wanted);
        } else {
          view.draw();
        }
      },
      renderError: (error, retry) => detailError(ctx, error, retry),
    });
    if (!show) return;
    // Resolve once the season's episodes are in, so back-navigation scroll restore lands on them.
    await seasonReady?.catch(() => {});
    // After the router's own post-mount scroll/focus: bring a requested episode into view.
    requestAnimationFrame(() => view.focusHighlighted());
  },

  update(ctx) {
    const view = ctx.page;
    if (!view?.page.show) return false;
    const { page } = view;
    const episode = toInt(ctx.query.episode);
    page.highlightId = episode;
    page.focusPending = episode !== null;
    const index = defaultSeasonIndex(page.show.seasons, { requested: ctx.query.season, nextEpisode: page.show.nextEpisode });
    if (index !== page.seasonIndex) view.loadSeason(index).then(() => requestAnimationFrame(() => view.focusHighlighted()));
    else {
      view.draw();
      requestAnimationFrame(() => view.focusHighlighted());
    }
    return true;
  },
};
