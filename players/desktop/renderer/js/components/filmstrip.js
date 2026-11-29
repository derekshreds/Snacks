// "Previously" on the Continue pick-up stage: up to five thumbnails from the Continue
// card's trickplay reference (views/home-model.js pickupFilmstrip), ending where you stopped, right-aligned just above
// the rail heading (views/home-geometry.js `filmstrip`). It appears at Settle, once every sheet it needs is decoded (no
// half-drawn strip), and blanks within 90 ms at the next Glance (the stale-field rule). A click on a frame resumes from
// that frame. It is a pointer shortcut only: Resume (Enter / Space / the panel's primary) is the keyboard and remote
// path, so the strip is hidden from assistive technology and never takes focus.
//
// Frames are cut from the sheets with the same geometry the player's tooltip uses (trickplay.js): the frame box is the
// tile's aspect at the strip's width, never upscaled — 640 px tiles in 160 CSS px frames are a 2:1 reduction at DPR 2.
// The last frame is where you stopped and is the emphasised one: drawn from the profile's resume frame when there is one
// (`stopFrame`, the picture the stage shows on a 1× screen; on a 4K-density screen the stage keeps the title's own
// picture), its time at full white; the frames before it sit a step back.
//
//   const strip = createFilmstrip(host, { geometry, onGone });
//   strip.show({ key, manifest, tiles, stopFrame, onPick }, { isCurrent, instant })   strip.hide()
//   strip.resize(geometry, { keep })
//
// A strip that is already on screen swaps its frames in place (the same title's newer stop: no fade, so it never blinks
// at a progress save); `instant` (Home's thaw, a relayout) shows even a hidden one without the fade-in. A
// relayout keeps a shown strip on screen (`keep`), moved to the new geometry, until Home shows it again there — swapped in
// place, with no frame without it (otherwise a resize would hide "Previously" until the next title).

import { formatClock } from '../core/format.js';
import { reducedMotion } from '../core/motion.js';
import { artUrl, snapUp } from '../core/images.js';
import { preloadSheet, sheetBytes, sheetGroup } from '../player/trickplay.js';

const EASE_OUT = 'cubic-bezier(0.22, 1, 0.36, 1)';
const T_IN = 200;
const T_OUT = 90; // --t-text-out: the stale-field limit

/**
 * Resolves true once every sheet the tiles need is decoded — through the player's sheet cache (trickplay.js), so a sheet
 * the strip and then the player show is fetched and decoded once, and a gone one is not asked for again at once.
 */
function decodeSheets(manifest, tiles) {
  const bytes = sheetBytes(manifest);
  const group = sheetGroup(manifest);
  const sheets = new Map(tiles.map((tile) => [tile.url, tile.sheet]));
  return Promise.all([...sheets].map(([url, sheet]) => preloadSheet(url, { sheet, bytes, group }))).then((all) => all.every(Boolean));
}

/** The resume frame for the stop, decoded at the strip's size (null without one, or when it is gone: the thumbnail then). */
function decodeStill(path, width) {
  if (!path) return Promise.resolve(null);
  const image = new Image();
  image.alt = '';
  image.draggable = false;
  image.decoding = 'async';
  image.src = artUrl(path, snapUp(width * (globalThis.devicePixelRatio || 1)));
  return image.decode().then(() => image, () => null);
}

