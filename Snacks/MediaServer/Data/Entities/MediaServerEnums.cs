namespace Snacks.MediaServer.Data;

/******************************************************************
 *  Enumerations stored in mediaserver.db
 *
 *  Every enum is persisted as its lower-cased member name (see
 *  LowercaseEnumConverter), never as an ordinal: partial-index filters,
 *  FTS triggers and ad-hoc SQL can name values ('season', 'episode'),
 *  and reordering members can never silently change stored meaning.
 ******************************************************************/

/// <summary> What a library contains. Stored as <c>video</c> / <c>music</c>. </summary>
public enum LibraryKind
{
    /// <summary> Movies and TV shows. </summary>
    Video,

    /// <summary> Artists, albums and tracks. </summary>
    Music,
}

/// <summary> Physical kind of a <see cref="LibraryFile"/>. Stored as <c>video</c> / <c>audio</c>. </summary>
public enum LibraryFileKind
{
    /// <summary> A file with a playable video stream. </summary>
    Video,

    /// <summary> An audio-only file (music track). </summary>
    Audio,
}

/// <summary> High-dynamic-range format of a video stream. Stored lower-case (e.g. <c>hdr10plus</c>). </summary>
public enum HdrFormat
{
    /// <summary> SDR or unknown. </summary>
    None,

    /// <summary> HDR10 (PQ, static metadata). </summary>
    Hdr10,

    /// <summary> HDR10+ (PQ, dynamic metadata). </summary>
    Hdr10Plus,

    /// <summary> Hybrid log-gamma. </summary>
    Hlg,

    /// <summary> Dolby Vision (profile in <see cref="LibraryFile.DolbyVisionProfile"/>). </summary>
    DolbyVision,
}

/// <summary> Node type in the unified catalog hierarchy. Stored lower-case (e.g. <c>episode</c>). </summary>
public enum CatalogItemType
{
    /// <summary> A movie (leaf; has files). </summary>
    Movie,

    /// <summary> A TV show (root of seasons). </summary>
    Show,

    /// <summary> A season (child of a show). </summary>
    Season,

    /// <summary> An episode (leaf; parent = season, grandparent = show). </summary>
    Episode,

    /// <summary> A music artist (root of albums). </summary>
    Artist,

    /// <summary> An album (child of its album artist). </summary>
    Album,

    /// <summary> A track (leaf; parent = album, grandparent = album artist). </summary>
    Track,
}

/// <summary> How a catalog item's metadata was obtained. Stored lower-case. </summary>
public enum MatchState
{
    /// <summary> No provider match yet (retried with backoff). </summary>
    Unmatched,

    /// <summary> Matched automatically to a provider id. </summary>
    Matched,

    /// <summary> Matched by an administrator (implies <see cref="CatalogItem.MatchLocked"/>). </summary>
    Manual,

    /// <summary> Metadata comes from local tags/files only (music, home videos). </summary>
    Local,
}

/// <summary> Why the matcher could not match or refresh an item (<see cref="CatalogItem.MatchIssue"/>). Stored lower-case. </summary>
public enum MatchIssue
{
    /// <summary> No problem recorded. </summary>
    None,

    /// <summary> The provider has no title with this name and year. </summary>
    NotFound,

    /// <summary> Several provider titles match equally well; an administrator must choose (never guessed). </summary>
    Ambiguous,

    /// <summary> A movie without a year in its folder or file name (movies are only matched with a year). </summary>
    NeedsYear,

    /// <summary> The provider no longer has the id this item was matched or tagged with. </summary>
    Gone,

    /// <summary> The provider refused the request or returned something unusable (retried with backoff). </summary>
    ProviderError,
}

/// <summary> Which certification ladder <see cref="CatalogItem.RatingRank"/> belongs to. Stored lower-case. </summary>
public enum RatingSystem
{
    /// <summary> Not rated by any ladder (music, unrated content). </summary>
    None,

    /// <summary> Movie certifications (G … NC-17 and equivalents). </summary>
    Movie,

    /// <summary> TV certifications (TV-Y … TV-MA and equivalents). </summary>
    Tv,
}

/// <summary> Kind of a <see cref="Credit"/>. Stored lower-case. </summary>
public enum CreditKind
{
    /// <summary> On-screen role (<see cref="Credit.Character"/>). </summary>
    Cast,

    /// <summary> Crew role (<see cref="Credit.Job"/>, e.g. Director). </summary>
    Crew,
}

/// <summary> How a playback was delivered. Stored lower-case (<c>directplay</c>, …). </summary>
public enum PlayMethod
{
    /// <summary> Original file served with Range requests. </summary>
    DirectPlay,

    /// <summary> Video copied (remuxed) into HLS, audio copied or transcoded. </summary>
    DirectStream,

    /// <summary> Video transcoded. </summary>
    Transcode,
}
