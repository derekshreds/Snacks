using System.Text.Json;
using FluentAssertions;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Encoders;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Realtime;
using Snacks.MediaServer.Realtime.Node;
using Snacks.Models;
using Snacks.Tests.MediaServer.Realtime;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Adaptive quality for HDR passthrough. An HDR Direct Stream session lists HEVC Main10 rungs (BT.2020, the
///     source's PQ or HLG, its static HDR10 metadata) beside the Original when this host's HEVC encoder passed a 10-bit HDR
///     self-test; one VIDEO-RANGE per ladder still holds. Real VideoToolbox runs (macOS) prove the bytes: Main10, PQ/HLG tags,
///     mdcv/clli passed through, the patches' code values kept, chunks joining.
/// </summary>
[Collection(PlaybackMediaCollection.Name)]
public sealed class HdrRungTests(PlaybackTestMedia media)
{
    /******************************************************************
     *  Fixtures
     ******************************************************************/

    private static DeviceProfile Profile(bool hdrDisplay = true, bool hevc = true, int hevcBits = 10) => DeviceProfile.Normalize(new DeviceProfileRequest
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
        Mse = new MseProfileRequest
        {
            VideoCodecs = hevc ? [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = hevcBits }, new() { Codec = "av1", MaxBitDepth = 10 }]
                               : [new() { Codec = "h264", MaxLevel = 52 }],
            AudioCodecs = ["aac"],
        },
        Hdr = hdrDisplay ? ["hdr10", "hlg"] : [],
        MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = 2, AudioTrackSwitching = true,
    }, out _)!;

    /// <summary> 2160p HEVC Main 10 HDR10 in MKV with E-AC-3 5.1 (Direct Stream on an HDR display). </summary>
    private static PlaybackSource Hdr10(string codec = "hevc", string transfer = "smpte2084", HdrFormat hdr = HdrFormat.Hdr10) => new()
    {
        FileId = 2, Container = "matroska", DurationSeconds = 600, Bitrate = 40_000_000, VideoCodec = codec, VideoProfile = "Main 10", VideoLevel = 153,
        Width = 3840, Height = 2160, BitDepth = 10, PixelFormat = "yuv420p10le", FrameRate = 24000.0 / 1001,
        ColorPrimaries = "bt2020", ColorTransfer = transfer, ColorSpace = "bt2020nc", Hdr = hdr,
        Audio = [new StoredAudioStream { Index = 1, Codec = "eac3", Channels = 6, Default = true, Language = "eng" }],
    };

    private static readonly PlaybackCapabilities Vt = new()
    {
        H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, HdrEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true,
    };

    private static PlaybackDecision Decide(PlaybackSource source, DeviceProfile? profile = null, PlaybackCapabilities? caps = null, PlaybackOptions? options = null)
        => PlaybackDecider.Decide(source, profile ?? Profile(), options ?? new PlaybackOptions(), caps ?? Vt);

    /******************************************************************
     *  Ladder
     ******************************************************************/

    [Fact]
    public void An_hdr_direct_stream_lists_hevc_main10_rungs_in_the_originals_range_beside_it()
    {
        var decision = Decide(Hdr10());
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.Variants.Select(v => v.Id).Should().Equal("orig", "1080", "720", "480");
        decision.Variants.Should().OnlyContain(v => v.Range == VideoRange.Pq, "one VIDEO-RANGE per ladder: every rung keeps PQ");
        foreach (var rung in decision.Variants.Where(v => !v.IsOriginal))
        {
            rung.Codec.Should().Be("hevc");
            rung.Hdr.Should().Be("hdr10");
            rung.Label.Should().EndWith(" HDR10");
            rung.Transcode!.Should().Match<VideoTranscodeSpec>(s => s.Encoder == PlaybackEncoders.VideoToolboxHevc && s.Range == VideoRange.Pq && s.ToneMapper == ToneMapper.None
                && s.ColorPrimaries == "bt2020" && s.ColorTransfer == "smpte2084" && s.ColorSpace == "bt2020nc" && s.VideoToolboxFrames);
            rung.Transcode!.Codec.Should().StartWith("hvc1.2.4.L").And.EndWith(".B0");
        }
        decision.Variants.Single(v => v.Id == "1080").Label.Should().Be("1080p HDR10");

        // HLG keeps HLG; an AV1 source (VideoToolbox does not decode it here) runs the same rung on software frames.
        Decide(Hdr10(transfer: "arib-std-b67", hdr: HdrFormat.Hlg)).Variants.Where(v => !v.IsOriginal)
            .Should().OnlyContain(v => v.Range == VideoRange.Hlg && v.Hdr == "hlg" && v.Transcode!.ColorTransfer == "arib-std-b67");
        Decide(Hdr10(codec: "av1") with { VideoProfile = "Main" }).Variants.Where(v => !v.IsOriginal).Should().OnlyContain(v => !v.Transcode!.VideoToolboxFrames);
    }

    [Fact]
    public void Without_an_hdr_tested_encoder_or_hevc_in_mse_hdr_passthrough_plays_the_original_only()
    {
        Decide(Hdr10(), caps: Vt with { HdrEncoder = null }).Variants.Select(v => v.Id).Should().Equal("orig");
        // The session layer's no-HEVC re-decide takes the HDR rungs with the HEVC encoder.
        Decide(Hdr10(), caps: Vt with { HevcEncoder = null }).Variants.Select(v => v.Id).Should().Equal("orig");
        // An 8-bit HEVC decoder cannot play Main10: an AV1 HDR title gets no HEVC HDR rungs there.
        Decide(Hdr10(codec: "av1") with { VideoProfile = "Main", VideoLevel = null }, profile: Profile(hevcBits: 8)).Variants
            .Should().NotContain(v => v.Transcode != null && v.Transcode.Hdr);
        TranscodeRungPlanner.MakesHdrRungs(Vt, Profile(hevcBits: 8)).Should().BeFalse();
        TranscodeRungPlanner.MakesHdrRungs(Vt, Profile()).Should().BeTrue();
        Decide(Hdr10(), profile: Profile(hevc: false)).Method.Should().NotBe(PlaybackMethod.DirectStream, "an HEVC source needs HEVC in MSE to be copied at all");
        // An SDR display still gets the tone-mapped SDR ladder; a picked quality on an HDR display too (unchanged).
        var sdr = Decide(Hdr10(), profile: Profile(hdrDisplay: false));
        sdr.Method.Should().Be(PlaybackMethod.Transcode);
        sdr.Variants.Should().OnlyContain(v => v.Range == VideoRange.Sdr && v.Transcode!.ToneMapper != ToneMapper.None);
        Decide(Hdr10(), options: new PlaybackOptions { Quality = "720" }).Variants.Should().OnlyContain(v => v.Range == VideoRange.Sdr);
        // An SDR source's ladder is the one it had.
        var sdrSource = Hdr10() with { Hdr = HdrFormat.None, ColorTransfer = "bt709", ColorPrimaries = "bt709", ColorSpace = "bt709", VideoProfile = "Main", BitDepth = 8, PixelFormat = "yuv420p" };
        Decide(sdrSource).Variants.Where(v => !v.IsOriginal).Should().OnlyContain(v => v.Range == VideoRange.Sdr && !v.Transcode!.Hdr);
    }

    /// <summary>
    ///     A rung as plain values — FluentAssertions formats a failing collection of these (the decision's own variants have an
    ///     object graph its formatter overflows on: InsufficientExecutionStackException instead of a message).
    /// </summary>
    private sealed record RungView(string Id, string Codec, VideoRange Range, string? Hdr, long Bitrate, string? Mapper, bool HdrSpec, string? Encoder);

    private static List<RungView> Rungs(PlaybackDecision decision)
        => decision.Variants.Select(v => new RungView(v.Id, v.Codec, v.Range, v.Hdr, v.Bitrate, v.Transcode?.ToneMapper.ToString(), v.Transcode?.Hdr == true, v.Transcode?.Encoder)).ToList();

    /// <summary> A transcoded ladder of tone-mapped SDR rungs only — and a ladder at all (an empty one satisfied every "only" before). </summary>
    private static void ToneMappedSdr(PlaybackDecision decision, string because)
    {
        decision.Method.Should().Be(PlaybackMethod.Transcode, because);
        var rungs = Rungs(decision);
        rungs.Should().NotBeEmpty(because);
        rungs.Should().OnlyContain(r => r.Range == VideoRange.Sdr && !r.HdrSpec && r.Mapper != nameof(ToneMapper.None), because);
    }

    [Fact]
    public void Under_a_maxbitrate_cap_an_hdr_source_gets_the_hdr_rungs_that_fit_and_tone_mapped_sdr_only_when_it_must()
    {
        // A cap below the copy's rate refuses the copy; the transcode path then keeps the HDR rungs that fit the cap, as the Direct Stream
        // ladder lists them — the slow-link cap of an HDR session must not turn it into a tone-mapped ladder.
        var caps = Vt;                                            // VideoToolbox HEVC passed the HDR self-test; zscale maps HDR to SDR
        foreach (var (source, range, hdr) in new[] { (Hdr10(), VideoRange.Pq, "hdr10"), (Hdr10(transfer: "arib-std-b67", hdr: HdrFormat.Hlg), VideoRange.Hlg, "hlg") })
        {
            foreach (var cap in new long[] { 6_000_000, 2_500_000, 900_000 })
            {
                var capped = Decide(source, caps: caps, options: new PlaybackOptions { MaxBitrate = cap });
                capped.Method.Should().Be(PlaybackMethod.Transcode, $"{hdr} {cap}: the cap refuses the 40 Mb/s copy");
                var rungs = Rungs(capped);
                rungs.Should().NotBeEmpty($"{hdr} {cap}");
                rungs.Should().OnlyContain(r => r.Range == range && r.Codec == "hevc" && r.Hdr == hdr, $"{hdr} under {cap}: HDR rungs");
                rungs.Should().OnlyContain(r => r.Mapper == nameof(ToneMapper.None) && r.HdrSpec && r.Encoder == PlaybackEncoders.VideoToolboxHevc, $"{hdr} {cap}: HDR HEVC, nothing mapped");
                rungs.Should().OnlyContain(r => r.Bitrate <= cap, $"{hdr}: every rung fits the {cap} cap");
                var ladder = Decide(source, caps: caps);
                rungs.Select(r => r.Id).Should().BeSubsetOf(ladder.Variants.Select(v => v.Id), "the rungs the Direct Stream ladder lists");
            }
        }
        var cut = new PlaybackOptions { MaxBitrate = 2_500_000 };
        // SDR (tone-mapped) only when it must: the encoder cannot make HDR, the profile lacks the kind, a burn-in, Dolby Vision 5.
        ToneMappedSdr(Decide(Hdr10(), caps: caps with { HdrEncoder = null }, options: cut), "no HDR-tested encoder");
        ToneMappedSdr(Decide(Hdr10(), profile: Profile(hdrDisplay: false), caps: caps, options: cut), "the profile lists no hdr kind");
        ToneMappedSdr(Decide(Hdr10(), profile: Profile(hevcBits: 8), caps: caps, options: cut), "no 10-bit HEVC in its MSE");
        // (On a host whose ffmpeg has the overlay filter: without it a burn-in is unplayable and the ladder would be empty.)
        ToneMappedSdr(Decide(Hdr10(), caps: caps with { Overlay = true }, options: cut with { BurnIn = new BurnInSubtitle { Id = "e3", StreamIndex = 3 } }),
                      "a burn-in is composed on tone-mapped SDR frames");
        // A picked quality below the source keeps the SDR ladder, also with a cap.
        ToneMappedSdr(Decide(Hdr10(), caps: caps, options: cut with { Quality = "720" }), "a picked quality keeps the SDR ladder");
    }

    /******************************************************************
     *  Spec, keys, argv
     ******************************************************************/

    private static VideoTranscodeSpec HdrRung(bool vtFrames = true, VideoRange range = VideoRange.Pq) => new()
    {
        Encoder = PlaybackEncoders.VideoToolboxHevc, Width = 1920, Height = 1080, Bitrate = 8_000_000, Level = "4.0", Range = range, VideoToolboxFrames = vtFrames,
        ColorPrimaries = "bt2020", ColorTransfer = range == VideoRange.Hlg ? "arib-std-b67" : "smpte2084", ColorSpace = "bt2020nc",
    };

    [Fact]
    public void An_hdr_rung_names_its_range_in_both_keys_and_every_sdr_key_is_unchanged()
    {
        // The SDR text is byte-for-byte the one every earlier rung keyed (no HDR token, no graph-version bump).
        var sdr = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = 4_000_000, Level = "3.1" };
        sdr.Canonical.Should().Be("h264|libx264|1280x720|4000000|vbv4400000/4000000|L3.1|bf3|g600|dec1|tm0|bt709/bt709/bt709|gv2");
        sdr.DeclaredCanonical.Should().Be("h264|1280x720|4000000|vbv4400000/4000000|L3.1|g600|dec1|tm0|bt709/bt709/bt709|gv2");

        HdrRung().Canonical.Should().EndWith("|hdr=pq|vtf");
        HdrRung().DeclaredCanonical.Should().EndWith("|hdr=pq", "the declared output does not depend on where the frames were scaled");
        HdrRung(range: VideoRange.Hlg).DeclaredCanonical.Should().EndWith("|hdr=hlg");
        HdrRung(vtFrames: false).Canonical.Should().EndWith("|hdr=pq");
        HdrRung().Codec.Should().Be("hvc1.2.4.L120.B0");
        (HdrRung() with { Range = VideoRange.Sdr, VideoToolboxFrames = false }).Codec.Should().Be("hvc1.1.6.L120.B0");
        // Another producer of the rung ignores VideoToolbox frames.
        (HdrRung() with { Encoder = PlaybackEncoders.NvencHevc }).KeepsVideoToolboxFrames.Should().BeFalse();
        PlaybackEncoderRegistry.PipelineOf(HdrRung()).Should().Be("hdr-videotoolbox");
        PlaybackEncoderRegistry.PipelineOf(HdrRung(vtFrames: false)).Should().Be("hdr");
    }

    [Fact]
    public void An_hdr_rungs_argv_keeps_ten_bit_pq_and_the_static_metadata_and_drops_only_the_dynamic_kinds()
    {
        var input = new PlaybackInput(new SourceVersion(1, 2, 3), "/media/Movies/Synthetic HDR (2024)/Synthetic HDR (2024).mkv");
        var plan = new SegmentPlan { Mode = SegmentPlanMode.Fixed, Duration = 8, Boundaries = [0, 4], KeyframeAt = [0, 4], ChunkStart = [true, true], CopyIndex = [0, 1], FrameRate = 24 };
        var hw = FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, HdrRung()).Arguments.Arguments.ToList();
        hw.Should().ContainInOrder("-hwaccel", "videotoolbox", "-hwaccel_output_format", "videotoolbox_vld", "-noaccurate_seek");
        hw[hw.IndexOf("-vf") + 1].Should().Be("scale_vt=w=1920:h=1080," + FfmpegPlaybackArgs.DynamicHdrSideDataDrop
                                               + ",setparams=range=tv:color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,setsar=1");
        hw.Should().ContainInOrder("-c:v", "hevc_videotoolbox", "-profile:v", "main10", "-tag:v", "hvc1");
        var sw = FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, HdrRung(vtFrames: false)).Arguments.Arguments.ToList();
        sw.Should().NotContain("-hwaccel");
        sw[sw.IndexOf("-vf") + 1].Should().StartWith("scale=1920:1080:flags=bicubic:out_range=tv,format=p010le," + FfmpegPlaybackArgs.DynamicHdrSideDataDrop);
        FfmpegPlaybackArgs.DynamicHdrSideDataDrop.Should().NotContain("MASTERING_DISPLAY").And.NotContain("CONTENT_LIGHT_LEVEL").And.Contain("DOVI_RPU_BUFFER");
        // The self-test encodes the same HDR rung from synthetic software frames.
        var test = FfmpegPlaybackArgs.SelfTestRun(HdrRung(), PlaybackEncoderRegistry.SelfTestPlan(), 0).Arguments.Arguments.ToList();
        test.Should().NotContain("-hwaccel");
        test[test.IndexOf("-vf") + 1].Should().Contain("format=p010le").And.Contain("color_trc=smpte2084");
        // An HDR rung is HEVC and never tone-mapped.
        var h264 = () => FfmpegPlaybackArgs.TranscodeChunk(input, plan, 0, 1, HdrRung(vtFrames: false) with { Encoder = PlaybackEncoders.Libx264, Level = "4.0" });
        h264.Should().Throw<ArgumentException>();
    }

    /******************************************************************
     *  Gate: the HDR self-test
     ******************************************************************/

    private static readonly PlaybackEnvironment Env = NodePlaybackFakes.VideoToolbox;

    private static EncoderSelfTest Hdr(bool usable, bool reliable, string? codec = "hvc1.2.4.L63.B0")
        => new(Env.SignatureOf(PlaybackEncoders.VideoToolboxHevc).Id + PlaybackEncoderRegistry.HdrTestSuffix, PlaybackEncoders.VideoToolboxHevc, usable, reliable, true, codec,
               usable ? null : "the stream is not HEVC Main10 (hvc1.1.6.L63.B0)", DateTime.UtcNow, 50);

    [Fact]
    public async Task Hdr_rungs_are_offered_only_once_the_hevc_encoders_hdr_self_test_passed()
    {
        var root = Directory.CreateTempSubdirectory("snacks-hdr-rung-").FullName;
        try
        {
            await using var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => root, _ => Task.FromResult(Env));
            registry.UseEnvironment(Env);
            PlaybackCapabilities Offered() => registry.Offered(Env.Capabilities, Env.FallbackH264, startTests: false);

            Offered().HdrEncoder.Should().BeNull("untested: HDR sessions play the Original only");
            registry.Record(Hdr(usable: false, reliable: false));
            Offered().HdrEncoder.Should().BeNull("an encoder that wrote 8-bit Main is not offered for HDR");
            registry.Record(Hdr(usable: true, reliable: true));
            Offered().HdrEncoder.Should().Be(PlaybackEncoders.VideoToolboxHevc);
            registry.HdrResult(PlaybackEncoders.VideoToolboxHevc)!.Codec.Should().StartWith("hvc1.2.4");
            // An HEVC encoder that is not offered at all takes its HDR rungs with it.
            registry.Record(new EncoderSelfTest(Env.SignatureOf(PlaybackEncoders.VideoToolboxHevc).Id, PlaybackEncoders.VideoToolboxHevc, false, false, false, null, "busy", DateTime.UtcNow, 1));
            Offered().Should().Match<PlaybackCapabilities>(c => c.HevcEncoder == null && c.HdrEncoder == null);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        PlaybackEncoderRegistry.IsMain10("hvc1.2.4.L120.B0").Should().BeTrue();
        PlaybackEncoderRegistry.IsMain10("hev1.2.4.L93.90").Should().BeTrue();
        PlaybackEncoderRegistry.IsMain10("hvc1.1.6.L120.B0").Should().BeFalse();
        PlaybackEncoderRegistry.IsMain10(null).Should().BeFalse();
    }

    /******************************************************************
     *  Cluster
     ******************************************************************/

    [Fact]
    public void Only_a_node_with_an_hdr_tested_hevc_encoder_gets_hdr_chunks_and_an_older_node_refuses_them()
    {
        var hevc = Env.SignatureOf(PlaybackEncoders.VideoToolboxHevc).Id;
        var h264 = Env.SignatureOf(PlaybackEncoders.VideoToolboxH264).Id;
        EncoderSelfTest Plain(string id, string encoder) => new(id, encoder, true, true, true, "hvc1.1.6.L63.B0", null, DateTime.UtcNow, 9);
        NodePlaybackCapabilities Advert(params EncoderSelfTest[] tests) => NodePlaybackAdvertisementBuilder.Build(new NodePlaybackAdvertisementBuilder.Input(
            FakeClusterPlaybackHost.OpenNode(), [new HardwareDevice { DeviceId = "apple" }], NodePlaybackStates.Ready, Env, [], tests));

        Advert(Plain(h264, PlaybackEncoders.VideoToolboxH264), Plain(hevc, PlaybackEncoders.VideoToolboxHevc)).Encoders.Should().OnlyContain(e => !e.Hdr10);
        var tested = Advert(Plain(h264, PlaybackEncoders.VideoToolboxH264), Plain(hevc, PlaybackEncoders.VideoToolboxHevc), Hdr(true, true));
        tested.Encoders.Single(e => e.Encoder == PlaybackEncoders.VideoToolboxHevc).Hdr10.Should().BeTrue();
        tested.Encoders.Single(e => e.Encoder == PlaybackEncoders.VideoToolboxH264).Hdr10.Should().BeFalse();
        // hdr10 is omitted when false: an SDR advertisement's bytes are unchanged.
        var wire = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        JsonSerializer.Serialize(Advert(Plain(hevc, PlaybackEncoders.VideoToolboxHevc)).Encoders, wire).Should().NotContain("hdr10");
        JsonSerializer.Serialize(tested.Encoders, wire).Should().Contain("\"hdr10\":true");

        // The chunk wire carries the range; an SDR chunk's JSON is unchanged; an older node rebuilds an SDR spec whose text differs.
        var input = new PlaybackInput(new SourceVersion(7, 123_456, 638_000_000_000_000_000), "/library/synthetic/title.mkv");
        var plan = new SegmentPlan { Mode = SegmentPlanMode.Fixed, Duration = 8, Boundaries = [0, 4], KeyframeAt = [0, 4], ChunkStart = [true, true], CopyIndex = [0, 1], FrameRate = 24 };
        var producer = ChunkWorks.Producer(Env, PlaybackEncoders.VideoToolboxHevc);
        NodeChunkWork Work(VideoTranscodeSpec spec) => NodeChunkWire.Create(ChunkWorks.Transcode(input, plan, spec, 0, 1), producer,
                                                                            new NodeChunkSource { SharedPath = "/library/synthetic/title.mkv" }, null, 0, TimeSpan.FromSeconds(60));
        var hdrWork = JsonSerializer.Deserialize<NodeChunkWork>(JsonSerializer.Serialize(Work(HdrRung()), NodeChunkWire.Json), NodeChunkWire.Json)!;
        NodeChunkWire.Decode(hdrWork, out var refusal)!.Spec.Should().Match<VideoTranscodeSpec>(s => s.Range == VideoRange.Pq && s.VideoToolboxFrames && s.Canonical == HdrRung().Canonical);
        refusal.Should().BeNull();
        JsonSerializer.Serialize(Work(HdrRung() with { Range = VideoRange.Sdr, VideoToolboxFrames = false, ColorPrimaries = "bt709", ColorTransfer = "bt709", ColorSpace = "bt709" }), NodeChunkWire.Json)
            .Should().NotContain("\"range\"").And.NotContain("videoToolboxFrames");
        hdrWork.Spec.Range = null;                                         // what a node of an older build reads
        hdrWork.Spec.VideoToolboxFrames = false;
        NodeChunkWire.Decode(hdrWork, out var older).Should().BeNull();
        older!.Status.Should().Be(409);
        hdrWork.Spec.Range = "rec2100";
        NodeChunkWire.Decode(hdrWork, out var bad).Should().BeNull();
        bad!.Status.Should().Be(400);
    }

    /******************************************************************
     *  Real VideoToolbox (macOS)
     ******************************************************************/

    private static SegmentPlan FixedPlan(double duration, params double[] boundaries) => new()
    {
        Mode = SegmentPlanMode.Fixed, Duration = duration, Boundaries = boundaries, KeyframeAt = boundaries,
        ChunkStart = boundaries.Select(_ => true).ToArray(), CopyIndex = Enumerable.Range(0, boundaries.Length).ToArray(), FrameRate = 24,
    };

    private static bool HasBox(byte[] init, string type) => init.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(type)) >= 0;

    [FfmpegFact]
    public async Task On_videotoolbox_an_hdr_rung_is_main10_pq_with_the_sources_mastering_metadata_and_its_code_values_across_chunks()
    {
        if (!OperatingSystem.IsMacOS() || !PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxHevc) || !PlaybackTestMedia.HasFilter("scale_vt")) return;
        var plan = FixedPlan(4, 0, 2);
        foreach (var (clip, transfer, colour, mastering) in new[] { ("pq-patches.mkv", "smpte2084", 16, true), ("hlg-patches.mkv", "arib-std-b67", 18, false) })
        {
            var source = media.Get(clip);
            var sourceFrame = ToneMapExecutionTests.FirstFrame(await CopyAsync(clip), 0, 640, 360);
            foreach (var vtFrames in new[] { true, false })
            {
                var spec = HdrRung(vtFrames, transfer == "smpte2084" ? VideoRange.Pq : VideoRange.Hlg) with
                {
                    Width = 640, Height = 360, Bitrate = 2_000_000, Level = VideoTranscodeSpec.HevcLevelFor(640, 360, 2_000_000), ColorTransfer = transfer,
                };
                var inits = new List<byte[]>();
                for (var k = 0; k < 2; k++)
                {
                    var dir = media.NewDirectory($"hdr-{colour}-{(vtFrames ? "vt" : "sw")}-{k}");
                    var result = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.TranscodeChunk(media.Input(clip), plan, k, 1, spec),
                                                                     new DirectorySegmentSink(dir), CancellationToken.None);
                    result.Primary.Issues.Should().BeEmpty(result.StandardError);
                    result.Primary.Segments.Should().NotBeEmpty();
                    result.Primary.Track!.Codec.Should().Be(spec.Codec, "the init declares exactly the rung's CODECS (HEVC Main10)");
                    result.Primary.Track.Color.Should().Be((9, colour, 9), $"{clip}: BT.2020 with its own transfer");
                    var init = File.ReadAllBytes(Path.Combine(dir, "init.mp4"));
                    HasBox(init, "mdcv").Should().Be(mastering, "the mastering display passes through when the source has it");
                    HasBox(init, "clli").Should().Be(mastering);
                    HasBox(init, "dvcC").Should().BeFalse();
                    inits.Add(init);
                    // Not tone-mapped: the patches keep their 10-bit code values (8-bit grey of left 321 / right 572 ≈ 80 / 143).
                    var frame = ToneMapExecutionTests.FirstFrame(dir, k, 640, 360);
                    double Mean(byte[] f, int x0, int x1) => Enumerable.Range(0, 360).SelectMany(y => Enumerable.Range(x0, x1 - x0).Select(x => (double)f[y * 640 + x])).Average();
                    Math.Abs(Mean(frame, 40, 280) - Mean(sourceFrame, 40, 280)).Should().BeLessThan(3, $"{clip} {(vtFrames ? "VideoToolbox" : "software")} frames: left patch kept");
                    Math.Abs(Mean(frame, 360, 600) - Mean(sourceFrame, 360, 600)).Should().BeLessThan(3, "right patch kept");
                }
                inits[1].Should().Equal(inits[0], "chunks from 0 and from a later boundary write one init: they join");
            }
        }

        async Task<string> CopyAsync(string clip)
        {
            var path = media.Get(clip);
            var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
            var copyPlan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.Copy, 24);
            var dir = media.NewDirectory("hdr-src-" + Path.GetFileNameWithoutExtension(clip));
            var result = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.VideoCopyRun(media.Input(clip), copyPlan, 0, new VideoCopySpec { TagHvc1 = true }),
                                                             new DirectorySegmentSink(dir), CancellationToken.None);
            result.Primary.Issues.Should().BeEmpty();
            return dir;
        }
    }

    [FfmpegFact]
    public async Task The_hdr_self_test_passes_on_videotoolbox_hevc_and_writes_main10()
    {
        if (!OperatingSystem.IsMacOS() || !PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxHevc)) return;
        var root = Directory.CreateTempSubdirectory("snacks-hdr-selftest-").FullName;
        try
        {
            var env = await new PlaybackCapabilityProbe(new Snacks.Services.FfmpegCapabilityService()).GetAsync();
            await using var registry = new PlaybackEncoderRegistry(new PlaybackEncoderOptions { BenchmarkWhenEnabled = false }, () => root, _ => Task.FromResult(env));
            var result = await registry.HdrSelfTestAsync(PlaybackEncoders.VideoToolboxHevc, CancellationToken.None);
            result.Should().Match<EncoderSelfTest>(r => r.Usable && r.ForcedIdrReliable && r.InitStable, result.Error ?? "");
            PlaybackEncoderRegistry.IsMain10(result.Codec).Should().BeTrue(result.Codec);
            result.SignatureId.Should().EndWith(PlaybackEncoderRegistry.HdrTestSuffix);
            registry.HdrResult(PlaybackEncoders.VideoToolboxHevc).Should().Be(result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
