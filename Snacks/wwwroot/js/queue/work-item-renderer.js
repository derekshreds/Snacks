/**
 * Rendering and disclosure behavior for media cards.
 *
 * No module state and no DOM lookups beyond the element passed into
 * {@link updateWorkItemDom}. Keeping this layer stateless means rendering
 * logic can be updated in isolation from {@link QueueManager}, which owns
 * the work-item map and the container-reconcile loop.
 *
 * `formatFileSize`, `formatBitrate`, and `formatDuration` live in `site.js`
 * as classical globals that are accessible from any module.
 */

import { escapeHtml } from '../utils/dom.js';


// ---------------------------------------------------------------------------
// Constants
// ---------------------------------------------------------------------------

/**
 * Statuses that render an animated transfer progress bar. Used both for
 * layout decisions (which container to place the card in) and for
 * rendering (progress bar vs. not).
 */
export const TRANSFER_STATUSES = Object.freeze(['Processing', 'Uploading', 'Downloading']);

/**
 * Numeric → canonical status name lookup (the hub emits numbers).
 *
 * MUST stay in sync with the C# `WorkItemStatus` enum (see
 * `Snacks/Models/WorkItem.cs`). Order and indices matter — a mismatch here
 * silently relabels statuses at the UI layer.
 */
const STATUS_NAMES_BY_CODE = Object.freeze({
    0: 'Pending',
    1: 'Processing',
    2: 'Completed',
    3: 'Failed',
    4: 'Cancelled',
    5: 'Stopped',
    6: 'Uploading',
    7: 'Downloading',
    8: 'NoSavings',
});


// ---------------------------------------------------------------------------
// Public: status + action buttons
// ---------------------------------------------------------------------------

/**
 * Converts a numeric or string status into a canonical status string.
 *
 * @param {number|string} status
 * @returns {string}
 */
export function getStatusString(status) {
    if (typeof status === 'string') return status;
    return STATUS_NAMES_BY_CODE[status] ?? 'Unknown';
}

/**
 * Friendly display text for a status badge. Single-word statuses (Pending,
 * Completed, …) pass straight through. Compound
 * enum names get a space inserted so they don't render as a run-on (e.g.
 * "NoSavings" → "No Savings" instead of "NOSAVINGS"). The class still derives
 * from the raw status, so color styling is unaffected.
 *
 * @param {number|string} status
 * @returns {string}
 */
export function getStatusLabel(status) {
    const s = getStatusString(status);
    return s.replace(/([a-z0-9])([A-Z])/g, '$1 $2');
}

/** Pending database rows have less metadata than active or completed jobs.
 * Only show facts in the payload, without probing files or fetching logs. */
function workFacts(item) {
    const codec = item.sourceCodec || (item.isHevc ? 'HEVC' : '');
    const raster = item.sourceWidth > 0 && item.sourceHeight > 0
        ? `${item.sourceWidth} × ${item.sourceHeight}` : '';
    const source = [codec.toUpperCase(), raster, item.sourceIsHdr && 'HDR'].filter(Boolean).join(' · ');
    const rows = [
        ['Source path', item.path, 'source-path'],
        ['Status', getStatusLabel(item.status)],
        ['Source format', source],
        ['Source size', item.size > 0 && formatFileSize(item.size)],
        ['Output size', item.outputSize > 0 && formatFileSize(item.outputSize)],
        ['Duration', item.length > 0 && formatDuration(item.length)],
        ['Bitrate', item.bitrate > 0 && formatBitrate(item.bitrate)],
        ['Profile', item.videoProfileName],
        ['Rule', item.videoRuleName],
        ['Encoder', item.videoEncoderName],
        ['Node', item.assignedNodeName],
        ['Policy', item.videoPolicyAction !== 'UseSimpleSettings' && item.videoPolicyAction],
        ['Added', item.createdAt && new Date(item.createdAt).toLocaleString()],
        ['Started', item.startedAt && new Date(item.startedAt).toLocaleString()],
        ['Ended', item.completedAt && new Date(item.completedAt).toLocaleString()],
    ];
    if (item.startedAt && item.completedAt) {
        const seconds = (Date.parse(item.completedAt) - Date.parse(item.startedAt)) / 1000;
        if (seconds >= 0) rows.push(['Run time', formatDuration(seconds)]);
    }
    if (getStatusString(item.status) === 'Completed' && item.outputSize > 0 && item.size > item.outputSize) {
        rows.push(['Space saved', formatFileSize(item.size - item.outputSize), 'saved']);
    }
    return rows.filter(([, value]) => value).map(([name, value, cls = '']) =>
        `<div class="${cls}"><dt>${name}</dt><dd>${escapeHtml(value)}</dd></div>`).join('');
}

