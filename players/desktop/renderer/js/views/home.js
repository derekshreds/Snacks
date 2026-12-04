// Home (#/home): the stage — "Footlights". The title you are on owns the room: its picture
// fills the screen behind a decision panel (what it is, why it is here, how long, when it would end tonight, its
// premise, who is in it, what you can do); the rows sit in a rail at the bottom; the current tile is lit by a
// light in its own colour, never outlined. Words change in the key's frame, the picture arrives when you pause,
// motion only on a longer look. Nothing on Home changes on a timer, only because of you. The window never scrolls.
//
//   - Rows: Continue watching, the Spotlight row (GET /home featured, landscape tiles), then the /home rows in
//     server order; empty rows dropped. Landing: Continue[0] → Spotlight[0] → row 0 item 0.
//   - Beats (components/intent-clock.js): glance → consider → settle → taste (previews only) — travel while moving
//     fast (panel quiet, "Title · Year" under the tile, no fetch, decode or swap until you stop).
//   - Decision information: views/home-reasons.js (facts, "ends HH:MM", one reason line, OKLCH accent). The
//     evidence (overview, tagline, people, trailer, exact time left, next episode, seasons, ratings) arrives on the
//     /home cards themselves (views/home-model.js resolveHome completes repeated cards from the first card
//     of their id), so Consider fetches nothing: /items/{id} is asked for only by Trailer (its key) and Details.
//     Cards from an older server without evidence still fetch /items/{id} at Consider (abortable, store-cached).
//   - Freshness: /home?tz=<zone> is subscribed (ETag); revalidations patch the rail in place (keyed), never
//     resetting motion, focus or the stage. A local state change revalidates it (store), and so does the end of
//     playback. Back: rewind to the landing title, then the Home tab.
//   - Continue ("Pick up"): the stage shows where you stopped — the profile's resume frame (userState),
//     else the episode's still, the backdrop, the poster plate — and, at Settle, "Previously": five trickplay
//     frames ending at the stop (the card's `trickplay` reference), a click resumes from one. Never a motion preview.
//     A resume frame arrives by userState.changed a moment after playback ends: the tile and the stage follow it.
//   - Previews: the card's `previewPoster` (the clip's frame 0) is decoded at Settle and the picture
//     crossfades to it at Taste before the clip starts on that frame (components/stage.js). A picture, sheet or clip
//     that turns out gone (404: the server replaced it) makes Home read /home again (at most every 30 s).
//   - The older rule that hovering a card never swaps the hero is set aside here on purpose: the stage is
//     always on screen, art loads only after a dwell and is decoded before the swap, and leaving lands in a
//     defined state. Frozen while the window is hidden or blurred and while the player is open.

import { html, render } from '../core/render.js';
import { store, userState } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { hrefFor } from '../core/routes.js';
import { pickArtwork } from '../core/images.js';
import { focusElement, currentElement, onCurrentChange, warmZone } from '../core/focus.js';
import { reducedMotion } from '../core/motion.js';
import { media } from '../core/media.js';
import { uiPrefs, isTv } from '../core/ui-prefs.js';
import { formatClock, itemTitle, progressFraction, formatList, episodeCode, keyNames } from '../core/format.js';
import { session } from '../core/session.js';
import { openItemMenu, toggleMyList } from '../components/item-menu.js';
import { openAlbumMenu } from '../music/menus.js';
import { openTrailerOverlay } from '../components/trailer-overlay.js';
import { toast } from '../components/toast.js';
import { errorState, emptyState } from '../components/empty-state.js';
import { createIntentClock } from '../components/intent-clock.js';
import { createStage, PREVIEW_PATH, forgetStagePictures } from '../components/stage.js';
import { createFilmstrip } from '../components/filmstrip.js';
import { clearSheets } from '../player/trickplay.js';
import { createPanel } from '../components/stage-panel.js';
import { createRail, forgetShownArt } from '../components/rail.js';
import { createAmbient } from '../core/ambient.js';
import { play, playItem, playMusic } from './playback.js';
import { warmAudioIntent } from '../player/warm-start.js';
import { seeAllHref, settledHides, visibleRows, resolveHome, hasEvidence, homeQuery, stageBackdrop, stageStoryboard, pickupPicture, pickupFilmstrip, modelInputs, createModelMemo } from './home-model.js';
import { homeGeometry, titleSize } from './home-geometry.js';
import { factsParts, fitFacts, reasonFor, inProgress, playedSeconds, titleColors, titleHue, hueColors, chapterTicks, stageTimeline } from './home-reasons.js';
import { castPeople, creditGroups, trailerKey } from './detail-model.js';

const root = () => document.documentElement;
const LANDING_REWIND_TAU = 62; // one ≈ 360 ms motion back to the landing title
// Desktop keyboard: the picture swaps no sooner than this after the key-up, though the words of Consider come at the
// adaptive dwell (220 ms). The first tap of a 300 ms tapping rhythm then never swaps the picture before the second
// tap cancels it, while a single step still gets its premise at 220 ms. TV's dwell is ≥ 300 already.
const PICTURE_FLOOR_MS = 300;
// The held picture dips (the stale-field rule) only when the new one has not come this long after the step: an ordinary
// step crossfades straight from the old picture to the new one, never through a darkened one.
const DIP_LATE_MS = 700;
// Play / Resume resting focused this long on the stage is an intent to play (it starts the audio warm-up); a pass through is not.
const PLAY_INTENT_MS = 300;
// A gone picture, sheet or clip (404) reads /home again at most this often.
const GONE_REREAD_MS = 30_000;

// A profile switch or sign-out drops the profile's pictures (a resume frame is one profile's) from the warm pools too,
// and the decoded trickplay sheets (the filmstrip's and the player's).
store.on('cleared', () => {
  forgetStagePictures();
  forgetShownArt();
  clearSheets();
});

/** Rows in Home order: Continue, the Spotlight (featured), then /home's own rows. */
export function homeRows(response, hidden) {
  const data = resolveHome(response);
  const rows = visibleRows(data?.rows, hidden);
  const featured = data?.featured ?? [];
  const spotlight = featured.length ? [{ id: 'spotlight', title: 'Spotlight', kind: 'spotlight', items: featured }] : [];
  const continueRow = rows.filter((row) => row.kind === 'continue');
  const rest = rows.filter((row) => row.kind !== 'continue');
  return [...continueRow, ...spotlight, ...rest].map((row) => ({ ...row, href: row.kind === 'spotlight' ? null : seeAllHref(row) }));
}

/** The landing tile: a future server row with landing: true, else Continue[0], Spotlight[0], row 0. */
export function landingOf(rows) {
  const flagged = rows.findIndex((row) => row.landing);
  const index = flagged >= 0 ? flagged : Math.max(0, rows.findIndex((row) => row.kind === 'continue' || row.kind === 'spotlight'));
  const row = rows[index];
  return row?.items?.length ? { rowId: row.id, itemId: row.items[0].id, index } : null;
}

/** "Dir. X · With A, B and C" (≤ 3 cast): the card's own evidence, else an older server's /items/{id}. */
function peopleLine(item, evidence) {
  let directors;
  let creators;
  let cast;
  if (hasEvidence(item)) {
    directors = item.directors ?? [];
    creators = item.creators ?? [];
    cast = (item.castPreview ?? []).map((person) => person?.name).filter(Boolean);
  } else if (evidence) {
    const groups = creditGroups(evidence.crew);
    directors = groups.directors.map((person) => person.name);
    creators = groups.creators.map((person) => person.name);
    cast = castPeople(evidence.cast).map((person) => person.name);
  } else {
    return '';
  }
  const lead = directors.length ? `Dir. ${directors[0]}` : creators.length ? `Created by ${creators[0]}` : '';
  const withLine = cast.length ? `With ${formatList(cast.slice(0, 3))}` : '';
  return [lead, withLine].filter(Boolean).join(' · ');
}

function overviewOf(item, evidence) {
  const text = item.overview || evidence?.overview || item.tagline || evidence?.tagline || '';
  if (item.type === 'episode' && text) return `“${item.title}” — ${text}`;
  return text;
}

