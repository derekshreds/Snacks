/**
 * Settings → Media Server pane (optional module).
 *
 * Loads `{ settings, envLocked, defaults, status }` from {@link mediaServerApi},
 * renders the run state, and saves through `PUT /api/media-server/settings`,
 * which applies immediately (enable = prepare storage + migrate the media
 * database, disable = stop workers). The enable switch saves on change; the
 * other fields save with the pane's button. Every input id starts with
 * `mediaServer` so the modal's encoder auto-save ignores this pane.
 *
 * Imported on demand by `../../media-server/loader.js` the first time the tab
 * is shown. The navbar's "Media Server" menu follows the effective state after
 * every load/save (the loader shows, hides or inserts it).
 *
 * The player sign-in / PIN renewal / PIN lockout
 * settings, the playback tuning and the artwork pre-render switch have fields
 * here too, and every validation error is shown beside its field — a number
 * outside its field's range before anything is sent, and each problem the
 * server names (`fieldErrors` of its 400) after.
 *
 * An environment value the server cannot use (out
 * of its range) no longer refuses a save; the server runs the default and lists
 * it in `envWarnings` ({ variable, field, value, message, using }), shown here
 * at the top of the pane and beside its (locked) field.
 *
 * `envWarnings` also lists a variable whose value
 * is not a value of its setting's type (not a number, …). The server skips it, as
 * ever: its field is not locked and the value in the form is the one in effect
 * (`using`). Shown the same way, beside the field.
 */

import { mediaServerApi }                from '../../media-server/api.js';
import { setMediaServerNavVisible }      from '../../media-server/loader.js';
import { applyEnvLocks, addEnvLockNote } from '../env-locks.js';
import { escapeHtml }                    from '../../utils/dom.js';


// ---------------------------------------------------------------------------
// Field map
// ---------------------------------------------------------------------------

/** Settings property (camelCase) → input element id. */
const FIELDS = {
    enabled:                    'mediaServerEnabled',
    serverName:                 'mediaServerServerName',
    allowRemotePlayers:         'mediaServerAllowRemotePlayers',
    maxSessionsPerAccount:      'mediaServerMaxSessionsPerAccount',
    transcodeThroughputPercent: 'mediaServerTranscodeThroughputPercent',
    transcodeCacheMaxGb:        'mediaServerTranscodeCacheMaxGb',
    playbackLocalMaxConcurrency: 'mediaServerPlaybackLocalMaxConcurrency',
    playbackLocalMaxCopyRuns:   'mediaServerPlaybackLocalMaxCopyRuns',
    playbackLocalMaxResidentRuns: 'mediaServerPlaybackLocalMaxResidentRuns',
    playbackLeaseWaitSeconds:   'mediaServerPlaybackLeaseWaitSeconds',
    playbackEgressLimitMbps:    'mediaServerPlaybackEgressLimitMbps',
    playbackEncodeAheadLowerRung: 'mediaServerPlaybackEncodeAheadLowerRung',
    playbackLocalEncodingEnabled: 'mediaServerPlaybackLocalEncodingEnabled',
    artworkCacheMaxMb:          'mediaServerArtworkCacheMaxMb',
    defaultScanIntervalMinutes: 'mediaServerDefaultScanIntervalMinutes',
    missingFileGraceDays:       'mediaServerMissingFileGraceDays',
    missingFileGuardPercent:    'mediaServerMissingFileGuardPercent',
    probeParallelism:           'mediaServerProbeParallelism',
    metadataLanguage:           'mediaServerMetadataLanguage',
    fetchTmdbMetadata:          'mediaServerFetchTmdbMetadata',
    fetchMusicMetadata:         'mediaServerFetchMusicMetadata',
    ratingCountry:              'mediaServerRatingCountry',
    homeMinGenreRowItems:       'mediaServerHomeMinGenreRowItems',
    previewsEnabled:            'mediaServerPreviewsEnabled',
    previewsBackfill:           'mediaServerPreviewsBackfill',
    previewCacheMaxGb:          'mediaServerPreviewCacheMaxGb',
    trickplayCacheMaxGb:        'mediaServerTrickplayCacheMaxGb',
    mediaJobConcurrency:        'mediaServerMediaJobConcurrency',
    mediaJobsPaused:            'mediaServerMediaJobsPaused',
    metadataPath:               'mediaServerMetadataPath',
    transcodeCachePath:         'mediaServerTranscodeCachePath',
    // Settings that had no field before the tuning settings.
    accessTokenLifetimeMinutes:       'mediaServerAccessTokenLifetimeMinutes',
    pinRenewedTokenLifetimeMinutes:   'mediaServerPinRenewedTokenLifetimeMinutes',
    pinRenewalRequiresPlaying:        'mediaServerPinRenewalRequiresPlaying',
    pinRenewalPlayingWindowMinutes:   'mediaServerPinRenewalPlayingWindowMinutes',
    pinRenewalHorizonHours:           'mediaServerPinRenewalHorizonHours',
    pinRenewalCapToRuntime:           'mediaServerPinRenewalCapToRuntime',
    pinLockoutFreeFailures:           'mediaServerPinLockoutFreeFailures',
    pinLockoutInitialSeconds:         'mediaServerPinLockoutInitialSeconds',
    pinLockoutMaxMinutes:             'mediaServerPinLockoutMaxMinutes',
    tokenRequestBurst:                'mediaServerTokenRequestBurst',
    tokenRequestRefillSeconds:        'mediaServerTokenRequestRefillSeconds',
    playbackLeaseSeconds:             'mediaServerPlaybackLeaseSeconds',
    playbackStallTimeoutSeconds:      'mediaServerPlaybackStallTimeoutSeconds',
    playbackLeadGraceSeconds:         'mediaServerPlaybackLeadGraceSeconds',
    clusterNodeSegmentTimeoutSeconds: 'mediaServerClusterNodeSegmentTimeoutSeconds',
    artworkPrerenderEnabled:          'mediaServerArtworkPrerenderEnabled',
};

