/**
 * Encode Dashboard.
 *
 * Reads the EncodeHistory ledger via /api/dashboard/* and renders the
 * hero-stats strip, the savings-over-time area chart, per-device workload
 * stripe, recent-encodes / top-savings tables, codec mix donut, and per-node
 * throughput bars. All charts are hand-rolled SVG so they pick up the dark
 * theme variables directly — no chart library to fight on color matching.
 *
 * SignalR's `EncodeHistoryAdded` event refreshes the dashboard in place
 * whenever a new row is appended, so the page stays live without polling.
 */

import { escapeHtml }   from '../utils/dom.js';
import { registerPage } from '../core/navigation.js';
import { vendorOf }     from '../cluster/hardware-cards.js';

// ---------------------------------------------------------------------------
// Color palette (matches site.css CSS variables)
// ---------------------------------------------------------------------------

/** Per-device colors used everywhere — chips, donut segments, stripes. */
const DEVICE_COLORS = Object.freeze({
    nvidia:  '#76b900',
    intel:   '#0071c5',
    amd:     '#ed1c24',
    apple:   '#cbd5e1',
    rockchip: '#f97316',
    cpu:     '#8b5cf6',
    unknown: '#6b7280',
});

/** Output codec colors for the donut. */
const CODEC_COLORS = Object.freeze({
    h265:    '#8b5cf6',
    hevc:    '#8b5cf6',
    h264:    '#0ea5e9',
    avc:     '#0ea5e9',
    av1:     '#10b981',
    unknown: '#6b7280',
});

const cssVar = (name, fallback) =>
    getComputedStyle(document.documentElement).getPropertyValue(name).trim() || fallback;


// ---------------------------------------------------------------------------
// Formatters
// ---------------------------------------------------------------------------

/** Compact bytes formatter (e.g. "3.2 GB"). Empty when value <= 0. */
function fmtBytes(bytes) {
    if (!bytes || bytes <= 0) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
    let i = 0;
    let v = bytes;
    while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
    return `${v < 10 ? v.toFixed(2) : v < 100 ? v.toFixed(1) : Math.round(v)} ${units[i]}`;
}

/** Compact duration formatter for encode-seconds totals (e.g. "12h 34m"). */
function fmtEncodeTime(seconds) {
    if (!seconds || seconds <= 0) return '0m';
    if (seconds < 60) return seconds < 1 ? '<1s' : `${Math.floor(seconds)}s`;
    const totalMinutes = Math.floor(seconds / 60);
    const h = Math.floor(totalMinutes / 60);
    const m = totalMinutes % 60;
    if (h === 0) return `${m}m`;
    if (h < 100) return `${h}h ${m}m`;
    return `${h.toLocaleString()}h`;
}

function fileCount(count) {
    return `${count.toLocaleString()} ${count === 1 ? 'file' : 'files'}`;
}

/** Realtime multiplier for an encode (content-seconds / encode-seconds), e.g. "2.4×". */
function fmtRealtime(content, encode) {
    if (!content || !encode || encode <= 0) return '—';
    const x = content / encode;
    return `${x < 10 ? x.toFixed(1) : Math.round(x)}×`;
}

/** Relative time (e.g. "2 minutes ago"). */
function fmtRelative(ts) {
    const t = new Date(ts);
    const seconds = Math.floor((Date.now() - t.getTime()) / 1000);
    if (seconds < 60)        return `${seconds}s ago`;
    if (seconds < 3600)      return `${Math.floor(seconds / 60)}m ago`;
    if (seconds < 86400)     return `${Math.floor(seconds / 3600)}h ago`;
    if (seconds < 86400 * 7) return `${Math.floor(seconds / 86400)}d ago`;
    return t.toLocaleDateString();
}

/** Percent saved given (original, encoded). */
function fmtRatio(original, encoded) {
    if (!original || original <= 0) return '—';
    const saved = original - (encoded || 0);
    return `${Math.max(0, Math.round((saved / original) * 100))}%`;
}


// ---------------------------------------------------------------------------
// SVG primitives
// ---------------------------------------------------------------------------

