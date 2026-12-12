/**
 * Top-of-page cluster dashboard.
 *
 * Owns the `_workers` map plus the `clusterEnabled` / `clusterRole` state,
 * and renders the worker-card grid and the node-mode banner. The composition
 * root wires this instance to the relevant SignalR events
 * (`WorkerConnected`, `WorkerUpdated`, ...) and to a callback that lets
 * dependent components (currently the queue manager) react to cluster-mode
 * changes.
 */

import { clusterApi } from '../api.js';
import { getStatusString } from '../queue/work-item-renderer.js';
import { escapeHtml } from '../utils/dom.js';
import { deviceDetail, deviceLabels, deviceList, vendorOf } from './hardware-cards.js';


// ---------------------------------------------------------------------------
// Enumerations
// ---------------------------------------------------------------------------

/**
 * Maps both numeric and already-string status values to a canonical
 * status name. The hub ships these as numbers but there are edge cases
 * (e.g. structured log messages) where the string is passed through as-is.
 */
const STATUS_NAMES = Object.freeze({
    0: 'Online',
    1: 'Busy',
    2: 'Uploading',
    3: 'Downloading',
    4: 'Offline',
    5: 'Unreachable',
    6: 'Paused',

    Online:      'Online',
    Busy:        'Busy',
    Uploading:   'Uploading',
    Downloading: 'Downloading',
    Offline:     'Offline',
    Unreachable: 'Unreachable',
    Paused:      'Paused',
});

/** Status-indicator color per canonical status name, with CSS-variable fallbacks. */
const STATUS_COLORS = Object.freeze({
    Online:      'var(--success-color, #28a745)',
    Busy:        'var(--info-color, #17a2b8)',
    Uploading:   'var(--info-color, #17a2b8)',
    Downloading: 'var(--info-color, #17a2b8)',
    Offline:     'var(--danger-color, #dc3545)',
    Unreachable: 'var(--warning-color, #ffc107)',
    Paused:      'var(--warning-color, #ffc107)',
});


// ---------------------------------------------------------------------------
// ClusterDashboard
// ---------------------------------------------------------------------------

// Slot counts come from the cluster, including per-device limits. The bar
// represents occupied slots, never CPU or GPU utilization.
function slotMeter(label, used, capacity, state, title) {
    const max = Math.max(0, Number(capacity) || 0);
    const count = Math.max(0, Number(used) || 0);
    const percent = max ? Math.min(100, count / max * 100) : 0;
    return `<div class="slot-meter state-${state}" title="${escapeHtml(title)}">
        <div><span>${escapeHtml(label)}</span><b>${state === 'off' ? 'Off' : count + '/' + max}</b></div>
        <div class="slot-track" aria-hidden="true"><div style="width:${percent}%"></div></div>
    </div>`;
}

function nodeTotals(done, failed) {
    return `<div class="node-totals">
        <span><i class="fas fa-circle-check"></i>${Number(done || 0).toLocaleString()} done</span>
        <span><i class="fas fa-circle-exclamation"></i>${Number(failed || 0).toLocaleString()} failed</span>
    </div>`;
}

export class ClusterDashboard {

    /**
     * @param {object} deps
     * @param {{ openNode(nodeId: string, hostname: string): void }}         deps.nodeOverrideDialog
     * @param {(enabled: boolean, role: string) => void}                      deps.onClusterModeChanged
     */
    constructor({ nodeOverrideDialog, onClusterModeChanged }) {
        /** @type {Map<string, object>} node id → worker payload */
        this._workers       = new Map();

        this._collapsed     = true;
        this._stateFilter   = '';
        this._enabled       = false;
        this._role          = 'standalone';
        this._nodeId        = null;
        this._nodeName      = null;
        this._localEncoding = true;
        this._selfCaps      = null;
        this._selfActive    = [];   // ActiveJobInfo[] for the local machine's slots
        this._selfVersion   = null;
        this._localDone     = 0;
        this._localFailed   = 0;
        this._selfOffSchedule = false;   // master is outside its configured schedule windows
        this._versionReport   = null;    // master only: see _renderVersionReport

        /**
         * Per-node settings keyed by NodeId, mirroring the server-side
         * NodeSettingsConfig. Used to derive the *effective* per-device
         * concurrency cap when rendering chips so user overrides show up
         * the moment the user saves them, not on the next reload.
         * @type {Object<string, {deviceSettings?: Object<string, {enabled?: boolean, maxConcurrency?: number|null}>}>}
         */
        this._nodeSettings = {};

        /**
         * Playback-chunk slots the master's media server books, keyed by NodeId
         * (`playbackSlots` of the status payload). Null whenever the payload has
         * none — always on a transcoder-only install — and then nothing about
         * playback is rendered or polled.
         * @type {Map<string, {nodeId: string, used: number, capacity: number, state: string, devices: Array<{deviceId: string, used: number, capacity: number}>}>|null}
         */
        this._playbackSlots = null;
        this._playbackTimer = null;

        this._nodeOverride         = nodeOverrideDialog;
        this._onClusterModeChange  = onClusterModeChanged ?? (() => {});
    }

