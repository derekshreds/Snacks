using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Encoder signatures, the forced-IDR self-test (pass, unreliable and unusable encoders; cached per signature across
///     restarts), the startup micro-benchmark's budget, per-segment producer inits when a rung's segments come from two
///     encoders, and the 1-segment chunks of an unreliable encoder.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class PlaybackEncoderTests(PlaybackTestMedia media) : IDisposable
{
    private readonly string _cache = EngineTestSupport.TempDirectory("encoders");

    public void Dispose()
    {
        try { Directory.Delete(_cache, recursive: true); } catch { /* best effort */ }
    }

    private static async Task<PlaybackEnvironment> EnvironmentAsync() => await new PlaybackCapabilityProbe(new FfmpegCapabilityService()).GetAsync();

    private static PlaybackEncoderRegistry Registry(string metadata, PlaybackEnvironment env, string? ffmpeg = null, TimeSpan? benchmarkBudget = null)
    {
        var options = new PlaybackEncoderOptions { BenchmarkWhenEnabled = false, RunTimeout = TimeSpan.FromSeconds(30) };
        if (benchmarkBudget is { } budget) options.BenchmarkBudget = budget;
        return new(options, () => metadata, _ => Task.FromResult(env), binaries: new TestPlaybackBinaries { Ffmpeg = ffmpeg });
    }

    private static IEnumerable<string> Encoders()
    {
        yield return PlaybackEncoders.Libx264;
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxH264)) yield return PlaybackEncoders.VideoToolboxH264;
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxHevc)) yield return PlaybackEncoders.VideoToolboxHevc;
    }

    /// <summary> Writes an executable stand-in tool that runs <paramref name="body"/> (POSIX sh). </summary>
    private string Tool(string name, string body)
    {
        var path = Path.Combine(media.NewDirectory("tool"), name);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [FfmpegFact]
    public async Task Every_encoder_this_host_uses_passes_its_forced_idr_self_test_once_per_signature()
    {
        var env = await EnvironmentAsync();
        env.BuildHash.Should().MatchRegex("^[0-9a-f]{16}$");
        env.SignatureOf(PlaybackEncoders.Libx264).Id.Should().NotBe(env.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id);
        (env with { BuildHash = "0000000000000000" }).SignatureOf(PlaybackEncoders.Libx264).Id.Should().NotBe(env.SignatureOf(PlaybackEncoders.Libx264).Id,
            "another ffmpeg build is another signature");

        var metadata = media.NewDirectory("selftest");
        var registry = Registry(metadata, env);
        foreach (var encoder in Encoders())
        {
            var result = await registry.SelfTestAsync(encoder, CancellationToken.None);
            result.Should().Match<EncoderSelfTest>(r => r.Usable && r.ForcedIdrReliable && r.InitStable, $"{encoder}: {result.Error}");
            result.Codec.Should().Be(PlaybackEncoders.IsHevc(encoder) ? "hvc1.1.6.L63.B0" : "avc1.64001F", "the test rung (640×360, 1 Mb/s) declares what the encoder emits");
            registry.Traits(encoder).Should().Be(new EncoderTraits(true, true));
        }
        File.Exists(Path.Combine(metadata, "playback", "encoders.json")).Should().BeTrue("results are kept across restarts");

        // A new registry (a restart) reads the results instead of running ffmpeg again.
        var restarted = Registry(metadata, env, ffmpeg: Path.Combine(media.Directory, "no-such-ffmpeg"));
        foreach (var encoder in Encoders())
            (await restarted.SelfTestAsync(encoder, CancellationToken.None)).ForcedIdrReliable.Should().BeTrue($"{encoder} is cached for this signature");
        restarted.RunningProcessIds.Should().BeEmpty();
    }

    [FfmpegFact]
    public async Task An_encoder_that_misplaces_forced_idrs_gets_one_segment_chunks_and_one_that_cannot_run_is_not_offered()
    {
        if (OperatingSystem.IsWindows()) return;
        var env = await EnvironmentAsync();
        // A stand-in "encoder" whose keyframes are where it likes (every 30 frames), not where they were forced.
        var wrong = Path.Combine(media.NewDirectory("wrong-idr"), "wrong.mp4");
        FfmpegTestSupport.Run(["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24000/1001:duration=4",
                               "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-bf", "0",
                               "-output_ts_offset", "10", "-video_track_timescale", "90000",
                               "-movflags", "frag_keyframe+empty_moov+default_base_moof+frag_discont+negative_cts_offsets", "-f", "mp4", wrong]);
        var unreliable = Registry(media.NewDirectory("unreliable"), env, Tool("ffmpeg", $"cat '{wrong}'"));
        var result = await unreliable.SelfTestAsync(PlaybackEncoders.Libx264, CancellationToken.None);
        result.Usable.Should().BeTrue(result.Error);
        result.ForcedIdrReliable.Should().BeFalse("its IDRs are not on the forced boundaries");
        result.Error.Should().Contain("MissingSyncSample");
        unreliable.Traits(PlaybackEncoders.Libx264).Should().Be(new EncoderTraits(false, true));

        var broken = Registry(media.NewDirectory("broken"), env, Tool("ffmpeg", "echo 'no hardware encoder' >&2; exit 1"));
        var failed = await broken.SelfTestAsync(PlaybackEncoders.VideoToolboxHevc, CancellationToken.None);
        failed.Usable.Should().BeFalse();
        failed.Error.Should().Contain("no hardware encoder");

        // The scheduler sizes chunks of an unreliable encoder's rungs to one segment.
        var executor = new FakeChunkExecutor();
        await using var engine = EngineTestSupport.Engine(executor, _cache, transcodeSlots: 1);
        engine.EncodersOverride = unreliable;
        var plan = EngineTestSupport.CopyPlan(segments: 12, every: 2);
        var set = engine.Open(EngineTestSupport.RungRequest(plan) with
        {
            Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung() with { Encoder = PlaybackEncoders.Libx264 })],
        });
        for (var i = 0; i < 3; i++)
        {
            var run = await executor.NextAsync();
            (run.Work.End - run.Work.Start).Should().Be(1, "every chunk of an unreliable encoder covers one segment");
            await run.WriteAsync(run.Work.Start);
            run.Complete();
        }
    }

    [FfmpegFact]
    public async Task An_encoder_whose_init_depends_on_where_it_starts_is_init_unstable_and_its_rungs_get_per_segment_inits()
    {
        if (OperatingSystem.IsWindows()) return;
        var env = await EnvironmentAsync();
        // Real self-test outputs of libx264: from the start as the self-test runs it, and from boundary 2 with another
        // preset (another PPS: a producer whose init differs when it starts elsewhere).
        var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 640, Height = 360, Bitrate = 1_000_000, Level = "3.1" };
        var plan = PlaybackEncoderRegistry.SelfTestPlan();
        var folder = media.NewDirectory("unstable");
        var whole = Path.Combine(folder, "whole.mp4");
        var later = Path.Combine(folder, "later.mp4");
        void Produce(PlaybackRun run, string output, bool otherPreset)
        {
            var args = run.Arguments.Arguments.Select(a => otherPreset && a == "veryfast" ? "ultrafast" : a).ToList();
            args[^1] = output;
            FfmpegTestSupport.Run(["-y", .. args]);
        }
        Produce(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 0), whole, otherPreset: false);
        Produce(FfmpegPlaybackArgs.SelfTestRun(spec, plan, 2), later, otherPreset: true);
        var tool = Tool("ffmpeg", $"case \"$*\" in *trim=start*) cat '{later}' ;; *) cat '{whole}' ;; esac");
        var registry = Registry(media.NewDirectory("unstable-meta"), env, tool);
        var result = await registry.SelfTestAsync(PlaybackEncoders.Libx264, CancellationToken.None);
        result.Should().Match<EncoderSelfTest>(r => r.Usable && r.ForcedIdrReliable && !r.InitStable, result.Error ?? "");
        registry.Traits(PlaybackEncoders.Libx264).Should().Be(new EncoderTraits(true, false), "its rungs list init/{n}.mp4 per segment");
    }

    [FfmpegFact]
    public async Task The_startup_micro_benchmark_seeds_every_rung_class_its_budget_stops_it_and_so_does_the_module()
    {
        // "All three classes within the 15 s budget" cannot be asserted by the clock: on a loaded host (VideoToolbox also encoding
        // another cluster's chunks: 720p measured 1.1×, ≈ 7× when idle) the budget runs out before the 480p class. The budget is
        // wall time by design (a start-up benchmark must end, unmeasured classes keep the
        // default until a chunk is measured); the two properties are asserted apart: with a budget that cannot bind, every class
        // is seeded; a budget that has run out stops it before any measurement, with no process left.
        var env = await EnvironmentAsync();
        var registry = Registry(media.NewDirectory("bench"), env, benchmarkBudget: TimeSpan.FromMinutes(10));
        await registry.BenchmarkAsync(CancellationToken.None);
        var speeds = registry.Speeds;
        var h264 = env.SignatureOf(env.Capabilities.H264Encoder!).Id;
        foreach (var rungClass in new[] { "1080-h264", "720-h264", "480-h264" })
            speeds.Should().ContainKey($"{h264}|synthetic|{rungClass}|plain").WhoseValue.Speed.Should().BeGreaterThan(0.5);
        registry.RunningProcessIds.Should().BeEmpty();
        var rung = new VideoTranscodeSpec { Encoder = env.Capabilities.H264Encoder!, Width = 1280, Height = 720, Bitrate = 4_000_000, Level = "3.1" };
        registry.Speed(rung.Encoder, "1080-h264-sdr", rung).Should().Be(speeds[$"{h264}|synthetic|720-h264|plain"].Speed, "the seed stands in until a chunk is measured");
        registry.Speed(rung.Encoder, "1080-h264-sdr", rung with { ToneMapper = ToneMapper.Zscale }).Should().BeLessThan(registry.Speed(rung.Encoder, "1080-h264-sdr", rung));
        registry.RecordChunk(rung, "1080-h264-sdr", 3.0, sharing: 2);
        registry.Speed(rung.Encoder, "1080-h264-sdr", rung).Should().Be(6.0, "a measured chunk (normalized by the chunks sharing its device) replaces the seed");

        // The budget: one that has run out stops the benchmark before it measures anything.
        var spent = Registry(media.NewDirectory("bench-spent"), env, benchmarkBudget: TimeSpan.FromMilliseconds(1));
        await spent.BenchmarkAsync(CancellationToken.None);
        spent.Speeds.Should().BeEmpty("the budget bounds the benchmark: nothing is measured once it ran out");
        spent.RunningProcessIds.Should().BeEmpty();

        // Module off mid-benchmark: its process is killed at once.
        var stopping = Registry(media.NewDirectory("bench-stop"), env);
        var run = stopping.BenchmarkAsync(CancellationToken.None);
        await EngineTestSupport.WaitUntilAsync(() => stopping.RunningProcessIds.Count > 0, "a benchmark encode runs");
        stopping.Stop();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        stopping.RunningProcessIds.Should().BeEmpty();
    }

    /// <summary> Runs every other transcode chunk with VideoToolbox instead of libx264 into the same rendition (two producers). </summary>
    private sealed class AlternatingExecutor(LocalChunkExecutor inner) : IChunkExecutor
    {
        private int _count;
        public ConcurrentQueue<string> Encoders { get; } = new();
        public string Name => "alternating";

        public Task<ChunkOutcome> ExecuteAsync(ChunkWork work, ISegmentSink primary, ISegmentSink? secondary, CancellationToken cancellationToken)
        {
            if (work.Primary.Transcode is { } spec && Interlocked.Increment(ref _count) % 2 == 0)
            {
                var other = spec with { Encoder = PlaybackEncoders.VideoToolboxH264 };
                work = work with { Primary = RenditionDescriptor.ForTranscode(work.Primary.Input, work.Primary.Plan, other, "alternating") };
            }
            Encoders.Enqueue(work.Primary.Transcode?.Encoder ?? "copy");
            return inner.ExecuteAsync(work, primary, secondary, cancellationToken);
        }
    }

    [FfmpegFact]
    public async Task A_rung_whose_segments_come_from_two_encoders_maps_each_segment_to_its_producers_init()
    {
        if (!OperatingSystem.IsMacOS() || !PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxH264)) return;
        var input = media.Input("engine.mkv", fileId: 51);
        var index = new KeyframeIndex { FileId = 51, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(input.Path) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(input.Path), SegmentPlanMode.Copy, 24);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 320, Height = 180, Bitrate = 600_000, Level = "3.1" };

        async Task<(List<byte[]> Inits, List<byte[]> Segments, PlaybackEngineMetrics Metrics)> PlayAsync(bool perSegmentInit, string label)
        {
            await using var executor = new LocalChunkExecutor(new LocalChunkExecutorOptions { Priority = null });
            var alternating = new AlternatingExecutor(executor);
            await using var engine = new PlaybackEngine(new PlaybackEngineOptions
            {
                TickInterval = TimeSpan.FromMilliseconds(40), WindowAheadSeconds = 10, WindowBehindSeconds = 4, RetryDelay = TimeSpan.FromMilliseconds(50),
                LaterChunkSeconds = 6, FirstChunkMaxSeconds = 4, FailureLimit = 1, FailureCooldown = TimeSpan.FromSeconds(30),
            }, alternating, () => Path.Combine(_cache, label), () => new SchedulerLimits(1, 8), () => 1L << 30);
            var set = engine.Open(new PlaybackStreamSetRequest
            {
                OwnerId = "ps_mixed", Input = input, Plan = plan, FfmpegSignature = "test-ffmpeg",
                Video = [new VideoRenditionRequest("180", Transcode: rung, PerSegmentInit: perSegmentInit)],
            });
            var video = set.Video[0];
            video.Descriptor.PerSegmentInit.Should().Be(perSegmentInit);
            var inits = new List<byte[]>();
            var segments = new List<byte[]>();
            for (var n = 0; n < 8; n++)
            {
                engine.ReportProgress(set, plan.Boundaries[n], Snacks.MediaServer.Playback.Engine.PlaybackClientState.Playing);
                using var segment = await engine.GetSegmentAsync(set, video, n, CancellationToken.None);
                if (segment.Outcome != SegmentWaitOutcome.Ready) break;
                using var init = await engine.GetSegmentInitAsync(set, video, n, CancellationToken.None);
                init.Outcome.Should().Be(SegmentWaitOutcome.Ready);
                inits.Add(await Read(init.Stream!));
                segments.Add(await Read(segment.Stream!));
            }
            return (inits, segments, engine.GetMetrics());
        }

        // With per-segment inits every segment plays with its own producer's init.
        var (inits, segments, metrics) = await PlayAsync(perSegmentInit: true, "psi");
        segments.Should().HaveCount(8);
        inits.Select(i => Convert.ToHexString(i)).Distinct().Should().HaveCount(2, "two encoders made the rung");
        var dir = media.NewDirectory("mixed");
        for (var n = 0; n < segments.Count; n++)
        {
            var file = Path.Combine(dir, $"{n}.mp4");
            await File.WriteAllBytesAsync(file, inits[n].Concat(segments[n]).ToArray());
            Decode(file).Should().BeEmpty($"segment {n} decodes with the init /init/{n}.mp4 names");
        }
        metrics.Counters.JobsFailed.Should().Be(0);

        // With one shared init (a single EXT-X-MAP), the second producer's chunk is refused: why playlists must say which.
        var (_, single, singleMetrics) = await PlayAsync(perSegmentInit: false, "single");
        singleMetrics.Counters.JobsFailed.Should().BeGreaterThan(0, "a VideoToolbox chunk's init is incompatible with the rung's x264 init");
        single.Count.Should().BeLessThan(8);
    }

    private static async Task<byte[]> Read(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static string Decode(string path)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfmpegPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-i", path, "-f", "null", "-" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return error.Trim();
    }

    /// <summary> The registries' metadata folder, inside this class's cache folder (deleted with it). </summary>
    private string RegistryMetadata => Directory.CreateDirectory(Path.Combine(_cache, "registry-metadata")).FullName;

    private static readonly PlaybackEnvironment VideoToolboxEnv = new(
        new PlaybackCapabilities { H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true, Overlay = true },
        "ffmpeg version test", new HashSet<string> { "scale_vt", "hwdownload", "zscale", "tonemap", "overlay" }, "fedcba9876543210");

    // A self-test or tone-mapper validation that failed for a reason that may pass (the encoder busy, a timeout) is trusted for an
    // hour and until the next media server start; the admin's "re-test" forgets every result. Passes and deterministic failures are
    // kept per build. These tests forget the process-wide tone-mapper results (as PlaybackEncoderRegistry.Retest does): that is one
    // reason this class runs in the PlaybackMedia collection, never beside ToneMapExecutionTests and its "reuse" registry.
    [Fact]
    public void A_transient_self_test_failure_expires_and_retest_forgets_every_result()
    {
        var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false, TransientFailureLifetime = TimeSpan.FromHours(1) },
                                                   () => RegistryMetadata, _ => Task.FromResult(VideoToolboxEnv));
        registry.UseEnvironment(VideoToolboxEnv);
        var vt = VideoToolboxEnv.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id;
        var hevc = VideoToolboxEnv.SignatureOf(PlaybackEncoders.VideoToolboxHevc).Id;

        // VideoToolbox busy with a batch encode at module start: "did not run" — trusted for an hour, then tested again.
        registry.Record(new EncoderSelfTest(vt, PlaybackEncoders.VideoToolboxH264, false, false, false, null, "the encoder did not run", DateTime.UtcNow - TimeSpan.FromHours(2), 5, Transient: true));
        registry.Result(PlaybackEncoders.VideoToolboxH264).Should().BeNull("an expired transient failure is not trusted: EnsureTested runs it again");
        registry.Record(new EncoderSelfTest(vt, PlaybackEncoders.VideoToolboxH264, false, false, false, null, "the encoder did not run", DateTime.UtcNow, 5, Transient: true));
        registry.Result(PlaybackEncoders.VideoToolboxH264)!.Usable.Should().BeFalse("a fresh one is");
        // A deterministic result (it ran; forced IDRs missed) is kept.
        registry.Record(new EncoderSelfTest(hevc, PlaybackEncoders.VideoToolboxHevc, true, false, true, "hvc1.1.6.L63.B0", "missed", DateTime.UtcNow - TimeSpan.FromDays(30), 5));
        registry.Result(PlaybackEncoders.VideoToolboxHevc).Should().NotBeNull();

        // Every media server start forgets the transient ones only; "re-test encoders" forgets all.
        registry.ForgetResults(all: false).Should().Be(1);
        registry.Result(PlaybackEncoders.VideoToolboxH264).Should().BeNull();
        registry.Result(PlaybackEncoders.VideoToolboxHevc).Should().NotBeNull();
        registry.Retest().Should().Be(1);
        registry.Result(PlaybackEncoders.VideoToolboxHevc).Should().BeNull();
        new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => RegistryMetadata, _ => Task.FromResult(VideoToolboxEnv)) { }
            .Invoking(r => { r.UseEnvironment(VideoToolboxEnv); return r.Result(PlaybackEncoders.VideoToolboxHevc); }).Invoke().Should().BeNull("the forgetting was saved");
    }

    [Fact]
    public async Task A_transient_tone_mapper_failure_is_validated_again_once_it_expired()
    {
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        var runs = 0;
        var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => RegistryMetadata, _ => Task.FromResult(VideoToolboxEnv))
        {
            ToneMapperRunOverride = (mapper, consumer, _) =>
            {
                if (mapper == ToneMapper.VideoToolbox) Interlocked.Increment(ref runs);
                var vt = mapper == ToneMapper.VideoToolbox;
                // VideoToolbox "took longer than 20 s" two hours ago: a transient failure, already expired.
                return Task.FromResult(new ToneMapperValidation(ToneMappers.Name(mapper), consumer, !vt, vt ? null : 64, vt ? null : 192, vt ? "the graph took longer than 20 s" : null,
                                                                DateTime.UtcNow - (vt ? TimeSpan.FromHours(2) : TimeSpan.Zero), 1, Transient: vt));
            },
        };
        if (!OperatingSystem.IsMacOS()) return;                         // VideoToolbox runs only on macOS
        (await registry.ToneMappersAsync(CancellationToken.None)).Mappers.Should().NotContain(m => m.Mapper == ToneMapper.VideoToolbox);
        var first = runs;
        first.Should().BeGreaterThan(0);
        await registry.ToneMappersAsync(CancellationToken.None);
        runs.Should().BeGreaterThan(first, "the expired transient failure ran again");
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        await registry.DisposeAsync();
    }

    [FfmpegFact]
    public async Task A_registry_with_a_stubbed_validation_never_takes_another_registrys_results()
    {
        // A stubbed registry must not read the results a real one has just validated in this process (nor the reuse check of
        // ToneMapExecutionTests find them forgotten by this class): a stub decides alone.
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        var env = await new PlaybackCapabilityProbe(new Snacks.Services.FfmpegCapabilityService()).GetAsync();
        await using var real = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(RegistryMetadata, "real"), _ => Task.FromResult(env));
        var validated = await real.ToneMappersAsync(CancellationToken.None);
        if (validated.Mappers.Count == 0) return;                      // no tone mapper on this host: nothing to share
        var stubbedRuns = 0;
        await using var stubbed = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => Path.Combine(RegistryMetadata, "stub"), _ => Task.FromResult(env))
        {
            ToneMapperRunOverride = (mapper, consumer, _) =>
            {
                Interlocked.Increment(ref stubbedRuns);
                return Task.FromResult(new ToneMapperValidation(ToneMappers.Name(mapper), consumer, false, 60, 148, "stub: misses the bands", DateTime.UtcNow, 1));
            },
        };
        (await stubbed.ToneMappersAsync(CancellationToken.None)).Mappers.Should().BeEmpty("every validation is the stub's, none the real registry's");
        stubbedRuns.Should().BeGreaterThan(0);
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
    }

    /******************************************************************
     *  A disposed registry writes nothing
     ******************************************************************/

    [Fact]
    public async Task A_disposed_registry_waits_for_the_validation_it_stopped_and_saves_nothing_after()
    {
        // Test hosts' temp folders came back after they were deleted (config/cluster-playback/playback/encoders.json): a validation
        // still running when its registry was disposed saved its results afterwards. This stub takes 300 ms to stop.
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        var folder = Path.Combine(RegistryMetadata, "disposed");
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => folder, _ => Task.FromResult(VideoToolboxEnv))
        {
            ToneMapperRunOverride = async (_, _, lifetime) =>
            {
                running.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, lifetime);          // until the registry stops it
                }
                catch (OperationCanceledException)
                {
                    await Task.Delay(300, CancellationToken.None);        // a slow stop
                    stopped.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("never reached");
            },
        };
        var validation = registry.ToneMappersAsync(CancellationToken.None);
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await registry.DisposeAsync();
        stopped.Task.IsCompleted.Should().BeTrue("disposal waited for the validation it stopped");
        Directory.Exists(folder).Should().BeFalse("nothing is saved once the registry is disposed");
        await FluentActions.Awaiting(() => validation).Should().ThrowAsync<OperationCanceledException>();
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
    }

    private static async Task<byte[]> ReadAsync(PlaybackFileResult result, string what)
    {
        using (result)
        {
            result.Outcome.Should().Be(SegmentWaitOutcome.Ready, $"{what}: {result.Error}");
            using var copy = new MemoryStream();
            await result.Stream!.CopyToAsync(copy);
            return copy.ToArray();
        }
    }

    /******************************************************************
     *  Two producers of a per-segment-init rung
     ******************************************************************/

    // Two producers of a per-segment-init rung never share init.mp4; an init no producer matches heals once.
    [FfmpegFact]
    public async Task Two_producers_whose_inits_differ_started_together_each_keep_their_own_init()
    {
        // Two producers that both read no primary would both rename init.mp4 (the last wins) and both map their segments to it, so
        // one producer's segments would be served with the other's init (a silent decode failure). The primary is claimed under the
        // lock and the publish is compare-and-swap.
        var inits = new List<byte[]>();
        foreach (var (w, h) in new[] { (320, 180), (426, 240) })
        {
            var dir = media.NewDirectory("two-inits-init");
            var plan0 = SegmentPlanner.Plan(null, 4, SegmentPlanMode.Fixed, 24, 0);
            var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = w, Height = h, Bitrate = 400_000, Level = "3.0" };
            var run = FfmpegPlaybackArgs.TranscodeChunk(media.Input("engine.mkv"), plan0, 0, 1, spec);
            await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, run with { Splitter = run.Splitter with { SpillDirectory = dir } }, new DirectorySegmentSink(dir), CancellationToken.None);
            inits.Add(await File.ReadAllBytesAsync(Path.Combine(dir, "init.mp4")));
        }
        inits[0].Should().NotEqual(inits[1]);
        var infos = inits.Select(Fmp4InitParser.Parse).ToList();

        for (var attempt = 0; attempt < 12; attempt++)
        {
            var fake = new FakeChunkExecutor();
            await using var engine = EngineTestSupport.Engine(fake, Path.Combine(_cache, "two-inits-" + attempt), transcodeSlots: 2,
                                                              configure: o => { o.WindowAheadSeconds = 120; o.FirstChunkMaxSeconds = 5; });
            var plan = EngineTestSupport.CopyPlan();
            var set = engine.Open(new PlaybackStreamSetRequest
            {
                OwnerId = "ps_two_inits", Input = EngineTestSupport.Input(81 + attempt), Plan = plan, FfmpegSignature = "ffmpeg test",
                Video = [new VideoRenditionRequest("360", Transcode: EngineTestSupport.Rung(), PerSegmentInit: true)],
            });
            var video = set.Video[0];
            var first  = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
            var second = engine.GetSegmentAsync(set, video, 6, CancellationToken.None);
            var a = await fake.NextAsync();
            var b = await fake.NextAsync();
            using var gate = new ManualResetEventSlim();
            var writes = new[] { (a, 0), (b, 1) }.Select(p => Task.Run(async () =>
            {
                gate.Wait();
                await p.Item1.Primary.WriteInitAsync(inits[p.Item2], infos[p.Item2], CancellationToken.None);
                await p.Item1.WriteAsync(p.Item1.Work.Start);
                p.Item1.Complete();
            })).ToList();
            gate.Set();
            await Task.WhenAll(writes);
            (await first).Dispose();
            (await second).Dispose();
            foreach (var (run, which) in new[] { (a, 0), (b, 1) })
            {
                var init = await ReadAsync(await engine.GetSegmentInitAsync(set, video, run.Work.Start, CancellationToken.None), $"init of {run.Work.Start}");
                init.Should().Equal(inits[which], $"attempt {attempt}: segment {run.Work.Start} is served with its own producer's init");
            }
        }
    }

    /******************************************************************
     *  An init no producer matches heals once
     ******************************************************************/

    [FfmpegFact]
    public async Task A_cached_init_no_producer_matches_is_dropped_once_and_produced_again_when_nothing_was_served()
    {
        // An option or graph change under an unchanged key leaves the cached init; were it kept, every new chunk would fail
        // InitIncompatible for good and the pinned rendition would never evict.
        var dir = media.NewDirectory("cached-init-init");
        var plan0 = SegmentPlanner.Plan(null, 4, SegmentPlanMode.Fixed, 24, 0);
        var inits = new List<byte[]>();
        foreach (var (w, h) in new[] { (320, 180), (426, 240) })
        {
            var outDir = media.NewDirectory("cached-init-" + w);
            var run = FfmpegPlaybackArgs.TranscodeChunk(media.Input("engine.mkv"), plan0, 0, 1,
                new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = w, Height = h, Bitrate = 400_000, Level = "3.0" });
            await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, run with { Splitter = run.Splitter with { SpillDirectory = outDir } }, new DirectorySegmentSink(outDir), CancellationToken.None);
            inits.Add(await File.ReadAllBytesAsync(Path.Combine(outDir, "init.mp4")));
        }
        var fake = new FakeChunkExecutor();
        var root = Path.Combine(_cache, "cached-init");
        await using var engine = EngineTestSupport.Engine(fake, root);
        var plan = EngineTestSupport.CopyPlan();
        var set = engine.Open(EngineTestSupport.RungRequest(plan, owner: "ps_cached_init", fileId: 111));
        var video = set.Video[0];
        // The rendition's cached init is an old producer's.
        var initPath = Path.Combine(engine.Cache.RenditionDirectory(video.Key), "init.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(initPath)!);
        await File.WriteAllBytesAsync(initPath, inits[0]);
        var segment = engine.GetSegmentAsync(set, video, 0, CancellationToken.None);
        var first = await fake.NextAsync();
        (await first.Primary.WriteInitAsync(inits[1], Fmp4InitParser.Parse(inits[1]), CancellationToken.None)).Should().Be(InitWriteOutcome.Incompatible);
        // The splitter's issue, as the real executor reports it.
        first.Finish(new ChunkOutcome(ChunkOutcomeKind.Failed, "InitIncompatible", [new SplitterIssue(SplitterIssueKind.InitIncompatible, "the run's init does not match the stored init")], 0, "", 1));
        var retry = await fake.NextAsync(TimeSpan.FromSeconds(5));
        retry.Should().NotBeSameAs(first);
        (await retry.Primary.WriteInitAsync(inits[1], Fmp4InitParser.Parse(inits[1]), CancellationToken.None)).Should().Be(InitWriteOutcome.Written, "the old init was dropped");
        await retry.WriteAsync(0);
        retry.Complete();
        (await segment).Outcome.Should().Be(SegmentWaitOutcome.Ready);
        (await File.ReadAllBytesAsync(initPath)).Should().Equal(inits[1]);
    }
}

