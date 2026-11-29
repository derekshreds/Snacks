// Route swaps and the detail prefetch.
//
// Card → detail is a plain route change: the outgoing view is replaced and the new
// one fades in (layout.css, --t-route-in). The old shared-element morph is gone — it upscaled a ~230 px
// poster snapshot about 8× for 420 ms.
//
// Prefetch on dwell stays: a card that keeps focus (320 ms) or the pointer (180 ms) starts loading its
// detail, so the detail page usually opens on cached data with no skeleton.
//
//   const transitions = installViewTransitions({ store });
//   createRouter({ …, swap: transitions.swap });   // router calls swap(run, info)

const PREFETCH_POINTER_MS = 180;
const PREFETCH_FOCUS_MS = 320;

/** "#/movie/42" → { route: 'movie', id: 42 } for detail links, else null. */
function detailTarget(href) {
  const match = /^#\/(movie|show|album|artist)\/(\d+)(?:[?#]|$)/.exec(href ?? '');
  return match ? { route: match[1], id: Number(match[2]) } : null;
}

export function installViewTransitions({ store }) {
  let pending = null; // { link, timer, controller }

  function cancelPrefetch(link) {
    if (!pending || (link && pending.link !== link)) return;
    clearTimeout(pending.timer);
    pending.controller?.abort();
    pending = null;
  }

  function schedulePrefetch(link, wait) {
    const target = detailTarget(link.getAttribute('href'));
    if (!target || pending?.link === link) return;
    cancelPrefetch();
    const resource = store.item(target.id);
    if (resource.peek()) return;
    const entry = { link, timer: 0, controller: null };
    entry.timer = setTimeout(() => {
      entry.controller = new AbortController();
      resource.load({ signal: entry.controller.signal }).catch(() => {}).finally(() => {
        if (pending === entry) pending = null;
      });
    }, wait);
    pending = entry;
  }

  document.addEventListener('pointerover', (event) => {
    const link = event.target.closest?.('.card-link[href]');
    if (link) schedulePrefetch(link, PREFETCH_POINTER_MS);
  }, { passive: true });
  document.addEventListener('pointerout', (event) => {
    const link = event.target.closest?.('.card-link[href]');
    if (link && !link.contains(event.relatedTarget)) cancelPrefetch(link);
  }, { passive: true });
  document.addEventListener('focusin', (event) => {
    const link = event.target.closest?.('.card-link[href]');
    if (link) schedulePrefetch(link, PREFETCH_FOCUS_MS);
  });
  document.addEventListener('focusout', (event) => {
    const link = event.target.closest?.('.card-link[href]');
    // Keep a request that already started: the user may be activating this very card.
    if (link && pending?.link === link && !pending.controller) cancelPrefetch(link);
  });

  /** Router adapter: a plain swap (the incoming view's fade is CSS). */
  function swap(run) {
    return run();
  }

  return { swap, prefetch: schedulePrefetch };
}
