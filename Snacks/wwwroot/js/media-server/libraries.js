/**
 * `/media-server/libraries` page (optional media server module).
 *
 * Lists the media server's libraries as cards — kind, folders, contents,
 * live scan state and progress, warnings (missing-file guard with "Scan
 * anyway", unreadable folders, failed probes with "Retry", folders shared
 * with another library) — and manages them: add/edit in a modal with the
 * shared folder picker, scan now, rescan one folder, delete with a
 * confirmation that explains watch progress is kept. A video library can
 * also make seek thumbnails in advance (`trickplayEnabled`).
 *
 * Live updates: main.js re-dispatches the `MediaServerLibraryStatus` SignalR
 * event as `snacks:media-server-library`; the card's state updates at once
 * and the library's counts are refetched shortly after (debounced). While
 * any library is busy a slow poll covers a dropped SignalR connection.
 */

import { registerPage }     from '../core/navigation.js';
import { mediaServerApi }   from './api.js';
import { escapeHtml }       from '../utils/dom.js';
import { openModal, closeModal, showConfirmModal } from '../utils/modal-controller.js';
import { pickFolder }       from '../settings/folder-picker.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const STATE_LABELS = {
    idle:     { text: 'Idle',              cls: 'text-bg-secondary', icon: 'fa-circle-check' },
    scanning: { text: 'Scanning',          cls: 'text-bg-primary',   icon: 'fa-spinner fa-spin' },
    probing:  { text: 'Reading files',     cls: 'text-bg-info',      icon: 'fa-spinner fa-spin' },
    matching: { text: 'Matching',          cls: 'text-bg-info',      icon: 'fa-spinner fa-spin' },
    queued:   { text: 'Queued',            cls: 'text-bg-dark',      icon: 'fa-clock' },
};

/** Preset scan intervals (minutes) offered in the form; 0 = manual. */
const INTERVALS = [
    [0,     'Manually only'],
    [60,    'Every hour'],
    [180,   'Every 3 hours'],
    [360,   'Every 6 hours'],
    [720,   'Every 12 hours'],
    [1440,  'Every day'],
    [10080, 'Every week'],
];

const REFETCH_DELAY_MS = 800;
const BUSY_POLL_MS     = 5000;

const $ = (id) => document.getElementById(id);

let mounted         = false;
let libraries       = new Map();   // id → Library view
let defaultInterval = 360;
let editing         = null;        // library being edited, or null when adding
let formFolders     = [];
let refetchTimers   = new Map();   // id → timeout handle
let pollTimer       = null;
let loadGeneration  = 0;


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

function intervalLabel(minutes) {
    const preset = INTERVALS.find(([m]) => m === minutes);
    if (preset) return preset[1].toLowerCase().replace('manually only', 'manually');
    if (minutes % 60 === 0) return `every ${minutes / 60} hours`;
    return `every ${minutes} minutes`;
}

function fileName(path) {
    return String(path ?? '').split(/[\\/]/).pop();
}

/** Shows a toast (`showToast` from site.js renders the message as plain text). */
function toast(text, type = 'info') {
    window.showToast?.(text, type);
}


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function loadAll() {
    if (!mounted) return;
    const generation = ++loadGeneration;
    try {
        const data = await mediaServerApi.listLibraries();
        if (!mounted || generation !== loadGeneration) return;
        defaultInterval = data.defaultScanIntervalMinutes ?? 360;
        libraries = new Map(data.items.map(l => [l.id, l]));
        showError(null);
        renderAll();
    } catch (err) {
        if (!mounted || generation !== loadGeneration) return;
        if (err.code === 'server_disabled') {
            libraries = new Map();
            renderAll({ off: true });
            return;
        }
        showError(`Could not load the libraries: ${err.message}`);
        $('mediaServerLibrariesLoading')?.classList.add('d-none');
    }
}

async function refetch(id) {
    refetchTimers.delete(id);
    if (!mounted) return;
    try {
        const library = await mediaServerApi.getLibrary(id);
        if (!mounted) return;
        libraries.set(library.id, library);
        renderCard(library);
    } catch (err) {
        if (!mounted) return;
        if (err.code === 'not_found') {
            libraries.delete(id);
            document.querySelector(`[data-library-card="${id}"]`)?.remove();
            renderEmptyState();
        } else if (err.code === 'server_disabled') {
            renderAll({ off: true });
        }
    }
    schedulePoll();
}

