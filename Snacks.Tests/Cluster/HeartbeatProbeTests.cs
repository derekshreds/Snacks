using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Snacks.Hubs;
using Snacks.Models;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The heartbeat does not probe nodes one after another. Each node has its own probe and timeout, and a
///     round does not wait for them, so a frozen or black-holed node never adds its 10 s timeout to every healthy node's
///     heartbeat age (with three such nodes, healthy nodes would go Unreachable and their batch jobs be requeued). A node keeps
///     at most one probe in flight, results are applied one at a time, and this instance's own entry is never probed.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class HeartbeatProbeTests
{
    private const string Healthy = "192.0.2.10";
    private const string FrozenA = "192.0.2.11";
    private const string FrozenB = "192.0.2.12";

    [Fact]
    public async Task A_healthy_node_is_heartbeated_every_round_while_two_nodes_never_answer()
    {
        using var nodes = new ScriptedNodes(Healthy);
        var hub = new WorkerUpdates();
        using var shell = new ClusterServiceShell(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" },
                                                  nodes, hub);
        shell.Discovery.BuildSelfNode();                                  // warm the capability inventory outside the rounds
        var start = DateTime.UtcNow.AddSeconds(-5);
        foreach (var (id, ip) in new[] { ("frozen-a", FrozenA), ("healthy", Healthy), ("frozen-b", FrozenB) })
            shell.Nodes[id] = new ClusterNode { NodeId = id, Hostname = id, IpAddress = ip, Port = 6767, Role = "node", Status = NodeStatus.Online, LastHeartbeat = start };

        // First round: the healthy node's answer is applied while both other probes are still waiting for an answer.
        var first = hub.Next("healthy");
        await Round(shell);
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        // The round starts each probe on the thread pool and waits for none, so under load a silent node's probe may only be sent
        // after the healthy answer was applied (seen once in a full-solution run: Pending(FrozenB) 0 one second in). What
        // the round guarantees is that it started them and that they did not hold the healthy one back: wait until both are in flight.
        var issued = DateTime.UtcNow.AddSeconds(5);
        while ((nodes.Pending(FrozenA) == 0 || nodes.Pending(FrozenB) == 0) && DateTime.UtcNow < issued) await Task.Delay(10);
        nodes.Pending(FrozenA).Should().Be(1, "its probe is still waiting — and did not hold back the healthy node's");
        nodes.Pending(FrozenB).Should().Be(1);
        shell.Nodes["healthy"].LastHeartbeat.Should().BeAfter(start);

        // Second round: the healthy node is probed again; the silent ones are not probed a second time while their probe runs.
        // A probe leaves the in-flight set in its task's finally, AFTER the update the test awaited was sent, so under load a round
        // started at once still finds the healthy probe in flight and skips it ("one probe per node at a time" — seen once under load:
        // the 30 s wait below timed out). The round under test is the one after that probe has ended: wait for it to leave.
        var probes = (ConcurrentDictionary<string, byte>)shell.Get("_heartbeatProbes")!;
        var ended = DateTime.UtcNow.AddSeconds(5);
        while (probes.ContainsKey("healthy") && DateTime.UtcNow < ended) await Task.Delay(10);
        probes.ContainsKey("healthy").Should().BeFalse("the healthy node's first probe has ended");
        var second = hub.Next("healthy");
        await Round(shell);
        await second.WaitAsync(TimeSpan.FromSeconds(30));
        nodes.Requests(Healthy).Should().Be(2);
        nodes.Requests(FrozenA).Should().Be(1, "one probe per node at a time");
        nodes.Requests(FrozenB).Should().Be(1);
        nodes.Pending(FrozenA).Should().Be(1);
        shell.Nodes["healthy"].Status.Should().Be(NodeStatus.Online);

        // This instance's own entry (refreshed in-process by every round) is never probed over the network.
        var self = shell.Nodes["master-1"];
        nodes.Requests(self.IpAddress).Should().Be(0, $"the master must not probe its own entry ({self.IpAddress}:{self.Port})");
    }

    private static Task Round(ClusterServiceShell shell) => (Task)shell.Invoke("RunHeartbeatAsync")!;

    /******************************************************************
     *  Fakes
     ******************************************************************/

    /// <summary> Heartbeat endpoints by host: the healthy one answers at once, every other one never answers. </summary>
    private sealed class ScriptedNodes(string healthy) : HttpMessageHandler, IHttpClientFactory
    {
        private readonly ConcurrentDictionary<string, int> _requests = new();
        private readonly ConcurrentDictionary<string, int> _pending = new();
        private readonly CancellationTokenSource _release = new();

        public int Requests(string host) => _requests.GetValueOrDefault(host);

        public int Pending(string host) => _pending.GetValueOrDefault(host);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            _requests.AddOrUpdate(host, 1, (_, n) => n + 1);
            if (host == healthy)
            {
                const string body = """{ "nodeId": "healthy", "status": "online", "isPaused": false, "activeJobs": [], "completedJobIds": [], "receivingJobIds": [] }""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            _pending.AddOrUpdate(host, 1, (_, n) => n + 1);
            try
            {
                using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _release.Token);
                await Task.Delay(Timeout.Infinite, both.Token);
                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                _pending.AddOrUpdate(host, 0, (_, n) => n - 1);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _release.Cancel();
            base.Dispose(disposing);
        }
    }

    /// <summary> Completes a waiter when a <c>WorkerUpdated</c> message names its node. </summary>
    private sealed class WorkerUpdates : IHubContext<TranscodingHub>
    {
        private readonly Recipients _recipients = new();

        public Task Next(string nodeId) => _recipients.Next(nodeId);

        public IHubClients Clients => _recipients;
        public IGroupManager Groups => throw new NotSupportedException();

        private sealed class Recipients : IHubClients, IClientProxy
        {
            private readonly ConcurrentDictionary<string, TaskCompletionSource> _waiters = new();

            public Task Next(string nodeId)
            {
                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters[nodeId] = waiter;
                return waiter.Task;
            }

            public IClientProxy All => this;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
            public IClientProxy Client(string connectionId) => this;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
            public IClientProxy Group(string groupName) => this;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
            public IClientProxy User(string userId) => this;
            public IClientProxy Users(IReadOnlyList<string> userIds) => this;

            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                if (method == "WorkerUpdated" && args is [ClusterNode node, ..] && _waiters.TryRemove(node.NodeId, out var waiter))
                    waiter.TrySetResult();
                return Task.CompletedTask;
            }
        }
    }
}
