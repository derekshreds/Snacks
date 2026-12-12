/**
 * Queue manager — rendering, pagination, filtering, and work-item state.
 *
 * Owns the `_workItems` map and all queue-related UI state. Receives new
 * and updated items from SignalR via {@link QueueManager#addItem} and
 * {@link QueueManager#updateItem}. The composition root is responsible for
 * wiring SignalR events to these methods and for reacting to cluster-mode
 * changes via {@link QueueManager#setClusterMode}.
 *
 * The "processing" and "queued" containers are reconciled separately on
 * every load because they represent orthogonal concerns — an item can
 * briefly exist in neither (after it was processing and before the next
 * poll) or in the wrong one after a status transition.
 */

import { queueApi, autoScanApi } from '../api.js';
import {
    TRANSFER_STATUSES,
    getStatusString,
    getWorkItemHtml,
    updateWorkItemDom,
    toggleWorkFacts,
} from './work-item-renderer.js';


// ---------------------------------------------------------------------------
// Constants
// ---------------------------------------------------------------------------

/** A full page fills both two- and three-column queue layouts. */
const PAGE_SIZE = 24;

// Keep exact numbers in accessible names, hover text and filter results.
const shortCount = new Intl.NumberFormat(undefined, {
    notation: 'compact', maximumFractionDigits: 1, maximumSignificantDigits: 3,
});

/** Minimum delay between "full refresh" requests triggered by item updates. */
const REFRESH_THROTTLE_MS = 2000;


// ---------------------------------------------------------------------------
// QueueManager
// ---------------------------------------------------------------------------

export class QueueManager {

    /**
     * @param {object} deps
     * @param {{ show(id: string): void }}                            deps.stopCancelDialog
     * @param {{ show(id: string, fileName?: string): Promise<void> }} deps.logViewer
     * @param {{ loadFromServer(): Promise<void> }}                    deps.pauseControl
     */
    constructor({ stopCancelDialog, logViewer, pauseControl }) {

        /** @type {Map<string, object>} work-item id → latest payload */
        this._workItems      = new Map();
        // Run the original shimmer and pulse only near the viewport.
        this._visibleJobs = new IntersectionObserver(entries => {
            for (const entry of entries) {
                entry.target.toggleAttribute('data-in-view', entry.isIntersecting);
                if (!entry.target.isConnected) this._visibleJobs.unobserve(entry.target);
            }
        }, {rootMargin: '80px'});

        this._page           = 0;
        this._total          = 0;
        this._counts         = null;

        /** Active status filter; null means "show all". */
        this._filter         = null;
        this._activeQuery    = '';

        this._clusterEnabled = false;

        /** Handle for the throttled refresh timer. */
        this._refreshTimer   = null;

        /** Which refresh the pending timer should run: 'full' | 'queue' | null. */
        this._pendingRefreshKind = null;

        this._stopCancel   = stopCancelDialog;
        this._logViewer    = logViewer;
        this._pauseControl = pauseControl;
    }


    // The queue shares Settings' last loaded values. Keep the two captions
    // across page swaps and avoid extra requests in the queue refresh loop.
    setPresetSummary(text) {
        this._presetSummary = text;
        this._paintSetup();
    }

    setScanSummary(config) {
        const count = config.directories?.length ?? 0;
        const interval = config.intervalMinutes || 60;
        const schedule = !config.enabled ? 'Off' : interval === 60 ? 'Hourly' : `Every ${interval} min`;
        const summary = [schedule, `${count} watched folder${count === 1 ? '' : 's'}`];
        if (config.lastScanTime) {
            const last = new Date(config.lastScanTime);
            if (Number.isFinite(last.getTime())) {
                const at = last.toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
                summary.push(`Last scan ${at}`);
            }
        }
        this._scanSummary = summary.join(' · ');
        this._paintSetup();
    }

