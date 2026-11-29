using System.Globalization;

namespace Snacks.MediaServer.Catalog.Providers.Tmdb;

/// <summary>
///     Maps TMDB response shapes to the provider records: trims and caps strings, drops invalid ids, image paths
///     and trailer keys, selects artwork (PNG logos only, language preference), filters credits and keeps only
///     certifications of the supported rating countries. Pure.
/// </summary>
internal static class TmdbMapper
{
    private const int MaxTitle = 500;
    private const int MaxOverview = 10_000;
    private const int MaxName = 200;
    private const int MaxCharacter = 300;
    private const int MaxShortText = 100;
    private const int MaxSeasons = 300;
    private const int MaxEpisodes = 2_000;

    /******************************************************************
     *  Movies
     ******************************************************************/

    /// <summary> Maps <c>movie/{id}</c> (with its append_to_response parts). </summary>
    /// <param name="wire"> The response. </param>
    /// <param name="language"> Request language (<c>de-DE</c>). </param>
    public static MovieMetadata Movie(TmdbMovieWire wire, string language)
    {
        var releaseDate = Date(wire.ReleaseDate);
        return new MovieMetadata
        {
            TmdbId           = wire.Id,
            Title            = Text(wire.Title, MaxTitle) ?? Text(wire.OriginalTitle, MaxTitle) ?? "",
            OriginalTitle    = Text(wire.OriginalTitle, MaxTitle),
            OriginalLanguage = Text(wire.OriginalLanguage, 10),
            Tagline          = Text(wire.Tagline, MaxTitle),
            Overview         = Text(wire.Overview, MaxOverview),
            ReleaseDate      = releaseDate,
            Year             = releaseDate?.Year,
            RuntimeMinutes   = wire.Runtime is > 0 and < 10_000 ? wire.Runtime : null,
            CommunityRating  = Rating(wire.VoteAverage, wire.VoteCount),
            CommunityRatingVotes = Votes(wire.VoteAverage, wire.VoteCount),
            Studio           = Named(wire.ProductionCompanies).FirstOrDefault(),
            CollectionTmdbId = wire.BelongsToCollection?.Id is > 0 ? wire.BelongsToCollection.Id : null,
            CollectionName   = Text(wire.BelongsToCollection?.Name, MaxName),
            ExternalIds      = new MetadataExternalIds(ImdbId(wire.ExternalIds?.ImdbId ?? wire.ImdbId), null),
            Genres           = Genres(wire.Genres),
            Keywords         = Keywords(wire.Keywords?.Keywords),
            Cast             = MovieCast(wire.Credits?.Cast),
            Crew             = MovieCrew(wire.Credits?.Crew),
            Trailers         = Trailers(wire.Videos?.Results, language),
            Certifications   = MovieCertifications(wire.ReleaseDates),
            Artwork          = Artwork(wire.PosterPath, wire.BackdropPath, wire.Images, language),
            Language         = language,
        };
    }

    /// <summary> Certifications per supported country from <c>release_dates</c> (every release's certification). </summary>
    /// <param name="wire"> The <c>release_dates</c> part. </param>
    public static IReadOnlyList<MetadataCertification> MovieCertifications(TmdbReleaseDatesWire? wire)
        => (wire?.Results ?? [])
           .Where(row => IsSupportedCountry(row.Country))
           .SelectMany(row => (row.ReleaseDates ?? [])
               .Select(release => Text(release.Certification, 20))
               .Where(certification => certification != null)
               .Select(certification => new MetadataCertification(row.Country!.Trim().ToUpperInvariant(), certification!)))
           .Distinct()
           .ToList();

    private static IReadOnlyList<MetadataCastMember> MovieCast(List<TmdbCastWire>? cast)
        => (cast ?? [])
           .Where(row => row.Id > 0 && Text(row.Name, MaxName) != null)
           .Select((row, index) => (row, order: row.Order ?? 1_000 + index))
           .OrderBy(pair => pair.order)
           .DistinctBy(pair => pair.row.Id)
           .Take(MetadataLimits.MaxCast)
           .Select(pair => new MetadataCastMember(pair.row.Id, Text(pair.row.Name, MaxName)!, Text(pair.row.Character, MaxCharacter),
                                                  pair.order, TmdbImages.Ref(pair.row.ProfilePath, MetadataImageKind.Profile)))
           .ToList();

