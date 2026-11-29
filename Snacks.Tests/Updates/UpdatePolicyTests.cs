using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Updates;
using Xunit;

namespace Snacks.Tests.Updates;

/// <summary>
///     The master owns the update policy of its cluster: a worker follows it and ignores its own switches while it is
///     joined, never targets a newer major version than its master's, and a standalone instance keeps its own settings.
/// </summary>
public sealed class UpdatePolicyTests
{
    private static UpdateCheckCache Latest(string version) => new() { LatestVersion = version, LatestTag = $"v{version}" };

    [Fact]
    public void A_masters_policy_targets_a_newer_release_of_its_own_major()
    {
        var policy = UpdatePolicyResolver.BuildPolicyForWorkers(
            new UpdateSettings { CheckEnabled = true, AutoUpdate = true }, "3.0.0", "Tower", Latest("3.2.1"), masterUpdatesItself: true);

        policy.TargetVersion.Should().Be("3.2.1");
        policy.LatestVersion.Should().Be("3.2.1");
        policy.MasterVersion.Should().Be("3.0.0");
        policy.MasterHostname.Should().Be("Tower");
        policy.AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void Behind_a_master_that_does_not_update_itself_workers_target_the_version_it_runs()
    {
        // A Docker, Unraid or notice-only master moves only when its owner updates it: its desktop workers wait for that.
        var policy = UpdatePolicyResolver.BuildPolicyForWorkers(
            new UpdateSettings { CheckEnabled = true, AutoUpdate = true }, "3.0.0", "Tower", Latest("3.2.1"), masterUpdatesItself: false);

        policy.TargetVersion.Should().Be("3.0.0");
        policy.LatestVersion.Should().Be("3.2.1", "the dashboard still says which release is out");
        policy.AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void A_masters_policy_never_targets_a_newer_major_than_the_master_runs()
    {
        var policy = UpdatePolicyResolver.BuildPolicyForWorkers(
            new UpdateSettings { CheckEnabled = true, AutoUpdate = true }, "3.4.0", "Tower", Latest("4.0.0"), masterUpdatesItself: true);

        policy.TargetVersion.Should().Be("3.4.0", "workers follow the master across a major version only once it runs it");
        policy.LatestVersion.Should().Be("4.0.0");
    }

    [Fact]
    public void Once_the_master_runs_the_new_major_its_workers_target_it()
    {
        var policy = UpdatePolicyResolver.BuildPolicyForWorkers(
            new UpdateSettings { CheckEnabled = true, AutoUpdate = true }, "4.0.0", "Tower", Latest("4.0.0"), masterUpdatesItself: false);

        var worker = UpdatePolicyResolver.Resolve(UpdateRole.Worker, new UpdateSettings(), policy, null, "3.4.0");
        worker.TargetVersion.Should().Be("4.0.0");
        worker.BehindMaster.Should().BeTrue();
        worker.AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void Without_a_check_the_master_still_sends_its_own_version_as_the_target()
    {
        var policy = UpdatePolicyResolver.BuildPolicyForWorkers(
            new UpdateSettings { CheckEnabled = false, AutoUpdate = true }, "3.1.0", "Tower", Latest("3.5.0"), masterUpdatesItself: true);

        policy.LatestVersion.Should().BeNull("the check is off, so its old answer is not passed on");
        policy.TargetVersion.Should().Be("3.1.0");
    }

    [Theory]
    [InlineData("5.0.0", "3.2.0", "3.2.0")]     // newer major than the master: capped
    [InlineData("3.9.0", "3.2.0", "3.9.0")]     // same major, newer: allowed
    [InlineData("3.1.0", "3.2.0", "3.2.0")]     // older than the master: the master's version
    [InlineData("garbage", "3.2.0", "3.2.0")]
    [InlineData(null, "3.2.0", "3.2.0")]
    [InlineData("3.9.0", "not-a-version", null)]
    public void A_worker_caps_every_target_at_its_masters_major(string? target, string master, string? expected) =>
        UpdatePolicyResolver.CapTarget(target, master).Should().Be(expected);

    [Fact]
    public void A_worker_applies_the_cap_even_when_the_master_sends_a_newer_major()
    {
        var policy = new MasterUpdatePolicy
        {
            MasterVersion = "3.2.0", MasterHostname = "Tower", AutoUpdate = true, CheckEnabled = true,
            LatestVersion = "4.0.0", TargetVersion = "4.0.0",
        };

        var state = UpdatePolicyResolver.Resolve(UpdateRole.Worker, new UpdateSettings(), policy, null, "3.0.0");

        state.TargetVersion.Should().Be("3.2.0", "a worker never updates itself out of its master's cluster");
    }

    [Fact]
    public void A_joined_worker_ignores_its_own_switches_and_follows_the_master()
    {
        var mine = new UpdateSettings { CheckEnabled = true, AutoUpdate = true };
        var off  = new MasterUpdatePolicy { MasterVersion = "3.2.0", MasterHostname = "Tower", CheckEnabled = false, AutoUpdate = false, TargetVersion = "3.2.0" };

        var state = UpdatePolicyResolver.Resolve(UpdateRole.Worker, mine, off, Latest("3.9.0"), "3.0.0");

        state.ManagedBy.Should().Be("Tower");
        state.CheckEnabled.Should().BeFalse();
        state.AutoUpdate.Should().BeFalse("the master's switch wins over the worker's own");
        state.QueriesGitHub.Should().BeFalse();
        state.LatestVersion.Should().BeNull("a worker never uses its own check's answer");
        state.TargetVersion.Should().Be("3.2.0", "it still reports being behind its master");

        var mineOff = new UpdateSettings { CheckEnabled = false, AutoUpdate = false };
        var on      = new MasterUpdatePolicy { MasterVersion = "3.2.0", MasterHostname = "Tower", CheckEnabled = true, AutoUpdate = true, TargetVersion = "3.2.0" };
        UpdatePolicyResolver.Resolve(UpdateRole.Worker, mineOff, on, null, "3.0.0").AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public void A_worker_without_a_policy_yet_only_waits()
    {
        var state = UpdatePolicyResolver.Resolve(
            UpdateRole.Worker, new UpdateSettings { CheckEnabled = true, AutoUpdate = true }, null, Latest("3.9.0"), "3.0.0");

        state.ManagedBy.Should().Be("");
        state.AutoUpdate.Should().BeFalse();
        state.QueriesGitHub.Should().BeFalse();
        state.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public void A_standalone_instance_uses_its_own_settings_and_check()
    {
        var policyThatMustNotApply = new MasterUpdatePolicy { MasterVersion = "3.0.0", AutoUpdate = true, TargetVersion = "3.0.0" };

        var state = UpdatePolicyResolver.Resolve(
            UpdateRole.Standalone, new UpdateSettings { CheckEnabled = true, AutoUpdate = false }, policyThatMustNotApply, Latest("4.1.0"), "3.0.0");

        state.ManagedBy.Should().BeNull();
        state.QueriesGitHub.Should().BeTrue();
        state.AutoUpdate.Should().BeFalse();
        state.TargetVersion.Should().Be("4.1.0", "a standalone install has no master to cap it");
    }

    [Fact]
    public void Automatic_updates_need_the_release_check()
    {
        var state = UpdatePolicyResolver.Resolve(
            UpdateRole.Master, new UpdateSettings { CheckEnabled = false, AutoUpdate = true }, null, Latest("3.9.0"), "3.0.0");

        state.AutoUpdate.Should().BeFalse();
        state.QueriesGitHub.Should().BeFalse();
        state.UpdateAvailable.Should().BeFalse();
    }

    [Theory]
    [InlineData("2.20.1", "2.9.0", true)]
    [InlineData("v3.0.0", "2.99.99", true)]
    [InlineData("3.0.0", "3.0.0", false)]
    [InlineData("3.0.0-beta.2", "3.0.0", false)]
    [InlineData("3.0.0", "3.0.0-beta.2", true)]
    [InlineData("3.0", "2.9.9", true)]
    [InlineData("junk", "1.0.0", false)]
    public void Versions_compare_numerically(string candidate, string current, bool newer) =>
        ReleaseVersion.IsNewer(candidate, current).Should().Be(newer);

    [Theory]
    [InlineData(null, null, null, "manual")]
    [InlineData("desktop", "Unraid", "true", "desktop")]
    [InlineData("docker", "Unraid", "true", "unraid")]
    [InlineData(null, null, "true", "docker")]
    [InlineData("unraid", null, "true", "unraid")]
    [InlineData("DOCKER", null, null, "docker")]
    [InlineData("something-else", null, null, "manual")]
    public void The_install_kind_comes_from_the_environment(string? named, string? hostOs, string? container, string expected)
    {
        var env = new Dictionary<string, string?>
        {
            ["SNACKS_INSTALL_KIND"]         = named,
            ["HOST_OS"]                     = hostOs,
            ["DOTNET_RUNNING_IN_CONTAINER"] = container,
        };
        InstallKind.Detect(name => env.TryGetValue(name, out var v) ? v : null).Should().Be(expected);
    }
}