    _paintSetup() {
        const preset = document.getElementById('queuePreset');
        const scan = document.getElementById('queueScan');
        if (preset && this._presetSummary) preset.textContent = this._presetSummary;
        if (scan && this._scanSummary) scan.textContent = this._scanSummary;
    }

    // ---- Init ----

    /**
     * Binds container-level click delegation and pagination/filter handlers.
     * Safe to call once at startup.
     */
    unmount() { this._visibleJobs.disconnect(); }

    init() {
        this._paintSetup();
        this.setClusterMode(this._clusterEnabled);

        // Live updates keep the same delegated handlers in both lists.
        for (const containerId of ['processingContainer', 'workItemsContainer']) {
            document.getElementById(containerId)?.addEventListener('click', (e) => {
                const btn    = e.target.closest('[data-action]');
                const itemEl = btn?.closest('.work-item');
                const itemId = itemEl?.id?.replace('work-item-', '');
                if (!btn || !itemId) return;

                if (btn.dataset.action === 'details') {
                    const item = this._workItems.get(itemId);
                    if (item) toggleWorkFacts(itemEl, item);
                    return;
                }
                itemEl.querySelector('.work-facts')?.classList.remove('open');
                if (btn.dataset.action === 'remove') {
                    this._stopCancel.show(itemId);
                }
                if (btn.dataset.action === 'log') {
                    this._logViewer.show(itemId, this._workItems.get(itemId)?.fileName);
                }
                if (btn.dataset.action === 'retry') {
                    const path = this._workItems.get(itemId)?.path;
                    if (path) this.retry(itemId, path);
                }
                if (btn.dataset.action === 'prioritize') {
                    this.prioritize(itemId);
                }
            });
        }

        // The setup panel and first-run prompts use the existing modal handlers.
        const openSetup = (e) => {
            const btn = e.target.closest('[data-onboard]');
            if (!btn) return;
            if (btn.dataset.onboard === 'library') {
                document.getElementById('openLibraryBtn')?.click();
            } else if (btn.dataset.onboard === 'preset') {
                document.getElementById('openSettingsBtn')?.click();
                document.querySelector('[data-bs-target="#generalTab"]')?.click();
            } else if (btn.dataset.onboard === 'watch') {
                document.getElementById('openSettingsBtn')?.click();
                document.querySelector('[data-bs-target="#libraryTab"]')?.click();
            }
        };
        document.querySelector('.encoding-panel')?.addEventListener('click', openSetup);
        document.getElementById('workItemsContainer')?.addEventListener('click', openSetup);

        // Pagination buttons (event-delegated).
        document.getElementById('queuePagination')?.addEventListener('click', (e) => {
            const btn = e.target.closest('[data-page-action]');
            if (!btn || btn.disabled) return;

            const totalPages = Math.ceil(this._total / PAGE_SIZE);

            switch (btn.dataset.pageAction) {
                case 'first':
                    if (this._page > 0) { this._page = 0; this.loadItems(); }
                    break;
                case 'prev':
                    if (this._page > 0) { this._page--; this.loadItems(); }
                    break;
                case 'next':
                    if (this._page < totalPages - 1) { this._page++; this.loadItems(); }
                    break;
                case 'last':
                    if (this._page < totalPages - 1) { this._page = totalPages - 1; this.loadItems(); }
                    break;
            }
        });

        const activeSearch = document.getElementById('activeFilter');
        if (activeSearch) {
            activeSearch.value = this._activeQuery;
            activeSearch.addEventListener('input', () => {
                this._activeQuery = activeSearch.value;
                this._applyView();
            });
        }
        this._applyView();

        // Filter tab buttons (event-delegated).
        document.querySelector('.queue-panel')?.addEventListener('click', (e) => {
            const btn = e.target.closest('[data-filter]');
            if (!btn) return;

            this._filter = btn.dataset.filter === this._filter || !btn.dataset.filter ? null : btn.dataset.filter;
            this._activeQuery = '';
            if (activeSearch) activeSearch.value = '';
            if (!this._filter && document.activeElement === btn && !btn.dataset.filter) {
                document.querySelector('#queueFilterTabs [aria-pressed=true]')?.focus({preventScroll: true});
            }
            this._page   = 0;
            this._applyView();
            window.scrollTo({ top: 0, behavior: 'instant' });
            this.loadItems();
        });
    }

