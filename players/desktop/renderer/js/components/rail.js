// The Home rail: the rows at the bottom of the stage. The active row sits at full
// size with the next row peeking under it; Down rolls the rail like a drum (one owned spring on the y axis: the
// next row rises into the active slot, the old one folds away behind a feathered edge and is never drawn under
// the panel). Each row is an owned horizontal track (core/track.js, lane 0 at the gutter): Left/Right are the
// focus engine's ordinary row moves; the rows' explicit up/down overrides make vertical moves exact.
//
// A single Down keeps the drum's full ≈ 300 ms roll, and the arriving row never shows a *lit* tile cut by the window's
// bottom edge (a lit tile cut by the edge reads as a glitch). Focus, data-current and
// the panel's words move in the key's frame; the arriving tile keeps its rest look (data-unlit) until the frame its
// bottom clears the window (on the frame clock, from the drum animation's own start), then lifts and lights in
// --t-focus-in. Geometry sets that wait: a poster row peeks ~24 px of art at 1920, so a lit poster could only stay on
// screen by jumping ~75 % of the pitch in one frame (an earlier version did that). The wait grows with how far below the
// window the tile starts (short from a wide row, longest on TV posters).
// The light rides the rows: it fades out (60 ms) with the departing tile and comes back on the arriving one, riding
// the drum's own spring (a y wrapper fed the drum's position and velocity), so light and tile always land together.
//
// The current tile is lit, not outlined: it rests at its full focused size (siblings at 0.92 and 75 %), lifts a
// few px, and a soft pool of light in the title's own colour — the footlight — rises from its top edge into the
// stage. The light is one element for the whole rail: it holds in the lane while titles flow through it and slides
// (200 ms, retargetable) when the lit slot changes. While focus is in the panel or the top bar, the tile the panel
// describes keeps its lift (data-stage-subject) with the light at half strength.
//
// Pointer: a tile becomes current only after hover intent (rest 90 ms, or slower than 0.25 px/ms over 50 ms), so a
// fast sweep changes nothing; leaving the current tile upward (toward Play) suspends intent (aim corridor). Wheel:
// vertical deltas step rows (50 px = one step, then locked until the gesture's momentum is spent); horizontal
// deltas move the row 1:1 (track.js). Tiles never carry captions: the panel and the travel label carry the words.
// Tab: every tile renders with tabindex=-1 and the subject is the rail's one Tab stop (roving), so Tab leaves the rail
// in one press and Shift+Tab comes back to the lit tile; arrows stay the engine's.
// The travel label ("Title · Year" while moving fast) sits in the active row's heading line, right after the row's
// title, at a fixed place per row: it never slides, and never meets the next row's heading.
//
//   const rail = createRail(host, { geometry, onIntent, onWheelRow, onTile });
//   rail.render(rows)  rail.setActive(index, { instant })  rail.setSubject(tile)  rail.light(colors)  …

import { html, nothing, render, repeat, vars } from '../core/render.js';
import { artUrl, snapUp, pickArtwork } from '../core/images.js';
import { attachTrack, trackOf } from '../core/track.js';
import { createTrackDriver, dueThisFrame, reducedMotion, reachTime, spring, TAU } from '../core/motion.js';
import { userState } from '../core/store.js';
import { hrefFor } from '../core/routes.js';
import { formatDuration, itemTitle, progressFraction } from '../core/format.js';
import { titleHue, inProgress, playedSeconds } from '../views/home-reasons.js';
import { stageBackdrop, pickupPicture } from '../views/home-model.js';
import { icon } from './icons.js';

const INTENT_REST_MS = 90;
const STEP_RETURN_MS = 320; // home.css: the return from Taste takes 300 ms
const INTENT_SLOW = 0.25; // px/ms
const SPEED_WINDOW_MS = 50;
const AIM_ANGLE = Math.PI / 3; // ±60° of straight up
const AIM_STOP_MS = 120;
const AIM_MAX_MS = 400;
const WHEEL_STEP = 50;
const WHEEL_LOCK_MS = 240;
const WHEEL_GAP_MS = 300;
const NOTCH_MIN_MS = 1000 / 6; // mouse notches: at most 6 rows/s
const HOP = 24; // px (1920 reference): how far short of its slot a row arrives under a held Up/Down
const EDGE = 2; // px: a lit tile's bottom is this far inside the window or more (the arriving tile lights from then)
const LIGHT_OUT_MS = 60; // the light fades out with the departing tile, then comes back on the arriving one
const LIGHT_IN_MS = 200; // how long the light's fade-in timing (--t-focus-in) is kept after it comes back
const FRAME_MS = 1000 / 60; // the frame interval assumed before two frames have been seen

// Tile art already shown this session paints at once on a re-mounted Home (no fade per tile on every Back).
const shown = new Set();

/** Forgets the art shown so far (a profile switch: a resume frame is one profile's picture). */
export function forgetShownArt() {
  shown.clear();
}

function onArtLoad(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-loaded', true);
  if (shown.size < 4000) shown.add(image.getAttribute('src'));
}

