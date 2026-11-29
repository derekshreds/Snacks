using System.Net;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.MediaServer.Realtime;
using Snacks.Services;
using Snacks.Tests.MediaServer.Realtime;
using Snacks.Tests.Pipeline;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Real ffmpeg: a transcode chunk run by a cluster node — posted to the node's real Kestrel routes (behind the gate
///     and the cluster secret), its source read over HTTP from the master's media-source endpoint (or from shared storage),
///     pulled back by the master's transport into a sink — equals the same chunk run locally from <c>file:</c>. Sources cover the
///     tricky seek paths: Matroska with B-frames (the 3/23 s <c>-ss</c> heuristic), an MP4 with an edit list starting at
///     1.4 s, an MPEG-TS recording at 600 s seeked by timestamp search, open-GOP HEVC (adjusted boundaries: accurate seek +
///     trim), a two-level sub-boundary start, a burn-in chunk whose <c>.sup</c> ships with the work, and a zscale tone map.
/// </summary>
/// <remarks>
///     libx264 with VBV and frame threads is <b>not</b> run-to-run deterministic (measured: three local runs of one chunk, three
///     different files; <c>threads=1</c> or sliced threads are). So every case runs twice: once through a wrapper that only adds
///     <c>threads=1</c> to the x264 parameters of both paths — the files must then be <b>byte-identical</b>, which proves the node
///     decoded exactly the frames the local run decoded — and once with the production argv, where the sample tables (count,
///     decode times, durations, composition offsets, sync flags, <c>tfdt</c>) must be identical.
/// </remarks>
[Collection("EnvConfigOverrides")]
public sealed class NodeChunkExecutionTests(PlaybackTestMedia media, ITestOutputHelper output) : IClassFixture<PlaybackTestMedia>
{
    private string Deterministic
    {
        get
        {
            var path = Path.Combine(media.Directory, "ffmpeg-threads1.sh");
            if (File.Exists(path)) return path;
            File.WriteAllText(path, "#!/bin/bash\nargs=()\nfor a in \"$@\"; do\n  if [[ \"$a\" == \"open-gop=0:scenecut=0\" ]]; then a=\"open-gop=0:scenecut=0:threads=1\"; fi\n  args+=(\"$a\")\ndone\n"
                                    + "exec \"" + PlaybackBinaries.FfmpegPath.Replace("\"", "\\\"") + "\" \"${args[@]}\"\n");
            // POSIX only (a bash wrapper); the real-ffmpeg playback suites run on macOS and Linux.
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return path;
        }
    }

