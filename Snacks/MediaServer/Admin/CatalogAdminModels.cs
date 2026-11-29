using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Admin;

/******************************************************************
 *  Catalog & matching page — requests
 ******************************************************************/

/// <summary> Body of <c>POST /api/media-server/catalog/items/{id}/match</c>. </summary>
public sealed class CatalogMatchRequest
{
    /// <summary> The TMDB movie or show id to bind the title to. </summary>
    public int? TmdbId { get; set; }

    /// <summary> Artists and albums: the MusicBrainz artist, release group or release (id or musicbrainz.org link) to bind it to. </summary>
    public string? MusicBrainzId { get; set; }
}

/// <summary>
///     Body of <c>POST /api/media-server/catalog/items/{id}/split</c> (<c>{id}</c> = the movie, episode or track the file is
///     linked to now). Movies: <c>tmdbId</c>, or <c>title</c> + optional <c>year</c> for a title of its own. Episodes:
///     <c>season</c> + <c>episode</c> in the same show. Tracks: <c>title</c> of a separate track at the same position.
/// </summary>
public sealed class CatalogSplitRequest
{
    /// <summary> The file (version) to move. </summary>
    public int? FileId { get; set; }

    /// <summary> Movies: the TMDB movie the file really is. </summary>
    public int? TmdbId { get; set; }

    /// <summary> Movies and tracks: the title of the separate item. </summary>
    public string? Title { get; set; }

    /// <summary> Movies: the year of the separate title. </summary>
    public int? Year { get; set; }

    /// <summary> Episodes: the season the file really belongs to. </summary>
    public int? Season { get; set; }

    /// <summary> Episodes: the episode number the file really is. </summary>
    public int? Episode { get; set; }
}

/// <summary> Body of <c>PUT /api/media-server/catalog/items/{id}/lock</c>. </summary>
public sealed class CatalogLockRequest
{
    /// <summary> <see langword="true"/> = the matcher never changes this title; <see langword="false"/> = automatic again. </summary>
    public bool? Locked { get; set; }
}

/******************************************************************
 *  Responses
 ******************************************************************/

/// <summary> Counts of one title's children on the Catalog page. </summary>
/// <param name="Children"> Seasons (show), tracks (album), albums (artist). </param>
/// <param name="Episodes"> Episodes (show). </param>
/// <param name="UnmatchedEpisodes"> Episodes TMDB has no data for yet (show). </param>
/// <param name="Files"> Linked files (movie, track). </param>
public sealed record CatalogEntryCounts(int Children, int Episodes, int UnmatchedEpisodes, int Files);

/// <summary> A root (movie, show, album, artist) on the Catalog page. </summary>
public sealed record CatalogEntryView
{
    /// <summary> Item id. </summary>
    public required int Id { get; init; }

    /// <summary> <c>movie</c>, <c>show</c>, <c>album</c> or <c>artist</c>. </summary>
    public required string Type { get; init; }

    /// <summary> Display title. </summary>
    public required string Title { get; init; }

    /// <summary> Original title (matched titles). </summary>
    public string? OriginalTitle { get; init; }

    /// <summary> Year. </summary>
    public int? Year { get; init; }

    /// <summary> Album artist (albums). </summary>
    public string? Artist { get; init; }

    /// <summary> <c>unmatched</c>, <c>matched</c>, <c>manual</c> or <c>local</c>. </summary>
    public required string MatchState { get; init; }

    /// <summary> Whether the matcher leaves this title alone. </summary>
    public bool Locked { get; init; }

    /// <summary> <c>notfound</c>, <c>ambiguous</c>, <c>needsyear</c>, <c>gone</c>, <c>providererror</c>, or <see langword="null"/>. </summary>
    public string? Issue { get; init; }

    /// <summary> Why it is not matched, as one sentence. </summary>
    public string? Note { get; init; }

    /// <summary> Unsuccessful automatic attempts. </summary>
    public int Attempts { get; init; }

    /// <summary> UTC time of the next automatic attempt (unmatched) or refresh (matched). </summary>
    public DateTime? NextAttemptAt { get; init; }

    /// <summary> TMDB id. </summary>
    public int? TmdbId { get; init; }

    /// <summary> IMDb id. </summary>
    public string? ImdbId { get; init; }

    /// <summary> TVDB id. </summary>
    public int? TvdbId { get; init; }

    /// <summary> Artists and albums: the MusicBrainz artist id, or the album's release-group id (matched, or from the tags). </summary>
    public string? MusicBrainzId { get; init; }

    /// <summary> Artwork key of the poster (album cover) for <c>/api/media-server/artwork/{key}?w=</c>. </summary>
    public string? PosterKey { get; init; }

    /// <summary> At least one file is available. </summary>
    public bool Available { get; init; }

    /// <summary> UTC time the title was added. </summary>
    public DateTime AddedAt { get; init; }

    /// <summary> UTC time the metadata was last written from the provider. </summary>
    public DateTime? RefreshedAt { get; init; }

    /// <summary> Libraries the title is available in. </summary>
    public IReadOnlyList<int> Libraries { get; init; } = [];

