/**
 * `/media-server/history` page (optional media server module).
 *
 * Every playback, newest first, from `GET /api/media-server/history`: when,
 * the title as it was then (with its show and episode), profile and device,
 * how it was delivered (Direct Play / Direct Stream / transcode and the
 * cluster node that made most of it), and how much was watched. Filters:
 * profile, device (narrowed to the profile's), and a date range in the
 * browser's time zone. Paged 50 at a time.
 *
 * Live updates: main.js re-dispatches the `MediaServerPlaybackStatus` SignalR
 * event as `snacks:media-server-playback`; when a playback ended and the first
 * page is shown without an end date, it is refetched (debounced). No polling.
 *
 * Control-panel sign-in off: the API answers `admin_auth_required` (history is
 * a lasting log of every profile's viewing) and the page shows why instead.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';
import { fmtNumber, formatClock, formatSpan, formatWhen, relativeTime, methodBadge, producerName, openSecuritySettings } from './playback-format.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const PAGE_SIZE        = 50;
const REFETCH_DELAY_MS = 1200;

const $ = (id) => document.getElementById(id);

let mounted      = false;
let skip         = 0;
let total        = 0;
let profiles     = [];
let devices      = [];
let lastEnded    = null;   // `ended` of the last playback event (a start alone changes no history)
let refetchTimer = null;
let generation   = 0;


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

function filters() {
    const day = (id, endOfDay) => {
        const value = $(id)?.value;
        if (!value) return undefined;
        // The picked calendar day in the browser's time zone, as a UTC instant: "to" includes the whole day.
        const [y, m, d] = value.split('-').map(Number);
        return new Date(y, m - 1, endOfDay ? d + 1 : d).toISOString();
    };
    return {
        userId:   $('mediaServerHistoryProfile')?.value || undefined,
        deviceId: $('mediaServerHistoryDevice')?.value || undefined,
        from:     day('mediaServerHistoryFrom', false),
        to:       day('mediaServerHistoryTo', true),
        skip,
        take:     PAGE_SIZE,
    };
}

async function load() {
    if (!mounted) return;
    const mine = ++generation;
    $('mediaServerHistoryLoading')?.classList.toggle('is-overlay', !$('mediaServerHistoryTableWrap')?.classList.contains('d-none'));
    $('mediaServerHistoryLoading')?.classList.remove('d-none');
    try {
        const page = await mediaServerApi.listHistory(filters());
        if (!mounted || mine !== generation) return;
        showError(null);
        $('mediaServerHistoryOff')?.classList.add('d-none');
        $('mediaServerHistoryAuthOff')?.classList.add('d-none');
        $('mediaServerHistoryContent')?.classList.remove('d-none');
        total = page.total;
        if (page.items.length === 0 && skip > 0 && total > 0) {
            // The page emptied under us (filters changed meanwhile): back to the last page that has rows.
            skip = Math.max(0, Math.floor((total - 1) / PAGE_SIZE) * PAGE_SIZE);
            return load();
        }
        renderFilters(page.profiles ?? [], page.devices ?? []);
        renderRows(page.items);
    } catch (err) {
        if (!mounted || mine !== generation) return;
        if (err.code === 'server_disabled') {
            $('mediaServerHistoryOff')?.classList.remove('d-none');
            $('mediaServerHistoryAuthOff')?.classList.add('d-none');
            $('mediaServerHistoryContent')?.classList.add('d-none');
            showError(null);
        } else if (err.code === 'admin_auth_required') {
            $('mediaServerHistoryAuthOff')?.classList.remove('d-none');
            $('mediaServerHistoryOff')?.classList.add('d-none');
            $('mediaServerHistoryContent')?.classList.add('d-none');
            showError(null);
        } else {
            showError(`Could not load the history: ${err.message}`);
        }
    } finally {
        if (mine === generation) $('mediaServerHistoryLoading')?.classList.add('d-none');
    }
}

function showError(message) {
    const box = $('mediaServerHistoryError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function renderFilters(nextProfiles, nextDevices) {
    const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
    if (!same(profiles, nextProfiles)) {
        profiles = nextProfiles;
        const select = $('mediaServerHistoryProfile');
        const value = select.value;
        select.innerHTML = '<option value="">All profiles</option>'
            + profiles.map(p => `<option value="${p.id}">${escapeHtml(p.name)}</option>`).join('');
        select.value = profiles.some(p => String(p.id) === value) ? value : '';
    }
    if (!same(devices, nextDevices) || $('mediaServerHistoryDevice').dataset.forProfile !== ($('mediaServerHistoryProfile').value || '')) {
        devices = nextDevices;
        renderDeviceOptions();
    }
}

function renderDeviceOptions() {
    const select = $('mediaServerHistoryDevice');
    const profile = $('mediaServerHistoryProfile').value;
    const value = select.value;
    const shown = profile ? devices.filter(d => String(d.userId) === profile) : devices;
    select.innerHTML = '<option value="">All devices</option>'
        + shown.map(d => `<option value="${d.id}">${escapeHtml(d.name)}${d.platform ? ` · ${escapeHtml(d.platform)}` : ''}${d.revoked ? ' (signed out)' : ''}</option>`).join('');
    select.value = shown.some(d => String(d.id) === value) ? value : '';
    select.dataset.forProfile = profile || '';
}

function renderRows(items) {
    const filtered = Object.entries(filters()).some(([k, v]) => !['skip', 'take'].includes(k) && v);
    $('mediaServerHistoryEmpty')?.classList.toggle('d-none', items.length > 0);
    $('mediaServerHistoryTableWrap')?.classList.toggle('d-none', items.length === 0);
    if (items.length === 0) {
        $('mediaServerHistoryEmptyTitle').textContent = filtered ? 'No plays match these filters' : 'Nothing played yet';
        $('mediaServerHistoryEmptyText').textContent  = filtered
            ? 'Try another profile, device or date range, or clear the filters.'
            : 'Each playback in the Snacks Player is recorded here when it ends, with the profile, device, how it was delivered and how much was watched.';
    }
    $('mediaServerHistoryRows').innerHTML = items.map(rowHtml).join('');
    const first = items.length ? skip + 1 : 0;
    const last = skip + items.length;
    $('mediaServerHistoryRange').textContent = total === 0 ? '' : `${fmtNumber(first)}–${fmtNumber(last)} of ${fmtNumber(total)} plays`;
    $('mediaServerHistoryPrevBtn').disabled = skip === 0;
    $('mediaServerHistoryNextBtn').disabled = last >= total;
}

function rowHtml(row) {
    const when = `<div>${escapeHtml(formatWhen(row.startedAt))}</div><div class="small text-muted">${escapeHtml(relativeTime(row.startedAt) ?? '')}</div>`;
    const episode = row.itemType === 'episode' && row.showTitle
        ? `<div class="small text-muted text-truncate">${escapeHtml(row.showTitle)}${row.seasonNumber != null ? ` · S${row.seasonNumber} E${row.episodeNumber ?? '?'}` : ''}</div>` : '';
    const artist = row.itemType === 'track' && row.showTitle ? `<div class="small text-muted text-truncate">${escapeHtml(row.showTitle)}</div>` : '';
    const icon = { movie: 'fa-film', episode: 'fa-tv', track: 'fa-music' }[row.itemType] ?? 'fa-circle-play';
    const title = `<div class="d-flex gap-2 min-w-0"><i class="fas ${icon} text-muted mt-1"></i><div class="min-w-0"><div class="text-truncate fw-semibold">${escapeHtml(row.title)}</div>${episode}${artist}</div></div>`;
    const who = `<div class="text-truncate">${escapeHtml(row.profileName ?? `Profile ${row.userId}`)}</div>`
        + `<div class="small text-muted text-truncate">${row.deviceName ? `${escapeHtml(row.deviceName)}${row.platform ? ` · ${escapeHtml(row.platform)}` : ''}` : 'device removed'}</div>`;
    const node = row.method === 'transcode'
        ? `<div class="small text-muted text-truncate" title="Where most of its video was encoded">${row.videoNode ? escapeHtml(producerName(row.videoNode)) : 'this server'}</div>` : '';
    const how = `${methodBadge(row.method)}${node}`;
    const span = row.endPositionSeconds != null
        ? `${escapeHtml(formatClock(row.startPositionSeconds))} → ${escapeHtml(formatClock(row.endPositionSeconds))}` : '';
    const watched = row.completed
        ? '<span class="badge text-bg-success"><i class="fas fa-check me-1"></i>Finished</span>'
        : `<span>${escapeHtml(formatSpan(row.watchedSeconds))}</span>`;
    const of = row.durationSeconds ? ` <span class="text-muted">of ${escapeHtml(formatSpan(row.durationSeconds))}</span>` : '';
    const elapsed = row.elapsedSeconds != null ? `<div class="small text-muted">${escapeHtml(formatSpan(row.elapsedSeconds))} session${span ? ` · ${span}` : ''}</div>` : '';
    return `<tr>
        <td class="text-nowrap">${when}</td>
        <td class="ms-history-title">${title}<div class="d-md-none small text-muted mt-1 text-truncate">${escapeHtml(row.profileName ?? '')}${row.deviceName ? ` · ${escapeHtml(row.deviceName)}` : ''}</div></td>
        <td class="d-none d-md-table-cell ms-history-who">${who}</td>
        <td>${how}</td>
        <td class="text-end text-nowrap">${watched}${of}${elapsed}</td>
    </tr>`;
}


// ---------------------------------------------------------------------------
// Events
// ---------------------------------------------------------------------------

function resetAndLoad() {
    skip = 0;
    load();
}

function onPlaybackEvent(e) {
    const ended = e.detail?.ended;
    if (ended == null || ended === lastEnded) return;
    lastEnded = ended;
    // Only the newest page of an open-ended range can gain a row.
    if (skip !== 0 || $('mediaServerHistoryTo')?.value) return;
    clearTimeout(refetchTimer);
    refetchTimer = setTimeout(load, REFETCH_DELAY_MS);
}

const onStateEvent = () => resetAndLoad();


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-history', {
    mount: () => {
        mounted   = true;
        skip      = 0;
        total     = 0;
        profiles  = [];
        devices   = [];
        lastEnded = null;
        $('mediaServerHistoryRefreshBtn')?.addEventListener('click', load);
        $('mediaServerHistorySecurityLink')?.addEventListener('click', openSecuritySettings);
        $('mediaServerHistoryProfile')?.addEventListener('change', () => { renderDeviceOptions(); resetAndLoad(); });
        $('mediaServerHistoryDevice')?.addEventListener('change', resetAndLoad);
        $('mediaServerHistoryFrom')?.addEventListener('change', resetAndLoad);
        $('mediaServerHistoryTo')?.addEventListener('change', resetAndLoad);
        $('mediaServerHistoryFilters')?.addEventListener('submit', (e) => { e.preventDefault(); resetAndLoad(); });
        $('mediaServerHistoryClearBtn')?.addEventListener('click', () => {
            for (const id of ['mediaServerHistoryProfile', 'mediaServerHistoryDevice', 'mediaServerHistoryFrom', 'mediaServerHistoryTo']) $(id).value = '';
            renderDeviceOptions();
            resetAndLoad();
        });
        $('mediaServerHistoryPrevBtn')?.addEventListener('click', () => { skip = Math.max(0, skip - PAGE_SIZE); load(); });
        $('mediaServerHistoryNextBtn')?.addEventListener('click', () => { if (skip + PAGE_SIZE < total) { skip += PAGE_SIZE; load(); } });
        window.addEventListener('snacks:media-server-playback', onPlaybackEvent);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        load();
    },
    unmount: () => {
        mounted = false;
        generation++;
        clearTimeout(refetchTimer);
        window.removeEventListener('snacks:media-server-playback', onPlaybackEvent);
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
