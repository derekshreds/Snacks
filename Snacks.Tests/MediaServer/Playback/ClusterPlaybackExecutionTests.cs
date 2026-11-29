using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.MediaServer.Realtime;
using Snacks.Models;
using Snacks.Services.Cluster;
using Snacks.Services.Slots;
using Snacks.Tests.MediaServer.Realtime;
using Snacks.Tests.Pipeline;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Real ffmpeg, in one process: the master's engine with chunk placement, its <see cref="PlacedChunkExecutor"/> (this
///     host's <see cref="LocalChunkExecutor"/> and the <see cref="RemoteChunkExecutor"/>), a real node (its Kestrel routes and
///     chunk service, VideoToolbox on this Mac) and the master's real media-source endpoint. One open rung gets segments from
///     two producers — the node's <c>h264_videotoolbox</c> and this host's <c>libx264</c> — each served with its own init
///     (<c>init/{n}.mp4</c>), each init declaring the rung (the open-rung guard passes real encoders' inits), and each
///     init + segment decoding without an error. Nothing is left behind: no ledger row, token, node chunk or lease.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class ClusterPlaybackExecutionTests(PlaybackTestMedia media, ITestOutputHelper output) : IClassFixture<PlaybackTestMedia>
{
    private static async Task<SegmentPlan> PlanOfAsync(string path)
    {
        var probe = await new FfprobeMediaProbe(new Snacks.Services.FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        var file = new LibraryFile { Id = 1, Path = path, Kind = LibraryFileKind.Video };
        probe.Facts!.ApplyTo(file);
        var source = PlaybackSource.From(file);
        var scan = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, path, TimeSpan.FromSeconds(60), null, CancellationToken.None);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = scan.Keyframes, Leads = scan.Leads };
        return SegmentPlanner.Plan(index, source.TimelineEnd, SegmentPlanMode.Copy, source.FrameRate, source.StartTimeSeconds, origin: source.TimelineOrigin,
                                   seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
    }

    private static async Task<byte[]> ReadAsync(PlaybackFileResult result)
    {
        using (result)
        {
            result.Outcome.Should().Be(SegmentWaitOutcome.Ready, result.Error);
            using var buffer = new MemoryStream();
            await result.Stream!.CopyToAsync(buffer);
            return buffer.ToArray();
        }
    }

    /// <summary> Decodes init + segment with ffmpeg; returns its stderr (empty when it decodes cleanly). </summary>
    private async Task<string> DecodeAsync(byte[] init, byte[] segment, string label)
    {
        var path = Path.Combine(media.NewDirectory("decode-" + label), "joined.mp4");
        await File.WriteAllBytesAsync(path, init.Concat(segment).ToArray());
        var info = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-hide_banner", "-v", "error", "-i", path, "-f", "null", "-" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? stderr.Trim() : "exit " + process.ExitCode + ": " + stderr.Trim();
    }

    [FfmpegFact]
    public async Task One_open_rung_plays_segments_of_a_node_and_of_this_host_each_with_its_own_init()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, media.Get("h264.mkv"), 61);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        var vt = OperatingSystem.IsMacOS();
        await using var node = await NodeHarness.StartAsync(master.BaseAddress, vt ? NodePlaybackFakes.VideoToolbox : NodePlaybackFakes.Software);
        var advert = node.Host.Services.GetRequiredService<ClusterPlaybackAdvertisement>().Current!;
        advert.State.Should().Be("ready");

        // The master: this cluster's view of the node, a real slot ledger, placement, both executors.
        var host = new FakeClusterPlaybackHost(work.Path);
        host.Apply(new ClusterConfig { Enabled = true, Role = "master", NodeId = "master-exec", SharedSecret = NodeHarness.Secret });
        host.Devices.Clear();
        var nodes = new FakeNodeSource();
        nodes.Set(new ClusterPlaybackNode("node-exec", "exec-node", advert, true, DateTime.UtcNow, "127.0.0.1", node.BaseAddress.Port));
        var ledger = new SlotLedger((_, _) => 0, (id, device) => id == "node-exec" ? advert.Devices.FirstOrDefault(d => d.DeviceId == device)?.MaxConcurrency ?? 0 : 0,
                                    (_, _) => null, _ => { });
        var local = false;
        var placement = new ClusterChunkPlacement(host, nodes, null, () => ledger, () => new ClusterPlacementSettings(local), new ClusterChunkPlacementOptions());
        await using var localExecutor = new LocalChunkExecutor(new LocalChunkExecutorOptions { WorkDirectory = media.NewDirectory("exec-scratch") });
        var remote = new RemoteChunkExecutor(new ClusterPlaybackHttp(host), master.Tokens, (Snacks.MediaServer.Playback.Sessions.PlaybackLeaseRegistry?)null, placement, new RemoteChunkExecutorOptions(), (Microsoft.Extensions.Logging.ILogger?)null);
        var cache = media.NewDirectory("exec-cache");
        await using var engine = new PlaybackEngine(new PlaybackEngineOptions { SingleDemuxDirectStream = false, SegmentWaitTimeout = TimeSpan.FromSeconds(60) },
                                                    new PlacedChunkExecutor(localExecutor, remote), () => cache, () => new SchedulerLimits(1, 4), () => 1L << 30)
        {
            PlacementOverride = placement,
        };

        var plan = await PlanOfAsync(input.Path);
        var rung = ChunkWorks.Spec360();                           // decided here as libx264 640×360, Level 3.0
        var set = engine.Open(new PlaybackStreamSetRequest
        {
            OwnerId = "ps_exec", Input = input, Plan = plan, FfmpegSignature = "ffmpeg exec",
            Video = [new VideoRenditionRequest("360", Transcode: rung, Open: true)],
        });
        var video = set.Video[0];
        video.Descriptor.IsOpen.Should().BeTrue();

        // The node produces the first segments (this host does not encode yet) …
        var first = await ReadAsync(await engine.GetSegmentAsync(set, video, 0, CancellationToken.None));
        var nodeInit = await ReadAsync(await engine.GetSegmentInitAsync(set, video, 0, CancellationToken.None));
        // … then the node leaves and this host takes the rung over, far ahead.
        nodes.Remove("node-exec");
        local = true;
        var far = plan.Count - 1;
        engine.Seek(set, plan.Boundaries[far]);
        var last = await ReadAsync(await engine.GetSegmentAsync(set, video, far, CancellationToken.None));
        var localInit = await ReadAsync(await engine.GetSegmentInitAsync(set, video, far, CancellationToken.None));

        var placed = placement.Placed;
        output.WriteLine($"placed: {placed.Local} here, {placed.Remote} on the node; node init {nodeInit.Length} B, local init {localInit.Length} B");
        placed.Remote.Should().BeGreaterThan(0);
        placed.Local.Should().BeGreaterThan(0);
        if (vt) localInit.Should().NotEqual(nodeInit, "two producers (VideoToolbox there, libx264 here) wrote one rung");
        var nodeInfo = Snacks.MediaServer.Playback.Fmp4.Fmp4InitParser.Parse(nodeInit);
        output.WriteLine($"node init codec {nodeInfo.Track.Codec} {nodeInfo.Track.Width}x{nodeInfo.Track.Height}; declared {rung.Codec}");
        PlaybackScheduler.DeclaresRung(nodeInfo, rung).Should().BeTrue("the node's real init declares the open rung's spec");
        PlaybackScheduler.DeclaresRung(Snacks.MediaServer.Playback.Fmp4.Fmp4InitParser.Parse(localInit), rung).Should().BeTrue();
        (await DecodeAsync(nodeInit, first, "node")).Should().BeEmpty("segment 0 decodes with its producer's init");
        (await DecodeAsync(localInit, last, "local")).Should().BeEmpty("the last segment decodes with its producer's init");

        PlaylistWriter.Media(plan, perSegmentInit: true).Should().Contain("#EXT-X-MAP:URI=\"init/0.mp4\"").And.Contain($"#EXT-X-MAP:URI=\"init/{far}.mp4\"");
        var log = File.ReadAllLines(Path.Combine(engine.Cache.RenditionDirectory(video.Key), "producers.txt"));
        log.Select(l => l.Split(' ')[1]).Distinct().Count().Should().Be(vt ? 2 : 1, "each segment's producer init is persisted");

        await engine.CloseAsync(set);
        await EngineTestSupport.WaitUntilAsync(() => ledger.EnumerateAll().Count == 0, "every playback row is released");
        await EngineTestSupport.WaitUntilAsync(() => node.Chunks.Count == 0, "the node deleted its chunks");
        master.Tokens.Count.Should().Be(0, "every media-source token was revoked");
        placement.LocalRunning.Should().Be(0);
    }
}
