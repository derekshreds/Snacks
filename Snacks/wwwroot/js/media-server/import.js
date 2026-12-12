/**
 * `/media-server/import` page (optional media server module): import watch
 * history from Plex or Jellyfin into Snacks profiles.
 *
 * Per source (tabs): the server's accounts from
 * `GET /api/media-server/watch-import/{source}/users`, each mapped by the
 * administrator to an existing profile, to a new one (username, display name
 * and a password typed here, sent once and never kept), or skipped — the
 * default: a name match is only shown as a hint, the page never maps by itself.
 * Preview runs without writing; Import creates the new profiles, saves the
 * mappings and writes. Both run on the server; the page polls
 * `GET /api/media-server/watch-import/run` while one is going. Below: the
 * opt-in scheduled sync of the mapped accounts (off by default).
 *
 * Control-panel sign-in off: the API answers `admin_auth_required` and the
 * page says why instead. Account, profile and title names are untrusted text:
 * everything is escaped.
 */

import { registerPage }   from '../core/navigation.js';
import { mediaServerApi } from './api.js';
import { escapeHtml }     from '../utils/dom.js';
import { showConfirmModal } from '../utils/modal-controller.js';
import { fmtNumber, relativeTime, openSecuritySettings, toast, visiblePoller } from './playback-format.js';


// ---------------------------------------------------------------------------
// Constants & state
// ---------------------------------------------------------------------------

const POLL_MS = 1500;

const $ = (id) => document.getElementById(id);

let mounted    = false;
let generation = 0;
let overview   = null;   // { sources, run }
let active     = null;   // 'plex' | 'jellyfin'
let accounts   = null;   // { serverId, users, profiles } of the active source
let choices    = [];     // per user: { mode: 'skip'|'profile'|'create', profileId, username, displayName, password, household }
let run        = null;   // the current or last run
let poller     = null;


// ---------------------------------------------------------------------------
// Loading
// ---------------------------------------------------------------------------

async function loadOverview() {
    const mine = ++generation;
    try {
        const next = await mediaServerApi.getWatchImport();
        if (!mounted || mine !== generation) return;
        overview = next;
        run = next.run;
        showState('content');
        if (!active || !overview.sources.some(s => s.source === active)) {
            active = (overview.sources.find(s => s.configured) ?? overview.sources[0])?.source ?? null;
        }
        renderTabs();
        renderSchedule();
        renderRun();
        await loadAccounts();
        poller?.schedule();
    } catch (err) {
        if (mounted && mine === generation) showFailure(err);
    }
}

async function loadAccounts() {
    const source = currentSource();
    accounts = null;
    choices  = [];
    $('mediaServerImportNotConfigured').classList.toggle('d-none', !!source?.configured);
    $('mediaServerImportAccounts').classList.toggle('d-none', !source?.configured);
    if (!source?.configured) {
        $('mediaServerImportNotConfiguredTitle').textContent = `${source?.name ?? 'This source'} is not set up`;
        return;
    }
    $('mediaServerImportUsersLoading').classList.remove('d-none');
    $('mediaServerImportUsers').innerHTML = '';
    const mine = generation;
    try {
        const next = await mediaServerApi.getWatchImportUsers(source.source);
        if (!mounted || mine !== generation || active !== source.source) return;
        accounts = next;
        choices  = next.users.map(u => ({
            mode:        u.mappedTo != null && next.profiles.some(p => p.id === u.mappedTo) ? 'profile' : 'skip',
            profileId:   u.mappedTo ?? null,
            username:    u.suggestedUsername ?? '',
            displayName: u.name ?? '',
            password:    '',
            household:   true,
        }));
        hideError();
        renderAccounts();
    } catch (err) {
        if (mounted && mine === generation) showFailure(err);
    } finally {
        if (mine === generation) $('mediaServerImportUsersLoading').classList.add('d-none');
    }
}

function currentSource() {
    return overview?.sources.find(s => s.source === active) ?? null;
}


// ---------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------

