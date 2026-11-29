using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.State;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Probing;

namespace Snacks.MediaServer.Api.Browse;

/******************************************************************
 *  Options and clock
 ******************************************************************/

/// <summary> What <c>/home</c> depends on besides the catalog, the profile and the time (all part of its ETag). </summary>
public sealed record HomeOptions
{
    /// <summary> The defaults (no time zone). </summary>
    public static HomeOptions Default { get; } = new();

    /// <summary> Fewest titles a genre row needs to be shown (<c>MediaServerSettings.HomeMinGenreRowItems</c>). </summary>
    public int MinGenreRowItems { get; init; } = MediaServerSettings.DefaultHomeMinGenreRowItems;

    /// <summary>
    ///     The viewer's time zone (<c>?tz=</c>): reason texts that name a calendar day ("Added Tuesday", "Watched in March")
    ///     are written only with one; without it they are <c>null</c> and the client words them.
    /// </summary>
    public TimeZoneInfo? TimeZone { get; init; }

    /// <summary>
    ///     Trickplay sets — Continue cards carry the session-free reference of the version they resume when it is ready
    ///     (and a missing one is queued). Not part of <see cref="Key"/>: the caller adds the asset revision to the ETag. Null:
    ///     none (tests, hosts without the extras).
    /// </summary>
    public Snacks.MediaServer.Playback.Extras.TrickplayService? Trickplay { get; init; }

    /// <summary>
    ///     Motion previews — featured and row cards (not Continue) carry the title's ready preview (and missing ones are
    ///     queued, never waited for). Not part of <see cref="Key"/>: the caller adds the asset revision to the ETag. Null: none.
    /// </summary>
    public Snacks.MediaServer.Playback.Extras.PreviewService? Previews { get; init; }

    /// <summary>
    ///     The ETag part: the six-hour featured bucket, the genre floor and — with a time zone — its id and the viewer's
    ///     date there (so a day-relative text never outlives its day behind a <c>304</c>).
    /// </summary>
    /// <param name="now"> UTC now. </param>
    public string Key(DateTime now)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{HomeQuery.Bucket(now)}|g{MinGenreRowItems}");
        if (TimeZone == null) return key;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), TimeZone));
        return key + "|tz=" + TimeZone.Id + "|d=" + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Parses <c>?tz=</c>: <see langword="false"/> only for a malformed value (empty, over 64 characters, or a character
    ///     outside <c>A–Z a–z 0–9 _ + - /</c>). A well-formed id this server's time zone data does not know (older tzdata, a
    ///     host without ICU, <c>Etc/Unknown</c>) parses with <paramref name="zone"/> <see langword="null"/>: Home is then built
    ///     as without <c>tz</c> (the texts are optional, so an unknown zone never costs the whole page).
    /// </summary>
    /// <param name="value"> The parameter (trimmed). </param>
    /// <param name="zone"> The zone, or <see langword="null"/> when the id is unknown here. </param>
    public static bool TryParseZone(string? value, out TimeZoneInfo? zone)
    {
        zone = null;
        var text = (value ?? "").Trim();
        if (text.Length is 0 or > 64 || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+' or '-' or '/')) return false;
        try
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(text, out zone)) zone = null;
        }
        catch (Exception ex) when (ex is InvalidTimeZoneException or ArgumentException or System.Security.SecurityException or IOException)
        {
            zone = null;   // unreadable zone data: as unknown
        }
        return true;
    }
}

/// <summary>
///     The time a Home build reasons with: windows ("in the past week", "added in the last 14 days") are measured from the
///     start of the six-hour featured bucket and day names from the viewer's date in <see cref="Zone"/> — both in the
///     ETag, so a body never differs from the one a matching tag stands for.
/// </summary>
public sealed class HomeClock
{
    /// <summary> Creates the clock. </summary>
    /// <param name="now"> UTC now. </param>
    /// <param name="zone"> The viewer's time zone, or <see langword="null"/>. </param>
    public HomeClock(DateTime now, TimeZoneInfo? zone)
    {
        AsOf  = new DateTime(HomeQuery.Bucket(now) * HomeQuery.FeaturedWindow.Ticks, DateTimeKind.Utc);
        Zone  = zone;
        Today = zone == null ? null : LocalDate(DateTime.SpecifyKind(now, DateTimeKind.Utc), zone);
    }

    /// <summary> Start of the featured bucket (UTC). </summary>
    public DateTime AsOf { get; }

    /// <summary> The viewer's time zone. </summary>
    public TimeZoneInfo? Zone { get; }

    /// <summary> The viewer's date, with a zone. </summary>
    public DateOnly? Today { get; }

    /// <summary> Whole days from <paramref name="utc"/>'s date to today in the viewer's zone (<see langword="null"/> without one). </summary>
    /// <param name="utc"> A UTC time. </param>
    public int? DaysAgo(DateTime utc)
        => Today is { } today && Zone != null ? today.DayNumber - LocalDate(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone).DayNumber : null;

    /// <summary> The date of <paramref name="utc"/> in the viewer's zone. </summary>
    /// <param name="utc"> A UTC time. </param>
    public DateOnly? LocalDateOf(DateTime utc) => Zone == null ? null : LocalDate(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    private static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
}

/******************************************************************
 *  Evidence
 ******************************************************************/

/// <summary>
///     The per-title part of <c>/home</c>: each card's evidence (overview ≤ 300 characters, tagline, three cast
///     names, directors and creators, whether trailers exist, ratings), stage artwork (textless backdrops, logo tone —
///     also on the episode's show and season refs), show facts (NextUp episode and play target, regular season count,
///     status, end year, exact time left) and Continue chapters. Loaded for every card at once in a fixed number of
///     statements, whatever the number of cards: texts and stage facts (none of their own: read with the summaries),
///     credits (one), NextUp (at most three, shared with Continue watching through <see cref="HomeNextUp"/>, the picked
///     episodes' facts included), seasons (one), the time left of the shows the profile has started (one, only when such a
///     show is on the page) and Continue versions (one).
///     <para><b>Policy.</b> Every statement starts from <see cref="PlayerPolicy"/> or from card ids that came through it:
///     credits only of visible titles (an episode's: its visible show's), NextUp and the show aggregates only over
///     episodes and seasons the profile may see, chapters only from versions in libraries it may use (the rule of
///     <see cref="PlayerPolicy.VersionsOf"/>). Nothing here names a title the profile cannot see.</para>
/// </summary>
public sealed class HomeEvidence
{
    /// <summary> Longest overview a card carries, in text elements (user-perceived characters), its ellipsis included. </summary>
    public const int OverviewMax = 300;

    /// <summary>
    ///     Code points of a card's overview read from the database (a margin over <see cref="OverviewMax"/>
    ///     text elements — an element can be several code points, a combining mark or an emoji sequence).
    /// </summary>
    internal const int OverviewPrefetch = 600;