function onArtError(event) {
  const image = event.currentTarget;
  image.toggleAttribute('data-failed', true);
  image.closest('.tile-art')?.querySelector('.tile-type')?.removeAttribute('hidden');
  // A picture the server no longer has (a replaced resume frame answers 404): Home reads /home again rather than
  // keeping the failure.
  image.dispatchEvent(new CustomEvent('snacks-art-gone', { bubbles: true }));
}

/** "34m left" / "1h 12m left" / "<1m left" for a Continue tile. */
function compactLeft(seconds) {
  if (!(seconds > 0)) return '';
  if (seconds < 60) return '<1m left';
  return `${formatDuration(seconds)} left`;
}

const glyphFor = (item) => (item.type === 'show' || item.type === 'episode' || item.type === 'season' ? 'tv' : item.type === 'album' || item.type === 'artist' || item.type === 'track' ? 'music' : 'film');

/** Typographic tile: the title in display type on a two-stop gradient from a stable hue (never a blank grey box). */
function typeTile(item, hidden) {
  const title = itemTitle(item);
  return html`<div class="tile-type" ?hidden=${hidden} ${vars({ '--type-h': titleHue(title) })}>
    <span class="tile-type-title">${title}</span>${icon(glyphFor(item), { className: 'tile-type-glyph' })}</div>`;
}

function image(path, width, { eager = false, className = 'tile-image', height = 0, original = null } = {}) {
  const dpr = globalThis.devicePixelRatio || 1;
  // A 16:9 tile cover-crops 2.4:1 backdrops: the height decides how wide the file must be. Never more than the
  // original holds (artwork.sizes): the server would send no more, and one URL per picture keeps the cache warm.
  const want = snapUp(Math.max(width, height * 2.4) * dpr);
  const src = artUrl(path, original > 0 ? Math.min(want, snapUp(original)) : want);
  if (!src) return nothing;
  return html`<img class=${className} src=${src} alt="" draggable="false" decoding="async" loading=${eager ? 'eager' : 'lazy'}
    ?data-shown=${shown.has(src)} @load=${onArtLoad} @error=${onArtError}>`;
}

/** The original width of one of a card's artwork paths (artwork.sizes), or null when unknown. */
function sizeOf(item, path) {
  if (!path) return null;
  for (const art of [item?.artwork, item?.grandparent?.artwork, item?.parent?.artwork]) {
    if (!art?.sizes) continue;
    for (const key of ['poster', 'backdrop', 'thumb', 'logo']) if (art[key] === path && art.sizes[key]?.width) return art.sizes[key].width;
  }
  return null;
}

/** Art for a tile by row kind: landscape (Continue still / Spotlight backdrop + logo), poster, square. */
function tileArt(item, kind, g, eager) {
  const state = userState.of(item);
  if (kind === 'continue' || kind === 'spotlight') {
    // Continue: where you stopped (the profile's resume frame, from the per-profile user state), else the still
    // or backdrop — always with the title's logo over it (an episode: the show's), since a frame or a still from the
    // middle of a film names nothing; without a logo, the title in display type (a next-up episode's
    // still can have neither). Spotlight tiles are backdrop + logo composites: the textless backdrop, so a burned-in
    // title never doubles.
    const resume = kind === 'continue' ? pickupPicture(item, state) : null;
    const frame = resume?.kind === 'resume' ? resume : null;
    const textless = kind === 'spotlight' ? stageBackdrop(item) : null;
    const path = frame?.path ?? textless?.path ?? (kind === 'spotlight' ? item.artwork?.backdrop ?? pickArtwork(item, 'landscape') : pickArtwork(item, 'landscape'));
    const original = frame?.width ?? textless?.width ?? sizeOf(item, path);
    const logo = kind === 'continue' ? pickArtwork(item, 'logo')
      : kind === 'spotlight' || (item.type !== 'episode' && path === item.artwork?.backdrop) ? item.artwork?.logo : null;
    const name = kind === 'continue' && !logo && path ? (item.type === 'episode' ? item.grandparent?.title ?? itemTitle(item) : itemTitle(item)) : null;
    const fraction = kind === 'continue' && inProgress(state) ? progressFraction(state.positionSeconds, playedSeconds(item, state)) : 0;
    const left = kind === 'continue' && inProgress(state) ? compactLeft(playedSeconds(item, state) - state.positionSeconds) : '';
    return html`${image(path, g.tiles.landscape.w, { eager, height: g.tiles.landscape.h, original })}${typeTile(item, Boolean(path))}
      ${logo ? html`<div class="tile-logo">${image(logo, Math.round(g.tiles.landscape.w * 0.5), { eager, className: 'tile-logo-image', original: sizeOf(item, logo) })}</div>` : nothing}
      ${name ? html`<span class="tile-name">${name}</span>` : nothing}
      ${left ? html`<span class="tile-left">${left}</span>` : nothing}
      ${fraction > 0 ? html`<div class="tile-progress" ${vars({ '--progress': fraction.toFixed(4) })}></div>` : nothing}`;
  }
  const path = pickArtwork(item, kind === 'squares' ? 'square' : 'poster');
  const fresh = state?.newLeafCount;
  return html`${image(path, kind === 'squares' ? g.tiles.squares.w : g.tiles.posters.w, { eager, original: sizeOf(item, path) })}${typeTile(item, Boolean(path))}
    ${fresh ? html`<span class="tile-new">${fresh} new</span>` : nothing}`;
}

