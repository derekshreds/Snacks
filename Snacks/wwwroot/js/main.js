/**
 * Frontend composition root.
 *
 * Layout in the new SPA shell:
 *
 *   1. Build shared services that live for the whole session — modal
 *      controller, SignalR client, connection-status indicator, settings
 *      modal wiring. These belong to the navbar/modals in `_Layout.cshtml`
 *      and DO NOT get torn down on page navigation.
 *
 *   2. Build per-page components (queue manager, library browser, etc.)
 *      and register them as page lifecycle hooks via `registerPage()`.
 *      The navigation shell calls `mount`/`unmount` as the user moves
 *      between pages.
 *
 *   3. Wire SignalR events into the components that care about them.
 *      Subscriptions stay live across navigation; component handlers
 *      defensively no-op when their DOM isn't currently mounted.
 *
 *   4. Start SignalR + initialize the navigation shell.
 *
 * The composition root is the only place that knows how the modules fit
 * together.
 */


// ---------------------------------------------------------------------------
// Imports
// ---------------------------------------------------------------------------

import { SignalRClient }        from './core/signalr-client.js';
import { ConnectionStatus }     from './core/connection-status.js';
import { initNavigation, registerPage } from './core/navigation.js';

import { initModalController, showConfirmModal } from './utils/modal-controller.js';
import { escapeHtml }           from './utils/dom.js';

import { PauseControl }         from './queue/pause-control.js';
import { LogViewer }            from './queue/log-viewer.js';
import { StopCancelDialog }     from './queue/stop-cancel-dialog.js';
import { QueueManager }         from './queue/queue-manager.js';

import { LibraryBrowser }       from './library/library-browser.js';
import { AnalyzeModal }         from './library/analyze-modal.js';

import { ClusterDashboard }     from './cluster/cluster-dashboard.js';
import { ClusterSettingsForm }  from './cluster/cluster-settings-form.js';
import { OverrideDialog }       from './cluster/override-dialog.js';

import { initAllChipInputs }    from './settings/chip-input.js';
import { initFolderPicker }     from './settings/folder-picker.js';
import { initSettingsTabs, applySettingsRoleVisibility } from './settings/settings-tabs.js';
import { restoreEncoderOptions, getEncoderOptions, retryRestoreEncoderOptionsIfNeeded } from './settings/encoder-form.js';
import { initPresets, describeVideoDefaults } from './settings/presets.js';
import { initAdvancedVideoEditor } from './settings/advanced-video.js';

import { AutoScanPanel }                                  from './settings/panels/auto-scan-panel.js';
import { initIntegrationsPanel,  loadIntegrationsPanel }  from './settings/panels/integrations-panel.js';
import { initNotificationsPanel, loadNotificationsPanel } from './settings/panels/notifications-panel.js';
import { initAuthPanel,          loadAuthPanel }          from './settings/panels/auth-panel.js';
import { initExclusionPanel,     loadExclusionPanel }     from './settings/panels/exclusion-panel.js';
import { initAdvancedPanel,      loadAdvancedPanel }      from './settings/panels/advanced-panel.js';
import { initNodeSyncPanel,      loadNodeSyncPanel }      from './settings/panels/node-sync-panel.js';
import { initSchedulingPanel,    loadSchedulingPanel }    from './settings/panels/scheduling-panel.js';
import { initNetworkingPanel }                             from './settings/panels/networking-panel.js';
import { initUpdatesPanel,       loadUpdatesPanel }       from './settings/panels/updates-panel.js';
import { UpdateNotice }                                   from './core/update-notice.js';
import { initMediaServerLoader, refreshMediaServerPanel,
         onMediaServerStateChanged }                       from './media-server/loader.js';

// Side-effect import: dashboard.js calls `registerPage('dashboard', ...)` at
// module load time so the navigation shell finds it when the user lands on
// (or navigates to) /dashboard.
import './dashboard/dashboard.js';
import './cluster-logs/cluster-logs.js';
import './health/library-health.js';
// The optional media server's pages and Settings pane load on demand (media-server/loader.js).


// ---------------------------------------------------------------------------
// Legacy globals
// ---------------------------------------------------------------------------

// Some razor partials still have inline `onclick="..."` handlers that expect
// these helpers on `window`. Expose them so we can finish the migration in
// smaller PRs without breaking production pages.
if (typeof window !== 'undefined') {
    window.escapeHtml       = escapeHtml;
    window.showConfirmModal = showConfirmModal;
}


