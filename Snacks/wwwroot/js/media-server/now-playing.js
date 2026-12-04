/**
 * `/media-server/now-playing` page (optional media server module).
 *
 * One card per live playback session from `GET /api/media-server/sessions`:
 * title, profile and device, how it plays (Direct Play / Direct Stream /
 * transcode and why), the quality the player fetches out of its ladder, the
 * pipeline (copy, encode, tone map, burn-in), which encoders and cluster nodes
 * made its segments, the measured speed against what admission expected, the
 * position with the segments this server has ready ahead of the player, and
 * "End playback". Music has no playback session: one card per device streaming
 * a track (`music[]`), with the file (codec, bit depth, sample rate…), what the
 * player received (the original, or a FLAC/AAC transcode and why) and the
 * codecs the player said it plays. Beside it: the encode share every device has booked against
 * the playback limit, upload and cache, and the cluster nodes that accept
 * playback chunks.
 *
 * Live updates: main.js re-dispatches the `MediaServerPlaybackStatus` SignalR
 * event (sessions started or ended, counts only) as `snacks:media-server-playback`
 * → refetch at once; while sessions exist the page also polls every 2 s for the
 * figures that change continuously (30 s otherwise, covering a dropped SignalR
 * connection) — only while the tab is visible. Cards are
 * keyed by session id and only their changed parts are rewritten, so focus,
 * hover and scroll position survive every update.
 */

import { registerPage }       from '../core/navigation.js';
import { mediaServerApi }     from './api.js';
import { escapeHtml }         from '../utils/dom.js';
import { showConfirmModal }   from '../utils/modal-controller.js';
import { fmtNumber, formatBytes, formatClock, formatSpan, methodBadge, producerName, deviceLabel, toast,
         openSecuritySettings, visiblePoller } from './playback-format.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const LIVE_POLL_MS = 2000;
/** With nothing playing, the SignalR event announces the next session; this slow poll covers a dropped connection. */
const IDLE_POLL_MS = 30000;

const STATES = {
    playing:   { text: 'Playing',   icon: 'fa-play' },
    paused:    { text: 'Paused',    icon: 'fa-pause' },
    buffering: { text: 'Buffering', icon: 'fa-spinner fa-spin' },
};

const NODE_STATES = {
    ready:        { text: 'Ready',        cls: 'text-bg-success' },
    testing:      { text: 'Testing',      cls: 'text-bg-info' },
    cooling:      { text: 'Cooling down', cls: 'text-bg-warning' },
    stale:        { text: 'Not reachable', cls: 'text-bg-danger' },
    failed:       { text: 'Failed',       cls: 'text-bg-danger' },
    incompatible: { text: 'Other version', cls: 'text-bg-secondary' },
    excluded:     { text: 'Excluded',     cls: 'text-bg-secondary' },
};

const $ = (id) => document.getElementById(id);

let mounted   = false;
let data      = null;     // last GET /sessions
let poller    = null;
let loading   = false;
let generation = 0;


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function load() {
    if (!mounted || loading) return;
    loading = true;
    const mine = generation;
    try {
        const next = await mediaServerApi.listSessions();
        if (!mounted || mine !== generation) return;
        data = next;
        showError(null);
        $('mediaServerNowPlayingOff')?.classList.add('d-none');
        render();
    } catch (err) {
        if (!mounted || mine !== generation) return;
        if (err.code === 'server_disabled') {
            data = null;
            $('mediaServerNowPlayingOff')?.classList.remove('d-none');
            $('mediaServerNowPlayingContent')?.classList.add('d-none');
            showError(null);
        } else {
            showError(`Could not load playback sessions: ${err.message}`);
        }
    } finally {
        loading = false;
        $('mediaServerNowPlayingLoading')?.classList.add('d-none');
    }
}

async function loadAuthNote() {
    try {
        const status = await mediaServerApi.getStatus();
        if (mounted) $('mediaServerNowPlayingAuthOff')?.classList.toggle('d-none', !!status.adminAuthEnabled);
    } catch { /* the note is advisory */ }
}

