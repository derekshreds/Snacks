using System.Text;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Catalog.Ratings;

/******************************************************************
 *  Certification → RatingRank
 *
 *  RatingRank is compared in SQL against a player's MaxMovieRank /
 *  MaxTvRank, so ranks from the configured RatingCountry and from its
 *  US fallback must be comparable. Every certification therefore maps
 *  onto ONE common scale per RatingSystem: roughly the minimum viewer
 *  age (years) the certification implies, nudged where needed so each
 *  country's official ladder stays strictly increasing (ties only
 *  between "all ages" variants). The US ladders keep the prototype's
 *  order (PlayerRatingPolicy): G < PG < PG-13 < R < NC-17 and
 *  TV-Y < TV-Y7 < TV-G < TV-PG < TV-14 < TV-MA (TV-G sits above TV-Y7
 *  as on the V-chip ladder, hence rank 8).
 *
 *  Music is RatingSystem.None (exempt); seasons and episodes inherit
 *  the show's rating. Unknown / "NR" / exempt certifications are
 *  unrated (rank null).
 ******************************************************************/

/// <summary> One step of a country's certification ladder. </summary>
/// <param name="Certification"> Canonical label as published (e.g. <c>PG-13</c>, <c>MA15+</c>, <c>12</c>). </param>
/// <param name="Rank"> Rank on the common scale of its <see cref="RatingSystem"/>. </param>
public sealed record CertificationStep(string Certification, int Rank);

/// <summary> The rating an item stores (<c>ContentRating</c>, <c>RatingCountry</c>, <c>RatingSystem</c>, <c>RatingRank</c>). </summary>
/// <param name="ContentRating"> Canonical certification, or <see langword="null"/> when unrated. </param>
/// <param name="Country"> Country the certification came from (the configured one or the US fallback); <see langword="null"/> when unrated. </param>
/// <param name="System"> Ladder of <paramref name="Rank"/>; also set for unrated movies/shows so the unrated policy applies. </param>
/// <param name="Rank"> Rank on the common scale, or <see langword="null"/> when unrated. </param>
public sealed record ResolvedRating(string? ContentRating, string? Country, RatingSystem System, int? Rank)
{
    /// <summary> An unrated item of <paramref name="system"/>. </summary>
    /// <param name="system"> The item's rating system. </param>
    public static ResolvedRating Unrated(RatingSystem system) => new(null, null, system, null);

    /// <summary> <see langword="true"/> when a certification was found. </summary>
    public bool IsRated => Rank.HasValue;
}

/// <summary>
///     Certification tables for <see cref="MediaServerSettings.SupportedRatingCountries"/> (US required, plus GB, CA,
///     AU, NZ, IE, DE, FR, NL) and the resolution rule: the configured country's most restrictive recognized
///     certification, else the US one, else unrated. Pure and table-tested.
/// </summary>
public static class CertificationLadder
{
    /// <summary> Country every other country falls back to. </summary>
    public const string FallbackCountry = "US";

    /******************************************************************
     *  Tables
     ******************************************************************/

