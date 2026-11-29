using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Services.Slots;
using Snacks.Tests.Fixtures;
using Xunit;

namespace Snacks.Tests.Cluster;

/// <summary>
///     The batch-side consumers of the <see cref="SlotLedger"/> never treat a playback chunk as batch work — the master's
///     heartbeat reconcile (node <c>ActiveJobs</c>/<c>Status</c>/<c>ActiveWorkItemId</c>, progress, the orphan-cancel loop), the
///     local orphan reaper and the batch routing signature — and the master's playback caps come from its own config for its
///     own devices and from a node's advertisement for the node's.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackSlotConsumerTests : IDisposable
{
    private const string Chunk = "mc_0123456789ABCDEFabcdef";
    private readonly InMemoryDb _db = new();

    public void Dispose() => _db.Dispose();

    /******************************************************************
     *  Local orphan reaper (TranscodingService)
     ******************************************************************/

    [Fact]
    public void The_local_orphan_reaper_never_reaps_a_playback_chunk_reservation()
    {
        using var svc = new TranscodingService(new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository());
        var ledger = new SlotLedger((_, _) => 1, (_, _) => 2, null, _ => { });
        svc.SetSlotLedger(ledger);
        ledger.TryReserve("master-local", "apple", Chunk, "chunk", SlotClass.Playback).Should().BeTrue();
        ledger.TryReserve("master-local", "apple", "leaked-batch-job", "a.mkv").Should().BeTrue();

        // Negative grace = everything is past the window: the batch leak is reaped, the chunk (which has no active local job
        // by design — its executor owns it) is not.
        svc.ReapOrphanedLocalReservations(TimeSpan.FromSeconds(-1)).Should().Be(1);
        ledger.Contains("leaked-batch-job").Should().BeFalse();
        ledger.Contains(Chunk).Should().BeTrue();
    }

    /******************************************************************
     *  Heartbeat reconcile (ClusterService)
     ******************************************************************/

    [Fact]
    public async Task Heartbeat_reconcile_keeps_playback_chunks_out_of_node_status_progress_and_the_orphan_cancel_loop()
    {
        var ledger = new SlotLedger((_, _) => 1, (_, _) => 3, null, _ => { });
        var cluster = ReconcileOnlyClusterService(ledger);
        var node = new ClusterNode { NodeId = "node-1", Hostname = "synthetic-node", Status = NodeStatus.Online };
        ledger.TryReserve(node.NodeId, "apple", Chunk, "chunk", SlotClass.Playback).Should().BeTrue();

        // The node reports the master's chunk and an unknown chunk (a node never should — defence in depth): neither may be
        // looked up, progressed, counted or cancelled as batch work. The orphan loop would need the media-file repository
        // (left null here) for any id it does not skip.
        using var heartbeat = JsonDocument.Parse($$"""
            { "activeJobs": [ { "jobId": "{{Chunk}}", "deviceId": "apple", "progress": 50, "phase": "Encoding" },
                              { "jobId": "mc_ZZZZZZZZZZZZZZZZZZZZZZ", "deviceId": "apple", "progress": 10, "phase": "Encoding" } ],
              "completedJobIds": [], "receivingJobIds": [] }
            """);
        using var client = new HttpClient();
        var reconcile = typeof(ClusterService).GetMethod("ReconcileMultiSlotHeartbeatAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)reconcile.Invoke(cluster, [node, heartbeat.RootElement, true, client, "http://127.0.0.1:9"])!;

        node.ActiveJobs.Should().BeEmpty("the dashboard chips and the node's slot list are batch work");
        node.Status.Should().Be(NodeStatus.Online, "a playback chunk does not make a node Busy");
        node.ActiveWorkItemId.Should().BeNull();
        node.ActiveFileName.Should().BeNull();
        ledger.GetReservation(Chunk)!.Progress.Should().Be(0, "heartbeat progress is batch progress");
        ledger.GetPhase(Chunk).Should().Be(SlotPhase.Reserved);
        ledger.Contains(Chunk).Should().BeTrue();

        // A batch job reported alongside still drives the projection exactly as before.
        ledger.TryReserve(node.NodeId, "apple", "batch-job", "movie.mkv").Should().BeTrue();
        using var batch = JsonDocument.Parse("""
            { "activeJobs": [ { "jobId": "batch-job", "deviceId": "apple", "progress": 33, "phase": "Encoding" } ], "completedJobIds": [], "receivingJobIds": [] }
            """);
        await (Task)reconcile.Invoke(cluster, [node, batch.RootElement, false, client, "http://127.0.0.1:9"])!;
        node.ActiveJobs.Select(j => j.JobId).Should().Equal("batch-job");
        node.Status.Should().Be(NodeStatus.Busy);
        node.ActiveWorkItemId.Should().Be("batch-job");
        ledger.GetReservation("batch-job")!.Progress.Should().Be(33);
    }

    [Fact]
    public void A_playback_advertisement_never_changes_the_batch_routing_signature()
    {
        var signature = typeof(ClusterService).GetMethod("RoutingCapabilitySignature", BindingFlags.Static | BindingFlags.NonPublic)!;
        var plain = new WorkerCapabilities { SupportedEncoders = ["libx264"], Devices = [new HardwareDevice { DeviceId = "cpu", SupportedCodecs = ["h264"] }] };
        var withPlayback = new WorkerCapabilities
        {
            SupportedEncoders = ["libx264"],
            Devices           = [new HardwareDevice { DeviceId = "cpu", SupportedCodecs = ["h264"] }],
            Playback          = new NodePlaybackCapabilities { AcceptsChunks = true, State = "ready", Devices = [new NodePlaybackDevice { DeviceId = "cpu", MaxConcurrency = 1 }] },
        };
        signature.Invoke(null, [withPlayback]).Should().Be(signature.Invoke(null, [plain]), "a self-test result must not wake batch dispatch");
    }

    [Fact]
    public void The_capabilities_payload_carries_the_published_advertisement_and_omits_it_while_none_is_published()
    {
        using var svc = new TranscodingService(new FileService(), new FfprobeService(), new NullHubContext(), _db.CreateRepository());
        var advertisement = new Snacks.Services.Cluster.ClusterPlaybackAdvertisement();
        var discovery = new ClusterDiscoveryService(new ClusterConfig { Enabled = true, Role = "node" }, new NullHubContext(), new PlainHttpClientFactory(),
                                                    svc, new FfmpegCapabilityService(), new ConcurrentDictionary<string, ClusterNode>())
        {
            PlaybackAdvertisement = advertisement,
        };
        var wire = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        discovery.GetCapabilities().Playback.Should().BeNull();
        JsonSerializer.Serialize(discovery.GetCapabilities(), wire).Should().NotContain("\"playback\"", "a closed gate sends the Snacks 2.x payload");

        var advert = new NodePlaybackCapabilities { ProtocolVersion = 1, AcceptsChunks = true, State = "ready" };
        advertisement.Publish(advert);
        discovery.GetCapabilities().Playback.Should().BeSameAs(advert, "the heartbeat reads the published snapshot, never probes");
        JsonSerializer.Serialize(discovery.GetCapabilities(), wire).Should().Contain("\"playback\"");

        advertisement.Publish(null);
        discovery.GetCapabilities().Playback.Should().BeNull();
    }

    private sealed class PlainHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    /******************************************************************
     *  The master's playback caps (ClusterService resolvers)
     ******************************************************************/

    [Fact]
    public void The_master_reads_its_own_playback_caps_from_its_config_and_a_nodes_from_its_advertisement()
    {
        var cluster = ReconcileOnlyClusterService(new SlotLedger((_, _) => 1));
        var config = new ClusterConfig
        {
            NodeId = "master-1", Role = "master", Enabled = true,
            PlaybackDevices = new() { ["apple"] = new PlaybackDeviceSetting { MaxConcurrency = 2, MaxSessions = 5 } },
        };
        Set(cluster, "_config", config);
        var nodes = (ConcurrentDictionary<string, ClusterNode>)Get(cluster, "_nodes");
        nodes["master-1"] = new ClusterNode
        {
            NodeId = "master-1",
            Capabilities = new WorkerCapabilities { Devices = [new HardwareDevice { DeviceId = "apple" }, new HardwareDevice { DeviceId = "cpu", IsHardware = true }] },
        };
        nodes["node-1"] = new ClusterNode
        {
            NodeId = "node-1",
            Capabilities = new WorkerCapabilities
            {
                Devices  = [new HardwareDevice { DeviceId = "apple" }],
                Playback = new NodePlaybackCapabilities { AcceptsChunks = true, Devices = [new NodePlaybackDevice { DeviceId = "apple", MaxConcurrency = 4, MaxSessions = 7 }] },
            },
        };
        nodes["old-node"] = new ClusterNode { NodeId = "old-node", Capabilities = new WorkerCapabilities { Devices = [new HardwareDevice { DeviceId = "apple" }] } };

        int Cap(string node, string device) => (int)Invoke(cluster, "PlaybackDeviceCapacity", node, device)!;
        int? Limit(string node, string device) => (int?)Invoke(cluster, "PlaybackSessionLimit", node, device);
        Cap("master-1", "apple").Should().Be(2);
        Cap("master-1", "cpu").Should().Be(1, "cpu default, keyed on the device id");
        Limit("master-1", "apple").Should().Be(5);
        Cap("node-1", "apple").Should().Be(4, "what the node advertises");
        Limit("node-1", "apple").Should().Be(7);
        Cap("old-node", "apple").Should().Be(0, "a node without the advertisement gets no playback slots");
        Cap("unknown", "apple").Should().Be(0);
        Cap("node-1", "nvidia").Should().Be(0, "an unknown device");
    }

    [Fact]
    public void The_masters_own_devices_default_to_the_media_servers_playback_limit_and_an_explicit_entry_still_wins()
    {
        // This host's playback chunks are booked in the ledger like a node's; without a cluster.json entry the cap of its
        // own devices is the media server's PlaybackLocalMaxConcurrency, so a CPU-only host keeps its two chunks (not the node
        // default of 1). Read only on the playback resolver path.
        var cluster = ReconcileOnlyClusterService(new SlotLedger((_, _) => 1));
        var holder = new Snacks.Services.Cluster.ClusterPlaybackAdvertisement();
        Set(cluster, "_playbackAdvertisement", holder);
        Set(cluster, "_config", new ClusterConfig
        {
            NodeId = "master-1", Role = "master", Enabled = true,
            PlaybackDevices = new() { ["apple"] = new PlaybackDeviceSetting { MaxConcurrency = 1 } },
        });
        var nodes = (ConcurrentDictionary<string, ClusterNode>)Get(cluster, "_nodes");
        nodes["master-1"] = new ClusterNode
        {
            NodeId = "master-1",
            Capabilities = new WorkerCapabilities
            {
                Devices = [new HardwareDevice { DeviceId = "apple" }, new HardwareDevice { DeviceId = "cpu", IsHardware = true }, new HardwareDevice { DeviceId = "music" }],
            },
        };
        int Cap(string device) => (int)Invoke(cluster, "PlaybackDeviceCapacity", "master-1", device)!;

        Cap("cpu").Should().Be(1, "no media server: the node default");
        holder.LocalPlaybackCapacity = () => 2;
        Cap("cpu").Should().Be(2, "the media server's own limit");
        Cap("apple").Should().Be(1, "an explicit playbackDevices entry wins");
        Cap("music").Should().Be(0, "music never takes playback chunks");
        holder.LocalPlaybackCapacity = () => null;
        Cap("cpu").Should().Be(1);
        ClusterCapacityPolicy.PlaybackDeviceCapacity(new HardwareDevice { DeviceId = "cpu" }, null, 99).Should().Be(32, "clamped");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    /// <summary> A ClusterService with only the state the heartbeat reconcile and the resolvers read (no constructor side effects). </summary>
    private static ClusterService ReconcileOnlyClusterService(SlotLedger ledger)
    {
        var cluster = (ClusterService)RuntimeHelpers.GetUninitializedObject(typeof(ClusterService));
        Set(cluster, "_slotLedger", ledger);
        Set(cluster, "_nodes", new ConcurrentDictionary<string, ClusterNode>());
        Set(cluster, "_remoteJobs", new ConcurrentDictionary<string, WorkItem>());
        Set(cluster, "_activeUploads", new ConcurrentDictionary<string, bool>());
        Set(cluster, "_downloadRetryCounts", new ConcurrentDictionary<string, int>());
        Set(cluster, "_hubContext", new NullHubContext());
        Set(cluster, "_config", new ClusterConfig { NodeId = "master-1", Role = "master", Enabled = true });
        Set(cluster, "_jsonOptions", new JsonSerializerOptions { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        return cluster;
    }

    private static void Set(object target, string field, object? value)
        => typeof(ClusterService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static object Get(object target, string field)
        => typeof(ClusterService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static object? Invoke(object target, string method, params object[] args)
        => typeof(ClusterService).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
}