function scheduleRefetch(id, delay = REFETCH_DELAY_MS) {
    clearTimeout(refetchTimers.get(id));
    refetchTimers.set(id, setTimeout(() => refetch(id), delay));
}

/** Slow poll while anything is busy, in case the SignalR connection dropped. */
function schedulePoll() {
    clearTimeout(pollTimer);
    pollTimer = null;
    if (!mounted) return;
    const busy = [...libraries.values()].some(l => l.scan.state !== 'idle' || l.scan.queued);
    if (busy) pollTimer = setTimeout(() => { for (const id of libraries.keys()) scheduleRefetch(id, 0); }, BUSY_POLL_MS);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function showError(message) {
    const box = $('mediaServerLibrariesError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

function renderAll({ off = false } = {}) {
    if (!$('mediaServerLibrariesList')) return;
    $('mediaServerLibrariesLoading').classList.add('d-none');
    $('mediaServerLibrariesOff').classList.toggle('d-none', !off);
    $('mediaServerLibrariesAddBtn').disabled = off;

    const list = $('mediaServerLibrariesList');
    list.innerHTML = '';
    if (!off) {
        for (const library of libraries.values()) list.appendChild(cardElement(library));
    }
    renderEmptyState(off);
    schedulePoll();
}

function renderEmptyState(off = false) {
    $('mediaServerLibrariesEmpty')?.classList.toggle('d-none', off || libraries.size > 0);
}

function renderCard(library) {
    const existing = document.querySelector(`[data-library-card="${library.id}"]`);
    const fresh    = cardElement(library);
    if (existing) existing.replaceWith(fresh);
    else $('mediaServerLibrariesList')?.appendChild(fresh);
    renderEmptyState();
}

function cardElement(library) {
    const col = document.createElement('div');
    col.className = 'col-12 col-xl-6';
    col.dataset.libraryCard = library.id;
    col.innerHTML = cardHtml(library);
    return col;
}

function stateOf(library) {
    if (library.scan.state === 'idle' && library.scan.queued) return 'queued';
    return library.scan.state;
}

function cardHtml(library) {
    const isMusic = library.kind === 'music';
    const state   = STATE_LABELS[stateOf(library)] ?? STATE_LABELS.idle;
    const id      = library.id;

    return `
<div class="card h-100 ms-library-card">
    <div class="card-header d-flex align-items-center gap-2">
        <span class="ms-library-kind ${isMusic ? 'is-music' : 'is-video'}" title="${isMusic ? 'Music library' : 'Video library'}">
            <i class="fas ${isMusic ? 'fa-music' : 'fa-film'}"></i>
        </span>
        <div class="flex-grow-1 min-w-0">
            <div class="ms-library-name text-truncate">${escapeHtml(library.name)}</div>
            <div class="small text-muted fw-normal">${isMusic ? 'Music' : 'Movies &amp; shows'}</div>
        </div>
        <span class="badge ${state.cls} ms-library-state" data-library-state><i class="fas ${state.icon} me-1"></i>${escapeHtml(state.text)}</span>
    </div>
    <div class="card-body">
        ${statsHtml(library)}
        ${progressHtml(library)}
        ${alertsHtml(library)}
        <div class="ms-library-section-title">Folders</div>
        <ul class="list-unstyled ms-library-folders mb-3">
            ${library.folders.map(f => `<li><i class="fas fa-folder text-muted me-2"></i><code>${escapeHtml(f)}</code></li>`).join('')}
        </ul>
        <div class="small text-muted ms-library-schedule">${scheduleHtml(library)}</div>
        ${!isMusic && library.trickplayEnabled ? '<div class="small text-muted mt-1"><i class="fas fa-images me-1"></i>Seek thumbnails made in advance for every title</div>' : ''}
    </div>
    <div class="card-footer d-flex flex-wrap gap-2">
        <button type="button" class="btn btn-sm btn-outline-primary" data-action="scan" data-id="${id}" title="Scan every folder now">
            <i class="fas fa-arrows-rotate me-1"></i>Scan now
        </button>
        <button type="button" class="btn btn-sm btn-outline-secondary" data-action="rescan-folder" data-id="${id}" title="Rescan one folder">
            <i class="fas fa-folder-open"></i><span class="d-none d-sm-inline ms-1">Rescan folder</span>
        </button>
        <button type="button" class="btn btn-sm btn-outline-secondary" data-action="edit" data-id="${id}" title="Edit library">
            <i class="fas fa-pen-to-square"></i><span class="d-none d-sm-inline ms-1">Edit</span>
        </button>
        <button type="button" class="btn btn-sm btn-outline-danger ms-auto" data-action="delete" data-id="${id}" title="Delete library" aria-label="Delete library">
            <i class="fas fa-trash-can"></i>
        </button>
    </div>
</div>`;
}

function statsHtml(library) {
    const c = library.counts;
    const tiles = library.kind === 'music'
        ? [['Artists', c.artists], ['Albums', c.albums], ['Tracks', c.tracks], ['Files', c.files]]
        : [['Movies', c.movies], ['Shows', c.shows], ['Episodes', c.episodes], ['Files', c.files]];
    return `<div class="ms-library-stats mb-3">${tiles.map(([label, value]) =>
        `<div class="ms-library-stat"><div class="ms-library-stat-value">${fmtNumber(value)}</div><div class="ms-library-stat-label">${label}</div></div>`).join('')}</div>`;
}

function progressHtml(library) {
    const scan  = library.scan;
    const state = scan.state;
    if (state === 'scanning') {
        const counts = scan.counts ?? {};
        const where  = scan.folder ? ` in <code>${escapeHtml(scan.folder)}</code>` : '';
        const parts  = [plural(counts.filesSeen ?? 0, 'file') + ' found'];
        if (counts.filesAdded)   parts.push(`${fmtNumber(counts.filesAdded)} new`);
        if (counts.filesChanged) parts.push(`${fmtNumber(counts.filesChanged)} changed`);
        if (counts.filesMissing) parts.push(`${fmtNumber(counts.filesMissing)} missing`);
        return `<div class="ms-library-progress mb-3">
            <div class="small mb-1">Looking for new and changed files${where}… <span class="text-muted">${parts.join(' · ')}</span></div>
            <div class="progress"><div class="progress-bar progress-bar-striped progress-bar-animated" style="width: 100%"></div></div>
        </div>`;
    }
    if (state === 'probing') {
        const total = Math.max(library.counts.files, scan.probePending);
        const done  = Math.max(0, total - scan.probePending);
        const pct   = total > 0 ? Math.round(done * 100 / total) : 0;
        return `<div class="ms-library-progress mb-3">
            <div class="small mb-1">Reading media details… <span class="text-muted">${plural(scan.probePending, 'file')} left</span></div>
            <div class="progress" role="progressbar" aria-valuenow="${pct}" aria-valuemin="0" aria-valuemax="100"><div class="progress-bar" style="width: ${pct}%"></div></div>
        </div>`;
    }
    if (state === 'matching') {
        return `<div class="ms-library-progress mb-3"><div class="small mb-1">Matching titles… <span class="text-muted">${fmtNumber(scan.itemsMatched)} of ${fmtNumber(scan.itemsFound)}</span></div>
            <div class="progress"><div class="progress-bar progress-bar-striped progress-bar-animated" style="width: 100%"></div></div></div>`;
    }
    return '';
}

function alertsHtml(library) {
    const blocks = [];
    if (library.error) {
        blocks.push(`<div class="alert alert-danger small py-2 mb-2"><i class="fas fa-circle-exclamation me-1"></i>The last scan failed: ${escapeHtml(library.error)}</div>`);
    }
    if (library.missingGuardTripped) {
        const guard = library.warnings.find(w => w.includes('missing-file guard')) ?? '';
        blocks.push(`<div class="alert alert-warning small py-2 mb-2">
            <div><i class="fas fa-triangle-exclamation me-1"></i><strong>Scan paused to protect your library.</strong> ${escapeHtml(guard)}</div>
            <button type="button" class="btn btn-sm btn-warning mt-2" data-action="scan-anyway" data-id="${library.id}">Scan anyway</button>
        </div>`);
    }
    const others = library.warnings.filter(w => !w.includes('missing-file guard'));
    if (others.length) {
        blocks.push(`<div class="alert alert-warning small py-2 mb-2"><i class="fas fa-triangle-exclamation me-1"></i>Some folders could not be read; files under them were kept.
            <ul class="mb-0 mt-1 ps-3">${others.slice(0, 5).map(w => `<li class="text-break">${escapeHtml(w)}</li>`).join('')}</ul></div>`);
    }
    if (library.counts.probeErrors > 0) {
        const examples = library.probeErrors.map(p =>
            `<li class="text-break"><code>${escapeHtml(fileName(p.path))}</code> — ${escapeHtml(p.error)}</li>`).join('');
        blocks.push(`<div class="alert alert-warning small py-2 mb-2">
            <div><i class="fas fa-file-circle-exclamation me-1"></i>${plural(library.counts.probeErrors, 'file')} could not be read; Snacks retries automatically.</div>
            ${examples ? `<ul class="mb-1 mt-1 ps-3">${examples}</ul>` : ''}
            <button type="button" class="btn btn-sm btn-outline-warning mt-1" data-action="retry-probes" data-id="${library.id}">Retry now</button>
        </div>`);
    }
    if (library.overlaps.length) {
        blocks.push(`<div class="alert alert-secondary small py-2 mb-2"><i class="fas fa-circle-info me-1"></i>Shares folders with another library:
            <ul class="mb-0 mt-1 ps-3">${library.overlaps.map(o => `<li class="text-break">${escapeHtml(o)}</li>`).join('')}</ul></div>`);
    }
    if (library.counts.missingFiles > 0) {
        blocks.push(`<div class="small text-muted mb-2"><i class="fas fa-ghost me-1"></i>${plural(library.counts.missingFiles, 'missing file')} kept for now; removed after the grace period unless they come back.</div>`);
    }
    return blocks.join('');
}

function scheduleHtml(library) {
    const last = library.lastScanCompletedAt
        ? `Last scanned ${escapeHtml(relativeTime(library.lastScanCompletedAt))}`
        : 'Not scanned yet';
    if (library.scanIntervalMinutes === 0) return `${last} · scans manually`;
    const next = library.nextScanAt ? `next ${escapeHtml(relativeTime(library.nextScanAt))}` : 'first scan soon';
    return `${last} · scans ${escapeHtml(intervalLabel(library.scanIntervalMinutes))} (${next})`;
}


// ---------------------------------------------------------------------------
// Live updates
// ---------------------------------------------------------------------------

const onLibraryEvent = (e) => {
    const status  = e.detail;
    const library = libraries.get(status?.libraryId);
    if (!library) {
        // A library created elsewhere: reload the whole list.
        if (status?.libraryId != null) loadAll();
        return;
    }
    library.scan = { ...library.scan, state: status.state, startedAt: status.startedAt, completedAt: status.completedAt,
                     folder: status.folder, counts: status.counts };
    renderCard(library);
    scheduleRefetch(library.id);
};

const onStateEvent = (e) => {
    if (e.detail?.enabled) loadAll();
    else renderAll({ off: true });
};


// ---------------------------------------------------------------------------
// Actions
// ---------------------------------------------------------------------------

async function onCardClick(e) {
    const button = e.target.closest('[data-action]');
    if (!button || !$('mediaServerLibrariesList')?.contains(button)) return;
    const id      = Number(button.dataset.id);
    const library = libraries.get(id);
    if (!library) return;

    switch (button.dataset.action) {
        case 'scan':          return scan(library, {}, 'Scan queued');
        case 'scan-anyway':   return confirmScanAnyway(library);
        case 'rescan-folder': return pickFolder((folder) => scan(library, { folder }, 'Folder rescan queued'), library.folders[0] ?? '');
        case 'retry-probes':  return retryProbes(library);
        case 'edit':          return openForm(library);
        case 'delete':        return confirmDelete(library);
    }
}

async function scan(library, options, message) {
    try {
        await mediaServerApi.scanLibrary(library.id, options);
        library.scan = { ...library.scan, queued: true };
        renderCard(library);
        scheduleRefetch(library.id, 300);
        toast(`${message}: ${library.name}`, 'success');
    } catch (err) {
        toast(`Could not start the scan: ${err.message}`, 'danger');
    }
}

async function confirmScanAnyway(library) {
    const ok = await showConfirmModal('Scan anyway?',
        `<p>The last scan of <strong>${escapeHtml(library.name)}</strong> would have marked many files as missing, so it changed nothing.</p>
         <p class="mb-0">If those files were really removed, scan anyway: they are marked missing (their titles and watch progress
         stay) and removed after the grace period. If a drive is just unmounted, mount it and use <em>Scan now</em> instead.</p>`,
        'Scan anyway');
    if (ok) await scan(library, { ignoreMissingGuard: true }, 'Scan queued');
}

async function retryProbes(library) {
    try {
        const result = await mediaServerApi.retryLibraryProbes(library.id);
        toast(`Retrying ${plural(result.files, 'file')} in ${library.name}`, 'success');
        scheduleRefetch(library.id, 300);
    } catch (err) {
        toast(`Could not retry: ${err.message}`, 'danger');
    }
}

async function confirmDelete(library) {
    const ok = await showConfirmModal('Delete library',
        `<p>Delete the library <strong>${escapeHtml(library.name)}</strong>?</p>
         <ul class="small mb-0 ps-3">
            <li>Your files are not touched; Snacks only stops listing them.</li>
            <li>Titles, watch progress, My List and history are kept, so adding the folders again restores everything.</li>
            <li>Files no other library holds become unavailable and are removed from the catalog after the grace period.</li>
         </ul>`,
        'Delete library');
    if (!ok) return;
    try {
        await mediaServerApi.deleteLibrary(library.id);
        libraries.delete(library.id);
        document.querySelector(`[data-library-card="${library.id}"]`)?.remove();
        renderEmptyState();
        toast(`Deleted ${library.name}`, 'success');
    } catch (err) {
        toast(`Could not delete the library: ${err.message}`, 'danger');
    }
}


// ---------------------------------------------------------------------------
// Add / edit form
// ---------------------------------------------------------------------------

function openForm(library = null) {
    editing     = library;
    formFolders = library ? [...library.folders] : [];

    $('mediaServerLibraryModalTitle').innerHTML = library
        ? `<i class="fas fa-pen-to-square me-2"></i>Edit ${escapeHtml(library.name)}`
        : '<i class="fas fa-plus me-2"></i>Add library';
    $('mediaServerLibraryName').value = library?.name ?? '';

    const kind = library?.kind ?? 'video';
    for (const input of document.querySelectorAll('input[name="mediaServerLibraryKind"]')) {
        input.checked  = input.value === kind;
        input.disabled = !!library;
    }
    $('mediaServerLibraryKindLocked').classList.toggle('d-none', !library);
    // Seek thumbnails in advance (trickplayEnabled): video libraries only; off for a new library.
    const trickplay = $('mediaServerLibraryTrickplayEnabled');
    if (trickplay) trickplay.checked = !!library?.trickplayEnabled;
    syncTrickplayRow();

    const interval = library?.scanIntervalMinutes ?? defaultInterval;
    const options  = [...INTERVALS];
    if (!options.some(([m]) => m === interval)) options.push([interval, `Every ${interval} minutes`]);
    $('mediaServerLibraryInterval').innerHTML = options
        .sort((a, b) => a[0] - b[0])
        .map(([m, label]) => `<option value="${m}" ${m === interval ? 'selected' : ''}>${escapeHtml(label)}${m === defaultInterval && !library ? ' (default)' : ''}</option>`)
        .join('');

    showFormError(null);
    renderFolders();
    openModal('mediaServerLibraryModal');
    setTimeout(() => $('mediaServerLibraryName')?.focus(), 50);
}

/** Shows the seek-thumbnail switch for video libraries only (music has no pictures to seek through). */
function syncTrickplayRow() {
    const kind = editing?.kind ?? document.querySelector('input[name="mediaServerLibraryKind"]:checked')?.value ?? 'video';
    $('mediaServerLibraryTrickplayRow')?.classList.toggle('d-none', kind !== 'video');
}

function renderFolders() {
    const list = $('mediaServerLibraryFolders');
    if (formFolders.length === 0) {
        list.innerHTML = '<li class="ms-folder-empty text-muted small">No folders yet. Use <em>Add folder</em> to choose one.</li>';
        return;
    }
    list.innerHTML = formFolders.map((folder, index) => `
        <li class="ms-folder-row">
            <i class="fas fa-folder text-muted"></i>
            <code class="flex-grow-1 text-break">${escapeHtml(folder)}</code>
            <button type="button" class="btn btn-sm btn-link text-danger p-0" data-remove-folder="${index}" title="Remove folder" aria-label="Remove ${escapeHtml(folder)}">
                <i class="fas fa-xmark"></i>
            </button>
        </li>`).join('');
}

function onFolderListClick(e) {
    const remove = e.target.closest('[data-remove-folder]');
    if (!remove) return;
    formFolders.splice(Number(remove.dataset.removeFolder), 1);
    renderFolders();
}

function addFolder() {
    pickFolder((folder) => {
        if (!formFolders.includes(folder)) formFolders.push(folder);
        renderFolders();
    }, formFolders[formFolders.length - 1] ?? '');
}

function showFormError(message) {
    const box = $('mediaServerLibraryFormError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

async function saveForm(e) {
    e.preventDefault();
    const name = $('mediaServerLibraryName').value.trim();
    if (!name) return showFormError('Give the library a name.');
    if (formFolders.length === 0) return showFormError('Add at least one folder.');

    const body = {
        name,
        folders: formFolders,
        scanIntervalMinutes: Number($('mediaServerLibraryInterval').value),
    };
    if (!editing) body.kind = document.querySelector('input[name="mediaServerLibraryKind"]:checked')?.value ?? 'video';
    if ((editing?.kind ?? body.kind) === 'video' && $('mediaServerLibraryTrickplayEnabled'))
        body.trickplayEnabled = $('mediaServerLibraryTrickplayEnabled').checked;

    const button = $('mediaServerLibrarySaveBtn');
    button.disabled = true;
    try {
        const result = editing
            ? await mediaServerApi.updateLibrary(editing.id, body)
            : await mediaServerApi.createLibrary(body);
        closeModal('mediaServerLibraryModal');
        libraries.set(result.library.id, result.library);
        renderCard(result.library);
        schedulePoll();
        toast(editing ? `Saved ${result.library.name}` : `Added ${result.library.name}; scanning now`, 'success');
        for (const warning of result.warnings ?? []) toast(warning, 'warning');
    } catch (err) {
        showFormError(err.message);
    } finally {
        button.disabled = false;
    }
}


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-libraries', {
    mount: () => {
        mounted = true;
        libraries = new Map();
        $('mediaServerLibrariesRefreshBtn')?.addEventListener('click', loadAll);
        $('mediaServerLibrariesAddBtn')?.addEventListener('click', () => openForm());
        $('mediaServerLibrariesEmptyAddBtn')?.addEventListener('click', () => openForm());
        $('mediaServerLibrariesList')?.addEventListener('click', onCardClick);
        $('mediaServerLibraryFolders')?.addEventListener('click', onFolderListClick);
        $('mediaServerLibraryAddFolderBtn')?.addEventListener('click', addFolder);
        $('mediaServerLibraryForm')?.addEventListener('submit', saveForm);
        for (const input of document.querySelectorAll('input[name="mediaServerLibraryKind"]')) input.addEventListener('change', syncTrickplayRow);
        window.addEventListener('snacks:media-server-library', onLibraryEvent);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        loadAll();
    },
    unmount: () => {
        mounted = false;
        loadGeneration++;
        for (const timer of refetchTimers.values()) clearTimeout(timer);
        refetchTimers.clear();
        clearTimeout(pollTimer);
        pollTimer = null;
        window.removeEventListener('snacks:media-server-library', onLibraryEvent);
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
