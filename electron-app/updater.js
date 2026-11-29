/**
 * Desktop self-update for the Snacks server app (electron-updater).
 *
 * The backend decides; this process only downloads and installs. They share two
 * small JSON files in the work directory's config folder:
 *
 *   desktop-update.json         written by the backend (UpdateCheckService) every
 *                               few seconds: the update policy in effect (a
 *                               cluster worker's comes from its master), the
 *                               version to install, whether a transcode is
 *                               running, and a restart the user asked for.
 *   desktop-update-status.json  written here: checking / downloading (percent) /
 *                               downloaded / installing / error / unsupported,
 *                               for the web UI's notice and its "Restart" prompt.
 *
 * Rules (update-decision.js):
 *   - Nothing is downloaded unless the backend names a target version, which it
 *     only does when automatic updates are on (opt-in; on a worker, when the
 *     master allows it, capped at the master's major version).
 *   - The target is pinned: electron-updater's generic provider reads
 *     latest*.yml from that exact release, never "whatever is newest".
 *   - Never restart while a transcode runs: an install waits for a fresh
 *     backend report of no transcode. While an install is due the backend
 *     winds down (starts and dispatches no new encodes), so it goes in as soon
 *     as the running ones finish.
 *   - Builds that cannot replace themselves (a Linux tar.gz, an unsigned Mac
 *     or Windows build) only report "unsupported"; the web UI then shows the
 *     notice alone.
 *   - Windows: an update installs only when it is signed by the same
 *     certificate as the running app (windows-signature.js). The app is a
 *     per-machine install, so the installer needs an administrator's OK: it is
 *     started elevated first, and Snacks quits only once it really started
 *     (a refused prompt leaves Snacks running). Windows installs only after a
 *     person clicks Restart, never by itself.
 */

const { app } = require("electron");
const { spawnSync } = require("child_process");
const fs   = require("fs");
const path = require("path");
const { parseBridge, nextAction, installOnQuitAllowed, afterElevatedStart } = require("./update-decision");
const windowsSignature = require("./windows-signature");


/** Release downloads of the Snacks repository; "v<version>" is appended. */
const RELEASE_DOWNLOAD_BASE = "https://github.com/derekshreds/Snacks/releases/download";

/** How often the backend's file is read (a local file read; no network). */
const POLL_MS = 15 * 1000;


/**
 * package.json "snacksUpdater": windowsSelfUpdate (the one switch for Windows self-update) and
 * windowsSignerThumbprints (certificates besides the running app's own whose signed updates are accepted — a renewed
 * certificate taking over is listed here one release before it signs anything).
 */
function updaterConfig() {
    try {
        const c = require("./package.json").snacksUpdater || {};
        return {
            windowsSelfUpdate:        c.windowsSelfUpdate === true,
            windowsSignerThumbprints: Array.isArray(c.windowsSignerThumbprints) ? c.windowsSignerThumbprints : [],
        };
    } catch {
        return { windowsSelfUpdate: false, windowsSignerThumbprints: [] };
    }
}

/**
 * Whether this build can replace itself, and why not.
 *  - Windows (NSIS): with package.json "snacksUpdater".windowsSelfUpdate, when the running app is signed (a
 *    development or unsigned build gets the notice only). Updates must carry the same certificate's signature.
 *  - A Linux AppImage: yes.
 *  - Linux .deb: yes; installing asks for an administrator password.
 *  - Linux tar.gz (no AppImage, no package-type marker): no.
 *  - macOS: only a build signed with a Developer ID (Squirrel.Mac refuses others).
 *
 * @returns {{ supported: boolean, reason: string|null, kind: string, needsClick?: boolean, needsElevation?: boolean }}
 */
