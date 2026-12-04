// Ambient colour for the Home stage: the colour field under the art and the
// tinted scrims over it, both in the current title's own colours (views/home-reasons.js titleColors).
//
// Each set is an A/B pair of small gradient layers (240×135 CSS px, scaled up to the window with a permanent
// will-change: transform — a gradient has no detail to lose, ≈ 0.5 MB per layer instead of a full-resolution
// raster), plus one static 128 px noise tile at 3 % that keeps dark gradients from banding. A colour change blends the
// visible layer's registered colours (home.css @property --tone / --tone-accent): one layer, never two scrims stacked;
// a newer colour retargets the blend from where it is. Photosensitivity cap: a large lightness change (ΔL > 0.25)
// blends over 600 ms, and so does any change while three large ones ran in the last second.
//
//   const ambient = createAmbient({ field, scrim });    // two empty host elements (below / above the art)
//   ambient.set({ field: '#151413', accent: '#ea1515' }, { instant })
//   ambient.resize(width, height)
//   ambient.destroy()

import { lightnessDelta } from '../views/home-reasons.js';
import { reducedMotion } from './motion.js';

const SMALL_W = 240;
const SMALL_H = 135;
const T_COLOUR = 500;
const T_COLOUR_BIG = 600;
const BIG_DELTA = 0.25;
const BIG_PER_SECOND = 3;

function layer(host, className) {
  const element = document.createElement('div');
  element.className = `ambient-layer ${className}`;
  element.setAttribute('aria-hidden', 'true');
  host.append(element);
  return element;
}

export function createAmbient({ field, scrim }) {
  const fieldPair = [layer(field, 'ambient-field'), layer(field, 'ambient-field')];
  const scrimPair = [layer(scrim, 'ambient-scrim'), layer(scrim, 'ambient-scrim')];
  const noise = document.createElement('div');
  noise.className = 'ambient-noise';
  noise.setAttribute('aria-hidden', 'true');
  field.append(noise);

  let front = 0; // index of the visible layer in each pair
  let shown = null; // colours on the front layers
  const bigChanges = []; // timestamps of recent large-lightness fades

  const paint = (index, colors) => {
    for (const element of [fieldPair[index], scrimPair[index]]) {
      element.style.setProperty('--tone', colors.field);
      element.style.setProperty('--tone-accent', colors.accent);
    }
  };

  const setOpacity = (index, value) => {
    fieldPair[index].style.opacity = String(value);
    scrimPair[index].style.opacity = String(value);
  };

  setOpacity(1, 0);

  /**
   * The colours change on the one visible layer of each set: its --tone / --tone-accent are registered colours
   * (home.css @property) that CSS interpolates, so the field and the scrims over the picture blend from the old title's
   * colour to the new one's. Never two scrims stacked (that darkened the picture, then let go of it in one frame).
   */
  function start(colors, { instant = false } = {}) {
    const now = performance.now();
    const big = shown ? lightnessDelta(shown.field, colors.field) > BIG_DELTA : false;
    while (bigChanges.length && now - bigChanges[0] > 1000) bigChanges.shift();
    if (big) bigChanges.push(now);
    const duration = big || bigChanges.length >= BIG_PER_SECOND ? T_COLOUR_BIG : T_COLOUR;
    const still = instant || reducedMotion() || !shown;
    for (const element of [fieldPair[front], scrimPair[front]]) {
      if (still) element.dataset.instant = '';
      else element.style.setProperty('--ambient-t', `${duration}ms`);
    }
    paint(front, colors);
    if (still) requestAnimationFrame(() => { for (const element of [fieldPair[front], scrimPair[front]]) delete element.dataset.instant; });
    shown = colors;
  }

  return {
    /** Crossfades to a title's colours (field + accent). The newest request wins while one runs. */
    set(colors, { instant = false } = {}) {
      if (!colors) return;
      if (!instant && shown && shown.field === colors.field && shown.accent === colors.accent) return;
      start(colors, { instant });
    },
    get colors() {
      return shown;
    },
    /** Scales the small layers to the window (non-uniform is fine for gradients). */
    resize(width, height) {
      const transform = `scale(${width / SMALL_W}, ${height / SMALL_H})`;
      for (const element of [...fieldPair, ...scrimPair]) element.style.transform = transform;
    },
    destroy() {},
  };
}
