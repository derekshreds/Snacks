/**
 * `/media-server/catalog` page (optional media server module).
 *
 * Shows how titles were recognized and lets the admin correct it:
 *  - matcher status (provider, live progress, waiting/paused warnings) and
 *    counts per match state, which double as quick filters;
 *  - a filtered, paged list of titles (needs attention / unmatched /
 *    ambiguous / matched / by you / locked / all; type; library; search)
 *    with the reason a title is not matched and when it is retried;
 *  - Fix match (search TMDB, or enter an id): a show-level fix moves the
 *    whole show and merges it with a title that already has the id, keeping
 *    watch history; artists and albums search MusicBrainz instead (counts
 *    follow the type filter); Refresh one title; Unmatch (artists, albums);
 *    Lock / unlock; Refresh all;
 *  - Details with every file (version) of a movie, episode or track and
 *    Split, which moves one file onto the title it really is.
 *
 * Live updates: main.js re-dispatches `MediaServerCatalogStatus` (matcher
 * progress) as `snacks:media-server-catalog` and `MediaServerLibraryStatus`
 * as `snacks:media-server-library`; the list reloads shortly after either
 * (debounced). While the matcher works a slow poll covers a dropped SignalR
 * connection.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';
import { openModal, closeModal, showConfirmModal } from '../utils/modal-controller.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const MATCHER_STATES = {
    idle:        { text: 'Idle',              cls: 'text-bg-secondary', icon: 'fa-circle-check' },
    matching:    { text: 'Matching',          cls: 'text-bg-info',      icon: 'fa-spinner fa-spin' },
    waiting:     { text: 'Waiting for TMDB',  cls: 'text-bg-warning',   icon: 'fa-hourglass-half' },
    paused:      { text: 'Paused',            cls: 'text-bg-danger',    icon: 'fa-circle-pause' },
    unavailable: { text: 'Not matching',      cls: 'text-bg-warning',   icon: 'fa-plug-circle-xmark' },
};
const TMDB_TURNED_OFF = { text: 'Not matching', cls: 'text-bg-secondary', icon: 'fa-circle-info' };

const MATCH_BADGES = {
    matched:   { text: 'Matched',        cls: 'text-bg-success' },
    manual:    { text: 'Matched by you', cls: 'text-bg-primary' },
    unmatched: { text: 'Unmatched',      cls: 'text-bg-warning' },
    local:     { text: 'From tags',      cls: 'text-bg-secondary' },
};

const ISSUE_LABELS = {
    notfound:      'No match found',
    ambiguous:     'Several titles match',
    needsyear:     'Needs a year',
    gone:          'No longer available',
    providererror: 'Lookup failed',
};

const COUNT_TILES = [
    ['unmatched', 'Unmatched',      'unmatched'],
    ['ambiguous', 'Ambiguous',      'ambiguous'],
    ['matched',   'Matched',        'matched'],
    ['manual',    'Matched by you', 'manual'],
    ['locked',    'Locked',         'locked'],
];

const PAGE_SIZE      = 50;
const RELOAD_DELAY   = 1500;
const BUSY_POLL_MS   = 5000;
const SEARCH_DELAY   = 350;

const $ = (id) => document.getElementById(id);

let mounted        = false;
let items          = new Map();   // id → CatalogEntry on the current page
let total          = 0;
let skip           = 0;
let filters        = { state: 'attention', type: 'movie,show', libraryId: '', q: '' };
let status         = null;        // { matcher, counts, arr }
let libraryNames   = new Map();
let matchItem      = null;        // title in the fix-match modal
let detail         = null;        // detail shown in the details modal
let splitTarget    = null;        // { leafId, leafType, file, title }
let reloadTimer    = null;
let pollTimer      = null;
let searchTimer    = null;
let loadGeneration = 0;


// ---------------------------------------------------------------------------
// Formatting
// ---------------------------------------------------------------------------

const fmtNumber = (n) => Number(n ?? 0).toLocaleString();

function plural(n, one, many = `${one}s`) {
    return `${fmtNumber(n)} ${n === 1 ? one : many}`;
}

/** "5 minutes ago" / "in 2 hours" relative to now. */
function relativeTime(iso) {
    if (!iso) return null;
    const diff = (new Date(iso).getTime() - Date.now()) / 1000;
    const abs  = Math.abs(diff);
    const [value, unit] =
        abs < 45     ? [0, 'now']
      : abs < 3600   ? [Math.round(abs / 60), 'minute']
      : abs < 86400  ? [Math.round(abs / 3600), 'hour']
      : [Math.round(abs / 86400), 'day'];
    if (unit === 'now') return 'just now';
    const text = `${value} ${unit}${value === 1 ? '' : 's'}`;
    return diff < 0 ? `${text} ago` : `in ${text}`;
}

function formatBytes(bytes) {
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let value = Number(bytes ?? 0);
    let unit  = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}

function artworkUrl(key, width = 92) {
    return key ? `/api/media-server/artwork/${encodeURIComponent(key)}?w=${width}` : null;
}

function typeIcon(type) {
    return { movie: 'fa-film', show: 'fa-tv', album: 'fa-compact-disc', artist: 'fa-user' }[type] ?? 'fa-file';
}

function typeLabel(type) {
    return { movie: 'Movie', show: 'Show', album: 'Album', artist: 'Artist' }[type] ?? type;
}

function tmdbLink(item) {
    if (!item.tmdbId) return '';
    const kind = item.type === 'show' ? 'tv' : 'movie';
    const text = `TMDB ${escapeHtml(item.tmdbId)}`;
    if (status?.matcher?.provider !== 'tmdb') return `<span>${text}</span>`;
    return `<a href="https://www.themoviedb.org/${kind}/${encodeURIComponent(item.tmdbId)}" target="_blank" rel="noopener noreferrer">${text}<i class="fas fa-arrow-up-right-from-square ms-1 small"></i></a>`;
}

/** Shows a toast (`showToast` from site.js renders the message as plain text). */
function toast(text, type = 'info') {
    window.showToast?.(text, type);
}

function isVideo(item) {
    return item.type === 'movie' || item.type === 'show';
}

function isMusic(item) {
    return item.type === 'album' || item.type === 'artist';
}

/** Where the title is matched: TMDB for movies and shows, MusicBrainz for artists and albums. */
function providerName(item) {
    return isMusic(item) ? 'MusicBrainz' : (status?.matcher?.demoMode ? 'the demo fixtures' : 'TMDB');
}