    /// <summary> Children and files. </summary>
    public required CatalogEntryCounts Counts { get; init; }
}

/// <summary> A file (version) of a leaf on the Catalog page. </summary>
/// <param name="Id"> File id (the <c>fileId</c> of a split). </param>
/// <param name="Path"> Full path. </param>
/// <param name="FileName"> File name. </param>
/// <param name="SizeBytes"> Size. </param>
/// <param name="Width"> Video width. </param>
/// <param name="Height"> Video height. </param>
/// <param name="VideoCodec"> Video codec. </param>
/// <param name="Edition"> Edition (<c>Director's Cut</c>). </param>
/// <param name="DurationSeconds"> Duration. </param>
/// <param name="Available"> Not missing. </param>
public sealed record CatalogFileView(int Id, string Path, string FileName, long SizeBytes, int? Width, int? Height, string? VideoCodec, string? Edition,
                                     double? DurationSeconds, bool Available);

/// <summary> A leaf (episode, track) with its files on the Catalog page. </summary>
/// <param name="Id"> Item id. </param>
/// <param name="Index"> Episode / track number. </param>
/// <param name="ParentIndex"> Season / disc number. </param>
/// <param name="Title"> Title. </param>
/// <param name="MatchState"> Match state (lower-case). </param>
/// <param name="Note"> Why TMDB has no data for it, if so. </param>
/// <param name="ThumbKey"> Still (episodes). </param>
/// <param name="Files"> Linked files. </param>
public sealed record CatalogLeafView(int Id, int? Index, int? ParentIndex, string Title, string MatchState, string? Note, string? ThumbKey,
                                     IReadOnlyList<CatalogFileView> Files);

/// <summary> A season with its episodes on the Catalog page. </summary>
/// <param name="Id"> Season id. </param>
/// <param name="Index"> Season number (0 = specials). </param>
/// <param name="Title"> Title. </param>
/// <param name="Episodes"> Episodes in order. </param>
public sealed record CatalogSeasonView(int Id, int? Index, string Title, IReadOnlyList<CatalogLeafView> Episodes);

/// <summary> One title with what a fix or split needs. </summary>
public sealed record CatalogItemDetailView
{
    /// <summary> The title. </summary>
    public required CatalogEntryView Item { get; init; }

    /// <summary> Overview. </summary>
    public string? Overview { get; init; }

    /// <summary> Backdrop key. </summary>
    public string? BackdropKey { get; init; }

    /// <summary> Logo key. </summary>
    public string? LogoKey { get; init; }

    /// <summary> <c>{background, accent}</c> as stored. </summary>
    public string? ColorsJson { get; init; }

    /// <summary> Certification. </summary>
    public string? ContentRating { get; init; }

    /// <summary> Movies: its files (versions). </summary>
    public IReadOnlyList<CatalogFileView> Files { get; init; } = [];

    /// <summary> Shows: seasons with episodes and files. </summary>
    public IReadOnlyList<CatalogSeasonView> Seasons { get; init; } = [];

    /// <summary> Albums: tracks with files. </summary>
    public IReadOnlyList<CatalogLeafView> Tracks { get; init; } = [];
}

/// <summary> Wire helpers for the Catalog page. </summary>
public static class CatalogAdminViews
{
    /// <summary> Lower-case wire name of an enum value. </summary>
    public static string Name<TEnum>(TEnum value) where TEnum : struct, Enum => value.ToString().ToLowerInvariant();

    /// <summary> The matcher's in-memory state as pushed and returned (<c>MediaServerCatalogStatus</c>). </summary>
    /// <param name="snapshot"> The snapshot. </param>
    public static object Matcher(CatalogMatchSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new
        {
            state         = Name(snapshot.State),
            providerState = Name(snapshot.ProviderState),
            provider      = snapshot.Provider,
            demoMode      = snapshot.DemoMode,
            message       = snapshot.Message,
            startedAt     = LibraryAdminViews.Utc(snapshot.StartedAt),
            current       = snapshot.Current,
            processed     = snapshot.Processed,
            written       = snapshot.Written,
            notMatched    = snapshot.NotMatched,
            retryAt       = LibraryAdminViews.Utc(snapshot.RetryAt),
            lastPassAt    = LibraryAdminViews.Utc(snapshot.LastPassAt),
        };
    }

    /// <summary> Parses a <c>type</c> filter (<c>movie,show</c> by default). </summary>
    /// <param name="value"> Comma list of <c>movie</c>, <c>show</c>, <c>album</c>, <c>artist</c>. </param>
    /// <param name="types"> The types. </param>
    public static bool TryParseTypes(string? value, out List<CatalogItemType> types)
    {
        types = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            types.AddRange([CatalogItemType.Movie, CatalogItemType.Show]);
            return true;
        }
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            CatalogItemType? type = part.ToLowerInvariant() switch
            {
                "movie"  => CatalogItemType.Movie,
                "show"   => CatalogItemType.Show,
                "album"  => CatalogItemType.Album,
                "artist" => CatalogItemType.Artist,
                _        => null,
            };
            if (type == null) return false;
            if (!types.Contains(type.Value)) types.Add(type.Value);
        }
        return types.Count > 0;
    }
}
