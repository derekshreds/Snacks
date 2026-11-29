/**
 * Encoding-override dialog shared between per-folder and per-node flows.
 *
 * The two contexts share a single DOM (ids prefixed with `ovr`) but drive
 * it from two different field lists:
 *
 *   - FOLDER_OVERRIDE_FIELDS: every field that takes effect when the
 *     override is baked into a dispatched job (master-local or worker).
 *   - NODE_OVERRIDE_FIELDS: strict subset — drops fields workers clobber
 *     (OutputDirectory, EncodeDirectory, DeleteOriginalFile) and master-
 *     scanner-only fields (Skip4K, SkipPercentAboveTarget).
 *
 * Fields with `data-context` attributes in Index.cshtml are hidden when
 * the current context doesn't list them, so the user only sees knobs that
 * will actually take effect.
 */

import { clusterApi, autoScanApi }                  from '../api.js';
import { escapeHtml }                               from '../utils/dom.js';
import { deviceDetail, deviceList, vendorOf }       from './hardware-cards.js';
import { openModal, closeModal, showConfirmModal }  from '../utils/modal-controller.js';
import { defaultBitrateForCodec }                   from '../settings/encoder-form.js';
import { initChipInput, getChipValues, setChipValues } from '../settings/chip-input.js';
import { getAdvancedVideoProfileChoices }           from '../settings/advanced-video.js';


// ---------------------------------------------------------------------------
// Constants
// ---------------------------------------------------------------------------

const MODAL_ID = 'overrideDialog';

/**
 * Folder-context fields. Mirrors what the main settings tabs expose. Nodes normally
 * auto-detect their own hardware, but HardwareAcceleration is overridable so a folder
 * can force software encoding — required for device profiles (e.g. iPod Classic), whose
 * Baseline/level flags only apply on software encoders. A vendor mismatch on a given
 * node falls back to software automatically (GetSoftwareFallbackEncoder).
 */
const FOLDER_OVERRIDE_FIELDS = Object.freeze({
    // General
    Format:                     'select',
    Codec:                      'select',
    HardwareAcceleration:       'select',
    TargetBitrate:              'number',
    StrictBitrate:              'bool',
    FourKBitrateMultiplier:     'select',
    Skip4K:                     'bool',
    SkipPercentAboveTarget:     'number',
    QueuePriority:              'number',
    DeleteOriginalFile:         'bool',
    RetryOnFail:                'bool',

    // Video pipeline
    DownscalePolicy:            'select',
    DownscaleTarget:            'select',
    FixedFrameSize:             'text',
    MaxFrameRate:               'number',
    FfmpegQualityPreset:        'select',
    VideoProfile:               'select',
    VideoLevel:                 'select',
    TonemapHdrToSdr:            'bool',
    RemoveBlackBorders:         'bool',

    // Audio
    PreserveOriginalAudio:      'bool',
    AudioOutputs:               'audioOutputs',
    KeepOriginalLanguage:       'bool',
    OriginalLanguageProvider:   'select',
    AudioLanguagesToKeep:       'languageList',

    // Subtitles
    ExtractSubtitlesToSidecar:    'bool',
    SidecarSubtitleFormat:        'select',
    ConvertImageSubtitlesToSrt:   'bool',
    PassThroughImageSubtitlesMkv: 'bool',
    SubtitleLanguagesToKeep:      'languageList',

    // Encoding mode
    EncodingMode:               'select',
    MuxStreams:                 'select',
});

/**
 * Node-context fields. Drops everything a worker overwrites on receipt
 * (OutputDirectory, EncodeDirectory, DeleteOriginalFile — handled at
 * ClusterNodeJobService.cs:347-349) and everything the master-side scanner
 * alone consults (Skip4K, SkipPercentAboveTarget).
 */
const NODE_OVERRIDE_FIELDS = Object.freeze({
    // General
    Format:                     'select',
    Codec:                      'select',
    TargetBitrate:              'number',
    StrictBitrate:              'bool',
    FourKBitrateMultiplier:     'select',
    RetryOnFail:                'bool',

    // Video pipeline
    DownscalePolicy:            'select',
    DownscaleTarget:            'select',
    FixedFrameSize:             'text',
    MaxFrameRate:               'number',
    FfmpegQualityPreset:        'select',
    VideoProfile:               'select',
    VideoLevel:                 'select',
    TonemapHdrToSdr:            'bool',
    RemoveBlackBorders:         'bool',

    // Audio
    PreserveOriginalAudio:      'bool',
    AudioOutputs:               'audioOutputs',
    KeepOriginalLanguage:       'bool',
    OriginalLanguageProvider:   'select',
    AudioLanguagesToKeep:       'languageList',

    // Subtitles
    ExtractSubtitlesToSidecar:    'bool',
    SidecarSubtitleFormat:        'select',
    ConvertImageSubtitlesToSrt:   'bool',
    PassThroughImageSubtitlesMkv: 'bool',
    SubtitleLanguagesToKeep:      'languageList',

    // Encoding mode
    EncodingMode:               'select',
    MuxStreams:                 'select',
});

/** Default values restored when a numeric override is toggled off. */
const NUMBER_DEFAULTS = Object.freeze({
    TargetBitrate:          '3500',
    FourKBitrateMultiplier: '4',
    SkipPercentAboveTarget: '20',
    QueuePriority:          '0',
    MaxFrameRate:           '0',
});


