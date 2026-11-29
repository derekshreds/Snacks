// Self-update notices (the shell's 'update' events, electron/updater.cjs): a toast once per version and app session —
// "Update ready — Snacks Player 1.1.0" with Restart when it was downloaded (automatic updates on, a build that can
// replace itself), else "Snacks Player 1.1.0 is available" with Download (the releases page). Settings → Updates keeps
// the same state and actions for later. Wording: core/update-model.js.

import { shell } from './shell.js';
import { toast } from '../components/toast.js';
import { noticeFor } from './update-model.js';

const ACTIONS = {
  restart: { label: 'Restart', onSelect: () => { shell.updates.restart().catch(() => {}); } },
  download: { label: 'Download', onSelect: () => { shell.updates.download().catch(() => {}); } },
};

let started = false;

/** Subscribes once at boot. */
export function startUpdateNotices() {
  if (started || !shell.available) return;
  started = true;
  const told = new Set();
  const show = (update) => {
    const notice = noticeFor(update);
    if (!notice || told.has(notice.key)) return;
    told.add(notice.key);
    toast(notice.message, { kind: 'info', id: 'update', action: ACTIONS[notice.action] });
  };
  shell.on('update', (event) => { show(event?.update); noteUnsandboxed(event?.update); });
  shell.updates.getState().then((update) => { show(update); noteUnsandboxed(update); }, () => {});
}

/**
 * Once per install (device preference sandboxNoteSeen): the Linux AppImage started without Chromium's sandbox because
 * this system blocks it (electron/linux-sandbox.cjs). It does not block anything; the .deb or an AppArmor profile gives
 * the sandboxed setup.
 */
function noteUnsandboxed(update) {
  if (!update?.unsandboxed || shell.prefs.get().device.sandboxNoteSeen) return;
  toast(SANDBOX_NOTE, { kind: 'info', id: 'sandbox', duration: 20000, action: { label: 'OK', onSelect: () => {} } });
  shell.prefs.set({ device: { sandboxNoteSeen: true } }).catch(() => {});
}

export const SANDBOX_NOTE = 'Snacks Player is running without Chromium’s sandbox: this system blocks it for AppImages. '
  + 'Install the .deb, or allow the AppImage with AppArmor (see the Snacks README), to run it sandboxed.';