    private static readonly Dictionary<(string Country, RatingSystem System), CertificationStep[]> Ladders = new()
    {
        [("US", RatingSystem.Movie)] = Steps(("G", 0), ("PG", 8), ("PG-13", 13), ("R", 17), ("NC-17", 18)),
        [("US", RatingSystem.Tv)]    = Steps(("TV-Y", 0), ("TV-Y7", 7), ("TV-G", 8), ("TV-PG", 10), ("TV-14", 14), ("TV-MA", 17)),

        [("GB", RatingSystem.Movie)] = Steps(("U", 0), ("PG", 8), ("12A", 12), ("12", 12), ("15", 15), ("18", 18), ("R18", 18)),
        [("GB", RatingSystem.Tv)]    = Steps(("U", 0), ("PG", 8), ("12", 12), ("15", 15), ("18", 18), ("R18", 18)),

        [("CA", RatingSystem.Movie)] = Steps(("G", 0), ("PG", 8), ("14A", 14), ("18A", 17), ("R", 18), ("A", 18)),
        [("CA", RatingSystem.Tv)]    = Steps(("C", 0), ("C8", 8), ("G", 8), ("PG", 10), ("14+", 14), ("18+", 18)),

        [("AU", RatingSystem.Movie)] = Steps(("G", 0), ("PG", 8), ("M", 14), ("MA15+", 15), ("R18+", 18), ("X18+", 18)),
        [("AU", RatingSystem.Tv)]    = Steps(("P", 0), ("C", 0), ("G", 0), ("PG", 8), ("M", 14), ("MA15+", 15), ("AV15+", 15), ("R18+", 18)),

        [("NZ", RatingSystem.Movie)] = Steps(("G", 0), ("PG", 8), ("M", 12), ("R13", 13), ("RP13", 13), ("R15", 15), ("R16", 16),
                                             ("RP16", 16), ("R18", 18), ("RP18", 18), ("R", 18)),
        [("NZ", RatingSystem.Tv)]    = Steps(("G", 0), ("PGR", 8), ("AO", 18)),

        [("IE", RatingSystem.Movie)] = Steps(("G", 0), ("PG", 8), ("12A", 12), ("12", 12), ("15A", 15), ("15", 15), ("16", 16), ("18", 18)),
        [("IE", RatingSystem.Tv)]    = Steps(("GA", 0), ("Ch", 0), ("YA", 12), ("PS", 15), ("MA", 18)),

        [("DE", RatingSystem.Movie)] = Steps(("0", 0), ("6", 6), ("12", 12), ("16", 16), ("18", 18)),
        [("DE", RatingSystem.Tv)]    = Steps(("0", 0), ("6", 6), ("12", 12), ("16", 16), ("18", 18)),

        [("FR", RatingSystem.Movie)] = Steps(("U", 0), ("10", 10), ("12", 12), ("16", 16), ("18", 18)),
        [("FR", RatingSystem.Tv)]    = Steps(("TP", 0), ("10", 10), ("12", 12), ("16", 16), ("18", 18)),

        [("NL", RatingSystem.Movie)] = Steps(("AL", 0), ("6", 6), ("9", 9), ("12", 12), ("14", 14), ("16", 16), ("18", 18)),
        [("NL", RatingSystem.Tv)]    = Steps(("AL", 0), ("6", 6), ("9", 9), ("12", 12), ("14", 14), ("16", 16), ("18", 18)),
    };

    /// <summary>
    ///     Spellings providers use besides the canonical label, per country and system, keyed by the
    ///     <see cref="Compact"/> form (upper-case letters and digits only).
    /// </summary>
    private static readonly Dictionary<(string Country, RatingSystem System), Dictionary<string, string>> Aliases = new()
    {
        [("US", RatingSystem.Tv)]    = new() { ["TVY7FV"] = "TV-Y7" },
        [("GB", RatingSystem.Movie)] = new() { ["UC"] = "U" },
        [("DE", RatingSystem.Movie)] = new() { ["FSK0"] = "0", ["FSK6"] = "6", ["FSK12"] = "12", ["FSK16"] = "16", ["FSK18"] = "18" },
        [("DE", RatingSystem.Tv)]    = new() { ["FSK0"] = "0", ["FSK6"] = "6", ["FSK12"] = "12", ["FSK16"] = "16", ["FSK18"] = "18" },
        [("FR", RatingSystem.Tv)]    = new() { ["U"] = "TP" },
        [("NL", RatingSystem.Movie)] = new() { ["MG6"] = "6" },
        [("NL", RatingSystem.Tv)]    = new() { ["MG6"] = "6" },
    };

    /// <summary> Compact form → step, per ladder (built once). </summary>
    private static readonly Dictionary<(string Country, RatingSystem System), Dictionary<string, CertificationStep>> Lookup = BuildLookup();

    /******************************************************************
     *  Public API
     ******************************************************************/

    /// <summary> Countries with a ladder (<see cref="MediaServerSettings.SupportedRatingCountries"/>). </summary>
    public static IReadOnlyList<string> Countries => MediaServerSettings.SupportedRatingCountries;

    /// <summary> The rating system an item type uses: movies → movie, shows/seasons/episodes → tv, music → none. </summary>
    /// <param name="type"> The catalog item type. </param>
    public static RatingSystem SystemFor(CatalogItemType type) => type switch
    {
        CatalogItemType.Movie                                                  => RatingSystem.Movie,
        CatalogItemType.Show or CatalogItemType.Season or CatalogItemType.Episode => RatingSystem.Tv,
        _                                                                      => RatingSystem.None,
    };

    /// <summary>
    ///     The ladder of <paramref name="country"/> for <paramref name="system"/> in official order (ascending rank),
    ///     e.g. for an admin "maximum rating" picker. Empty for <see cref="RatingSystem.None"/> or an unknown country.
    /// </summary>
    /// <param name="country"> ISO 3166-1 alpha-2 code (any casing). </param>
    /// <param name="system"> Movie or TV. </param>
    public static IReadOnlyList<CertificationStep> LadderFor(string country, RatingSystem system)
        => Ladders.TryGetValue((NormalizeCountry(country), system), out var steps) ? steps : [];