    // Active jobs arrive in full with every queue response. Filtering
    // them locally keeps the live DOM and open details across tab changes.
    _applyView() {
        const panel = document.querySelector('.queue-panel');
        if (!panel) return;
        panel.dataset.view = this._filter ?? '';
        for (const button of panel.querySelectorAll('#queueFilterTabs [data-filter]')) {
            button.setAttribute('aria-pressed', button.dataset.filter === panel.dataset.view);
        }
        for (const row of document.getElementById('processingContainer').children) {
            const item = this._workItems.get(row.id.slice('work-item-'.length));
            if (item) row.hidden = !this._matchesActive(item);
        }
        this._updateTitle();
        document.getElementById('activeEmpty').textContent = this._activeQuery.trim()
            ? 'No matching active jobs' : 'No active jobs';
    }

    _updateTitle() {
        const title = document.getElementById('queueTitle');
        const processing = document.getElementById('processingContainer');
        if (!title || !processing) return;
        const headline = this._serverFilter || (this._filter === 'Active' || processing.childElementCount ? 'Now processing' : 'Queue');
        if (title.textContent !== headline) title.textContent = headline;
        const metric = document.querySelector('#queueFilterTabs [aria-pressed=true] .metric-value');
        if (metric?.classList.contains('long')) title.dataset.count = metric.dataset.value;
        else delete title.dataset.count;
    }

    _matchesActive(item) {
        if (this._serverFilter || !this._activeQuery.trim()) return true;
        const query = this._activeQuery.trim().toLowerCase();
        return [item.fileName, item.assignedNodeName || 'Local', item.videoEncoderName, item.videoProfileName]
            .some(value => value?.toLowerCase().includes(query));
    }

    // The server handles the other filters before pagination.
    get _serverFilter() {
        return this._filter === 'Active' ? undefined : this._filter ?? undefined;
    }

    setClusterMode(enabled, _role) {
        this._clusterEnabled = enabled;
        document.querySelector('.queue-panel')?.classList.toggle('standalone', !enabled);
    }

    /** Called on SignalR `HistoryCleared`. */
    reset() {
        this._workItems.clear();
        this.loadItems();
    }


    // ---- SignalR event handlers ----

    /**
     * Called on SignalR `WorkItemAdded`.
     *
     * @param {object} workItem
     */
    addItem(workItem) {
        this._workItems.set(workItem.id, workItem);
        this._scheduleRefresh();
    }