function detectSelfUpdateSupport() {
    if (!app.isPackaged) return { supported: false, reason: "development run", kind: "dev" };

    if (process.platform === "win32") {
        if (!updaterConfig().windowsSelfUpdate) return { supported: false, reason: "Windows build", kind: "nsis" };
        const signer = windowsSignature.readSignerSync(process.execPath);
        if (!signer.signed) return { supported: false, reason: "this Windows build is not signed", kind: "nsis" };
        // Per-machine (Program Files): the installer needs an administrator's OK, so a person clicks Restart for it.
        const needsElevation = windowsSignature.installNeedsElevation(path.dirname(process.execPath));
        return { supported: true, reason: null, kind: "nsis", needsClick: true, needsElevation };
    }

    if (process.platform === "linux") {
        if (process.env.APPIMAGE) return { supported: true, reason: null, kind: "appimage" };
        let packageType = null;
        try { packageType = fs.readFileSync(path.join(process.resourcesPath, "package-type"), "utf8").trim(); } catch { /* none */ }
        if (packageType === "deb") return { supported: true, reason: null, kind: "deb" };
        return { supported: false, reason: "Linux tar.gz build", kind: packageType || "tar.gz" };
    }

    if (process.platform === "darwin") {
        // Snacks.app/Contents/MacOS/Snacks → Snacks.app
        const bundle = path.resolve(path.dirname(process.execPath), "..", "..");
        try {
            const r = spawnSync("/usr/bin/codesign", ["-dv", "--verbose=2", bundle], { encoding: "utf8", timeout: 15000 });
            const info = `${r.stdout || ""}${r.stderr || ""}`;
            if (/Authority=Developer ID Application/.test(info)) return { supported: true, reason: null, kind: "mac" };
        } catch { /* treat as unsigned */ }
        return { supported: false, reason: "this Mac build is not signed", kind: "mac" };
    }

    return { supported: false, reason: `${process.platform} is not supported`, kind: process.platform };
}


/**
 * Starts the update loop. Call once, after the backend is up.
 *
 * @param {object}     opts
 * @param {string}     opts.workDir        The backend's SNACKS_WORK_DIR.
 * @param {() => void} opts.beforeInstall  Called right before quitAndInstall (lets main.js mark the quit as intended).
 * @param {boolean}    [opts.unsandboxed]  The AppImage runs without Chromium's sandbox (reported for the web UI's note).
 * @returns {{ stop(): void }}
 */
