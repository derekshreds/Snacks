/**
 * `/media-server` overview page (optional module).
 *
 * Registers the `media-server` page with the SPA shell. On mount it renders
 * `GET /api/media-server/status` (state, storage, counts) and refreshes when
 * the state changes (`snacks:media-server-state`, dispatched by main.js from
 * the `MediaServerStateChanged` SignalR event). Later phases add their own
 * pages next to this one.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';


const STATE_LABELS = {
    on:       { text: 'Running',  cls: 'text-bg-success' },
    starting: { text: 'Starting', cls: 'text-bg-info' },
    error:    { text: 'Error',    cls: 'text-bg-danger' },
    off:      { text: 'Off',      cls: 'text-bg-secondary' },
};

const $ = (id) => document.getElementById(id);

let mounted = false;


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

async function refresh() {
    if (!mounted) return;
    try {
        render(await mediaServerApi.getStatus());
    } catch (err) {
        const box = $('mediaServerOverviewError');
        if (box) {
            box.textContent = `Could not load the media server status: ${err.message}`;
            box.classList.remove('d-none');
        }
    }
}

function render(status) {
    if (!mounted || !$('mediaServerOverviewState')) return;

    const label = STATE_LABELS[status.state] ?? STATE_LABELS.off;
    const badge = $('mediaServerOverviewState');
    badge.textContent = status.nodeRole ? 'Worker node' : label.text;
    badge.className   = `badge ${status.nodeRole ? 'text-bg-secondary' : label.cls}`;

    $('mediaServerOverviewSummary').innerHTML = summaryHtml(status);

    const errorBox = $('mediaServerOverviewError');
    errorBox.textContent = status.error ?? '';
    errorBox.classList.toggle('d-none', !status.error);

    $('mediaServerOverviewCounts').innerHTML  = countsHtml(status.counts);
    $('mediaServerOverviewStorage').innerHTML = storageHtml(status);
}

function summaryHtml(status) {
    if (status.nodeRole)
        return '<p class="mb-0">This instance is a cluster worker node. The media server runs only on the master or a standalone install.</p>';
    if (status.state === 'on') {
        const remote = status.remotePlayers?.effective
            ? 'Players may also connect from outside your local network.'
            : 'Players connect from your local network only.';
        return `<p class="mb-0">The media server is running. ${escapeHtml(remote)}</p>`;
    }
    if (status.state === 'starting') return '<p class="mb-0">Preparing storage and the media database…</p>';
    if (status.state === 'error')    return '<p class="mb-0">The media server is enabled but could not start. Open Settings to fix the problem.</p>';
    return '<p class="mb-0">The media server is off, so Snacks runs as a transcoder only. Turn it on under Settings &rarr; Media Server.</p>';
}

function countsHtml(counts) {
    if (!counts) return '<span class="text-muted small">Available while the media server is running.</span>';
    const rows = [
        ['Libraries',        counts.libraries],
        ['Catalog items',    counts.catalogItems],
        ['Files',            counts.files],
        ['Player accounts',  counts.players],
        ['Signed-in devices', counts.devices],
    ];
    return '<dl class="row mb-0">' + rows.map(([name, value]) =>
        `<dt class="col-7 fw-normal text-muted">${escapeHtml(name)}</dt><dd class="col-5 mb-1 text-end">${escapeHtml(String(value))}</dd>`).join('') + '</dl>';
}

function storageHtml(status) {
    const line = (label, entry) => {
        if (!entry) return '';
        const state = entry.error ? `<span class="text-danger">${escapeHtml(entry.error)}</span>`
            : entry.writable ? '<span class="text-success">writable</span>'
            : entry.exists ? '<span class="text-muted">exists</span>'
            : '<span class="text-muted">not created yet</span>';
        return `<div class="mb-2"><div class="small text-muted">${escapeHtml(label)}${entry.isDefault ? ' (default)' : ''}</div>`
            + `<code class="small">${escapeHtml(entry.path)}</code><div class="small">${state}</div></div>`;
    };
    const db = status.database;
    return line('Metadata', status.storage?.metadata)
        + line('Transcode cache', status.storage?.transcodeCache)
        + `<div><div class="small text-muted">Database</div><code class="small">${escapeHtml(db?.path ?? '')}</code>`
        + `<div class="small text-muted">${db?.exists ? escapeHtml(formatBytes(db.sizeBytes)) : 'not created yet'}</div></div>`;
}

function formatBytes(bytes) {
    if (bytes == null) return '—';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let value = bytes;
    let unit  = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}

function openSettings() {
    document.getElementById('openSettingsBtn')?.click();
    document.querySelector('[data-bs-target="#mediaServerTab"]')?.click();
}

const onStateEvent = () => refresh();


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server', {
    mount: () => {
        mounted = true;
        $('mediaServerOverviewRefreshBtn')?.addEventListener('click', refresh);
        $('mediaServerOverviewSettingsBtn')?.addEventListener('click', openSettings);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        refresh();
    },
    unmount: () => {
        mounted = false;
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