function renderTabs() {
    $('mediaServerImportTabs').innerHTML = (overview?.sources ?? []).map(s => `
        <li class="nav-item" role="presentation">
            <button type="button" class="nav-link ${s.source === active ? 'active' : ''}" data-source="${escapeHtml(s.source)}" role="tab">
                ${escapeHtml(s.name)}${s.configured ? '' : ' <span class="badge text-bg-secondary ms-1">Not set up</span>'}
            </button>
        </li>`).join('');
}

function renderAccounts() {
    const body = $('mediaServerImportUsers');
    if (!accounts) { body.innerHTML = ''; return; }
    if (accounts.users.length === 0) {
        body.innerHTML = '<tr><td colspan="2" class="text-muted small py-3 text-center">The server lists no accounts.</td></tr>';
        return;
    }
    const profiles = accounts.profiles;
    const nameOf = (id) => profiles.find(p => p.id === id)?.name ?? '';
    body.innerHTML = accounts.users.map((u, i) => {
        const c = choices[i];
        const who = `
            <div class="fw-semibold">${escapeHtml(u.name)}${u.owner ? ' <span class="badge text-bg-secondary ms-1">Owner</span>' : ''}</div>
            ${u.email ? `<small class="text-muted">${escapeHtml(u.email)}</small>` : ''}`;
        if (!u.importable) {
            return `<tr><td>${who}</td><td><small class="text-muted"><i class="fas fa-circle-info me-1"></i>${escapeHtml(u.note ?? 'Its history cannot be read.')}</small></td></tr>`;
        }
        const selected = c.mode === 'profile' ? `p:${c.profileId}` : c.mode;
        const options = [
            `<option value="skip" ${selected === 'skip' ? 'selected' : ''}>Skip</option>`,
            ...profiles.map(p => `<option value="p:${p.id}" ${selected === `p:${p.id}` ? 'selected' : ''}>${escapeHtml(p.name)} (${escapeHtml(p.username)})</option>`),
            `<option value="create" ${selected === 'create' ? 'selected' : ''}>Create a new profile&hellip;</option>`,
        ].join('');
        const hints = [];
        if (u.mappedTo != null && nameOf(u.mappedTo)) hints.push(`Imported into ${escapeHtml(nameOf(u.mappedTo))} before.`);
        else if (u.suggestion != null && nameOf(u.suggestion)) hints.push(`A profile has the same name: ${escapeHtml(nameOf(u.suggestion))}.`);
        const create = c.mode !== 'create' ? '' : `
            <div class="row g-2 mt-1">
                <div class="col-12 col-md-4">
                    <label class="form-label small mb-0" for="mediaServerImportUser${i}Username">Username</label>
                    <input class="form-control form-control-sm" id="mediaServerImportUser${i}Username" data-index="${i}" data-field="username" autocomplete="off" value="${escapeHtml(c.username)}">
                </div>
                <div class="col-12 col-md-4">
                    <label class="form-label small mb-0" for="mediaServerImportUser${i}DisplayName">Display name</label>
                    <input class="form-control form-control-sm" id="mediaServerImportUser${i}DisplayName" data-index="${i}" data-field="displayName" autocomplete="off" value="${escapeHtml(c.displayName)}">
                </div>
                <div class="col-12 col-md-4">
                    <label class="form-label small mb-0" for="mediaServerImportUser${i}Password">Password</label>
                    <input class="form-control form-control-sm" type="password" id="mediaServerImportUser${i}Password" data-index="${i}" data-field="password" autocomplete="new-password" value="${escapeHtml(c.password)}">
                </div>
                <div class="col-12">
                    <div class="form-check form-switch mb-0">
                        <input class="form-check-input" type="checkbox" role="switch" id="mediaServerImportUser${i}Household" data-index="${i}" data-field="household" ${c.household ? 'checked' : ''}>
                        <label class="form-check-label small" for="mediaServerImportUser${i}Household"><strong>Household profile</strong>
                            <span class="text-muted">· listed on devices where a household member signed in, so family members switch without a password</span></label>
                    </div>
                </div>
            </div>`;
        return `
            <tr>
                <td>${who}</td>
                <td>
                    <select class="form-select form-select-sm" id="mediaServerImportUser${i}Target" data-index="${i}" data-field="target" aria-label="Import ${escapeHtml(u.name)} into">${options}</select>
                    ${hints.length ? `<small class="text-muted d-block mt-1">${hints.join(' ')}</small>` : ''}
                    ${create}
                </td>
            </tr>`;
    }).join('');
}