    /// <summary> Cast names a card carries. </summary>
    public const int CastPreviewSize = 3;

    /// <summary> Directors / creators a card carries. </summary>
    public const int CrewPreviewSize = 2;

    private HomeEvidence(Dictionary<int, HomeItemView> items, Dictionary<int, IReadOnlyList<ChapterView>> chapters, Dictionary<int, string?> fullOverviews,
                         Dictionary<int, ItemSummaryView> plain, Dictionary<int, Snacks.MediaServer.Playback.Extras.TrickplaySource>? continueFiles = null)
    {
        Items         = items;
        Chapters      = chapters;
        FullOverviews = fullOverviews;
        Plain         = plain;
        ContinueFiles = continueFiles ?? new Dictionary<int, Snacks.MediaServer.Playback.Extras.TrickplaySource>();
    }

    /// <summary>
    ///     The version each Continue movie or episode resumes (the same choice as its <see cref="Chapters"/>: a version in a
    ///     library the profile may use), as trickplay facts.
    /// </summary>
    public IReadOnlyDictionary<int, Snacks.MediaServer.Playback.Extras.TrickplaySource> ContinueFiles { get; }

    /// <summary>
    ///     The duration of the version Resume plays, per Continue card and per in-progress hero card (movies,
    ///     episodes): their <c>durationSeconds</c>, so a card's progress (<c>userState.positionSeconds</c> is in that version's terms)
    ///     reads against the same version. Before, it was the default version's: 56 s of a 90 s cut showed 93 % on a 60 s default.
    /// </summary>
    public IReadOnlyDictionary<int, double> ResumedDurations { get; private set; } = new Dictionary<int, double>();

    /// <summary> The default version (<c>LibraryFile.Id</c>) of each card that has one (movies, episodes). </summary>
    public IReadOnlyDictionary<int, int> DefaultFiles { get; private set; } = new Dictionary<int, int>();

    /// <summary> The ready motion preview of each card that has one (set by <see cref="HomeQuery"/> when it has the extras). </summary>
    public IReadOnlyDictionary<int, HomePreview> Previews { get; internal set; } = new Dictionary<int, HomePreview>();

    /// <summary> The ready session-free trickplay reference of Continue cards (set by <see cref="HomeQuery"/> when it has the extras). </summary>
    public IReadOnlyDictionary<int, Snacks.MediaServer.Playback.Extras.TrickplayManifest> ContinueTrickplay { get; internal set; }
        = new Dictionary<int, Snacks.MediaServer.Playback.Extras.TrickplayManifest>();

    /// <summary> The card of each visible id (no reason and no chapters yet: those depend on the row). </summary>
    public IReadOnlyDictionary<int, HomeItemView> Items { get; }

    /// <summary>
    ///     The plain summary of each visible id (no stage artwork): what a later card of a title already shown carries
    ///     (<see cref="HomeItemView.EvidenceFrom"/>).
    /// </summary>
    public IReadOnlyDictionary<int, ItemSummaryView> Plain { get; }

    /// <summary> Chapters of the Continue leaves that have any. </summary>
    public IReadOnlyDictionary<int, IReadOnlyList<ChapterView>> Chapters { get; }

    /// <summary> The whole synopsis of the hero's titles (<c>FeaturedItem.overview</c> keeps its full text). </summary>
    public IReadOnlyDictionary<int, string?> FullOverviews { get; }

    /// <summary> Loads the cards of <paramref name="ids"/>: their summaries and evidence. </summary>
    /// <param name="db"> The context. </param>
    /// <param name="principal"> The profile. </param>
    /// <param name="ids"> The cards' ids (only those the profile may see become cards). </param>
    /// <param name="continueIds"> The Continue row's ids (their chapters are loaded). </param>
    /// <param name="featuredIds"> The hero's ids (their whole synopsis is kept as well). </param>
    /// <param name="nextUp"> The page's NextUp episodes (<see cref="HomeNextUp"/>: shows read by Continue watching are not read again). </param>
    /// <param name="cancellationToken"> Cancellation. </param>
    public static async Task<HomeEvidence> LoadAsync(MediaServerDbContext db, PlayerPrincipal principal, IReadOnlyList<int> ids,
                                                     IReadOnlyCollection<int> continueIds, IReadOnlyCollection<int> featuredIds, HomeNextUp nextUp,
                                                     CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(featuredIds);
        ArgumentNullException.ThrowIfNull(nextUp);

        // ---- the summaries, with the texts and stage facts of the cards and the stage facts of their parent/grandparent refs ----
        // Read in the summary's own statements (ItemSummaries.LoadAsync with extras), not in a statement of their
        // own over the same ids (each statement costs a small library's /home about 0.1 ms).
        var hero = featuredIds.Distinct().ToArray();
        var (summaries, cardFacts, refFacts) = await ItemSummaries.LoadAsync(db, principal, ids, CardFacts(hero), RefFacts, cancellationToken);
        if (summaries.Count == 0)
            return new HomeEvidence(new Dictionary<int, HomeItemView>(), new Dictionary<int, IReadOnlyList<ChapterView>>(), new Dictionary<int, string?>(),
                                    new Dictionary<int, ItemSummaryView>());
        var tokens = PlayerArtworkTokens.For(db);
        var facts  = new Dictionary<int, Facts>(cardFacts);
        foreach (var (id, stage) in refFacts) facts.TryAdd(id, stage);   // a title both card and ref keeps its card's (a superset)

        // ---- credits: three cast, directors and creators of movies and shows (an episode shows its show's) ----
        var creditHolders = summaries.Where(s => s.Type is "movie" or "show").Select(s => s.Id)
                                     .Concat(summaries.Where(s => s.Type == "episode" && s.Grandparent != null).Select(s => s.Grandparent!.Id))
                                     .Distinct().ToArray();
        var credits = creditHolders.Length == 0 ? new Dictionary<int, People>() : await CreditsAsync(db, creditHolders, cancellationToken);

        // ---- shows: NextUp episode and play target, season count, time left (of the shows the profile has started) ----
        var showIds  = summaries.Where(s => s.Type == "show").Select(s => s.Id).ToList();
        var runtimes = summaries.Where(s => s.Type == "show").ToDictionary(s => s.Id, s => s.RuntimeMinutes);
        var started  = summaries.Where(s => s.Type == "show" && (s.UserState.WatchedLeafCount > 0 || s.UserState.LastPlayedAt != null))
                                .Select(s => s.Id).ToList();
        var shows    = await ShowFactsAsync(db, principal, showIds, started, runtimes, nextUp, cancellationToken);

        // ---- Continue movies and episodes: the chapters of the version they resume ----
        var leaves   = summaries.Where(s => continueIds.Contains(s.Id) && (s.Type is "movie" or "episode")).Select(s => s.Id).Distinct().ToList();
        // Also the hero's movies and episodes in progress — their cards' duration is the version Resume
        // plays, like the Continue cards' (their chapters and trickplay stay Continue's).
        var heroLeaves = summaries.Where(s => hero.Contains(s.Id) && (s.Type is "movie" or "episode") && s.UserState.PositionSeconds > 0 && !leaves.Contains(s.Id))
                                  .Select(s => s.Id).Distinct().ToList();
        var (chapters, resumedFiles) = await ContinueVersionsAsync(db, principal, [.. leaves, .. heroLeaves], facts, cancellationToken);
        var continueFiles = resumedFiles.Where(f => leaves.Contains(f.Key)).ToDictionary(f => f.Key, f => f.Value);

        // A show's nextEpisode carries the same userState as that episode's own card of this page (its resume frame
        // included), so a client's per-item state is never overwritten by a copy without it.
        var frames = summaries.Where(x => x.UserState.ResumeFrame != null).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().UserState.ResumeFrame!);
        var items = new Dictionary<int, HomeItemView>(summaries.Count);
        foreach (var summary in summaries)
        {
            facts.TryGetValue(summary.Id, out var own);
            var holder = summary.Type == "episode" ? summary.Grandparent?.Id : summary.Id;
            var people = holder is { } h && credits.TryGetValue(h, out var found) ? found : People.None;
            shows.TryGetValue(summary.Id, out var show);
            var isShow = summary.Type == "show";
            var ended  = isShow && own?.Status is { } status
                         && (status.Equals("Ended", StringComparison.OrdinalIgnoreCase) || status.Equals("Canceled", StringComparison.OrdinalIgnoreCase)
                             || status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase));