    get enabled() { return this._enabled; }
    get role()    { return this._role; }


    // ---- SignalR event handlers ----

    /**
     * `WorkerConnected` — a new (or reconnected) node joined the cluster.
     * Toasts only on genuinely new nodes, not reconnects.
     */
    onWorkerConnected(node) {
        if (!this._workers.has(node.nodeId)) {
            showToast(`Node "${node.hostname}" connected`, 'success');
        }
        this._workers.set(node.nodeId, node);
        this.render();
        this._refreshVersionReport();
    }

    /** `WorkerDisconnected` — a node left the cluster. */
    onWorkerDisconnected(nodeId) {
        const node = this._workers.get(nodeId);

        this._workers.delete(nodeId);
        this.render();
        this._refreshVersionReport();

        if (node) showToast(`Node "${node.hostname}" disconnected`, 'warning');
    }

    /**
     * `WorkerUpdated` — a node's status or stats changed. The update overview
     * is re-read when the node's version or its reported update state (from
     * its heartbeat) changed, so its line follows it live.
     */
    onWorkerUpdated(node) {
        const before = this._workers.get(node.nodeId);
        this._workers.set(node.nodeId, node);
        this.render(before && before.role === node.role ? node : null);
        const keys = ['version', 'updateState', 'updateVersion', 'updateEncodes', 'selfUpdates'];
        if (before && keys.some(k => before[k] !== node[k])) this._refreshVersionReport();
    }

    /**
     * `ClusterVersionsChanged` — the master turned a node away for its major
     * version (or one it had turned away joined): re-read the update overview.
     */
    onVersionsChanged() {
        this._refreshVersionReport();
    }

    /**
     * Re-reads the status (which carries the master's update overview) and
     * repaints, debounced so a burst of node events costs one fetch. Master
     * only, and only while the cluster panel is on screen.
     */
    _refreshVersionReport() {
        if (this._role !== 'master') return;
        clearTimeout(this._versionRefresh);
        this._versionRefresh = setTimeout(() => {
            if (!document.getElementById('clusterPanel')) return;
            this.loadStatus().then(() => this.render());
        }, 400);
    }

    /**
     * `HardwareDetected` — reload status so the self-card's GPU info reflects
     * the newly-detected hardware.
     */
    onHardwareDetected() {
        this.loadStatus().then(() => this.render());
    }

    /**
     * `WorkItemUpdated` — when a local (non-remote) item flips into or out of
     * Processing, the master's self-active-job list has changed. Coalesce
     * refreshes through a debounce so a flurry of progress updates produces
     * a single status fetch.
     */
    onWorkItemUpdated(workItem) {
        if (!workItem || workItem.assignedNodeId) return;   // remote item — nodes update via WorkerUpdated
        if (!this._nodeId) return;

        // Local progress updates fire every couple of seconds; cheap render.
        const local = this._selfActive.find(j => j.jobId === workItem.id);
        if (local) {
            local.progress = workItem.progress ?? local.progress;
            local.fileName = workItem.fileName ?? local.fileName;
            // The summary shows occupied slots. A progress tick on an
            // already-counted job doesn't change the slots or their state.
            if (getStatusString(workItem.status) === 'Processing') return;
        }

        // Status transitions (started, completed, failed) need a fresh
        // server-side list. Debounce to avoid storming /status on a busy queue.
        if (this._refreshHandle) clearTimeout(this._refreshHandle);
        this._refreshHandle = setTimeout(() => {
            // Skip the two status fetches when the cluster panel isn't mounted —
            // this handler is wired session-long to WorkItemUpdated, so without
            // the guard every local job tick fires background API calls while
            // the user is on the dashboard or logs page.
            if (!document.getElementById('clusterPanel')) return;
            this.loadStatus().then(() => this.render());
        }, 500);
    }

    /** `ClusterConfigChanged` — role / enabled flipped; repaint and notify dependents. */
    onClusterConfigChanged(config) {
        this._enabled = config.enabled;
        this._role    = config.role;

        this.render();
        this._updateBanner();
        this._onClusterModeChange(this._enabled, this._role);
    }

    /**
     * `NodeSettingsChanged` — server pushed an updated NodeSettings config
     * (the user saved/deleted a node's overrides). Cache the new settings
     * and re-render so per-device chip caps reflect the change immediately.
     */
    onNodeSettingsChanged(config) {
        this._nodeSettings = (config && config.nodes) ? config.nodes : {};
        this.render();
    }


