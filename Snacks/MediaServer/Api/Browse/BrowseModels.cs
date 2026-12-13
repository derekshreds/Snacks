using System.Text.Json.Serialization;
using Snacks.MediaServer.Catalog.Artwork;

namespace Snacks.MediaServer.Api.Browse;

/******************************************************************
 *  Shared shapes
 *
 *  Serialized with PlayerJson.Options: camelCase, nulls written.
 *  Member names are the wire names — never rename, only add
 *  (and record additions in the contract changelog).
 ******************************************************************/

/// <summary> <c>Artwork</c>: server-relative image URLs (clients append <c>?w=</c>) and ambient colors; <c>null</c> members when missing. </summary>
public sealed record ArtworkView
{
    /// <summary> Poster (album/artist: the cover, equal to <see cref="Thumb"/>). </summary>
    public string? Poster { get; init; }

    /// <summary> Backdrop. </summary>
    public string? Backdrop { get; init; }

    /// <summary> Title logo (PNG). </summary>
    public string? Logo { get; init; }

    /// <summary> Thumbnail (episode still, album cover). </summary>
    public string? Thumb { get; init; }

    /// <summary> <c>{background, accent}</c> computed at ingest, verbatim; <c>null</c> when unknown. </summary>
    public ArtworkColors? Colors { get; init; }

    /// <summary>
    ///     Intrinsic size of each image's original (<c>{width, height}</c>; <c>null</c> when the image is missing or its size
    ///     unknown): a client never asks for (or draws) more than the original holds.
    /// </summary>
    public ArtworkSizesView Sizes { get; init; } = ArtworkSizesView.Unknown;

    /// <summary>
    ///     The best backdrop with no burned-in title (TMDB: no language), for drawing the logo over it. Present only on
    ///     <c>/home</c> items and the <c>/items/{id}</c> item, and only when one is known.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BackdropTextless { get; init; }

    /// <summary>
    ///     Up to four textless backdrops, best first (the first is <see cref="BackdropTextless"/>), with their sizes. Present
    ///     only on <c>/home</c> items and the <c>/items/{id}</c> item, and only when one is known (an empty
    ///     list is left out).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ArtworkImageView>? Backdrops { get; init; }

    /// <summary>
    ///     The logo's ink, <c>light</c> or <c>dark</c> (alpha-weighted lightness measured once at ingest). Present only on
    ///     <c>/home</c> items and the <c>/items/{id}</c> item, and only when known.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LogoTone { get; init; }
}

/// <summary> <c>artwork.sizes</c>: the originals' sizes by image (<c>null</c> members unknown). </summary>
/// <param name="Poster"> Poster. </param>
/// <param name="Backdrop"> Backdrop. </param>
/// <param name="Logo"> Logo. </param>
/// <param name="Thumb"> Thumb. </param>
public sealed record ArtworkSizesView(ArtworkSizeView? Poster, ArtworkSizeView? Backdrop, ArtworkSizeView? Logo, ArtworkSizeView? Thumb)
{
    /// <summary> Nothing known. </summary>
    public static ArtworkSizesView Unknown { get; } = new(null, null, null, null);
}

/// <summary> An original's intrinsic size in pixels. </summary>
/// <param name="Width"> Width. </param>
/// <param name="Height"> Height. </param>
public sealed record ArtworkSizeView(int Width, int Height);

/// <summary> One image of an artwork list (<c>artwork.backdrops</c>). </summary>
/// <param name="Url"> Server-relative URL (append <c>?w=</c>). </param>
/// <param name="Width"> The original's width (<c>null</c> unknown). </param>
/// <param name="Height"> The original's height (<c>null</c> unknown). </param>
public sealed record ArtworkImageView(string Url, int? Width, int? Height);

/// <summary> <c>ItemRef</c>: compact parent/grandparent reference. </summary>
public sealed record ItemRefView
{
    /// <summary> Item id. </summary>
    public required int Id { get; init; }

    /// <summary> <c>movie|show|season|episode|artist|album|track</c>. </summary>
    public required string Type { get; init; }

    /// <summary> Display title. </summary>
    public required string Title { get; init; }

    /// <summary> Season / episode / track number. </summary>
    public int? Index { get; init; }

    /// <summary> The item's artwork (card fallbacks). </summary>
    public required ArtworkView Artwork { get; init; }
}

/// <summary> <c>userState</c> of an item for the requesting profile. </summary>
public sealed record UserStateView
{
    /// <summary> Resume position (movies/episodes; 0 otherwise). </summary>
    public double PositionSeconds { get; init; }

    /// <summary> Watched (movies/episodes) or every visible leaf watched (shows/seasons). </summary>
    public bool Completed { get; init; }

    /// <summary> On My List. </summary>
    public bool InMyList { get; init; }

    /// <summary> Completed plays (leaves); summed track plays (albums/artists); 0 for shows/seasons. </summary>
    public int PlayCount { get; init; }

    /// <summary> Last play (containers: the latest of their leaves). </summary>
    public DateTime? LastPlayedAt { get; init; }

    /// <summary> Visible available leaves (shows: regular episodes; seasons: their episodes; albums: tracks); <c>null</c> for leaves and artists. </summary>
    public int? LeafCount { get; init; }

