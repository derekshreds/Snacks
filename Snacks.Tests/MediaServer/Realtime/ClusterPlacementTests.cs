using System.Diagnostics;
using System.Net;
using FluentAssertions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Extras;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Services.Slots;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using static Snacks.Tests.MediaServer.Realtime.PlacementCluster;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     Chunk placement: the scorer picks the fastest free slot (this host on a tie, then a shared path, then the most free slots),
///     the hard filters keep every incapable or unhealthy node out, the slot ledger has the final word, a producer's chunk length
///     follows its forced-IDR reliability, and what a remote chunk taught placement (failure, busy, refusals) holds exactly as
///     long as it should — a cool-down, until the node's advertisement changes, or ten minutes. Synthetic names only.
/// </summary>
public sealed class ClusterPlacementTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("snacks-placement-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    /// <summary> A master registry whose VideoToolbox H.264 runs 1080p at <paramref name="speed"/>× (its benchmark seed). </summary>
    private PlaybackEncoderRegistry Registry(double speed = 7)
    {
        var env = Snacks.Tests.MediaServer.Realtime.NodePlaybackFakes.VideoToolbox;
        var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(_work, "meta"), _ => Task.FromResult(env));
        registry.UseEnvironment(env);
        registry.RecordSpeed(new SpeedKey(env.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id, "synthetic", "1080-h264", "plain"), speed);
        return registry;
    }

    [Fact]
    public void This_host_takes_a_first_chunk_and_a_node_takes_chunks_once_this_host_is_full()
    {
        var cluster = new PlacementCluster(_work, localCap: 2, encoders: Registry());
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 7)]);
        var open = Open();

        var first = cluster.Place(open, 0, 1, urgent: true).Placement!;
        first.Remote.Should().BeFalse("a 4 s first chunk is 0.6 s here and 0.6 + 1.1 s of overhead on a node");
        var second = cluster.Place(open, 1, 9).Placement!;
        second.Remote.Should().BeTrue("32 s at 7× on an idle node + 1.1 s beats 32 s at 3.5× on this host's shared engine");
        var third = cluster.Place(open, 9, 17).Placement!;
        third.Remote.Should().BeFalse("now both share their engine: equal speed, and this host has no overhead");
        var fourth = cluster.Place(open, 17, 25).Placement!;
        fourth.Remote.Should().BeTrue("this host is at PlaybackLocalMaxConcurrency");
        third = fourth;
        third.NodeId.Should().Be("node-a");
        third.Producer.Should().Be("node-a-host");
        third.DeviceKey.Should().Be("node-a/apple");
        third.ProducerId.Should().Be(ClusterPlaybackProtocol.ProducerId("node-a", "sig-h264_videotoolbox"));
        third.NodeBaseUrl!.ToString().Should().Be("http://127.0.0.1:6990/");

        cluster.Ledger.UsedDeviceSlots(MasterId, "apple", SlotClass.Playback).Should().Be(2, "this host's chunks are booked like a node's");
        cluster.Ledger.UsedDeviceSlots("node-a", "apple", SlotClass.Playback).Should().Be(2);
        cluster.Ledger.UsedDeviceSlots("node-a", "apple", SlotClass.Batch).Should().Be(0);
        cluster.Placement.LocalRunning.Should().Be(2);
        cluster.Placement.Release(first);
        cluster.Placement.Release(first);                         // idempotent
        cluster.Ledger.UsedDeviceSlots(MasterId, "apple", SlotClass.Playback).Should().Be(1);
        cluster.Placement.LocalRunning.Should().Be(1);
        cluster.Placement.Release(third);
        cluster.Placement.Release(second);
        cluster.Ledger.UsedDeviceSlots("node-a", "apple", SlotClass.Playback).Should().Be(0);
    }

    [Fact]
    public void A_pinned_rung_never_leaves_this_host()
    {
        var cluster = new PlacementCluster(_work, localCap: 1, encoders: Registry());
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 50)]);
        var pinned = Pinned();
        cluster.Place(pinned).Placement!.Remote.Should().BeFalse();
        var full = cluster.Place(pinned);
        full.Placement.Should().BeNull("a pinned rung's key names this host's encoder and build: no node may write it");
        full.Full.Should().BeTrue("this host could run it once its slot frees (encode-ahead may be preempted)");
        cluster.Ledger.UsedDeviceSlots("node-a", "apple", SlotClass.Playback).Should().Be(0);
    }

    [Fact]
    public void With_local_encoding_off_only_nodes_run_chunks_and_without_a_node_nothing_can()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        cluster.Place(Open(), 0, 1, urgent: true).Placement!.NodeId.Should().Be("node-a", "even a first chunk goes to a node");
        cluster.Place(Pinned()).Should().Be(new ChunkPlacementResult(null, false), "a pinned rung has no producer at all now");
        cluster.Placement.TranscodeSlots(2).Should().Be(3, "the node's three VideoToolbox slots, none here");

        cluster.Nodes.Remove("node-a");
        cluster.Place(Open()).Should().Be(new ChunkPlacementResult(null, false), "nothing could run it: the scheduler must not preempt for it");
        cluster.Placement.TranscodeSlots(2).Should().Be(0);
        cluster.Placement.MayMix(Rung1080()).Should().BeTrue("with local encoding off every rung is open");
    }

    [Fact]
    public void The_hard_filters_keep_incapable_and_unhealthy_nodes_out()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        bool Places(Action<PlacementCluster> setup, VideoTranscodeSpec? rung = null)
        {
            foreach (var node in cluster.Nodes.Nodes.ToList()) cluster.Nodes.Remove(node.NodeId);
            setup(cluster);
            var placement = cluster.Place(Open(rung)).Placement;
            if (placement != null) cluster.Placement.Release(placement);   // every case starts with free slots
            cluster.Ledger.EnumerateAll().Should().BeEmpty();
            return placement is { Remote: true };
        }
        var hevc = Rung1080(PlaybackEncoders.VideoToolboxHevc);
        var zscale = Rung1080() with { ToneMapper = ToneMapper.Zscale };
        var vtMapped = Rung1080() with { ToneMapper = ToneMapper.VideoToolbox };
        var burnIn = Rung1080() with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } };
        var interlaced = Rung1080() with { Deinterlace = true };

        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)])).Should().BeTrue("the baseline is placeable");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.Libx264)]), hevc).Should().BeFalse("only hevc_videotoolbox makes an HEVC rung");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxHevc)]), hevc).Should().BeTrue();
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxHevc)])).Should().BeFalse("an H.264 rung needs an H.264 encoder");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.Libx264)]), zscale).Should().BeTrue("zscale with software frames serves libx264");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.ToneMappers.Clear()), zscale).Should().BeFalse("not validated on that node");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.Filters.Remove("zscale")), zscale).Should().BeFalse("the filter is gone");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.ToneMappers.Add(new NodePlaybackToneMapper { Mapper = "videotoolbox", HardwareEncoders = ["h264_videotoolbox"] })), vtMapped)
            .Should().BeFalse("a VideoToolbox mapper without software frames never serves libx264 — and the mapper is never substituted");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.ToneMappers.Add(new NodePlaybackToneMapper { Mapper = "videotoolbox", HardwareEncoders = ["h264_videotoolbox"] })), vtMapped)
            .Should().BeTrue();
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.Overlay = false), burnIn).Should().BeFalse("burn-in needs overlay");
        // A VobSub or DVB rung goes only to a node that names its format (an older node refuses its Matroska chunk file as not PGS,
        // which would end the rendition); a PGS rung goes to any node with overlay.
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)]), burnIn).Should().BeTrue("PGS needs no advertised format");
        foreach (var format in new[] { BurnInFormat.VobSub, BurnInFormat.Dvb })
        {
            var image = Rung1080() with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3, Format = format } };
            Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)]), image).Should().BeFalse($"{format}: an older node advertises no formats");
            Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.BurnInFormats = ["pgs"]), image).Should().BeFalse($"{format} not named");
            Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.BurnInFormats = [.. ClusterPlaybackProtocol.BurnInFormats]), image)
                .Should().BeTrue($"{format} named");
            Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => { a.BurnInFormats = [.. ClusterPlaybackProtocol.BurnInFormats]; a.Overlay = false; }), image)
                .Should().BeFalse("burn-in needs overlay");
        }
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.Filters.Remove("bwdif")), interlaced).Should().BeFalse("deinterlacing needs bwdif");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], heartbeat: c.Now - TimeSpan.FromSeconds(31))).Should().BeFalse("a stale heartbeat");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], status: NodeStatus.Unreachable)).Should().BeFalse("unreachable");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], tweak: a => a.State = "testing")).Should().BeFalse("still self-testing");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], compatible: false)).Should().BeFalse("another build");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264, usable: false)])).Should().BeFalse("its self-test failed");
        Places(c => c.AddNode("n", [Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 0)).Should().BeFalse("no playback slot on that device");
        Places(c => c.AddNode(MasterId, [Encoder(PlaybackEncoders.VideoToolboxH264)])).Should().BeFalse("never this master itself");
    }

    [Fact]
    public void An_unreliable_producer_gets_one_segment_chunks_and_a_runtime_miss_downgrades_only_that_producer()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, reliable: false, speed: 20)]);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 10)]);
        var b = cluster.Place(Open(), 0, 8).Placement!;
        b.NodeId.Should().Be("node-b", "node-a is faster, but would need 8 one-segment chunks, each paying its overhead");
        b.MaxSegments.Should().Be(NodeChunkLimits.MaxSegmentsPerChunk);
        var a = cluster.Place(Open(), 8, 9, urgent: true).Placement!;
        a.NodeId.Should().Be("node-a", "for one segment the faster producer wins");
        a.MaxSegments.Should().Be(1, "its forced IDRs are not reliable");
        cluster.Placement.Downgrade(b);
        cluster.Placement.Release(a);
        cluster.Placement.Release(b);
        cluster.Nodes.Remove("node-a");
        cluster.Place(Open(), 0, 8).Placement!.MaxSegments.Should().Be(1, "a runtime MissingSyncSample downgrades that (node, signature) on this master");

        var local = new PlacementCluster(_work, encoders: Registry());
        local.Place(Open()).Placement!.MaxSegments.Should().BeNull("this host's reliable encoder keeps the ordinary chunk sizing");
    }

    [Fact]
    public void The_ledger_is_the_final_word_on_a_free_slot()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20)], slots: 1);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 5)], slots: 1);
        var a = cluster.Place(Open()).Placement!;
        a.NodeId.Should().Be("node-a");
        var b = cluster.Place(Open()).Placement!;
        b.NodeId.Should().Be("node-b", "node-a's one slot is taken");
        cluster.Place(Open()).Should().Be(new ChunkPlacementResult(null, true), "every capable slot is busy");
        cluster.Placement.Release(a);
        cluster.Place(Open()).Placement!.NodeId.Should().Be("node-a");

        // A row the ledger already holds elsewhere (another master path booked it): placement never double-books.
        cluster.Ledger.TryReserve("node-b", "apple", "mc_AAAAAAAAAAAAAAAAAAAAAA", "x", SlotClass.Playback).Should().BeFalse("node-b is full");
    }

    [Fact]
    public void A_node_given_up_as_stalled_cools_15_s_then_30_s_when_it_stalls_again_within_2_minutes_and_a_failed_node_still_30_s()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20)]);
        var placement = cluster.Place(Open()).Placement!;
        cluster.Placement.Release(placement);
        var defaults = new ClusterChunkPlacementOptions();
        defaults.StallCooldown.Should().Be(TimeSpan.FromSeconds(15));
        defaults.StallRepeatWindow.Should().Be(TimeSpan.FromMinutes(2));

        cluster.Placement.Report(placement, RemoteChunkVerdict.Stalled);
        cluster.Now += TimeSpan.FromSeconds(14.9);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue("15 s on the options' clock");
        cluster.Now += TimeSpan.FromSeconds(0.2);
        cluster.Placement.CoolingDown("node-a").Should().BeFalse();

        cluster.Now += TimeSpan.FromSeconds(60);                                // 75 s after the first: within 2 minutes
        cluster.Placement.Report(placement, RemoteChunkVerdict.Stalled);
        cluster.Now += TimeSpan.FromSeconds(29.9);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue("given up again within 2 minutes: the node cool-down, 30 s");
        cluster.Now += TimeSpan.FromSeconds(0.2);
        cluster.Placement.CoolingDown("node-a").Should().BeFalse();

        cluster.Now += TimeSpan.FromSeconds(121);                               // more than 2 minutes after the last
        cluster.Placement.Report(placement, RemoteChunkVerdict.Stalled);
        cluster.Now += TimeSpan.FromSeconds(14.9);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        cluster.Now += TimeSpan.FromSeconds(0.2);
        cluster.Placement.CoolingDown("node-a").Should().BeFalse("15 s again: the last stall was more than 2 minutes before");

        cluster.Placement.Report(placement, RemoteChunkVerdict.NodeFailed);
        cluster.Now += TimeSpan.FromSeconds(29.9);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue("a failed node still cools 30 s");
        cluster.Now += TimeSpan.FromSeconds(0.2);
        cluster.Placement.CoolingDown("node-a").Should().BeFalse();

        cluster.Placement.Report(placement, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.Report(placement, RemoteChunkVerdict.Stalled);
        cluster.Now += TimeSpan.FromSeconds(29.9);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue("a stall never shortens a longer cool-down under way");
    }

    [Fact]
    public void A_free_producer_is_TryPlaces_own_free_slot_test_without_a_reservation_and_never_on_the_node_left_out()
    {
        var cluster = new PlacementCluster(_work, localCap: 1, encoders: Registry());
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20)], slots: 1);
        ChunkPlacementRequest Request(RenditionDescriptor? rendition = null) => new(ChunkWork.NewId(), rendition ?? Open(), 0, 2, true, "1080-h264-sdr", 1);
        bool Free(string? leftOut) => cluster.Placement.HasFreeProducer(Request(), leftOut);
        int Rows() => cluster.Ledger.EnumerateAll().Count(r => r.Class == SlotClass.Playback);

        Free(null).Should().BeTrue("this host and the node are free");
        Free("node-a").Should().BeTrue("this host is free");
        Rows().Should().Be(0, "asking reserves nothing");
        cluster.Placement.TryPlaceCalls.Should().Be(0, "and is not a placement");

        var local = cluster.Placement.TryPlace(Request()).Placement!;
        local.Remote.Should().BeFalse("this host takes the first chunk");
        Free(null).Should().BeTrue("the node is free");
        Free("node-a").Should().BeFalse("this host is full and the node is left out");

        var node = cluster.Placement.TryPlace(Request()).Placement!;
        node.NodeId.Should().Be("node-a");
        Free(null).Should().BeFalse("every slot is taken");
        Rows().Should().Be(2);

        cluster.Placement.Release(node);
        cluster.Placement.Report(node, RemoteChunkVerdict.Stalled);
        Free(null).Should().BeFalse("a cooling node takes nothing and this host is full");
        cluster.Placement.Release(local);
        Free("node-a").Should().BeTrue("this host's slot is free again");
        cluster.LocalEnabled = false;
        Free(null).Should().BeFalse("local encoding is off and the node cools");

        cluster.Now += TimeSpan.FromSeconds(16);
        cluster.Heartbeat("node-a");
        Free(null).Should().BeTrue("the node is back");
        Free("node-a").Should().BeFalse();
        cluster.Placement.HasFreeProducer(Request(Pinned()), null).Should().BeFalse("a pinned rung is never made on a node");
        cluster.Placement.HasFreeProducer(Request() with { End = 0 }, null).Should().BeFalse("an empty range");
        Rows().Should().Be(0);
    }

    [Fact]
    public void A_failed_node_cools_down_a_busy_device_briefly_and_refusals_hold_until_its_advertisement_changes()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20), Encoder(PlaybackEncoders.Libx264, speed: 3)]);
        ChunkPlacement Take(VideoTranscodeSpec? rung = null)
        {
            var placement = cluster.Place(Open(rung)).Placement;
            if (placement != null) cluster.Placement.Release(placement);
            return placement!;
        }
        var vt = Take();
        vt.Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264);

        cluster.Placement.Report(vt, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        cluster.Place(Open()).Placement.Should().BeNull("the node failed a chunk: 30 s without new work");
        cluster.Placement.TranscodeSlots(2).Should().Be(0, "a cooling node offers no slots");
        cluster.Now += TimeSpan.FromSeconds(31);
        cluster.Heartbeat("node-a");
        Take().NodeId.Should().Be("node-a");

        cluster.Placement.Report(vt, RemoteChunkVerdict.Busy);
        Take().Encoder.Should().Be(PlaybackEncoders.Libx264, "only the busy device (node-a/apple) waits");
        cluster.Now += TimeSpan.FromSeconds(3);
        Take().Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264);

        cluster.Placement.Report(vt, RemoteChunkVerdict.SignatureGone);
        Take().Encoder.Should().Be(PlaybackEncoders.Libx264, "that signature is gone until the node advertises anew");
        cluster.Placement.Report(Take(), RemoteChunkVerdict.Unsupported, rung: Rung1080());
        cluster.Place(Open()).Placement.Should().BeNull("both producers are out for this plain rung");
        Take(Rung1080() with { ToneMapper = ToneMapper.Zscale })!.Encoder.Should().Be(PlaybackEncoders.Libx264, "unsupported is per pipeline");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20), Encoder(PlaybackEncoders.Libx264, speed: 3)],
                        tweak: a => a.TestedAt = new DateTime(2026, 10, 31, 21, 0, 0, DateTimeKind.Utc));
        Take().Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264, "a new advertisement retries what refusals ruled out");

        cluster.Placement.Report(vt, RemoteChunkVerdict.Incompatible);
        cluster.Place(Open()).Placement.Should().BeNull("another build: never until it advertises anew");
        cluster.Now += TimeSpan.FromHours(1);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20)], tweak: a => a.TestedAt = new DateTime(2026, 10, 31, 21, 0, 0, DateTimeKind.Utc));
        cluster.Place(Open()).Placement.Should().BeNull("the same advertisement, an hour later: still out");
    }

    [Fact]
    public void A_source_route_that_fails_is_given_up_for_that_node_only()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        var token = cluster.Place(Open()).Placement!;
        token.SharedPath.Should().BeFalse("shared storage is off on this master");
        cluster.Placement.Release(token);
        cluster.Placement.Report(token, RemoteChunkVerdict.SourceUnavailable);
        cluster.Place(Open()).Placement.Should().BeNull("without shared storage, the token route was its only way to the source");

        var shared = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        var config = shared.Host.Config;
        config.SharedStorageEnabled = true;
        shared.Host.Apply(config);
        shared.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        var placed = shared.Place(Open()).Placement!;
        placed.SharedPath.Should().BeTrue("the node may read the master's path");
        shared.Placement.Release(placed);
        shared.Placement.Report(placed, RemoteChunkVerdict.SourceUnavailable);
        var fallback = shared.Place(Open()).Placement!;
        fallback.SharedPath.Should().BeFalse("its mount failed: a token from now on");
    }

    [Fact]
    public void The_fastest_expected_completion_wins_with_sharing_and_overhead_counted()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-fast", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 9)]);
        cluster.AddNode("node-slow", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 4)]);
        var first = cluster.Place(Open(), 0, 8).Placement!;
        first.NodeId.Should().Be("node-fast", "32 s at 9× + overhead beats 32 s at 4×");
        cluster.Place(Open(), 8, 16).Placement!.NodeId.Should().Be("node-fast", "9 / 2 = 4.5× still beats 4×");
        cluster.Place(Open(), 16, 24).Placement!.NodeId.Should().Be("node-slow", "9 / 3 = 3× now loses to 4× alone");

        var even = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        even.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 8)]);
        even.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 8)]);
        var a = even.Place(Open(), 0, 1).Placement!;
        a.NodeId.Should().Be("node-a", "equal scores: the most free slots, then node order");
        even.Placement.Release(a);
        even.Placement.Report(a, RemoteChunkVerdict.Delivered, overheadSeconds: 6);
        even.Place(Open(), 0, 1).Placement!.NodeId.Should().Be("node-b", "node-a's measured overhead (EWMA) now costs it the tie");
    }

    [Fact]
    public void Transcode_slots_count_this_host_and_every_ready_node()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry());
        cluster.Placement.TranscodeSlots(2).Should().Be(2);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264), Encoder(PlaybackEncoders.VideoToolboxHevc)], slots: 3);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.Libx264)], slots: 1);
        cluster.AddNode("node-stale", [Encoder(PlaybackEncoders.Libx264)], heartbeat: cluster.Now - TimeSpan.FromMinutes(5));
        cluster.Placement.TranscodeSlots(2).Should().Be(2 + 3 + 1, "VideoToolbox's two encoders share one device; stale nodes count nothing");
    }

    [Fact]
    public void The_session_layer_opens_a_rung_only_when_a_node_could_make_it_and_admission_sees_every_device()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry());
        var rung = Rung1080();
        cluster.Placement.MayMix(rung).Should().BeFalse("no node: the pinned key and its cache stay");
        cluster.Placement.DevicesFor(rung, "1080-h264-sdr").Should().Equal(new Snacks.MediaServer.Playback.Sessions.AdmissionDevice("videotoolbox", 7));
        cluster.Placement.NodesFor(rung).Should().BeEmpty();

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 6)]);
        cluster.Placement.MayMix(rung).Should().BeTrue();
        cluster.Placement.MayMix(Rung1080(PlaybackEncoders.VideoToolboxHevc)).Should().BeFalse("no node makes HEVC");
        cluster.Placement.NodesFor(rung).Should().Equal([ClusterPlaybackProtocol.NodeLabel("node-a")], "players see an opaque label");
        cluster.Placement.NodesFor(rung).Single().Should().MatchRegex("^node-[0-9a-f]{8}$").And.NotContain("host");
        cluster.Placement.NodeNamesFor(rung).Should().Equal(["node-a-host"], "the admin view keeps the host name");
        var devices = cluster.Placement.DevicesFor(rung, "1080-h264-sdr");
        devices.Select(d => (d.Key, d.Remote, d.SourceEgress)).Should().Equal(("videotoolbox", false, false), ("node-a/apple", true, true));
        devices[1].Speed.Should().BeApproximately(6, 1e-9, "the node's advertised seed until a chunk is measured there");

        cluster.LocalEnabled = false;
        cluster.Placement.DevicesFor(rung, "1080-h264-sdr").Select(d => d.Key).Should().Equal("node-a/apple");
    }

    [Fact]
    public void This_hosts_device_is_booked_once_hardware_detection_knows_it()
    {
        var cluster = new PlacementCluster(_work, localCap: 2, encoders: Registry());
        cluster.Host.Devices.Clear();
        var unbooked = cluster.Place(Open()).Placement!;
        unbooked.Remote.Should().BeFalse();
        cluster.Ledger.UsedDeviceSlots(MasterId, "apple", SlotClass.Playback).Should().Be(0, "an unknown device runs unbooked, as a single host always did");
        cluster.Placement.LocalRunning.Should().Be(1);
        cluster.Place(Open()).Placement.Should().NotBeNull();
        cluster.Place(Open()).Placement.Should().BeNull("PlaybackLocalMaxConcurrency still bounds it");
    }
    /******************************************************************
     *  Tie-breaks, lost nodes and heartbeat freshness
     ******************************************************************/

    [Fact]
    public void On_equal_scores_this_host_wins_then_a_shared_path_then_the_most_free_slots()
    {
        var cluster = new PlacementCluster(_work, localCap: 2, encoders: Registry(7), options: new ClusterChunkPlacementOptions { TokenSourceOverheadSeconds = 0 });
        var config = cluster.Host.Config;
        config.SharedStorageEnabled = true;
        cluster.Host.Apply(config);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 7)]);
        var open = Open();

        // A fast shared-path node: its measured overhead clamps to 0, so its score equals this host's for the same speed.
        cluster.LocalEnabled = false;
        var probe = cluster.Place(open, 0, 1).Placement!;
        probe.Remote.Should().BeTrue();
        cluster.Placement.Report(probe, RemoteChunkVerdict.Delivered, overheadSeconds: -0.4);
        cluster.Placement.Release(probe);
        cluster.LocalEnabled = true;
        var tie = cluster.Place(open, 1, 9).Placement!;
        tie.Remote.Should().BeFalse("equal expected completion: this host first (no network, no node to lose)");
        cluster.Placement.Release(tie);

        // Two nodes with equal scores (both overheads measured 0, no token surcharge here): shared storage before a media-source
        // token — the shared node is the later one in node order, so only the rule can pick it.
        cluster.LocalEnabled = false;
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 7)]);
        cluster.Placement.Report(new ChunkPlacement { NodeId = "node-b", Producer = "node-b-host", Encoder = PlaybackEncoders.VideoToolboxH264, DeviceKey = "node-b/apple" },
                                 RemoteChunkVerdict.Delivered, overheadSeconds: -1);
        cluster.Host.NoSharedStorage.Add("node-a");
        var shared = cluster.Place(open, 1, 9).Placement!;
        shared.NodeId.Should().Be("node-b", "equal scores: a shared path before a token");
        shared.SharedPath.Should().BeTrue();
        cluster.Placement.Release(shared);

        // Equal scores on shared storage: the node with the most free slots (again the later one in node order).
        cluster.Host.NoSharedStorage.Clear();
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 7)], slots: 5);
        cluster.Place(open, 1, 9).Placement!.NodeId.Should().Be("node-b", "5 free slots beat 3");
    }

    [Fact]
    public void A_rung_opens_when_the_cluster_is_configured_to_help_whatever_its_state_of_the_moment()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry());
        var rung = Rung1080();
        cluster.Placement.MayMix(rung).Should().BeFalse("no node");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, usable: false)], tweak: a => a.State = "testing");
        cluster.Placement.MayMix(rung).Should().BeTrue("a node still self-testing an H.264 encoder: the open key from the start");
        cluster.Placement.MayMix(Rung1080(PlaybackEncoders.VideoToolboxHevc)).Should().BeFalse("it offers no HEVC encoder");
        cluster.Placement.NodesFor(rung).Should().BeEmpty("nothing is placed on it yet");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], heartbeat: cluster.Now - TimeSpan.FromMinutes(3));
        cluster.Placement.MayMix(rung).Should().BeTrue("a ready node whose heartbeat is late (a restart, a brief outage)");
        cluster.Placement.DevicesFor(rung, "1080-h264-sdr").Should().ContainSingle("admission counts only what placement could use now");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], status: NodeStatus.Unreachable);
        cluster.Placement.MayMix(rung).Should().BeTrue();
        var placement = cluster.Place(Open(), 1, 9);
        placement.Placement!.Remote.Should().BeFalse("it is not placed on while unreachable");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        cluster.Placement.Report(new ChunkPlacement { NodeId = "node-a", Producer = "node-a-host", Encoder = PlaybackEncoders.VideoToolboxH264, DeviceKey = "node-a/apple" },
                                 RemoteChunkVerdict.NodeFailed);
        cluster.Placement.MayMix(rung).Should().BeTrue("a cool-down is a moment, not the cluster's configuration");

        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, usable: false)], tweak: a => a.State = "failed");
        cluster.Placement.MayMix(rung).Should().BeFalse("a node whose self-tests found nothing usable cannot help");
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], compatible: false);
        cluster.Placement.MayMix(rung).Should().BeFalse("another Snacks build never gets chunks");
        cluster.LocalEnabled = false;
        cluster.Placement.MayMix(rung).Should().BeTrue("local encoding off: every rung is open");
    }

    [Fact]
    public void A_lost_node_cancels_its_running_chunks_and_cools_down()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry());
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        var running = cluster.Placement.NodeLossToken("node-a");
        var other = cluster.Placement.NodeLossToken("node-b");
        running.IsCancellationRequested.Should().BeFalse();

        cluster.Nodes.RaiseLost("node-a");

        running.IsCancellationRequested.Should().BeTrue("the chunks running there are given up");
        other.IsCancellationRequested.Should().BeFalse();
        cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        cluster.Placement.NodeLossToken("node-a").IsCancellationRequested.Should().BeFalse("later chunks get a fresh token");
        cluster.Now += TimeSpan.FromSeconds(31);
        cluster.Heartbeat("node-a");
        cluster.Placement.CoolingDown("node-a").Should().BeFalse();
    }

    [Fact]
    public void The_cluster_heartbeat_interval_sets_how_fresh_a_nodes_heartbeat_must_be()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry());
        cluster.LocalEnabled = false;
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], heartbeat: cluster.Now - TimeSpan.FromSeconds(25));
        cluster.Place(Open()).Placement.Should().NotBeNull("25 s is within 3 × the default 10 s interval");
        var config = cluster.Host.Config;
        config.HeartbeatIntervalSeconds = 5;
        cluster.Host.Apply(config);
        cluster.Place(Open()).Placement.Should().BeNull("with a 5 s interval a node silent for 25 s is stale (3 × 5 s, at least 15 s)");
    }
    /******************************************************************
     *  Transient lessons expire
     ******************************************************************/

    [Fact]
    public void A_node_kept_off_the_token_route_for_its_address_says_which_address_it_read_from_on_its_card()
    {
        // The master's media-source route saw the node's reads come from another address than the one it is registered at; the
        // node then refused the chunk (its pre-flight got 404) and is excluded from the token route.
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 3);
        cluster.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 3);
        cluster.Placement.SourceMismatches = id => id == "node-a" ? new MediaSourceMismatch("192.0.2.20", ["192.0.2.10"], cluster.Now) : null;
        cluster.Placement.SlotUsage()!.Single(u => u.NodeId == "node-a").Detail.Should().BeNull("not kept off the route (yet): nothing to add");

        var token = cluster.Place(Open()).Placement!;
        cluster.Placement.Release(token);
        var refused = token.NodeId == "node-a" ? token : null;
        while (refused == null)
        {
            var next = cluster.Place(Open()).Placement!;
            cluster.Placement.Release(next);
            if (next.NodeId == "node-a") refused = next;
            else cluster.Placement.Report(next, RemoteChunkVerdict.Busy);
        }
        cluster.Placement.Report(refused, RemoteChunkVerdict.SourceUnavailable);
        var usage = cluster.Placement.SlotUsage()!;
        usage.Single(u => u.NodeId == "node-a").Should().Match<NodePlaybackSlotUsage>(u => u.State == "excluded"
            && u.Detail == "media source refused: connected from 192.0.2.20, registered as 192.0.2.10");
        usage.Single(u => u.NodeId == "node-b").Detail.Should().BeNull("no refusal of its own");
        System.Text.Json.JsonSerializer.Serialize(usage.Single(u => u.NodeId == "node-b")).Should().NotContain("Detail", "omitted when there is nothing to add");

        cluster.Now += TimeSpan.FromMinutes(11);
        cluster.Heartbeat("node-a");
        cluster.Placement.SlotUsage()!.Single(u => u.NodeId == "node-a").Detail.Should().BeNull("back on the route after ten minutes");
    }

    [Fact]
    public void A_source_route_refused_once_is_retried_after_ten_minutes_and_the_node_shows_excluded_meanwhile()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)], slots: 3);
        cluster.Placement.TranscodeSlots(1).Should().Be(3);
        var token = cluster.Place(Open()).Placement!;
        cluster.Placement.Release(token);
        cluster.Placement.Report(token, RemoteChunkVerdict.SourceUnavailable);   // e.g. one pre-flight HEAD that timed out on a busy master

        cluster.Place(Open()).Placement.Should().BeNull("its only route to the source is out");
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("excluded", "the admin view says why it gets no chunk");
        cluster.Placement.TranscodeSlots(1).Should().Be(0, "a node placement would not use offers the scheduler and admission no slot");
        cluster.Placement.SlotUsage()!.Single(u => u.NodeId == "node-a").State.Should().Be("excluded", "the dashboard's PLAYBACK line too");
        for (var minute = 1; minute <= 9; minute++)
        {
            cluster.Now += TimeSpan.FromMinutes(1);
            cluster.Heartbeat("node-a");                                            // healthy heartbeats, the same advertisement
        }
        cluster.Place(Open()).Placement.Should().BeNull("still within its 10 min");

        cluster.Now += TimeSpan.FromMinutes(2);
        cluster.Heartbeat("node-a");
        var again = cluster.Place(Open()).Placement;
        again.Should().NotBeNull("one blip must not keep a token-only node out until it restarts");
        again!.SharedPath.Should().BeFalse();
        cluster.Placement.Release(again);
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("ready");
        cluster.Placement.TranscodeSlots(1).Should().Be(3);

        // A second refusal starts a new period.
        cluster.Placement.Report(again, RemoteChunkVerdict.SourceUnavailable);
        cluster.Now += TimeSpan.FromMinutes(5);
        cluster.Heartbeat("node-a");
        cluster.Place(Open()).Placement.Should().BeNull();
    }

    [Fact]
    public void A_shared_path_refused_once_falls_back_to_a_token_and_is_used_again_after_ten_minutes()
    {
        // A shared-storage node whose mount failed once (SourceUnavailable on a SharedPath placement) reads by token meanwhile,
        // and after the transient period of healthy heartbeats it reads the master's path again — one blip must not cost it
        // shared storage until it restarts.
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        var config = cluster.Host.Config;
        config.SharedStorageEnabled = true;
        cluster.Host.Apply(config);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        ChunkPlacement Take()
        {
            var placement = cluster.Place(Open()).Placement;
            placement.Should().NotBeNull("a token is always another way to the source");
            cluster.Placement.Release(placement!);
            return placement!;
        }
        var shared = Take();
        shared.SharedPath.Should().BeTrue();
        cluster.Placement.Report(shared, RemoteChunkVerdict.SourceUnavailable);
        Take().SharedPath.Should().BeFalse("its mount failed: a token from now on");
        for (var minute = 1; minute <= 9; minute++)
        {
            cluster.Now += TimeSpan.FromMinutes(1);
            cluster.Heartbeat("node-a");
        }
        Take().SharedPath.Should().BeFalse("still within its 10 min");
        cluster.Now += TimeSpan.FromMinutes(2);
        cluster.Heartbeat("node-a");
        Take().SharedPath.Should().BeTrue("after 11 min of healthy heartbeats the shared path is used again");
    }

    [Fact]
    public void A_second_refusal_within_a_running_period_renews_it()
    {
        // A token-only node refused at minute 0 and again at minute 5 (a probe that got through meanwhile, e.g. from another
        // session) stays out for 10 min from the second refusal: still out at minute 12, placed at minute 16.
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        var token = cluster.Place(Open()).Placement!;
        cluster.Placement.Release(token);
        token.SharedPath.Should().BeFalse();
        var start = cluster.Now;
        void At(int minute)
        {
            while (cluster.Now < start + TimeSpan.FromMinutes(minute))
            {
                cluster.Now += TimeSpan.FromMinutes(1);
                cluster.Heartbeat("node-a");
            }
        }

        cluster.Placement.Report(token, RemoteChunkVerdict.SourceUnavailable);   // minute 0
        At(5);
        cluster.Place(Open()).Placement.Should().BeNull("within the first period");
        cluster.Placement.Report(token, RemoteChunkVerdict.SourceUnavailable);   // minute 5: renews the period to minute 15
        At(12);
        cluster.Place(Open()).Placement.Should().BeNull("10 min from the second refusal have not passed (the first period alone would have ended at minute 10)");
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("excluded");
        At(16);
        var again = cluster.Place(Open()).Placement;
        again.Should().NotBeNull("the renewed period ended at minute 15");
        cluster.Placement.Release(again!);
    }

    [Fact]
    public void Lessons_that_cannot_pass_still_hold_while_the_advertisement_lasts_and_a_passing_one_never_shortens_them()
    {
        var cluster = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20), Encoder(PlaybackEncoders.Libx264, speed: 3)], slots: 2);
        ChunkPlacement Take()
        {
            var placement = cluster.Place(Open()).Placement;
            if (placement != null) cluster.Placement.Release(placement);
            return placement!;
        }
        void Hours(int hours)
        {
            for (var i = 0; i < hours * 6; i++)
            {
                cluster.Now += TimeSpan.FromMinutes(10);
                cluster.Heartbeat("node-a");
            }
        }

        // A missed forced IDR on a one-segment chunk: that producer is off this rung kind for 10 min; the node stays ready.
        var vt = Take();
        vt.Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264);
        cluster.Placement.Report(vt, RemoteChunkVerdict.MissedForcedIdr, rung: Rung1080());
        Take().Encoder.Should().Be(PlaybackEncoders.Libx264, "the other producer still makes the rung");
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("ready", "one rung kind is out, not the node");
        cluster.Now += TimeSpan.FromMinutes(11);
        cluster.Heartbeat("node-a");
        Take().Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264, "the missed-IDR lesson expired");

        // A producer whose init does not declare the rung: until the node advertises anew, and a later passing lesson on the same
        // key does not shorten it.
        cluster.Placement.Report(vt, RemoteChunkVerdict.Unsupported, rung: Rung1080());
        cluster.Placement.Report(vt, RemoteChunkVerdict.MissedForcedIdr, rung: Rung1080());
        Hours(2);
        Take().Encoder.Should().Be(PlaybackEncoders.Libx264, "unsupported holds for the advertisement's life");

        // One signature gone: its device offers no slot; the node stays ready with the other.
        cluster.Placement.TranscodeSlots(1).Should().Be(4, "two devices, two slots each (a rung kind kept off counts: slots have no rung)");
        cluster.Placement.Report(vt, RemoteChunkVerdict.SignatureGone);
        cluster.Placement.TranscodeSlots(1).Should().Be(2, "the VideoToolbox device's only encoder signature is gone");
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("ready");

        // Every signature gone: the node is out, shows it, and offers no slot — for hours.
        cluster.Placement.Report(Take(), RemoteChunkVerdict.SignatureGone);
        Hours(2);
        cluster.Place(Open()).Placement.Should().BeNull();
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("excluded");
        cluster.Placement.TranscodeSlots(1).Should().Be(0);

        // Another build (409 incompatible): out, for hours.
        var other = new PlacementCluster(_work, encoders: Registry()) { LocalEnabled = false };
        other.AddNode("node-b", [Encoder(PlaybackEncoders.VideoToolboxH264)]);
        var placed = other.Place(Open()).Placement!;
        other.Placement.Release(placed);
        other.Placement.Report(placed, RemoteChunkVerdict.Incompatible);
        other.Now += TimeSpan.FromHours(3);
        other.Heartbeat("node-b");
        other.Place(Open()).Placement.Should().BeNull();
        other.Placement.Describe().Nodes.Single().State.Should().Be("excluded");

        // A new advertisement retries everything.
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.VideoToolboxH264, speed: 20), Encoder(PlaybackEncoders.Libx264, speed: 3)], slots: 2,
                        tweak: a => a.TestedAt = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc));
        Take().Encoder.Should().Be(PlaybackEncoders.VideoToolboxH264);
        cluster.Placement.Describe().Nodes.Single().State.Should().Be("ready");
    }

    // Placement decisions: a cool-down ends when a node restarts or comes back, a restarting node that lists no encoder yet is
    // waited for, and a batch-busy cpu device scores slower.
    [Fact]
    public void A_victim_frees_a_slot_only_on_a_device_of_a_producer_that_could_make_the_rung()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "canfree"), localCap: 1);
        cluster.AddNode("node-h", [Encoder(PlaybackEncoders.VideoToolboxHevc)], slots: 1);
        cluster.AddNode("node-s", [Encoder(PlaybackEncoders.Libx264)], slots: 1);
        var hevc = Open(Rung1080(PlaybackEncoders.VideoToolboxHevc));
        ChunkPlacement On(string node, string device) => new() { NodeId = node, Encoder = "x", DeviceKey = node + "/" + device, ClusterDevice = device };
        var local = new ChunkPlacement { Encoder = PlaybackEncoders.Libx264, DeviceKey = "cpu", ClusterDevice = "cpu" };

        cluster.Placement.CanFree(hevc, On("node-h", "apple")).Should().BeTrue();
        cluster.Placement.CanFree(hevc, On("node-s", "cpu")).Should().BeFalse("libx264 does not make HEVC");
        cluster.Placement.CanFree(hevc, local).Should().BeTrue("this host encodes playback");
        cluster.Placement.CanFree(Pinned(Rung1080(PlaybackEncoders.VideoToolboxHevc)), On("node-h", "apple")).Should().BeFalse("only this host writes a pinned rung");
        cluster.Placement.Report(On("node-h", "apple"), RemoteChunkVerdict.NodeFailed);
        cluster.Placement.CanFree(hevc, On("node-h", "apple")).Should().BeFalse("a cooling node takes no chunk: stopping its work frees nothing");
        cluster.LocalEnabled = false;
        cluster.Placement.CanFree(hevc, local).Should().BeFalse();
    }

    [Fact]
    public void A_master_without_HEVC_offers_it_only_while_local_encoding_is_off_and_a_ready_node_makes_it()
    {
        // A Linux master: the session layer plans HEVC from this host's capabilities; a master without an HEVC
        // encoder may plan it only when a ready node makes it and this host never runs it (local encoding off).
        var cluster = new PlacementCluster(Path.Combine(_work, "hevc-remote"), localCap: 1) { LocalEnabled = false };
        cluster.Placement.RemoteHevcEncoder().Should().BeNull("no node");
        cluster.AddNode("node-s", [Encoder(PlaybackEncoders.Libx264)]);
        cluster.Placement.RemoteHevcEncoder().Should().BeNull("libx264 makes no HEVC");
        cluster.AddNode("node-h", [Encoder(PlaybackEncoders.VideoToolboxHevc)]);
        cluster.Placement.RemoteHevcEncoder().Should().Be(PlaybackEncoders.VideoToolboxHevc);
        cluster.LocalEnabled = true;
        cluster.Placement.RemoteHevcEncoder().Should().BeNull("this host would be handed an encoder it does not have");
        cluster.LocalEnabled = false;
        cluster.Placement.Report(new ChunkPlacement { NodeId = "node-h", Encoder = "x", DeviceKey = "node-h/apple", ClusterDevice = "apple" }, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.RemoteHevcEncoder().Should().BeNull("a cooling node makes nothing now");
    }

    [Fact]
    public void A_restarting_node_that_lists_no_encoder_yet_is_waited_for_until_its_self_test_should_be_over()
    {
        // The master sees a restarting node as "testing, encoders []" for its environment probe (1.4 s to
        // 11.2 s live), so without a carve-out every request would be answered no_encoder at once. Such a node counts
        // as pending for every rung for UnlistedTestingGrace (30 s) from the first sight of that advertisement, then stops counting.
        var cluster = new PlacementCluster(Path.Combine(_work, "restarting"), localCap: 1) { LocalEnabled = false };
        var t0 = cluster.Now;
        cluster.AddNode("node-s", [], tweak: a => { a.State = NodePlaybackStates.Testing; a.TestedAt = t0; });
        var h264 = Open(EngineTestSupport.Rung());
        var hevc = Open(Rung1080(PlaybackEncoders.VideoToolboxHevc));
        cluster.Placement.ProducerPending(h264).Should().BeTrue("its encoders are not listed yet: any family may come");
        cluster.Placement.ProducerPending(hevc).Should().BeTrue();
        cluster.Now = t0.AddSeconds(29);
        cluster.Placement.ProducerPending(h264).Should().BeTrue("within the self-test budget and a heartbeat");
        cluster.Now = t0.AddSeconds(31);
        cluster.Placement.ProducerPending(h264).Should().BeFalse("a node stuck testing with no encoder is no longer waited for");

        // Its next life (a new test time) is waited for again; once it lists encoders, only their families are.
        cluster.AddNode("node-s", [], tweak: a => { a.State = NodePlaybackStates.Testing; a.TestedAt = cluster.Now; });
        cluster.Placement.ProducerPending(h264).Should().BeTrue("a new advertisement");
        cluster.AddNode("node-s", [Encoder(PlaybackEncoders.Libx264)], tweak: a => { a.State = NodePlaybackStates.Testing; a.TestedAt = cluster.Now; });
        cluster.Placement.ProducerPending(h264).Should().BeTrue();
        cluster.Placement.ProducerPending(hevc).Should().BeFalse("it tests libx264 only");
    }

    /******************************************************************
     *  A cool-down ends with a new life or a return
     ******************************************************************/

    [Fact]
    public void A_restarted_node_does_not_wait_out_the_cool_down_of_its_previous_life()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "cool-down"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)]);
        var rung = Rung1080(PlaybackEncoders.Libx264);
        var first = cluster.Place(Open(rung));
        cluster.Placement.Report(first.Placement!, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.Release(first.Placement!);
        var t0 = cluster.Now;

        // Restart: self-testing first, then ready with a new test time; fresh heartbeats.
        cluster.Now = t0.AddSeconds(3);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)], tweak: a => { a.State = NodePlaybackStates.Testing; a.TestedAt = cluster.Now; });
        cluster.Place(Open(rung)).Placement.Should().BeNull("still self-testing");
        cluster.Now = t0.AddSeconds(13);
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)], tweak: a => a.TestedAt = cluster.Now);
        cluster.Placement.CoolingDown("node-a").Should().BeFalse("its new advertisement ends its previous life's cool-down");
        var placed = cluster.Place(Open(rung));
        placed.Placement.Should().NotBeNull("placed at t0 + 13 s, not t0 + 31 s");
        cluster.Placement.Release(placed.Placement!);
    }

    [Fact]
    public void A_node_that_keeps_heartbeating_after_failing_a_chunk_still_cools_down()
    {
        // A node whose heartbeat answers but whose chunks stall must not get a chunk (and cost a stall) every heartbeat.
        var cluster = new PlacementCluster(Path.Combine(_work, "cool-down-heartbeat"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)]);
        var rung = Rung1080(PlaybackEncoders.Libx264);
        var first = cluster.Place(Open(rung));
        cluster.Placement.Report(first.Placement!, RemoteChunkVerdict.NodeFailed);
        cluster.Placement.Release(first.Placement!);
        var t0 = cluster.Now;
        for (var s = 10; s <= 20; s += 10)
        {
            cluster.Now = t0.AddSeconds(s);
            cluster.Heartbeat("node-a");
            cluster.Placement.CoolingDown("node-a").Should().BeTrue($"still cooling at t0 + {s} s");
            cluster.Place(Open(rung)).Placement.Should().BeNull();
        }
        cluster.Now = t0.AddSeconds(31);
        cluster.Heartbeat("node-a");
        var later = cluster.Place(Open(rung));
        later.Placement.Should().NotBeNull();
        cluster.Placement.Release(later.Placement!);
    }

    [Fact]
    public void A_lost_node_that_is_back_takes_chunks_at_once()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "cool-down-back"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-a", [Encoder(PlaybackEncoders.Libx264)]);
        var rung = Rung1080(PlaybackEncoders.Libx264);
        cluster.Nodes.RaiseLost("node-a");
        cluster.Placement.CoolingDown("node-a").Should().BeTrue();
        cluster.Now = cluster.Now.AddSeconds(4);
        cluster.Heartbeat("node-a");
        cluster.Nodes.RaiseRecovered("node-a");
        cluster.Placement.CoolingDown("node-a").Should().BeFalse("it was cooling because it was gone, and it is back");
        var placed = cluster.Place(Open(rung));
        placed.Placement.Should().NotBeNull();
        cluster.Placement.Release(placed.Placement!);
    }

    /******************************************************************
     *  A batch-busy cpu device scores slower
     ******************************************************************/

    [Fact]
    public void A_cpu_device_running_a_batch_encode_scores_slower_than_an_idle_one()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "batch-busy"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-x", [Encoder(PlaybackEncoders.Libx264, speed: 6)], slots: 2);
        cluster.AddNode("node-y", [Encoder(PlaybackEncoders.Libx264, speed: 6)], slots: 2);
        var ledger = new SlotLedger((_, device) => device == "cpu" ? 1 : 0, (_, _) => 2, (_, _) => null, _ => { });
        var placement = new ClusterChunkPlacement(cluster.Host, cluster.Nodes, null, () => ledger, () => new ClusterPlacementSettings(false, 1), cluster.Options);
        var rendition = Open(Rung1080(PlaybackEncoders.Libx264));
        ChunkPlacementResult Place() => placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), rendition, 0, 8, true, "1080-h264-sdr", 1));

        var tie = Place();
        tie.Placement!.NodeId.Should().Be("node-x", "two idle equal nodes: the first by id");
        placement.Release(tie.Placement!);
        ledger.TryReserve("node-x", "cpu", "batch-synthetic-1", "synthetic.mkv", SlotClass.Batch).Should().BeTrue();
        var busy = Place();
        busy.Placement!.NodeId.Should().Be("node-y", "node-x's cpu shares its time with a batch encode");
        placement.Release(busy.Placement!);
    }

    private static VideoTranscodeSpec HdrRung(string encoder = PlaybackEncoders.VideoToolboxHevc) => Rung1080(encoder) with
    {
        Range = VideoRange.Pq, ColorPrimaries = "bt2020", ColorTransfer = "smpte2084", ColorSpace = "bt2020nc",
    };

    private static NodePlaybackEncoder Hdr10(NodePlaybackEncoder encoder)
    {
        encoder.Hdr10 = true;
        return encoder;
    }

    // Placement with the GPU vendors' encoders and HDR rungs: a node's NVENC (or Quick Sync, VAAPI, AMF) H.264 and HEVC encoders make
    // their codec's rungs once it offers them; an HDR rung goes only to an HEVC encoder that passed the HDR self-test (advertised
    // hdr10), so an older node or one whose encoder failed it never gets HDR bytes to make.
    [Fact]
    public void Gpu_vendor_encoders_make_their_codecs_rungs_and_hdr_rungs_go_only_to_an_hdr_tested_hevc_encoder()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "vendors"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-n", [Encoder(PlaybackEncoders.NvencH264), Encoder(PlaybackEncoders.NvencHevc)]);
        cluster.AddNode("node-v", [Encoder(PlaybackEncoders.VideoToolboxH264), Hdr10(Encoder(PlaybackEncoders.VideoToolboxHevc))]);
        cluster.AddNode("node-f", [Encoder(PlaybackEncoders.QsvH264, usable: false), Encoder(PlaybackEncoders.Libx264)]);

        cluster.Placement.NodeNamesFor(Rung1080(PlaybackEncoders.NvencH264)).Should().BeEquivalentTo(["node-n-host", "node-v-host", "node-f-host"],
            "every H.264 producer: NVENC, VideoToolbox and the failed GPU's libx264");
        cluster.Placement.NodeNamesFor(Rung1080(PlaybackEncoders.NvencHevc)).Should().BeEquivalentTo(["node-n-host", "node-v-host"]);
        cluster.Placement.NodeNamesFor(HdrRung()).Should().Equal(["node-v-host"], "only node-v's HEVC encoder passed the HDR self-test");
        cluster.Placement.RemoteHdrEncoder().Should().Be(PlaybackEncoders.VideoToolboxHevc);
        cluster.LocalEnabled = true;
        cluster.Placement.RemoteHdrEncoder().Should().BeNull("this host would be handed an HDR encoder it does not have");
    }

    [Fact]
    public void Without_an_hdr_tested_node_no_hdr_rung_is_placed_remotely()
    {
        var cluster = new PlacementCluster(Path.Combine(_work, "no-hdr"), localCap: 1) { LocalEnabled = false };
        cluster.AddNode("node-v", [Encoder(PlaybackEncoders.VideoToolboxHevc)]);
        cluster.Placement.NodeNamesFor(HdrRung()).Should().BeEmpty();
        cluster.Placement.RemoteHdrEncoder().Should().BeNull();
        cluster.Placement.RemoteHevcEncoder().Should().Be(PlaybackEncoders.VideoToolboxHevc, "SDR HEVC is unaffected");
    }

    [Fact]
    public void A_rung_may_burn_in_only_where_a_compatible_reachable_node_burns_its_format()
    {
        var cluster = new Snacks.Tests.MediaServer.Realtime.PlacementCluster(Path.Combine(_work, "burn")) { LocalEnabled = false };
        var rung = new VideoTranscodeSpec
        {
            Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 3_000_000, Level = "3.1",
            BurnIn = new BurnInSubtitle { Id = "e2", Format = BurnInFormat.VobSub, StreamIndex = 2 },
        };
        var encoders = new[] { Snacks.Tests.MediaServer.Realtime.PlacementCluster.Encoder(PlaybackEncoders.Libx264) };
        cluster.AddNode("node-other", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub"], compatible: false);
        cluster.Placement.MayBurnIn(rung).Should().BeFalse("a node of another protocol cannot take the chunk");
        cluster.AddNode("node-burner", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub"], status: Snacks.Models.NodeStatus.Unreachable);
        cluster.Placement.MayBurnIn(rung).Should().BeFalse("an unreachable burner");
        cluster.AddNode("node-burner", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub"], status: Snacks.Models.NodeStatus.Offline);
        cluster.Placement.MayBurnIn(rung).Should().BeFalse("an offline burner");
        cluster.AddNode("node-burner", encoders, tweak: a => a.BurnInFormats = ["pgs", "vobsub"]);
        cluster.Placement.MayBurnIn(rung).Should().BeTrue("a reachable compatible burner");
    }

    /******************************************************************
     *  Streams first
     ******************************************************************/

    /// <summary>
    ///     This host's GPU (apple) runs two library jobs beside one stream: with Max encodes 3 (two library jobs + 1) it is
    ///     full, so the next stream needs a library job stopped.
    /// </summary>
    private PlacementCluster FullLocalGpu(string name, FakeStreamPreemption preemption, out ChunkPlacementResult firstStream)
    {
        var cluster = new PlacementCluster(Path.Combine(_work, name), localCap: 2,
                                           libraryJobs: (node, device) => device == "apple" ? 2 : device == "cpu" ? 1 : 0, preemption: preemption);
        cluster.Ledger.TryReserve(MasterId, "apple", "job-a", "a.mkv").Should().BeTrue();
        cluster.Ledger.TryReserve(MasterId, "apple", "job-b", "b.mkv").Should().BeTrue();
        preemption.Progress["job-a"] = 40;
        preemption.Progress["job-b"] = 10;
        firstStream = cluster.Place(Pinned(), urgent: true, mayPreempt: true);
        firstStream.Placement.Should().NotBeNull("one stream fits beside two library jobs");
        preemption.Stopped.Should().BeEmpty("a free slot needs no stop");
        cluster.Ledger.TotalDeviceCapacity(MasterId, "apple").Should().Be(3);
        return cluster;
    }

    [Fact]
    public void A_stream_stops_the_library_job_with_the_least_progress_when_the_gpu_is_full()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-least", preemption, out _);

        var second = cluster.Place(Pinned(), urgent: true, mayPreempt: true);

        second.Placement.Should().NotBeNull();
        second.Placement!.ClusterDevice.Should().Be("apple");
        preemption.Stopped.Should().Equal(["job-b"], "10 % loses less work than 40 %");
        cluster.Ledger.Contains("job-b").Should().BeFalse("its slot went to the stream");
        cluster.Ledger.Contains("job-a").Should().BeTrue();
        cluster.Ledger.UsedDeviceSlots(MasterId, "apple", SlotClass.Playback).Should().Be(2);
    }

    [Fact]
    public void A_stopped_jobs_slot_stays_with_the_streams_until_they_leave()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-hold", preemption, out var first);
        var second = cluster.Place(Pinned(), urgent: true, mayPreempt: true);
        second.Placement.Should().NotBeNull();

        // Between two chunks of the same streams the device holds their slots: the stopped job does not restart here.
        cluster.Placement.Release(first.Placement!);
        cluster.Placement.Release(second.Placement!);
        cluster.Ledger.TryReserve(MasterId, "apple", "job-b", "b.mkv").Should().BeFalse("the streams hold the device");
        cluster.Ledger.UsedDeviceSlots(MasterId, "apple").Should().Be(2, "batch dispatch sees the device full");
        cluster.Now += TimeSpan.FromSeconds(90);
        cluster.Ledger.TryReserve(MasterId, "apple", "job-b", "b.mkv").Should().BeFalse("still within the quiet period");

        cluster.Now += TimeSpan.FromMinutes(1);
        cluster.Ledger.TryReserve(MasterId, "apple", "job-b", "b.mkv").Should().BeTrue("no stream used it for two minutes: library work returns");
    }

    [Fact]
    public void A_free_gpu_slot_anywhere_is_used_before_a_library_job_is_stopped()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-free", preemption, out _);
        cluster.AddNode("node-n", [Encoder(PlaybackEncoders.NvencH264)]);

        var second = cluster.Place(Open(), urgent: true, mayPreempt: true);

        second.Placement!.NodeId.Should().Be("node-n");
        preemption.Stopped.Should().BeEmpty();
    }

    [Fact]
    public void Streams_stop_a_library_job_on_a_gpu_before_falling_back_to_the_cpu()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-cpu", preemption, out _);
        cluster.AddNode("node-c", [Encoder(PlaybackEncoders.Libx264, speed: 20)]);

        var lower = cluster.Place(Open(), mayPreempt: false);
        lower.Placement!.NodeId.Should().Be("node-c", "a lower rung's encode-ahead stops nothing: it takes the CPU");
        preemption.Stopped.Should().BeEmpty();
        cluster.Placement.Release(lower.Placement!);

        var needed = cluster.Place(Open(), urgent: true, mayPreempt: true);
        needed.Placement!.NodeId.Should().BeNull("the GPU, even with a faster CPU node free");
        needed.Placement.ClusterDevice.Should().Be("apple");
        preemption.Stopped.Should().Equal(["job-b"]);
    }

    [Fact]
    public void Finishing_or_busy_library_jobs_are_never_stopped()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-guard", preemption, out _);
        preemption.Progress["job-a"] = 95;                     // nearly done
        preemption.Progress.Remove("job-b");                   // uploading, muxing or placing: the transcoder says no

        var second = cluster.Place(Pinned(), urgent: true, mayPreempt: true);

        second.Placement.Should().BeNull();
        second.Full.Should().BeTrue("a producer exists; it is busy");
        preemption.Stopped.Should().BeEmpty();
    }

    [Fact]
    public void A_gpu_full_of_streams_stops_no_library_job()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = new PlacementCluster(Path.Combine(_work, "sf-streams"), localCap: 1,
                                           libraryJobs: (node, device) => device == "apple" ? 2 : 0, preemption: preemption);
        cluster.Ledger.TryReserve(MasterId, "apple", "job-a", "a.mkv").Should().BeTrue();
        preemption.Progress["job-a"] = 5;
        cluster.Place(Pinned(), urgent: true, mayPreempt: true).Placement.Should().NotBeNull();

        cluster.Place(Pinned(), urgent: true, mayPreempt: true).Placement.Should().BeNull("Streams is 1: a stopped library job frees nothing for it");
        preemption.Stopped.Should().BeEmpty();
    }

    [Fact]
    public void A_device_has_at_most_one_library_job_stopped_per_interval()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = new PlacementCluster(Path.Combine(_work, "sf-rate"), localCap: 3,
                                           libraryJobs: (node, device) => device == "apple" ? 3 : 0, preemption: preemption)
        {
            MaxEncodes = (node, device) => device == "apple" ? 4 : null,
        };
        foreach (var (job, progress) in new[] { ("job-a", 30), ("job-b", 20), ("job-c", 60) })
        {
            cluster.Ledger.TryReserve(MasterId, "apple", job, job).Should().BeTrue();
            preemption.Progress[job] = progress;
        }
        ChunkPlacementResult Stream()
            => cluster.Placement.TryPlace(new ChunkPlacementRequest(ChunkWork.NewId(), Pinned(), 0, 8, true, "1080-h264-sdr", 3, MayPreempt: true));
        Stream().Placement.Should().NotBeNull("3 library jobs + 1 stream = Max encodes 4");

        Stream().Placement.Should().NotBeNull();
        preemption.Stopped.Should().Equal(["job-b"]);
        Stream().Placement.Should().BeNull("one stop per device per interval");
        preemption.Stopped.Should().Equal(["job-b"]);

        cluster.Now += cluster.Options.PreemptionInterval;
        Stream().Placement.Should().NotBeNull();
        preemption.Stopped.Should().Equal(["job-b", "job-a"]);
    }

    [Fact]
    public void On_a_device_with_a_hardware_session_limit_the_stream_waits_for_the_stopped_job()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = FullLocalGpu("sf-session", preemption, out _);
        cluster.SessionLimit = (node, device) => device == "apple" ? 3 : null;

        var waiting = cluster.Place(Pinned(), urgent: true, mayPreempt: true);

        waiting.Placement.Should().BeNull("NVENC-style limits: no session beside the closing one");
        waiting.Full.Should().BeTrue();
        preemption.Stopped.Should().Equal(["job-b"]);
        cluster.Ledger.Contains("job-b").Should().BeTrue("its row goes when the job has stopped");
        cluster.Place(Pinned(), urgent: true, mayPreempt: true).Placement.Should().BeNull("still waiting: no second stop");
        preemption.Stopped.Should().Equal(["job-b"]);

        cluster.Ledger.Release("job-b", ReleaseReason.Completed);                 // the job's ffmpeg exited
        cluster.Ledger.TryReserve(MasterId, "apple", "job-x", "x.mkv").Should().BeFalse("the freed slot waits for the stream");
        cluster.Place(Pinned(), urgent: true, mayPreempt: true).Placement!.ClusterDevice.Should().Be("apple");
    }

    [Fact]
    public void The_least_progressed_library_job_on_any_suitable_gpu_is_stopped_on_a_node_too()
    {
        var preemption = new FakeStreamPreemption();
        var cluster = new PlacementCluster(Path.Combine(_work, "sf-remote"), localCap: 2,
                                           libraryJobs: (node, device) => device is "apple" or "nvidia" ? 2 : 0, preemption: preemption);
        cluster.AddNode("node-n", [Encoder(PlaybackEncoders.NvencH264)], slots: 2);
        foreach (var (node, device, job, progress) in new[]
                 {
                     (MasterId, "apple", "job-a", 30), (MasterId, "apple", "job-b", 25), ("node-n", "nvidia", "job-n1", 50), ("node-n", "nvidia", "job-n2", 12),
                 })
        {
            cluster.Ledger.TryReserve(node, device, job, job).Should().BeTrue();
            preemption.Progress[job] = progress;
        }
        cluster.Place(Pinned(), urgent: true, mayPreempt: true).Placement!.NodeId.Should().BeNull("this host's GPU has one slot left");
        cluster.Place(Open(), urgent: true, mayPreempt: true).Placement!.NodeId.Should().Be("node-n", "the node's GPU has one slot left");
        preemption.Stopped.Should().BeEmpty();

        var third = cluster.Place(Open(), urgent: true, mayPreempt: true);

        third.Placement!.NodeId.Should().Be("node-n");
        preemption.Stopped.Should().Equal(["job-n2"], "12 % on the node is the least progress anywhere");
        cluster.Ledger.Contains("job-n2").Should().BeFalse();
    }
}
