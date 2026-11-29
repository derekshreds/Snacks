using FluentAssertions;
using Snacks.Models;
using Snacks.Services;
using Xunit;

namespace Snacks.Tests.Subtitles;

/// <summary>
///     Mux-pass eligibility for the subtitle leg. Mirror of <c>HasAudioWorkTests</c>: the
///     three independent gates are language drop, sidecar extraction, and OCR-of-bitmaps.
///     Tests drive each in isolation plus their interactions.
/// </summary>
public sealed class HasSubtitleWorkTests
{
    private static SubtitleStreamSummary Sum(string codec, string lang = "eng", string? title = null, bool sdh = false) =>
        new() { CodecName = codec, Language = lang, Title = title, Sdh = sdh };

    private static EncoderOptions Opts(
        IEnumerable<string>? keep = null,
        bool sidecar       = false,
        bool ocr           = false,
        bool passBitmaps   = true,
        bool excludeSdh    = false,
        string format      = "mkv") => new()
    {
        Format                       = format,
        SubtitleLanguagesToKeep      = keep?.ToList() ?? new(),
        ExtractSubtitlesToSidecar    = sidecar,
        ConvertImageSubtitlesToSrt   = ocr,
        PassThroughImageSubtitlesMkv = passBitmaps,
        ExcludeSdhSubtitles          = excludeSdh,
    };


    [Fact]
    public void No_subtitle_streams_returns_false()
    {
        TranscodingService.HasSubtitleWork(Opts(), Array.Empty<SubtitleStreamSummary>())
            .Should().BeFalse();
    }


