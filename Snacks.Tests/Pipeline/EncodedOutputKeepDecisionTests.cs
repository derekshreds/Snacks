using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;
using Stream = Snacks.Models.Stream;

namespace Snacks.Tests.Pipeline;

/// <summary>
///     Covers <see cref="TranscodingService.ShouldKeepEncodedOutput"/> and
///     <see cref="TranscodingService.IsMuxPass"/>. The cluster <c>HandleRemoteCompletion</c>
///     path used to inline its own keep/delete predicate that diverged from the local one
///     (missing the <c>videoCopy</c>/mux-pass exemption), which silently deleted remote
///     mux-pass outputs whose size happened to land at-or-above the source. The shared
///     helper exists so the two paths can't drift apart again.
/// </summary>
public sealed class EncodedOutputKeepDecisionTests
{
    private static WorkItem MakeMuxableWorkItem(long sourceSize = 1_000_000_000, bool isHevc = true, long bitrate = 3000, bool is4K = false)
    {
        var probe = new ProbeResult
        {
            Streams = new[]
            {
                new Stream { Index = 0, CodecType = "video",    CodecName = isHevc ? "hevc" : "h264", Width = is4K ? 3840 : 1920, Height = is4K ? 2160 : 1080 },
                new Stream { Index = 1, CodecType = "audio",    CodecName = "ac3",  Channels = 6,    Tags = new Tags { Language = "eng", Title = "Surround" } },
                new Stream { Index = 2, CodecType = "audio",    CodecName = "aac",  Channels = 2,    Tags = new Tags { Language = "eng", Title = "Stereo Commentary" } },
                new Stream { Index = 3, CodecType = "subtitle", CodecName = "subrip", Tags = new Tags { Language = "eng" } },
            },
        };
        return new WorkItem { Size = sourceSize, Bitrate = bitrate, IsHevc = isHevc, Is4K = is4K, Probe = probe };
    }

    // =====================================================================
    //  ShouldKeepEncodedOutput
    // =====================================================================

    [Fact]
    public void Keeps_when_savings_positive()
    {
        var item = MakeMuxableWorkItem(sourceSize: 1_000_000_000);
        var opts = new EncoderOptions { Encoder = "libx265", EncodingMode = EncodingMode.Transcode };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, 800_000_000);