// Keep the source name intact. The detail dialog always has the complete
// path, even when a release name needs to be shortened on a phone.
function fileHtml(item) {
    const name = item.fileName || '';
    const parts = name.match(/^(.+)(\.[a-z0-9]{1,5})$/i);
    const icon = item.kind === 'Music' || item.kind === 1 ? 'fa-music' : 'fa-file-video';
    return `<button type="button" class="work-file" title="${escapeHtml(name)}" aria-label="${escapeHtml(name)}"
                aria-haspopup="dialog" aria-expanded="false" data-action="details" aria-controls="job-facts-${escapeHtml(item.id)}">
        <i class="fas ${icon}" aria-hidden="true"></i>
        <span class="file-label"><strong>${escapeHtml(parts ? parts[1] : name)}</strong>${parts ? `<span class="work-extension">${escapeHtml(parts[2])}</span>` : ''}</span>
        <i class="fas fa-angle-down" aria-hidden="true"></i>
    </button>`;
}

function jobProgress(job) {
    return getStatusString(job.status) === 'Processing' ? job.progress || 0 : job.transferProgress || 0;
}

function meterHtml(job) {
    if (!TRANSFER_STATUSES.includes(job.status)) return '';
    const pct = jobProgress(job);
    return `<div class="progress">
        <div class="progress-bar progress-bar-striped progress-bar-animated" role="progressbar"
             aria-label="${getStatusLabel(job.status)}" style="width:${pct}%"
             aria-valuenow="${pct}" aria-valuemin="0" aria-valuemax="100"></div>
    </div><span class="progress-label">${pct}%</span>`;
}

function metaHtml(item) {
    const size = item.size > 0 && formatFileSize(item.size);
    const duration = item.length > 0 && formatDuration(item.length);
    const bitrate = item.bitrate > 0 && formatBitrate(item.bitrate);
    let change = '';
    if (size && item.outputSize > 0 && ['Completed', 'NoSavings'].includes(item.status)) {
        const pct = Math.round(100 * (item.outputSize - item.size) / item.size);
        const sign = pct < 0 ? '−' : pct > 0 ? '+' : '';
        const color = pct < 0 ? 'text-success' : pct > 0 ? 'text-danger' : 'text-muted';
        change = ` → ${formatFileSize(item.outputSize)} <span class="${color}">${sign}${Math.abs(pct)}%</span>`;
    }
    return [
        size && `<span class="work-size">${size}${change}</span>`,
        duration && `<span class="work-duration">${duration}</span>`,
        bitrate && `<span class="work-bitrate">${bitrate}</span>`,
    ].filter(Boolean).join('');
}

function jobNotice(job, expanded = false) {
    const message = job.errorMessage || job.waitReason;
    const [style, icon] = job.errorMessage ? ['job-error', 'fa-triangle-exclamation'] : ['wait-reason', 'fa-hourglass-half'];
    if (!message) return '';
    const text = escapeHtml(message);
    if (expanded) return `<div class="job-notice ${style}" tabindex="0">${text}</div>`;
    return `<button type="button" data-action="details" class="job-notice ${style}" aria-haspopup="dialog"
              title="View full message"><i class="fas ${icon} me-2" aria-hidden="true"></i>${text}</button>`;
}

function actionButton(action, label, icon) {
    return `<button type="button" class="${action}-btn" data-action="${action}" title="${label}" aria-label="${label}">
        <i class="fas fa-${icon}" aria-hidden="true"></i></button>`;
}

export function getActionButtons(item) {
    const log = actionButton('log', 'View log', 'terminal');
    switch (item.status) {
        case 'Pending':
            return actionButton('prioritize', 'Move to front', 'angles-up') + actionButton('remove', 'Remove from queue', 'times');
        case 'Processing':
        case 'Uploading':
        case 'Downloading':
            return log + actionButton('remove', 'Stop or cancel', 'times');
        case 'Completed':
        case 'Cancelled':
        case 'Stopped':
            return log;
        case 'Failed':
        case 'NoSavings':
            return log + actionButton('retry', 'Retry', 'rotate-right');
        default:
            return '';
    }
}

function context(item) {
    return item.assignedNodeName || (item.status === 'Processing' ? item.videoProfileName || item.videoEncoderName : '') || '';
}

function summary(item) {
    return `<div class="work-summary">
        ${fileHtml(item)}
        <div class="work-actions">${getActionButtons(item)}</div>
        <div class="work-info">
            <span class="status-badge status-${item.status.toLowerCase()}">${escapeHtml(getStatusLabel(item.status))}</span>
            <span class="work-node" title="${escapeHtml(context(item))}">${escapeHtml(context(item))}</span>
            <div class="work-meta">${metaHtml(item)}</div>
            ${jobNotice(item)}
        </div>
        <div class="work-meter">${meterHtml(item)}</div>
    </div>`;
}

