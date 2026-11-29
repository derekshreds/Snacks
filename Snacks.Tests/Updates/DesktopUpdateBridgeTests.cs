using System.Text.Json;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Updates;
using Xunit;

namespace Snacks.Tests.Updates;

/// <summary>
///     The two files the backend shares with the desktop app (electron-app/updater.js, update-decision.js): what the backend
///     writes is exactly what the app reads before it may download or restart — the target only while automatic updates are
///     allowed, whether a transcode runs, how long it has been idle, a restart the user asked for — and what the app writes
///     back is read as it writes it. This file is what keeps the app from ever restarting mid-transcode.
/// </summary>
public sealed class DesktopUpdateBridgeTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);

    private static UpdateCheckService Service(TempConfigDir dir, FakeClusterContext cluster, string kind = InstallKind.Desktop)
    {
        File.WriteAllText(Path.Combine(dir.Path, "update-check.json"),
            $$"""{ "latestVersion": "{{Versions.NewerSameMajor}}", "latestTag": "v{{Versions.NewerSameMajor}}", "lastAttemptUtc": "{{Start.UtcDateTime:O}}" }""");
        return new UpdateCheckService(new ScriptedHttp(), cluster, () => dir.Path, new ManualClock(Start), Snacks.AppVersion.Current, kind, _ => null);
    }

    private static JsonElement Bridge(TempConfigDir dir) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(dir.Path, "desktop-update.json"))).RootElement.Clone();

    /// <summary> Writes the app's status file exactly as electron-app/updater.js writeStatus does. </summary>
    private static void AppReports(TempConfigDir dir, string state, string version) =>
        File.WriteAllText(Path.Combine(dir.Path, "desktop-update-status.json"), $$"""
            {
              "updatedAtUtc": "{{Start.UtcDateTime:O}}",
              "state": "{{state}}",
              "version": "{{version}}",
              "percent": 100,
              "selfUpdate": true,
              "reason": null
            }
            """);

    [Fact]
    public void The_app_reads_the_keys_the_backend_writes()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new FakeClusterContext { Role = UpdateRole.Standalone });
        service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });

        service.WriteDesktopBridge(force: true);

        var root = Bridge(dir);
        root.GetProperty("writtenAtUtc").GetDateTime().Should().Be(Start.UtcDateTime);
        var state = root.GetProperty("state");
        // update-decision.js reads exactly these.
        state.GetProperty("targetVersion").GetString().Should().Be(Versions.NewerSameMajor);
        state.GetProperty("busy").GetBoolean().Should().BeFalse();
        state.GetProperty("idleSinceUtc").GetDateTime().Should().Be(Start.UtcDateTime);
        state.GetProperty("restart").ValueKind.Should().Be(JsonValueKind.Null);
        state.GetProperty("autoRestartWhenIdle").GetBoolean().Should().BeFalse("a standalone app asks before it restarts");
    }

    [Fact]
    public void With_automatic_updates_off_the_app_gets_no_target()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new FakeClusterContext());
        service.WriteDesktopBridge(force: true);
        Bridge(dir).GetProperty("state").GetProperty("targetVersion").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void A_running_transcode_is_reported_busy_and_resets_the_idle_clock()
    {
        using var dir = new TempConfigDir();
        var cluster = new FakeClusterContext { Busy = true };
        using var service = Service(dir, cluster);
        service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });

        service.WriteDesktopBridge(force: true);

        var state = Bridge(dir).GetProperty("state");
        state.GetProperty("busy").GetBoolean().Should().BeTrue();
        state.GetProperty("idleSinceUtc").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void A_worker_under_a_master_that_allows_it_installs_by_itself_and_only_the_masters_target()
    {
        using var dir = new TempConfigDir();
        var cluster = new FakeClusterContext
        {
            Role = UpdateRole.Worker,
            MasterPolicy = new MasterUpdatePolicy
            {
                MasterHostname = "Tower", MasterVersion = Versions.NewerSameMajor, AutoUpdate = true, CheckEnabled = true,
                TargetVersion = Versions.NextMajor,   // a newer major than the master runs: capped by the worker itself
            },
        };
        using var service = Service(dir, cluster);

        service.WriteDesktopBridge(force: true);

        var state = Bridge(dir).GetProperty("state");
        state.GetProperty("autoRestartWhenIdle").GetBoolean().Should().BeTrue();
        state.GetProperty("targetVersion").GetString().Should().Be(Versions.NewerSameMajor);
        state.GetProperty("managedBy").GetString().Should().Be("Tower");
    }

    [Fact]
    public async Task Restart_is_accepted_only_for_a_downloaded_update_and_reaches_the_app()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new FakeClusterContext());
        service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });

        service.RequestRestart("now").Should().BeFalse("nothing is downloaded");
        AppReports(dir, "downloading", Versions.NewerSameMajor);
        service.RequestRestart("now").Should().BeFalse("still downloading");
        AppReports(dir, "downloaded", Versions.NewerSameMajor);
        service.RequestRestart("whenever").Should().BeFalse("only now or idle");
        service.RequestRestart("idle").Should().BeTrue();

        var until = DateTime.UtcNow.AddSeconds(5);
        JsonElement restart = default;
        while (DateTime.UtcNow < until)
        {
            if (File.Exists(Path.Combine(dir.Path, "desktop-update.json")))
            {
                restart = Bridge(dir).GetProperty("state").GetProperty("restart");
                if (restart.ValueKind == JsonValueKind.Object) break;
            }
            await Task.Delay(20);
        }
        restart.GetProperty("mode").GetString().Should().Be("idle");
    }

    [Fact]
    public void The_apps_report_is_read_as_it_writes_it_and_a_report_about_the_running_version_is_stale()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new FakeClusterContext());

        AppReports(dir, "downloaded", Versions.NewerSameMajor);
        var status = service.ReadDesktopStatus();
        status!.State.Should().Be("downloaded");
        status.Version.Should().Be(Versions.NewerSameMajor);
        status.SelfUpdate.Should().BeTrue();

        AppReports(dir, "downloaded", Snacks.AppVersion.Current);   // after the restart: that version is installed
        service.ReadDesktopStatus().Should().BeNull();
    }

    [Fact]
    public void Containers_and_manual_installs_write_no_bridge()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new FakeClusterContext(), InstallKind.Docker);
        service.WriteDesktopBridge(force: true);
        File.Exists(Path.Combine(dir.Path, "desktop-update.json")).Should().BeFalse();
        service.RequestRestart("now").Should().BeFalse();
    }

    /******************************************************************
     *  Wind-down
     ******************************************************************/

    /// <summary> The app's status file with the fields electron-app/updater.js adds on Windows. </summary>
    private static void AppReportsWindows(TempConfigDir dir, string state, string version, bool needsClick, string? declinedRequestAtUtc = null) =>
        File.WriteAllText(Path.Combine(dir.Path, "desktop-update-status.json"), JsonSerializer.Serialize(new
        {
            updatedAtUtc = Start.UtcDateTime, state, version, percent = 100, selfUpdate = true, reason = (string?)null,
            needsClick, elevation = declinedRequestAtUtc == null ? null : "declined", declinedRequestAtUtc,
        }));

    private static FakeClusterContext WorkerFollowing(bool autoUpdate) => new()
    {
        Role = UpdateRole.Worker,
        MasterPolicy = new MasterUpdatePolicy
        {
            MasterHostname = "Tower", MasterVersion = Versions.NewerSameMajor, AutoUpdate = autoUpdate, CheckEnabled = true,
            TargetVersion = Versions.NewerSameMajor,
        },
    };

    [Fact]
    public void A_due_install_winds_down_and_tells_the_app_and_the_master()
    {
        using var dir = new TempConfigDir();
        var cluster = WorkerFollowing(autoUpdate: true);
        cluster.Encodes = 2;
        using var service = Service(dir, cluster);
        AppReports(dir, "downloaded", Versions.NewerSameMajor);

        service.WriteDesktopBridge(force: true);

        cluster.Hold.IsActive.Should().BeTrue("the downloaded target installs by itself on this worker: nothing new may start");
        cluster.Hold.Version.Should().Be(Versions.NewerSameMajor);
        Bridge(dir).GetProperty("state").GetProperty("windingDown").GetBoolean().Should().BeTrue();
        var report = JsonSerializer.SerializeToElement(service.GetWorkerUpdateReport());
        report.GetProperty("state").GetString().Should().Be(WorkerUpdateStates.WindingDown);
        report.GetProperty("encodes").GetInt32().Should().Be(2);
    }

    [Fact]
    public void Nothing_winds_down_before_the_download_is_there_or_without_a_reason_to_install()
    {
        using var dir = new TempConfigDir();
        var worker = WorkerFollowing(autoUpdate: true);
        using (var service = Service(dir, worker))
        {
            AppReports(dir, "downloading", Versions.NewerSameMajor);
            service.WriteDesktopBridge(force: true);
            worker.Hold.IsActive.Should().BeFalse("still downloading");
        }

        var standalone = new FakeClusterContext();
        using var app = Service(dir, standalone);
        app.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        AppReports(dir, "downloaded", Versions.NewerSameMajor);
        app.WriteDesktopBridge(force: true);
        standalone.Hold.IsActive.Should().BeFalse("a standalone app waits for the user's Restart");
        app.RequestRestart("idle").Should().BeTrue();
        standalone.Hold.IsActive.Should().BeTrue("Restart when idle winds down at once");
    }

    [Fact]
    public void Switching_automatic_updates_off_or_losing_the_target_lifts_the_wind_down_at_once()
    {
        using var dir = new TempConfigDir();
        var standalone = new FakeClusterContext();
        using var app = Service(dir, standalone);
        app.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        AppReports(dir, "downloaded", Versions.NewerSameMajor);
        app.RequestRestart("now").Should().BeTrue();
        standalone.Hold.IsActive.Should().BeTrue();

        app.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = false });
        standalone.Hold.IsActive.Should().BeFalse("automatic updates switched off: the queue carries on");

        // A worker whose master turns automatic updates off (its target disappears).
        var worker = WorkerFollowing(autoUpdate: true);
        using var node = Service(dir, worker);
        node.WriteDesktopBridge(force: true);
        worker.Hold.IsActive.Should().BeTrue();
        worker.MasterPolicy!.AutoUpdate = false;
        node.WriteDesktopBridge(force: true);
        worker.Hold.IsActive.Should().BeFalse();
    }

    [Fact]
    public void On_Windows_a_worker_waits_for_a_click_and_a_refused_prompt_lifts_the_wind_down()
    {
        using var dir = new TempConfigDir();
        var worker = WorkerFollowing(autoUpdate: true);
        using var service = Service(dir, worker);
        AppReportsWindows(dir, "downloaded", Versions.NewerSameMajor, needsClick: true);

        service.WriteDesktopBridge(force: true);

        worker.Hold.IsActive.Should().BeFalse("Windows never installs by itself into an administrator prompt");
        Bridge(dir).GetProperty("state").GetProperty("autoRestartWhenIdle").GetBoolean().Should().BeFalse();
        var report = JsonSerializer.SerializeToElement(service.GetWorkerUpdateReport());
        report.GetProperty("state").GetString().Should().Be(WorkerUpdateStates.NeedsClick, "the master's Updates list says it needs a click there");

        // The click: the wind-down starts. The prompt is then refused: the app reports it, the request is dropped.
        service.RequestRestart("now").Should().BeTrue();
        worker.Hold.IsActive.Should().BeTrue();
        string? requestedAt = null;
        for (var until = DateTime.UtcNow.AddSeconds(5); requestedAt == null && DateTime.UtcNow < until; Thread.Sleep(20))
        {
            service.WriteDesktopBridge(force: true);
            var restart = Bridge(dir).GetProperty("state").GetProperty("restart");
            if (restart.ValueKind == JsonValueKind.Object) requestedAt = restart.GetProperty("requestedAtUtc").GetString();
        }
        requestedAt.Should().NotBeNull("the app sees the click");
        AppReportsWindows(dir, "downloaded", Versions.NewerSameMajor, needsClick: true, declinedRequestAtUtc: requestedAt);
        service.WriteDesktopBridge(force: true);
        worker.Hold.IsActive.Should().BeFalse("a refused prompt leaves Snacks running and the queue carries on");
        Bridge(dir).GetProperty("state").GetProperty("restart").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void Restart_now_during_the_wind_down_is_accepted()
    {
        using var dir = new TempConfigDir();
        var standalone = new FakeClusterContext { Encodes = 1 };
        using var app = Service(dir, standalone);
        app.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        AppReports(dir, "downloaded", Versions.NewerSameMajor);
        app.RequestRestart("idle").Should().BeTrue();
        app.RequestRestart("force").Should().BeTrue();
        // RequestRestart also writes the bridge in the background; a write already under way makes this one a no-op.
        string? mode = null;
        for (var until = DateTime.UtcNow.AddSeconds(5); mode != "force" && DateTime.UtcNow < until; Thread.Sleep(20))
        {
            app.WriteDesktopBridge(force: true);
            if (!File.Exists(Path.Combine(dir.Path, "desktop-update.json"))) continue;
            var restart = Bridge(dir).GetProperty("state").GetProperty("restart");
            mode = restart.ValueKind == JsonValueKind.Object ? restart.GetProperty("mode").GetString() : null;
        }
        mode.Should().Be("force");
        var view = JsonSerializer.SerializeToElement(app.GetStatusView()).GetProperty("desktop").GetProperty("windingDown");
        view.GetProperty("encodes").GetInt32().Should().Be(1);
    }

    [Fact]
    public void The_unsandboxed_AppImage_note_shows_until_it_is_dismissed_on_this_install()
    {
        using var dir = new TempConfigDir();
        File.WriteAllText(Path.Combine(dir.Path, "desktop-update-status.json"), JsonSerializer.Serialize(new
        {
            updatedAtUtc = Start.UtcDateTime, state = "idle", selfUpdate = true, unsandboxed = true,
        }));
        using (var app = Service(dir, new FakeClusterContext()))
        {
            Note(app).Should().BeTrue("electron-app/updater.js reports the AppImage runs without Chromium's sandbox");
            app.DismissSandboxNote();
            Note(app).Should().BeFalse();
        }
        using var restarted = Service(dir, new FakeClusterContext());
        Note(restarted).Should().BeFalse("the dismissal is kept by the install, not the browser");

        static bool Note(UpdateCheckService s) =>
            JsonSerializer.SerializeToElement(s.GetStatusView()).GetProperty("desktop").GetProperty("unsandboxed").GetBoolean();
    }
}