        keep.Should().BeTrue();
        reason.Should().Be("savings");
    }

    [Fact]
    public void Keeps_remux_with_no_savings_when_local_path_says_videoCopy()
    {
        // Local path knows directly that ffmpeg ran with -c:v copy.
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions { Encoder = "libx265", EncodingMode = EncodingMode.MuxOnly };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size, videoCopyHint: true);

        keep.Should().BeTrue();
        reason.Should().Be("remux");
    }

    [Fact]
    public void Keeps_cluster_remux_with_no_savings_via_isMuxPass_fallback()
    {
        // Cluster path passes videoCopyHint=null. Helper recomputes IsMuxPass from
        // EncodingMode + HasMuxableWork + (MuxOnly || MeetsBitrateTarget). For a
        // MuxOnly mode with muxable work, this should return remux.
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions
        {
            Encoder       = "libx265",
            EncodingMode  = EncodingMode.MuxOnly,
            MuxStreams    = MuxStreams.Both,
            // Drop the commentary track via title; that's "muxable work".
            AudioLanguagesToKeep = new() { "eng" },
        };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size + 1024);

        keep.Should().BeTrue();
        reason.Should().Be("remux");
    }

    [Fact]
    public void Advanced_mux_only_counts_a_container_change_as_remux_work()
    {
        var item = MakeMuxableWorkItem();
        item.Path = "/media/movie.mp4";
        item.Probe!.Streams = item.Probe.Streams.Where(stream => stream.CodecType == "video").ToArray();
        item.VideoPlan = new VideoJobPlan { Action = AdvancedVideoAction.MuxOnly };
        var opts = new EncoderOptions
        {
            Format = "mkv",
            Encoder = "libx265",
            EncodingMode = EncodingMode.MuxOnly,
            MuxStreams = MuxStreams.Both,
        };

        TranscodingService.IsMuxPass(opts, item).Should().BeTrue();
        TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size + 1024)
            .Should().Be((true, "remux"));
    }

    [Fact]
    public void Keeps_when_user_configured_audio_outputs_grow_file()
    {
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions
        {
            Encoder       = "libx265",
            EncodingMode  = EncodingMode.Transcode,
            AudioOutputs  = new() { new AudioOutputProfile { Codec = "ac3", Layout = "5.1", BitrateKbps = 640 } },
        };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size + 100_000_000);

        keep.Should().BeTrue();
        reason.Should().Be("configured audio outputs");
    }

    [Fact]
    public void Drops_transcode_with_no_savings_no_growth_no_muxpass()
    {
        // Transcode mode → IsMuxPass is unconditionally false, so the keep predicate
        // collapses to (savings>0 || userConfiguredGrowth). Neither holds here.
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions
        {
            Encoder       = "libx265",
            EncodingMode  = EncodingMode.Transcode,
        };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size + 1024);

        keep.Should().BeFalse();
        reason.Should().Be("no savings");
    }

    [Fact]
    public void Advanced_always_keep_accepts_valid_output_larger_than_source()
    {
        var item = MakeMuxableWorkItem();
        item.VideoPlan = new VideoJobPlan
        {
            Action = AdvancedVideoAction.TranscodeWithProfile,
            OutputRetention = VideoOutputRetention.AlwaysKeep,
            Profile = new VideoEncodingProfile { OutputRetention = VideoOutputRetention.AlwaysKeep },
        };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(
            new EncoderOptions { EncodingMode = EncodingMode.Transcode },
            item, item.Size, item.Size + 250_000_000);

        keep.Should().BeTrue();
        reason.Should().Be("profile retention policy");
    }

    [Fact]
    public void Advanced_smaller_only_still_rejects_larger_transcode()
    {
        var item = MakeMuxableWorkItem();
        item.VideoPlan = new VideoJobPlan
        {
            Action = AdvancedVideoAction.TranscodeWithProfile,
            OutputRetention = VideoOutputRetention.SmallerOnly,
            Profile = new VideoEncodingProfile { OutputRetention = VideoOutputRetention.SmallerOnly },
        };

        TranscodingService.ShouldKeepEncodedOutput(
            new EncoderOptions { EncodingMode = EncodingMode.Transcode },
            item, item.Size, item.Size + 1).Keep.Should().BeFalse();
    }

    [Fact]
    public void Cluster_path_keeps_at_target_hevc_remux_with_no_savings()
    {
        // The user's exact scenario: HEVC at-target, remux to drop tracks, output ends up
        // ~equal in size to source. Pre-fix: cluster deleted output and marked Skipped.
        // Post-fix: cluster recognises the mux-pass and keeps the output.
        var item = MakeMuxableWorkItem(sourceSize: 5_000_000_000, isHevc: true, bitrate: 3000);
        var opts = new EncoderOptions
        {
            Encoder                = "libx265",
            EncodingMode           = EncodingMode.Hybrid,
            MuxStreams             = MuxStreams.Both,
            TargetBitrate          = 3500,
            SkipPercentAboveTarget = 20,
            AudioLanguagesToKeep   = new() { "eng" },
        };

        var (keep, reason) = TranscodingService.ShouldKeepEncodedOutput(opts, item, item.Size, item.Size);

        keep.Should().BeTrue();
        reason.Should().Be("remux");
    }

    // =====================================================================
    //  IsMuxPass — the predicate that backs the videoCopyHint=null path.
    // =====================================================================

    [Fact]
    public void IsMuxPass_false_when_mode_is_transcode()
    {
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions { Encoder = "libx265", EncodingMode = EncodingMode.Transcode, MuxStreams = MuxStreams.Both };

        TranscodingService.IsMuxPass(opts, item).Should().BeFalse();
    }

    [Fact]
    public void IsMuxPass_true_in_MuxOnly_when_there_is_muxable_work()
    {
        var item = MakeMuxableWorkItem();
        var opts = new EncoderOptions
        {
            Encoder              = "libx265",
            EncodingMode         = EncodingMode.MuxOnly,
            MuxStreams           = MuxStreams.Both,
            AudioLanguagesToKeep = new() { "eng" },   // commentary still triggers HasAudioWork
        };

        TranscodingService.IsMuxPass(opts, item).Should().BeTrue();
    }

    [Fact]
    public void IsMuxPass_true_in_Hybrid_when_at_target_and_muxable()
    {
        var item = MakeMuxableWorkItem(isHevc: true, bitrate: 3000);
        var opts = new EncoderOptions
        {
            Encoder                = "libx265",
            EncodingMode           = EncodingMode.Hybrid,
            MuxStreams             = MuxStreams.Both,
            TargetBitrate          = 3500,
            SkipPercentAboveTarget = 20,
            AudioLanguagesToKeep   = new() { "eng" },
        };

        TranscodingService.IsMuxPass(opts, item).Should().BeTrue();
    }

    [Fact]
    public void IsMuxPass_false_in_Hybrid_when_above_target_bitrate()
    {
        var item = MakeMuxableWorkItem(isHevc: true, bitrate: 9000);
        var opts = new EncoderOptions
        {
            Encoder                = "libx265",
            EncodingMode           = EncodingMode.Hybrid,
            MuxStreams             = MuxStreams.Both,
            TargetBitrate          = 3500,
            SkipPercentAboveTarget = 20,
            AudioLanguagesToKeep   = new() { "eng" },
        };

        TranscodingService.IsMuxPass(opts, item).Should().BeFalse();
    }

    [Fact]
    public void IsMuxPass_false_when_probe_is_null()
    {
        var item = new WorkItem { Size = 1_000_000_000, Bitrate = 3000, IsHevc = true, Probe = null };
        var opts = new EncoderOptions { Encoder = "libx265", EncodingMode = EncodingMode.MuxOnly, MuxStreams = MuxStreams.Both };

        TranscodingService.IsMuxPass(opts, item).Should().BeFalse();
    }


    // =====================================================================
    //  Output sanity guard — checked before any kept output replaces or
    //  joins its source.
    // =====================================================================

    /// <summary>Rows: (source seconds, output seconds, passes). Tolerance = max(2 s, 0.5%).</summary>
    [Theory]
    [InlineData(2640.0, 2640.0,  true)]
    [InlineData(2640.0, 2627.0,  true)]    // -13 s: inside 0.5% (13.2 s)
    [InlineData(2640.0, 2626.0,  false)]   // -14 s: outside
    [InlineData(2640.0, 2653.0,  true)]
    [InlineData(2640.0, 2654.0,  false)]
    [InlineData(60.0,   58.1,    true)]    // short file: ±2 s
    [InlineData(60.0,   57.9,    false)]
    [InlineData(60.0,   62.1,    false)]
    [InlineData(2640.0, 1320.0,  false)]   // truncated half-way
    public void Output_duration_must_match_the_source(double source, double output, bool passes)
    {
        var problem = TranscodingService.OutputSanityProblem(new EncoderOptions(), source, output, 1_000, 900);
        (problem == null).Should().Be(passes, problem ?? "");
    }

    [Fact]
    public void Output_duration_check_is_on_by_default_and_can_be_turned_off()
    {
        new EncoderOptions().CheckOutputDuration.Should().BeTrue();
        TranscodingService.OutputSanityProblem(new EncoderOptions { CheckOutputDuration = false }, 2640, 100, 1_000, 900)
            .Should().BeNull();
    }

    [Fact]
    public void An_unreadable_output_duration_fails_and_an_unknown_source_duration_is_not_checked()
    {
        TranscodingService.OutputSanityProblem(new EncoderOptions(), 2640, null, 1_000, 900)
            .Should().Contain("could not be read");
        TranscodingService.OutputSanityProblem(new EncoderOptions(), null, 30, 1_000, 900)
            .Should().BeNull();
    }

    [Fact]
    public void A_shorter_output_passes_when_the_missing_source_tail_is_black()
    {
        TranscodingService.OutputSanityProblem(new EncoderOptions(), 2640, 2600, 1_000, 900, blackTail: true).Should().BeNull();
        TranscodingService.OutputSanityProblem(new EncoderOptions(), 2640, 2700, 1_000, 900, blackTail: true).Should().NotBeNull();
    }

    /// <summary>Rows: (output bytes for a 1 000 000-byte source, passes) with the default 5%–101% range.</summary>
    [Theory]
    [InlineData(49_000L,    false)]
    [InlineData(50_000L,    true)]
    [InlineData(1_000_000L, true)]    // retag-only remux
    [InlineData(1_010_000L, true)]
    [InlineData(1_010_001L, false)]
    public void Output_size_range_is_checked_only_when_turned_on(long outputBytes, bool passes)
    {
        new EncoderOptions().CheckOutputSize.Should().BeFalse();
        TranscodingService.OutputSanityProblem(new EncoderOptions(), 60, 60, 1_000_000, outputBytes).Should().BeNull();

        var opts = new EncoderOptions { CheckOutputSize = true };
        var problem = TranscodingService.OutputSanityProblem(opts, 60, 60, 1_000_000, outputBytes);
        (problem == null).Should().Be(passes, problem ?? "");
    }

    [Fact]
    public void Output_guard_settings_reach_workers_through_clone()
    {
        var opts = new EncoderOptions { CheckOutputDuration = false, CheckOutputSize = true, MinOutputSizePercent = 10, MaxOutputSizePercent = 150 };
        var clone = opts.Clone();
        clone.CheckOutputDuration.Should().BeFalse();
        clone.CheckOutputSize.Should().BeTrue();
        clone.MinOutputSizePercent.Should().Be(10);
        clone.MaxOutputSizePercent.Should().Be(150);
    }


    // =====================================================================
    //  The guard's duration readings on real files (ffmpeg): a remux and an
    //  encode pass, a truncated output fails, a non-zero-start source compares.
    // =====================================================================

    private static async Task<(double? Source, double? Output)> PlayLengths(string source, string output)
    {
        var ffprobe = new FfprobeService();
        return (await TranscodingService.VideoPlayLengthAsync(ffprobe, source, await ffprobe.ProbeAsync(source)),
                await TranscodingService.VideoPlayLengthAsync(ffprobe, output, await ffprobe.ProbeAsync(output)));
    }

    [FfmpegFact]
    public async Task Real_remux_and_encode_pass_the_duration_check_and_a_truncated_output_fails()
    {
        var dir = Directory.CreateTempSubdirectory("snacks-guard-").FullName;
        try
        {
            string P(string name) => Path.Combine(dir, name);
            FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc2=s=320x180:r=24000/1001:d=30", "-f", "lavfi", "-i", "sine=f=440:d=30",
                "-c:v", "libx264", "-preset", "ultrafast", "-bf", "2", "-g", "600", "-c:a", "aac", "-b:a", "96k", P("source.mkv"));
            FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error", "-i", P("source.mkv"), "-c", "copy", P("remux.mp4"));

            // Keyframes 25 s apart (source) and 10.4 s apart (x265's default for the encode): both
            // lengths must still read as the full 30 s.
            var (sourceLength, encodeLength) = (0.0, 0.0);
            FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error", "-i", P("source.mkv"),
                "-c:v", "libx265", "-preset", "ultrafast", "-tag:v", "hvc1", "-c:a", "copy", P("encode.mp4"));
            FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error", "-i", P("source.mkv"), "-t", "20", "-c", "copy", P("cut.mkv"));
            FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error", "-i", P("source.mkv"), "-c", "copy",
                "-output_ts_offset", "10", P("offset.ts"));

            foreach (var (output, passes) in new[] { ("remux.mp4", true), ("encode.mp4", true), ("cut.mkv", false) })
            {
                var (src, outLen) = await PlayLengths(P("source.mkv"), P(output));
                sourceLength = src ?? 0;
                if (output == "encode.mp4") encodeLength = outLen ?? 0;
                var problem = TranscodingService.OutputSanityProblem(new EncoderOptions(), src, outLen, 1, 1);
                (problem == null).Should().Be(passes, $"{output}: source {src} s, output {outLen} s — {problem}");
            }
            sourceLength.Should().BeApproximately(30, 0.2);
            encodeLength.Should().BeApproximately(30, 0.2);

            // A source whose timestamps start at 10 s against an output that starts at 0.
            var (tsLen, mkvLen) = await PlayLengths(P("offset.ts"), P("remux.mp4"));
            TranscodingService.OutputSanityProblem(new EncoderOptions(), tsLen, mkvLen, 1, 1).Should().BeNull();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

