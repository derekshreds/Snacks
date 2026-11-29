// Person page (#/person/:id): the portrait (a circle, never ringed), the name in display type and what this library
// holds of theirs (GET /people/{id} → { person, items }): "Known for" — their best-rated titles as lifting posters —
// then, when there are more titles than that row shows, the filmography as rows by year (one focus column, one
// sliding row highlight). The server sends no roles or biography; the page invents none.

import { html, nothing, repeat, vars } from '../core/render.js';
import { store, userState } from '../core/store.js';
import { isAbortError } from '../core/api.js';
import { artUrl, snapUp } from '../core/images.js';
import { hrefFor } from '../core/routes.js';
import { platterFor } from '../core/platter.js';
import { formatRating, formatRuntime, initials, joinMeta } from '../core/format.js';
import { icon } from '../components/icons.js';
import { posterCard } from '../components/card.js';
import { openItemMenu, toggleMyList } from '../components/item-menu.js';
import { emptyState, errorState } from '../components/empty-state.js';
import { skeletonCard } from '../components/skeleton.js';
import { personRowKind, personSections } from './detail-model.js';
import { pageVars } from './detail-common.js';
import { avatarHue } from './home-reasons.js';
import { playItem } from './playback.js';

// The portrait's CSS size in root ems (detail.css .person-portrait): requested at that size × DPR, one file, eager.
const PORTRAIT_REM = 12;

function portrait(person) {
  const rem = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
  const url = artUrl(person.profile, snapUp(PORTRAIT_REM * rem * (globalThis.devicePixelRatio || 1)));
  return html`<div class="person-portrait" aria-hidden="true" ${vars({ '--type-h': avatarHue(person.name) })}>
    ${url ? html`<img class="art" src=${url} alt="" decoding="async" fetchpriority="high" draggable="false"
        @load=${(event) => event.currentTarget.toggleAttribute('data-loaded', true)}
        @error=${(event) => { event.currentTarget.toggleAttribute('data-failed', true); event.currentTarget.nextElementSibling?.removeAttribute('hidden'); }}>` : nothing}
    <div class="art-fallback person-initials" ?hidden=${Boolean(url)}>${initials(person.name)}</div>
  </div>`;
}

function creditRow(item) {
  const href = hrefFor(item);
  const score = formatRating(item.communityRating);
  return html`<li class="person-credit">
    <a class="row-button person-credit-link" data-look="row" href=${href ?? nothing} data-focus-key=${`credit-${item.id}`}>
      <span class="person-credit-year">${item.year ?? '—'}</span>
      <span class="row-button-title" dir="auto">${item.title}</span>
      <span class="row-button-meta">${joinMeta([personRowKind(item), formatRuntime(item.runtimeMinutes), score ? `★ ${score}` : null])}</span>
      ${icon('chevron-right')}
    </a>
  </li>`;
}

export default {
  title: 'Person',

  async mount(ctx) {
    const id = Number(ctx.params.id);
    const resource = store.resource(`/people/${Number.isInteger(id) && id > 0 ? id : 0}`);
    const cardOptions = {
      onToggleList: toggleMyList,
      onMenu: (item, anchor) => openItemMenu(item, anchor, { onPlay: (_target, menuItem) => playItem(menuItem) }),
    };
    let data = resource.peek();

    // The filmography's one sliding row highlight (the episode list's recipe).
    const rowPlatter = platterFor(() => ctx.root.querySelector('.person-credits[data-focus-zone]'), (rows) => ({
      orientation: 'vertical',
      className: 'platter--row',
      items: () => [...rows.querySelectorAll(':scope > .person-credit > .person-credit-link')],
    }));
    ctx.onCleanup(() => rowPlatter.destroy());

    const draw = () => {
      if (!data) {
        ctx.render(html`<div class="page person-page" aria-busy="true">
          <header class="person-header"><div class="person-portrait skeleton"></div>
            <div class="person-heading"><div class="skeleton skeleton-title person-skeleton-name"></div><div class="skeleton skeleton-line short"></div></div></header>
          <div class="static-grid">${Array.from({ length: 6 }, () => skeletonCard('poster'))}</div>
        </div>`);
        rowPlatter();
        return;
      }
      const { person, items = [] } = data;
      ctx.setTitle(person.name);
      const { knownFor, filmography, summary } = personSections(items);
      // The page's colour field: the person's own hue (their portrait circle's) with the glow of the title they are
      // best known for; the top bar is transparent over it at the top, like a title page's.
      ctx.render(html`<div class="page person-page" ${vars({ ...(knownFor[0] ? pageVars(knownFor[0]) : {}), '--person-h': avatarHue(person.name) })}>
        <header class="person-header">
          ${portrait(person)}
          <div class="person-heading">
            <h1 class="person-name" dir="auto">${person.name}</h1>
            <p class="person-meta">${summary}</p>
          </div>
        </header>
        ${knownFor.length
          ? html`<section class="person-section" data-focus-section aria-labelledby="person-known">
              <h2 class="detail-section-title" id="person-known">Known for</h2>
              <div class="static-grid person-grid" role="list" data-focus-zone="grid" data-focus-zone-key="known-for" data-focus-collection
                  ?data-few=${knownFor.length <= 4}>
                ${repeat(knownFor, (item) => item.id, (item, index) => html`<div role="listitem">${posterCard(item, { ...cardOptions, autofocus: index === 0 })}</div>`)}
              </div>
            </section>`
          : emptyState({ icon: 'user', title: `No titles with ${person.name}`, body: 'Titles appear here when they are in a library your profile can see.' })}
        ${filmography.length ? html`<section class="person-section" data-focus-section aria-labelledby="person-filmography">
            <h2 class="detail-section-title" id="person-filmography">Filmography</h2>
            <ol class="person-credits" data-focus-zone="column" data-focus-zone-key="filmography">
              ${repeat(filmography.flatMap((group) => group.items), (item) => item.id, creditRow)}
            </ol>
          </section>` : nothing}
      </div>`);
      rowPlatter();
    };

    // Cards read user state from the Map; re-render when one of this page's titles changes.
    ctx.subscribe(userState, (ids) => {
      if (data?.items?.some((item) => ids.has(item.id))) draw();
    });
    ctx.subscribe(resource, (next) => {
      data = next;
      draw();
    });
    draw();
    try {
      data = await resource.load({ signal: ctx.signal });
      draw();
    } catch (error) {
      if (isAbortError(error)) return;
      ctx.render(html`<div class="page">${errorState(error, { onRetry: () => resource.load({ force: true }).then((next) => { data = next; draw(); }, () => {}) })}</div>`);
    }
  },
};