    // ---- Initial load / refresh ----

    /**
     * Fetches cluster config (and live status when in a clustered role),
     * repaints, and notifies dependents.
     *
     * @returns {Promise<object|null>} The config object, or null on failure.
     */
    async load() {
        try {
            const config = await clusterApi.getConfig();
            this._enabled  = config.enabled;
            this._role     = config.role;
            this._nodeId   = config.nodeId;
            this._nodeName = config.nodeName;

            // Load status in every mode so standalone users see their own
            // self-card (per-device chips, active-jobs bars, hardware cog).
            await this.loadStatus();

            this.render();
            this._updateBanner();
            this._onClusterModeChange(this._enabled, this._role);
            return config;
        } catch (err) {
            console.error('Failed to load cluster config:', err);
            return null;
        }
    }

    /**
     * Fetches the live cluster status (worker list, self-capabilities,
     * aggregated local-job counters) and updates internal state.
     */
    async loadStatus() {
        try {
            // Pull node settings alongside status so the very first render
            // already has per-device caps applied (overrides take precedence
            // over the worker-reported defaults).
            const settingsPromise = clusterApi.getNodeSettings()
                .then(cfg => { this._nodeSettings = cfg?.nodes || {}; })
                .catch(() => { /* falls back to defaults */ });

            const status = await clusterApi.getStatus();
            await settingsPromise;

            this._localEncoding = status.localEncodingEnabled !== false;
            this._selfCaps      = status.selfCapabilities  || null;
            this._selfActive    = status.localActiveJobs    || [];
            this._selfVersion   = status.selfVersion        || null;
            this._localDone     = status.localCompletedJobs || 0;
            this._localFailed   = status.localFailedJobs    || 0;
            this._selfOffSchedule = !!status.selfOffSchedule;
            // A master's update overview (nodes that differ, are behind, or were turned away); null elsewhere.
            this._versionReport = status.versionReport || null;

            if (status.nodeId)   this._nodeId   = status.nodeId;
            if (status.nodeName) this._nodeName = status.nodeName;
            const server = document.getElementById('serverName');
            if (server && this._nodeName) {
                server.textContent = this._nodeName;
                server.title = this._nodeName;
            }

            this._workers.clear();
            for (const node of (status.nodes || [])) {
                this._workers.set(node.nodeId, node);
            }
            // Each other node's web UI (built by the server); absent for this machine and unknown addresses.
            this._nodeLinks = status.nodeLinks || {};

            this._playbackSlots = Array.isArray(status.playbackSlots)
                ? new Map(status.playbackSlots.map(u => [u.nodeId, u]))
                : null;
            this._schedulePlaybackRefresh();
        } catch (err) {
            console.error('Failed to load cluster status:', err);
        }
    }

    /**
     * Playback chunks start and finish without a queue event, so while the
     * media server books playback slots the status is re-read: every 5 s while
     * a playback chunk runs or a node is testing or cooling down, every 30 s
     * otherwise. Each poll updates only the PLAYBACK lines in place (a full
     * re-render would reset focus, open menus and selections in the cards);
     * the cards are redrawn only when the set of nodes with a line changed.
     * No timer exists while the payload carries no playback slots, and the
     * timer stops when the cluster panel is unmounted ({@link redraw}
     * re-arms it).
     */
    _schedulePlaybackRefresh() {
        if (this._playbackTimer) clearTimeout(this._playbackTimer);
        this._playbackTimer = null;
        if (!this._playbackSlots || !document.getElementById('clusterPanel')) return;
        const busy = [...this._playbackSlots.values()].some(u =>
            (u.used || 0) > 0 || u.state === 'testing' || u.state === 'cooling');
        this._playbackTimer = setTimeout(() => this._pollPlaybackSlots(), busy ? 5000 : 30000);
    }

    /** One playback-slot poll: patches the PLAYBACK lines, then schedules the next one. */
    async _pollPlaybackSlots() {
        this._playbackTimer = null;
        if (!document.getElementById('clusterPanel')) return;
        try {
            const status = await clusterApi.getStatus();
            const before = this._playbackSlots ? [...this._playbackSlots.keys()].sort().join(',') : null;
            this._playbackSlots = Array.isArray(status.playbackSlots)
                ? new Map(status.playbackSlots.map(u => [u.nodeId, u]))
                : null;
            const after = this._playbackSlots ? [...this._playbackSlots.keys()].sort().join(',') : null;
            if (before !== after || (!this._collapsed && !this._patchPlaybackSlots())) {
                await this.loadStatus();
                this.render();
                return;                                   // loadStatus scheduled the next poll
            }
        } catch { /* the next poll retries */ }
        this._schedulePlaybackRefresh();
    }