/**
 * The key "Previously" is shown under (filmstrip.show: an equal key on screen is not rebuilt): what the strip draws — the
 * title, its sheets, the times of its frames and the stop frame — never the raw stop. After the player closes over Home
 * the thaw shows the optimistic stop (a whole second, player.js) and the server's echo of the DELETE then brings the
 * same stop to the millisecond, with the same frames and the previous stop's picture (the new resume frame comes later):
 * keyed by the position, that echo rebuilt the same five frames a second time (measured: 2 rebuilds /
 * 12 src sets after a close). A stop in another frame, a new resume frame or new sheets give a new key: swapped in place.
 */
function filmstripKey(item, { manifest, tiles, stopFrame = null }) {
  return [item.id, manifest.sheets[0], tiles.map((tile) => tile.resumeAt).join(','), stopFrame ?? ''].join('|');
}

function createHome(ctx) {
  // The viewer's time zone lets the server word day names ("Added Tuesday"); an unknown zone costs nothing.
  const resource = store.resource('/home', homeQuery());
  let hidden = new Set(); // Continue cards removed optimistically, until /home confirms
  let rows = [];
  let g = homeGeometry({ width: innerWidth, height: innerHeight, tv: isTv(), dockH: dockHeight() });
  let landing = null;
  let subject = null; // { rowId, item, row, tile, gen, model, colors }
  let evidenceAbort = null;
  let dipTimer = 0; // a late picture's dip (holdPicture)
  const previewed = new Set(); // titles whose preview already played this Home visit
  let alive = true; // false once the view is torn down
  let settled = false; // the first frame with data is instant (no motion on arrival or restore)

  // ---- DOM: the stage skeleton (rendered once; the parts below are imperative or keyed) ----
  ctx.render(html`<h1 class="visually-hidden">Home</h1>
    <div class="home-stage" data-home="stage" data-stage-state="idle">
      <div class="stage-field" aria-hidden="true"></div>
      <div class="stage-art" aria-hidden="true"><video class="stage-preview" aria-hidden="true"></video></div>
      <div class="stage-dip" aria-hidden="true"></div>
      <div class="stage-scrim" aria-hidden="true"></div>
      <div class="stage-front"></div>
      <div class="visually-hidden" id="stage-desc"></div>
    </div>`);
  const stageRoot = ctx.root.querySelector('.home-stage');
  const front = stageRoot.querySelector('.stage-front');
  const description = stageRoot.querySelector('#stage-desc');
  const ambient = createAmbient({ field: stageRoot.querySelector('.stage-field'), scrim: stageRoot.querySelector('.stage-scrim') });
  const stage = createStage({
    art: stageRoot.querySelector('.stage-art'),
    dip: stageRoot.querySelector('.stage-dip'),
    video: stageRoot.querySelector('.stage-preview'),
    geometry: g,
    onPreviewEnd: (why) => {
      if (why === 'error') rereadHome(); // a removed clip answers 404: /home names its successor (or none)
      // However it ended by itself (its end, its limit, an error, a stall), it fades to the title's still: never a cut.
      endPreview('curtain', { fadeToStill: true });
    },
    onGone: () => rereadHome(),
  });
  const panel = createPanel(front, { geometry: g });
  const filmstrip = createFilmstrip(front, { geometry: g, onGone: () => rereadHome() });
  const rail = createRail(front, {
    geometry: g,
    onIntent: (tile) => focusElement(tile, { reveal: false, source: 'pointer', follow: false }) && trackAnchor(tile),
    onWheelRow: (direction) => wheelRow(direction),
    onTile: {
      play: (item, row) => playFor(item, row)(),
      menu: (item, row, anchor) => menuFor(item, row, anchor),
      poke: () => clock.poke(),
    },
  });

  function dockHeight() {
    return parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--dock-h')) || 0;
  }

  function trackAnchor(tile) {
    const controller = rail.trackFor(tile.closest('.rail-row')?.dataset.rowId);
    controller?.anchorAt(controller.indexOf(tile));
    return true;
  }

  function applyGeometry() {
    const vars = {
      '--g-gutter': g.gutter, '--g-topbar': g.topbar, '--g-panel-w': g.panel.w,
      '--g-title-y': g.title.y, '--g-title-w': g.title.w, '--g-title-h': g.title.h,
      '--g-facts-y': g.facts.y, '--g-facts-fs': g.facts.fs, '--g-facts-lh': g.facts.lh,
      '--g-reason-y': g.reason.y, '--g-reason-fs': g.reason.fs, '--g-reason-lh': g.reason.lh,
      '--g-progress-y': g.progress.y, '--g-progress-w': g.progress.w, '--g-timeline-w': g.timeline,
      '--g-overview-y': g.overview.y, '--g-overview-fs': g.overview.fs, '--g-overview-lh': g.overview.lh,
      '--g-people-y': g.people.y, '--g-people-fs': g.people.fs, '--g-people-lh': g.people.lh,
      '--g-actions-y': g.actions.y, '--g-actions-h': g.actions.h, '--g-action-icon': g.actions.icon,
      '--g-rail-y': g.rail.y, '--g-stage-bottom': g.stageBottom, '--g-art-w': g.art.w, '--g-collapse': g.collapse,
    };
    for (const [name, value] of Object.entries(vars)) stageRoot.style.setProperty(name, `${value}px`);
    stageRoot.toggleAttribute('data-no-people', !g.people.shown);
    stageRoot.toggleAttribute('data-no-lower', !g.progress.shown);
    stageRoot.toggleAttribute('data-no-actions', !g.actions.shown);
    ambient.resize(g.width, g.height);
  }
  applyGeometry();

  // ---- The IntentClock: one timer, rAF-aligned ----
  let wakeTimer = 0;
  const clock = createIntentClock({
    wake: (at) => {
      clearTimeout(wakeTimer);
      wakeTimer = setTimeout(() => requestAnimationFrame(() => clock.tick()), Math.max(0, at - performance.now()));
    },
    onBeat: (beat, info) => onBeat(beat, info),
  });

  // ---- Models ----
  function rowById(id) {
    return rows.find((row) => row.id === id) ?? null;
  }

  /** Detail data already in the store (a detail page visited, a Trailer key fetched): never fetched for Home. */
  function evidenceOf(item) {
    if (!item || item.type === 'track') return null;
    return store.item(item.id).peek() ?? null;
  }

  function colorsOf(item) {
    const colors = titleColors(item?.artwork?.colors ?? item?.grandparent?.artwork?.colors ?? item?.parent?.artwork?.colors);
    // No artwork colours (a title with no artwork at all): the title's own tile hue lights the field, never the anonymous brand field.
    return colors.brand && item ? hueColors(titleHue(itemTitle(item))) : colors;
  }

  /**
   * What the stage shows for a title: backdrop → poster plate → nothing; albums: the cover. A title with no artwork
   * at all gets the colour field in the title's own hue with the panel's display-type title over it: a large
   * title-less plate there read as a broken poster, and nothing on the stage can then name the
   * previous title under the new one.
   */
  function pictureOf(item, row) {
    if (!item) return { mode: 'none', path: null };
    if (row?.kind === 'squares' || item.type === 'album' || item.type === 'artist') {
      const cover = pickArtwork(item, 'square');
      return cover ? { mode: 'cover', path: cover } : { mode: 'none', path: null };
    }
    // Continue: where you stopped (resume frame → episode still → backdrop), else the poster plate below. A resume frame
    // too small for this stage (≤ 1920 wide on a 4K-density screen) leaves the stage to the title's own picture.
    const boxWidth = g.art.w * (globalThis.devicePixelRatio || 1);
    const pickup = row?.kind === 'continue' ? pickupPicture(item, userState.of(item), { boxWidth }) : null;
    if (pickup) return { mode: 'backdrop', path: pickup.path, width: pickup.width };
    // Textless first: the panel names the title, so a burned-in title would say it twice.
    const backdrop = stageBackdrop(item);
    if (backdrop) return { mode: 'backdrop', path: backdrop.path, width: backdrop.width };
    const poster = pickArtwork(item, 'poster');
    if (poster) return { mode: 'plate', path: poster };
    return { mode: 'none', path: null };
  }

  function actionsFor(item, row, evidence) {
    const state = userState.of(item);
    const list = [];
    const kind = row?.kind;
    if (kind === 'squares' || item.type === 'album' || item.type === 'artist') {
      list.push({ id: 'play', label: 'Play', icon: 'play', primary: true, onSelect: () => playMusic(item) });
      list.push({ id: 'shuffle', label: 'Shuffle', icon: 'shuffle', onSelect: () => playMusic(item, { shuffle: true }) });
      const href = hrefFor(item);
      if (href) list.push({ id: 'details', label: 'Open', icon: 'info', onSelect: () => ctx.navigate(href.slice(1)) });
      return list;
    }
    list.push({ id: 'play', label: playLabel(item, state), icon: 'play', primary: true, onSelect: playFor(item, row) });
    const href = hrefFor(item);
    if (href) list.push({ id: 'details', label: 'Details', icon: 'info', onSelect: () => ctx.navigate(href.slice(1)) });
    if (item.type !== 'episode') {
      const listed = Boolean(state?.inMyList);
      list.push({ id: 'list', label: null, aria: listed ? 'Remove from My List' : 'Add to My List', icon: listed ? 'check' : 'plus', pressed: listed, onSelect: () => toggleMyList(item) });
    }
    // Trailer: the card says one exists (hasTrailer); its YouTube key is the one thing Home asks /items/{id} for.
    const key = trailerKey(evidence?.trailers);
    if (key || item.hasTrailer) list.push({ id: 'trailer', label: 'Trailer', icon: 'film', onSelect: () => openTrailer(item, key) });
    // Reduced motion never autoplays: a preview becomes something you ask for.
    if (reducedMotion() && row?.kind !== 'continue' && PREVIEW_PATH.test(item.previewUrl ?? '') && uiPrefs.get('homePreviews') !== 'off') {
      list.push({ id: 'preview', label: 'Play preview', icon: 'play', onSelect: () => playPreviewNow(item) });
    }
    return list;
  }

  /** "Resume" / "Play", a show's next episode ("Resume S2 E4", "Play S1 E2"), else the server's playTarget label. */
  function playLabel(item, state) {
    const next = item.type === 'show' ? item.nextEpisode : null;
    if (next?.id) {
      const code = episodeCode(next.parentIndex, next.index, { separator: ' ' });
      return `${inProgress(userState.of(next)) ? 'Resume' : 'Play'}${code ? ` ${code}` : ''}`;
    }
    return item.playTarget?.label ?? (inProgress(state) ? 'Resume' : 'Play');
  }

  /** A show's next episode (on the card) as an item the player can title: the show is its grandparent. */
  function episodeOf(show) {
    const next = show.nextEpisode;
    return { ...next, type: 'episode', userState: userState.of(next) ?? next.userState, grandparent: { id: show.id, type: 'show', title: show.title, artwork: show.artwork } };
  }

  /** Play for a tile / the panel: Continue resumes; a show plays its next episode (no fetch); Spotlight its playTarget. */
  function playFor(item, row) {
    return () => {
      if (row?.kind === 'squares' || item.type === 'album' || item.type === 'artist') return playMusic(item);
      if (item.type === 'show' && item.nextEpisode?.id) return play({ itemId: item.nextEpisode.id }, episodeOf(item));
      if (item.playTarget) return play(item.playTarget, item);
      if (item.type === 'movie' || item.type === 'episode') return play({ itemId: item.id }, item);
      return playItem(item);
    };
  }

  /**
   * Trailer from the panel: the key from the store, else one /items/{id} request (the only one Home makes). The card
   * only says a trailer exists (hasTrailer); when the detail has no playable one, the press says so instead of doing
   * nothing.
   */
  async function openTrailer(item, known) {
    let key = known;
    if (!key) {
      try {
        key = trailerKey((await store.item(item.id).load())?.trailers);
      } catch {
        key = null;
      }
    }
    if (!alive) return;
    if (key) openTrailerOverlay({ key, title: item.title });
    else toast('No trailer for this title', { kind: 'info', id: 'home-trailer' });
  }

  function menuFor(item, row, anchor) {
    if (item.type === 'album') return openAlbumMenu(item, anchor);
    if (row?.kind === 'continue') {
      return openItemMenu(item, anchor, {
        continueRow: true, details: true, list: item.type !== 'episode',
        onPlay: (_target, menuItem) => play({ itemId: menuItem.id }, menuItem),
        onContinueChange: (changed, removed) => {
          if (removed) hidden.add(changed.id);
          else hidden.delete(changed.id);
          draw(resource.peek());
        },
      });
    }
    // Play from the menu: a show's next episode straight from the card (no fetch), like the panel's Play.
    return openItemMenu(item, anchor, { details: true, onPlay: (_target, menuItem) => playFor(menuItem, row)() });
  }

  // The title model, made once per tile and kept while what it is made from stays the same: the item and row objects, the
  // user state, the evidence, the minute ("ends 10:42 PM"), the geometry and the motion / preview settings the actions
  // read. Walking back and forth over a row re-made every model on every key (measured: ≈ 11 % of the handler).
  const models = createModelMemo(); // `${row id}:${item id}` → the stage model (home-model.js: what invalidates it)
  function modelFor(item, row, evidence = evidenceOf(item)) {
    const inputs = modelInputs({ item, row, state: userState.of(item), evidence, geometry: g, reducedMotion: reducedMotion(), previews: uiPrefs.get('homePreviews') });
    return models.get(`${row?.id}:${item.id}`, inputs, () => makeModel(item, row, evidence));
  }

  function makeModel(item, row, evidence) {
    const state = userState.of(item);
    const now = new Date();
    const title = itemTitle(item);
    const parts = factsParts(item, { state, evidence, now });
    const facts = fitFacts(parts, g.panel.w, panel.measure);
    const reason = reasonFor(item, { row, state, now });
    const duration = playedSeconds(item, state);
    const progress = inProgress(state) ? progressFraction(state.positionSeconds, duration) : 0;
    const timeline = progress > 0 ? stageTimeline(item, state, row?.kind) : null;
    return {
      id: item.id,
      key: `${row?.id}:${item.id}`,
      rowKind: row?.kind ?? null,
      title,
      titleSize: titleSize(title.length, g.title.fs),
      // A title that has a logo shows it (as on the TV), dark ink or not.
      logoPath: pickArtwork(item, 'logo'),
      facts,
      reason,
      progress,
      timeline,
      ticks: timeline ? chapterTicks(item, duration) : [],
      overview: overviewOf(item, evidence),
      people: peopleLine(item, evidence),
      actions: actionsFor(item, row, evidence),
    };
  }

  /** The See all tile: the row stays the subject's frame; the panel names the destination. */
  function seeAllModel(row) {
    return {
      id: `${row.id}:see-all`, key: `${row.id}:see-all`, rowKind: row.kind, title: row.title,
      titleSize: titleSize(row.title.length, g.title.fs), logoPath: null,
      facts: [{ kind: 'count', text: `${row.items.length}+ titles` }], reason: { kind: 'seeAll', text: 'See everything in this row' },
      progress: 0, timeline: null, overview: '', people: '',
      actions: [{ id: 'details', label: 'See all', icon: 'arrow-right', primary: true, onSelect: () => ctx.navigate(row.href.slice(1)) }],
    };
  }

  // The described tile is remembered, so a move touches two attributes instead of querying every tile. After a
  // key it is written in the frame's own callbacks (afterKey), before that frame's lifecycle: the accessibility tree is
  // serialized at the end of the same lifecycle as the focus change, so a screen reader still reads them together.
  let describedTile = null;
  function describe(model, tile) {
    const text = [model.facts.map((part) => part.text).join(', '), model.reason?.text].filter(Boolean).join('. ');
    if (description.textContent !== text) description.textContent = text;
    if (describedTile !== tile) {
      describedTile?.removeAttribute('aria-describedby');
      tile?.setAttribute('aria-describedby', 'stage-desc');
      describedTile = tile ?? null;
    }
  }

  // ---- Subject (the title the stage describes) ----
  function subjectFromTile(tile, { source = 'key', repeat = false, landingVisit = false } = {}) {
    const section = tile.closest('.rail-row');
    const row = rowById(section?.dataset.rowId);
    if (!row) return;
    const rowIndex = rail.rowIndexOf(tile);
    if (rowIndex !== rail.active) {
      // Under a held Up/Down (6 rows/s) the arriving row hops into the active slot (a short settle, never rising from
      // below the window), so its lit tile is on screen in the move's own frame.
      rail.setActive(rowIndex, { instant: source === 'restore' || !settled, hop: repeat });
      panel.actionsZone.dataset.focusDown = `rail:${row.id}`;
    }
    if (subject?.tile === tile) {
      rail.setSubject(tile, { instant: source !== 'key' && source !== 'pointer' });
      return;
    }
    const seeAll = tile.classList.contains('tile--more');
    const item = seeAll ? null : row.items.find((entry) => String(entry.id) === tile.dataset.itemId) ?? null;
    rail.setSubject(tile, { instant: source === 'restore' || !settled });
    const picture = pictureOf(item, row);
    const preview = Boolean(item && row.kind !== 'continue' && PREVIEW_PATH.test(item.previewUrl ?? '') && previewsAllowed() && !previewed.has(item.id));
    const previous = subject;
    subject = {
      rowId: row.id, row, item, tile, seeAll, picture, preview,
      colors: item ? colorsOf(item) : previous?.colors ?? titleColors(null),
      direction: directionFrom(previous, row.id, tile),
      model: seeAll ? seeAllModel(row) : modelFor(item, row),
    };
    stageRoot.dataset.currentId = item ? String(item.id) : '';
    stageRoot.dataset.currentRow = row.id;
    panel.collapse(!seeAll && !rowHasReasons(row));
    evidenceAbort?.abort();
    evidenceAbort = null;
    // The clock fires Glance synchronously inside change(): the subject carries its generation first.
    subject.gen = clock.generation + 1;
    clock.change({ id: item?.id ?? `${row.id}:see-all`, source, preview, tv: isTv(), landing: landingVisit, repeat });
  }

  // Reason and progress slots, per row: a row in which no title has a reason line or
  // progress closes both slots for all its titles, so the panel has no hole and nothing moves between titles.
  const rowSlots = new Map(); // row id → true when some title in the row has a reason or progress
  function rowHasReasons(row) {
    if (!row) return true;
    if (!rowSlots.has(row.id)) {
      const now = new Date();
      rowSlots.set(row.id, row.kind === 'continue' || row.items.some((item) => {
        const state = userState.of(item);
        return Boolean(reasonFor(item, { row, state, now })) || inProgress(state);
      }));
    }
    return rowSlots.get(row.id);
  }

  function directionFrom(previous, rowId, tile) {
    if (!previous) return null;
    if (previous.rowId !== rowId) return rail.rowIndexOf(tile) > rail.rowIndexOf(previous.tile) ? 'down' : 'up';
    const a = Number(previous.tile.closest('.rail-item')?.dataset.index);
    const b = Number(tile.closest('.rail-item')?.dataset.index);
    return b > a ? 'right' : b < a ? 'left' : null;
  }

  const previewsAllowed = () => uiPrefs.get('homePreviews') !== 'off' && !reducedMotion() && !stage.preview.disabled;

  // ---- Beats ----
  function mark(beat, info) {
    try {
      performance.mark(`stage:${beat}`, { detail: { gen: info.gen, itemId: info.id } });
    } catch { /* best effort */ }
  }

  function setState(state) {
    if (stageRoot.dataset.stageState !== state) stageRoot.dataset.stageState = state;
  }

  function isCurrentGen(gen) {
    return () => subject?.gen === gen && alive;
  }

  function onBeat(beat, info) {
    const current = subject;
    if (!current || (info.gen !== current.gen && beat !== 'interrupt' && beat !== 'curtain')) return;
    mark(beat, info);
    switch (beat) {
      case 'glance': return glance(current, info);
      case 'travel': return travel(current);
      case 'travel-end': return travelEnd(current);
      case 'consider': return consider(current);
      case 'settle': return settle(current);
      case 'warm': return current.item?.previewUrl && stage.preview.warm(current.item.previewUrl);
      case 'taste': return taste(current);
      case 'interrupt':
      case 'curtain': return endPreview(beat);
      default: return null;
    }
  }

  // ---- The key's task holds only what the key's frame must show: data-current (the engine), the panel's words and the
  // springs' new targets. The rest of a Glance or a Travel step (the colour queue, the description, hints, the travel
  // label, a warm picture's swap) runs in that frame's own callbacks — the same frame on screen, out of the key's
  // event processing. One slot: a newer step replaces a pending one (the newest wins).
  let afterKeyFrame = 0;
  let afterKeyWork = null;
  function afterKey(work) {
    afterKeyWork = work;
    if (afterKeyFrame) return;
    afterKeyFrame = requestAnimationFrame(() => {
      afterKeyFrame = 0;
      const run = afterKeyWork;
      afterKeyWork = null;
      if (alive) run?.();
    });
  }
  /** The pending step's work, now (a beat that needs its result in this task: Consider on landing or restore). */
  function flushAfterKey() {
    if (!afterKeyFrame) return;
    cancelAnimationFrame(afterKeyFrame);
    afterKeyFrame = 0;
    const run = afterKeyWork;
    afterKeyWork = null;
    run?.();
  }

  /**
   * The title's colour: the reason's accent and the tile's light now; the colour field behind the picture with the picture
   * (`field: false` leaves it for fieldWith, so field and picture change together, never the field first).
   */
  function paint(current, { instant = false, field = true } = {}) {
    panel.tint(current.colors.accent); // on the one slot that uses it: an inherited property on the stage root restyled ~950 elements per key
    if (field) ambient.set(current.colors, { instant });
    rail.light(current.colors, { instant });
  }

  /** The field takes the title's colour as its picture comes in (or as a late picture's hold dips): one change. */
  function fieldWith(current) {
    if (current.fielded) return;
    current.fielded = true;
    ambient.set(current.colors);
  }

  function glance(current, info) {
    setState('glance');
    stopPreviewNow();
    panel.quiet(false);
    panel.glance(current.model, { logoWarm: Boolean(current.model.logoPath) && panel.isLogoWarm(current.model.logoPath) });
    const instant = info.source === 'restore' || !settled;
    // Decided now (the clock's rhythm is the key's), applied in the frame.
    const warm = !current.seeAll && stage.isWarm(current.picture.mode, current.picture.path, current.picture.width) && !clock.inRhythm;
    afterKey(() => {
      if (subject !== current) return; // a newer title took the stage before this frame: its own step paints it
      filmstrip.hide();
      rail.travel(null);
      rail.deepen(false);
      rail.hints(null);
      describe(current.model, current.tile);
      // A picture still to come: the field waits for it (fieldWith). Otherwise (warm, restored, none to show) now.
      const later = !instant && !warm && !current.seeAll && current.picture.mode !== 'none';
      paint(current, { instant, field: !later });
      if (!later) current.fielded = true;
      if (warm) {
        clearTimeout(dipTimer);
        stage.dip(false);
        stage.show({ ...current.picture, gen: current.gen, id: current.item?.id, direction: current.direction, warm: true, isCurrent: isCurrentGen(current.gen) });
      } else {
        holdPicture(current);
      }
    });
    if (info.landing || info.source === 'restore') {
      flushAfterKey();
      consider(current);
    }
  }

  /**
   * The previous title's picture is held until the new one is decoded, then crossfades straight to it. It dips to 55 %
   * (the stale-field rule) only when the new one is late — DIP_LATE_MS after the step (`late`) — or at once while
   * travelling and when a preview was on screen. The colour fields of titles without artwork carry no words, so they
   * hold like any picture and the stage never goes black while you travel through titles without artwork.
   */
  function holdPicture(current) {
    clearTimeout(dipTimer);
    if (!stage.showing) {
      if (current) fieldWith(current);
      return;
    }
    // Nothing darkens the picture: it stays as it is and dissolves straight into the new one. A picture that is late
    // (DIP_LATE_MS) still brings the title's colour to the field, so the stage never looks stuck.
    dipTimer = setTimeout(() => {
      if (!alive || subject !== current || current.pictured) return;
      fieldWith(current);
    }, DIP_LATE_MS);
  }


  function travel(current) {
    setState('travel');
    stopPreviewNow();
    panel.quiet(true);
    const year = current.item?.year ? ` · ${current.item.year}` : '';
    const label = current.seeAll ? `See all: ${current.row.title}` : `${current.model.title}${year}`;
    afterKey(() => {
      if (subject !== current) return;
      filmstrip.hide();
      rail.deepen(false);
      rail.hints(null);
      rail.travel(label);
      describe(current.model, current.tile);
      paint(current);
      current.fielded = true;
      holdPicture(current);
    });
  }

  function travelEnd(current) {
    flushAfterKey();
    rail.travel(null);
    panel.quiet(false);
    panel.glance(current.model, { logoWarm: Boolean(current.model.logoPath) && panel.isLogoWarm(current.model.logoPath) });
    setState('glance');
  }

  function consider(current) {
    if (current.considered) return;
    current.considered = true;
    setState('consider');
    const { item, row, gen } = current;
    if (!item) return;
    const isCurrent = isCurrentGen(gen);
    // Evidence (premise, people, trailer): on the card itself, so nothing is fetched. Albums use their detail
    // only when it is already cached. Only an older server's cards (no evidence) ask /items/{id}, once per pause.
    const cached = evidenceOf(item);
    const fill = (evidence) => {
      if (!isCurrent()) return;
      current.model = modelFor(item, row, evidence);
      panel.consider(current.model, { isCurrent });
      describe(current.model, current.tile);
    };
    const legacy = !hasEvidence(item) && !cached && item.type !== 'track' && item.type !== 'album' && item.type !== 'artist';
    if (!legacy) fill(cached);
    else {
      if (item.overview) fill(null);
      evidenceAbort = new AbortController();
      store.item(item.id).load({ signal: evidenceAbort.signal }).then(fill, (error) => {
        if (!isAbortError(error)) fill(null);
      });
    }
    // The picture, decoded before the swap, with a directional settle; the dip lifts with it. After a desktop key
    // it decodes now but swaps no sooner than PICTURE_FLOOR_MS after the key-up (a tapping rhythm never swaps).
    const showPicture = () => stage.show({ ...current.picture, gen, id: item.id, direction: current.direction, isCurrent }).then((swapped) => {
      if (!swapped || !isCurrent()) return;
      current.pictured = true;
      clearTimeout(dipTimer);
      stage.dip(false);
      fieldWith(current); // the field with the picture: one change
    });
    const wait = clock.subject?.source === 'key' && !isTv() ? PICTURE_FLOOR_MS - (performance.now() - lastKeyUpAt) : 0;
    if (wait > 0) {
      stage.warmUp(current.picture.mode, current.picture.path, current.picture.width);
      setTimeout(() => {
        if (alive && isCurrent()) showPicture();
      }, wait);
    } else {
      showPicture();
    }
    // Neighbours: ±1 backdrops at low priority (no decode), ±3 logos.
    const index = row.items.indexOf(item);
    const near = [row.items[index - 1], row.items[index + 1]].filter(Boolean);
    stage.prefetch(near.map((entry) => pictureOf(entry, row)));
    panel.prefetchLogos(row.items.slice(Math.max(0, index - 3), index + 4).map((entry) => pickArtwork(entry, 'logo')).filter(Boolean));
    // The rows above and below, ahead too: a row change lands with its title's logo decoded (never its name first and
    // the logo crossfading over it a moment later).
    const here = rows.indexOf(row);
    for (const next of [rows[here - 1], rows[here + 1]]) {
      if (next) panel.prefetchLogos(next.items.slice(0, 8).map((entry) => pickArtwork(entry, 'logo')).filter(Boolean));
    }
  }

  function hintText(row) {
    const primary = row?.kind === 'continue' ? 'Resume' : row?.kind === 'squares' ? 'Open' : 'Details';
    if (isTv()) return `OK ${primary} · ▶ Play · hold OK More`;
    const names = keyNames(session.current.platform);
    return `${names.enter} ${primary} · ${names.space} Play · ${names.menu} More`;
  }

  function settle(current) {
    setState('settle');
    stage.hold(false);
    rail.deepen(true);
    const strip = showFilmstrip(current);
    // The preview's poster (its frame 0) decodes now, so Taste can turn the still into motion without a jump.
    if (current.preview) stage.preview.prepare(current.item?.previewPoster ?? null);
    // The key hints share the strip's corner: with "Previously" up they stay away (two small grey lines stacked).
    if (!strip && root().dataset.input !== 'pointer' && !rail.element.hasAttribute('data-focus-away')) rail.hints(hintText(current.row));
    stage.drift(true, { sign: Number(current.item?.id ?? 0) % 2 ? 1 : -1 });
    // Storyboard: with more than one textless still, the living still walks through them (never on Continue,
    // whose picture is where you stopped; never while a preview is due).
    if (current.item && current.row.kind !== 'continue' && current.picture.mode === 'backdrop' && !current.preview) {
      const stills = stageStoryboard(current.item);
      if (stills.length > 1) stage.storyboard(stills, { gen: current.gen, id: current.item.id, isCurrent: isCurrentGen(current.gen) });
    }
  }

  /**
   * "Previously" on a Continue title with a trickplay reference: five frames ending at the stop (pointer: resume there).
   * Never in TV mode (a pointer shortcut the remote can't reach). Returns whether a strip is on its way. While the stage is
   * frozen (hidden, blurred, or the player open) the strip is not rebuilt — no fetch, decode or swap: it is marked
   * stale and the thaw shows it once, with the stop it has then (before this, behind the player every progress write of
   * the title playing rebuilt it, 6 times in 3.7 s after a PIN unlock, each with new <img> loads of a sheet). The thaw
   * swaps it, and the picture, without a fade (`instant`): the viewer who looks back finds Home current, with nothing
   * fading in front of them; a strip already on screen always swaps its frames in place, and is not
   * rebuilt at all for a state that draws the same strip (filmstripKey: the server's echo of a stop already shown).
   */
  function showFilmstrip(current, { instant = false } = {}) {
    const { item, row } = current;
    const strip = item && row?.kind === 'continue' && !isTv() && g.filmstrip.shown
      ? pickupFilmstrip(item, userState.of(item), { count: g.filmstrip.count }) : null;
    if (!strip) {
      current.filmstripStale = false;
      filmstrip.hide({ instant: true });
      return false;
    }
    if (clock.frozen) {
      current.filmstripStale = true;
      return true;
    }
    current.filmstripStale = false;
    const key = filmstripKey(item, strip);
    filmstrip.show({ key, ...strip, onPick: (at) => play({ itemId: item.id, startPositionSeconds: at }, item) }, { isCurrent: isCurrentGen(current.gen), instant });
    return true;
  }

  /**
   * A Continue title's picture changed under it (a resume frame arrived, or went with an old position): the stage
   * follows, never while frozen (hidden, blurred, the player open); the thaw shows what changed meanwhile (`stale`), in
   * one frame (`instant`: no crossfade in front of the viewer who just looked back).
   */
  function refreshPicture(current, { stale = false, instant = false } = {}) {
    const picture = pictureOf(current.item, current.row);
    const same = picture.mode === current.picture.mode && picture.path === current.picture.path;
    if (same && !(stale && current.pictureStale)) return;
    current.picture = picture;
    if (!current.considered) return; // Consider will show it
    if (clock.frozen) {
      current.pictureStale = true;
      return;
    }
    current.pictureStale = false;
    stage.show({ ...picture, gen: current.gen, id: current.item?.id, isCurrent: isCurrentGen(current.gen), instant });
  }

  // A picture, sheet or clip that is gone (404): /home again (conditional, cheap), at most every 30 s — never while the
  // player is open (Home is frozen; closing it reads /home anyway).
  let rereadAt = -Infinity;
  function rereadHome() {
    if (!alive || root().hasAttribute('data-player-open') || performance.now() - rereadAt < GONE_REREAD_MS) return;
    rereadAt = performance.now();
    resource.revalidate();
  }

  function taste(current) {
    if (!current.preview || !previewsAllowed() || clock.frozen) return;
    setState('taste');
    previewed.add(current.item.id);
    if (!stage.preview.play(current.gen, isCurrentGen(current.gen))) return;
    stepBack(true);
    rail.hints(null);
  }

  /** "Play preview" (reduced motion): the same muted clip, started by the user, stopped by any input. */
  function playPreviewNow(item) {
    if (!subject || subject.item?.id !== item.id || !stage.preview.warm(item.previewUrl)) return;
    previewed.add(item.id);
    if (stage.preview.play(subject.gen, isCurrentGen(subject.gen))) stepBack(true);
  }

  /**
   * The panel, the rail and the top bar step back for the clip, and the chip says what plays: "Preview · 0:12
   * left · muted", counted down every second once the clip shows. Leaving (`on` false) without a key (`ease`) they come
   * back over the same 300 ms; a key's Glance brings them back at once (`cancel`: a return still running ends too).
   * Taste is left once per preview: the clock's own interrupt / curtain beat that follows finds nothing more to do.
   */
  let chipTimer = 0;
  let stageReturn = 0;
  ctx.onCleanup(() => {
    clearInterval(chipTimer);
    clearTimeout(stageReturn);
  });
  function stepBack(on, { ease = false, cancel = false } = {}) {
    const tasting = root().hasAttribute('data-stage-taste');
    panel.stepBack(on, { ease, cancel });
    rail.stepBack(on, { ease, cancel });
    if (on || tasting || cancel) {
      clearTimeout(stageReturn);
      const returning = !on && tasting && ease;
      if (root().hasAttribute('data-stage-return') !== returning) root().toggleAttribute('data-stage-return', returning);
      if (returning) stageReturn = setTimeout(() => root().removeAttribute('data-stage-return'), 320);
    }
    if (tasting !== on) root().toggleAttribute('data-stage-taste', on);
    clearInterval(chipTimer);
    chipTimer = 0;
    if (!on) {
      if (tasting) panel.previewChip(null);
      return;
    }
    const tick = () => {
      if (!alive || !root().hasAttribute('data-stage-taste')) return;
      const left = stage.preview.remaining;
      panel.previewChip(stage.preview.active ? `Preview · ${left === null ? '' : `${formatClock(left)} left · `}muted` : null);
    };
    tick();
    chipTimer = setInterval(tick, 1000);
  }

  /** An input stops the preview: a pointer eases the stage back (`ease`), a key (the default) brings it back at once. */
  function stopPreviewNow({ ease = false } = {}) {
    const tasting = stage.preview.active || root().hasAttribute('data-stage-taste');
    stage.preview.stop({ ease });
    stepBack(false, { ease, cancel: !ease });
    if (tasting) clock.interrupt(); // its 'interrupt' beat (endPreview) finds the stage already back
  }

  /** The clip ended or reached its limit (`fadeToStill`: a 600 ms curtain to the title's still), or Home froze. */
  function endPreview(beat, { fadeToStill = false } = {}) {
    stage.preview.stop({ curtain: fadeToStill });
    stepBack(false, { ease: beat === 'curtain' });
    if (beat === 'curtain') clock.curtain(); // its 'curtain' beat comes back here with nothing left to stop
    if (subject) setState('settle');
  }

  // ---- Focus: which part of Home holds it ----
  // Once per focus change: the engine's highlight change (onCurrentChange) syncs at once; a focus change the engine does
  // not report (pointer modality: a click, a restore) is picked up a microtask after its focusin (before this, a key ran
  // it twice, from focusin and from the highlight change).
  let focusAreaDirty = false;
  function syncFocusArea() {
    focusAreaDirty = false;
    const active = document.activeElement;
    const area = active?.closest?.('.rail') ? 'rail' : active?.closest?.('.stage-actions') ? 'actions' : active?.closest?.('.app-chrome') ? 'topbar' : 'none';
    if (root().dataset.homeFocus !== area) root().dataset.homeFocus = area;
    const away = (area === 'actions' || area === 'topbar') && currentElement() === active;
    rail.setFocusAway(away);
    if (away) rail.hints(null);
  }

  // The engine reports every highlight change with its source (key / pointer / restore / program), in the same
  // task as the input: that is the Glance frame. DOM focus that arrives without a highlight (pointer modality:
  // initial focus, a restore, a click) is picked up a microtask later.
  let lastKeyRepeat = false;
  let lastKeyUpAt = -Infinity;
  const isTile = (element) => Boolean(element?.classList?.contains('tile') && rail.element.contains(element));
  ctx.onCleanup(onCurrentChange((element, _previous, source) => {
    if (isTile(element)) subjectFromTile(element, { source, repeat: source === 'key' && lastKeyRepeat });
    syncFocusArea();
  }));
  ctx.listen(stageRoot, 'focusin', (event) => {
    const tile = event.target.closest?.('.tile');
    if (!isTile(tile)) return;
    queueMicrotask(() => {
      if (alive && document.activeElement === tile && subject?.tile !== tile) subjectFromTile(tile, { source: 'program' });
    });
  });
  ctx.listen(document, 'focusin', () => {
    if (focusAreaDirty) return;
    focusAreaDirty = true;
    queueMicrotask(() => {
      if (focusAreaDirty && alive) syncFocusArea();
    });
  });

  // Keys feed the clock (held-key dwell, travel) before the scheduler commits the move.
  // The living still holds from a key until Settle: no long compositor animation under the key's frame. The pause is made
  // in that frame's own callbacks, not in the key's task: pausing the drift there left the style dirty for the engine's
  // focus() to flush (a forced style recalc inside the key).
  let holdFrame = 0;
  ctx.onCleanup(() => cancelAnimationFrame(holdFrame));
  ctx.listen(window, 'keydown', (event) => {
    if (event.key.startsWith('Arrow')) {
      lastKeyRepeat = event.repeat;
      if (!holdFrame) {
        holdFrame = requestAnimationFrame(() => {
          holdFrame = 0;
          if (alive) stage.hold(true);
        });
      }
      clock.keyDown();
    }
    if (subject && root().hasAttribute('data-stage-taste') && event.key !== 'Shift') stopPreviewNow();
  }, { capture: true });
  ctx.listen(window, 'keyup', (event) => {
    if (event.key.startsWith('Arrow')) {
      lastKeyUpAt = performance.now();
      lastKeyRepeat = false;
      clock.keyUp();
      // A key that left the title as it was (Up into the panel, a failed move): no new Settle will come to resume
      // the living still, so it resumes here (a hold still waiting for its frame is dropped).
      if (stageRoot.dataset.stageState === 'settle' || stageRoot.dataset.stageState === 'taste') {
        cancelAnimationFrame(holdFrame);
        holdFrame = 0;
        stage.hold(false);
      }
    }
  }, { capture: true });
  // Pointer interrupt: while a preview plays, the pointer may wander over its title's tile and the stage (its words, its
  // buttons, its picture); moving onto another tile or up to the top bar, leaving the window, a click or the wheel stops it.
  ctx.listen(window, 'pointermove', (event) => {
    if (!root().hasAttribute('data-stage-taste')) return;
    const over = event.target;
    const tile = over?.closest?.('.tile');
    if ((tile && tile !== subject?.tile) || over?.closest?.('.app-chrome')) stopPreviewNow({ ease: true });
  }, { passive: true });
  ctx.listen(document.documentElement, 'pointerleave', () => {
    if (root().hasAttribute('data-stage-taste')) stopPreviewNow({ ease: true });
  }, { passive: true });
  ctx.listen(window, 'pointerdown', () => stopPreviewNow({ ease: true }), { passive: true, capture: true });
  // The wheel steps rows anywhere on Home — over the title and its buttons as over the rows (the stage's front layer lets
  // the pointer through, so the stage itself listens).
  ctx.listen(stageRoot, 'wheel', (event) => rail.wheel(event), { passive: false });
  ctx.listen(window, 'wheel', () => stopPreviewNow({ ease: true }), { passive: true, capture: true });
  // The remote's Play key plays the current title from anywhere on Home when nothing else is playing.
  ctx.listen(window, 'keydown', (event) => {
    if (event.defaultPrevented || media.active) return;
    if ((event.key === 'MediaPlayPause' || event.key === 'MediaPlay' || event.key === 'PlayPause') && subject?.item) {
      event.preventDefault();
      playFor(subject.item, subject.row)();
    }
  });

  // ---- Freeze: hidden, blurred, player open ----
  // The whole stage — picture, strip, preview — is frozen while any of them holds: nothing fetched, decoded or swapped.
  // The thaw brings what changed meanwhile in one frame, picture and strip alike, without a fade.
  const freeze = (reason, on) => {
    if (on) clock.freeze(reason);
    else clock.thaw(reason);
    stage.freeze(clock.frozen);
    if (on) endPreview('interrupt');
    if (!on && !clock.frozen && subject?.pictureStale) refreshPicture(subject, { stale: true, instant: true });
    if (!on && !clock.frozen && subject?.filmstripStale && stageRoot.dataset.stageState === 'settle') showFilmstrip(subject, { instant: true });
  };
  ctx.listen(document, 'visibilitychange', () => freeze('hidden', document.hidden));
  ctx.listen(window, 'blur', () => freeze('blur', true));
  ctx.listen(window, 'focus', () => freeze('blur', false));
  if (document.hidden) freeze('hidden', true);
  let playerOpen = root().hasAttribute('data-player-open');
  // Under the player /home is not read for an invalidation (an in-player PIN unlock's revalidateAll, items / library changes):
  // the close reads it anyway, and a user-state change still reads it — one read, not the unlock's and then the resumed
  // title's (store.js holdReads).
  let releaseHomeReads = null;
  const holdHomeReads = (on) => {
    if (on) releaseHomeReads ??= resource.holdReads();
    else if (releaseHomeReads) {
      const release = releaseHomeReads;
      releaseHomeReads = null;
      release();
    }
  };
  ctx.onCleanup(() => holdHomeReads(false));
  const htmlWatch = new MutationObserver(() => {
    const open = root().hasAttribute('data-player-open');
    freeze('player', open);
    holdHomeReads(open);
    // Playback ended: Continue, progress and reasons changed on the server; one conditional request (ETag).
    if (playerOpen && !open) resource.revalidate();
    playerOpen = open;
    const dock = dockHeight();
    // TV mode switched while Home is mounted: TV geometry (type sizes, gutters), hints and the top bar follow at once.
    if (dock !== g.dockH || isTv() !== g.tv) {
      relayout({ dock });
      syncFocusArea();
      if (subject && stageRoot.dataset.stageState === 'settle' && (isTv() || root().dataset.input !== 'pointer')) rail.hints(hintText(subject.row));
    }
  });
  htmlWatch.observe(root(), { attributes: true, attributeFilter: ['data-player-open', 'style', 'data-tv'] });
  ctx.onCleanup(() => htmlWatch.disconnect());
  if (root().hasAttribute('data-player-open')) {
    freeze('player', true);
    holdHomeReads(true);
  }

  // ---- Resize / dock ----
  // A relayout (a window resize, the dock in or out, a TV switch) keeps a settled Continue title's "Previously": the strip
  // stays on screen and is shown again at the new geometry in one frame (`instant`; while frozen the thaw does that), or
  // goes where the new geometry or TV mode has none (before this, it stayed hidden until the next title).
  function relayout({ dock = dockHeight() } = {}) {
    const next = homeGeometry({ width: innerWidth, height: innerHeight, tv: isTv(), dockH: dock });
    next.dockH = dock;
    g = next;
    applyGeometry();
    panel.resize(g);
    stage.resize(g);
    rail.resize(g);
    const settled = Boolean(subject?.item) && stageRoot.dataset.stageState === 'settle';
    filmstrip.resize(g, { keep: settled });
    if (subject?.item) {
      subject.model = modelFor(subject.item, subject.row);
      panel.glance(subject.model, { logoWarm: true });
      if (subject.considered) panel.consider(subject.model);
    }
    if (settled) showFilmstrip(subject, { instant: true });
  }
  g.dockH = dockHeight();
  const resize = new ResizeObserver(() => {
    if (Math.abs(innerWidth - g.width) > 0.5 || Math.abs(innerHeight - g.height) > 0.5) relayout();
  });
  resize.observe(stageRoot);
  ctx.onCleanup(() => resize.disconnect());

  // ---- Wheel rows ----
  function wheelRow(direction) {
    const tile = rail.subject;
    if (!tile) return;
    const index = rail.rowIndexOf(tile) + direction;
    const section = rail.rowAt(index);
    if (!section) return;
    const target = section.querySelector('.tile[tabindex="0"]') ?? section.querySelector('.tile');
    if (target) focusElement(target, { reveal: false, source: 'pointer' });
  }

  // ---- Data → rows ----
  function draw(data) {
    if (!data) return;
    rows = homeRows(data, hidden);
    rowSlots.clear();
    models.clear();
    if (!rows.length) {
      stageRoot.dataset.empty = '';
      rail.render([]);
      let holder = front.querySelector('.home-empty');
      if (!holder) {
        holder = document.createElement('div');
        holder.className = 'home-empty';
        front.append(holder);
      }
      render(emptyState({ icon: 'film', title: 'Nothing here yet', body: 'Titles appear on Home as your libraries are scanned and matched.' }), holder);
      return;
    }
    delete stageRoot.dataset.empty;
    front.querySelector('.home-empty')?.remove();
    landing = landingOf(rows);
    rail.render(rows);
    const landingTile = landing ? rail.tile(landing.rowId, landing.itemId) : null;
    for (const element of front.querySelectorAll('.tile[data-autofocus]')) if (element !== landingTile) element.removeAttribute('data-autofocus');
    landingTile?.setAttribute('data-autofocus', '');
    // The subject's tile went away (removed from Continue, gone from the library): its nearest sibling.
    if (subject && !subject.tile.isConnected) {
      const section = rail.rowAt(Math.min(rail.active, rows.length - 1));
      const index = Number(subject.tile.closest?.('.rail-item')?.dataset.index ?? 0);
      const items = [...(section?.querySelectorAll('.tile') ?? [])];
      const next = items[Math.min(index, items.length - 1)] ?? null;
      subject = null;
      if (next) {
        if (front.contains(document.activeElement) || document.activeElement === document.body) focusElement(next, { reveal: false, source: 'restore' });
        else subjectFromTile(next, { source: 'restore' });
      }
    } else if (subject?.item) {
      // Same title, fresher data (user state, /home revalidation): words only, no motion.
      const fresh = subject.row.items.find((item) => item.id === subject.item.id) ?? subject.item;
      subject.row = rowById(subject.rowId) ?? subject.row;
      subject.item = fresh;
      subject.model = modelFor(fresh, subject.row);
      panel.glance(subject.model, { logoWarm: true });
      if (subject.considered) panel.consider(subject.model);
    }
    // Spotlight and the landing title decode ahead, so the first Consider swaps at once.
    if (landing) {
      const row = rowById(landing.rowId);
      const item = row?.items[0];
      if (item) {
        const picture = pictureOf(item, row);
        stage.warmUp(picture.mode, picture.path, picture.width);
      }
    }
  }

  /** The landing (or restored) title is the subject in the first frame Home paints with data. */
  function land() {
    if (subject || !landing) return;
    const restored = ctx.restored?.subjectKey ? front.querySelector(`[data-focus-key="${CSS.escape(ctx.restored.subjectKey)}"]`) : null;
    const tile = restored ?? rail.tile(landing.rowId, landing.itemId);
    if (!tile) return;
    if (ctx.restored?.activeRowId) {
      const index = rows.findIndex((row) => row.id === ctx.restored.activeRowId);
      if (index >= 0) rail.setActive(index, { instant: true });
    }
    subjectFromTile(tile, { source: restored ? 'restore' : 'program', landingVisit: !restored });
    // Back from a detail page: the rail rises back under the stage it left (translate + fade, 240 ms).
    if (restored && !reducedMotion()) {
      rail.element.animate([{ transform: 'translate3d(0, 40px, 0)', opacity: 0 }, { transform: 'none', opacity: 1 }],
        { duration: 240, easing: 'cubic-bezier(0.22, 1, 0.36, 1)' });
    }
  }

  // User state changes (My List, watched, progress) patch the words of the current title.
  ctx.subscribe(userState, (ids) => {
    for (const row of rows) if (row.items.some((item) => ids.has(item.id))) rowSlots.delete(row.id);
    // Continue tiles read the user state (a resume frame, progress): repaint them in place when one of theirs changed.
    if (rows.some((row) => row.kind === 'continue' && row.items.some((item) => ids.has(item.id)))) rail.repaint();
    if (subject?.item && ids.has(subject.item.id)) {
      subject.model = modelFor(subject.item, subject.row);
      panel.actions(subject.model);
      // A reason the title just gained (On your list) opens its row's slots; the words follow.
      panel.collapse(!rowHasReasons(subject.row));
      panel.glance(subject.model, { logoWarm: true });
      if (subject.row?.kind === 'continue') {
        refreshPicture(subject);
        if (stageRoot.dataset.stageState === 'settle') showFilmstrip(subject);
      }
    }
  });
  ctx.listen(rail.element, 'snacks-art-gone', () => rereadHome());

  // An intent to play: Play / Resume RESTING lit on the stage (by the keys or under the pointer) warms the audio path its
  // play would pay for (player/warm-start.js warmAudioIntent: in an idle period); the light moving on lets go of it. A pass through
  // the actions on the way elsewhere (shorter than PLAY_INTENT_MS) asks nothing; browsing the rail never does.
  let audioIntent = null;
  let audioDwell = 0;
  const endAudioIntent = () => {
    clearTimeout(audioDwell);
    audioDwell = 0;
    audioIntent?.();
    audioIntent = null;
  };
  // Play held: lit by the keys (focused) or by the pointer (hovered: hover lights, it does not move focus).
  const playHeld = () => {
    const held = root().dataset.input === 'pointer' ? currentElement() : document.activeElement;
    return held?.dataset?.focusKey === 'home:play';
  };
  const followPlayIntent = () => {
    if (!playHeld()) return endAudioIntent();
    if (audioIntent || audioDwell) return;
    audioDwell = setTimeout(() => {
      audioDwell = 0;
      if (alive && playHeld()) audioIntent = warmAudioIntent();
    }, PLAY_INTENT_MS);
  };
  ctx.listen(panel.actionsZone, 'focusin', followPlayIntent);
  ctx.listen(panel.actionsZone, 'focusout', () => queueMicrotask(() => alive && followPlayIntent()));
  ctx.onCleanup(onCurrentChange(followPlayIntent));
  ctx.onCleanup(endAudioIntent);

  // The first key's zone lists (the subject's row, the rows next to it, the stage actions) are built in an idle moment
  // after Home first paints with data — a launch or a return — not inside that key (there it cost a forced style recalc +
  // layout at usable() on the first key after Settings → Home).
  let warmed = false;
  function warmFirstKey() {
    if (warmed || !subject) return;
    warmed = true;
    const idle = globalThis.requestIdleCallback ?? ((fn) => setTimeout(fn, 50));
    requestAnimationFrame(() => idle(() => {
      if (!alive || !subject?.tile?.isConnected) return;
      const zones = [...rail.element.querySelectorAll('[data-focus-zone]')];
      const at = zones.indexOf(subject.tile.closest('[data-focus-zone]'));
      for (const zone of [zones[at], zones[at + 1], zones[at - 1], panel.actionsZone]) if (zone) warmZone(zone);
    }, { timeout: 800 }));
  }

  return {
    async start() {
      const arrive = (data) => {
        draw(data);
        land();
        if (subject) settled = true;
        warmFirstKey();
      };
      const cached = resource.peek();
      if (cached) arrive(cached);
      ctx.subscribe(resource, (data) => {
        hidden = settledHides(hidden, data?.rows);
        arrive(data);
      });
      try {
        arrive(await resource.load({ signal: ctx.signal }));
      } catch (error) {
        if (isAbortError(error)) return;
        ctx.render(html`<div class="page home-error">${errorState(error, { onRetry: () => resource.load({ force: true }).then(draw, () => {}) })}</div>`);
      }
    },

    /** Back: rewind to the landing title (one ≈ 360 ms motion), then the Home tab. */
    back() {
      const active = document.activeElement;
      if (active?.closest?.('.app-chrome')) return true;
      const landingTile = landing ? rail.tile(landing.rowId, landing.itemId) : null;
      if (landingTile && rail.subject !== landingTile) {
        const index = rows.findIndex((row) => row.id === landing.rowId);
        rail.setActive(index, { tau: LANDING_REWIND_TAU });
        const controller = rail.trackFor(landing.rowId);
        controller?.resetAnchor?.();
        controller?.scrollTo?.(0, { tau: LANDING_REWIND_TAU });
        focusElement(landingTile, { reveal: false, source: 'key' });
        return true;
      }
      const tab = document.querySelector('.topbar-link[aria-current="page"]');
      if (tab) focusElement(tab, { source: 'key' });
      return true;
    },

    /** Keys the view handles first (keys.js: the top layer gets first refusal): Space plays the subject; Down from the top bar → the rail. */
    key(event) {
      const active = document.activeElement;
      const tile = active?.closest?.('.tile');
      if (event.key === ' ' && !event.repeat && tile && rail.element.contains(tile) && subject?.item) {
        playFor(subject.item, subject.row)();
        return true;
      }
      // The item menu from the keyboard: the context-menu key or ⇧F10 (macOS keyboards have no menu key).
      if ((event.key === 'ContextMenu' || (event.key === 'F10' && event.shiftKey)) && tile && rail.element.contains(tile) && subject?.item) {
        menuFor(subject.item, subject.row, tile);
        return true;
      }
      if (event.key === 'ArrowDown' && !event.repeat && active?.closest?.('.app-chrome') && rail.subject) {
        focusElement(rail.subject, { reveal: false, source: 'key' });
        return true;
      }
      return false;
    },

    snapshot() {
      return { subjectKey: subject ? `${subject.rowId}:${subject.item?.id ?? 'see-all'}` : null, activeRowId: rows[rail.active]?.id ?? null };
    },

    destroy() {
      alive = false;
      cancelAnimationFrame(afterKeyFrame);
      clearTimeout(wakeTimer);
      evidenceAbort?.abort();
      clearTimeout(dipTimer);
      stage.destroy();
      rail.destroy();
      ambient.destroy();
      root().removeAttribute('data-stage-taste');
      root().removeAttribute('data-stage-return');
      clearInterval(chipTimer);
      delete root().dataset.homeFocus;
    },
  };
}

let instance = null;

export default {
  title: 'Home',

  async mount(ctx) {
    instance = createHome(ctx);
    const home = instance;
    ctx.onCleanup(() => {
      home.destroy();
      if (instance === home) instance = null;
    });
    await home.start();
  },

  onBack() {
    return instance?.back() ?? false;
  },

  onKey(event) {
    return instance?.key(event) ?? false;
  },

  snapshot() {
    return instance?.snapshot() ?? null;
  },
};

