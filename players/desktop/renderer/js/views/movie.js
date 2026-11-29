// Movie page (#/movie/:id): the header in the Home panel's language — a native-aspect picture, the title box, facts
// (with "ends HH:MM"), one status line ("1h 12m left · ends 11:20 PM"), progress, the premise, the people — and the
// action row: Play/Resume, Trailer, My List, Mark watched, the version (when there are several) and More (play from
// the beginning, remove from Continue watching). Below: cast & crew → person pages, More like this, About and the
// technical details of the selected version.
// Data: GET /items/{id} through the store (cached render on back, ETag revalidation, SSE patches).

import { html, nothing, vars } from '../core/render.js';
import { userState } from '../core/store.js';
import { actions as itemActions } from '../core/actions.js';
import { icon } from '../components/icons.js';
import { openMenu } from '../components/menu.js';
import { toast, toastError } from '../components/toast.js';
import { actionButton, detailHeader, detailHeaderSkeleton } from '../components/detail-header.js';
import { castRow } from '../components/cast-row.js';
import {
  loadDetail, detailError, headerModel, listButton, watchedButton, trailerButton, moreButton, aboutSection, techDetails,
  relatedShelf, pageVars, premiseOf,
} from './detail-common.js';
import { defaultVersionId, leafPlayModel, unplayableMessage, versionOptions } from './detail-model.js';
import { playability } from '../core/playability.js';
import { play, playIntent } from './playback.js';

function createPage(ctx) {
  const restored = ctx.restored ?? {};
  const page = {
    item: undefined,
    versionId: restored.versionId ?? null, // user's explicit pick; null = server default
    techOpen: Boolean(restored.techOpen),
  };

  function selectedVersion(item) {
    const versions = item.versions ?? [];
    const id = page.versionId ?? defaultVersionId(versions);
    return versions.find((version) => version.id === id) ?? versions[0] ?? null;
  }

  function start(item, { restart = false } = {}) {
    const version = selectedVersion(item);
    if (item.available === false) {
      toast(`${item.title} isn't available right now.`, { kind: 'error', id: 'unavailable' });
      return;
    }
    if (version && version.playable === false) {
      toast(unplayableMessage(version.unplayableReason), { kind: 'error', id: 'unplayable' });
      return;
    }
    const pickedOther = page.versionId !== null && page.versionId !== defaultVersionId(item.versions);
    play({ itemId: item.id, versionId: pickedOther ? page.versionId : null, startPositionSeconds: restart ? 0 : null }, item);
  }

  function chooseVersion(item, anchor) {
    const current = selectedVersion(item)?.id;
    openMenu({
      anchor,
      label: 'Version',
      align: 'start',
      className: 'version-menu',
      items: versionOptions(item.versions).map((option) => ({
        label: option.label,
        hint: option.playable ? option.hint : "Can't play here",
        checked: option.id === current,
        onSelect: () => {
          page.versionId = option.id;
          draw(page.item);
        },
      })),
    });
  }

  async function removeFromContinue(item) {
    try {
      await itemActions.removeFromContinue(item);
      toast('Removed from Continue watching', { kind: 'success' });
    } catch (error) {
      toastError(error);
    }
  }

  function versionButton(item, version) {
    if ((item.versions?.length ?? 0) < 2) return nothing;
    const label = version?.label ?? 'Default';
    return html`<button class="select-button detail-version" data-look="platter" data-focus-key="version" aria-haspopup="menu"
        aria-label=${`Version: ${label}. Choose a version`} @click=${(event) => chooseVersion(item, event.currentTarget)}>
      <span class="detail-version-label">${label}</span>${icon('chevron-down')}
    </button>`;
  }

  function actions(item, model, version) {
    const blocked = item.available === false || version?.playable === false;
    return html`
      ${actionButton({ icon: 'play', label: model.label, primary: true, key: 'play', autofocus: true, disabled: blocked, extraClass: 'detail-play', onClick: () => start(item) })}
      ${trailerButton(item.trailers, item.title)}
      ${listButton(item)}
      ${watchedButton(item)}
      ${versionButton(item, version)}
      ${moreButton([
        model.resumable ? { label: 'Play from the beginning', icon: 'refresh', onSelect: () => start(item, { restart: true }) } : null,
        model.resumable ? { label: 'Remove from Continue watching', icon: 'remove', onSelect: () => removeFromContinue(item) } : null,
      ], { label: item.title })}`;
  }

  function notice(item, version) {
    let message = null;
    if (item.available === false) message = "This title is offline right now. It will play again once its file is back.";
    else if (version?.playable === false) message = unplayableMessage(version.unplayableReason);
    else {
      // A device-specific 422 from an earlier play attempt (the server's own sentence). Play stays
      // enabled: the answer can change (another version, the Dynamic range setting).
      const pickedOther = page.versionId !== null && page.versionId !== defaultVersionId(item.versions);
      message = playability.of(item.id, pickedOther ? page.versionId : null)?.message || null;
    }
    return message ? html`<p class="detail-notice" role="note">${icon('alert')}<span>${message}</span></p>` : nothing;
  }

  function template(item) {
    const state = userState.of(item);
    const version = selectedVersion(item);
    const timed = { ...item, durationSeconds: version?.durationSeconds ?? item.durationSeconds };
    const model = leafPlayModel(timed, state);
    const header = headerModel(timed, { state });
    return html`<div class="detail-page detail-page--movie" ${vars(pageVars(item))}>
      ${detailHeader({
        title: item.title,
        ...header,
        actions: actions(item, model, version),
        progress: model.resumable ? { fraction: model.fraction } : null,
        overview: premiseOf(item),
        notice: notice(item, version),
      })}
      <div class="detail-body">
        ${castRow(item.cast, { crew: item.crew, rowId: 'cast' })}
        ${relatedShelf(item.related)}
        <div class="detail-columns">
          ${aboutSection(item)}
          ${techDetails(version, {
            open: page.techOpen,
            versionLabel: version?.label,
            onToggle: (open) => {
              page.techOpen = open;
              draw(page.item);
            },
          })}
        </div>
      </div>
    </div>`;
  }

  function draw(item) {
    page.item = item;
    if (!item) {
      ctx.render(html`<div class="detail-page detail-page--movie">${detailHeaderSkeleton()}</div>`);
      return;
    }
    ctx.setTitle(item.title);
    ctx.render(template(item));
  }

  return { page, draw };
}

export default {
  title: 'Movie',

  async mount(ctx) {
    const { page, draw } = createPage(ctx);
    ctx.page = page;
    ctx.onCleanup(playIntent()); // the player module and the audio path, warmed for its Play
    // Header state (Resume/progress, My List, watched) reads the user-state Map: patch in place.
    ctx.subscribe(userState, (ids) => {
      if (page.item && ids.has(page.item.id)) draw(page.item);
    });
    ctx.subscribe(playability, (id) => {
      if (page.item && (id === null || id === page.item.id)) draw(page.item);
    });
    await loadDetail(ctx, {
      types: ['movie'],
      draw,
      renderError: (error, retry) => detailError(ctx, error, retry),
    });
  },

  snapshot(ctx) {
    return { versionId: ctx.page?.versionId ?? null, techOpen: ctx.page?.techOpen ?? false };
  },
};