/// <summary>
///     The output check where it runs, on real video files (ffmpeg): placement through
///     <see cref="TranscodingService.HandleRemoteCompletion"/>, the step a cluster-returned file takes and the
///     placement code a local encode shares. An encode, a remux and an hev1 → hvc1 retag pass and replace the
///     original; a cut-short output is refused, deleted, and the original kept. In the EnvConfigOverrides
///     collection because it points SNACKS_WORK_DIR at a scratch folder.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class OutputCheckPlacementTests : IDisposable
{
    private readonly Snacks.Tests.Fixtures.InMemoryDb _db = new();
    private readonly string  _root = Directory.CreateTempSubdirectory("snacks-outcheck-").FullName;
    private readonly string? _priorWorkDir = Environment.GetEnvironmentVariable("SNACKS_WORK_DIR");

    public OutputCheckPlacementTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "work"));
        Directory.CreateDirectory(Path.Combine(_root, "library"));
        Directory.CreateDirectory(Path.Combine(_root, "staging"));
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", Path.Combine(_root, "work"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SNACKS_WORK_DIR", _priorWorkDir);
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private TranscodingService Service() =>
        new(new FileService(), new FfprobeService(), new Snacks.Tests.Fixtures.NullHubContext(), _db.CreateRepository());

    private static void Ffmpeg(params string[] args) => FfmpegTestSupport.Run(["-y", "-hide_banner", "-loglevel", "error", .. args]);

    /// <summary> A 20 s source (keyframes 25 s apart, so a short read of its end would miss it) as a work item. </summary>
    private async Task<WorkItem> SourceAsync(string name, params string[] videoArgs)
    {
        var path = Path.Combine(_root, "library", name);
        Ffmpeg(["-f", "lavfi", "-i", "testsrc2=s=320x180:r=24000/1001:d=20", "-f", "lavfi", "-i", "sine=f=440:d=20",
                .. videoArgs, "-c:a", "aac", "-b:a", "96k", path]);
        var probe = await new FfprobeService().ProbeAsync(path);
        return new WorkItem
        {
            FileName = name,
            Path     = path,
            Size     = new FileInfo(path).Length,
            Length   = new FfprobeService().DurationStringToSeconds(probe.Format?.Duration),
            Kind     = MediaKind.Video,
            Status   = WorkItemStatus.Processing,
            Probe    = probe,
        };
    }

    private string Output(WorkItem source, string ext, params string[] args)
    {
        var path = Path.Combine(_root, "staging", Path.GetFileNameWithoutExtension(source.Path) + " [snacks]" + ext);
        Ffmpeg(["-i", source.Path, .. args, path]);
        return path;
    }

    [FfmpegFact]
    public async Task An_encode_a_remux_and_a_retag_pass_the_check_and_replace_the_original()
    {
        var cases = new List<(WorkItem Item, string Output, EncoderOptions Options, string Final)>();

        var encodeSource = await SourceAsync("Encode Film.mkv", "-c:v", "libx264", "-preset", "ultrafast", "-g", "600");
        cases.Add((encodeSource, Output(encodeSource, ".mp4", "-c:v", "libx265", "-preset", "ultrafast", "-crf", "35", "-tag:v", "hvc1", "-c:a", "copy"),
                   new EncoderOptions { DeleteOriginalFile = true, Format = "mp4" }, "Encode Film.mp4"));

        var webmSource = await SourceAsync("Webm Film.mkv", "-c:v", "libx264", "-preset", "ultrafast");
        cases.Add((webmSource, Output(webmSource, ".webm", "-c:v", "libsvtav1", "-preset", "12", "-crf", "45", "-c:a", "libopus", "-b:a", "64k"),
                   new EncoderOptions { DeleteOriginalFile = true, Format = "webm" }, "Webm Film.webm"));

        var remuxSource = await SourceAsync("Remux Film.mp4", "-c:v", "libx264", "-preset", "ultrafast");
        cases.Add((remuxSource, Output(remuxSource, ".mkv", "-c", "copy"),
                   new EncoderOptions { DeleteOriginalFile = true, Format = "mkv", EncodingMode = EncodingMode.Hybrid }, "Remux Film.mkv"));

        var retagSource = await SourceAsync("Retag Film.mp4", "-c:v", "libx265", "-preset", "ultrafast", "-tag:v", "hev1");
        cases.Add((retagSource, Output(retagSource, ".mp4", ["-c", "copy", .. TranscodingService.GetVideoTagArguments("mp4", isVideoCopy: true, "copy", retagSource.Probe)]),
                   new EncoderOptions { DeleteOriginalFile = true, Format = "mp4", EncodingMode = EncodingMode.Hybrid, TagHevcAsHvc1 = true, CheckOutputSize = true }, "Retag Film.mp4"));
        retagSource.ForceMux = true;

        foreach (var (item, output, options, final) in cases)
        {
            await Service().HandleRemoteCompletion(item, output, options, videoCopy: options.EncodingMode == EncodingMode.Hybrid);

            item.Status.Should().Be(WorkItemStatus.Completed, $"{final} must pass the output check");
            File.Exists(Path.Combine(_root, "library", final)).Should().BeTrue();
        }
    }

    [FfmpegFact]
    public async Task A_cut_short_output_is_refused_deleted_and_the_original_kept()
    {
        var source = await SourceAsync("Cut Film.mkv", "-c:v", "libx264", "-preset", "ultrafast");
        var output = Output(source, ".mkv", "-t", "12", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "35", "-c:a", "copy");

        var act = () => Service().HandleRemoteCompletion(source, output, new EncoderOptions { DeleteOriginalFile = true });

        (await act.Should().ThrowAsync<Exception>()).WithMessage("Output rejected:*duration*");
        File.Exists(source.Path).Should().BeTrue("the original is kept");
        File.Exists(output).Should().BeFalse("the refused output is deleted");
    }
}
