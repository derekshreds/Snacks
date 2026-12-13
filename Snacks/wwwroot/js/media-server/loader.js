/**
 * On-demand loading of the optional media server's control-panel code.
 *
 * The only media-server module every page loads (main.js imports it). A
 * transcoder-only install never downloads anything else of the media server:
 *
 *  - its pages (`/media-server*`) import their module when one is shown,
 *    through the navigation shell's page loaders;
 *  - Settings → Media Server imports its pane the first time the tab is shown.
 *    While the media server is off, the page carries an empty pane and no
 *    navbar menu; the pane and the menu then come from
 *    `GET /media-server/fragments` ({@link mediaServerApi.getFragments});
 *  - the navbar's "Media Server" menu follows the effective state: shown (and
 *    inserted, when the page has none) while the media server is on, hidden
 *    while it is off.
 */

import { registerPageLoader, updateCurrentLink } from '../core/navigation.js';


// ---------------------------------------------------------------------------
// Page modules
// ---------------------------------------------------------------------------

/** Page name (`ViewData["Page"]`) → its module, relative to this file. */
const PAGE_MODULES = Object.freeze({
    'media-server':             './overview.js',
    'media-server-libraries':   './libraries.js',
    'media-server-catalog':     './catalog.js',
    'media-server-players':     './players.js',
    'media-server-import':      './import.js',
    'media-server-now-playing': './now-playing.js',
    'media-server-history':     './history.js',
    'media-server-encoders':    './encoders.js',
    'media-server-jobs':        './jobs.js',
});

/** The settings pane's module once requested (a promise), else null. */
let panelModule = null;

/** The fragments document once requested (a promise), else null. */
let fragments = null;

const $ = (id) => document.getElementById(id);


// ---------------------------------------------------------------------------
// Public API
// ---------------------------------------------------------------------------

/** Registers the page loader and the Settings tab hook. Call once at startup. */
export function initMediaServerLoader() {
    registerPageLoader((name) => (PAGE_MODULES[name] ? import(PAGE_MODULES[name]) : null));

    // Every way into the pane (a click, the pages' "open settings" links) shows the tab.
    document.querySelector('[data-bs-target="#mediaServerTab"]')?.addEventListener('show.bs.tab', (event) => {
        if (event.defaultPrevented) return;
        loadPanel().catch((err) => showPanelError(err));
    });
}

/**
 * Refreshes Settings → Media Server on every Settings open, once its pane has
 * been shown (before that, showing the tab loads and fills it).
 */
export function refreshMediaServerPanel() {
    panelModule?.then((module) => module.loadMediaServerPanel()).catch(() => { /* reported when it loaded */ });
}

/**
 * Shows or hides the navbar's "Media Server" menu. A page rendered while the
 * media server was off has none: showing it inserts it after the Health
 * link (workers have neither: they never run the media server).
 *
 * @param {boolean} enabled
 * @returns {Promise<void>}
 */
export async function setMediaServerNavVisible(enabled) {
    let nav = $('mediaServerNav');
    if (!nav && enabled) {
        const anchor = document.querySelector('a[data-spa-link][href="/library-health"]');
        if (!anchor) return;
        const doc = await loadFragments();
        if ($('mediaServerNav')) {
            nav = $('mediaServerNav');                       // inserted meanwhile by a concurrent call
        } else {
            const fresh = doc.getElementById('mediaServerNav');
            if (!fresh) return;
            nav = document.importNode(fresh, true);
            anchor.before(nav);
            updateCurrentLink();
        }
    }
    if (nav) nav.hidden = !enabled;
}

/**
 * Reacts to the `MediaServerStateChanged` SignalR event (another tab, a
 * cluster role change, a failed enable): the menu follows the state, and an
 * open, loaded pane reloads.
 *
 * @param {{ state: string, enabled: boolean }} change
 */
export function onMediaServerStateChanged(change) {
    setMediaServerNavVisible(!!change?.enabled).catch((err) => console.error('Media Server menu failed to load:', err));
    panelModule?.then((module) => module.onMediaServerStateChanged(change)).catch(() => { /* reported when it loaded */ });
}


// ---------------------------------------------------------------------------
// Settings pane
// ---------------------------------------------------------------------------

/** Fills the pane (from the fragments when the page has none), then imports, binds and loads it once. */
function loadPanel() {
    if (!panelModule) {
        panelModule = (async () => {
            const pane = $('mediaServerTab');
            if (pane && !$('mediaServerSettingsPanel')) {
                pane.innerHTML = '<div class="text-muted small"><i class="fas fa-spinner fa-spin me-1"></i>Loading…</div>';
                const fresh = (await loadFragments()).getElementById('mediaServerSettingsPanel');
                if (fresh) pane.replaceChildren(document.importNode(fresh, true));
            }
            const module = await import('../settings/panels/media-server-panel.js');
            module.initMediaServerPanel();
            return module;
        })();
        panelModule.catch(() => { panelModule = null; });     // a failed load is retried on the next show
    }
    return panelModule.then((module) => module.loadMediaServerPanel());
}

/** The fragments document, fetched once (a failure is retried on the next call). */
function loadFragments() {
    if (!fragments) {
        fragments = import('./api.js').then(({ mediaServerApi }) => mediaServerApi.getFragments());
        fragments.catch(() => { fragments = null; });
    }
    return fragments;
}

function showPanelError(err) {
    const pane = $('mediaServerTab');
    if (pane && !$('mediaServerSettingsPanel')) {
        pane.innerHTML = '';
        const line = document.createElement('div');
        line.className   = 'text-danger small';
        line.textContent = `Could not load the media server settings: ${err.message}`;
        pane.append(line);
    }
    console.error('Media Server settings failed to load:', err);
}