    private static IReadOnlyList<MetadataCrewMember> MovieCrew(List<TmdbCrewWire>? crew)
        => (crew ?? [])
           .Select((row, index) => (row, index, job: CanonicalJob(row.Job)))
           .Where(item => item.row.Id > 0 && item.job != null && Text(item.row.Name, MaxName) != null)
           .OrderBy(item => JobRank(item.job!))
           .ThenBy(item => item.index)
           .DistinctBy(item => (item.row.Id, item.job))
           .Take(MetadataLimits.MaxCrew)
           .Select((item, order) => new MetadataCrewMember(item.row.Id, Text(item.row.Name, MaxName)!, item.job!, order,
                                                           TmdbImages.Ref(item.row.ProfilePath, MetadataImageKind.Profile)))
           .ToList();

    /******************************************************************
     *  Shows and seasons
     ******************************************************************/

    /// <summary> Maps <c>tv/{id}</c> (with its append_to_response parts). </summary>
    /// <param name="wire"> The response. </param>
    /// <param name="language"> Request language. </param>
    public static ShowMetadata Show(TmdbShowWire wire, string language)
    {
        var firstAir = Date(wire.FirstAirDate);
        return new ShowMetadata
        {
            TmdbId                = wire.Id,
            Title                 = Text(wire.Name, MaxTitle) ?? Text(wire.OriginalName, MaxTitle) ?? "",
            OriginalTitle         = Text(wire.OriginalName, MaxTitle),
            OriginalLanguage      = Text(wire.OriginalLanguage, 10),
            Tagline               = Text(wire.Tagline, MaxTitle),
            Overview              = Text(wire.Overview, MaxOverview),
            FirstAirDate          = firstAir,
            Year                  = firstAir?.Year,
            Status                = Text(wire.Status, MaxShortText),
            InProduction          = wire.InProduction == true,
            EpisodeRuntimeMinutes = (wire.EpisodeRunTime ?? []).FirstOrDefault(minutes => minutes is > 0 and < 10_000) is var runtime and > 0 ? runtime : null,
            CommunityRating       = Rating(wire.VoteAverage, wire.VoteCount),
            CommunityRatingVotes  = Votes(wire.VoteAverage, wire.VoteCount),
            LastAirDate           = Date(wire.LastAirDate),
            Studio                = Named(wire.Networks).Concat(Named(wire.ProductionCompanies)).FirstOrDefault(),
            ExternalIds           = new MetadataExternalIds(ImdbId(wire.ExternalIds?.ImdbId), wire.ExternalIds?.TvdbId is > 0 ? wire.ExternalIds.TvdbId : null),
            Seasons               = (wire.Seasons ?? [])
                                    .Where(season => season.SeasonNumber is >= 0 and < 10_000)
                                    .DistinctBy(season => season.SeasonNumber)
                                    .OrderBy(season => season.SeasonNumber)
                                    .Take(MaxSeasons)
                                    .Select(season => new MetadataSeasonSummary(
                                        season.SeasonNumber, season.Id is > 0 ? season.Id : null, Text(season.Name, MaxTitle),
                                        Text(season.Overview, MaxOverview), Date(season.AirDate), Math.Max(0, season.EpisodeCount ?? 0),
                                        TmdbImages.Ref(season.PosterPath, MetadataImageKind.Poster)))
                                    .ToList(),
            Genres                = Genres(wire.Genres),
            Keywords              = Keywords(wire.Keywords?.Results),
            Cast                  = ShowCast(wire.AggregateCredits?.Cast),
            Crew                  = ShowCrew(wire.CreatedBy, wire.AggregateCredits?.Crew),
            Trailers              = Trailers(wire.Videos?.Results, language),
            Certifications        = (wire.ContentRatings?.Results ?? [])
                                    .Where(row => IsSupportedCountry(row.Country) && Text(row.Rating, 20) != null)
                                    .Select(row => new MetadataCertification(row.Country!.Trim().ToUpperInvariant(), Text(row.Rating, 20)!))
                                    .Distinct()
                                    .ToList(),
            Artwork               = Artwork(wire.PosterPath, wire.BackdropPath, wire.Images, language),
            Language              = language,
        };
    }