function showError(message) {
    const box = $('mediaServerNowPlayingError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

/** Sets `el.innerHTML` only when it changed (keeps focus/hover/selection inside untouched parts). */
function patch(el, html) {
    if (el && el.__html !== html) {
        el.innerHTML = html;
        el.__html    = html;
    }
}

function render() {
    if (!mounted || !data) return;
    $('mediaServerNowPlayingContent')?.classList.remove('d-none');
    const items = data.items ?? [];
    const music = data.music ?? [];
    patch($('mediaServerNowPlayingSummary'), summaryHtml(data));
    $('mediaServerNowPlayingEmpty')?.classList.toggle('d-none', items.length + music.length > 0);
    renderList(items);
    renderMusic(music, items.length);
    patch($('mediaServerNowPlayingCapacity'), capacityHtml(data));
    const nodes = data.cluster?.nodes ?? [];
    $('mediaServerNowPlayingClusterCard')?.classList.toggle('d-none', !data.cluster || (nodes.length === 0 && data.cluster.localEncodingEnabled !== false));
    if (data.cluster) patch($('mediaServerNowPlayingCluster'), clusterHtml(data.cluster));
}

function renderList(items) {
    const list = $('mediaServerNowPlayingList');
    if (!list) return;
    const keep = new Set(items.map(s => s.sessionId));
    for (const card of [...list.querySelectorAll(':scope > [data-session-id]')]) {
        if (!keep.has(card.dataset.sessionId)) card.remove();
    }
    items.forEach((session, index) => {
        let card = list.querySelector(`[data-session-id="${CSS.escape(session.sessionId)}"]`);
        if (!card) {
            card = document.createElement('div');
            card.className = 'card ms-np-card mb-3';
            card.dataset.sessionId = session.sessionId;
            card.innerHTML = `
                <div class="card-header d-flex align-items-start gap-2">
                    <div class="flex-grow-1 min-w-0" data-slot="head"></div>
                    <button type="button" class="btn btn-sm btn-outline-danger flex-shrink-0" data-action="end" title="End this playback">
                        <i class="fas fa-stop"></i><span class="d-none d-sm-inline ms-1">End</span>
                    </button>
                </div>
                <div class="card-body">
                    <div data-slot="progress"></div>
                    <dl class="ms-np-facts mb-0" data-slot="facts"></dl>
                </div>`;
        }
        if (list.children[index] !== card) list.insertBefore(card, list.children[index] ?? null);
        patch(card.querySelector('[data-slot="head"]'), headHtml(session));
        patch(card.querySelector('[data-slot="progress"]'), progressHtml(session));
        patch(card.querySelector('[data-slot="facts"]'), factsHtml(session));
    });
}

/** One card per device streaming music, after the video sessions' cards. */
function renderMusic(music, offset) {
    const list = $('mediaServerNowPlayingList');
    if (!list) return;
    const keep = new Set(music.map(m => String(m.deviceId)));
    for (const card of [...list.querySelectorAll(':scope > [data-music-device]')]) {
        if (!keep.has(card.dataset.musicDevice)) card.remove();
    }
    music.forEach((m, index) => {
        let card = list.querySelector(`:scope > [data-music-device="${CSS.escape(String(m.deviceId))}"]`);
        if (!card) {
            card = document.createElement('div');
            card.className = 'card ms-np-card mb-3';
            card.dataset.musicDevice = String(m.deviceId);
            card.innerHTML = `
                <div class="card-header"><div class="min-w-0" data-slot="head"></div></div>
                <div class="card-body"><dl class="ms-np-facts mb-0" data-slot="facts"></dl></div>`;
        }
        if (list.children[offset + index] !== card) list.insertBefore(card, list.children[offset + index] ?? null);
        patch(card.querySelector('[data-slot="head"]'), musicHeadHtml(m));
        patch(card.querySelector('[data-slot="facts"]'), musicFactsHtml(m));
    });
}

const upper = (codec) => String(codec ?? '').toUpperCase();
const kbps = (bits) => `${fmtNumber(Math.round(bits / 1000))} kb/s`;

/** Why a track was not sent as it is. */
function musicReason(m) {
    const listed = m.clientCodecs?.length ? `it plays ${m.clientCodecs.join(', ')}` : 'it named no codecs';
    const sent = m.delivery === 'flac' ? 'sent as lossless FLAC' : `sent as AAC${m.outputBitrate ? ` ${kbps(m.outputBitrate)}` : ''}`;
    return `This player can't play ${upper(m.codec) || 'this file'} (${listed}): ${sent}`;
}

function musicHeadHtml(m) {
    const who = [m.profileName ?? `Profile ${m.userId}`, m.deviceName].filter(Boolean).map(escapeHtml).join(' · ');
    const by = [m.artist, m.album].filter(Boolean).map(escapeHtml).join(' · ');
    const reason = m.delivery === 'original'
        ? '<span class="small text-muted text-truncate ms-np-reason">The original file, unchanged</span>'
        : `<span class="small text-muted text-truncate ms-np-reason" title="${escapeHtml(musicReason(m))}">${escapeHtml(musicReason(m))}</span>`;
    return `
        <div class="ms-np-title text-truncate"><i class="fas fa-music me-2 text-muted"></i>${escapeHtml(m.title || 'Track')}</div>
        ${by ? `<div class="small text-muted text-truncate">${by}</div>` : ''}
        <div class="small text-muted text-truncate"><i class="fas fa-user me-1"></i>${who}</div>
        <div class="d-flex align-items-center gap-2 mt-1 min-w-0">${methodBadge(m.delivery === 'original' ? 'directPlay' : 'transcode')}${reason}</div>`;
}

/** "FLAC · 24-bit / 96 kHz · 2 ch (stereo) · 2,304 kb/s · 52.1 MB". */
function musicSource(m) {
    const depth = m.bitsPerSample && m.sampleRate ? `${m.bitsPerSample}-bit / ${(m.sampleRate / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} kHz`
        : m.sampleRate ? `${(m.sampleRate / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} kHz` : null;
    const channels = m.channels ? `${m.channels} ch${m.layout ? ` (${m.layout})` : ''}` : null;
    return [upper(m.codec) || 'Unknown codec', m.profile, depth, channels, m.bitrate ? kbps(m.bitrate) : null,
        m.container && upper(m.container) !== upper(m.codec) ? `${upper(m.container)} file` : null, formatBytes(m.size)].filter(Boolean).join(' · ');
}

function musicFactsHtml(m) {
    const sent = m.delivery === 'original' ? `The file itself (${escapeHtml(upper(m.outputCodec ?? m.codec) || 'original')})`
        : m.delivery === 'flac' ? 'FLAC (lossless transcode)'
        : `AAC-LC${m.outputBitrate ? ` · ${escapeHtml(kbps(m.outputBitrate))}` : ''} (lossy transcode)`;
    const rows = [
        ['Source', escapeHtml(musicSource(m))],
        ['Sent', sent],
        ['Player plays', m.clientCodecs?.length ? escapeHtml(m.clientCodecs.join(', ')) : '<span class="text-muted">— (not listed: the original is sent)</span>'],
        ['Time', `${escapeHtml(formatClock(m.elapsedSeconds))} of ${escapeHtml(formatClock(m.durationSeconds))}`
            + ' <span class="text-muted small">(from when the track was fetched; a pause is not seen)</span>'],
    ];
    return rows.map(([name, value]) => `<dt>${escapeHtml(name)}</dt><dd>${value}</dd>`).join('');
}

function summaryHtml(view) {
    const items = view.items ?? [];
    const music = view.music ?? [];
    const transcoding = items.filter(s => s.method === 'transcode').length;
    const reserved = view.admission?.reserved ?? {};
    const egress = reserved.egressBitsPerSecond ?? 0;
    const limit = view.admission?.egressBitsPerSecond ?? 0;
    const engine = view.engine ?? {};
    const tiles = [
        ['Streams', fmtNumber(items.length + music.length), `${fmtNumber(view.created)} video started since Snacks started${music.length ? ` · ${fmtNumber(music.length)} music` : ''}`],
        ['Encoding', fmtNumber(transcoding), `${fmtNumber(engine.runningTranscodeJobs ?? 0)} of ${fmtNumber(engine.transcodeSlots ?? 0)} encode slots busy`],
        ['Upload', mbps(egress), limit > 0 ? `of ${mbps(limit)} allowed` : 'no limit set'],
        ['Segment cache', formatBytes(engine.cacheBytes), `of ${formatBytes(engine.cacheMaxBytes)}`],
    ];
    return tiles.map(([label, value, hint]) => `
        <div class="ms-library-stat">
            <div class="ms-library-stat-value">${escapeHtml(value)}</div>
            <div class="ms-library-stat-label">${escapeHtml(label)}</div>
            <div class="small text-muted text-truncate" title="${escapeHtml(hint)}">${escapeHtml(hint)}</div>
        </div>`).join('');
}

function headHtml(s) {
    const context = s.itemType === 'episode'
        ? `<div class="small text-muted text-truncate">${escapeHtml(s.showTitle ?? 'Episode')}${s.seasonNumber != null ? ` · S${s.seasonNumber} E${s.episodeNumber ?? '?'}` : ''}</div>`
        : '';
    const who = [s.profileName ?? `Profile ${s.userId}`, s.deviceName].filter(Boolean).map(escapeHtml).join(' · ');
    const reason = s.method !== 'directPlay' && s.transcodeReason
        ? `<span class="small text-muted text-truncate ms-np-reason" title="${escapeHtml(s.transcodeReason)}">${escapeHtml(sentence(s.transcodeReason))}</span>` : '';
    return `
        <div class="ms-np-title text-truncate">${escapeHtml(s.title)}</div>${context}
        <div class="small text-muted text-truncate"><i class="fas fa-user me-1"></i>${who}</div>
        <div class="d-flex align-items-center gap-2 mt-1 min-w-0">${methodBadge(s.method)}${reason}</div>`;
}

function progressHtml(s) {
    const duration = s.durationSeconds ?? 0;
    const position = s.positionSeconds ?? 0;
    const playhead = s.playhead ?? position;
    const ahead = s.readyAheadSeconds;
    const pct = (t) => duration > 0 ? Math.max(0, Math.min(100, (t / duration) * 100)) : 0;
    const played = pct(position);
    const readyStart = pct(playhead);
    const readyEnd = ahead != null ? pct(playhead + ahead) : readyStart;
    const state = STATES[s.clientState] ?? (s.method === 'directPlay' ? { text: 'Direct Play', icon: 'fa-play' } : null);
    const right = [
        ahead != null ? `<span title="Segments this server has ready past the player">${escapeHtml(formatSpan(ahead))} ready ahead</span>` : null,
        state ? `<span><i class="fas ${state.icon} me-1"></i>${escapeHtml(state.text)}</span>` : null,
    ].filter(Boolean).join('<span class="mx-1">·</span>');
    return `
        <div class="ms-np-track" role="img" aria-label="Position ${escapeHtml(formatClock(position))} of ${escapeHtml(formatClock(duration))}">
            <div class="ms-np-track-ready" style="left:${readyStart.toFixed(2)}%;width:${Math.max(0, readyEnd - readyStart).toFixed(2)}%"></div>
            <div class="ms-np-track-played" style="width:${played.toFixed(2)}%"></div>
        </div>
        <div class="d-flex justify-content-between small text-muted mt-1 mb-3 gap-2">
            <span>${escapeHtml(formatClock(position))}${duration > 0 ? ` / ${escapeHtml(formatClock(duration))}` : ''}</span>
            <span class="text-end">${right}</span>
        </div>`;
}

function factsHtml(s) {
    const rows = [];
    const variants = s.variants ?? [];
    const active = variants.find(v => v.id === s.activeVariantId) ?? variants[0];
    if (active) {
        const ladder = variants.length > 1
            ? ` <span class="text-muted">of ${variants.map(v => v.id === active.id ? `<strong>${escapeHtml(qualityLabel(v))}</strong>` : escapeHtml(qualityLabel(v))).join(', ')}</span>`
            : '';
        const limited = s.limitedBy ? ` <span class="badge text-bg-warning ms-1" title="Admission left this stream fewer qualities than its device could play">limited by ${escapeHtml(s.limitedBy)}</span>` : '';
        rows.push(['Quality', `${escapeHtml(variantLabel(active))}${ladder}${limited}`]);
    }
    rows.push(['Source', escapeHtml(sourceLabel(s))]);
    rows.push(['Pipeline', pipelineLabel(s, active)]);
    const producers = producersHtml(s, active);
    if (producers) rows.push(['Encoded by', producers]);
    const speed = speedHtml(s, active);
    if (speed) rows.push(['Speed', speed]);
    if (s.reservation?.device) {
        rows.push(['Reserved', `${percent(s.reservation.share)} of ${escapeHtml(deviceName(s.reservation.device, false))}`
            + (s.reservation.egressBitsPerSecond ? ` · ${escapeHtml(mbps(s.reservation.egressBitsPerSecond))} upload` : '')]);
    } else if (s.reservation?.egressBitsPerSecond) {
        rows.push(['Reserved', `${escapeHtml(mbps(s.reservation.egressBitsPerSecond))} upload`]);
    }
    return rows.map(([name, value]) => `<dt>${escapeHtml(name)}</dt><dd>${value}</dd>`).join('');
}

function producersHtml(s, active) {
    const producers = s.producers ?? [];
    if (producers.length === 0) {
        if (s.method !== 'transcode' || !active?.encoder) return null;
        return `<span class="text-muted">${escapeHtml(deviceLabel(active.device))} (${escapeHtml(active.encoder)}) — no segment yet</span>`;
    }
    return `<div class="ms-np-producers">${producers.map(p => `
        <div class="ms-np-producer">
            <div class="d-flex justify-content-between gap-2 small">
                <span class="text-truncate">${escapeHtml(producerName(p.producer))} · ${escapeHtml(deviceLabel(p.device))}${p.encoder ? ` <span class="text-muted">(${escapeHtml(p.encoder)})</span>` : ''}${p.runningChunks > 0 ? ` <i class="fas fa-circle-notch fa-spin text-primary ms-1" title="${p.runningChunks} chunk${p.runningChunks === 1 ? '' : 's'} running"></i>` : ''}</span>
                <span class="flex-shrink-0">${percent(p.share)} <span class="text-muted">· ${fmtNumber(p.segments)} seg.</span></span>
            </div>
            <div class="ms-np-bar"><div style="width:${(Math.max(0, Math.min(1, p.share)) * 100).toFixed(1)}%"></div></div>
        </div>`).join('')}</div>`;
}

function speedHtml(s, active) {
    // Copies (Direct Stream) run hundreds of times realtime and are never measured: only encodes have a speed worth showing.
    if (s.method !== 'transcode') return null;
    const expected = active?.expectedSpeed != null ? ` <span class="text-muted">· expected ${active.expectedSpeed.toFixed(1)}× (${escapeHtml(active.speedBasis ?? 'default')})</span>` : '';
    if (s.measuredSpeed == null) return `<span class="text-muted">measuring…</span>${expected}`;
    const slow = s.measuredSpeed < 1.1 ? ' text-warning' : '';
    return `<span class="${slow}">${s.measuredSpeed.toFixed(1)}× realtime</span> <span class="text-muted">(${plural(s.measuredChunks, 'chunk')})</span>${expected}`;
}

function capacityHtml(view) {
    const share = view.admission?.throughputShare ?? 0.7;
    const devices = Object.entries(view.admission?.reserved?.deviceShares ?? {});
    const parts = [];
    parts.push(`<div class="small text-muted mb-2">Playback may book ${percent(share)} of each encoder's measured capacity; new players get a lower quality beyond it.</div>`);
    if (devices.length === 0) parts.push('<div class="small text-muted mb-3"><i class="fas fa-circle-check me-1 text-success"></i>No encoder is booked right now.</div>');
    for (const [device, used] of devices.sort((a, b) => b[1] - a[1])) {
        const over = used > share + 1e-6;
        parts.push(`
            <div class="mb-2">
                <div class="d-flex justify-content-between small"><span class="text-truncate">${escapeHtml(deviceName(device))}</span><span class="${over ? 'text-warning' : ''}">${percent(used)}</span></div>
                <div class="ms-np-bar ms-np-bar-capacity" title="${percent(used)} booked of a ${percent(share)} limit">
                    <div class="${over ? 'is-over' : ''}" style="width:${(Math.min(1, used) * 100).toFixed(1)}%"></div>
                    <span class="ms-np-bar-limit" style="left:${(Math.min(1, share) * 100).toFixed(1)}%"></span>
                </div>
            </div>`);
    }
    const engine = view.engine ?? {};
    parts.push(`
        <dl class="ms-np-facts ms-np-facts-compact mb-0 mt-3">
            <dt>Encode slots</dt><dd>${fmtNumber(engine.runningTranscodeJobs ?? 0)} busy of ${fmtNumber(engine.transcodeSlots ?? 0)}${engine.queuedJobs ? `, ${fmtNumber(engine.queuedJobs)} waiting` : ''}</dd>
            <dt>Copy runs</dt><dd>${fmtNumber(engine.runningCopyRuns ?? 0)} of ${fmtNumber(engine.copySlots ?? 0)}</dd>
            <dt>Segment cache</dt><dd>${escapeHtml(formatBytes(engine.cacheBytes))} of ${escapeHtml(formatBytes(engine.cacheMaxBytes))}</dd>
            <dt>Cache pinned</dt><dd>${escapeHtml(formatBytes(view.admission?.reserved?.pinnedBytes ?? 0))}</dd>
        </dl>`);
    return parts.join('');
}

function clusterHtml(cluster) {
    const local = `
        <div class="ms-np-node">
            <div class="d-flex align-items-center gap-2">
                <i class="fas fa-server text-muted"></i>
                <span class="fw-semibold flex-grow-1 text-truncate">This server</span>
                <span class="badge ${cluster.localEncodingEnabled ? 'text-bg-success' : 'text-bg-secondary'}">${cluster.localEncodingEnabled ? 'Encodes' : 'Local encoding off'}</span>
            </div>
            <div class="small text-muted mt-1">${fmtNumber(cluster.localRunning)} of ${fmtNumber(cluster.localCapacity)} chunks running · ${fmtNumber(cluster.placedLocal)} placed here, ${fmtNumber(cluster.placedRemote)} on nodes</div>
        </div>`;
    const nodes = (cluster.nodes ?? []).map(node => {
        const state = NODE_STATES[node.state] ?? { text: node.state, cls: 'text-bg-secondary' };
        const devices = (node.devices ?? []).map(d => `<span class="device-chip-mini">${escapeHtml(deviceLabel(d.device))} ${fmtNumber(d.running)}/${fmtNumber(d.capacity)}</span>`).join(' ');
        const route = node.sourceRoute === 'shared' ? 'shared storage' : 'reads over HTTP';
        const overhead = node.overheadSeconds != null ? ` · ${node.overheadSeconds.toFixed(2)} s per chunk` : '';
        return `
            <div class="ms-np-node">
                <div class="d-flex align-items-center gap-2">
                    <i class="fas fa-microchip text-muted"></i>
                    <span class="fw-semibold flex-grow-1 text-truncate">${escapeHtml(node.name)}</span>
                    <span class="badge ${state.cls}">${escapeHtml(state.text)}</span>
                </div>
                <div class="small text-muted mt-1">${fmtNumber(node.running)} of ${fmtNumber(node.capacity)} chunks · ${escapeHtml(route)}${escapeHtml(overhead)}${node.sourceBytes ? ` · ${escapeHtml(formatBytes(node.sourceBytes))} read` : ''}</div>
                ${devices ? `<div class="d-flex flex-wrap gap-1 mt-1">${devices}</div>` : ''}
            </div>`;
    }).join('');
    const tokens = cluster.mediaSourceTokens ? `<div class="small text-muted mt-2">${plural(cluster.mediaSourceTokens, 'source token')} live</div>` : '';
    return local + nodes + (nodes ? '' : '<div class="small text-muted mt-2">No cluster node accepts playback chunks. Turn on <em>Accept playback chunks</em> in a node\'s settings to share the work.</div>') + tokens;
}


// ---------------------------------------------------------------------------
// Labels
// ---------------------------------------------------------------------------

function plural(n, one) { return `${fmtNumber(n)} ${n === 1 ? one : `${one}s`}`; }

function percent(share) {
    if (share == null || !Number.isFinite(Number(share))) return '—';
    return `${Math.round(Number(share) * 100)} %`;
}

function mbps(bits) {
    if (!bits) return '0 Mb/s';
    return `${(bits / 1e6).toFixed(bits >= 1e7 ? 0 : 1)} Mb/s`;
}

function sentence(text) {
    const value = String(text ?? '');
    return value ? value[0].toUpperCase() + value.slice(1) : '';
}

function qualityLabel(v) {
    if (v.id === 'orig') return 'Original';
    return v.height ? `${v.height}p` : v.id;
}

function variantLabel(v) {
    const parts = [v.id === 'orig' ? `Original ${v.height ? `${v.height}p` : ''}`.trim() : `${v.height}p`];
    if (v.codec) parts.push(v.codec.toUpperCase());
    if (v.bitrate) parts.push(mbps(v.bitrate));
    if (v.frameRate) parts.push(`${Math.round(v.frameRate * 100) / 100} fps`);
    return parts.join(' · ');
}

function sourceLabel(s) {
    // "2160-hevc-hdr" → "2160p HEVC HDR (PQ)"
    const [height, codec] = String(s.sourceClass ?? '').split('-');
    const range = s.videoRange && s.videoRange !== 'SDR' ? `HDR (${s.videoRange})` : 'SDR';
    return [height ? `${height}p` : null, codec ? codec.toUpperCase() : null, range].filter(Boolean).join(' ');
}

function pipelineLabel(s, active) {
    const pipeline = s.pipeline ?? active?.pipeline;
    const mapper = s.toneMapper ? ` <span class="text-muted">(${escapeHtml(s.toneMapper)})</span>` : '';
    switch (true) {
        case pipeline === 'direct': return 'The original file, as it is';
        case pipeline === 'copy':   return 'Video copied (remuxed into HLS)' + (s.method === 'directStream' ? ', audio converted where needed' : '');
        case pipeline === 'plain':  return 'Encoded';
        case pipeline === 'burnin': return 'Encoded, subtitles burned in';
        case !!pipeline && pipeline.startsWith('tonemap-'):
            return `Encoded, tone-mapped to SDR${mapper}${pipeline.endsWith('+burnin') ? ', subtitles burned in' : ''}`;
        default: return escapeHtml(pipeline ?? '—');
    }
}

/** "This server · VideoToolbox" / "node-a · CPU" from an admission device key (`{nodeId}/{device}` or `{device}`). */
function deviceName(key, capital = true) {
    const slash = String(key).lastIndexOf('/');
    if (slash < 0) return `${capital ? 'This' : 'this'} server · ${deviceLabel(key)}`;
    const nodeId = key.slice(0, slash);
    const node = data?.cluster?.nodes?.find(n => n.nodeId === nodeId);
    return `${node?.name ?? 'Node'} · ${deviceLabel(key.slice(slash + 1))}`;
}


// ---------------------------------------------------------------------------
// Actions
// ---------------------------------------------------------------------------

async function onListClick(e) {
    const button = e.target.closest('[data-action="end"]');
    if (!button) return;
    const id = button.closest('[data-session-id]')?.dataset.sessionId;
    const session = data?.items?.find(s => s.sessionId === id);
    if (!session) return;
    const who = [session.profileName, session.deviceName].filter(Boolean).map(escapeHtml).join(' on ');
    const ok = await showConfirmModal('End playback',
        `<p>Stop <strong>${escapeHtml(session.title)}</strong>${who ? ` for ${who}` : ''}?</p>
         <p class="small mb-0">The player shows that the playback was ended. Watch progress up to now is kept, and they can start
         again at any time.</p>`,
        'End playback');
    if (!ok) return;
    button.disabled = true;
    try {
        await mediaServerApi.endSession(id);
        toast(`Ended ${session.title}`, 'success');
    } catch (err) {
        if (err.status !== 404) toast(`Could not end the playback: ${err.message}`, 'danger');
    } finally {
        button.disabled = false;
        poller?.now();
    }
}

const onPlaybackEvent = () => poller?.now();
const onStateEvent    = () => poller?.now();


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-now-playing', {
    mount: () => {
        mounted = true;
        generation++;
        data = null;
        $('mediaServerNowPlayingRefreshBtn')?.addEventListener('click', () => poller?.now());
        $('mediaServerNowPlayingSecurityLink')?.addEventListener('click', openSecuritySettings);
        $('mediaServerNowPlayingList')?.addEventListener('click', onListClick);
        window.addEventListener('snacks:media-server-playback', onPlaybackEvent);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        // Fast while something plays, slow otherwise (the SignalR event announces a new session), never while hidden.
        poller = visiblePoller(load, () => (data?.items?.length ?? 0) + (data?.music?.length ?? 0) > 0 ? LIVE_POLL_MS : IDLE_POLL_MS);
        loadAuthNote();
        poller.now();
    },
    unmount: () => {
        mounted = false;
        generation++;
        poller?.stop();
        poller = null;
        window.removeEventListener('snacks:media-server-playback', onPlaybackEvent);
        window.removeEventListener('snacks:media-server-state', onStateEvent);
    },
});
