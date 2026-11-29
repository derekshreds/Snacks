using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Snacks.Services.Updates;

/// <summary>
///     The in-container updater of a Docker or Unraid container (<see cref="ContainerRelease"/>): nothing gets the Docker
///     socket and no container is recreated. Under the same rules as the desktop app — automatic updates on (on a worker:
///     its master's policy and target), a click on Restart or a worker's own install, and the wind-down first — it
///     <list type="number">
///       <item><description>downloads the release's signed manifest, checks the signature against the image's key and the
///         release's needs against this image (a release that needs a new image stops here: "needs a new image"),</description></item>
///       <item><description>downloads the tarball into a temporary folder under the work directory, checks size and
///         SHA-256, and unpacks it into <c>/app/work/app/&lt;version&gt;/</c> (persisted with the work directory's
///         <c>app</c> volume),</description></item>
///       <item><description>once the install is due and nothing runs any more, marks that version pending and exits with
///         <see cref="ContainerRelease.RestartExitCode"/>: the entrypoint's supervisor starts it, keeps it when it answers
///         <c>/api/health</c>, and otherwise marks it bad and goes back to the previous one.</description></item>
///     </list>
///     It reports through the same <c>desktop-update-status.json</c> as the desktop app, so the notice, the wind-down and
///     the master's Updates list work the same way.
/// </summary>
public sealed class ContainerUpdateService : IHostedService, IDisposable
{
    /// <summary> The named HttpClient for release downloads: no cookies, HTTPS redirects only (GitHub's asset hosts). </summary>
    public const string HttpClientName = "SnacksReleaseDownload";

    private readonly UpdateCheckService       _updates;
    private readonly IHttpClientFactory       _http;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly Func<string, string?>    _env;
    private readonly string                   _appRoot;
    private readonly string                   _statusFile;
    private readonly string?                  _blocker;
    private readonly ImageInfo?               _image;
    private readonly string?                  _publicKey;
    private readonly SemaphoreSlim            _gate = new(1, 1);
    private readonly Dictionary<string, DateTime> _failedAt = new(StringComparer.Ordinal);
    private CancellationTokenSource _stopping = new();
    private Task? _loop;
    private DesktopUpdateStatus _status = new() { State = "idle", SelfUpdate = true };

    /// <summary> After a failed download or a refused release, the same version is not tried again for this long. </summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(4);

    public ContainerUpdateService(UpdateCheckService updates, IHttpClientFactory http, IHostApplicationLifetime lifetime, FileService files)
        : this(updates, http, lifetime, Environment.GetEnvironmentVariable,
               Path.Combine(files.GetWorkingDirectory(), "app"), Path.Combine(files.GetWorkingDirectory(), "config"),
               ContainerRelease.LoadImageInfo(), ContainerRelease.LoadPublicKey())
    { }

    /// <summary> Test constructor. </summary>
    internal ContainerUpdateService(UpdateCheckService updates, IHttpClientFactory http, IHostApplicationLifetime lifetime,
                                    Func<string, string?> env, string appRoot, string configDir, ImageInfo? image, string? publicKey)
    {
        _updates    = updates;
        _http       = http;
        _lifetime   = lifetime;
        _env        = env;
        _appRoot    = appRoot;
        _statusFile = Path.Combine(configDir, UpdateCheckService.DesktopStatusFile);
        _image      = image;
        _publicKey  = publicKey;
        _blocker    = Blocker(updates.Kind, env, image, publicKey);
    }

    /// <summary> Why this container does not update itself (null when it does). </summary>
    public string? Unavailable => _blocker;

    /// <summary>
    ///     Why the in-container updater is off here, or null when it runs: only in a Docker or Unraid container whose image's
    ///     entrypoint supervises the app, that describes itself and carries a release-signing key, and not switched off with
    ///     <c>SNACKS_CONTAINER_UPDATES=false</c>.
    /// </summary>
    public static string? Blocker(string kind, Func<string, string?> env, ImageInfo? image = null, string? publicKey = null, bool readImage = true)
    {
        if (kind is not (InstallKind.Docker or InstallKind.Unraid)) return "not a container";
        if (env(ContainerRelease.OptOutVariable)?.Trim().ToLowerInvariant() is "false" or "0" or "off" or "no") return "switched off (SNACKS_CONTAINER_UPDATES=false)";
        if (env(ContainerRelease.SupervisorVariable) != "1") return "this image's entrypoint does not supervise the app";
        image     ??= readImage ? ContainerRelease.LoadImageInfo() : null;
        publicKey ??= readImage ? ContainerRelease.LoadPublicKey() : null;
        if (image == null) return "this image does not describe itself";
        if (publicKey == null) return "this image carries no release-signing key";
        return null;
    }