    /**
     * Called on SignalR `WorkItemUpdated`.
     *
     * For items currently in a transfer state we render immediately so the
     * ephemeral progress % is preserved between refreshes. For everything
     * else we schedule a throttled full refresh.
     *
     * @param {object} workItem
     */
    updateItem(workItem) {
        // Capture the previous status before overwriting so we can detect
        // transitions (e.g. Pending → Processing) — used below to backfill
        // the queued container only on the moment of dispatch, not on every
        // progress tick within a transfer phase.
        const prev          = this._workItems.get(workItem.id);
        const prevStatus    = prev ? getStatusString(prev.status) : null;
        const prevWasQueued = prev == null || !TRANSFER_STATUSES.includes(prevStatus);

        this._workItems.set(workItem.id, workItem);

        // Off-page (e.g. user is on /dashboard): only keep the in-memory map
        // current. The DOM will repaint from a fresh fetch when the queue
        // page is re-mounted.
        if (!document.getElementById('workItemsContainer')) return;

        const statusString = getStatusString(workItem.status);
        if (!TRANSFER_STATUSES.includes(statusString)) {
            this._scheduleRefresh();
            return;
        }

        // When the master restarts with a new job id for the same file, the
        // old "Processing" item is orphaned — drop it from the UI so the
        // new transfer-phase item takes its place.
        const isTransferPhase = workItem.fileName
            && (workItem.remoteJobPhase === 'Downloading' || workItem.remoteJobPhase === 'Uploading');

        if (isTransferPhase) {
            for (const [existingId, existing] of this._workItems) {
                if (existingId === workItem.id) continue;
                if (existing.fileName !== workItem.fileName) continue;
                if (existing.path && workItem.path && existing.path !== workItem.path) continue;
                if (getStatusString(existing.status) !== 'Processing') continue;

                this._workItems.delete(existingId);
                document.getElementById(`work-item-${existingId}`)?.remove();
            }
        }

        this._renderItem({ ...workItem, status: statusString });

        // Backfill the queued container on the *transition* into a
        // transfer state — the item just left the Queued list and freed
        // a slot. Use the queue-only refresh so the in-flight transfer
        // cards in "Now Processing" aren't reconciled (which would
        // recreate their progress bars and flicker mid-upload).
        if (prevWasQueued) this._scheduleQueueRefresh();
    }

    /** Schedules a full refresh, throttled to at most once every {@link REFRESH_THROTTLE_MS}. */
    _scheduleRefresh() {
        // A full refresh supersedes a pending queue-only refresh — upgrade in
        // place rather than first-wins on the shared handle, otherwise the full
        // reconcile is silently dropped and stale "Now Processing" cards linger.
        this._pendingRefreshKind = 'full';
        this._armRefreshTimer();
    }

    /**
     * Schedules a queued-container-only refresh. Used when an item is
     * dispatched out of Pending: we want to backfill the freed slot with
     * the next pending item, but reconciling the processing container
     * would tear down and rebuild in-flight transfer cards (cancelling
     * their progress bars). Throttled on the same handle so a burst of
     * dispatches collapses into one fetch; a pending FULL refresh keeps
     * its priority (full ⊃ queue-only).
     */
    _scheduleQueueRefresh() {
        if (this._pendingRefreshKind !== 'full') this._pendingRefreshKind = 'queue';
        this._armRefreshTimer();
    }

    /** Arms the shared throttle timer; on fire, dispatches by pending kind. */
    _armRefreshTimer() {
        if (this._refreshTimer) return;

        this._refreshTimer = setTimeout(() => {
            this._refreshTimer = null;
            const kind = this._pendingRefreshKind;
            this._pendingRefreshKind = null;
            if (kind === 'full') this.loadItems();
            else this._refreshQueueOnly();
        }, REFRESH_THROTTLE_MS);
    }

    /**
     * Re-fetches stats + the current queued page and reconciles ONLY the
     * queued container. Leaves the "Now Processing" container untouched —
     * SignalR `WorkItemUpdated` ticks keep those cards current via
     * `updateWorkItemDom`.
     */
    async _refreshQueueOnly() {
        if (!document.getElementById('workItemsContainer')) return;

        try {
            const skip = this._page * PAGE_SIZE;
            const [stats, data] = await Promise.all([
                queueApi.getStats(),
                queueApi.getItems(PAGE_SIZE, skip, this._serverFilter),
            ]);

            const queueItems = data.items;
            this._total = data.total;

            this._reconcileQueueContainer(queueItems);

            // Prune DB-sourced pending entries ("mf-…") that left the current
            // page. Only the full loadItems() reconciles deletions, and during a
            // multi-hour sweep this queue-only path runs thousands of times —
            // without pruning, every tile that ever crossed page 1 stays in the
            // map for the session.
            const fetchedIds = new Set(queueItems.map((i) => i.id));
            for (const id of [...this._workItems.keys()]) {
                if (id.startsWith('mf-') && !fetchedIds.has(id)) this._workItems.delete(id);
            }

            if (queueItems.length === 0) {
                this._renderEmptyQueue(stats);
            }

            this._updateStatCounters(stats);
            this._renderPagination();
        } catch (err) {
            console.error('Error refreshing queue:', err);
        }
    }