const NS = 'http://www.w3.org/2000/svg';
const el = (name, attrs = {}, children = []) => {
    const node = document.createElementNS(NS, name);
    for (const [k, v] of Object.entries(attrs)) {
        if (v == null) continue;
        node.setAttribute(k, v);
    }
    for (const child of children) node.appendChild(child);
    return node;
};


// ---------------------------------------------------------------------------
// Sparkline (hero cards)
// ---------------------------------------------------------------------------

/**
 * Renders a tiny area sparkline into the given SVG element.
 * viewBox is fixed at 120×32 so the host can size it freely with CSS.
 */
function renderSpark(svg, values, color) {
    while (svg.firstChild) svg.removeChild(svg.firstChild);
    if (!values || values.length === 0) return;

    const W = 120, H = 32;
    const max = Math.max(...values) || 1;
    const step = values.length > 1 ? W / (values.length - 1) : 0;

    const points = values.map((v, i) => {
        const x = i * step;
        const y = H - (v / max) * (H - 4) - 2;
        return [x, y];
    });

    // Filled gradient area
    const gid = `${svg.id}-fill`;
    const defs = el('defs');
    const grad = el('linearGradient', { id: gid, x1: 0, x2: 0, y1: 0, y2: 1 });
    grad.appendChild(el('stop', { offset: '0%',   'stop-color': color, 'stop-opacity': '0.55' }));
    grad.appendChild(el('stop', { offset: '100%', 'stop-color': color, 'stop-opacity': '0' }));
    defs.appendChild(grad);
    svg.appendChild(defs);

    const areaPath = `M0,${H} ${points.map(([x, y]) => `L${x},${y}`).join(' ')} L${W},${H} Z`;
    svg.appendChild(el('path', { d: areaPath, fill: `url(#${gid})` }));

    const linePath = `M${points.map(([x, y]) => `${x},${y}`).join(' L')}`;
    svg.appendChild(el('path', {
        d: linePath, fill: 'none', stroke: color, 'stroke-width': 1.85,
        'vector-effect': 'non-scaling-stroke', 'stroke-linejoin': 'round',
    }));

    // Reveal the trend once per filter change. Live refreshes keep their
    // place instead of replaying the animation for every completed job.
    const period = currentKind + '-' + currentRange;
    if (svg.dataset.period !== period && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
        svg.animate([{clipPath: 'inset(0 100% 0 0)'}, {clipPath: 'inset(0)'}],
            {duration: 460, easing: 'cubic-bezier(.22,1,.36,1)'});
    }
    svg.dataset.period = period;
}


// ---------------------------------------------------------------------------
// Savings-over-time area chart
// ---------------------------------------------------------------------------