/** The MusicBrainz page of an artist or album (its release group). */
function musicBrainzLink(item) {
    if (!item.musicBrainzId) return '';
    const kind = item.type === 'artist' ? 'artist' : 'release-group';
    return `<a href="https://musicbrainz.org/${kind}/${encodeURIComponent(item.musicBrainzId)}" target="_blank" rel="noopener noreferrer">MusicBrainz<i class="fas fa-arrow-up-right-from-square ms-1 small"></i></a>`;
}

/** The link to the title at its source (TMDB, MusicBrainz), or nothing. */
function sourceLink(item) {
    return isMusic(item) ? musicBrainzLink(item) : tmdbLink(item);
}


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function loadAll() {
    if (!mounted) return;
    await Promise.all([loadStatus(), loadLibraries(), loadList()]);
}

async function loadStatus() {
    if (!mounted) return;
    try {
        status = await mediaServerApi.getCatalogStatus(filters?.type ?? $('mediaServerCatalogTypeFilter')?.value);
        if (!mounted) return;
        renderOff(false);
        renderStatus();
    } catch (err) {
        if (!mounted) return;
        if (err.code === 'server_disabled') renderOff(true);
    }
    schedulePoll();
}

async function loadLibraries() {
    try {
        const data = await mediaServerApi.listLibraries();
        if (!mounted) return;
        libraryNames = new Map(data.items.map(l => [l.id, l.name]));
        const select = $('mediaServerCatalogLibraryFilter');
        const current = select.value;
        select.innerHTML = '<option value="">All libraries</option>' + data.items
            .map(l => `<option value="${l.id}">${escapeHtml(l.name)}</option>`).join('');
        select.value = libraryNames.has(Number(current)) ? current : '';
    } catch {
        /* the list still works without library names */
    }
}

async function loadList() {
    if (!mounted) return;
    const generation = ++loadGeneration;
    try {
        const data = await mediaServerApi.listCatalog({ ...filters, skip, take: PAGE_SIZE });
        if (!mounted || generation !== loadGeneration) return;
        total = data.total;
        if (skip > 0 && data.items.length === 0 && total > 0) {
            skip = Math.max(0, Math.floor((total - 1) / PAGE_SIZE) * PAGE_SIZE);
            return loadList();
        }
        items = new Map(data.items.map(i => [i.id, i]));
        showError(null);
        renderList();
    } catch (err) {
        if (!mounted || generation !== loadGeneration) return;
        $('mediaServerCatalogLoading')?.classList.add('d-none');
        if (err.code === 'server_disabled') return renderOff(true);
        showError(`Could not load the titles: ${err.message}`);
    }
}

function scheduleReload(delay = RELOAD_DELAY) {
    clearTimeout(reloadTimer);
    reloadTimer = setTimeout(() => { loadList(); loadStatus(); }, delay);
}

/** Slow poll while the matcher works, in case the SignalR connection dropped. */
function schedulePoll() {
    clearTimeout(pollTimer);
    pollTimer = null;
    if (!mounted) return;
    const state = status?.matcher?.state;
    if (state === 'matching' || state === 'waiting') pollTimer = setTimeout(() => { loadStatus(); loadList(); }, BUSY_POLL_MS);
}


// ---------------------------------------------------------------------------
// Rendering: status and counts
// ---------------------------------------------------------------------------