// ---------------------------------------------------------------------------
//  Audio-outputs row editor inside the override dialog. The override semantics
//  are full-replace (the C# Apply does `target.AudioOutputs = override.Clone()`),
//  so the dialog needs an editable list, not a single-control toggle.
//
//  Note: the row template lives inside the modal markup (`#ovrAudioOutputRowTemplate`
//  in _AppModals.cshtml) and the row container is `#ovrAudioOutputs`. These
//  helpers look up by hardcoded id rather than parameterized prefix because the
//  override dialog is a singleton, unlike the multi-instance form helpers.
// ---------------------------------------------------------------------------

const OVR_AUDIO_OUTPUTS_ROOT     = 'ovrAudioOutputs';
const OVR_AUDIO_OUTPUTS_TEMPLATE = 'ovrAudioOutputRowTemplate';
const OVR_AUDIO_OUTPUTS_ADD      = 'ovrAudioOutputsAdd';

function ovrAppendAudioRow(profile = {}) {
    const root = document.getElementById(OVR_AUDIO_OUTPUTS_ROOT);
    const tpl  = document.getElementById(OVR_AUDIO_OUTPUTS_TEMPLATE);
    if (!root || !tpl) return;

    const row       = tpl.content.firstElementChild.cloneNode(true);
    const codecSel  = row.querySelector('[data-field="Codec"]');
    const layoutSel = row.querySelector('[data-field="Layout"]');
    const bitrateIn = row.querySelector('[data-field="BitrateKbps"]');
    const sampleRateSel = row.querySelector('[data-field="SampleRateHz"]');

    if (profile.Codec)  codecSel.value  = profile.Codec;
    if (profile.Layout) layoutSel.value = profile.Layout;
    if (profile.SampleRateHz != null) sampleRateSel.value = String(profile.SampleRateHz);
    bitrateIn.value = (profile.BitrateKbps && profile.BitrateKbps > 0)
        ? profile.BitrateKbps
        : defaultBitrateForCodec(codecSel.value);

    bitrateIn.dataset.lastDefault = bitrateIn.value;
    codecSel.addEventListener('change', () => {
        const next = defaultBitrateForCodec(codecSel.value);
        if (bitrateIn.value === bitrateIn.dataset.lastDefault || bitrateIn.value === '' || bitrateIn.value === '0') {
            bitrateIn.value = next;
        }
        bitrateIn.dataset.lastDefault = next;
    });

    // The override dialog has its own save flow (the Save button at the bottom),
    // so we don't need to dispatch a change event here — but keeping the row
    // structure pure DOM lets the operator preview the rows before committing.
    row.querySelector('[data-audio-output-remove]').addEventListener('click', () => row.remove());
    root.appendChild(row);
}

function ovrSetAudioOutputs(profiles) {
    const root = document.getElementById(OVR_AUDIO_OUTPUTS_ROOT);
    if (!root) return;
    root.replaceChildren();
    for (const p of (profiles || [])) {
        ovrAppendAudioRow({
            Codec:       p.Codec       ?? p.codec,
            Layout:      p.Layout      ?? p.layout,
            BitrateKbps: p.BitrateKbps ?? p.bitrateKbps ?? 0,
            SampleRateHz: p.SampleRateHz ?? p.sampleRateHz ?? 0,
        });
    }
}

function ovrReadAudioOutputs() {
    const root = document.getElementById(OVR_AUDIO_OUTPUTS_ROOT);
    if (!root) return [];
    return Array.from(root.querySelectorAll('[data-audio-output-row]')).map(row => ({
        Codec:       row.querySelector('[data-field="Codec"]')?.value       ?? 'aac',
        Layout:      row.querySelector('[data-field="Layout"]')?.value      ?? 'Source',
        BitrateKbps: parseInt(row.querySelector('[data-field="BitrateKbps"]')?.value, 10) || 0,
        SampleRateHz: parseInt(row.querySelector('[data-field="SampleRateHz"]')?.value, 10) || 0,
    }));
}

function ovrSetAudioOutputsEnabled(enabled) {
    const root = document.getElementById(OVR_AUDIO_OUTPUTS_ROOT);
    const add  = document.getElementById(OVR_AUDIO_OUTPUTS_ADD);
    if (root) {
        root.style.opacity       = enabled ? '1' : '0.5';
        root.style.pointerEvents = enabled ? 'auto' : 'none';
    }
    if (add) add.disabled = !enabled;
}


// ---------------------------------------------------------------------------
// OverrideDialog
// ---------------------------------------------------------------------------

export class OverrideDialog {

    /**
     * @param {object} deps
     * @param {() => { directories?: Array }|null} deps.getLastAutoScanConfig
     *        Returns a snapshot of the current auto-scan config for folder
     *        lookups. Called lazily to break the cycle with AutoScanPanel.
     * @param {() => void} deps.onFolderSaved
     *        Invoked after folder overrides are saved/reset so the auto-scan
     *        panel can refresh.
     */
    constructor({ getLastAutoScanConfig, onFolderSaved }) {
        this._getLastAutoScan = getLastAutoScanConfig;
        this._onFolderSaved   = onFolderSaved ?? (() => {});
        this._activeFields    = FOLDER_OVERRIDE_FIELDS;   // set per-open
        document.addEventListener('snacks:advanced-video-profiles-changed', () =>
            this._refreshFolderProfileChoices());
    }