export function createRail(host, { geometry, onIntent = () => {}, onWheelRow = () => {}, onTile = {} }) {
  let stepReturn = 0;
  let g = geometry;
  let rows = [];
  let active = 0;
  let subject = null;
  let focusAway = false;
  const tracks = new Map(); // row id → track controller
  const rail = document.createElement('div');
  rail.className = 'rail';
  rail.dataset.focusRail = '';
  rail.dataset.focusHover = 'intent';
  const footlight = document.createElement('div');
  footlight.className = 'footlight';
  footlight.setAttribute('aria-hidden', 'true');
  const glows = [0, 1].map(() => {
    const glow = document.createElement('i');
    glow.className = 'footlight-glow';
    footlight.append(glow);
    return glow;
  });
  let glowFront = 0;
  let glowTimer = 0;
  // will-change only while the light animates (a permanent one would keep a layer): set just before a crossfade or a rescale, cleared 300 ms after
  // the longest of them (the 500 ms colour crossfade) ends.
  const GLOW_LINGER_MS = 500 + 300;
  function animateGlows() {
    clearTimeout(glowTimer);
    for (const glow of glows) if (glow.style.willChange !== 'transform, opacity') glow.style.willChange = 'transform, opacity';
    glowTimer = setTimeout(() => {
      for (const glow of glows) glow.style.willChange = '';
    }, GLOW_LINGER_MS);
  }
  const headingWidths = new Map(); // row id → laid-out width of its heading text (+ chip), measured after a render
  const viewport = document.createElement('div');
  viewport.className = 'rail-viewport';
  const track = document.createElement('div');
  track.className = 'rail-track';
  viewport.append(track);
  const label = document.createElement('div');
  label.className = 'travel-label';
  label.setAttribute('aria-hidden', 'true');
  const hints = document.createElement('div');
  hints.className = 'rail-hints';
  hints.setAttribute('aria-hidden', 'true');
  // The light's y: a wrapper riding the drum's spring during a roll (its x is the footlight's own slide transition).
  const ride = document.createElement('div');
  ride.className = 'footlight-ride';
  ride.append(footlight);
  rail.append(ride, viewport, label, hints);
  host.append(rail);
  const drum = createTrackDriver(track, { axis: 'y' });
  const rider = createTrackDriver(ride, { axis: 'y' });
  let unlitFrame = 0;
  let unlitRow = null; // the active row carrying data-unlit (the look keys on the row, so a toggle restyles one row)
  let lightFrame = 0;
  let lightInTimer = 0;
  let deepRow = null; // the active row carrying data-deep (Settle)
  let lightPlace = 0; // the frame that places the light after a subject change
  let lightInstant = false;

  const kindOf = (row) => (row.kind === 'continue' || row.kind === 'spotlight' ? 'landscape' : row.kind === 'squares' ? 'squares' : 'posters');
  const rowHeight = (row) => g.rail.slot + g.tiles[kindOf(row)].h + g.rail.rowGap;
  const offsetOf = (index) => rows.slice(0, index).reduce((sum, row) => sum + rowHeight(row), 0);

  // ---- Rows (lit, keyed: a /home revalidation patches in place and never resets motion or focus) ----
  function tileTemplate(row, item, index) {
    const kind = row.kind;
    const href = (kind === 'squares' && item.type === 'track') ? null : hrefFor(item);
    const playOnClick = kind === 'continue';
    const click = (event) => {
      if (playOnClick) {
        event.preventDefault();
        onTile.play?.(item, row);
      }
    };
    const menu = (event) => {
      event.preventDefault();
      onTile.menu?.(item, row, event.currentTarget.querySelector('.tile') ?? event.currentTarget);
    };
    return html`<div role="listitem" class="rail-item" data-index=${index} data-context @contextmenu=${menu} @snacks-context=${menu}>
      <a class="tile tile--${kindOf(row)}" href=${href ?? nothing} tabindex="-1" data-look="tile" data-focus-key="${row.id}:${item.id}" data-item-id=${item.id}
          ?data-focus-entry=${index === 0} aria-label=${itemTitle(item)} @click=${click}>
        <div class="tile-art">${tileArt(item, kind, g, index < 10)}</div>
      </a>
    </div>`;
  }

  function moreTemplate(row, count) {
    if (!row.href) return nothing;
    return html`<div role="listitem" class="rail-item rail-item--more" data-index=${count}>
      <a class="tile tile--${kindOf(row)} tile--more" href=${row.href} tabindex="-1" data-look="tile" data-focus-key="${row.id}:see-all" aria-label="See all: ${row.title}">
        <div class="tile-art"><span class="tile-more-label">See all</span>${icon('chevron-right')}</div>
      </a>
    </div>`;
  }

  function rowTemplate(row, index) {
    const up = index === 0 ? 'home-actions' : `rail:${rows[index - 1].id}`;
    const down = index === rows.length - 1 ? 'none' : `rail:${rows[index + 1].id}`;
    const headingId = `rail-h-${row.id.replace(/[^A-Za-z0-9_-]/g, '-')}`;
    return html`<section class="rail-row rail-row--${kindOf(row)}" data-row-id=${row.id} data-row-kind=${row.kind} aria-labelledby=${headingId}>
      <h2 class="rail-heading" id=${headingId}>${row.title}${row.reason?.text ? html`<span class="rail-chip">${row.reason.text}</span>` : nothing}</h2>
      <div class="rail-row-viewport" data-track-viewport>
        <div class="rail-row-track" role="list" aria-labelledby=${headingId} data-focus-zone="row" data-focus-track data-focus-lane="0"
            data-focus-zone-key="rail:${row.id}" data-focus-up=${up} data-focus-down=${down}>
          ${repeat(row.items, (item) => item.id, (item, i) => tileTemplate(row, item, i))}
          ${moreTemplate(row, row.items.length)}
        </div>
        <button class="rail-arrow" data-dir="prev" tabindex="-1" data-focus-skip aria-label="Scroll left" @click=${() => tracks.get(row.id)?.page(-1)}>${icon('chevron-left')}</button>
        <button class="rail-arrow" data-dir="next" tabindex="-1" data-focus-skip aria-label="Scroll right" @click=${() => tracks.get(row.id)?.page(1)}>${icon('chevron-right')}</button>
      </div>
    </section>`;
  }

  function attachTracks() {
    const seen = new Set();
    for (const section of track.querySelectorAll(':scope > .rail-row')) {
      const id = section.dataset.rowId;
      seen.add(id);
      const element = section.querySelector('.rail-row-track');
      const existing = tracks.get(id);
      if (existing && existing.track === element) {
        existing.invalidate();
        continue;
      }
      existing?.destroy();
      tracks.set(id, attachTrack({
        host: section,
        viewport: element.parentElement,
        track: element,
        items: () => [...element.children].filter((child) => child.classList.contains('rail-item')),
      }));
    }
    for (const [id, controller] of tracks) {
      if (!seen.has(id)) {
        controller.destroy();
        tracks.delete(id);
      }
    }
  }

  /**
   * When the arriving row's subject tile (at its full, lit size) is wholly inside the window on the drum's spring from
   * `from` (offset, with `velocity`): 0 if it already is. Analytic (core/motion.js reachTime): no style reads.
   */
  function clearTime(from, velocity, tau) {
    const row = rows[active];
    if (!row) return 0;
    const limit = g.height - (g.dockH || 0) - EDGE;
    const target = offsetOf(active);
    // The tile's bottom on screen at drum offset x: g.rail.y + target − x + slot + h; it must be ≤ limit.
    const need = g.rail.y + target + g.rail.slot + g.tiles[kindOf(row)].h - limit;
    return reachTime(spring({ from, to: target, velocity, tau, epsilon: 0.25 }), need);
  }

  /**
   * Runs `fn` in the last frame before the drum has run `at` ms of its spring (so what `fn` starts first moves on screen
   * in the frame the tile clears the edge), and not before `notBefore` ms from the drum's first frame. Timed on the
   * frame clock from the drum animation's own start (its first frame until the compositor reports the start), never
   * from the key: a key-task timer fired 20–30 ms late. `hold(frame)` keeps the request id.
   */
  function afterDrum(at, fn, hold, { notBefore = 0 } = {}) {
    let first = null;
    let last = null;
    const tick = (now) => {
      first ??= now;
      const interval = last === null ? FRAME_MS : Math.min(34, Math.max(4, now - last));
      last = now;
      const origin = Math.max(first, drum.startTime ?? first);
      if (dueThisFrame(now - origin, at, interval) && dueThisFrame(now - first, notBefore, interval)) {
        hold(0);
        fn();
        return;
      }
      hold(requestAnimationFrame(tick));
    };
    hold(requestAnimationFrame(tick));
  }

  /** data-unlit on the active row (the CSS hook) and on the rail (the state, for tools; no CSS reads it there). */
  function markUnlit(on) {
    const row = on ? track.children[active] ?? null : null;
    if (row !== unlitRow) {
      unlitRow?.removeAttribute('data-unlit');
      unlitRow = row;
      row?.setAttribute('data-unlit', '');
    }
    if (rail.hasAttribute('data-unlit') !== Boolean(row)) rail.toggleAttribute('data-unlit', Boolean(row));
  }

  /** The arriving tile keeps its rest look for `ms` of the drum's roll (data-unlit), then lifts and lights in --t-focus-in. */
  function holdLit(ms) {
    cancelAnimationFrame(unlitFrame);
    unlitFrame = 0;
    if (ms > 0 && Number.isFinite(ms)) {
      markUnlit(true);
      afterDrum(ms, () => markUnlit(false), (frame) => { unlitFrame = frame; });
    } else {
      markUnlit(false);
    }
  }

  /**
   * The light during a roll: it rides the departing row's slot while it fades out, then, from `at` ms, comes back on
   * the arriving row, riding the drum from its analytic state at that moment (identical curve: same τ, position and
   * velocity), so it lands with the tile.
   */
  function rollLight(previousTarget, from, velocity, tau, at) {
    cancelAnimationFrame(lightFrame);
    clearTimeout(lightInTimer);
    rail.removeAttribute('data-light-in');
    rail.setAttribute('data-light-out', '');
    rider.set(offsetOf(active) - previousTarget, { tau, from: from - previousTarget, velocity });
    // Back in the same frame the tile lifts (afterDrum), once its 60 ms fade-out is over. The rider starts from the
    // drum's analytic state: both animations start on screen a frame after they are written, so they stay together.
    afterDrum(at, () => {
      rider.set(0, { tau, from: drum.position - offsetOf(active), velocity: drum.velocity });
      rail.setAttribute('data-light-in', '');
      rail.removeAttribute('data-light-out');
      lightInTimer = setTimeout(() => rail.removeAttribute('data-light-in'), LIGHT_IN_MS);
    }, (frame) => { lightFrame = frame; }, { notBefore: LIGHT_OUT_MS });
  }

  /** No roll (restore, a held key's hop, reduced motion): the light sits on the active slot at once. */
  function settleLight() {
    cancelAnimationFrame(lightFrame);
    lightFrame = 0;
    clearTimeout(lightInTimer);
    rail.removeAttribute('data-light-out');
    rail.removeAttribute('data-light-in');
    rider.set(0, { instant: true });
  }

  function rowStates() {
    for (const [index, section] of [...track.children].entries()) {
      const state = index < active ? 'above' : index === active ? 'active' : index === active + 1 ? 'peek' : 'below';
      if (section.dataset.state !== state) section.dataset.state = state;
    }
    rail.dataset.activeKind = kindOf(rows[active] ?? { kind: 'posters' });
  }

  // ---- Footlight, gutter peek, travel label ----
  function slotOfSubject() {
    if (!subject) return null;
    const controller = trackOf(subject);
    if (!controller) return null;
    const index = controller.indexOf(subject);
    const pitch = controller.geometry.pitch || g.tiles[kindOf(rows[active] ?? {})].pitch;
    return { index, slot: (index * pitch - controller.offset) / pitch, pitch, controller };
  }

  function placeLight({ instant = false } = {}) {
    const info = slotOfSubject();
    if (!info) return;
    const kind = rail.dataset.activeKind;
    const spec = g.tiles[kind] ?? g.tiles.posters;
    const x = Math.round(g.gutter + Math.max(0, info.slot) * spec.pitch);
    footlight.style.setProperty('--tile-w', `${spec.w}px`);
    footlight.style.setProperty('--tile-h', `${spec.h}px`);
    // The pool: wider than the tile, rising about a poster's height into the stage (a 96×64 gradient scaled up).
    const s = g.scale || 1;
    const sx = ((0.8 * spec.w + 150 * s) / 48).toFixed(3);
    if (footlight.style.getPropertyValue('--glow-sx') !== sx) {
      if (!instant && !reducedMotion()) animateGlows();
      footlight.style.setProperty('--glow-sx', sx);
      footlight.style.setProperty('--glow-sy', ((240 * s) / 36).toFixed(3));
    }
    if (instant || reducedMotion()) footlight.dataset.instant = '';
    footlight.style.transform = `translate3d(${x}px, 0, 0)`;
    if (instant || reducedMotion()) requestAnimationFrame(() => delete footlight.dataset.instant);
    // The tiles left of the lane peek into the gutter, quieter (35 %).
    const first = Math.round(info.controller.offset / info.pitch);
    const section = subject.closest('.rail-row');
    for (const item of section?.querySelectorAll('.rail-item') ?? []) {
      const off = Number(item.dataset.index) < first;
      if (item.hasAttribute('data-gutter') !== off) item.toggleAttribute('data-gutter', off);
    }
  }

  // ---- Pointer: hover intent, aim corridor ----
  let samples = []; // { x, y, t }
  let intentTimer = 0;
  let candidate = null;
  let aim = null; // { until, stillTimer }
  let lastPoint = null;

  function speed() {
    if (samples.length < 2) return Infinity;
    const first = samples[0];
    const last = samples[samples.length - 1];
    const dt = last.t - first.t;
    if (dt <= 0) return Infinity;
    return Math.hypot(last.x - first.x, last.y - first.y) / dt;
  }

  function commitIntent(tile) {
    clearTimeout(intentTimer);
    intentTimer = 0;
    candidate = null;
    if (!tile?.isConnected || tile === subject && tile.hasAttribute('data-current')) return;
    onIntent(tile);
  }

  function endAim() {
    if (!aim) return;
    clearTimeout(aim.stillTimer);
    aim = null;
  }

  function onPointerMove(event) {
    if (event.pointerType === 'touch' || document.documentElement.hasAttribute('data-tv')) return;
    if (document.documentElement.dataset.input !== 'pointer') return; // content moving under a still pointer
    const point = { x: event.clientX, y: event.clientY, t: event.timeStamp };
    if (lastPoint && lastPoint.x === point.x && lastPoint.y === point.y) return;
    const previous = lastPoint;
    lastPoint = point;
    samples.push(point);
    while (samples.length > 2 && point.t - samples[0].t > SPEED_WINDOW_MS) samples.shift();
    const tile = event.target.closest?.('.tile');
    // Aim corridor: leaving the lit tile heading up (toward the panel's Play) suspends hover intent.
    if (previous && subject && !aim && previous.tileWasSubject && tile !== subject) {
      const angle = Math.atan2(previous.x - point.x, previous.y - point.y); // 0 = straight up
      if (point.y < previous.y && Math.abs(angle) <= AIM_ANGLE) aim = { until: point.t + AIM_MAX_MS, stillTimer: 0 };
    }
    point.tileWasSubject = tile === subject;
    if (aim) {
      clearTimeout(aim.stillTimer);
      if (point.t >= aim.until) endAim();
      else {
        aim.stillTimer = setTimeout(() => {
          endAim();
          const under = document.elementFromPoint(point.x, point.y)?.closest?.('.tile');
          if (under && rail.contains(under)) commitIntent(under);
        }, AIM_STOP_MS);
        return;
      }
    }
    if (!tile || !rail.contains(tile)) {
      clearTimeout(intentTimer);
      candidate = null;
      return;
    }
    if (tile === subject && tile.hasAttribute('data-current')) {
      clearTimeout(intentTimer);
      candidate = null;
      onTile.poke?.(tile);
      return;
    }
    if (speed() < INTENT_SLOW) {
      commitIntent(tile);
      return;
    }
    candidate = tile;
    clearTimeout(intentTimer);
    intentTimer = setTimeout(() => commitIntent(candidate), INTENT_REST_MS);
  }

  function onPointerLeave() {
    clearTimeout(intentTimer);
    candidate = null;
    samples = [];
    lastPoint = null;
    endAim();
  }

  // ---- Wheel: vertical deltas step rows ----
  // Trackpads send a rising-then-decaying stream with momentum: one swipe is one row. After a step the accumulator
  // locks (at least 240 ms), and only a new swipe unlocks it — the stream decays below 40 % of its peak, then rises
  // again by more than 1.5× — or a pause of 300 ms. Mouse notches step one row each, at most 6 rows per second.
  const wheel = { acc: 0, last: -Infinity, locked: false, lockUntil: 0, peak: 0, decayed: false, trough: Infinity, notchAt: -Infinity, pending: 0, timer: 0 };

  function stepRow(direction) {
    onWheelRow(direction);
  }

  function onWheel(event) {
    const horizontal = Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.shiftKey;
    if (horizontal) return; // the row's own track handles it (1:1, then settles on a boundary)
    event.preventDefault();
    const scale = event.deltaMode === 1 ? 40 : event.deltaMode === 2 ? g.height : 1;
    const delta = event.deltaY * scale;
    const t = event.timeStamp;
    const size = Math.abs(delta);
    if (!size) return;
    if (t - wheel.last > WHEEL_GAP_MS) {
      wheel.acc = 0;
      wheel.locked = false;
    }
    wheel.last = t;
    // A mouse notch (a big integral delta with no momentum stream): one row per notch, ≤ 6 rows/s.
    const notch = event.deltaMode === 1 || (size >= WHEEL_STEP * 1.6 && Number.isInteger(event.deltaY));
    if (notch) {
      const direction = Math.sign(delta);
      const wait = wheel.notchAt + NOTCH_MIN_MS - t;
      if (wait <= 0) {
        wheel.notchAt = t;
        stepRow(direction);
      } else {
        wheel.pending = direction;
        clearTimeout(wheel.timer);
        wheel.timer = setTimeout(() => {
          wheel.notchAt = performance.now();
          const next = wheel.pending;
          wheel.pending = 0;
          if (next) stepRow(next);
        }, wait);
      }
      return;
    }
    if (wheel.locked) {
      wheel.peak = Math.max(wheel.peak, size);
      if (!wheel.decayed && size < 0.4 * wheel.peak) wheel.decayed = true;
      if (wheel.decayed) wheel.trough = Math.min(wheel.trough, size);
      const fresh = t >= wheel.lockUntil && wheel.decayed && size > 1.5 * wheel.trough && size > 4;
      if (!fresh) return;
      wheel.locked = false;
      wheel.acc = 0;
    }
    wheel.acc += delta;
    if (Math.abs(wheel.acc) >= WHEEL_STEP) {
      const direction = Math.sign(wheel.acc);
      Object.assign(wheel, { acc: 0, locked: true, lockUntil: t + WHEEL_LOCK_MS, peak: size, decayed: false, trough: Infinity });
      stepRow(direction);
    }
  }

  // The subject becomes the rail's Tab stop when focus leaves the rail from it (setSubject never writes tabindex on the
  // focused tile). A move to another tile needs nothing: setSubject hands the stop over.
  viewport.addEventListener('focusout', (event) => {
    if (event.target !== subject || subject.getAttribute('tabindex') === '0') return;
    if (event.relatedTarget?.closest?.('.tile') && viewport.contains(event.relatedTarget)) return;
    subject.setAttribute('tabindex', '0');
  });
  viewport.addEventListener('pointermove', onPointerMove, { passive: true });
  viewport.addEventListener('pointerleave', onPointerLeave, { passive: true });
  rail.addEventListener('wheel', onWheel, { passive: false });

  /** Heading text widths, read in a frame after a render or resize (never inside a key's task). */
  function measureHeadings() {
    const range = document.createRange();
    for (const section of track.querySelectorAll(':scope > .rail-row')) {
      const heading = section.querySelector('.rail-heading');
      if (!heading) continue;
      range.selectNodeContents(heading);
      headingWidths.set(section.dataset.rowId, Math.ceil(range.getBoundingClientRect().width));
    }
    placeLabel();
  }

  /** The travel label right after the active row's title (instant: no slide, the text swaps in place). */
  function placeLabel() {
    const id = rows[active]?.id;
    const width = headingWidths.get(id);
    const x = Math.round(g.gutter + (width ?? 0) + g.rail.fs * 0.9);
    label.style.transform = `translate3d(${x}px, 0, 0)`;
    label.style.maxWidth = `${Math.max(0, g.width - x - g.gutter)}px`;
  }

  /** The rows' markup for the current geometry: tile and logo files are asked for at their focused size × DPR. */
  function renderRows() {
    render(html`${repeat(rows, (row) => row.id, (row, index) => rowTemplate(row, index))}`, track);
    attachTracks();
  }

  function applyGeometry() {
    rail.style.setProperty('--rail-top', `${g.rail.maskTop}px`);
    rail.style.setProperty('--rail-pad', `${g.rail.y - g.rail.maskTop}px`);
    rail.style.setProperty('--heading-fs', `${g.rail.fs}px`);
    rail.style.setProperty('--heading-slot', `${g.rail.slot}px`);
    rail.style.setProperty('--row-gap', `${g.rail.rowGap}px`);
    rail.style.setProperty('--gutter', `${g.gutter}px`);
    rail.style.setProperty('--tile-top', `${g.tiles.posters.top}px`);
    for (const [kind, spec] of Object.entries(g.tiles)) {
      rail.style.setProperty(`--${kind}-w`, `${spec.w}px`);
      rail.style.setProperty(`--${kind}-h`, `${spec.h}px`);
      rail.style.setProperty(`--${kind}-gap`, `${spec.pitch - spec.w}px`);
    }
    rail.style.setProperty('--hint-fs', `${g.hint.fs}px`);
  }
  applyGeometry();

  return {
    element: rail,

    /** Renders the rows (keyed by row and item id). */
    /** Re-renders the tiles in place (user state changed: a resume frame arrived, progress moved); no motion. */
    repaint() {
      renderRows();
    },

    render(nextRows) {
      rows = nextRows;
      renderRows();
      active = Math.min(active, Math.max(0, rows.length - 1));
      rowStates();
      drum.set(offsetOf(active), { instant: true });
      requestAnimationFrame(measureHeadings);
    },

    get rows() {
      return rows;
    },
    get active() {
      return active;
    },

    /**
     * The drum: row `index` rises into the active slot (spring τ 52 ms ≈ 300 ms; instant on restore). `hop` (a held
     * Up/Down, key repeat): the arriving row is placed in the active slot at once, a short HOP px short of it, and
     * settles the rest on the repeat spring while it fades up — so its lit tile is never below the window.
     */
    setActive(index, { instant = false, tau = TAU.rail, hop = false } = {}) {
      const next = Math.max(0, Math.min(rows.length - 1, index));
      if (next === active && !instant) return;
      const direction = Math.sign(next - active);
      const from = drum.position; // analytic: no style read
      const velocity = drum.velocity;
      const previousTarget = drum.target;
      active = next;
      rowStates();
      const motion = !instant && !reducedMotion();
      if (hop && motion) {
        drum.set(offsetOf(active) - direction * Math.round(HOP * (g.scale || 1)), { instant: true });
        drum.set(offsetOf(active), { tau: TAU.rowRepeat });
        holdLit(0);
        settleLight();
      } else if (motion && direction) {
        drum.set(offsetOf(active), { tau });
        // Down: the arriving row rises from below the window; Up: it comes from above and is on screen at once.
        const clear = direction > 0 ? clearTime(from, velocity, tau) : 0;
        holdLit(clear);
        rollLight(previousTarget, from, velocity, tau, clear);
      } else {
        drum.set(offsetOf(active), { tau, instant: true });
        holdLit(0);
        settleLight();
      }
      placeLabel();
    },

    rowIndexOf(element) {
      const section = element?.closest?.('.rail-row');
      return section ? [...track.children].indexOf(section) : -1;
    },

    rowAt(index) {
      return track.children[index] ?? null;
    },

    trackFor(rowId) {
      return tracks.get(rowId) ?? null;
    },

    /** A tile by row and item id (focus keys are `${rowId}:${itemId}`). */
    tile(rowId, itemId) {
      return track.querySelector(`[data-focus-key="${CSS.escape(`${rowId}:${itemId}`)}"]`);
    },

    /** The tile the stage describes: lifted and lit whether or not it holds focus. */
    setSubject(tile, { instant = false } = {}) {
      if (subject !== tile) {
        subject?.removeAttribute('data-stage-subject');
        if (subject && subject.getAttribute('tabindex') !== '-1') subject.setAttribute('tabindex', '-1');
        subject = tile;
        subject?.setAttribute('data-stage-subject', '');
        // The rail's Tab stop, but never written on the focused tile: Blink restyles the page synchronously when the
        // focused element's tabindex changes (it re-checks focusability), 0.3–0.7 ms inside the key's task.
        // A focused tile needs no Tab stop; it becomes one when focus leaves it (focusout below).
        if (subject && document.activeElement !== subject && subject.getAttribute('tabindex') !== '0') subject.setAttribute('tabindex', '0');
      }
      // The engine moves the track in the same task, after the focus change: the light is placed in the frame's own
      // callbacks (the same frame on screen), out of the key's task.
      lightInstant = instant;
      if (!lightPlace) {
        lightPlace = requestAnimationFrame(() => {
          lightPlace = 0;
          placeLight({ instant: lightInstant });
        });
      }
    },

    get subject() {
      return subject;
    },

    /** Focus is in the panel or the top bar: the light holds on the subject at half strength. */
    setFocusAway(on) {
      if (focusAway === on) return;
      focusAway = on;
      rail.toggleAttribute('data-focus-away', on);
    },

    /** The footlight's colour (crossfade, newest wins; the caller paces it with the colour field). */
    light({ accent, glow = accent, light: alpha }, { instant = false } = {}) {
      const back = glows[1 - glowFront];
      const front = glows[glowFront];
      if (front.style.getPropertyValue('--light') === glow) return;
      if (!instant && !reducedMotion()) animateGlows();
      back.style.setProperty('--light', glow);
      back.style.setProperty('--light-a', String(alpha));
      if (instant || reducedMotion()) {
        back.dataset.instant = '';
        front.dataset.instant = '';
        requestAnimationFrame(() => {
          delete back.dataset.instant;
          delete front.dataset.instant;
        });
      }
      back.dataset.on = '';
      delete front.dataset.on;
      glowFront = 1 - glowFront;
    },

    /** Re-places the light and the gutter peek after the track moved some other way (wheel, paging, restore). */
    relight(options) {
      placeLight(options);
    },

    /** Travel label: "Title · Year" in the active row's heading line, swapped instantly per step. */
    travel(text) {
      if (text) {
        if (label.textContent !== text) label.textContent = text;
        label.dataset.shown = '';
      } else {
        delete label.dataset.shown;
      }
    },

    /** Key hints at Settle (keyboard / remote / gamepad names), in the active row's heading line. */
    hints(text) {
      if (text) {
        hints.textContent = text;
        hints.dataset.shown = '';
      } else {
        delete hints.dataset.shown;
      }
    },

    /** Settle: siblings in the active row deepen from 75 % to 60 % (data-deep on that row only: a toggle on the rail
     *  restyled every tile of every row, 84 at 1920, on the first key after each Settle). */
    deepen(on) {
      const row = on ? track.children[active] ?? null : null;
      if (row === deepRow) return;
      deepRow?.removeAttribute('data-deep');
      deepRow = row;
      row?.setAttribute('data-deep', '');
    },

    /** Taste: other tiles → 35 %, the peek row → 0; `ease`: they return over 300 ms (see stage-panel.js stepBack). */
    stepBack(on, { ease = false, cancel = false } = {}) {
      const was = rail.hasAttribute('data-step-back');
      if (!on && !was && !cancel) return; // already back (a return still running keeps running)
      if (was !== on) rail.toggleAttribute('data-step-back', on);
      const returning = !on && was && ease;
      clearTimeout(stepReturn);
      if (rail.hasAttribute('data-step-return') !== returning) rail.toggleAttribute('data-step-return', returning);
      if (returning) stepReturn = setTimeout(() => rail.removeAttribute('data-step-return'), STEP_RETURN_MS);
    },

    resize(geometry) {
      g = geometry;
      applyGeometry();
      // A bigger window or TV mode needs bigger files (otherwise the tiles keep the URLs of the size
      // the window opened at): the keyed re-render swaps only the URLs whose width step changed.
      if (rows.length) renderRows();
      for (const controller of tracks.values()) controller.invalidate();
      drum.set(offsetOf(active), { instant: true });
      holdLit(0);
      settleLight();
      // The tracks re-measure in their own frame callbacks (registered first, so they run first); then the lit tile
      // is brought back into its row's view (a window made smaller would keep the old offset in px,
      // leaving the tile at x −80…28; the engine's own resize reveal runs a frame earlier, on the old geometry).
      requestAnimationFrame(() => {
        const controller = subject?.isConnected ? trackOf(subject) : null;
        if (controller) controller.reveal(controller.indexOf(subject), { instant: true });
        placeLight({ instant: true });
        measureHeadings();
      });
    },

    destroy() {
      cancelAnimationFrame(unlitFrame);
      cancelAnimationFrame(lightFrame);
      cancelAnimationFrame(lightPlace);
      clearTimeout(lightInTimer);
      clearTimeout(glowTimer);
      clearTimeout(intentTimer);
      clearTimeout(wheel.timer);
      endAim();
      for (const controller of tracks.values()) controller.destroy();
      tracks.clear();
      drum.cancel();
      rider.cancel();
    },
  };
}