// Render in CSS pixels so chart labels keep their size when the panel narrows.
let savingsObserver;
let savingsDays = [];
function renderSavingsChart(svg, daily) {
    while (svg.firstChild) svg.removeChild(svg.firstChild);
    if (!daily || daily.length === 0) return;

    const W = svg.clientWidth, H = svg.clientHeight;
    if (!W || !H) return;
    svg.setAttribute('viewBox', `0 0 ${W} ${H}`);
    const padL = 65, padR = 24, padT = 16, padB = 32;
    const innerW = W - padL - padR;
    const innerH = H - padT - padB;

    const values = daily.map(d => d.bytesSaved || 0);
    const max = Math.max(1, ...values);

    // Round max up to a clean tick boundary so the y-axis labels look chosen, not arbitrary.
    const niceMax = (() => {
        const exp = Math.pow(10, Math.floor(Math.log10(max)));
        const m = max / exp;
        const rounded = m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10;
        return rounded * exp;
    })();

    const xFor = i => padL + (daily.length > 1 ? (i / (daily.length - 1)) * innerW : 0);
    const yFor = v => padT + innerH - (v / niceMax) * innerH;

    // Gridlines + Y labels
    const empty = !daily.some(d => d.encodes || d.bytesSaved);
    const ticks = empty ? 2 : 4;
    for (let t = 0; t <= ticks; t++) {
        const y = padT + (t / ticks) * innerH;
        const value = niceMax * (1 - t / ticks);
        svg.appendChild(el('line', {
            x1: padL, x2: W - padR, y1: y, y2: y,
            stroke: cssVar('--border-color', '#2a2a2e'), 'stroke-width': 1,
            'stroke-dasharray': t === ticks ? '' : '2,3',
        }));
        if (empty && t < ticks) continue;
        svg.appendChild(el('text', {
            x: padL - 8, y: y + 4,
            'text-anchor': 'end',
            fill: cssVar('--text-muted', '#5c5c66'),
            'font-size': 12, 'font-family': 'system-ui',
        })).textContent = fmtBytes(value);
    }

    if (empty) {
        svg.appendChild(el('text', {
            x: W / 2, y: H / 2, 'text-anchor': 'middle', fill: 'currentColor', 'font-size': 14,
        })).textContent = 'No encodes in this period';
    }

    const labels = Math.min(daily.length, innerW < 300 ? 3 : 5);
    const xLabelIndices = Array.from({length: labels}, (_, i) =>
        Math.round(i * (daily.length - 1) / Math.max(1, labels - 1)));
    for (const i of xLabelIndices) {
        const date = new Date(daily[i].day);
        const label = date.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
        svg.appendChild(el('text', {
            x: xFor(i), y: H - padB + 18,
            'text-anchor': 'middle',
            fill: cssVar('--text-muted', '#5c5c66'),
            'font-size': 12, 'font-family': 'system-ui',
        })).textContent = label;
    }

    // Gradient under the area
    const primary = cssVar('--primary', '#8b5cf6');
    const gid = 'savings-gradient';
    const defs = el('defs');
    const grad = el('linearGradient', { id: gid, x1: 0, x2: 0, y1: 0, y2: 1 });
    grad.appendChild(el('stop', { offset: '0%',   'stop-color': primary, 'stop-opacity': '0.4' }));
    grad.appendChild(el('stop', { offset: '100%', 'stop-color': primary, 'stop-opacity': '0' }));
    defs.appendChild(grad);
    svg.appendChild(defs);

    // Draw the recorded daily totals, retaining peaks even over long ranges.
    if (daily.length === 1) {
        const y = yFor(values[0]);
        svg.appendChild(el('rect', { x: padL, y: y, width: innerW, height: padT + innerH - y, fill: `url(#${gid})` }));
        svg.appendChild(el('line', { x1: padL, x2: W - padR, y1: y, y2: y, stroke: primary, 'stroke-width': 2 }));
    } else {
        const linePts = daily.map((d, i) => [xFor(i), yFor(d.bytesSaved || 0)]);
        const linePath = `M${linePts.map(([x, y]) => `${x},${y}`).join(' L')}`;
        const areaPath = `${linePath} L${xFor(daily.length - 1)},${padT + innerH} L${padL},${padT + innerH} Z`;

        svg.appendChild(el('path', { d: areaPath, fill: `url(#${gid})` }));
        svg.appendChild(el('path', { d: linePath, fill: 'none', stroke: primary, 'stroke-width': 2, 'stroke-linejoin': 'round' }));

        // Highlight the most recent day
        const last = linePts[linePts.length - 1];
        svg.appendChild(el('circle', { cx: last[0], cy: last[1], r: 4, fill: primary }));
        svg.appendChild(el('circle', { cx: last[0], cy: last[1], r: 7, fill: primary, 'fill-opacity': '0.25' }));
    }

    const tooltip = ensureTooltip();
    tooltip.style.display = 'none';
    if (empty) return;

    // Keep the selected point legible under a pointer or finger.
    const marker = el('g', { class: 'savings-marker', 'pointer-events': 'none', visibility: 'hidden' });
    const guide = el('line', { y1: padT, y2: padT + innerH, stroke: primary, 'stroke-opacity': .6, 'stroke-dasharray': '3 3' });
    const point = el('circle', { r: 4, fill: primary, stroke: '#f4efff', 'stroke-width': 1.5 });
    marker.append(guide, point);
    svg.appendChild(marker);

    // Hover layer — invisible rectangles over each day publish a tooltip.
    daily.forEach((d, i) => {
        const w = innerW / Math.max(1, daily.length - 1);
        const x = xFor(i) - w / 2;
        const hit = el('rect', {
            x, y: padT, width: w, height: innerH, fill: 'transparent',
        });
        hit.addEventListener('pointerenter', () => {
            marker.setAttribute('transform', `translate(${xFor(i)},0)`);
            point.setAttribute('cy', yFor(values[i]));
            marker.setAttribute('visibility', 'visible');
            const date = new Date(d.day).toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' });
            tooltip.innerHTML = `<strong>${date}</strong><br>` +
                `Saved: <span style="color: ${primary}">${fmtBytes(d.bytesSaved)}</span><br>` +
                `Files: ${d.encodes}<br>` +
                `Encode time: ${fmtEncodeTime(d.encodeSeconds)}`;
            tooltip.style.display = 'block';
            const rect = svg.getBoundingClientRect();
            const px = rect.left + xFor(i);
            const roomRight = px + tooltip.offsetWidth + 22 <= window.innerWidth;
            const left = roomRight ? px + 12 : px - tooltip.offsetWidth - 12;
            const top = rect.top + yFor(values[i]) - tooltip.offsetHeight / 2;
            const ceiling = document.querySelector('.app-bar')?.offsetHeight ?? 0;
            const floor = window.innerHeight - tooltip.offsetHeight - 10;
            tooltip.style.left = `${Math.max(10, left) + window.scrollX}px`;
            tooltip.style.top = `${Math.max(ceiling, Math.min(top, floor)) + window.scrollY}px`;
        });
        hit.addEventListener('pointerleave', e => {
            if (e.pointerType !== 'touch') {
                marker.setAttribute('visibility', 'hidden');
                tooltip.style.display = 'none';
            }
        });
        svg.appendChild(hit);
    });
}

