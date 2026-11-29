using FluentAssertions;
using Snacks.MediaServer.Library.Classification;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary> Sidecar subtitle discovery over one directory listing (<see cref="SidecarSubtitles"/>). </summary>
public sealed class SidecarSubtitlesTests
{
    [Theory]
    [InlineData("Movie.srt", "Srt", null, false, false)]
    [InlineData("Movie.en.srt", "Srt", "eng", false, false)]
    [InlineData("Movie.eng.forced.srt", "Srt", "eng", true, false)]
    [InlineData("Movie.en.sdh.srt", "Srt", "eng", false, true)]
    [InlineData("Movie.English.hi.srt", "Srt", "eng", false, true)]
    [InlineData("Movie.fr.ass", "Ass", "fre", false, false)]
    [InlineData("Movie.de.ssa", "Ssa", "ger", false, false)]
    [InlineData("Movie.pt-br.vtt", "Vtt", "pt-BR", false, false)]
    [InlineData("Movie.ja.sup", "Pgs", "jpn", false, false)]
    [InlineData("Movie.es.forced.cc.srt", "Srt", "spa", true, true)]
    [InlineData("MOVIE.EN.SRT", "Srt", "eng", false, false)]
    public void Language_and_flags_come_from_the_name(string subtitle, string format, string? language, bool forced, bool hearingImpaired)
    {
        var found = SidecarSubtitles.FindFor("Movie.mkv", ["Movie.mkv", subtitle, "Other.mkv", "Other.en.srt"]);

        found.Should().ContainSingle();
        var sidecar = found[0];
        sidecar.FileName.Should().Be(subtitle);
        sidecar.Format.Should().Be(Enum.Parse<SidecarSubtitleFormat>(format));
        sidecar.Language.Should().Be(language);
        sidecar.Forced.Should().Be(forced);
        sidecar.HearingImpaired.Should().Be(hearingImpaired);
        sidecar.StableId.Should().MatchRegex("^x[0-9a-f]{12}$");
    }

    [Fact]
    public void Vobsub_pairs_need_both_halves_and_a_lone_sub_is_text()
    {
        var pair = SidecarSubtitles.FindFor("Movie.mkv", ["Movie.mkv", "Movie.en.idx", "Movie.en.sub"]);
        pair.Should().ContainSingle().Which.Should().Match<SidecarSubtitle>(
            s => s.Format == SidecarSubtitleFormat.VobSub && s.CompanionFileName == "Movie.en.sub" && s.IsImageBased);

        SidecarSubtitles.FindFor("Movie.mkv", ["Movie.mkv", "Movie.en.idx"]).Should().BeEmpty();
        SidecarSubtitles.FindFor("Movie.mkv", ["Movie.mkv", "Movie.sub"]).Should().ContainSingle()
            .Which.Format.Should().Be(SidecarSubtitleFormat.MicroDvd);
    }

    [Fact]
    public void Longest_video_base_name_wins_and_unrelated_names_are_ignored()
    {
        var assigned = SidecarSubtitles.Assign(["Movie.mkv", "Movie.2.mkv", "Movie.2.en.srt", "Movie.en.srt", "Moviex.en.srt", "notes.txt"]);

        assigned["Movie.mkv"].Select(s => s.FileName).Should().Equal("Movie.en.srt");
        assigned["Movie.2.mkv"].Select(s => s.FileName).Should().Equal("Movie.2.en.srt");
        assigned.Values.SelectMany(list => list).Should().NotContain(s => s.FileName == "Moviex.en.srt");
    }

    [Fact]
    public void A_snacks_output_shares_its_source_sidecars()
    {
        var assigned = SidecarSubtitles.Assign(["Movie (2010).mkv", "Movie (2010) [snacks].mp4", "Movie (2010).en.srt", "Movie (2010) [snacks].fr.srt"]);

        assigned["Movie (2010).mkv"].Select(s => s.FileName).Should().BeEquivalentTo(["Movie (2010).en.srt", "Movie (2010) [snacks].fr.srt"]);
        assigned["Movie (2010) [snacks].mp4"].Should().BeEquivalentTo(assigned["Movie (2010).mkv"]);

        // An output alone in its folder (source elsewhere) still finds sidecars named after the source.
        SidecarSubtitles.FindFor("Movie (2010) [snacks].mkv", ["Movie (2010) [snacks].mkv", "Movie (2010).en.srt"])
            .Should().ContainSingle();
    }

    [Fact]
    public void Unknown_tokens_become_the_label_and_ids_are_stable()
    {
        var sidecar = SidecarSubtitles.FindFor("Movie.mkv", ["Movie.mkv", "Movie.en.Commentary.srt"]).Single();

        sidecar.Label.Should().Be("Commentary");
        sidecar.StableId.Should().Be(SidecarSubtitles.StableIdFor("movie.EN.commentary.srt"));
        SidecarSubtitles.IsSubtitleFile("x.SUP").Should().BeTrue();
        SidecarSubtitles.IsSubtitleFile("x.txt").Should().BeFalse();
    }

    [Theory]
    [InlineData("en", "eng")]
    [InlineData("EN", "eng")]
    [InlineData("fra", "fre")]
    [InlineData("deu", "ger")]
    [InlineData("zh-Hans", "zh-Hans")]
    [InlineData("es-419", "es-419")]
    [InlineData("pt_BR", "pt-BR")]
    public void Language_tokens_normalize_to_639_2_b(string token, string expected)
    {
        SubtitleLanguages.TryNormalize(token, out var code).Should().BeTrue();
        code.Should().Be(expected);
    }

    [Theory]
    [InlineData("hi")]
    [InlineData("commentary")]
    [InlineData("x-YY")]
    public void Non_language_tokens_are_rejected(string token)
        => SubtitleLanguages.TryNormalize(token, out _).Should().BeFalse();
}