    /** Closes the dialog if it is currently open. */
    close() {
        closeModal(MODAL_ID);
    }


    // ---- Node settings ----

    /**
     * Opens the dialog in per-node mode.
     *
     * In master mode this edits the master's NodeSettings entry for the
     * remote node; in standalone mode the same dialog edits the local
     * machine's NodeSettings entry — only the Hardware Concurrency
     * section is shown there since 4K dispatch rules and encoding
     * overrides only fire during cluster dispatch (which standalone
     * doesn't run).
     *
     * @param {string} nodeId
     * @param {string} hostname Displayed in the title.
     * @param {{standalone?: boolean}} [opts]
     */
    async openNode(nodeId, hostname, opts = {}) {
        const policySection = document.getElementById('overrideAdvancedVideoPolicy');
        if (policySection) policySection.style.display = 'none';
        const standalone = opts.standalone === true;
        this._activeFields = NODE_OVERRIDE_FIELDS;
        this._applyContextVisibility('node');
        this._resetForm();

        document.getElementById('nodeOnly4K').checked    = false;
        document.getElementById('nodeExclude4K').checked = false;

        let savedDeviceSettings = {};
        let savedAccept         = null;

        try {
            const config = await clusterApi.getNodeSettings();
            const ns     = config.nodes?.[nodeId];

            if (ns) {
                document.getElementById('nodeOnly4K').checked    = ns.only4K    || false;
                document.getElementById('nodeExclude4K').checked = ns.exclude4K || false;
                if (ns.encodingOverrides) this._populateForm(ns.encodingOverrides);
                if (ns.deviceSettings) savedDeviceSettings = ns.deviceSettings;
                if (typeof ns.acceptPlaybackChunks === 'boolean') savedAccept = ns.acceptPlaybackChunks;
            }
        } catch (err) {
            console.error('Failed to load node settings', err);
        }

        // Resolve the node's detected hardware devices and render the per-device
        // editor. The device list lives on the live cluster status, not in
        // node-settings (which only stores user overrides).
        let loaded = { devices: [], playback: null, self: true };
        try {
            loaded = await this._loadNodeDevices(nodeId);
        } catch (err) {
            console.error('Failed to load node devices', err);
        }
        this._renderPlaybackSwitch(!loaded.self, savedAccept, loaded.playback);
        this._renderDeviceList(loaded.devices, savedDeviceSettings, loaded.playback);

        this._initToggles();

        // 4K dispatch rules are mutually exclusive.
        const only4K = document.getElementById('nodeOnly4K');
        const excl4K = document.getElementById('nodeExclude4K');
        only4K.onchange = () => { if (only4K.checked) excl4K.checked = false; };
        excl4K.onchange = () => { if (excl4K.checked) only4K.checked = false; };

        const titleHtml = standalone
            ? `<i class="fas fa-microchip me-2"></i>Hardware Settings: ${escapeHtml(hostname)}`
            : `<i class="fas fa-server me-2"></i>Node Settings: ${escapeHtml(hostname)}`;

        this._open(
            titleHtml,
            { showNodeRules: !standalone, showHardware: true, showEncoding: !standalone },
            () => this._saveNode(nodeId, { standalone }),
            () => this._deleteNode(nodeId, { standalone }),
        );
    }

    /**
     * Persists the current form state as the per-node override for `nodeId`.
     *
     * Encoding overrides are only saved when at least one field has a
     * non-null value — an all-null payload would just thrash the server
     * without changing behavior. Hardware concurrency entries persist
     * even at their defaults, since the user may have explicitly chosen
     * "use the detected default" by leaving the slot count alone.
     *
     * @param {string} nodeId
     */
    async _saveNode(nodeId, opts = {}) {
        const standalone     = opts.standalone === true;
        const invalid        = this._validateDevices();
        if (invalid) {
            showToast(invalid, 'warning');
            return;
        }
        const overrides      = standalone ? {} : this._readForm();
        const deviceSettings = this._readDeviceSettings();

        // Only what this dialog shows is sent: the server merges it into the stored entry, so the schedule,
        // display name and shared-storage opt-out (edited elsewhere) stay as they are.
        const settings = {
            nodeId,
            deviceSettings: Object.keys(deviceSettings).length > 0 ? deviceSettings : null,
        };
        if (!standalone) {
            settings.only4K            = document.getElementById('nodeOnly4K').checked    ? true : null;
            settings.exclude4K         = document.getElementById('nodeExclude4K').checked ? true : null;
            settings.encodingOverrides = Object.values(overrides).some(v => v !== null) ? overrides : null;
        }
        if (document.getElementById('nodeAcceptPlaybackChunks')?.dataset.shown === '1')
            settings.acceptPlaybackChunks = this._readPlaybackSwitch();

        try {
            await clusterApi.saveNodeSettings(settings);
            showToast('Node settings saved', 'success');
            this.close();
        } catch (err) {
            showToast('Error saving node settings: ' + err.message, 'danger');
        }
    }