    /// <summary> Maps <c>tv/{id}/season/{n}</c>. </summary>
    /// <param name="wire"> The response. </param>
    /// <param name="showTmdbId"> The show. </param>
    /// <param name="language"> Request language. </param>
    public static SeasonMetadata Season(TmdbSeasonWire wire, int showTmdbId, string language) => new()
    {
        ShowTmdbId   = showTmdbId,
        SeasonNumber = wire.SeasonNumber,
        TmdbId       = wire.Id is > 0 ? wire.Id : null,
        Name         = Text(wire.Name, MaxTitle),
        Overview     = Text(wire.Overview, MaxOverview),
        AirDate      = Date(wire.AirDate),
        Poster       = TmdbImages.Ref(wire.PosterPath, MetadataImageKind.Poster),
        Episodes     = (wire.Episodes ?? [])
                       .Where(episode => episode.EpisodeNumber is >= 0 and < 100_000)
                       .DistinctBy(episode => episode.EpisodeNumber)
                       .OrderBy(episode => episode.EpisodeNumber)
                       .Take(MaxEpisodes)
                       .Select(episode => new EpisodeMetadata(
                           wire.SeasonNumber, episode.EpisodeNumber, episode.Id is > 0 ? episode.Id : null,
                           Text(episode.Name, MaxTitle), Text(episode.Overview, MaxOverview), Date(episode.AirDate),
                           episode.Runtime is > 0 and < 10_000 ? episode.Runtime : null, Rating(episode.VoteAverage, episode.VoteCount),
                           TmdbImages.Ref(episode.StillPath, MetadataImageKind.Still)))
                       .ToList(),
        Language     = language,
    };

    private static IReadOnlyList<MetadataCastMember> ShowCast(List<TmdbAggregateCastWire>? cast)
        => (cast ?? [])
           .Where(row => row.Id > 0 && Text(row.Name, MaxName) != null)
           .Select((row, index) => (row, order: row.Order ?? 1_000 + index))
           .OrderBy(pair => pair.order)
           .DistinctBy(pair => pair.row.Id)
           .Take(MetadataLimits.MaxCast)
           .Select(pair => new MetadataCastMember(
               pair.row.Id, Text(pair.row.Name, MaxName)!,
               (pair.row.Roles ?? []).OrderByDescending(role => role.EpisodeCount ?? 0)
                                     .Select(role => Text(role.Character, MaxCharacter)).FirstOrDefault(character => character != null),
               pair.order, TmdbImages.Ref(pair.row.ProfilePath, MetadataImageKind.Profile)))
           .ToList();

    private static IReadOnlyList<MetadataCrewMember> ShowCrew(List<TmdbCastWire>? createdBy, List<TmdbAggregateCrewWire>? crew)
    {
        var creators = (createdBy ?? [])
            .Where(row => row.Id > 0 && Text(row.Name, MaxName) != null)
            .Select(row => (id: row.Id, name: Text(row.Name, MaxName)!, job: "Creator", episodes: int.MaxValue, profile: row.ProfilePath));
        var others = (crew ?? [])
            .Where(row => row.Id > 0 && Text(row.Name, MaxName) != null)
            .SelectMany(row => (row.Jobs ?? [])
                .Select(job => (id: row.Id, name: Text(row.Name, MaxName)!, job: CanonicalJob(job.Job), episodes: job.EpisodeCount ?? 0, profile: row.ProfilePath)))
            .Where(item => item.job is not null and not "Creator")
            .OrderBy(item => JobRank(item.job!))
            .ThenByDescending(item => item.episodes)
            .Select(item => (item.id, item.name, job: item.job!, item.episodes, item.profile));
        return creators.Concat(others)
                       .DistinctBy(item => (item.id, item.job))
                       .Take(MetadataLimits.MaxCrew)
                       .Select((item, order) => new MetadataCrewMember(item.id, item.name, item.job, order,
                                                                       TmdbImages.Ref(item.profile, MetadataImageKind.Profile)))
                       .ToList();
    }