    /**
     * Renders the empty-queue state. Three flavors:
     *  - a status-filter with no matches → plain "no X items" line,
     *  - an established library with nothing queued → plain "no files" line,
     *  - a true first run (nothing known to Snacks at all, no watched folders)
     *    → a Browse Library shortcut, alongside the setup panel.
     *
     * @param {{ total: number }} stats Aggregate counters from /api/queue/stats.
     */
    async _renderEmptyQueue(stats) {
        const queueContainer = document.getElementById('workItemsContainer');
        if (!queueContainer) return;

        if (this._serverFilter) {
            queueContainer.innerHTML = `<div class="empty-list">No ${this._filter.toLowerCase()} jobs</div>`;
            return;
        }

        // Generation guard: this method awaits a config fetch below, and a
        // newer load may render real cards (or a newer empty state) in the
        // meantime — a stale resolve must not overwrite them.
        const gen = (this._emptyQueueGen = (this._emptyQueueGen || 0) + 1);

        let watchedDirs = 0;
        if (stats.total === 0) {
            try {
                const cfg = await autoScanApi.getConfig();
                watchedDirs = (cfg.directories || []).length;
            } catch { /* treat as configured — never block the simple message on an error */ watchedDirs = 1; }
            if (gen !== this._emptyQueueGen) return;
            // Items may have arrived while we awaited — never paint over them.
            if (queueContainer.querySelector('.work-item')) return;
        }

        // Show the setup shortcuts only on a genuine first run. A queue can be empty for
        // mundane reasons (everything already encoded, in-memory counters reset on restart),
        // so `stats.total` alone isn't enough — `knownFiles` reflects every row the DB has
        // ever recorded. If anything has been scanned/processed before, or a folder is being
        // watched, fall back to the plain "No files in queue" message.
        if (stats.total > 0 || watchedDirs > 0 || (stats.knownFiles || 0) > 0) {
            queueContainer.innerHTML = '<div class="empty-list">No files in queue</div>';
            return;
        }

        queueContainer.innerHTML = `
            <div class="queue-empty">
                <i class="fas fa-folder-open" aria-hidden="true"></i>
                <div>
                    <h2>Choose a file or folder</h2>
                    <p>Use <strong>Analyze</strong> to preview what snacks will convert before you start.</p>
                </div>
                <button type="button" class="btn btn-primary" data-onboard="library">Browse Library<i class="fas fa-arrow-right ms-2" aria-hidden="true"></i></button>
            </div>`;
    }


    // ---- Load / render ----

    /**
     * Fetches the current page and the aggregate stats, reconciles both
     * containers, and repaints the pagination + filter strip.
     *
     * SPA shell: the queue containers only exist on the queue page. If the
     * user is on /dashboard when SignalR fires a WorkItem update or a
     * visibility-change tries to resync, bail out — the queue page's
     * `mount` hook calls `loadItems()` again when the user returns, and
     * the in-memory `_workItems` map is repopulated from that fetch.
     */
    async loadItems() {
        if (!document.getElementById('workItemsContainer')) return;

        try {
            const skip = this._page * PAGE_SIZE;

            const [stats, data] = await Promise.all([
                queueApi.getStats(),
                queueApi.getItems(PAGE_SIZE, skip, this._serverFilter),
            ]);

            const queueItems      = data.items;
            const processingItems = data.processing || [];
            this._total = data.total;

            // Reconcile the map additively instead of clear()-then-refill: a
            // SignalR update that landed during the awaits above would be wiped
            // by clear(), leaving stale data behind the retry/stop/log buttons.
            const fetchedIds = new Set(
                [...processingItems, ...queueItems].map((i) => i.id));
            for (const id of [...this._workItems.keys()]) {
                if (!fetchedIds.has(id)) this._workItems.delete(id);
            }
            for (const item of [...processingItems, ...queueItems]) {
                this._workItems.set(item.id, item);
            }

            this._reconcileProcessingContainer(processingItems, fetchedIds);
            this._reconcileQueueContainer(queueItems);

            this._updateStatCounters(stats);

            if (queueItems.length === 0) {
                this._renderEmptyQueue(stats);
            }

            this._renderPagination();
            this._pauseControl.loadFromServer();
        } catch (err) {
            console.error('Error loading work items:', err);
            showToast('Error loading work items: ' + err.message, 'danger');
        }
    }

