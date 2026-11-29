/**
 * The "Snacks vX.Y.Z is available" notice above every page.
 *
 * Reads /api/updates/status and says how to update this kind of install:
 * Docker gets the compose command, Unraid its own "update ready", the desktop
 * app updates itself (download progress, then "Update ready — Restart" with a
 * "Restart when idle" choice, since it never restarts mid-transcode). A worker
 * shows its master's version, or why the master turned it away. Dismissing
 * hides the notice until the next version (remembered in this browser only).
 */

import { updatesApi } from '../api.js';
import { escapeHtml } from '../utils/dom.js';
import { showConfirmModal } from '../utils/modal-controller.js';


const DISMISS_KEY = 'snacks.updateNotice.dismissed';
const SLOW_POLL   = 30 * 60 * 1000;   // the server checks GitHub at most every 12 h; this only re-reads its answer
const FAST_POLL   = 5 * 1000;         // while the desktop app downloads or waits to restart

function readDismissed() {
    try { return localStorage.getItem(DISMISS_KEY); } catch { return null; }
}

function writeDismissed(value) {
    try { localStorage.setItem(DISMISS_KEY, value); } catch { /* private window: dismissal lasts this page only */ }
}

export class UpdateNotice {

    constructor() {
        this._status    = null;
        this._timer     = null;
        this._dismissed = readDismissed();
        this._sessionDismissed = null;
    }

    /** First load, then keep the notice current. */
    start() {
        document.addEventListener('snacks:updates-changed', () => this.refresh());
        this.refresh();
    }

    async refresh() {
        clearTimeout(this._timer);
        try {
            this._status = await updatesApi.getStatus();
            this.render();
        } catch { /* signed out or offline: keep what is shown */ }

        const d    = this._status?.desktop;
        const fast = d && (d.state === 'checking' || d.state === 'downloading' || (d.state === 'downloaded' && d.restartMode));
        this._timer = setTimeout(() => this.refresh(), fast ? FAST_POLL : SLOW_POLL);
    }

