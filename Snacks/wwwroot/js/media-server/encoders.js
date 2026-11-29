/**
 * `/media-server/encoders` page (optional media server module).
 *
 * This server's playback encoders with their self-tests (usable, keyframes
 * where asked, stable header), the HDR tone mappers its FFmpeg build passed,
 * the measured encode speeds admission books with, and what every cluster
 * node that accepts playback chunks reported — from
 * `GET /api/media-server/encoders`. "Re-test" (confirmed) calls
 * `POST /api/media-server/encoders/retest`; while tests run the page polls
 * every 2 s (only while visible), else not at all.
 */

import { registerPage }     from '../core/navigation.js';
import { mediaServerApi }   from './api.js';
import { escapeHtml }       from '../utils/dom.js';
import { showConfirmModal } from '../utils/modal-controller.js';
import { fmtNumber, relativeTime, deviceLabel, toast, visiblePoller } from './playback-format.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const TEST_POLL_MS = 2000;
/** How long after a re-test the page keeps polling at most, even if nothing reports "testing". */
const RETEST_WATCH_MS = 60000;

const ROLES = {
    h264:     'H.264 qualities',
    hevc:     'HEVC qualities (devices that play HEVC)',
    fallback: 'Fallback (software)',
};

const NODE_STATES = {
    ready: 'text-bg-success', testing: 'text-bg-info', cooling: 'text-bg-warning', stale: 'text-bg-danger',
    failed: 'text-bg-danger', incompatible: 'text-bg-secondary', excluded: 'text-bg-secondary', unknown: 'text-bg-secondary',
};

const $ = (id) => document.getElementById(id);

let mounted     = false;
let data        = null;
let poller      = null;
let watchUntil  = 0;
let generation  = 0;


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function load() {
    if (!mounted) return;
    const mine = ++generation;
    try {
        const next = await mediaServerApi.getEncoders();
        if (!mounted || mine !== generation) return;
        data = next;
        showError(null);
        $('mediaServerEncodersOff')?.classList.add('d-none');
        render();
    } catch (err) {
        if (!mounted || mine !== generation) return;
        if (err.code === 'server_disabled') {
            data = null;
            $('mediaServerEncodersOff')?.classList.remove('d-none');
            $('mediaServerEncodersContent')?.classList.add('d-none');
            showError(null);
        } else {
            showError(`Could not load the encoders: ${err.message}`);
        }
    } finally {
        $('mediaServerEncodersLoading')?.classList.add('d-none');
    }
}

function testing() {
    if (!data) return false;
    return data.benchmarking || (data.encoders ?? []).some(e => e.testing) || !data.probed;
}

