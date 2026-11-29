using System.Net;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Updates;
using Xunit;

namespace Snacks.Tests.Updates;

/// <summary>
///     The release check: one anonymous request to GitHub's "latest release" endpoint at most every 12 hours (also across
///     restarts), its answer kept on disk, silence when offline, and none at all when switched off or on a worker.
/// </summary>
public sealed class UpdateCheckServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero);

    private static string LatestJson(string tag, bool draft = false, bool prerelease = false,
                                     string url = "https://github.com/derekshreds/Snacks/releases/tag/") =>
        $$"""
        {
          "tag_name": "{{tag}}",
          "name": "Snacks {{tag}}",
          "draft": {{(draft ? "true" : "false")}},
          "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "{{url}}{{tag}}",
          "published_at": "2026-11-20T10:00:00Z"
        }
        """;

    private static UpdateCheckService Service(TempConfigDir dir, ScriptedHttp http, ManualClock clock,
                                              FakeClusterContext? cluster = null, string installKind = InstallKind.Docker) =>
        // No environment: SNACKS_UPDATE_CHECK set for the test run itself must not switch these checks off.
        new(http, cluster ?? new FakeClusterContext(), () => dir.Path, clock, Snacks.AppVersion.Current, installKind, _ => null);

    [Fact]
    public void The_latest_release_answer_is_read_from_GitHubs_fields()
    {
        UpdateCheckService.TryParseLatestRelease(LatestJson("v3.1.0"), out var cache).Should().BeTrue();
        cache.LatestVersion.Should().Be("3.1.0");
        cache.LatestTag.Should().Be("v3.1.0");
        cache.ReleaseUrl.Should().Be("https://github.com/derekshreds/Snacks/releases/tag/v3.1.0");
        cache.PublishedAtUtc.Should().Be(new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void Drafts_prereleases_and_unreadable_answers_are_refused()
    {
        UpdateCheckService.TryParseLatestRelease(LatestJson("v3.1.0", draft: true), out _).Should().BeFalse();
        UpdateCheckService.TryParseLatestRelease(LatestJson("v3.1.0", prerelease: true), out _).Should().BeFalse();
        UpdateCheckService.TryParseLatestRelease(LatestJson("v3.1.0-beta.1"), out _).Should().BeFalse();
        UpdateCheckService.TryParseLatestRelease(LatestJson("nightly"), out _).Should().BeFalse();
        UpdateCheckService.TryParseLatestRelease("{ not json", out _).Should().BeFalse();
        UpdateCheckService.TryParseLatestRelease("", out _).Should().BeFalse();
    }

    [Fact]
    public void A_release_page_outside_the_Snacks_releases_is_replaced_by_the_tag_page()
    {
        UpdateCheckService.TryParseLatestRelease(LatestJson("v3.1.0", url: "https://example.invalid/phish/"), out var cache)
            .Should().BeTrue();
        cache.ReleaseUrl.Should().Be("https://github.com/derekshreds/Snacks/releases/tag/v3.1.0");
    }

    [Fact]
    public async Task The_check_sends_one_GET_with_a_generic_user_agent_and_nothing_identifying()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var clock = new ManualClock(Start);
        using var service = Service(dir, http, clock);

        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeTrue();

        var request = http.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be(HttpMethod.Get);
        request.RequestUri!.ToString().Should().Be("https://api.github.com/repos/derekshreds/Snacks/releases/latest");
        request.Content.Should().BeNull();
        request.Headers.Select(h => h.Key).Should().BeEquivalentTo(["User-Agent", "Accept"]);
        request.Headers.UserAgent.ToString().Should().Be("Snacks-Update-Check");
        request.Headers.Accept.ToString().Should().Be("application/vnd.github+json");

        service.GetCache().LatestVersion.Should().Be(Versions.NewerSameMajor);
        service.GetEffectiveState().TargetVersion.Should().Be(Versions.NewerSameMajor);
    }

    [Fact]
    public async Task The_check_runs_at_most_every_12_hours_also_across_restarts()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var clock = new ManualClock(Start);

        using (var first = Service(dir, http, clock))
        {
            (await first.CheckIfDueAsync(CancellationToken.None)).Should().BeTrue();
            clock.Advance(TimeSpan.FromHours(1));
            (await first.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse();
        }

        // A restart 6 hours later keeps the answer and the limit.
        clock.Advance(TimeSpan.FromHours(5));
        using (var restarted = Service(dir, http, clock))
        {
            restarted.GetCache().LatestVersion.Should().Be(Versions.NewerSameMajor);
            (await restarted.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse();

            clock.Advance(TimeSpan.FromHours(6) + TimeSpan.FromMinutes(1));
            (await restarted.CheckIfDueAsync(CancellationToken.None)).Should().BeTrue();
        }

        http.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_offline_check_is_silent_keeps_the_last_answer_and_still_waits_12_hours()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var clock = new ManualClock(Start);
        using var service = Service(dir, http, clock);
        await service.CheckIfDueAsync(CancellationToken.None);

        http.Respond = _ => throw new HttpRequestException("network unreachable");
        clock.Advance(TimeSpan.FromHours(13));
        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeTrue("the request was sent, and its failure swallowed");

        var cache = service.GetCache();
        cache.LatestVersion.Should().Be(Versions.NewerSameMajor, "a failed check keeps the last answer");
        cache.LastAttemptUtc.Should().Be(clock.Now.UtcDateTime);

        clock.Advance(TimeSpan.FromHours(1));
        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse("a failed attempt also counts toward the 12 hours");

        http.Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden);   // rate limited
        clock.Advance(TimeSpan.FromHours(12));
        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeTrue();
        service.GetCache().LatestVersion.Should().Be(Versions.NewerSameMajor);
    }

    [Fact]
    public async Task Turning_the_check_off_stops_every_request_and_the_notice()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var clock = new ManualClock(Start);
        using var service = Service(dir, http, clock);
        await service.CheckIfDueAsync(CancellationToken.None);

        service.SaveSettings(new UpdateSettings { CheckEnabled = false, AutoUpdate = false });
        clock.Advance(TimeSpan.FromDays(3));
        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse();

        http.Requests.Should().HaveCount(1);
        service.GetEffectiveState().UpdateAvailable.Should().BeFalse();
        service.GetSettings().CheckEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("false")]
    [InlineData("0")]
    [InlineData("OFF")]
    public async Task The_environment_can_switch_the_check_off_whatever_the_setting_says(string value)
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var env  = new Dictionary<string, string?> { ["SNACKS_UPDATE_CHECK"] = value };
        using var service = new UpdateCheckService(http, new FakeClusterContext(), () => dir.Path, new ManualClock(Start),
                                                   Snacks.AppVersion.Current, InstallKind.Docker, name => env.GetValueOrDefault(name));

        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse();
        http.Requests.Should().BeEmpty();
        service.GetEffectiveState().CheckEnabled.Should().BeFalse();

        // Saving other switches meanwhile keeps the stored check setting for when the variable goes.
        service.SaveSettings(new UpdateSettings { CheckEnabled = false, AutoUpdate = true });
        service.GetSettings().CheckEnabled.Should().BeTrue();
        service.GetSettings().AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void The_check_is_on_by_default_and_automatic_updates_are_opt_in()
    {
        using var dir = new TempConfigDir();
        using var service = Service(dir, new ScriptedHttp(), new ManualClock(Start));

        var settings = service.GetSettings();
        settings.CheckEnabled.Should().BeTrue();
        settings.AutoUpdate.Should().BeFalse();
        service.GetEffectiveState().AutoUpdate.Should().BeFalse();
        service.GetPolicyForWorkers().AutoUpdate.Should().BeFalse("a fresh master lets no desktop worker update itself");
        File.Exists(Path.Combine(dir.Path, "updates.json")).Should().BeFalse("defaults are not written until someone saves");

        // A settings file that predates (or omits) the switch also reads as off.
        File.WriteAllText(Path.Combine(dir.Path, "updates.json"), """{ "checkEnabled": true }""");
        using var reloaded = Service(dir, new ScriptedHttp(), new ManualClock(Start));
        reloaded.GetSettings().AutoUpdate.Should().BeFalse();
    }

    [Fact]
    public async Task A_worker_never_sends_the_release_check_and_cannot_save_its_own_switches()
    {
        using var dir = new TempConfigDir();
        var http  = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var cluster = new FakeClusterContext
        {
            Role         = UpdateRole.Worker,
            MasterPolicy = new MasterUpdatePolicy { MasterHostname = "Tower", MasterVersion = Snacks.AppVersion.Current, CheckEnabled = true },
        };
        using var service = Service(dir, http, new ManualClock(Start), cluster);

        (await service.CheckIfDueAsync(CancellationToken.None)).Should().BeFalse();
        http.Requests.Should().BeEmpty("only the master asks GitHub");

        var save = () => service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        save.Should().Throw<InvalidOperationException>().WithMessage("Managed by the master (Tower)");
        service.GetSettings().AutoUpdate.Should().BeFalse("the refused save changed nothing");
    }

    [Fact]
    public async Task A_masters_policy_carries_its_check_answer_and_switches_to_the_workers()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        var cluster = new FakeClusterContext { Role = UpdateRole.Master, NodeName = "Tower" };
        using var service = Service(dir, http, new ManualClock(Start), cluster, InstallKind.Desktop);
        service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        await service.CheckIfDueAsync(CancellationToken.None);

        var policy = service.GetPolicyForWorkers();
        policy.MasterHostname.Should().Be("Tower");
        policy.MasterVersion.Should().Be(Snacks.AppVersion.Current);
        policy.AutoUpdate.Should().BeTrue();
        policy.LatestVersion.Should().Be(Versions.NewerSameMajor);
        policy.TargetVersion.Should().Be(Versions.NewerSameMajor, "a desktop master with automatic updates is updating to it");

        // The desktop app reports that this build cannot replace itself: the master stays where it is, so do its workers.
        File.WriteAllText(Path.Combine(dir.Path, "desktop-update-status.json"), """{ "state": "unsupported", "selfUpdate": false, "reason": "Windows build" }""");
        service.GetPolicyForWorkers().TargetVersion.Should().Be(Snacks.AppVersion.Current);
    }

    [Fact]
    public async Task A_container_master_sends_its_own_version_as_the_workers_target()
    {
        using var dir = new TempConfigDir();
        var http = new ScriptedHttp { Respond = _ => ScriptedHttp.Json(HttpStatusCode.OK, LatestJson($"v{Versions.NewerSameMajor}")) };
        using var service = Service(dir, http, new ManualClock(Start), new FakeClusterContext { Role = UpdateRole.Master }, InstallKind.Docker);
        service.SaveSettings(new UpdateSettings { CheckEnabled = true, AutoUpdate = true });
        await service.CheckIfDueAsync(CancellationToken.None);

        service.GetPolicyForWorkers().TargetVersion.Should().Be(Snacks.AppVersion.Current, "the container moves only when its owner pulls the new image");
    }
}