            items[summary.Id] = new HomeItemView(summary with
            {
                Artwork     = Stage(summary.Artwork, own, tokens),
                Parent      = summary.Parent is { } parent ? parent with { Artwork = Stage(parent.Artwork, facts.GetValueOrDefault(parent.Id), tokens) } : null,
                Grandparent = summary.Grandparent is { } grand ? grand with { Artwork = Stage(grand.Artwork, facts.GetValueOrDefault(grand.Id), tokens) } : null,
            })
            {
                Overview         = ClipOverview(own?.Overview, own?.OverviewCut == true),
                Tagline          = string.IsNullOrWhiteSpace(own?.Tagline) ? null : own.Tagline.Trim(),
                CastPreview      = people.Cast,
                Directors        = summary.Type == "episode" ? [] : people.Directors,
                Creators         = summary.Type is "show" or "episode" ? people.Creators : [],
                HasTrailer       = (summary.Type is "movie" or "show") && own?.HasTrailer == true,
                Ratings          = summary.CommunityRating is { } rating ? [new RatingView("tmdb", rating, 10, own?.Votes)] : [],
                RemainingSeconds = isShow ? show?.RemainingSeconds : LeafRemaining(summary),
                NextEpisode      = show?.Next is { } next && frames.TryGetValue(next.Id, out var frame)
                                       ? next with { UserState = next.UserState with { ResumeFrame = frame } }
                                       : show?.Next,
                PlayTarget       = show?.Play,
                SeasonCount      = isShow ? show?.Seasons ?? 0 : null,
                Status           = isShow ? own?.Status : null,
                EndYear          = ended ? own?.LastAirDate?.Year : null,
            };
        }
        var fullOverviews = hero.Where(facts.ContainsKey).ToDictionary(id => id, id => facts[id].Overview);
        return new HomeEvidence(items, chapters, fullOverviews, summaries.DistinctBy(s => s.Id).ToDictionary(s => s.Id), continueFiles)
        {
            DefaultFiles = cardFacts.Where(f => f.Value.DefaultFileId != null).ToDictionary(f => f.Key, f => f.Value.DefaultFileId!.Value),
            ResumedDurations = resumedFiles.Where(f => f.Value.DurationSeconds is > 0).ToDictionary(f => f.Key, f => f.Value.DurationSeconds!.Value),
        };
    }

    /// <summary>
    ///     What each of <paramref name="cardIds"/> (in page order) would show a motion preview of — a movie its
    ///     default version; a show the first regular episode of the season of this profile's NextUp episode (season 1 when it has
    ///     not started the show or is caught up). No statement: the cards' facts are loaded already.
    /// </summary>
    /// <param name="cardIds"> Card ids in page order (other types are skipped). </param>
    public IReadOnlyList<Snacks.MediaServer.Playback.Extras.PreviewCard> PreviewCards(IEnumerable<int> cardIds)
    {
        ArgumentNullException.ThrowIfNull(cardIds);
        var cards = new List<Snacks.MediaServer.Playback.Extras.PreviewCard>();
        foreach (var id in cardIds.Distinct())
        {
            if (!Items.TryGetValue(id, out var card)) continue;
            if (card.Type == "movie" && DefaultFiles.TryGetValue(id, out var file)) cards.Add(new(id, file, null));
            else if (card.Type == "show") cards.Add(new(id, null, card.NextEpisode is { ParentIndex: > 0 and var season } ? season : 1));
        }
        return cards;
    }

    /******************************************************************
     *  Parts
     ******************************************************************/

    /// <summary>
    ///     A card's evidence columns, read with its summary: cards read a margin of code points of the overview (to know
    ///     where to cut, in text elements); the hero's titles (<paramref name="hero"/>) keep their whole synopsis.
    /// </summary>
    private static Expression<Func<CatalogItem, Facts>> CardFacts(int[] hero) => i => new Facts
    {
        Id              = i.Id,
        Overview        = i.Overview == null ? null : hero.Contains(i.Id) ? i.Overview : i.Overview.Substring(0, OverviewPrefetch),
        OverviewCut     = i.Overview != null && !hero.Contains(i.Id) && i.Overview.Length > OverviewPrefetch,
        Tagline         = i.Tagline,
        HasTrailer      = i.TrailersJson != null && i.TrailersJson != "[]",
        Status          = i.Status,
        LastAirDate     = i.LastAirDate,
        Votes           = i.CommunityRatingVotes,
        LogoKey         = i.LogoKey,
        ArtworkMetaJson = i.ArtworkMetaJson,
        BackdropsJson   = i.BackdropsJson,
        DefaultFileId   = i.DefaultFileId,
    };

    /// <summary> A parent/grandparent ref's stage columns (its textless backdrops and logo tone), read with the ref. </summary>
    private static readonly Expression<Func<CatalogItem, Facts>> RefFacts = i => new Facts
    {
        Id = i.Id, LogoKey = i.LogoKey, ArtworkMetaJson = i.ArtworkMetaJson, BackdropsJson = i.BackdropsJson,
    };

    private sealed class Facts
    {
        public int Id { get; init; }
        public string? Overview { get; init; }
        public bool OverviewCut { get; init; }
        public string? Tagline { get; init; }
        public bool HasTrailer { get; init; }
        public string? Status { get; init; }
        public DateOnly? LastAirDate { get; init; }
        public int? Votes { get; init; }
        public string? LogoKey { get; init; }
        public string? ArtworkMetaJson { get; init; }
        public string? BackdropsJson { get; init; }
        public int? DefaultFileId { get; init; }
    }

    private sealed record People(IReadOnlyList<PersonRefView> Cast, IReadOnlyList<string> Directors, IReadOnlyList<string> Creators)
    {
        public static People None { get; } = new([], [], []);
    }

    private sealed record ShowFacts(NextEpisodeView? Next, PlayTargetView? Play, int Seasons, double? RemainingSeconds);

    /// <summary>
    ///     A started show's time left, summed in SQL over its default versions (files): <see cref="Seconds"/> over the files
    ///     with a known length; <see cref="Unknown"/> episodes on the other unwatched files (no duration, no runtime), whose
    ///     runtimes known so far less their positions are <see cref="UnknownSeconds"/>.
    /// </summary>
    private sealed class ShowLeft
    {
        public int ShowId { get; init; }
        public int Files { get; init; }
        public double Seconds { get; init; }
        public int Unknown { get; init; }
        public double UnknownSeconds { get; init; }
    }

    private static ArtworkView Stage(ArtworkView artwork, Facts? facts, PlayerArtworkTokens tokens)
        => facts == null ? artwork : ItemSummaries.WithStage(artwork, facts.LogoKey, facts.ArtworkMetaJson, facts.BackdropsJson, tokens);

    /// <summary>
    ///     At most <see cref="OverviewMax"/> text elements, cut at a word with an ellipsis; blank → <see langword="null"/>.
    ///     Lengths and cuts are counted in text elements (extended grapheme clusters), not UTF-16 units — a
    ///     cut never splits a letter from its marks (Thai, Devanagari), an emoji ZWJ sequence or a flag, and an overview of
    ///     at most 300 user-perceived characters is never cut because some of them are astral. Without a space in the second
    ///     half (Japanese, Chinese, Thai) the cut falls on a text-element boundary. The ellipsis is direction-neutral: a
    ///     client renders the overview with <c>dir="auto"</c>.
    /// </summary>
    /// <param name="text"> The overview (possibly already cut at <see cref="OverviewPrefetch"/> code points by the query). </param>
    /// <param name="truncated"> Whether the query cut it: then it is clipped whatever its length, and its last element is dropped. </param>
    internal static string? ClipOverview(string? text, bool truncated = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        var starts = StringInfo.ParseCombiningCharacters(value);   // UTF-16 start of every text element
        if (!truncated && starts.Length <= OverviewMax) return value;
        // A code-point cut can end inside a text element (a base letter without its mark): never keep the last one then.
        var usable = truncated ? starts.Length - 1 : starts.Length;
        var keep = Math.Max(0, Math.Min(usable, OverviewMax - 1));   // elements before the ellipsis
        int At(int element) => element < starts.Length ? starts[element] : value.Length;
        var cut = -1;
        for (var e = Math.Min(keep, starts.Length - 1); e >= Math.Min(OverviewMax / 2, (keep + 1) / 2); e--)
        {
            if (char.IsWhiteSpace(value, starts[e])) { cut = starts[e]; break; }
        }
        if (cut < 0) cut = At(keep);
        return value[..cut].TrimEnd().TrimEnd(',', ';', ':', '-', '–', '—') + "…";
    }

    /// <summary>
    ///     A movie or episode's duration minus this profile's resume position (the whole duration when not in progress). In
    ///     progress, the duration of the version the position was saved in (<see cref="UserStateView.DurationSeconds"/>) when known.
    /// </summary>
    private static double? LeafRemaining(ItemSummaryView summary)
    {
        if (summary.Type is not ("movie" or "episode")) return null;
        var state = summary.UserState;
        var total = !state.Completed && state.PositionSeconds > 0 && state.DurationSeconds is > 0 ? state.DurationSeconds
                  : summary.DurationSeconds is > 0 ? summary.DurationSeconds : summary.RuntimeMinutes is > 0 ? summary.RuntimeMinutes * 60.0 : null;
        if (total is not { } seconds) return null;
        return !state.Completed && state.PositionSeconds > 0 ? Math.Max(0, seconds - state.PositionSeconds) : seconds;
    }

    /// <summary> Three cast names, two directors and two creators per holder, in billing order (one statement). </summary>
    private static async Task<Dictionary<int, People>> CreditsAsync(MediaServerDbContext db, int[] holders, CancellationToken cancellationToken)
    {
        var rows = await (from credit in db.Credits.AsNoTracking()
                          where holders.Contains(credit.CatalogItemId)
                                && ((credit.Kind == CreditKind.Cast
                                     && db.Credits.Count(other => other.CatalogItemId == credit.CatalogItemId && other.Kind == CreditKind.Cast
                                                                  && (other.Order < credit.Order || (other.Order == credit.Order && other.Id < credit.Id)))
                                        < CastPreviewSize)
                                    // Jobs as published, any casing (as the detail page reads them; SQLite LIKE ignores ASCII case).
                                    || (credit.Kind == CreditKind.Crew && (EF.Functions.Like(credit.Job, "director") || EF.Functions.Like(credit.Job, "creator"))))
                          join person in db.People.AsNoTracking() on credit.PersonId equals person.Id
                          orderby credit.CatalogItemId, credit.Order, credit.Id
                          select new { credit.CatalogItemId, credit.Kind, credit.Job, credit.PersonId, person.Name })
                         .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.CatalogItemId).ToDictionary(g => g.Key, g => new People(
            g.Where(r => r.Kind == CreditKind.Cast).DistinctBy(r => r.PersonId).Take(CastPreviewSize).Select(r => new PersonRefView(r.PersonId, r.Name)).ToList(),
            g.Where(r => r.Kind == CreditKind.Crew && string.Equals(r.Job, "Director", StringComparison.OrdinalIgnoreCase))
             .Select(r => r.Name).Distinct(StringComparer.Ordinal).Take(CrewPreviewSize).ToList(),
            g.Where(r => r.Kind == CreditKind.Crew && string.Equals(r.Job, "Creator", StringComparison.OrdinalIgnoreCase))
             .Select(r => r.Name).Distinct(StringComparer.Ordinal).Take(CrewPreviewSize).ToList()));
    }

    /// <summary>
    ///     For each show: its NextUp (<see cref="NextUpResolver.Pick"/> with the first episode when never watched — the show
    ///     page's <c>nextEpisode</c>), its play target (NextUp, or the first episode again once caught up — the hero's
    ///     rule), its regular seasons with an available episode, and — for the shows the profile has started — the exact
    ///     time left (<see cref="TimeLeft"/>). Everything through <see cref="PlayerPolicy"/>.
    /// </summary>
    /// <remarks>
    ///     The time left is read for the shows the profile
    ///     has started only (an episode watched, or a play recorded on the show; reading every show cost <c>/home</c> a third more) — the case the stage's facts line shows
    ///     ("4 h 50 m left"); a show not started shows its season count. One statement over those shows' default
    ///     versions (grouped by file, so a multi-episode file counts once), none when no started show is on the page.
    /// </remarks>
    private static async Task<Dictionary<int, ShowFacts>> ShowFactsAsync(MediaServerDbContext db, PlayerPrincipal principal, List<int> showIds,
                                                                         List<int> startedIds, IReadOnlyDictionary<int, int?> runtimes, HomeNextUp nextUp,
                                                                         CancellationToken cancellationToken)
    {
        if (showIds.Count == 0) return new Dictionary<int, ShowFacts>();
        var ids = showIds.ToArray();
        // Normally read already, with Continue watching's shows (one NextUp pass per page).
        await nextUp.EnsureAsync(db, principal, showIds, cancellationToken);

        var picks = new Dictionary<int, (NextUpPick? Next, NextUpPick? Play)>();
        foreach (var showId in showIds.Distinct())
        {
            var episodes = nextUp.EpisodesOf(showId);
            if (episodes.Count == 0) continue;
            var next = NextUpResolver.Pick(episodes, firstWhenUnwatched: true);
            var play = next ?? NextUpResolver.Pick(episodes.Select(e => e with { Completed = false, PositionSeconds = 0, LastPlayedAt = null }).ToList(), true);
            picks[showId] = (next, play);
        }
        // The picked episodes with this profile's state on them (nextEpisode.userState: a client reads it like any item's) — one of
        // the show's decisive episodes, read with them (EpisodeDetails, not a statement of its own).
        EpisodeFacts? Picked(int showId, NextUpPick? pick)
            => pick == null ? null : nextUp.EpisodesOf(showId).FirstOrDefault(e => e.Id == pick.EpisodeId && e.Details != null);

        // A show's children are its seasons (no type term: it would steer SQLite to the type index, every season of the catalog).
        var seasons = await PlayerPolicy.Items(db, principal)
            .Where(s => s.ParentId != null && ids.Contains(s.ParentId.Value) && s.Index > 0 && s.IsAvailable)
            .GroupBy(s => s.ParentId!.Value).Select(g => new { ShowId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.ShowId, g => g.Count, cancellationToken);

        var left = await TimeLeftAsync(db, principal, startedIds, cancellationToken);

        var result = new Dictionary<int, ShowFacts>();
        foreach (var showId in showIds)
        {
            picks.TryGetValue(showId, out var pick);
            NextEpisodeView? next = null;
            if (pick.Next is { } n && Picked(showId, n) is { Details: { } e } ne)
            {
                var position = n.Resume ? n.PositionSeconds : 0;
                next = new NextEpisodeView(ne.Id, e.Title, e.ParentIndex, ne.Index, e.RuntimeMinutes, ne.DurationSeconds, e.ReleaseDate, position,
                                           ne.DurationSeconds is { } d ? Math.Max(0, d - position) : null)
                {
                    UserState = new UserStateView
                    {
                        PositionSeconds = ne.PositionSeconds, Completed = ne.Completed, InMyList = e.InMyList, PlayCount = e.PlayCount,
                        LastPlayedAt = ne.LastPlayedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                    },
                };
            }
            PlayTargetView? play = null;
            if (pick.Play is { } p && Picked(showId, p) is { Details: { } pd } pe)
            {
                var code = string.Create(CultureInfo.InvariantCulture, $"S{pd.ParentIndex ?? 0} · E{pe.Index ?? 0}");
                play = new PlayTargetView(pe.Id, (p.Resume ? "Resume " : "Play ") + code, p.Resume ? p.PositionSeconds : 0, pe.DurationSeconds);
            }
            var remaining = left.TryGetValue(showId, out var sums) ? TimeLeft(sums, runtimes.GetValueOrDefault(showId)) : null;
            result[showId] = new ShowFacts(next, play, seasons.GetValueOrDefault(showId), remaining);
        }
        return result;
    }

    /// <summary>
    ///     The time left of each started show (<see cref="TimeLeft"/>): one statement, none when <paramref name="startedIds"/>
    ///     is empty. Its visible, available regular episodes are grouped by default version (file) — a multi-episode file
    ///     counts once, at its own duration (each of its episodes carries it), less the furthest resume position on it, and
    ///     not at all once any of its episodes is watched (NextUp moves past the whole file) — and the files summed per show.
    /// </summary>
    private static async Task<Dictionary<int, ShowLeft>> TimeLeftAsync(MediaServerDbContext db, PlayerPrincipal principal, List<int> startedIds,
                                                                      CancellationToken cancellationToken)
    {
        if (startedIds.Count == 0) return new Dictionary<int, ShowLeft>();
        var ids    = startedIds.ToArray();
        var userId = principal.UserId;
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        // A show's grandchildren are its episodes: no type term (it would steer SQLite to the type index, every episode).
        var files = from e in PlayerPolicy.Items(db, principal)
                    where e.GrandparentId != null && ids.Contains(e.GrandparentId.Value) && e.ParentIndex > 0 && e.IsAvailable
                    join state in states on e.Id equals state.CatalogItemId into joined
                    from s in joined.DefaultIfEmpty()
                    group new
                    {
                        e.DurationSeconds,
                        Runtime  = e.RuntimeMinutes == null ? (double?)null : e.RuntimeMinutes * 60.0,
                        NoLength = e.DurationSeconds == null && e.RuntimeMinutes == null ? 1 : 0,
                        Position = s == null ? 0.0 : s.PositionSeconds,
                        Done     = s != null && s.Completed ? 1 : 0,
                    } by new { Show = e.GrandparentId!.Value, File = e.DefaultFileId ?? -e.Id } into g
                    select new
                    {
                        g.Key.Show,
                        Duration = g.Max(x => x.DurationSeconds),
                        Runtime  = g.Sum(x => x.Runtime) ?? 0.0,
                        NoLength = g.Sum(x => x.NoLength),
                        Position = g.Max(x => x.Position),
                        Done     = g.Max(x => x.Done),
                    };
        return await (from f in files
                      group f by f.Show into g
                      select new ShowLeft
                      {
                          ShowId  = g.Key,
                          Files   = g.Count(),
                          Seconds = g.Sum(f => f.Done > 0 ? 0.0
                                               : f.Duration != null ? (f.Duration > f.Position ? f.Duration.Value - f.Position : 0.0)
                                               : f.NoLength == 0 ? (f.Runtime > f.Position ? f.Runtime - f.Position : 0.0)
                                               : 0.0),
                          Unknown        = g.Sum(f => f.Done == 0 && f.Duration == null && f.NoLength > 0 ? f.NoLength : 0),
                          UnknownSeconds = g.Sum(f => f.Done == 0 && f.Duration == null && f.NoLength > 0 ? f.Runtime - f.Position : 0.0),
                      })
                     .ToDictionaryAsync(l => l.ShowId, cancellationToken);
    }

    /// <summary>
    ///     A started show's exact time left (<see cref="TimeLeftAsync"/>): the files with a known length, plus — for
    ///     episodes with neither a duration nor a runtime — the show's typical runtime each. <see langword="null"/> when
    ///     such a length is unknown, or when the show has no visible available regular episode (unavailable on My List, or
    ///     none the profile may see).
    /// </summary>
    /// <param name="left"> The show's sums. </param>
    /// <param name="showRuntime"> The show's runtime in minutes (a typical episode). </param>
    private static double? TimeLeft(ShowLeft left, int? showRuntime)
    {
        if (left.Files == 0) return null;
        if (left.Unknown == 0) return left.Seconds;
        return showRuntime is > 0 and var minutes ? left.Seconds + Math.Max(0, left.UnknownSeconds + left.Unknown * minutes * 60.0) : null;
    }

    /// <summary>
    ///     Chapters of the version each Continue leaf resumes — session create's choice: the version this
    ///     profile last played when it is present in a library the profile may use, else the default version when it is,
    ///     else the best present version there (<see cref="VersionViews.ForItemAsync"/>'s order) — one statement. Also
    ///     that version's trickplay facts (its Continue card's session-free reference is of the version Resume plays).
    /// </summary>
    private static async Task<(Dictionary<int, IReadOnlyList<ChapterView>> Chapters, Dictionary<int, Snacks.MediaServer.Playback.Extras.TrickplaySource> Files)>
        ContinueVersionsAsync(MediaServerDbContext db, PlayerPrincipal principal, List<int> leafIds, IReadOnlyDictionary<int, Facts> facts,
                              CancellationToken cancellationToken)
    {
        var resumed = new Dictionary<int, Snacks.MediaServer.Playback.Extras.TrickplaySource>();
        if (leafIds.Count == 0) return (new Dictionary<int, IReadOnlyList<ChapterView>>(), resumed);
        var ids = leafIds.ToArray();
        var userId = principal.UserId;
        IQueryable<LibraryFile> files = db.LibraryFiles.AsNoTracking();
        if (principal.Policy is { AllLibraries: false } policy)
        {
            var allowed = policy.LibraryIds.ToArray();
            var members = db.LibraryFileMembers;
            files = files.Where(file => members.Any(member => member.LibraryFileId == file.Id && allowed.Contains(member.LibraryId)));
        }
        var states = db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == userId);
        var rows = await (from link in db.CatalogItemFiles.AsNoTracking()
                          where ids.Contains(link.CatalogItemId)
                          join file in files on link.LibraryFileId equals file.Id
                          join state in states on link.CatalogItemId equals state.CatalogItemId into joined
                          from s in joined.DefaultIfEmpty()
                          select new
                          {
                              link.CatalogItemId, file.Id, file.Width, file.Height, file.HdrFormat, file.Bitrate, file.IsStackedPart,
                              Present = file.MissingSince == null, file.ChaptersJson, LastFileId = s == null ? null : s.LastFileId,
                              // The trickplay facts of the version (its content key).
                              file.Size, file.Mtime, file.Container, file.StartTimeSeconds, file.DurationSeconds, file.SarNum, file.SarDen, file.Rotation,
                              file.ColorTransfer, file.ColorSpace, file.DolbyVisionProfile, file.Kind, file.VideoCodec,
                          })
                         .ToListAsync(cancellationToken);
        var result = new Dictionary<int, IReadOnlyList<ChapterView>>();
        foreach (var group in rows.GroupBy(r => r.CatalogItemId))
        {
            var defaultFileId = facts.GetValueOrDefault(group.Key)?.DefaultFileId;
            var lastFileId = group.First().LastFileId;
            var preferred = group.FirstOrDefault(f => f.Present && lastFileId != null && f.Id == lastFileId)
                            ?? group.FirstOrDefault(f => f.Present && f.Id == defaultFileId)
                            ?? group.OrderBy(f => new VersionFacts(f.Id, f.Width, f.Height, f.HdrFormat, f.Bitrate, f.IsStackedPart, f.Present), VersionPreference.BestFirst)
                                    .First();
            var chapters = StoredJson.DeserializeList<StoredChapter>(preferred.ChaptersJson).Select(c => new ChapterView(c.Start, c.End, c.Title)).ToList();
            if (chapters.Count > 0) result[group.Key] = chapters;
            if (preferred.Present)
                resumed[group.Key] = new Snacks.MediaServer.Playback.Extras.TrickplaySource(
                    preferred.Id, preferred.Size, preferred.Mtime, preferred.Container, preferred.StartTimeSeconds, preferred.DurationSeconds, preferred.Width,
                    preferred.Height, preferred.SarNum, preferred.SarDen, preferred.Rotation, preferred.HdrFormat, preferred.ColorTransfer, preferred.ColorSpace,
                    preferred.DolbyVisionProfile,
                    preferred.Kind == LibraryFileKind.Video && !string.IsNullOrEmpty(preferred.VideoCodec) && preferred.Width > 0 && preferred.Height > 0);
        }
        return (result, resumed);
    }
}