    /******************************************************************
     *  Search and find
     ******************************************************************/

    /// <summary> Maps one <c>search/movie</c>, <c>search/tv</c> or <c>find</c> hit; <see langword="null"/> for adult or invalid rows. </summary>
    /// <param name="row"> The hit. </param>
    /// <param name="kind"> Movie or show. </param>
    public static MetadataSearchResult? SearchResult(TmdbSearchItemWire row, MetadataMediaKind kind)
    {
        if (row.Id <= 0 || row.Adult == true) return null;
        var title = kind == MetadataMediaKind.Movie ? Text(row.Title, MaxTitle) : Text(row.Name, MaxTitle);
        var original = kind == MetadataMediaKind.Movie ? Text(row.OriginalTitle, MaxTitle) : Text(row.OriginalName, MaxTitle);
        title ??= original;
        if (title == null) return null;
        var date = Date(kind == MetadataMediaKind.Movie ? row.ReleaseDate : row.FirstAirDate);
        return new MetadataSearchResult(kind, row.Id, title, original, Text(row.OriginalLanguage, 10), date?.Year, date,
                                        Text(row.Overview, MaxOverview), row.Popularity is { } popularity && double.IsFinite(popularity) ? popularity : 0,
                                        TmdbImages.Ref(row.PosterPath, MetadataImageKind.Poster));
    }

    /// <summary> Maps a <c>find/{id}</c> response. </summary>
    /// <param name="wire"> The response. </param>
    public static ExternalIdFindResult Find(TmdbFindWire wire) => new(
        (wire.MovieResults ?? []).Where(row => row.Id > 0 && row.Adult != true).Select(row => row.Id).Distinct().ToList(),
        (wire.TvResults ?? []).Where(row => row.Id > 0 && row.Adult != true).Select(row => row.Id).Distinct().ToList(),
        (wire.TvEpisodeResults ?? [])
            .Where(row => row.ShowId is > 0 && row.SeasonNumber >= 0 && row.EpisodeNumber >= 0)
            .Select(row => new MetadataEpisodeRef(row.ShowId!.Value, row.SeasonNumber, row.EpisodeNumber, row.Id is > 0 ? row.Id : null, Text(row.Name, MaxTitle)))
            .Distinct()
            .ToList());

    /******************************************************************
     *  Artwork, trailers, genres, keywords
     ******************************************************************/

    /// <summary>
    ///     Chooses poster, backdrop and logo.
    ///     <list type="bullet">
    ///         <item><b>Poster:</b> the details' <c>poster_path</c> (TMDB already picks it for the request language), else
    ///         the best image in the language order.</item>
    ///         <item><b>Backdrop:</b> the best textless backdrop (the title logo is drawn over it), else <c>backdrop_path</c>;
    ///         the best four textless backdrops are also listed (<see cref="MetadataArtwork.Backdrops"/>).</item>
    ///         <item><b>Logo:</b> PNG only — never SVG; metadata language, then textless, then English; best voted within
    ///         a language.</item>
    ///     </list>
    /// </summary>
    /// <param name="posterPath"> Details <c>poster_path</c>. </param>
    /// <param name="backdropPath"> Details <c>backdrop_path</c>. </param>
    /// <param name="images"> The <c>images</c> part. </param>
    /// <param name="language"> Request language. </param>
    public static MetadataArtwork Artwork(string? posterPath, string? backdropPath, TmdbImagesWire? images, string language)
    {
        var order = LanguageOrder(language);

        var poster = TmdbImages.Ref(posterPath, MetadataImageKind.Poster)
                     ?? Best(images?.Posters, MetadataImageKind.Poster, order);

        var textless = Ranked((images?.Backdrops ?? []).Where(image => string.IsNullOrEmpty(image.Language)).ToList(), MetadataImageKind.Backdrop)
                       .Take(ArtworkBackdropLimit).ToList();
        var backdrop = textless.FirstOrDefault()
                       ?? TmdbImages.Ref(backdropPath, MetadataImageKind.Backdrop)
                       ?? Best(images?.Backdrops, MetadataImageKind.Backdrop, order);

        var logo = Best(images?.Logos, MetadataImageKind.Logo, order);
        return new MetadataArtwork(poster, backdrop, logo) { Backdrops = textless.Count == 0 ? [] : textless };
    }