export function getWorkItemHtml(item) {
    return summary(item) + `
    <div class="work-facts snacks-modal-backdrop" role="dialog" aria-modal="true"
         aria-label="${escapeHtml(item.fileName)}" id="job-facts-${escapeHtml(item.id)}" hidden></div>`;
}

function updateFacts(panel, item) {
    const list = panel.querySelector('dl');
    const next = workFacts(item);
    if (list.innerHTML !== next) list.innerHTML = next;
    const meter = panel.querySelector('.detail-progress');
    meter.textContent = TRANSFER_STATUSES.includes(getStatusString(item.status))
        ? getStatusLabel(item.status) + ' · ' + jobProgress(item) + '%'
        : getStatusLabel(item.status);
}

export function toggleWorkFacts(element, item) {
    const panel = element.querySelector('.work-facts');
    const trigger = element.querySelector('.work-file');
    if (!panel.hidden) {
        panel.classList.remove('open');
        return;
    }
    panel.innerHTML = `<div class="snacks-modal-wrapper">
        <div class="snacks-modal-dialog">
            <div class="job-detail-heading">
                <button class="btn-close" type="button" data-action="details" aria-label="Close job details"></button>
                <span class="detail-progress"></span>
                <h2>${escapeHtml(item.fileName)}</h2>
            </div>
            <div class="modal-body">
                <div class="work-actions detail-actions">${getActionButtons({status:getStatusString(item.status)})}</div>
                ${jobNotice(item, true)}
                <dl></dl>
            </div>
        </div>
    </div>`;
    updateFacts(panel, item);
    const bounds = trigger.getBoundingClientRect();
    panel.style.setProperty('--origin-x', (bounds.left + bounds.width / 2 - innerWidth / 2) + 'px');
    panel.style.setProperty('--origin-y', (bounds.top + bounds.height / 2 - innerHeight / 2) + 'px');
    panel.hidden = false;
    trigger.setAttribute('aria-expanded','true');
    panel.classList.add('open');
    panel.querySelector('.btn-close').focus({preventScroll: true});
    // The shared controller handles Escape, outside dismissal and the focus trap.
    const observer = new MutationObserver(() => {
        if (panel.classList.contains('open')) return;
        observer.disconnect();
        panel.hidden = true;
        panel.replaceChildren();
        trigger.setAttribute('aria-expanded','false');
        if (!document.querySelector('.snacks-modal-backdrop.open')) trigger.focus({ preventScroll: true });
    });
    observer.observe(panel, { attributes: true, attributeFilter: ['class'] });
}

function setText(element, text) {
    if (element.textContent !== text) element.textContent = text;
}

// Keep the file and actions mounted through progress and status
// changes. In particular, never re-trigger the entrance during a heartbeat.
export function updateWorkItemDom(element, item) {
    const changed = item.status !== element.dataset.status;
    const active = TRANSFER_STATUSES.includes(item.status);
    const facts = element.querySelector('.work-facts');
    if (changed) {
        const state = element.querySelector('.status-badge');
        state.className = 'status-badge status-' + item.status.toLowerCase();
        setText(state, getStatusLabel(item.status));
        element.querySelector('.work-actions').innerHTML = getActionButtons(item);
        if (!facts.hidden) facts.querySelector('.work-actions').innerHTML = getActionButtons(item);
    }
    if (changed) {
        const meter = element.querySelector('.work-meter');
        const next = meterHtml(item);
        if (meter.innerHTML !== next) meter.innerHTML = next;
    } else if (active) {
        const bar = element.querySelector('.progress-bar');
        const pct = String(jobProgress(item));
        if (bar.getAttribute('aria-valuenow') !== pct) {
            bar.style.width = pct + '%';
            bar.setAttribute('aria-valuenow', pct);
            setText(element.querySelector('.progress-label'), pct + '%');
        }
    }
    const meta = element.querySelector('.work-meta');
    const nextMeta = metaHtml(item);
    if (meta.innerHTML !== nextMeta) meta.innerHTML = nextMeta;
    const node = element.querySelector('.work-node');
    if (node.textContent !== context(item)) node.title = node.textContent = context(item);
    const info = element.querySelector('.work-info');
    const notice = info.querySelector('.job-notice');
    if (notice?.textContent !== (item.errorMessage || item.waitReason || undefined) ||
        !!notice?.classList.contains('job-error') !== !!item.errorMessage) {
        notice?.remove();
        info.insertAdjacentHTML('beforeend', jobNotice(item));
        if (!facts.hidden) {
            facts.querySelector('.job-notice')?.remove();
            facts.querySelector('dl').insertAdjacentHTML('beforebegin', jobNotice(item, true));
        }
    }
    if (!facts.hidden) updateFacts(facts, item);
}
