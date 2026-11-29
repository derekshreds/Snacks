// The desktop updater's decisions: download only a target the backend names, never restart while a transcode runs,
// "when idle" waits for quiet, a worker installs by itself only under its master's policy. Windows: an update installs
// only when a person clicks Restart, only when signed by the running app's own certificate, and Snacks never quits
// before the elevated installer has started.
const test   = require("node:test");
const assert = require("node:assert/strict");
const { parseBridge, nextAction, installOnQuitAllowed, afterElevatedStart, IDLE_BEFORE_RESTART_MS, RETRY_AFTER_ERROR_MS, FRESH_FOR_INSTALL_MS } = require("../update-decision");
const ws = require("../windows-signature");

const NOW = Date.parse("2026-11-27T12:00:00Z");

function bridge(state, ageMs = 1000) {
    const text = JSON.stringify({ writtenAtUtc: new Date(NOW - ageMs).toISOString(), state });
    return parseBridge(text, NOW);
}

function decide(state, extra = {}) {
    return nextAction(Object.assign({
        bridge: bridge(state, extra.ageMs ?? 1000),
        now: NOW,
        supported: true,
        appVersion: "3.0.0",
        downloaded: null,
        busyWith: null,
        failedAt: new Map(),
        installing: false,
    }, extra));
}

test("nothing happens without a fresh backend report", () => {
    assert.equal(nextAction({ bridge: null, now: NOW, supported: true, appVersion: "3.0.0", failedAt: new Map() }).type, "none");
    assert.equal(decide({ targetVersion: "3.1.0" }, { ageMs: 5 * 60 * 1000 }).type, "none");
    assert.equal(parseBridge("{ not json", NOW), null);
});

test("automatic updates off: the backend names no target and nothing is downloaded", () => {
    assert.equal(decide({ autoUpdate: false, targetVersion: null }).type, "none");
});

test("the named target is downloaded, once", () => {
    assert.deepEqual(decide({ targetVersion: "3.1.0" }), { type: "download", version: "3.1.0" });
    assert.equal(decide({ targetVersion: "3.1.0" }, { busyWith: "3.1.0" }).type, "none");
    assert.equal(decide({ targetVersion: "3.0.0" }).type, "none", "already running it");
});

test("a target that is not a plain version never reaches a download URL", () => {
    assert.equal(decide({ targetVersion: "3.1.0/../../evil" }).type, "none");
    assert.equal(decide({ targetVersion: "v3.1.0" }).type, "none");
});

test("a failed download is retried only after a while", () => {
    const failedAt = new Map([["3.1.0", NOW - 60 * 1000]]);
    assert.equal(decide({ targetVersion: "3.1.0" }, { failedAt }).type, "none");
    failedAt.set("3.1.0", NOW - RETRY_AFTER_ERROR_MS - 1);
    assert.equal(decide({ targetVersion: "3.1.0" }, { failedAt }).type, "download");
});

test("a build that cannot replace itself only reports it", () => {
    assert.deepEqual(decide({ targetVersion: "3.1.0" }, { supported: false }), { type: "unsupported", version: "3.1.0" });
    assert.equal(decide({ targetVersion: null }, { supported: false }).type, "none");
});

test("a downloaded update waits for the user on a standalone app or a master", () => {
    assert.equal(decide({ targetVersion: "3.1.0", busy: false }, { downloaded: "3.1.0" }).type, "none");
});

test("Restart never interrupts a transcode", () => {
    const state = { targetVersion: "3.1.0", busy: true, restart: { mode: "now" } };
    assert.equal(decide(state, { downloaded: "3.1.0" }).type, "none");
    state.busy = false;
    assert.deepEqual(decide(state, { downloaded: "3.1.0" }), { type: "install", version: "3.1.0" });
});

test("an install needs a report from the last few seconds", () => {
    const state = { targetVersion: "3.1.0", busy: false, restart: { mode: "now" } };
    assert.equal(decide(state, { downloaded: "3.1.0", ageMs: 30 * 1000 }).type, "none");
});

test("Restart when idle waits for 30 s without a transcode", () => {
    const state = {
        targetVersion: "3.1.0", busy: false, restart: { mode: "idle" },
        idleSinceUtc: new Date(NOW - 1000 - 5000).toISOString(),
    };
    assert.equal(decide(state, { downloaded: "3.1.0" }).type, "none");
    state.idleSinceUtc = new Date(NOW - 1000 - IDLE_BEFORE_RESTART_MS).toISOString();
    assert.equal(decide(state, { downloaded: "3.1.0" }).type, "install");
});