    /**
     * Looks up the detected hardware devices for a node, and what it
     * advertises for playback chunks (its own switch and per-device numbers,
     * shown until the master sets its own).
     *
     * Master-side workers report devices on `selfCapabilities`; remote nodes
     * carry them under `node.capabilities.devices`. We check both so a user
     * can edit settings for any node from any other instance. The synthetic
     * `music` slot is not a device anyone tunes here.
     *
     * @param {string} nodeId
     * @returns {Promise<{devices: Array, playback: object|null, self: boolean}>}
     */
    async _loadNodeDevices(nodeId) {
        const status = await clusterApi.getStatus();
        const self   = status?.nodeId === nodeId;
        const caps   = self ? status.selfCapabilities
                            : (status?.nodes || []).find(n => n.nodeId === nodeId)?.capabilities;
        // This machine advertises nothing: its streams per device are what its media server books now.
        const own = self && Array.isArray(status?.playbackSlots)
            ? status.playbackSlots.find(u => u.nodeId === nodeId)
            : null;
        const playback = self
            ? (own ? { acceptsChunks: true, devices: (own.devices || []).map(d => ({ deviceId: d.deviceId, maxConcurrency: d.capacity })) } : null)
            : caps?.playback || null;
        return {
            devices:  deviceList(caps).filter(d => d.deviceId !== 'music'),
            playback,
            self,
        };
    }

    /**
     * The node-level "Accept playback chunks" switch — remote nodes only (this
     * machine's own streams follow the media server's settings). Shows the
     * master's saved choice, else what the node runs with now.
     *
     * @param {boolean} show
     * @param {boolean|null} saved      The master's saved value, null = not set.
     * @param {object|null}  playback   The node's playback advertisement.
     */
    _renderPlaybackSwitch(show, saved, playback) {
        const row   = document.getElementById('nodePlaybackChunksRow');
        const input = document.getElementById('nodeAcceptPlaybackChunks');
        if (!row || !input) return;
        row.style.display = show ? '' : 'none';
        const current = !!playback?.acceptsChunks;
        input.checked = saved ?? current;
        input.dataset.shown  = show ? '1' : '0';
        input.dataset.saved  = saved === null ? '' : String(saved);
        input.dataset.initial = String(input.checked);
    }

    /** The switch as saved: null while untouched and never set (the node keeps its own). */
    _readPlaybackSwitch() {
        const input = document.getElementById('nodeAcceptPlaybackChunks');
        if (!input || input.dataset.shown !== '1') return null;
        const changed = String(input.checked) !== input.dataset.initial;
        return changed || input.dataset.saved !== '' ? input.checked : null;
    }

    /**
     * Paints one row per detected device (each GPU and the CPU) with an
     * enable toggle and its three numbers: Max encodes (everything it runs at
     * once), Library jobs and Streams. Saved values win; a field never set
     * shows its default — library jobs the device's own, streams what the
     * node runs with (3 on a GPU, 1 on the CPU), Max encodes the hardware
     * session limit when known (NVIDIA 5), else one more than its library
     * jobs and at least its streams — and follows the other two until edited.
     * The CPU always runs one library job at a time.
     *
     * @param {Array<{deviceId: string, displayName: string, defaultConcurrency: number, supportedCodecs: string[]}>} devices
     * @param {Object<string, {enabled?: boolean, maxConcurrency?: number, maxEncodes?: number, streams?: number}>} saved
     * @param {object|null} playback  The node's playback advertisement (its own streams and session limits).
     */
    _renderDeviceList(devices, saved, playback = null) {
        const container = document.getElementById('nodeDeviceList');
        if (!container) return;

        if (!devices || devices.length === 0) {
            container.innerHTML = '<div class="text-muted small"><em>No devices reported. Run an encode or refresh to populate.</em></div>';
            return;
        }

        const advertised = id => (playback?.devices || []).find(p => p.deviceId === id) || null;
        const isInt      = v => Number.isInteger(v);

        container.innerHTML = devices.map(d => {
            // A card without its own entry inherits its vendor's (saved before cards existed);
            // saving writes per-card entries, so the inherited values carry over.
            const cur      = saved?.[d.deviceId] || saved?.[vendorOf(d.deviceId)] || {};
            const cpu      = d.deviceId === 'cpu';
            const enabled  = cur.enabled !== false;            // default: enabled
            const own      = advertised(d.deviceId);
            const libDef   = cpu ? 1 : (isInt(d.defaultConcurrency) ? d.defaultConcurrency : 1);
            const lib      = cpu ? 1 : (cur.maxConcurrency ?? libDef);
            const strDef   = isInt(own?.maxConcurrency) ? own.maxConcurrency : (cpu ? 1 : 3);
            const session  = isInt(own?.maxSessions) ? own.maxSessions : (vendorOf(d.deviceId) === 'nvidia' ? 5 : null);
            const codecs   = (d.supportedCodecs || []).join(', ').toUpperCase() || '—';
            const detail   = deviceDetail(d);
            const id       = escapeHtml(d.deviceId);
            const field    = (cls, label, value, attrs) => `
                    <div class="hw-device-field" style="width: 92px;">
                        <label class="small text-muted mb-1 text-nowrap" for="dev_${cls}_${id}">${label}</label>
                        <input class="form-control form-control-sm device-${cls}" type="number" id="dev_${cls}_${id}" value="${value ?? ''}" ${attrs}>
                    </div>`;

            return `
                <div class="hw-device-row mb-2 p-2 border rounded" data-device-id="${id}"
                     data-session-limit="${session ?? ''}" data-streams-default="${strDef}">
                    <div class="d-flex align-items-center flex-wrap gap-2">
                        <div class="form-check form-switch me-1" style="${cpu ? 'visibility:hidden;' : ''}">
                            <input class="form-check-input device-enabled" type="checkbox" id="dev_en_${id}" ${enabled ? 'checked' : ''}
                                   ${cpu ? 'disabled tabindex="-1" aria-hidden="true"' : `aria-label="Use ${escapeHtml(d.displayName || d.deviceId)}"`}>
                        </div>
                        <div class="flex-grow-1" style="min-width: 160px; flex-basis: 160px;">
                            <div class="fw-bold" style="overflow:hidden; text-overflow:ellipsis; white-space:nowrap;">
                                ${escapeHtml(d.displayName || d.deviceId)}
                            </div>
                            <small class="text-muted">${detail ? `${escapeHtml(detail)} — ` : ''}Codecs: ${escapeHtml(codecs)}</small>
                        </div>
                        <div class="d-flex gap-2">
                            ${field('total', 'Max encodes', cur.maxEncodes, `min="1" max="64" data-pinned="${isInt(cur.maxEncodes) ? '1' : '0'}"`)}
                            ${field('max', 'Library jobs', lib, cpu
                                ? 'disabled title="The CPU runs one library job at a time"'
                                : `min="0" max="16" data-default-concurrency="${libDef}" data-had-override="${isInt(cur.maxConcurrency) ? '1' : '0'}"`)}
                            ${field('streams', 'Streams', cur.streams, `min="0" max="32" data-pinned="${isInt(cur.streams) ? '1' : '0'}"`)}
                        </div>
                    </div>
                    <div class="small text-danger mt-1 device-error" role="alert" style="display:none;"></div>
                </div>`;
        }).join('');

        container.querySelectorAll('.hw-device-row').forEach(row => {
            for (const cls of ['total', 'max', 'streams']) {
                const input = row.querySelector(`.device-${cls}`);
                input?.addEventListener('input', () => {
                    if (cls !== 'max') input.dataset.pinned = input.value === '' ? '0' : '1';
                    this._refreshDeviceRow(row);
                });
            }
            this._refreshDeviceRow(row);
        });
    }