function renderSchedule() {
    const source = currentSource();
    const card = $('mediaServerImportSchedule');
    card.classList.toggle('d-none', !source?.configured);
    if (!source) return;
    const enabled = $('mediaServerImportScheduleEnabled');
    enabled.checked  = !!source.schedule.enabled;
    enabled.disabled = source.mappedAccounts === 0 && !source.schedule.enabled;
    $('mediaServerImportScheduleInterval').innerHTML = source.schedule.choices
        .map(h => `<option value="${h}" ${h === source.schedule.intervalHours ? 'selected' : ''}>${h === 1 ? 'hour' : `${h} hours`}</option>`).join('');
    const last = source.lastRun;
    const text = $('mediaServerImportLastRun');
    if (source.mappedAccounts === 0) text.textContent = 'Import an account first: the sync re-imports the accounts mapped by an import.';
    else if (!last) text.textContent = 'Not run yet.';
    else if (!last.succeeded) text.textContent = `Last ${last.kind === 'sync' ? 'sync' : 'import'} ${relativeTime(last.at)}: ${last.error ?? 'failed'}`;
    else text.textContent = `Last ${last.kind === 'sync' ? 'sync' : 'import'} ${relativeTime(last.at)}: ${fmtNumber(last.newlyWatched)} watched, ${fmtNumber(last.resumeImported)} resume points, ${fmtNumber(last.unmatched)} unmatched.`;
}

function renderRun() {
    const card = $('mediaServerImportResults');
    // This source's last run, or any run going on (one at a time across sources).
    const visible = !!run && run.state !== 'idle' && (run.source === active || run.state === 'running');
    card.classList.toggle('d-none', !visible);
    if (!visible) return;
    const kind = run.kind === 'preview' ? 'Preview' : run.kind === 'sync' ? 'Scheduled sync' : 'Import';
    const state = run.state === 'running' ? '<span class="spinner-border spinner-border-sm ms-2" role="status"></span>'
        : run.state === 'failed' ? ' <span class="badge text-bg-danger ms-1">Failed</span>'
        : run.kind === 'preview' ? ' <span class="badge text-bg-info ms-1">Nothing was written</span>'
        : ' <span class="badge text-bg-success ms-1">Done</span>';
    $('mediaServerImportResultsTitle').innerHTML = `<i class="fas fa-list-check me-2"></i>${kind}${state}`;
    $('mediaServerImportResultsStep').textContent = run.state === 'running' ? (run.step ?? '') : run.finishedAt ? relativeTime(run.finishedAt) : '';
    const rows = (run.users ?? []).map(r => {
        const target = `${escapeHtml(r.profileName)}${r.created ? ' <span class="badge text-bg-success ms-1">New</span>' : ''}${r.playerUserId == null && run.kind === 'preview' ? ' <span class="badge text-bg-secondary ms-1">To create</span>' : ''}`;
        if (r.error || !r.counts) {
            return `<tr><td>${escapeHtml(r.sourceUserName)}</td><td>${target}</td><td colspan="4" class="text-danger small">${escapeHtml(r.error ?? 'Failed.')}</td></tr>`;
        }
        const c = r.counts;
        const watched = `${fmtNumber(c.newlyWatched)} newly watched<br><small class="text-muted">${fmtNumber(c.watched)} watched there · ${fmtNumber(c.alreadyWatched)} already watched${c.keptUnwatched ? ` · ${fmtNumber(c.keptUnwatched)} kept un-watched` : ''}${c.keptInProgress ? ` · ${fmtNumber(c.keptInProgress)} kept in progress` : ''}</small>`;
        const resume = `${fmtNumber(c.resumeImported)} resume points<br><small class="text-muted">${fmtNumber(c.inProgress)} in progress there${c.resumeSkipped ? ` · ${fmtNumber(c.resumeSkipped)} left out (snacks has its own state)` : ''}</small>`;
        const missed = `${fmtNumber(c.unmatched)} unmatched${c.notVisible ? `<br><small class="text-muted">${fmtNumber(c.notVisible)} not allowed for this profile</small>` : ''}`;
        const list = (r.unmatched ?? []).length === 0 ? '' : `
            <details class="mt-1"><summary class="small text-muted">Unmatched titles</summary>
                <ul class="small mb-0 mt-1">${r.unmatched.map(t => `<li>${escapeHtml(t)}</li>`).join('')}</ul>
                ${c.unmatched > r.unmatched.length ? `<small class="text-muted">and ${fmtNumber(c.unmatched - r.unmatched.length)} more</small>` : ''}
            </details>`;
        return `<tr><td>${escapeHtml(r.sourceUserName)}</td><td>${target}</td><td>${watched}</td><td>${resume}</td><td>${missed}${list}</td></tr>`;
    }).join('');
    $('mediaServerImportResultsBody').innerHTML = `
        ${run.error ? `<div class="alert alert-danger small mb-2">${escapeHtml(run.error)}</div>` : ''}
        ${rows ? `<div class="table-responsive"><table class="table table-sm align-middle mb-0">
            <thead><tr><th>Account</th><th>Profile</th><th>Watched</th><th>In progress</th><th>Not matched</th></tr></thead>
            <tbody>${rows}</tbody></table></div>` : `<small class="text-muted">${escapeHtml(run.step ?? 'Starting…')}</small>`}`;
}


