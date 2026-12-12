import { animatePage, followSelection } from './panel-motion.js';

/**
 * SPA navigation shell.
 *
 * Keeps the navbar, modals, and SignalR connection alive across page changes
 * by intercepting clicks on `<a data-spa-link>` links, fetching the target
 * route via fetch(), and swapping the `#page-content` element's innerHTML
 * instead of doing a full document reload. Each rendered page declares its
 * name through `ViewData["Page"]` (rendered as `data-page` on
 * `#page-content`); page modules register init/destroy callbacks against
 * that name and the shell drives the lifecycle.
 *
 * No framework here on purpose — Snacks is a small app and a 100-line
 * navigator is easier to reason about than pulling in a router library.
 */


/** @type {Map<string, { mount?: () => void, unmount?: () => void }>} */
const PAGES = new Map();

/**
 * Loaders of pages whose module is imported on demand (the optional media
 * server's pages): each returns the import promise for a page name it owns,
 * else null.
 *
 * @type {Array<(name: string) => Promise<unknown> | null>}
 */
const LOADERS = [];

/** Currently-mounted page name (matches `#page-content[data-page]`). */
let currentPage = null;


/**
 * Registers lifecycle callbacks for a page name. Called by each page module
 * at import time. `mount` runs every time the page is shown (initial load
 * AND SPA navigation back to it); `unmount` runs before the page's content
 * is replaced, giving the page a chance to tear down timers/subscriptions
 * that would leak across navigations.
 *
 * @param {string} name
 * @param {{ mount?: () => void, unmount?: () => void }} hooks
 */
export function registerPage(name, hooks) {
    PAGES.set(name, hooks);

    // If the page is already in the DOM at registration time (initial load),
    // fire its mount immediately. Page modules are imported by main.js after
    // DOMContentLoaded, so the document is already parsed at this point.
    if (currentPage === null) {
        const root = document.getElementById('page-content');
        const dom  = root?.dataset.page || '';
        if (dom === name) {
            currentPage = name;
            try { hooks.mount?.(); }
            catch (err) { console.error(`Page mount failed (${name}):`, err); }
        }
    }
}


/**
 * Registers a loader for pages whose module is imported only when one of them
 * is shown, so a page set that is not in use costs no download. The loader
 * returns the module's import promise for a page name it owns, or null; the
 * module registers its page with {@link registerPage} as it loads, and the
 * shell mounts it once the import resolves.
 *
 * @param {(name: string) => Promise<unknown> | null} loader
 */
export function registerPageLoader(loader) {
    LOADERS.push(loader);
}


/**
 * Imports the module of page `name` when none is registered yet and a loader
 * owns the name. Resolves once it is registered (or no loader owns it).
 *
 * @param {string} name
 * @returns {Promise<void>}
 */
async function ensurePage(name) {
    if (!name || PAGES.has(name)) return;
    for (const loader of LOADERS) {
        const pending = loader(name);
        if (pending) {
            await pending;
            return;
        }
    }
}


/**
 * Initializes the SPA shell. Wires the click interceptor and `popstate`
 * handler, and fires the initial page's mount if a module was registered
 * before the shell started — or imports it when a page loader owns it (its
 * registration then mounts it, see {@link registerPage}).
 */
export function initNavigation() {
    document.addEventListener('click', onLinkClick);
    document.querySelector('.skip-link')?.addEventListener('click', (e) => {
        e.preventDefault();
        document.getElementById('page-content').focus();
    });
    updateCurrentLink();
    followSelection(document.querySelector('.nav-pages'));
    followSelection(document.querySelector('.settings-tabs'));
    animatePage(document.getElementById('page-content'), true);
    window.addEventListener('popstate', () => navigateTo(location.pathname, { push: false }));

    // First-paint mount: a page module may have registered before initNavigation
    // ran (we register at module import; init runs after); make sure its mount
    // fires for the initial route.
    const root = document.getElementById('page-content');
    const initial = root?.dataset.page || '';
    if (initial && currentPage === null && PAGES.has(initial)) {
        currentPage = initial;
        try { PAGES.get(initial).mount?.(); }
        catch (err) { console.error(`Page mount failed (${initial}):`, err); }
    } else if (initial && currentPage === null) {
        ensurePage(initial).catch((err) => console.error(`Page module failed to load (${initial}):`, err));
    }
}