/// <summary> A card's ready motion preview. </summary>
/// <param name="Url"> <c>/api/media/v1/previews/{key}.mp4</c>. </param>
/// <param name="Poster"> Its first frame (an artwork token URL), or null. </param>
public sealed record HomePreview(string Url, string? Poster);

/******************************************************************
 *  Reasons
 ******************************************************************/

/// <summary>
///     Why each row and each title is on Home — only what can be computed honestly from the library
///     and this profile's own state (never another profile's viewing; no recommendation is invented). Item reasons follow
///     the player's rule order exactly, so the server and the client agree on the kind:
///     <list type="number">
///         <item><b>continue</b> (Continue row or in progress, movie/episode): "34 min left", "S2 E4 · 34 min left"; at
///               position 0 in Continue, <b>nextEpisode</b>: "Next episode · S2 E4";</item>
///         <item><b>newEpisode</b>: "New episode" / "2 new episodes" (unwatched episodes added since the profile last
///               watched the show or listed it);</item>
///         <item><b>episodesLeft</b>: "6 episodes left" (a show part watched);</item>
///         <item><b>recentlyAdded</b> (recently-added rows and the hero, within 14 days): "Added today", "Added
///               yesterday", "Added Tuesday", "Added Oct 18"; for a show added earlier whose newest episode is new,
///               "New episode Tuesday";</item>
///         <item><b>inMyList</b>: "On your list" (not watched);</item>
///         <item><b>watched</b>: "Watched today" … "Watched last week", "Watched in March".</item>
///     </list>
///     Texts that name a day need the viewer's zone (<see cref="HomeOptions.TimeZone"/>); without one they are
///     <see langword="null"/> (the kind stays). The ends-at time ("ends 10:42 PM") is always the client's. Texts are at
///     most 60 characters. Row reasons add a chip only when it says something the heading does not ("3 added in the past
///     week", "4 new episodes"); <c>anchorItemId</c> is reserved for future rows and is only ever a visible card.
/// </summary>
public static class HomeReasons
{
    /// <summary> Source of every rule-based reason. </summary>
    public const string RulesSource = "rules";

