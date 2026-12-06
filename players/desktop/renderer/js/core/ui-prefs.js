// UI preferences: small per-device conveniences, kept in the shell's device prefs (electron/prefs.cjs allow-list:
// `prefs.device.{homePreviews, highVisibilityFocus, navigationSounds}`), so they live with TV mode and Reduce motion in
// userData/preferences.json instead of the renderer's localStorage. Reads are synchronous (shell.prefs keeps a cached
// copy after boot) and every value is validated.
//
//   uiPrefs.get('highVisibilityFocus')          → boolean
//   uiPrefs.set('homePreviews', 'off')          → true when the value is valid (saved in the background)
//   uiPrefs.subscribe((prefs) => …)             → unsubscribe; fn({ homePreviews, highVisibilityFocus }) on a change
//   migrateUiPrefs()                            once at boot, after shell.prefs.load(): moves values an older build left
//                                               in localStorage into the shell, then forgets them
//   applyUiPrefs()                              html[data-focus-hv] from highVisibilityFocus (main.js, and on changes)
//   isTv()                                      TV mode is on (html[data-tv], set from the device's TV mode pref)

import { shell } from './shell.js';

/**
 * TV mode (html[data-tv]): main.js sets it from the shell's device prefs at boot and on every change, so this reads the
 * live value at call time. The one definition the views, components and player share. The focus engine
 * keeps its own one-line check (focus.js isTvMode) so it imports nothing beyond its model, motion and keys modules.
 */
export const isTv = () => globalThis.document?.documentElement?.hasAttribute('data-tv') === true;

const LEGACY_PREFIX = 'snacks.ui.'; // the localStorage keys older builds used
const SPEC = {
  homePreviews: { fallback: 'on', valid: (value) => value === 'on' || value === 'off' },
  highVisibilityFocus: { fallback: false, valid: (value) => typeof value === 'boolean' },
  // The cursor's tick (core/nav-sound.js): on unless turned off.
  navigationSounds: { fallback: true, valid: (value) => typeof value === 'boolean' },
};

const listeners = new Set();
let last = null; // the last snapshot listeners saw (shell prefs change for many reasons: only ours notify)

function read(name) {
  const spec = SPEC[name];
  if (!spec) return undefined;
  const value = shell.prefs.get().device?.[name];
  return spec.valid(value) ? value : spec.fallback;
}

function snapshot() {
  return Object.fromEntries(Object.keys(SPEC).map((name) => [name, read(name)]));
}

function changed(prefs) {
  return !last || Object.keys(SPEC).some((name) => last[name] !== prefs[name]);
}

function notify() {
  const prefs = snapshot();
  if (!changed(prefs)) return;
  last = prefs;
  applyUiPrefs();
  for (const fn of [...listeners]) {
    try {
      fn(prefs);
    } catch (error) {
      globalThis.reportError?.(error);
    }
  }
}

let wired = false;
function wire() {
  if (wired) return;
  wired = true;
  last = snapshot();
  shell.prefs.subscribe(() => notify());
}

export const uiPrefs = {
  get: read,
  all: snapshot,
  set(name, value) {
    const spec = SPEC[name];
    if (!spec || !spec.valid(value)) return false;
    wire();
    // The cached copy changes at once (synchronous reads see it); the shell write follows. Without a shell (tests,
    // a failed write) the value still lasts for this app session.
    shell.prefs.set({ device: { [name]: value } }).catch(() => {});
    notify();
    return true;
  },
  subscribe(fn) {
    wire();
    listeners.add(fn);
    return () => listeners.delete(fn);
  },
};

/** Moves an older build's localStorage values into the shell once (only where the shell still has its default). */
export async function migrateUiPrefs() {
  wire();
  let storage = null;
  try {
    storage = globalThis.localStorage ?? null;
  } catch {
    return;
  }
  if (!storage) return;
  const device = {};
  for (const [name, spec] of Object.entries(SPEC)) {
    let raw = null;
    try {
      raw = storage.getItem(LEGACY_PREFIX + name);
    } catch {
      return;
    }
    if (raw === null) continue;
    try {
      const value = JSON.parse(raw);
      if (spec.valid(value) && read(name) === spec.fallback && value !== spec.fallback) device[name] = value;
    } catch {
      /* unreadable legacy value: dropped */
    }
  }
  try {
    if (Object.keys(device).length) await shell.prefs.set({ device });
    for (const name of Object.keys(SPEC)) storage.removeItem(LEGACY_PREFIX + name);
  } catch {
    /* the shell refused or storage is gone: keep the legacy values for the next boot */
  }
  notify();
}

/** Reflects the preferences on <html> (High-visibility focus: html[data-focus-hv]). */
export function applyUiPrefs() {
  const root = globalThis.document?.documentElement;
  if (!root) return;
  const on = read('highVisibilityFocus') === true;
  if (root.hasAttribute('data-focus-hv') !== on) root.toggleAttribute('data-focus-hv', on);
}
