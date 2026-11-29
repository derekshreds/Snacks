// The focus engine's wiring into the key router and the hash router — one module, used by the app (main.js) and by the
// in-tree engine test's fixture (electron/smoke/focus-fixture.mjs), so that test exercises the app's own adapters
// rather than a copy kept in step by hand.
//
//   keys.configure({ ...keysFocusEnv(), isTvMode, isFullscreen, exitFullscreen, media, openSearch, openKeyboard })
//   createRouter({ …, focus: routerFocus({ restore, initial }), swap: (run) => swapWithFocus(outlet, run) })

import {
  moveFocus, moveCap, revealCaret, wrapTab, describeFocus, findFocusable, focusZoneIndex, focusReturn, focusReturnFirst,
  captureFocusState, beginVisit, setNavigating,
} from './focus.js';
import { isEditable } from './keys.js';

/** What OK activates on key-up on TV (keys.js); the player stage and text fields keep keydown. */
export const ACTIVATABLE = 'a[href], button:not([disabled]), [role="button"], [role^="menuitem"], [role="option"], [role="tab"], [role="switch"], [role="radio"]';

/**
 * keys.configure's focus half: moves, their caps, the caret, Tab wrap, what OK activates, and the steps of a layer's
 * return order (keys.js pop: the opener, its focus key, its zone and index, the view's first item — so a return never
 * leaves focus on <body>). Every return step focuses by focusReturn's rules, so in pointer modality none of them
 * scrolls.
 */
export function keysFocusEnv() {
  return {
    moveFocus,
    moveCap,
    revealCaret,
    wrapTab,
    isActivatable: (target) => Boolean(target?.matches?.(ACTIVATABLE)) && !isEditable(target),
    describeFocus,
    findFocusable: (key, scope) => findFocusable(key, scope ?? document),
    focusZoneIndex: (zoneKey, index, scope) => focusZoneIndex(zoneKey, index, scope ?? document),
    focusElement: (element, { reveal = true } = {}) => focusReturn(element, { reveal }),
    focusFirst: (scope) => {
      const view = scope?.querySelector?.('#view') ?? null;
      return Boolean((view && focusReturnFirst(view)) || (scope && focusReturnFirst(scope)));
    },
  };
}

/** The router's focus adapter: the state captured per history entry, its restore, the initial focus, a new visit per mount. */
export function routerFocus({ restore, initial }) {
  return {
    capture: (scope) => captureFocusState(scope),
    restore,
    initial,
    beginVisit: () => beginVisit(),
  };
}

/**
 * Runs a route swap with focus parked on the outlet (never <body>) until the new view's initial focus or restore lands,
 * so keys keep working and focus is never "lost" between the two screens; focus loss belongs to the router meanwhile.
 */
export async function swapWithFocus(outlet, run) {
  setNavigating(true);
  if (outlet?.contains(document.activeElement)) outlet.focus({ preventScroll: true });
  try {
    return await run();
  } finally {
    setNavigating(false);
  }
}
