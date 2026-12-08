using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Api.Playback;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Sessions;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Table tests of <see cref="PlaybackDecider"/> against the Electron 43.8.3 facts and the Dolby Vision rows, plus the
///     device-profile validation (the request shape).
/// </summary>
public sealed class PlaybackDeciderTests
{
    /// <summary> What SnacksPlayer's device-profile.js reports in Electron 43.8.3 on a Mac with an HDR display. </summary>
    private static DeviceProfileRequest ElectronRequest(bool hdrDisplay = true, bool trackSwitching = true, int channels = 2) => new()
    {
        DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4", "mov", "matroska", "webm"], VideoCodecs = ["h264", "hevc", "av1", "vp9"], AudioCodecs = ["aac", "mp3", "opus", "flac"] },
        Mse = new MseProfileRequest
        {
            VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }, new() { Codec = "av1", MaxBitDepth = 10 }, new() { Codec = "vp9", MaxBitDepth = 10 }],
            AudioCodecs = ["aac", "mp3", "opus", "flac"],
        },
        Hdr = hdrDisplay ? ["hdr10", "hlg"] : [],
        MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = channels, AudioTrackSwitching = trackSwitching,
    };

    private static DeviceProfile Electron(bool hdrDisplay = true, bool trackSwitching = true, int channels = 2)
        => DeviceProfile.Normalize(ElectronRequest(hdrDisplay, trackSwitching, channels), out _)!;

    private static readonly PlaybackCapabilities Mac = new() { H264Encoder = PlaybackEncoders.VideoToolboxH264, ZscaleToneMap = true };

    private static StoredAudioStream Audio(int index, string codec, int channels = 2, bool isDefault = false, string? profile = null, string language = "eng")
        => new() { Index = index, Codec = codec, Channels = channels, Default = isDefault, Profile = profile, Language = language };

    /// <summary> 1080p H.264 High 8-bit SDR in MKV, 10 Mb/s, AAC-LC 2.0 (default) + AC-3 5.1. </summary>
    private static PlaybackSource H264Mkv() => new()
    {
        FileId = 1, Container = "matroska", DurationSeconds = 600, Bitrate = 10_000_000, VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40,
        Width = 1920, Height = 1080, BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24000.0 / 1001,
        Audio = [Audio(1, "aac", 2, true, "LC"), Audio(2, "ac3", 6, false, null, "spa")],
    };

    /// <summary> 2160p HEVC Main 10 HDR10 in MKV, E-AC-3 5.1. </summary>
    private static PlaybackSource HevcHdr10() => new()
    {
        FileId = 2, Container = "matroska", DurationSeconds = 600, Bitrate = 40_000_000, VideoCodec = "hevc", VideoProfile = "Main 10", VideoLevel = 153,
        Width = 3840, Height = 2160, BitDepth = 10, PixelFormat = "yuv420p10le", FrameRate = 24000.0 / 1001,
        ColorPrimaries = "bt2020", ColorTransfer = "smpte2084", ColorSpace = "bt2020nc", Hdr = HdrFormat.Hdr10,
        Audio = [Audio(1, "eac3", 6, true)],
    };

    private static PlaybackDecision Decide(PlaybackSource source, DeviceProfile? profile = null, PlaybackOptions? options = null, PlaybackCapabilities? caps = null)
        => PlaybackDecider.Decide(source, profile ?? Electron(), options ?? new PlaybackOptions(), caps ?? Mac);

    /******************************************************************
     *  Electron facts
     ******************************************************************/

    [Fact]
    public void Matroska_direct_plays_through_video_src_when_the_client_lists_it()
    {
        var decision = Decide(H264Mkv());
        decision.Method.Should().Be(PlaybackMethod.DirectPlay);
        decision.SelectedAudioIndex.Should().Be(1);
        decision.PlanMode.Should().BeNull();
    }

    [Fact]
    public void Matroska_is_remuxed_for_mse_when_direct_play_is_off()
    {
        var decision = Decide(H264Mkv(), options: new PlaybackOptions { AllowDirectPlay = false });
        decision.Method.Should().Be(PlaybackMethod.DirectStream, "MSE never takes MKV: the video is copied into fMP4");
        decision.VideoCopy.Should().Be(new VideoCopySpec());
        decision.PlanMode.Should().Be(SegmentPlanMode.Copy);
        var noMkv = DeviceProfile.Normalize(ElectronRequest() with { DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] } }, out _)!;
        Decide(H264Mkv(), noMkv).Method.Should().Be(PlaybackMethod.DirectStream);
        Decide(H264Mkv(), noMkv).Reason.Should().Be("container matroska not supported");
    }

    [Theory]
    [InlineData("ac3")]
    [InlineData("eac3")]
    [InlineData("dts")]
    [InlineData("truehd")]
    [InlineData("alac")]
    public void Silent_or_failing_audio_codecs_are_never_direct_played_even_when_the_client_lists_them(string codec)
    {
        var source = H264Mkv() with { Audio = [Audio(1, codec, 6, true)] };
        var greedy = DeviceProfile.Normalize(ElectronRequest() with
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = ["matroska"], VideoCodecs = ["h264"], AudioCodecs = ["aac", codec] },
        }, out _)!;
        var decision = Decide(source, greedy);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.Reason.Should().Be($"audio codec {codec} not supported");
        decision.Audio.Should().ContainSingle().Which.Spec.Should().Be(new AudioRenditionSpec { StreamIndex = 1, Mode = AudioRenditionMode.Aac, Channels = 2, Bitrate = 160_000 });
    }

    [Fact]
    public void A_non_default_audio_track_direct_plays_only_with_audio_track_switching()
    {
        var source = H264Mkv() with { Audio = [Audio(1, "aac", 2, true, "LC"), Audio(2, "aac", 2, false, "LC", "spa")] };
        Decide(source, Electron(trackSwitching: true), new PlaybackOptions { AudioStreamIndex = 2 }).Method.Should().Be(PlaybackMethod.DirectPlay);
        var without = Decide(source, Electron(trackSwitching: false), new PlaybackOptions { AudioStreamIndex = 2 });
        without.Method.Should().Be(PlaybackMethod.DirectStream, "HLS lists every track in the AUDIO group instead");
        without.Reason.Should().Be("audio track switching not supported");
        without.SelectedAudioIndex.Should().Be(2);
        without.Audio.Select(a => (a.StreamIndex, a.Selected)).Should().Equal((1, false), (2, true));
        Decide(source, Electron(trackSwitching: false), new PlaybackOptions { AudioStreamIndex = 1 }).Method.Should().Be(PlaybackMethod.DirectPlay, "the default track needs no switching");
    }

    [Fact]
    public void Hdr10_direct_plays_on_an_hdr_display_once_the_audio_allows()
    {
        var source = HevcHdr10() with { Audio = [Audio(1, "aac", 2, true, "LC")] };
        Decide(source).Method.Should().Be(PlaybackMethod.DirectPlay);
        var streamed = Decide(HevcHdr10());
        streamed.Method.Should().Be(PlaybackMethod.DirectStream, "E-AC-3 forces HLS; HEVC Main 10 PQ is copied");
        streamed.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true });
        streamed.Variants.Should().ContainSingle("one VIDEO-RANGE per ladder: the SDR H.264 rung cannot join a PQ Original")
                .Which.Should().Match<PlannedVariant>(v => v.Id == "orig" && v.Range == VideoRange.Pq && v.Hdr == "hdr10" && v.Label == "Original · 4K HDR10");
    }

    [Fact]
    public void Hdr_on_an_sdr_display_is_tone_mapped_or_sent_as_hdr_without_a_mapper()
    {
        var decision = Decide(HevcHdr10(), Electron(hdrDisplay: false));
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Rung!.ToneMap.Should().BeTrue();
        decision.Rung.Should().Match<VideoTranscodeSpec>(r => r.Width == 1920 && r.Height == 1080 && r.ColorPrimaries == "bt709" && r.Encoder == PlaybackEncoders.VideoToolboxH264);
        decision.PlanMode.Should().Be(SegmentPlanMode.TwoLevel, "transcode-only sessions use the two-level plan");
        // The whole ladder is tone-mapped SDR (one VIDEO-RANGE per session).
        decision.Variants.Select(v => v.Id).Should().Equal("1080", "720", "480");
        decision.Variants.Should().OnlyContain(v => v.Range == VideoRange.Sdr && v.Transcode!.ToneMap);

        // No tone mapper: the HDR picture is copied (flat on an SDR display) rather than refused; E-AC-3 still becomes AAC.
        var flat = Decide(HevcHdr10(), Electron(hdrDisplay: false), caps: Mac with { ZscaleToneMap = false });
        flat.Method.Should().Be(PlaybackMethod.DirectStream);
        flat.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true });
        PlaybackDecider.IsFallback(flat).Should().BeTrue();
        flat.Reason.Should().Be("sent as it is: no tone mapper on this server, so HDR is sent to an SDR display");
        flat.Audio.Should().ContainSingle().Which.Spec.Mode.Should().Be(AudioRenditionMode.Aac);
    }

    [Fact]
    public void Hevc_ten_bit_needs_a_ten_bit_decoder_and_h264_high_10_is_always_transcoded()
    {
        var sdr10 = HevcHdr10() with { Hdr = HdrFormat.None, ColorTransfer = "bt709", ColorPrimaries = "bt709", ColorSpace = "bt709", Audio = [Audio(1, "aac", 2, true, "LC")] };
        var eightBit = DeviceProfile.Normalize(ElectronRequest() with
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 8 }], AudioCodecs = ["aac"] },
        }, out _)!;
        var decision = Decide(sdr10, eightBit);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Reason.Should().Be("video codec hevc 10-bit not supported");

        var hi10 = H264Mkv() with { VideoProfile = "High 10", BitDepth = 10, PixelFormat = "yuv420p10le" };
        Decide(hi10).Method.Should().Be(PlaybackMethod.Transcode);
    }

    /******************************************************************
     *  Dolby Vision
     ******************************************************************/

    [Theory]
    [InlineData(8, "smpte2084", VideoRange.Pq, "hdr10")]    // P8.1
    [InlineData(7, "smpte2084", VideoRange.Pq, "hdr10")]    // P7 base layer
    [InlineData(8, "arib-std-b67", VideoRange.Hlg, "hlg")]  // P8.4
    public void Dolby_vision_streams_its_base_layer_as_hevc_with_the_rpu_stripped(int dvProfile, string transfer, VideoRange range, string hdr)
    {
        var source = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = dvProfile, ColorTransfer = transfer, Audio = [Audio(1, "aac", 2, true, "LC")] };
        var decision = Decide(source);
        decision.Method.Should().Be(PlaybackMethod.DirectStream, "DV codec strings are unsupported: never Direct Play");
        decision.Reason.Should().Be("Dolby Vision is not supported for direct play");
        decision.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true, StripDolbyVisionRpu = true });
        decision.Variants.Single().Should().Match<PlannedVariant>(v => v.Range == range && v.Hdr == hdr && v.Codec == "hevc");
    }

    [Fact]
    public void Dolby_vision_profile_five_is_unplayable_without_a_dv_aware_tone_mapper()
    {
        var p5 = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 5, ColorTransfer = null };
        var decision = Decide(p5);
        decision.Playable.Should().BeFalse();
        decision.UnplayableReason.Should().Be("dolby_vision_p5_unsupported");
        // The Dolby-Vision-aware mapper is a *validated* libplacebo; the flag alone is not enough.
        Decide(p5, caps: Mac with { DolbyVisionToneMapper = true }).UnplayableReason.Should().Be("dolby_vision_p5_unsupported", "zscale ignores the RPU");
        var placebo = Decide(p5, caps: Mac with { DolbyVisionToneMapper = true, ToneMappers = [new ToneMapperSupport(ToneMapper.Libplacebo, true, [])] });
        placebo.Method.Should().Be(PlaybackMethod.Transcode, "profile 5 is never copied, even to an HDR display");
        placebo.Rung!.ToneMapper.Should().Be(ToneMapper.Libplacebo);
    }

    [Fact]
    public void Dolby_vision_on_an_sdr_display_tone_maps_its_base_layer()
    {
        var p81 = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 8 };
        var decision = Decide(p81, Electron(hdrDisplay: false));
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Rung!.ToneMap.Should().BeTrue();
    }

    /// <summary>
    ///     What the TV app reports on a Fire TV Edition TV with a Dolby Vision panel: its own decoders (MediaCodecList), so
    ///     exact codec lists, and the Dolby Vision profiles its <c>video/dolby-vision</c> decoder names.
    /// </summary>
    private static DeviceProfileRequest TvRequest(params int[] dolbyVision) => new()
    {
        DirectPlay = new DirectPlayProfileRequest
        {
            Containers = ["mp4", "mov", "matroska", "webm"], VideoCodecs = ["h264", "hevc", "av1", "vp9"],
            AudioCodecs = ["aac", "mp3", "opus", "flac", "vorbis", "ac3", "eac3", "ac4", "dts"],
        },
        Mse = new MseProfileRequest
        {
            VideoCodecs = [new() { Codec = "h264", MaxLevel = 51 }, new() { Codec = "hevc", MaxBitDepth = 10 }, new() { Codec = "av1", MaxBitDepth = 10 }, new() { Codec = "vp9", MaxBitDepth = 10 }],
            AudioCodecs = ["aac", "mp3", "opus", "flac", "vorbis", "ac3", "eac3", "ac4", "dts"],
        },
        Hdr = ["hdr10", "hlg", "dolbyvision"],
        MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = 2, AudioTrackSwitching = true,
        DolbyVision = [.. dolbyVision], ExactCodecs = true,
    };

    private static DeviceProfile Tv(params int[] dolbyVision) => DeviceProfile.Normalize(TvRequest(dolbyVision), out _)!;

    /// <summary> A Mac whose VideoToolbox HEVC passed the HDR self-test: HDR rungs join an HDR Original. </summary>
    private static readonly PlaybackCapabilities MacHevcHdr = new()
    {
        H264Encoder = PlaybackEncoders.VideoToolboxH264, HevcEncoder = PlaybackEncoders.VideoToolboxHevc, HdrEncoder = PlaybackEncoders.VideoToolboxHevc, ZscaleToneMap = true,
    };

    [Theory]
    [InlineData(5, null, "mp4")]           // profile 5: no compatible base layer
    [InlineData(8, "smpte2084", "matroska")] // profile 8.1
    public void Dolby_vision_direct_plays_with_its_dolby_audio_on_a_device_that_shows_its_profile(int dvProfile, string? transfer, string container)
    {
        var source = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = dvProfile, DolbyVisionCompatibility = dvProfile == 5 ? 0 : 1, ColorTransfer = transfer, Container = container };
        var decision = Decide(source, Tv(5, 8));
        decision.Method.Should().Be(PlaybackMethod.DirectPlay, "the TV decodes Dolby Vision and E-AC-3 itself: nothing is converted");
        decision.SelectedAudioIndex.Should().Be(1);
    }

    [Fact]
    public void Dolby_vision_is_copied_with_its_rpus_and_record_when_only_something_else_refuses_direct_play()
    {
        var p5 = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 5, DolbyVisionCompatibility = 0, ColorTransfer = null };
        var decision = Decide(p5, Tv(5, 8), new PlaybackOptions { AllowDirectPlay = false }, MacHevcHdr);
        decision.Method.Should().Be(PlaybackMethod.DirectStream, "profile 5 is copied to a device that shows it as Dolby Vision");
        decision.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true, KeepDolbyVision = true });
        decision.VideoCopy!.Canonical.Should().EndWith("|dvkeep=1");
        decision.Variants.Should().ContainSingle("a rung would leave Dolby Vision (and decode IPT without the Dolby-Vision-aware mapper)")
                .Which.Should().Match<PlannedVariant>(v => v.Id == "orig" && v.Hdr == "dolbyvision" && v.Range == VideoRange.Pq && v.Label == "Original · 4K Dolby Vision");

        var p81 = p5 with { DolbyVisionProfile = 8, DolbyVisionCompatibility = 1, ColorTransfer = "smpte2084" };
        var p81Decision = Decide(p81, Tv(5, 8), new PlaybackOptions { AllowDirectPlay = false }, MacHevcHdr);
        p81Decision.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true, KeepDolbyVision = true });
        p81Decision.Variants.Should().ContainSingle();
    }

    [Fact]
    public void A_dolby_vision_profile_the_device_does_not_name_plays_from_its_base_layer()
    {
        var p7 = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 7, DolbyVisionCompatibility = 6 };
        var decision = Decide(p7, Tv(5, 8));
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.Reason.Should().Be("Dolby Vision is not supported for direct play");
        decision.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true, StripDolbyVisionRpu = true }, "HDR10 from the base layer, as before");
        decision.Variants.Single().Hdr.Should().Be("hdr10");

        // Profile 5 to a device that names only 8: still the Dolby-Vision-aware mapper or nothing.
        var p5 = p7 with { DolbyVisionProfile = 5, DolbyVisionCompatibility = 0, ColorTransfer = null };
        Decide(p5, Tv(8)).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5);
    }

    [Fact]
    public void Profile_five_transcoded_for_a_dolby_vision_device_still_takes_only_the_dolby_vision_aware_mapper()
    {
        var p5 = HevcHdr10() with { Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 5, DolbyVisionCompatibility = 0, ColorTransfer = null };
        var placebo = MacHevcHdr with { DolbyVisionToneMapper = true, ToneMappers = [new ToneMapperSupport(ToneMapper.Libplacebo, true, [])] };
        var decision = Decide(p5, Tv(5, 8), new PlaybackOptions { Quality = "720" }, placebo);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Rung!.ToneMapper.Should().Be(ToneMapper.Libplacebo, "its frames are IPT: no HDR10 rung is encoded from them");
        decision.Variants.Should().OnlyContain(v => v.Range == VideoRange.Sdr);

        // Without that mapper the Original goes out with its Dolby Vision, over the quality or cap — never a refusal.
        foreach (var smaller in new[] { new PlaybackOptions { Quality = "720" }, new PlaybackOptions { MaxBitrate = 8_000_000 } })
        {
            var original = Decide(p5, Tv(5, 8), smaller, MacHevcHdr);
            original.Method.Should().Be(PlaybackMethod.DirectPlay);
            original.Reason.Should().Be("sent as it is: this server can't make Dolby Vision profile 5 smaller, so the Original is sent");
            var copied = Decide(p5, Tv(5, 8), smaller with { AllowDirectPlay = false }, MacHevcHdr);
            copied.VideoCopy.Should().Be(new VideoCopySpec { TagHvc1 = true, KeepDolbyVision = true });
        }
        // A burned-in subtitle: the players turn the subtitle off on this answer and play the Dolby Vision picture.
        Decide(p5, Tv(5, 8), new PlaybackOptions { AllowDirectPlay = false, BurnIn = new BurnInSubtitle { Id = "s1", StreamIndex = 3, Format = BurnInFormat.Pgs } }, MacHevcHdr)
            .UnplayableReason.Should().Be(UnplayableReasons.SubtitleBurnInUnavailable);
    }

    [Theory]
    [InlineData("ac3")]
    [InlineData("eac3")]
    [InlineData("dts")]
    public void Dolby_and_dts_audio_direct_play_on_a_device_whose_decoders_list_them(string codec)
    {
        var source = H264Mkv() with { Audio = [Audio(1, codec, 6, true)] };
        Decide(source, Tv()).Method.Should().Be(PlaybackMethod.DirectPlay, "an exact profile lists real decoders, not canPlayType answers");
        var truehd = Decide(source with { Audio = [Audio(1, "truehd", 8, true)] }, Tv());
        truehd.Method.Should().Be(PlaybackMethod.DirectStream, "this TV has no TrueHD decoder");
        truehd.Reason.Should().Be("audio codec truehd not supported");
    }

    [Fact]
    public void A_non_default_dolby_track_direct_plays_on_a_device_that_switches_tracks_itself()
    {
        var film = HevcHdr10() with { Audio = [Audio(1, "eac3", 6, true), Audio(2, "eac3", 6, false, null, "spa"), Audio(3, "truehd", 8, false)] };
        var spanish = Decide(film, Tv(), new PlaybackOptions { AudioStreamIndex = 2 });
        spanish.Method.Should().Be(PlaybackMethod.DirectPlay, "the TV selects the Spanish E-AC-3 track in the file: nothing is converted");
        spanish.SelectedAudioIndex.Should().Be(2);
        Decide(film, Tv(), new PlaybackOptions { AudioStreamIndex = 3 }).Method.Should().Be(PlaybackMethod.DirectStream, "no TrueHD decoder on this TV");
    }

    [Fact]
    public void Over_hls_dolby_tracks_are_copied_for_a_device_that_plays_them_and_encoded_for_a_browser()
    {
        var film = HevcHdr10() with
        {
            Audio = [Audio(1, "truehd", 8, true), Audio(2, "eac3", 6, false) with { Bitrate = 768_000 }, Audio(3, "ac3", 6, false), Audio(4, "aac", 2, false, "LC")],
        };
        var tv = Decide(film, Tv(), new PlaybackOptions { AllowDirectPlay = false });
        tv.Audio.Select(a => (a.StreamIndex, a.Spec.Mode, a.Spec.FrameSamples, a.Codec, a.Channels)).Should().Equal(
            (1, AudioRenditionMode.Aac, 1024, "mp4a.40.2", 2),
            (2, AudioRenditionMode.Copy, 1536, "ec-3", 6),
            (3, AudioRenditionMode.Copy, 1536, "ac-3", 6),
            (4, AudioRenditionMode.Copy, 1024, "mp4a.40.2", 2));
        tv.Audio[1].Spec.Bitrate.Should().Be(768_000, "the stream's own rate");
        tv.Audio[2].Spec.Bitrate.Should().Be(640_000, "an unrated AC-3 track declares a 5.1 rate");
        tv.Audio[1].Spec.Canonical.Should().Be("a2|copy|f1536");

        // A browser's MSE (no exact codecs, even listing them) and a TV whose decoders lack them: AAC, as before.
        var browser = DeviceProfile.Normalize(ElectronRequest() with { Mse = ElectronRequest().Mse! with { AudioCodecs = ["aac", "ac3", "eac3"] } }, out _)!;
        Decide(film, browser, new PlaybackOptions { AllowDirectPlay = false }).Audio.Where(a => a.StreamIndex is 2 or 3).Should().OnlyContain(a => a.Spec.Mode == AudioRenditionMode.Aac);
        var noDolby = DeviceProfile.Normalize(TvRequest() with { Mse = TvRequest().Mse! with { AudioCodecs = ["aac"] } }, out _)!;
        Decide(film, noDolby, new PlaybackOptions { AllowDirectPlay = false }).Audio.Where(a => a.StreamIndex is 2 or 3).Should().OnlyContain(a => a.Spec.Mode == AudioRenditionMode.Aac);
    }

    [Fact]
    public void The_dolby_vision_profile_list_is_validated()
    {
        DeviceProfile.Normalize(TvRequest(5, 8), out _)!.DolbyVisionProfiles.Should().BeEquivalentTo([5, 8]);
        DeviceProfile.Normalize(TvRequest(-1), out var negative).Should().BeNull();
        negative.Should().ContainSingle().Which.Should().Contain("profile.dolbyVision");
        DeviceProfile.Normalize(TvRequest(21), out _).Should().BeNull();
        DeviceProfile.Normalize(TvRequest([.. Enumerable.Range(0, 17)]), out _).Should().BeNull();
        var old = DeviceProfile.Normalize(ElectronRequest(), out _)!;
        old.DolbyVisionProfiles.Should().BeEmpty("a profile without the member keeps the base-layer rules");
        old.ExactCodecs.Should().BeFalse();
    }

    /******************************************************************
     *  Ladder, quality, caps
     ******************************************************************/

    [Fact]
    public void Direct_stream_lists_the_rung_only_where_it_is_lower_than_the_original()
    {
        var hls = new PlaybackOptions { AllowDirectPlay = false };
        // The Original plus every rung of the ladder that is lower than it (height or bitrate), all on the copy plan.
        var high = Decide(H264Mkv(), options: hls);
        high.Variants.Select(v => v.Id).Should().Equal("orig", "1080", "720", "480");
        high.Rung.Should().Match<VideoTranscodeSpec>(r => r.Width == 1920 && r.Height == 1080 && r.Bitrate == 8_000_000 && r.Level == "4.0" && r.Codec == "avc1.640028");
        high.Variants[0].Label.Should().Be("Original · 1080p");
        high.PlanMode.Should().Be(SegmentPlanMode.Copy, "mode (a): Original and rungs on copy boundaries");

        var low = Decide(H264Mkv() with { Bitrate = 4_000_000 }, options: hls);
        low.Variants.Select(v => v.Id).Should().Equal(["orig", "720", "480"], "an 8 Mb/s 1080p rung is not lower than a 4 Mb/s 1080p original");

        var uhd = Decide(H264Mkv() with { Width = 3840, Height = 2160, VideoLevel = 51, Bitrate = 30_000_000 }, options: hls);
        uhd.Variants.Select(v => (v.Id, v.Height)).Should().Equal(("orig", 2160), ("1080", 1080), ("720", 720), ("480", 480));
    }

    [Fact]
    public void A_requested_quality_or_bitrate_cap_transcodes_at_that_size()
    {
        var q720 = Decide(H264Mkv(), options: new PlaybackOptions { Quality = "720" });
        q720.Method.Should().Be(PlaybackMethod.Transcode);
        q720.Reason.Should().Be("a lower quality was requested");
        // Ladder: 720p is 4 Mb/s (not 8 Mb/s scaled by pixels: 3.556 Mb/s), and the 480p rung joins below it.
        q720.Rung.Should().Match<VideoTranscodeSpec>(r => r.Width == 1280 && r.Height == 720 && r.Level == "3.1" && r.Bitrate == 4_000_000);
        q720.Variants.Select(v => v.Id).Should().Equal("720", "480");

        var capped = Decide(H264Mkv(), options: new PlaybackOptions { MaxBitrate = 4_000_000 });
        capped.Method.Should().Be(PlaybackMethod.Transcode);
        capped.Rung!.Bitrate.Should().Be(4_000_000 - 160_000, "the cap covers video plus the selected audio rendition");
        capped.Rung.Height.Should().Be(1080);

        Decide(H264Mkv(), options: new PlaybackOptions { Quality = "original" }).Method.Should().Be(PlaybackMethod.DirectPlay);
        Decide(H264Mkv(), options: new PlaybackOptions { Quality = "1080" }).Method.Should().Be(PlaybackMethod.DirectPlay, "1080 is not lower than 1080");
    }

    [Fact]
    public void A_source_larger_than_the_device_is_transcoded_to_fit()
    {
        var small = DeviceProfile.Normalize(ElectronRequest() with { MaxWidth = 1920, MaxHeight = 1080 }, out _)!;
        var decision = Decide(H264Mkv() with { Width = 3840, Height = 2160, VideoLevel = 51 }, small);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        (decision.Rung!.Width, decision.Rung.Height).Should().Be((1920, 1080));
    }

    [Fact]
    public void The_rung_compensates_anamorphic_pixels_and_caps_only_frame_rates_above_sixty()
    {
        var dvd = H264Mkv() with { Width = 720, Height = 480, SarNum = 32, SarDen = 27, Bitrate = 6_000_000, VideoLevel = 30, Audio = [Audio(1, "ac3", 2, true)] };
        var rung = Decide(dvd, options: new PlaybackOptions { Quality = "480" }).Rung!;
        (rung.Width, rung.Height).Should().Be((854, 480), "720×480 at SAR 32:27 displays as 16:9");
        rung.ColorPrimaries.Should().Be("smpte170m", "an untagged SD source keeps its BT.601 matrix");

        var hfr = Decide(H264Mkv() with { FrameRate = 120000.0 / 1001 }, options: new PlaybackOptions { Quality = "720" }).Rung!;
        hfr.FrameDecimation.Should().Be(2, "119.88 fps → 59.94 fps");
        hfr.Level.Should().Be("3.2");
        Decide(H264Mkv() with { FrameRate = 60000.0 / 1001 }, options: new PlaybackOptions { Quality = "720" }).Rung!.FrameDecimation.Should().Be(1);
        Decide(H264Mkv() with { FrameRate = 25 }, options: new PlaybackOptions { Quality = "720" }).Rung!.FrameDecimation.Should().Be(1, "never forced to another rate");
    }

    [Fact]
    public void Audio_renditions_copy_aac_lc_and_encode_everything_else()
    {
        var source = H264Mkv() with
        {
            Audio = [Audio(1, "aac", 2, true, "LC"), Audio(2, "ac3", 6), Audio(3, "aac", 2, false, "HE-AAC"), Audio(4, "truehd", 8), Audio(5, "opus", 2)],
        };
        var stereo = Decide(source, options: new PlaybackOptions { AllowDirectPlay = false });
        stereo.Audio.Select(a => (a.StreamIndex, a.Spec.Mode, a.Channels)).Should().Equal(
            (1, AudioRenditionMode.Copy, 2), (2, AudioRenditionMode.Aac, 2), (3, AudioRenditionMode.Aac, 2), (4, AudioRenditionMode.Aac, 2), (5, AudioRenditionMode.Aac, 2));
        stereo.Audio.Should().OnlyContain(a => a.Codec == "mp4a.40.2");

        var surround = Decide(source, Electron(channels: 6), new PlaybackOptions { AllowDirectPlay = false });
        surround.Audio[1].Spec.Should().Be(new AudioRenditionSpec { StreamIndex = 2, Mode = AudioRenditionMode.Aac, Channels = 6, Bitrate = 384_000 });
        surround.Audio[3].Spec.Channels.Should().Be(6, "7.1 TrueHD → AAC 5.1 on a 6-channel device");
    }

    [Fact]
    public void Codecs_outside_the_a5a_copy_set_are_direct_played_or_transcoded()
    {
        var av1 = H264Mkv() with { VideoCodec = "av1", VideoProfile = "Main", Container = "webm", Audio = [Audio(1, "opus", 2, true)] };
        Decide(av1).Method.Should().Be(PlaybackMethod.DirectPlay);
        var av1Mkv = av1 with { Container = "avi" };
        var decision = Decide(av1Mkv);
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Reason.Should().Be("video codec av1 is transcoded");
        var mpeg2 = H264Mkv() with { VideoCodec = "mpeg2video", Container = "mpegts", Width = 720, Height = 576 };
        Decide(mpeg2).Method.Should().Be(PlaybackMethod.Transcode);
    }

    [Fact]
    public void Without_an_encoder_or_video_facts_the_file_is_still_sent()
    {
        var noEncoder = new PlaybackCapabilities { ZscaleToneMap = true };
        // HDR the server cannot convert: its picture is copied as it is (the audio needs no video encoder).
        var hdr = Decide(HevcHdr10(), Electron(hdrDisplay: false), caps: noEncoder);
        hdr.Method.Should().Be(PlaybackMethod.DirectStream);
        hdr.Reason.Should().Be("sent as it is: this server has no H.264 encoder, so HDR is sent to an SDR display");

        // Anything else: the file itself, for the device to try — unless Direct Play already failed on it, or it direct-plays nothing.
        var mpeg2 = H264Mkv() with { VideoCodec = "mpeg2video", Container = "mpegts", Width = 720, Height = 576 };
        var tried = Decide(mpeg2, caps: noEncoder);
        tried.Method.Should().Be(PlaybackMethod.DirectPlay);
        tried.Reason.Should().Be("sent as it is: this server has no H.264 encoder");
        tried.SelectedAudioIndex.Should().Be(1);
        Decide(mpeg2, options: new PlaybackOptions { AllowDirectPlay = false }, caps: noEncoder).UnplayableReason.Should().Be(UnplayableReasons.TranscodeUnavailable);

        Decide(H264Mkv() with { VideoCodec = null }).Should().Match<PlaybackDecision>(d => d.Method == PlaybackMethod.DirectPlay && d.Reason == "sent as it is: the file's video could not be read");
        Decide(H264Mkv() with { Height = null }, options: new PlaybackOptions { AllowDirectPlay = false }).UnplayableReason.Should().Be(UnplayableReasons.NoVideo);
        var mseOnly = DeviceProfile.Normalize(ElectronRequest() with { DirectPlay = new DirectPlayProfileRequest() }, out _)!;
        Decide(H264Mkv() with { VideoCodec = null }, mseOnly).UnplayableReason.Should().Be(UnplayableReasons.NoVideo, "a device that direct-plays nothing gets nothing from it");
        Decide(H264Mkv(), mseOnly, caps: noEncoder with { H264Encoder = null }).Method.Should().Be(PlaybackMethod.DirectStream, "a copy needs no encoder");
    }

    [Fact]
    public void The_encoder_is_videotoolbox_only_on_macos_else_libx264()
    {
        var both = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libx264", "h264_videotoolbox", "h264_nvenc" };
        PlaybackCapabilityProbe.ChooseEncoder(both, macOs: true).Should().Be("h264_videotoolbox");
        PlaybackCapabilityProbe.ChooseEncoder(both, macOs: false).Should().Be("libx264", "NVENC/QSV/VAAPI are not validated for playback");
        PlaybackCapabilityProbe.ChooseEncoder(new HashSet<string> { "h264_nvenc" }, macOs: false).Should().BeNull();
    }

    /******************************************************************
     *  Device profile validation
     ******************************************************************/

    [Fact]
    public void The_profile_is_normalized_and_bounded()
    {
        var profile = DeviceProfile.Normalize(ElectronRequest() with { Hdr = ["HDR10", " hlg "] }, out var errors)!;
        errors.Should().BeEmpty();
        profile.Hdr.Should().BeEquivalentTo(["hdr10", "hlg"]);
        profile.MseVideoCodecs["h264"].MaxLevel.Should().Be(52);
        profile.MseVideoCodecs["hevc"].MaxBitDepth.Should().Be(10);
        profile.AudioTrackSwitching.Should().BeTrue();

        var defaults = DeviceProfile.Normalize(new DeviceProfileRequest(), out errors)!;
        errors.Should().BeEmpty();
        (defaults.MaxWidth, defaults.MaxHeight, defaults.MaxAudioChannels, defaults.AudioTrackSwitching).Should().Be((1920, 1080, 2, false));
        defaults.DirectPlayContainers.Should().BeEmpty();
    }

    [Fact]
    public void A_malformed_profile_names_every_offending_member()
    {
        DeviceProfile.Normalize(null, out var errors).Should().BeNull();
        errors.Should().ContainSingle().Which.Should().Contain("profile is required");

        var bad = new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = Enumerable.Range(0, 17).Select(i => "c" + i).ToList(), AudioCodecs = ["aac;rm -rf"] },
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 500 }, new() { Codec = "hevc", MaxBitDepth = 4 }] },
            MaxWidth = 0, MaxHeight = 100_000, MaxAudioChannels = 64,
        };
        DeviceProfile.Normalize(bad, out errors).Should().BeNull();
        errors.Should().HaveCount(7);
        string.Join(' ', errors).Should().Contain("profile.directPlay.containers").And.Contain("profile.directPlay.audioCodecs")
              .And.Contain("maxLevel").And.Contain("maxBitDepth").And.Contain("profile.maxWidth").And.Contain("profile.maxHeight").And.Contain("profile.maxAudioChannels");
    }

    [Fact]
    public void Aac_is_copied_unless_its_file_starts_too_late_or_is_a_ts_recording()
    {
        // A lead hls.js would not jump after a seek back into it (> 1.5 s) gets AAC encoded and padded
        // from t = 0; MPEG-TS audio is encoded so its gaps are padded; a late TS clock is an origin, no lead.
        AudioModes(H264Mkv()).Should().Equal(AudioRenditionMode.Copy, AudioRenditionMode.Aac);
        AudioModes(H264Mkv() with { StartTimeSeconds = 1.4 }).Should().Equal(AudioRenditionMode.Copy, AudioRenditionMode.Aac);
        AudioModes(H264Mkv() with { StartTimeSeconds = 2.5 }).Should().Equal(AudioRenditionMode.Aac, AudioRenditionMode.Aac);
        AudioModes(H264Mkv() with { Container = "mpegts", StartTimeSeconds = 1.4 }).Should().Equal(AudioRenditionMode.Aac, AudioRenditionMode.Aac);
        // An origin makes the lead of a file starting 10 minutes in tiny.
        AudioModes(H264Mkv() with { StartTimeSeconds = 600 }).Should().Equal(AudioRenditionMode.Copy, AudioRenditionMode.Aac);

        IReadOnlyList<AudioRenditionMode> AudioModes(PlaybackSource source)
            => Decide(source, DeviceProfile.Normalize(ElectronRequest() with { DirectPlay = new DirectPlayProfileRequest() }, out _)!).Audio.Select(a => a.Spec.Mode).ToList();
    }

    [Fact]
    public void Transcoded_audio_from_the_start_pads_only_a_lead_hls_js_would_not_jump()
    {
        var shortLead = SegmentPlanner.Plan(Index([1.4, 6.4, 11.4]), 15, SegmentPlanMode.Copy);
        var longLead  = SegmentPlanner.Plan(Index([2.5, 7.5, 12.5]), 15, SegmentPlanMode.Copy);
        FfmpegPlaybackArgs.FirstAudioFrom(shortLead).Should().Be(1.4, "a 1.4 s lead stays a hole hls.js jumps, like Direct Play");
        FfmpegPlaybackArgs.FirstAudioFrom(longLead).Should().Be(0, "a 2.5 s lead is padded: hls.js jumps no start gap over 2 s");

        static KeyframeIndex Index(double[] keyframes) => new() { FileId = 1, Size = 1, Mtime = 1, Source = KeyframeIndexSource.PacketScan, Keyframes = keyframes };
    }

    /******************************************************************
     *  A timeline far past the keyframe index
     ******************************************************************/

    [Fact]
    public void A_timeline_an_hour_past_its_keyframe_index_ends_where_the_index_does()
    {
        var index = new KeyframeIndex { FileId = 1, Size = 1, Mtime = 1, Keyframes = [0, 2, 4.5, 6.5, 28] };
        var bogus = new PlaybackSource { FileId = 1, Container = "matroska", DurationSeconds = 36_000, Bitrate = 6_000 };
        var clamped = bogus.ClampedTo(index);
        clamped.TimelineEnd.Should().Be(49.5, "the last keyframe plus the longest spacing seen (21.5 s)");
        clamped.Bitrate.Should().Be((long)Math.Ceiling(6_000 * 36_000 / 49.5));

        // A late-starting MP4: its end runs from its start time.
        var late = new PlaybackSource { FileId = 1, Container = "mp4", StartTimeSeconds = 600, DurationSeconds = 50_000 };
        late.ClampedTo(index with { Keyframes = [600, 602, 604] }).TimelineEnd.Should().Be(606);

        // Merely long (credits in one long GOP), a sane file, or no index: unchanged.
        var credits = new PlaybackSource { FileId = 1, Container = "matroska", DurationSeconds = 28 + 3000 };
        credits.ClampedTo(index).Should().BeSameAs(credits);
        var sane = new PlaybackSource { FileId = 1, Container = "matroska", DurationSeconds = 30 };
        sane.ClampedTo(index).Should().BeSameAs(sane);
        bogus.ClampedTo(null).Should().BeSameAs(bogus);

        // One keyframe gives no spacing: a real hour-long film with a single keyframe is never cut (assuming a 10 s last GOP would play
        // 3700 s of film as 10 s). An unchecked duration is the planner's bound.
        var single = new PlaybackSource { FileId = 1, Container = "matroska", DurationSeconds = 3700, Bitrate = 6_000 };
        single.ClampedTo(index with { Keyframes = [0] }).Should().BeSameAs(single);
        bogus.ClampedTo(index with { Keyframes = [0] }).Should().BeSameAs(bogus);
    }

    [Theory]
    [InlineData(CopyRefusal.IndexPending, null, "the keyframe index is not ready yet")]
    [InlineData(CopyRefusal.IndexUnreadable, null, "the file's keyframes could not be read to its end")]
    [InlineData(CopyRefusal.KeyframesTooFarApart, 30.03, "keyframes are up to 30 s apart")]
    [InlineData(CopyRefusal.EndsFarPastLastKeyframe, 27.0, "the file runs 27 s past its last keyframe")]
    [InlineData(CopyRefusal.SegmentTooLarge, 209715200.0, "keyframes are up to 200 MB apart")]
    public void Each_copy_refusal_has_its_own_transcode_reason(CopyRefusal refusal, double? amount, string reason)
    {
        var source = new PlaybackSource
        {
            FileId = 1, Container = "matroska", DurationSeconds = 60, Bitrate = 4_000_000, VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40,
            Width = 1920, Height = 1080, BitDepth = 8, PixelFormat = "yuv420p", FrameRate = 24,
            Audio = [new Snacks.MediaServer.Library.Probing.StoredAudioStream { Index = 1, Codec = "ac3", Channels = 6, Default = true }],
        };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
        }, out _)!;
        var options = new PlaybackOptions { CopyRefusal = refusal, CopyRefusalAmount = amount };
        options.AllowCopy.Should().BeFalse();
        var decision = PlaybackDecider.Decide(source, profile, options, new PlaybackCapabilities { H264Encoder = "libx264" });
        decision.Method.Should().Be(PlaybackMethod.Transcode);
        decision.Reason.Should().Be(reason);
        new PlaybackOptions().AllowCopy.Should().BeTrue("no refusal: the copy is allowed");
    }

    // Every Direct Stream decision measures the copy, not the file: the cap, the Original's bitrate and the rungs' bound are
    // judged against the copied video's measured rate (the container rate counts every audio track).
    [Fact]
    public void A_cap_is_compared_with_what_the_copy_sends_and_the_original_reports_the_copys_rate()
    {
        // "Mike Multi Audio": 1080p H.264 at 5.15 Mb/s (+ framing) in a 12.7 Mb/s Matroska file; its AC-3 track plays as a 160 kb/s AAC rendition.
        var source = DeciderTestSupport.H264(1920, 1080, 12_675_762);
        var measured = new CopyPeakBound(5_550_000, 2.0, 5_150_000);

        // Before the copy is measured the file's rate stands in (an upper bound): refused by the cap, with the cap as the reason.
        var unmeasured = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 8_000_000 });
        unmeasured.Method.Should().Be(PlaybackMethod.Transcode);
        unmeasured.Reason.Should().Be(PlaybackDecider.CappedReason);

        // Measured: 5.15 + 0.16 Mb/s fits under 8 Mb/s — the copy plays, and its rungs stay under the cap too.
        var copied = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 8_000_000, CopyPeak = measured });
        copied.Method.Should().Be(PlaybackMethod.DirectStream, "the copy sends 5.31 Mb/s, not the file's 12.7");
        copied.Variants[0].IsOriginal.Should().BeTrue();
        copied.Variants[0].Bitrate.Should().Be(measured.AverageBitsPerSecond, "variants[].bitrate of the Original is the copied video's average");
        copied.Rungs.Should().OnlyContain(r => r.Bitrate + 160_000 <= 8_000_000);

        // A cap below the copy's own rate still transcodes, and Direct Stream without a cap reports the copy's rate as well.
        DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_000_000, CopyPeak = measured }).Method.Should().Be(PlaybackMethod.Transcode);
        // The selected audio rendition counts — a cap the copied video alone fits (5.15 ≤ 5.2 Mb/s) but video and audio together do
        // not (5.15 + 0.16 = 5.31 Mb/s) is refused, with the cap as the reason; just above the sum the copy plays, and its rungs stay
        // under that cap.
        var between = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_200_000, CopyPeak = measured });
        between.Method.Should().Be(PlaybackMethod.Transcode, "the copy sends its video and the selected 160 kb/s audio rendition: 5.31 Mb/s > 5.2");
        between.Reason.Should().Be(PlaybackDecider.CappedReason);
        var above = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_400_000, CopyPeak = measured });
        above.Method.Should().Be(PlaybackMethod.DirectStream, "5.31 Mb/s fits under 5.4");
        above.Rungs.Should().OnlyContain(r => r.Bitrate + 160_000 <= 5_400_000);
        DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { CopyPeak = measured }).Variants[0].Bitrate.Should().Be(5_150_000);
        DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions()).Variants[0].Bitrate.Should().Be(12_675_762, "unmeasured: the file's rate");
    }

    [Fact]
    public void A_copys_bitrate_cap_counts_the_audio_rendition_the_viewer_selected()
    {
        // The same 5.15 Mb/s copy with an AC-3 stereo track (default: a 160 kb/s AAC encode) and a 448 kb/s AAC-LC 5.1 track (copied
        // as is). Under a 5.4 Mb/s cap the default track's copy fits (5.31 Mb/s); selecting the AAC track sends 5.60 Mb/s, which
        // does not.
        var source = DeciderTestSupport.H264(1920, 1080, 12_675_762) with
        {
            Audio = [new StoredAudioStream { Index = 1, Codec = "ac3", Channels = 2, Default = true },
                     new StoredAudioStream { Index = 2, Codec = "aac", Profile = "LC", Channels = 6, Bitrate = 448_000 }],
        };
        var measured = new CopyPeakBound(5_550_000, 2.0, 5_150_000);
        DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_400_000, CopyPeak = measured }).Method.Should().Be(PlaybackMethod.DirectStream);
        var selected = DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_400_000, CopyPeak = measured, AudioStreamIndex = 2 });
        selected.Method.Should().Be(PlaybackMethod.Transcode, "5.15 + 0.448 Mb/s is above the 5.4 Mb/s cap");
        selected.Reason.Should().Be(PlaybackDecider.CappedReason);
        DeciderTestSupport.DecideCopyRate(source, new PlaybackOptions { MaxBitrate = 5_650_000, CopyPeak = measured, AudioStreamIndex = 2 }).Method.Should().Be(PlaybackMethod.DirectStream);
    }

    [Fact]
    public void A_bitrate_cap_judges_direct_play_by_the_whole_files_rate_and_falls_back_to_a_copy_that_fits()
    {
        // An MP4 the client direct-plays (H.264 + AAC) at 12 Mb/s with a 4 Mb/s video: a 10 Mb/s cap refuses the file, not the copy.
        var source = DeciderTestSupport.H264(1920, 1080, 12_000_000) with
        {
            Container = "mp4", Audio = [new StoredAudioStream { Index = 1, Codec = "aac", Profile = "LC", Channels = 2, Default = true, Bitrate = 128_000 }],
        };
        var profile = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            DirectPlay = new DirectPlayProfileRequest { Containers = ["mp4"], VideoCodecs = ["h264"], AudioCodecs = ["aac"] },
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }], AudioCodecs = ["aac"] },
            Hdr = [], MaxWidth = 3840, MaxHeight = 2160, MaxAudioChannels = 2, AudioTrackSwitching = true,
        }, out _)!;
        var measured = new CopyPeakBound(4_400_000, 2.0, 4_000_000);
        PlaybackDecider.Decide(source, profile, new PlaybackOptions { MaxBitrate = 20_000_000 }, DeciderTestSupport.MacHevc).Method.Should().Be(PlaybackMethod.DirectPlay);
        var capped = PlaybackDecider.Decide(source, profile, new PlaybackOptions { MaxBitrate = 10_000_000, CopyPeak = measured }, DeciderTestSupport.MacHevc);
        capped.Method.Should().Be(PlaybackMethod.DirectStream, "the copy (4.13 Mb/s) fits where the whole file (12 Mb/s) does not");
        capped.Reason.Should().Be(PlaybackDecider.CappedReason, "why it is not direct-played");
    }

    /******************************************************************
     *  Decisions (no ffmpeg)
     ******************************************************************/

    [Fact]
    public void Dolby_vision_outside_profiles_5_7_8_is_decided_from_its_base_layer_compatibility()
    {
        // Profile 9 (H.264 base) never gets the dovi_rpu bitstream filter, which takes HEVC and AV1 only (its copy would never
        // produce); profile 10.0 (AV1 IPTPQc2, no compatible base) does not count as SDR.
        var sdrDevice = DeviceProfile.Normalize(new DeviceProfileRequest
        {
            Mse = new MseProfileRequest { VideoCodecs = [new() { Codec = "h264", MaxLevel = 52 }, new() { Codec = "hevc", MaxBitDepth = 10 }], AudioCodecs = ["aac"] },
            MaxWidth = 3840, MaxHeight = 2160,
        }, out _)!;
        var caps = new PlaybackCapabilities { H264Encoder = PlaybackEncoders.Libx264, ZscaleToneMap = true, Overlay = true };
        var p9 = new PlaybackSource
        {
            Container = "matroska", VideoCodec = "h264", VideoProfile = "High", VideoLevel = 40, Width = 1920, Height = 1080, BitDepth = 8, PixelFormat = "yuv420p",
            ColorTransfer = "bt709", Hdr = HdrFormat.DolbyVision, DolbyVisionProfile = 9, DolbyVisionCompatibility = 2, DurationSeconds = 60, Bitrate = 6_000_000,
        };
        var decision = PlaybackDecider.Decide(p9, sdrDevice, new PlaybackOptions(), caps);
        decision.Method.Should().Be(PlaybackMethod.DirectStream);
        decision.VideoCopy!.StripDolbyVisionRpu.Should().BeFalse("dovi_rpu takes HEVC and AV1 only");
        var hevc = p9 with { VideoCodec = "hevc", VideoProfile = "Main 10", BitDepth = 10, PixelFormat = "yuv420p10le", DolbyVisionProfile = 8, DolbyVisionCompatibility = 1, ColorTransfer = "smpte2084" };
        PlaybackDecider.RangeOf(hevc).Should().Be(VideoRange.Pq);
        var p10 = p9 with { VideoCodec = "av1", VideoProfile = null, BitDepth = 10, PixelFormat = "yuv420p10le", ColorTransfer = null, DolbyVisionProfile = 10, DolbyVisionCompatibility = 0 };
        PlaybackDecider.HasNoCompatibleBaseLayer(p10).Should().BeTrue();
        PlaybackDecider.Decide(p10, sdrDevice, new PlaybackOptions(), caps).UnplayableReason.Should().Be(UnplayableReasons.DolbyVisionProfile5, "IPT samples need the Dolby-Vision-aware mapper");
        PlaybackDecider.RangeOf(p10 with { DolbyVisionCompatibility = 1 }).Should().Be(VideoRange.Pq, "10.1: HDR10 base");
        PlaybackDecider.RangeOf(p10 with { DolbyVisionCompatibility = 4 }).Should().Be(VideoRange.Hlg, "10.4: HLG base");
        PlaybackDecider.RangeOf(p10 with { DolbyVisionCompatibility = 2 }).Should().Be(VideoRange.Sdr, "10.2: SDR base");
        PlaybackDecider.HasNoCompatibleBaseLayer(p10 with { DolbyVisionCompatibility = 1 }).Should().BeFalse();
        ProbeFactsMapper.DolbyVisionCompatibilityOf(new Snacks.Models.Stream
        {
            SideDataList = [new Snacks.Models.StreamSideData { SideDataType = ProbeFactsMapper.DolbyVisionSideDataType, DvProfile = 10, DvBlSignalCompatibilityId = 0 }],
        }).Should().Be(0);
        ProbeFactsMapper.DolbyVisionCompatibilityOf(new Snacks.Models.Stream()).Should().BeNull();
    }

    [Fact]
    public void Sdr_bt2020_sources_keep_their_tags_and_rendition_keys_name_the_build_and_encoder_options()
    {
        // An SDR source with BT.2020 primaries and matrix keeps its tags — never BT.709 over BT.2020 samples.
        var uhdSdr = new PlaybackSource { Width = 3840, Height = 2160, ColorPrimaries = "bt2020", ColorSpace = "bt2020nc", ColorTransfer = "bt709" };
        TranscodeRungPlanner.SdrTags(uhdSdr).Should().Be(("bt2020", "bt709", "bt2020nc"));
        TranscodeRungPlanner.SdrTags(uhdSdr with { ColorTransfer = "bt2020-10" }).Should().Be(("bt2020", "bt2020-10", "bt2020nc"));
        TranscodeRungPlanner.SdrTags(uhdSdr with { ColorPrimaries = "unknown" }).Should().Be(("bt709", "bt709", "bt709"));

        // Two builds printing the same -version line, or two option sets of one encoder, never share a key.
        var env = new PlaybackEnvironment(new PlaybackCapabilities(), "ffmpeg version 8.1.3", new HashSet<string>(), "aaaaaaaaaaaaaaaa");
        env.RenditionSignature.Should().Be("ffmpeg version 8.1.3|build=aaaaaaaaaaaaaaaa");
        (env with { BuildHash = "bbbbbbbbbbbbbbbb" }).RenditionSignature.Should().NotBe(env.RenditionSignature);
        var rung = new VideoTranscodeSpec { Encoder = PlaybackEncoders.Libx264, Width = 640, Height = 360, Bitrate = 1_000_000, Level = "3.0" };
        var plan = SegmentPlanner.Plan(null, 60, SegmentPlanMode.Fixed, 24, 0);
        var source = new SourceVersion(1, 2, 3);
        RenditionKeys.Video(source, plan, rung, env.RenditionSignature).Should().NotBe(RenditionKeys.Video(source, plan, rung, "ffmpeg version 8.1.3"));
        RenditionKeys.Video(source, plan, rung, "x").Should().NotBe(RenditionKeys.Video(source, plan, rung with { Encoder = PlaybackEncoders.VideoToolboxH264 }, "x"));
    }
}
