/**
 * Settings → System → Updates.
 *
 * Two switches saved the moment they change: the release check (on by default)
 * and automatic updates for the desktop app (opt-in). On a cluster master they
 * are also the policy its workers follow. On a worker the master owns them, so
 * the switches give way to "Managed by the master (<hostname>)" and the policy
 * in effect is shown read-only.
 */

import { updatesApi } from '../../api.js';


/** Last status loaded, so a failed save can put the switches back. */
let lastStatus = null;

function el(id) { return document.getElementById(id); }

/** One-line description of what automatic updates do for this kind of install. */
function autoUpdateHint(status) {
    switch (status.installKind) {
        case 'desktop': {
            if (status.desktop?.selfUpdate === false) {
                const why = status.desktop.reason ? ` (${status.desktop.reason})` : '';
                return `This build can't update itself${why}: new releases show a notice with a download link.`
                    + (status.role === 'master' ? ' Desktop workers in this cluster still follow this setting.' : '');
            }
            // Windows: the installer needs an administrator's OK, so it installs only after a click on Restart.
            const how = status.desktop?.needsClick
                ? 'This app downloads updates in the background; you install one with Restart (Windows asks for an administrator\'s OK). Before it restarts it finishes the running encodes and starts no new ones.'
                : 'This app downloads updates in the background and never restarts while a transcode is running: before it restarts it finishes the running encodes and starts no new ones.';
            return status.role === 'master'
                ? `${how} Desktop workers in this cluster follow this setting and this master's version.`
                : how;
        }
        case 'docker':
        case 'unraid':
            // An image with the in-container updater installs server releases itself, like the desktop app.
            if (status.desktop && status.desktop.selfUpdate !== false) {
                const how = 'This container downloads updates into its app folder and, once you click Restart, finishes the running encodes and restarts into them. A release that needs a new image still asks for one.';
                return status.role === 'master'
                    ? `${how} Workers in this cluster that update themselves follow this setting and this master's version.`
                    : how;
            }
            return status.role === 'master'
                ? 'Containers never update themselves. This setting lets desktop workers in this cluster follow this master\'s version.'
                : 'Containers never update themselves: this setting applies to the desktop app only.';
        default:
            return status.role === 'master'
                ? 'This install does not update itself. This setting lets desktop workers in this cluster follow this master\'s version.'
                : 'This install does not update itself: this setting applies to the desktop app only.';
    }
}

/** "Snacks 3.0.0 · latest 3.1.0, checked 2 hours ago". */
function versionLine(status) {
    const parts = [`Snacks ${status.currentVersion}`];
    if (status.role === 'worker') {
        if (status.targetVersion) parts.push(`the master runs v${status.masterVersion ?? status.targetVersion}`);
    } else if (status.latestVersion) {
        let text = status.updateAvailable ? `v${status.latestVersion} is available` : 'up to date';
        if (status.checkedAtUtc) {
            const d = new Date(status.checkedAtUtc);
            if (!isNaN(d.getTime())) text += ` (checked ${d.toLocaleString()})`;
        }
        parts.push(text);
    } else if (status.checkEnabled) {
        parts.push('not checked yet');
    }
    return parts.join(' · ');
}

function paint(status) {
    lastStatus = status;
    const managed = status.role === 'worker';

    el('updatesVersionLine').textContent = versionLine(status);
    el('updatesManaged').style.display  = managed ? '' : 'none';
    el('updatesSwitches').style.display = managed ? 'none' : '';

    if (managed) {
        el('updatesManagedBy').textContent = status.managedBy || 'Managed by the master';
        const policy = status.masterHostname
            ? `Release check ${status.checkEnabled ? 'on' : 'off'} · automatic updates ${status.autoUpdate ? 'on' : 'off'}. `
              + (status.installKind === 'desktop' || (status.desktop && status.desktop.selfUpdate !== false)
                  ? (!status.autoUpdate ? 'This worker waits for you to update it.'
                     : status.desktop?.needsClick ? 'This worker downloads the master\'s version; on Windows it installs once someone clicks Restart here.'
                     : 'This worker installs the master\'s version by itself when no transcode is running.')
                  : 'Containers are updated by you; the master\'s dashboard shows how.')
            : 'This worker follows the master\'s update settings once it connects.';
        el('updatesManagedDetail').textContent = policy;
        return;
    }

    const check = el('updatesCheckEnabled');
    const auto  = el('updatesAutoUpdate');
    check.checked  = !!status.settings?.checkEnabled;
    check.disabled = !!status.checkLocked;
    auto.checked   = !!status.settings?.autoUpdate;
    el('updatesCheckHint').textContent = status.checkLocked
        ? 'Turned off by the SNACKS_UPDATE_CHECK environment variable.'
        : 'Asks GitHub for the latest release at most every 12 hours. Sends nothing that identifies you or this machine.';
    el('updatesAutoUpdateHint').textContent = autoUpdateHint(status);
}

async function save() {
    const status = el('updatesSaveStatus');
    const body = {
        checkEnabled: el('updatesCheckEnabled').checked,
        autoUpdate:   el('updatesAutoUpdate').checked,
    };
    try {
        const res = await updatesApi.saveSettings(body);
        if (!res.success) throw new Error(res.error || 'Save failed');
        status.style.display = '';
        clearTimeout(save._t);
        save._t = setTimeout(() => { status.style.display = 'none'; }, 2000);
        await loadUpdatesPanel();
        document.dispatchEvent(new CustomEvent('snacks:updates-changed'));
    } catch (err) {
        if (lastStatus) paint(lastStatus);
        showToast('Could not save update settings: ' + err.message, 'danger');
    }
}

/** Wires the switches once at startup. */
export function initUpdatesPanel() {
    el('updatesCheckEnabled')?.addEventListener('change', save);
    el('updatesAutoUpdate')?.addEventListener('change', save);
}

/** Reloads the panel (called whenever the settings modal opens). */
export async function loadUpdatesPanel() {
    if (!el('updatesVersionLine')) return;
    try {
        paint(await updatesApi.getStatus());
    } catch { /* non-fatal: the switches keep their last state */ }
}