/** Lazily creates the shared tooltip element. */
function ensureTooltip() {
    let tip = document.getElementById('dashTooltip');
    if (!tip) {
        tip = document.createElement('div');
        tip.id = 'dashTooltip';
        tip.className = 'dash-tooltip';
        document.body.appendChild(tip);
    }
    return tip;
}


// ---------------------------------------------------------------------------
// Device workload (per-device bars)
// ---------------------------------------------------------------------------

function renderDeviceUtil(container, devices) {
    container.innerHTML = '';
    if (!devices || devices.length === 0) {
        container.innerHTML = '<div class="text-muted small text-center py-4"><em>No encodes yet in this window.</em></div>';
        return;
    }

    const totalSeconds = devices.reduce((s, d) => s + (d.encodeSeconds || 0), 0) || 1;

    for (const d of devices) {
        const color = DEVICE_COLORS[vendorOf(d.deviceId)] || DEVICE_COLORS.unknown;
        const pct = ((d.encodeSeconds || 0) / totalSeconds) * 100;

        const row = document.createElement('div');
        row.className = 'device-row';
        row.innerHTML = `
            <div class="device-row-head">
                <span class="device-name"><span class="dot" style="background: ${color}"></span>${escapeHtml(d.deviceId.toUpperCase())}</span>
                <span class="device-share" title="Share of total encode time">${Math.round(pct)}%</span>
            </div>
            <div class="device-bar">
                <div class="device-bar-fill" style="width: ${pct.toFixed(1)}%; background: linear-gradient(90deg, ${color}, ${color}aa)"></div>
            </div>
            <div class="device-stats">
                ${fileCount(d.encodes)} &middot;
                ${fmtEncodeTime(d.encodeSeconds)} &middot;
                ${fmtBytes(d.bytesSaved)} saved &middot;
                ${fmtRealtime(d.contentSeconds, d.encodeSeconds)} realtime
            </div>`;
        container.appendChild(row);
    }
}


// ---------------------------------------------------------------------------
// Codec donut
// ---------------------------------------------------------------------------