    /// <summary> Longest reason text. </summary>
    public const int TextMax = 60;

    /// <summary> The recently-added window of item reasons. </summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromDays(14);

    /// <summary> The window of the recently-added rows' chip. </summary>
    public static readonly TimeSpan WeekWindow = TimeSpan.FromDays(7);

    /// <summary> Row priorities (higher first; the rows are already sent in this order). </summary>
    private static int PriorityOf(string rowId) => rowId switch
    {
        "continue"      => 100,
        "recent-movies" => 90,
        "recent-shows"  => 85,
        "mylist"        => 80,
        "recent-music"  => 40,
        "recent-albums" => 30,
        _               => 50,   // genre rows
    };

    /// <summary> The card of <paramref name="itemId"/> in row <paramref name="rowId"/>: its reason, and its chapters in Continue. </summary>
    /// <param name="evidence"> The page's evidence. </param>
    /// <param name="itemId"> A card id in <see cref="HomeEvidence.Items"/>. </param>
    /// <param name="rowId"> The row id (<c>featured</c> for the hero). </param>
    /// <param name="clock"> The build's clock. </param>
    /// <param name="newestEpisode"> Newest visible episode per show of the "New episodes" row. </param>
    public static HomeItemView Card(HomeEvidence evidence, int itemId, string rowId, HomeClock clock, IReadOnlyDictionary<int, DateTime> newestEpisode)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var item = evidence.Items[itemId];
        // A Continue or hero card's duration — and its "min left" — is the version Resume plays.
        if (rowId is "continue" or "featured" && evidence.ResumedDurations.TryGetValue(itemId, out var resumed)) item = item with { DurationSeconds = resumed };
        return item with
        {
            Reason   = ReasonFor(item, rowId, clock, newestEpisode),
            Chapters = rowId == "continue" && evidence.Chapters.TryGetValue(itemId, out var chapters) ? chapters : null,
            // Only Continue cards carry a trickplay reference (the version Resume plays, ready only).
            Trickplay = rowId == "continue" && evidence.ContinueTrickplay.TryGetValue(itemId, out var trickplay) ? trickplay : null,
            // Every card but Continue's carries the title's ready preview (the player never plays one on a Continue card).
            PreviewUrl    = rowId != "continue" && evidence.Previews.TryGetValue(itemId, out var preview) ? preview.Url : null,
            PreviewPoster = rowId != "continue" && evidence.Previews.TryGetValue(itemId, out var still) ? still.Poster : null,
        };
    }

    /// <summary>
    ///     A later card of a title an earlier card of this response already carries (each title's evidence is
    ///     written once per response): the plain summary, its own reason and chapters, and <see cref="HomeItemView.EvidenceFrom"/>
    ///     naming the row (<c>featured</c> for the hero) whose card holds the evidence.
    /// </summary>
    /// <param name="evidence"> The page's evidence. </param>
    /// <param name="card"> The card <see cref="Card"/> built for this row. </param>
    /// <param name="firstRowId"> The row of the title's first card. </param>
    public static HomeItemView Repeat(HomeEvidence evidence, HomeItemView card, string firstRowId)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(card);
        return new HomeItemView(evidence.Plain[card.Id])
        {
            Reason = card.Reason, Chapters = card.Chapters, Trickplay = card.Trickplay, PreviewUrl = card.PreviewUrl, PreviewPoster = card.PreviewPoster,
            DurationSeconds = card.DurationSeconds, EvidenceFrom = firstRowId,
        };
    }

    /// <summary> A row with its reason, layout, priority, landing flag and tags. </summary>
    /// <param name="id"> Row id. </param>
    /// <param name="title"> Heading. </param>
    /// <param name="kind"> <c>continue</c>, <c>posters</c>, <c>squares</c>. </param>
    /// <param name="items"> The cards. </param>
    /// <param name="clock"> The build's clock. </param>
    /// <param name="newestEpisode"> Newest visible episode per show of the "New episodes" row. </param>
    public static HomeRowView RowOf(string id, string title, string kind, IReadOnlyList<HomeItemView> items, HomeClock clock,
                                    IReadOnlyDictionary<int, DateTime> newestEpisode)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(clock);
        var reason = id switch
        {
            "continue"      => Row("continue", null),
            "recent-movies" => Row("recentlyAdded", AddedThisWeek(items, clock, newestEpisode)),
            "recent-albums" => Row("recentlyAdded", AddedThisWeek(items, clock, newestEpisode)),
            "recent-shows"  => Row("newEpisodes", items.Sum(i => i.UserState.NewLeafCount ?? 0) is var fresh and > 0 ? Count(fresh, "new episode") : null),
            "mylist"        => Row("inMyList", null),
            "recent-music"  => Row("recentlyPlayed", null),
            _               => Row("genre", null),
        };
        return new HomeRowView(id, title, kind, items)
        {
            Reason   = reason,
            Layout   = HomeLayouts.Rail,
            Priority = PriorityOf(id),
            Landing  = id == "continue",
            Tags     = null,
        };
    }

    /// <summary>
    ///     A row reason anchored on a title: kept only when the anchor is one of the cards the profile may see (the seam for
    ///     future "because you watched" rows — a reason can never name a title the profile cannot see).
    /// </summary>
    /// <param name="kind"> Reason kind. </param>
    /// <param name="text"> Chip text. </param>
    /// <param name="anchorItemId"> The anchor. </param>
    /// <param name="visible"> Ids the profile may see (the page's cards). </param>
    public static HomeRowReasonView? Anchored(string kind, string? text, int anchorItemId, IReadOnlySet<int> visible)
    {
        ArgumentNullException.ThrowIfNull(visible);
        return visible.Contains(anchorItemId) ? new HomeRowReasonView(kind, Clip(text), anchorItemId, RulesSource) : null;
    }

    private static HomeRowReasonView Row(string kind, string? text) => new(kind, Clip(text), null, RulesSource);

    /// <summary> "3 added in the past week" (rolling, from the bucket start); "20+ …" when the whole capped row qualifies. </summary>
    private static string? AddedThisWeek(IReadOnlyList<HomeItemView> items, HomeClock clock, IReadOnlyDictionary<int, DateTime> newestEpisode)
    {
        var since = clock.AsOf - WeekWindow;
        var count = items.Count(i => AddedAt(i, newestEpisode) >= since);
        if (count == 0) return null;
        var plus = count == items.Count && items.Count >= HomeQuery.RowSize ? "+" : "";
        return string.Create(CultureInfo.InvariantCulture, $"{count}{plus} added in the past week");
    }

    private static DateTime AddedAt(HomeItemView item, IReadOnlyDictionary<int, DateTime> newestEpisode)
        => item.Type == "show" && newestEpisode.TryGetValue(item.Id, out var newest) && newest > item.AddedAt ? newest : item.AddedAt;

    /// <summary> The item's reason in a row (rule order of the type remarks); <see langword="null"/> when none applies. </summary>
    /// <param name="item"> The card. </param>
    /// <param name="rowId"> Row id (<c>featured</c> for the hero). </param>
    /// <param name="clock"> The build's clock. </param>
    /// <param name="newestEpisode"> Newest visible episode per show of the "New episodes" row. </param>
    public static HomeItemReasonView? ReasonFor(HomeItemView item, string rowId, HomeClock clock, IReadOnlyDictionary<int, DateTime> newestEpisode)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(clock);
        var state = item.UserState;
        var leaf = item.Type is "movie" or "episode";
        var inProgress = !state.Completed && state.PositionSeconds > 0;
        if (leaf && (rowId == "continue" || inProgress))
        {
            var code = item.Type == "episode" ? EpisodeCode(item.ParentIndex, item.Index) : "";
            if (inProgress)
            {
                var text = string.Join(" · ", new[] { code, item.RemainingSeconds is { } remaining ? Remaining(remaining) : "" }.Where(part => part.Length > 0));
                if (text.Length > 0) return Item("continue", text);
            }
            else if (item.Type == "episode" && rowId == "continue")
            {
                // The next-episode wording, exactly as the player writes it (never "Up next · S2 E4").
                return Item("nextEpisode", code.Length > 0 ? "Next episode · " + code : "Next episode");
            }
        }
        if (state.NewLeafCount is > 0 and var fresh)
            return Item("newEpisode", fresh == 1 ? "New episode" : Count(fresh, "new episode"));
        if (item.Type == "show" && state.LeafCount is { } leaves && state.WatchedLeafCount is > 0 and var watched && watched < leaves)
            return Item("episodesLeft", Count(leaves - watched, "episode") + " left");
        if ((rowId.StartsWith("recent-", StringComparison.Ordinal) && rowId != "recent-music") || rowId == "featured")
        {
            var added = AddedAt(item, newestEpisode);
            var days = clock.DaysAgo(added);
            var recent = days is { } d ? d is >= 0 and <= 14 : added >= clock.AsOf - RecentWindow;
            if (recent)
            {
                var episodeLater = item.Type == "show" && added > item.AddedAt && clock.LocalDateOf(added) != clock.LocalDateOf(item.AddedAt);
                return Item("recentlyAdded", DayText(episodeLater ? "New episode" : "Added", added, clock));
            }
        }
        var watchedAll = state.LeafCount is > 0 and var all ? (state.WatchedLeafCount ?? 0) >= all : state.Completed;
        if (state.InMyList && !watchedAll) return Item("inMyList", "On your list");
        if (watchedAll && (item.Type is "movie" or "show" or "episode") && (state.LastPlayedAt != null || state.Completed))
            return Item("watched", WatchedText(state.LastPlayedAt, clock));
        return null;
    }

    private static HomeItemReasonView Item(string kind, string? text) => new(kind, Clip(text), RulesSource);

    /// <summary> "Added today" / "yesterday" / "Tuesday" / "Oct 18" (or "New episode …"); <see langword="null"/> without a zone. </summary>
    private static string? DayText(string lead, DateTime utc, HomeClock clock)
    {
        if (clock.DaysAgo(utc) is not { } days || clock.LocalDateOf(utc) is not { } date) return null;
        var when = days switch
        {
            0    => "today",
            1    => "yesterday",
            <= 6 => date.DayOfWeek.ToString(),
            _    => ShortDate(date, clock.Today!.Value),
        };
        return lead + " " + when;
    }

    /// <summary> "Watched today" … "Watched last week" / "Watched in March"; <see langword="null"/> without a zone or a date. </summary>
    private static string? WatchedText(DateTime? lastPlayed, HomeClock clock)
    {
        if (lastPlayed is not { } utc || clock.DaysAgo(utc) is not { } days || clock.LocalDateOf(utc) is not { } date) return null;
        return days switch
        {
            < 0   => "Watched",
            0     => "Watched today",
            1     => "Watched yesterday",
            <= 6  => "Watched " + date.DayOfWeek,
            <= 13 => "Watched last week",
            _     => "Watched in " + (date.Year == clock.Today!.Value.Year
                         ? date.ToString("MMMM", CultureInfo.InvariantCulture)
                         : date.ToString("MMMM yyyy", CultureInfo.InvariantCulture)),
        };
    }

    private static string ShortDate(DateOnly date, DateOnly today)
        => date.Year == today.Year ? date.ToString("MMM d", CultureInfo.InvariantCulture) : date.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);

    /// <summary> "S2 E4" (season 0: "Special E4"; no season: "E4"), as the player writes it in reason lines. </summary>
    internal static string EpisodeCode(int? season, int? episode)
    {
        var parts = new List<string>(2);
        if (season == 0) parts.Add("Special");
        else if (season is { } s) parts.Add(string.Create(CultureInfo.InvariantCulture, $"S{s}"));
        if (episode is { } e) parts.Add(string.Create(CultureInfo.InvariantCulture, $"E{e}"));
        return string.Join(' ', parts);
    }

    /// <summary> "34 min left" (under an hour), "1h 12m left", "Less than a minute left" — the player's wording. </summary>
    internal static string Remaining(double seconds)
    {
        if (seconds < 60) return "Less than a minute left";
        if (seconds < 3600) return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.AwayFromZero))} min left");
        var minutes = Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.AwayFromZero));
        var (h, m) = (minutes / 60, minutes % 60);
        return m > 0 ? string.Create(CultureInfo.InvariantCulture, $"{h}h {m}m left") : string.Create(CultureInfo.InvariantCulture, $"{h}h left");
    }

    private static string Count(int count, string noun)
        => string.Create(CultureInfo.InvariantCulture, $"{count} {noun}{(count == 1 ? "" : "s")}");

    /// <summary> At most <see cref="TextMax"/> characters (an ellipsis when cut). </summary>
    private static string? Clip(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return text.Length <= TextMax ? text : text[..(TextMax - 1)].TrimEnd() + "…";
    }
}
