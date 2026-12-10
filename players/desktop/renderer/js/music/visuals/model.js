// Now Playing's visualizer: which style shows under the controls, remembered per device. Pure: unit-tested.
//
//   visualFrom(stored)        'fluid' | 'dust' | 'silk' | 'ambient' | 'off' — anything else is Fluid, the default
//   visualMenu(current, pick) the Visualizer menu's items: the four styles, a separator, Off (the blurred cover)
//   levelDb(volume, muted)    the analyser's decibel shift for a volume, so the picture moves alike at any volume
//   rememberedVisual() / rememberVisual(id)   localStorage, never throwing

export const VISUAL_STYLES = Object.freeze([
  Object.freeze({ id: 'fluid', label: 'Fluid' }),
  Object.freeze({ id: 'dust', label: 'Cover dust' }),
  Object.freeze({ id: 'silk', label: 'Silk' }),
  Object.freeze({ id: 'ambient', label: 'Ambient cover' }),
]);

export const DEFAULT_VISUAL = 'fluid';
export const VISUAL_OFF = 'off';
export const VISUAL_PREF = 'snacks.music.visualizer';

/** A stored choice as a valid one: a style's id or Off, else the default (Fluid). */
export function visualFrom(stored) {
  return stored === VISUAL_OFF || VISUAL_STYLES.some((style) => style.id === stored) ? stored : DEFAULT_VISUAL;
}

/** The Visualizer menu (components/menu.js items): the styles, then Off; the current one checked. */
export function visualMenu(current, pick) {
  const chosen = visualFrom(current);
  return [
    ...VISUAL_STYLES.map((style) => ({ label: style.label, checked: style.id === chosen, onSelect: () => pick(style.id) })),
    { kind: 'separator' },
    { label: 'Off', checked: chosen === VISUAL_OFF, onSelect: () => pick(VISUAL_OFF) },
  ];
}

/** How far the volume lowers what the analyser hears, in dB (0 at full volume or muted; never below -50). */
export function levelDb(volume, muted) {
  const level = muted ? 0 : Math.min(1, Number(volume) || 0);
  return level > 0 ? Math.max(-50, 20 * Math.log10(level)) : 0;
}

/** The choice this device last made (Fluid when none). */
export function rememberedVisual(storage = globalThis.localStorage) {
  try {
    return visualFrom(storage?.getItem(VISUAL_PREF));
  } catch {
    return DEFAULT_VISUAL;
  }
}

/** Remembers the choice on this device. */
export function rememberVisual(id, storage = globalThis.localStorage) {
  try {
    storage?.setItem(VISUAL_PREF, visualFrom(id));
  } catch {
    /* storage unavailable */
  }
}
