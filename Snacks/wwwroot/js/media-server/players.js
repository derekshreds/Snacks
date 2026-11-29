/**
 * `/media-server/players` page (optional media server module).
 *
 * Lists the player profiles as cards — avatar, household / restricted / PIN
 * badges, what the profile may watch, its devices and when it was last seen —
 * and manages them: add/edit in a modal (profile, password reset, avatar
 * color, household flag, sign-in allowed, parental controls with rating
 * pickers from the server's rating country, library access, PIN set/remove),
 * the devices of a profile with "Sign out" per device and "Sign out
 * everywhere", and deletion confirmed by typing the username, with the
 * dialog naming what goes with it.
 *
 * Parental controls and PINs can be saved only while control-panel sign-in
 * is on (`admin_auth_required` otherwise): the controls are then disabled,
 * except removing what is already set, and the page links to Settings →
 * System → Security. Usernames, display names and device names are untrusted
 * text and always go through `escapeHtml`; avatar colors are validated before
 * they reach a style attribute.
 *
 * Live updates: a light poll (every 30 s while the tab is visible) picks up
 * new sign-ins; the `snacks:media-server-state` event follows the media server
 * being turned off or on.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';
import { openModal, closeModal, showConfirmModal } from '../utils/modal-controller.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const POLL_MS        = 30_000;
const COLOR_PATTERN  = /^#[0-9a-fA-F]{6}$/;
const NEUTRAL_COLOR  = '#5b6b84';
const PLATFORMS      = {
    darwin:  { label: 'macOS',   icon: 'fab fa-apple' },
    mac:     { label: 'macOS',   icon: 'fab fa-apple' },
    macos:   { label: 'macOS',   icon: 'fab fa-apple' },
    win32:   { label: 'Windows', icon: 'fab fa-windows' },
    windows: { label: 'Windows', icon: 'fab fa-windows' },
    linux:   { label: 'Linux',   icon: 'fab fa-linux' },
};

const $ = (id) => document.getElementById(id);

let mounted        = false;
let data           = null;        // GET /api/media-server/players
let players        = new Map();   // id → Player
let editing        = null;        // player being edited, or null when adding
let formColor      = null;        // chosen avatar color, null = automatic
let devicesPlayer  = null;        // player whose devices are shown
let deleting       = null;        // player being deleted
let pollTimer      = null;
let loadGeneration = 0;


// ---------------------------------------------------------------------------
// Formatting
// ---------------------------------------------------------------------------

const fmtNumber = (n) => Number(n ?? 0).toLocaleString();

function plural(n, one, many = `${one}s`) {
    return `${fmtNumber(n)} ${n === 1 ? one : many}`;
}

/** "5 minutes ago" / "in 2 hours" relative to now. */
function relativeTime(iso) {
    if (!iso) return null;
    const diff = (new Date(iso).getTime() - Date.now()) / 1000;
    const abs  = Math.abs(diff);
    const [value, unit] =
        abs < 45     ? [0, 'now']
      : abs < 3600   ? [Math.round(abs / 60), 'minute']
      : abs < 86400  ? [Math.round(abs / 3600), 'hour']
      : [Math.round(abs / 86400), 'day'];
    if (unit === 'now') return 'just now';
    const text = `${value} ${unit}${value === 1 ? '' : 's'}`;
    return diff < 0 ? `${text} ago` : `in ${text}`;
}

function shortDate(iso) {
    if (!iso) return '';
    return new Date(iso).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
}

/** A color safe for a style attribute (server colors are `#rrggbb`; anything else falls back). */
function safeColor(color) {
    return COLOR_PATTERN.test(color ?? '') ? color : NEUTRAL_COLOR;
}

/** Up to two upper-case initials, like the server's (for the live preview of a new profile). */
function initialsOf(name) {
    const words = String(name ?? '').trim().split(/[\s._-]+/u).filter(Boolean);
    if (words.length === 0) return '?';
    const letters = words.length === 1 ? [...words[0]].slice(0, 2) : [[...words[0]][0], [...words[words.length - 1]][0]];
    return letters.join('').toUpperCase();
}

function avatarHtml(player, extraClass = '') {
    return `<span class="ms-player-avatar ${extraClass}" style="background-color: ${safeColor(player.avatar?.color)}" aria-hidden="true">${escapeHtml(player.avatar?.initials ?? '?')}</span>`;
}