    /// <summary> Textless backdrops kept per title (<c>artwork.backdrops</c>). </summary>
    private const int ArtworkBackdropLimit = 4;

    /// <summary> Valid refs of <paramref name="images"/>, best voted first (then most votes, then widest). </summary>
    private static IEnumerable<MetadataImageRef> Ranked(IReadOnlyList<TmdbImageWire> images, MetadataImageKind kind)
        => images.Select(image => (image, reference: TmdbImages.Ref(image.FilePath, kind, image.Language, image.Width, image.Height)))
                 .Where(pair => pair.reference != null)
                 .OrderByDescending(pair => pair.image.VoteAverage ?? 0)
                 .ThenByDescending(pair => pair.image.VoteCount ?? 0)
                 .ThenByDescending(pair => pair.image.Width ?? 0)
                 .Select(pair => pair.reference!)
                 .DistinctBy(reference => reference.Path, StringComparer.Ordinal);

    /// <summary> Language preference for images: the metadata language, textless, then English. </summary>
    /// <param name="language"> Request language (<c>de-DE</c>). </param>
    public static IReadOnlyList<string?> LanguageOrder(string language)
    {
        var primary = PrimaryLanguage(language);
        return primary == "en" ? ["en", null] : [primary, null, "en"];
    }

    /// <summary> <c>de</c> for <c>de-DE</c>. </summary>
    /// <param name="language"> A language tag. </param>
    public static string PrimaryLanguage(string language)
    {
        var dash = language.IndexOf('-');
        return (dash < 0 ? language : language[..dash]).ToLowerInvariant();
    }

    private static MetadataImageRef? Best(IReadOnlyList<TmdbImageWire>? images, MetadataImageKind kind, IReadOnlyList<string?> languageOrder)
    {
        if (images == null || images.Count == 0) return null;
        for (var rank = 0; rank < languageOrder.Count; rank++)
        {
            var wanted = languageOrder[rank];
            var best = images
                .Where(image => string.Equals(string.IsNullOrEmpty(image.Language) ? null : image.Language.ToLowerInvariant(), wanted, StringComparison.Ordinal))
                .Select(image => (image, reference: TmdbImages.Ref(image.FilePath, kind, image.Language, image.Width, image.Height)))
                .Where(pair => pair.reference != null)
                .OrderByDescending(pair => pair.image.VoteAverage ?? 0)
                .ThenByDescending(pair => pair.image.VoteCount ?? 0)
                .ThenByDescending(pair => pair.image.Width ?? 0)
                .Select(pair => pair.reference)
                .FirstOrDefault();
            if (best != null) return best;
        }
        return null;
    }