function renderCodecDonut(svg, legend, codecs) {
    while (svg.firstChild) svg.removeChild(svg.firstChild);
    legend.innerHTML = '';
    if (!codecs || codecs.length === 0) {
        legend.innerHTML = '<div class="text-muted small"><em>No encodes yet.</em></div>';
        return;
    }

    const total = codecs.reduce((s, c) => s + (c.encodes || 0), 0);
    if (total === 0) return;

    const cx = 100, cy = 100, r = 80, innerR = 56;
    let angle = -Math.PI / 2;

    for (const c of codecs) {
        const sliceFrac = c.encodes / total;
        if (sliceFrac <= 0) continue;
        const next = angle + sliceFrac * Math.PI * 2;
        const color = CODEC_COLORS[c.codec.toLowerCase()] || CODEC_COLORS.unknown;

        // A full SVG arc starts and ends at the same point, which draws
        // nothing. Use a stroked circle for the single-codec case.
        if (sliceFrac === 1) {
            svg.appendChild(el('circle', {
                cx, cy, r: (r + innerR) / 2, fill: 'none',
                stroke: color, 'stroke-width': r - innerR, 'stroke-opacity': .92,
            }));
            break;
        }

        const x0 = cx + Math.cos(angle) * r;
        const y0 = cy + Math.sin(angle) * r;
        const x1 = cx + Math.cos(next)  * r;
        const y1 = cy + Math.sin(next)  * r;
        const ix1 = cx + Math.cos(next)  * innerR;
        const iy1 = cy + Math.sin(next)  * innerR;
        const ix0 = cx + Math.cos(angle) * innerR;
        const iy0 = cy + Math.sin(angle) * innerR;
        const large = sliceFrac > 0.5 ? 1 : 0;

        const d = `
            M ${x0} ${y0}
            A ${r} ${r} 0 ${large} 1 ${x1} ${y1}
            L ${ix1} ${iy1}
            A ${innerR} ${innerR} 0 ${large} 0 ${ix0} ${iy0}
            Z`;
        svg.appendChild(el('path', { d, fill: color, 'fill-opacity': '0.92' }));
        angle = next;
    }

    // Center label
    svg.appendChild(el('text', {
        x: cx, y: cy - 4,
        'text-anchor': 'middle',
        fill: cssVar('--text-primary', '#e4e4e7'),
        'font-size': Math.min(24, 150 / total.toLocaleString().length), 'font-weight': 600, 'font-family': 'system-ui',
    })).textContent = total.toLocaleString();
    svg.appendChild(el('text', {
        x: cx, y: cy + 16,
        'text-anchor': 'middle',
        fill: cssVar('--text-muted', '#5c5c66'),
        'font-size': 15, 'font-family': 'system-ui',
    })).textContent = total === 1 ? 'encode' : 'encodes';

    // Legend
    for (const c of codecs) {
        const color = CODEC_COLORS[c.codec.toLowerCase()] || CODEC_COLORS.unknown;
        const pct = (c.encodes / total) * 100;
        const item = document.createElement('div');
        item.className = 'codec-legend-item';
        item.innerHTML = `
            <span class="dot" style="background: ${color}"></span>
            <strong>${escapeHtml(c.codec.toUpperCase())}</strong>
            <span class="codec-legend-pct">${pct.toFixed(0)}%</span>
            <span class="codec-legend-sub">${fileCount(c.encodes)} &middot; ${fmtBytes(c.bytesSaved)}</span>`;
        legend.appendChild(item);
    }
}


// ---------------------------------------------------------------------------
// Per-node throughput
// ---------------------------------------------------------------------------

function renderNodeThroughput(container, nodes) {
    container.innerHTML = '';
    if (!nodes || nodes.length === 0) {
        container.innerHTML = '<div class="text-muted small text-center py-4"><em>No encodes yet in this window.</em></div>';
        return;
    }
    const max = Math.max(...nodes.map(n => n.encodes || 0));

    for (const n of nodes) {
        const pct = max > 0 ? (n.encodes / max) * 100 : 0;
        const row = document.createElement('div');
        row.className = 'node-row';
        row.innerHTML = `
            <div class="node-row-head">
                <span class="node-name">${escapeHtml(n.hostname || n.nodeId || 'unknown')}</span>
                <span class="node-stats">${fileCount(n.encodes)} &middot; ${fmtBytes(n.bytesSaved)} &middot; ${fmtEncodeTime(n.encodeSeconds)}</span>
            </div>
            <div class="node-bar">
                <div class="node-bar-fill" style="width: ${pct.toFixed(1)}%"></div>
            </div>`;
        container.appendChild(row);
    }
}