function showError(message) {
    const box = $('mediaServerCatalogError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

function renderOff(off) {
    $('mediaServerCatalogOff')?.classList.toggle('d-none', !off);
    $('mediaServerCatalogBody')?.classList.toggle('d-none', off);
    const refreshAll = $('mediaServerCatalogRefreshAllBtn');
    if (refreshAll) refreshAll.disabled = off;
}

/**
 * The sources behind what the list shows, each only while its switch is on: TMDB (or the demo fixtures) for movies and
 * shows, MusicBrainz for albums and artists, both for all types. `label` is empty when none of them is on.
 */
export function catalogSources(type, { tmdbOn, tmdbName = 'TMDB', musicOn }) {
    const types = String(type || 'movie,show').split(',');
    const video = types.some(t => t === 'movie' || t === 'show');
    const music = types.some(t => t === 'album' || t === 'artist');
    const names = [video && tmdbOn ? tmdbName : null, music && musicOn ? 'MusicBrainz' : null].filter(Boolean);
    return { video, music, names, label: names.join(' · ') };
}

function renderStatus() {
    if (!status || !$('mediaServerCatalogStatus')) return;
    const m     = status.matcher;
    // TMDB turned off in the media server settings is a choice, not a fault: shown as information.
    const tmdbOff  = m.state === 'unavailable' && m.providerState === 'disabled';
    const tmdbName = m.demoMode ? 'Demo fixtures (no network)' : m.provider === 'tmdb' ? 'TMDB' : m.provider ? m.provider : 'No provider';
    const sources  = catalogSources(filters.type, { tmdbOn: !tmdbOff, tmdbName, musicOn: status.music?.on === true });
    // Nothing shown is matching: the grey "Not matching". The badge is TMDB's state while TMDB is shown and on; the music
    // matcher reports no state, so music alone shows "Idle".
    const turnedOff = sources.names.length === 0;
    const state = turnedOff ? TMDB_TURNED_OFF
        : sources.video && !tmdbOff ? MATCHER_STATES[m.state] ?? MATCHER_STATES.idle
        : MATCHER_STATES.idle;
    const badge = $('mediaServerCatalogState');
    badge.className = `badge ${state.cls}`;
    badge.innerHTML = `<i class="fas ${state.icon} me-1"></i>${escapeHtml(state.text)}`;

    const lastChecked = sources.video && !tmdbOff && m.lastPassAt ? ` · last checked ${escapeHtml(relativeTime(m.lastPassAt))}` : '';
    $('mediaServerCatalogProvider').innerHTML = turnedOff ? ''
        : `<i class="fas fa-database me-1"></i>${escapeHtml(sources.label)}${lastChecked}`;

    const arr = [['Radarr', status.arr?.radarr], ['Sonarr', status.arr?.sonarr]]
        .filter(([, a]) => a?.configured)
        .map(([name, a]) => a.lastError
            ? `${name}: ${escapeHtml(a.lastError)}`
            : `${name}: ${plural(a.titles, 'title')}${a.refreshedAt ? `, read ${escapeHtml(relativeTime(a.refreshedAt))}` : ''}`);
    $('mediaServerCatalogArr').innerHTML = arr.length ? `<i class="fas fa-link me-1"></i>${arr.join(' · ')}` : '';

    const progress = [];
    if (sources.video && (m.state === 'matching' || (m.processed ?? 0) > 0)) {
        if (m.current && m.state === 'matching') progress.push(`Now: <strong>${escapeHtml(m.current)}</strong>`);
        progress.push(`${plural(m.written ?? 0, 'title')} matched or refreshed`);
        if (m.notMatched) progress.push(`${fmtNumber(m.notMatched)} left unmatched`);
    }
    if (sources.video && m.retryAt && (m.state === 'waiting' || m.state === 'paused')) progress.push(`next try ${escapeHtml(relativeTime(m.retryAt))}`);
    $('mediaServerCatalogProgress').innerHTML = progress.join(' · ');

    // TMDB's warnings concern movies and shows; music turned off is information like TMDB turned off.
    const warning = $('mediaServerCatalogWarning');
    const tmdbWarning = sources.video && (m.state === 'unavailable' || m.state === 'paused' || m.state === 'waiting') && m.message ? m.message : null;
    const musicOffNote = sources.music && status.music?.on !== true ? 'Online music info is turned off in the media server settings.' : null;
    const message = [tmdbWarning, musicOffNote].filter(Boolean).join(' ');
    const informational = (!tmdbWarning || tmdbOff) && Boolean(message);
    warning.classList.toggle('d-none', !message);
    warning.classList.toggle('alert-warning', !informational);
    warning.classList.toggle('alert-secondary', informational);
    warning.innerHTML = message ? `<i class="fas ${informational ? 'fa-circle-info' : 'fa-triangle-exclamation'} me-1"></i>${escapeHtml(message)}` : '';

    const counts = status.counts ?? {};
    $('mediaServerCatalogCounts').innerHTML = COUNT_TILES.map(([key, label, state]) => `
        <button type="button" class="ms-catalog-count ${filters.state === state ? 'is-active' : ''}" data-filter-state="${state}" aria-pressed="${filters.state === state}">
            <span class="ms-catalog-count-value">${fmtNumber(counts[key])}</span>
            <span class="ms-catalog-count-label">${escapeHtml(label)}</span>
        </button>`).join('')
        + (counts.pendingEpisodes ? `<div class="ms-catalog-count is-static" title="Episodes TMDB has no details for yet; retried automatically">
            <span class="ms-catalog-count-value">${fmtNumber(counts.pendingEpisodes)}</span>
            <span class="ms-catalog-count-label">Episodes waiting</span></div>` : '');
}


// ---------------------------------------------------------------------------
// Rendering: list
// ---------------------------------------------------------------------------

function renderList() {
    const list = $('mediaServerCatalogList');
    if (!list) return;
    $('mediaServerCatalogLoading').classList.add('d-none');
    list.innerHTML = [...items.values()].map(rowHtml).join('');

    const empty = items.size === 0;
    $('mediaServerCatalogEmpty').classList.toggle('d-none', !empty);
    if (empty) {
        const attention = filters.state === 'attention' && !filters.q && !filters.libraryId;
        $('mediaServerCatalogEmptyTitle').textContent = attention ? 'Nothing needs attention' : 'No titles match these filters';
        $('mediaServerCatalogEmptyText').textContent  = attention
            ? 'Every title is matched or locked. New titles are matched automatically after each scan.'
            : 'Try another state, type or library, or clear the search.';
    }

    const pager = $('mediaServerCatalogPager');
    pager.classList.toggle('d-none', total <= PAGE_SIZE);
    $('mediaServerCatalogPageInfo').textContent = total === 0 ? '' : `${fmtNumber(skip + 1)}–${fmtNumber(Math.min(skip + PAGE_SIZE, total))} of ${fmtNumber(total)}`;
    $('mediaServerCatalogPrevBtn').disabled = skip === 0;
    $('mediaServerCatalogNextBtn').disabled = skip + PAGE_SIZE >= total;
}

function thumbHtml(item, width = 92) {
    const url = artworkUrl(item.posterKey, width);
    const square = item.type === 'album' || item.type === 'artist';
    return `<div class="ms-catalog-thumb ${square ? 'is-square' : ''}">${url
        ? `<img src="${url}" alt="" loading="lazy" decoding="async">`
        : `<i class="fas ${typeIcon(item.type)}"></i>`}</div>`;
}

function countsText(item) {
    const c = item.counts;
    switch (item.type) {
        case 'show': {
            const parts = [plural(c.children, 'season'), plural(c.episodes, 'episode')];
            if (c.unmatchedEpisodes && item.matchState !== 'unmatched') parts.push(`${fmtNumber(c.unmatchedEpisodes)} without details yet`);
            return parts.join(' · ');
        }
        case 'movie':  return plural(c.files, 'version');
        case 'album':  return plural(c.children, 'track');
        case 'artist': return plural(c.children, 'album');
        default:       return '';
    }
}

function rowHtml(item) {
    const badge  = MATCH_BADGES[item.matchState] ?? MATCH_BADGES.unmatched;
    const issue  = item.issue ? ISSUE_LABELS[item.issue] ?? item.issue : null;
    const libs   = item.libraries.map(id => libraryNames.get(id)).filter(Boolean);
    const meta   = [typeLabel(item.type), item.artist ? escapeHtml(item.artist) : null, countsText(item), sourceLink(item),
                    libs.length ? `<i class="fas fa-photo-film me-1"></i>${escapeHtml(libs.join(', '))}` : null,
                    item.available ? null : '<span class="text-warning"><i class="fas fa-ghost me-1"></i>Unavailable</span>']
        .filter(Boolean).join(' · ');

    let note = '';
    if (item.note || issue) {
        const retry = item.matchState === 'unmatched' && !item.locked && item.nextAttemptAt
            ? ` <span class="text-muted">Retried ${escapeHtml(relativeTime(item.nextAttemptAt))}.</span>` : '';
        note = `<div class="ms-catalog-note small"><i class="fas fa-circle-info me-1"></i>${issue ? `<strong>${escapeHtml(issue)}.</strong> ` : ''}${escapeHtml(item.note ?? '')}${retry}</div>`;
    } else if (item.matchState === 'unmatched' && !item.locked) {
        note = `<div class="ms-catalog-note small text-muted"><i class="fas fa-clock me-1"></i>Waiting to be matched.</div>`;
    } else if (item.locked && (item.matchState === 'unmatched' || (item.matchState === 'local' && isMusic(item)))) {
        note = `<div class="ms-catalog-note small text-muted"><i class="fas fa-lock me-1"></i>Kept as it is: automatic matching leaves this title alone${isMusic(item) ? ' until you refresh it or fix its match' : ''}.</div>`;
    }

    const id = item.id;
    const matchable = isVideo(item) || isMusic(item);
    const provider = providerName(item);
    const unmatchable = isMusic(item) && (item.matchState === 'matched' || item.matchState === 'manual');
    return `
<div class="ms-catalog-row" data-catalog-item="${id}">
    ${thumbHtml(item)}
    <div class="ms-catalog-main">
        <div class="ms-catalog-title">
            <span class="text-break">${escapeHtml(item.title)}</span>${item.year ? ` <span class="text-muted">(${escapeHtml(item.year)})</span>` : ''}
            <span class="badge ${badge.cls} ms-1">${escapeHtml(badge.text)}</span>
            ${item.locked ? '<span class="badge text-bg-dark ms-1" title="Locked: automatic matching leaves it alone"><i class="fas fa-lock me-1"></i>Locked</span>' : ''}
        </div>
        ${item.originalTitle ? `<div class="small text-muted text-break">${escapeHtml(item.originalTitle)}</div>` : ''}
        <div class="small text-muted ms-catalog-meta">${meta}</div>
        ${note}
    </div>
    <div class="ms-catalog-actions">
        ${matchable ? `<button type="button" class="btn btn-sm btn-outline-primary" data-action="fix" data-id="${id}" title="Choose the right ${escapeHtml(provider)} ${isMusic(item) ? item.type : 'title'}"><i class="fas fa-wand-magic-sparkles"></i><span class="ms-1">Fix match</span></button>` : ''}
        ${matchable ? `<button type="button" class="btn btn-sm btn-outline-secondary" data-action="refresh" data-id="${id}" title="Refresh from ${escapeHtml(provider)} now" aria-label="Refresh from ${escapeHtml(provider)} now"><i class="fas fa-arrows-rotate"></i></button>` : ''}
        ${unmatchable ? `<button type="button" class="btn btn-sm btn-outline-secondary" data-action="unmatch" data-id="${id}" title="Unmatch: remove what was fetched online and keep it as it is" aria-label="Unmatch"><i class="fas fa-link-slash"></i></button>` : ''}
        <button type="button" class="btn btn-sm btn-outline-secondary" data-action="details" data-id="${id}" title="Files, seasons and split" aria-label="Details"><i class="fas fa-list"></i></button>
        <button type="button" class="btn btn-sm btn-outline-secondary" data-action="${item.locked ? 'unlock' : 'lock'}" data-id="${id}"
                title="${item.locked ? 'Unlock: match automatically again' : 'Lock: keep this title as it is'}" aria-label="${item.locked ? 'Unlock' : 'Lock'}">
            <i class="fas ${item.locked ? 'fa-lock-open' : 'fa-lock'}"></i>
        </button>
    </div>
</div>`;
}


// ---------------------------------------------------------------------------
// Live updates
// ---------------------------------------------------------------------------

const onCatalogEvent = (e) => {
    if (!status) return;
    const previous = status.matcher;
    status.matcher = e.detail;
    renderStatus();
    schedulePoll();
    if (previous?.written !== e.detail?.written || previous?.notMatched !== e.detail?.notMatched || previous?.state !== e.detail?.state)
        scheduleReload();
};

const onLibraryEvent = () => scheduleReload();

const onStateEvent = (e) => {
    if (e.detail?.enabled) loadAll();
    else renderOff(true);
};


// ---------------------------------------------------------------------------
// Actions on a row
// ---------------------------------------------------------------------------

async function onListClick(e) {
    const button = e.target.closest('[data-action]');
    if (!button || !$('mediaServerCatalogList')?.contains(button)) return;
    const item = items.get(Number(button.dataset.id));
    if (!item) return;
    switch (button.dataset.action) {
        case 'fix':     return openMatch(item);
        case 'refresh': return refreshItem(item, button);
        case 'details': return openDetails(item.id);
        case 'lock':    return setLocked(item, true);
        case 'unlock':  return setLocked(item, false);
        case 'unmatch': return unmatchItem(item);
    }
}

async function unmatchItem(item) {
    const ok = await showConfirmModal(`Unmatch ${item.title}?`,
        `<p>Everything fetched online for this ${escapeHtml(item.type)} is removed: its MusicBrainz match, the genres it brought${item.type === 'artist' ? ', the biography, the photo, background and logo' : ' and an online cover'}.</p>
         <p class="mb-0 small text-muted">The names from your tags and your own art stay. It is kept as it is — not looked up again until you refresh it or fix its match.</p>`,
        'Unmatch');
    if (!ok) return;
    try {
        const result = await mediaServerApi.unmatchCatalogItem(item.id);
        toast(`${item.title}: ${result.message}`, 'success');
        scheduleReload(200);
    } catch (err) {
        toast(`Could not unmatch ${item.title}: ${err.message}`, 'danger');
    }
}

async function refreshItem(item, button) {
    button.disabled = true;
    const icon = button.querySelector('i');
    icon?.classList.add('fa-spin');
    try {
        const result = await mediaServerApi.refreshCatalogItem(item.id);
        toast(`${item.title}: ${result.message}`, 'success');
        scheduleReload(200);
    } catch (err) {
        toast(`Could not refresh ${item.title}: ${err.message}`, 'danger');
    } finally {
        button.disabled = false;
        icon?.classList.remove('fa-spin');
    }
}

async function setLocked(item, locked) {
    try {
        const result = await mediaServerApi.lockCatalogItem(item.id, locked);
        toast(`${item.title}: ${result.message}`, 'success');
        scheduleReload(200);
    } catch (err) {
        toast(`Could not ${locked ? 'lock' : 'unlock'} ${item.title}: ${err.message}`, 'danger');
    }
}

async function refreshAll() {
    const ok = await showConfirmModal('Refresh all titles?',
        `<p>Snacks retries every unmatched title now and refreshes every matched one from ${status?.matcher?.demoMode ? 'the demo fixtures' : 'TMDB'}${status?.music?.on ? ', and artists and albums from MusicBrainz,' : ''} in the background, ignoring cached answers.</p>
         <p class="mb-0 small text-muted">Locked titles are left alone, and images already downloaded are reused (use Refresh on one title to download its images again). Requests are paced, so a large library takes a while; you can keep using Snacks meanwhile.</p>`,
        'Refresh all');
    if (!ok) return;
    try {
        const result = await mediaServerApi.refreshCatalog();
        toast(`Refreshing ${plural(result.queued, 'title')} in the background`, 'success');
        scheduleReload(500);
    } catch (err) {
        toast(`Could not start the refresh: ${err.message}`, 'danger');
    }
}


// ---------------------------------------------------------------------------
// Fix match
// ---------------------------------------------------------------------------

function openMatch(item) {
    matchItem = item;
    const music = isMusic(item);
    const provider = providerName(item);
    const matched = music ? item.musicBrainzId && (item.matchState === 'matched' || item.matchState === 'manual') : item.matchState !== 'unmatched';
    $('mediaServerCatalogMatchTitle').innerHTML = `<i class="fas fa-wand-magic-sparkles me-2"></i>Fix match: ${escapeHtml(item.title)}`;
    $('mediaServerCatalogMatchCurrent').innerHTML = !matched
        ? `This ${item.type} is not matched yet. Search ${escapeHtml(provider)} and choose the right ${item.type}.`
        : `Currently matched to ${sourceLink(item)}. Choose another ${item.type} if this one is wrong.`;
    $('mediaServerCatalogMatchQuery').value = item.title;
    $('mediaServerCatalogMatchQuery').placeholder = item.type === 'artist' ? 'Name' : 'Title';
    // Albums are searched under their artist (editable); artists and video titles by name or title alone.
    const artist = $('mediaServerCatalogMatchArtist');
    if (artist) {
        artist.classList.toggle('d-none', item.type !== 'album');
        artist.value = item.type === 'album' && item.artist && item.artist !== 'Various Artists' ? item.artist : '';
    }
    $('mediaServerCatalogMatchYear').value  = item.year ?? '';
    $('mediaServerCatalogMatchId').value    = '';
    $('mediaServerCatalogMatchId').placeholder = music ? 'MusicBrainz id or link' : 'TMDB id';
    $('mediaServerCatalogMatchId').inputMode = music ? 'text' : 'numeric';
    $('mediaServerCatalogMatchId').style.maxWidth = music ? '360px' : '180px';
    const idHint = $('mediaServerCatalogMatchIdHint');
    if (idHint) idHint.textContent = music ? 'Know the MusicBrainz id?' : 'Know the TMDB id?';
    $('mediaServerCatalogMatchResults').innerHTML = '';
    showMatchError(null);
    openModal('mediaServerCatalogMatchModal');
    searchMatches();
    setTimeout(() => $('mediaServerCatalogMatchQuery')?.focus(), 50);
}

function showMatchError(message) {
    const box = $('mediaServerCatalogMatchError');
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

async function searchMatches(e) {
    e?.preventDefault();
    if (!matchItem) return;
    const q    = $('mediaServerCatalogMatchQuery').value.trim();
    const year = Number($('mediaServerCatalogMatchYear').value) || null;
    const music = isMusic(matchItem);
    if (!q) return showMatchError(matchItem.type === 'artist' ? 'Enter a name to search for.' : 'Enter a title to search for.');
    const list = $('mediaServerCatalogMatchResults');
    list.innerHTML = '<li class="text-muted small py-2"><span class="spinner-border spinner-border-sm me-2"></span>Searching…</li>';
    showMatchError(null);
    try {
        const artist = matchItem.type === 'album' ? $('mediaServerCatalogMatchArtist')?.value.trim() : '';
        const data = await mediaServerApi.searchCatalog({ type: matchItem.type, q, year, artist });
        if (!data.results.length) {
            list.innerHTML = music
                ? `<li class="text-muted small py-2">No ${matchItem.type}s found in MusicBrainz. Try another spelling${matchItem.type === 'album' ? ', no artist' : ''}, or fewer words.</li>`
                : `<li class="text-muted small py-2">No ${matchItem.type}s found. Try the original title, another spelling, or no year.</li>`;
            return;
        }
        if (music) {
            list.innerHTML = data.results.map(r => musicResultHtml(r)).join('');
            return;
        }
        list.innerHTML = data.results.map(r => `
            <li class="ms-catalog-result ${r.tmdbId === matchItem.tmdbId ? 'is-current' : ''}">
                <div class="flex-grow-1 min-w-0">
                    <div><strong>${escapeHtml(r.title)}</strong>${r.year ? ` <span class="text-muted">(${escapeHtml(r.year)})</span>` : ''}
                        ${r.tmdbId === matchItem.tmdbId ? '<span class="badge text-bg-success ms-1">current</span>' : ''}</div>
                    ${r.originalTitle ? `<div class="small text-muted">${escapeHtml(r.originalTitle)}</div>` : ''}
                    ${r.overview ? `<div class="small text-muted ms-catalog-overview">${escapeHtml(r.overview)}</div>` : ''}
                    <div class="small text-muted">TMDB ${escapeHtml(r.tmdbId)}${r.releaseDate ? ` · ${escapeHtml(r.releaseDate)}` : ''}</div>
                </div>
                <button type="button" class="btn btn-sm btn-primary flex-shrink-0" data-choose="${r.tmdbId}" data-label="${escapeHtml(r.title)}${r.year ? ` (${escapeHtml(r.year)})` : ''}">Choose</button>
            </li>`).join('');
    } catch (err) {
        list.innerHTML = '';
        showMatchError(err.message);
    }
}

/** One MusicBrainz candidate: name or title (year), its kind, the disambiguation, country or artist, and its id. */
function musicResultHtml(r) {
    const current = r.musicBrainzId === matchItem.musicBrainzId;
    const facts = [r.kind, r.type === 'album' ? r.artist : null, r.country, r.disambiguation].filter(Boolean).map(escapeHtml).join(' · ');
    const page = `https://musicbrainz.org/${r.type === 'artist' ? 'artist' : 'release-group'}/${encodeURIComponent(r.musicBrainzId)}`;
    return `
            <li class="ms-catalog-result ${current ? 'is-current' : ''}">
                <div class="flex-grow-1 min-w-0">
                    <div><strong>${escapeHtml(r.title)}</strong>${r.year ? ` <span class="text-muted">(${escapeHtml(r.year)})</span>` : ''}
                        ${current ? '<span class="badge text-bg-success ms-1">current</span>' : ''}</div>
                    ${facts ? `<div class="small text-muted">${facts}</div>` : ''}
                    <div class="small text-muted"><a href="${page}" target="_blank" rel="noopener noreferrer">MusicBrainz ${escapeHtml(r.musicBrainzId.slice(0, 8))}…<i class="fas fa-arrow-up-right-from-square ms-1 small"></i></a></div>
                </div>
                <button type="button" class="btn btn-sm btn-primary flex-shrink-0" data-choose="${escapeHtml(r.musicBrainzId)}" data-label="${escapeHtml(r.title)}${r.year ? ` (${escapeHtml(r.year)})` : ''}">Choose</button>
            </li>`;
}

function onResultsClick(e) {
    const button = e.target.closest('[data-choose]');
    if (!button) return;
    chooseMatch(isMusic(matchItem) ? button.dataset.choose : Number(button.dataset.choose), button.dataset.label);
}

/** A MusicBrainz id from an id or a musicbrainz.org link (the server checks it again). */
function musicBrainzIdOf(text) {
    const match = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i.exec(text ?? '');
    return match ? match[0].toLowerCase() : null;
}

function chooseById() {
    if (isMusic(matchItem)) {
        const mbid = musicBrainzIdOf($('mediaServerCatalogMatchId').value);
        if (!mbid) return showMatchError('Enter a MusicBrainz id or a musicbrainz.org link.');
        return chooseMatch(mbid, `MusicBrainz ${mbid.slice(0, 8)}…`);
    }
    const id = Number($('mediaServerCatalogMatchId').value);
    if (!Number.isInteger(id) || id <= 0) return showMatchError('Enter a TMDB id (a positive number).');
    chooseMatch(id, `TMDB ${id}`);
}

async function chooseMatch(target, label) {
    const item = matchItem;
    if (!item) return;
    const what = isMusic(item)
        ? `<p>Match <strong>${escapeHtml(item.title)}</strong> to <strong>${escapeHtml(label)}</strong>?</p>
           <ul class="small mb-0 ps-3">
             <li>Its music info and art are fetched from MusicBrainz${item.type === 'artist' ? ', Wikipedia, fanart.tv and TheAudioDB' : ' and the Cover Art Archive'} now.</li>
             <li>The names from your tags and your own art stay.</li>
             <li>The match is locked: automatic matching will not change it again.</li>
           </ul>`
        : item.type === 'show'
        ? `<p>Match <strong>${escapeHtml(item.title)}</strong> to <strong>${escapeHtml(label)}</strong>?</p>
           <ul class="small mb-0 ps-3">
             <li>The <strong>whole show</strong> moves: every season, episode and file. Episode titles, artwork and ratings are fetched for it.</li>
             <li>If another show in your libraries already is this TMDB show, the two are <strong>merged</strong> into one.</li>
             <li>Watch progress, watched marks, My List and history of every player are <strong>kept</strong> (merged, never lost).</li>
             <li>The match is locked: automatic matching will not change it again.</li>
           </ul>`
        : `<p>Match <strong>${escapeHtml(item.title)}</strong> to <strong>${escapeHtml(label)}</strong>?</p>
           <ul class="small mb-0 ps-3">
             <li>All versions of this movie move to the chosen TMDB movie; its details and artwork are fetched now.</li>
             <li>If another movie in your libraries already is this TMDB movie, the two are <strong>merged</strong>; every player's progress and history is kept.</li>
             <li>The match is locked: automatic matching will not change it again.</li>
           </ul>`;
    const ok = await showConfirmModal('Fix match', what, 'Match');
    if (!ok) return;

    const buttons = document.querySelectorAll('#mediaServerCatalogMatchModal button');
    buttons.forEach(b => { b.disabled = true; });
    showMatchError(null);
    try {
        const result = await mediaServerApi.matchCatalogItem(item.id, isMusic(item) ? { musicBrainzId: target } : target);
        closeModal('mediaServerCatalogMatchModal');
        toast(result.mergedInto ? `${result.message}` : `${result.item?.title ?? item.title}: ${result.message}`, 'success');
        scheduleReload(100);
    } catch (err) {
        showMatchError(err.message);
    } finally {
        buttons.forEach(b => { b.disabled = false; });
    }
}


// ---------------------------------------------------------------------------
// Details & split
// ---------------------------------------------------------------------------

async function openDetails(id) {
    const body = $('mediaServerCatalogDetailBody');
    body.innerHTML = '<div class="text-center text-muted py-4"><span class="spinner-border spinner-border-sm"></span></div>';
    openModal('mediaServerCatalogDetailModal');
    try {
        detail = await mediaServerApi.getCatalogItem(id);
        renderDetails();
    } catch (err) {
        body.innerHTML = `<div class="alert alert-danger small mb-0">${escapeHtml(err.message)}</div>`;
    }
}

function fileHtml(file, leaf, canSplit, splitLabel = 'Split off') {
    const facts = [file.width && file.height ? `${file.width}×${file.height}` : null, file.videoCodec, file.edition,
                   formatBytes(file.sizeBytes), file.available ? null : 'missing'].filter(Boolean).join(' · ');
    return `
        <li class="ms-catalog-file">
            <i class="fas fa-file-video text-muted"></i>
            <div class="flex-grow-1 min-w-0">
                <code class="text-break">${escapeHtml(file.fileName)}</code>
                <div class="small text-muted text-break">${escapeHtml(facts)}</div>
            </div>
            ${canSplit ? `<button type="button" class="btn btn-sm btn-outline-secondary flex-shrink-0" data-split-file="${file.id}" data-split-leaf="${leaf.id}"
                    data-split-type="${leaf.type}" data-split-title="${escapeHtml(leaf.title)}"><i class="fas fa-code-branch me-1"></i>${escapeHtml(splitLabel)}</button>` : ''}
        </li>`;
}

function renderDetails() {
    const body = $('mediaServerCatalogDetailBody');
    const item = detail.item;
    $('mediaServerCatalogDetailTitle').innerHTML = `<i class="fas ${typeIcon(item.type)} me-2"></i>${escapeHtml(item.title)}${item.year ? ` (${escapeHtml(item.year)})` : ''}`;
    const badge = MATCH_BADGES[item.matchState] ?? MATCH_BADGES.unmatched;

    let content = '';
    if (item.type === 'movie') {
        content = `<div class="ms-library-section-title mt-3">Versions</div>
            <ul class="list-unstyled ms-catalog-files">${detail.files.map(f => fileHtml(f, { id: item.id, type: 'movie', title: item.title }, true)).join('')}</ul>
            <div class="form-text">Split a version that is really a different movie; watch progress stays with this title.</div>`;
    } else if (item.type === 'show') {
        content = detail.seasons.map(season => `
            <div class="ms-library-section-title mt-3">${escapeHtml(season.title)}</div>
            <ul class="list-unstyled ms-catalog-episodes">${season.episodes.map(ep => `
                <li class="ms-catalog-episode">
                    <div class="d-flex align-items-baseline gap-2 flex-wrap">
                        <span class="text-muted small">${ep.index != null ? `E${escapeHtml(ep.index)}` : '—'}</span>
                        <strong class="text-break">${escapeHtml(ep.title)}</strong>
                        ${ep.matchState === 'unmatched' ? '<span class="badge text-bg-warning">No details yet</span>' : ''}
                    </div>
                    ${ep.note ? `<div class="small text-muted">${escapeHtml(ep.note)}</div>` : ''}
                    <ul class="list-unstyled mb-0">${ep.files.map(f => fileHtml(f, { id: ep.id, type: 'episode', title: ep.title }, true, 'Move')).join('')}</ul>
                </li>`).join('')}</ul>`).join('')
            + '<div class="form-text">Move a file that is really another episode of this show; to correct the show itself, use Fix match.</div>';
    } else if (item.type === 'album') {
        content = `<div class="ms-library-section-title mt-3">Tracks</div>
            <ul class="list-unstyled ms-catalog-episodes">${detail.tracks.map(t => `
                <li class="ms-catalog-episode">
                    <div class="d-flex align-items-baseline gap-2"><span class="text-muted small">${t.parentIndex > 1 ? `${escapeHtml(t.parentIndex)}-` : ''}${escapeHtml(t.index ?? '—')}</span>
                        <strong class="text-break">${escapeHtml(t.title)}</strong></div>
                    <ul class="list-unstyled mb-0">${t.files.map(f => fileHtml(f, { id: t.id, type: 'track', title: t.title }, t.files.length > 1)).join('')}</ul>
                </li>`).join('')}</ul>
            <div class="form-text">Split a version that is a different recording; it becomes a separate, locked track.</div>`;
    }

    body.innerHTML = `
        <div class="ms-catalog-detail-head">
            ${thumbHtml(item, 185)}
            <div class="min-w-0">
                <div class="mb-1"><span class="badge ${badge.cls}">${escapeHtml(badge.text)}</span>
                    ${item.locked ? '<span class="badge text-bg-dark ms-1"><i class="fas fa-lock me-1"></i>Locked</span>' : ''}
                    ${detail.contentRating ? `<span class="badge text-bg-light ms-1">${escapeHtml(detail.contentRating)}</span>` : ''}</div>
                <div class="small text-muted mb-1">${[typeLabel(item.type), countsText(item), sourceLink(item),
                    item.refreshedAt ? `details updated ${escapeHtml(relativeTime(item.refreshedAt))}` : null].filter(Boolean).join(' · ')}</div>
                ${detail.overview ? `<p class="small mb-0 ms-catalog-overview">${escapeHtml(detail.overview)}</p>` : ''}
                ${item.note ? `<div class="small text-warning mt-1"><i class="fas fa-circle-info me-1"></i>${escapeHtml(item.note)}</div>` : ''}
            </div>
        </div>
        ${content}`;
}

function onDetailClick(e) {
    const button = e.target.closest('[data-split-file]');
    if (!button || !detail) return;
    const file = [...(detail.files ?? []),
                  ...(detail.seasons ?? []).flatMap(s => s.episodes.flatMap(ep => ep.files)),
                  ...(detail.tracks ?? []).flatMap(t => t.files)].find(f => f.id === Number(button.dataset.splitFile));
    if (!file) return;
    openSplit({ leafId: Number(button.dataset.splitLeaf), leafType: button.dataset.splitType, title: button.dataset.splitTitle, file });
}

function openSplit(target) {
    splitTarget = target;
    $('mediaServerCatalogSplitFile').innerHTML = `<i class="fas fa-file-video text-muted me-1"></i><code class="text-break">${escapeHtml(target.file.fileName)}</code>
        <div class="text-muted">currently part of <strong>${escapeHtml(target.title)}</strong></div>`;
    let fields = '';
    let help   = '';
    if (target.leafType === 'movie') {
        fields = `
            <div class="form-check mb-1"><input class="form-check-input" type="radio" name="mediaServerCatalogSplitMode" id="mediaServerCatalogSplitModeTmdb" value="tmdb" checked>
                <label class="form-check-label" for="mediaServerCatalogSplitModeTmdb">It is this TMDB movie</label></div>
            <input type="number" class="form-control form-control-sm mb-3" id="mediaServerCatalogSplitTmdb" min="1" placeholder="TMDB id (from themoviedb.org or Fix match search)">
            <div class="form-check mb-1"><input class="form-check-input" type="radio" name="mediaServerCatalogSplitMode" id="mediaServerCatalogSplitModeLocal" value="local">
                <label class="form-check-label" for="mediaServerCatalogSplitModeLocal">It is a title of its own</label></div>
            <div class="d-flex gap-2">
                <input type="text" class="form-control form-control-sm" id="mediaServerCatalogSplitTitle" maxlength="512" placeholder="Title">
                <input type="number" class="form-control form-control-sm" id="mediaServerCatalogSplitYear" min="1800" max="2200" placeholder="Year" style="max-width: 110px;">
            </div>`;
        help = 'Watch progress stays with the current title. A title of its own is locked so it is never merged back automatically.';
    } else if (target.leafType === 'episode') {
        fields = `
            <div class="d-flex gap-2">
                <div class="flex-grow-1"><label class="form-label small mb-1" for="mediaServerCatalogSplitSeason">Season</label>
                    <input type="number" class="form-control form-control-sm" id="mediaServerCatalogSplitSeason" min="0" value="1"></div>
                <div class="flex-grow-1"><label class="form-label small mb-1" for="mediaServerCatalogSplitEpisode">Episode</label>
                    <input type="number" class="form-control form-control-sm" id="mediaServerCatalogSplitEpisode" min="1" value="1"></div>
            </div>`;
        help = 'The file moves to that episode of the same show (created if needed); its details are fetched automatically. Season 0 holds specials.';
    } else {
        fields = `<label class="form-label small mb-1" for="mediaServerCatalogSplitTitle">Title of the separate track</label>
            <input type="text" class="form-control form-control-sm" id="mediaServerCatalogSplitTitle" maxlength="512" value="${escapeHtml(target.title)} (alternate)">`;
        help = 'The file becomes a separate, locked track at the same position, so rescans keep it there.';
    }
    $('mediaServerCatalogSplitFields').innerHTML = fields;
    if (target.leafType === 'movie') {
        // Typing into (or focusing) one choice's fields selects that choice, so the form never submits the other one.
        const selectMode = (fieldIds, radioId) => fieldIds.forEach(id => ['focus', 'input'].forEach(type =>
            $(id).addEventListener(type, () => { $(radioId).checked = true; })));
        selectMode(['mediaServerCatalogSplitTmdb'], 'mediaServerCatalogSplitModeTmdb');
        selectMode(['mediaServerCatalogSplitTitle', 'mediaServerCatalogSplitYear'], 'mediaServerCatalogSplitModeLocal');
    }
    $('mediaServerCatalogSplitHelp').textContent = help;
    showSplitError(null);
    openModal('mediaServerCatalogSplitModal');
}

function showSplitError(message) {
    const box = $('mediaServerCatalogSplitError');
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

async function saveSplit(e) {
    e.preventDefault();
    const target = splitTarget;
    if (!target) return;
    const body = { fileId: target.file.id };
    if (target.leafType === 'movie') {
        const mode = document.querySelector('input[name="mediaServerCatalogSplitMode"]:checked')?.value;
        if (mode === 'tmdb') {
            const id = Number($('mediaServerCatalogSplitTmdb').value);
            if (!Number.isInteger(id) || id <= 0) return showSplitError('Enter the TMDB id of the movie this file really is.');
            body.tmdbId = id;
        } else {
            body.title = $('mediaServerCatalogSplitTitle').value.trim();
            const year = Number($('mediaServerCatalogSplitYear').value);
            if (!body.title) return showSplitError('Give the separate movie a title.');
            if (year) body.year = year;
        }
    } else if (target.leafType === 'episode') {
        body.season  = Number($('mediaServerCatalogSplitSeason').value);
        body.episode = Number($('mediaServerCatalogSplitEpisode').value);
    } else {
        body.title = $('mediaServerCatalogSplitTitle').value.trim();
        if (!body.title) return showSplitError('Give the separate track a title.');
    }

    const button = $('mediaServerCatalogSplitSaveBtn');
    button.disabled = true;
    try {
        const result = await mediaServerApi.splitCatalogItem(target.leafId, body);
        closeModal('mediaServerCatalogSplitModal');
        toast(result.message, 'success');
        if (detail) openDetails(detail.item.id);
        scheduleReload(100);
    } catch (err) {
        showSplitError(err.message);
    } finally {
        button.disabled = false;
    }
}


// ---------------------------------------------------------------------------
// Filters & paging
// ---------------------------------------------------------------------------

function readFilters() {
    const previousType = filters.type;
    filters = {
        state:     $('mediaServerCatalogStateFilter').value,
        type:      $('mediaServerCatalogTypeFilter').value,
        libraryId: $('mediaServerCatalogLibraryFilter').value,
        q:         $('mediaServerCatalogSearch').value.trim(),
    };
    skip = 0;
    renderStatus();
    loadList();
    // The counts follow the type filter (movies and shows, or albums and artists).
    if (filters.type !== previousType) loadStatus();
}

function onCountClick(e) {
    const tile = e.target.closest('[data-filter-state]');
    if (!tile) return;
    $('mediaServerCatalogStateFilter').value = tile.dataset.filterState;
    readFilters();
}

function onSearchInput() {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(readFilters, SEARCH_DELAY);
}

function page(delta) {
    skip = Math.max(0, skip + delta * PAGE_SIZE);
    loadList();
    $('mediaServerCatalogList')?.scrollIntoView({ block: 'start', behavior: 'smooth' });
}


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-catalog', {
    mount: () => {
        mounted = true;
        items   = new Map();
        status  = null;
        skip    = 0;
        filters = { state: 'attention', type: 'movie,show', libraryId: '', q: '' };
        $('mediaServerCatalogReloadBtn')?.addEventListener('click', loadAll);
        $('mediaServerCatalogRefreshAllBtn')?.addEventListener('click', refreshAll);
        $('mediaServerCatalogList')?.addEventListener('click', onListClick);
        $('mediaServerCatalogCounts')?.addEventListener('click', onCountClick);
        for (const id of ['mediaServerCatalogStateFilter', 'mediaServerCatalogTypeFilter', 'mediaServerCatalogLibraryFilter'])
            $(id)?.addEventListener('change', readFilters);
        $('mediaServerCatalogSearch')?.addEventListener('input', onSearchInput);
        $('mediaServerCatalogPrevBtn')?.addEventListener('click', () => page(-1));
        $('mediaServerCatalogNextBtn')?.addEventListener('click', () => page(1));
        $('mediaServerCatalogMatchForm')?.addEventListener('submit', searchMatches);
        $('mediaServerCatalogMatchResults')?.addEventListener('click', onResultsClick);
        $('mediaServerCatalogMatchIdBtn')?.addEventListener('click', chooseById);
        $('mediaServerCatalogDetailBody')?.addEventListener('click', onDetailClick);
        $('mediaServerCatalogSplitForm')?.addEventListener('submit', saveSplit);
        window.addEventListener('snacks:media-server-catalog', onCatalogEvent);
        window.addEventListener('snacks:media-server-library', onLibraryEvent);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        loadAll();
    },
    unmount: () => {
        mounted = false;
        loadGeneration++;
        clearTimeout(reloadTimer);
        clearTimeout(pollTimer);
        clearTimeout(searchTimer);
        reloadTimer = pollTimer = searchTimer = null;
        window.removeEventListener('snacks:media-server-catalog', onCatalogEvent);
        window.removeEventListener('snacks:media-server-library', onLibraryEvent);
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