function startUpdater({ workDir, beforeInstall, unsandboxed = false }) {
    const configDir  = path.join(workDir, "config");
    const bridgeFile = path.join(configDir, "desktop-update.json");
    const statusFile = path.join(configDir, "desktop-update-status.json");

    const support = detectSelfUpdateSupport();
    let autoUpdater = null;
    if (support.supported) {
        try {
            ({ autoUpdater } = require("electron-updater"));
        } catch (err) {
            console.error("[updater] electron-updater unavailable:", err.message);
        }
    }

    // needsClick (Windows) tells the backend that this app installs only after a person clicks Restart.
    let status     = { state: "idle", version: null, percent: null, selfUpdate: support.supported, reason: support.reason,
                       needsClick: support.needsClick === true,
                       // The AppImage runs without Chromium's sandbox (linux-sandbox.js): the web UI says so once.
                       unsandboxed: unsandboxed === true };
    let busyWith   = null;      // version being checked or downloaded
    let downloaded = null;      // version downloaded and ready to install
    let installing = false;
    let declinedRestartAt = null; // the restart request whose administrator prompt was refused
    const failedAt = new Map(); // version -> time of its last failure

    function writeStatus(patch) {
        status = Object.assign({}, status, patch);
        const body = JSON.stringify(Object.assign({ updatedAtUtc: new Date().toISOString() }, status), null, 2);
        try {
            fs.mkdirSync(configDir, { recursive: true });
            const tmp = `${statusFile}.tmp`;
            fs.writeFileSync(tmp, body);
            fs.renameSync(tmp, statusFile);
        } catch (err) {
            console.error("[updater] could not write status:", err.message);
        }
    }

    if (autoUpdater) {
        autoUpdater.autoDownload         = true;
        // A downloaded update also goes in at the next normal quit, but only while it is still the backend's target (tick).
        autoUpdater.autoInstallOnAppQuit = false;
        autoUpdater.allowPrerelease      = false;
        autoUpdater.allowDowngrade       = false;
        autoUpdater.logger               = null;
        // A generic product name only: nothing about the user, host or install.
        autoUpdater.requestHeaders       = { "User-Agent": "Snacks-Update-Check" };

        // Windows: every download is checked against the running app's own certificate (windows-signature.js) — also
        // when app-update.yml names no publisher, where electron-updater would otherwise skip the check.
        if (process.platform === "win32") {
            const verify = windowsSignature.createInstallerVerifier({
                allowedThumbprints: updaterConfig().windowsSignerThumbprints,
                log: (line) => console.log(`[updater] ${line}`),
            });
            if (!windowsSignature.installVerifier(autoUpdater, verify))
                console.error("[updater] could not install the Windows signature check; updates will fail closed");
        }

        autoUpdater.on("update-available", (info) => {
            writeStatus({ state: "downloading", version: info?.version ?? busyWith, percent: 0, reason: null });
        });
        autoUpdater.on("update-not-available", () => {
            busyWith = null;
            writeStatus({ state: "idle", version: null, percent: null });
        });
        autoUpdater.on("download-progress", (p) => {
            writeStatus({ state: "downloading", percent: Math.round(p?.percent ?? 0) });
        });
        autoUpdater.on("update-downloaded", (info) => {
            downloaded = info?.version ?? busyWith;
            busyWith   = null;
            writeStatus({ state: "downloaded", version: downloaded, percent: 100, reason: null, elevation: null, declinedRequestAtUtc: null });
        });
        autoUpdater.on("error", (err) => {
            if (busyWith) failedAt.set(busyWith, Date.now());
            busyWith = null;
            // Offline, a release without update files, a signature mismatch: reported, never fatal.
            writeStatus({ state: "error", percent: null, reason: String(err?.message || err).split("\n")[0].slice(0, 200) });
        });
    }

    writeStatus({});

    function readBridge() {
        try { return parseBridge(fs.readFileSync(bridgeFile, "utf8"), Date.now()); } catch { return null; }
    }

    function tick() {
        const bridge = readBridge();
        const needsClick = support.needsClick === true;
        if (autoUpdater) autoUpdater.autoInstallOnAppQuit = installOnQuitAllowed({ bridge, downloaded, needsClick });
        const action = nextAction({
            bridge,
            now:        Date.now(),
            supported:  support.supported && !!autoUpdater,
            appVersion: app.getVersion(),
            downloaded, busyWith, failedAt, installing, needsClick, declinedRestartAt,
        });

        switch (action.type) {
            case "unsupported":
                if (status.state !== "unsupported" || status.version !== action.version)
                    writeStatus({ state: "unsupported", version: action.version, selfUpdate: false });
                return;

            case "download":
                busyWith = action.version;
                writeStatus({ state: "checking", version: action.version, percent: null, reason: null });
                try {
                    autoUpdater.setFeedURL({ provider: "generic", url: `${RELEASE_DOWNLOAD_BASE}/v${action.version}` });
                    autoUpdater.checkForUpdates().catch(() => { /* reported by the "error" event */ });
                } catch (err) {
                    failedAt.set(action.version, Date.now());
                    busyWith = null;
                    writeStatus({ state: "error", reason: String(err?.message || err).slice(0, 200) });
                }
                return;

            case "install":
                installing = true;
                writeStatus({ state: "installing", version: action.version, reason: null, elevation: null });
                if (support.needsElevation) {
                    installElevated(bridge?.state?.restart?.requestedAtUtc ?? null);
                    return;
                }
                try { beforeInstall?.(); } catch { /* ignore */ }
                // isSilent: no installer UI on Windows; isForceRunAfter: Snacks starts again afterwards.
                setImmediate(() => autoUpdater.quitAndInstall(true, true));
                return;

            default:
                return;
        }
    }

    /**
     * Windows per-machine install: the installer is started elevated first (Windows asks for an administrator's OK) and
     * Snacks quits only once it really started — the installer then replaces it and --force-run starts it again. A
     * refused or unanswered prompt leaves Snacks running and says so; electron-updater's quitAndInstall would have quit
     * either way. The arguments are electron-updater's own for a silent update.
     */
    function installElevated(restartRequestedAt) {
        const installer = autoUpdater.installerPath;
        if (!installer) {
            installing = false;
            writeStatus({ state: "error", reason: "the downloaded update is missing" });
            return;
        }
        windowsSignature.startElevated(installer, ["--updated", "/S", "--force-run"])
            .catch((err) => ({ started: false, reason: String(err?.message || err) }))
            .then((result) => {
                const next = afterElevatedStart(result, restartRequestedAt);
                if (next.quit) {
                    try { beforeInstall?.(); } catch { /* ignore */ }
                    app.quit();
                    return;
                }
                installing = false;
                declinedRestartAt = next.declinedRestartAt;
                writeStatus(next.status);
            });
    }

    // Every 15 s; every 2 s while the backend winds down or a restart is pending, so the install follows the last
    // encode at once.
    let timer = null;
    function schedule(delay) {
        timer = setTimeout(() => {
            try { tick(); } catch (err) { console.error("[updater] tick failed:", err.message); }
            const s = readBridge()?.state;
            schedule(s && (s.windingDown || s.restart) ? 2000 : POLL_MS);
        }, delay);
    }
    schedule(3000);

    return { stop() { clearTimeout(timer); } };
}

module.exports = { startUpdater, detectSelfUpdateSupport };
