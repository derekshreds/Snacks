using System.Diagnostics;
using FluentAssertions;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Tone mapping and HDR passthrough with real ffmpeg on generated PQ/HLG patches: every mapper this host has
///     (VideoToolbox's scale_vt on macOS, zscale in the bundled build) lands the 10-nit and the 203-nit patch in their bands
///     and tags BT.709 with no mastering metadata, while an untone-mapped scale misses the band; HLG maps into a sane band;
///     the copy keeps PQ/HLG with mdcv/clli; the Dolby Vision strip is a no-op on plain HEVC; tone-mapped rungs keep one
///     init per rung and their predicted CODECS (hardware frames included); the runtime validation finds the same mappers.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class ToneMapExecutionTests(PlaybackTestMedia media)
{
    private static readonly string Ffmpeg = PlaybackBinaries.FfmpegPath;

    /// <summary> The mappers this host's ffmpeg runs (what the validation is expected to find). </summary>
    /// <summary>
    ///     The mappers this host's build validates, in preference order: VideoToolbox (macOS), libplacebo (where the build has
    ///     it and a Vulkan device opens: the Mac app's build on MoltenVK), tonemapx (Jellyfin's builds — the Docker image's, for
    ///     Linux CI parity: it is the image's preferred CPU mapper) and zscale. OpenCL and QSV need a device this test host does
    ///     not have.
    /// </summary>
    private static IEnumerable<ToneMapper> HostMappers()
    {
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasFilter("scale_vt") && PlaybackTestMedia.HasEncoder("h264_videotoolbox")) yield return ToneMapper.VideoToolbox;
        if (PlaybackTestMedia.HasFilter("libplacebo") && PlaybackTestMedia.OpensVulkan()) yield return ToneMapper.Libplacebo;
        if (PlaybackTestMedia.HasFilter("tonemapx")) yield return ToneMapper.Tonemapx;
        if (PlaybackTestMedia.HasFilter("zscale") && PlaybackTestMedia.HasFilter("tonemap")) yield return ToneMapper.Zscale;
    }

    private static string H264Encoder => OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder("h264_videotoolbox") ? PlaybackEncoders.VideoToolboxH264 : PlaybackEncoders.Libx264;

    private static SegmentPlan FixedPlan(double duration, params double[] boundaries) => new()
    {
        Mode = SegmentPlanMode.Fixed, Duration = duration, Boundaries = boundaries, KeyframeAt = boundaries,
        ChunkStart = boundaries.Select(_ => true).ToArray(), CopyIndex = Enumerable.Range(0, boundaries.Length).ToArray(), FrameRate = 24,
    };

    private static VideoTranscodeSpec Rung(string encoder, ToneMapper mapper, int width = 640, int height = 360) => new()
    {
        Encoder = encoder, Width = width, Height = height, Bitrate = 2_000_000, ToneMapper = mapper,
        Level = PlaybackEncoders.IsHevc(encoder) ? VideoTranscodeSpec.HevcLevelFor(width, height, 2_000_000) : TranscodeRungPlanner.LevelFor(width, height, 24, 2_200_000)!,
    };

    private async Task<(PlaybackRunResult Result, string Directory)> ChunkAsync(string clip, VideoTranscodeSpec spec, SegmentPlan plan, int k, string label)
    {
        var dir = media.NewDirectory(label);
        var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.TranscodeChunk(media.Input(clip), plan, k, 1, spec), new DirectorySegmentSink(dir), CancellationToken.None);
        result.Primary.Issues.Should().BeEmpty(result.StandardError);
        result.Primary.Segments.Should().NotBeEmpty();
        return (result, dir);
    }

    /// <summary> The first decoded frame of <paramref name="dir"/>'s init + segment <paramref name="n"/>, as 8-bit grey. </summary>
    internal static byte[] FirstFrame(string dir, int n, int width, int height)
    {
        var joined = Path.Combine(dir, $"joined-{n}.mp4");
        File.WriteAllBytes(joined, File.ReadAllBytes(Path.Combine(dir, "init.mp4")).Concat(File.ReadAllBytes(Path.Combine(dir, $"{n}.m4s"))).ToArray());
        var frames = GreyFrames(joined, 1);
        frames.Length.Should().BeGreaterThanOrEqualTo(width * height);
        return frames[..(width * height)];
    }

    /// <summary> Decodes up to <paramref name="frames"/> frames (0 = all) of <paramref name="path"/> to 8-bit grey. </summary>
    internal static byte[] GreyFrames(string path, int frames = 0)
    {
        var start = new ProcessStartInfo(Ffmpeg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path }) start.ArgumentList.Add(a);
        if (frames > 0) { start.ArgumentList.Add("-frames:v"); start.ArgumentList.Add(frames.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        foreach (var a in new[] { "-vf", "format=gray", "-f", "rawvideo", "pipe:1" }) start.ArgumentList.Add(a);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        using var buffer = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(buffer);
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error.Result);
        error.Result.Should().BeEmpty("the output decodes without errors");
        return buffer.ToArray();
    }

    internal static double Mean(byte[] pixels, int stride, int x0, int x1, int y0, int y1, int offset = 0)
    {
        long sum = 0;
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++) sum += pixels[offset + y * stride + x];
        return (double)sum / ((x1 - x0) * (y1 - y0));
    }

    private static bool HasBox(byte[] init, string type) => init.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(type)) >= 0;

    [FfmpegFact]
    public async Task Every_mapper_here_tone_maps_pq_into_the_luminance_bands_and_tags_bt709_without_mastering_metadata()
    {
        var plan = FixedPlan(4, 0, 2);
        // The control: a plain 10 → 8-bit scale (no tone map) puts reference white near 148 — outside the band.
        var (_, plainDir) = await ChunkAsync("pq-patches.mkv", Rung(H264Encoder, ToneMapper.None), plan, 0, "pq-plain");
        var plain = FirstFrame(plainDir, 0, 640, 360);
        Mean(plain, 640, 360, 620, 60, 300).Should().BeLessThan(PlaybackEncoderRegistry.BrightBand.Low, "without tone mapping the band is missed");

        var mappers = HostMappers().ToList();
        mappers.Should().NotBeEmpty("this host has scale_vt (macOS) or zscale (bundled build)");
        foreach (var mapper in mappers)
        {
            var (result, dir) = await ChunkAsync("pq-patches.mkv", Rung(H264Encoder, mapper), plan, 0, "pq-" + ToneMappers.Name(mapper));
            result.Primary.Track!.Color.Should().Be((1, 1, 1), $"{mapper}: SDR BT.709 tags (colr nclx 1/1/1)");
            var init = File.ReadAllBytes(Path.Combine(dir, "init.mp4"));
            HasBox(init, "mdcv").Should().BeFalse($"{mapper}: an SDR rung carries no mastering display");
            HasBox(init, "clli").Should().BeFalse($"{mapper}: … nor content light levels");
            var frame = FirstFrame(dir, 0, 640, 360);
            var dark = Mean(frame, 640, 20, 300, 60, 300);
            var bright = Mean(frame, 640, 360, 620, 60, 300);
            dark.Should().BeInRange(PlaybackEncoderRegistry.DarkBand.Low, PlaybackEncoderRegistry.DarkBand.High, $"{mapper}: the 10-nit patch");
            // libplacebo maps BT.2408 reference white to SDR white itself (its band reaches full white).
            var band = PlaybackEncoderRegistry.BrightBandOf(mapper);
            bright.Should().BeInRange(band.Low, band.High, $"{mapper}: reference white");
        }
    }

    [FfmpegFact]
    public async Task Hlg_tone_maps_to_bt709_with_reference_white_in_a_sane_band()
    {
        // HLG is close to an SDR gamma, so no band separates mapped from unmapped (zscale ≈ unmapped, scale_vt darker): this
        // checks the tags and that reference white (75 %) stays a bright, unclipped grey — SDR white itself for libplacebo,
        // which maps BT.2408 reference white there (measured 255 on the full-range readout, as on the PQ pattern).
        var plan = FixedPlan(4, 0, 2);
        foreach (var mapper in HostMappers())
        {
            var (result, dir) = await ChunkAsync("hlg-patches.mkv", Rung(H264Encoder, mapper), plan, 0, "hlg-" + ToneMappers.Name(mapper));
            result.Primary.Track!.Color.Should().Be((1, 1, 1));
            var frame = FirstFrame(dir, 0, 640, 360);
            Mean(frame, 640, 20, 300, 60, 300).Should().BeInRange(30, 110, $"{mapper}: the dark patch");
            Mean(frame, 640, 360, 620, 60, 300).Should().BeInRange(130, mapper == ToneMapper.Libplacebo ? 255 : 235, $"{mapper}: HLG reference white");
        }
    }

    [FfmpegFact]
    public async Task A_copy_keeps_pq_and_hlg_with_the_mastering_metadata_and_the_dolby_vision_strip_is_harmless()
    {
        foreach (var (clip, transfer, mastering) in new[] { ("pq-patches.mkv", 16, true), ("hlg-patches.mkv", 18, false) })
        {
            var path = media.Get(clip);
            var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
            var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.Copy, 24);
            foreach (var strip in new[] { false, true })
            {
                var dir = media.NewDirectory("copy-" + transfer + (strip ? "-dv" : ""));
                var spec = new VideoCopySpec { TagHvc1 = true, StripDolbyVisionRpu = strip };
                var result = await PlaybackFfmpegRunner.RunAsync(Ffmpeg, FfmpegPlaybackArgs.VideoCopyRun(media.Input(clip), plan, 0, spec), new DirectorySegmentSink(dir), CancellationToken.None);
                result.Primary.Issues.Should().BeEmpty(result.StandardError);
                result.Primary.Track!.Color.Should().Be((9, transfer, 9), $"{clip}: BT.2020 with its transfer (PQ 16 / HLG 18) passes through");
                result.Primary.Track.Codec.Should().StartWith("hvc1.2.4", "HEVC Main 10 under the hvc1 sample entry");
                var init = File.ReadAllBytes(Path.Combine(dir, "init.mp4"));
                HasBox(init, "mdcv").Should().Be(mastering, $"{clip}: the mastering display is copied when the source has it");
                HasBox(init, "clli").Should().Be(mastering);
                HasBox(init, "dvcC").Should().BeFalse("Electron rejects dvh1: no Dolby Vision configuration");
                HasBox(init, "dvvC").Should().BeFalse();
                FirstFrame(dir, 0, 640, 360);                                   // decodes without errors
            }
        }
    }

    [FfmpegFact]
    public async Task Tone_mapped_rungs_keep_one_init_across_chunks_and_their_predicted_codecs()
    {
        // The encoder self-test never sees hardware-decoded input: chunks from 0 and from a later boundary of a tone-mapped rung
        // (GPU frames into VideoToolbox; software frames from zscale) must write byte-identical inits with the CODECS the
        // master declares (HEVC levels predicted: VideoToolbox HEVC has no level option).
        var plan = FixedPlan(4, 0, 2);
        var encoders = new List<string> { H264Encoder };
        if (OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder("hevc_videotoolbox")) encoders.Add(PlaybackEncoders.VideoToolboxHevc);
        var runs = 0;
        foreach (var mapper in HostMappers())
        foreach (var encoder in encoders)
        {
            var spec = Rung(encoder, mapper);
            var (first, firstDir) = await ChunkAsync("pq-patches.mkv", spec, plan, 0, $"init0-{ToneMappers.Name(mapper)}-{encoder}");
            var (later, laterDir) = await ChunkAsync("pq-patches.mkv", spec, plan, 1, $"init1-{ToneMappers.Name(mapper)}-{encoder}");
            File.ReadAllBytes(Path.Combine(laterDir, "init.mp4")).Should().Equal(File.ReadAllBytes(Path.Combine(firstDir, "init.mp4")), $"{mapper} → {encoder}: one init per rung");
            first.Primary.Track!.Codec.Should().Be(spec.Codec, $"{mapper} → {encoder}: CODECS as predicted");
            later.Primary.Segments.Should().OnlyContain(s => s.SyncFirst);
            later.Primary.Segments[0].FirstPts.Should().BeApproximately(2, 0.05, "the later chunk starts on its boundary");
            runs++;
        }
        runs.Should().BeGreaterThan(0);
    }

    /// <summary>
    ///     An ffmpeg path of the test's own — a link to this host's ffmpeg — so its registries' process-wide results
    ///     are keyed apart from every other test's (they are shared per ffmpeg path): a test class running beside it can neither
    ///     replace them nor clear them (an admin re-test forgets only its own ffmpeg's).
    /// </summary>
    private string OwnFfmpeg(string label)
    {
        var real = Path.IsPathRooted(Ffmpeg) ? Ffmpeg
                   : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => Path.Combine(d, Ffmpeg)).First(File.Exists);
        var link = Path.Combine(media.NewDirectory(label), "ffmpeg");
        File.CreateSymbolicLink(link, real);
        return link;
    }

    [FfmpegFact]
    public async Task The_runtime_validation_finds_this_hosts_mappers_once_per_build_and_drops_a_failing_one()
    {
        // An admin re-test in a test class running beside it (PlaybackAdminApiTests, another collection) would clear the process-wide
        // results this test reads and validate again (the second registry would then hold fresh records). Its registries use an ffmpeg
        // path of their own, and a re-test forgets only its own ffmpeg's results.
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        var metadata = media.NewDirectory("tonemap-registry");
        var probe = new PlaybackCapabilityProbe(new Snacks.Services.FfmpegCapabilityService());
        var env = await probe.GetAsync();
        var options = new PlaybackEncoderOptions();
        var binaries = new TestPlaybackBinaries { Ffmpeg = OwnFfmpeg("tonemap-registry-ffmpeg") };
        await using var registry = new PlaybackEncoderRegistry(options, () => metadata, ct => Task.FromResult(env), binaries: binaries);
        var found = await registry.ToneMappersAsync(CancellationToken.None);
        found.Mappers.Select(m => m.Mapper).Should().Equal(HostMappers(), "the validated list is in preference order");
        // libplacebo (apply_dolbyvision) and Jellyfin's tonemapx (apply_dovi) apply Dolby Vision: profile 5 converts.
        var dvMappers = HostMappers().Where(m => PlaybackEncoderRegistry.DolbyVisionOption(m) is { } dv && PlaybackTestMedia.FilterHasOption(dv.Filter, dv.Option)).ToList();
        found.Mappers.Where(m => m.DolbyVision).Select(m => m.Mapper).Should().Equal(dvMappers);
        found.DolbyVision.Should().Be(dvMappers.Count > 0);
        foreach (var result in registry.ToneMapperResults.Where(r => r.Passed))
        {
            var bright = PlaybackEncoderRegistry.BrightBandOf(result.Mapper == ToneMappers.Name(ToneMapper.Libplacebo) ? ToneMapper.Libplacebo : ToneMapper.Zscale);
            result.DarkLuma!.Value.Should().BeInRange(PlaybackEncoderRegistry.DarkBand.Low, PlaybackEncoderRegistry.DarkBand.High);
            result.BrightLuma!.Value.Should().BeInRange(bright.Low, bright.High);
        }
        if (found.Mappers.FirstOrDefault(m => m.Mapper == ToneMapper.VideoToolbox) is { } vt)
        {
            vt.SoftwareFrames.Should().BeTrue("downloaded P010 into the overlay");
            vt.HardwareEncoders.Should().Contain(PlaybackEncoders.VideoToolboxH264);
            // scale_vt maps 75 % HLG to luma ≈ 150 — darker than HLG shown unmapped — so the HLG
            // pattern fails its bands and an HLG source takes the next mapper.
            vt.Hlg.Should().BeFalse("scale_vt darkens HLG");
            registry.ToneMapperResults.Single(r => r.Mapper == "videotoolbox" && r.Consumer.EndsWith("+hlg", StringComparison.Ordinal)).BrightLuma!.Value
                .Should().BeLessThan(PlaybackEncoderRegistry.BrightBand.Low);
        }
        if (found.Mappers.FirstOrDefault(m => m.Mapper == ToneMapper.Zscale) is { } zscale)
        {
            zscale.Hlg.Should().BeTrue("zscale maps the HLG pattern into the bands");
            registry.ToneMapperResults.Single(r => r.Mapper == "zscale" && r.Consumer == "software+hlg").BrightLuma!.Value
                .Should().BeInRange(PlaybackEncoderRegistry.BrightBand.Low, PlaybackEncoderRegistry.BrightBand.High);
        }
        File.ReadAllText(Path.Combine(metadata, "playback", "encoders.json")).Should().Contain("toneMappers");

        // A second registry on another folder reuses this process's results (no ffmpeg); one on the same folder reads the file.
        // "No ffmpeg ran" is read from the results, not the wall clock (a time bound fails on a loaded host): a run
        // makes a new record (its own ValidatedAt and duration), so the second registry must hold exactly the first one's records.
        var again = new PlaybackEncoderRegistry(options, () => media.NewDirectory("tonemap-registry-2"), ct => Task.FromResult(env), binaries: binaries);
        (await again.ToneMappersAsync(CancellationToken.None)).Mappers.Select(m => m.Mapper).Should().Equal(found.Mappers.Select(m => m.Mapper));
        static IEnumerable<ToneMapperValidation> Ordered(PlaybackEncoderRegistry r) => r.ToneMapperResults.OrderBy(v => v.Mapper, StringComparer.Ordinal).ThenBy(v => v.Consumer, StringComparer.Ordinal);
        Ordered(again).Should().Equal(Ordered(registry), "the second registry ran no validation: it holds the very records the first one made");
        await again.DisposeAsync();
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
        var reread = new PlaybackEncoderRegistry(options, () => metadata, ct => Task.FromResult(env), binaries: binaries)
        {
            ToneMapperRunOverride = (_, _, _) => throw new InvalidOperationException("must not run: the file has the results"),
        };
        (await reread.ToneMappersAsync(CancellationToken.None)).Mappers.Should().BeEquivalentTo(found.Mappers, "the HLG results are persisted too");
        await reread.DisposeAsync();

        // A mapper whose run misses the bands is not offered.
        var failing = new PlaybackEncoderRegistry(options, () => media.NewDirectory("tonemap-registry-3"), ct => Task.FromResult(env), binaries: binaries)
        {
            ToneMapperRunOverride = (mapper, consumer, _) => Task.FromResult(new ToneMapperValidation(ToneMappers.Name(mapper), consumer,
                mapper != ToneMapper.VideoToolbox, 60, mapper == ToneMapper.VideoToolbox ? 148 : 200, null, DateTime.UtcNow, 1)),
        };
        (await failing.ToneMappersAsync(CancellationToken.None)).Mappers.Should().NotContain(m => m.Mapper == ToneMapper.VideoToolbox);
        await failing.DisposeAsync();
        PlaybackEncoderRegistry.ForgetProcessWideToneMappers();
    }

    [FfmpegFact]
    public async Task A_re_test_forgets_the_shared_results_of_its_own_ffmpeg_only()
    {
        // Retest (the admin's button, PlaybackAdminApiTests) clears only its own ffmpeg's shared results: clearing those of every
        // ffmpeg path in the process would make a registry of another ffmpeg run its validations again. One ffmpeg's re-test
        // leaves another's results alone (in production one process has one ffmpeg: nothing changes there).
        var probe = new PlaybackCapabilityProbe(new Snacks.Services.FfmpegCapabilityService());
        var env = await probe.GetAsync();
        var mine = new TestPlaybackBinaries { Ffmpeg = OwnFfmpeg("retest-scope-mine") };
        var theirs = new TestPlaybackBinaries { Ffmpeg = OwnFfmpeg("retest-scope-theirs") };
        await using var first = new PlaybackEncoderRegistry(new PlaybackEncoderOptions(), () => media.NewDirectory("retest-scope-1"), ct => Task.FromResult(env), binaries: mine);
        (await first.ToneMappersAsync(CancellationToken.None)).Mappers.Should().NotBeEmpty();
        static IEnumerable<ToneMapperValidation> Ordered(PlaybackEncoderRegistry r) => r.ToneMapperResults.OrderBy(v => v.Mapper, StringComparer.Ordinal).ThenBy(v => v.Consumer, StringComparer.Ordinal);

        await using (var other = new PlaybackEncoderRegistry(new PlaybackEncoderOptions(), () => media.NewDirectory("retest-scope-2"), ct => Task.FromResult(env), binaries: theirs))
        {
            await other.ToneMappersAsync(CancellationToken.None);
            other.ForgetResults(all: true).Should().BeGreaterThan(0, "the re-test forgets its own results");
        }
        await using var again = new PlaybackEncoderRegistry(new PlaybackEncoderOptions(), () => media.NewDirectory("retest-scope-3"), ct => Task.FromResult(env), binaries: mine);
        await again.ToneMappersAsync(CancellationToken.None);
        Ordered(again).Should().Equal(Ordered(first), "another ffmpeg's re-test left this ffmpeg's shared results as they were (no validation ran again)");
    }
}
