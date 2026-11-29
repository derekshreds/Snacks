using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services.Slots;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.Realtime.PlacementCluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     Master side: node self-tests are recorded per (node, signature) in the master's encoder registry — never merged with
///     its own results or another node's — from the advertisements its node registry holds, compatible nodes only; and the
///     batch-priority hook lowers batch encodes on a node while playback chunks run there. Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ClusterPlaybackDirectoryTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-directory-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private static PlaybackEncoderRegistry Registry(string folder)
        => new(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => folder, _ => Task.FromResult(NodePlaybackFakes.Software));

    private static ClusterNode Node(string id, NodePlaybackCapabilities? playback) => new()
    {
        NodeId = id, Hostname = id + "-host", LastHeartbeat = DateTime.UtcNow,
        Capabilities = new WorkerCapabilities { Devices = [new HardwareDevice { DeviceId = "cpu", IsHardware = true }], Playback = playback },
    };

    private static NodePlaybackCapabilities Advert(string signatureId, bool reliable, string? compatibility = null) => new()
    {
        ProtocolVersion = ClusterPlaybackProtocol.Version, CompatibilityId = compatibility ?? ClusterPlaybackProtocol.CompatibilityId,
        AcceptsChunks   = true, State = NodePlaybackStates.Ready,
        Encoders        = [new NodePlaybackEncoder { SignatureId = signatureId, Encoder = "libx264", Codec = "h264", DeviceId = "cpu", Usable = true,
                                                     ForcedIdrReliable = reliable, InitStable = true, TestedAt = new DateTime(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc) }],
        Devices         = [new NodePlaybackDevice { DeviceId = "cpu", MaxConcurrency = 1 }],
    };

    [Fact]
    public void Node_results_are_kept_per_node_and_signature_apart_from_the_hosts_own()
    {
        using var work = new TempWorkDir();
        var registry = Registry(work.Path);
        registry.UseEnvironment(NodePlaybackFakes.Software);
        var signature = NodePlaybackFakes.Software.SignatureOf("libx264").Id;          // the same bundled build on master and nodes
        var at = DateTime.UtcNow;
        registry.Record(new EncoderSelfTest(signature, "libx264", true, true, true, "avc1", null, at, 5));
        registry.RecordNode("node-a", new EncoderSelfTest(signature, "libx264", true, false, true, "avc1", null, at, 5)).Should().BeTrue();
        registry.RecordNode("node-a", new EncoderSelfTest(signature, "libx264", true, false, true, "avc1", null, at, 5)).Should().BeFalse("unchanged");
        registry.RecordNode("node-b", new EncoderSelfTest(signature, "libx264", false, false, false, null, "boom", at, 5, Transient: true)).Should().BeTrue();

        registry.Result("libx264")!.ForcedIdrReliable.Should().BeTrue("the master's own result is untouched by a node's");
        registry.NodeTraits("node-a", signature).Should().Be(new EncoderTraits(false, true));
        registry.NodeTraits("node-b", signature).Should().Be(new EncoderTraits(false, false));
        registry.NodeResult("node-c", signature).Should().BeNull();
        registry.NodesWithResults.Should().BeEquivalentTo("node-a", "node-b");
        registry.ForgetNode("node-a").Should().Be(1);
        registry.NodeResult("node-a", signature).Should().BeNull();
        registry.NodeResult("node-b", signature).Should().NotBeNull();
        File.ReadAllText(Path.Combine(work.Path, "playback", "encoders.json")).Should().NotContain("node-b", "node results live in memory only");
    }

    [Fact]
    public void The_directory_records_compatible_nodes_skips_itself_and_forgets_nodes_that_leave()
    {
        using var work = new TempWorkDir();
        var registry = Registry(work.Path);
        var host = new FakeClusterPlaybackHost(work.Path);
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" });
        host.NodeList.Add(Node("node-a", Advert("sig-a", reliable: true)));
        host.NodeList.Add(Node("node-old", null));
        host.NodeList.Add(Node("node-other-build", Advert("sig-x", reliable: true, compatibility: "AAAAAAAAAAAAAAAAAAAAAA")));
        host.NodeList.Add(Node("master-1", Advert("sig-self", reliable: true)));
        using var ctx = new MediaServerTestContext();
        var directory = new ClusterPlaybackNodeDirectory(ctx.Feature, host, registry, new ClusterPlaybackDirectoryOptions());

        directory.Refresh();
        directory.Nodes.Select(n => (n.NodeId, n.Compatible)).Should().Equal(("node-a", true), ("node-other-build", false));
        registry.NodeTraits("node-a", "sig-a").Should().Be(new EncoderTraits(true, true));
        registry.NodeResult("node-other-build", "sig-x").Should().BeNull("an incompatible node is never placed on, so nothing is recorded");
        registry.NodeResult("master-1", "sig-self").Should().BeNull("this master's own devices are local candidates");

        host.NodeList[0] = Node("node-a", Advert("sig-a", reliable: false));
        directory.Refresh();
        registry.NodeTraits("node-a", "sig-a").Should().Be(new EncoderTraits(false, true), "a new advertisement replaces the old result");

        host.NodeList.RemoveAt(0);
        directory.Refresh();
        directory.Nodes.Should().NotContain(n => n.NodeId == "node-a");
        registry.NodeResult("node-a", "sig-a").Should().BeNull("a node that left is forgotten");
    }

    /******************************************************************
     *  One advertisement, two transports
     ******************************************************************/

    /// <summary> The MVC options the node's heartbeat reply is written with (Program.cs). </summary>
    private static readonly System.Text.Json.JsonSerializerOptions Mvc = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
        Converters = { new Snacks.Json.UtcDateTimeConverter(), new Snacks.Json.NullableUtcDateTimeConverter() },
    };

    /// <summary> The options ClusterDiscoveryService writes the handshake body (and ClusterService reads heartbeats) with. </summary>
    private static readonly System.Text.Json.JsonSerializerOptions Discovery = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true,
    };

    /// <summary> A node's advertisement as its runtime builds it, with test times that carry sub-millisecond ticks. </summary>
    private static NodePlaybackCapabilities BuiltAdvert()
    {
        var env = NodePlaybackFakes.Software;
        var at = new DateTime(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567);
        var test = new EncoderSelfTest(env.SignatureOf("libx264").Id, "libx264", true, true, true, "avc1.64001f", null, at.AddTicks(-98_765), 900);
        return NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            ClusterPlaybackTestConfig(), [new HardwareDevice { DeviceId = "cpu", IsHardware = true }], NodePlaybackStates.Ready, env, [], [test], null, null, at));
    }

    private static ClusterConfig ClusterPlaybackTestConfig() => new() { Enabled = true, Role = "node", AcceptPlaybackChunks = true, SharedSecret = "synthetic-secret" };

    /// <summary> The heartbeat path: written by MVC on the node, read by ClusterService on the master. </summary>
    private static NodePlaybackCapabilities ViaHeartbeat(NodePlaybackCapabilities advert)
    {
        var body = System.Text.Json.JsonSerializer.Serialize(new { capabilities = new WorkerCapabilities { Playback = advert } }, Mvc);
        var caps = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("capabilities").GetRawText();
        return System.Text.Json.JsonSerializer.Deserialize<WorkerCapabilities>(caps, Discovery)!.Playback!;
    }

    /// <summary> The handshake path: written by ClusterDiscoveryService on the node, model-bound by MVC on the master. </summary>
    private static NodePlaybackCapabilities ViaHandshake(NodePlaybackCapabilities advert)
    {
        var body = System.Text.Json.JsonSerializer.Serialize(new ClusterNode { NodeId = "node-a", Capabilities = new WorkerCapabilities { Playback = advert } }, Discovery);
        return System.Text.Json.JsonSerializer.Deserialize<ClusterNode>(body, Mvc)!.Capabilities!.Playback!;
    }

    [Fact]
    public void The_same_advertisement_by_heartbeat_and_by_handshake_is_one_advertisement_on_the_master()
    {
        var advert = BuiltAdvert();
        advert.TestedAt!.Value.Ticks.Should().Be(advert.TestedAt.Value.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, "the node publishes whole seconds");
        advert.Encoders.Single().TestedAt.Ticks.Should().Be(advert.Encoders.Single().TestedAt.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond);
        var heartbeat = ViaHeartbeat(advert);
        var handshake = ViaHandshake(advert);
        ClusterChunkPlacement.AdvertIdentity(heartbeat).Should().Be(ClusterChunkPlacement.AdvertIdentity(handshake));
        heartbeat.TestedAt.Should().Be(handshake.TestedAt);
        heartbeat.Encoders.Single().TestedAt.Should().Be(handshake.Encoders.Single().TestedAt);

        // Even an advertisement with sub-second times (an older node) keeps its identity across the two serializers.
        var raw = BuiltAdvert();
        raw.TestedAt = raw.TestedAt!.Value.AddTicks(4_321);
        ClusterChunkPlacement.AdvertIdentity(ViaHeartbeat(raw)).Should().Be(ClusterChunkPlacement.AdvertIdentity(ViaHandshake(raw)));
    }

    [Fact]
    public async Task Alternating_heartbeat_and_handshake_copies_log_a_node_once_and_keep_what_placement_learned()
    {
        using var work = new TempWorkDir();
        var registry = Registry(work.Path);
        var host = new FakeClusterPlaybackHost(work.Path);
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" });
        var advert = BuiltAdvert();
        ClusterNode Copy(NodePlaybackCapabilities playback) => new()
        {
            NodeId = "node-a", Hostname = "node-a-host", IpAddress = "127.0.0.1", Port = 6990, LastHeartbeat = DateTime.UtcNow, Status = NodeStatus.Online,
            Capabilities = new WorkerCapabilities { Devices = [new HardwareDevice { DeviceId = "cpu", IsHardware = true }], Playback = playback },
        };
        host.NodeList.Add(Copy(ViaHeartbeat(advert)));
        var logs = new CapturingLoggerProvider();
        using var factory = new LoggerFactory([logs]);
        using var ctx = new MediaServerTestContext();
        var directory = new ClusterPlaybackNodeDirectory(ctx.Feature, host, registry, new ClusterPlaybackDirectoryOptions(), factory.CreateLogger<ClusterPlaybackNodeDirectory>());
        var placement = new ClusterChunkPlacement(host, directory, null, () => null, () => new ClusterPlacementSettings(false), new ClusterChunkPlacementOptions());
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1" };
        var rendition = RenditionDescriptor.ForTranscode(PlacementCluster.Input(), PlacementCluster.Plan(), rung, "ffmpeg synthetic", open: true);

        directory.Refresh();
        var first = placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), rendition, 0, 3, false, "1080-h264-sdr", 1)).Placement!;
        first.Remote.Should().BeTrue();
        placement.Report(first, RemoteChunkVerdict.SourceUnavailable);                  // the token route is out for node-a now
        placement.Release(first);

        for (var i = 0; i < 6; i++)
        {
            host.NodeList[0] = Copy(i % 2 == 0 ? ViaHandshake(advert) : ViaHeartbeat(advert));
            directory.Refresh();
            placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), rendition, 0, 3, false, "1080-h264-sdr", 1)).Placement
                     .Should().BeNull($"copy {i}: what placement learned holds while the advertisement is the same");
        }
        await Task.Delay(50);
        logs.Lines.Count(l => l.Contains("Cluster playback: node node-a-host encoder", StringComparison.Ordinal)).Should().Be(1, "only a changed verdict is news");

        // A re-test with the same verdict (a later test time) is a new advertisement but no news for the log.
        var same = BuiltAdvert();
        same.TestedAt = same.TestedAt!.Value.AddMinutes(2);
        same.Encoders.Single().TestedAt = same.Encoders.Single().TestedAt.AddMinutes(2);
        host.NodeList[0] = Copy(ViaHeartbeat(same));
        directory.Refresh();
        logs.Lines.Count(l => l.Contains("Cluster playback: node node-a-host encoder", StringComparison.Ordinal)).Should().Be(1, "the same verdict tested later");
        registry.NodeResult("node-a", same.Encoders.Single().SignatureId)!.TestedAt.Should().Be(same.Encoders.Single().TestedAt, "the latest result is kept");

        // A real change (a re-test that found the encoder's forced IDRs unreliable) is news, and a new advertisement.
        var retested = BuiltAdvert();
        retested.TestedAt = retested.TestedAt!.Value.AddMinutes(5);
        retested.Encoders.Single().ForcedIdrReliable = false;
        host.NodeList[0] = Copy(ViaHeartbeat(retested));
        directory.Refresh();
        logs.Lines.Count(l => l.Contains("Cluster playback: node node-a-host encoder", StringComparison.Ordinal)).Should().Be(2);
        placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), rendition, 0, 3, false, "1080-h264-sdr", 1)).Placement.Should().NotBeNull("a new advertisement retries what was learned");
    }

    /******************************************************************
     *  Freshness and lost nodes
     ******************************************************************/

    [Fact]
    public async Task A_reader_sees_a_node_that_just_turned_ready_and_a_lost_node_is_reported_once_per_episode()
    {
        using var work = new TempWorkDir();
        var registry = Registry(work.Path);
        var host = new FakeClusterPlaybackHost(work.Path);
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret", HeartbeatIntervalSeconds = 10 });
        using var ctx = new MediaServerTestContext();
        var settings = ctx.Settings.Current.Clone();
        settings.Enabled = true;
        ctx.Settings.Save(settings);
        await ctx.Feature.InitializeAsync();
        var now = DateTime.UtcNow;
        var directory = new ClusterPlaybackNodeDirectory(ctx.Feature, host, registry, new ClusterPlaybackDirectoryOptions { MaxAge = TimeSpan.Zero, Clock = () => now });
        var lost = new System.Collections.Concurrent.ConcurrentQueue<string>();
        directory.NodeLost += lost.Enqueue;

        directory.Nodes.Should().BeEmpty();
        host.NodeList.Add(Node("node-a", Advert("sig-a", reliable: true)));
        directory.Nodes.Select(n => n.NodeId).Should().Equal(["node-a"], "a stale snapshot is re-read by the reader, not after the next 10 s refresh");

        host.NodeList[0].Status = NodeStatus.Unreachable;
        directory.Refresh();
        directory.Refresh();
        await EngineTestSupport.WaitUntilAsync(() => lost.Count == 1, "an unreachable node is lost");
        await Task.Delay(50);
        lost.Should().Equal(["node-a"], "once per episode");

        host.NodeList[0].Status = NodeStatus.Online;
        host.NodeList[0].LastHeartbeat = now;
        directory.Refresh();
        now += TimeSpan.FromSeconds(29);
        directory.Refresh();
        await Task.Delay(50);
        lost.Should().HaveCount(1, "29 s of silence is under three heartbeat intervals");
        now += TimeSpan.FromSeconds(2);
        directory.Refresh();
        await EngineTestSupport.WaitUntilAsync(() => lost.Count == 2, "a node silent for three heartbeat intervals is lost again");
    }

    /// <summary>
    ///     A host whose first node read is the healthy one and blocks until released (a slow registry read); every later read
    ///     sees the node unreachable.
    /// </summary>
    private sealed class GatedHost(FakeClusterPlaybackHost inner, ClusterNode healthy, ClusterNode lost) : IClusterPlaybackHost
    {
        private int _reads;

        public TaskCompletionSource FirstReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseFirstRead { get; } = new(false);

        public ClusterConfig Config => inner.Config;

        public event Action? ConfigApplied
        {
            add => inner.ConfigApplied += value;
            remove => inner.ConfigApplied -= value;
        }

        public IReadOnlyList<HardwareDevice> LocalDevices => inner.LocalDevices;

        public IReadOnlyCollection<ClusterNode> Nodes
        {
            get
            {
                if (Interlocked.Increment(ref _reads) != 1) return [lost];
                FirstReadEntered.TrySetResult();
                ReleaseFirstRead.Wait(TimeSpan.FromSeconds(10));
                return [healthy];
            }
        }

        public string WorkDirectory => inner.WorkDirectory;

        public string? MasterUrl => inner.MasterUrl;
    }

    [Fact]
    public async Task Overlapping_refreshes_never_publish_an_older_read_so_a_lost_node_is_reported_once()
    {
        // The background loop refreshes inside the readers' monitor: otherwise a slow read of the healthy registry, published
        // after a newer read that found the node unreachable, would forget the loss — and the next refresh would raise
        // NodeLost a second time for the same episode.
        using var work = new TempWorkDir();
        var registry = Registry(work.Path);
        var inner = new FakeClusterPlaybackHost(work.Path);
        inner.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret", HeartbeatIntervalSeconds = 10 });
        var healthy = Node("node-a", Advert("sig-a", reliable: true));
        var lost = Node("node-a", Advert("sig-a", reliable: true));
        lost.Status = NodeStatus.Unreachable;
        var host = new GatedHost(inner, healthy, lost);
        using var ctx = new MediaServerTestContext();
        var directory = new ClusterPlaybackNodeDirectory(ctx.Feature, host, registry, new ClusterPlaybackDirectoryOptions { MaxAge = TimeSpan.Zero });
        var reports = new System.Collections.Concurrent.ConcurrentQueue<string>();
        directory.NodeLost += reports.Enqueue;

        var slow = Task.Run(directory.Refresh);                          // the loop's refresh: reads the healthy registry, slowly
        await host.FirstReadEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var fast = Task.Run(directory.Refresh);                          // a reader's refresh meanwhile: the node is unreachable
        await Task.Delay(300);                                           // without the shared monitor it finishes (and reports) here
        host.ReleaseFirstRead.Set();
        await Task.WhenAll(slow, fast).WaitAsync(TimeSpan.FromSeconds(10));
        directory.Refresh();                                             // the next one still sees it unreachable
        await EngineTestSupport.WaitUntilAsync(() => !reports.IsEmpty, "the unreachable node is lost");
        await Task.Delay(200);

        reports.Should().Equal(["node-a"], "one episode, one report: the older read never replaces the newer one");
        directory.Nodes.Single().Status.Should().Be(NodeStatus.Unreachable, "the newest read is what readers see");
    }

    /******************************************************************
     *  Batch priority on a node
     ******************************************************************/

    private sealed class RecordingApplier : IProcessPriorityApplier
    {
        public List<string> Calls { get; } = [];

        public bool CanRestore => true;

        public int? Lower(Process process)
        {
            Calls.Add("lower");
            return 0;
        }

        public bool Restore(Process process, int original)
        {
            Calls.Add("restore");
            return true;
        }
    }

    [Fact]
    public void On_a_node_batch_encodes_run_lowered_while_playback_chunks_run_and_only_with_the_gate_open()
    {
        if (OperatingSystem.IsWindows()) return;
        var activity = new NodePlaybackActivity();
        var applier = new RecordingApplier();
        var controller = new BatchPriorityController(applier, () => activity.Accepting, nodeActivity: activity);
        var start = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false };
        start.ArgumentList.Add("30");
        using var batch = Process.Start(start)!;
        try
        {
            using (controller.Track(batch))
            {
                controller.Lowered.Should().BeEmpty("the gate is closed: the null scope tracks nothing");
                using (activity.BeginChunk()) applier.Calls.Should().BeEmpty("a closed gate lowers nothing");
            }

            activity.SetAccepting(true);
            using var scope = controller.Track(batch);
            controller.PlaybackActive.Should().BeFalse();
            var chunk = activity.BeginChunk();
            controller.PlaybackActive.Should().BeTrue();
            controller.Lowered.Should().Equal(batch.Id);
            applier.Calls.Should().Equal("lower");
            chunk.Dispose();
            controller.PlaybackActive.Should().BeFalse();
            applier.Calls.Should().Equal("lower", "restore");

            var second = activity.BeginChunk();
            applier.Calls.Should().Equal("lower", "restore", "lower");
            activity.SetAccepting(false);                                              // the gate closes mid-chunk
            controller.PlaybackActive.Should().BeFalse();
            applier.Calls.Should().Equal("lower", "restore", "lower", "restore");
            second.Dispose();
            controller.SetActive(true);                                                // a local stream set (master) still lowers …
            applier.Calls.Should().HaveCount(4, "… only while the media server or the node gate is on");
        }
        finally
        {
            try { batch.Kill(); batch.WaitForExit(5000); } catch { /* gone */ }
            controller.Dispose();
        }
    }

    /******************************************************************
     *  Playback liveness probe
     ******************************************************************/

    /// <summary> A node that answers the probe, refuses the connection, or never answers, as the test sets it. </summary>
    private sealed class ProbedNodes : HttpMessageHandler
    {
        public Dictionary<string, string> Mode { get; } = new(StringComparer.Ordinal);    // host → answer | refuse | silent
        public int Probes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Probes);
            request.RequestUri!.AbsolutePath.Should().Be("/api/cluster/media-chunks/" + NodeChunkClient.ProbeChunkId);
            switch (Mode.GetValueOrDefault(request.RequestUri.Host + ":" + request.RequestUri.Port, "answer"))
            {
                case "refuse":
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic: connection refused");
                case "silent":
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    break;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static ClusterNode ProbedNode(string id, int port) => new()
    {
        NodeId = id, Hostname = id + "-host", LastHeartbeat = DateTime.UtcNow, IpAddress = "127.0.0.1", Port = port, Status = NodeStatus.Online,
        Capabilities = new WorkerCapabilities
        {
            Devices = [new HardwareDevice { DeviceId = "cpu", IsHardware = true }],
            Playback = new NodePlaybackCapabilities
            {
                ProtocolVersion = ClusterPlaybackProtocol.Version, CompatibilityId = ClusterPlaybackProtocol.CompatibilityId, AcceptsChunks = true,
                State = NodePlaybackStates.Ready,
                Encoders = [new NodePlaybackEncoder { SignatureId = "sig-" + id, Encoder = "libx264", Codec = "h264", DeviceId = "cpu", Usable = true,
                                                      ForcedIdrReliable = true, InitStable = true, TestedAt = new DateTime(2026, 10, 31, 9, 0, 0, DateTimeKind.Utc) }],
                Devices = [new NodePlaybackDevice { DeviceId = "cpu", MaxConcurrency = 1 }],
            },
        },
    };

    [Fact]
    public async Task A_node_that_refuses_or_misses_two_probes_is_lost_at_once_and_an_answer_brings_it_back()
    {
        using var ctx = new MediaServerTestContext();
        var host = new FakeClusterPlaybackHost(Path.Combine(_work, "probe-host"));
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-1", SharedSecret = "synthetic-secret" });
        host.NodeList.Add(ProbedNode("node-dead", 7001));
        host.NodeList.Add(ProbedNode("node-frozen", 7002));
        host.NodeList.Add(ProbedNode("node-fine", 7003));
        var handler = new ProbedNodes();
        handler.Mode["127.0.0.1:7001"] = "refuse";
        handler.Mode["127.0.0.1:7002"] = "silent";
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, "probe-meta"),
            _ => Task.FromResult(NodePlaybackFakes.Software));
        var directory = new ClusterPlaybackNodeDirectory(ctx.Feature, host, registry,
                                                         new ClusterPlaybackDirectoryOptions { ProbeTimeout = TimeSpan.FromMilliseconds(200), ProbeMisses = 2 },
                                                         null, new ClusterPlaybackHttp(host, handler));
        var lost = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var back = new System.Collections.Concurrent.ConcurrentQueue<string>();
        directory.NodeLost += lost.Enqueue;
        directory.NodeRecovered += back.Enqueue;
        directory.Refresh();
        directory.Nodes.Should().OnlyContain(n => !n.Suspect);

        await directory.ProbeOnceAsync(CancellationToken.None);
        directory.Nodes.Single(n => n.NodeId == "node-dead").Suspect.Should().BeTrue("a refused connection: the process is gone");
        directory.Nodes.Single(n => n.NodeId == "node-frozen").Suspect.Should().BeFalse("one unanswered probe is not enough");
        await EngineTestSupport.WaitUntilAsync(() => lost.Contains("node-dead"), "node-dead is lost (its running chunks are given up)");

        await directory.ProbeOnceAsync(CancellationToken.None);
        directory.Nodes.Single(n => n.NodeId == "node-frozen").Suspect.Should().BeTrue("two unanswered probes in a row");
        directory.Nodes.Single(n => n.NodeId == "node-fine").Suspect.Should().BeFalse();
        await EngineTestSupport.WaitUntilAsync(() => lost.Contains("node-frozen"), "node-frozen is lost");

        // Placement treats a suspect node like a stale one: no chunk, no slots.
        var cluster = new PlacementCluster(Path.Combine(_work, "probe-placement"), localCap: 1) { LocalEnabled = false };
        var placement = new ClusterChunkPlacement(host, directory, null, () => null, () => new ClusterPlacementSettings(false, 1), cluster.Options);
        cluster.Now = DateTime.UtcNow;
        placement.TranscodeSlots(1).Should().Be(1, "only node-fine's slot counts");

        handler.Mode["127.0.0.1:7002"] = "answer";
        await directory.ProbeOnceAsync(CancellationToken.None);
        directory.Nodes.Single(n => n.NodeId == "node-frozen").Suspect.Should().BeFalse("one answer clears it");
        await EngineTestSupport.WaitUntilAsync(() => back.Contains("node-frozen"), "node-frozen is back (its cool-down ends)");
        back.Should().NotContain("node-dead");
        lost.Should().NotContain("node-fine");
    }
}
