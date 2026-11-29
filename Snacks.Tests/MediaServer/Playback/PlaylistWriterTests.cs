using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Snacks.MediaServer.Playback.Planning;
using Snacks.MediaServer.Playback.Playlists;
using Xunit;

namespace Snacks.Tests.MediaServer.Playback;

/// <summary>
///     Golden tests of the synthetic VOD playlists: exact text, relative URIs that the
///     SnacksPlayer shell's route allow-list accepts, invariant formatting under any culture.
/// </summary>
public sealed class PlaylistWriterTests
{
    private static SegmentPlan Plan() => new()
    {
        Mode       = SegmentPlanMode.Copy,
        Duration   = 20.62,
        Boundaries = [0, 5.109, 12.617, 16.0],
        KeyframeAt = [0.021, 5.109, 12.617, 16.0],
        ChunkStart = [true, true, true, true],
        CopyIndex  = [0, 1, 2, 3],
    };

    [Fact]
    public void The_media_playlist_lists_every_segment_with_one_map()
    {
        PlaylistWriter.Media(Plan()).Should().Be(
            """
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-TARGETDURATION:8
            #EXT-X-MEDIA-SEQUENCE:0
            #EXT-X-PLAYLIST-TYPE:VOD
            #EXT-X-INDEPENDENT-SEGMENTS
            #EXT-X-MAP:URI="init.mp4"
            #EXTINF:5.109000,
            0.m4s
            #EXTINF:7.508000,
            1.m4s
            #EXTINF:3.383000,
            2.m4s
            #EXTINF:4.620000,
            3.m4s
            #EXT-X-ENDLIST

            """.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Per_segment_init_maps_precede_every_segment()
    {
        var text = PlaylistWriter.Media(Plan(), perSegmentInit: true);
        text.Should().NotContain("URI=\"init.mp4\"");
        Regex.Matches(text, "#EXT-X-MAP:URI=\"init/(\\d+)\\.mp4\"\n#EXTINF:[0-9.]+,\n\\1\\.m4s").Count.Should().Be(4);
    }

    [Fact]
    public void The_master_playlist_carries_codecs_bandwidth_resolution_range_and_every_audio_track()
    {
        var variants = new[]
        {
            new MasterVariant("video/orig/AAAAAAAAAAAAAAAAAAAAAA/index.m3u8", "avc1.640028", 1920, 1080, 24000.0 / 1001, VideoRange.Sdr, 9_400_000, 5_100_000),
            new MasterVariant("video/720/BBBBBBBBBBBBBBBBBBBBBB/index.m3u8", "avc1.64001F", 1280, 720, 24000.0 / 1001, VideoRange.Sdr, 3_960_000, 3_600_000),
        };
        var audio = new[]
        {
            new MasterAudio("audio/1/CCCCCCCCCCCCCCCCCCCCCC/index.m3u8", "English Stereo", "eng", 2, true, "mp4a.40.2", 160_000),
            new MasterAudio("audio/2/DDDDDDDDDDDDDDDDDDDDDD/index.m3u8", "Spanish \"5.1\"\n", "spa", 2, false, "mp4a.40.2", 160_000),
            new MasterAudio("audio/3/EEEEEEEEEEEEEEEEEEEEEE/index.m3u8", "English Stereo", null, 6, false, "mp4a.40.2", 384_000),
        };
        PlaylistWriter.Master(variants, audio).Should().Be(
            """
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-INDEPENDENT-SEGMENTS
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English Stereo",LANGUAGE="eng",DEFAULT=YES,AUTOSELECT=YES,CHANNELS="2",URI="audio/1/CCCCCCCCCCCCCCCCCCCCCC/index.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Spanish '5.1'",LANGUAGE="spa",DEFAULT=NO,AUTOSELECT=YES,CHANNELS="2",URI="audio/2/DDDDDDDDDDDDDDDDDDDDDD/index.m3u8"
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English Stereo (2)",DEFAULT=NO,AUTOSELECT=YES,CHANNELS="6",URI="audio/3/EEEEEEEEEEEEEEEEEEEEEE/index.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=9784000,AVERAGE-BANDWIDTH=5484000,CODECS="avc1.640028,mp4a.40.2",RESOLUTION=1920x1080,FRAME-RATE=23.976,VIDEO-RANGE=SDR,AUDIO="aud"
            video/orig/AAAAAAAAAAAAAAAAAAAAAA/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=4344000,AVERAGE-BANDWIDTH=3984000,CODECS="avc1.64001F,mp4a.40.2",RESOLUTION=1280x720,FRAME-RATE=23.976,VIDEO-RANGE=SDR,AUDIO="aud"
            video/720/BBBBBBBBBBBBBBBBBBBBBB/index.m3u8

            """.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Hdr_variants_declare_their_range_and_a_master_without_audio_has_no_group()
    {
        var text = PlaylistWriter.Master([new MasterVariant("video/orig/X/index.m3u8", "hvc1.2.4.L150.90", 3840, 2160, 24, VideoRange.Pq, 30_000_000, 20_000_000)], []);
        text.Should().Contain("CODECS=\"hvc1.2.4.L150.90\",RESOLUTION=3840x2160,FRAME-RATE=24.000,VIDEO-RANGE=PQ\n").And.NotContain("AUDIO=").And.NotContain("EXT-X-MEDIA");
        PlaylistWriter.Master([new MasterVariant("v/index.m3u8", "hvc1.2.4.L150.90", 3840, 2160, 50, VideoRange.Hlg, 1, 1)], []).Should().Contain("VIDEO-RANGE=HLG");
    }

    [Fact]
    public void Numbers_are_formatted_invariantly_under_any_culture()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            PlaylistWriter.Media(Plan()).Should().Contain("#EXTINF:5.109000,").And.NotContain("5,109");
            PlaylistWriter.Master([new MasterVariant("v.m3u8", "avc1.640028", 1920, 1080, 23.976, VideoRange.Sdr, 1, 1)], []).Should().Contain("FRAME-RATE=23.976");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    [Fact]
    public void Every_uri_matches_the_shell_route_grammar()
    {
        // SnacksPlayer electron/routes.cjs: RELATIVE_URI, then video/{token}/{token}/index.m3u8|init.mp4|{n}.m4s and audio/{index}/{token}/….
        var relative = new Regex("^[A-Za-z0-9_][A-Za-z0-9_./-]{0,255}$");
        var media = PlaylistWriter.Media(Plan()).Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#'));
        media.Should().OnlyContain(l => relative.IsMatch(l) && Regex.IsMatch(l, "^[0-9]{1,9}\\.m4s$"));
        var hash = SegmentPlanner.Plan(null, 30, SegmentPlanMode.Copy).Hash;
        var master = PlaylistWriter.Master(
            [new MasterVariant($"video/orig/{hash}/index.m3u8", "avc1.640028", 1920, 1080, 24, VideoRange.Sdr, 1, 1)],
            [new MasterAudio($"audio/1/{hash}/index.m3u8", "English", "eng", 2, true, "mp4a.40.2", 1)]);
        var uris = Regex.Matches(master, "URI=\"([^\"]+)\"").Select(m => m.Groups[1].Value)
                        .Concat(master.Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#'))).ToList();
        uris.Should().HaveCount(2).And.OnlyContain(u => relative.IsMatch(u));
        uris.Should().Contain(u => Regex.IsMatch(u, "^video/[A-Za-z0-9_-]{1,128}/[A-Za-z0-9_-]{1,128}/index\\.m3u8$"));
        uris.Should().Contain(u => Regex.IsMatch(u, "^audio/[0-9]{1,4}/[A-Za-z0-9_-]{1,128}/index\\.m3u8$"));
    }

    [Fact]
    public void Names_and_languages_from_file_metadata_cannot_break_or_extend_the_master()
    {
        // A title with URI= or over 4096 characters would make the player's validator reject the master; a U+2028 would let
        // a title inject an #EXT-X-MEDIA tag for parsers that end lines there.
        PlaylistWriter.Name("Commentary URI=\"evil.m3u8\"").Should().Be("Commentary URI'evil.m3u8'");
        PlaylistWriter.Name("Director\u2028#EXT-X-MEDIA:TYPE=AUDIO,URI=\"x\"").Should().NotContain("\u2028").And.NotContain("=").And.NotContain("#");
        PlaylistWriter.Name(new string('a', 10_000)).Length.Should().Be(PlaylistWriter.MaxNameLength);
        PlaylistWriter.Name("English · 5.1").Should().Be("English · 5.1");
        PlaylistWriter.Name("Commentaire du réalisateur (VO)").Should().Be("Commentaire du réalisateur (VO)");
        PlaylistWriter.Name("a\u200Bb\tc").Should().Be("a b c", "format and control characters become spaces");
        PlaylistWriter.Language("spa").Should().Be("spa");
        PlaylistWriter.Language("pt-BR").Should().Be("pt-BR");
        PlaylistWriter.Language("en\",URI=\"x").Should().BeNull();
        PlaylistWriter.Language(new string('e', 50)).Should().BeNull();

        var master = PlaylistWriter.Master(
            [new MasterVariant("video/v/k/index.m3u8", "avc1.640028", 1920, 1080, 23.976, VideoRange.Sdr, 5_000_000, 4_000_000)],
            [new MasterAudio("audio/1/k/index.m3u8", "Track URI=\"evil\"\u2028more", "zz\"x", 2, true, "mp4a.40.2", 160_000)]);
        master.Should().NotContain("URI=\"evil").And.NotContain("\u2028").And.NotContain("LANGUAGE=");
        master.Split('\n').Count(l => l.StartsWith("#EXT-X-MEDIA", StringComparison.Ordinal)).Should().Be(1);
    }
}