// ---------------------------------------------------------------------------
// Tables (recent + top savings)
// ---------------------------------------------------------------------------

function renderRecentTable(rows) {
    const tbody = document.querySelector('#recentTable tbody');
    if (!tbody) return;
    if (!rows || rows.length === 0) {
        tbody.innerHTML = '<tr><td colspan="6" class="text-center text-muted py-4"><em>No encodes recorded yet.</em></td></tr>';
        return;
    }
    tbody.innerHTML = rows.map(r => {
        const color = DEVICE_COLORS[vendorOf(r.deviceId)] || DEVICE_COLORS.unknown;
        const codecBefore = (r.originalCodec || '?').toUpperCase();
        const codecAfter  = (r.encodedCodec  || '?').toUpperCase();
        const savedColor  = r.bytesSaved > 0 ? 'var(--success)' : 'var(--text-muted)';
        return `
            <tr>
                <td class="dash-file">
                    <div class="dash-file-inner">
                        <span class="dash-fileicon"><i class="fas ${(r.kind === 'Music' || r.kind === 1) ? 'fa-music' : 'fa-film'}"></i></span>
                        <div class="dash-filename" title="${escapeHtml(r.fileName)}">${escapeHtml(r.fileName)}</div>
                    </div>
                </td>
                <td class="dash-codec">
                    <span class="codec-pill">${escapeHtml(codecBefore)}</span>
                    <i class="fas fa-arrow-right text-muted dash-arrow"></i>
                    <span class="codec-pill codec-pill-after">${escapeHtml(codecAfter)}</span>
                </td>
                <td class="dash-size">
                    <div>${fmtBytes(r.originalSizeBytes)}</div>
                    <div class="text-muted small">→ ${fmtBytes(r.encodedSizeBytes || r.originalSizeBytes)}</div>
                </td>
                <td class="dash-saved" style="color: ${savedColor}">
                    <strong>${fmtBytes(r.bytesSaved)}</strong>
                    <div class="text-muted small">${fmtRatio(r.originalSizeBytes, r.encodedSizeBytes)}</div>
                </td>
                <td>
                    <span class="device-chip" style="--c: ${color}">${escapeHtml((r.deviceId || 'unknown').toUpperCase())}</span>
                </td>
                <td class="dash-when">${fmtRelative(r.completedAt)}</td>
            </tr>`;
    }).join('');
}

function renderTopSavingsTable(rows) {
    const tbody = document.querySelector('#topSavingsTable tbody');
    if (!tbody) return;
    if (!rows || rows.length === 0) {
        tbody.innerHTML = '<tr><td colspan="3" class="text-center text-muted py-4"><em>No encodes recorded yet.</em></td></tr>';
        return;
    }
    tbody.innerHTML = rows.map(r => `
        <tr>
            <td class="dash-file">
                <div class="dash-file-inner">
                    <span class="dash-fileicon"><i class="fas fa-film"></i></span>
                    <div class="dash-filename" title="${escapeHtml(r.fileName)}">${escapeHtml(r.fileName)}</div>
                </div>
            </td>
            <td class="dash-saved" style="color: var(--success)">
                <strong>${fmtBytes(r.bytesSaved)}</strong>
                <div class="text-muted small">${fmtBytes(r.originalSizeBytes)} → ${fmtBytes(r.encodedSizeBytes)}</div>
            </td>
            <td>
                <span class="ratio-pill">${fmtRatio(r.originalSizeBytes, r.encodedSizeBytes)}</span>
            </td>
        </tr>`).join('');
}


// ---------------------------------------------------------------------------
// Hero strip
// ---------------------------------------------------------------------------