function platformOf(platform) {
    return PLATFORMS[String(platform ?? '').toLowerCase()] ?? { label: platform || 'Unknown platform', icon: 'fas fa-display' };
}

/** Shows a toast (`showToast` from site.js renders the message as plain text). */
function toast(text, type = 'info') {
    window.showToast?.(text, type);
}

function libraryName(id) {
    return data?.libraries.find(l => l.id === id)?.name ?? `Library ${id}`;
}

/** Label of a rank on the server's ladder (the highest step at or below it). */
function ratingLabel(system, rank, label) {
    if (rank === null || rank === undefined) return null;
    if (label) return label;
    const steps = (data?.ratings?.[system] ?? []).filter(s => s.rank <= rank);
    return steps.length ? steps[steps.length - 1].label : `rank ${rank}`;
}

/** What the profile may watch, as short phrases. */
function restrictionParts(player) {
    const parts = [];
    if (player.maxMovieRank !== null && player.maxMovieRank !== undefined) parts.push(`Movies up to ${ratingLabel('movie', player.maxMovieRank, player.maxMovieRating)}`);
    if (player.maxTvRank !== null && player.maxTvRank !== undefined)       parts.push(`TV up to ${ratingLabel('tv', player.maxTvRank, player.maxTvRating)}`);
    if (!player.allowUnrated) parts.push('no unrated titles');
    if (!player.allLibraries) parts.push(`only ${player.libraryIds.map(libraryName).join(', ') || 'no libraries'}`);
    return parts;
}


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function loadAll() {
    if (!mounted) return;
    const generation = ++loadGeneration;
    try {
        const result = await mediaServerApi.listPlayers();
        if (!mounted || generation !== loadGeneration) return;
        data    = result;
        players = new Map(result.items.map(p => [p.id, p]));
        showError(null);
        renderAll();
    } catch (err) {
        if (!mounted || generation !== loadGeneration) return;
        if (err.code === 'server_disabled') {
            data    = null;
            players = new Map();
            renderAll({ off: true });
            return;
        }
        showError(`Could not load the players: ${err.message}`);
        $('mediaServerPlayersLoading')?.classList.add('d-none');
    } finally {
        schedulePoll();
    }
}