    /// <summary> Of <see cref="LeafCount"/>, those watched (albums: played). </summary>
    public int? WatchedLeafCount { get; init; }

    /// <summary> Shows/seasons: unwatched episodes added after the profile last watched the show or put it on My List. </summary>
    public int? NewLeafCount { get; init; }

    /// <summary>
    ///     Movies and episodes in progress — the picture where this profile stopped (an artwork URL; append
    ///     <c>?w=</c>): the keyframe at or before <see cref="PositionSeconds"/>, made after a playback session ends. Present in
    ///     every <c>userState</c> of the title for this profile while it is in progress at that position (so a client's
    ///     per-item state never loses it to another response), omitted otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeFrame { get; init; }

    /// <summary>
    ///     Movies, episodes and shows the profile hid from Continue watching (<c>DELETE /me/continue/{id}</c>; an
    ///     episode's card hides the episode and its show) — <c>true</c> until the title is played again. Omitted when false, so
    ///     every other device can drop the card from the state alone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HiddenFromContinue { get; init; }

    /// <summary>
    ///     Movies and episodes in progress — the duration of the version the position was saved in (the
    ///     version played last; the 90 % completion threshold and the clamp use it), so a card's progress and its time left
    ///     follow the version played and not the default version's <c>durationSeconds</c> (an extended cut resumed past the theatrical
    ///     cut's end). Omitted when the title is not in progress or that version is unknown or gone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DurationSeconds { get; init; }
}

/// <summary> <c>ItemSummary</c>: rows, grids, search, children. Detail shapes extend it. </summary>
public record ItemSummaryView
{
    /// <summary> Item id. </summary>
    public required int Id { get; init; }

    /// <summary> <c>movie|show|season|episode|artist|album|track</c>. </summary>
    public required string Type { get; init; }

    /// <summary> Display title. </summary>
    public required string Title { get; init; }

    /// <summary> Sort title. </summary>
    public required string SortTitle { get; init; }

    /// <summary> Release year (shows: first-air year). </summary>
    public int? Year { get; init; }

    /// <summary> Season → show, episode → season, album → artist, track → album. </summary>
    public ItemRefView? Parent { get; init; }

    /// <summary> Episode → show, track → album artist. </summary>
    public ItemRefView? Grandparent { get; init; }

    /// <summary> Season / episode / track number. </summary>
    public int? Index { get; init; }

    /// <summary> Episode: season number; track: disc number. </summary>
    public int? ParentIndex { get; init; }

    /// <summary> Tracks: display performer. </summary>
    public string? ArtistName { get; init; }

    /// <summary> Certification (seasons/episodes carry the show's). </summary>
    public string? ContentRating { get; init; }

    /// <summary> Runtime from metadata. </summary>
    public int? RuntimeMinutes { get; init; }

    /// <summary> Default version's duration (leaves only). </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> Genre names. </summary>
    public required IReadOnlyList<string> Genres { get; init; }

    /// <summary> Community rating 0–10. </summary>
    public double? CommunityRating { get; init; }

    /// <summary> Artwork. </summary>
    public required ArtworkView Artwork { get; init; }

    /// <summary> 4K, HD, SD, HDR10, HDR10+, HLG, DV, 5.1, 7.1, Atmos. </summary>
    public required IReadOnlyList<string> Badges { get; init; }

    /// <summary> When the item was added. </summary>
    public DateTime AddedAt { get; init; }

    /// <summary> Whether an available file backs it, a descendant or a song credited to the artist. </summary>
    public bool Available { get; init; }

    /// <summary> The profile's state. </summary>
    public required UserStateView UserState { get; init; }
}

/******************************************************************
 *  Browse responses
 ******************************************************************/

/// <summary> <c>{ items }</c>. </summary>
/// <typeparam name="T"> Item shape. </typeparam>
/// <param name="Items"> The items. </param>
public sealed record ItemsView<T>(IReadOnlyList<T> Items);

/// <summary> <c>{ items, total }</c> (contract paging). </summary>
/// <typeparam name="T"> Item shape. </typeparam>
/// <param name="Items"> The page. </param>
/// <param name="Total"> Items matching in all. </param>
public sealed record PageView<T>(IReadOnlyList<T> Items, int Total);

/// <summary> <c>GET /items</c>: a page, the total and (first page only) facets. </summary>
public sealed record ItemsPageView
{
    /// <summary> The page. </summary>
    public required IReadOnlyList<ItemSummaryView> Items { get; init; }

    /// <summary> Items matching in all. </summary>
    public required int Total { get; init; }

    /// <summary> Facet counts; present only when <c>skip=0</c>. </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FacetsView? Facets { get; init; }
}

/// <summary> <c>facets</c> of <c>GET /items</c>. Each dimension is counted with every other filter applied but its own. </summary>
public sealed record FacetsView
{
    /// <summary> <c>[{name, count}]</c>, most common first. </summary>
    public required IReadOnlyList<GenreFacet> Genres { get; init; }

    /// <summary> <c>[{decade, count}]</c>, newest first. </summary>
    public required IReadOnlyList<DecadeFacet> Decades { get; init; }

