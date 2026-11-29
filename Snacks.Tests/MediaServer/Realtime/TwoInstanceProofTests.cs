using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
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
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.MediaServer.Playback;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer.Realtime;

/// <summary>
///     Runs only when <c>SNACKS_TWO_INSTANCE_NODE</c> names a running <b>published</b> Snacks instance to use as the node
///     (a two-instance proof: a script starts it, passes the secret file, a fixed master port and the ffmpeg the node runs,
///     then checks the node's log and processes). Skipped otherwise.
/// </summary>
public sealed class TwoInstanceFactAttribute : FactAttribute
{
    public TwoInstanceFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SNACKS_TWO_INSTANCE_NODE")))
            Skip = "the two-instance proof needs a published node (SNACKS_TWO_INSTANCE_NODE)";
    }
}

/// <summary>
///     Two instances on localhost: a real published Snacks process configured as a cluster node (its own work dir,
///     the media server off) and a master (this process: the media-source endpoint, tokens and the chunk transport on a real
///     Kestrel host). The master posts chunks over HTTP, the node's ffmpeg reads the source over HTTP from the master (and from
///     shared storage), the master pulls init and segments — which equal a local run: byte for byte with libx264 (both sides
///     run x264 with <c>threads=1</c>, see <see cref="NodeChunkExecutionTests"/>), sample table for sample table with the
///     node's VideoToolbox encoder.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class TwoInstanceProofTests(PlaybackTestMedia media, ITestOutputHelper output) : IClassFixture<PlaybackTestMedia>
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private static string Env(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name + " is not set");

    private static async Task<SegmentPlan> PlanOfAsync(string path, SegmentPlanMode mode)
    {
        var probe = await new FfprobeMediaProbe(new FfprobeService()).ProbeAsync(path, LibraryFileKind.Video, CancellationToken.None);
        var file = new LibraryFile { Id = 1, Path = path, Kind = LibraryFileKind.Video };
        probe.Facts!.ApplyTo(file);
        var source = PlaybackSource.From(file);
        var scan = await PacketScanner.ScanAsync(PlaybackBinaries.FfprobePath, path, TimeSpan.FromSeconds(60), null, CancellationToken.None);
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = scan.Keyframes, Leads = scan.Leads, OpenGop = scan.Leads.Any(l => l > 0) };
        return SegmentPlanner.Plan(index, source.TimelineEnd, mode, source.FrameRate, source.StartTimeSeconds, origin: source.TimelineOrigin,
                                   seekBySearch: PlaybackTimeline.SeeksBySearch(source.Container));
    }

    private static string Table(string dir, int n, Fmp4TrackDefaults defaults)
    {
        var bytes = File.ReadAllBytes(Path.Combine(dir, n + ".m4s"));
        var moof = Fmp4Boxes.Read(bytes).First(b => b.Type == "moof");
        return string.Join(';', Fmp4Fragments.ParseMoof(bytes.AsSpan(moof.Start, moof.Size), defaults, out _).Select(s => $"{s.Dts}/{s.Duration}/{s.Cts}/{(s.Flags & 0x10000) == 0}"));
    }

    [TwoInstanceFact]
    public async Task A_published_node_runs_the_masters_chunks_and_they_equal_local_runs()
    {
        var nodeUrl = new Uri(Env("SNACKS_TWO_INSTANCE_NODE"));
        var secret  = File.ReadAllText(Env("SNACKS_TWO_INSTANCE_SECRET_FILE")).Trim();
        var wrapper = Env("SNACKS_TWO_INSTANCE_FFMPEG");
        var report  = new StringBuilder();
        var tokens  = new List<string>();
        void Note(string line)
        {
            output.WriteLine(line);
            report.AppendLine(line);
        }

        using var work = new TempWorkDir();
        await using var master = await MasterHarness.StartAsync(url: Env("SNACKS_TWO_INSTANCE_MASTER"));
        var root = Path.Combine(work.Path, "uploads", "media");
        using var admin = new HttpClient { BaseAddress = nodeUrl, Timeout = TimeSpan.FromSeconds(30) };
        using var cluster = new HttpClient { BaseAddress = nodeUrl, Timeout = TimeSpan.FromSeconds(30) };
        cluster.DefaultRequestHeaders.Add("X-Snacks-Secret", ClusterAuthFilter.EncodeSecretForHeader(secret));
        var client = new NodeChunkClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan }, nodeUrl, () => secret);

        async Task<NodePlaybackCapabilities> ConfigureAsync(string encoder)
        {
            var config = new ClusterConfig
            {
                Enabled = true, Role = "node", NodeName = "two-instance-node", SharedSecret = secret, AutoDiscovery = false,
                MasterUrl = master.BaseAddress.GetLeftPart(UriPartial.Authority), AcceptPlaybackChunks = true, PlaybackEncoder = encoder,
                SharedStorageEnabled = true, SharedStorageInputPaths = [root],
            };
            var saved = await admin.PostAsJsonAsync("/api/cluster-admin/config", config, Json);
            using (var body = JsonDocument.Parse(await saved.Content.ReadAsStringAsync()))
                body.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(60))
            {
                var heartbeat = await cluster.GetFromJsonAsync<ClusterNode>("/api/cluster/heartbeat", Json);
                if (heartbeat?.Capabilities?.Playback is { State: "ready" } advert && advert.EncoderPreference == encoder)
                {
                    Note($"node {encoder}: ready after {clock.Elapsed.TotalSeconds:0.0} s — encoders {string.Join(", ", advert.Encoders.Select(e => $"{e.Encoder} usable={e.Usable}"))}; "
                         + $"maxConcurrentChunks {advert.MaxConcurrentChunks}; compatibility id equal: {advert.CompatibilityId == ClusterPlaybackProtocol.CompatibilityId}");
                    advert.CompatibilityId.Should().Be(ClusterPlaybackProtocol.CompatibilityId, "the node is this build");
                    return advert;
                }
                await Task.Delay(250);
            }
            throw new TimeoutException("the node never became ready");
        }

        async Task<(string Remote, RemoteChunkResult Result, long Wall)> RemoteAsync(PlaybackInput input, SegmentPlan plan, VideoTranscodeSpec spec, int k, int m,
                                                                                     NodePlaybackEncoder producer, bool shared)
        {
            var chunk = ChunkWorks.Transcode(input, plan, spec, k, m);
            string? token = null;
            if (!shared)
            {
                token = (await master.Tokens.IssueAsync(input, "two-instance-node", IPAddress.Loopback, DateTime.UtcNow.AddMinutes(2), CancellationToken.None)).Grant!.Token;
                tokens.Add(token);
            }
            var wire = NodeChunkWire.Create(chunk, new NodeChunkProducer { SignatureId = producer.SignatureId, Encoder = producer.Encoder, DeviceId = producer.DeviceId },
                                            new NodeChunkSource { MediaSourceToken = token, SharedPath = shared ? input.Path : null }, null, 0, TimeSpan.FromSeconds(120));
            var remote = media.NewDirectory("two-remote");
            var clock = Stopwatch.StartNew();
            var result = await RemoteChunkTransport.RunAsync(client, wire, new DirectorySegmentSink(remote), null, CancellationToken.None);
            if (token != null) master.Tokens.Revoke(token);
            return (remote, result, clock.ElapsedMilliseconds);
        }

        async Task<string> LocalAsync(PlaybackInput input, SegmentPlan plan, VideoTranscodeSpec spec, int k, int m)
        {
            var local = media.NewDirectory("two-local");
            var run = FfmpegPlaybackArgs.TranscodeChunk(input, plan, k, m, spec);
            run = run with { Splitter = run.Splitter with { SpillDirectory = local } };
            var result = await PlaybackFfmpegRunner.RunAsync(wrapper, run, new DirectorySegmentSink(local), CancellationToken.None);
            result.Primary.Issues.Should().BeEmpty(result.StandardError);
            return local;
        }

        // 1. libx264 (the node's software preference): byte-identical over HTTP and over shared storage.
        var software = await ConfigureAsync(ClusterConfig.PlaybackEncoderSoftware);
        var x264 = software.Encoders.Single(e => e.Encoder == PlaybackEncoders.Libx264 && e.Usable);
        var cases = new (string Name, SegmentPlanMode Mode, int Id)[]
        {
            ("h264.mkv", SegmentPlanMode.Copy, 81), ("h264-offset.mp4", SegmentPlanMode.Copy, 82), ("longgop-600.ts", SegmentPlanMode.Copy, 83),
            ("hevc-opengop.mkv", SegmentPlanMode.Copy, 84), ("h264.mkv", SegmentPlanMode.TwoLevel, 85),
        };
        foreach (var (name, mode, id) in cases)
        {
            var input = MasterHarness.Library(work.Path, media.Get(name), id);
            master.Catalog.Add(input, root);
            var plan = await PlanOfAsync(input.Path, mode);
            var k = mode == SegmentPlanMode.TwoLevel
                ? Enumerable.Range(1, plan.Count - 2).First(n => !plan.ChunkStart[n] && plan.Boundaries[n] > 2)
                : Enumerable.Range(1, plan.Count - 2).First(n => plan.ChunkStart[n] && plan.Boundaries[n] > 3);
            var m = Math.Min(3, plan.Count - k);
            var spec = ChunkWorks.Spec360();
            var local = await LocalAsync(input, plan, spec, k, m);
            foreach (var shared in new[] { false, true })
            {
                var served = master.Tokens.Egress.TotalBytes;
                var (remote, result, wall) = await RemoteAsync(input, plan, spec, k, m, x264, shared);
                result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, $"{name} {(shared ? "shared" : "http")}: {result.Outcome.Error} {result.Outcome.StandardError}");
                File.ReadAllBytes(Path.Combine(remote, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(local, "init.mp4")));
                for (var n = k; n < k + m; n++)
                    File.ReadAllBytes(Path.Combine(remote, n + ".m4s")).Should().Equal(File.ReadAllBytes(Path.Combine(local, n + ".m4s")), $"{name} segment {n}");
                var egress = master.Tokens.Egress.TotalBytes - served;
                if (shared) egress.Should().Be(0, "a shared-storage chunk reads nothing through the master");
                else egress.Should().BeGreaterThan(0);
                Note($"libx264 {name} {mode} [{k},{k + m}) via {(shared ? "shared storage" : "media source")}: identical bytes; POST→first segment "
                     + $"{result.FirstSegmentMilliseconds} ms, total {wall} ms (node encode {result.NodeElapsedMilliseconds} ms), ingest {result.BytesFetched} B, "
                     + $"source egress {egress} B of {input.Version.Size} B");
            }
        }

        // 2. The node's hardware encoder (VideoToolbox, auto preference): the same sample tables as a local VideoToolbox run.
        var hardware = await ConfigureAsync(ClusterConfig.PlaybackEncoderAuto);
        if (hardware.Encoders.FirstOrDefault(e => e.Encoder == PlaybackEncoders.VideoToolboxH264 && e.Usable) is { } vt)
        {
            var input = MasterHarness.Library(work.Path, media.Get("h264.mkv"), 86);
            master.Catalog.Add(input, root);
            var plan = await PlanOfAsync(input.Path, SegmentPlanMode.Copy);
            var k = Enumerable.Range(1, plan.Count - 2).First(n => plan.ChunkStart[n] && plan.Boundaries[n] > 3);
            var m = Math.Min(3, plan.Count - k);
            var spec = ChunkWorks.Spec360(PlaybackEncoders.VideoToolboxH264);
            var local = await LocalAsync(input, plan, spec, k, m);
            var (remote, result, wall) = await RemoteAsync(input, plan, spec, k, m, vt, shared: false);
            result.Outcome.Kind.Should().Be(ChunkOutcomeKind.Completed, result.Outcome.Error);
            var initA = File.ReadAllBytes(Path.Combine(local, "init.mp4"));
            var defaults = Fmp4InitParser.Parse(initA).Track.Defaults;
            Fmp4InitParser.Parse(File.ReadAllBytes(Path.Combine(remote, "init.mp4"))).IsCompatibleWith(Fmp4InitParser.Parse(initA)).Should().BeTrue();
            for (var n = k; n < k + m; n++) Table(remote, n, defaults).Should().Be(Table(local, n, defaults), $"VideoToolbox segment {n}");
            Note($"h264_videotoolbox h264.mkv [{k},{k + m}) via media source: compatible init, identical sample tables; POST→first segment {result.FirstSegmentMilliseconds} ms, "
                 + $"total {wall} ms, ingest {result.BytesFetched} B");
        }
        else
        {
            Note("node offers no usable h264_videotoolbox (not macOS hardware): VideoToolbox case not run");
        }

        // 3. Turning "accept" off on the node: its routes are gone (404 before the secret is even checked).
        var off = new ClusterConfig { Enabled = true, Role = "node", NodeName = "two-instance-node", SharedSecret = secret, AutoDiscovery = false, AcceptPlaybackChunks = false };
        (await admin.PostAsJsonAsync("/api/cluster-admin/config", off, Json)).EnsureSuccessStatusCode();
        using (var gone = await cluster.GetAsync("/api/cluster/media-chunks/" + ChunkWork.NewId())) gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Note("node accept off: routes 404");

        if (Environment.GetEnvironmentVariable("SNACKS_TWO_INSTANCE_REPORT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, report.ToString());
        // The script greps the node's log for every token it was given (none may appear); the file is 0600 and deleted by it.
        if (Environment.GetEnvironmentVariable("SNACKS_TWO_INSTANCE_TOKENS") is { Length: > 0 } list)
        {
            await File.WriteAllLinesAsync(list, tokens);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(list, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