/** Mark the current destination on full loads, SPA changes and late menu insertion. */
export function updateCurrentLink() {
    const path = location.pathname.replace(/\/$/, '').toLowerCase() || '/';
    for (const link of document.querySelectorAll('#appNav [data-spa-link]')) {
        if (link.pathname === path) link.setAttribute('aria-current', 'page');
        else link.removeAttribute('aria-current');
    }
}

/**
 * Click handler — intercepts `<a data-spa-link>` clicks (left-button, no
 * modifier keys) and routes them through `navigateTo`. Anything else falls
 * through to the browser's default navigation.
 */
function onLinkClick(e) {
    if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;

    const a = e.target.closest('a[data-spa-link]');
    if (!a) return;

    const href = a.getAttribute('href');
    if (!href || href.startsWith('http') || href.startsWith('//') || a.target === '_blank') return;

    e.preventDefault();
    const serverMenu = a.closest('#mediaServerNav');
    if (serverMenu) bootstrap.Dropdown.getInstance(serverMenu.querySelector('.server-menu-toggle'))?.hide();
    navigateTo(href, { push: true });
}


/**
 * Fetches the target URL, extracts the new `#page-content` block from the
 * response HTML, and swaps it in. Calls the outgoing page's `unmount` and
 * the incoming page's `mount` so timers/subscriptions cycle cleanly.
 *
 * @param {string} url
 * @param {{ push?: boolean }} [opts] When false, suppresses pushState (used by popstate).
 */
export async function navigateTo(url, { push = true } = {}) {
    try {
        const resp = await fetch(url, { headers: { 'X-SPA-Request': '1' } });
        if (!resp.ok) {
            // Hard fall back to a real navigation on non-OK so the user
            // isn't left looking at the previous page.
            location.href = url;
            return;
        }
        const html = await resp.text();
        const doc  = new DOMParser().parseFromString(html, 'text/html');
        const next = doc.getElementById('page-content');
        if (!next || next.dataset.page === 'login') {
            location.href = url;
            return;
        }

        // Tear down the outgoing page first.
        const outgoing = PAGES.get(currentPage);
        try { outgoing?.unmount?.(); }
        catch (err) { console.error(`Page unmount failed (${currentPage}):`, err); }

        // Swap content and update history before mount so the new page can
        // consult `location` if it wants to (e.g. parse query params).
        const root = document.getElementById('page-content');
        root.innerHTML       = next.innerHTML;
        root.dataset.page    = next.dataset.page || '';

        const newTitle = doc.querySelector('title')?.textContent;
        if (newTitle) document.title = newTitle;

        if (push) history.pushState({}, '', url);
        updateCurrentLink();
        animatePage(root);

        currentPage = root.dataset.page || null;

        // A page whose module loads on demand: import it first. If the user
        // navigated on meanwhile, that navigation mounts its own page.
        const name = currentPage;
        if (name && !PAGES.has(name)) {
            try { await ensurePage(name); }
            catch (err) { console.error(`Page module failed to load (${name}):`, err); }
            if (currentPage !== name) return;
        }

        // Mount the incoming page.
        const incoming = PAGES.get(currentPage);
        try { incoming?.mount?.(); }
        catch (err) { console.error(`Page mount failed (${currentPage}):`, err); }

        // Reset scroll the way a real navigation would. This avoids the
        // dashboard inheriting the queue page's scroll position.
        window.scrollTo({top: 0, behavior: 'instant'});
        root.focus({ preventScroll: true });
    } catch (err) {
        console.error('SPA navigation failed:', err);
        location.href = url;
    }
}