export function createFilmstrip(host, { geometry, onGone = () => {} }) {
  let g = geometry;
  const strip = document.createElement('div');
  strip.className = 'stage-filmstrip';
  strip.setAttribute('aria-hidden', 'true');
  const label = document.createElement('span');
  label.className = 'stage-filmstrip-label';
  label.textContent = 'Previously';
  const frames = document.createElement('div');
  frames.className = 'stage-filmstrip-frames';
  strip.append(label, frames);
  strip.hidden = true;
  host.append(strip);
  let shownKey = null;
  let shownFrames = null; // the frames on screen (their tiles and box), the stop's picture aside
  let request = 0;

  function applyGeometry() {
    const f = g.filmstrip;
    strip.style.setProperty('--strip-right', `${f.right}px`);
    strip.style.setProperty('--strip-bottom', `${f.bottom}px`);
    strip.style.setProperty('--strip-gap', `${f.gap}px`);
    strip.style.setProperty('--strip-fs', `${f.fs}px`);
    strip.style.setProperty('--strip-lh', `${f.lh}px`);
  }
  applyGeometry();

  /** One frame: the tile cut from its sheet on whole CSS px (the strip's widths are even), or the decoded stop frame. */
  /** A frame's picture: the resume frame's still for the stop when there is one, else its tile cut from the sheet. */
  function picture(tile, width, height, still) {
    if (still) {
      still.className = 'stage-filmstrip-still';
      return still;
    }
    const image = document.createElement('img');
    image.alt = '';
    image.draggable = false;
    image.decoding = 'async';
    image.src = tile.url;
    image.style.setProperty('--sheet-w', `${tile.columns * width}px`);
    image.style.setProperty('--sheet-h', `${tile.rows * height}px`);
    image.style.setProperty('--sheet-x', `${-tile.column * width}px`);
    image.style.setProperty('--sheet-y', `${-tile.row * height}px`);
    return image;
  }

  function frame(tile, width, height, onPick, { stop = false, still = null } = {}) {
    const element = document.createElement('div');
    element.className = 'stage-filmstrip-frame';
    element.toggleAttribute('data-stop', stop);
    const box = document.createElement('div');
    box.className = 'stage-filmstrip-picture';
    box.style.setProperty('--frame-w', `${width}px`);
    box.style.setProperty('--frame-h', `${height}px`);
    box.append(picture(tile, width, height, still));
    const time = document.createElement('span');
    time.className = 'stage-filmstrip-time tabular';
    time.textContent = formatClock(tile.resumeAt);
    element.append(box, time);
    element.addEventListener('click', (event) => {
      event.preventDefault();
      event.stopPropagation();
      onPick(tile.resumeAt);
    });
    return element;
  }

  function hide({ instant = false } = {}) {
    request += 1;
    if (strip.hidden) return;
    shownKey = null;
    shownFrames = null;
    if (instant || reducedMotion()) {
      strip.hidden = true;
      return;
    }
    const fade = strip.animate([{ opacity: 1 }, { opacity: 0 }], { duration: T_OUT, easing: EASE_OUT });
    strip.style.opacity = '0';
    const mine = request;
    fade.finished.catch(() => {}).then(() => {
      if (mine === request) strip.hidden = true;
    });
  }

  return {
    element: strip,

    /** Settle on a Continue title with a trickplay reference: the frames, once their sheets are decoded. */
    async show({ key, manifest, tiles, stopFrame = null, onPick }, { isCurrent = () => true, instant = false } = {}) {
      if (!g.filmstrip.shown || !tiles?.length) {
        hide({ instant: true });
        return false;
      }
      if (key === shownKey && !strip.hidden) return true;
      const mine = ++request;
      const width = g.filmstrip.w;
      // The tile's own aspect (16:9 → 90 px at 160; a scope film's frames are shorter), on even CSS px.
      const height = 2 * Math.round((width * manifest.tileHeight) / manifest.tileWidth / 2);
      const [ok, still] = await Promise.all([decodeSheets(manifest, tiles), decodeStill(stopFrame, width)]);
      if (mine !== request || !isCurrent()) return false;
      if (!ok) {
        onGone(); // a sheet gone (404: the set was replaced): no half strip; Home reads /home again
        return false;
      }
      const shown = tiles.slice(-g.filmstrip.count);
      // On screen already (and not on its way out): the frames change in place, no fade.
      const inPlace = !strip.hidden && strip.style.opacity !== '0';
      // The same frames with only the stop's picture new (the resume frame the server makes a moment after a close): that
      // one picture is swapped, the four frames before it stay as they are (rebuilding the whole strip a second time
      // after the player closed would set its four sheet frames again).
      const sig = [width, height, ...shown.map((tile) => `${tile.url}|${tile.column}|${tile.row}|${tile.resumeAt}`)].join(';');
      const box = inPlace && sig === shownFrames ? frames.children[frames.children.length - 1]?.querySelector('.stage-filmstrip-picture') : null;
      if (box) box.replaceChildren(picture(shown[shown.length - 1], width, height, still));
      else {
        frames.replaceChildren(...shown.map((tile, index) => {
          const stop = index === shown.length - 1;
          return frame(tile, width, height, onPick, { stop, still: stop ? still : null });
        }));
      }
      shownFrames = sig;
      shownKey = key;
      strip.hidden = false;
      strip.style.opacity = '1';
      if (!inPlace && !instant && !reducedMotion()) strip.animate([{ opacity: 0 }, { opacity: 1 }], { duration: T_IN, easing: EASE_OUT });
      return true;
    },

    hide,

    get shown() {
      return !strip.hidden;
    },

    /** New geometry. `keep`: the caller shows the strip again at once (Home's relayout of a settled Continue title), so a
     *  shown one stays on screen, its frames until then the old ones; an answer still on its way (old sizes) is dropped. */
    resize(geometry, { keep = false } = {}) {
      g = geometry;
      applyGeometry();
      shownKey = null;
      shownFrames = null;
      if (keep && !strip.hidden) {
        request += 1;
        return;
      }
      hide({ instant: true });
    },
  };
}
