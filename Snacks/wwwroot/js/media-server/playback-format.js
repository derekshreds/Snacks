/**
 * Shared helpers of the media server's playback pages (Now playing,
 * History, Encoders, Background jobs): number, size, time and method
 * formatting, and a poller that runs only while its page is mounted and the
 * browser tab is visible (a hidden tab makes no requests; becoming visible
 * again refreshes at once).
 */

import { escapeHtml } from '../utils/dom.js';


// ---------------------------------------------------------------------------
// Formatting
// ---------------------------------------------------------------------------

export const fmtNumber = (n) => Number(n ?? 0).toLocaleString();

export function plural(n, one, many = `${one}s`) {
    return `${fmtNumber(n)} ${n === 1 ? one : many}`;
}

/** "1.2 GB" (binary units, like the other media server pages). */
export function formatBytes(bytes) {
    if (bytes == null || !Number.isFinite(Number(bytes))) return '—';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let value = Number(bytes);
    let unit  = 0;
    while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
    return `${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
}

/** "1:02:03" / "4:05" — a media position. */
export function formatClock(seconds) {
    if (seconds == null || !Number.isFinite(Number(seconds))) return '—';
    const total = Math.max(0, Math.floor(Number(seconds)));
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const s = total % 60;
    const mm = h > 0 ? String(m).padStart(2, '0') : String(m);
    return `${h > 0 ? `${h}:` : ''}${mm}:${String(s).padStart(2, '0')}`;
}

/** "2 h 05 min" / "42 min" / "35 s" — a span of time. */
export function formatSpan(seconds) {
    if (seconds == null || !Number.isFinite(Number(seconds))) return '—';
    const total = Math.max(0, Math.round(Number(seconds)));
    if (total < 60) return `${total} s`;
    const minutes = Math.round(total / 60);
    if (minutes < 60) return `${minutes} min`;
    return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min`;
}

/** "5 minutes ago" / "in 2 hours" relative to now. */
export function relativeTime(iso) {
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

/** Local date and time, e.g. "Nov 1, 2026, 14:05". */
export function formatWhen(iso) {
    if (!iso) return '—';
    return new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
}

export const METHODS = {
    directPlay:   { text: 'Direct Play',   cls: 'text-bg-success', icon: 'fa-play' },
    directStream: { text: 'Direct Stream', cls: 'text-bg-info',    icon: 'fa-shuffle' },
    transcode:    { text: 'Transcode',     cls: 'text-bg-warning', icon: 'fa-gears' },
};

/** A method badge (escaped). */
export function methodBadge(method) {
    const label = METHODS[method] ?? { text: method ?? 'Unknown', cls: 'text-bg-secondary', icon: 'fa-circle-question' };
    return `<span class="badge ${label.cls}"><i class="fas ${label.icon} me-1"></i>${escapeHtml(label.text)}</span>`;
}

/** "this server" for the local producer, else the node's host name. */
export function producerName(producer) {
    return !producer || producer === 'local' ? 'this server' : producer;
}

/** A device id as people read it ("VideoToolbox", "CPU" …). */
export function deviceLabel(device) {
    const known = { videotoolbox: 'VideoToolbox', apple: 'VideoToolbox', cpu: 'CPU', nvidia: 'NVIDIA', intel: 'Intel Quick Sync', amd: 'AMD', vaapi: 'VA-API' };
    return known[device] ?? device ?? '—';
}

/** Shows a toast (`showToast` from site.js renders the message as plain text). */
export function toast(text, type = 'info') {
    window.showToast?.(text, type);
}

/** Opens Settings → Media Server. */
export function openMediaServerSettings() {
    document.getElementById('openSettingsBtn')?.click();
    document.querySelector('[data-bs-target="#mediaServerTab"]')?.click();
}

/** Opens Settings → System (control-panel sign-in lives there). */
export function openSecuritySettings() {
    document.getElementById('openSettingsBtn')?.click();
    document.querySelector('[data-bs-target="#systemTab"]')?.click();
}


// ---------------------------------------------------------------------------
// Visible-only polling
// ---------------------------------------------------------------------------

/**
 * A poller for a mounted page: `tick()` runs after `interval()` milliseconds
 * (re-read after every tick, so the page can poll fast while something
 * happens and slowly or not at all — `null` — otherwise), only while the tab
 * is visible. Becoming visible again ticks at once. `stop()` on unmount.
 *
 * @param {() => Promise<void>} tick
 * @param {() => number|null} interval
 */
export function visiblePoller(tick, interval) {
    let timer   = null;
    let running = true;
    let busy    = false;

    const schedule = () => {
        clearTimeout(timer);
        timer = null;
        if (!running || document.hidden) return;
        const ms = interval();
        if (ms == null) return;
        timer = setTimeout(run, ms);
    };
    const run = async () => {
        if (!running || busy) return;
        busy = true;
        try { await tick(); }
        finally { busy = false; schedule(); }
    };
    const onVisibility = () => {
        if (document.hidden) { clearTimeout(timer); timer = null; }
        else run();
    };
    document.addEventListener('visibilitychange', onVisibility);

    return {
        /** Re-arms the timer (after a manual refresh, or when the interval changed). */
        schedule,
        /** Ticks now (a SignalR hint, the Refresh button). */
        now: run,
        stop() {
            running = false;
            clearTimeout(timer);
            document.removeEventListener('visibilitychange', onVisibility);
        },
    };
}
