using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Snacks.Models;

namespace Snacks.Services.Updates;

/// <summary> What the update service needs to know about the cluster (an adapter over <see cref="ClusterService"/>). </summary>
public interface IUpdateClusterContext
{
    /// <summary> Standalone, master or worker (a worker is any instance in node role with the cluster on). </summary>
    UpdateRole Role { get; }

    /// <summary> This instance's display name (a master's name goes into the policy). </summary>
    string NodeName { get; }

    /// <summary> On a worker, its master's last update policy. </summary>
    MasterUpdatePolicy? MasterPolicy { get; }

    /// <summary> On a worker, why its master last turned it away for its version (null once accepted). </summary>
    string? MasterVersionRejection { get; }

    /// <summary> True while a transcode runs here — a local or remote encode, an upload to or from a node, a playback chunk. </summary>
    bool IsTranscodeActive();

    /// <summary> Running encodes and playback chunks (encodes -1 when unknown), for "finishing 2 encodes". </summary>
    (int Encodes, int Playbacks) ActiveWork();

    /// <summary> The update wind-down this service starts and lifts (<see cref="UpdateHold"/>). </summary>
    UpdateHold Hold { get; }
}

/// <summary> <see cref="IUpdateClusterContext"/> over the running <see cref="ClusterService"/>. </summary>
public sealed class ClusterUpdateContext : IUpdateClusterContext
{
    private readonly ClusterService _cluster;

    public ClusterUpdateContext(ClusterService cluster) => _cluster = cluster;

    public UpdateRole Role =>
        _cluster.IsNodeMode ? UpdateRole.Worker : _cluster.IsMasterMode ? UpdateRole.Master : UpdateRole.Standalone;

    public string NodeName => _cluster.GetConfig().NodeName;

    public MasterUpdatePolicy? MasterPolicy => _cluster.MasterUpdatePolicies.Policy;

    public string? MasterVersionRejection => _cluster.MasterUpdatePolicies.VersionRejection;

    public bool IsTranscodeActive() => _cluster.IsTranscodeActive();

    public (int Encodes, int Playbacks) ActiveWork() => _cluster.ActiveWork();

    public UpdateHold Hold => _cluster.UpdateHold;
}

/// <summary> What the desktop app reports about its own update (written by electron-app/updater.js). </summary>
public sealed class DesktopUpdateStatus
{
    public DateTime? UpdatedAtUtc { get; set; }

    /// <summary> <c>idle</c>, <c>checking</c>, <c>downloading</c>, <c>downloaded</c>, <c>installing</c>, <c>error</c> or <c>unsupported</c>. </summary>
    public string?   State        { get; set; }

    /// <summary> The version being downloaded or ready to install. </summary>
    public string?   Version      { get; set; }

    public double?   Percent      { get; set; }

    /// <summary> False when this build cannot replace itself (a Linux tar.gz, an unsigned Mac or Windows build); the notice then only informs. </summary>
    public bool?     SelfUpdate   { get; set; }

    /// <summary> Why self-update is unavailable, or the last error. </summary>
    public string?   Reason       { get; set; }

    /// <summary> Windows: the app installs only after a person clicks Restart (the installer needs an administrator's OK). </summary>
    public bool?     NeedsClick   { get; set; }

    /// <summary> <c>declined</c> when the administrator prompt for the last restart request was refused or failed. </summary>
    public string?   Elevation    { get; set; }

    /// <summary> The restart request (its <c>requestedAtUtc</c>) whose administrator prompt was refused. </summary>
    public DateTime? DeclinedRequestAtUtc { get; set; }

    /// <summary> The Linux AppImage runs without Chromium's sandbox (the system blocks it): the web UI says so once. </summary>
    public bool?     Unsandboxed  { get; set; }
}