    /** What the notice says, or null when there is nothing to say. */
    _content(s) {
        const kind    = s.installKind;
        const worker  = s.role === 'worker';
        const target  = s.targetVersion;
        const desktop = s.desktop || null;
        const notes   = s.releaseUrl
            ? ` <a href="${escapeHtml(s.releaseUrl)}" target="_blank" rel="noopener" class="update-notice-link">Release notes</a>`
            : '';

        // A worker the master turned away for its version: the most urgent thing to say.
        if (worker && s.masterRejection) {
            return {
                key:   `rejected:${s.masterRejection}`,
                tone:  'warning',
                icon:  'fa-triangle-exclamation',
                html:  `<strong>This worker can't join its master.</strong> ${escapeHtml(s.masterRejection)}. ${this._howTo(s)}`,
            };
        }

        if (desktop && desktop.state === 'installing' && desktop.version) {
            return {
                key:  `installing:${desktop.version}`,
                tone: 'info',
                icon: 'fa-circle-arrow-up',
                html: `<strong>Installing Snacks v${escapeHtml(desktop.version)}.</strong> Snacks restarts in a moment.`,
            };
        }

        // The desktop app downloaded an update: offer the restart.
        if (desktop && desktop.state === 'downloaded' && desktop.version) {
            const v = escapeHtml(desktop.version);
            const restartButtons = `
                    <button type="button" class="btn btn-sm btn-primary" data-update-restart="now" ${desktop.busy ? 'disabled title="A transcode is running"' : ''}>Restart</button>
                    <button type="button" class="btn btn-sm btn-outline-secondary" data-update-restart="idle">Restart when idle</button>`;

            // Winding down: nothing new starts; it restarts once what runs has finished. Restart now stops it at once.
            const wd = desktop.windingDown;
            if (wd) {
                const encodes = Number.isFinite(wd.encodes) ? wd.encodes : 0;
                const playbacks = Number.isFinite(wd.playbacks) ? wd.playbacks : 0;
                const parts = [];
                if (encodes > 0) parts.push(`${encodes} encode${encodes === 1 ? '' : 's'}`);
                if (playbacks > 0) parts.push(`${playbacks} playback${playbacks === 1 ? '' : 's'}`);
                const finishing = parts.length ? `finishing ${parts.join(' and ')}, then restarting` : 'restarting';
                const windows = desktop.needsClick ? ' Windows asks for an administrator\'s OK.' : '';
                return {
                    key:     `winding:${desktop.version}`,
                    tone:    'info',
                    icon:    'fa-hourglass-half',
                    html:    `<strong>Update ready: ${finishing}.</strong> New encodes wait until Snacks restarts.${windows}`,
                    actions: parts.length && desktop.restartMode !== 'force'
                        ? `<button type="button" class="btn btn-sm btn-outline-secondary" data-update-restart="force" data-update-running="${encodes}">Restart now</button>`
                        : '',
                };
            }

            // Windows: the administrator prompt was refused, or it is a worker that needs a click here.
            if (desktop.elevation === 'declined') {
                return {
                    key:     `declined:${desktop.version}`,
                    tone:    'warning',
                    icon:    'fa-shield-halved',
                    html:    `<strong>Snacks v${v} is ready, but Windows did not get an administrator's OK.</strong> Snacks kept running. Click Restart and approve the prompt.`,
                    actions: restartButtons,
                };
            }
            if (worker && desktop.needsClick) {
                return {
                    key:     `ready:${desktop.version}`,
                    tone:    'info',
                    icon:    'fa-circle-arrow-up',
                    html:    `<strong>Snacks v${v} is ready.</strong> On Windows a worker installs only after a click here: Windows asks for an administrator's OK.`,
                    actions: restartButtons,
                };
            }
            if (worker) {
                return {
                    key:  `ready:${desktop.version}`,
                    tone: 'info',
                    icon: 'fa-circle-arrow-up',
                    html: `<strong>Snacks v${v} is ready.</strong> This worker installs it when no transcode is running (managed by the master).`,
                };
            }
            if (desktop.restartMode) {
                return {
                    key:  `ready:${desktop.version}`,
                    tone: 'info',
                    icon: 'fa-circle-arrow-up',
                    html: desktop.busy || desktop.restartMode === 'idle'
                        ? `<strong>Snacks v${v} is ready.</strong> Restarting when no transcode is running…`
                        : `<strong>Snacks v${v} is ready.</strong> Restarting…`,
                };
            }
            const busyNote = desktop.busy ? ' <span class="text-muted">A transcode is running.</span>' : '';
            return {
                key:     `ready:${desktop.version}`,
                tone:    'info',
                icon:    'fa-circle-arrow-up',
                html:    `<strong>Update ready — Snacks v${v}.</strong>${busyNote}${notes}`,
                actions: restartButtons,
            };
        }

        if (desktop && desktop.state === 'downloading' && desktop.version) {
            const pct = Number.isFinite(desktop.percent) ? ` ${Math.round(desktop.percent)}%` : '';
            return {
                key:  `downloading:${desktop.version}`,
                tone: 'info',
                icon: 'fa-circle-arrow-down',
                html: `Downloading Snacks v${escapeHtml(desktop.version)}…${pct}`,
            };
        }

        // A container's in-container updater: the release needs a new image, the update went in, or it did not start.
        if (desktop && desktop.state === 'needs-image' && desktop.version) {
            const why = desktop.reason ? ` <span class="text-muted">(${escapeHtml(desktop.reason)})</span>` : '';
            return {
                key:  `needs-image:${desktop.version}`,
                tone: 'info',
                icon: 'fa-circle-arrow-up',
                html: `<strong>Snacks v${escapeHtml(desktop.version)} needs a new image.</strong>${why} ${this._howTo({ ...s, desktop: null })}${notes}`,
            };
        }
        if (desktop && desktop.state === 'rolled-back' && desktop.version) {
            return {
                key:  `rolled-back:${desktop.version}`,
                tone: 'warning',
                icon: 'fa-rotate-left',
                html: `<strong>The update to Snacks v${escapeHtml(desktop.version)} did not start.</strong> Snacks went back to v${escapeHtml(s.currentVersion)} and keeps running.`,
            };
        }
        if (desktop && desktop.state === 'updated') {
            return {
                key:  `updated:${s.currentVersion}`,
                tone: 'info',
                icon: 'fa-circle-check',
                html: `<strong>Snacks was updated to v${escapeHtml(s.currentVersion)}.</strong>${desktop.reason ? ` <span class="text-muted">(${escapeHtml(desktop.reason)})</span>` : ''}${notes}`,
            };
        }

        if (!s.updateAvailable || !target) return this._sandboxNote(s);

        const t = escapeHtml(target);
        let lead;
        if (!worker) {
            lead = `<strong>Snacks v${t} is available.</strong> You have v${escapeHtml(s.currentVersion)}.`;
        } else if (s.behindMaster) {
            lead = `<strong>The master runs Snacks v${escapeHtml(s.masterVersion || target)}.</strong> This worker runs v${escapeHtml(s.currentVersion)}.`;
        } else {
            lead = `<strong>Snacks v${t} is available.</strong> This worker runs v${escapeHtml(s.currentVersion)}; the master${s.masterHostname ? ` (${escapeHtml(s.masterHostname)})` : ''} manages its updates.`;
        }
        return {
            key:  `available:${target}`,
            tone: 'info',
            icon: 'fa-circle-arrow-up',
            html: `${lead} ${this._howTo(s)}${notes}`,
        };
    }