// ---------------------------------------------------------------------------
// Actions
// ---------------------------------------------------------------------------

function assignments(withPasswords) {
    if (!accounts) return [];
    return accounts.users.flatMap((u, i) => {
        const c = choices[i];
        if (!u.importable || c.mode === 'skip') return [];
        if (c.mode === 'profile') return [{ sourceUserId: u.id, playerUserId: c.profileId }];
        const create = { username: c.username.trim(), displayName: c.displayName.trim(), household: c.household };
        if (withPasswords) create.password = c.password;
        return [{ sourceUserId: u.id, create }];
    });
}

async function start(write) {
    const source = currentSource();
    const users = assignments(write);
    if (!source || users.length === 0) {
        toast('Choose a profile for at least one account (or create one).', 'warning');
        return;
    }
    if (write) {
        const creating = users.filter(u => u.create).length;
        const ok = await showConfirmModal('Import watch history',
            `<p class="mb-2">Import ${users.length === 1 ? 'one account' : `${users.length} accounts`} from ${escapeHtml(source.name)}${creating ? `, creating ${creating === 1 ? 'one new profile' : `${creating} new profiles`}` : ''}?</p>
             <p class="mb-0 small text-muted">There is no undo: titles marked watched stay watched (each can still be un-watched in a player). Nothing already watched in snacks is un-marked.</p>`,
            'Import');
        if (!ok) return;
    }
    setBusy(true);
    try {
        run = write ? await mediaServerApi.runWatchImport(source.source, { users }) : await mediaServerApi.previewWatchImport(source.source, { users });
        if (write) choices.forEach(c => { c.password = ''; });
        hideError();
        renderAccounts();
        renderRun();
        poller?.now();
    } catch (err) {
        showFailure(err);
    } finally {
        setBusy(run?.state === 'running');
    }
}

async function pollRun() {
    if (!mounted) return;
    const wasRunning = run?.state === 'running';
    try {
        run = await mediaServerApi.getWatchImportRun();
    } catch (err) {
        showFailure(err);
        return;
    }
    renderRun();
    setBusy(run.state === 'running');
    if (wasRunning && run.state !== 'running' && run.kind !== 'preview') {
        // An import or sync just ended: the mappings and the last run changed.
        const next = await mediaServerApi.getWatchImport().catch(() => null);
        if (next && mounted) {
            overview = next;
            renderTabs();
            renderSchedule();
            if (run.kind === 'import') await loadAccounts();
        }
    }
}