function renderHero(summary, daily) {
    document.getElementById('heroBytesSaved').textContent = fmtBytes(summary.totalBytesSaved);
    const original = summary.totalOriginalBytes || 1;
    const ratio = Math.max(0, Math.round((summary.totalBytesSaved / original) * 100));
    document.getElementById('heroBytesSavedSub').textContent =
        `from ${fmtBytes(summary.totalOriginalBytes)} processed`;

    const files = document.getElementById('heroFiles');
    files.textContent = summary.totalEncodes.toLocaleString();
    files.style.setProperty('--digits', files.textContent.length);
    const skipped = summary.noSavingsEncodes || 0;
    const videoCount = summary.videoEncodes || 0;
    const musicCount = summary.musicEncodes || 0;
    let filesSub;
    if (currentKind === 'all' && videoCount > 0 && musicCount > 0) {
        filesSub = `${videoCount.toLocaleString()} video · ${musicCount.toLocaleString()} music`;
    } else {
        filesSub = skipped > 0
            ? `${skipped} with no savings · ${summary.fourKEncodes} in 4K`
            : `${summary.fourKEncodes} in 4K`;
    }
    document.getElementById('heroFilesSub').textContent = filesSub;

    const time = document.getElementById('heroHours');
    time.textContent = fmtEncodeTime(summary.totalEncodeSeconds);
    time.style.setProperty('--digits', time.textContent.length);
    document.getElementById('heroHoursSub').textContent =
        `${fmtRealtime(summary.totalContentSeconds, summary.totalEncodeSeconds)} realtime average`;

    document.getElementById('heroRatio').textContent = `${ratio}%`;
    document.getElementById('heroRatioSub').textContent =
        summary.totalEncodes > 0 ? `over ${fileCount(summary.totalEncodes)}` : ' ';

    // Sparklines from the daily data — subtle reinforcement of the hero number.
    renderSpark(document.getElementById('sparkBytesSaved'), daily.map(d => d.bytesSaved), cssVar('--primary', '#8b5cf6'));
    renderSpark(document.getElementById('sparkFiles'),      daily.map(d => d.encodes),    '#38bdf8');
    renderSpark(document.getElementById('sparkHours'),      daily.map(d => d.encodeSeconds / 3600), cssVar('--warning', '#f59e0b'));

    const ratioByDay = daily.map(d => d.originalBytes > 0 ? (d.bytesSaved / d.originalBytes) * 100 : 0);
    renderSpark(document.getElementById('sparkRatio'), ratioByDay, cssVar('--success', '#10b981'));
}


// ---------------------------------------------------------------------------
// Top-level loader
// ---------------------------------------------------------------------------

async function fetchJson(url) {
    const r = await fetch(url, { headers: { Accept: 'application/json' } });
    if (!r.ok) throw new Error(`${url}: ${r.status}`);
    return r.json();
}

let currentRange = 30;
let refreshTimer = null;

/**
 * Selected media-type filter — drives the &kind=… query parameter on every
 * dashboard endpoint. Persisted to localStorage so the user's choice survives
 * page swaps. <c>'all'</c> means "no filter"; the API treats anything other
 * than "video" or "music" as no filter.
 */
let currentKind = (() => {
    try { return localStorage.getItem('dashboardKind') || 'all'; }
    catch { return 'all'; }
})();

/** Returns the &kind=… suffix to append to dashboard API URLs (empty for "all"). */
function kindQS() {
    return currentKind === 'all' ? '' : `&kind=${encodeURIComponent(currentKind)}`;
}

async function refresh() {
    const days = currentRange;
    const chart = document.getElementById('savingsChart');
    if (!chart) return;
    document.getElementById('dashboardPeriod').textContent = `${days}-day trends`;
    document.getElementById('savingsChartCaption').textContent = `last ${days} days`;
    try {
        const [summary, daily, devices, codecs, nodes, recent, top] = await Promise.all([
            fetchJson(`/api/dashboard/summary?_=1${kindQS()}`),
            fetchJson(`/api/dashboard/savings-over-time?days=${days}${kindQS()}`),
            fetchJson(`/api/dashboard/device-utilization?days=${days}${kindQS()}`),
            fetchJson(`/api/dashboard/codec-mix?days=${days}${kindQS()}`),
            fetchJson(`/api/dashboard/node-throughput?days=${days}${kindQS()}`),
            fetchJson(`/api/dashboard/recent?limit=25${kindQS()}`),
            fetchJson(`/api/dashboard/top-savings?limit=10&days=${days}${kindQS()}`),
        ]);

        if (!chart.isConnected) return;
        chart.closest('.dashboard-page').classList.toggle('no-activity', !daily.some(d => d.encodes || d.bytesSaved));
        renderHero(summary, daily);
        savingsDays = daily;
        renderSavingsChart(chart, daily);
        renderDeviceUtil(document.getElementById('deviceUtilContainer'), devices);
        renderCodecDonut(document.getElementById('codecDonut'), document.getElementById('codecLegend'), codecs);
        renderNodeThroughput(document.getElementById('nodeThroughputContainer'), nodes);
        renderRecentTable(recent);
        renderTopSavingsTable(top);
        document.getElementById('recentCount').textContent =
            fileCount(recent.length);
    } catch (err) {
        console.error('Dashboard refresh failed', err);
    }
}