function showError(message) {
    const box = $('mediaServerEncodersError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function render() {
    if (!mounted || !data) return;
    $('mediaServerEncodersContent')?.classList.remove('d-none');
    $('mediaServerEncodersTesting')?.classList.toggle('d-none', !testing());
    $('mediaServerEncodersSummary').innerHTML = summaryHtml(data);
    $('mediaServerEncodersRows').innerHTML = (data.encoders ?? []).map(encoderRow).join('')
        || emptyRow(4, data.probed ? 'No playback encoder found in this FFmpeg build.' : 'Reading the FFmpeg build…');
    $('mediaServerEncodersToneMappers').innerHTML = (data.toneMappers ?? []).map(toneMapperRow).join('')
        || emptyRow(4, 'Not validated yet: the tone mappers are checked when the media server starts or the first HDR title plays.');
    $('mediaServerEncodersSpeeds').innerHTML = (data.speeds ?? []).map(speedRow).join('')
        || emptyRow(5, 'Nothing measured yet: the benchmark runs when the media server starts.');
    const nodes = data.nodes ?? [];
    $('mediaServerEncodersNodesCard')?.classList.toggle('d-none', nodes.length === 0);
    $('mediaServerEncodersNodes').innerHTML = nodes.map(nodeHtml).join('');
}

function summaryHtml(view) {
    const mappers = [...new Set((view.toneMappers ?? []).filter(t => t.passed && !t.consumer.endsWith('+hlg')).map(t => t.mapper))];
    const tiles = [
        ['H.264 encoder', view.h264Encoder ?? 'none', 'the encoder every quality uses'],
        ['HEVC encoder', view.hevcEncoder ?? 'none', view.hevcEncoder ? 'hardware HEVC for devices that play it' : 'no hardware HEVC encoder'],
        ['HDR → SDR', mappers.length ? mappers.join(', ') : 'none', mappers.length ? 'validated tone mappers, best first' : (view.zscaleFilter ? 'zscale present, not validated yet' : 'HDR titles that need it cannot play')],
        ['FFmpeg build', view.buildHash ? String(view.buildHash).slice(0, 12) : '—', view.overlayFilter ? 'can burn in PGS, VobSub and DVB subtitles' : 'no overlay filter: no subtitle burn-in'],
    ];
    return tiles.map(([label, value, hint]) => `
        <div class="ms-library-stat">
            <div class="ms-library-stat-value text-truncate" title="${escapeHtml(value)}">${escapeHtml(value)}</div>
            <div class="ms-library-stat-label">${escapeHtml(label)}</div>
            <div class="small text-muted text-truncate" title="${escapeHtml(hint)}">${escapeHtml(hint)}</div>
        </div>`).join('');
}

function selfTestBadge(test, isTesting) {
    if (isTesting) return '<span class="badge text-bg-info"><span class="spinner-border spinner-border-sm me-1" style="width:.7rem;height:.7rem"></span>Testing</span>';
    if (!test) return '<span class="badge text-bg-secondary">Not tested yet</span><div class="small text-muted">tested on first use</div>';
    if (!test.usable) {
        return `<span class="badge text-bg-danger"><i class="fas fa-xmark me-1"></i>Unusable</span>${test.transient ? ' <span class="badge text-bg-dark">will retry</span>' : ''}`
            + (test.error ? `<div class="small text-muted text-break">${escapeHtml(test.error)}</div>` : '');
    }
    const notes = [];
    if (!test.forcedIdrReliable) notes.push('keyframes not always where asked → one-segment chunks');
    if (!test.initStable) notes.push('header differs between runs → a header per segment');
    const badge = notes.length
        ? '<span class="badge text-bg-warning"><i class="fas fa-triangle-exclamation me-1"></i>Works, with a workaround</span>'
        : '<span class="badge text-bg-success"><i class="fas fa-check me-1"></i>Passed</span>';
    return badge + (notes.length ? `<div class="small text-muted">${notes.map(escapeHtml).join('; ')}</div>` : '')
        + (test.codec ? `<div class="small text-muted"><code>${escapeHtml(test.codec)}</code></div>` : '');
}

/** An HEVC encoder's HDR self-test — HDR titles get HDR qualities beside the Original only once it passed. */
function hdrNote(test) {
    if (!test) return '';
    if (test.usable && test.forcedIdrReliable) return '<div class="small text-muted"><i class="fas fa-check me-1"></i>HDR qualities (Main10) passed</div>';
    return `<div class="small text-muted">HDR qualities: not used${test.error ? ` (${escapeHtml(test.error)})` : ''}; HDR titles play the Original only</div>`;
}

function encoderRow(e) {
    const tested = e.selfTest ? `${escapeHtml(relativeTime(e.selfTest.testedAt) ?? '')}<div class="small text-muted">${fmtNumber(e.selfTest.elapsedMilliseconds)} ms</div>` : '—';
    return `<tr>
        <td><code>${escapeHtml(e.encoder)}</code><div class="small text-muted">${escapeHtml(deviceLabel(e.device))}</div></td>
        <td class="small">${escapeHtml(ROLES[e.role] ?? e.role)}</td>
        <td>${selfTestBadge(e.selfTest, e.testing)}${e.offered === false && e.role !== 'fallback' ? '<div class="small text-muted">not used until its self-test passes; qualities use libx264</div>' : ''}${hdrNote(e.hdrSelfTest)}</td>
        <td class="d-none d-md-table-cell small">${tested}</td>
    </tr>`;
}

function toneMapperRow(t) {
    const hlg = t.consumer.endsWith('+hlg');
    const consumer = t.consumer.replace(/\+hlg$/, '');
    const into = consumer === 'software' ? 'software frames' : consumer.startsWith('hw:') ? `${consumer.slice(3)} directly` : consumer;
    const result = t.passed
        ? '<span class="badge text-bg-success"><i class="fas fa-check me-1"></i>Passed</span>'
        : `<span class="badge text-bg-danger"><i class="fas fa-xmark me-1"></i>Failed</span>${t.transient ? ' <span class="badge text-bg-dark">will retry</span>' : ''}`
          + (t.error ? `<div class="small text-muted text-break">${escapeHtml(t.error)}</div>` : '');
    const luma = (v) => v == null ? '—' : Math.round(v);
    return `<tr>
        <td><code>${escapeHtml(t.mapper)}</code> <span class="badge text-bg-dark">${hlg ? 'HLG' : 'PQ'}</span></td>
        <td class="small">${escapeHtml(into)}</td>
        <td>${result}</td>
        <td class="d-none d-md-table-cell small text-muted">dark ${luma(t.darkLuma)} · white ${luma(t.brightLuma)}<div>${escapeHtml(relativeTime(t.validatedAt) ?? '')}</div></td>
    </tr>`;
}

function pipelineName(p) {
    if (p === 'plain') return 'Encode';
    if (p === 'burnin') return 'Encode + subtitles';
    if (p?.startsWith('tonemap')) return `Tone map${p.includes('-') ? ` (${p.split('-')[1].replace('+burnin', '')})` : ''}${p.endsWith('+burnin') ? ' + subtitles' : ''}`;
    return p;
}

function speedRow(s) {
    const who = s.encoder ? `<code>${escapeHtml(s.encoder)}</code>` : `<span>${escapeHtml(s.producer ?? 'cluster node')}</span>`;
    const [height, codec] = String(s.rungClass).split('-');
    const source = s.sourceClass === 'synthetic' ? '<span class="text-muted">benchmark</span>' : escapeHtml(s.sourceClass);
    return `<tr>
        <td>${who}</td>
        <td class="small">${escapeHtml(height ? `${height}p` : s.rungClass)} ${escapeHtml((codec ?? '').toUpperCase())}</td>
        <td class="small">${escapeHtml(pipelineName(s.pipeline))}</td>
        <td class="d-none d-md-table-cell small">${source}</td>
        <td class="text-end"><strong>${Number(s.speed).toFixed(1)}×</strong><div class="small text-muted">${s.samples === 1 ? '1 sample' : `${fmtNumber(s.samples)} samples`}</div></td>
    </tr>`;
}

function nodeHtml(n) {
    const tests = (n.selfTests ?? []).map(t => `
        <div class="d-flex align-items-start gap-2 small mt-1">
            <code class="flex-shrink-0">${escapeHtml(t.encoder)}</code>
            <div class="min-w-0">${selfTestBadge(t, false)}</div>
        </div>`).join('');
    return `
        <div class="ms-np-node">
            <div class="d-flex align-items-center gap-2">
                <i class="fas fa-microchip text-muted"></i>
                <span class="fw-semibold flex-grow-1 text-truncate">${escapeHtml(n.name)}</span>
                <span class="badge ${NODE_STATES[n.state] ?? 'text-bg-secondary'}">${escapeHtml(n.state)}</span>
            </div>
            ${tests || '<div class="small text-muted mt-1">No self-test reported yet.</div>'}
        </div>`;
}

function emptyRow(columns, text) {
    return `<tr><td colspan="${columns}" class="text-muted small py-3 text-center">${escapeHtml(text)}</td></tr>`;
}


// ---------------------------------------------------------------------------
// Actions
// ---------------------------------------------------------------------------

async function retest() {
    const ok = await showConfirmModal('Re-test encoders',
        `<p>Forget this server's encoder self-tests and tone-mapper checks and run them again now?</p>
         <p class="small mb-0">They run in the background in about 15 seconds, together with the speed benchmark. Playback keeps
         working meanwhile; use this after an FFmpeg, driver or hardware change.</p>`,
        'Re-test');
    if (!ok) return;
    const button = $('mediaServerEncodersRetestBtn');
    button.disabled = true;
    try {
        const result = await mediaServerApi.retestEncoders();
        toast(result.forgotten ? `Re-testing (${result.forgotten} result${result.forgotten === 1 ? '' : 's'} forgotten)` : 'Re-testing encoders', 'info');
        watchUntil = Date.now() + RETEST_WATCH_MS;
        poller?.now();
    } catch (err) {
        toast(`Could not start the re-test: ${err.message}`, 'danger');
    } finally {
        button.disabled = false;
    }
}

const onStateEvent = () => poller?.now();


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-encoders', {
    mount: () => {
        mounted = true;
        data = null;
        watchUntil = 0;
        $('mediaServerEncodersRefreshBtn')?.addEventListener('click', () => poller?.now());
        $('mediaServerEncodersRetestBtn')?.addEventListener('click', retest);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        poller = visiblePoller(load, () => testing() || Date.now() < watchUntil ? TEST_POLL_MS : null);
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
