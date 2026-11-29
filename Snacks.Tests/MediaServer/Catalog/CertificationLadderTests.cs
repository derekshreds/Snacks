using FluentAssertions;
using Snacks.MediaServer;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary> The certification → RatingRank table: per-country ladders on one comparable scale, US fallback, music exempt. </summary>
public sealed class CertificationLadderTests
{
    [Theory]
    // US movie ladder (prototype order: G < PG < PG-13 < R < NC-17).
    [InlineData("US", RatingSystem.Movie, "G", 0)]
    [InlineData("US", RatingSystem.Movie, "PG", 8)]
    [InlineData("US", RatingSystem.Movie, "PG-13", 13)]
    [InlineData("US", RatingSystem.Movie, "R", 17)]
    [InlineData("US", RatingSystem.Movie, "NC-17", 18)]
    // US TV ladder (prototype/V-chip order: TV-Y < TV-Y7 < TV-G < TV-PG < TV-14 < TV-MA).
    [InlineData("US", RatingSystem.Tv, "TV-Y", 0)]
    [InlineData("US", RatingSystem.Tv, "TV-Y7", 7)]
    [InlineData("US", RatingSystem.Tv, "TV-Y7-FV", 7)]
    [InlineData("US", RatingSystem.Tv, "TV-G", 8)]
    [InlineData("US", RatingSystem.Tv, "TV-PG", 10)]
    [InlineData("US", RatingSystem.Tv, "TV-14", 14)]
    [InlineData("US", RatingSystem.Tv, "TV-MA", 17)]
    [InlineData("GB", RatingSystem.Movie, "12A", 12)]
    [InlineData("GB", RatingSystem.Movie, "15", 15)]
    [InlineData("GB", RatingSystem.Movie, "R18", 18)]
    [InlineData("GB", RatingSystem.Tv, "15", 15)]
    [InlineData("CA", RatingSystem.Movie, "14A", 14)]
    [InlineData("CA", RatingSystem.Movie, "18A", 17)]
    [InlineData("CA", RatingSystem.Tv, "14+", 14)]
    [InlineData("AU", RatingSystem.Movie, "M", 14)]
    [InlineData("AU", RatingSystem.Movie, "MA15+", 15)]
    [InlineData("AU", RatingSystem.Movie, "R18+", 18)]
    [InlineData("AU", RatingSystem.Tv, "AV15+", 15)]
    [InlineData("NZ", RatingSystem.Movie, "M", 12)]
    [InlineData("NZ", RatingSystem.Movie, "RP13", 13)]
    [InlineData("NZ", RatingSystem.Movie, "R16", 16)]
    [InlineData("NZ", RatingSystem.Tv, "PGR", 8)]
    [InlineData("IE", RatingSystem.Movie, "15A", 15)]
    [InlineData("IE", RatingSystem.Tv, "PS", 15)]
    [InlineData("DE", RatingSystem.Movie, "12", 12)]
    [InlineData("DE", RatingSystem.Movie, "FSK 16", 16)]
    [InlineData("DE", RatingSystem.Tv, "6", 6)]
    [InlineData("FR", RatingSystem.Movie, "U", 0)]
    [InlineData("FR", RatingSystem.Movie, "-12", 12)]
    [InlineData("FR", RatingSystem.Tv, "TP", 0)]
    [InlineData("FR", RatingSystem.Tv, "10", 10)]
    [InlineData("NL", RatingSystem.Movie, "AL", 0)]
    [InlineData("NL", RatingSystem.Movie, "9", 9)]
    [InlineData("NL", RatingSystem.Tv, "14", 14)]
    // Case, spacing and dashes are tolerated.
    [InlineData("us", RatingSystem.Movie, "pg 13", 13)]
    [InlineData("US", RatingSystem.Tv, " tv-ma ", 17)]
    public void Certifications_map_to_ranks(string country, RatingSystem system, string certification, int rank)
        => CertificationLadder.Find(country, system, certification)!.Rank.Should().Be(rank);

    [Theory]
    [InlineData("US", RatingSystem.Movie, "NR")]
    [InlineData("US", RatingSystem.Movie, "Unrated")]
    [InlineData("US", RatingSystem.Movie, "TV-MA")]
    [InlineData("US", RatingSystem.Tv, "PG-13")]
    [InlineData("CA", RatingSystem.Movie, "E")]
    [InlineData("JP", RatingSystem.Movie, "G")]
    [InlineData("US", RatingSystem.None, "G")]
    [InlineData("US", RatingSystem.Movie, "")]
    [InlineData("US", RatingSystem.Movie, null)]
    public void Unknown_exempt_or_mismatched_certifications_are_unrated(string country, RatingSystem system, string? certification)
        => CertificationLadder.Find(country, system, certification).Should().BeNull();