/// <summary> A session whose rung's encoder is init-unstable lists a producer init per segment, and serves it (contract v2.1). </summary>
[Collection("EnvConfigOverrides")]
public sealed class PerSegmentInitSessionTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    [FfmpegFact]
    public async Task An_init_unstable_encoders_rung_lists_init_n_per_segment_and_serves_it()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("engine.mkv"));
        var env = await h.Services.GetRequiredService<PlaybackCapabilityProbe>().GetAsync();
        var registry = h.Services.GetRequiredService<PlaybackEncoderRegistry>();
        registry.UseEnvironment(env);
        var encoder = env.Capabilities.H264Encoder!;
        registry.Record(new EncoderSelfTest(env.SignatureOf(encoder).Id, encoder, true, true, InitStable: false, null, null, DateTime.UtcNow, 1));

        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.TranscodeOnly });
        var basePath = "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var video = master.Split('\n').First(l => l.StartsWith("video/", StringComparison.Ordinal));
        var audio = master.Split('\n').Select(l => System.Text.RegularExpressions.Regex.Match(l, "URI=\"(audio/[^\"]+)\"")).First(m => m.Success).Groups[1].Value;
        var playlist = await h.TextAsync(h.Browse.Adult, basePath + video);
        playlist.Should().Contain("#EXT-X-MAP:URI=\"init/0.mp4\"").And.NotContain("URI=\"init.mp4\"");
        (await h.TextAsync(h.Browse.Adult, basePath + audio)).Should().Contain("#EXT-X-MAP:URI=\"init.mp4\"", "audio keeps one init");
        var folder = basePath + video[..video.LastIndexOf('/')] + "/";
        var init = await h.BytesAsync(h.Browse.Adult, folder + "init/0.mp4", Retried503.Preparing);
        Fmp4InitParser.Parse(init).Track.Height.Should().Be(180);
        (await h.BytesAsync(h.Browse.Adult, folder + "0.m4s", Retried503.Preparing)).Should().NotBeEmpty();
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, basePath.TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