    /**
     * Reconciles the "processing" container: remove stale cards, render
     * current items, and hide the section when empty.
     *
     * @param {Array<object>} processingItems
     * @param {Set<string>} fetchedIds Includes jobs returning to the visible history page.
     */
    _reconcileProcessingContainer(processingItems, fetchedIds) {
        const processingContainer = document.getElementById('processingContainer');
        const processingSection   = document.getElementById('processingSection');

        // Leave just-finished jobs in place until the queue reconciliation
        // moves them to history, preserving their open disclosures.
        for (const child of [...processingContainer.children]) {
            if (!fetchedIds.has(child.id.slice('work-item-'.length))) child.remove();
        }

        if (processingItems.length === 0) {
            processingSection.style.display = 'none';
            return;
        }

        processingSection.style.display = '';
        for (const item of processingItems) {
            this._workItems.set(item.id, item);
            this._renderItem({ ...item, status: getStatusString(item.status) });
        }
    }

    /**
     * Reconciles the "queued" container: remove stale cards, render current
     * items, and reorder to match the server's ordering.
     *
     * @param {Array<object>} queueItems
     */
    _reconcileQueueContainer(queueItems) {
        const queueContainer = document.getElementById('workItemsContainer');

        const expected = new Set(queueItems.map(i => `work-item-${i.id}`));
        for (const child of [...queueContainer.children]) {
            if (child.id && !expected.has(child.id)) child.remove();
            else if (!child.id)                      child.remove();
        }

        for (const workItem of queueItems) {
            this._workItems.set(workItem.id, workItem);
            this._renderItem({ ...workItem, status: getStatusString(workItem.status) });
        }

        // Reorder in place so the DOM matches the server's order.
        for (let i = 0; i < queueItems.length; i++) {
            const el = document.getElementById(`work-item-${queueItems[i].id}`);
            if (el && el !== queueContainer.children[i]) {
                queueContainer.insertBefore(el, queueContainer.children[i]);
            }
        }
    }