async function saveSchedule() {
    const source = currentSource();
    if (!source) return;
    const body = { enabled: $('mediaServerImportScheduleEnabled').checked, intervalHours: Number($('mediaServerImportScheduleInterval').value) };
    try {
        const saved = await mediaServerApi.saveWatchImportSchedule(source.source, body);
        source.schedule = saved.schedule;
        renderSchedule();
        toast(saved.schedule.enabled ? `${source.name} sync is on.` : `${source.name} sync is off.`, 'success');
    } catch (err) {
        showFailure(err);
        renderSchedule();
    }
}

function setBusy(busy) {
    for (const id of ['mediaServerImportPreviewBtn', 'mediaServerImportRunBtn']) {
        const button = $(id);
        if (button) button.disabled = busy;
    }
}

function onAccountsInput(e) {
    const index = Number(e.target.dataset.index);
    const field = e.target.dataset.field;
    if (!Number.isInteger(index) || !choices[index]) return;
    const c = choices[index];
    if (field === 'target') {
        const value = e.target.value;
        if (value === 'skip' || value === 'create') c.mode = value;
        else { c.mode = 'profile'; c.profileId = Number(value.slice(2)); }
        renderAccounts();
    } else if (field === 'username' || field === 'displayName' || field === 'password') {
        c[field] = e.target.value;
    } else if (field === 'household') {
        c.household = e.target.checked;
    }
}

function onTabClick(e) {
    const button = e.target.closest('[data-source]');
    if (!button || button.dataset.source === active) return;
    active = button.dataset.source;
    renderTabs();
    renderSchedule();
    renderRun();
    loadAccounts();
}

function openConnections() {
    document.getElementById('openSettingsBtn')?.click();
    document.querySelector('[data-bs-target="#integrationsTab"]')?.click();
    const servers = document.getElementById('plexEnabled')?.closest('details');
    if (servers) {
        servers.open = true;
        servers.scrollIntoView({ block: 'start' });
    }
}


// ---------------------------------------------------------------------------
// States
// ---------------------------------------------------------------------------

function showState(which) {
    $('mediaServerImportAuthOff').classList.toggle('d-none', which !== 'auth');
    $('mediaServerImportOff').classList.toggle('d-none', which !== 'off');
    $('mediaServerImportContent').classList.toggle('d-none', which !== 'content');
}

function showFailure(err) {
    if (err?.code === 'admin_auth_required') { showState('auth'); return; }
    if (err?.code === 'server_disabled') { showState('off'); return; }
    const box = $('mediaServerImportError');
    box.textContent = err?.message || 'Something went wrong.';
    box.classList.remove('d-none');
}

function hideError() {
    $('mediaServerImportError')?.classList.add('d-none');
}


// ---------------------------------------------------------------------------
// Page
// ---------------------------------------------------------------------------

registerPage('media-server-import', {
    mount: () => {
        mounted  = true;
        overview = null;
        accounts = null;
        choices  = [];
        run      = null;
        $('mediaServerImportRefreshBtn')?.addEventListener('click', loadOverview);
        $('mediaServerImportSecurityLink')?.addEventListener('click', openSecuritySettings);
        $('mediaServerImportConnectionsLink')?.addEventListener('click', openConnections);
        $('mediaServerImportTabs')?.addEventListener('click', onTabClick);
        $('mediaServerImportUsers')?.addEventListener('change', onAccountsInput);
        $('mediaServerImportUsers')?.addEventListener('input', onAccountsInput);
        $('mediaServerImportPreviewBtn')?.addEventListener('click', () => start(false));
        $('mediaServerImportRunBtn')?.addEventListener('click', () => start(true));
        $('mediaServerImportScheduleEnabled')?.addEventListener('change', saveSchedule);
        $('mediaServerImportScheduleInterval')?.addEventListener('change', saveSchedule);
        poller = visiblePoller(pollRun, () => (run?.state === 'running' ? POLL_MS : null));
        loadOverview();
    },
    unmount: () => {
        mounted = false;
        generation++;
        poller?.stop();
        poller = null;
    },
});