    [Fact]
    public void Every_supported_country_has_strictly_ordered_movie_and_tv_ladders()
    {
        foreach (var country in MediaServerSettings.SupportedRatingCountries)
        {
            foreach (var system in new[] { RatingSystem.Movie, RatingSystem.Tv })
            {
                var ladder = CertificationLadder.LadderFor(country, system);
                ladder.Should().NotBeEmpty($"{country} {system}");
                ladder.Select(step => step.Rank).Should().BeInAscendingOrder($"{country} {system} must never rank a stricter step lower");
                ladder.Should().OnlyContain(step => step.Rank >= 0 && step.Rank <= 18);
                ladder.Select(step => CertificationLadder.Find(country, system, step.Certification)).Should().Equal(ladder,
                    $"every {country} {system} label must find itself");
            }
        }
        CertificationLadder.LadderFor("US", RatingSystem.Movie).Select(step => step.Certification).Should().Equal("G", "PG", "PG-13", "R", "NC-17");
        CertificationLadder.LadderFor("US", RatingSystem.Tv).Select(step => step.Certification).Should().Equal("TV-Y", "TV-Y7", "TV-G", "TV-PG", "TV-14", "TV-MA");
        CertificationLadder.LadderFor("US", RatingSystem.None).Should().BeEmpty();
    }

    [Fact]
    public void The_configured_country_wins_and_the_most_restrictive_release_is_used()
    {
        MetadataCertification[] certifications =
        [
            new("US", "PG-13"), new("US", "R"), new("US", "NR"), new("GB", "12A"), new("GB", "15"), new("DE", "12"),
        ];

        CertificationLadder.Resolve(RatingSystem.Movie, certifications, "US").Should().Be(new ResolvedRating("R", "US", RatingSystem.Movie, 17));
        CertificationLadder.Resolve(RatingSystem.Movie, certifications, "gb").Should().Be(new ResolvedRating("15", "GB", RatingSystem.Movie, 15));
        CertificationLadder.Resolve(RatingSystem.Movie, certifications, "DE").Should().Be(new ResolvedRating("12", "DE", RatingSystem.Movie, 12));
    }

    [Fact]
    public void A_country_without_a_certification_falls_back_to_the_US_one()
    {
        MetadataCertification[] onlyUs = [new("US", "TV-14"), new("FR", "NR")];

        CertificationLadder.Resolve(RatingSystem.Tv, onlyUs, "FR").Should().Be(new ResolvedRating("TV-14", "US", RatingSystem.Tv, 14));
        CertificationLadder.Resolve(RatingSystem.Tv, onlyUs, "XX").Should().Be(new ResolvedRating("TV-14", "US", RatingSystem.Tv, 14),
            "an unsupported country behaves like the US");
    }

    [Fact]
    public void Nothing_recognized_is_unrated_but_keeps_its_rating_system_and_music_is_exempt()
    {
        var unrated = CertificationLadder.Resolve(RatingSystem.Movie, [new("JP", "G"), new("US", "")], "GB");
        unrated.Should().Be(ResolvedRating.Unrated(RatingSystem.Movie));
        unrated.IsRated.Should().BeFalse();

        CertificationLadder.Resolve(RatingSystem.None, [new("US", "G")], "US").Should().Be(ResolvedRating.Unrated(RatingSystem.None));
        CertificationLadder.Resolve(RatingSystem.Tv, null, "US").Should().Be(ResolvedRating.Unrated(RatingSystem.Tv));
    }

    [Theory]
    [InlineData(CatalogItemType.Movie, RatingSystem.Movie)]
    [InlineData(CatalogItemType.Show, RatingSystem.Tv)]
    [InlineData(CatalogItemType.Season, RatingSystem.Tv)]
    [InlineData(CatalogItemType.Episode, RatingSystem.Tv)]
    [InlineData(CatalogItemType.Artist, RatingSystem.None)]
    [InlineData(CatalogItemType.Album, RatingSystem.None)]
    [InlineData(CatalogItemType.Track, RatingSystem.None)]
    public void Seasons_and_episodes_use_the_TV_ladder_and_music_none(CatalogItemType type, RatingSystem system)
        => CertificationLadder.SystemFor(type).Should().Be(system);

    [Fact]
    public void Ranks_from_the_configured_country_and_its_US_fallback_compare_sensibly()
    {
        // A limit chosen on the German ladder ("12") admits US PG fallbacks and blocks US PG-13 / R ones.
        var limit = CertificationLadder.Find("DE", RatingSystem.Movie, "12")!.Rank;
        CertificationLadder.Find("US", RatingSystem.Movie, "PG")!.Rank.Should().BeLessThanOrEqualTo(limit);
        CertificationLadder.Find("US", RatingSystem.Movie, "PG-13")!.Rank.Should().BeGreaterThan(limit);
        CertificationLadder.Find("US", RatingSystem.Movie, "R")!.Rank.Should().BeGreaterThan(limit);

        // A US "TV-14" limit blocks a GB 15 show and admits a GB 12 one.
        var tvLimit = CertificationLadder.Find("US", RatingSystem.Tv, "TV-14")!.Rank;
        CertificationLadder.Find("GB", RatingSystem.Tv, "15")!.Rank.Should().BeGreaterThan(tvLimit);
        CertificationLadder.Find("GB", RatingSystem.Tv, "12")!.Rank.Should().BeLessThanOrEqualTo(tvLimit);
    }
}