    /**
     * Replaces each card's PLAYBACK line with the current numbers.
     * @returns {boolean} false when a card's line has no entry any more (redraw instead)
     */
    _patchPlaybackSlots() {
        for (const line of document.querySelectorAll('#clusterPanel .cluster-playback-slots[data-node-id]')) {
            const html = this._renderPlaybackSlots(line.dataset.nodeId);
            if (!html) return false;
            line.outerHTML = html;
        }
        return true;
    }

    /**
     * Called by {@link ClusterSettingsForm} after saving a config that
     * changed role/enabled/local-encoding. Skips the full fetch because the
     * caller already has the new values.
     */
    setMode(enabled, role, localEncodingEnabled) {
        this._enabled       = enabled;
        this._role          = role;
        this._localEncoding = localEncodingEnabled;

        this.render();
        this._updateBanner();
        this._onClusterModeChange(this._enabled, this._role);
    }


    // ---- Rendering ----

    /**
     * Repaints the dashboard panel. No-op when the panel is not currently
     * visible (standalone mode or missing DOM).
     */
    render(changedWorker = null) {
        const panel      = document.getElementById('clusterPanel');
        const container  = document.getElementById('clusterNodesContainer');
        const countBadge = document.getElementById('clusterNodeCount');
        if (!panel || !container) return;

        // Show the panel any time we have a self-card to display. In
        // cluster mode that includes remote nodes; in standalone mode it's
        // just this machine — but the user still benefits from seeing
        // per-device slot usage and the cog for tuning concurrency.
        const showPanel = this._nodeId != null;
        panel.style.display = showPanel ? '' : 'none';
        document.getElementById('clusterToggle').hidden = !showPanel;
        if (!showPanel) return;

        // Master sorts first; the self-card is rendered separately below.
        const nodes = Array.from(this._workers.values())
            .filter(n => n.nodeId !== this._nodeId)
            .sort((a, b) => (a.role === 'master' ? -1 : 1) - (b.role === 'master' ? -1 : 1));

        const totalNodes = nodes.length + (this._nodeId ? 1 : 0);
        if (countBadge) countBadge.textContent = `${totalNodes} node${totalNodes !== 1 ? 's' : ''}`;

        const localPaused = this._role === 'master' && !this._localEncoding;
        const summary = document.getElementById('clusterSummary');
        if (summary) {
            const states = [this._localStatus(localPaused), ...nodes.map(n => STATUS_NAMES[n.status] || 'Unknown')];
            const counts = new Map();
            for (const state of states) counts.set(state, (counts.get(state) || 0) + 1);
            const filters = document.getElementById('nodeStates');
            const all = states.length;
            if (!counts.has(this._stateFilter)) this._stateFilter = '';
            const stateButton = (state, count) => `<button type="button" data-state="${state}" aria-pressed="${state === this._stateFilter}">
                ${state || 'All'} <span>${count}</span></button>`;
            let filterHtml = stateButton('', all);
            summary.replaceChildren();
            // On a narrow screen, keep the most urgent state in view.
            const priority = ['Offline', 'Unreachable', 'Paused', 'Unknown', 'Busy', 'Uploading', 'Downloading', 'Online'];
            for (const state of priority) {
                const count = counts.get(state);
                if (!count) continue;
                const part = document.createElement('span');
                part.style.setProperty('--state', STATUS_COLORS[state] || 'var(--text-secondary)');
                part.textContent = states.length === 1 ? state : `${count} ${state.toLowerCase()}`;
                filterHtml += stateButton(state, count);
                if (!summary.childElementCount) summary.append(part);
            }
            if (!this._collapsed) {
                if (filters.innerHTML !== filterHtml) filters.innerHTML = filterHtml;
                filters.parentElement.hidden = totalNodes < 2;
            }
        }

        // A worker heartbeat updates the compact summary everywhere. Build
        // hardware rows only while the user is inspecting the cluster.
        if (this._collapsed) return;
        const filter = document.getElementById('nodeFilter');
        filter.closest('label').hidden = totalNodes < 6 && !filter.value;
        const previous = changedWorker && document.getElementById('cluster-worker-' + changedWorker.nodeId);
        if (previous) {
            // One heartbeat should not discard the other workers' controls.
            const focus = previous.contains(document.activeElement) ? document.activeElement : null;
            const action = focus?.closest('.cluster-node-settings') ? '.cluster-node-settings'
                : focus?.closest('.cluster-node-pause') ? '.cluster-node-pause' : '.cluster-node-link';
            const id = previous.id;
            previous.outerHTML = this._remoteCard(changedWorker);
            if (focus) document.getElementById(id)?.querySelector(action)?.focus({preventScroll: true});
        } else {
            container.innerHTML = this._selfCard(localPaused)
                + nodes.map(node => this._remoteCard(node)).join('')
                + this._renderVersionReport();
        }
        this._filterNodes(filter);
    }