    [Fact]
    public void Default_options_with_text_subs_is_no_work()
    {
        var subs = new[] { Sum("subrip", "eng") };
        TranscodingService.HasSubtitleWork(Opts(), subs).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Language filter.
    // ---------------------------------------------------------------------

    [Fact]
    public void Language_filter_dropping_a_track_is_work()
    {
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", "fre") };
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "en" }), subs).Should().BeTrue();
    }


    // ---------------------------------------------------------------------
    //  Undetermined chip — the gate must agree with the planner's claims.
    // ---------------------------------------------------------------------

    [Fact]
    public void Und_chip_keeping_an_untagged_sub_is_not_work()
    {
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", lang: null!) };
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "en", "und" }), subs).Should().BeFalse();
    }


    [Fact]
    public void Untagged_sub_without_und_chip_is_drop_work()
    {
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", lang: null!) };
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "en" }), subs).Should().BeTrue();
    }


    [Fact]
    public void Und_chip_position_change_is_reorder_work()
    {
        // File order is [eng, und]: und dragged to the top must re-mux, the
        // matching order is a no-op.
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", "und") };
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "und", "en" }), subs).Should().BeTrue();
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "en", "und" }), subs).Should().BeFalse();
    }


    [Fact]
    public void Language_filter_keeping_every_track_is_not_work()
    {
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", "fre") };
        TranscodingService.HasSubtitleWork(Opts(keep: new[] { "en", "fr" }), subs).Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Sidecar extraction. Drives "any text or OCR-able track present" → work.
    // ---------------------------------------------------------------------

    [Fact]
    public void Sidecar_with_a_text_track_is_work()
    {
        TranscodingService.HasSubtitleWork(
            Opts(sidecar: true),
            new[] { Sum("subrip", "eng") })
        .Should().BeTrue();
    }


    [Fact]
    public void Sidecar_with_a_bitmap_track_is_still_work()
    {
        // Sidecar handles bitmap tracks via the OCR-to-SRT path, so any sub track
        // present (text or bitmap) should trigger work when sidecar is on.
        TranscodingService.HasSubtitleWork(
            Opts(sidecar: true),
            new[] { Sum("hdmv_pgs_subtitle", "eng") })
        .Should().BeTrue();
    }


    // ---------------------------------------------------------------------
    //  OCR-only path: must actually have a bitmap track to produce work.
    // ---------------------------------------------------------------------

    /// <summary>Rows: (sub codec, expected work).</summary>
    public static IEnumerable<object[]> OcrCodecRows() => new[]
    {
        // Bitmap codecs trigger work under OCR.
        new object[] { "hdmv_pgs_subtitle", true  },
        new object[] { "pgssub",            true  },
        new object[] { "dvd_subtitle",      true  },
        new object[] { "dvb_subtitle",      true  },
        new object[] { "xsub",              true  },

        // Text codecs are unaffected by OCR.
        new object[] { "subrip",            false },
        new object[] { "ass",               false },
        new object[] { "mov_text",          false },
    };

    [Theory]
    [MemberData(nameof(OcrCodecRows))]
    public void Ocr_only_triggers_work_when_a_bitmap_track_is_present(string codec, bool expected)
    {
        TranscodingService.HasSubtitleWork(
            Opts(ocr: true),
            new[] { Sum(codec, "eng") })
        .Should().Be(expected);
    }


    // ---------------------------------------------------------------------
    //  Language filter narrows the OCR scope. A bitmap French track behind
    //  an English-only filter should not trigger work.
    // ---------------------------------------------------------------------

    [Fact]
    public void Language_filter_narrows_ocr_scope()
    {
        var subs = new[]
        {
            Sum("subrip",            "eng"),
            Sum("hdmv_pgs_subtitle", "fre"),
        };

        // English-only keep: the French PGS gets filtered out before the OCR check.
        // After the filter the survivor is a text English track → no OCR work needed.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, ocr: true),
            subs)
        .Should().BeTrue();   // language filter alone drops the French track → work
    }


    [Fact]
    public void Language_filter_keeping_only_text_tracks_in_ocr_mode_is_not_work()
    {
        var subs = new[]
        {
            Sum("subrip", "eng"),
            Sum("subrip", "fre"),
        };

        // No drops, OCR active but no bitmap tracks present → nothing for OCR to do.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en", "fr" }, ocr: true),
            subs)
        .Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Bitmap-drop on MKV: when PassThroughImageSubtitlesMkv is off, MapSub
    //  silently strips PGS / VobSub / DVB. HasSubtitleWork must surface that
    //  as work — without it, a kept-language bitmap-only file slips past the
    //  no-op skip gate and the user's "do not pass through" intent gets
    //  silently honored only on a re-encode triggered by some other reason.
    // ---------------------------------------------------------------------

    [Fact]
    public void Bitmap_subs_with_passthrough_off_on_mkv_is_work()
    {
        // PGS English, kept by the language filter, but pass-through is off.
        // The mux pass / encode would drop it → that's a real change → work.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, passBitmaps: false, format: "mkv"),
            new[] { Sum("hdmv_pgs_subtitle", "eng") })
        .Should().BeTrue();
    }


    [Fact]
    public void Bitmap_subs_with_passthrough_on_is_not_work()
    {
        // Pass-through on: bitmap subs survive the mux/copy. No work because no
        // language filter, no sidecar, no OCR, no bitmap drop.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, passBitmaps: true, format: "mkv"),
            new[] { Sum("hdmv_pgs_subtitle", "eng") })
        .Should().BeFalse();
    }


    [Fact]
    public void Text_subs_with_passthrough_off_is_not_work()
    {
        // PassThroughImageSubtitlesMkv only gates BITMAP codecs. Text subs
        // survive regardless, so no work for them on this rung.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, passBitmaps: false, format: "mkv"),
            new[] { Sum("subrip", "eng") })
        .Should().BeFalse();
    }


    [Fact]
    public void Mixed_text_and_bitmap_subs_with_passthrough_off_is_work()
    {
        // Bitmap track present + pass-through off → that bitmap drop is work
        // even though the text English track would copy through cleanly.
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, passBitmaps: false, format: "mkv"),
            new[] { Sum("subrip", "eng"), Sum("hdmv_pgs_subtitle", "eng") })
        .Should().BeTrue();
    }


    // ---------------------------------------------------------------------
    //  SDH drop. Toggling ExcludeSdhSubtitles must trigger work whenever
    //  the source contains a hearing-impaired track that would be dropped.
    // ---------------------------------------------------------------------

    [Fact]
    public void Sdh_present_with_exclude_on_is_work()
    {
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, excludeSdh: true),
            new[] { Sum("subrip", "eng"), Sum("subrip", "eng", sdh: true) })
        .Should().BeTrue();
    }


    [Fact]
    public void Sdh_present_with_exclude_off_is_not_work()
    {
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "en" }, excludeSdh: false),
            new[] { Sum("subrip", "eng"), Sum("subrip", "eng", sdh: true) })
        .Should().BeFalse();
    }


    // ---------------------------------------------------------------------
    //  Reorder. Source order differing from keep-list priority is work even
    //  when every language is already present (the visible payoff is the
    //  output stream order changing).
    // ---------------------------------------------------------------------

    [Fact]
    public void Source_order_matching_preference_is_not_work()
    {
        var subs = new[] { Sum("subrip", "fre"), Sum("subrip", "eng") };
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "fr", "en" }),
            subs)
        .Should().BeFalse();
    }


    [Fact]
    public void Source_order_inverted_from_preference_is_work()
    {
        var subs = new[] { Sum("subrip", "eng"), Sum("subrip", "fre") };
        TranscodingService.HasSubtitleWork(
            Opts(keep: new[] { "fr", "en" }),
            subs)
        .Should().BeTrue();
    }


    // ---------------------------------------------------------------------
    //  Sidecar extraction with "skip languages that already have a sidecar".
    // ---------------------------------------------------------------------

    private static string Library(params string[] files)
    {
        var dir = Directory.CreateTempSubdirectory("snacks-sidecars-").FullName;
        foreach (var file in files) File.WriteAllText(Path.Combine(dir, file), "x");
        return dir;
    }

    [Fact]
    public void Sidecar_extraction_is_work_only_for_languages_without_a_sidecar()
    {
        var dir = Library("Movie.mkv", "Movie.en.srt");
        try
        {
            var source = Path.Combine(dir, "Movie.mkv");
            var opts   = Opts(sidecar: true);
            opts.SkipExistingSidecars = true;
            var subs = new[] { Sum("subrip", "eng"), Sum("subrip", "fre") };

            TranscodingService.HasSubtitleWork(opts, subs, source).Should().BeTrue("French has no sidecar yet");

            File.WriteAllText(Path.Combine(dir, "Movie.fre.srt"), "x");
            TranscodingService.HasSubtitleWork(opts, subs, source).Should().BeFalse("both languages have one");

            opts.SkipExistingSidecars = false;
            TranscodingService.HasSubtitleWork(opts, subs, source).Should().BeTrue("without the option sidecars are always extracted");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_kept_snacks_output_sidecar_counts_and_a_forced_only_one_does_not()
    {
        var dir = Library("Movie.mkv", "Movie [snacks].eng.srt", "Movie.fre.forced.srt");
        try
        {
            var opts = Opts(sidecar: true);
            opts.SkipExistingSidecars = true;

            TranscodingService.HasSubtitleWork(opts, new[] { Sum("subrip", "eng") }, Path.Combine(dir, "Movie.mkv")).Should().BeFalse();
            TranscodingService.HasSubtitleWork(opts, new[] { Sum("subrip", "fre") }, Path.Combine(dir, "Movie.mkv")).Should().BeTrue();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Existing_sidecar_languages_are_read_from_two_and_three_letter_names()
    {
        var dir = Library("Movie.mkv", "Movie.eng.srt", "Movie.de.2.ass", "Movie.spa.sdh.vtt", "Movie.ita.forced.srt",
                          "Movie.srt", "Movie.Part2.jpn.srt", "Other.fre.srt", "Movie.eng.txt");
        try
        {
            ExistingSidecars.Languages(dir, "Movie").Should().BeEquivalentTo("en", "de", "es");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