    /**
     * Fills a row's fields the user has not set from the others (Max encodes
     * follows Library jobs and Streams; Streams never shows above a set Max
     * encodes) and shows whether its numbers fit: Library jobs and Streams
     * each at most Max encodes.
     *
     * @param {HTMLElement} row
     * @returns {string|null} Why the row's numbers do not fit, or null.
     */
    _refreshDeviceRow(row) {
        const total   = row.querySelector('.device-total');
        const library = row.querySelector('.device-max');
        const streams = row.querySelector('.device-streams');
        const num     = el => (el && el.value !== '' ? parseInt(el.value, 10) : NaN);

        const B = num(library);
        let   P = streams.dataset.pinned === '1' ? num(streams) : parseInt(row.dataset.streamsDefault, 10);
        if (total.dataset.pinned === '1') {
            if (streams.dataset.pinned !== '1' && Number.isInteger(num(total))) P = Math.min(P, num(total));
        }
        if (streams.dataset.pinned !== '1') streams.value = Number.isInteger(P) ? P : '';
        if (total.dataset.pinned !== '1') {
            const session = parseInt(row.dataset.sessionLimit, 10);
            total.value = Number.isInteger(session) ? session : Math.max((Number.isInteger(B) ? B : 0) + 1, Number.isInteger(P) ? P : 0);
        }

        const T = num(total);
        const name = row.querySelector('.fw-bold')?.textContent.trim() || row.dataset.deviceId;
        let problem = null;
        if (!Number.isInteger(T) || T < 1 || T > 64) problem = 'Max encodes must be 1–64.';
        else if (!Number.isInteger(B) || B < 0) problem = 'Library jobs must be 0 or more.';
        else if (!Number.isInteger(num(streams)) || num(streams) < 0 || num(streams) > 32) problem = 'Streams must be 0–32.';
        else if (B > T) problem = 'Library jobs can\'t be more than Max encodes.';
        else if (num(streams) > T) problem = 'Streams can\'t be more than Max encodes.';

        const error = row.querySelector('.device-error');
        if (error) {
            error.textContent   = problem || '';
            error.style.display = problem ? '' : 'none';
        }
        for (const input of [total, library, streams])
            input?.classList.toggle('is-invalid', !!problem && input === (problem.startsWith('Library') ? library : problem.startsWith('Streams') ? streams : total));
        return problem ? `${name}: ${problem}` : null;
    }

    /** Why the device numbers can't be saved (the first row that does not fit), or null. */
    _validateDevices() {
        const container = document.getElementById('nodeDeviceList');
        if (!container) return null;
        for (const row of container.querySelectorAll('.hw-device-row')) {
            const problem = this._refreshDeviceRow(row);
            if (problem) return problem;
        }
        return null;
    }