const STATE_LABELS = {
    on:       { text: 'Running',  cls: 'text-bg-success' },
    starting: { text: 'Starting', cls: 'text-bg-info' },
    error:    { text: 'Error',    cls: 'text-bg-danger' },
    off:      { text: 'Off',      cls: 'text-bg-secondary' },
};

/** Last settings object from the server (unknown properties are preserved on save). */
let lastSettings = null;
/** Last status object from the server. */
let lastStatus   = null;
let saving       = false;

const $ = (id) => document.getElementById(id);


// ---------------------------------------------------------------------------
// Public API
// ---------------------------------------------------------------------------

/** Binds the pane's controls. Call once at startup. */
export function initMediaServerPanel() {
    if (!$('mediaServerSettingsPanel')) return;

    $('mediaServerEnabled')?.addEventListener('change', () => save({ fromToggle: true }));
    $('mediaServerSaveBtn')?.addEventListener('click', () => save({ fromToggle: false }));
    $('mediaServerAllowRemotePlayers')?.addEventListener('change', () => renderRemoteWarning(lastStatus));
    // An inline error goes as soon as its field is edited.
    for (const id of Object.values(FIELDS)) $(id)?.addEventListener('input', () => setFieldError($(id), null));
}

/** Loads settings + status into the pane. Safe to call on every Settings open. */
export async function loadMediaServerPanel() {
    if (!$('mediaServerSettingsPanel')) return;
    try {
        const data = await mediaServerApi.getSettings();
        render(data);
    } catch (err) {
        showSaveStatus(`Could not load media server settings: ${err.message}`, 'danger');
    }
}

/**
 * Reacts to the `MediaServerStateChanged` SignalR event (another tab, a
 * cluster role change, a failed enable): reloads the pane while Settings is
 * open. The loader updates the navbar menu.
 *
 * @param {{ state: string, enabled: boolean }} change
 */