// ---------------------------------------------------------------------------
// Bootstrap
// ---------------------------------------------------------------------------

document.addEventListener('DOMContentLoaded', () => {

    // The login page reuses the layout, but
    // the user isn't authenticated yet — no point connecting SignalR or
    // hitting the protected APIs. Bail out early so the login screen stays
    // quiet.
    const initialPage = document.getElementById('page-content')?.dataset.page;
    if (initialPage === 'login') return;

    // 1. Global shared controllers (live forever — owned by the layout).
    initModalController();

    const connectionStatus = new ConnectionStatus();
    const signalR          = new SignalRClient();


    // 2. Build shared components bottom-up.

    // Leaf components first.
    const logViewer    = new LogViewer();
    const pauseControl = new PauseControl();
    const updateNotice = new UpdateNotice();

    // AutoScanPanel and OverrideDialog form a small cycle — the override
    // dialog reads the panel's last-loaded config and calls back on save,
    // while the panel opens the dialog for per-folder overrides. We break
    // the cycle with an indirection box that the dialog reads lazily.
    const autoScanPanelRef = {};

    const nodeOverride = new OverrideDialog({
        getLastAutoScanConfig: () => autoScanPanelRef.current?._lastConfig ?? null,
        onFolderSaved:         () => autoScanPanelRef.current?.reload(),
    });

    const autoScan = new AutoScanPanel({
        nodeOverrideDialog: nodeOverride,
        onConfig: config => queueManager.setScanSummary(config),
    });
    autoScanPanelRef.current = autoScan;

    const clusterDashboard = new ClusterDashboard({
        nodeOverrideDialog:   nodeOverride,
        onClusterModeChanged: (enabled, role) => {
            queueManager.setClusterMode(enabled, role);
            applySettingsRoleVisibility(role);
        },
    });
    // Expose the dashboard so other scripts (e.g. Node Sync tab) can read the
    // current role without round-tripping through the config API.
    if (typeof window !== 'undefined') window.clusterDashboard = clusterDashboard;
    const clusterSettings = new ClusterSettingsForm({ dashboard: clusterDashboard });

    const stopCancelDialog = new StopCancelDialog(
        (id) => queueManager.stop(id),
        (id) => queueManager.cancel(id),
    );

    const queueManager  = new QueueManager({ stopCancelDialog, logViewer, pauseControl });
    const analyzeModal  = new AnalyzeModal();
    const library       = new LibraryBrowser({
        onWatchAdded:       () => autoScan.reload(),
        onAnalyzeRequested: (dirPath, recursive) => analyzeModal.open(dirPath, recursive),
    });


    // 3. Bind shared (non-page) DOM. These DOM nodes live in the layout/modals,
    //    so they exist on every page and are bound exactly once.
    pauseControl.init();
    library.init();
    analyzeModal.init();
    autoScan.init();
    clusterSettings.init();

    initAllChipInputs();
    initFolderPicker();
    initSettingsTabs();
    initIntegrationsPanel();
    initNotificationsPanel();
    initAuthPanel();
    initExclusionPanel();
    initAdvancedPanel();
    initNodeSyncPanel();
    initSchedulingPanel();
    initNetworkingPanel();
    initUpdatesPanel();
    initMediaServerLoader();
    initPresets();
    const refreshDefaults = () => queueManager.setPresetSummary(describeVideoDefaults());
    for (const event of ['snacks:settings-restored', 'snacks:settings-saved']) {
        document.addEventListener(event, e => {
            if (e.detail?.prefix === 'settings') refreshDefaults();
        });
    }
    document.addEventListener('snacks:advanced-video-profiles-changed', refreshDefaults);
    initAdvancedVideoEditor({
        readEncoderOptions: () => getEncoderOptions('settings', false),
    });


    // 4. Initial data loads (shared — not page-specific).
    restoreEncoderOptions('settings');
    autoScan.load();
    clusterDashboard.load();
    updateNotice.start();


    // 5. Settings modal shell.

    const settingsModal = document.getElementById('settingsModal');
    let settingsPanelsLoaded = false;

    document.getElementById('openSettingsBtn')?.addEventListener('click', () => {
        settingsModal.classList.add('open');
        autoScan.load();
        clusterSettings.load();

        // If the startup restore failed (auth redirect, transient 500), the
        // form still holds HTML defaults and auto-save is disarmed — retry
        // here so the user sees (and edits) their real settings.
        retryRestoreEncoderOptionsIfNeeded('settings');

        // Load the secondary panels lazily on first open — they each hit an
        // auth-gated endpoint and we don't want to 401 on initial page load.
        if (!settingsPanelsLoaded) {
            settingsPanelsLoaded = true;
            loadIntegrationsPanel();
            loadNotificationsPanel();
            loadAuthPanel();
            loadExclusionPanel();
            loadAdvancedPanel();
            loadNodeSyncPanel();
        }

        // Update status (versions, the master managing a worker) can change at any time.
        loadUpdatesPanel();

        // Scheduling panel reloads on every open so newly-joined nodes (and
        // any out-of-band schedule changes broadcast via SignalR) are
        // reflected without requiring a full page refresh.
        loadSchedulingPanel();

        // Media Server status (state, storage, database) changes independently
        // of the form — refresh it on every open as well (once its pane loaded).
        refreshMediaServerPanel();
    });

    // Closing the settings modal also closes the per-node override dialog,
    // since the override dialog is logically nested inside the settings UX.
    new MutationObserver(() => {
        if (!settingsModal.classList.contains('open')) nodeOverride.close();
    }).observe(settingsModal, { attributes: true, attributeFilter: ['class'] });

    // Auto-save encoder settings on changes in the main settings modal.
    // Excluded: every panel with its own save path (auto-scan, exclusions,
    // cluster, networking, scheduling, security, notifications, integrations,
    // the override dialog). Without these exclusions, typing in e.g. the
    // cluster secret or a Plex token fired a full encoder-settings POST per
    // keystroke.
    const NON_ENCODER_ID_PREFIXES = [
        'autoScan', 'exclusion', 'auth', 'cluster', 'manualNode',
        'notif', 'newNotif', 'plex', 'jellyfin', 'sonarr', 'radarr',
        'tvdb', 'tmdb', 'settingsNet', 'settingsScheduling', 'preset', 'advancedVideo',
        'mediaServer', 'updates',
    ];
    const isMainSettingsField = (e) =>
        e.target.closest('.tab-pane')
        && !NON_ENCODER_ID_PREFIXES.some((p) => e.target.id.startsWith(p))
        && !e.target.closest('#overrideDialog')
        && !e.target.closest('#advancedVideoWorkspace');

    // Debounce so typing "8000" into Target Bitrate doesn't live-apply the
    // intermediate "8" — the backend applies saved options to the NEXT
    // dispatched job immediately, so per-keystroke saves were genuinely
    // dangerous, not just chatty.
    let encoderSaveTimer = null;
    const scheduleEncoderSave = () => {
        clearTimeout(encoderSaveTimer);
        encoderSaveTimer = setTimeout(() => getEncoderOptions('settings'), 600);
    };

    settingsModal.addEventListener('change', (e) => {
        if (isMainSettingsField(e)) scheduleEncoderSave();
    });
    settingsModal.addEventListener('input', (e) => {
        if (isMainSettingsField(e)) scheduleEncoderSave();
    });

    // "Replace Original Files" deletes sources after each successful encode
    // and (like every encoder setting) applies the moment it's saved — the
    // single most destructive toggle in the app should not flip on silently.
    const replaceOriginalsToggle = document.getElementById('settingsDeleteOriginalFile');
    replaceOriginalsToggle?.addEventListener('change', async () => {
        if (!replaceOriginalsToggle.checked) return;

        // Revert BEFORE awaiting the dialog: the same change event already
        // scheduled a debounced auto-save, which would otherwise persist (and
        // immediately apply) the destructive setting while the dialog is still
        // open. With the box unchecked, that pending save persists `false`;
        // only an explicit confirm re-checks it and saves `true`.
        replaceOriginalsToggle.checked = false;

        const ok = await showConfirmModal(
            'Replace original files?',
            'After each successful encode, snacks will permanently delete the '
            + 'original file and move the encoded file into its place. '
            + 'Deleted originals cannot be recovered. Continue?',
            'Replace originals',
        );
        if (ok) {
            replaceOriginalsToggle.checked = true;
            scheduleEncoderSave();
        }
    });

    // The sidecar format dropdown is always visible so users can see the
    // option exists; it's disabled/dimmed until its enable checkbox is on.
    const sidecarToggle = document.getElementById('settingsExtractSubtitlesToSidecar');
    const sidecarWrap   = document.getElementById('settingsSidecarFormatWrapper');
    const sidecarSelect = document.getElementById('settingsSidecarSubtitleFormat');
    const sidecarOptions = document.getElementById('settingsSidecarOptionsWrapper');
    const syncSidecar = () => {
        const enabled = !!sidecarToggle?.checked;
        if (sidecarSelect) sidecarSelect.disabled = !enabled;
        if (sidecarWrap)   sidecarWrap.style.opacity = enabled ? '' : '0.55';
        sidecarOptions?.querySelectorAll('input, select').forEach(el => { el.disabled = !enabled; });
        if (sidecarOptions) sidecarOptions.style.opacity = enabled ? '' : '0.55';
    };
    sidecarToggle?.addEventListener('change', syncSidecar);
    setTimeout(syncSidecar, 200);

    // Output size range: dimmed and disabled until "Check Output Size" is on.
    const sizeCheckToggle = document.getElementById('settingsCheckOutputSize');
    const sizeRange       = document.getElementById('settingsOutputSizeRangeWrapper');
    const syncSizeRange = () => {
        const enabled = !!sizeCheckToggle?.checked;
        sizeRange?.querySelectorAll('input').forEach(el => { el.disabled = !enabled; });
        if (sizeRange) sizeRange.style.opacity = enabled ? '' : '0.55';
    };
    sizeCheckToggle?.addEventListener('change', syncSizeRange);
    setTimeout(syncSizeRange, 200);
    // The saved settings arrive asynchronously; re-sync when the settings open.
    document.getElementById('openSettingsBtn')?.addEventListener('click', () => { syncSidecar(); syncSizeRange(); });

    // WebM forces AV1 + Opus server-side; lock the codec select so the UI
    // doesn't claim H.265 while the encoder actually produces AV1.
    const formatSelect = document.getElementById('settingsFormat');
    const codecSelect  = document.getElementById('settingsCodec');
    const syncCodecForFormat = () => {
        const isWebm = formatSelect?.value === 'webm';
        if (!codecSelect) return;
        codecSelect.disabled = isWebm;
        codecSelect.title    = isWebm ? 'WebM always uses AV1 video + Opus audio.' : '';
        codecSelect.style.opacity = isWebm ? '0.55' : '';
    };
    formatSelect?.addEventListener('change', syncCodecForFormat);
    setTimeout(syncCodecForFormat, 200);

    // Mux Only mode never re-encodes video, which silently neuters the whole
    // Video tab — surface that on the tab itself instead of leaving users to
    // wonder why their downscale/tonemap settings do nothing.
    const encodingModeSelect = document.getElementById('settingsEncodingMode');
    const muxOnlyNotice      = document.getElementById('settingsVideoMuxOnlyNotice');
    const syncMuxOnlyNotice  = () => {
        muxOnlyNotice?.classList.toggle('d-none', encodingModeSelect?.value !== 'MuxOnly');
    };
    encodingModeSelect?.addEventListener('change', syncMuxOnlyNotice);
    setTimeout(syncMuxOnlyNotice, 200);

    // Re-sync the derived UI states whenever the modal opens — the async
    // settings restore may have landed after the startup setTimeout(200)s.
    document.getElementById('openSettingsBtn')?.addEventListener('click', () => {
        syncSidecar();
        syncCodecForFormat();
        syncMuxOnlyNotice();
    });


    // 6. Page lifecycle registration.
    //    The queue page binds its DOM the first time it mounts and idempotently
    //    rebinds on every subsequent mount — its DOM is fresh after each SPA
    //    swap. Live job state survives page changes.
    registerPage('queue', {
        mount: () => {
            applySettingsRoleVisibility(clusterDashboard.role);
            queueManager.init();
            queueManager.loadItems();
            // The cluster panel and node-mode banner DOM only exist on the
            // queue page. The dashboard module has the worker list cached
            // in memory from its initial load, so we just need to repaint
            // it into the freshly-mounted markup — no extra network call.
            clusterDashboard.redraw();
        },
        unmount: () => queueManager.unmount(),
    });


    // 7. Wire SignalR hub events.
    //    Subscriptions live for the whole session; component handlers no-op
    //    defensively when their DOM isn't currently mounted.

    signalR.onOpen(() => {
        connectionStatus.setConnected();
        queueManager.loadItems();
        clusterDashboard.load();
    });
    signalR.onClose(() => connectionStatus.setDisconnected());

    signalR.on('WorkItemAdded',     (wi)      => queueManager.addItem(wi));
    signalR.on('WorkItemUpdated',   (wi)      => {
        queueManager.updateItem(wi);
        // The dashboard self-card mirrors the master's own slot occupancy;
        // refresh it on local-job transitions so chips and per-job bars stay
        // in sync as encodes start, progress, and finish.
        clusterDashboard.onWorkItemUpdated?.(wi);
    });
    signalR.on('WorkItemRemoved',   (id)      => queueManager.removeItem(id));
    // Lightweight "the pending queue changed" signal — pending tiles are
    // DB-sourced, so the server pushes no per-item payload; we just refetch.
    signalR.on('QueueChanged',      ()        => queueManager.queueChanged());
    // Aggregate sweep progress (one event per directory chunk, never per file).
    // The queue page's throttled refresh keeps the pending count/tiles live
    // through a multi-hour first sweep without a 500k-event flood.
    signalR.on('ScanProgress',      ()        => queueManager.queueChanged());
    signalR.on('TranscodingLog',    (id, msg) => logViewer.appendLine(id, msg));

    signalR.on('AutoScanCompleted', (newFiles) => {
        showToast(
            `Auto-scan complete: ${newFiles} new file(s) found`,
            newFiles > 0 ? 'success' : 'info',
        );
        autoScan.reload();
    });

    signalR.on('HistoryCleared', () => {
        logViewer.clear();
        queueManager.reset();
    });

    signalR.on('WorkerConnected',      (node)   => clusterDashboard.onWorkerConnected(node));
    signalR.on('WorkerDisconnected',   (id)     => clusterDashboard.onWorkerDisconnected(id));
    signalR.on('WorkerUpdated',        (node)   => clusterDashboard.onWorkerUpdated(node));
    signalR.on('HardwareDetected',     ()       => clusterDashboard.onHardwareDetected());
    signalR.on('ClusterConfigChanged', (config) => clusterDashboard.onClusterConfigChanged(config));
    signalR.on('ClusterNodePaused',    (paused) => pauseControl.setFromRemote(paused));
    signalR.on('NodeSettingsChanged',  (config) => clusterDashboard.onNodeSettingsChanged?.(config));
    signalR.on('ClusterVersionsChanged', ()     => clusterDashboard.onVersionsChanged());

    // Optional media server toggled (here, in another tab, or by a cluster role
    // change): follow it in the nav menu, the Settings tab and the overview page.
    signalR.on('MediaServerStateChanged', (change) => {
        onMediaServerStateChanged(change);
        window.dispatchEvent(new CustomEvent('snacks:media-server-state', { detail: change }));
    });

    // Live library activity (scan progress, probing, catalog changes) for the
    // Media Server → Libraries page; throttled per library on the server.
    signalR.on('MediaServerLibraryStatus', (status) => {
        window.dispatchEvent(new CustomEvent('snacks:media-server-library', { detail: status }));
    });

    // Live matcher progress (matching, waiting, paused) for the Media Server →
    // Catalog & matching page; coalesced on the server.
    signalR.on('MediaServerCatalogStatus', (status) => {
        window.dispatchEvent(new CustomEvent('snacks:media-server-catalog', { detail: status }));
    });

    // Playback sessions started or ended (counts only) for the Media Server →
    // Now playing and History pages; coalesced on the server.
    signalR.on('MediaServerPlaybackStatus', (status) => {
        window.dispatchEvent(new CustomEvent('snacks:media-server-playback', { detail: status }));
    });

    // Dashboard listens for these via window events dispatched from main.js so
    // its module doesn't need to know about the SignalR client directly. This
    // keeps the dashboard a pure consumer of the page-content DOM.
    signalR.on('EncodeHistoryAdded',   () => window.dispatchEvent(new CustomEvent('snacks:encode-history-changed')));
    signalR.on('EncodeHistoryCleared', () => window.dispatchEvent(new CustomEvent('snacks:encode-history-changed')));

    signalR.start();


    // 8. Tab-visibility handling.
    //    iOS Safari suspends WebSockets when the tab is backgrounded; when
    //    it comes back we may need to reconnect and always need to resync
    //    the queue in case we missed updates.
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState !== 'visible') return;

        if (signalR.state() !== 'Connected') signalR.start();
        else                                 connectionStatus.setConnected();

        queueManager.loadItems();
    });


    // 9. SPA navigation. Mount the initial page and intercept future link clicks.
    initNavigation();


    // 10. Legacy inline-handler compatibility.
    window.transcodingManager = {
        getEncoderOptions,
        restoreSettings:         (p = 'settings') => restoreEncoderOptions(p),
        processCurrentDirectory: (recursive)      => library.processCurrentDirectory(recursive),
        loadDirectoryFiles:      (path)           => library.loadSubdirectories(path),
    };
});