// ---------------------------------------------------------------------------
// Page lifecycle — mount/unmount driven by the SPA navigation shell
// ---------------------------------------------------------------------------

/**
 * Listener for the cross-cutting "history changed" window event dispatched
 * by main.js when SignalR reports an EncodeHistory add or clear. We refresh
 * with a short debounce so a burst of completed encodes coalesces into one
 * repaint.
 */
function onHistoryChanged() {
    if (refreshTimer) clearTimeout(refreshTimer);
    refreshTimer = setTimeout(refresh, 600);
}

/**
 * Click handler for the range pills (7d/30d/90d/1y). Lives at the dashboard
 * root via event delegation so we don't have to bind/unbind one listener per
 * pill on every mount.
 */
function onRangeClick(e) {
    const btn = e.target.closest('.range-btn');
    if (!btn) return;
    document.querySelectorAll('.range-btn').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    currentRange = parseInt(btn.dataset.range, 10) || 30;
    refresh();
}

/**
 * Click handler for the kind pills (All/Video/Music). Persists selection so
 * the choice survives across page swaps and reloads.
 */
function onKindClick(e) {
    const btn = e.target.closest('.kind-btn');
    if (!btn) return;
    const next = btn.dataset.kind || 'all';
    if (next === currentKind) return;
    document.querySelectorAll('.kind-btn').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    currentKind = next;
    try { localStorage.setItem('dashboardKind', next); } catch {}
    refresh();
}

/** Sets the active class on the kind pill that matches the persisted selection. */
function syncKindButtons() {
    document.querySelectorAll('.kind-btn').forEach(b => {
        b.classList.toggle('active', b.dataset.kind === currentKind);
    });
}

function dismissTooltip(event) {
    if (event.target.closest?.('#savingsChart')) return;
    const tip = document.getElementById('dashTooltip');
    if (tip) tip.style.display = 'none';
    document.querySelector('#savingsChart .savings-marker')?.setAttribute('visibility', 'hidden');
}

registerPage('dashboard', {
    mount: () => {
        // The dashboard root receives the delegated range-click listener.
        // It's part of the page-content swap, so this listener disappears
        // automatically on unmount when the DOM is replaced.
        const root = document.querySelector('.dashboard-page');
        root?.addEventListener('click', onRangeClick);
        root?.addEventListener('click', onKindClick);

        const chart = root.querySelector('#savingsChart');
        savingsObserver = new ResizeObserver(() => renderSavingsChart(chart, savingsDays));
        savingsObserver.observe(chart);
        document.addEventListener('pointerdown', dismissTooltip);
        syncKindButtons();
        root.querySelectorAll('.range-btn').forEach(button =>
            button.classList.toggle('active', Number(button.dataset.range) === currentRange));
        window.addEventListener('snacks:encode-history-changed', onHistoryChanged);

        refresh();
    },
    unmount: () => {
        window.removeEventListener('snacks:encode-history-changed', onHistoryChanged);
        document.removeEventListener('pointerdown', dismissTooltip);
        savingsObserver?.disconnect();
        savingsDays = [];
        if (refreshTimer) {
            clearTimeout(refreshTimer);
            refreshTimer = null;
        }
        // The chart tooltip is appended to document.body (so it can escape the
        // SVG's overflow), which means the page-content swap doesn't remove it.
        document.getElementById('dashTooltip')?.remove();
    },
});
