using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Engine;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.Tests.Pipeline;
using Xunit;
using static Snacks.Tests.MediaServer.Playback.EngineTestSupport;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     The ladder: every permitted rung at or below min(source, 1080, client maximum, requested quality),
///     1080p 8 / 720p 4 / 480p 1.5 Mb/s scaled by pixel count inside each class's 16:9 box, never upscaled, H.264 or — for
///     the 1080 class, when the client plays HEVC and a hardware HEVC encoder exists — HEVC; mode (a) Original + lower rungs
///     on the copy plan, mode (b) the ladder alone on the two-level plan. Pure table tests.
/// </summary>
public sealed class PlaybackLadderTableTests
{
    private static DeviceProfile Profile(bool hevc = true, int maxHeight = 2160, int maxWidth = 3840, int h264Level = 52)
        => DeviceProfile.Normalize(new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = [], VideoCodecs = [], AudioCodecs = [] },
            Mse = new MseProfileRequest
            {
                VideoCodecs = hevc ? [new() { Codec = "h264", MaxLevel = h264Level }, new() { Codec = "hevc", MaxBitDepth = 10 }] : [new() { Codec = "h264", MaxLevel = h264Level }],
                AudioCodecs = ["aac"],
            },
            Hdr = [], MaxWidth = maxWidth, MaxHeight = maxHeight, MaxAudioChannels = 2, AudioTrackSwitching = true,
        }, out _)!;

    private static readonly PlaybackCapabilities MacHevc = new() { H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true };
    private static readonly PlaybackCapabilities Software = new() { H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true };

    /// <summary> An MPEG-2 source (never copied into MSE: every session is transcode-only) of the given shape. </summary>
    private static PlaybackSource Source(int width, int height, int sarNum = 1, int sarDen = 1, double fps = 24000.0 / 1001) => new()
    {
        FileId = 1, Container = "matroska", DurationSeconds = 600, Bitrate = 20_000_000, VideoCodec = "mpeg2video", Width = width, Height = height,
        SarNum = sarNum, SarDen = sarDen, BitDepth = 8, PixelFormat = "yuv420p", FrameRate = fps,
        Audio = [new StoredAudioStream { Index = 1, Codec = "ac3", Channels = 2, Default = true }],
    };

    private static string Ladder(PlaybackSource source, DeviceProfile? profile = null, PlaybackOptions? options = null, PlaybackCapabilities? caps = null)
    {
        var decision = PlaybackDecider.Decide(source, profile ?? Profile(), options ?? new PlaybackOptions(), caps ?? MacHevc);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.PlanMode.Should().Be(SegmentPlanMode.TwoLevel);
        return string.Join(" ", decision.Variants.Select(v => FormattableString.Invariant($"{v.Id}:{v.Width}x{v.Height}@{v.Bitrate / 1000}k/{v.Transcode!.Codec}")));
    }

    [Theory]
    // Sources × client caps × quality caps → id:WxH@kb/s/CODECS, best first.
    [InlineData("1080p 16:9, HEVC client + VT HEVC", 1920, 1080, 1, 1, true, null, null,
                "1080:1920x1080@8000k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("4K is never above 1080", 3840, 2160, 1, 1, true, null, null,
                "1080:1920x1080@8000k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("2.39:1 fits each 16:9 box", 1920, 804, 1, 1, true, null, null,
                "804:1920x804@5956k/hvc1.1.6.L120.B0 536:1280x536@2978k/avc1.64001F 358:854x358@1119k/avc1.64001F")]
    [InlineData("4:3 fits each 16:9 box", 1440, 1080, 1, 1, true, null, null,
                "1080:1440x1080@6000k/hvc1.1.6.L120.B0 720:960x720@3000k/avc1.64001F 480:640x480@1124k/avc1.64001F")]
    [InlineData("a non-standard top keeps its size (1080 class), never upscaled", 1776, 1000, 1, 1, true, null, null,
                "1000:1776x1000@6852k/hvc1.1.6.L120.B0 720:1278x720@3994k/avc1.64001F 480:852x480@1496k/avc1.64001F")]
    [InlineData("anamorphic DVD (720×480, SAR 32:27) is one 16:9 rung", 720, 480, 32, 27, true, null, null,
                "480:854x480@1500k/avc1.64001F")]
    [InlineData("a 360p source is one rung at its own size", 640, 360, 1, 1, true, null, null,
                "360:640x360@843k/avc1.64001F")]
    [InlineData("a 500p source (720 class) has no 480p rung (too close)", 888, 500, 1, 1, true, null, null,
                "500:888x500@1927k/avc1.64001F")]
    [InlineData("quality 720 caps the top", 1920, 1080, 1, 1, true, "720", null,
                "720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("quality 480", 1920, 1080, 1, 1, true, "480", null,
                "480:854x480@1500k/avc1.64001F")]
    [InlineData("maxBitrate 4 Mb/s: 1080p at 3.84 Mb/s, 720p (no cheaper) dropped", 1920, 1080, 1, 1, true, null, 4_000_000L,
                "1080:1920x1080@3840k/hvc1.1.6.L120.B0 480:854x480@1500k/avc1.64001F")]
    [InlineData("maxBitrate 1 Mb/s: a starved 1080p gives way to 480p", 1920, 1080, 1, 1, true, null, 1_000_000L,
                "480:854x480@840k/avc1.64001F")]
    [InlineData("a client without HEVC gets H.264 everywhere", 1920, 1080, 1, 1, false, null, null,
                "1080:1920x1080@8000k/avc1.640028 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    public void The_ladder_table(string label, int width, int height, int sarNum, int sarDen, bool hevcClient, string? quality, long? maxBitrate, string expected)
    {
        _ = label;
        Ladder(Source(width, height, sarNum, sarDen), Profile(hevcClient), new PlaybackOptions { Quality = quality ?? "auto", MaxBitrate = maxBitrate })
            .Should().Be(expected);
    }

    [Fact]
    public void Hevc_needs_both_a_hardware_encoder_and_an_hevc_client_and_only_the_1080_class_uses_it()
    {
        Ladder(Source(1920, 1080), caps: Software).Should().NotContain("hvc1", "no hardware HEVC encoder: H.264 everywhere");
        Ladder(Source(1920, 1080), Profile(hevc: false)).Should().NotContain("hvc1");
        PlaybackCapabilityProbe.ChooseHevcEncoder(new HashSet<string> { "hevc_videotoolbox", "libx265" }, macOs: true).Should().Be(PlaybackEncoders.VideoToolboxHevc);
        PlaybackCapabilityProbe.ChooseHevcEncoder(new HashSet<string> { "libx265" }, macOs: true).Should().BeNull("software HEVC is never used for playback");
        PlaybackCapabilityProbe.ChooseHevcEncoder(new HashSet<string> { "hevc_videotoolbox" }, macOs: false).Should().BeNull();

        var rung = PlaybackDecider.Decide(Source(1920, 1080), Profile(), new PlaybackOptions(), MacHevc).Rung!;
        rung.VideoCodec.Should().Be("hevc");
        rung.BFrames.Should().Be(0);
        rung.Canonical.Should().StartWith("hevc|hevc_videotoolbox|1920x1080|8000000|vbv8800000/8000000|L4.0|bf0|");
        VideoTranscodeSpec.HevcLevelFor(1280, 720, 4_000_000).Should().Be("3.1");
        VideoTranscodeSpec.HevcLevelFor(1920, 1080, 30_000_000).Should().Be("5.1");
        VideoTranscodeSpec.HevcLevelFor(3840, 2160, 8_000_000).Should().Be("5.0");
        var args = FfmpegPlaybackArgs.TranscodeChunk(new PlaybackInput(new SourceVersion(1, 1, 1), "/media/a.mkv"), EngineTestSupport.CopyPlan(4), 1, 1, rung).Arguments.Arguments;
        string.Join(' ', args).Should().Contain("-c:v hevc_videotoolbox -profile:v main -tag:v hvc1 -b:v 8000k -maxrate 8800k -bufsize 8000k -g 600 -bf 0 -allow_sw 0");
    }

    [Fact]
    public void Direct_stream_lists_the_original_and_every_lower_rung_on_the_copy_plan_and_an_hdr_original_stays_alone()
    {
        var h264 = Source(1920, 1080) with { VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40, Bitrate = 12_000_000 };
        var decision = PlaybackDecider.Decide(h264, Profile(), new PlaybackOptions(), MacHevc);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.PlanMode.Should().Be(SegmentPlanMode.Copy, "mode (a): never mixed with two-level sub-segments");
        decision.Variants.Select(v => v.Id).Should().Equal("orig", "1080", "720", "480");
        decision.Variants[0].Transcode.Should().BeNull();
        decision.Rungs.Should().HaveCount(3);

        var hdr = h264 with { VideoCodec = "hevc", VideoProfile = "Main 10", BitDepth = 10, PixelFormat = "yuv420p10le", ColorTransfer = "smpte2084", ColorPrimaries = "bt2020", Hdr = HdrFormat.Hdr10 };
        var hdrProfile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "hevc", MaxBitDepth = 10 }], AudioCodecs = ["aac"] }, Hdr = ["hdr10"],
        }, out _)!;
        PlaybackDecider.Decide(hdr, hdrProfile, new PlaybackOptions(), MacHevc).Variants.Select(v => v.Id).Should().Equal(["orig"], "one VIDEO-RANGE per ladder");
    }

    // Quality classes: one rule — the smallest standard 16:9 box holding the displayed picture — for labels, variants[].quality
    // and what a numeric quality keeps (QualityClass).
    [Theory]
    [InlineData(854, 480, 480, "480p")]
    [InlineData(640, 360, 480, "480p")]
    [InlineData(854, 356, 480, "480p")]       // a 2.39:1 480 rung (the old label read its height: "356p")
    [InlineData(862, 481, 480, "480p")]       // the player's slack: one line, 1 % of the width
    [InlineData(1024, 436, 720, "720p")]      // a scope SD picture wider than the 480 box
    [InlineData(960, 540, 720, "720p")]
    [InlineData(1280, 536, 720, "720p")]
    [InlineData(1292, 720, 720, "720p")]
    [InlineData(1294, 720, 1080, "1080p")]
    [InlineData(1920, 696, 1080, "1080p")]    // 2.76:1 — by its height alone it would be kept at quality 720
    [InlineData(1920, 804, 1080, "1080p")]
    [InlineData(1440, 1080, 1080, "1080p")]
    [InlineData(1998, 1080, 1080, "1080p")]   // DCI flat (Lima): wider than the box, still 1080 — never 4K
    [InlineData(2048, 858, 1080, "1080p")]
    [InlineData(2560, 1080, 1080, "1080p")]
    [InlineData(1920, 1082, 2160, "4K")]
    [InlineData(2560, 1440, 2160, "4K")]      // quality 1080 does not keep it (the old label said "1080p")
    [InlineData(3840, 1600, 2160, "4K")]
    [InlineData(3840, 2160, 2160, "4K")]
    [InlineData(4096, 1716, 2160, "4K")]      // DCI 4K scope: wider than the 2160 box, still 2160
    [InlineData(4096, 2160, 2160, "4K")]
    [InlineData(7680, 4320, 4320, "8K")]
    public void A_pictures_class_is_the_smallest_standard_box_holding_it_and_its_label_names_that_class(int width, int height, int expected, string label)
    {
        QualityClass.Of(width, height).Should().Be(expected);
        QualityClass.Label(width, height).Should().Be(label);
        PlaybackDecider.ResolutionLabel(width, height).Should().Be(label, "the Original's label is the class name");
        if (expected <= 1080) TranscodeRungPlanner.ClassOf(width, height).Should().Be(expected, "the rung class is the same rule");
    }

    [Theory]
    // Source size and bitrate, a numeric quality → the method and the ladder (the Original is kept exactly when its class ≤ q).
    [InlineData("Lima (1998×1080) at 1080: kept — a ≤ 1080-line picture is never transcoded by quality 1080", 1998, 1080, 4_900_000, "1080",
                "directStream", "orig 692:1280x692@3844k/avc1.64001F 462:854x462@1444k/avc1.64001F")]
    [InlineData("2.76:1 1920×696 at 720: its class is 1080 — transcoded into the 720 box like any 1080 picture", 1920, 696, 8_000_000, "720",
                "transcode", "464:1280x464@2578k/avc1.64001F 310:854x310@969k/avc1.64001F")]
    [InlineData("2.76:1 1920×696 at 1080: kept (its 1080-class rung is cheaper than the 8 Mb/s video)", 1920, 696, 8_000_000, "1080",
                "directStream", "orig 696:1920x696@5156k/hvc1.1.6.L120.B0 464:1280x464@2578k/avc1.64001F 310:854x310@969k/avc1.64001F")]
    [InlineData("2.40:1 1920×800 at 720: transcoded (as before)", 1920, 800, 8_000_000, "720",
                "transcode", "534:1280x534@2967k/avc1.64001F 356:854x356@1112k/avc1.64001F")]
    [InlineData("1024×436 SD scope at 480: its class is 720 — transcoded into the 480 box", 1024, 436, 2_000_000, "480",
                "transcode", "364:854x364@1138k/avc1.64001F")]
    [InlineData("640×360 at 480: kept (480 class; its same-size rung is cheaper)", 640, 360, 1_000_000, "480", "directStream", "orig 360:640x360@843k/avc1.64001F")]
    [InlineData("2560×1440 at 1080: transcoded (as before)", 2560, 1440, 20_000_000, "1080",
                "transcode", "1080:1920x1080@8000k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("DCI 4K scope 4096×1716 at 2160: kept", 4096, 1716, 40_000_000, "2160",
                "directStream", "orig 804:1920x804@5956k/hvc1.1.6.L120.B0 536:1280x536@2978k/avc1.64001F 358:854x358@1119k/avc1.64001F")]
    [InlineData("3840×1600 at 2160: kept", 3840, 1600, 30_000_000, "2160",
                "directStream", "orig 800:1920x800@5926k/hvc1.1.6.L120.B0 534:1280x534@2967k/avc1.64001F 356:854x356@1112k/avc1.64001F")]
    public void A_numeric_quality_keeps_the_original_exactly_when_its_class_is_not_above_it(string label, int width, int height, long bitrate, string quality,
                                                                                          string method, string ladder)
    {
        var source = DeciderTestSupport.H264(width, height, bitrate);
        var decision = PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions { Quality = quality }, DeciderTestSupport.MacHevc);
        PlaybackNames.Method(decision.Method).Should().Be(method, label);
        DeciderTestSupport.Ladder(decision).Should().Be(ladder, label);
        decision.Variants.Where(v => !v.IsOriginal).Should().OnlyContain(v => QualityClass.Of(v.Width, v.Height) <= int.Parse(quality, CultureInfo.InvariantCulture),
                                                                          $"{label}: every rung's class is at most the quality");
        foreach (var variant in decision.Variants)
        {
            variant.Label.Should().EndWith(QualityClass.Label(variant.Width, variant.Height), $"{label}: the label names the class");
            if (!variant.IsOriginal) PlaybackSessionService.QualityOf(variant).Should().Be(QualityClass.Of(variant.Width, variant.Height).ToString(CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void The_level_a_quality_locks_first_is_the_best_variant_of_a_class_at_most_that_quality()
    {
        // A 2.76:1 Direct Stream ladder (auto): the Original and its 1920×696 rung are 1080 by class though only 696 lines tall;
        // quality 720 starts on the 1280×464 rung of the 720 class (by height the Original, 696 ≤ 720, came first).
        var decision = PlaybackDecider.Decide(DeciderTestSupport.H264(1920, 696, 8_000_000), DeciderTestSupport.Profile(), new PlaybackOptions(), DeciderTestSupport.MacHevc);
        DeciderTestSupport.Ladder(decision).Should().Be("orig 696:1920x696@5156k/hvc1.1.6.L120.B0 464:1280x464@2578k/avc1.64001F 310:854x310@969k/avc1.64001F");
        PlaybackSessionService.InitialVariant(decision, "720").Should().Be("464");
        PlaybackSessionService.InitialVariant(decision, "1080").Should().Be("orig", "the Original first in its class");
        PlaybackSessionService.InitialVariant(decision, "480").Should().Be("310");
        PlaybackSessionService.InitialVariant(decision, "original").Should().Be("orig");
        decision.Variants.Select(v => v.Label).Should().Equal("Original · 1080p", "1080p", "720p", "480p");
    }

    [Fact]
    public void A_direct_stream_rung_of_the_originals_class_is_listed_only_when_it_is_cheaper_than_the_copied_video()
    {
        // Lima (1998×1080, 4.9 Mb/s) lists no 1920×1038 HEVC rung — no lower picture (the same class), and dearer than the copy.
        // Lower classes are listed (and shrunk under the copy's peak).
        var lima = PlaybackDecider.Decide(DeciderTestSupport.H264(1998, 1080, 4_900_000), DeciderTestSupport.Profile(),
                                          new PlaybackOptions { CopyPeak = new CopyPeakBound(5_200_000, 2.5, 4_800_000) }, DeciderTestSupport.MacHevc);
        DeciderTestSupport.Ladder(lima).Should().Be("orig 692:1280x692@3466k/avc1.64001F 462:854x462@1444k/avc1.64001F");
        // A 25 Mb/s remux of the same shape keeps its 1080-class rung (cheaper than the copy).
        var remux = PlaybackDecider.Decide(DeciderTestSupport.H264(1998, 1080, 25_000_000), DeciderTestSupport.Profile(),
                                           new PlaybackOptions { CopyPeak = new CopyPeakBound(30_000_000, 2.5, 24_000_000) }, DeciderTestSupport.MacHevc);
        remux.Variants.Select(v => v.Id).Should().Equal("orig", "1038", "692", "462");
    }

    // Which Direct Stream rungs exist is decided against the copied video's own rate (the copy plan's measured average), not
    // the file's bitrate, which counts every interleaved audio track.
    [Fact]
    public void A_1080p_copy_with_heavy_interleaved_audio_gets_no_1080_rung_above_its_own_video()
    {
        // "Mike Multi Audio": 1080p H.264 at 5.07 Mb/s inside a 12.7 Mb/s Matroska file (AC-3 5.1, FLAC 5.1, AC-3 2.0).
        var source = DeciderTestSupport.H264(1920, 1080, 12_675_762);
        var measured = new CopyPeakBound(5_550_000, 2.0, 5_150_000);         // the video packet scan's peak and average (+ fMP4 framing)
        var decision = PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions { CopyPeak = measured }, DeciderTestSupport.MacHevc);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        DeciderTestSupport.Ladder(decision).Should().Be("orig 720:1280x720@3468k/avc1.64001F 480:854x480@1500k/avc1.64001F",
            "an 8 Mb/s 1080 rung is not cheaper than a 5.15 Mb/s video (and the 720 rung is shrunk under the copy's peak)");
        decision.Rungs.Should().OnlyContain(r => r.Bitrate < measured.AverageBitsPerSecond, "no rung above the source video's own bitrate");
        decision.Rungs.Should().OnlyContain(r => r.PeakBitrate(measured.WindowSeconds) < measured.PeakBitsPerSecond, "every rung below the Original");

        // Without the copy's average (no plan yet) the file's bitrate stands in, as before.
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions(), DeciderTestSupport.MacHevc)).Should().StartWith("orig 1080:");
    }

    [Fact]
    public void A_same_class_rung_is_left_out_when_the_class_bitrate_is_not_below_the_copied_videos_even_where_the_bound_would_not_starve_it()
    {
        // A 7 Mb/s 1080p video in a 12 Mb/s file (two lossless tracks): against the file's rate the 8 Mb/s 1080 class was "lower",
        // and the copy's 7.7 Mb/s peak shrinks it only to a 4.8 Mb/s HEVC rung (not starved) — a same-picture re-encode the
        // copy outclasses. Against the video's own 7 Mb/s it is not lower, so the ladder has no 1080 rung.
        var source = DeciderTestSupport.H264(1920, 1080, 12_000_000);
        var measured = new CopyPeakBound(7_700_000, 2.0, 7_000_000);
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions { CopyPeak = measured }, DeciderTestSupport.MacHevc))
            .Should().Be("orig 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F");
        // The same copy in a file without audio weight (file rate ≈ video rate) gives the same ladder: only the video counts.
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(source with { Bitrate = 7_100_000 }, DeciderTestSupport.Profile(), new PlaybackOptions { CopyPeak = measured }, DeciderTestSupport.MacHevc))
            .Should().Be("orig 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F");
        // A 10 Mb/s video keeps its (shrunk) 1080 rung: 8 Mb/s is below it.
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(source, DeciderTestSupport.Profile(), new PlaybackOptions { CopyPeak = new CopyPeakBound(11_000_000, 2.0, 10_000_000) }, DeciderTestSupport.MacHevc))
            .Should().StartWith("orig 1080:1920x1080@");
    }

    [Theory]
    // The bounded ladder of a non-16:9 copy keeps each rung's box WIDTH — planned from the permitted ladder's top box (1280×720,
    // not the client's 1920×1080), a 2.40:1 1920×800 copy at 3.3 Mb/s has a 1280×534 H.264 rung (720 class), not a 1728×720 HEVC
    // one of the 1080 class its permitted ladder never had.
    [InlineData("2.40:1 1920×800 at 3.3 Mb/s (November Scope)", 1920, 800, 3_300_000, 3_811_000, 3_400_000, 4.0,
                "orig 534:1280x534@2822k/avc1.64001F 356:854x356@1112k/avc1.64001F")]
    [InlineData("2.40:1 1920×800 at 2.4 Mb/s: the 720 class is shrunk under the copy, still 1280 wide", 1920, 800, 2_400_000, 2_600_000, 2_450_000, 4.0,
                "orig 534:1280x534@1925k/avc1.64001F 356:854x356@1112k/avc1.64001F")]
    [InlineData("4:3 1440×1080 at 3 Mb/s: the 720 class is 960 wide", 1440, 1080, 3_000_000, 3_300_000, 3_000_000, 4.0,
                "orig 720:960x720@2444k/avc1.64001F 480:640x480@1124k/avc1.64001F")]
    public void A_non_16_9_direct_stream_ladder_under_the_copys_peak_keeps_each_rungs_box_width(string label, int width, int height, long bitrate, long peak,
                                                                                                 long average, double window, string expected)
    {
        var options = new PlaybackOptions { CopyPeak = new CopyPeakBound(peak, window, average) };
        var decision = PlaybackDecider.Decide(DeciderTestSupport.H264(width, height, bitrate), DeciderTestSupport.Profile(), options, DeciderTestSupport.MacHevc);
        decision.Method.Should().Be(PlaybackMethod.DirectStream, label);
        DeciderTestSupport.Ladder(decision).Should().Be(expected, label);
        decision.Rungs.Should().OnlyContain(r => r.PeakBitrate(window) < peak, label);
    }

    [Fact]
    public void No_rung_targets_more_than_the_copied_videos_average()
    {
        // "Alpha Irregular": a 1080p VBR copy averaging 2.94 Mb/s with 6.58 Mb/s peaks. Its 720 rung targeted the class's 4 Mb/s
        // (under the peak's bound, so listed below the Original) and sent more bits than the free copy on links between the two peaks.
        var source = DeciderTestSupport.H264(1920, 1080, 3_100_000);
        var measured = new CopyPeakBound(6_580_000, 2.0, 2_940_000);
        var decision = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { CopyPeak = measured });
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.Rungs.Should().NotBeEmpty().And.OnlyContain(r => r.Bitrate <= measured.AverageBitsPerSecond, "no rung above the copied video's own rate");
        DeciderTestSupport.Ladder(decision).Should().Be("orig 720:1280x720@2940k/avc1.64001F 480:854x480@1500k/avc1.64001F");
        decision.Rungs.Should().OnlyContain(r => r.PeakBitrate(measured.WindowSeconds) < measured.PeakBitsPerSecond, "and each below the Original's peak");
    }

    private static DeviceProfile DirectStreamProfile()
        => DeviceProfile.Normalize(new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = [], VideoCodecs = [], AudioCodecs = [] },
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }], AudioCodecs = ["aac"] },
            Hdr = [], MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = 2, AudioTrackSwitching = true,
        }, out _)!;

    [Theory]
    // Source bitrate, the copy's measured peak and counted window, a client maxBitrate → the Direct Stream ladder.
    [InlineData("2.5 Mb/s 1080p: the 1080 class starves under the copy's peak, 720 is shrunk", 2_500_000, 2_700_000, 4.0, null,
                "orig 720:1280x720@1999k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("10 Mb/s 1080p: the 1080 HEVC rung is shrunk below the copy, the rest unchanged", 10_000_000, 10_500_000, 2.0, null,
                "orig 1080:1920x1080@6562k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("30 Mb/s 1080p: the standard ladder fits under the copy untouched", 30_000_000, 40_000_000, 3.0, null,
                "orig 1080:1920x1080@8000k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("5.1 Mb/s 1080p: no 1080 rung (8 Mb/s is not lower) — the bound shrinks the 720 rung it has, not a 1080 top it would drop", 5_100_000, 5_200_000, 4.7, null,
                "orig 720:1280x720@3961k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    [InlineData("a copy below every rung's floor stands alone", 300_000, 350_000, 4.0, null,
                "orig")]
    [InlineData("a client maxBitrate under the copy's bound is the cap", 3_000_000, 6_000_000, 4.0, 3_200_000L,
                "orig 720:1280x720@3040k/avc1.64001F 480:854x480@1500k/avc1.64001F")]
    // A Direct Stream ladder's rungs are planned under the copied Original's measured peak: every permitted rung is still listed,
    // each declares less than the Original, and the Original is declared honestly (never raised to the highest rung's bound).
    public void A_direct_stream_ladder_is_planned_under_the_copied_originals_peak(string label, long bitrate, long copyPeak, double window, long? maxBitrate, string expected)
    {
        var options = new PlaybackOptions { MaxBitrate = maxBitrate, CopyPeak = new CopyPeakBound(copyPeak, window) };
        var decision = PlaybackDecider.Decide(DeciderTestSupport.H264(1920, 1080, bitrate, 40), DirectStreamProfile(), options, DeciderTestSupport.MacHevc);
        decision.Method.Should().Be(PlaybackMethod.DirectStream, label);
        DeciderTestSupport.Ladder(decision).Should().Be(expected, label);
        decision.Rungs.Should().OnlyContain(r => r.PeakBitrate(window) < copyPeak, $"{label}: every rung declares less than the Original");
    }

    [Fact]
    public void The_copys_peak_shrinks_rungs_but_never_adds_one_the_ladder_did_not_have()
    {
        // Which rungs a Direct Stream ladder has is decided by the bitrate they would have without the bound: a 360p copy at
        // 700 kb/s (its 360p class: 843 kb/s) has no 360p rung — even though the bound would shrink one to 600 kb/s.
        var small = DeciderTestSupport.H264(1920, 1080, 700_000, 40) with { Width = 640, Height = 360, VideoLevel = 30 };
        var bounded = PlaybackDecider.Decide(small, DirectStreamProfile(), new PlaybackOptions { CopyPeak = new CopyPeakBound(900_000, 4) }, DeciderTestSupport.MacHevc);
        bounded.Method.Should().Be(PlaybackMethod.DirectStream);
        DeciderTestSupport.Ladder(bounded).Should().Be("orig");
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(small, DirectStreamProfile(), new PlaybackOptions(), DeciderTestSupport.MacHevc)).Should().Be("orig", "as without the bound");
        // A 1080p copy at 20 Mb/s keeps its 1080 rung (8 Mb/s is lower), shrunk under a 12 Mb/s peak.
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(DeciderTestSupport.H264(1920, 1080, 20_000_000, 40), DirectStreamProfile(), new PlaybackOptions { CopyPeak = new CopyPeakBound(12_000_000, 2) }, DeciderTestSupport.MacHevc))
            .Should().Be("orig 1080:1920x1080@7499k/hvc1.1.6.L120.B0 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F");
    }

    [Fact]
    public void The_copy_estimate_counts_the_fmp4_framing_when_its_offsets_are_video_bytes_only()
    {
        // MP4 sample tables and packet scans index video sample bytes; a copied fMP4 segment adds ~16 bytes a sample (trun)
        // and its moof/mdat headers (Golf High Rate at 119.88 fps was declared 15.7 kb/s under its measured peak).
        KeyframeIndex Index(KeyframeByteSpan span) => new()
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.Mp4SampleTable, Keyframes = [0, 4, 8],
            ByteOffsets = [0, 1_000_000, 2_500_000], EndByteOffset = 3_000_000, ByteSpan = span,
        };
        var container = Index(KeyframeByteSpan.Container);
        var plan = SegmentPlanner.Plan(container, 12, SegmentPlanMode.Copy, 24);
        plan.Count.Should().Be(3);
        var (peak, average) = PlaybackSessionService.CopyBandwidth(plan, container, null, 24);
        peak.Should().Be(1_500_000 * 8 / 4, "container bytes already count every track");
        average.Should().Be(3_000_000 * 8 / 12);
        (peak, average) = PlaybackSessionService.CopyBandwidth(plan, Index(KeyframeByteSpan.Video), null, 24);
        peak.Should().Be((1_500_000 + PlaybackSessionService.FramingBytesPerSegment + 96 * PlaybackSessionService.FramingBytesPerFrame) * 8 / 4);
        average.Should().Be((3_000_000 + 3 * (PlaybackSessionService.FramingBytesPerSegment + 96 * PlaybackSessionService.FramingBytesPerFrame)) * 8 / 12);
    }

    [Fact]
    public void Video_starting_after_segment_zero_counts_the_filler_copy_of_its_first_keyframe()
    {
        // FFmpeg 7.1 (as on Linux CI) muxes ds1080low.mp4 with its video 5 ms after the AC-3 track; the splitter puts a copy of
        // the first keyframe in front of it as segment 0's filler, and segment 0 would come out 44 627 bytes over the estimate
        // (a declared Original below its measured peak).
        KeyframeIndex Index(double first, long? firstKeyframe) => new()
        {
            FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.Mp4SampleTable, Keyframes = [first, 4, 8],
            ByteOffsets = [0, 2_000_000, 3_000_000], EndByteOffset = 4_000_000, ByteSpan = KeyframeByteSpan.Video, FirstKeyframeBytes = firstKeyframe,
        };
        var framing = PlaybackSessionService.FramingBytesPerSegment + 96 * PlaybackSessionService.FramingBytesPerFrame;
        var late = Index(0.005, 400_000);
        var plan = SegmentPlanner.Plan(late, 12, SegmentPlanMode.Copy, 24);
        (plan.KeyframeAt[0] - plan.Boundaries[0]).Should().BeApproximately(0.005, 1e-9, "precondition: segment 0 starts before its first keyframe");
        PlaybackSessionService.CopyBandwidth(plan, late, null, 24).Peak
            .Should().Be((long)Math.Ceiling((2_000_000 + framing + 400_000 + PlaybackSessionService.FramingBytesPerFrame) * 8 / plan.DurationOf(0)),
                         "segment 0 carries the first keyframe twice");
        var onTime = Index(0, 400_000);
        PlaybackSessionService.CopyBandwidth(SegmentPlanner.Plan(onTime, 12, SegmentPlanMode.Copy, 24), onTime, null, 24).Peak
            .Should().Be((2_000_000 + framing) * 8 / 4, "no lead, no filler");
        var unknown = Index(0.005, null);
        PlaybackSessionService.CopyBandwidth(plan, unknown, null, 24).Peak
            .Should().Be((long)Math.Ceiling((2_000_000 + framing) * 8 / plan.DurationOf(0)), "an index that does not know the sample's size counts it as before");
    }

    [Fact]
    public void Without_the_copys_peak_the_ladder_is_unbounded_and_max_bitrate_under_inverts_the_vbv_peak_exactly()
    {
        // The bound is what changes the ladder (the decision before the plan exists, and every other caller, is unchanged).
        DeciderTestSupport.Ladder(PlaybackDecider.Decide(DeciderTestSupport.H264(1920, 1080, 2_500_000, 40), DirectStreamProfile(), new PlaybackOptions(), DeciderTestSupport.MacHevc))
            .Should().Be("orig 720:1280x720@4000k/avc1.64001F 480:854x480@1500k/avc1.64001F");

        // MaxBitrateUnder is the largest whole-kb/s target whose VBV bound stays below the peak.
        foreach (var peak in new long[] { 400_000, 1_000_001, 2_700_000, 5_590_000, 10_700_000, 48_000_000 })
        foreach (var window in new[] { 0.5, 1.0, 2.0, 2.002, 3.0, 4.0, 6.0 })
        {
            var bitrate = VideoTranscodeSpec.MaxBitrateUnder(peak, window);
            bitrate.Should().BeGreaterThan(0);
            (bitrate % 1000).Should().Be(0);
            Spec(bitrate).PeakBitrate(window).Should().BeLessThan(peak, $"{bitrate} under {peak} over {window} s");
            Spec(bitrate + 1000).PeakBitrate(window).Should().BeGreaterThanOrEqualTo(peak, "the largest such target");
        }
        VideoTranscodeSpec.MaxBitrateUnder(1, 4).Should().Be(0);
        VideoTranscodeSpec.MaxBitrateUnder(900, 4).Should().Be(0);

        static VideoTranscodeSpec Spec(long bitrate) => new() { Encoder = PlaybackEncoders.Libx264, Width = 1280, Height = 720, Bitrate = bitrate, Level = "4.0" };
    }
}