    _filterNodes(filter) {
        const query = filter.value.trim().toLowerCase();
        const rows = document.querySelectorAll('#clusterNodesContainer .cluster-card');
        let visible = 0;
        for (const row of rows) {
            row.hidden = (!!this._stateFilter && row.dataset.state !== this._stateFilter)
                || (!!query && !row.querySelector('.cluster-card-title').textContent.toLowerCase().includes(query));
            if (!row.hidden) visible++;
        }
        document.getElementById('noMatchingNodes').hidden = visible > 0;
    }

    _localStatus(localPaused) {
        return localPaused ? 'Paused' : this._selfActive.length > 0 ? 'Busy' : 'Online';
    }

    /**
     * Returns the HTML for this-machine's own card. Master-only controls
     * (pause local encoding, per-node settings) only render when the local
     * role is master.
     *
     * @param {boolean} localPaused
     * @returns {string}
     */
    _selfCard(localPaused) {
        if (!this._nodeId) return '';

        // Role and OS only: the device chips show the GPUs.
        const selfOs     = this._selfCaps?.osPlatform || '';
        const selfStatus = this._localStatus(localPaused);
        const selfColor  = STATUS_COLORS[selfStatus] || 'gray';
        const devicesHtml = this._renderDeviceSummary(this._nodeId, this._selfCaps, this._selfActive);
        const offScheduleBadge = this._selfOffSchedule
            ? ' <span class="badge bg-warning text-dark ms-1" title="Outside this node\'s configured schedule windows. New jobs will not be dispatched until the next allowed window."><i class="fas fa-clock me-1"></i>Off-schedule</span>'
            : '';

        return `
            <div class="card cluster-card local-node" data-state="${selfStatus}">
                <div class="card-body p-2 cluster-card-body">
                    <div class="d-flex align-items-center cluster-card-title" style="min-width:0;">
                        <span class="flex-shrink-0" style="display:inline-block;width:8px;height:8px;border-radius:50%;background:${selfColor};margin-right:6px;"></span>
                        <strong style="overflow:hidden; text-overflow:ellipsis; white-space:nowrap;">${escapeHtml(this._nodeName || 'This Machine')}</strong>
                    </div>
                    <div class="node-identity">${escapeHtml(this._role)}${selfOs ? ' · ' + escapeHtml(selfOs) : ''}${this._selfVersion ? ' · v' + escapeHtml(this._selfVersion) : ''}</div>
                    <div class="node-state">${escapeHtml(selfStatus)}${this._versionBadge(this._selfVersion)}${offScheduleBadge}</div>
                    <div class="node-slots" role="group" aria-label="Encoder slots in use">${devicesHtml}${this._renderPlaybackSlots(this._nodeId)}</div>
                    ${nodeTotals(this._localDone, this._localFailed)}
                    <div class="node-controls">
                        ${this._role === 'master' ? `
                        <div class="d-flex gap-1">
                            <button class="btn btn-sm ${localPaused ? 'btn-outline-success' : 'btn-outline-warning'} flex-grow-1" id="masterLocalPause">
                                <i class="fas fa-${localPaused ? 'play' : 'pause'} me-1"></i>${localPaused ? 'Resume' : 'Pause'}
                            </button>
                            <button class="btn btn-sm btn-outline-secondary cluster-node-settings" title="Node settings" data-node-id="${this._nodeId}" data-hostname="${escapeHtml(this._nodeName || 'This Machine')}">
                                <i class="fas fa-cog"></i>
                            </button>
                        </div>` : ''}
                        ${this._role === 'standalone' ? `
                        <div class="d-flex gap-1">
                            <button class="btn btn-sm btn-outline-secondary cluster-node-settings flex-grow-1" data-node-id="${this._nodeId}" data-hostname="${escapeHtml(this._nodeName || 'This Machine')}" title="Hardware devices">
                                <i class="fas fa-microchip me-1"></i>Hardware
                            </button>
                        </div>` : ''}
                    </div>
                </div>
            </div>`;
    }