    /**
     * Reads the device-list form state back into a server-shaped
     * `deviceSettings` object. Only emits an entry when the user has made
     * a non-default choice (disabled the device, set a non-default library
     * job count, or set Max encodes or Streams) — keeps the persisted file
     * from ballooning with no-ops, and leaves every number the user never set
     * to the node's own value or the default.
     *
     * @returns {Object<string, {enabled: boolean, maxConcurrency: number|null, maxEncodes: number|null, streams: number|null}>}
     */
    _readDeviceSettings() {
        const result    = {};
        const container = document.getElementById('nodeDeviceList');
        if (!container) return result;

        container.querySelectorAll('[data-device-id]').forEach(row => {
            const deviceId = row.dataset.deviceId;
            const enabled  = row.querySelector('.device-enabled')?.checked ?? true;
            const maxInput = row.querySelector('.device-max');
            const maxRaw   = maxInput?.value;
            const max      = maxRaw === '' || maxRaw == null ? null : parseInt(maxRaw, 10);

            // Only persist when the user diverged from defaults. The slot input
            // is PRE-FILLED with the device default, so "has any integer ≥ 0"
            // was always true — every save pinned every device to that day's
            // default, permanently shadowing future worker-reported changes.
            // Compare against the rendered default instead — but an EXISTING
            // explicit pin stays pinned even when its value matches today's
            // default (the user pinned it on purpose; Reset to Defaults is the
            // way to unpin). The CPU's library jobs are fixed.
            const defaultMax  = parseInt(maxInput?.dataset.defaultConcurrency ?? '', 10);
            const hadOverride = maxInput?.dataset.hadOverride === '1';
            const maxValid    = !maxInput?.disabled && Number.isInteger(max) && max >= 0;
            const maxDiverged = maxValid && (!Number.isInteger(defaultMax) || max !== defaultMax);
            const pinMax      = maxValid && (maxDiverged || hadOverride);

            const pinned = cls => {
                const input = row.querySelector(`.device-${cls}`);
                const value = input && input.value !== '' ? parseInt(input.value, 10) : NaN;
                return input?.dataset.pinned === '1' && Number.isInteger(value) ? value : null;
            };
            const maxEncodes = pinned('total');
            const streams    = pinned('streams');
            if (!enabled || pinMax || maxEncodes !== null || streams !== null)
                result[deviceId] = { enabled, maxConcurrency: pinMax ? max : null, maxEncodes, streams };
        });
        return result;
    }

    /**
     * The settings this dialog owns, all cleared: sent through the server's
     * merge, they reset exactly what the dialog shows and nothing else (the
     * schedule, display name and shared-storage opt-out are kept).
     *
     * @param {string} nodeId
     * @param {{standalone?: boolean}} [opts]
     * @returns {object}
     */
    static resetPayload(nodeId, opts = {}) {
        const payload = { nodeId, deviceSettings: null };
        if (opts.standalone !== true) {
            Object.assign(payload, { only4K: null, exclude4K: null, encodingOverrides: null, acceptPlaybackChunks: null });
        }
        return payload;
    }

    /**
     * Resets what this dialog shows (devices, the playback switch, 4K rules,
     * encoding overrides) back to defaults on the server.
     *
     * @param {string} nodeId
     * @param {{standalone?: boolean}} [opts]
     */
    async _deleteNode(nodeId, opts = {}) {
        // One click used to wipe every override for the node with no warning —
        // far less destructive actions (clear scan history) already confirm.
        const ok = await showConfirmModal(
            'Reset node settings?',
            opts.standalone === true
                ? 'This machine\'s hardware device numbers go back to their defaults. Continue?'
                : 'This node\'s hardware device numbers, Accept playback chunks, 4K rules and encoder settings go back to '
                  + 'their defaults. Its schedule is kept. Continue?',
            'Reset to defaults',
        );
        if (!ok) return;

        try {
            await clusterApi.saveNodeSettings(OverrideDialog.resetPayload(nodeId, opts));
            showToast('Node settings reset to defaults', 'success');
            this.close();
        } catch (err) {
            showToast('Error resetting node settings: ' + err.message, 'danger');
        }
    }


    // ---- Folder settings ----

    /**
     * Opens the dialog in per-folder mode, seeding existing overrides from
     * the auto-scan panel's cached config when available.
     *
     * @param {string} path
     */
    openFolder(path) {
        this._activeFields = FOLDER_OVERRIDE_FIELDS;
        this._applyContextVisibility('folder');
        this._resetForm();

        const policySection = document.getElementById('overrideAdvancedVideoPolicy');
        if (policySection) policySection.style.display = '';
        const policySelect = document.getElementById('ovrAdvancedVideoPolicy');
        if (policySelect) policySelect.value = 'Inherit';
        this._refreshFolderProfileChoices(null);

        const config = this._getLastAutoScan?.();
        if (config?.directories) {
            const folder = config.directories.find(d =>
                (typeof d === 'string' ? d : d.path) === path);

            if (folder && typeof folder === 'object' && folder.encodingOverrides) {
                this._populateForm(folder.encodingOverrides);
                const policy = folder.encodingOverrides.advancedVideoPolicy ?? 'Inherit';
                if (policySelect) policySelect.value = policy;
                this._refreshFolderProfileChoices(folder.encodingOverrides.advancedVideoProfileId ?? null);
            }
        }

        if (policySelect) policySelect.onchange = () => this._refreshFolderProfileChoices();

        this._initToggles();

        const displayName = path.split(/[/\\]/).filter(Boolean).pop() || path;
        this._open(
            `<i class="fas fa-folder-open me-2"></i>Folder Settings: ${escapeHtml(displayName)}`,
            false,
            () => this._saveFolder(path),
            () => this._resetFolder(path),
        );
    }