export function onMediaServerStateChanged(change) {
    if (!saving && $('settingsModal')?.classList.contains('open')) loadMediaServerPanel();
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function render({ settings, envLocked, envWarnings, defaults, status }) {
    lastSettings = settings;

    for (const [key, id] of Object.entries(FIELDS)) {
        const el = $(id);
        if (!el) continue;
        if (el.type === 'checkbox') el.checked = !!settings[key];
        else                        el.value   = settings[key] ?? '';
    }
    if ($('mediaServerMetadataPath'))       $('mediaServerMetadataPath').placeholder       = defaults?.metadataPath ?? '';
    if ($('mediaServerTranscodeCachePath')) $('mediaServerTranscodeCachePath').placeholder = defaults?.transcodeCachePath ?? '';

    if (applyEnvLocks(envLocked, (path) => (FIELDS[path] ? $(FIELDS[path]) : null)))
        addEnvLockNote($('mediaServerSettingsPanel'));
    renderEnvWarnings(envWarnings);

    renderStatus(status);
}

/**
 * The environment values the server replaced with their defaults — a list at the top of the pane, and a
 * note beside each one's field. Cleared when there are none. Also those it skipped (not a value of their setting's type: the
 * field's own value runs) — `using` is always the value in effect.
 *
 * @param {{ variable: string, field: string, value: string, message: string, using: unknown }[]|undefined} envWarnings
 */
function renderEnvWarnings(envWarnings) {
    const panel = $('mediaServerSettingsPanel');
    if (!panel) return;
    panel.querySelectorAll('.media-server-env-warning').forEach((node) => node.remove());
    const warnings = Array.isArray(envWarnings) ? envWarnings : [];
    if (warnings.length === 0) return;

    const box = document.createElement('div');
    box.id = 'mediaServerEnvWarnings';
    box.className = 'alert alert-warning small py-2 media-server-env-warning';
    box.setAttribute('role', 'status');
    const intro = document.createElement('div');
    intro.className = 'fw-semibold mb-1';
    const icon = document.createElement('i');
    icon.className = 'fas fa-triangle-exclamation me-1';
    icon.setAttribute('aria-hidden', 'true');
    intro.appendChild(icon);
    intro.appendChild(document.createTextNode('Some environment values cannot be used; the server runs the value named instead:'));
    box.appendChild(intro);
    const list = document.createElement('ul');
    list.className = 'mb-0 ps-3';
    for (const warning of warnings) {
        const item = document.createElement('li');
        item.textContent = `${warning.variable}=${warning.value}: ${warning.message} Using ${warning.using}.`;
        list.appendChild(item);

        const el = FIELDS[warning.field] ? $(FIELDS[warning.field]) : null;
        if (!el) continue;
        const note = document.createElement('div');
        note.className = 'form-text text-warning media-server-env-warning';
        note.textContent = `${warning.variable}=${warning.value} cannot be used (${warning.message}) — using ${warning.using}.`;
        (el.closest('.form-check') ?? el).insertAdjacentElement('afterend', note);
    }
    box.appendChild(list);
    panel.prepend(box);
}

function renderStatus(status) {
    lastStatus = status;
    if (!status) return;

    const label = STATE_LABELS[status.state] ?? STATE_LABELS.off;
    const badge = $('mediaServerStateBadge');
    if (badge) {
        badge.textContent = status.nodeRole ? 'Not available on workers' : label.text;
        badge.className   = `badge ${status.nodeRole ? 'text-bg-secondary' : label.cls}`;
    }

    const detail = $('mediaServerStateDetail');
    if (detail) detail.textContent = describeState(status);

    const errorBox = $('mediaServerError');
    if (errorBox) {
        errorBox.textContent = status.error ?? '';
        errorBox.classList.toggle('d-none', !status.error);
    }

    renderStorageLine('mediaServerMetadataPathStatus',       status.storage?.metadata);
    renderStorageLine('mediaServerTranscodeCachePathStatus', status.storage?.transcodeCache);

    const db = $('mediaServerDatabaseStatus');
    if (db) {
        db.innerHTML = `<i class="fas fa-database me-1"></i>Database: <code>${escapeHtml(status.database?.path ?? '')}</code> — `
            + (status.database?.exists ? escapeHtml(formatBytes(status.database.sizeBytes)) : 'not created (created when the media server is first enabled)');
    }

    renderRemoteWarning(status);
    setMediaServerNavVisible(!!status.enabled).catch((err) => console.error('Media Server menu failed to load:', err));
}

function describeState(status) {
    if (status.nodeRole)            return 'This Snacks instance is a cluster worker node. The media server only runs on the master or a standalone install.';
    if (status.state === 'on')      return 'Players can connect. Libraries, accounts and playback pages appear in the Media Server menu as they become available.';
    if (status.state === 'starting') return 'Preparing storage and the media database…';
    if (status.state === 'error')   return 'The media server could not start. Fix the problem below and save again.';
    return 'Off. Snacks runs as a transcoder only.';
}

function renderStorageLine(id, entry) {
    const el = $(id);
    if (!el || !entry) return;
    let text;
    let cls;
    if (entry.error)                { text = entry.error;                                   cls = 'text-danger'; }
    else if (entry.writable)        { text = `Using ${entry.path}`;                         cls = 'text-success'; }
    else if (!entry.exists)         { text = `Will be created at ${entry.path}`;            cls = 'text-muted'; }
    else                            { text = entry.path;                                    cls = 'text-muted'; }
    el.className   = `small mt-1 ${cls}`;
    el.textContent = text;
}

function renderRemoteWarning(status) {
    const warn = $('mediaServerRemoteWarning');
    if (!warn) return;
    const wantsRemote = !!$('mediaServerAllowRemotePlayers')?.checked;
    warn.classList.toggle('d-none', !(wantsRemote && status && !status.adminAuthEnabled));
}


// ---------------------------------------------------------------------------
// Saving
// ---------------------------------------------------------------------------

function readForm() {
    const out = { ...(lastSettings ?? {}) };
    for (const [key, id] of Object.entries(FIELDS)) {
        const el = $(id);
        if (!el) continue;
        if (el.type === 'checkbox')    out[key] = el.checked;
        else if (el.type === 'number') out[key] = el.value === '' ? lastSettings?.[key] : Number(el.value);
        else                           out[key] = el.value.trim();
    }
    return out;
}

// ---------------------------------------------------------------------------
// Inline validation
// ---------------------------------------------------------------------------

/** Shows `message` beside `el` (Bootstrap's `is-invalid` + `invalid-feedback`), or clears it when null. */
function setFieldError(el, message) {
    if (!el) return;
    const holder = el.closest('.form-check') ?? el;
    let feedback = holder.parentElement?.querySelector(`.invalid-feedback[data-for="${el.id}"]`);
    if (!message) {
        el.classList.remove('is-invalid');
        el.removeAttribute('aria-invalid');
        feedback?.remove();
        return;
    }
    el.classList.add('is-invalid');
    el.setAttribute('aria-invalid', 'true');
    if (!feedback) {
        feedback = document.createElement('div');
        feedback.className = 'invalid-feedback d-block';
        feedback.dataset.for = el.id;
        feedback.id = `${el.id}Error`;
        holder.insertAdjacentElement('afterend', feedback);
        el.setAttribute('aria-describedby', feedback.id);
    }
    feedback.textContent = message;
}

/** Clears every inline error of the pane. */
function clearFieldErrors() {
    for (const id of Object.values(FIELDS)) setFieldError($(id), null);
}

/**
 * Checks every number field against its own `min`/`max` (the server's ranges) before anything is sent; marks each one outside
 * them. Returns whether the form may be saved.
 */
function validateForm() {
    let valid = true;
    for (const id of Object.values(FIELDS)) {
        const el = $(id);
        if (!el || el.type !== 'number' || el.value === '' || el.disabled) continue;
        const value = Number(el.value);
        const min   = el.min === '' ? -Infinity : Number(el.min);
        const max   = el.max === '' ? Infinity : Number(el.max);
        if (!Number.isInteger(value) || value < min || value > max) {
            setFieldError(el, Number.isFinite(min) && Number.isFinite(max) ? `Enter a whole number from ${min} to ${max}.` : 'Enter a whole number.');
            valid = false;
        }
    }
    return valid;
}

/** Marks the fields the server's 400 named (`fieldErrors`: camelCase setting → message). Returns how many it marked. */
function showServerFieldErrors(fieldErrors) {
    let shown = 0;
    for (const [key, message] of Object.entries(fieldErrors ?? {})) {
        const el = FIELDS[key] ? $(FIELDS[key]) : null;
        if (!el) continue;
        setFieldError(el, message);
        shown++;
    }
    return shown;
}

async function save({ fromToggle }) {
    if (saving) return;
    clearFieldErrors();
    if (!fromToggle && !validateForm()) {
        showSaveStatus('Some values are outside what they can be — see the highlighted fields.', 'danger');
        $('mediaServerSettingsPanel')?.querySelector('.is-invalid')?.focus();
        return;
    }
    saving = true;

    const toggle  = $('mediaServerEnabled');
    const enable  = !!toggle?.checked;
    const button  = $('mediaServerSaveBtn');
    if (toggle) toggle.disabled = true;
    if (button) button.disabled = true;
    showSaveStatus(fromToggle ? (enable ? 'Starting the media server…' : 'Stopping the media server…') : 'Saving…', 'muted');

    try {
        const data = await mediaServerApi.saveSettings(readForm());
        render(data);
        const failed = data.status?.state === 'error';
        showSaveStatus(failed ? 'Saved, but the media server could not start.' : 'Saved.', failed ? 'danger' : 'success');
    } catch (err) {
        // Nothing was saved: put the switch back where the server still is.
        if (fromToggle && toggle) toggle.checked = !enable;
        const marked = showServerFieldErrors(err.fieldErrors);
        showSaveStatus(marked > 0 ? 'Not saved — see the highlighted fields.' : err.message, 'danger');
        if (marked > 0) $('mediaServerSettingsPanel')?.querySelector('.is-invalid')?.focus();
    } finally {
        saving = false;
        if (toggle && !toggle.classList.contains('env-locked')) toggle.disabled = false;
        if (button) button.disabled = false;
    }
}

function showSaveStatus(message, tone) {
    const el = $('mediaServerSaveStatus');
    if (!el) return;
    el.className   = `small text-${tone}`;
    el.textContent = message;
}

function formatBytes(bytes) {
    if (bytes == null) return '—';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let value = bytes;
    let unit  = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}
