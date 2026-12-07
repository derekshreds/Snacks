/**
 * `/media-server/jobs` page (optional media server module).
 *
 * The background media-job service from `GET /api/media-server/jobs`: its
 * state (running, paused, waiting), disk used per kind against
 * its size limit (seek thumbnails, motion previews, resume frames), what runs
 * now with its progress, what waits per kind and priority, counters since the
 * media server started and the recent failures with their titles. Pause /
 * Resume save the `mediaJobsPaused` setting (`POST …/jobs/pause|resume`).
 *
 * Polls every 3 s while work runs or waits and every 30 s otherwise, only
 * while the tab is visible.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';
import { fmtNumber, plural, formatBytes, formatSpan, relativeTime, toast, openMediaServerSettings, visiblePoller } from './playback-format.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const BUSY_POLL_MS = 3000;
const IDLE_POLL_MS = 30000;

const KINDS = {
    trickplay:   { text: 'Seek thumbnails', icon: 'fa-images', unit: 'sheet', noun: 'title',   hint: 'pictures shown while seeking' },
    preview:     { text: 'Motion previews', icon: 'fa-film',   unit: 'step',  noun: 'preview', hint: 'muted clips on Home' },
    resumeFrame: { text: 'Resume frames',   icon: 'fa-image',  unit: 'step',  noun: 'frame',   hint: 'the picture where someone stopped' },
    markers:     { text: 'Intro & credits', icon: 'fa-forward', unit: 'step', noun: 'episode', hint: 'Skip Intro and Up Next points, found from each season\u2019s shared sound' },
};

const PRIORITIES = {
    playing:       'Playing now',
    interactive:   'Opened or just watched',
    homeCandidate: 'On Home',
    recent:        'Recently added',
    backfill:      'While idle',
};

const $ = (id) => document.getElementById(id);

let mounted    = false;
let data       = null;
let poller     = null;
let generation = 0;
let toggling   = false;


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function load() {
    if (!mounted) return;
    const mine = ++generation;
    try {
        const next = await mediaServerApi.getJobs();
        if (!mounted || mine !== generation) return;
        apply(next);
    } catch (err) {
        if (!mounted || mine !== generation) return;
        if (err.code === 'server_disabled') {
            data = null;
            $('mediaServerJobsOff')?.classList.remove('d-none');
            $('mediaServerJobsContent')?.classList.add('d-none');
            $('mediaServerJobsPauseBtn').disabled = true;
            showError(null);
        } else {
            showError(`Could not load the background jobs: ${err.message}`);
        }
    } finally {
        $('mediaServerJobsLoading')?.classList.add('d-none');
    }
}

function apply(next) {
    data = next;
    showError(null);
    $('mediaServerJobsOff')?.classList.add('d-none');
    render();
}

function busy() {
    return !!data && ((data.active?.length ?? 0) > 0 || (data.queuedTotal ?? 0) > 0);
}

function showError(message) {
    const box = $('mediaServerJobsError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function render() {
    if (!mounted || !data) return;
    $('mediaServerJobsContent')?.classList.remove('d-none');
    $('mediaServerJobsRetryBtn')?.classList.toggle('d-none', !(data.running && (data.failedAssets ?? 0) > 0));
    renderState();
    $('mediaServerJobsDisk').innerHTML     = diskHtml(data);
    $('mediaServerJobsActive').innerHTML   = activeHtml(data);
    $('mediaServerJobsQueue').innerHTML    = queueHtml(data);
    $('mediaServerJobsCounters').innerHTML = countersHtml(data);
    $('mediaServerJobsFailures').innerHTML = failuresHtml(data);
}

function renderState() {
    const badge = $('mediaServerJobsState');
    const text  = $('mediaServerJobsStateText');
    let label, cls, sentence;
    if (!data.running) {
        [label, cls] = ['Starting', 'text-bg-info'];
        sentence = 'The job service starts with the media server.';
    } else if (data.paused) {
        [label, cls] = ['Paused', 'text-bg-warning'];
        sentence = 'Queued work waits. Thumbnails for a title someone starts playing are still made, so seeking shows pictures.';
    } else if (data.yieldingToPlayback) {
        [label, cls] = ['Waiting for playback', 'text-bg-info'];
        sentence = 'Players need the encoders right now; background work continues when they are free.';
    } else if (busy()) {
        [label, cls] = ['Working', 'text-bg-primary'];
        sentence = `Runs ${plural(data.concurrency, 'job')} at a time on the CPU at the lowest priority, below batch encodes and playback.`;
    } else {
        [label, cls] = ['Idle', 'text-bg-success'];
        // Idle time always has work of its own: intro and credits of every episode (and, with previews on, the titles Home lists).
        sentence = 'Nothing to do. New work arrives when titles are played, opened or shown on Home, and for the rest of the library while the server is idle.';
    }
    if (data.pausedPinned) sentence += ' The pause switch is pinned by SNACKS_MEDIA_MediaJobsPaused: a change here lasts until Snacks restarts.';
    if (data.settings && !data.settings.previewsEnabled) sentence += ' Motion previews are turned off.';
    const advance = (data.libraries ?? []).filter(l => l.trickplayEnabled).map(l => l.name);
    if (advance.length) sentence += ` Thumbnails are made in advance for ${advance.map(n => `“${n}”`).join(', ')}, up to the size limit.`;
    badge.className = `badge ${cls} ms-jobs-state`;
    badge.textContent = label;
    text.textContent = sentence;

    const button = $('mediaServerJobsPauseBtn');
    button.disabled = toggling || !data.running;
    button.className = `btn btn-sm ${data.paused ? 'btn-outline-success' : 'btn-outline-warning'}`;
    button.querySelector('i').className = `fas ${data.paused ? 'fa-play' : 'fa-pause'} me-1`;
    button.querySelector('span').textContent = data.paused ? 'Resume' : 'Pause';
}

function diskHtml(view) {
    return (view.disk ?? []).map(d => {
        const kind = KINDS[d.kind] ?? { text: d.kind, icon: 'fa-box', hint: '' };
        const cap = d.capBytes > 0;
        const fill = cap ? Math.min(100, (d.bytes / d.capBytes) * 100) : 0;
        const limit = cap ? `of ${formatBytes(d.capBytes)}` : 'kept with the artwork';
        return `
            <div class="ms-library-stat">
                <div class="d-flex align-items-baseline justify-content-between gap-2">
                    <div class="ms-library-stat-value">${escapeHtml(formatBytes(d.bytes))}</div>
                    <div class="small text-muted text-truncate">${escapeHtml(limit)}</div>
                </div>
                <div class="ms-library-stat-label"><i class="fas ${kind.icon} me-1"></i>${escapeHtml(kind.text)}</div>
                ${cap ? `<div class="ms-np-bar my-1" title="${fill.toFixed(0)} % of the limit"><div class="${fill >= 90 ? 'is-over' : ''}" style="width:${fill.toFixed(1)}%"></div></div>` : '<div class="my-1" style="height:6px"></div>'}
                <div class="small text-muted">${escapeHtml(plural(d.assets, kind.noun ?? 'file'))}</div>
            </div>`;
    }).join('');
}

function activeHtml(view) {
    const active = view.active ?? [];
    if (active.length === 0) return '<div class="small text-muted"><i class="fas fa-circle-check me-1 text-success"></i>Nothing running.</div>';
    return active.map(a => {
        const kind = KINDS[a.kind] ?? { text: a.kind, icon: 'fa-box', unit: 'step' };
        const progress = a.units > 0 ? Math.min(100, (a.progress / a.units) * 100) : null;
        const elapsed = a.startedAt ? formatSpan((Date.now() - new Date(a.startedAt).getTime()) / 1000) : '';
        // A job waits at a step boundary for playback, a pause, or its file to come back.
        const waiting = a.waiting ? '<span class="badge text-bg-info ms-1" title="Waiting for playback, a pause, or its file to come back">waiting</span>' : '';
        return `
            <div class="ms-jobs-row">
                <div class="d-flex align-items-center gap-2 min-w-0">
                    <i class="fas ${kind.icon} text-muted"></i>
                    <span class="fw-semibold text-truncate flex-grow-1">${escapeHtml(a.title ?? a.fileName ?? `File ${a.libraryFileId}`)}</span>
                    <span class="small text-muted flex-shrink-0">${escapeHtml(elapsed)}</span>
                </div>
                <div class="small text-muted">${escapeHtml(kind.text)} · ${escapeHtml(PRIORITIES[a.priority] ?? a.priority)}${waiting}</div>
                ${progress != null ? `<div class="ms-np-bar mt-1" title="${fmtNumber(a.progress)} of ${fmtNumber(a.units)} ${kind.unit}s"><div style="width:${progress.toFixed(1)}%"></div></div>` : ''}
            </div>`;
    }).join('');
}

function queueHtml(view) {
    const queued = view.queued ?? {};
    const kinds = Object.keys(KINDS).filter(k => queued[k] && Object.values(queued[k]).some(n => n > 0));
    if (kinds.length === 0) return '<div class="small text-muted">Nothing waiting.</div>';
    return kinds.map(k => {
        const rows = Object.keys(PRIORITIES).filter(p => (queued[k][p] ?? 0) > 0)
            .map(p => `<dt>${escapeHtml(PRIORITIES[p])}</dt><dd>${fmtNumber(queued[k][p])}</dd>`).join('');
        return `<div class="ms-library-section-title"><i class="fas ${KINDS[k].icon} me-1"></i>${escapeHtml(KINDS[k].text)}</div>
                <dl class="ms-np-facts ms-np-facts-compact mb-3">${rows}</dl>`;
    }).join('') + '<div class="small text-muted">Higher rows run first; a title someone plays goes ahead of everything.</div>';
}

function countersHtml(view) {
    const rows = [
        ['Made', view.completed],
        ['Failed', view.failed],
        ['Interrupted for more urgent work', view.preempted],
        ['Put back for later (starved, file out of reach or indexer busy; not a failure)', view.deferred ?? 0],
        ['Removed to stay within the size limits', view.evicted],
    ];
    const maintenance = view.lastMaintenanceAt ? `<div class="small text-muted mt-2">Last clean-up ${escapeHtml(relativeTime(view.lastMaintenanceAt))}.</div>` : '';
    return `<dl class="ms-np-facts ms-np-facts-compact mb-0">${rows.map(([n, v]) => `<dt>${escapeHtml(n)}</dt><dd>${fmtNumber(v)}</dd>`).join('')}</dl>${maintenance}`;
}

function failuresHtml(view) {
    const failures = view.recentFailures ?? [];
    if (failures.length === 0) return '<div class="small text-muted"><i class="fas fa-circle-check me-1 text-success"></i>None.</div>';
    return failures.slice().reverse().map(f => `
        <div class="ms-jobs-row">
            <div class="d-flex align-items-center gap-2 min-w-0">
                <i class="fas ${(KINDS[f.kind] ?? { icon: 'fa-box' }).icon} text-muted"></i>
                <span class="fw-semibold text-truncate flex-grow-1">${escapeHtml(f.title ?? `File ${f.libraryFileId}`)}</span>
                <span class="small text-muted flex-shrink-0">${escapeHtml(relativeTime(f.at) ?? '')}</span>
            </div>
            <div class="small text-muted text-break">${escapeHtml((KINDS[f.kind] ?? { text: f.kind }).text)}: ${escapeHtml(f.error)}</div>
        </div>`).join('') + '<div class="small text-muted mt-2">Failed work is tried again later (up to three times) when the title is asked for, or now with Retry failed.</div>';
}


// ---------------------------------------------------------------------------
// Actions
// ---------------------------------------------------------------------------

async function togglePause() {
    if (!data || toggling) return;
    toggling = true;
    const pausing = !data.paused;
    $('mediaServerJobsPauseBtn').disabled = true;
    try {
        apply(pausing ? await mediaServerApi.pauseJobs() : await mediaServerApi.resumeJobs());
        toast(pausing ? 'Background jobs paused' : 'Background jobs resumed', 'success');
    } catch (err) {
        toast(`Could not ${pausing ? 'pause' : 'resume'}: ${err.message}`, 'danger');
    } finally {
        toggling = false;
        if (data) renderState();
        poller?.schedule();
    }
}

async function retryFailed() {
    const button = $('mediaServerJobsRetryBtn');
    if (!button || button.disabled) return;
    button.disabled = true;
    try {
        const result = await mediaServerApi.retryFailedJobs();
        apply(result.jobs);
        toast(result.retried > 0 ? `${plural(result.retried, 'failed job')} queued again` : 'Nothing had failed', 'success');
    } catch (err) {
        toast(`Could not retry: ${err.message}`, 'danger');
    } finally {
        button.disabled = false;
        poller?.schedule();
    }
}

const onStateEvent = () => poller?.now();


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-jobs', {
    mount: () => {
        mounted = true;
        data = null;
        $('mediaServerJobsRefreshBtn')?.addEventListener('click', () => poller?.now());
        $('mediaServerJobsSettingsBtn')?.addEventListener('click', openMediaServerSettings);
        $('mediaServerJobsPauseBtn')?.addEventListener('click', togglePause);
        $('mediaServerJobsRetryBtn')?.addEventListener('click', retryFailed);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        poller = visiblePoller(load, () => busy() ? BUSY_POLL_MS : IDLE_POLL_MS);
        poller.now();
    },
    unmount: () => {
        mounted = false;
        generation++;
        poller?.stop();
        poller = null;
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