    /**
     * Persists the current form state as per-folder overrides for `path`.
     *
     * An all-null payload is translated to a clear (`null`) so the server
     * drops the override entirely rather than storing a no-op record.
     *
     * @param {string} path
     */
    async _saveFolder(path) {
        const overrides    = this._readForm();
        const policy = document.getElementById('ovrAdvancedVideoPolicy')?.value ?? 'Inherit';
        const selectedProfile = document.getElementById('ovrAdvancedVideoProfileId')?.value || null;
        if (policy === 'Profile' && !selectedProfile) {
            if (typeof showToast === 'function') showToast('Select a global Advanced Video profile for this folder.', 'warning');
            return;
        }
        overrides.advancedVideoPolicy = policy === 'Inherit' ? null : policy;
        overrides.advancedVideoProfileId = policy === 'Profile'
            ? selectedProfile
            : null;
        const hasOverrides = Object.values(overrides).some(v => v !== null);

        try {
            await clusterApi.saveFolderSettings(path, hasOverrides ? overrides : null);
            showToast('Folder settings saved', 'success');
            this.close();
            this._onFolderSaved();
        } catch (err) {
            showToast('Error saving folder settings: ' + err.message, 'danger');
        }
    }

    /**
     * Clears all overrides for `path`.
     *
     * @param {string} path
     */
    async _resetFolder(path) {
        const ok = await showConfirmModal(
            'Reset folder settings?',
            'All encoding overrides for this folder will be deleted and files under it '
            + 'will use the global settings. Continue?',
            'Reset to defaults',
        );
        if (!ok) return;

        try {
            await clusterApi.saveFolderSettings(path, null);
            showToast('Folder settings reset to defaults', 'success');
            this.close();
            this._onFolderSaved();
        } catch (err) {
            showToast('Error resetting folder settings: ' + err.message, 'danger');
        }
    }

    /** Rebuilds the folder's global-profile selector without maintaining a second catalog. */
    _refreshFolderProfileChoices(selectedId = undefined) {
        const policy = document.getElementById('ovrAdvancedVideoPolicy');
        const select = document.getElementById('ovrAdvancedVideoProfileId');
        if (!select) return;

        const selected = selectedId === undefined ? select.value : (selectedId ?? '');
        const profiles = getAdvancedVideoProfileChoices();
        select.innerHTML = '<option value="">Select a global profile…</option>'
            + profiles.map(profile => `<option value="${escapeHtml(profile.id)}">${escapeHtml(profile.name)}</option>`).join('');
        if (profiles.some(profile => String(profile.id) === String(selected))) select.value = selected;
        select.disabled = policy?.value !== 'Profile';
    }


    // ---- Shared form plumbing ----

    /**
     * Toggles visibility of each field wrapper based on its `data-context`
     * attribute. Wrappers marked for a context different from the active
     * one are hidden so the user only sees knobs that will actually take
     * effect.
     *
     * @param {'folder'|'node'} context
     */
    _applyContextVisibility(context) {
        document.querySelectorAll('#overrideFields [data-context]').forEach(el => {
            const contexts = (el.dataset.context || '').split(',').map(s => s.trim());
            el.style.display = contexts.includes(context) ? '' : 'none';
        });
    }

    /**
     * Mutates the modal chrome and opens it. Called by both `openNode` and
     * `openFolder` after they populate the form.
     *
     * @param {string}   titleHtml      Already-escaped title HTML.
     * @param {boolean}  showNodeRules  Whether to show the 4K dispatch block.
     * @param {Function} onSave         Save-button handler.
     * @param {Function} onReset        Reset-button handler.
     */
    _open(titleHtml, sections, onSave, onReset) {
        // Backward-compat: a boolean second arg means "show 4K node rules"
        // (folder vs node distinction). The new shape is an object naming
        // each toggleable section.
        const cfg = typeof sections === 'boolean'
            ? { showNodeRules: sections, showHardware: false, showEncoding: true }
            : { showNodeRules: false, showHardware: false, showEncoding: true, ...sections };

        document.getElementById('overrideDialogTitle').innerHTML  = titleHtml;
        document.getElementById('overrideNodeRules').style.display = cfg.showNodeRules ? '' : 'none';
        const hwSection = document.getElementById('overrideHardwareConcurrency');
        if (hwSection) hwSection.style.display = cfg.showHardware ? '' : 'none';
        const encHeader = document.getElementById('overrideEncodingHeader');
        const encFields = document.getElementById('overrideFields');
        if (encHeader) encHeader.style.display = cfg.showEncoding ? '' : 'none';
        if (encFields) encFields.style.display = cfg.showEncoding ? '' : 'none';

        // Replace save/reset buttons so each invocation gets clean handlers.
        const rewire = [
            ['overrideDialogSave',  onSave],
            ['overrideDialogReset', onReset],
        ];
        for (const [id, handler] of rewire) {
            const btn   = document.getElementById(id);
            const clone = btn.cloneNode(true);
            btn.replaceWith(clone);
            clone.addEventListener('click', handler);
        }

        // Initialise the chip-input widgets for any languageList fields in the active
        // context. Idempotent: subsequent opens are a no-op for already-inited roots.
        for (const [field, type] of Object.entries(this._activeFields)) {
            if (type !== 'languageList') continue;
            const root = document.getElementById(`ovr${field}`);
            if (root) initChipInput(root);
        }

        openModal(MODAL_ID);
    }

