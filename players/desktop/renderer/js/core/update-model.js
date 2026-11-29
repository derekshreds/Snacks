// Self-update wording (DOM-free; tests/renderer/update-model.test.mjs). The state comes from the shell
// (electron/updater.cjs): { status: idle | checking | available | downloading | ready | error, version, percent,
// selfUpdate, reason, releaseUrl }.
//
//   noticeFor(update)              → { key, message, action: 'restart' | 'download' } or null — the boot toast
//   updateStatusText(update, device) → Settings → Updates, the line under "Snacks Player <version>"
//   autoUpdateText(update)         → Settings → Updates, what "Install updates automatically" says

/** The toast an update state calls for, or null (once per key and app session: core/update-notice.js). */
export function noticeFor(update) {
  if (!update || typeof update !== 'object' || typeof update.version !== 'string' || !update.version) return null;
  if (update.status === 'ready' && update.selfUpdate) {
    return { key: `ready:${update.version}`, message: `Update ready — Snacks Player ${update.version}`, action: 'restart' };
  }
  if (update.status === 'available') {
    return { key: `available:${update.version}`, message: `Snacks Player ${update.version} is available`, action: 'download' };
  }
  return null;
}

export function updateStatusText(update, device = {}) {
  if (device.updateCheck === false) return 'Update checks are off.';
  if (!update || typeof update !== 'object') return '';
  // An unpackaged run (npm start, the tests) never checks: never claim it is up to date.
  if (update.reason === 'development run' && update.status === 'idle') return 'Updates are not checked in a development run.';
  const version = typeof update.version === 'string' && update.version ? update.version : null;
  switch (update.status) {
    case 'checking': return 'Checking for updates…';
    case 'available': return version ? `Version ${version} is available.` : 'A new version is available.';
    case 'downloading': {
      const percent = Number.isFinite(update.percent) ? ` ${update.percent}%` : '';
      return version ? `Downloading version ${version}…${percent}` : `Downloading the update…${percent}`;
    }
    case 'ready':
      // An all-users Windows install whose administrator prompt was refused: the Player kept running.
      if (typeof update.error === 'string' && /administrator/i.test(update.error)) {
        return `${version ? `Version ${version} is ready.` : 'The update is ready.'} Windows needs an administrator’s OK to install it: restart and approve the prompt.`;
      }
      return version ? `Version ${version} is ready. Restart to finish installing it.` : 'The update is ready. Restart to finish installing it.';
    case 'error': return 'Couldn’t check for updates. It will try again later.';
    default: return 'Up to date.';
  }
}

export function autoUpdateText(update) {
  if (update && update.selfUpdate === false) {
    return `This build can’t update itself${update.reason ? ` (${update.reason})` : ''}. New versions show a notice with a download link.`;
  }
  return 'Downloads new versions in the background. You choose when to restart.';
}