    /**
     * Renders the per-device slot summary as a set of meters
     * on a node card. Each meter shows
     * "DEVICE used/cap" — capacity is the user's per-device override (from
     * NodeSettings) when present, otherwise the worker-reported default.
     * Returns an empty string when no devices have been reported yet.
     *
     * @param {string}        nodeId  The NodeId for resolving overrides.
     * @param {object|null}   caps    The node's capabilities payload.
     * @param {Array}         active  The node's reported active jobs.
     * @returns {string}
     */
    _renderDeviceSummary(nodeId, caps, active) {
        const devices = deviceList(caps);
        if (devices.length === 0) return '';

        const used = {};
        for (const j of (active || [])) {
            if (!j.deviceId) continue;
            used[j.deviceId] = (used[j.deviceId] || 0) + 1;
        }

        const overrides = this._nodeSettings?.[nodeId]?.deviceSettings || {};

        // The chips advertise hardware encoder utilization. CPU is the
        // implicit fallback and doesn't earn its own chip — it would just
        // appear on every card and dilute the signal. CPU usage is still
        // visible in the active-jobs list (prefixed with "[cpu]") and CPU
        // concurrency is still tunable in the override dialog.
        const hwDevices = devices.filter(d => d.deviceId !== 'cpu');
        if (hwDevices.length === 0) return '';

        // "INTEL", or "NVIDIA #1" / "NVIDIA #2" when the node has several cards of a vendor.
        const labels = deviceLabels(hwDevices);
        return hwDevices.map(d => {
            // A setting saved per vendor (before cards) still covers each of its cards.
            const cur = overrides[d.deviceId] || overrides[vendorOf(d.deviceId)] || {};
            const enabled = cur.enabled !== false;
            const cap = enabled
                ? (Number.isInteger(cur.maxConcurrency) ? cur.maxConcurrency : (d.defaultConcurrency || 1))
                : 0;
            const u = used[d.deviceId] || 0;

            const state = !enabled ? 'off'
                        : (u === 0 ? 'idle' : (u >= cap ? 'full' : 'busy'));
            const label = labels[d.deviceId] || (d.deviceId || '').toUpperCase();
            const detail = deviceDetail(d);
            const title = (d.displayName || d.deviceId) + (detail ? ` · ${detail}` : '');

            return slotMeter(label, u, cap, state, title + (enabled ? '' : ' (disabled)'));
        }).join('');
    }

    /**
     * Playback has its own slot count and can be refreshed independently of
     * batch slots. It is absent when the server doesn't report playback.
     *
     * @param {string} nodeId
     * @returns {string}
     */
    _renderPlaybackSlots(nodeId) {
        const usage = this._playbackSlots?.get(nodeId);
        if (!usage) return '';

        const used = usage.used || 0;
        const cap  = usage.capacity || 0;
        const ready = usage.state === 'ready';
        const state = !ready ? 'idle' : (used === 0 ? 'idle' : (used >= cap ? 'full' : 'busy'));
        const devices = (usage.devices || [])
            .map(d => `${d.deviceId} ${d.used || 0}/${d.capacity || 0}`)
            .join(', ');
        // The master says why a node is kept off reading sources over HTTP (e.g. its reads came from another address).
        const detail = usage.detail ? String(usage.detail) : '';
        // Each device's playback encoder ("NVENC (self-test passed)", "libx264 — NVENC failed its self-test: …").
        const encoders = (usage.devices || [])
            .filter(d => d.encoder)
            .map(d => `${d.deviceId}: ${d.encoder}`)
            .join('; ');
        const title = `Playback encodes for the media server: ${used} of ${cap} running`
            + (devices ? ` (${devices})` : '')
            + (ready ? '' : ` — ${usage.state}`)
            + (encoders ? ` — ${encoders}` : '')
            + (detail ? ` — ${detail}` : '');
        const suffix = [ready ? '' : usage.state, encoders, detail].filter(Boolean).join(' · ');

        return `<div class="cluster-playback-slots" data-node-id="${escapeHtml(nodeId)}">
            ${slotMeter('Playback', used, cap, state, title)}
            ${suffix ? `<div class="slot-note">${escapeHtml(suffix)}</div>` : ''}
        </div>`;
    }