test("a worker installs by itself only when its master's policy allows it, and only when idle", () => {
    const idle = new Date(NOW - 1000 - IDLE_BEFORE_RESTART_MS - 1).toISOString();
    assert.equal(decide({ targetVersion: "3.1.0", busy: false, idleSinceUtc: idle, autoRestartWhenIdle: false }, { downloaded: "3.1.0" }).type, "none");
    assert.equal(decide({ targetVersion: "3.1.0", busy: true,  idleSinceUtc: null, autoRestartWhenIdle: true }, { downloaded: "3.1.0" }).type, "none");
    assert.equal(decide({ targetVersion: "3.1.0", busy: false, idleSinceUtc: idle, autoRestartWhenIdle: true }, { downloaded: "3.1.0" }).type, "install");
});

test("a download that is no longer the target is never installed, now or at quit", () => {
    const idle = new Date(NOW - 1000 - IDLE_BEFORE_RESTART_MS - 1).toISOString();
    // The master moved its target (or automatic updates were switched off) after the worker downloaded 3.1.0.
    for (const targetVersion of ["3.0.5", null]) {
        const state = { targetVersion, busy: false, idleSinceUtc: idle, autoRestartWhenIdle: true, restart: { mode: "now" } };
        assert.equal(decide(state, { downloaded: "3.1.0" }).type === "install", false, String(targetVersion));
        assert.equal(installOnQuitAllowed({ bridge: bridge(state), downloaded: "3.1.0" }), false, String(targetVersion));
    }
    assert.equal(installOnQuitAllowed({ bridge: bridge({ targetVersion: "3.1.0" }), downloaded: "3.1.0" }), true);
    assert.equal(installOnQuitAllowed({ bridge: bridge({ targetVersion: "3.1.0" }, 5 * 60 * 1000), downloaded: "3.1.0" }), false, "a stale report allows nothing");
});

test("an install needs a report from the last 4 seconds", () => {
    const state = { targetVersion: "3.1.0", busy: false, restart: { mode: "now" } };
    assert.equal(decide(state, { downloaded: "3.1.0", ageMs: 3000 }).type, "install");
    assert.equal(decide(state, { downloaded: "3.1.0", ageMs: FRESH_FOR_INSTALL_MS + 1 }).type, "none");
});

test("nothing more happens while installing", () => {
    assert.equal(decide({ targetVersion: "3.2.0", restart: { mode: "now" } }, { downloaded: "3.1.0", installing: true }).type, "none");
});

/******************************************************************
 *  Wind-down
 ******************************************************************/

test("winding down, the install follows the last transcode at once (no 30 s wait)", () => {
    const justIdle = new Date(NOW - 1000 - 500).toISOString();
    const state = { targetVersion: "3.1.0", busy: true, idleSinceUtc: null, autoRestartWhenIdle: true, windingDown: true };
    assert.equal(decide(state, { downloaded: "3.1.0" }).type, "none", "still finishing");
    Object.assign(state, { busy: false, idleSinceUtc: justIdle });
    assert.deepEqual(decide(state, { downloaded: "3.1.0" }), { type: "install", version: "3.1.0" });
    // Without the wind-down (nothing held back new work) "when idle" still waits for quiet.
    assert.equal(decide({ ...state, windingDown: false }, { downloaded: "3.1.0" }).type, "none");
    // The fresh-report check stays.
    assert.equal(decide(state, { downloaded: "3.1.0", ageMs: FRESH_FOR_INSTALL_MS + 1 }).type, "none");
});

test("Restart now during the wind-down installs without waiting for the running encodes", () => {
    const state = { targetVersion: "3.1.0", busy: true, windingDown: true, restart: { mode: "force", requestedAtUtc: "2026-11-27T11:59:00Z" } };
    assert.deepEqual(decide(state, { downloaded: "3.1.0" }), { type: "install", version: "3.1.0" });
    assert.equal(decide({ ...state, targetVersion: null }, { downloaded: "3.1.0" }).type, "none", "a cancelled update is never forced in");
});

/******************************************************************
 *  Windows: a click, an administrator's OK, the app's own certificate
 ******************************************************************/

