using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Snacks.Models;
using Snacks.Services.Updates;
using Xunit;

namespace Snacks.Tests.Updates;

/// <summary>
///     The in-container updater of Docker and Unraid images: a server release is installed only when its manifest carries
///     a valid signature by the key the image pins and asks for nothing this image lacks; a worker fetches exactly its
///     master's target; and the image's supervisor (Snacks/supervisor-lib.sh) runs the newer of the image's app and a
///     downloaded one, keeps a new version only once it is healthy, and otherwise goes back.
/// </summary>
public sealed class ContainerUpdateTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 28, 8, 0, 0, TimeSpan.Zero);
    private static readonly ImageInfo Image = new() { ImageLevel = 1, DotnetMajor = 10, JellyfinFfmpeg = "7.1.4-3", Arch = "arm64" };

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly string _dir = Directory.CreateTempSubdirectory("snacks-container-update-").FullName;

    public void Dispose()
    {
        _key.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string PublicKeyPem => _key.ExportSubjectPublicKeyInfoPem();

    private static ReleaseManifest Manifest(string version, string arch = "arm64", int level = 1, int dotnet = 10, string jellyfin = "7.1.4-3",
                                            string file = "", long size = 1, string? sha = null) => new()
    {
        Version = version, Arch = arch, File = file.Length > 0 ? file : ContainerRelease.AssetBaseName(version, arch) + ".tar.gz",
        Size = size, Sha256 = sha ?? new string('a', 64),
        Requires = new ReleaseRequirements { ImageLevel = level, DotnetMajor = dotnet, JellyfinFfmpeg = jellyfin },
    };

    private byte[] Sign(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    /******************************************************************
     *  Signature and image requirements
     ******************************************************************/

    [Fact]
    public void Only_a_manifest_signed_by_the_pinned_key_is_accepted()
    {
        var bytes = ContainerRelease.SerializeManifest(Manifest("3.1.0"));
        var signature = Sign(bytes);

        ContainerRelease.VerifySignature(bytes, signature, PublicKeyPem).Should().BeTrue();

        var tampered = (byte[])bytes.Clone();
        tampered[^3] ^= 1;
        ContainerRelease.VerifySignature(tampered, signature, PublicKeyPem).Should().BeFalse("a changed manifest");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ContainerRelease.VerifySignature(bytes, signature, other.ExportSubjectPublicKeyInfoPem()).Should().BeFalse("another key");
        ContainerRelease.VerifySignature(bytes, [1, 2, 3], PublicKeyPem).Should().BeFalse("garbage");
        ContainerRelease.VerifySignature(bytes, signature, null).Should().BeFalse("an image without a pinned key installs nothing");
        ContainerRelease.VerifySignature(bytes, signature, "").Should().BeFalse();
    }

    [Fact]
    public void A_release_that_needs_another_image_is_refused_with_the_reason()
    {
        ContainerRelease.CheckRequirements(Manifest("3.1.0"), Image, "3.1.0").Should().BeNull();
        ContainerRelease.CheckRequirements(Manifest("3.1.0", level: 2), Image, "3.1.0").Should().Contain("newer image");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", dotnet: 11), Image, "3.1.0").Should().Contain(".NET 11");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", jellyfin: "7.1.5-1"), Image, "3.1.0").Should().Contain("jellyfin-ffmpeg 7.1.5-1");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", arch: "x64"), Image, "3.1.0").Should().Contain("for x64");
        ContainerRelease.CheckRequirements(Manifest("3.1.0"), Image, "3.2.0").Should().Contain("not v3.2.0");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", file: "../evil.tar.gz"), Image, "3.1.0").Should().Contain("no usable file");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", sha: "xyz"), Image, "3.1.0").Should().Contain("SHA-256");
        ContainerRelease.CheckRequirements(Manifest("3.1.0", level: 0), Image, "3.1.0").Should().BeNull("an older image level is fine");
    }

    [Fact]
    public void The_updater_runs_only_in_a_supervised_container_that_pins_a_key()
    {
        Func<string, string?> env(params (string, string)[] vars) => n => vars.FirstOrDefault(v => v.Item1 == n).Item2;
        var supervised = env((ContainerRelease.SupervisorVariable, "1"));

        ContainerUpdateService.Blocker(InstallKind.Docker, supervised, Image, PublicKeyPem).Should().BeNull();
        ContainerUpdateService.Blocker(InstallKind.Unraid, supervised, Image, PublicKeyPem).Should().BeNull("Unraid needs no special case: nothing recreates the container");
        ContainerUpdateService.Blocker(InstallKind.Desktop, supervised, Image, PublicKeyPem).Should().Be("not a container");
        ContainerUpdateService.Blocker(InstallKind.Docker, env(), Image, PublicKeyPem, readImage: false).Should().Contain("does not supervise");
        ContainerUpdateService.Blocker(InstallKind.Docker, supervised, null, PublicKeyPem, readImage: false).Should().Contain("does not describe itself");
        ContainerUpdateService.Blocker(InstallKind.Docker, supervised, Image, null, readImage: false).Should().Contain("no release-signing key");
        ContainerUpdateService.Blocker(InstallKind.Docker, env((ContainerRelease.SupervisorVariable, "1"), (ContainerRelease.OptOutVariable, "false")), Image, PublicKeyPem)
            .Should().Contain("switched off");
    }

    [Fact]
    public void A_target_is_fetched_once_and_not_again_after_a_refusal_or_failure()
    {
        var idle = new DesktopUpdateStatus { State = "idle" };
        var none = new Dictionary<string, DateTime>();
        var now = Start.UtcDateTime;

        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", null, idle, none, now).Should().BeTrue();
        ContainerUpdateService.ShouldDownload(null, "3.0.0", null, idle, none, now).Should().BeFalse("automatic updates off: no target");
        ContainerUpdateService.ShouldDownload("3.0.0", "3.0.0", null, idle, none, now).Should().BeFalse("already running it");
        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", "3.1.0", idle, none, now).Should().BeFalse("already staged");
        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", null, new DesktopUpdateStatus { State = "downloading", Version = "3.1.0" }, none, now).Should().BeFalse();
        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", null, new DesktopUpdateStatus { State = "needs-image", Version = "3.1.0" }, none, now).Should().BeFalse();
        ContainerUpdateService.ShouldDownload("3.2.0", "3.0.0", null, new DesktopUpdateStatus { State = "needs-image", Version = "3.1.0" }, none, now).Should().BeTrue("a new target is tried");
        var failed = new Dictionary<string, DateTime> { ["3.1.0"] = now.AddMinutes(-5) };
        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", null, idle, failed, now).Should().BeFalse();
        ContainerUpdateService.ShouldDownload("3.1.0", "3.0.0", null, idle, failed, now + ContainerUpdateService.RetryAfterFailure).Should().BeTrue();
    }

    [Fact]
    public void The_supervisors_last_start_is_reported_once()
    {
        ContainerUpdateService.SupervisorOutcome("updated", null, "3.1.0", "3.0.0", "3.1.0")!.State.Should().Be("updated");
        var back = ContainerUpdateService.SupervisorOutcome("rolled-back", "3.1.0", "3.0.0", null, "3.0.0")!;
        back.State.Should().Be("rolled-back");
        back.Version.Should().Be("3.1.0");
        back.Reason.Should().Be("The update to v3.1.0 did not start; Snacks went back to v3.0.0");
        ContainerUpdateService.SupervisorOutcome(null, null, null, null, "3.0.0").Should().BeNull();
    }

    /******************************************************************
     *  A worker follows its master: download, verify, stage, install
     ******************************************************************/

    [Fact]
    public async Task A_worker_downloads_its_masters_target_verifies_it_and_installs_it_after_the_wind_down()
    {
        var target  = Versions.NewerSameMajor;
        var appRoot = Path.Combine(_dir, "app");
        var config  = Path.Combine(_dir, "config");
        Directory.CreateDirectory(config);
        var (tarball, manifestBytes) = BuildRelease(target);
        var http = new ScriptedHttp
        {
            Respond = req =>
            {
                var name = req.RequestUri!.AbsolutePath.Split('/').Last();
                if (!req.RequestUri.AbsolutePath.Contains($"/v{target}/")) return new HttpResponseMessage(HttpStatusCode.NotFound);
                if (name.EndsWith(".manifest.json", StringComparison.Ordinal)) return Bytes(manifestBytes);
                if (name.EndsWith(".manifest.json.sig", StringComparison.Ordinal)) return Bytes(Sign(manifestBytes));
                if (name.EndsWith(".tar.gz", StringComparison.Ordinal)) return Bytes(tarball);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
        };
        var cluster = new FakeClusterContext
        {
            Role = UpdateRole.Worker,
            MasterPolicy = new MasterUpdatePolicy { MasterHostname = "Tower", MasterVersion = target, AutoUpdate = true, CheckEnabled = true, TargetVersion = target },
            Encodes = 1,
        };
        using var updates = new UpdateCheckService(http, cluster, () => config, new ManualClock(Start), AppVersion.Current, InstallKind.Docker, _ => null, containerSelfUpdate: true);
        var lifetime = new Lifetime();
        using var service = new ContainerUpdateService(updates, http, lifetime, n => n == "SNACKS_RELEASE_DOWNLOAD_BASE" ? "https://example.invalid/dl" : null,
                                                      appRoot, config, Image, PublicKeyPem);

        await service.TickAsync(CancellationToken.None);

        http.Requests.Select(r => r.RequestUri!.AbsoluteUri).Should().Contain($"https://example.invalid/dl/v{target}/{ContainerRelease.AssetBaseName(target, "arm64")}.tar.gz",
            "the worker fetches its master's target, not whatever is newest");
        var staged = Path.Combine(appRoot, target);
        File.Exists(Path.Combine(staged, "Snacks.dll")).Should().BeTrue();
        File.Exists(Path.Combine(staged, "staged")).Should().BeTrue();
        File.ReadAllBytes(Path.Combine(staged, "manifest.json")).Should().Equal(manifestBytes);
        Directory.GetDirectories(appRoot).Should().ContainSingle("the download folder is gone");
        updates.ReadDesktopStatus()!.State.Should().Be("downloaded");

        // The master's policy installs it by itself: the wind-down starts, and nothing installs while an encode runs.
        updates.HoldActive.Should().BeTrue();
        lifetime.Stopped.Should().BeFalse();

        cluster.Encodes = 0;
        await service.TickAsync(CancellationToken.None);
        lifetime.Stopped.Should().BeTrue("idle: it hands over to the supervisor at once");
        Environment.ExitCode.Should().Be(ContainerRelease.RestartExitCode);
        Environment.ExitCode = 0;
        File.Exists(Path.Combine(staged, "pending")).Should().BeTrue();
        File.Exists(Path.Combine(staged, "staged")).Should().BeFalse();
    }

    [Fact]
    public async Task A_release_signed_by_another_key_or_needing_a_new_image_is_never_unpacked()
    {
        var target = Versions.NewerSameMajor;
        var config = Path.Combine(_dir, "config");
        Directory.CreateDirectory(config);
        var (tarball, manifestBytes) = BuildRelease(target, jellyfin: "9.9.9-1");
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var (signature, expected) in new[]
                 {
                     (stranger.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), "error"),
                     (Sign(manifestBytes), "needs-image"),
                 })
        {
            var appRoot = Path.Combine(_dir, $"app-{expected}");
            var http = new ScriptedHttp
            {
                Respond = req =>
                {
                    var name = req.RequestUri!.AbsolutePath.Split('/').Last();
                    if (name.EndsWith(".manifest.json", StringComparison.Ordinal)) return Bytes(manifestBytes);
                    if (name.EndsWith(".sig", StringComparison.Ordinal)) return Bytes(signature);
                    return Bytes(tarball);
                },
            };
            var cluster = new FakeClusterContext { Role = UpdateRole.Standalone };
            File.WriteAllText(Path.Combine(config, "update-check.json"), $$"""{ "latestVersion": "{{target}}", "latestTag": "v{{target}}", "lastAttemptUtc": "{{Start.UtcDateTime:O}}" }""");
            using var updates = new UpdateCheckService(http, cluster, () => config, new ManualClock(Start), AppVersion.Current, InstallKind.Docker, _ => null, containerSelfUpdate: true);
            updates.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
            using var service = new ContainerUpdateService(updates, http, new Lifetime(), _ => null, appRoot, config, Image, PublicKeyPem);

            await service.TickAsync(CancellationToken.None);

            http.Requests.Should().NotContain(r => r.RequestUri!.AbsolutePath.EndsWith(".tar.gz"), $"{expected}: the tarball is never fetched");
            (Directory.Exists(appRoot) ? Directory.GetDirectories(appRoot) : []).Should().BeEmpty();
            updates.ReadDesktopStatus()!.State.Should().Be(expected);
        }
    }

    private (byte[] Tarball, byte[] Manifest) BuildRelease(string version, string jellyfin = "7.1.4-3")
    {
        var src = Path.Combine(_dir, $"src-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(src, "wwwroot"));
        File.WriteAllText(Path.Combine(src, "Snacks.dll"), "not really an assembly");
        File.WriteAllText(Path.Combine(src, "wwwroot", "index.html"), "<html></html>");
        File.WriteAllText(Path.Combine(src, "manifest.json"), $$"""{ "version": "{{version}}" }""");
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            TarFile.CreateFromDirectory(src, gzip, includeBaseDirectory: false);
        var tarball = buffer.ToArray();
        var manifest = Manifest(version, jellyfin: jellyfin, size: tarball.Length, sha: Convert.ToHexStringLower(SHA256.HashData(tarball)));
        return (tarball, ContainerRelease.SerializeManifest(manifest));
    }

    private static HttpResponseMessage Bytes(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }

    /******************************************************************
     *  The image's supervisor (Snacks/supervisor-lib.sh)
     ******************************************************************/

    private static readonly string Lib = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Snacks", "supervisor-lib.sh"));

    private static string Bash(string script)
    {
        var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"source '{Lib}'\n{script}");
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        var error  = p.StandardError.ReadToEnd();
        p.WaitForExit();
        p.ExitCode.Should().Be(0, error);
        return output.Trim();
    }

    private string AppDir(string root, string version, params string[] markers)
    {
        var dir = Path.Combine(root, version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Snacks.dll"), "");
        File.WriteAllText(Path.Combine(dir, "manifest.json"), $"{{\n  \"version\": \"{version}\"\n}}\n");
        foreach (var m in markers) File.WriteAllText(Path.Combine(dir, m), "");
        return dir;
    }

    private string Choose(string image, string root) => Bash($"choose_app '{image}' '{root}' | tr '\\n' ' '");

    [Fact]
    public void The_supervisor_runs_the_newer_of_the_images_app_and_an_installed_download()
    {
        var image = AppDir(Path.Combine(_dir, "image"), "3.0.0");
        var root  = Path.Combine(_dir, "work-app");
        Directory.CreateDirectory(root);
        Choose(image, root).Should().Be($"{image} 3.0.0 image");

        AppDir(root, "3.1.0", "staged");
        Choose(image, root).Should().Be($"{image} 3.0.0 image", "a staged download waits for the install");

        var installed = AppDir(root, "3.2.0", "pending");
        Choose(image, root).Should().Be($"{installed} 3.2.0 download");

        File.WriteAllText(Path.Combine(installed, "bad"), "");
        Choose(image, root).Should().Be($"{image} 3.0.0 image", "a version that never became healthy is never run again");

        var newerImage = AppDir(Path.Combine(_dir, "image2"), "3.3.0");
        AppDir(root, "3.2.1", "good");
        Choose(newerImage, root).Should().Be($"{newerImage} 3.3.0 image", "a newer pulled image wins over an older download");
        Bash("semver_gt 3.10.0 3.9.9 && semver_gt 4.0.0 3.99.99 && ! semver_gt 3.0.0 3.0.0 && echo ok").Should().Be("ok");
    }

    [Fact]
    public void The_supervisor_keeps_the_current_and_previous_versions_and_drops_what_the_image_covers()
    {
        var root = Path.Combine(_dir, "work-app");
        foreach (var v in new[] { "3.0.5", "3.1.0", "3.2.0" }) AppDir(root, v, "good");
        AppDir(root, "3.3.0", "good");
        AppDir(root, "3.4.0", "bad");
        AppDir(root, "3.0.1", "staged");

        Bash($"cleanup_downloads '{root}' 3.0.9 3.3.0");

        Directory.GetDirectories(root).Select(Path.GetFileName).Should().BeEquivalentTo(["3.2.0", "3.3.0", "3.4.0"],
            "the running 3.3.0, the previous good 3.2.0, and the bad 3.4.0's marker; 3.0.5 and 3.0.1 are older than the image");
        Directory.GetFiles(Path.Combine(root, "3.4.0")).Select(Path.GetFileName).Should().Equal(["bad"]);
    }

    [Fact]
    public void The_supervisor_keeps_a_new_version_only_when_it_answered_health_in_time()
    {
        Bash("rollback_decision 0").Should().Be("good");
        Bash("rollback_decision 1").Should().Be("bad", "timed out");
        Bash("rollback_decision 2").Should().Be("bad", "exited before it was healthy");
        Bash("health_url 'http://+:6767'").Should().Be("http://127.0.0.1:6767/api/health");
        Bash("health_url 'http://0.0.0.0:8080;https://+:8443'").Should().Be("http://127.0.0.1:8080/api/health");
        Bash("health_url ''").Should().Be("http://127.0.0.1:6767/api/health");
        var root = Path.Combine(_dir, "state");
        Directory.CreateDirectory(root);
        Bash($"write_state '{root}' rolled-back 3.0.0 3.1.0");
        File.ReadAllText(Path.Combine(root, "state.json")).Should().Contain("\"failed\": \"3.1.0\"").And.Contain("\"running\": \"3.0.0\"");
    }
}