    /// <summary>
    ///     Looks a certification up on a country's ladder, tolerating spacing, case and known aliases
    ///     (<c>pg 13</c>, <c>TV-Y7-FV</c>, <c>FSK 12</c>). <see langword="null"/> when it is not on that ladder
    ///     (including <c>NR</c>, exempt and unknown labels).
    /// </summary>
    /// <param name="country"> ISO 3166-1 alpha-2 code. </param>
    /// <param name="system"> Movie or TV. </param>
    /// <param name="certification"> The certification as a provider published it. </param>
    public static CertificationStep? Find(string? country, RatingSystem system, string? certification)
    {
        if (string.IsNullOrWhiteSpace(certification) || system == RatingSystem.None) return null;
        var ladder = (NormalizeCountry(country), system);
        if (!Lookup.TryGetValue(ladder, out var steps)) return null;
        var compact = Compact(certification);
        if (compact.Length == 0) return null;
        if (Aliases.TryGetValue(ladder, out var aliases) && aliases.TryGetValue(compact, out var canonical)) compact = Compact(canonical);
        return steps.GetValueOrDefault(compact);
    }

    /// <summary>
    ///     Resolves the rating an item stores: among <paramref name="certifications"/> for <paramref name="country"/>,
    ///     the most restrictive recognized one (several releases may disagree); when there is none, the most
    ///     restrictive recognized US one; otherwise unrated. Music (<see cref="RatingSystem.None"/>) is always
    ///     unrated and exempt.
    /// </summary>
    /// <param name="system"> The item's rating system (<see cref="SystemFor"/>). </param>
    /// <param name="certifications"> Certifications per country from the provider. </param>
    /// <param name="country"> The configured rating country (<see cref="MediaServerSettings.EffectiveRatingCountry"/>). </param>
    public static ResolvedRating Resolve(RatingSystem system, IEnumerable<MetadataCertification>? certifications, string? country)
    {
        if (system == RatingSystem.None || certifications == null) return ResolvedRating.Unrated(system);
        var list    = certifications as IReadOnlyCollection<MetadataCertification> ?? certifications.ToList();
        var primary = NormalizeCountry(country);
        if (!Ladders.ContainsKey((primary, system))) primary = FallbackCountry;

        var best = MostRestrictive(list, primary, system);
        if (best == null && primary != FallbackCountry)
        {
            best    = MostRestrictive(list, FallbackCountry, system);
            primary = FallbackCountry;
        }
        return best == null ? ResolvedRating.Unrated(system) : new ResolvedRating(best.Certification, primary, system, best.Rank);
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static CertificationStep? MostRestrictive(IEnumerable<MetadataCertification> certifications, string country, RatingSystem system)
    {
        CertificationStep? best = null;
        foreach (var certification in certifications)
        {
            if (!string.Equals(NormalizeCountry(certification.Country), country, StringComparison.Ordinal)) continue;
            var step = Find(country, system, certification.Certification);
            if (step != null && (best == null || step.Rank > best.Rank)) best = step;
        }
        return best;
    }

    private static string NormalizeCountry(string? country) => (country ?? "").Trim().ToUpperInvariant();

    /// <summary> Upper-case letters and digits only (<c>PG-13</c> → <c>PG13</c>, <c>MA15+</c> → <c>MA15</c>). </summary>
    private static string Compact(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
            if (char.IsAsciiLetterOrDigit(ch)) builder.Append(char.ToUpperInvariant(ch));
        return builder.ToString();
    }

    private static CertificationStep[] Steps(params (string Label, int Rank)[] steps)
        => steps.Select(step => new CertificationStep(step.Label, step.Rank)).ToArray();

    private static Dictionary<(string, RatingSystem), Dictionary<string, CertificationStep>> BuildLookup()
    {
        var lookup = new Dictionary<(string, RatingSystem), Dictionary<string, CertificationStep>>();
        foreach (var (ladder, steps) in Ladders)
        {
            var byCompact = new Dictionary<string, CertificationStep>(StringComparer.Ordinal);
            foreach (var step in steps)
            {
                if (!byCompact.TryAdd(Compact(step.Certification), step))
                    throw new InvalidOperationException($"Duplicate certification {step.Certification} on the {ladder} ladder.");
            }
            lookup[ladder] = byCompact;
        }
        return lookup;
    }
}
