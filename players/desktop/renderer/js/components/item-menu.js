// Context menu for a title (right-click, TV long-press OK, the card's "more" button):
// Play/Resume · My List · Mark watched/unwatched · Remove from Continue watching · Go to show/album.
//
//   openItemMenu(item, anchorElement, { continueRow: true, onPlay: (target) => player.play(target) })
//   Options: details: true adds "More info" (detail page) for movies/shows/seasons;
//   list: false hides the My List entry (e.g. episodes); onContinueChange(item, removed) is called with
//   true before "Remove from Continue watching" is sent (optimistic hide) and false if it fails.

import { html } from '../core/render.js';
import { actions } from '../core/actions.js';
import { userState } from '../core/store.js';
import { hrefFor } from '../core/routes.js';
import { openMenu } from './menu.js';
import { toast, toastError } from './toast.js';
import { isWatched } from './card.js';

const WATCHABLE = new Set(['movie', 'show', 'season', 'episode']);

/** Toggles My List with optimistic UI and a toast. */
export async function toggleMyList(item) {
  const next = !userState.of(item)?.inMyList;
  try {
    await actions.setInMyList(item, next);
    toast(next ? `Added ${item.title} to My List` : `Removed ${item.title} from My List`, { kind: 'success', id: `list-${item.id}` });
  } catch (error) {
    toastError(error, "Couldn't update My List.");
  }
}

export async function toggleWatched(item) {
  const watched = !isWatched(item);
  try {
    await actions.setWatched(item, watched);
    toast(watched ? 'Marked as watched' : 'Marked as unwatched', { kind: 'success', id: `watched-${item.id}` });
  } catch (error) {
    toastError(error, "Couldn't update watched status.");
  }
}

export function openItemMenu(item, anchor, { continueRow = false, onPlay, details = false, list = true, onContinueChange } = {}) {
  const state = userState.of(item);
  const listed = Boolean(state?.inMyList);
  const resumable = state && !state.completed && state.positionSeconds > 0;
  const entries = [];
  if (onPlay && item.type !== 'artist') {
    entries.push({ label: resumable ? 'Resume' : 'Play', icon: 'play', onSelect: () => onPlay({ itemId: item.id }, item) });
  }
  if (details && item.type !== 'episode' && item.type !== 'track' && hrefFor(item)) {
    entries.push({ label: 'More info', icon: 'info', onSelect: () => { location.hash = hrefFor(item); } });
  }
  if (list) entries.push({ label: listed ? 'Remove from My List' : 'Add to My List', icon: listed ? 'check' : 'plus', onSelect: () => toggleMyList(item) });
  if (WATCHABLE.has(item.type)) {
    const watched = isWatched(item, state);
    entries.push({ label: watched ? 'Mark as unwatched' : 'Mark as watched', icon: watched ? 'check-circle-solid' : 'check-circle', onSelect: () => toggleWatched(item) });
  }
  if (continueRow) {
    entries.push({
      label: 'Remove from Continue watching',
      icon: 'remove',
      onSelect: async () => {
        onContinueChange?.(item, true);
        try {
          await actions.removeFromContinue(item);
          toast('Removed from Continue watching', { kind: 'success' });
        } catch (error) {
          onContinueChange?.(item, false);
          toastError(error);
        }
      },
    });
  }
  const parent = item.type === 'episode' ? item.grandparent : item.type === 'track' ? item.parent : null;
  if (parent && hrefFor(parent)) {
    entries.push({ kind: 'separator' });
    entries.push({ label: item.type === 'episode' ? `Go to ${parent.title}` : `Go to album`, icon: 'arrow-right', onSelect: () => { location.hash = hrefFor(parent); } });
  }
  return openMenu({
    anchor,
    label: item.title,
    header: html`<div class="menu-label">${item.title}</div>`,
    items: entries,
    align: 'start',
  });
}