function schedulePoll() {
    clearTimeout(pollTimer);
    pollTimer = null;
    if (!mounted) return;
    pollTimer = setTimeout(() => {
        if (document.visibilityState === 'visible') loadAll();
        else schedulePoll();
    }, POLL_MS);
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function showError(message) {
    const box = $('mediaServerPlayersError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

function renderAll({ off = false } = {}) {
    const list = $('mediaServerPlayersList');
    if (!list) return;
    $('mediaServerPlayersLoading').classList.add('d-none');
    $('mediaServerPlayersOff').classList.toggle('d-none', !off);
    $('mediaServerPlayersAddBtn').disabled = off;
    $('mediaServerPlayersAuthOff').classList.toggle('d-none', off || !data || data.adminAuthEnabled);
    $('mediaServerPlayersTamper').classList.toggle('d-none', off || !data?.notTamperProof);

    list.innerHTML = off ? '' : [...players.values()].map(cardHtml).join('');
    $('mediaServerPlayersEmpty').classList.toggle('d-none', off || players.size > 0);
}

function cardHtml(player) {
    const id      = player.id;
    const badges  = [];
    if (player.isHouseholdProfile) badges.push('<span class="badge text-bg-primary"><i class="fas fa-house-user me-1"></i>Household</span>');
    if (player.restricted)         badges.push('<span class="badge text-bg-warning"><i class="fas fa-child-reaching me-1"></i>Restricted</span>');
    if (player.hasPin)             badges.push('<span class="badge text-bg-info"><i class="fas fa-key me-1"></i>PIN</span>');
    if (!player.enabled)           badges.push('<span class="badge text-bg-secondary"><i class="fas fa-user-lock me-1"></i>Can\'t sign in</span>');

    const parts   = restrictionParts(player);
    const summary = parts.join(' · ');
    const watch   = parts.length
        ? `<i class="fas fa-child-reaching text-warning me-2"></i>${escapeHtml(summary.charAt(0).toUpperCase() + summary.slice(1))}`
        : '<i class="fas fa-circle-check text-success me-2"></i>No restrictions — every title in every library';

    const seen = player.lastSeenAt ? `last seen ${escapeHtml(relativeTime(player.lastSeenAt))}` : 'never signed in';
    const devices = player.activeDevices > 0
        ? `${plural(player.activeDevices, 'device')} signed in · ${seen}`
        : `Not signed in anywhere · ${seen}`;

    return `
<div class="col-12 col-xl-6" data-player-card="${id}">
    <div class="card h-100 ms-player-card${player.enabled ? '' : ' is-disabled'}">
        <div class="card-header d-flex align-items-center gap-3">
            ${avatarHtml(player)}
            <div class="flex-grow-1 min-w-0">
                <div class="ms-player-name text-truncate">${escapeHtml(player.displayName)}</div>
                <div class="small text-muted text-truncate">@${escapeHtml(player.username)}</div>
            </div>
            <div class="ms-player-badges">${badges.join('')}</div>
        </div>
        <div class="card-body">
            <div class="ms-player-line small">${watch}</div>
            <div class="ms-player-line small text-muted"><i class="fas fa-tv me-2"></i>${devices}</div>
        </div>
        <div class="card-footer d-flex flex-wrap gap-2">
            <button type="button" class="btn btn-sm btn-outline-primary" data-action="edit" data-id="${id}" title="Edit profile and parental controls">
                <i class="fas fa-pen-to-square me-1"></i>Edit
            </button>
            <button type="button" class="btn btn-sm btn-outline-secondary" data-action="devices" data-id="${id}" title="Devices this player is signed in on">
                <i class="fas fa-tv"></i><span class="d-none d-sm-inline ms-1">Devices</span>
            </button>
            <button type="button" class="btn btn-sm btn-outline-secondary" data-action="sign-out" data-id="${id}" title="Sign out everywhere" aria-label="Sign out everywhere"${player.activeDevices > 0 ? '' : ' disabled'}>
                <i class="fas fa-right-from-bracket"></i><span class="d-none d-md-inline ms-1">Sign out everywhere</span>
            </button>
            <button type="button" class="btn btn-sm btn-outline-danger ms-auto" data-action="delete" data-id="${id}" title="Delete player" aria-label="Delete player">
                <i class="fas fa-trash-can"></i>
            </button>
        </div>
    </div>
</div>`;
}


// ---------------------------------------------------------------------------
// Card actions
// ---------------------------------------------------------------------------

async function onListClick(e) {
    const button = e.target.closest('[data-action]');
    if (!button || !$('mediaServerPlayersList')?.contains(button)) return;
    const player = players.get(Number(button.dataset.id));
    if (!player) return;
    switch (button.dataset.action) {
        case 'edit':     return openForm(player);
        case 'devices':  return openDevices(player);
        case 'sign-out': return confirmSignOutEverywhere(player);
        case 'delete':   return openDelete(player);
    }
}

async function confirmSignOutEverywhere(player) {
    const ok = await showConfirmModal('Sign out everywhere',
        `<p>Sign <strong>${escapeHtml(player.displayName)}</strong> out of every device?</p>
         <p class="small mb-0">Each device needs the password again (household devices of other players keep their own sign-in,
         but must unlock this profile again). Watch progress and My List are kept.</p>`,
        'Sign out everywhere');
    if (!ok) return false;
    try {
        await mediaServerApi.signOutPlayerEverywhere(player.id);
        toast(`Signed ${player.displayName} out of every device`, 'success');
        await loadAll();
        return true;
    } catch (err) {
        toast(`Could not sign out: ${err.message}`, 'danger');
        return false;
    }
}


// ---------------------------------------------------------------------------
// Add / edit form
// ---------------------------------------------------------------------------

function guardOn() {
    return !!data && !data.adminAuthEnabled;
}

function openForm(player = null) {
    if (!data) return;
    editing   = player;
    formColor = player?.avatarColor ?? null;

    $('mediaServerPlayerModalTitle').innerHTML = player
        ? `<i class="fas fa-pen-to-square me-2"></i>Edit ${escapeHtml(player.displayName)}`
        : '<i class="fas fa-user-plus me-2"></i>Add player';
    $('mediaServerPlayerDisplayName').value = player?.displayName ?? '';
    $('mediaServerPlayerUsername').value    = player?.username ?? '';
    $('mediaServerPlayerPassword').value    = '';
    $('mediaServerPlayerPasswordLabel').textContent = player ? 'New password (optional)' : 'Password';
    $('mediaServerPlayerPasswordHelp').textContent = player
        ? 'Leave empty to keep the current password. A new password signs the player out of every device.'
        : `At least ${data.rules.passwordMinLength} characters. Give it to the player; Snacks never shows it again.`;
    $('mediaServerPlayerHousehold').checked = player?.isHouseholdProfile ?? false;
    $('mediaServerPlayerEnabled').checked   = player?.enabled ?? true;

    renderSwatches();
    renderRatingSelect('mediaServerPlayerMovieRating', 'movie', player?.maxMovieRank ?? null);
    renderRatingSelect('mediaServerPlayerTvRating', 'tv', player?.maxTvRank ?? null);
    $('mediaServerPlayerRatingHelp').textContent = `Ratings use the ${data.ratingCountry} system (Settings → Media Server).`;
    $('mediaServerPlayerUnrated').checked = player?.allowUnrated ?? true;
    const some = player ? !player.allLibraries : false;
    $('mediaServerPlayerLibrariesAll').checked  = !some;
    $('mediaServerPlayerLibrariesSome').checked = some;
    renderLibraryList(new Set(player?.libraryIds ?? []));

    $('mediaServerPlayerPin').value = '';
    renderPinStatus(player);
    applyGuard();
    updateAvatarPreview();
    showFormError(null);
    openModal('mediaServerPlayerModal');
    setTimeout(() => (player ? $('mediaServerPlayerDisplayName') : $('mediaServerPlayerUsername'))?.focus(), 50);
}

function renderSwatches() {
    const palette = data.rules.avatarPalette ?? [];
    const options = [{ value: '', label: 'Automatic' }, ...palette.map(color => ({ value: color, label: color }))];
    if (formColor && !palette.includes(formColor)) options.push({ value: formColor, label: formColor });
    $('mediaServerPlayerSwatches').innerHTML = options.map(({ value, label }) => {
        const selected = (formColor ?? '') === value;
        const style    = value ? `style="background-color: ${safeColor(value)}"` : '';
        return `<button type="button" class="ms-player-swatch${value ? '' : ' is-auto'}${selected ? ' is-selected' : ''}" role="radio"
                    aria-checked="${selected}" data-color="${escapeHtml(value)}" title="${escapeHtml(label)}" aria-label="${escapeHtml(label)}" ${style}>
                    ${value ? '' : '<i class="fas fa-wand-magic-sparkles"></i>'}</button>`;
    }).join('');
}

function onSwatchClick(e) {
    const swatch = e.target.closest('[data-color]');
    if (!swatch) return;
    formColor = swatch.dataset.color || null;
    renderSwatches();
    updateAvatarPreview();
}

function updateAvatarPreview() {
    const preview = $('mediaServerPlayerAvatarPreview');
    if (!preview) return;
    const name  = $('mediaServerPlayerDisplayName').value.trim() || $('mediaServerPlayerUsername').value.trim();
    const color = formColor ?? (editing && !editing.avatarColor ? editing.avatar?.color : null);
    preview.textContent = name ? initialsOf(name) : '?';
    preview.style.backgroundColor = safeColor(color);
}

function renderRatingSelect(id, system, rank) {
    const steps   = data.ratings?.[system] ?? [];
    const options = [{ value: '', label: 'No limit' }, ...steps.map(step => ({ value: String(step.rank), label: step.label }))];
    if (rank !== null && !steps.some(step => step.rank === rank)) {
        options.push({ value: String(rank), label: `${ratingLabel(system, rank)} (rank ${rank})` });
    }
    const select = $(id);
    select.innerHTML = options.map(o => `<option value="${escapeHtml(o.value)}">${escapeHtml(o.label)}</option>`).join('');
    select.value = rank === null ? '' : String(rank);
    select.dataset.initial = select.value;
}

function renderLibraryList(selected) {
    const list = $('mediaServerPlayerLibraryList');
    if (!data.libraries.length) {
        list.innerHTML = '<div class="small text-muted">No libraries yet.</div>';
        return;
    }
    list.innerHTML = data.libraries.map(library => `
        <label class="ms-player-library" for="mediaServerPlayerLibrary${library.id}">
            <input class="form-check-input" type="checkbox" id="mediaServerPlayerLibrary${library.id}" value="${library.id}" ${selected.has(library.id) ? 'checked' : ''}>
            <i class="fas ${library.kind === 'music' ? 'fa-music' : 'fa-film'} text-muted"></i>
            <span class="text-truncate">${escapeHtml(library.name)}</span>
        </label>`).join('');
    syncLibraryList();
}

function syncLibraryList() {
    const some   = $('mediaServerPlayerLibrariesSome').checked;
    const locked = guardOn();
    for (const box of $('mediaServerPlayerLibraryList').querySelectorAll('input[type="checkbox"]')) box.disabled = !some || locked;
    $('mediaServerPlayerLibraryList').classList.toggle('is-inactive', !some);
}

function selectedLibraryIds() {
    return [...$('mediaServerPlayerLibraryList').querySelectorAll('input[type="checkbox"]:checked')].map(box => Number(box.value));
}

function renderPinStatus(player) {
    const hasPin = !!player?.hasPin;
    $('mediaServerPlayerPinStatus').innerHTML = hasPin
        ? '<i class="fas fa-key text-info me-1"></i>This profile asks for a PIN. Enter a new one to change it.'
        : 'Ask for a PIN before this profile opens on a shared device. Leave empty for no PIN.';
    $('mediaServerPlayerPinClearBtn').classList.toggle('d-none', !hasPin);
}

/**
 * Without control-panel sign-in, new or changed restrictions and PINs are refused by the server: lock those controls.
 * Removing what is set stays possible (the "No limit" choice and "Remove PIN").
 */
function applyGuard() {
    const locked = guardOn();
    $('mediaServerPlayerGuardNote').classList.toggle('d-none', !locked);
    for (const id of ['mediaServerPlayerMovieRating', 'mediaServerPlayerTvRating']) {
        const select = $(id);
        for (const option of select.options) option.disabled = locked && option.value !== '' && option.value !== select.dataset.initial;
    }
    const unrated = $('mediaServerPlayerUnrated');
    unrated.disabled = locked && unrated.checked;
    $('mediaServerPlayerLibrariesSome').disabled = locked && !$('mediaServerPlayerLibrariesSome').checked;
    $('mediaServerPlayerPin').disabled = locked;
    syncLibraryList();
}

function showFormError(message) {
    const box = $('mediaServerPlayerFormError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

function rankValue(id) {
    const value = $(id).value;
    return value === '' ? null : Number(value);
}

/** Every problem the server would refuse, checked first so the form can say so in one message. */
function validateForm(values) {
    const problems = [];
    const rules    = data.rules;
    if (!new RegExp(rules.usernamePattern).test(values.username)) problems.push('Username must be 3–64 letters, digits, dots, dashes or underscores, starting with a letter or digit.');
    if (values.displayName.length > (rules.displayNameMaxLength ?? 64)) problems.push('The display name is too long.');
    if (!editing && values.password.length < rules.passwordMinLength) problems.push(`The password must be at least ${rules.passwordMinLength} characters.`);
    if (editing && values.password && values.password.length < rules.passwordMinLength) problems.push(`A new password must be at least ${rules.passwordMinLength} characters.`);
    if (values.pin && !new RegExp(rules.pinPattern).test(values.pin)) problems.push('The PIN must be 4–8 digits.');
    if (!values.allLibraries && values.libraryIds.length === 0) problems.push('Choose at least one library, or allow every library.');
    return problems;
}

function formValues() {
    const allLibraries = !$('mediaServerPlayerLibrariesSome').checked;
    return {
        username:           $('mediaServerPlayerUsername').value.trim().toLowerCase(),
        displayName:        $('mediaServerPlayerDisplayName').value.trim(),
        password:           $('mediaServerPlayerPassword').value,
        pin:                $('mediaServerPlayerPin').value.trim(),
        avatarColor:        formColor,
        isHouseholdProfile: $('mediaServerPlayerHousehold').checked,
        enabled:            $('mediaServerPlayerEnabled').checked,
        maxMovieRank:       rankValue('mediaServerPlayerMovieRating'),
        maxTvRank:          rankValue('mediaServerPlayerTvRating'),
        allowUnrated:       $('mediaServerPlayerUnrated').checked,
        allLibraries,
        libraryIds:         allLibraries ? [] : selectedLibraryIds(),
    };
}

/** Only the members that differ from the player as loaded (so unchanged restrictions are never re-sent). */
function changesOf(player, values) {
    const changes = {};
    if (values.username !== player.username)              changes.username = values.username;
    if (values.displayName && values.displayName !== player.displayName) changes.displayName = values.displayName;
    if ((values.avatarColor ?? null) !== (player.avatarColor ?? null)) changes.avatarColor = values.avatarColor;
    if (values.isHouseholdProfile !== player.isHouseholdProfile) changes.isHouseholdProfile = values.isHouseholdProfile;
    if (values.enabled !== player.enabled)                changes.enabled = values.enabled;
    if (values.maxMovieRank !== (player.maxMovieRank ?? null)) changes.maxMovieRank = values.maxMovieRank;
    if (values.maxTvRank !== (player.maxTvRank ?? null))  changes.maxTvRank = values.maxTvRank;
    if (values.allowUnrated !== player.allowUnrated)      changes.allowUnrated = values.allowUnrated;
    const before = [...(player.libraryIds ?? [])].sort((a, b) => a - b).join(',');
    const after  = [...values.libraryIds].sort((a, b) => a - b).join(',');
    if (values.allLibraries !== player.allLibraries || (!values.allLibraries && before !== after)) {
        changes.allLibraries = values.allLibraries;
        if (!values.allLibraries) changes.libraryIds = values.libraryIds;
    }
    return changes;
}

async function saveForm(e) {
    e.preventDefault();
    const values   = formValues();
    const problems = validateForm(values);
    if (problems.length) return showFormError(problems.join(' '));

    const button = $('mediaServerPlayerSaveBtn');
    button.disabled = true;
    try {
        let name;
        if (!editing) {
            const body = {
                username: values.username, password: values.password, isHouseholdProfile: values.isHouseholdProfile, enabled: values.enabled,
            };
            if (values.displayName) body.displayName = values.displayName;
            if (values.avatarColor) body.avatarColor = values.avatarColor;
            if (values.maxMovieRank !== null) body.maxMovieRank = values.maxMovieRank;
            if (values.maxTvRank !== null)    body.maxTvRank = values.maxTvRank;
            if (!values.allowUnrated)         body.allowUnrated = false;
            if (!values.allLibraries) {
                body.allLibraries = false;
                body.libraryIds   = values.libraryIds;
            }
            if (values.pin) body.pin = values.pin;
            const created = await mediaServerApi.createPlayer(body);
            name = created.player.displayName;
            toast(`Added ${name}`, 'success');
        } else {
            const changes = changesOf(editing, values);
            let current = editing;
            if (Object.keys(changes).length) current = (await mediaServerApi.updatePlayer(editing.id, changes)).player;
            if (values.password) current = (await mediaServerApi.setPlayerPassword(editing.id, values.password)).player;
            if (values.pin)      current = (await mediaServerApi.setPlayerPin(editing.id, values.pin)).player;
            editing = current;
            name = current.displayName;
            toast(values.password ? `Saved ${name}; every device was signed out` : `Saved ${name}`, 'success');
        }
        closeModal('mediaServerPlayerModal');
        await loadAll();
    } catch (err) {
        showFormError(err.code === 'admin_auth_required'
            ? `${err.message} (Settings → System → Security.)`
            : err.message);
        // A partly applied edit (e.g. the profile saved, the PIN refused) shows the saved state on the page.
        if (editing) loadAll();
    } finally {
        button.disabled = false;
    }
}

async function clearPin() {
    if (!editing) return;
    const ok = await showConfirmModal('Remove PIN',
        `<p class="mb-0">Remove the PIN of <strong>${escapeHtml(editing.displayName)}</strong>? The profile then opens on its devices without one.</p>`,
        'Remove PIN');
    if (!ok) return;
    try {
        const detail = await mediaServerApi.clearPlayerPin(editing.id);
        editing = { ...editing, hasPin: detail.player.hasPin };
        renderPinStatus(editing);
        toast(`Removed the PIN of ${detail.player.displayName}`, 'success');
        loadAll();
    } catch (err) {
        showFormError(err.message);
    }
}


// ---------------------------------------------------------------------------
// Devices
// ---------------------------------------------------------------------------

async function openDevices(player) {
    devicesPlayer = player;
    $('mediaServerPlayerDevicesTitle').innerHTML = `<i class="fas fa-tv me-2"></i>Devices of ${escapeHtml(player.displayName)}`;
    $('mediaServerPlayerDevicesList').innerHTML = '<div class="text-center text-muted py-4"><div class="spinner-border spinner-border-sm" role="status"></div></div>';
    openModal('mediaServerPlayerDevicesModal');
    await refreshDevices();
}

async function refreshDevices() {
    if (!devicesPlayer) return;
    try {
        renderDevices(await mediaServerApi.getPlayer(devicesPlayer.id));
    } catch (err) {
        $('mediaServerPlayerDevicesList').innerHTML = `<div class="alert alert-danger small mb-0">${escapeHtml(err.message)}</div>`;
    }
}

function renderDevices(detail) {
    devicesPlayer = detail.player;
    const list    = $('mediaServerPlayerDevicesList');
    const devices = detail.devices ?? [];
    $('mediaServerPlayerSignOutAllBtn').disabled = !devices.some(d => d.active);
    if (devices.length === 0) {
        list.innerHTML = '<div class="text-center text-muted small py-4">This player has not signed in on any device yet.</div>';
        return;
    }
    list.innerHTML = devices.map(device => {
        const platform = platformOf(device.platform);
        const status   = device.active
            ? '<span class="badge text-bg-success">Signed in</span>'
            : device.revokedAt
                ? `<span class="badge text-bg-secondary">Signed out ${escapeHtml(relativeTime(device.revokedAt))}</span>`
                : '<span class="badge text-bg-secondary">Expired</span>';
        const household = device.householdScoped
            ? '<span class="badge text-bg-primary" title="Household profiles can be switched to on this device"><i class="fas fa-house-user me-1"></i>Household device</span>'
            : '';
        return `
        <div class="ms-player-device${device.active ? '' : ' is-inactive'}">
            <span class="ms-player-device-icon"><i class="${platform.icon}"></i></span>
            <div class="flex-grow-1 min-w-0">
                <div class="ms-player-device-name text-truncate">${escapeHtml(device.name)}</div>
                <div class="small text-muted">${escapeHtml(platform.label)} · signed in ${escapeHtml(shortDate(device.createdAt))} · last seen ${escapeHtml(relativeTime(device.lastSeenAt))}</div>
                <div class="d-flex flex-wrap gap-1 mt-1">${status}${household}</div>
            </div>
            ${device.active
                ? `<button type="button" class="btn btn-sm btn-outline-danger" data-revoke-device="${device.id}" title="Sign this device out"><i class="fas fa-right-from-bracket me-1"></i>Sign out</button>`
                : ''}
        </div>`;
    }).join('');
}

async function onDevicesClick(e) {
    const button = e.target.closest('[data-revoke-device]');
    if (!button || !devicesPlayer) return;
    button.disabled = true;
    try {
        const detail = await mediaServerApi.revokePlayerDevice(devicesPlayer.id, Number(button.dataset.revokeDevice));
        renderDevices(detail);
        toast('Device signed out', 'success');
        loadAll();
    } catch (err) {
        button.disabled = false;
        toast(`Could not sign the device out: ${err.message}`, 'danger');
    }
}

async function signOutAllFromDevices() {
    if (!devicesPlayer) return;
    if (await confirmSignOutEverywhere(devicesPlayer)) await refreshDevices();
}


// ---------------------------------------------------------------------------
// Delete
// ---------------------------------------------------------------------------

async function openDelete(player) {
    deleting = player;
    $('mediaServerPlayerDeleteConfirm').value = '';
    $('mediaServerPlayerDeleteBtn').disabled  = true;
    showDeleteError(null);
    $('mediaServerPlayerDeleteConfirmLabel').innerHTML = `Type <code>${escapeHtml(player.username)}</code> to confirm`;
    $('mediaServerPlayerDeleteBody').innerHTML = '<div class="text-center text-muted py-3"><div class="spinner-border spinner-border-sm" role="status"></div></div>';
    openModal('mediaServerPlayerDeleteModal');
    try {
        const detail = await mediaServerApi.getPlayer(player.id);
        const counts = detail.counts;
        $('mediaServerPlayerDeleteBody').innerHTML = `
            <div class="d-flex align-items-center gap-3 mb-3">
                ${avatarHtml(detail.player)}
                <div class="min-w-0">
                    <div class="fw-semibold text-truncate">${escapeHtml(detail.player.displayName)}</div>
                    <div class="small text-muted text-truncate">@${escapeHtml(detail.player.username)}</div>
                </div>
            </div>
            <p class="mb-2">Deleting this player permanently removes:</p>
            <ul class="small ps-3 mb-2">
                <li>its sign-in on ${plural(counts.devices, 'device')}${counts.activeDevices ? ` (${fmtNumber(counts.activeDevices)} signed in now)` : ''};</li>
                <li>${plural(counts.itemStates, 'watch progress and My List entry', 'watch progress and My List entries')};</li>
                <li>${plural(counts.history, 'playback history entry', 'playback history entries')};</li>
                <li>its parental controls, PIN and library access.</li>
            </ul>
            <p class="small text-muted mb-0">Movies, shows, music and other players are not affected. This cannot be undone.</p>`;
        setTimeout(() => $('mediaServerPlayerDeleteConfirm')?.focus(), 50);
    } catch (err) {
        $('mediaServerPlayerDeleteBody').innerHTML = '';
        showDeleteError(err.message);
    }
}

function showDeleteError(message) {
    const box = $('mediaServerPlayerDeleteError');
    if (!box) return;
    box.textContent = message ?? '';
    box.classList.toggle('d-none', !message);
}

function onDeleteInput() {
    const typed = $('mediaServerPlayerDeleteConfirm').value.trim().toLowerCase();
    $('mediaServerPlayerDeleteBtn').disabled = !deleting || typed !== deleting.username;
}

async function confirmDelete(e) {
    e.preventDefault();
    if (!deleting) return;
    const typed = $('mediaServerPlayerDeleteConfirm').value.trim().toLowerCase();
    if (typed !== deleting.username) return;
    const button = $('mediaServerPlayerDeleteBtn');
    button.disabled = true;
    try {
        await mediaServerApi.deletePlayer(deleting.id, typed);
        closeModal('mediaServerPlayerDeleteModal');
        toast(`Deleted ${deleting.displayName}`, 'success');
        deleting = null;
        await loadAll();
    } catch (err) {
        showDeleteError(err.message);
        button.disabled = false;
    }
}


// ---------------------------------------------------------------------------
// Settings link & live state
// ---------------------------------------------------------------------------

/** Opens Settings on the System tab, whose first section is Security (control-panel sign-in). */
function openSecuritySettings() {
    document.getElementById('openSettingsBtn')?.click();
    document.querySelector('#settingsModal [data-bs-target="#systemTab"]')?.click();
}

const onStateEvent = (e) => {
    if (e.detail?.enabled) loadAll();
    else renderAll({ off: true });
};

const onVisibility = () => {
    if (document.visibilityState === 'visible') loadAll();
};


// ---------------------------------------------------------------------------
// Page lifecycle
// ---------------------------------------------------------------------------

registerPage('media-server-players', {
    mount: () => {
        mounted = true;
        data    = null;
        players = new Map();
        $('mediaServerPlayersReloadBtn')?.addEventListener('click', loadAll);
        $('mediaServerPlayersAddBtn')?.addEventListener('click', () => openForm());
        $('mediaServerPlayersEmptyAddBtn')?.addEventListener('click', () => openForm());
        $('mediaServerPlayersSecurityLink')?.addEventListener('click', openSecuritySettings);
        $('mediaServerPlayersList')?.addEventListener('click', onListClick);
        $('mediaServerPlayerSwatches')?.addEventListener('click', onSwatchClick);
        $('mediaServerPlayerDisplayName')?.addEventListener('input', updateAvatarPreview);
        $('mediaServerPlayerUsername')?.addEventListener('input', updateAvatarPreview);
        $('mediaServerPlayerLibrariesAll')?.addEventListener('change', syncLibraryList);
        $('mediaServerPlayerLibrariesSome')?.addEventListener('change', syncLibraryList);
        $('mediaServerPlayerPinClearBtn')?.addEventListener('click', clearPin);
        $('mediaServerPlayerForm')?.addEventListener('submit', saveForm);
        $('mediaServerPlayerForm')?.addEventListener('input', () => showFormError(null));
        $('mediaServerPlayerDevicesList')?.addEventListener('click', onDevicesClick);
        $('mediaServerPlayerSignOutAllBtn')?.addEventListener('click', signOutAllFromDevices);
        $('mediaServerPlayerDeleteConfirm')?.addEventListener('input', onDeleteInput);
        $('mediaServerPlayerDeleteForm')?.addEventListener('submit', confirmDelete);
        window.addEventListener('snacks:media-server-state', onStateEvent);
        document.addEventListener('visibilitychange', onVisibility);
        loadAll();
    },
    unmount: () => {
        mounted = false;
        loadGeneration++;
        clearTimeout(pollTimer);
        pollTimer = null;
        editing = devicesPlayer = deleting = null;
        window.removeEventListener('snacks:media-server-state', onStateEvent);
        document.removeEventListener('visibilitychange', onVisibility);
    },
});
