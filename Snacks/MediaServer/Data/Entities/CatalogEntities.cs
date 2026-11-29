namespace Snacks.MediaServer.Data;

/// <summary>
///     One node of the unified, title-centric catalog (movie, show, season, episode, artist,
///     album, track). <see cref="Id"/> is the identity: watch state, My List and metadata attach
///     to it, files link to leaves through <see cref="CatalogItemFile"/>, and merges leave a
///     <see cref="CatalogItemAlias"/> behind. The denormalized columns (<see cref="RatingRank"/>,
///     <see cref="IsAvailable"/>, <see cref="LeafCount"/>, <see cref="LastLeafAddedAt"/>,
///     <see cref="DefaultFileId"/>, <see cref="DurationSeconds"/>, <see cref="BadgesMask"/>) are
///     maintained by the scanner/matcher so browse queries never fan out into files.
/// </summary>
public sealed class CatalogItem
{
    /// <summary> Primary key and title identity (never reused: AUTOINCREMENT). </summary>
    public int Id { get; set; }

    /// <summary> Node type. </summary>
    public CatalogItemType Type { get; set; }

    /// <summary> Parent node (season → show, episode → season, album → artist, track → album). Restrict. </summary>
    public int? ParentId { get; set; }

    /// <summary> Grandparent node (episode → show, track → album artist). Restrict. </summary>
    public int? GrandparentId { get; set; }

    /// <summary> Episode number / season number / track number. </summary>
    public int? Index { get; set; }

    /// <summary> Season number for episodes, disc number for tracks. </summary>
    public int? ParentIndex { get; set; }

    /// <summary> Display title. </summary>
    public string Title { get; set; } = "";

    /// <summary> Sort title (articles moved, lower-cased). </summary>
    public string SortTitle { get; set; } = "";

    /// <summary> Normalized title used for matching and track tiebreaks. </summary>
    public string NormalizedTitle { get; set; } = "";

    /// <summary> Original-language title. </summary>
    public string? OriginalTitle { get; set; }

    /// <summary> Display performer for tracks (may differ from the album artist). </summary>
    public string? ArtistName { get; set; }

    /// <summary> Tagline. </summary>
    public string? Tagline { get; set; }

    /// <summary> Overview / synopsis. </summary>
    public string? Overview { get; set; }

    /// <summary> Release year (first-air year for shows). </summary>
    public int? Year { get; set; }

    /// <summary> Release / air date. </summary>
    public DateOnly? ReleaseDate { get; set; }

    /// <summary> Shows: the provider's last air date (TMDB <c>last_air_date</c>; an ended show's end year). </summary>
    public DateOnly? LastAirDate { get; set; }

    /// <summary> Runtime in minutes from metadata. </summary>
    public int? RuntimeMinutes { get; set; }

    /// <summary> Certification string as published (e.g. <c>PG-13</c>, <c>TV-MA</c>). </summary>
    public string? ContentRating { get; set; }

    /// <summary> ISO 3166-1 country of <see cref="ContentRating"/>. </summary>
    public string? RatingCountry { get; set; }

    /// <summary> Ladder that <see cref="RatingRank"/> belongs to. </summary>
    public RatingSystem RatingSystem { get; set; }

    /// <summary>
    ///     Numeric rank of the certification on its ladder (seasons/episodes inherit the show's);
    ///     <see langword="null"/> = unrated. Compared against player limits in SQL.
    /// </summary>
    public int? RatingRank { get; set; }

    /// <summary> Community rating (0–10). </summary>
    public double? CommunityRating { get; set; }

    /// <summary> Votes behind <see cref="CommunityRating"/> (TMDB <c>vote_count</c>). </summary>
    public int? CommunityRatingVotes { get; set; }

    /// <summary> Show status from the provider (e.g. <c>Returning Series</c>, <c>Ended</c>). </summary>
    public string? Status { get; set; }

    /// <summary> Primary studio / network / label. </summary>
    public string? Studio { get; set; }

    /// <summary> TMDB id (movies, shows, seasons, episodes). </summary>
    public int? TmdbId { get; set; }

    /// <summary> IMDb id (<c>tt…</c>). </summary>
    public string? ImdbId { get; set; }

    /// <summary> TVDB id. </summary>
    public int? TvdbId { get; set; }

    /// <summary> MusicBrainz id (artist, release or recording). </summary>
    public string? MusicBrainzId { get; set; }