    /// <summary>
    ///     YouTube trailers and teasers with valid keys: official first, trailers before teasers, the metadata
    ///     language before English before others, newest first; at most <see cref="MetadataLimits.MaxTrailers"/>.
    /// </summary>
    /// <param name="videos"> The <c>videos.results</c>. </param>
    /// <param name="language"> Request language. </param>
    public static IReadOnlyList<MetadataTrailer> Trailers(List<TmdbVideoWire>? videos, string language)
    {
        var primary = PrimaryLanguage(language);
        return (videos ?? [])
            .Where(video => string.Equals(video.Site, "YouTube", StringComparison.Ordinal)
                            && video.Type is "Trailer" or "Teaser"
                            && TmdbImages.IsValidYouTubeKey(video.Key))
            .OrderByDescending(video => video.Official == true)
            .ThenBy(video => video.Type == "Trailer" ? 0 : 1)
            .ThenBy(video => string.Equals(video.Language, primary, StringComparison.OrdinalIgnoreCase) ? 0
                           : string.Equals(video.Language, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenByDescending(video => video.PublishedAt ?? "", StringComparer.Ordinal)
            .DistinctBy(video => video.Key)
            .Take(MetadataLimits.MaxTrailers)
            .Select(video => new MetadataTrailer(Text(video.Name, MaxName) ?? "Trailer", "YouTube", video.Key!))
            .ToList();
    }

    private static IReadOnlyList<MetadataGenre> Genres(List<TmdbNamedWire>? genres)
        => (genres ?? [])
           .Select(genre => (genre.Id, name: Text(genre.Name, 80)))
           .Where(genre => genre.name != null)
           .DistinctBy(genre => genre.name, StringComparer.OrdinalIgnoreCase)
           .Take(MetadataLimits.MaxGenres)
           .Select(genre => new MetadataGenre(genre.Id > 0 ? genre.Id : null, genre.name!))
           .ToList();

    private static IReadOnlyList<MetadataKeyword> Keywords(List<TmdbNamedWire>? keywords)
        => (keywords ?? [])
           .Where(keyword => keyword.Id > 0 && Text(keyword.Name, MaxShortText) != null)
           .DistinctBy(keyword => keyword.Id)
           .Take(MetadataLimits.MaxKeywords)
           .Select(keyword => new MetadataKeyword(keyword.Id, Text(keyword.Name, MaxShortText)!))
           .ToList();

    /******************************************************************
     *  Value helpers
     ******************************************************************/

    /// <summary> Trimmed text capped at <paramref name="max"/> characters; <see langword="null"/> when blank. </summary>
    /// <param name="value"> Raw text. </param>
    /// <param name="max"> Maximum length. </param>
    public static string? Text(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    /// <summary> Parses a TMDB <c>yyyy-MM-dd</c> date; <see langword="null"/> when blank or implausible. </summary>
    /// <param name="value"> Raw date. </param>
    public static DateOnly? Date(string? value)
        => DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
           && date.Year is >= 1850 and <= 2200
            ? date
            : null;

    private static double? Rating(double? average, int? votes)
        => votes is > 0 && average is { } value && double.IsFinite(value) && value is > 0 and <= 10 ? Math.Round(value, 1) : null;

    /// <summary> The vote count behind <see cref="Rating"/> (null exactly when the rating is). </summary>
    private static int? Votes(double? average, int? votes) => Rating(average, votes) != null ? votes : null;

    private static string? ImdbId(string? value)
    {
        var text = Text(value, 20);
        return text != null && text.StartsWith("tt", StringComparison.Ordinal) && text.Length > 2 && text[2..].All(char.IsAsciiDigit) ? text : null;
    }

    private static IEnumerable<string> Named(List<TmdbNamedWire>? rows)
        => (rows ?? []).Select(row => Text(row.Name, MaxName)).Where(name => name != null)!;

    private static bool IsSupportedCountry(string? country)
        => country != null && MediaServerSettings.SupportedRatingCountries.Contains(country.Trim().ToUpperInvariant());

    /// <summary> <c>Director</c>/<c>Writer</c>/<c>Screenplay</c>/<c>Creator</c> in canonical casing, else <see langword="null"/>. </summary>
    private static string? CanonicalJob(string? job)
        => MetadataLimits.CrewJobs.FirstOrDefault(kept => string.Equals(kept, job?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static int JobRank(string job) => job switch
    {
        "Creator"    => 0,
        "Director"   => 1,
        "Screenplay" => 2,
        _            => 3,
    };
}
