// The Home preview's fades. DOM-free, unit-tested;
// components/stage.js runs them with WAAPI (which the CSS reduced-motion switch doesn't reach, so the cap lives here).
//
//   rise      the title's picture → the clip's frame 0 (the poster), before the clip plays          600 ms
//   handover  the video over its own frame 0: a dissolve, so the compositor's few levels of
//             difference between the WebP still and the BT.709 video never show as a step      250 ms
//   in        the clip over the title's picture when there is no poster                        600 ms
//   out       a key stops it (the key's title takes the stage)                                 160 ms
//   return    the pointer stops it: with the stage's own eased return (home.css step-return)  300 ms
//   curtain   it ended by itself (its end, its limit, an error, a stall): to the title's still 600 ms
// Reduced motion (a preview only on request): every one ≤ 120 ms. A fade that is cut short starts its way back from
// where it is (fadeOutMs), never from full strength.

export const PREVIEW_FADES = Object.freeze({ rise: 600, handover: 250, in: 600, out: 160, return: 300, curtain: 600 });
export const REDUCED_FADE_MS = 120;

/** The duration of one of the preview's fades. */
export function previewFade(kind, { reduced = false } = {}) {
  const ms = PREVIEW_FADES[kind];
  if (ms === undefined) throw new RangeError(`unknown preview fade ${kind}`);
  return reduced ? Math.min(ms, REDUCED_FADE_MS) : ms;
}

/**
 * A rising layer stopped at `progress` (0–1, its WAAPI computed progress; NaN/undefined = fully up): the opacity it
 * fades out from and for how long (in proportion, at least 60 ms) — or null when nothing is up to fade.
 */
export function fadeOutFrom(progress, { duration = PREVIEW_FADES.out } = {}) {
  const from = Number.isFinite(progress) ? Math.min(1, Math.max(0, progress)) : 1;
  if (from <= 0.01) return null;
  return { from, ms: Math.max(60, Math.round(duration * from)) };
}