/// <summary> A worker's update state as its heartbeat reports it to the master (<see cref="UpdateCheckService.GetWorkerUpdateReport"/>). </summary>
public static class WorkerUpdateStates
{
    public const string Downloading = "downloading";
    /// <summary> Downloaded; Windows waits for a person to click Restart on that machine. </summary>
    public const string NeedsClick  = "needs-click";
    /// <summary> Finishing its running encodes before it installs; takes no new work. </summary>
    public const string WindingDown = "winding-down";
    public const string Installing  = "installing";
    /// <summary> A container whose next release needs a new image (the in-container updater cannot bring it). </summary>
    public const string NeedsImage  = "needs-image";
    /// <summary> A container whose update did not become healthy: it went back to the previous version. </summary>
    public const string RolledBack  = "rolled-back";
}

/// <summary>
///     The Snacks release check and the update settings.
///     <list type="bullet">
///       <item><description>A standalone instance or a master asks GitHub for the latest release at most every 12 hours
///         (<c>GET https://api.github.com/repos/derekshreds/Snacks/releases/latest</c>, User-Agent
///         <c>Snacks-Update-Check</c>, no cookies and nothing that identifies the user, host or install), keeps the answer in
///         <c>config/update-check.json</c>, and stays silent when offline.</description></item>
///       <item><description>A worker never asks GitHub: its master's policy (<see cref="MasterUpdatePolicy"/>) applies, and its
///         own switches are ignored while it is in the cluster.</description></item>
///       <item><description>In the desktop app it shares state with the Electron main process through two files in the config
///         folder: <c>desktop-update.json</c> (written here: the policy, the target version, whether a transcode runs, a
///         restart request) and <c>desktop-update-status.json</c> (written by the app: download progress).</description></item>
///     </list>
///     There is no self-update for Docker, Unraid or manual installs: they get the notice with the way to update.
/// </summary>
public sealed class UpdateCheckService : IHostedService, IDisposable
{
    public const string HttpClientName   = "SnacksUpdateCheck";
    public const string UserAgent        = "Snacks-Update-Check";
    public const string LatestReleaseUrl = "https://api.github.com/repos/derekshreds/Snacks/releases/latest";
    public const string ReleasesPage     = "https://github.com/derekshreds/Snacks/releases";

    /// <summary> The shortest time between two requests to GitHub, answered or not. </summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    /// <summary> How long the desktop app's backend must have been idle before a "when idle" restart. </summary>
    public static readonly TimeSpan IdleBeforeRestart = TimeSpan.FromSeconds(30);