    /// <summary> <c>[{rating, count}]</c>, movie ladder then TV ladder, least restrictive first. </summary>
    public required IReadOnlyList<RatingFacet> ContentRatings { get; init; }

    /// <summary> <c>[{name, count}]</c> for 4K, HD, SD (zero counts omitted). </summary>
    public required IReadOnlyList<ResolutionFacet> Resolutions { get; init; }

    /// <summary> Items with an HDR badge. </summary>
    public required int Hdr { get; init; }
}

/// <summary> One genre facet. </summary>
/// <param name="Name"> Genre. </param>
/// <param name="Count"> Items. </param>
public sealed record GenreFacet(string Name, int Count);

/// <summary> One decade facet. </summary>
/// <param name="Decade"> First year of the decade (1990). </param>
/// <param name="Count"> Items. </param>
public sealed record DecadeFacet(int Decade, int Count);

/// <summary> One certification facet. </summary>
/// <param name="Rating"> Certification label. </param>
/// <param name="Count"> Items. </param>
public sealed record RatingFacet(string Rating, int Count);

/// <summary> One resolution facet. </summary>
/// <param name="Name"> 4K, HD or SD. </param>
/// <param name="Count"> Items. </param>
public sealed record ResolutionFacet(string Name, int Count);

/// <summary> <c>GET /items/index</c>: the alphabet rail. </summary>
/// <param name="Letters"> All 27 letters in rail order. </param>
public sealed record LetterIndexView(IReadOnlyList<LetterEntry> Letters);

/// <summary> One letter of the rail. </summary>
/// <param name="Letter"> <c>#</c> or <c>A</c>–<c>Z</c>. </param>
/// <param name="Offset"> Position of its first item in the title-sorted list (empty letters: where it would be). </param>
/// <param name="Count"> Items under the letter. </param>
public sealed record LetterEntry(string Letter, int Offset, int Count);

/// <summary> <c>GET /home</c>. </summary>
/// <param name="Featured"> The hero (≤ 8). </param>
/// <param name="Rows"> Non-empty rows in contract order. </param>
public sealed record HomeView(IReadOnlyList<FeaturedItemView> Featured, IReadOnlyList<HomeRowView> Rows);

/// <summary>
///     One home row: <c>{id, title, kind, items}</c> plus the row's metadata for the decision-first Home: why the
///     row is here (<see cref="Reason"/>), how to lay it out, its importance, whether Home lands on it, and tags.
/// </summary>
/// <param name="Id"> <c>continue</c>, <c>recent-movies</c>, <c>genre:Drama</c> … </param>
/// <param name="Title"> Row heading. </param>
/// <param name="Kind"> <c>continue</c>, <c>posters</c> or <c>squares</c>. </param>
/// <param name="Items"> The cards (declared as <see cref="HomeItemView"/>, so their Home members are written). </param>
public sealed record HomeRowView(string Id, string Title, string Kind, IReadOnlyList<HomeItemView> Items)
{
    /// <summary> Why the row is here (rule-based today; <c>source: "ai"</c> rows later). </summary>
    public HomeRowReasonView? Reason { get; init; }

    /// <summary> <c>rail</c> (every row today; <c>stage</c>, <c>editorial</c>, <c>mood</c>, <c>compact</c> are reserved). </summary>
    public string Layout { get; init; } = HomeLayouts.Rail;

    /// <summary> Importance, higher first (rows are already sent in this order). </summary>
    public int Priority { get; init; }

    /// <summary> Home lands on this row's first title (Continue watching when it exists; at most one row). </summary>
    public bool Landing { get; init; }

    /// <summary> Row tags (<c>{mood, occasion, runtimeMax}</c>); <c>null</c> for every rule-based row. </summary>
    public HomeRowTagsView? Tags { get; init; }
}

/// <summary> <c>HomeRow.layout</c> values. </summary>
public static class HomeLayouts
{
    /// <summary> A horizontal rail of tiles. </summary>
    public const string Rail = "rail";
}

/// <summary> <c>HomeRow.reason</c>. </summary>
/// <param name="Kind"> <c>continue</c>, <c>recentlyAdded</c>, <c>newEpisodes</c>, <c>inMyList</c>, <c>genre</c>, <c>recentlyPlayed</c> (reserved: <c>becauseYouWatched</c>, <c>mood</c>, <c>occasion</c> …). </param>
/// <param name="Text"> A short chip (≤ 60 characters) when it adds something the heading does not say, else <c>null</c>. </param>
/// <param name="AnchorItemId"> The title the reason is about (a visible item; <c>null</c> for every rule-based row). </param>
/// <param name="Source"> <c>rules</c> (computed from the library and this profile's own state; <c>ai</c> is reserved). </param>
public sealed record HomeRowReasonView(string Kind, string? Text, int? AnchorItemId, string Source);

/// <summary> <c>HomeRow.tags</c> (reserved for mood and occasion rows). </summary>
/// <param name="Mood"> Mood. </param>
/// <param name="Occasion"> Occasion. </param>
/// <param name="RuntimeMax"> Longest runtime in minutes. </param>
public sealed record HomeRowTagsView(string? Mood, string? Occasion, int? RuntimeMax);

