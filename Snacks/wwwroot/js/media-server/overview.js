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

    $('mediaServerOverviewSummary').textContent = accessSummary(status);
    $('mediaServerOverviewLive').hidden = status.state !== 'on' || status.nodeRole;

    const errorBox = $('mediaServerOverviewError');
    errorBox.textContent = status.error ?? '';
    errorBox.classList.toggle('d-none', !status.error);

    $('mediaServerOverviewCounts').innerHTML  = countsHtml(status.counts);
    $('mediaServerOverviewStorage').innerHTML = storageHtml(status);
}

function accessSummary(status) {
    if (status.nodeRole) return 'The media server runs on the master or a standalone install.';
    if (status.state === 'on') {
        const access = status.remotePlayers?.effective ? 'Local and remote players' : 'Local players only';
        const auth = status.adminAuthEnabled ? 'Control panel sign-in enabled' : 'Control panel sign-in disabled';
        return `${access} · ${auth}`;
    }
    if (status.state === 'starting') return 'Preparing storage and the media database…';
    if (status.state === 'error') return 'Could not start the media server. Check Media Server settings.';
    return 'Transcoding only. Open Settings to enable the media server.';
}

function countsHtml(counts) {
    if (!counts) return '<span class="text-muted small">Available while the media server is running.</span>';
    const rows = [
        ['Libraries',        counts.libraries,   'fa-photo-film',   '/media-server/libraries'],
        ['Catalog items',    counts.catalogItems, 'fa-layer-group',  '/media-server/catalog'],
        ['Files',            counts.files,       'fa-file-video'],
        ['Player accounts',  counts.players,     'fa-users',        '/media-server/players'],
        ['Signed-in devices', counts.devices,    'fa-desktop',      '/media-server/players'],
    ];
    return rows.map(([name, value, icon, path]) => {
        const content = `<i class="fas ${icon}"></i>${name}<strong>${Number(value).toLocaleString()}</strong>`;
        return path
            ? `<a href="${path}" data-spa-link>${content}<i class="fas fa-chevron-right"></i></a>`
            : `<div>${content}</div>`;
    }).join('');
}

function storageHtml(status) {
    const line = (label, entry, state) => `
        <div class="server-path">
            <div><strong>${label}</strong>${entry?.isDefault ? ' <small class="text-muted">Default</small>' : ''}
                <small>${state}</small></div>
            <code>${escapeHtml(entry?.path ?? '')}</code>
        </div>`;
    const folder = (label, entry) => {
        if (!entry) return '';
        const state = entry.error ? `<span class="text-danger">${escapeHtml(entry.error)}</span>`
            : entry.writable ? '<span class="text-success"><i class="fas fa-check me-1"></i>Writable</span>'
            : entry.exists ? 'Exists' : 'Not created yet';
        return line(label, entry, state);
    };
    const db = status.database;
    return folder('Metadata', status.storage?.metadata)
        + folder('Transcode cache', status.storage?.transcodeCache)
        + line('Database', db, db?.exists ? formatBytes(db.sizeBytes) : 'Not created yet');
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