test("on Windows a worker never installs by itself: it waits for a click on that machine", () => {
    const idle = new Date(NOW - 1000 - IDLE_BEFORE_RESTART_MS - 1).toISOString();
    const state = { targetVersion: "3.1.0", busy: false, idleSinceUtc: idle, autoRestartWhenIdle: true, windingDown: false };
    assert.deepEqual(decide(state, { downloaded: "3.1.0", needsClick: true }), { type: "none", reason: "waiting for a click" });
    state.restart = { mode: "idle", requestedAtUtc: "2026-11-27T11:58:00Z" };
    assert.equal(decide(state, { downloaded: "3.1.0", needsClick: true }).type, "install", "the click installs it");
    assert.equal(installOnQuitAllowed({ bridge: bridge({ targetVersion: "3.1.0" }), downloaded: "3.1.0", needsClick: true }), false,
        "a quit never raises an administrator prompt");
});

test("a refused administrator prompt leaves Snacks running and is not retried until the next click", () => {
    const requestedAt = "2026-11-27T11:58:00Z";
    const refused = afterElevatedStart({ started: false, reason: "Windows did not get an administrator's OK to install the update" }, requestedAt);
    assert.equal(refused.quit, false, "Snacks keeps running");
    assert.equal(refused.status.state, "downloaded");
    assert.match(refused.status.reason, /administrator's OK.*click Restart/);
    assert.equal(refused.declinedRestartAt, requestedAt);

    const state = { targetVersion: "3.1.0", busy: false, windingDown: true, restart: { mode: "now", requestedAtUtc: requestedAt } };
    assert.equal(decide(state, { downloaded: "3.1.0", needsClick: true, declinedRestartAt: requestedAt }).type, "none");
    state.restart = { mode: "now", requestedAtUtc: "2026-11-27T11:59:30Z" };
    assert.equal(decide(state, { downloaded: "3.1.0", needsClick: true, declinedRestartAt: requestedAt }).type, "install", "a new click tries again");

    assert.deepEqual(afterElevatedStart({ started: true, reason: null }, requestedAt), { quit: true, status: { state: "installing" }, declinedRestartAt: null },
        "Snacks quits only once the elevated installer started");
});

// Recorded Get-AuthenticodeSignature shapes (probeScript's output) for the signature decision.
const OURS    = "0123456789ABCDEF0123456789ABCDEF01234567";
const RENEWED = "89ABCDEF0123456789ABCDEF0123456789ABCDEF";
const OTHER   = "FEDCBA9876543210FEDCBA9876543210FEDCBA98";
const UNTRUSTED_ROOT = "A certificate chain processed, but terminated in a root certificate which is not trusted by the trust provider.";
const probe = (json) => ws.parseProbeOutput(JSON.stringify(json));
const runningApp = probe({ Status: 1, StatusMessage: UNTRUSTED_ROOT, Path: "C:\\Program Files\\Snacks\\Snacks.exe", Thumbprint: OURS, ChainStatus: "32" });
const intact = (thumbprint) => ({ intact: true, thumbprint, reason: null });

test("Windows signature: Valid with the running app's certificate is accepted", () => {
    const installer = probe({ Status: 0, StatusMessage: "Signature verified.", Path: "C:\\t\\Snacks-Setup-3.1.0.exe", Thumbprint: OURS, ChainStatus: "" });
    assert.equal(ws.decideUpdateSignature({ installer, running: runningApp, integrity: null }), null);
});

test("Windows signature: the untrusted-root result needs the same certificate and the file's own integrity check", () => {
    const installer = probe({ Status: 1, StatusMessage: UNTRUSTED_ROOT, Path: "C:\\t\\Snacks-Setup-3.1.0.exe", Thumbprint: OURS, ChainStatus: "32" });
    assert.equal(ws.decideUpdateSignature({ installer, running: runningApp, integrity: intact(OURS) }), null);
    assert.match(ws.decideUpdateSignature({ installer, running: runningApp, integrity: { intact: false, thumbprint: OURS, reason: "the file does not match its signature" } }),
        /does not match its signature/);
    assert.match(ws.decideUpdateSignature({ installer, running: runningApp, integrity: null }), /not checked/);
    assert.match(ws.decideUpdateSignature({ installer, running: runningApp, integrity: intact(OTHER) }), /another certificate than Windows reported/);
    // UnknownError for any other chain problem (expired, revoked, partial chain) is refused.
    const expired = probe({ Status: 1, StatusMessage: "expired", Path: "C:\\t\\x.exe", Thumbprint: OURS, ChainStatus: "1,32" });
    assert.match(ws.decideUpdateSignature({ installer: expired, running: runningApp, integrity: intact(OURS) }), /Windows refused/);
});

test("Windows signature: another certificate is refused, a listed renewal is accepted", () => {
    const signedByOther = probe({ Status: 0, StatusMessage: "Signature verified.", Path: "C:\\t\\x.exe", Thumbprint: OTHER, ChainStatus: "" });
    assert.match(ws.decideUpdateSignature({ installer: signedByOther, running: runningApp }), /signed by another certificate/);
    const renewed = probe({ Status: 1, StatusMessage: UNTRUSTED_ROOT, Path: "C:\\t\\x.exe", Thumbprint: RENEWED, ChainStatus: "32" });
    assert.match(ws.decideUpdateSignature({ installer: renewed, running: runningApp, integrity: intact(RENEWED) }), /another certificate/);
    assert.equal(ws.decideUpdateSignature({ installer: renewed, running: runningApp, integrity: intact(RENEWED),
        allowedThumbprints: [RENEWED.toLowerCase().replace(/(..)/g, "$1 ").trim()] }), null, "package.json windowsSignerThumbprints");
});

test("Windows signature: HashMismatch, NotSigned and an unsigned running app are refused", () => {
    const tampered = probe({ Status: 3, StatusMessage: "The contents of file … might have been changed", Path: "C:\\t\\x.exe", Thumbprint: OURS, ChainStatus: "32" });
    assert.match(ws.decideUpdateSignature({ installer: tampered, running: runningApp, integrity: intact(OURS) }), /HashMismatch/);
    const unsigned = probe({ Status: 2, StatusMessage: "The file is not digitally signed.", Path: "C:\\t\\x.exe", Thumbprint: null, ChainStatus: "" });
    assert.match(ws.decideUpdateSignature({ installer: unsigned, running: runningApp }), /not signed \(NotSigned\)/);
    for (const status of [4, 5, 6, 9]) {
        const other = probe({ Status: status, StatusMessage: "", Path: "C:\\t\\x.exe", Thumbprint: OURS, ChainStatus: "" });
        assert.notEqual(ws.decideUpdateSignature({ installer: other, running: runningApp, integrity: intact(OURS) }), null, `status ${status}`);
    }
    const devBuild = probe({ Status: 2, StatusMessage: "The file is not digitally signed.", Path: "C:\\dev\\electron.exe", Thumbprint: null, ChainStatus: "" });
    const installer = probe({ Status: 0, StatusMessage: "Signature verified.", Path: "C:\\t\\x.exe", Thumbprint: OURS, ChainStatus: "" });
    assert.match(ws.decideUpdateSignature({ installer, running: devBuild }), /this build is not signed/);
});

test("Windows signature: the verifier runs PowerShell on both files and fails closed on errors", async () => {
    const scripts = [];
    const outputs = {
        "C:\\t\\Snacks-Setup-3.1.0.exe": { Status: 1, StatusMessage: UNTRUSTED_ROOT, Path: "C:\\t\\Snacks-Setup-3.1.0.exe", Thumbprint: OURS, ChainStatus: "32" },
        "C:\\Program Files\\Snacks\\Snacks.exe": { Status: 1, StatusMessage: UNTRUSTED_ROOT, Path: "C:\\Program Files\\Snacks\\Snacks.exe", Thumbprint: OURS, ChainStatus: "32" },
    };
    const run = async (script) => {
        scripts.push(script);
        const file = Object.keys(outputs).find((p) => script.includes(`'${p}'`));
        return { code: 0, stdout: JSON.stringify(outputs[file]), stderr: "" };
    };
    const verify = ws.createInstallerVerifier({ execPath: "C:\\Program Files\\Snacks\\Snacks.exe", run, verifyFile: async () => intact(OURS) });
    assert.equal(await verify(["ignored publisher"], "C:\\t\\Snacks-Setup-3.1.0.exe"), null);
    assert.equal(scripts.length, 2);
    assert.ok(scripts.every((s) => s.includes("Get-AuthenticodeSignature -LiteralPath '") && !s.includes('"')), "single-quoted literal paths only");

    const failing = ws.createInstallerVerifier({ execPath: "C:\\a.exe", run: async () => ({ code: 1, stdout: "", stderr: "boom" }), verifyFile: async () => intact(OURS) });
    assert.match(await failing([], "C:\\t\\x.exe"), /could not be checked/);
});

test("Windows signature: a quote in a path cannot break out of the PowerShell string", () => {
    const script = ws.probeScript("C:\\Users\\o'brien\\x';calc;'.exe");
    assert.ok(script.includes("-LiteralPath 'C:\\Users\\o''brien\\x'';calc;''.exe'"));
    assert.ok(ws.elevationScript("C:\\t\\it's.exe", ["--updated", "/S"]).includes("-FilePath 'C:\\t\\it''s.exe' -ArgumentList '--updated','/S' -Verb RunAs"));
});

test("Windows signature: the NSIS updater runs the check even without a publisherName", async () => {
    // NsisUpdater.verifySignature returns null (accept) when app-update.yml names no publisher; installVerifier replaces it.
    const calls = [];
    const fakeNsis = { verifySignature: async () => null, verifyUpdateCodeSignature: null };
    assert.equal(ws.installVerifier(fakeNsis, async (names, file) => { calls.push(file); return "refused"; }), true);
    assert.equal(await fakeNsis.verifySignature("C:\\t\\x.exe"), "refused");
    assert.deepEqual(calls, ["C:\\t\\x.exe"]);
    assert.equal(ws.installVerifier({}, async () => null), false, "not an NSIS updater");
});

test("Windows signature: a PE without a signature, or not a PE at all, is never intact", () => {
    // A minimal PE32+ header with an empty certificate directory.
    const pe = Buffer.alloc(0x200);
    pe.writeUInt16LE(0x5a4d, 0);
    pe.writeUInt32LE(0x80, 0x3c);
    pe.writeUInt32LE(0x00004550, 0x80);
    pe.writeUInt16LE(240, 0x80 + 20);
    pe.writeUInt16LE(0x20b, 0x80 + 24);
    pe.writeUInt32LE(16, 0x80 + 24 + 108);
    const read = (o, l) => pe.subarray(o, o + l);
    const layout = ws.peLayout(read, pe.length);
    assert.equal(ws.signatureBlob(read, layout), null);
    assert.throws(() => ws.peLayout((o, l) => Buffer.alloc(l), 0x200), /not a PE file/);
    // A certificate table that does not end the file (data appended after it) is refused.
    pe.writeUInt32LE(0x100, layout.certDirOff);
    pe.writeUInt32LE(0x40, layout.certDirOff + 4);
    assert.throws(() => ws.signatureBlob(read, ws.peLayout(read, pe.length)), /aligned end of the file/);
});

test("the Windows signature module is the same file in both apps", { skip: !require("node:fs").existsSync(require("node:path").join(__dirname, "../../players/desktop/electron/windows-signature.cjs")) }, () => {
    const fs = require("node:fs");
    const path = require("node:path");
    assert.equal(fs.readFileSync(path.join(__dirname, "../windows-signature.js"), "utf8"),
                 fs.readFileSync(path.join(__dirname, "../../players/desktop/electron/windows-signature.cjs"), "utf8"));
});

test("the Linux AppImage notes, once, that it runs without Chromium's sandbox only when the launcher had to start it so", () => {
    const { runsUnsandboxed, detectUnsandboxed } = require("../linux-sandbox");
    const base = { platform: "linux", appImage: true, noSandbox: true };
    assert.equal(runsUnsandboxed(base), true, "AppRun added --no-sandbox: the app starts and says so");
    assert.equal(runsUnsandboxed({ ...base, noSandbox: false }), false, "a sandbox-capable host never sees the note");
    assert.equal(runsUnsandboxed({ ...base, appImage: false }), false, "the .deb and tar.gz are not concerned");
    assert.equal(runsUnsandboxed({ ...base, platform: "darwin" }), false);
    const app = { commandLine: { hasSwitch: (name) => name === "no-sandbox" } };
    assert.equal(detectUnsandboxed({ app, env: { APPIMAGE: "/home/me/Snacks.AppImage" }, platform: "linux" }), true);
    assert.equal(detectUnsandboxed({ app, env: {}, platform: "linux" }), false);
});
