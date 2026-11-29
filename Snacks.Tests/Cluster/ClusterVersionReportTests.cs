using FluentAssertions;
using Snacks.Models;
using Snacks.Services.Updates;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The master's update overview on the cluster dashboard: the "version differs" badge, the nodes behind the master or the
///     latest release with how to update each kind of install, and the nodes turned away for their major version.
/// </summary>
public sealed class ClusterVersionReportTests
{
    private static ClusterNode Node(string id, string version, string kind = "", string role = "node") =>
        new() { NodeId = id, Hostname = id, Version = version, InstallKind = kind, Role = role };

    [Fact]
    public void Nodes_on_another_version_than_the_master_differ_and_older_ones_are_behind()
    {
        var report = ClusterVersionReport.Build("3.2.0", null, "3.2.0",
            [Node("same", "3.2.0"), Node("older", "3.1.0", InstallKind.Docker), Node("newer", "3.3.0", InstallKind.Docker)],
            [], workersAutoUpdate: false);

        report.Nodes.Select(n => n.NodeId).Should().BeEquivalentTo(["older", "newer"]);
        var older = report.Nodes.Single(n => n.NodeId == "older");
        older.DiffersFromMaster.Should().BeTrue();
        older.BehindMaster.Should().BeTrue();
        var newer = report.Nodes.Single(n => n.NodeId == "newer");
        newer.DiffersFromMaster.Should().BeTrue();
        newer.BehindMaster.Should().BeFalse();
    }

    [Fact]
    public void Nodes_behind_the_latest_release_are_listed_even_on_the_masters_version()
    {
        var report = ClusterVersionReport.Build("3.2.0", "3.3.0", "3.3.0", [Node("w1", "3.2.0", InstallKind.Unraid)], [], workersAutoUpdate: false);

        report.MasterBehindLatest.Should().BeTrue();
        var line = report.Nodes.Should().ContainSingle().Subject;
        line.DiffersFromMaster.Should().BeFalse();
        line.BehindLatest.Should().BeTrue();
        line.HowToUpdate.Should().Contain("Docker tab");
    }

    [Fact]
    public void Each_kind_of_install_gets_its_own_way_to_update()
    {
        var report = ClusterVersionReport.Build("3.2.0", "3.2.0", "3.2.0",
            [Node("docker", "3.0.0", InstallKind.Docker), Node("unraid", "3.0.0", InstallKind.Unraid),
             Node("desktop", "3.0.0", InstallKind.Desktop), Node("manual", "3.0.0", InstallKind.Manual), Node("legacy", "3.0.0")],
            [], workersAutoUpdate: true);

        var byId = report.Nodes.ToDictionary(n => n.NodeId);
        byId["docker"].UpdateCommand.Should().Be("docker compose pull && docker compose up -d");
        byId["docker"].UpdatesItself.Should().BeFalse("Docker installs are never updated from inside");
        byId["unraid"].UpdateCommand.Should().BeNull();
        byId["unraid"].HowToUpdate.Should().Contain("update ready");
        byId["desktop"].UpdatesItself.Should().BeTrue();
        byId["desktop"].HowToUpdate.Should().Contain("Updates itself to v3.2.0");
        byId["manual"].HowToUpdate.Should().Contain("release page");
        byId["legacy"].HowToUpdate.Should().Be("Update it the way it was installed.");
    }

    [Fact]
    public void A_desktop_worker_waits_for_the_master_when_automatic_updates_are_off()
    {
        var report = ClusterVersionReport.Build("3.2.0", null, "3.2.0", [Node("desk", "3.0.0", InstallKind.Desktop)], [], workersAutoUpdate: false);

        var line = report.Nodes.Should().ContainSingle().Subject;
        line.UpdatesItself.Should().BeFalse();
        line.HowToUpdate.Should().StartWith("Automatic updates are off");
    }

    [Fact]
    public void A_desktop_worker_on_the_masters_version_follows_the_master_and_does_not_move_ahead_of_it()
    {
        // A Docker master behind the latest release: its target is its own version, so the worker stays with it.
        var report = ClusterVersionReport.Build("3.2.0", "3.3.0", "3.2.0", [Node("desk", "3.2.0", InstallKind.Desktop)], [], workersAutoUpdate: true);

        var line = report.Nodes.Should().ContainSingle().Subject;
        line.BehindLatest.Should().BeTrue();
        line.UpdatesItself.Should().BeFalse();
        line.HowToUpdate.Should().StartWith("Follows the master");
    }

    [Fact]
    public void Turned_away_nodes_come_first_with_their_reason()
    {
        var rejected = new RejectedClusterNode
        {
            NodeId = "old", Hostname = "old-box", Role = "node", Version = "2.4.1", InstallKind = InstallKind.Docker,
            Reason = "Worker v2.4.1 can't join a v3.x master — update it to 3.x",
        };

        var report = ClusterVersionReport.Build("3.2.0", null, "3.2.0", [Node("older", "3.1.0")], [rejected], workersAutoUpdate: false);

        report.Nodes.First().Rejected.Should().BeTrue();
        report.Nodes.First().Reason.Should().Be("Worker v2.4.1 can't join a v3.x master — update it to 3.x");
        report.Nodes.First().UpdateCommand.Should().Be("docker compose pull && docker compose up -d");
    }

    [Fact]
    public void The_master_and_entries_without_a_version_are_left_out()
    {
        var report = ClusterVersionReport.Build("3.2.0", "3.9.0", "3.9.0",
            [Node("self", "3.2.0", role: "master"), Node("recovered", ""), Node("other-master", "2.0.0", role: "master")],
            [], workersAutoUpdate: false, masterNodeId: "self");

        report.Nodes.Should().BeEmpty();
    }

    [Fact]
    public void A_Windows_worker_with_its_update_downloaded_says_it_needs_a_click_there()
    {
        var node = Node("win-box", "3.1.0", InstallKind.Desktop);
        node.UpdateState   = WorkerUpdateStates.NeedsClick;
        node.UpdateVersion = "3.2.0";

        var line = ClusterVersionReport.Build("3.2.0", "3.2.0", "3.2.0", [node], [], workersAutoUpdate: true).Nodes.Should().ContainSingle().Subject;

        line.UpdateState.Should().Be(WorkerUpdateStates.NeedsClick);
        line.HowToUpdate.Should().Be("v3.2.0 is downloaded and needs a click on win-box: open Snacks there and click Restart (Windows asks for an administrator's OK).");
        line.UpdateCommand.Should().BeNull();
    }
}