/// <summary> <c>HomeItem.reason</c>. </summary>
/// <param name="Kind"> <c>continue</c>, <c>nextEpisode</c>, <c>newEpisode</c>, <c>episodesLeft</c>, <c>recentlyAdded</c>, <c>inMyList</c>, <c>watched</c>. </param>
/// <param name="Text">
///     One line (≤ 60 characters), or <c>null</c> when the text depends on the viewer's calendar day and the request named
///     no <c>tz</c> (the client words it).
/// </param>
/// <param name="Source"> <c>rules</c>. </param>
public sealed record HomeItemReasonView(string Kind, string? Text, string Source);

/// <summary> A person in <c>castPreview</c>. </summary>
/// <param name="PersonId"> Person id (<c>/people/{id}</c>). </param>
/// <param name="Name"> Name. </param>
public sealed record PersonRefView(int PersonId, string Name);

/// <summary> One rating of <c>ratings</c>. </summary>
/// <param name="Source"> <c>tmdb</c>. </param>
/// <param name="Value"> The rating. </param>
/// <param name="Scale"> Its maximum (10). </param>
/// <param name="Votes"> Votes behind it, when known. </param>
public sealed record RatingView(string Source, double Value, int Scale, int? Votes);

/// <summary>
///     <c>HomeItem.nextEpisode</c>: the episode a show's Play starts (its NextUp), without a fetch. A compact episode, not an
///     <c>ItemSummary</c> (the detail page's and a state change's <c>nextEpisode</c> are summaries); it also carries
///     <c>type</c> and <c>userState</c>, so a client reads its state as any item's (<c>positionSeconds</c> and <c>completed</c>
///     decide Resume against Play).
/// </summary>
/// <param name="Id"> Episode id. </param>
/// <param name="Title"> Episode title. </param>
/// <param name="ParentIndex"> Season number (0 = specials). </param>
/// <param name="Index"> Episode number. </param>
/// <param name="RuntimeMinutes"> Runtime from metadata. </param>
/// <param name="DurationSeconds"> Default version's duration. </param>
/// <param name="ReleaseDate"> Air date. </param>
/// <param name="PositionSeconds"> Resume position (0 unless in progress). </param>
/// <param name="RemainingSeconds"> Duration minus position (<c>null</c> without a duration). </param>
public sealed record NextEpisodeView(int Id, string Title, int? ParentIndex, int? Index, int? RuntimeMinutes, double? DurationSeconds,
                                     DateOnly? ReleaseDate, double PositionSeconds, double? RemainingSeconds)
{
    /// <summary> Always <c>episode</c>. </summary>
    public string Type => "episode";

    /// <summary> The profile's state on the episode (a leaf's: the container counts are <c>null</c>). </summary>
    public UserStateView UserState { get; init; } = new();
}

