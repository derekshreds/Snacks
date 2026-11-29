/**
 * The desktop updater's decisions, kept free of Electron so they can be tested
 * with plain `node --test` (tests/update-decision.test.cjs). updater.js feeds
 * them the backend's desktop-update.json and acts on the answer.
 */

/** A backend report older than this is not trusted (backend restarting or stuck). */
const STALE_MS = 90 * 1000;

/** An install needs a backend report at most this old saying no transcode runs (the backend rewrites it every 2 s while
 *  a restart is pending, so a transcode that starts in the last few seconds before the install is the only gap). */
const FRESH_FOR_INSTALL_MS = 4 * 1000;

/** "Restart when idle" waits for this much quiet. */
const IDLE_BEFORE_RESTART_MS = 30 * 1000;

/** After a failed check or download, the same version is not retried for this long. */
const RETRY_AFTER_ERROR_MS = 4 * 60 * 60 * 1000;

const VERSION_RE = /^\d+\.\d+\.\d+$/;

/**
 * Reads the backend's file content. Null when it is unusable.
 *
 * @param {string} text
 * @param {number} now   ms since the epoch
 * @returns {{ state: object, writtenAt: number, ageMs: number } | null}
 */
function parseBridge(text, now) {
    try {
        const doc = JSON.parse(text);
        const writtenAt = Date.parse(doc.writtenAtUtc);
        if (!doc.state || typeof doc.state !== "object" || !Number.isFinite(writtenAt)) return null;
        return { state: doc.state, writtenAt, ageMs: now - writtenAt };
    } catch {
        return null;
    }
}

/** The target version the backend names, if it is a plain x.y.z (it goes into a download URL). */
function targetOf(state) {
    return typeof state?.targetVersion === "string" && VERSION_RE.test(state.targetVersion) ? state.targetVersion : null;
}

/**
 * What to do next.
 *
 * @param {object} input
 * @param {{ state: object, writtenAt: number, ageMs: number } | null} input.bridge
 * @param {number}  input.now
 * @param {boolean} input.supported     whether this build can replace itself
 * @param {string}  input.appVersion
 * @param {string|null} input.downloaded  version downloaded and ready
 * @param {string|null} input.busyWith    version being checked or downloaded
 * @param {Map<string, number>} input.failedAt version → time of its last failure
 * @param {boolean} input.installing
 * @param {boolean} [input.needsClick]    Windows: installs only after a person clicks Restart (never by itself)
 * @param {string|null} [input.declinedRestartAt]  the restart request whose administrator prompt was refused: it is not
 *                                        retried, a new click is
 * @returns {{ type: "none"|"unsupported"|"download"|"install", version?: string, reason?: string }}
 */
function nextAction({ bridge, now, supported, appVersion, downloaded, busyWith, failedAt, installing, needsClick = false, declinedRestartAt = null }) {
    if (!bridge || bridge.ageMs > STALE_MS) return { type: "none", reason: "no fresh backend report" };
    if (installing) return { type: "none", reason: "installing" };

    const s = bridge.state;
    const target = targetOf(s);

    if (!supported) return target ? { type: "unsupported", version: target } : { type: "none" };

    // 1. Download the target the backend names. It names one only while automatic updates are allowed (on a cluster
    //    worker: by its master, capped at the master's major version).
    if (target && target !== appVersion && target !== downloaded && target !== busyWith) {
        const lastFailure = failedAt?.get(target);
        if (lastFailure && now - lastFailure <= RETRY_AFTER_ERROR_MS) return { type: "none", reason: "recent failure" };
        return { type: "download", version: target };
    }

    // 2. Install what was downloaded when asked to (or by itself on a worker whose master allows automatic updates —
    //    never on Windows, where a person clicks Restart), only while it is still the target the backend names (a master
    //    that changed its policy or target since the download, or automatic updates switched off, stops it), and only
    //    on a fresh report that no transcode runs. "force" (Restart now during the wind-down) does not wait for that.
    if (!downloaded) return { type: "none" };
    if (downloaded !== target) return { type: "none", reason: "the download is no longer the target" };
    const restart = s.restart && typeof s.restart === "object" ? s.restart : null;
    const mode = restart?.mode || (s.autoRestartWhenIdle && !needsClick ? "idle" : null);
    if (!mode) return { type: "none", reason: needsClick ? "waiting for a click" : "waiting for the user" };
    if (restart && declinedRestartAt && restart.requestedAtUtc === declinedRestartAt)
        return { type: "none", reason: "the administrator prompt was refused: waiting for a new click" };
    if (bridge.ageMs > FRESH_FOR_INSTALL_MS) return { type: "none", reason: "report not fresh" };
    if (mode === "force") return { type: "install", version: downloaded };
    if (s.busy) return { type: "none", reason: "transcode running" };
    // Winding down, the backend starts and dispatches nothing new, so idle now means idle until the restart: no wait.
    if (mode === "idle" && !s.windingDown) {
        const idleSince = Date.parse(s.idleSinceUtc);
        if (!Number.isFinite(idleSince) || bridge.writtenAt - idleSince < IDLE_BEFORE_RESTART_MS)
            return { type: "none", reason: "not idle long enough" };
    }
    return { type: "install", version: downloaded };
}

/**
 * Whether a downloaded update may still go in at the next normal quit (electron-updater's autoInstallOnAppQuit): only
 * while it is the target a recent backend report names, and never where an install needs a click (Windows: a quit
 * must not raise an administrator prompt).
 */
function installOnQuitAllowed({ bridge, downloaded, needsClick = false }) {
    if (needsClick) return false;
    if (!downloaded || !bridge || bridge.ageMs > STALE_MS) return false;
    return targetOf(bridge.state) === downloaded;
}

/**
 * What follows an attempt to start the installer elevated (Windows, per-machine install). Snacks quits only once the
 * installer really started; a refused, failed or unanswered administrator prompt leaves it running, reports why, and
 * remembers the restart request so it is not retried until someone clicks Restart again.
 *
 * @param {{ started: boolean, reason: string|null }} result   windows-signature.js startElevated
 * @param {string|null} restartRequestedAt  the backend's restart.requestedAtUtc that led to the attempt
 * @returns {{ quit: boolean, status: object, declinedRestartAt: string|null }}
 */
function afterElevatedStart(result, restartRequestedAt) {
    if (result && result.started) return { quit: true, status: { state: "installing" }, declinedRestartAt: null };
    return {
        quit: false,
        status: {
            state: "downloaded",
            elevation: "declined",
            declinedRequestAtUtc: restartRequestedAt || null,
            reason: `${(result && result.reason) || "Windows did not get an administrator's OK"} — click Restart to try again`,
        },
        declinedRestartAt: restartRequestedAt || null,
    };
}

module.exports = {
    parseBridge,
    nextAction,
    installOnQuitAllowed,
    afterElevatedStart,
    STALE_MS,
    FRESH_FOR_INSTALL_MS,
    IDLE_BEFORE_RESTART_MS,
    RETRY_AFTER_ERROR_MS,
};
