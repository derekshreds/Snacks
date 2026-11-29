using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Probing;
using Snacks.MediaServer.Playback.Decisions;
using Snacks.MediaServer.Playback.Ffmpeg;
using Snacks.MediaServer.Playback.Fmp4;
using Snacks.MediaServer.Playback.Keyframes;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Snacks.MediaServer.Playback.Subtitles;
using Snacks.MediaServer.Playback.Timeline;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary> Pure mapping of ffprobe output to <c>LibraryFile</c> facts, fingerprints and the version order. </summary>
public sealed class ProbeMappingTests
{
    private static ProbeResult Parse(string json) => JsonConvert.DeserializeObject<ProbeResult>(json)!;

    private const string Hdr10Mkv = """
    {
      "streams": [
        { "index": 0, "codec_name": "hevc", "codec_type": "video", "profile": "Main 10", "level": 153, "width": 3840, "height": 1600,
          "sample_aspect_ratio": "1:1", "pix_fmt": "yuv420p10le", "avg_frame_rate": "24000/1001", "r_frame_rate": "24000/1001",
          "color_primaries": "bt2020", "color_transfer": "smpte2084", "color_space": "bt2020nc", "disposition": { "default": 1 } },
        { "index": 1, "codec_name": "eac3", "codec_type": "audio", "profile": "Dolby Digital Plus + Dolby Atmos", "channels": 6,
          "channel_layout": "5.1(side)", "bit_rate": "768000", "tags": { "language": "eng", "title": "English Atmos" }, "disposition": { "default": 1 } },
        { "index": 2, "codec_name": "aac", "codec_type": "audio", "channels": 2, "tags": { "language": "fre" } },
        { "index": 3, "codec_name": "subrip", "codec_type": "subtitle", "tags": { "language": "eng", "title": "English SDH" },
          "disposition": { "hearing_impaired": 1 } },
        { "index": 4, "codec_name": "hdmv_pgs_subtitle", "codec_type": "subtitle", "tags": { "language": "eng" }, "disposition": { "forced": 1 } },
        { "index": 5, "codec_name": "mjpeg", "codec_type": "video", "width": 600, "height": 900, "disposition": { "attached_pic": 1 } }
      ],
      "format": { "format_name": "matroska,webm", "duration": "7212.345000", "bit_rate": "18600000", "start_time": "0.007000" },
      "chapters": [
        { "id": 1, "start_time": "0.000000", "end_time": "95.500000", "tags": { "title": "Intro" } },
        { "id": 2, "start_time": "95.500000", "end_time": "7000.000000", "tags": { "title": "Main" } }
      ]
    }
    """;

    [Fact]
    public void An_hdr10_matroska_probe_maps_every_fact()
    {
        var facts = ProbeFactsMapper.Map(Parse(Hdr10Mkv), "/m/Film (2020).mkv", LibraryFileKind.Video)!;

        facts.Container.Should().Be("matroska");
        facts.DurationSeconds.Should().Be(7212.345);
        facts.Bitrate.Should().Be(18_600_000);
        facts.StartTimeSeconds.Should().Be(0.007);
        (facts.VideoCodec, facts.VideoProfile, facts.VideoLevel, facts.Width, facts.Height).Should().Be(("hevc", "Main 10", 153, 3840, 1600));
        (facts.SarNum, facts.SarDen, facts.BitDepth, facts.PixelFormat, facts.FrameRate).Should().Be((1, 1, 10, "yuv420p10le", 23.976));
        (facts.ColorPrimaries, facts.ColorTransfer, facts.ColorSpace).Should().Be(("bt2020", "smpte2084", "bt2020nc"));
        facts.HdrFormat.Should().Be(HdrFormat.Hdr10);
        facts.DolbyVisionProfile.Should().BeNull();
        facts.AudioStreams.Should().HaveCount(2);
        facts.AudioStreams[0].Should().BeEquivalentTo(new StoredAudioStream
        {
            Index = 1, Codec = "eac3", Profile = "Dolby Digital Plus + Dolby Atmos", Channels = 6, Layout = "5.1(side)",
            Language = "eng", Title = "English Atmos", Default = true, Bitrate = 768000,
        });
        facts.EmbeddedSubtitles.Select(s => (s.Id, s.Codec, s.HearingImpaired, s.Forced, s.ImageBased))
             .Should().Equal(("e3", "subrip", true, false, false), ("e4", "hdmv_pgs_subtitle", false, true, true));
        facts.Chapters.Should().Equal(new StoredChapter(0, 95.5, "Intro"), new StoredChapter(95.5, 7000, "Main"));
        facts.MusicTags.Should().BeNull();
    }