    internal const string SettingsFile      = "updates.json";
    internal const string CacheFile         = "update-check.json";
    internal const string DesktopBridgeFile = "desktop-update.json";
    internal const string DesktopStatusFile = "desktop-update-status.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented               = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition      = JsonIgnoreCondition.Never,
    };

    private readonly IHttpClientFactory    _httpClientFactory;
    private readonly IUpdateClusterContext _cluster;
    private readonly Func<string>          _configDir;
    private readonly TimeProvider          _clock;
    private readonly string                _currentVersion;
    private readonly string                _installKind;
    private readonly object                _lock = new();
    private readonly SemaphoreSlim         _checkGate = new(1, 1);

    private UpdateSettings   _settings;
    private readonly bool    _checkForcedOff;
    private UpdateCheckCache _cache;
    private Timer?           _checkTimer;
    private Timer?           _bridgeTimer;
    private int              _bridgeRunning;
    private CancellationTokenSource _stopping = new();

    // Desktop bridge state.
    private (string Mode, DateTime RequestedAtUtc)? _restartRequest;
    private DateTime? _idleSinceUtc;
    private string?   _lastBridgeJson;
    private DateTime  _lastBridgeWriteUtc;

    /// <summary> DI constructor. </summary>
    public UpdateCheckService(IHttpClientFactory httpClientFactory, ClusterService clusterService, FileService fileService)
        : this(httpClientFactory,
               new ClusterUpdateContext(clusterService),
               () => Path.Combine(fileService.GetWorkingDirectory(), "config"),
               TimeProvider.System,
               AppVersion.Current,
               InstallKind.Current,
               containerSelfUpdate: ContainerUpdateService.Blocker(InstallKind.Current, Environment.GetEnvironmentVariable) == null)
    { }

    /// <summary> Test constructor: every input injectable. </summary>
    /// <param name="containerSelfUpdate"> A Docker or Unraid container whose image runs the in-container updater. </param>
    public UpdateCheckService(
        IHttpClientFactory httpClientFactory,
        IUpdateClusterContext cluster,
        Func<string> configDir,
        TimeProvider clock,
        string currentVersion,
        string installKind,
        Func<string, string?>? environment = null,
        bool containerSelfUpdate = false)
    {
        Func<string, string?> env = environment ?? Environment.GetEnvironmentVariable;
        _checkForcedOff    = IsOff(env(CheckVariable));
        _httpClientFactory = httpClientFactory;
        _cluster           = cluster;
        _configDir         = configDir;
        _clock             = clock;
        _currentVersion    = currentVersion;
        _installKind       = InstallKind.Normalize(installKind) ?? InstallKind.Manual;
        _selfUpdater       = _installKind == InstallKind.Desktop
                             || (containerSelfUpdate && _installKind is InstallKind.Docker or InstallKind.Unraid);
        _settings          = Load<UpdateSettings>(SettingsFile) ?? new UpdateSettings();
        _cache             = Load<UpdateCheckCache>(CacheFile) ?? new UpdateCheckCache();
    }

    /// <summary>
    ///     Whether something here installs updates: the desktop app, or the in-container updater of a Docker or Unraid image
    ///     (<see cref="ContainerUpdateService"/>). Both report through <c>desktop-update-status.json</c> and follow the same
    ///     rules: the wind-down, a click (or a worker's master policy) before the install.
    /// </summary>
    public bool HasSelfUpdater => _selfUpdater;
    private readonly bool _selfUpdater;

    /// <summary> The restart a person asked for, if any (the in-container updater acts on it like the desktop app). </summary>
    internal (string Mode, DateTime RequestedAtUtc)? CurrentRestartRequest { get { lock (_lock) return _restartRequest; } }

    /// <summary> Forgets a restart request (the in-container updater found its download gone). </summary>
    internal void ClearRestartRequest() { lock (_lock) _restartRequest = null; }

    /// <summary> Whether the wind-down is on (<see cref="UpdateHold"/>). </summary>
    public bool HoldActive => _cluster.Hold.IsActive;

    /// <summary> Whether a transcode, transfer or playback chunk runs here. </summary>
    public bool IsTranscodeActive() => _cluster.IsTranscodeActive();

    /// <summary> The version this instance runs. </summary>
    public string CurrentVersion => _currentVersion;

    /// <summary> How this instance was installed. </summary>
    public string Kind => _installKind;

    /******************************************************************
     *  Settings
     ******************************************************************/

    /// <summary> This instance's own switches (ignored on a worker while it is in the cluster). </summary>
    public UpdateSettings GetSettings()
    {
        lock (_lock) return new UpdateSettings { CheckEnabled = _settings.CheckEnabled, AutoUpdate = _settings.AutoUpdate };
    }

    /// <summary>
    ///     Saves this instance's switches. Refused on a worker: its master owns the policy while it is in the cluster.
    /// </summary>
    /// <exception cref="InvalidOperationException"> On a worker. </exception>
    public void SaveSettings(UpdateSettings value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_cluster.Role == UpdateRole.Worker)
            throw new InvalidOperationException(ManagedByText(_cluster.MasterPolicy?.MasterHostname));

        bool turnedOn;
        lock (_lock)
        {
            // While SNACKS_UPDATE_CHECK vetoes the check, its switch is locked: keep the saved value for when the veto goes.
            var check = _checkForcedOff ? _settings.CheckEnabled : value.CheckEnabled;
            turnedOn  = check && !_settings.CheckEnabled && !_checkForcedOff;
            _settings = new UpdateSettings { CheckEnabled = check, AutoUpdate = value.AutoUpdate };
            Save(SettingsFile, _settings);
            // Switching automatic updates off also cancels a restart that was asked for: the wind-down lifts at once.
            if (!value.AutoUpdate) _restartRequest = null;
        }

        // Switching the check on runs it now when it is due (still at most once per 12 hours).
        if (turnedOn)
            _ = Task.Run(() => CheckIfDueAsync(_stopping.Token));
        if (!value.AutoUpdate)
        {
            EvaluateHold();
            _ = Task.Run(() => WriteDesktopBridge(force: true));
        }
    }

    /// <summary>
    ///     <c>SNACKS_UPDATE_CHECK=false</c> (or 0 / off / no) turns the release check off whatever the setting says — for test
    ///     and CI instances, and for installs that must make no outbound request.
    /// </summary>
    public const string CheckVariable = "SNACKS_UPDATE_CHECK";

    private static bool IsOff(string? value) =>
        value?.Trim().ToLowerInvariant() is "false" or "0" or "off" or "no";

    /// <summary> The saved switches with the environment's veto applied. Call under <see cref="_lock"/>. </summary>
    private UpdateSettings EffectiveSettings() => new()
    {
        CheckEnabled = _settings.CheckEnabled && !_checkForcedOff,
        AutoUpdate   = _settings.AutoUpdate,
    };

    /// <summary> "Managed by the master (Tower)", the worker's settings text. </summary>
    public static string ManagedByText(string? masterHostname) =>
        string.IsNullOrWhiteSpace(masterHostname)
            ? "Managed by the master (not connected yet)"
            : $"Managed by the master ({masterHostname})";

    /// <summary> The last release-check answer. </summary>
    public UpdateCheckCache GetCache()
    {
        lock (_lock)
        {
            return new UpdateCheckCache
            {
                LatestVersion  = _cache.LatestVersion,
                LatestTag      = _cache.LatestTag,
                ReleaseUrl     = _cache.ReleaseUrl,
                PublishedAtUtc = _cache.PublishedAtUtc,
                CheckedAtUtc   = _cache.CheckedAtUtc,
                LastAttemptUtc = _cache.LastAttemptUtc,
            };
        }
    }

    /// <summary> The settings in effect here, after the master's policy on a worker. </summary>
    public EffectiveUpdateState GetEffectiveState()
    {
        UpdateSettings settings;
        UpdateCheckCache cache;
        lock (_lock) { settings = EffectiveSettings(); cache = _cache; }
        return UpdatePolicyResolver.Resolve(_cluster.Role, settings, _cluster.MasterPolicy, cache, _currentVersion);
    }

    /// <summary> The policy this instance, as a master, sends its workers. </summary>
    public MasterUpdatePolicy GetPolicyForWorkers()
    {
        UpdateSettings settings;
        UpdateCheckCache cache;
        lock (_lock) { settings = EffectiveSettings(); cache = _cache; }
        return UpdatePolicyResolver.BuildPolicyForWorkers(settings, _currentVersion, _cluster.NodeName, cache, MasterUpdatesItself(settings));
    }

    /// <summary>
    ///     Whether this instance installs the latest release by itself: the desktop app with the check and automatic updates
    ///     on, unless the app reported that this build cannot replace itself (Windows without a trusted signature, an
    ///     unsigned Mac build, a Linux tar.gz).
    /// </summary>
    private bool MasterUpdatesItself(UpdateSettings settings) =>
        _selfUpdater
        && settings.CheckEnabled
        && settings.AutoUpdate
        && ReadDesktopStatus()?.SelfUpdate != false;

    /******************************************************************
     *  Release check
     ******************************************************************/

    /// <summary>
    ///     Asks GitHub for the latest release when this instance runs the check and the last request is at least
    ///     <see cref="CheckInterval"/> old. Never throws; a failed request is recorded as an attempt and otherwise ignored.
    /// </summary>
    /// <returns> True when a request was sent. </returns>
    public async Task<bool> CheckIfDueAsync(CancellationToken ct)
    {
        if (!GetEffectiveState().QueriesGitHub) return false;

        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _clock.GetUtcNow().UtcDateTime;
            lock (_lock)
            {
                if (_cache.LastAttemptUtc is { } last && now - last < CheckInterval && now >= last) return false;
                _cache.LastAttemptUtc = now;
                Save(CacheFile, _cache);
            }

            UpdateCheckCache? answer = null;
            try
            {
                using var client  = _httpClientFactory.CreateClient(HttpClientName);
                client.Timeout    = TimeSpan.FromSeconds(15);
                using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
                // Only these two headers: a generic product name and the media type. No token, no cookie, no
                // install, host or user identifier.
                request.Headers.UserAgent.Clear();
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue(UserAgent, null));
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var body = await ReadLimitedAsync(response, 1024 * 1024, ct).ConfigureAwait(false);
                    if (TryParseLatestRelease(body, out var parsed)) answer = parsed;
                }
                else
                {
                    Log.Debug("Updates: release check answered {Status}", (int)response.StatusCode);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Offline, DNS failure, timeout, rate limit: silent by design. The next try is 12 hours later.
                Log.Debug("Updates: release check failed: {Message}", ex.Message);
            }

            if (answer != null)
            {
                lock (_lock)
                {
                    answer.CheckedAtUtc   = now;
                    answer.LastAttemptUtc = now;
                    _cache = answer;
                    Save(CacheFile, _cache);
                }
                if (ReleaseVersion.IsNewer(answer.LatestVersion, _currentVersion))
                    Log.Information("Updates: Snacks v{Latest} is available (this is v{Current})", answer.LatestVersion, _currentVersion);
            }
            return true;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    ///     Reads GitHub's "latest release" answer: the tag (which must be a version), the release page (kept only when it is
    ///     under <see cref="ReleasesPage"/>) and the publish date. Drafts and pre-releases are refused.
    /// </summary>
    public static bool TryParseLatestRelease(string? json, out UpdateCheckCache result)
    {
        result = new UpdateCheckCache();
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return false;
            if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return false;
            if (!root.TryGetProperty("tag_name", out var tagProp) || tagProp.ValueKind != JsonValueKind.String) return false;

            var tag = tagProp.GetString()!.Trim();
            if (!ReleaseVersion.TryParse(tag, out var version) || version.PreRelease.Length > 0) return false;

            string? page = null;
            if (root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                var url = urlProp.GetString();
                if (url != null && url.StartsWith(ReleasesPage + "/", StringComparison.Ordinal)
                    && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)
                    page = url;
            }

            DateTime? published = null;
            if (root.TryGetProperty("published_at", out var pub) && pub.ValueKind == JsonValueKind.String
                && pub.TryGetDateTime(out var at))
                published = at.ToUniversalTime();

            result = new UpdateCheckCache
            {
                LatestVersion  = version.ToString(),
                LatestTag      = tag,
                ReleaseUrl     = page ?? $"{ReleasesPage}/tag/{Uri.EscapeDataString(tag)}",
                PublishedAtUtc = published,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[limit + 1];
        var total  = 0;
        int read;
        while (total <= limit && (read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false)) > 0)
            total += read;
        if (total > limit) throw new InvalidDataException("release answer too large");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    /******************************************************************
     *  Status for the web UI
     ******************************************************************/

    /// <summary> Everything the notice and the settings section show. </summary>
    public object GetStatusView()
    {
        var state    = GetEffectiveState();
        var settings = GetSettings();
        var cache    = GetCache();
        var desktop  = _selfUpdater ? ReadDesktopStatus() : null;
        string? releaseUrl = state.Role == UpdateRole.Worker
            ? (state.TargetVersion != null ? $"{ReleasesPage}/tag/v{state.TargetVersion}" : null)
            : cache.ReleaseUrl;

        (string Mode, DateTime At)? restart;
        lock (_lock) restart = _restartRequest;

        return new
        {
            currentVersion  = _currentVersion,
            installKind     = _installKind,
            role            = state.Role.ToString().ToLowerInvariant(),
            managedBy       = state.Role == UpdateRole.Worker ? ManagedByText(state.ManagedBy) : null,
            masterHostname  = state.Role == UpdateRole.Worker ? state.ManagedBy : null,
            masterVersion   = state.Role == UpdateRole.Worker ? _cluster.MasterPolicy?.MasterVersion : null,
            masterRejection = state.Role == UpdateRole.Worker ? _cluster.MasterVersionRejection : null,
            checkEnabled    = state.CheckEnabled,
            autoUpdate      = state.AutoUpdate,
            settings        = new { checkEnabled = settings.CheckEnabled && !_checkForcedOff, settings.AutoUpdate },
            checkLocked     = _checkForcedOff,
            latestVersion   = state.LatestVersion,
            targetVersion   = state.TargetVersion,
            updateAvailable = state.UpdateAvailable,
            behindMaster    = state.BehindMaster,
            releaseUrl,
            checkedAtUtc    = state.Role == UpdateRole.Worker ? null : cache.CheckedAtUtc,
            howToUpdate     = InstallKind.HowToUpdate(_installKind),
            updateCommand   = InstallKind.UpdateCommand(_installKind),
            desktop         = desktop == null ? null : new
            {
                state        = desktop.State,
                version      = desktop.Version,
                percent      = desktop.Percent,
                selfUpdate   = desktop.SelfUpdate,
                reason       = desktop.Reason,
                busy         = _cluster.IsTranscodeActive(),
                restartMode  = restart?.Mode,
                // Windows: installs only after a click here; "declined" when the last administrator prompt was refused.
                needsClick   = desktop.NeedsClick == true,
                elevation    = desktop.Elevation,
                // The wind-down: what still runs before the restart ("finishing 2 encodes").
                windingDown  = _cluster.Hold.IsActive ? WindingDownView() : null,
                // The AppImage runs unsandboxed: a one-time note until someone dismisses it on this install.
                unsandboxed  = desktop.Unsandboxed == true && !SandboxNoteDismissed(),
            },
        };
    }

    internal const string NotesFile = "desktop-notes.json";

    /// <summary> Whether the unsandboxed-AppImage note was dismissed on this install (config/desktop-notes.json). </summary>
    private bool SandboxNoteDismissed() =>
        Load<DesktopNotes>(NotesFile)?.SandboxNoteDismissed == true;

    /// <summary> Remembers on this install that the unsandboxed-AppImage note was read. </summary>
    public void DismissSandboxNote() => Save(NotesFile, new DesktopNotes { SandboxNoteDismissed = true });

    private sealed class DesktopNotes
    {
        public bool SandboxNoteDismissed { get; set; }
    }

    private object WindingDownView()
    {
        var (encodes, playbacks) = _cluster.ActiveWork();
        return new { version = _cluster.Hold.Version, encodes = Math.Max(0, encodes), playbacks, sinceUtc = _cluster.Hold.SinceUtc };
    }

    /******************************************************************
     *  Desktop bridge
     ******************************************************************/

    /// <summary>
    ///     Asks the desktop app to install the downloaded update. <c>now</c> and <c>idle</c> start the wind-down
    ///     (<see cref="UpdateHold"/>): nothing new starts, and the app installs as soon as the running transcodes finish
    ///     (<c>idle</c> without a wind-down — never here — would wait for <see cref="IdleBeforeRestart"/> of quiet).
    ///     <c>force</c> ("Restart now" during the wind-down) installs at once, stopping what still runs; the queue keeps
    ///     those items and runs them after the restart. False when this is not the desktop app or nothing is downloaded.
    /// </summary>
    public bool RequestRestart(string mode)
    {
        if (!_selfUpdater) return false;
        if (mode is not ("now" or "idle" or "force")) return false;
        var status = ReadDesktopStatus();
        if (status?.State != "downloaded") return false;
        lock (_lock) _restartRequest = (mode, _clock.GetUtcNow().UtcDateTime);
        EvaluateHold();
        _ = Task.Run(() => WriteDesktopBridge(force: true));
        return true;
    }

    /// <summary>
    ///     The version whose install is due, so the wind-down holds for it — or null. Pure. An install is due when the
    ///     desktop app has downloaded the version the backend names and either a person asked for the restart or, on a
    ///     worker, the master's policy installs by itself (not where the app says an install needs a click: Windows).
    /// </summary>
    internal static string? DueInstall(bool selfUpdater, EffectiveUpdateState state, DesktopUpdateStatus? desktop, bool restartRequested)
    {
        if (!selfUpdater || desktop == null) return null;
        var target = state.AutoUpdate || restartRequested ? state.TargetVersion : null;
        if (target == null || desktop.Version != target) return null;
        if (desktop.State is not ("downloaded" or "installing")) return null;
        var installsItself = state.Role == UpdateRole.Worker && state.AutoUpdate && desktop.NeedsClick != true;
        return restartRequested || installsItself ? target : null;
    }

    /// <summary>
    ///     Starts or lifts the wind-down from the current state. A restart request whose administrator prompt the desktop
    ///     app reports refused (Windows) is dropped first, so a refused prompt lifts the hold and the queue carries on.
    /// </summary>
    internal void EvaluateHold()
    {
        try
        {
            var desktop = _selfUpdater ? ReadDesktopStatus() : null;
            bool requested;
            lock (_lock)
            {
                if (_restartRequest is { } r && desktop?.Elevation == "declined" && desktop.DeclinedRequestAtUtc is { } declined
                    && Math.Abs((declined.ToUniversalTime() - r.RequestedAtUtc).TotalMilliseconds) < 1)
                    _restartRequest = null;
                requested = _restartRequest != null;
            }

            var due = DueInstall(_selfUpdater, GetEffectiveState(), desktop, requested);
            if (due != null) _cluster.Hold.Begin(due, _clock.GetUtcNow().UtcDateTime);
            else _cluster.Hold.Lift(requested ? "the download is no longer the target" : "no install is due");
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not evaluate the wind-down");
        }
    }

    /// <summary>
    ///     This worker's update state for its heartbeat (the master's dashboard and its dispatch): winding down, installing,
    ///     downloaded and waiting for a click (Windows), downloading — or null when there is nothing to report.
    /// </summary>
    public object? GetWorkerUpdateReport()
    {
        if (!_selfUpdater) return null;
        var desktop = ReadDesktopStatus();
        if (desktop?.State == "installing")
            return new { state = WorkerUpdateStates.Installing, version = desktop.Version };
        if (_cluster.Hold.IsActive)
            return new { state = WorkerUpdateStates.WindingDown, version = _cluster.Hold.Version, encodes = Math.Max(0, _cluster.ActiveWork().Encodes) };
        if (desktop?.State == "downloaded" && desktop.NeedsClick == true)
            return new { state = WorkerUpdateStates.NeedsClick, version = desktop.Version };
        if (desktop?.State == "needs-image")
            return new { state = WorkerUpdateStates.NeedsImage, version = desktop.Version };
        if (desktop?.State == "rolled-back")
            return new { state = WorkerUpdateStates.RolledBack, version = desktop.Version };
        if (desktop?.State is "checking" or "downloading")
            return new { state = WorkerUpdateStates.Downloading, version = desktop.Version };
        return null;
    }

    /// <summary> The desktop app's last report, or null outside the desktop app or before its first report. </summary>
    public DesktopUpdateStatus? ReadDesktopStatus()
    {
        try
        {
            var path = Path.Combine(_configDir(), DesktopStatusFile);
            if (!File.Exists(path)) return null;
            var status = JsonSerializer.Deserialize<DesktopUpdateStatus>(File.ReadAllText(path), JsonOptions);
            // A report about the version already running is stale (the update was installed).
            if (status?.Version != null && !ReleaseVersion.IsNewer(status.Version, _currentVersion)
                && status.State is "checking" or "downloading" or "downloaded" or "installing")
                return null;
            // "Updated to vX" is about the version running now only (a newer image since makes it stale).
            if (status?.State == "updated" && status.Version != _currentVersion)
                return null;
            return status;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: unreadable desktop update status");
            return null;
        }
    }

    /// <summary>
    ///     Writes <c>desktop-update.json</c> for the Electron main process: when its content changed, every 30 s otherwise,
    ///     and every tick (2 s) while a restart is pending so the app sees a fresh idle/busy answer.
    /// </summary>
    internal void WriteDesktopBridge(bool force = false)
    {
        if (_installKind != InstallKind.Desktop) return;
        if (Interlocked.CompareExchange(ref _bridgeRunning, 1, 0) != 0) return;
        try
        {
            EvaluateHold();
            var now   = _clock.GetUtcNow().UtcDateTime;
            var state = GetEffectiveState();
            var busy  = _cluster.IsTranscodeActive();
            var needsClick = ReadDesktopStatus()?.NeedsClick == true;
            (string Mode, DateTime At)? restart;
            DateTime? idleSince;
            lock (_lock)
            {
                if (busy) _idleSinceUtc = null;
                else _idleSinceUtc ??= now;
                idleSince = _idleSinceUtc;
                restart   = _restartRequest;
            }

            // Only an allowed automatic update (or a restart the user asked for) gives the app something to install.
            var target = state.AutoUpdate || restart != null ? state.TargetVersion : null;
            var body = new
            {
                currentVersion      = _currentVersion,
                role                = state.Role.ToString().ToLowerInvariant(),
                managedBy           = state.Role == UpdateRole.Worker ? state.ManagedBy : null,
                checkEnabled        = state.CheckEnabled,
                autoUpdate          = state.AutoUpdate,
                targetVersion       = target,
                busy,
                idleSinceUtc        = idleSince,
                restart             = restart == null ? null : new { mode = restart.Value.Mode, requestedAtUtc = restart.Value.At },
                // A worker under a master that allows automatic updates installs by itself once idle: nobody is expected to
                // be at a worker to click Restart. Not on Windows, where the install needs an administrator's OK: a person
                // clicks Restart there.
                autoRestartWhenIdle = state.Role == UpdateRole.Worker && state.AutoUpdate && !needsClick,
                // The wind-down is on: nothing new starts, so the app installs the moment busy turns false.
                windingDown         = _cluster.Hold.IsActive,
            };
            var content = JsonSerializer.Serialize(body, JsonOptions);

            var waitingToRestart = restart != null || body.windingDown || (body.autoRestartWhenIdle && target != null);
            var due = force
                      || content != _lastBridgeJson
                      || now - _lastBridgeWriteUtc >= TimeSpan.FromSeconds(30)
                      || (waitingToRestart && now - _lastBridgeWriteUtc >= TimeSpan.FromSeconds(2));
            if (!due) return;

            var withStamp = JsonSerializer.Serialize(new { writtenAtUtc = now, state = body }, JsonOptions);
            var dir  = _configDir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, DesktopBridgeFile);
            var tmp  = path + ".tmp";
            File.WriteAllText(tmp, withStamp);
            File.Move(tmp, path, overwrite: true);
            _lastBridgeJson     = content;
            _lastBridgeWriteUtc = now;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not write the desktop update bridge");
        }
        finally
        {
            Interlocked.Exchange(ref _bridgeRunning, 0);
        }
    }

    /******************************************************************
     *  Hosted service
     ******************************************************************/

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = new CancellationTokenSource();
        // First look 30 s after start (the 12-hour limit still applies), then every 30 minutes.
        _checkTimer = new Timer(_ => _ = SafeCheckAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(30));
        if (_installKind == InstallKind.Desktop)
            _bridgeTimer = new Timer(_ => WriteDesktopBridge(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        return Task.CompletedTask;
    }

    private async Task SafeCheckAsync()
    {
        try { await CheckIfDueAsync(_stopping.Token).ConfigureAwait(false); }
        catch { /* silent by design */ }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        _checkTimer?.Dispose();
        _bridgeTimer?.Dispose();
        _checkTimer = _bridgeTimer = null;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _checkTimer?.Dispose();
        _bridgeTimer?.Dispose();
        _stopping.Dispose();
        _checkGate.Dispose();
    }

    /******************************************************************
     *  Files
     ******************************************************************/

    private T? Load<T>(string name) where T : class
    {
        try
        {
            var path = Path.Combine(_configDir(), name);
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) : null;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not read {File}", name);
            return null;
        }
    }

    private void Save<T>(string name, T value)
    {
        try
        {
            var dir = _configDir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, name);
            var tmp  = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not save {File}", name);
        }
    }
}