    /**
     * Returns the HTML for a remote-node card. Master-only controls only
     * render when our local role is master.
     *
     * @param {object} node
     * @returns {string}
     */
    _remoteCard(node) {
        const statusName  = STATUS_NAMES[node.status]   || 'Unknown';
        const statusColor = STATUS_COLORS[statusName]   || 'gray';
        // Role and OS only: the device chips show the GPUs.
        const osInfo     = node.capabilities?.osPlatform || '';
        const canControl = this._role === 'master' && node.role === 'node';
        const active     = node.activeJobs || [];
        const devicesHtml = this._renderDeviceSummary(node.nodeId, node.capabilities, active);
        const offScheduleBadge = node.offSchedule
            ? ' <span class="badge bg-warning text-dark ms-1" title="Outside this node\'s configured schedule windows. New jobs will not be dispatched until the next allowed window."><i class="fas fa-clock me-1"></i>Off-schedule</span>'
            : '';
        // Winding down for an update (its heartbeat says so): it finishes what runs and takes no new jobs until it restarts.
        const updatingBadge = node.isUpdating
            ? ` <span class="badge bg-info text-dark ms-1" title="Updating${node.updateVersion ? ` to v${escapeHtml(node.updateVersion)}` : ''}: it finishes its running encodes and takes no new jobs until it restarts."><i class="fas fa-circle-arrow-up me-1"></i>Updating</span>`
            : '';

        return `
            <div class="card cluster-card" data-state="${statusName}" id="cluster-worker-${escapeHtml(node.nodeId)}">
                <div class="card-body p-2 cluster-card-body">
                    <div class="d-flex align-items-center cluster-card-title" style="min-width:0;">
                        <span class="flex-shrink-0" style="display:inline-block;width:8px;height:8px;border-radius:50%;background:${statusColor};margin-right:6px;"></span>
                        <strong style="overflow:hidden; text-overflow:ellipsis; white-space:nowrap;">${this._nodeTitle(node)}</strong>
                    </div>
                    <div class="node-identity">${escapeHtml(node.role)}${osInfo ? ' · ' + escapeHtml(osInfo) : ''}${node.version ? ' · v' + escapeHtml(node.version) : ''}</div>
                    <div class="node-state">${escapeHtml(statusName)}${node.role === 'master' ? '' : this._versionBadge(node.version)}${offScheduleBadge}${updatingBadge}</div>
                    <div class="node-slots" role="group" aria-label="Encoder slots in use">${devicesHtml}${this._renderPlaybackSlots(node.nodeId)}</div>
                    ${nodeTotals(node.completedJobs, node.failedJobs)}
                    <div class="node-controls">
                        ${canControl ? `
                            <div class="d-flex gap-1">
                                <button class="btn btn-sm ${node.isPaused ? 'btn-outline-success' : 'btn-outline-warning'} flex-grow-1 cluster-node-pause" data-node-id="${escapeHtml(node.nodeId)}" data-paused="${node.isPaused}">
                                    <i class="fas fa-${node.isPaused ? 'play' : 'pause'} me-1"></i>${node.isPaused ? 'Resume' : 'Pause'}
                                </button>
                                <button class="btn btn-sm btn-outline-secondary cluster-node-settings" data-node-id="${escapeHtml(node.nodeId)}" data-hostname="${escapeHtml(node.hostname)}" title="Node settings">
                                    <i class="fas fa-cog"></i>
                                </button>
                            </div>` : ''}
                    </div>
                </div>
            </div>`;
    }

    /**
     * A remote card's name: a link that opens the node's own web UI in a new
     * tab when the server knows its address, else plain text.
     *
     * @param {object} node
     * @returns {string}
     */
    _nodeTitle(node) {
        const name = escapeHtml(node.hostname);
        const url  = this._nodeLinks?.[node.nodeId];
        if (!url || node.nodeId === this._nodeId) return name;
        return `<a href="${escapeHtml(url)}" target="_blank" rel="noopener noreferrer" class="cluster-node-link link-body-emphasis link-underline link-underline-opacity-0 link-underline-opacity-75-hover"`
             + ` title="Open ${name}'s snacks in a new tab">${name}</a>`;
    }

    /**
     * The version the master runs: this machine's on a master, otherwise the
     * master card's (a worker's view is proxied from its master). Null when
     * not in a cluster or the master is not known yet.
     *
     * @returns {string|null}
     */
    _masterVersion() {
        if (!this._enabled) return null;
        if (this._role === 'master') return this._selfVersion || null;
        const master = Array.from(this._workers.values()).find(n => n.role === 'master');
        return master?.version || null;
    }

    /**
     * The subtle "version differs" chip for a node whose version is not the
     * master's. Empty on the master itself, outside a cluster, and for nodes
     * that have not reported a version yet.
     *
     * @param {string|null|undefined} version
     * @returns {string}
     */
    _versionBadge(version) {
        const master = this._masterVersion();
        if (!master || !version || version === master) return '';
        if (this._role === 'master' && version === this._selfVersion) return '';
        const title = `Runs v${version}; the master runs v${master}`;
        return ` <span class="device-chip-mini chip-version-differs" title="${escapeHtml(title)}">VERSION DIFFERS</span>`;
    }