    /// <summary>
    ///     Artists and albums: the MusicBrainz id online music metadata is fetched by — the artist id of an artist, the
    ///     release-group id of an album — from the tags or found by the music matcher. Never part of the identity: nothing
    ///     is re-keyed or merged by it (<see cref="MusicBrainzId"/> is the tagged id that is).
    /// </summary>
    public string? MusicBrainzMatchId { get; set; }

    /// <summary> TMDB collection id (<c>belongs_to_collection</c>), stored for future collections UI. </summary>
    public int? CollectionTmdbId { get; set; }

    /// <summary> Artwork-store key (SHA-256 hex) of the poster. </summary>
    public string? PosterKey { get; set; }

    /// <summary> Artwork-store key of the backdrop. </summary>
    public string? BackdropKey { get; set; }

    /// <summary> Artwork-store key of the title logo. </summary>
    public string? LogoKey { get; set; }

    /// <summary> Artwork-store key of the thumbnail (episode still, album cover). </summary>
    public string? ThumbKey { get; set; }

    /// <summary> <c>{background, accent}</c> colors computed at artwork ingest. </summary>
    public string? ColorsJson { get; set; }

    /// <summary>
    ///     What artwork ingest measured for the four images above (<see cref="Catalog.Artwork.ArtworkMeta"/>): each original's
    ///     display size and the logo's tone, written together with the keys.
    /// </summary>
    public string? ArtworkMetaJson { get; set; }

    /// <summary>
    ///     Textless backdrops (no burned-in title; best first, at most four) as <c>[{"key","w","h"}]</c>
    ///     (<see cref="Catalog.Artwork.ArtworkBackdrops"/>); <see langword="null"/> when the provider knows none.
    /// </summary>
    public string? BackdropsJson { get; set; }

    /// <summary> JSON array of trailers (<c>{name, site, key}</c>). </summary>
    public string? TrailersJson { get; set; }

    /// <summary>
    ///     Movie/show roots: the provider's certification per supported rating country (<c>{"US":"PG-13","GB":"12A"}</c>),
    ///     so the rating is resolved again locally when the rating country changes. <see langword="null"/> elsewhere.
    /// </summary>
    public string? CertificationsJson { get; set; }

    /// <summary>
    ///     Artists and albums: where fetched text and pictures came from and the credit their licence asks for, as
    ///     <c>{"overview":{"source","url","license"},"poster":{"source","url","license","author"}}</c>
    ///     (<see cref="Catalog.Music.MusicCredits"/>); <see langword="null"/> when nothing needs a credit.
    /// </summary>
    public string? CreditsJson { get; set; }

    /// <summary> Movie/show roots: the language (<c>de-DE</c>) their text was last fetched in; a different setting makes them due. </summary>
    public string? MetadataLanguage { get; set; }

    /// <summary> How the metadata was obtained. </summary>
    public MatchState MatchState { get; set; }

    /// <summary> Whether the matcher must never re-key this item (manual matches are locked). </summary>
    public bool MatchLocked { get; set; }

    /// <summary> Failed automatic match attempts (drives retry backoff). </summary>
    public int MatchAttempts { get; set; }

    /// <summary>
    ///     UTC time the matcher looks at this item next: the next automatic match attempt while
    ///     <see cref="MatchState.Unmatched"/> (backoff), the next scheduled metadata refresh once matched
    ///     (weekly for continuing shows, monthly otherwise); <see langword="null"/> = due now (unmatched) / not
    ///     scheduled (local items).
    /// </summary>
    public DateTime? NextMatchAttemptAt { get; set; }

    /// <summary> Why the last automatic match or refresh did not succeed (admin Catalog page); <see cref="MatchIssue.None"/> otherwise. </summary>
    public MatchIssue MatchIssue { get; set; }

    /// <summary> Detail sentence for <see cref="MatchIssue"/> (e.g. the competing titles of an ambiguous search). Never holds credentials. </summary>
    public string? MatchNote { get; set; }

    /// <summary>
    ///     Mutable lookup key for roots (<c>movie:tmdb:603</c>, <c>show:local:&lt;sha1&gt;</c>, …);
    ///     <see langword="null"/> on children. Unique where set.
    /// </summary>
    public string? IdentityKey { get; set; }

    /// <summary> Whether at least one available file backs this item or a descendant. </summary>
    public bool IsAvailable { get; set; }

    /// <summary> Number of available leaves under this item (1 for an available leaf). </summary>
    public int LeafCount { get; set; }