/// <summary>
///     <c>HomeItem</c>: an <c>ItemSummary</c> on <c>/home</c> with what the decision-first Home shows when the title is
///     focused, so it never needs a detail fetch. Computed in a fixed number of
///     batched statements, through <see cref="Accounts.PlayerPolicy"/> like the rest of the page.
/// </summary>
public record HomeItemView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public HomeItemView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis, at most 300 characters (cut at a word, with an ellipsis). </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Tagline. </summary>
    [JsonPropertyOrder(1)]
    public string? Tagline { get; init; }

    /// <summary> The first three cast members (episodes: the show's). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<PersonRefView> CastPreview { get; init; } = [];

    /// <summary> Directors (at most two; movies and shows). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<string> Directors { get; init; } = [];

    /// <summary> Creators (at most two; shows, and episodes from their show). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<string> Creators { get; init; } = [];

    /// <summary> Whether <c>/items/{id}</c> lists trailers. </summary>
    [JsonPropertyOrder(1)]
    public bool HasTrailer { get; init; }

    /// <summary> Ratings by source (<c>[{source: "tmdb", value, scale: 10, votes}]</c>; empty when none). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<RatingView> Ratings { get; init; } = [];

    /// <summary> Why this title is here, for this profile (<c>null</c> when no rule applies). </summary>
    [JsonPropertyOrder(1)]
    public HomeItemReasonView? Reason { get; init; }

    /// <summary>
    ///     Time left for this profile: a movie or episode's duration minus its resume position (the whole duration when
    ///     not started); a show's sum over its unwatched regular episodes the profile may see (each minus its position);
    ///     <c>null</c> for other types or without durations.
    /// </summary>
    [JsonPropertyOrder(1)]
    public double? RemainingSeconds { get; init; }

    /// <summary> Shows: the episode Play starts (NextUp; the first episode when never watched; <c>null</c> when caught up). </summary>
    [JsonPropertyOrder(1)]
    public NextEpisodeView? NextEpisode { get; init; }

    /// <summary> Shows (and every featured title): what Play starts, as the hero's <c>playTarget</c>. </summary>
    [JsonPropertyOrder(1)]
    public PlayTargetView? PlayTarget { get; init; }

    /// <summary> Continue watching movies and episodes: the chapters of the version they resume (<c>null</c> elsewhere). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ChapterView>? Chapters { get; init; }

    /// <summary> Shows: regular seasons with an available episode the profile may see. </summary>
    [JsonPropertyOrder(1)]
    public int? SeasonCount { get; init; }

    /// <summary> Shows: provider status (<c>Returning Series</c>, <c>Ended</c>, <c>Canceled</c> …). </summary>
    [JsonPropertyOrder(1)]
    public string? Status { get; init; }

    /// <summary> Shows that ended or were canceled: the year of their last episode. </summary>
    [JsonPropertyOrder(1)]
    public int? EndYear { get; init; }

    /// <summary>
    ///     The title's muted motion preview (<c>/api/media/v1/previews/{key}.mp4</c>: H.264, no audio, ≤ 12 MB,
    ///     about 20 s), when one is ready — on featured cards and on every row card except Continue (repeated cards included:
    ///     it is not an evidence member). Written as <c>null</c> on featured cards without one (the contract's
    ///     <c>FeaturedItem.previewUrl</c>), omitted on row cards without one.
    /// </summary>
    [JsonPropertyOrder(1)]
    public string? PreviewUrl { get; init; }

    /// <summary> The preview's first frame (an artwork URL; append <c>?w=</c>) — the still the stage crossfades from; omitted when none. </summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviewPoster { get; init; }

    /// <summary>
    ///     On Continue cards only, the session-free trickplay reference of the version Resume plays, when its sheets
    ///     are ready — the session manifest's shape (<c>intervalSeconds, tileWidth, tileHeight, columns, rows, sheets</c>) plus
    ///     <c>timeOffsetSeconds</c>: a stored <c>positionSeconds</c> p shows tile <c>floor((p + timeOffsetSeconds) /
    ///     intervalSeconds)</c>. Omitted otherwise.
    /// </summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Snacks.MediaServer.Playback.Extras.TrickplayManifest? Trickplay { get; init; }

    /// <summary>
    ///     On a later card of a title an earlier card of this response already shows, the id of the row
    ///     holding that first card (<c>featured</c> for the hero; the hero comes first, then the rows in order). Such a card
    ///     leaves out the title's evidence — <see cref="EvidenceMembers"/> and the stage artwork (<c>backdrops</c>,
    ///     <c>backdropTextless</c>, <c>logoTone</c>, also on its refs) — and keeps its own <see cref="Reason"/> and
    ///     <see cref="Chapters"/>; a client reads the evidence from the first card of the same id. Absent on first cards.
    /// </summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EvidenceFrom { get; init; }

    /// <summary> The members a repeated card (<see cref="EvidenceFrom"/>) leaves out (wire names). </summary>
    public static IReadOnlySet<string> EvidenceMembers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "overview", "tagline", "castPreview", "directors", "creators", "hasTrailer", "ratings", "remainingSeconds", "nextEpisode",
        "playTarget", "seasonCount", "status", "endYear",
    };

    /// <summary>
    ///     The serializer contract modifier of <see cref="PlayerJson.Options"/>: a repeated card's <see cref="EvidenceMembers"/>
    ///     are not written (a first card writes them all, nulls included).
    /// </summary>
    /// <param name="info"> A type's contract. </param>
    internal static void OmitRepeatedEvidence(System.Text.Json.Serialization.Metadata.JsonTypeInfo info)
    {
        if (!typeof(HomeItemView).IsAssignableFrom(info.Type) || info.Kind != System.Text.Json.Serialization.Metadata.JsonTypeInfoKind.Object) return;
        foreach (var property in info.Properties)
        {
            // previewUrl is a member of the contract's FeaturedItem (null when none); a row card writes it only when it has one.
            if (property.Name == "previewUrl" && !typeof(FeaturedItemView).IsAssignableFrom(info.Type))
                property.ShouldSerialize = static (_, value) => value != null;
            if (!EvidenceMembers.Contains(property.Name)) continue;
            property.ShouldSerialize = static (owner, _) => ((HomeItemView)owner).EvidenceFrom == null;
        }
    }
}

/// <summary> <c>FeaturedItem</c>: a <c>HomeItem</c> for the hero (its <c>overview</c> is the whole synopsis, never cut). </summary>
public sealed record FeaturedItemView : HomeItemView
{
    /// <summary> Copies a Home item. </summary>
    /// <param name="item"> The item. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public FeaturedItemView(HomeItemView item) : base(item) { }

}

/// <summary> <c>playTarget</c> of a featured item. </summary>
/// <param name="ItemId"> The movie or episode to play. </param>
/// <param name="Label"> <c>Play</c>, <c>Resume</c>, <c>Play S1 · E1</c>, <c>Resume S1 · E3</c>. </param>
/// <param name="PositionSeconds"> Where it starts (0 unless resuming). </param>
/// <param name="DurationSeconds"> Its duration. </param>
public sealed record PlayTargetView(int ItemId, string Label, double PositionSeconds, double? DurationSeconds);

/// <summary> <c>GET /search</c>. </summary>
/// <param name="Query"> The query as received (trimmed). </param>
/// <param name="Groups"> One group per requested type, in request order (empty groups included). </param>
public sealed record SearchView(string Query, IReadOnlyList<SearchGroupView> Groups);

/// <summary> One search group. </summary>
/// <param name="Type"> Item type. </param>
/// <param name="Items"> Best matches first. </param>
public sealed record SearchGroupView(string Type, IReadOnlyList<ItemSummaryView> Items);

