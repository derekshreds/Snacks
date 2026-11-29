using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Snacks.Controllers;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Updates;
using Snacks.Tests.Updates;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The major-version rule of UDP discovery also holds for handshakes, so a manually added node of another major version
///     cannot join: it is turned away with a reason the dashboard lists, an entry it already had is removed, and the reply
///     (HTTP 426) carries the master's update policy so a worker left behind by a master's major update can follow it. The
///     master's policy also reaches joined workers on every <c>cluster-state</c> poll.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ClusterHandshakeVersionTests
{
    private const string Secret = "synthetic-secret";

    private static ClusterConfig Master() => new() { Enabled = true, Role = "master", NodeId = "master-1", NodeName = "Tower", SharedSecret = Secret, AutoDiscovery = false };

    private static ClusterConfig Worker(string? masterUrl = null) =>
        new() { Enabled = true, Role = "node", NodeId = "worker-1", NodeName = "worker-1", SharedSecret = Secret, AutoDiscovery = false, MasterUrl = masterUrl };

    private static ClusterNode Peer(string id, string version, string role = "node", string ip = "192.0.2.20") =>
        new() { NodeId = id, Hostname = id, IpAddress = ip, Port = 6767, Role = role, Version = version, InstallKind = InstallKind.Docker };

    [Fact]
    public void A_manually_added_worker_of_an_older_major_version_is_turned_away_with_a_reason()
    {
        using var shell = new ClusterServiceShell(Master());

        var (accepted, reason, mismatch) = shell.Discovery.RegisterFromHandshake(Peer("old-box", Versions.PreviousMajor));

        accepted.Should().BeFalse();
        mismatch.Should().BeTrue();
        reason.Should().Be($"Worker v{Versions.PreviousMajor} can't join a v{Versions.Major}.x master — update it to {Versions.Major}.x");
        shell.Nodes.Should().NotContainKey("old-box");
        var listed = shell.Discovery.GetRejectedNodes().Should().ContainSingle().Subject;
        listed.Hostname.Should().Be("old-box");
        listed.Version.Should().Be(Versions.PreviousMajor);
        listed.InstallKind.Should().Be(InstallKind.Docker);
        listed.Reason.Should().Be(reason);
    }

    [Fact]
    public void A_worker_of_a_newer_major_is_told_to_wait_for_the_master()
    {
        using var shell = new ClusterServiceShell(Master());

        var (_, reason, _) = shell.Discovery.RegisterFromHandshake(Peer("new-box", Versions.NextMajor));

        reason.Should().Be($"Worker v{Versions.NextMajor} can't join a v{Versions.Major}.x master — update the master to {Versions.Major + 1}.x first");
    }

    [Fact]
    public void A_worker_of_the_same_major_joins_and_leaves_the_turned_away_list()
    {
        using var shell = new ClusterServiceShell(Master());
        shell.Discovery.RegisterFromHandshake(Peer("box", Versions.PreviousMajor));

        var (accepted, _, mismatch) = shell.Discovery.RegisterFromHandshake(Peer("box", Snacks.AppVersion.Current));

        accepted.Should().BeTrue();
        mismatch.Should().BeFalse();
        shell.Nodes.Should().ContainKey("box");
        shell.Discovery.GetRejectedNodes().Should().BeEmpty();
    }

    [Fact]
    public void A_registered_node_that_returns_with_another_major_version_is_removed()
    {
        using var shell = new ClusterServiceShell(Master());
        shell.Discovery.RegisterFromHandshake(Peer("box", Snacks.AppVersion.Current)).Accepted.Should().BeTrue();

        var (accepted, _, _) = shell.Discovery.RegisterFromHandshake(Peer("box", Versions.NextMajor));

        accepted.Should().BeFalse();
        shell.Nodes.Should().NotContainKey("box", "a node on another major version must not keep receiving work");
    }

    [Fact]
    public void An_announcement_of_another_major_version_is_only_listed_never_acted_on()
    {
        using var shell = new ClusterServiceShell(Master());
        shell.Discovery.RegisterFromHandshake(Peer("box", Snacks.AppVersion.Current)).Accepted.Should().BeTrue();

        // An announcement's token signs only its node id and time bucket: a replayed one with a forged version must not
        // evict a registered node (that would let anyone on the LAN who captured one broadcast requeue its work), nor
        // show it as turned away — its own heartbeat answers decide.
        shell.Discovery.NoteIncompatibleAnnouncement("box", "node", Versions.NextMajor, "192.0.2.20", 6767, CancellationToken.None);

        shell.Nodes.Should().ContainKey("box");
        shell.Discovery.GetRejectedNodes().Should().BeEmpty();

        // A node that never joined (an old worker that never handshakes with an incompatible master) is listed for display.
        shell.Discovery.NoteIncompatibleAnnouncement("old-box", "node", Versions.PreviousMajor, "192.0.2.21", 6767, CancellationToken.None);
        shell.Discovery.GetRejectedNodes().Should().ContainSingle().Which.Version.Should().Be(Versions.PreviousMajor);
    }

    [Fact]
    public async Task A_heartbeat_answering_another_major_version_turns_the_node_away_and_removes_it()
    {
        using var shell = new ClusterServiceShell(Master());
        shell.Discovery.RegisterFromHandshake(Peer("box", Snacks.AppVersion.Current)).Accepted.Should().BeTrue();
        var node = shell.Nodes["box"];

        // The node's own answer at its registered address, on the secret-authenticated channel.
        var body = $$"""{ "nodeId": "box", "version": "{{Versions.NextMajor}}", "status": "online", "isPaused": false, "activeJobs": [], "completedJobIds": [], "receivingJobIds": [] }""";
        await (Task)shell.Invoke("ApplyHeartbeatAsync", node, body, true, new HttpClient(), "http://192.0.2.20:6767")!;

        shell.Nodes.Should().NotContainKey("box");
        shell.Discovery.GetRejectedNodes().Should().ContainSingle().Which.Reason.Should().Contain("update the master to");
    }

    [Fact]
    public async Task A_forged_newer_master_announcement_sends_the_secret_nowhere()
    {
        var http = new ScriptedHttp { Respond = _ => NewerMasterRejects() };
        using var shell = new ClusterServiceShell(Worker(), http);

        // No configured master URL and no master handshake yet: an unsigned UDP address is not trusted with a probe.
        shell.Discovery.NoteIncompatibleAnnouncement("tower", "master", Versions.NextMajor, "192.0.2.66", 6767, CancellationToken.None);

        // A probe is recorded synchronously before it is sent: none was even scheduled.
        var probes = (System.Collections.IDictionary)typeof(ClusterDiscoveryService)
            .GetField("_newerMasterProbes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(shell.Discovery)!;
        probes.Count.Should().Be(0, "the probe carries the shared-secret header");
        await Task.Delay(300);
        http.Requests.Should().BeEmpty();
        shell.Service.MasterUpdatePolicies.Policy.Should().BeNull();
    }

    [Fact]
    public async Task A_newer_master_announcing_from_a_trusted_address_is_asked_for_its_policy()
    {
        var http = new ScriptedHttp { Respond = _ => NewerMasterRejects() };
        using var shell = new ClusterServiceShell(Worker("http://192.0.2.50:6767"), http);

        shell.Discovery.NoteIncompatibleAnnouncement("tower", "master", Versions.NextMajor, "192.0.2.50", 6767, CancellationToken.None);

        var until = DateTime.UtcNow.AddSeconds(10);
        while (shell.Service.MasterUpdatePolicies.Policy == null && DateTime.UtcNow < until) await Task.Delay(20);
        http.Requests.Should().ContainSingle().Which.RequestUri!.ToString().Should().Be("http://192.0.2.50:6767/api/cluster/handshake");
        shell.Discovery.IsTrustedMasterAddress("http://192.0.2.99:6767").Should().BeFalse();
    }

    [Fact]
    public void Dashboards_hear_of_a_turned_away_node_once_per_change_not_on_every_retry()
    {
        var hub = new CountingHub();
        using var shell = new ClusterServiceShell(Master(), hub: hub);

        shell.Discovery.RegisterFromHandshake(Peer("old-box", Versions.PreviousMajor));
        shell.Discovery.RegisterFromHandshake(Peer("old-box", Versions.PreviousMajor));
        shell.Discovery.RegisterFromHandshake(Peer("old-box", Versions.PreviousMajor));
        hub.Count(ClusterDiscoveryService.VersionsChangedEvent).Should().Be(1, "retries of the same rejection change nothing");

        shell.Discovery.RegisterFromHandshake(Peer("old-box", Versions.NextMajor));
        hub.Count(ClusterDiscoveryService.VersionsChangedEvent).Should().Be(2, "its version changed");

        shell.Discovery.RegisterFromHandshake(Peer("old-box", Snacks.AppVersion.Current)).Accepted.Should().BeTrue();
        hub.Count(ClusterDiscoveryService.VersionsChangedEvent).Should().Be(3, "it joined, so it leaves the list");
    }

    [Fact]
    public void Nodes_recovered_from_the_database_without_a_version_still_register()
    {
        using var shell = new ClusterServiceShell(Master());

        var (accepted, _) = shell.Discovery.RegisterOrUpdateNode(
            new ClusterNode { NodeId = "recovered", Hostname = "recovered", Role = "node", Status = NodeStatus.Unreachable }, fromHandshake: false);

        accepted.Should().BeTrue();
        shell.Nodes.Should().ContainKey("recovered");
    }

    [Fact]
    public void The_handshake_endpoint_answers_426_with_the_masters_update_policy()
    {
        using var shell = new ClusterServiceShell(Master());
        using var dir = new TempConfigDir();
        File.WriteAllText(Path.Combine(dir.Path, "updates.json"), """{ "checkEnabled": true, "autoUpdate": true }""");
        File.WriteAllText(Path.Combine(dir.Path, "update-check.json"),
            $$"""{ "latestVersion": "{{Versions.NewerSameMajor}}", "latestTag": "v{{Versions.NewerSameMajor}}", "lastAttemptUtc": "{{DateTime.UtcNow:O}}" }""");
        using var updates = new UpdateCheckService(new ScriptedHttp(), new FakeClusterContext { Role = UpdateRole.Master, NodeName = "Tower" },
                                                   () => dir.Path, TimeProvider.System, Snacks.AppVersion.Current, InstallKind.Desktop, _ => null);
        var controller = new ClusterController(shell.Service, null!, new Snacks.Tests.Fixtures.NullHubContext(), null!, new FileService(), null!, updates)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var result = controller.Handshake(Peer("old-box", Versions.PreviousMajor)).Should().BeOfType<ObjectResult>().Subject;

        result.StatusCode.Should().Be(426);
        var body = System.Text.Json.JsonSerializer.SerializeToElement(result.Value);
        body.GetProperty("code").GetString().Should().Be("version-incompatible");
        body.GetProperty("role").GetString().Should().Be("master");
        body.GetProperty("error").GetString().Should().Contain("can't join");
        var policy = body.GetProperty("updatePolicy");
        policy.GetProperty("AutoUpdate").GetBoolean().Should().BeTrue();
        policy.GetProperty("TargetVersion").GetString().Should().Be(Versions.NewerSameMajor);
        policy.GetProperty("MasterHostname").GetString().Should().Be("Tower");
    }

    [Fact]
    public void Cluster_state_carries_the_masters_update_policy_and_only_from_a_master()
    {
        using var dir = new TempConfigDir();
        using var updates = new UpdateCheckService(new ScriptedHttp(), new FakeClusterContext { Role = UpdateRole.Master, NodeName = "Tower" },
                                                   () => dir.Path, TimeProvider.System, Snacks.AppVersion.Current, InstallKind.Docker, _ => null);

        using (var master = new ClusterServiceShell(Master()))
        {
            var controller = new ClusterController(master.Service, null!, new Snacks.Tests.Fixtures.NullHubContext(), null!, new FileService(), null!, updates);
            var ok = controller.GetClusterState().Should().BeOfType<OkObjectResult>().Subject;
            var body = System.Text.Json.JsonSerializer.SerializeToElement(ok.Value);
            body.TryGetProperty("updatePolicy", out var policy).Should().BeTrue();
            policy.GetProperty("MasterVersion").GetString().Should().Be(Snacks.AppVersion.Current);
        }

        using (var worker = new ClusterServiceShell(Worker()))
        {
            var controller = new ClusterController(worker.Service, null!, new Snacks.Tests.Fixtures.NullHubContext(), null!, new FileService(), null!, updates);
            var ok = controller.GetClusterState().Should().BeOfType<OkObjectResult>().Subject;
            System.Text.Json.JsonSerializer.SerializeToElement(ok.Value).TryGetProperty("updatePolicy", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task A_joined_worker_receives_the_policy_on_its_cluster_state_poll()
    {
        var policyJson = $$"""
            { "checkEnabled": true, "autoUpdate": true, "masterVersion": "{{Snacks.AppVersion.Current}}", "masterHostname": "Tower",
              "latestVersion": "{{Versions.NewerSameMajor}}", "targetVersion": "{{Versions.NewerSameMajor}}" }
            """;
        var http = new ScriptedHttp
        {
            Respond = req => req.RequestUri!.AbsolutePath == "/api/cluster/cluster-state"
                ? ScriptedHttp.Json(HttpStatusCode.OK, $$"""{ "nodes": [], "nodeSettings": { "nodes": {} }, "updatePolicy": {{policyJson}} }""")
                : new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        using var shell = new ClusterServiceShell(Worker("http://192.0.2.50:6767"), http);

        await (Task)shell.Invoke("RefreshMasterClusterStateAsync")!;

        var stored = shell.Service.MasterUpdatePolicies.Policy;
        stored.Should().NotBeNull();
        stored!.MasterHostname.Should().Be("Tower");
        stored.AutoUpdate.Should().BeTrue();
        stored.TargetVersion.Should().Be(Versions.NewerSameMajor);
        http.Requests.Should().ContainSingle().Which.Headers.Contains("X-Snacks-Secret").Should().BeTrue("the policy only travels on the secret-authenticated channel");
    }

    [Fact]
    public async Task A_worker_turned_away_by_a_newer_master_keeps_its_policy_and_reason()
    {
        var http = new ScriptedHttp { Respond = _ => NewerMasterRejects() };
        using var shell = new ClusterServiceShell(Worker("http://192.0.2.50:6767"), http);

        var ok = await shell.Discovery.PerformHandshakeAsync("http://192.0.2.50:6767", CancellationToken.None);

        ok.Should().BeFalse();
        shell.Service.MasterUpdatePolicies.Policy!.TargetVersion.Should().Be(Versions.NextMajor);
        shell.Service.MasterUpdatePolicies.VersionRejection.Should().Contain("update it to");
        var state = UpdatePolicyResolver.Resolve(UpdateRole.Worker, new UpdateSettings(), shell.Service.MasterUpdatePolicies.Policy, null, Snacks.AppVersion.Current);
        state.TargetVersion.Should().Be(Versions.NextMajor, "the master already runs the new major, so its workers follow it");
        state.AutoUpdate.Should().BeTrue();
    }

    [Fact]
    public async Task A_worker_contacted_by_a_newer_major_master_asks_it_for_its_policy()
    {
        var http = new ScriptedHttp { Respond = _ => NewerMasterRejects() };
        using var shell = new ClusterServiceShell(Worker(), http);

        var (accepted, _, _) = shell.Discovery.RegisterFromHandshake(Peer("tower", Versions.NextMajor, role: "master", ip: "192.0.2.60"));
        accepted.Should().BeFalse();

        var until = DateTime.UtcNow.AddSeconds(10);
        while (shell.Service.MasterUpdatePolicies.Policy == null && DateTime.UtcNow < until) await Task.Delay(20);

        http.Requests.Should().ContainSingle().Which.RequestUri!.ToString().Should().Be("http://192.0.2.60:6767/api/cluster/handshake");
        shell.Service.MasterUpdatePolicies.Policy!.MasterHostname.Should().Be("Tower");

        // Asked again at once, it does not probe again (at most every few minutes).
        shell.Discovery.RegisterFromHandshake(Peer("tower", Versions.NextMajor, role: "master", ip: "192.0.2.60"));
        await Task.Delay(200);
        http.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task A_worker_winding_down_for_an_update_refuses_new_jobs_like_a_paused_one()
    {
        using var shell = new ClusterServiceShell(Worker("http://192.0.2.50:6767"));
        shell.Service.UpdateHold.Begin(Versions.NewerSameMajor, DateTime.UtcNow);

        var (started, reason) = await shell.Service.StartAutonomousEncodingAsync("job-1", new JobMetadata(), "/work/job-1.mkv");

        started.Should().BeFalse();
        reason.Should().Be("Node is updating");
        shell.Discovery.BuildSelfNode().IsUpdating.Should().BeTrue("a re-handshake must not make it look free between heartbeats");
        shell.Service.IsNodePaused.Should().BeFalse("the wind-down is not the user's Pause");
    }

    [Fact]
    public async Task A_node_whose_heartbeat_says_it_is_winding_down_gets_no_new_work_and_the_master_shows_it()
    {
        using var shell = new ClusterServiceShell(Master());
        shell.Discovery.RegisterFromHandshake(Peer("box", Snacks.AppVersion.Current)).Accepted.Should().BeTrue();
        var node = shell.Nodes["box"];
        static string Body(string update) => $$"""{ "nodeId": "box", "version": "{{Snacks.AppVersion.Current}}", "status": "busy", "isPaused": false, {{update}} "activeJobs": [], "completedJobIds": [], "receivingJobIds": [] }""";

        await (Task)shell.Invoke("ApplyHeartbeatAsync", node, Body($$""" "update": { "state": "winding-down", "version": "{{Versions.NewerSameMajor}}", "encodes": 2 }, """), true, new HttpClient(), "http://192.0.2.20:6767")!;

        node.IsUpdating.Should().BeTrue();
        node.IsPaused.Should().BeFalse();
        ClusterService.AcceptsNewWork(node).Should().BeFalse("the master sends its work elsewhere");
        var line = ClusterVersionReport.Build(Snacks.AppVersion.Current, Versions.NewerSameMajor, Versions.NewerSameMajor, [node], [], workersAutoUpdate: true)
            .Nodes.Should().ContainSingle().Subject;
        line.UpdateState.Should().Be(WorkerUpdateStates.WindingDown);
        line.HowToUpdate.Should().Be($"Updating to v{Versions.NewerSameMajor}: finishing 2 encodes, then restarting. It takes no new work meanwhile.");

        // Back from its restart (or the update cancelled): the next heartbeat carries no update state.
        await (Task)shell.Invoke("ApplyHeartbeatAsync", node, Body(""), true, new HttpClient(), "http://192.0.2.20:6767")!;
        node.IsUpdating.Should().BeFalse();
        ClusterService.AcceptsNewWork(node).Should().BeTrue();
    }

    private static HttpResponseMessage NewerMasterRejects() => ScriptedHttp.Json((HttpStatusCode)426, $$"""
        {
          "error": "Worker v{{Snacks.AppVersion.Current}} can't join a v{{Versions.Major + 1}}.x master — update it to {{Versions.Major + 1}}.x",
          "code": "version-incompatible",
          "role": "master",
          "hostname": "Tower",
          "nodeId": "master-9",
          "version": "{{Versions.NextMajor}}",
          "installKind": "docker",
          "updatePolicy": { "checkEnabled": true, "autoUpdate": true, "masterVersion": "{{Versions.NextMajor}}", "masterHostname": "Tower",
                            "latestVersion": "{{Versions.NextMajor}}", "targetVersion": "{{Versions.NextMajor}}" }
        }
        """);

    /// <summary> Counts hub broadcasts by method name. </summary>
    private sealed class CountingHub : Microsoft.AspNetCore.SignalR.IHubContext<Snacks.Hubs.TranscodingHub>
    {
        private readonly Proxy _proxy = new();

        public int Count(string method) => _proxy.Sent.Count(m => m == method);

        public Microsoft.AspNetCore.SignalR.IHubClients Clients => _proxy;
        public Microsoft.AspNetCore.SignalR.IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class Proxy : Microsoft.AspNetCore.SignalR.IHubClients, Microsoft.AspNetCore.SignalR.IClientProxy
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Sent { get; } = new();

        public Microsoft.AspNetCore.SignalR.IClientProxy All => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy Client(string connectionId) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy Group(string groupName) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy User(string userId) => this;
        public Microsoft.AspNetCore.SignalR.IClientProxy Users(IReadOnlyList<string> userIds) => this;

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Enqueue(method);
            return Task.CompletedTask;
        }
    }
}
