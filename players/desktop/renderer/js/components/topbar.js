// <snacks-topbar>: wordmark · Home · Movies · TV Shows · Music · My List — search — avatar menu.
// Transparent over a hero, solid after scrolling (html[data-scrolled], driven by an IntersectionObserver
// sentinel, not a scroll handler); opaque in TV mode. No backdrop blur anywhere.
// Highlight: one sliding platter (core/platter.js) behind the route tabs — grey at
// the current route's tab, sliding to the current tab and turning white with a dark label. Search is a
// button platter, the avatar lifts. Never a ring, never a second indicator.

import { Component, defineComponent, html, nothing } from '../core/render.js';
import { session } from '../core/session.js';
import { tabs } from '../core/routes.js';
import { attachPlatter } from '../core/platter.js';
import { avatar } from './avatar.js';
import { icon } from './icons.js';
import { openAccountMenu } from './account-menu.js';

class SnacksTopbar extends Component {
  static props = ['tab', 'onSearch'];

  #platter = null;

  connected() {
    this.subscribe(session.state, () => this.requestUpdate());
  }

  updated() {
    const nav = this.querySelector('.topbar-nav');
    if (nav && !this.#platter) {
      this.#platter = attachPlatter(nav, {
        orientation: 'horizontal',
        className: 'platter--nav',
        items: () => [...nav.querySelectorAll('.topbar-link')],
        selected: () => nav.querySelector('.topbar-link[aria-current="page"]'),
      });
    } else {
      this.#platter?.update();
    }
  }

  disconnected() {
    this.#platter?.destroy();
    this.#platter = null;
  }

  render() {
    const profile = session.activeProfile;
    const mac = /mac/i.test(navigator.platform || navigator.userAgent);
    // One row zone for the whole bar, so Left/Right run from the tabs to Search and the avatar
    // (separate zones would stop at the last tab). Entered at the current route's tab (memory off); Down
    // on Home goes to the rail's current tile (views/home.js takes the key first; the panel actions are the
    // fallback), elsewhere by beam. The wordmark is pointer-only: out of the engine (data-focus-skip) and out of the Tab
    // order too (tabindex -1), so a Tab out of Home's rail lands on the Home tab, which shows where it is.
    return html`<nav class="topbar" aria-label="Main" data-focus-zone="row" data-focus-zone-key="topbar" data-focus-memory="off"
        data-focus-down=${this.tab === 'home' ? 'home-actions' : nothing}>
      <a class="topbar-brand" href="#/home" aria-label="Snacks home" tabindex="-1" data-focus-skip>
        <img src="assets/snacks-mark.png" alt="" width="28" height="28"><span>snacks</span>
      </a>
      <div class="topbar-nav">
        ${tabs.map((tab) => html`<a class="topbar-link" href=${tab.href} data-look="platter-item" data-focus-key="topbar:${tab.id}"
            aria-current=${this.tab === tab.id ? 'page' : 'false'} ?data-focus-entry=${this.tab === tab.id}>${tab.label}</a>`)}
      </div>
      <div class="topbar-actions">
        <button class="topbar-search" data-look="platter" data-focus-key="topbar:search" aria-label="Search" aria-current=${this.tab === 'search' ? 'page' : 'false'}
            @click=${() => this.onSearch?.()}>
          ${icon('search')}<span class="topbar-search-label">Search</span><kbd>${mac ? '⌘K' : 'Ctrl K'}</kbd>
        </button>
        <button class="topbar-account" data-look="lift" data-focus-key="topbar:account" aria-label="Account: ${profile?.displayName ?? 'profile'}" aria-haspopup="menu"
            @click=${(event) => openAccountMenu(event.currentTarget)}>
          ${avatar(profile, { size: 'sm' })}
        </button>
      </div>
    </nav>`;
  }
}

defineComponent('snacks-topbar', SnacksTopbar);
export { SnacksTopbar };