/// <summary> <c>GET /people/{id}</c>. </summary>
/// <param name="Person"> The person. </param>
/// <param name="Items"> Their titles the profile may see, newest first. </param>
public sealed record PersonPageView(PersonView Person, IReadOnlyList<ItemSummaryView> Items);

/// <summary> A person. </summary>
/// <param name="Id"> Person id. </param>
/// <param name="Name"> Name. </param>
/// <param name="Profile"> Profile picture URL. </param>
public sealed record PersonView(int Id, string Name, string? Profile);

/// <summary> One library of <c>GET /libraries</c>. </summary>
/// <param name="Id"> Library id. </param>
/// <param name="Name"> Name. </param>
/// <param name="Kind"> <c>video</c> or <c>music</c>. </param>
/// <param name="ItemCounts"> Titles the profile may see. </param>
/// <param name="Scan"> Scan status. </param>
public sealed record PlayerLibraryView(int Id, string Name, string Kind, LibraryItemCountsView ItemCounts, LibraryScanView Scan);

/// <summary> <c>itemCounts</c>. </summary>
/// <param name="Movie"> Movies. </param>
/// <param name="Show"> Shows. </param>
/// <param name="Album"> Albums. </param>
/// <param name="Artist"> Artists. </param>
public sealed record LibraryItemCountsView(int Movie, int Show, int Album, int Artist);

/// <summary> <c>scan</c>. </summary>
/// <param name="State"> <c>idle|scanning|probing|matching</c>. </param>
/// <param name="ItemsFound"> Movies, shows and albums found (that the profile may see). </param>
/// <param name="ItemsMatched"> Of those, matched to metadata. </param>
/// <param name="StartedAt"> Start of the current (or last) activity. </param>
public sealed record LibraryScanView(string State, int ItemsFound, int ItemsMatched, DateTime? StartedAt);

/// <summary> One entry of <c>GET /me/history</c>. </summary>
/// <param name="Item"> What was played. </param>
/// <param name="StartedAt"> Start. </param>
/// <param name="EndedAt"> End (<c>null</c> while playing). </param>
/// <param name="Completed"> Whether the play counted as complete. </param>
public sealed record HistoryEntryView(ItemSummaryView Item, DateTime StartedAt, DateTime? EndedAt, bool Completed);

/******************************************************************
 *  Detail shapes (GET /items/{id})
 ******************************************************************/

/// <summary> One cast member. </summary>
/// <param name="PersonId"> Person id. </param>
/// <param name="Name"> Name. </param>
/// <param name="Character"> Role. </param>
/// <param name="Profile"> Profile picture URL. </param>
public sealed record CastView(int PersonId, string Name, string? Character, string? Profile);

/// <summary> One crew member (Creator, Director, Writer, Screenplay). </summary>
/// <param name="PersonId"> Person id. </param>
/// <param name="Name"> Name. </param>
/// <param name="Job"> Job as published. </param>
public sealed record CrewView(int PersonId, string Name, string Job);

/// <summary> One trailer. </summary>
/// <param name="Name"> Title. </param>
/// <param name="Site"> <c>YouTube</c>. </param>
/// <param name="Key"> Video key. </param>
public sealed record TrailerView(string Name, string Site, string Key);

/// <summary> One chapter (playback-timeline seconds). </summary>
/// <param name="StartSeconds"> Start. </param>
/// <param name="EndSeconds"> End. </param>
/// <param name="Title"> Title. </param>
public sealed record ChapterView(double StartSeconds, double EndSeconds, string? Title);

/// <summary> <c>Version</c>: one playable file of a leaf item. </summary>
public sealed record VersionView
{
    /// <summary> File id (pass as <c>versionId</c>). </summary>
    public required int Id { get; init; }

    /// <summary> Human label (<c>4K HDR10 · HEVC · EAC3 5.1</c>). </summary>
    public required string Label { get; init; }

    /// <summary> Edition from the file name. </summary>
    public string? Edition { get; init; }

    /// <summary> Container (<c>matroska</c>, <c>mov</c>, <c>flac</c> …). </summary>
    public string? Container { get; init; }

    /// <summary> Duration. </summary>
    public double? DurationSeconds { get; init; }

    /// <summary> File size. </summary>
    public long SizeBytes { get; init; }

    /// <summary> Overall bitrate (bits per second). </summary>
    public long? Bitrate { get; init; }

    /// <summary> Video stream facts; <c>null</c> for audio files. </summary>
    public VideoFactsView? Video { get; init; }

    /// <summary> Audio streams. </summary>
    public required IReadOnlyList<AudioStreamView> Audio { get; init; }

    /// <summary> Subtitle tracks (embedded and sidecar). </summary>
    public required IReadOnlyList<SubtitleTrackView> Subtitles { get; init; }

    /// <summary> <c>[{id, index}]</c> when this file covers several episodes; else <c>null</c>. </summary>
    public IReadOnlyList<VersionEpisodeView>? Episodes { get; init; }

    /// <summary> Whether it can be played now. </summary>
    public bool Playable { get; init; }

    /// <summary> Why not (<c>media_unavailable</c>); <c>null</c> when playable. </summary>
    public string? UnplayableReason { get; init; }
}

