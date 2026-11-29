using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Snacks.Tests.Fixtures;
using Snacks.Tests.Pipeline;
using Xunit;

namespace Snacks.Tests.Subtitles;

/// <summary>
///     Tests for <see cref="FfprobeService.MapSub"/> and <see cref="FfprobeService.SelectSidecarStreams"/>.
///     Subtitle handling has three independent gates (container, language filter, bitmap drop)
///     and each combination is exercised below.
/// </summary>
public sealed class SubtitleMappingTests
{
    private readonly FfprobeService _svc = new();

    [Fact]
    public void Mp4_always_strips_subs()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Build();

        _svc.MapSub(probe, new[] { "en" }, container: "mp4").Should().Be("-sn");
    }


    [Fact]
    public void Mkv_text_subs_are_kept()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv");
        flags.Should().Contain("-map 0:1");
        flags.Should().Contain("-c:s copy");
    }


    [Fact]
    public void Mkv_copy_flags_are_unchanged_when_no_track_needs_conversion()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "ass", lang: "eng")
            .Build();

        _svc.MapSub(probe, new[] { "en" }, container: "mkv").Should().Be("-map 0:1 -map 0:2 -c:s copy");
    }

    [Fact]
    public void Mkv_converts_mp4_timed_text_to_subrip()
    {
        // Matroska has no codec ID for mov_text, so copying it aborts the mux.
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip",   lang: "eng")
            .Subtitle(codec: "mov_text", lang: "eng")
            .Build();

        _svc.MapSub(probe, new[] { "en" }, container: "mkv")
            .Should().Be("-map 0:1 -map 0:2 -c:s copy -c:s:1 srt");
    }

    [Fact]
    public void Mkv_drops_bitmap_subs_by_default()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "hdmv_pgs_subtitle", lang: "eng")
            .Build();

        _svc.MapSub(probe, new[] { "en" }, container: "mkv").Should().Be("-sn");
    }


    [Fact]
    public void Mkv_includes_bitmap_subs_when_passthrough_is_on()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "hdmv_pgs_subtitle", lang: "eng")
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv", includeBitmaps: true);
        flags.Should().Contain("-map 0:1");
        flags.Should().Contain("-c:s copy");
    }


    [Fact]
    public void Empty_language_filter_keeps_all_text_subs()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "fre")
            .Build();

        var flags = _svc.MapSub(probe, languagesToKeep: null, container: "mkv");
        flags.Should().Contain("-map 0:1");
        flags.Should().Contain("-map 0:2");
    }


    [Fact]
    public void Language_filter_drops_un_kept_subs()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "fre")
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv");
        flags.Should().Contain("-map 0:1");
        flags.Should().NotContain("-map 0:2");
    }


    // ---------------------------------------------------------------------
    //  Undetermined chip ("und" keep entry).
    // ---------------------------------------------------------------------

    [Fact]
    public void Und_chip_keeps_untagged_and_und_tagged_subs()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "und")
            .Subtitle(codec: "subrip", lang: null!)
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en", "und" }, container: "mkv");
        flags.Should().Contain("-map 0:1");
        flags.Should().Contain("-map 0:2");
    }


    [Fact]
    public void Und_subs_stay_dropped_without_the_und_chip()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "und")
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv");
        flags.Should().Contain("-map 0:1");
        flags.Should().NotContain("-map 0:2");
    }


    [Fact]
    public void Und_chip_position_orders_undetermined_subs()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "und")
            .Build();

        // Undetermined dragged above English → its track maps first.
        var flags = _svc.MapSub(probe, new[] { "und", "en" }, container: "mkv");
        flags.IndexOf("-map 0:2", StringComparison.Ordinal)
            .Should().BeLessThan(flags.IndexOf("-map 0:1", StringComparison.Ordinal));
    }


    [Fact]
    public void Sidecar_selection_includes_und_track_with_und_chip()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "und")
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "und" }, includeBitmaps: false);

        picks.Should().ContainSingle();
        picks[0].Lang.Should().Be("und");   // sidecar naming falls back to the literal und
    }


    /// <summary>Rows: (codec, isBitmap).</summary>
    public static IEnumerable<object[]> CodecBitmapRows() => new[]
    {
        new object[] { "subrip",            false },
        new object[] { "ass",               false },
        new object[] { "mov_text",          false },
        new object[] { "hdmv_pgs_subtitle", true  },
        new object[] { "pgssub",            true  },
        new object[] { "dvd_subtitle",      true  },
        new object[] { "dvb_subtitle",      true  },
        new object[] { "xsub",              true  },
    };

    [Theory]
    [MemberData(nameof(CodecBitmapRows))]
    public void Sidecar_selection_classifies_codec_correctly(string codec, bool isBitmap)
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: codec, lang: "eng")
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: true);

        picks.Should().ContainSingle();
        picks[0].IsBitmap.Should().Be(isBitmap);
    }


    [Fact]
    public void Sidecar_selection_excludes_bitmaps_when_not_opted_in()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip",            lang: "eng")
            .Subtitle(codec: "hdmv_pgs_subtitle", lang: "eng")
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: false);

        picks.Should().ContainSingle();
        picks[0].CodecName.Should().Be("subrip");
    }


    [Fact]
    public void Reorders_kept_subs_by_preference()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")   // index 1
            .Subtitle(codec: "subrip", lang: "fre")   // index 2
            .Build();

        var flags = _svc.MapSub(probe, new[] { "fr", "en" }, container: "mkv");
        var fr = flags.IndexOf("-map 0:2", System.StringComparison.Ordinal);
        var en = flags.IndexOf("-map 0:1", System.StringComparison.Ordinal);

        fr.Should().BeGreaterThanOrEqualTo(0);
        en.Should().BeGreaterThanOrEqualTo(0);
        fr.Should().BeLessThan(en, because: "French is the higher-priority preference");
    }


    [Fact]
    public void Excludes_sdh_by_disposition_flag()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")                              // index 1
            .Subtitle(codec: "subrip", lang: "eng", hearingImpaired: true)       // index 2
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv", excludeSdh: true);
        flags.Should().Contain("-map 0:1");
        flags.Should().NotContain("-map 0:2");
    }


    [Fact]
    public void Excludes_sdh_by_title_inference()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng", title: "English")            // index 1
            .Subtitle(codec: "subrip", lang: "eng", title: "English [SDH]")      // index 2
            .Build();

        var flags = _svc.MapSub(probe, new[] { "en" }, container: "mkv", excludeSdh: true);
        flags.Should().Contain("-map 0:1");
        flags.Should().NotContain("-map 0:2");
    }


    [Fact]
    public void AutoSetDefault_flags_first_kept_sub_as_default()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "fre")
            .Build();

        var flags = _svc.MapSub(probe, new[] { "fr", "en" }, container: "mkv", autoSetDefault: true);
        flags.Should().Contain("-disposition:s:0 default");
        flags.Should().Contain("-disposition:s:1 0");
    }


    [Fact]
    public void SelectSidecarStreams_drops_sdh_when_opted_in()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "eng", hearingImpaired: true)
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: true, excludeSdh: true);

        picks.Should().ContainSingle();
        picks[0].StreamIndex.Should().Be(1);
    }


    // ---------------------------------------------------------------------
    //  Sidecars: only the best track per language.
    // ---------------------------------------------------------------------

    [Fact]
    public void Best_sidecar_track_is_a_full_track_over_a_forced_one()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng", forced: true, defaultFlag: true, bytes: 90_000)
            .Subtitle(codec: "subrip", lang: "eng", title: "English", bytes: 40_000)
            .Subtitle(codec: "subrip", lang: "eng", title: "English Forced", bytes: 95_000)
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: false, bestPerLanguage: true);

        picks.Should().ContainSingle().Which.StreamIndex.Should().Be(2);
    }

    [Fact]
    public void Best_sidecar_track_is_non_sdh_then_the_default_track()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng", hearingImpaired: true, defaultFlag: true, bytes: 80_000)
            .Subtitle(codec: "subrip", lang: "eng", bytes: 60_000)
            .Subtitle(codec: "subrip", lang: "eng", defaultFlag: true, bytes: 50_000)
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: false, bestPerLanguage: true);

        picks.Should().ContainSingle().Which.StreamIndex.Should().Be(3);
    }

    [Fact]
    public void Best_sidecar_track_is_text_over_image_then_the_larger_track()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "hdmv_pgs_subtitle", lang: "eng", bytes: 9_000_000)
            .Subtitle(codec: "subrip", lang: "eng", bytes: 30_000)
            .Subtitle(codec: "subrip", lang: "eng", bytes: 52_000)
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: true, bestPerLanguage: true);

        picks.Should().ContainSingle().Which.StreamIndex.Should().Be(3);
    }

    [Fact]
    public void Best_sidecar_track_keeps_one_track_for_every_language()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "fre")
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "fre", forced: true)
            .Build();

        var picks = _svc.SelectSidecarStreams(probe, new[] { "en", "fr" }, includeBitmaps: false, bestPerLanguage: true);

        picks.Select(p => (p.Lang, p.StreamIndex)).Should().Equal(("en", 1), ("fr", 2));
    }

    [Fact]
    public void Every_kept_sidecar_track_is_written_unless_best_per_language_is_on()
    {
        var probe = new ProbeBuilder()
            .Video()
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "eng")
            .Subtitle(codec: "subrip", lang: "eng", hearingImpaired: true)
            .Build();

        _svc.SelectSidecarStreams(probe, new[] { "en" }, includeBitmaps: false).Should().HaveCount(3);
    }


    // ---------------------------------------------------------------------
    //  Sidecars on disk: names, language tags and existing files (ffmpeg).
    // ---------------------------------------------------------------------

    private static async Task<(IReadOnlyList<string> Written, string Dir)> ExtractSidecarsAsync(
        Action<string>? prepare, bool twoLetter, bool best, bool skipExisting)
    {
        var dir = Directory.CreateTempSubdirectory("snacks-sidecar-").FullName;
        var srt = Path.Combine(dir, "cue.srt");
        File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:01,000\nHello\n");
        var video = Path.Combine(dir, "Show.mkv");
        // One video, two English tracks and one French track.
        FfmpegTestSupport.Run("-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=black:s=64x64:d=1", "-i", srt, "-i", srt, "-i", srt,
            "-map", "0:v", "-map", "1:s", "-map", "2:s", "-map", "3:s", "-c:v", "libx265", "-c:s", "srt",
            "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=eng", "-metadata:s:s:2", "language=fre",
            video);
        prepare?.Invoke(dir);

        var probe = await new FfprobeService().ProbeAsync(video);
        var service = new SubtitleExtractionService(new FfprobeService(), new Snacks.Services.Ocr.NativeOcrService(
            new Snacks.Services.Ocr.TessdataResolver(new NoHttp())));
        var written = await service.ExtractAsync(
            new WorkItem { Path = video, Probe = probe }, video, Path.Combine(dir, "Show"), new[] { "en", "fr" }, "srt",
            convertBitmaps: false, excludeSdh: false, _ => Task.CompletedTask, CancellationToken.None,
            twoLetterTags: twoLetter, bestPerLanguage: best,
            skipLanguages: skipExisting ? ExistingSidecars.ForSource(video, null) : null);
        return (written.Select(Path.GetFileName).ToList()!, dir);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("no downloads in this test");
    }

    [FfmpegFact]
    public async Task Sidecars_are_named_with_three_letter_tags_and_numbered_by_default()
    {
        var (written, dir) = await ExtractSidecarsAsync(null, twoLetter: false, best: false, skipExisting: false);
        try
        {
            written.Should().BeEquivalentTo("Show.eng.srt", "Show.eng.2.srt", "Show.fre.srt");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [FfmpegFact]
    public async Task Two_letter_tags_and_one_track_per_language_give_one_sidecar_each()
    {
        var (written, dir) = await ExtractSidecarsAsync(null, twoLetter: true, best: true, skipExisting: false);
        try
        {
            written.Should().BeEquivalentTo("Show.en.srt", "Show.fr.srt");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [FfmpegFact]
    public async Task A_language_that_already_has_a_sidecar_is_not_extracted_again()
    {
        var (written, dir) = await ExtractSidecarsAsync(
            d => File.WriteAllText(Path.Combine(d, "Show.en.srt"), "existing"), twoLetter: false, best: true, skipExisting: true);
        try
        {
            written.Should().BeEquivalentTo("Show.fre.srt");
            File.ReadAllText(Path.Combine(dir, "Show.en.srt")).Should().Be("existing");
            File.Exists(Path.Combine(dir, "Show.eng.srt")).Should().BeFalse();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