    /**
     * Wires each field's toggle so unchecking it disables (and blanks) the
     * corresponding value input. Only wires fields in the active context.
     */
    _initToggles() {
        // The "+ Add output" button is bound once per dialog open — it isn't a per-field
        // toggle so it lives outside the loop below.
        const addBtn = document.getElementById(OVR_AUDIO_OUTPUTS_ADD);
        if (addBtn && addBtn.dataset.bound !== '1') {
            addBtn.dataset.bound = '1';
            addBtn.addEventListener('click', () => ovrAppendAudioRow());
        }

        for (const [field, type] of Object.entries(this._activeFields)) {
            const toggle = document.getElementById(`ovr_${field}`);
            if (!toggle) continue;
            toggle.onchange = () => {
                if (type === 'audioOutputs') {
                    // List-typed field: enable/disable the row container + add button
                    // rather than a single input.
                    ovrSetAudioOutputsEnabled(toggle.checked);
                    if (!toggle.checked) ovrSetAudioOutputs([]);
                    return;
                }
                if (type === 'languageList') {
                    // Chip-input language list. Greyed-out + pointer-events:none mirrors
                    // how AudioOutputs handles the disabled state.
                    const root = document.getElementById(`ovr${field}`);
                    if (root) {
                        root.style.opacity = toggle.checked ? '' : '0.5';
                        root.style.pointerEvents = toggle.checked ? '' : 'none';
                    }
                    if (!toggle.checked) setChipValues(`ovr${field}`, []);
                    return;
                }

                const el = document.getElementById(`ovr${field}`);
                if (!el) return;

                el.disabled = !toggle.checked;

                if (!toggle.checked) {
                    if      (type === 'bool')   el.checked = false;
                    else if (type === 'number') el.value   = NUMBER_DEFAULTS[field] || '0';
                    else                        el.selectedIndex = 0;
                }
            };
        }
    }

    /**
     * Clears every field in the override form back to its default, disabled state.
     */
    _resetForm() {
        for (const [field, type] of Object.entries(this._activeFields)) {
            const toggle = document.getElementById(`ovr_${field}`);
            if (toggle) toggle.checked = false;

            if (type === 'audioOutputs') {
                ovrSetAudioOutputs([]);
                ovrSetAudioOutputsEnabled(false);
                continue;
            }
            if (type === 'languageList') {
                setChipValues(`ovr${field}`, []);
                const root = document.getElementById(`ovr${field}`);
                if (root) {
                    root.style.opacity = '0.5';
                    root.style.pointerEvents = 'none';
                }
                continue;
            }

            const el = document.getElementById(`ovr${field}`);
            if (!el) continue;

            el.disabled = true;
            if      (type === 'bool')   el.checked = false;
            else if (type === 'number') el.value   = NUMBER_DEFAULTS[field] || '0';
            else                        el.selectedIndex = 0;
        }
    }

    /**
     * Populates the form from a server-side overrides object. Server keys
     * are camelCased versions of our PascalCase field names.
     *
     * @param {object} overrides
     */
    _populateForm(overrides) {
        for (const [field, type] of Object.entries(this._activeFields)) {
            const key = field.charAt(0).toLowerCase() + field.slice(1);
            const val = overrides[key];
            if (val === null || val === undefined) continue;

            const toggle = document.getElementById(`ovr_${field}`);
            if (toggle) toggle.checked = true;

            if (type === 'audioOutputs') {
                ovrSetAudioOutputs(Array.isArray(val) ? val : []);
                ovrSetAudioOutputsEnabled(true);
                continue;
            }
            if (type === 'languageList') {
                setChipValues(`ovr${field}`, Array.isArray(val) ? val : []);
                const root = document.getElementById(`ovr${field}`);
                if (root) {
                    root.style.opacity = '';
                    root.style.pointerEvents = '';
                }
                continue;
            }

            const el = document.getElementById(`ovr${field}`);
            if (!el) continue;

            el.disabled = false;
            if (type === 'bool') el.checked = val;
            else                 el.value   = val;
        }
    }

    /**
     * Reads the form back into a server-shaped overrides object. Unchecked
     * toggles map to `null` so the server can distinguish "override off"
     * from "override set to the default value."
     *
     * @returns {Object<string, any>}
     */
    _readForm() {
        const result = {};

        for (const [field, type] of Object.entries(this._activeFields)) {
            const key    = field.charAt(0).toLowerCase() + field.slice(1);
            const toggle = document.getElementById(`ovr_${field}`);

            if (!toggle?.checked) {
                result[key] = null;
                continue;
            }

            if (type === 'audioOutputs') {
                // Empty list is a valid override ("no encoded outputs") — distinct from
                // "override off". Only the toggle decides null vs the value.
                result[key] = ovrReadAudioOutputs();
                continue;
            }
            if (type === 'languageList') {
                // Empty list is a valid override ("keep no specific language") — same
                // null-vs-value distinction the toggle already gates on.
                result[key] = getChipValues(`ovr${field}`);
                continue;
            }

            const el = document.getElementById(`ovr${field}`);
            if (!el) {
                result[key] = null;
                continue;
            }

            if (type === 'bool') {
                result[key] = el.checked;
            }
            else if (type === 'number') {
                // Blank/invalid means "no value" → null (override off), NOT 0.
                // `|| 0` used to persist targetBitrate: 0 for an enabled-but-
                // blank field, which Apply() happily forced onto every encode.
                const n = parseInt(el.value, 10);
                result[key] = Number.isNaN(n) ? null : n;
            }
            else {
                result[key] = el.value;
            }
        }

        return result;
    }
}