/// <summary> <c>Version.video</c>. </summary>
/// <param name="Codec"> Codec. </param>
/// <param name="Profile"> Profile. </param>
/// <param name="Width"> Width. </param>
/// <param name="Height"> Height. </param>
/// <param name="BitDepth"> Bit depth. </param>
/// <param name="FrameRate"> Frame rate. </param>
/// <param name="Hdr"> <c>hdr10|hdr10plus|hlg|dolbyvision</c> or <c>null</c>. </param>
public sealed record VideoFactsView(string? Codec, string? Profile, int? Width, int? Height, int? BitDepth, double? FrameRate, string? Hdr);

/// <summary> One audio stream of a version. </summary>
/// <param name="Index"> Stream index (pass as <c>audioIndex</c>). </param>
/// <param name="Codec"> Codec. </param>
/// <param name="Channels"> Channels. </param>
/// <param name="Language"> Language tag. </param>
/// <param name="Title"> Title. </param>
/// <param name="Default"> Default disposition. </param>
public sealed record AudioStreamView(int Index, string Codec, int Channels, string? Language, string? Title, bool Default);

/// <summary> One subtitle track of a version. </summary>
/// <param name="Id"> Track id (<c>e3</c>, sidecar id). </param>
/// <param name="Source"> <c>embedded</c> or <c>sidecar</c>. </param>
/// <param name="Codec"> Codec. </param>
/// <param name="Language"> Language. </param>
/// <param name="Title"> Title. </param>
/// <param name="Forced"> Forced. </param>
/// <param name="Default"> Default. </param>
/// <param name="ImageBased"> Image-based (burn-in). </param>
public sealed record SubtitleTrackView(string Id, string Source, string Codec, string? Language, string? Title, bool Forced, bool Default, bool ImageBased);

/// <summary> An episode covered by a multi-episode file. </summary>
/// <param name="Id"> Episode id. </param>
/// <param name="Index"> Episode number. </param>
public sealed record VersionEpisodeView(int Id, int? Index);

/// <summary> <c>GET /items/{id}</c> of a movie. </summary>
public sealed record MovieDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public MovieDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Tagline. </summary>
    [JsonPropertyOrder(1)]
    public string? Tagline { get; init; }

    /// <summary> Release date. </summary>
    [JsonPropertyOrder(1)]
    public DateOnly? ReleaseDate { get; init; }

    /// <summary> Studio. </summary>
    [JsonPropertyOrder(1)]
    public string? Studio { get; init; }

    /// <summary> Versions, default first. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<VersionView> Versions { get; init; } = [];

    /// <summary> Cast in billing order. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<CastView> Cast { get; init; } = [];

    /// <summary> Directors and writers. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<CrewView> Crew { get; init; } = [];

    /// <summary> Trailers. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<TrailerView> Trailers { get; init; } = [];

    /// <summary> More like this (≤ 12). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> Related { get; init; } = [];

    /// <summary> Chapters of the default version. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ChapterView> Chapters { get; init; } = [];
}

/// <summary> <c>GET /items/{id}</c> of a show. </summary>
public sealed record ShowDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public ShowDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Tagline. </summary>
    [JsonPropertyOrder(1)]
    public string? Tagline { get; init; }

    /// <summary> Provider status (<c>Returning Series</c>, <c>Ended</c>). </summary>
    [JsonPropertyOrder(1)]
    public string? Status { get; init; }

    /// <summary> Seasons in order. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> Seasons { get; init; } = [];

    /// <summary> What to play next (NextUp; the first episode when nothing was watched; <c>null</c> when caught up). </summary>
    [JsonPropertyOrder(1)]
    public ItemSummaryView? NextEpisode { get; init; }

    /// <summary> Cast in billing order. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<CastView> Cast { get; init; } = [];

    /// <summary> Creators, directors, writers. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<CrewView> Crew { get; init; } = [];

    /// <summary> Trailers. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<TrailerView> Trailers { get; init; } = [];

    /// <summary> More like this (≤ 12). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> Related { get; init; } = [];
}

/// <summary> An episode in a season's list: <c>ItemSummary + {overview, releaseDate}</c>. </summary>
public sealed record EpisodeListItemView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public EpisodeListItemView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Air date. </summary>
    [JsonPropertyOrder(1)]
    public DateOnly? ReleaseDate { get; init; }
}

/// <summary> <c>GET /items/{id}</c> of a season. </summary>
public sealed record SeasonDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public SeasonDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> The show. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Show { get; init; }

    /// <summary> Episodes in order. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<EpisodeListItemView> Episodes { get; init; } = [];
}

/// <summary> <c>GET /items/{id}</c> of an episode. </summary>
public sealed record EpisodeDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public EpisodeDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Synopsis. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Air date. </summary>
    [JsonPropertyOrder(1)]
    public DateOnly? ReleaseDate { get; init; }

    /// <summary> The show. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Show { get; init; }

    /// <summary> The season. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Season { get; init; }

    /// <summary> Versions, default first. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<VersionView> Versions { get; init; } = [];

    /// <summary> The episode before (same kind: regular or special). </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? PreviousEpisode { get; init; }

    /// <summary> The episode after (same kind). </summary>
    [JsonPropertyOrder(1)]
    public ItemSummaryView? NextEpisode { get; init; }

    /// <summary> The show's cast. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<CastView> Cast { get; init; } = [];

    /// <summary> Chapters of the default version. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ChapterView> Chapters { get; init; } = [];
}

