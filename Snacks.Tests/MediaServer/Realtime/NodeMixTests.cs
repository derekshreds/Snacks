using FluentAssertions;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services.Slots;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.Realtime.PlacementCluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     The admin per-session node mix — which producer (this host or a cluster node), on which device and with which
///     encoder, wrote how many of a session's transcoded segments; where every running chunk runs; the engine-wide producer
///     tally; and the cluster placement view (node states, playback slots per device against the ledger, source routes) that
///     <c>GET /api/media-server/sessions</c> and the transcoder's cluster dashboard show. Fake executor, real placement and slot
///     ledger; synthetic names only.
/// </summary>
public sealed class NodeMixTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-node-mix-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    private (PlaybackEngine Engine, FakeChunkExecutor Fake, PlacementCluster Cluster) Engine(string label, Action<PlacementCluster>? setup = null, int localSlots = 1)
    {
        var env = NodePlaybackFakes.Software;
        var registry = new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderRegistry(
            new Snacks.MediaServer.Playback.Encoders.PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, label + "-meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new Snacks.MediaServer.Playback.Encoders.SpeedKey(env.SignatureOf(PlaybackEncoders.Libx264).Id, "synthetic", "480-h264", "plain"), 20);
        var cluster = new PlacementCluster(Path.Combine(_work, label + "-host"), localCap: localSlots, encoders: registry);
        setup?.Invoke(cluster);
        var fake = new FakeChunkExecutor();
        var engine = EngineTestSupport.Engine(fake, Path.Combine(_work, label), transcodeSlots: localSlots);
        engine.PlacementOverride = cluster.Placement;
        return (engine, fake, cluster);
    }

    private static PlaybackStreamSetRequest OpenRequest(string owner = "ps_mix") => new()
    {
        OwnerId = owner, Input = EngineTestSupport.Input(), Plan = EngineTestSupport.CopyPlan(), FfmpegSignature = "ffmpeg test",
        Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), Open: true)],
    };

    /******************************************************************
     *  Per session and engine-wide
     ******************************************************************/

    [Fact]
    public async Task A_sessions_segments_are_tallied_per_producer_device_and_encoder_and_running_chunks_name_where_they_run()
    {
        var (engine, fake, _) = Engine("mix", c => c.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264, speed: 10)], slots: 1));
        await using var _ = engine;
        var set = engine.Open(OpenRequest());
        var video = set.Video[0];
        var pending = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var first = await fake.NextAsync();
        first.Work.Placement!.Remote.Should().BeFalse("a first chunk runs here");
        await first.WriteAsync(0);
        (await pending).Dispose();
        first.Complete();

        var runs = new List<FakeRun> { await fake.NextAsync(), await fake.NextAsync() };
        var local = runs.Single(r => !r.Work.Placement!.Remote);
        var remote = runs.Single(r => r.Work.Placement!.Remote);
        (remote.Work.End - remote.Work.Start).Should().BeGreaterThanOrEqualTo(3, "a node's encode-ahead chunk covers several segments");

        // While both run: every running transcode chunk names its producer, device and encoder; queued ones name none.
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().QueuedJobs > 0, "more encode-ahead waits");
        var metrics = engine.GetMetrics();
        var remoteJob = metrics.Jobs.Single(j => j.Id == remote.Work.Id);
        (remoteJob.Producer, remoteJob.NodeId, remoteJob.Device, remoteJob.Encoder).Should().Be(("node-a-host", "node-a", "cpu", PlaybackEncoders.Libx264));
        var localJob = metrics.Jobs.Single(j => j.Id == local.Work.Id);
        (localJob.Producer, localJob.NodeId, localJob.Device, localJob.Encoder).Should().Be((ChunkPlacement.LocalProducer, (string?)null, "cpu", PlaybackEncoders.Libx264));
        metrics.Jobs.Where(j => j.Status == "queued").Should().OnlyContain(j => j.Producer == null && j.NodeId == null && j.Device == null && j.Encoder == null);

        for (var n = remote.Work.Start; n < remote.Work.Start + 3; n++) await remote.WriteAsync(n);
        await local.WriteAsync(local.Work.Start);

        // The set's mix: the node wrote 3, this host 2 (segment 0 and one more) — most first, with device and encoder.
        set.ProducerMix.Should().Equal(
            new PlaybackProducerSegments(new PlaybackProducerKey("node-a-host", "node-a", "cpu", PlaybackEncoders.Libx264), 3),
            new PlaybackProducerSegments(new PlaybackProducerKey(ChunkPlacement.LocalProducer, null, "cpu", PlaybackEncoders.Libx264), 2));
        set.ProducerSegments.Should().BeEquivalentTo(new Dictionary<string, int> { ["node-a-host"] = 3, [ChunkPlacement.LocalProducer] = 2 });
        set.MainProducer.Should().Be("node-a-host");
        PlaybackSessionManager.VideoNodeOf(set).Should().Be("node-a-host", "history names the main producer once a node took part");

        // The admin item: shares and the chunks each producer runs for the session now.
        metrics = engine.GetMetrics();
        var info = metrics.Sets.Single(s => s.Id == set.Id);
        var producers = MediaSessionsController.Producers(info, metrics.Jobs);
        producers.Should().Equal(
            new AdminProducerView("node-a-host", "node-a", "cpu", PlaybackEncoders.Libx264, 3, 0.6, 1),
            new AdminProducerView(ChunkPlacement.LocalProducer, null, "cpu", PlaybackEncoders.Libx264, 2, 0.4, 1));

        // Engine-wide: this host first, then the node; running chunks and segments since start.
        metrics.Producers.Should().Equal(
            new PlaybackProducerInfo(ChunkPlacement.LocalProducer, null, "cpu", PlaybackEncoders.Libx264, 1, 2),
            new PlaybackProducerInfo("node-a-host", "node-a", "cpu", PlaybackEncoders.Libx264, 1, 3));

        remote.Complete();
        local.Complete();
        await engine.CloseAsync(set);
        await EngineTestSupport.WaitUntilAsync(() => engine.GetMetrics().RunningTranscodeJobs == 0, "every chunk stopped");
        engine.GetMetrics().Producers.Should().OnlyContain(p => p.RunningChunks == 0, "nothing runs any more");
        engine.GetMetrics().Producers.Sum(p => p.Segments).Should().BeGreaterThanOrEqualTo(5, "the tally since start stays");
    }

    [Fact]
    public void A_producer_with_a_running_chunk_and_no_segment_yet_is_listed_with_zero_and_a_set_without_segments_has_no_shares()
    {
        var key = new PlaybackProducerKey("node-b-host", "node-b", "apple", PlaybackEncoders.VideoToolboxH264);
        var set = new PlaybackStreamSetInfo("set-1", "ps_one", 0, PlaybackClientState.Playing, null, null, 1) { Producers = [] };
        var jobs = new List<PlaybackJobInfo>
        {
            new("mc_aaaaaaaaaaaaaaaaaaaaaa", RenditionKind.VideoTranscode, "k", null, 0, 6, "running", "ps_one", 0, 0, 0, false, 1, null)
            { Producer = key.Producer, NodeId = key.NodeId, Device = key.Device, Encoder = key.Encoder },
            new("mc_bbbbbbbbbbbbbbbbbbbbbb", RenditionKind.VideoTranscode, "k", null, 6, 12, "queued", "ps_one", 6, 0, 0, false, 0, null),
            new("mc_cccccccccccccccccccccc", RenditionKind.VideoTranscode, "k", null, 0, 6, "running", "ps_other", 0, 0, 0, false, 1, null)
            { Producer = "local", Device = "cpu", Encoder = PlaybackEncoders.Libx264 },
        };

        MediaSessionsController.Producers(set, jobs).Should().Equal(new AdminProducerView("node-b-host", "node-b", "apple", PlaybackEncoders.VideoToolboxH264, 0, 0, 1));
        MediaSessionsController.Producers(null, jobs).Should().BeEmpty("Direct Play has no stream set");
        MediaSessionsController.Producers(set, []).Should().BeEmpty();
    }

    [Fact]
    public async Task A_node_producing_on_two_devices_counts_as_one_producer_for_history_but_twice_in_the_mix()
    {
        var (engine, _, _) = Engine("devices");
        await using var _ = engine;
        var set = engine.Open(OpenRequest("ps_devices"));
        var apple = new PlaybackProducerKey("node-a-host", "node-a", "apple", PlaybackEncoders.VideoToolboxH264);
        var cpu = new PlaybackProducerKey("node-a-host", "node-a", "cpu", PlaybackEncoders.Libx264);
        var local = new PlaybackProducerKey(ChunkPlacement.LocalProducer, null, "cpu", PlaybackEncoders.Libx264);
        for (var i = 0; i < 3; i++) set.CountProducer(apple);
        for (var i = 0; i < 2; i++) set.CountProducer(cpu);
        for (var i = 0; i < 4; i++) set.CountProducer(local);

        set.ProducerSegments.Should().BeEquivalentTo(new Dictionary<string, int> { ["node-a-host"] = 5, [ChunkPlacement.LocalProducer] = 4 },
                                                     "history and VideoNode count a node once, whatever device it used");
        set.MainProducer.Should().Be("node-a-host", "5 segments on the node's two devices beat this host's 4");
        PlaybackSessionManager.VideoNodeOf(set).Should().Be("node-a-host");
        set.ProducerMix.Should().Equal(new PlaybackProducerSegments(local, 4), new PlaybackProducerSegments(apple, 3), new PlaybackProducerSegments(cpu, 2));
        await engine.CloseAsync(set);
    }

    [Fact]
    public void A_chunk_without_placement_counts_as_this_host_with_its_rungs_encoder()
    {
        PlaybackProducerKey.Of(null, PlaybackEncoders.Libx264).Should().Be(new PlaybackProducerKey(ChunkPlacement.LocalProducer, null, null, PlaybackEncoders.Libx264));
        var placement = new ChunkPlacement { NodeId = "node-z", Producer = "node-z-host", Encoder = PlaybackEncoders.VideoToolboxH264, DeviceKey = "node-z/apple", ClusterDevice = "apple" };
        PlaybackProducerKey.Of(placement, PlaybackEncoders.Libx264).Should().Be(new PlaybackProducerKey("node-z-host", "node-z", "apple", PlaybackEncoders.VideoToolboxH264),
                                                                                "the rung as executed on the node");
        PlaybackProducerKey.Of(placement with { ClusterDevice = null }, null).Device.Should().Be("node-z/apple", "without a cluster device the device key is shown");
    }

    /******************************************************************
     *  The cluster view (admin) and the dashboard's slot usage
     ******************************************************************/

    [Fact]
    public void The_cluster_view_lists_every_advertising_node_with_its_state_slots_per_device_and_source_route()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "view"), localCap: 2);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264), Encoder(PlaybackEncoders.VideoToolboxHevc)], slots: 3);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264)], slots: 1, heartbeat: cluster.Now - TimeSpan.FromMinutes(5));
        cluster.AddNode("node-c", [Encoder(PlaybackEncoders.Libx264)], compatible: false);
        cluster.AddNode("node-d", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.State = "testing");
        cluster.AddNode("node-e", [Encoder(PlaybackEncoders.Libx264, usable: false), Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 2);

        var idle = cluster.Placement.Describe();
        idle.LocalEncodingEnabled.Should().BeTrue();
        idle.LocalCapacity.Should().Be(2);
        idle.LocalRunning.Should().Be(0);
        idle.PlaybackRows.Should().Be(0);
        idle.Nodes.Select(n => (n.NodeId, n.State)).Should().Equal(("node-a", "ready"), ("node-b", "stale"), ("node-c", "incompatible"), ("node-d", "testing"), ("node-e", "ready"));
        var a = idle.Nodes[0];
        a.Name.Should().Be("node-a-host");
        a.Devices.Should().Equal(new ClusterPlaybackDeviceView("apple", 0, 3));
        a.Encoders.Should().Equal(PlaybackEncoders.VideoToolboxH264, PlaybackEncoders.VideoToolboxHevc);
        (a.Running, a.Capacity).Should().Be((0, 3));
        a.SourceRoute.Should().Be("token", "the master offers no shared storage");
        a.OverheadSeconds.Should().BeNull("nothing measured yet");
        idle.Nodes[4].Devices.Should().Equal([new ClusterPlaybackDeviceView("apple", 0, 2)], "an unusable encoder's device is not a playback slot");

        // A chunk on node-a (the fastest for a 1080p rung) and one here: the ledger rows show up per device.
        var remote = cluster.Place(Open(), start: 0, end: 8).Placement!;
        remote.NodeId.Should().Be("node-a");
        cluster.LocalEnabled = true;
        var local = cluster.Placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), Pinned(), 0, 1, true, "1080-h264-sdr", 2)).Placement!;
        local.Remote.Should().BeFalse("a pinned rung runs here");
        cluster.Placement.Report(remote, RemoteChunkVerdict.Delivered, overheadSeconds: 0.5);

        var busy = cluster.Placement.Describe();
        busy.PlaybackRows.Should().Be(2, "this host's chunk is booked under its own id, the node's under the node");
        busy.LocalRunning.Should().Be(1);
        busy.PlacedLocal.Should().Be(1);
        busy.PlacedRemote.Should().Be(1);
        busy.Nodes[0].Devices.Should().Equal(new ClusterPlaybackDeviceView("apple", 1, 3));
        busy.Nodes[0].Running.Should().Be(1);
        busy.Nodes[0].OverheadSeconds.Should().Be(0.5);

        // A node that failed a chunk is cooling down; releasing every chunk empties the ledger.
        cluster.Placement.Report(remote, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.Describe().Nodes[0].State.Should().Be("cooling");
        cluster.Placement.Release(remote);
        cluster.Placement.Release(local);
        var done = cluster.Placement.Describe();
        done.PlaybackRows.Should().Be(0);
        done.LocalRunning.Should().Be(0);
        done.Nodes[0].Running.Should().Be(0);

        cluster.Host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = MasterId, NodeName = "master-host", SharedSecret = "synthetic-secret", SharedStorageEnabled = true });
        cluster.Placement.Describe().Nodes[0].SourceRoute.Should().Be("shared");
    }

    [Fact]
    public void The_dashboards_playback_slots_exist_only_while_the_media_server_runs_and_list_this_host_only_while_it_encodes()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "usage"), localCap: 2);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 3);
        cluster.AddNode("node-d", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.State = "testing");
        var remote = cluster.Place(Open(), start: 0, end: 8).Placement!;
        remote.NodeId.Should().Be("node-a");

        var usage = cluster.Placement.SlotUsage()!;
        usage.Select(u => (u.NodeId, u.Used, u.Capacity, u.State)).Should().Equal((MasterId, 0, 2, "ready"), ("node-a", 1, 3, "ready"), ("node-d", 0, 3, "testing"));
        usage[1].Devices.Select(d => (d.DeviceId, d.Used, d.Capacity)).Should().Equal(("apple", 1, 3));
        usage[0].Devices.Should().BeEmpty("nothing of this host's is booked");

        cluster.LocalEnabled = false;
        cluster.Placement.SlotUsage()!.Select(u => u.NodeId).Should().Equal(["node-a", "node-d"], "this host encodes no playback chunk while local encoding is off");

        cluster.Running = false;
        cluster.Placement.SlotUsage().Should().BeNull("the media server is off: the dashboard shows nothing of playback");
        cluster.Placement.Release(remote);
    }
}