    /// <summary> The plan the engine would make: probed origin and container, a packet scan with open-GOP leads. </summary>
    private static async Task<SegmentPlan> PlanOfAsync(string path, SegmentPlanMode mode)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        var file = new LibraryFile { Id = 1, Path = path, Kind = LibraryFileKind.Video };
        probe.Facts!.ApplyTo(file);
        var source = PlaybackSource.From(file);
        var scan = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, path, TimeSpan.FromSeconds(60), null, CancellationToken.None);
        var index = new KeyframeIndex
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = scan.Keyframes, Leads = scan.Leads,
            OpenGop = scan.Leads.Any(l => l > 0),
        };
        return SegmentPlanner.Plan(index, source.TimelineEnd, mode, source.FrameRate, source.StartTimeSeconds, origin: source.TimelineOrigin,
                                   seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
    }

    private static async Task<PlaybackRunResult> LocalAsync(string ffmpeg, PlaybackInput input, SegmentPlan plan, int k, int m, VideoTranscodeSpec spec,
                                                            string directory, BurnInChunk? burnIn = null)
    {
        var run = FfmpegPlaybackArgs.TranscodeChunk(input, plan, k, m, spec, null, burnIn);
        run = run with { Splitter = run.Splitter with { SpillDirectory = directory } };
        return await PlaybackFfmpegRunner.RunAsync(ffmpeg, run, new DirectorySegmentSink(directory), CancellationToken.None);
    }

    private void AssertSameBytes(string local, string remote, int k, int m)
    {
        File.ReadAllBytes(Path.Combine(remote, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(local, "init.mp4")), "the node's init is the local init");
        for (var n = k; n < k + m; n++)
        {
            File.Exists(Path.Combine(local, n + ".m4s")).Should().BeTrue($"the local run wrote segment {n}");
            File.ReadAllBytes(Path.Combine(remote, n + ".m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(local, n + ".m4s")),
                $"segment {n} through the node is byte-identical to the local run (same decoded frames)");
        }
    }

    private void AssertSameTimeline(string local, string remote, int k, int m)
    {
        var initA = File.ReadAllBytes(Path.Combine(local, "init.mp4"));
        File.ReadAllBytes(Path.Combine(remote, "init.mp4")).Should().Equal(initA, "the production argv's init is identical too");
        var defaults = Fmp4InitParser.Parse(initA).Track.Defaults;
        for (var n = k; n < k + m; n++)
        {
            string Table(string dir)
            {
                var bytes = File.ReadAllBytes(Path.Combine(dir, n + ".m4s"));
                var moof = Fmp4Boxes.Read(bytes).First(b => b.Type == "moof");
                var samples = Fmp4Fragments.ParseMoof(bytes.AsSpan(moof.Start, moof.Size), defaults, out _);
                return string.Join(';', samples.Select(s => $"{s.Dts}/{s.Duration}/{s.Cts}/{(s.Flags & 0x10000) == 0}"));
            }
            Table(remote).Should().Be(Table(local), $"segment {n}: the node encoded exactly the local run's frames at the same times");
        }
    }

    public static IEnumerable<object[]> Sources()
    {
        yield return ["h264.mkv", SegmentPlanMode.Copy, "keyframe"];          // Matroska + B-frames: -ss keyframe + 0.135 (the 3/23 s rule)
        yield return ["h264.mkv", SegmentPlanMode.TwoLevel, "sub"];           // a two-level sub-boundary: keyframe seek + trim
        yield return ["h264-offset.mp4", SegmentPlanMode.Copy, "keyframe"];   // MP4 with an edit list, starting at 1.4 s
        yield return ["longgop-600.ts", SegmentPlanMode.Copy, "keyframe"];    // MPEG-TS at 600 s: timestamp search, seeks a margin early
        yield return ["hevc-opengop.mkv", SegmentPlanMode.Copy, "keyframe"];  // open-GOP HEVC (CRA + RASL): adjusted boundaries, accurate start
    }

    [FfmpegTheory]
    [MemberData(nameof(Sources))]
    public async Task A_chunk_read_over_the_media_source_equals_a_local_run(string name, SegmentPlanMode mode, string start)
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, media.Get(name), 41);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);

        var plan = await PlanOfAsync(input.Path, mode);
        var k = start == "sub"
            ? Enumerable.Range(1, plan.Count - 2).First(n => !plan.ChunkStart[n] && plan.Boundaries[n] > 2)
            : Enumerable.Range(1, plan.Count - 2).First(n => plan.ChunkStart[n] && plan.Boundaries[n] > 3);
        var m = Math.Min(3, plan.Count - k);
        var spec = ChunkWorks.Spec360();
        output.WriteLine($"{name}: {plan.Mode} plan of {plan.Count}, origin {plan.Origin}, search {plan.SeekBySearch}, open GOP adjusted {plan.OpenGopAdjusted}; "
                         + $"chunk [{k}, {k + m}) at {plan.Boundaries[k]:0.###} s, accurate {plan.NeedsAccurateSeek(k) || !plan.ChunkStart[k]}");
        if (name == "longgop-600.ts") plan.SeekBySearch.Should().BeTrue("precondition: a timestamp-searched container");
        if (name == "hevc-opengop.mkv") plan.OpenGopAdjusted.Should().BeTrue("precondition: open-GOP boundaries");

        foreach (var deterministic in new[] { true, false })
        {
            var ffmpeg = deterministic ? Deterministic : PlaybackBinaries.FfmpegPath;
            var local = media.NewDirectory("local-" + name);
            var run = await LocalAsync(ffmpeg, input, plan, k, m, spec, local);
            run.Primary.Issues.Should().BeEmpty(run.StandardError);

            node.Binaries.Ffmpeg = deterministic ? Deterministic : null;
            var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(2), CancellationToken.None)).Grant!;
            var wire = ChunkWorks.Wire(ChunkWorks.Transcode(input, plan, spec, k, m), NodePlaybackFakes.Software, token: grant.Token);
            var remote = media.NewDirectory("remote-" + name);
            var result = await RemoteChunkTransport.RunAsync(node.Client(), wire, new DirectorySegmentSink(remote), null, CancellationToken.None);

            result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error + "\n" + result.Outcome.StandardError);
            result.SegmentsFetched.Should().Be(m);
            result.BytesFetched.Should().Be(Directory.EnumerateFiles(remote).Where(f => f.EndsWith(".m4s") || f.EndsWith(".mp4")).Sum(f => new FileInfo(f).Length));
            result.ProducerInitHash.Should().HaveLength(16);
            var served = master.Tokens.BytesServed(grant.Token);
            served.Should().BeGreaterThan(0, "the node's ffmpeg read the source through the media source");
            if (await PlaybackHttpInput.SupportsBoundedRequestsAsync(ffmpeg))
            {
                // Bounded range requests: a seek abandons at most one 256 KiB request (open-ended ranges cost 1.5–2.4 × the file here).
                served.Should().BeLessThanOrEqualTo(input.Version.Size + 2 * PlaybackHttpInput.DefaultRequestSize,
                    "the node reads what the chunk needs, not the file again per seek");
            }
            else
            {
                // An ffmpeg before 8.0 (the Docker image's 7.1) has no bounded ranges and reads open-ended ones: what a seek
                // abandons depends on the sockets' buffers, so only the bounded build's egress is asserted (8.1 on macOS).
                output.WriteLine($"  open-ended ranges (no -request_size in this ffmpeg): {served} source bytes for a {input.Version.Size}-byte file");
            }
            if (deterministic) AssertSameBytes(local, remote, k, m);
            else AssertSameTimeline(local, remote, k, m);
            node.Chunks.Count.Should().Be(0, "the transport deletes the node's chunk once it has everything");
            master.Tokens.Revoke(grant.Token).Should().BeTrue();
            output.WriteLine($"  {(deterministic ? "threads=1: bytes" : "production: sample tables")} identical; {master.Tokens.Egress.TotalBytes} source bytes served so far");
        }
    }

    [FfmpegFact]
    public async Task A_chunk_read_from_shared_storage_on_the_node_equals_a_local_run()
    {
        using var work = new TempWorkDir();
        var root = Path.Combine(work.Path, "uploads", "media");
        var input = MasterHarness.Library(work.Path, media.Get("h264.mkv"), 42);
        await using var node = await NodeHarness.StartAsync(masterUrl: null, sharedRoot: root);
        var plan = await PlanOfAsync(input.Path, SegmentPlanMode.Copy);
        var k = Enumerable.Range(1, plan.Count - 2).First(n => plan.ChunkStart[n] && plan.Boundaries[n] > 3);
        var spec = ChunkWorks.Spec360();
        var local = media.NewDirectory("local-shared");
        (await LocalAsync(Deterministic, input, plan, k, 2, spec, local)).Primary.Issues.Should().BeEmpty();

        node.Binaries.Ffmpeg = Deterministic;
        var wire = ChunkWorks.Wire(ChunkWorks.Transcode(input, plan, spec, k, 2), NodePlaybackFakes.Software, sharedPath: input.Path);
        var remote = media.NewDirectory("remote-shared");
        var result = await RemoteChunkTransport.RunAsync(node.Client(), wire, new DirectorySegmentSink(remote), null, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error);
        AssertSameBytes(local, remote, k, 2);
    }

    [FfmpegFact]
    public async Task A_burn_in_chunk_ships_its_sup_and_equals_a_local_run()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, media.Get("pgs.mkv"), 43);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        var plan = await PlanOfAsync(input.Path, SegmentPlanMode.Copy);
        var k = Enumerable.Range(1, plan.Count - 2).First(n => plan.ChunkStart[n] && plan.Boundaries[n] >= 7);
        var spec = ChunkWorks.Spec360() with { BurnIn = new BurnInSubtitle { Id = "e2", StreamIndex = 2 } };
        // The chunk's re-timed .sup as the master's IBurnInSubtitleSource would make it: events on the source clock, offset 0.
        var sup = PgsTestFiles.BoxEvents(1280, 720, (427, 600, 426, 66), (2, 5), (8, 12), (15, 18));
        var supPath = Path.Combine(media.NewDirectory("sup"), "chunk.sup");
        File.WriteAllBytes(supPath, sup);
        var local = media.NewDirectory("local-burnin");
        (await LocalAsync(Deterministic, input, plan, k, 2, spec, local, new BurnInChunk(supPath, 0))).Primary.Issues.Should().BeEmpty();

        node.Binaries.Ffmpeg = Deterministic;
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(2), CancellationToken.None)).Grant!;
        var wire = ChunkWorks.Wire(ChunkWorks.Transcode(input, plan, spec, k, 2), NodePlaybackFakes.Software, token: grant.Token, sup: sup, supOffset: 0);
        var remote = media.NewDirectory("remote-burnin");
        var result = await RemoteChunkTransport.RunAsync(node.Client(), wire, new DirectorySegmentSink(remote), null, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error + "\n" + result.Outcome.StandardError);
        AssertSameBytes(local, remote, k, 2);
    }

    [ZscaleFact]
    public async Task A_tone_mapped_chunk_on_a_node_that_validated_zscale_equals_a_local_run()
    {
        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync();
        var input = MasterHarness.Library(work.Path, media.Get("hevc-hdr.mkv"), 44);
        master.Catalog.Add(input, Path.Combine(work.Path, "uploads", "media"));
        await using var node = await NodeHarness.StartAsync(master.BaseAddress);
        node.Runtime.ToneMappers!.Mappers.Should().Contain(m => m.Mapper == ToneMapper.Zscale && m.SoftwareFrames, "the node validated zscale for real");
        var plan = await PlanOfAsync(input.Path, SegmentPlanMode.Copy);
        var spec = ChunkWorks.Spec360() with { ToneMapper = ToneMapper.Zscale };
        var local = media.NewDirectory("local-tonemap");
        (await LocalAsync(Deterministic, input, plan, 1, 1, spec, local)).Primary.Issues.Should().BeEmpty();

        node.Binaries.Ffmpeg = Deterministic;
        var grant = (await master.Tokens.IssueAsync(input, "node-synthetic", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(2), CancellationToken.None)).Grant!;
        var wire = ChunkWorks.Wire(ChunkWorks.Transcode(input, plan, spec, 1, 1), NodePlaybackFakes.Software, token: grant.Token);
        var remote = media.NewDirectory("remote-tonemap");
        var result = await RemoteChunkTransport.RunAsync(node.Client(), wire, new DirectorySegmentSink(remote), null, CancellationToken.None);
        result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error + "\n" + result.Outcome.StandardError);
        AssertSameBytes(local, remote, 1, 1);
    }
}