    /**
     * Renders or updates a single work-item card in the appropriate container.
     *
     * @param {object} workItem  Must have a canonical `status` string.
     */
    _renderItem(workItem) {
        const queueContainer      = document.getElementById('workItemsContainer');
        const processingContainer = document.getElementById('processingContainer');
        const processingSection   = document.getElementById('processingSection');
        const statusString        = workItem.status;

        const active = TRANSFER_STATUSES.includes(statusString);
        let element = document.getElementById(`work-item-${workItem.id}`);

        // The pending page uses a database id (mf-…). SignalR reports a
        // different job id at dispatch, before the next queue refresh.
        // Only reuse a pending row for the very same source path.
        if (active && !element && workItem.path) {
            for (const row of queueContainer.querySelectorAll('.pending[id^="work-item-mf-"]')) {
                const pendingId = row.id.slice('work-item-'.length);
                if (this._workItems.get(pendingId)?.path !== workItem.path) continue;
                this._workItems.delete(pendingId);
                // Keep the displayed counts in step with this move until
                // the throttled refresh supplies authoritative totals.
                if (this._counts?.pending > 0) {
                    const { pending, processing } = this._counts;
                    this._updateStatCounters({ ...this._counts, pending: pending - 1, processing: processing + 1 });
                }
                element = row;
                element.id = `work-item-${workItem.id}`;
                const facts = element.querySelector('.work-facts');
                facts.id = `job-facts-${workItem.id}`;
                element.querySelector('.work-file').setAttribute('aria-controls', facts.id);
                break;
            }
        }

        if (!element) {
            element           = document.createElement('div');
            element.id        = `work-item-${workItem.id}`;
            element.className = 'work-item new';
        }

        // Route into the correct container for its status.
        const focusedFile = element.querySelector('.work-file:focus');
        if (active) {
            if (element.parentNode !== processingContainer) processingContainer.appendChild(element);
            element.hidden = !this._matchesActive(workItem);
            processingSection.style.display = '';
        } else {
            element.hidden = false;
            if (element.parentNode === processingContainer) {
                element.remove();
                if (processingContainer.children.length === 0) processingSection.style.display = 'none';
            }
            queueContainer.querySelector(':scope > .empty-list, :scope > .queue-empty')?.remove();
            if (!element.parentNode || element.parentNode !== queueContainer) {
                queueContainer.appendChild(element);
            }
        }

        // Paint or repaint the card body.
        element.className = `work-item ${statusString.toLowerCase()}`;
        if (element.dataset.status) {
            updateWorkItemDom(element, workItem);
        } else {
            element.innerHTML = getWorkItemHtml(workItem);
            this._visibleJobs.observe(element);
        }
        if (element.dataset.status !== statusString) {
            this._updateTitle();
            if (element.dataset.status && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
                element.querySelector('.work-summary').animate(
                    [{opacity: .65, transform: 'translateY(5px)'}, {opacity: 1, transform: 'none'}],
                    {duration: 255, easing: 'cubic-bezier(.22,1,.36,1)'});
            }
            // The new state may no longer be part of the selected view.
            if (element.hidden || (active ? this._serverFilter : this._filter === 'Active'))
                element.querySelector('.work-facts.open')?.classList.remove('open');
        }
        element.dataset.status = statusString;
        if (focusedFile && document.activeElement !== focusedFile) focusedFile.focus({ preventScroll: true });
    }


    // ---- Counters + tabs + pagination ----

    /**
     * Update in place so a live refresh preserves focus on the selected filter.
     * Active work and the paged backlog share one set of filters.
     */
    _updateStatCounters({pending = 0, processing = 0, completed = 0, failed = 0}) {
        if (!document.getElementById('queueFilterTabs')) return;
        this._counts = { pending, processing, completed, failed };
        for (const [id, count] of Object.entries({
            pendingCount: pending, processingCount: processing, completedCount: completed,
            failedCount: failed,
        })) {
            const label = document.getElementById(id);
            const value = (count ?? 0).toLocaleString();
            if (label.dataset.value !== value) {
                label.dataset.value = value;
                label.textContent = value;
                const button = label.closest('button');
                const status = button.dataset.filter;
                button.title = `${status} · ${value}`;
                button.setAttribute('aria-label', `${status} ${value}`);
                label.classList.toggle('long', count >= 10000);
                label.classList.toggle('large', count >= 1000000);
                if (count >= 10000) {
                    const full = document.createElement('span');
                    full.className = 'count-full';
                    full.textContent = value;
                    const brief = document.createElement('span');
                    brief.className = 'count-short';
                    brief.textContent = shortCount.format(count);
                    label.replaceChildren(full, brief);
                }
                if (!matchMedia('(prefers-reduced-motion: reduce)').matches)
                    label.animate([{ opacity: .45, transform: 'translateY(3px)' }, { opacity: 1, transform: 'none' }],
                                  {duration: 220, easing: 'cubic-bezier(.22,1,.36,1)'});
            }
            label.classList.toggle('zero', !count);
        }
        this._updateTitle();
    }