    /**
     * The master's update overview under the cards: nodes behind the master
     * or the latest release (with how to update each kind of install) and
     * nodes turned away at their handshake for another major version. Empty
     * when there is nothing to report, and everywhere but on a master.
     *
     * @returns {string}
     */
    _renderVersionReport() {
        const report = this._versionReport;
        if (this._role !== 'master' || !report || !Array.isArray(report.nodes) || report.nodes.length === 0) return '';

        const items = report.nodes.map(n => {
            const host = `<span class="report-host">${escapeHtml(n.hostname || n.nodeId)}</span>`;
            const ver  = n.version ? ` v${escapeHtml(n.version)}` : '';
            let state;
            if (n.rejected) {
                state = `<span class="report-rejected"><i class="fas fa-ban me-1"></i>couldn't join: ${escapeHtml(n.reason || 'another major version')}.</span>`;
            } else if (n.behindMaster) {
                state = `is behind the master (v${escapeHtml(report.masterVersion)}).`;
            } else if (n.behindLatest) {
                state = `is behind the latest release (v${escapeHtml(report.latestVersion)}).`;
            } else {
                state = `runs another version than the master (v${escapeHtml(report.masterVersion)}).`;
            }
            // A node that needs a new image says so: its text names the version and how to update it.
            const how = n.updateCommand && n.updateState !== 'needs-image'
                ? ` Run <code>${escapeHtml(n.updateCommand)}</code> on it.`
                : (n.howToUpdate ? ` ${escapeHtml(n.howToUpdate)}` : '');
            return `<li>${host}${ver} ${state}${how}</li>`;
        }).join('');

        const behind = report.nodes.filter(n => !n.rejected).length;
        const turned = report.nodes.length - behind;
        const summary = [
            behind ? `${behind} node${behind === 1 ? '' : 's'} to update` : '',
            turned ? `${turned} turned away` : '',
        ].filter(Boolean).join(' · ');

        return `
            <div class="cluster-version-report">
                <div><i class="fas fa-circle-arrow-up me-1"></i>Updates — ${escapeHtml(summary)}</div>
                <ul>${items}</ul>
            </div>`;
    }

    // Delegate on the mounted list so heartbeats can replace a worker
    // without rebinding handlers on every other node.
    async _onNodeAction(event) {
        const button = event.target.closest('button');
        if (!button) return;
        const { nodeId, hostname, paused } = button.dataset;
        try {
            if (button.classList.contains('cluster-node-settings')) {
                const standalone = nodeId === this._nodeId && this._role === 'standalone';
                this._nodeOverride?.openNode(nodeId, hostname, { standalone });
            } else if (button.classList.contains('cluster-node-pause')) {
                await clusterApi.setNodePaused(nodeId, paused !== 'true');
            } else if (button.id === 'masterLocalPause') {
                const pause = this._localEncoding;
                await clusterApi.setLocalEncodingPaused(pause);
                this._localEncoding = !pause;
                this.render();
            }
        } catch (err) {
            showToast('Error: ' + err.message, 'danger');
        }
    }

    /**
     * Repaints both the cluster panel and the node-mode banner from
     * cached in-memory state, without re-fetching from the server. Used by
     * the SPA shell when the queue page is re-mounted: the old DOM was
     * thrown out during navigation, but the dashboard's worker/role state
     * is still here, so we just need to draw it into the fresh DOM.
     */
    redraw() {
        // Keep the user's choice when the SPA remounts the queue. Bootstrap
        // owns subsequent toggles, including the disclosure's ARIA state.
        document.getElementById('clusterNodesContainer')?.addEventListener('click', event => this._onNodeAction(event));
        const filter = document.getElementById('nodeFilter');
        filter?.addEventListener('input', () => this._filterNodes(filter));
        document.getElementById('nodeStates')?.addEventListener('click', event => {
            const button = event.target.closest('button[data-state]');
            if (!button) return;
            this._stateFilter = button.dataset.state;
            for (const choice of button.parentElement.children)
                choice.setAttribute('aria-pressed', String(choice === button));
            this._filterNodes(filter);
        });
        const body = document.getElementById('clusterPanelBody');
        const toggle = document.querySelector('[aria-controls="clusterPanelBody"]');
        if (body && toggle) {
            body.classList.toggle('show', !this._collapsed);
            toggle.classList.toggle('collapsed', this._collapsed);
            toggle.setAttribute('aria-expanded', String(!this._collapsed));
            body.addEventListener('hide.bs.collapse', () => { this._collapsed = true; });
            body.addEventListener('show.bs.collapse', () => {
                this._collapsed = false;
                this.render();
            });
        }
        this.render();
        this._updateBanner();
        // The WorkItemUpdated debounce skips its status fetch while the panel
        // is unmounted (no point fetching for an invisible panel), so refresh
        // once here to catch anything the panel missed while we were away.
        if (this._enabled || this._nodeId) {
            this.loadStatus().then(() => this.render()).catch(() => {});
        }
    }

    /**
     * Shows/hides the "running as node" banner at the top of the page and
     * updates the master's name/IP inside it.
     */
    _updateBanner() {
        const banner = document.getElementById('nodeBanner');
        if (!banner) return;

        if (!this._enabled || this._role !== 'node') {
            banner.style.display = 'none';
            return;
        }

        banner.style.display = '';

        const master     = Array.from(this._workers.values()).find(n => n.role === 'master');
        const masterName = document.getElementById('nodeBannerMaster');
        if (masterName) {
            masterName.textContent = master
                ? `${master.hostname} (${master.ipAddress})`
                : 'a master';
        }
    }
}