    /******************************************************************
     *  Hosted service
     ******************************************************************/

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_blocker != null)
        {
            if (_updates.Kind is InstallKind.Docker or InstallKind.Unraid)
                Log.Information("Updates: this container does not update itself ({Reason}); the notice gives the image command", _blocker);
            return Task.CompletedTask;
        }
        _stopping = new CancellationTokenSource();
        ReportSupervisorOutcome();
        RecoverStaged();
        _loop = Task.Run(() => LoopAsync(_stopping.Token));
        return Task.CompletedTask;
    }

    /// <summary>
    ///     A download staged before this start (the container was restarted before it was installed) is picked up again
    ///     rather than downloaded twice; staged versions no newer than this one are removed.
    /// </summary>
    private void RecoverStaged()
    {
        try
        {
            if (!Directory.Exists(_appRoot)) return;
            string? newest = null;
            foreach (var dir in Directory.GetDirectories(_appRoot))
            {
                var version = Path.GetFileName(dir);
                if (!File.Exists(Path.Combine(dir, "staged")) || ReleaseVersion.Parse(version) == null) continue;
                if (!ReleaseVersion.IsNewer(version, _updates.CurrentVersion)) { Directory.Delete(dir, recursive: true); continue; }
                if (newest == null || ReleaseVersion.IsNewer(version, newest)) newest = version;
            }
            if (newest != null && _status.State is "idle")
                WriteStatus(new DesktopUpdateStatus { State = "downloaded", Version = newest, Percent = 100, SelfUpdate = true });
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not look for a staged update");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        if (_loop != null) await Task.WhenAny(_loop, Task.Delay(3000, cancellationToken)).ConfigureAwait(false);
    }

    public void Dispose() { _stopping.Dispose(); _gate.Dispose(); }

    private async Task LoopAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { Log.Warning($"Updates: container update step failed: {ex.Message}"); }
            // Quick while winding down (the install follows the last transcode at once); otherwise every 30 s.
            await Task.Delay(_updates.HoldActive ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
    }

    /// <summary> One step: download and stage the target when it is due, install a staged one when its install is due. </summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var state   = _updates.GetEffectiveState();
            var restart = _updates.CurrentRestartRequest;
            var target  = state.AutoUpdate || restart != null ? state.TargetVersion : null;
            var current = _updates.CurrentVersion;

            var knownBad = target != null && File.Exists(Path.Combine(_appRoot, target, "bad"));
            if (!knownBad && ShouldDownload(target, current, StagedVersion(), _status, _failedAt, DateTime.UtcNow))
                await PrepareAsync(target!, ct).ConfigureAwait(false);

            _updates.EvaluateHold();
            var staged = StagedVersion();
            if (staged == null || staged != target || !_updates.HoldActive) return;
            var force = restart?.Mode == "force";
            if (!force && _updates.IsTranscodeActive()) return;
            Activate(staged);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     Whether to fetch <paramref name="target"/> now. Pure. Only a newer target than what runs, not already staged or
    ///     being fetched, not refused for this image ("needs a new image"), and not failed in the last
    ///     <see cref="RetryAfterFailure"/>. On a worker the target is its master's (capped at the master's major version),
    ///     so a worker follows its master.
    /// </summary>
    internal static bool ShouldDownload(string? target, string current, string? staged, DesktopUpdateStatus status,
                                        IReadOnlyDictionary<string, DateTime> failedAt, DateTime nowUtc)
    {
        if (target == null || !ReleaseVersion.IsNewer(target, current) || staged == target) return false;
        if (status.Version == target && status.State is "checking" or "downloading" or "needs-image") return false;
        return !failedAt.TryGetValue(target, out var failed) || nowUtc - failed > RetryAfterFailure;
    }

    /******************************************************************
     *  Download and stage
     ******************************************************************/

    private async Task PrepareAsync(string version, CancellationToken ct)
    {
        var image = _image!;
        var name  = ContainerRelease.AssetBaseName(version, image.Arch);
        var baseUrl = $"{(_env("SNACKS_RELEASE_DOWNLOAD_BASE") ?? ContainerRelease.DefaultDownloadBase).TrimEnd('/')}/v{version}";
        Directory.CreateDirectory(_appRoot);
        var temp = Path.Combine(_appRoot, $".download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            WriteStatus(new DesktopUpdateStatus { State = "checking", Version = version, SelfUpdate = true });
            using var client = _http.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromMinutes(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UpdateCheckService.UserAgent);

            var manifestBytes = await GetBytesAsync(client, $"{baseUrl}/{name}.manifest.json", 64 * 1024, ct).ConfigureAwait(false);
            var signature     = await GetBytesAsync(client, $"{baseUrl}/{name}.manifest.json.sig", 4 * 1024, ct).ConfigureAwait(false);
            if (!ContainerRelease.VerifySignature(manifestBytes, signature, _publicKey))
            {
                Fail(version, "the release's signature does not match this image's key");
                return;
            }
            var manifest = ContainerRelease.ParseManifest(manifestBytes);
            var refusal  = manifest == null ? "the release description is unreadable" : ContainerRelease.CheckRequirements(manifest, image, version);
            if (refusal != null)
            {
                // Nothing is downloaded: only a new image brings this release.
                _failedAt[version] = DateTime.UtcNow;
                Log.Information("Updates: v{Version} needs a new image: {Reason}", version, refusal);
                WriteStatus(new DesktopUpdateStatus { State = "needs-image", Version = version, SelfUpdate = true, Reason = refusal });
                return;
            }

            WriteStatus(new DesktopUpdateStatus { State = "downloading", Version = version, Percent = 0, SelfUpdate = true });
            var archive = Path.Combine(temp, manifest!.File);
            await DownloadAsync(client, $"{baseUrl}/{manifest.File}", archive, manifest.Size, version, ct).ConfigureAwait(false);
            if (!await ContainerRelease.MatchesAsync(archive, manifest, ct).ConfigureAwait(false))
            {
                Fail(version, "the download does not match the signed release description");
                return;
            }

            var unpacked = Path.Combine(temp, "app");
            Directory.CreateDirectory(unpacked);
            await using (var file = File.OpenRead(archive))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
                await TarFile.ExtractToDirectoryAsync(gzip, unpacked, overwriteFiles: false, ct).ConfigureAwait(false);
            if (!File.Exists(Path.Combine(unpacked, "Snacks.dll")))
            {
                Fail(version, "the release holds no Snacks.dll");
                return;
            }
            LinkOcrLibraries(unpacked, image.Arch);
            File.WriteAllBytes(Path.Combine(unpacked, "manifest.json"), manifestBytes);
            File.WriteAllText(Path.Combine(unpacked, "staged"), DateTime.UtcNow.ToString("O"));

            var dest = Path.Combine(_appRoot, version);
            if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
            Directory.Move(unpacked, dest);
            Log.Information("Updates: v{Version} is downloaded and ready in {Path}", version, dest);
            WriteStatus(new DesktopUpdateStatus { State = "downloaded", Version = version, Percent = 100, SelfUpdate = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Fail(version, ex.Message);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
        }
    }

    private void Fail(string version, string reason)
    {
        _failedAt[version] = DateTime.UtcNow;
        Log.Warning("Updates: could not download v{Version}: {Reason}", version, reason);
        WriteStatus(new DesktopUpdateStatus { State = "error", Version = version, SelfUpdate = true, Reason = reason });
    }

    private static async Task<byte[]> GetBytesAsync(HttpClient client, string url, int limit, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException($"{url} is too large");
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length > limit) throw new InvalidDataException($"{url} is too large");
        return bytes;
    }

    private async Task DownloadAsync(HttpClient client, string url, string path, long size, string version, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input  = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = File.Create(path);
        var buffer = new byte[1024 * 1024];
        long total = 0;
        var lastReport = DateTime.UtcNow;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > size) throw new InvalidDataException("the download is larger than the release says");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            if (DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(2))
            {
                lastReport = DateTime.UtcNow;
                WriteStatus(new DesktopUpdateStatus { State = "downloading", Version = version, Percent = Math.Round(100.0 * total / Math.Max(1, size)), SelfUpdate = true });
            }
        }
    }

    /// <summary>
    ///     The TesseractOCR loader's library names, pointed at the distribution's own libraries — what the Dockerfile does for
    ///     the image's <c>/app</c>. The release carries no links (the tar reader refuses links that leave the folder).
    /// </summary>
    private static void LinkOcrLibraries(string appDir, string arch)
    {
        var lib = $"/lib/{(arch == "arm64" ? "aarch64" : "x86_64")}-linux-gnu";
        var x64 = Path.Combine(appDir, "x64");
        Directory.CreateDirectory(x64);
        TryLink(Path.Combine(x64, "libleptonica-1.85.0.dll.so"), $"{lib}/liblept.so.5");
        TryLink(Path.Combine(x64, "libtesseract55.dll.so"), $"{lib}/libtesseract.so.5");

        static void TryLink(string link, string target)
        {
            try { if (!File.Exists(link)) File.CreateSymbolicLink(link, target); }
            catch (Exception ex) { Log.Debug(ex, "Updates: could not link {Link}", link); }
        }
    }

    /******************************************************************
     *  Install
     ******************************************************************/

    /// <summary> The version waiting in <c>/app/work/app</c> to be installed (unpacked, not yet run). </summary>
    internal string? StagedVersion()
    {
        if (_status.State is not ("downloaded" or "installing") || _status.Version == null) return null;
        var dir = Path.Combine(_appRoot, _status.Version);
        return File.Exists(Path.Combine(dir, "staged")) && File.Exists(Path.Combine(dir, "Snacks.dll")) ? _status.Version : null;
    }

    /// <summary>
    ///     Hands the staged version to the supervisor: marks it pending and stops the app with the restart exit code. The
    ///     supervisor runs it and keeps it once it answers <c>/api/health</c>.
    /// </summary>
    private void Activate(string version)
    {
        var dir = Path.Combine(_appRoot, version);
        File.WriteAllText(Path.Combine(dir, "pending"), DateTime.UtcNow.ToString("O"));
        File.Delete(Path.Combine(dir, "staged"));
        WriteStatus(new DesktopUpdateStatus { State = "installing", Version = version, Percent = 100, SelfUpdate = true });
        Log.Information("Updates: installing v{Version} — restarting into it", version);
        Environment.ExitCode = ContainerRelease.RestartExitCode;
        _lifetime.StopApplication();
    }

    /// <summary>
    ///     What the supervisor did at the last start, from its <c>state.json</c>: the update went in ("updated") or the new
    ///     version never became healthy and it went back ("rolled-back"). Reported once through the status file.
    /// </summary>
    private void ReportSupervisorOutcome()
    {
        try
        {
            // This start is the version the last run installed (the supervisor records "updated" only once it is healthy,
            // which is after this start): say so now.
            if (File.Exists(_statusFile))
            {
                using var last = JsonDocument.Parse(File.ReadAllText(_statusFile));
                if (last.RootElement.TryGetProperty("state", out var s) && s.GetString() == "installing"
                    && last.RootElement.TryGetProperty("version", out var v) && v.GetString() == _updates.CurrentVersion)
                    WriteStatus(new DesktopUpdateStatus { State = "updated", Version = _updates.CurrentVersion, SelfUpdate = true });
            }

            var path = Path.Combine(_appRoot, "state.json");
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            string? Str(string n) => root.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var outcome = SupervisorOutcome(Str("event"), Str("failed"), Str("running"), Str("from"), _updates.CurrentVersion);
            if (outcome != null) WriteStatus(outcome);
            File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: unreadable supervisor state");
        }
    }

    /// <summary> The status to show for the supervisor's last start. Pure. </summary>
    internal static DesktopUpdateStatus? SupervisorOutcome(string? evt, string? failed, string? running, string? from, string current) => evt switch
    {
        "updated"     => new DesktopUpdateStatus { State = "updated", Version = current, SelfUpdate = true, Reason = from == null ? null : $"from v{from}" },
        "rolled-back" => new DesktopUpdateStatus { State = "rolled-back", Version = failed, SelfUpdate = true,
                                                   Reason = $"The update to v{failed} did not start; Snacks went back to v{running ?? current}" },
        _             => null,
    };

    private void WriteStatus(DesktopUpdateStatus status)
    {
        status.UpdatedAtUtc = DateTime.UtcNow;
        _status = status;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_statusFile)!);
            var tmp = _statusFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(status, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
            File.Move(tmp, _statusFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Updates: could not write the container update status");
        }
    }
}