    /**
     * Repaints the pagination bar. Hidden entirely when there is only one page.
     */
    _renderPagination() {
        const el = document.getElementById('queuePagination');
        if (!el) return;

        const totalPages = Math.ceil(this._total / PAGE_SIZE);
        if (totalPages <= 1) {
            el.innerHTML = '';
            return;
        }

        const page = this._page;
        el.innerHTML = `
            <nav class="d-flex justify-content-between align-items-center">
                <small class="text-muted">${this._total.toLocaleString()} items</small>
                <div class="btn-group btn-group-sm">
                    <button class="btn btn-outline-secondary" ${page === 0 ? 'disabled' : ''} data-page-action="first" title="First page"><i class="fas fa-angle-double-left"></i></button>
                    <button class="btn btn-outline-secondary" ${page === 0 ? 'disabled' : ''} aria-label="Previous page" data-page-action="prev"><i class="fas fa-chevron-left"></i></button>
                    <button class="btn btn-outline-secondary disabled">${(page + 1).toLocaleString()} / ${totalPages.toLocaleString()}</button>
                    <button class="btn btn-outline-secondary" ${page >= totalPages - 1 ? 'disabled' : ''} aria-label="Next page" data-page-action="next"><i class="fas fa-chevron-right"></i></button>
                    <button class="btn btn-outline-secondary" ${page >= totalPages - 1 ? 'disabled' : ''} data-page-action="last" title="Last page"><i class="fas fa-angle-double-right"></i></button>
                </div>
            </nav>`;
    }


    // ---- Action dispatchers ----
    //
    // These are invoked by the StopCancelDialog buttons via the composition
    // root (main.js), which wires the dialog's two callbacks to
    // queueManager.stop / queueManager.cancel respectively.

    /** Stops an in-progress work item. */
    async stop(id) {
        try {
            await queueApi.stop(id);
            showToast('Work item stopped — will be re-queued on next scan', 'info');
        } catch (err) {
            showToast('Error stopping work item: ' + err.message, 'danger');
        }
    }

    /** Cancels a queued or in-progress work item. */
    async cancel(id) {
        try {
            await queueApi.cancel(id);
            showToast("Work item cancelled — will not be reprocessed", 'info');
        } catch (err) {
            showToast('Error cancelling work item: ' + err.message, 'danger');
        }
    }

    /**
     * Re-queues a Failed or NoSavings item by clearing its DB failure state
     * and re-adding the file under the current encoder options. The card is
     * removed via SignalR `WorkItemRemoved`, and a fresh `WorkItemAdded`
     * arrives moments later.
     */
    async retry(id, filePath) {
        try {
            await queueApi.retry(filePath);
            // Remove the card optimistically — the SignalR removal arrives moments
            // later, but the user sees instant feedback from the click.
            this._workItems.delete(id);
            document.getElementById(`work-item-${id}`)?.remove();
            showToast('Item re-queued', 'info');
            this._scheduleRefresh();
        } catch (err) {
            showToast('Error retrying item: ' + err.message, 'danger');
        }
    }

    /**
     * Moves a pending item to the front of the queue, then refreshes so the
     * card jumps to its new position. A 404 means the item started processing
     * (or finished) between render and click — the refresh resolves that too.
     */
    async prioritize(id) {
        try {
            await queueApi.prioritize(id);
            showToast('Moved to front of queue', 'info');
        } catch {
            showToast('Item is no longer pending', 'warning');
        }
        this.loadItems();
    }

    /**
     * Called on SignalR `QueueChanged` — the server-side pending queue changed
     * (add, cancel, prioritize, bulk reset). Pending tiles are fetch-driven, so
     * a throttled queued-container refresh is all that's needed.
     */
    queueChanged() {
        this._scheduleQueueRefresh();
    }

    /** Called on SignalR `WorkItemRemoved`. Drops the card from the in-memory map and DOM. */
    removeItem(id) {
        this._workItems.delete(id);
        document.getElementById(`work-item-${id}`)?.remove();
        this._scheduleRefresh();
    }
}