    /**
     * The one-time note when the Linux AppImage runs without Chromium's sandbox (this system blocks it): it does not block
     * anything; closing it is remembered on this install.
     */
    _sandboxNote(s) {
        if (!s.desktop?.unsandboxed) return null;
        return {
            key:  'sandbox-note',
            tone: 'info',
            icon: 'fa-shield-halved',
            html: '<strong>Snacks is running without Chromium’s sandbox</strong> because this system blocks it for AppImages. '
                + 'Install the .deb, or allow the AppImage with AppArmor (see “Linux: AppImage and AppArmor” in the Snacks README), to run it sandboxed.',
        };
    }

    /** How to update this install, as notice HTML. */
    _howTo(s) {
        const desktop = s.desktop || null;
        // A container with the in-container updater installs releases itself, like the desktop app.
        if ((s.installKind === 'docker' || s.installKind === 'unraid') && desktop && desktop.selfUpdate !== false) {
            if (s.role === 'worker') {
                return s.autoUpdate
                    ? 'It updates itself when no transcode is running.'
                    : `Automatic updates are off on the master${s.masterHostname ? ` (${escapeHtml(s.masterHostname)})` : ''}.`;
            }
            return s.autoUpdate
                ? 'This container is downloading it.'
                : 'Turn on “Install updates automatically” in Settings → System → Updates.';
        }
        switch (s.installKind) {
            case 'docker':
                return `Update with <code class="update-notice-cmd">${escapeHtml(s.updateCommand || 'docker compose pull && docker compose up -d')}</code>`
                    + ` <button type="button" class="btn btn-link btn-sm p-0 align-baseline update-notice-copy" title="Copy command"><i class="fas fa-copy"></i></button>`
                    + ` <span class="text-muted">(on Unraid, apply the container's “update ready” on the Docker tab)</span>`;
            case 'unraid':
                return 'Unraid shows “update ready” for this container on its Docker tab: apply it there.';
            case 'desktop':
                if (desktop && desktop.selfUpdate === false) {
                    return `This build can't update itself${desktop.reason ? ` (${escapeHtml(desktop.reason)})` : ''}: download it from the release page.`;
                }
                if (s.role === 'worker') {
                    return s.autoUpdate
                        ? 'It updates itself when no transcode is running.'
                        : `Automatic updates are off on the master${s.masterHostname ? ` (${escapeHtml(s.masterHostname)})` : ''}.`;
                }
                return s.autoUpdate
                    ? 'The desktop app is downloading it.'
                    : 'Turn on “Install updates automatically” in Settings → System → Updates, or download it from the release page.';
            default:
                return 'Download it from the release page.';
        }
    }

    render() {
        const host = document.getElementById('updateNotice');
        if (!host) return;

        const content = this._status ? this._content(this._status) : null;
        if (!content || content.key === this._dismissed || content.key === this._sessionDismissed) {
            host.hidden = true;
            host.innerHTML = '';
            return;
        }

        host.hidden = false;
        host.className = `update-notice update-notice-${content.tone}`;
        host.innerHTML = `
            <i class="fas ${content.icon} update-notice-icon" aria-hidden="true"></i>
            <div class="update-notice-text">${content.html}</div>
            ${content.actions ? `<div class="update-notice-actions">${content.actions}</div>` : ''}
            <button type="button" class="btn-close btn-close-white update-notice-close" aria-label="Dismiss"></button>`;

        host.querySelector('.update-notice-close')?.addEventListener('click', () => {
            // A ready-to-install prompt comes back on the next page load; every other notice stays dismissed until
            // the next version. The sandbox note is remembered by the install itself, not only this browser.
            if (content.key === 'sandbox-note') {
                this._sessionDismissed = content.key;
                updatesApi.dismissSandboxNote().catch(() => {});
            } else if (content.key.startsWith('ready:')) {
                this._sessionDismissed = content.key;
            } else {
                this._dismissed = content.key;
                writeDismissed(content.key);
            }
            this.render();
        });

        host.querySelector('.update-notice-copy')?.addEventListener('click', async () => {
            const text = host.querySelector('.update-notice-cmd')?.textContent || '';
            try {
                await navigator.clipboard.writeText(text);
                showToast('Command copied', 'success');
            } catch {
                showToast('Copy failed — select the command instead', 'warning');
            }
        });

        host.querySelectorAll('[data-update-restart]').forEach(btn => {
            btn.addEventListener('click', async () => {
                // Restart now during the wind-down stops what still runs: ask first. The queue keeps those items.
                if (btn.dataset.updateRestart === 'force') {
                    const n = Number(btn.dataset.updateRunning) || 0;
                    const ok = await showConfirmModal('Restart now?',
                        `${n === 1 ? 'The running encode stops' : `The ${n} running encodes stop`} and start again from the beginning after the restart.`,
                        'Restart now');
                    if (!ok) return;
                }
                host.querySelectorAll('[data-update-restart]').forEach(b => { b.disabled = true; });
                try {
                    await updatesApi.restart(btn.dataset.updateRestart);
                } catch (err) {
                    showToast('Restart request failed: ' + err.message, 'danger');
                }
                this.refresh();
            });
        });
    }
}