/// <summary>
///     The ladder on real ffmpeg and real sessions: the hardware HEVC rung's init matches the CODECS the master declares,
///     the master lists every rung with its own CODECS/BANDWIDTH/RESOLUTION/FRAME-RATE, and two sessions on different rungs
///     of one file each encode only the rung they fetch.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class PlaybackLadderSessionTests(PlaybackTestMedia media) : IClassFixture<PlaybackTestMedia>
{
    private static bool HevcVideoToolbox => OperatingSystem.IsMacOS() && PlaybackTestMedia.HasEncoder(PlaybackEncoders.VideoToolboxHevc);

    [FfmpegFact]
    public async Task The_videotoolbox_hevc_rung_emits_the_codecs_it_declares_and_joins_frame_exactly()
    {
        if (!HevcVideoToolbox) return;
        var path = media.Get("ladder.mkv");
        var index = new KeyframeIndex { FileId = 41, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = PlaybackTestMedia.ProbeKeyframes(path) };
        var plan = SegmentPlanner.Plan(index, PlaybackTestMedia.ProbeDuration(path), SegmentPlanMode.TwoLevel, 24);
        foreach (var (w, h, bitrate) in new[] { (1920, 1080, 8_000_000L), (1920, 804, 5_956_000L), (1280, 720, 4_000_000L) })
        {
            var spec = new VideoTranscodeSpec { Encoder = PlaybackEncoders.VideoToolboxHevc, Width = w, Height = h, Bitrate = bitrate, Level = VideoTranscodeSpec.HevcLevelFor(w, h, bitrate) };
            var dir = media.NewDirectory($"hevc-{w}x{h}");
            var starts = Enumerable.Range(0, plan.Count).Where(n => plan.ChunkStart[n]).ToList();
            var run = await PlaybackFfmpegRunner.RunAsync(PlaybackBinaries.FfmpegPath, FfmpegPlaybackArgs.TranscodeChunk(media.Input("ladder.mkv", 41), plan, 0, starts[1], spec),
                                                          new DirectorySegmentSink(dir), CancellationToken.None);
            run.Primary.Issues.Should().BeEmpty(run.StandardError);
            run.Primary.Track!.Codec.Should().Be(spec.Codec, $"{w}x{h} at {bitrate} declares the CODECS VideoToolbox emits");
            (run.Primary.Track.Width, run.Primary.Track.Height).Should().Be((w, h));
            run.Primary.Segments.Should().OnlyContain(s => s.SyncFirst, "forced IDRs start every segment");
        }
    }

    private static string Base(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>() + "/";

    private static List<string> Uris(string playlist) => playlist.Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    [FfmpegFact]
    public async Task A_transcode_session_lists_every_rung_with_its_own_codecs_bandwidth_resolution_and_frame_rate()
    {
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("transcode", "MPEG-2 is never copied into MSE");
        var top = HevcVideoToolbox ? "hevc" : "h264";
        session["variants"]!.AsArray().Select(v => $"{v!["id"]}:{v["height"]}:{v["bitrate"]}:{v["codec"]}").Should().Equal(
            $"1080:1080:8000000:{top}", "720:720:4000000:h264", "480:480:1500000:h264");

        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var streams = master.Split('\n').Where(l => l.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)).ToList();
        var topCodec = HevcVideoToolbox ? "hvc1.1.6.L120.B0" : (OperatingSystem.IsMacOS() ? "avc1.640028" : "avc1.640028");
        // BANDWIDTH = the most the rung's VBV lets a counted window carry — maximum rate (1.1 ×
        // target) plus the 1 × target buffer over the plan's shortest window (here its 2 s segments: max(½ · TARGETDURATION,
        // shortest segment)) — plus the largest audio rendition (160 kb/s AAC 2.0); AVERAGE-BANDWIDTH = target + audio.
        streams.Should().Equal(
            $"#EXT-X-STREAM-INF:BANDWIDTH=12960000,AVERAGE-BANDWIDTH=8160000,CODECS=\"{topCodec},mp4a.40.2\",RESOLUTION=1920x1080,FRAME-RATE=24.000,VIDEO-RANGE=SDR,AUDIO=\"aud\"",
            "#EXT-X-STREAM-INF:BANDWIDTH=6560000,AVERAGE-BANDWIDTH=4160000,CODECS=\"avc1.64001F,mp4a.40.2\",RESOLUTION=1280x720,FRAME-RATE=24.000,VIDEO-RANGE=SDR,AUDIO=\"aud\"",
            "#EXT-X-STREAM-INF:BANDWIDTH=2560000,AVERAGE-BANDWIDTH=1660000,CODECS=\"avc1.64001F,mp4a.40.2\",RESOLUTION=854x480,FRAME-RATE=24.000,VIDEO-RANGE=SDR,AUDIO=\"aud\"");
        Uris(master).Where(u => u.StartsWith("video/", StringComparison.Ordinal)).Select(u => u.Split('/')[1]).Should().Equal("1080", "720", "480");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task Two_sessions_on_different_rungs_of_one_file_each_encode_only_the_rung_they_fetch()
    {
        await using var h = await SessionHarness.StartAsync();
        await SetAsync(h, "transcodeThroughputPercent", 100);       // not an admission test: both sessions get the whole ladder
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ladder.mkv"));
        var a = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        var b = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        var masterA = await h.TextAsync(h.Browse.Adult, a["playbackUrl"]!.GetValue<string>());
        var masterB = await h.TextAsync(h.Browse.Adult, b["playbackUrl"]!.GetValue<string>());
        var r720 = Uris(masterA).Single(u => u.StartsWith("video/720/", StringComparison.Ordinal));
        var r480 = Uris(masterB).Single(u => u.StartsWith("video/480/", StringComparison.Ordinal));
        r720.Split('/')[2].Should().NotBe(r480.Split('/')[2], "each rung has its own key");
        Uris(masterA).Single(u => u.StartsWith("video/720/", StringComparison.Ordinal)).Should().Be(Uris(masterB).Single(u => u.StartsWith("video/720/", StringComparison.Ordinal)),
            "both sessions share a rung's renditions (one encode would serve both)");

        // A plays the 720 rung, B the 480 rung (client-side level locks), each from the start, reporting progress.
        var directory = media.NewDirectory("two-rungs");
        async Task<int> PlayAsync(JsonObject session, string rendition, string label)
        {
            var folder = Base(session) + rendition[..rendition.LastIndexOf('/')] + "/";
            var playlist = await h.TextAsync(h.Browse.Adult, Base(session) + rendition);
            var segments = Uris(playlist);
            var init = await h.BytesAsync(h.Browse.Adult, folder + "init.mp4", Retried503.Preparing);
            var parts = new List<byte[]>();
            for (var n = 0; n < segments.Count; n++) parts.Add(await h.BytesAsync(h.Browse.Adult, folder + segments[n], Retried503.Preparing));
            var joined = Path.Combine(directory, label + ".mp4");
            await File.WriteAllBytesAsync(joined, init.Concat(parts.SelectMany(p => p)).ToArray());
            var info = Fmp4InitParser.Parse(init).Track;
            info.Height.Should().Be(int.Parse(rendition.Split('/')[1], CultureInfo.InvariantCulture));
            return CountFrames(joined);
        }
        var frames = await Task.WhenAll(PlayAsync(a, r720, "a720"), PlayAsync(b, r480, "b480"));
        frames.Should().AllSatisfy(f => f.Should().Be(12 * 24, "every frame of the clip, once"));

        // Encode-ahead follows each session's active rung: once requests arrived, no 1080 (or other-rung) work started.
        var metrics = h.Engine.GetMetrics();
        metrics.Sets.Should().HaveCount(2);
        metrics.Sets.Select(s => s.ActiveVideo).Should().BeEquivalentTo([r720.Split('/')[2], r480.Split('/')[2]]);
        metrics.Jobs.Where(j => j.Kind == RenditionKind.VideoTranscode).Should().OnlyContain(j => j.Key == r720.Split('/')[2] || j.Key == r480.Split('/')[2],
            "only the rungs being fetched are encoded ahead");
        metrics.Counters.JobsFailed.Should().Be(0);
        foreach (var s in new[] { a, b }) (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(s).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary> Changes one media server setting through the admin API. </summary>
    internal static async Task SetAsync(SessionHarness h, string name, int value)
    {
        var settings = (await Snacks.Tests.MediaServer.Accounts.AccountsHarness.JsonAsync(await h.Browse.Accounts.Client.GetAsync("/api/media-server/settings")))["settings"]!.AsObject();
        settings[name] = value;
        (await h.Browse.Accounts.Client.PutAsync("/api/media-server/settings", new StringContent(settings.ToJsonString(), System.Text.Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static int CountFrames(string path)
    {
        var start = new ProcessStartInfo(PlaybackBinaries.FfprobePath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-count_frames", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        error.Trim().Should().BeEmpty("the rendition decodes cleanly");
        return int.Parse(output.Trim().Split('\n')[0], CultureInfo.InvariantCulture);
    }

    private static string SessionPath(JsonObject session) => "/api/media/v1/playback/sessions/" + session["sessionId"]!.GetValue<string>();

    private static PlaybackSessionOptions Options(TimeSpan scanWait)
        => new() { SweepInterval = TimeSpan.FromHours(1), ReplacedRenditionGrace = TimeSpan.FromMilliseconds(300), VideoBytesScanWait = scanWait };

    /// <summary> <c>EXT-X-STREAM-INF</c> rows: variant id, URI, BANDWIDTH, AVERAGE-BANDWIDTH. </summary>
    private static List<(string Variant, string Uri, long Peak, long Average)> Rows(string master)
    {
        var lines = master.Split('\n');
        var rows = new List<(string, string, long, long)>();
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var peak    = long.Parse(Regex.Match(lines[i], @"[:,]BANDWIDTH=(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            var average = long.Parse(Regex.Match(lines[i], @"[:,]AVERAGE-BANDWIDTH=(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            rows.Add((lines[i + 1].Split('/')[1], lines[i + 1].Trim(), peak, average));
        }
        return rows;
    }

    /// <summary> Every segment of a media playlist fetched: the highest per-segment bit rate and the mean. </summary>
    private static async Task<(double Peak, double Mean)> MeasureAsync(SessionHarness h, string playlistUrl)
    {
        var folder = playlistUrl[..(playlistUrl.LastIndexOf('/') + 1)];
        var lines = (await h.TextAsync(h.Browse.Adult, playlistUrl)).Split('\n').Select(l => l.Trim()).ToList();
        double peak = 0, bits = 0, seconds = 0;
        for (var i = 0; i + 1 < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
            var duration = double.Parse(lines[i]["#EXTINF:".Length..].TrimEnd(','), CultureInfo.InvariantCulture);
            var uri = lines.Skip(i + 1).First(l => l.Length > 0 && !l.StartsWith('#'));
            var bytes = (await h.BytesAsync(h.Browse.Adult, folder + uri, Retried503.Preparing)).Length;
            peak = Math.Max(peak, bytes * 8 / duration);
            bits += bytes * 8.0;
            seconds += duration;
        }
        return (peak, bits / seconds);
    }

    private static async Task<(JsonObject Session, string Master, (string Variant, string Uri, long Peak, long Average) Original, string Root)> PlayAsync(SessionHarness h, int movie)
    {
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream", "AC-3 is never direct-played");
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        return (session, master, Rows(master).Single(r => r.Variant == "orig"), masterUrl[..(masterUrl.LastIndexOf('/') + 1)]);
    }

    // The copied video's rate through real sessions: a multi-audio Matroska Direct Stream Original declares its video's peak and
    // mean, and no rung exceeds the copied video's own bitrate; without time for the scan, the first session falls back to the
    // container estimate (an upper bound) and the next one is exact.
    [FfmpegFact]
    public async Task A_multi_audio_matroska_original_declares_its_video_and_no_rung_exceeds_the_copied_video()
    {
        await using var h = await SessionHarness.StartAsync(Options(TimeSpan.FromMinutes(2)));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080multi.mkv"));
        var (session, master, original, root) = await PlayAsync(h, movie);

        var video = await MeasureAsync(h, root + original.Uri);
        var audio = (0.0, 0.0);
        foreach (Match m in Regex.Matches(master, @"#EXT-X-MEDIA:TYPE=AUDIO[^\n]*URI=""([^""]+)"""))
        {
            var measured = await MeasureAsync(h, root + m.Groups[1].Value);
            audio = (Math.Max(audio.Item1, measured.Peak), Math.Max(audio.Item2, measured.Mean));
        }
        Regex.Matches(master, "#EXT-X-MEDIA:TYPE=AUDIO").Count.Should().Be(3, "three audio tracks, three AAC stereo renditions (160 kb/s)");
        const long rendition = 160_000;
        var detail = FormattableString.Invariant(
            $"declared {original.Peak} / {original.Average}; measured video {video.Peak:F0} / {video.Mean:F0}, audio {audio.Item1:F0} / {audio.Item2:F0}");
        (original.Peak - rendition).Should().BeGreaterThanOrEqualTo((long)Math.Ceiling(video.Peak), $"an upper bound of the copied video's peak ({detail})");
        original.Peak.Should().BeLessThanOrEqualTo((long)(1.15 * (video.Peak + audio.Item1)), $"BANDWIDTH counts the video only ({detail}; 2.0 × before)");
        original.Average.Should().BeLessThanOrEqualTo((long)(1.15 * (video.Mean + audio.Item2)), $"so does AVERAGE-BANDWIDTH ({detail})");
        (original.Average - rendition).Should().BeGreaterThanOrEqualTo((long)Math.Floor(0.99 * video.Mean), $"and its average is the video's ({detail})");

        var rungs = session["variants"]!.AsArray().Where(v => v!["id"]!.GetValue<string>() != "orig").ToList();
        session["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).Should().Equal("original", "720", "480");
        rungs.Should().OnlyContain(v => v!["bitrate"]!.GetValue<long>() < video.Mean, $"no rung above the source video's own bitrate ({detail})");
        Rows(master).Where(r => r.Variant != "orig").Should().OnlyContain(r => r.Peak < original.Peak, "the Original tops the ladder");

        // A position-only PATCH keeps the playback (the index, plan and peak are the scan's, already).
        var opened = h.Engine.GetMetrics().Counters.SetsOpened;
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, SessionPath(session), new { positionSeconds = 4 })).StatusCode.Should().Be(HttpStatusCode.OK);
        h.Engine.GetMetrics().Counters.SetsOpened.Should().Be(opened);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(session))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task Without_time_for_the_scan_the_first_session_declares_the_container_bound_and_the_next_one_the_video()
    {
        await using var h = await SessionHarness.StartAsync(Options(TimeSpan.Zero));
        var movie = h.Movie(1);
        var path = media.Get("ds1080multi.mkv");
        var fileId = await h.UseMediaAsync(movie, path);
        var videoRate = PlaybackTestMedia.ProbeVideoBytes(path) * 8 / PlaybackTestMedia.ProbeDuration(path);

        var (first, _, firstOriginal, _) = await PlayAsync(h, movie);
        firstOriginal.Average.Should().BeGreaterThan((long)(2 * videoRate), "the Cues estimate counts every interleaved track (an upper bound, never under)");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(first))).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // The scan the first session started keeps running; once it is in, the next session plays on it.
        var keyframes = h.Services.GetRequiredService<KeyframeIndexService>();
        var info = new FileInfo(path);
        (await keyframes.VideoBytesAsync(new KeyframeSource(new SourceVersion(fileId, info.Length, info.LastWriteTimeUtc.Ticks), path, "matroska", "h264"),
                                         TimeSpan.FromMinutes(2), default)).Should().NotBeNull("the scan the first session started");
        var (second, _, secondOriginal, _) = await PlayAsync(h, movie);
        secondOriginal.Average.Should().BeLessThan((long)(1.15 * (videoRate + 160_000)), "the next session declares the video's own rate");
        second["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).Should().Equal("original", "720", "480");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(second))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // Through real sessions: the capped multi-audio copy, admission and the session JSON; a copied AAC track's real rate.
    [FfmpegFact]
    public async Task A_capped_multi_audio_matroska_copy_stays_a_copy_and_reserves_and_reports_its_video()
    {
        await using var h = await SessionHarness.StartAsync(Options(TimeSpan.FromMinutes(2)));
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080multi.mkv"));
        var admission = h.Services.GetRequiredService<PlaybackAdmissionController>();

        // maxBitrate 8 Mb/s: the file is 12.7 Mb/s, the copy about 5.3 — the copy fits, so it is not refused and transcoded.
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron, maxBitrate = 8_000_000 });
        session["method"]!.GetValue<string>().Should().Be("directStream", "the copy fits the 8 Mb/s cap");
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)];
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var original = Rows(master).Single(r => r.Variant == "orig");
        var video = await MeasureAsync(h, root + original.Uri);
        var detail = FormattableString.Invariant($"declared {original.Peak} / {original.Average}; measured video {video.Peak:F0} / {video.Mean:F0}");

        var reserved = admission.Snapshot().EgressBitsPerSecond;
        reserved.Should().BeLessThanOrEqualTo((long)(1.15 * original.Average), $"the upload reservation is the copy's ({reserved}; {detail})");
        reserved.Should().BeGreaterThanOrEqualTo((long)(0.95 * original.Average), $"({reserved}; {detail})");
        var originalView = session["variants"]!.AsArray().Single(v => v!["id"]!.GetValue<string>() == "orig")!;
        var reported = originalView["bitrate"]!.GetValue<long>();
        reported.Should().BeLessThanOrEqualTo((long)(1.15 * video.Mean), $"variants[orig].bitrate is the copied video's average ({reported}; {detail})");
        reported.Should().BeGreaterThanOrEqualTo((long)(0.95 * video.Mean), $"({reported}; {detail})");
        session["variants"]!.AsArray().Where(v => v!["id"]!.GetValue<string>() != "orig")
            .Should().OnlyContain(v => v!["bitrate"]!.GetValue<long>() + 160_000 <= 8_000_000, "the rungs keep the cap");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(session))).StatusCode.Should().Be(HttpStatusCode.NoContent);
        admission.Snapshot().EgressBitsPerSecond.Should().Be(0);

        // A cap below the copy's own rate transcodes, with the cap as the reason.
        var low = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron, maxBitrate = 3_000_000 });
        low["method"]!.GetValue<string>().Should().Be("transcode");
        low["transcode"]!["reason"]!.GetValue<string>().Should().Be(PlaybackDecider.CappedReason);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(low))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_copied_aac_track_in_matroska_declares_its_measured_rate()
    {
        await using var h = await SessionHarness.StartAsync(Options(TimeSpan.FromMinutes(2)));
        var movie = h.Movie(2);
        var path = media.Get("dsaaclow.mkv");
        await h.UseMediaAsync(movie, path);
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.MseOnly });
        session["method"]!.GetValue<string>().Should().Be("directStream");
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)];
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var original = Rows(master).Single(r => r.Variant == "orig");
        var video = await MeasureAsync(h, root + original.Uri);
        var audioUri = Regex.Match(master, @"#EXT-X-MEDIA:TYPE=AUDIO[^\n]*URI=""([^""]+)""").Groups[1].Value;
        var audio = await MeasureAsync(h, root + audioUri);
        var detail = FormattableString.Invariant(
            $"declared {original.Peak} / {original.Average}; measured video {video.Peak:F0} / {video.Mean:F0}, audio {audio.Peak:F0} / {audio.Mean:F0}");

        audio.Mean.Should().BeLessThan(100_000, $"a 64 kb/s AAC copy ({detail})");
        original.Peak.Should().BeLessThanOrEqualTo((long)(1.15 * (video.Peak + audio.Mean)), $"the copied AAC is declared at its real rate, not 160 kb/s ({detail})");
        original.Average.Should().BeLessThanOrEqualTo((long)(1.15 * (video.Mean + audio.Mean)), detail);
        (original.Average - video.Mean).Should().BeGreaterThanOrEqualTo(0.95 * audio.Mean, $"never under its real rate ({detail})");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, SessionPath(session))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [FfmpegFact]
    public async Task A_direct_stream_original_declares_more_bandwidth_than_every_rung_of_its_ladder()
    {
        // With the rungs' honest VBV bounds a 1080p rung (8 Mb/s, bound ≈ 12 Mb/s) could declare more than the copied 10 Mb/s
        // Original's measured peak, and hls.js (a real player under throttled ABR) would switch up from 480p to that rung instead
        // of the Original. The Original is declared just above every rung.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get("ds1080.mkv"));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream", "AC-3 is never direct-played");
        var master = await h.TextAsync(h.Browse.Adult, session["playbackUrl"]!.GetValue<string>());
        var lines = master.Split('\n');
        var rates = new List<(string Variant, long Bandwidth)>();
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var bandwidth = long.Parse(System.Text.RegularExpressions.Regex.Match(lines[i], @"[:,]BANDWIDTH=(\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            rates.Add((lines[i + 1].Split('/')[1], bandwidth));
        }
        rates.Select(r => r.Variant).Should().Contain("orig").And.Contain("1080", "a 1080 rung lower by bitrate");
        var original = rates.Single(r => r.Variant == "orig").Bandwidth;
        rates.Where(r => r.Variant != "orig").Should().OnlyContain(r => r.Bandwidth < original, $"the Original tops the ladder ({string.Join(", ", rates)})");
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary> <c>EXT-X-STREAM-INF</c> rows of a master: variant id, URI, BANDWIDTH. </summary>
    private static List<(string Variant, string Uri, long Bandwidth)> Variants(string master)
    {
        var lines = master.Split('\n');
        var rows = new List<(string, string, long)>();
        for (var i = 0; i + 1 < lines.Length; i++)
        {
            if (!lines[i].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var bandwidth = long.Parse(Regex.Match(lines[i], @"[:,]BANDWIDTH=(\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
            rows.Add((lines[i + 1].Split('/')[1], lines[i + 1].Trim(), bandwidth));
        }
        return rows;
    }

    /// <summary> The highest per-segment bit rate of a media playlist (every segment fetched). </summary>
    private static async Task<double> PeakAsync(SessionHarness h, string playlistUrl)
    {
        var folder = playlistUrl[..(playlistUrl.LastIndexOf('/') + 1)];
        var text = await h.TextAsync(h.Browse.Adult, playlistUrl);
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        double peak = 0;
        for (var i = 0; i + 1 < lines.Count; i++)
        {
            if (!lines[i].StartsWith("#EXTINF:", StringComparison.Ordinal)) continue;
            var duration = double.Parse(lines[i]["#EXTINF:".Length..].TrimEnd(','), CultureInfo.InvariantCulture);
            var uri = lines.Skip(i + 1).First(l => l.Length > 0 && !l.StartsWith('#'));
            var bytes = await h.BytesAsync(h.Browse.Adult, folder + uri, Retried503.Preparing);
            peak = Math.Max(peak, bytes.Length * 8 / duration);
        }
        return peak;
    }

    // Through real sessions: a Direct Stream Original declares its measured peak and tops the ladder planned under it, and a
    // position-only PATCH keeps the playback.
    [FfmpegTheory]
    [InlineData("ds1080low.mkv", new[] { "720", "480" })]          // 2.5 Mb/s: the 1080 class starves under the copy's peak (the 720 class may shrink to 540p)
    [InlineData("ds1080low.mp4", new[] { "720", "480" })]          // the same in MP4: video-only byte offsets (+ fMP4 framing)
    [InlineData("ds1080.mkv", new[] { "1080", "720", "480" })]     // 10 Mb/s: the 1080 HEVC rung is shrunk, still listed
    public async Task A_direct_stream_original_declares_its_measured_peak_and_tops_the_ladder_planned_under_it(string clip, string[] classes)
    {
        // The Original is not raised to the highest rung's VBV bound + 1 kb/s — a 2.5 Mb/s 1080p copy would be declared
        // 5.59 Mb/s (2.19 × its peak) and real players would stay on 480p/720p encodes on links that carry it.
        await using var h = await SessionHarness.StartAsync();
        var movie = h.Movie();
        await h.UseMediaAsync(movie, media.Get(clip));
        var session = await h.CreateAsync(h.Browse.Adult, new { itemId = movie, startPositionSeconds = 0, profile = Profiles.Electron });
        session["method"]!.GetValue<string>().Should().Be("directStream", "AC-3 is never direct-played");
        var masterUrl = session["playbackUrl"]!.GetValue<string>();
        var root = masterUrl[..(masterUrl.LastIndexOf('/') + 1)];
        var master = await h.TextAsync(h.Browse.Adult, masterUrl);
        var variants = Variants(master);
        session["variants"]!.AsArray().Select(v => v!["quality"]!.GetValue<string>()).Should().Equal(new[] { "original" }.Concat(classes), "every permitted rung class is listed");
        variants.Should().HaveCount(1 + classes.Length).And.Contain(v => v.Variant == "orig");

        var original = variants.Single(v => v.Variant == "orig");
        var video = await PeakAsync(h, root + original.Uri);
        var audioUri = Regex.Match(master, @"#EXT-X-MEDIA:TYPE=AUDIO[^\n]*URI=""([^""]+)""").Groups[1].Value;
        var audio = await PeakAsync(h, root + audioUri);
        // The AC-3 track becomes the 160 kb/s AAC rendition: the rest of BANDWIDTH is the copy's video, an upper bound of it.
        (original.Bandwidth - 160_000).Should().BeGreaterThanOrEqualTo((long)Math.Ceiling(video), "an upper bound of the copied video's real peak (fMP4 framing included)");
        original.Bandwidth.Should().BeLessThanOrEqualTo((long)(1.15 * (video + audio)),
            $"declared honestly: {original.Bandwidth} against a measured {video:F0} video + {audio:F0} audio");
        variants.Where(v => v.Variant != "orig").Should().OnlyContain(v => v.Bandwidth < original.Bandwidth, $"the Original tops the ladder ({string.Join(", ", variants)})");

        // A position-only PATCH keeps the playback: the same plan, index and copy peak give the same rungs (no swap).
        var opened = h.Engine.GetMetrics().Counters.SetsOpened;
        var patch = await h.SendAsync(h.Browse.Adult, HttpMethod.Patch, Base(session).TrimEnd('/'), new { positionSeconds = 4 });
        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());
        h.Engine.GetMetrics().Counters.SetsOpened.Should().Be(opened, "no new stream set was opened");
        (await h.TextAsync(h.Browse.Adult, masterUrl)).Should().Be(master);
        (await h.SendAsync(h.Browse.Adult, HttpMethod.Delete, Base(session).TrimEnd('/'))).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }
}