    [Theory]
    [InlineData("DOVI configuration record", 8, 1, "smpte2084", HdrFormat.DolbyVision, 8)]
    [InlineData("DOVI configuration record", 5, 0, null, HdrFormat.DolbyVision, 5)]
    [InlineData(null, 0, 0, "arib-std-b67", HdrFormat.Hlg, null)]
    [InlineData(null, 0, 0, "bt709", HdrFormat.None, null)]
    public void Hdr_formats_come_from_side_data_and_transfer(string? sideData, int profile, int compat, string? transfer, HdrFormat expected, int? expectedProfile)
    {
        var video = new Snacks.Models.Stream
        {
            CodecType = "video", CodecName = "hevc", ColorTransfer = transfer,
            SideDataList = sideData == null ? null : [new StreamSideData { SideDataType = sideData, DvProfile = profile, DvBlSignalCompatibilityId = compat }],
        };
        ProbeFactsMapper.DetectHdr(video).Should().Be((expected, expectedProfile));
    }

    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "/a/x.mp4", "mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "/a/x.m4v", "mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "/a/x.m4a", "m4a")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "/a/x.mov", "mov")]
    [InlineData("matroska,webm", "/a/x.webm", "webm")]
    [InlineData("matroska,webm", "/a/x.mkv", "matroska")]
    [InlineData("flac", "/a/x.flac", "flac")]
    [InlineData("mpegts", "/a/x.ts", "mpegts")]
    public void Container_names_are_refined_by_extension(string formatName, string path, string expected)
        => ProbeFactsMapper.ContainerName(formatName, path).Should().Be(expected);

    [Fact]
    public void Unusable_probes_map_to_null_so_previous_facts_are_kept()
    {
        ProbeFactsMapper.Map(new ProbeResult(), "/a/x.mkv", LibraryFileKind.Video).Should().BeNull("an empty result is a failed probe");
        var audioOnly = Parse("""{ "streams": [ { "index": 0, "codec_type": "audio", "codec_name": "flac", "channels": 2 } ], "format": { "format_name": "flac" } }""");
        ProbeFactsMapper.Map(audioOnly, "/a/x.mkv", LibraryFileKind.Video).Should().BeNull("a video file needs a real video stream");
        var coverOnly = Parse("""{ "streams": [ { "index": 0, "codec_type": "video", "codec_name": "mjpeg", "disposition": { "attached_pic": 1 } } ], "format": {} }""");
        ProbeFactsMapper.Map(coverOnly, "/a/x.mkv", LibraryFileKind.Video).Should().BeNull();
    }

    [Fact]
    public void Audio_files_carry_music_tags()
    {
        var probe = Parse("""
        { "streams": [ { "index": 0, "codec_type": "audio", "codec_name": "flac", "channels": 2 } ],
          "format": { "format_name": "flac", "duration": "201.5", "tags": { "title": "Song", "artist": "Band", "album": "Record", "track": "3/10" } } }
        """);
        var facts = ProbeFactsMapper.Map(probe, "/m/03 - Song.flac", LibraryFileKind.Audio)!;
        facts.MusicTags!.Title.Should().Be("Song");
        facts.MusicTags.Track.Should().Be(3);
        facts.HasVideo.Should().BeFalse();
        var file = new LibraryFile { Kind = LibraryFileKind.Audio };
        facts.ApplyTo(file);
        StoredJson.DeserializeTags(file.MusicTagsJson)!.Album.Should().Be("Record");
        file.VideoCodec.Should().BeNull();
    }

    [Fact]
    public void Embedded_and_sidecar_subtitles_are_replaced_independently()
    {
        var sidecar = Snacks.MediaServer.Library.Classification.SidecarSubtitles.FindFor("Film.mkv", ["Film.mkv", "Film.de.srt"]);
        var json = SubtitleStreams.WithSidecars(null, sidecar);
        json = SubtitleStreams.WithEmbedded(json, [new StoredSubtitleStream { Id = "e2", Source = "embedded", Codec = "ass" }]);
        StoredJson.DeserializeList<StoredSubtitleStream>(json).Select(s => s.Source).Should().Equal("embedded", "sidecar");
        json = SubtitleStreams.WithSidecars(json, []);
        StoredJson.DeserializeList<StoredSubtitleStream>(json).Should().ContainSingle(s => s.Id == "e2");
        SubtitleStreams.Signature([]).Should().Be(0);
        SubtitleStreams.Signature(sidecar).Should().NotBe(0);
    }

    [Fact]
    public void The_fingerprint_hashes_size_head_and_tail_only()
    {
        var a = new byte[300_000];
        new Random(1).NextBytes(a);
        var b = (byte[])a.Clone();
        b[150_000] ^= 0xFF;                                   // middle edit: invisible by design
        var c = (byte[])a.Clone();
        c[^10] ^= 0xFF;                                       // tail edit
        var d = a[..299_999];                                 // size change

        long Print(byte[] bytes) => FileFingerprint.Compute(new MemoryStream(bytes));
        Print(a).Should().Be(Print(b));
        Print(a).Should().NotBe(Print(c));
        Print(a).Should().NotBe(Print(d));
        Print([]).Should().Be(Print([]));
        Print([1, 2, 3]).Should().NotBe(Print([1, 2, 4]));
    }

    [Fact]
    public void The_default_version_is_best_by_resolution_then_hdr_then_bitrate_and_never_a_stacked_part_first()
    {
        var versions = new[]
        {
            new VersionFacts(1, 1920, 1080, HdrFormat.None, 20_000_000, false, true),
            new VersionFacts(2, 3840, 2160, HdrFormat.None, 15_000_000, false, true),
            new VersionFacts(3, 3840, 2160, HdrFormat.Hdr10, 10_000_000, false, true),
            new VersionFacts(4, 3840, 2160, HdrFormat.Hdr10, 12_000_000, false, false),   // best, but missing
            new VersionFacts(5, 7680, 4320, HdrFormat.DolbyVision, 90_000_000, true, true), // stacked part
        };
        VersionPreference.ChooseDefault(versions)!.FileId.Should().Be(3);
        versions.OrderBy(v => v, VersionPreference.BestFirst).Select(v => v.FileId).Should().Equal(4, 3, 2, 1, 5);
        VersionPreference.ChooseDefault(versions.Where(v => !v.IsAvailable)).Should().BeNull();
    }

    [Theory]
    [InlineData(3840, 2160, HdrFormat.DolbyVision, 8, CatalogBadges.FourK | CatalogBadges.DolbyVision | CatalogBadges.Surround71)]
    [InlineData(1280, 720, HdrFormat.None, 6, CatalogBadges.Hd | CatalogBadges.Surround51)]
    [InlineData(720, 480, HdrFormat.Hlg, 2, CatalogBadges.Sd | CatalogBadges.Hlg)]
    public void Badges_follow_resolution_hdr_and_channels(int width, int height, HdrFormat hdr, int channels, CatalogBadges expected)
    {
        var audio = StoredJson.SerializeList([new StoredAudioStream { Index = 1, Codec = "aac", Channels = channels, Default = true }]);
        VersionPreference.BadgesFor(width, height, hdr, audio).Should().Be(expected);
    }

    /******************************************************************
     *  Probe mapping: the duration comes from the video and audio streams
     ******************************************************************/

    /// <summary> ffprobe's answer for a 60 s MKV whose VobSub track's last event never ends. </summary>
    private const string OpenEndedVobSub = """
        {
          "streams": [
            { "index": 0, "codec_name": "h264", "codec_type": "video", "width": 1920, "height": 1080, "start_time": "0.000000",
              "disposition": { "default": 1, "attached_pic": 0 }, "tags": { "DURATION": "00:01:00.018000000" } },
            { "index": 1, "codec_name": "aac", "codec_type": "audio", "channels": 2, "start_time": "0.000000",
              "disposition": { "default": 1, "attached_pic": 0 }, "tags": { "language": "eng", "DURATION": "00:01:00.031000000" } },
            { "index": 2, "codec_name": "dvd_subtitle", "codec_type": "subtitle", "start_time": "0.000000",
              "disposition": { "default": 0, "attached_pic": 0 }, "tags": { "language": "eng", "DURATION": "1193:03:09.295000000" } }
          ],
          "format": { "format_name": "matroska,webm", "start_time": "0.000000", "duration": "4294989.295000", "size": "38123456", "bit_rate": "71" }
        }
        """;

    private static ProbedFacts Map(string json, string path = "/media/Title (2024)/Title (2024).mkv")
        => ProbeFactsMapper.Map(JsonConvert.DeserializeObject<ProbeResult>(json), path, LibraryFileKind.Video)!;

    [Fact]
    public void A_container_duration_a_subtitle_stretched_gives_way_to_the_video_and_audio_streams()
    {
        var facts = Map(OpenEndedVobSub);
        facts.DurationSeconds.Should().BeApproximately(60.031, 0.0005, "the audio track ends last; the subtitle track is ignored");
        facts.Bitrate.Should().Be((long)Math.Round(38123456 * 8 / 60.031), "the size over the streams' duration, not 71 b/s");

        // The same file with a sane Segment Duration keeps its container values exactly.
        var sane = Map(OpenEndedVobSub.Replace("\"4294989.295000\"", "\"60.031000\"").Replace("\"71\"", "\"5080627\""));
        (sane.DurationSeconds, sane.Bitrate).Should().Be((60.031, 5080627L));
        ProbeFactsMapper.TagSeconds("1193:03:09.295000000").Should().BeApproximately(4294989.295, 1e-6, "hours past 23 parse");
        ProbeFactsMapper.TagSeconds("01:60:00.0").Should().BeNull();
        ProbeFactsMapper.TagSeconds("N/A").Should().BeNull();
    }

    [Fact]
    public void Non_matroska_containers_measure_stream_ends_from_their_start_and_attached_pictures_and_text_tracks_never_count()
    {
        // MP4 starting 2.479 s in (late.mp4 of the bundled ffprobe): the format's end is the audio's — unchanged.
        const string late = """
            {
              "streams": [
                { "index": 0, "codec_type": "video", "codec_name": "h264", "width": 320, "height": 180, "start_time": "2.500000", "duration": "9.999000" },
                { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "start_time": "2.479000", "duration": "10.026167" }
              ],
              "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "start_time": "2.479000", "duration": "10.026167", "size": "948829", "bit_rate": "757082" }
            }
            """;
        var facts = Map(late, "/media/Late (2024)/Late (2024).mp4");
        (facts.DurationSeconds, facts.Bitrate).Should().Be((10.026167, 757082L));

        // A text track (and a cover) running 50 s past the picture: the duration is the video's and audio's, from the start time.
        const string texted = """
            {
              "streams": [
                { "index": 0, "codec_type": "video", "codec_name": "h264", "width": 320, "height": 180, "start_time": "0.000000", "duration": "30.000000" },
                { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "start_time": "0.000000", "duration": "30.010000" },
                { "index": 2, "codec_type": "subtitle", "codec_name": "mov_text", "start_time": "0.000000", "duration": "80.000000" },
                { "index": 3, "codec_type": "video", "codec_name": "mjpeg", "width": 600, "height": 600, "start_time": "0.000000", "duration": "80.000000",
                  "disposition": { "attached_pic": 1 } }
              ],
              "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "start_time": "0.000000", "duration": "80.000000", "size": "3000000", "bit_rate": "300000" }
            }
            """;
        var corrected = Map(texted, "/media/Texted (2024)/Texted (2024).mp4");
        corrected.DurationSeconds.Should().BeApproximately(30.01, 1e-9);
        corrected.Bitrate.Should().Be((long)Math.Round(3000000 * 8 / 30.01));

        // No stream end known: the container's duration stands (as before).
        Map(OpenEndedVobSub.Replace("\"DURATION\"", "\"X_DURATION\"")).DurationSeconds.Should().Be(4294989.295);
    }

    [Fact]
    public void The_display_rotation_is_read_from_ffprobe_but_never_written_into_the_transcoders_cluster_json()
    {
        // Transcoder safety: Snacks.Models.StreamSideData gained Rotation for the media server; the transcoder's cluster job
        // metadata (System.Text.Json, camelCase) must serialize exactly as before.
        var probe = Newtonsoft.Json.JsonConvert.DeserializeObject<Snacks.Models.ProbeResult>(
            "{\"streams\":[{\"codec_type\":\"video\",\"side_data_list\":[{\"side_data_type\":\"Display Matrix\",\"rotation\":-90}]}],\"format\":{}}")!;
        probe.Streams[0].SideDataList![0].Rotation.Should().Be(-90);
        var json = System.Text.Json.JsonSerializer.Serialize(probe.Streams[0].SideDataList![0], new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
        json.Should().NotContain("rotation", "the cluster wire format is unchanged");
    }
}
