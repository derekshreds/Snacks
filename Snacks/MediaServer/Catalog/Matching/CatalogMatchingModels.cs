using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;

namespace Snacks.MediaServer.Catalog.Matching;

/******************************************************************
 *  Matching & refresh — options, work items, plans and outcomes
 *
 *  A pass reads its work (read-only, no gate), resolves and fetches
 *  everything over the network into immutable plans (no gate), then
 *  writes the plans of one batch in ONE short gated transaction.
 ******************************************************************/

/// <summary> Tunables of the matcher (singleton; tests shorten them). </summary>
public sealed class CatalogMatchingOptions
{
    /// <summary> Items written per gated transaction (8). </summary>
    public int BatchSize { get; set; } = 8;

    /// <summary> Items resolved and fetched at once (4); request throughput is bounded by the provider's limiter. </summary>
    public int Parallelism { get; set; } = 4;

    /// <summary> First pass after the media server starts (15 s, so the first scan's batches come first). </summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary> Idle re-check interval (1 min): new work, due refreshes and expired backoffs. </summary>
    public TimeSpan IdleTick { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary> Wait after a library change before the next pass (2 s; scans publish per batch). </summary>
    public TimeSpan WakeDebounce { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary> Refresh interval of continuing shows (7 days). </summary>
    public TimeSpan ContinuingRefresh { get; set; } = TimeSpan.FromDays(7);

    /// <summary> Refresh interval of movies and ended shows (30 days). </summary>
    public TimeSpan SettledRefresh { get; set; } = TimeSpan.FromDays(30);

    /// <summary> First delay after a transient provider failure (2 min; doubles per consecutive failure). </summary>
    public TimeSpan TransientBase { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary> Longest delay after transient failures (1 h). </summary>
    public TimeSpan TransientMax { get; set; } = TimeSpan.FromHours(1);

    /// <summary> Pause after the provider rejected the credentials (10 min, or until an admin action wakes the worker). </summary>
    public TimeSpan CredentialsPause { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Sonarr/Radarr catalogs older than this are refreshed before a pass that needs them (60 min — the refresh worker's
    ///     own interval, so a long import never pulls the whole Radarr list more than once an hour). Only passes with an
    ///     unmatched title that has no TMDB id yet, or with new episodes (Sonarr numbering), need them.
    /// </summary>
    public TimeSpan ArrMaxAge { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary> Longest wait for that refresh (30 s); a slow Sonarr/Radarr is left to finish in the background and the cached catalog is used. </summary>
    public TimeSpan ArrRefreshWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary> Spread of scheduled refreshes around their interval (±10 %, fixed per item), so a library imported at once does not fall due at once. </summary>
    public double RefreshJitter { get; set; } = 0.10;

    /// <summary>
    ///     Backoff after an unsuccessful automatic attempt (no confident match, an id the provider lost, a refused
    ///     request): 1 h, 6 h, 1 day, 3 days, 7 days, then 30 days.
    /// </summary>
    public static IReadOnlyList<TimeSpan> UnmatchedBackoff { get; } =
    [
        TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(7), TimeSpan.FromDays(30),
    ];

    /// <summary> The delay after the <paramref name="attempts"/>-th unsuccessful attempt (1-based). </summary>
    /// <param name="attempts"> Attempts so far, including this one. </param>
    public static TimeSpan BackoffFor(int attempts)
        => UnmatchedBackoff[Math.Clamp(attempts, 1, UnmatchedBackoff.Count) - 1];

    /// <summary>
    ///     <paramref name="interval"/> stretched or shortened by up to <see cref="RefreshJitter"/>, by an amount fixed per
    ///     <paramref name="itemId"/> (deterministic, so tests and restarts see the same schedule).
    /// </summary>
    /// <param name="interval"> The nominal refresh interval. </param>
    /// <param name="itemId"> The item. </param>
    public TimeSpan Jittered(TimeSpan interval, int itemId)
    {
        var spread = Math.Clamp(RefreshJitter, 0, 0.5);
        if (spread == 0) return interval;
        var unit = (uint)itemId * 2654435761u % 2001u / 1000.0 - 1.0;   // -1 … +1, fixed per id (Knuth's multiplicative hash)
        return TimeSpan.FromTicks((long)(interval.Ticks * (1 + spread * unit)));
    }
}

/// <summary> Why an item is being processed. </summary>
public enum MatchWorkKind
{
    /// <summary> An unmatched root: find its provider id, then fetch and write everything. </summary>
    Match,

    /// <summary> A matched root whose refresh is due (or an admin Refresh): fetch by its id and rewrite. </summary>
    Refresh,

    /// <summary> New episodes under a matched show: fetch only their seasons and write only the seasons and episodes. </summary>
    Episodes,
}

/// <summary>
///     One item a pass works on, as read (no gate) when the pass started. The write re-checks <see cref="IdentityKey"/>,
///     <see cref="State"/> and the lock under the gate, so an admin change made while the network work ran wins.
/// </summary>
/// <param name="ItemId"> The root (movie or show). </param>
/// <param name="Type"> Movie or show. </param>
/// <param name="IdentityKey"> Its identity key when read. </param>
/// <param name="Title"> Local title (the search input while unmatched). </param>
/// <param name="Year"> Local year. </param>
/// <param name="TmdbId"> Known TMDB id (hint or match). </param>
/// <param name="ImdbId"> Known IMDb id. </param>
/// <param name="TvdbId"> Known TVDB id. </param>
/// <param name="State"> Match state when read. </param>
/// <param name="Locked"> <c>MatchLocked</c> when read. </param>
/// <param name="Attempts"> <c>MatchAttempts</c> when read. </param>
/// <param name="Kind"> What to do. </param>
public sealed record MatchWork(
    int ItemId, CatalogItemType Type, string IdentityKey, string Title, int? Year, int? TmdbId, string? ImdbId, int? TvdbId,
    MatchState State, bool Locked, int Attempts, MatchWorkKind Kind)
{
    /// <summary> Skip the provider's response cache (admin Refresh / Fix match / Refresh all). </summary>
    public bool BypassCache { get; init; }

    /// <summary>
    ///     Download every image again instead of reusing the artwork store's record of what a provider image produced
    ///     (admin Refresh / Fix match only: a TMDB image path never changes content, so Refresh all keeps the record).
    /// </summary>
    public bool RefetchImages { get; init; }

    /// <summary> The language the item's text was last fetched in (<c>CatalogItem.MetadataLanguage</c>). </summary>
    public string? StoredLanguage { get; init; }

    /// <summary> An administrator's action: the result is a manual match (or keeps one), and a lock does not stop it. </summary>
    public bool Manual { get; init; }

    /// <summary> Fix match: the TMDB id the administrator chose. </summary>
    public int? ForcedTmdbId { get; init; }

    /// <summary> For <see cref="MatchWorkKind.Episodes"/>: the local season numbers with pending episodes. </summary>
    public IReadOnlySet<int>? Seasons { get; init; }

    /// <summary> Extra item whose seasons and episodes are planned too (fix match: the current holder of the new key, which survives the merge). </summary>
    public int? MergeTargetId { get; init; }

    /// <summary> Movie or show, as the provider calls it. </summary>
    public MetadataMediaKind MediaKind => Type == CatalogItemType.Show ? MetadataMediaKind.Show : MetadataMediaKind.Movie;
}

/// <summary> What to write into one artwork column. </summary>
public enum ImageSlotKind
{
    /// <summary> Leave the column as it is (the image could not be fetched or validated this time). </summary>
    Unchanged,

    /// <summary> The provider has no such image: clear the column. </summary>
    Clear,

    /// <summary> Write <see cref="ImageSlot.Key"/>. </summary>
    Set,
}

/// <summary> An artwork column's new value with the colors (and size and tone) computed when the image was ingested. </summary>
/// <param name="Kind"> What to do. </param>
/// <param name="Key"> The artwork-store key when <see cref="ImageSlotKind.Set"/>. </param>
/// <param name="ColorsJson"> <c>{"background","accent"}</c> of that image, or <see langword="null"/>. </param>
public readonly record struct ImageSlot(ImageSlotKind Kind, string? Key, string? ColorsJson)
{
    /// <summary> Display size of the original (<c>CatalogItem.ArtworkMetaJson</c>), when known. </summary>
    public ArtworkSize? Size { get; init; }

    /// <summary> Ink of an image with transparency (logos), when known. </summary>
    public ArtworkTone? Tone { get; init; }

    /// <summary> Leave the column unchanged. </summary>
    public static ImageSlot Unchanged => new(ImageSlotKind.Unchanged, null, null);

    /// <summary> Clear the column. </summary>
    public static ImageSlot Clear => new(ImageSlotKind.Clear, null, null);

    /// <summary> Write <paramref name="key"/>. </summary>
    public static ImageSlot Set(string key, string? colorsJson) => new(ImageSlotKind.Set, key, colorsJson);

    /// <summary> Write an ingested image: its key, colors, size and tone. </summary>
    /// <param name="image"> The ingest result. </param>
    public static ImageSlot Set(ArtworkIngestResult image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new ImageSlot(ImageSlotKind.Set, image.Key, image.ColorsJson) { Size = ArtworkSize.Of(image.Width, image.Height), Tone = image.Tone };
    }

    /// <summary> The size to record for this slot: a new image's, nothing for a cleared one, <paramref name="current"/> otherwise. </summary>
    /// <param name="current"> The size recorded now. </param>
    public ArtworkSize? SizeOr(ArtworkSize? current) => Kind switch
    {
        ImageSlotKind.Set   => Size,
        ImageSlotKind.Clear => null,
        _                   => current,
    };
}

/// <summary> A local episode's identity inside its show: season + number, or season + normalized title when unnumbered. </summary>
/// <param name="Season"> Local season number (<c>ParentIndex</c>). </param>
/// <param name="Number"> Local episode number (<c>Index</c>), or <see langword="null"/>. </param>
/// <param name="Title"> Normalized title of an unnumbered episode; <see langword="null"/> when numbered. </param>
public readonly record struct LocalEpisodeKey(int Season, int? Number, string? Title)
{
    /// <summary> The key of <paramref name="episode"/>. </summary>
    public static LocalEpisodeKey Of(CatalogItem episode)
        => new(episode.ParentIndex ?? 0, episode.Index, episode.Index == null ? episode.NormalizedTitle : null);
}

/// <summary> Provider data for one local season. </summary>
/// <param name="Summary"> The season as listed in the show's details. </param>
/// <param name="Details"> The season's details (episodes), when fetched. </param>
/// <param name="Poster"> Season poster. </param>
public sealed record SeasonPlan(MetadataSeasonSummary? Summary, SeasonMetadata? Details, ImageSlot Poster);

/// <summary> Provider data for one local episode. </summary>
/// <param name="Metadata"> The provider's episode (possibly from another season or number: air date or TVDB remap). </param>
/// <param name="Still"> Its still (the episode's thumb). </param>
public sealed record EpisodePlan(EpisodeMetadata Metadata, ImageSlot Still);

/// <summary> Everything one item's write needs, fetched and ingested before the gate is entered. </summary>
public sealed record ItemPlan
{
    /// <summary> The work item. </summary>
    public required MatchWork Work { get; init; }

    /// <summary> The TMDB id written. </summary>
    public required int TmdbId { get; init; }

    /// <summary> The root's identity key after the write (<c>movie:tmdb:N[:part:n]</c> / <c>show:tmdb:N</c>). </summary>
    public required string NewKey { get; init; }

    /// <summary> Write the root's own row, genres, keywords and credits (false for <see cref="MatchWorkKind.Episodes"/>). </summary>
    public bool WriteRoot { get; init; } = true;

    /// <summary> Movie details. </summary>
    public MovieMetadata? Movie { get; init; }

    /// <summary> Show details. </summary>
    public ShowMetadata? Show { get; init; }

    /// <summary>
    ///     The provider's certifications. The rating is resolved when the plan is written (configured country, else US,
    ///     else unrated), so a rating country changed meanwhile is honoured.
    /// </summary>
    public IReadOnlyList<MetadataCertification> Certifications { get; init; } = [];

    /// <summary> Language the text was fetched in (<c>CatalogItem.MetadataLanguage</c>). </summary>
    public string? Language { get; init; }

    /// <summary> Poster. </summary>
    public ImageSlot Poster { get; init; }

    /// <summary> Backdrop. </summary>
    public ImageSlot Backdrop { get; init; }

    /// <summary> PNG title logo. </summary>
    public ImageSlot Logo { get; init; }

    /// <summary>
    ///     Textless backdrops, best first (≤ <see cref="ArtworkBackdrops.Max"/>): <see langword="null"/> leaves
    ///     <c>BackdropsJson</c> as it is (none could be fetched this time), an empty list clears it (the provider lists
    ///     none).
    /// </summary>
    public IReadOnlyList<ArtworkBackdrop>? Backdrops { get; init; }

    /// <summary> Profile pictures by TMDB person id (only the prefetched cast). </summary>
    public IReadOnlyDictionary<int, ImageSlot> Profiles { get; init; } = new Dictionary<int, ImageSlot>();

    /// <summary> Seasons by local season number. </summary>
    public IReadOnlyDictionary<int, SeasonPlan> Seasons { get; init; } = new Dictionary<int, SeasonPlan>();

    /// <summary> Episodes by local identity. </summary>
    public IReadOnlyDictionary<LocalEpisodeKey, EpisodePlan> Episodes { get; init; } = new Dictionary<LocalEpisodeKey, EpisodePlan>();

    /// <summary> Local episodes this plan looked for (those without data get the unmatched backoff). </summary>
    public IReadOnlySet<LocalEpisodeKey> AttemptedEpisodes { get; init; } = new HashSet<LocalEpisodeKey>();
}

/// <summary> The result of resolving and fetching one work item. </summary>
public abstract record MatchOutcome(MatchWork Work)
{
    /// <summary> Everything was fetched: write it. </summary>
    public sealed record Planned(MatchWork Work, ItemPlan Plan) : MatchOutcome(Work);

    /// <summary> No confident match / the id is gone / a refused request: back off and record why. </summary>
    public sealed record NotMatched(MatchWork Work, MatchIssue Issue, string Note) : MatchOutcome(Work);

    /// <summary> A transient provider failure: nothing about the item changes but its next attempt time. </summary>
    public sealed record Transient(MatchWork Work, TimeSpan? RetryAfter, string Message) : MatchOutcome(Work);

    /// <summary> The provider rejected the credentials: nothing about the item changes; matching pauses. </summary>
    public sealed record CredentialsRejected(MatchWork Work, string Message) : MatchOutcome(Work);
}

/// <summary> How a pass ended. </summary>
public enum MatchPassStop
{
    /// <summary> A batch was processed; more may be due. </summary>
    Continue,

    /// <summary> Nothing was due. </summary>
    NoWork,

    /// <summary> No provider (TMDB off / no key / demo fixtures missing): items stay as they are. </summary>
    ProviderUnavailable,

    /// <summary> A transient provider failure stopped the pass (see <see cref="MatchPassResult.RetryAfter"/>). </summary>
    Transient,

    /// <summary> The provider rejected the credentials: matching pauses. </summary>
    CredentialsRejected,
}

/// <summary> What one pass did. </summary>
/// <param name="Stop"> How it ended. </param>
/// <param name="Selected"> Items taken. </param>
/// <param name="Written"> Items matched or refreshed. </param>
/// <param name="NotMatched"> Items left unmatched (backoff recorded). </param>
/// <param name="RetryAfter"> Delay before the next pass after a transient failure. </param>
/// <param name="Message"> Credential-free sentence for the admin. </param>
public sealed record MatchPassResult(MatchPassStop Stop, int Selected, int Written, int NotMatched, TimeSpan? RetryAfter, string? Message)
{
    /// <summary> Nothing was due. </summary>
    public static MatchPassResult Idle { get; } = new(MatchPassStop.NoWork, 0, 0, 0, null, null);
}

/// <summary> Error codes of an admin catalog action (mapped to the contract envelope by the controller). </summary>
public enum CatalogActionError
{
    /// <summary> Succeeded. </summary>
    None,

    /// <summary> The item (or the provider title) does not exist → 404 <c>not_found</c>. </summary>
    NotFound,

    /// <summary> The request cannot be done for this item → 400 <c>bad_request</c>. </summary>
    BadRequest,

    /// <summary> The provider is unavailable for now → 503 <c>capacity</c> with a retry hint. </summary>
    Unavailable,
}

/// <summary> Outcome of an admin catalog action. </summary>
/// <param name="ItemId"> The resulting item (the merge survivor when a fix merged the item into another). </param>
/// <param name="Error"> <see cref="CatalogActionError.None"/> on success. </param>
/// <param name="Message"> Credential-free sentence for the admin. </param>
/// <param name="RetryAfterSeconds"> Retry hint for <see cref="CatalogActionError.Unavailable"/>. </param>
public sealed record CatalogActionResult(int ItemId, CatalogActionError Error, string Message, int? RetryAfterSeconds = null)
{
    /// <summary> Whether the action succeeded. </summary>
    public bool Succeeded => Error == CatalogActionError.None;

    /// <summary> A success. </summary>
    public static CatalogActionResult Ok(int itemId, string message) => new(itemId, CatalogActionError.None, message);

    /// <summary> A failure. </summary>
    public static CatalogActionResult Fail(CatalogActionError error, string message, int? retryAfterSeconds = null)
        => new(0, error, message, retryAfterSeconds);
}