/// <summary> Where fetched text or a picture came from, and the credit its licence asks for. </summary>
/// <param name="Source"> <c>Wikipedia</c>, <c>Wikimedia Commons</c>, <c>fanart.tv</c>. </param>
/// <param name="Url"> The page to link (article, file page). </param>
/// <param name="License"> Licence short name (<c>CC BY-SA 4.0</c>), when one applies. </param>
/// <param name="Author"> The creator to name (Commons photos). </param>
public sealed record CreditView(string Source, string? Url, string? License, string? Author)
{
    /// <summary> The credits stored in <c>CatalogItem.CreditsJson</c>. </summary>
    /// <param name="json"> The stored value. </param>
    public static IReadOnlyDictionary<string, CreditView> From(string? json)
        => Snacks.MediaServer.Catalog.Music.MusicCredits.Parse(json).ToDictionary(c => c.Key, c => new CreditView(c.Value.Source, c.Value.Url, c.Value.License, c.Value.Author));
}

/// <summary> <c>GET /items/{id}</c> of an artist. </summary>
public sealed record ArtistDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public ArtistDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Biography (Wikipedia's lead section, fetched online); credit it with <see cref="Credits"/>'s <c>overview</c>. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary>
    ///     Credits for fetched text and pictures by slot (<c>overview</c>, <c>poster</c>, <c>backdrop</c>, <c>logo</c>): show
    ///     the source, author and licence next to the biography or photo, as their licences ask. Empty when none applies.
    /// </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyDictionary<string, CreditView> Credits { get; init; } = new Dictionary<string, CreditView>();

    /// <summary> Albums by the artist, newest first. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> Albums { get; init; } = [];

    /// <summary> Other artists' albums the artist performs on. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> AppearsOn { get; init; } = [];

    /// <summary> Most played tracks (then album order). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> TopTracks { get; init; } = [];
}

/// <summary> <c>GET /items/{id}</c> of an album. </summary>
public sealed record AlbumDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public AlbumDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> Notes about the album, when known; credit them with <see cref="Credits"/>'s <c>overview</c>. </summary>
    [JsonPropertyOrder(1)]
    public string? Overview { get; init; }

    /// <summary> Credits for fetched text and pictures by slot (see <see cref="ArtistDetailView.Credits"/>). </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyDictionary<string, CreditView> Credits { get; init; } = new Dictionary<string, CreditView>();

    /// <summary> The album artist. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Artist { get; init; }

    /// <summary> Tracks in disc/track order. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<ItemSummaryView> Tracks { get; init; } = [];

    /// <summary> Sum of the tracks' durations. </summary>
    [JsonPropertyOrder(1)]
    public double TotalDurationSeconds { get; init; }
}

/// <summary> <c>GET /items/{id}</c> of a track. </summary>
public sealed record TrackDetailView : ItemSummaryView
{
    /// <summary> Copies a summary. </summary>
    /// <param name="summary"> The summary. </param>
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
    public TrackDetailView(ItemSummaryView summary) : base(summary) { }

    /// <summary> The album. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Album { get; init; }

    /// <summary> The album artist. </summary>
    [JsonPropertyOrder(1)]
    public ItemRefView? Artist { get; init; }

    /// <summary> Versions, default first. </summary>
    [JsonPropertyOrder(1)]
    public IReadOnlyList<VersionView> Versions { get; init; } = [];
}

/******************************************************************
 *  User state (StateChange)
 ******************************************************************/

/// <summary> <c>StateChange</c>: returned by every user-state mutation and sent as <c>userState.changed</c>. </summary>
/// <param name="Changed"> Changed items with their new state (≤ 200). </param>
/// <param name="Truncated"> More items changed than listed: revalidate. </param>
/// <param name="NextEpisode"> The touched show's next episode, when relevant. </param>
public sealed record StateChangeView(IReadOnlyList<ChangedStateView> Changed, bool Truncated, ItemSummaryView? NextEpisode)
{
    /// <summary> Nothing changed. </summary>
    public static StateChangeView None { get; } = new([], false, null);

    /// <summary>
    ///     Whether the mutation that built this change committed a write (and published it as <c>userState.changed</c>).
    ///     Not on the wire.
    /// </summary>
    [JsonIgnore]
    public bool Written { get; init; }
}

/// <summary> One <c>changed</c> entry. </summary>
/// <param name="Id"> Item id. </param>
/// <param name="UserState"> Its state now. </param>
/// <param name="Writer">
///     A backward-compatible addition: the playback session whose progress report or <c>DELETE</c> made this write; omitted for
///     every other write (<c>PUT /items/{id}/state</c>, watched toggles, My List, Continue-watching hides, resume-frame echoes).
/// </param>
public sealed record ChangedStateView(int Id, UserStateView UserState,
                                      [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StateWriterView? Writer = null);

/// <summary> <c>changed[].writer</c> — who wrote the state. </summary>
/// <param name="SessionId"> The playback session (<c>ps_…</c>). </param>
public sealed record StateWriterView(string SessionId);