    /// <summary> UTC time the newest leaf under this item was added ("new episodes" ordering). </summary>
    public DateTime? LastLeafAddedAt { get; set; }

    /// <summary> Best available version of a leaf (resolution, then HDR, then bitrate). SET NULL. </summary>
    public int? DefaultFileId { get; set; }

    /// <summary> Duration of the default version in seconds. </summary>
    public double? DurationSeconds { get; set; }

    /// <summary> Bit mask of the best version's badges (4K, HDR10, Atmos …). </summary>
    public int BadgesMask { get; set; }

    /// <summary> UTC time the item was created. </summary>
    public DateTime AddedAt { get; set; }

    /// <summary> UTC time of the last change to this row. </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary> UTC time metadata was last refreshed from the provider. </summary>
    public DateTime? MetadataRefreshedAt { get; set; }
}

/// <summary>
///     Link between a leaf item and a file. Several rows for one item = versions; several items
///     for one file = a multi-episode file. Cascades from both sides.
/// </summary>
public sealed class CatalogItemFile
{
    /// <summary> The leaf item (cascade). </summary>
    public int CatalogItemId { get; set; }

    /// <summary> The file (cascade). </summary>
    public int LibraryFileId { get; set; }
}

/// <summary>
///     Which libraries an item (and each of its ancestors) is available in. Maintained by the
///     scanner; serves library filters, per-profile library access, availability and counts.
/// </summary>
public sealed class CatalogItemLibrary
{
    /// <summary> The library (cascade). </summary>
    public int LibraryId { get; set; }

    /// <summary> The item (cascade). </summary>
    public int CatalogItemId { get; set; }
}

/// <summary> Forwarding entry written by a merge: requests for <see cref="OldId"/> resolve to <see cref="NewId"/>. </summary>
public sealed class CatalogItemAlias
{
    /// <summary> The merged-away (deleted) item id. Primary key. </summary>
    public int OldId { get; set; }

    /// <summary>
    ///     The surviving item (Restrict: merges re-point existing aliases before deleting a source,
    ///     and purge removes the aliases of items it deletes, so nothing is dropped silently).
    /// </summary>
    public int NewId { get; set; }
}

/// <summary> A genre name. </summary>
public sealed class Genre
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> Display name; unique. </summary>
    public string Name { get; set; } = "";
}

/// <summary> Genre assignment (cascade from both sides). </summary>
public sealed class ItemGenre
{
    /// <summary> The genre. </summary>
    public int GenreId { get; set; }

    /// <summary> The item. </summary>
    public int CatalogItemId { get; set; }
}

/// <summary> A provider keyword (used for "more like this"). </summary>
public sealed class Keyword
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> TMDB keyword id; unique where set. </summary>
    public int? TmdbId { get; set; }

    /// <summary> Keyword text. </summary>
    public string Name { get; set; } = "";
}

/// <summary> Keyword assignment (cascade from both sides). </summary>
public sealed class ItemKeyword
{
    /// <summary> The keyword. </summary>
    public int KeywordId { get; set; }

    /// <summary> The item. </summary>
    public int CatalogItemId { get; set; }
}

/// <summary> A cast or crew member. </summary>
public sealed class Person
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> TMDB person id; unique where set. </summary>
    public int? TmdbId { get; set; }

    /// <summary> Display name. </summary>
    public string Name { get; set; } = "";

    /// <summary> Artwork-store key of the profile picture. </summary>
    public string? ProfileKey { get; set; }
}

/// <summary>
///     A person's role on a movie or show. Surrogate key so one person can hold several jobs or
///     characters on the same item.
/// </summary>
public sealed class Credit
{
    /// <summary> Primary key. </summary>
    public int Id { get; set; }

    /// <summary> The movie or show (cascade). </summary>
    public int CatalogItemId { get; set; }

    /// <summary> The person (cascade). </summary>
    public int PersonId { get; set; }

    /// <summary> Cast or crew. </summary>
    public CreditKind Kind { get; set; }

    /// <summary> Character name for cast credits. </summary>
    public string? Character { get; set; }

    /// <summary> Job for crew credits (e.g. <c>Director</c>). </summary>
    public string? Job { get; set; }

    /// <summary> Billing order. </summary>
    public int Order { get; set; }
}

/// <summary> Performer link from a track to an artist item (features, compilations). Cascade from both. </summary>
public sealed class TrackArtist
{
    /// <summary> The track item. </summary>
    public int TrackId { get; set; }

    /// <summary> The artist item. </summary>
    public int ArtistId { get; set; }
}
