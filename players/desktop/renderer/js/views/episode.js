// Episode route (#/episode/:id): an episode is shown on its show page — its season selected, the
// row highlighted and focused. This view resolves the episode's show and season, then replaces the
// history entry with #/show/:showId?season=N&episode=:id (Back returns to where the user came from).
// Cards that already know the show link there directly (detail-model.js episodeHref).

import { html } from '../core/render.js';
import { store } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { detailHeaderSkeleton } from '../components/detail-header.js';
import { detailError } from './detail-common.js';
import { episodeHref } from './detail-model.js';

export default {
  title: 'Episode',

  async mount(ctx) {
    const id = Number(ctx.params.id);
    ctx.render(html`<div class="detail-page detail-page--show">${detailHeaderSkeleton()}</div>`);
    if (!Number.isInteger(id) || id <= 0) {
      detailError(ctx, Object.assign(new Error('Not found'), { code: 'not_found' }));
      return;
    }
    const resource = store.item(id);
    try {
      const episode = resource.peek() ?? await resource.load({ signal: ctx.signal });
      if (episode?.type !== 'episode') {
        const fallback = episode?.type === 'show' ? `/show/${episode.id}` : '/home';
        ctx.navigate(fallback, { replace: true });
        return;
      }
      const href = episodeHref(episode);
      if (href) ctx.navigate(href.slice(1), { replace: true });
      else detailError(ctx, Object.assign(new Error("This episode's show isn't available."), { code: 'not_found' }));
    } catch (error) {
      if (isAbortError(error)) return;
      const mergedInto = error?.body?.mergedInto;
      if (error?.code === 'not_found' && Number.isInteger(mergedInto)) {
        ctx.navigate(`/episode/${mergedInto}`, { replace: true });
        return;
      }
      detailError(ctx, error, () => ctx.navigate(ctx.route.path, { replace: true }));
    }
  },
};
