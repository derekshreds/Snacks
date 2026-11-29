using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Api.Browse;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Browse;

/// <summary>
///     The rules behind the decision-first Home: reason texts and their order (the player's own
///     order, so server and client agree on the kind), day texts only with the viewer's zone, the 300-character overview
///     cut, the <c>?tz=</c> parameter and the ETag key, anchored reasons, the genre-row floor, and a statement count that
///     does not grow with the catalog. No HTTP; synthetic titles only.
/// </summary>
public sealed class HomeRulesTests
{
    /// <summary> Saturday 31 October 2026, 15:00 UTC (bucket 12:00–18:00). </summary>
    private static readonly DateTime Now = new(2026, 10, 31, 15, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlyDictionary<int, DateTime> NoNewest = new Dictionary<int, DateTime>();

    private static HomeClock Utc => new(Now, TimeZoneInfo.Utc);

    private static HomeClock NoZone => new(Now, null);

    private static HomeItemView Card(string type, UserStateView? state = null, int? season = null, int? index = null, double? remaining = null,
                                     DateTime? added = null, int id = 1)
        => new(new ItemSummaryView
        {
            Id = id, Type = type, Title = "Synthetic Title", SortTitle = "synthetic title", Genres = [], Artwork = new ArtworkView(), Badges = [],
            UserState = state ?? new UserStateView(), ParentIndex = season, Index = index, DurationSeconds = type is "movie" or "episode" ? 2400 : null,
            AddedAt = added ?? Now.AddYears(-1),
        })
        {
            RemainingSeconds = remaining,
        };

    private static (string? Kind, string? Text) Reason(HomeItemView card, string row, HomeClock? clock = null, IReadOnlyDictionary<int, DateTime>? newest = null)
    {
        var reason = HomeReasons.ReasonFor(card, row, clock ?? Utc, newest ?? NoNewest);
        reason?.Source.Should().Be("rules");
        reason?.Text?.Length.Should().BeLessThanOrEqualTo(60);
        return (reason?.Kind, reason?.Text);
    }

    /******************************************************************
     *  Reasons
     ******************************************************************/

    [Fact]
    public void Continue_reasons_say_the_time_left_or_the_next_episode()
    {
        Reason(Card("movie", new UserStateView { PositionSeconds = 600 }, remaining: 4800), "continue").Should().Be(("continue", "1h 20m left"));
        Reason(Card("episode", new UserStateView { PositionSeconds = 360 }, 2, 4, remaining: 2040), "continue").Should().Be(("continue", "S2 E4 · 34 min left"));
        Reason(Card("episode", new UserStateView { PositionSeconds = 360 }, 2, 4, remaining: 2040), "recent-shows")
            .Should().Be(("continue", "S2 E4 · 34 min left"), "in progress wins in any row, as in the player");
        // Word for word as the player (views/home-reasons.js) writes it ("Next episode", never "Up next · …").
        Reason(Card("episode", null, 2, 5, remaining: 2400), "continue").Should().Be(("nextEpisode", "Next episode · S2 E5"));
        Reason(Card("episode", null, 0, 3, remaining: 2400), "continue").Should().Be(("nextEpisode", "Next episode · Special E3"));
        Reason(Card("episode", null, null, null, remaining: 2400), "continue").Should().Be(("nextEpisode", "Next episode"));
        Reason(Card("episode", null, 2, 5, remaining: 2400), "genre:Drama").Should().Be(((string?)null, (string?)null), "the next-up wording only in Continue");
        Reason(Card("movie", new UserStateView { PositionSeconds = 2390 }, remaining: 10), "continue").Should().Be(("continue", "Less than a minute left"));

        HomeReasons.Remaining(60).Should().Be("1 min left");
        HomeReasons.Remaining(3540).Should().Be("59 min left");
        HomeReasons.Remaining(3600).Should().Be("1h left");
        HomeReasons.Remaining(4320).Should().Be("1h 12m left");
        HomeReasons.EpisodeCode(null, 4).Should().Be("E4");
        HomeReasons.EpisodeCode(3, null).Should().Be("S3");
    }

    [Fact]
    public void Item_reasons_follow_the_players_rule_order()
    {
        // newEpisode beats episodesLeft, recentlyAdded and the list; episodesLeft beats recentlyAdded.
        var fresh = new UserStateView { NewLeafCount = 2, LeafCount = 8, WatchedLeafCount = 2, InMyList = true };
        Reason(Card("show", fresh, added: Now.AddDays(-1)), "recent-shows").Should().Be(("newEpisode", "2 new episodes"));
        Reason(Card("show", fresh with { NewLeafCount = 1 }), "mylist").Should().Be(("newEpisode", "New episode"));
        Reason(Card("show", fresh with { NewLeafCount = 0 }, added: Now.AddDays(-1)), "recent-shows").Should().Be(("episodesLeft", "6 episodes left"));
        Reason(Card("show", new UserStateView { LeafCount = 8, WatchedLeafCount = 7 }), "genre:Drama").Should().Be(("episodesLeft", "1 episode left"));

        // On your list unless watched; watched otherwise (video only).
        Reason(Card("movie", new UserStateView { InMyList = true }), "genre:Drama").Should().Be(("inMyList", "On your list"));
        var watched = new UserStateView { Completed = true, InMyList = true, LastPlayedAt = Now.AddDays(-3) };
        Reason(Card("movie", watched), "mylist").Should().Be(("watched", "Watched Wednesday"));
        Reason(Card("movie", watched with { LastPlayedAt = Now.AddDays(-10) }), "mylist").Should().Be(("watched", "Watched last week"));
        Reason(Card("movie", watched with { LastPlayedAt = new DateTime(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc) }), "mylist").Should().Be(("watched", "Watched in September"));
        Reason(Card("movie", watched with { LastPlayedAt = new DateTime(2025, 9, 2, 0, 0, 0, DateTimeKind.Utc) }), "mylist").Should().Be(("watched", "Watched in September 2025"));
        Reason(Card("movie", watched), "mylist", NoZone).Should().Be(("watched", (string?)null), "a day text needs the viewer's zone");
        Reason(Card("album", new UserStateView { LeafCount = 3, WatchedLeafCount = 3, LastPlayedAt = Now }), "recent-music")
            .Should().Be(((string?)null, (string?)null), "music is never 'watched'");
        Reason(Card("movie"), "genre:Drama").Should().Be(((string?)null, (string?)null), "no filler when nothing applies");
    }

    [Fact]
    public void Recently_added_reasons_name_the_day_only_in_the_viewers_zone()
    {
        Reason(Card("movie", added: Now.AddHours(-2)), "recent-movies").Should().Be(("recentlyAdded", "Added today"));
        Reason(Card("movie", added: Now.AddDays(-1)), "recent-movies").Should().Be(("recentlyAdded", "Added yesterday"));
        Reason(Card("movie", added: Now.AddDays(-4)), "recent-movies").Should().Be(("recentlyAdded", "Added Tuesday"));
        Reason(Card("movie", added: Now.AddDays(-10)), "recent-albums").Should().Be(("recentlyAdded", "Added Oct 21"));
        Reason(Card("movie", added: Now.AddDays(-20)), "recent-movies").Should().Be(((string?)null, (string?)null), "older than 14 days");
        Reason(Card("movie", added: Now.AddDays(-1)), "featured").Should().Be(("recentlyAdded", "Added yesterday"), "the hero blends recently added titles");
        Reason(Card("movie", added: Now.AddDays(-1)), "genre:Drama").Should().Be(((string?)null, (string?)null), "only recently-added rows and the hero");
        Reason(Card("album", added: Now.AddDays(-1)), "recent-music").Should().Be(((string?)null, (string?)null), "recently played is not recently added");

        Reason(Card("movie", added: Now.AddDays(-1)), "recent-movies", NoZone).Should().Be(("recentlyAdded", (string?)null), "the kind stays; the client words it");
        Reason(Card("movie", added: Now.AddDays(-20)), "recent-movies", NoZone).Should().Be(((string?)null, (string?)null));

        // A show added long ago whose newest (visible) episode is new.
        var show = Card("show", added: Now.AddDays(-60), id: 7);
        Reason(show, "recent-shows", newest: new Dictionary<int, DateTime> { [7] = Now.AddDays(-2) }).Should().Be(("recentlyAdded", "New episode Thursday"));
        Reason(Card("show", added: Now.AddHours(-3), id: 7), "recent-shows", newest: new Dictionary<int, DateTime> { [7] = Now.AddHours(-1) })
            .Should().Be(("recentlyAdded", "Added today"), "added with its episodes the same day");

        // The day is the viewer's: 23:30 on 31 October in Kolkata is already 1 November.
        var kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var late = new HomeClock(new DateTime(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc), kolkata);
        late.Today.Should().Be(new DateOnly(2026, 11, 1));
        late.DaysAgo(new DateTime(2026, 10, 31, 18, 0, 0, DateTimeKind.Utc)).Should().Be(1);
        HomeReasons.ReasonFor(Card("movie", added: new DateTime(2026, 10, 31, 18, 0, 0, DateTimeKind.Utc)), "recent-movies", late, NoNewest)!.Text
            .Should().Be("Added yesterday");
    }

    [Fact]
    public void Anchored_row_reasons_only_ever_name_a_visible_title()
    {
        var visible = new HashSet<int> { 10, 11 };
        HomeReasons.Anchored("becauseYouWatched", "Because you watched Synthetic", 10, visible)!.AnchorItemId.Should().Be(10);
        HomeReasons.Anchored("becauseYouWatched", "Because you watched Hidden", 99, visible).Should().BeNull("a hidden anchor drops the reason");
        HomeReasons.Anchored("becauseYouWatched", new string('x', 90), 11, visible)!.Text!.Length.Should().Be(60);
    }

    /******************************************************************
     *  Overview, tz, ETag key
     ******************************************************************/

    [Fact]
    public void Overviews_are_cut_at_a_word_within_300_characters()
    {
        HomeEvidence.ClipOverview(null).Should().BeNull();
        HomeEvidence.ClipOverview("   ").Should().BeNull();
        HomeEvidence.ClipOverview(" A short premise. ").Should().Be("A short premise.");
        var words = string.Join(' ', Enumerable.Range(0, 200).Select(i => "word" + i));
        var cut = HomeEvidence.ClipOverview(words)!;
        cut.Length.Should().BeLessThanOrEqualTo(300);
        cut.Should().EndWith("…");
        words.Should().StartWith(cut[..^1]);
        char.IsWhiteSpace(words[cut.Length - 1]).Should().BeTrue("cut at a word boundary");
        var exactly = new string('a', 300);
        HomeEvidence.ClipOverview(exactly).Should().Be(exactly);
        HomeEvidence.ClipOverview(new string('a', 400))!.Should().Be(new string('a', 299) + "…", "no space: a hard cut");
        var emoji = new string('a', 298) + "😀" + new string('b', 50);
        HomeEvidence.ClipOverview(emoji)!.Should().Be(new string('a', 298) + "😀…", "an astral character is one text element, never half of one");
        HomeEvidence.ClipOverview(new string('a', 250) + ", " + new string('b', 100))!.Should().Be(new string('a', 250) + "…", "no dangling comma");
    }

    /// <summary> Overviews are measured and cut in text elements (grapheme clusters), never inside one. </summary>
    [Fact]
    public void Overviews_are_measured_and_cut_in_text_elements()
    {
        static int Elements(string text) => new System.Globalization.StringInfo(text).LengthInTextElements;

        // At most 300 user-perceived characters is never cut, however many UTF-16 units (astral characters) it takes.
        var astral = string.Concat(Enumerable.Repeat("😀", 290));
        astral.Length.Should().Be(580);
        HomeEvidence.ClipOverview(astral).Should().Be(astral);

        // Thai: no spaces between words, vowel and tone marks combine with their base letter — a hard cut on an element boundary.
        var thai = string.Concat(Enumerable.Repeat("กิ่ง", 200));              // (ก + ิ + ่) + ง: 2 text elements, 4 code units
        var thaiCut = HomeEvidence.ClipOverview(thai)!;
        Elements(thaiCut).Should().BeLessThanOrEqualTo(300);
        thaiCut.Should().EndWith("…");
        thai.Should().StartWith(thaiCut[..^1]);
        System.Globalization.CharUnicodeInfo.GetUnicodeCategory(thai[thaiCut.Length - 1]).Should()
            .NotBe(System.Globalization.UnicodeCategory.NonSpacingMark, "the first character left out is no mark torn from its letter");
        System.Globalization.StringInfo.ParseCombiningCharacters(thai).Should().Contain(thaiCut.Length - 1, "the cut is at a text element boundary");

        // An emoji ZWJ sequence (family: 5 code points, 8 UTF-16 units) and a flag (2 regional indicators) stay whole.
        const string family = "👨‍👩‍👧", flag = "🇩🇪";
        var sequences = string.Concat(Enumerable.Repeat(family + flag, 160));
        var sequenceCut = HomeEvidence.ClipOverview(sequences)!;
        Elements(sequenceCut).Should().BeLessThanOrEqualTo(300);
        sequenceCut[..^1].Should().EndWith(Elements(sequenceCut) % 2 == 0 ? family : flag, "the last kept element is a whole sequence");
        sequences.Should().StartWith(sequenceCut[..^1]);

        // Hebrew (RTL): cut at a word, the ellipsis appended at the logical end (a client renders it with dir="auto").
        var hebrew = string.Join(' ', Enumerable.Repeat("שלום עולם", 60));
        var hebrewCut = HomeEvidence.ClipOverview(hebrew)!;
        hebrewCut.Should().EndWith("…");
        hebrewCut.Length.Should().BeLessThanOrEqualTo(300);
        hebrew.Should().StartWith(hebrewCut[..^1]);
        hebrew[hebrewCut.Length - 1].Should().Be(' ', "cut at a word");

        // The query reads a prefix (600 code points): a prefix it cut is clipped even when short, and its last element dropped.
        var prefix = string.Concat(Enumerable.Repeat("नमस्ते", 100))[..599];   // Devanagari: half-built clusters at a code-point cut
        var prefixCut = HomeEvidence.ClipOverview(prefix, truncated: true)!;
        prefixCut.Should().EndWith("…");
        Elements(prefixCut).Should().BeLessThanOrEqualTo(300);
        System.Globalization.StringInfo.ParseCombiningCharacters(prefix).Should().Contain(prefixCut.Length - 1);
        HomeEvidence.ClipOverview("Short, but the query cut it", truncated: true).Should().Be("Short, but the query cut…");
    }

    [Fact]
    public void The_time_zone_parameter_and_the_etag_key()
    {
        HomeOptions.TryParseZone("Europe/Berlin", out var berlin).Should().BeTrue();
        berlin!.Id.Should().Be("Europe/Berlin");
        HomeOptions.TryParseZone("UTC", out _).Should().BeTrue();
        foreach (var bad in new[] { "", "../../etc/passwd", "Europe/Berlin;x", new string('A', 65), "Europe\\Berlin" })
            HomeOptions.TryParseZone(bad, out _).Should().BeFalse(bad);
        // A well-formed zone this server does not know is not an error — Home is built without a zone.
        foreach (var unknown in new[] { "Not/AZone", "Etc/Unknown", "Mars/Olympus_Mons" })
        {
            HomeOptions.TryParseZone(unknown, out var zone).Should().BeTrue(unknown);
            zone.Should().BeNull(unknown);
        }

        var bucket = HomeQuery.Bucket(Now);
        new HomeOptions().Key(Now).Should().Be($"{bucket}|g4");
        new HomeOptions { MinGenreRowItems = 6 }.Key(Now).Should().Be($"{bucket}|g6", "the setting is part of the tag");
        new HomeOptions { TimeZone = TimeZoneInfo.Utc }.Key(Now).Should().Be($"{bucket}|g4|tz=UTC|d=2026-10-31");
        new HomeOptions { TimeZone = TimeZoneInfo.Utc }.Key(Now.AddHours(2)).Should().Be(new HomeOptions { TimeZone = TimeZoneInfo.Utc }.Key(Now));
        var kolkata = new HomeOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata") };
        kolkata.Key(new DateTime(2026, 10, 31, 18, 20, 0, DateTimeKind.Utc)).Should()
               .NotBe(kolkata.Key(new DateTime(2026, 10, 31, 18, 40, 0, DateTimeKind.Utc)), "local midnight (18:30 UTC) moves the tag inside one bucket");
        new HomeClock(Now, null).AsOf.Should().Be(new DateTime(2026, 10, 31, 12, 0, 0, DateTimeKind.Utc), "windows are measured from the bucket start");
    }

    /******************************************************************
     *  Genre floor and statement count (service level)
     ******************************************************************/

    [Fact]
    public async Task Genre_rows_below_the_floor_make_way_for_the_next_genre()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec());
        var principal = TestPolicies.Principal(1, TestPolicies.Adult);
        async Task<List<HomeRowView>> GenreRows(int floor)
        {
            await using var db = data.Context();
            var home = await HomeQuery.BuildAsync(db, principal, Now, new HomeOptions { MinGenreRowItems = floor }, default);
            return home.Rows.Where(r => r.Id.StartsWith("genre:", StringComparison.Ordinal)).ToList();
        }

        (await GenreRows(1)).Should().HaveCount(3);
        foreach (var floor in new[] { 4, 6, 8 })
        {
            var rows = await GenreRows(floor);
            rows.Should().OnlyContain(r => r.Items.Count >= floor, $"floor {floor}");
            rows.Should().OnlyContain(r => r.Reason!.Kind == "genre" && r.Reason.Text == null, "the heading already names the genre");
        }
        (await GenreRows(20)).Should().BeEmpty("no synthetic genre has 20 titles");

        // How many titles each genre could show, straight from the catalog: the floor never drops a genre that meets it
        // while a thinner one is shown.
        await using var check = data.Context();
        var sizes = await (from link in check.ItemGenres
                           join item in check.CatalogItems on link.CatalogItemId equals item.Id
                           where item.IsAvailable && item.PosterKey != null && (item.Type == CatalogItemType.Movie || item.Type == CatalogItemType.Show)
                           join genre in check.Genres on link.GenreId equals genre.Id
                           group link by genre.Name into g
                           select new { Name = g.Key, Count = g.Count() }).ToDictionaryAsync(g => "genre:" + g.Name, g => g.Count);
        foreach (var row in await GenreRows(6)) row.Items.Count.Should().Be(Math.Min(HomeQuery.RowSize, sizes[row.Id]), row.Id);
    }

    /// <summary>
    ///     The floor counts the titles the profile may see. A genre with 20 titles of which the
    ///     kid may see fewer than 20 is a row for the adult at floor 20 and none for the kid (a floor counting hidden titles
    ///     gave the kid a row thinner than the floor).
    /// </summary>
    [Fact]
    public async Task The_genre_floor_counts_only_the_titles_the_profile_may_see()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec());
        const string name = "Synthetic Floor Genre";
        await using (var db = data.Context())
        {
            var genre = new Genre { Name = name };
            db.Genres.Add(genre);
            await db.SaveChangesAsync();
            var eligible = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie && i.IsAvailable && i.PosterKey != null)
                                   .OrderBy(i => i.Id).Select(i => i.Id).Take(HomeQuery.RowSize).ToListAsync();
            eligible.Should().HaveCount(HomeQuery.RowSize, "the synthetic catalog has enough available movies with posters");
            db.ItemGenres.AddRange(eligible.Select(id => new ItemGenre { GenreId = genre.Id, CatalogItemId = id }));
            await db.SaveChangesAsync();
            var kidVisible = await PlayerPolicy.VisibleIdsAsync(db, TestPolicies.Kid, eligible, default);
            kidVisible.Count.Should().BeInRange(1, HomeQuery.RowSize - 1, "the kid may see some of the genre's titles, not all");
        }

        async Task<List<HomeRowView>> GenreRows(PlayerPrincipal principal)
        {
            await using var db = data.Context();
            var home = await HomeQuery.BuildAsync(db, principal, Now, new HomeOptions { MinGenreRowItems = HomeQuery.RowSize }, default);
            return home.Rows.Where(r => r.Id.StartsWith("genre:", StringComparison.Ordinal)).ToList();
        }

        var adult = await GenreRows(TestPolicies.Principal(1, TestPolicies.Adult));
        adult.Select(r => r.Id).Should().Equal(["genre:" + name], "only the new genre has 20 titles");
        adult[0].Items.Should().HaveCount(HomeQuery.RowSize);
        (await GenreRows(TestPolicies.Principal(2, TestPolicies.Kid))).Should().BeEmpty("the kid may see fewer than 20 of its titles");
    }

    [Fact]
    public async Task Home_runs_the_same_statements_for_a_small_and_a_larger_catalog()
    {
        async Task<(int Statements, int Cards)> MeasureAsync(SyntheticCatalogSpec spec)
        {
            using var data = await BrowseDatabase.CreateAsync(spec);
            await using (var db = data.Context())
            {
                // The same shape of activity in both: a movie and an episode in progress, one show part watched, a listed title.
                var movie   = data.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
                // The two newest shows: in "New episodes" in both catalogs, so the same NextUp branches run.
                var shows   = data.Catalog.OfType(CatalogItemType.Show).TakeLast(2).Select(s => s.Id).ToList();
                var episode = data.Catalog.OfType(CatalogItemType.Episode).Where(e => e.GrandparentId == shows[0]).Select(e => e.Id).ToList();
                var other   = data.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == shows[1]).Id;
                db.UserItemStates.AddRange(
                    new UserItemState { PlayerUserId = 1, CatalogItemId = movie, PositionSeconds = 600, LastPlayedAt = Now.AddHours(-1), UpdatedAt = Now, InMyList = true, MyListAddedAt = Now },
                    new UserItemState { PlayerUserId = 1, CatalogItemId = episode[0], Completed = true, PlayCount = 1, LastPlayedAt = Now.AddHours(-2), UpdatedAt = Now },
                    new UserItemState { PlayerUserId = 1, CatalogItemId = shows[0], LastPlayedAt = Now.AddHours(-2), UpdatedAt = Now },
                    new UserItemState { PlayerUserId = 1, CatalogItemId = other, PositionSeconds = 120, LastPlayedAt = Now.AddHours(-3), UpdatedAt = Now },
                    new UserItemState { PlayerUserId = 1, CatalogItemId = shows[1], LastPlayedAt = Now.AddHours(-3), UpdatedAt = Now });
                await db.SaveChangesAsync();
            }
            await using var run = data.Context();
            data.Counter.Reset();
            var home = await HomeQuery.BuildAsync(run, TestPolicies.Principal(1, TestPolicies.Adult), Now, new HomeOptions { MinGenreRowItems = 1 }, default);
            return (data.Counter.Count, home.Rows.Sum(r => r.Items.Count) + home.Featured.Count);
        }

        var small = await MeasureAsync(new SyntheticCatalogSpec());
        var large = await MeasureAsync(new SyntheticCatalogSpec(Movies: 300, Shows: 40, SeasonsPerShow: 3, EpisodesPerSeason: 8, Albums: 40));
        large.Cards.Should().BeGreaterThan(small.Cards, "more cards");
        large.Statements.Should().Be(small.Statements, "no statement per card, show or episode (no N+1)");
    }

    /// <summary>
    ///     Each statement costs a small-library <c>/home</c> about 0.1 ms over HTTP, so NextUp is read once per page for Continue
    ///     watching and the show cards together (not two passes of up to three statements), the cards' evidence columns come with
    ///     their summaries (not a statement of their own), and the picked NextUp episodes' display facts with the decisive episodes.
    ///     Pinned by the statements' shape; the body is pinned by every other Home test.
    /// </summary>
    [Fact]
    public async Task Home_reads_nextup_once_per_page_and_the_evidence_with_the_summaries()
    {
        using var data = await BrowseDatabase.CreateAsync(new SyntheticCatalogSpec());
        var shows   = data.Catalog.OfType(CatalogItemType.Show).TakeLast(2).Select(s => s.Id).ToList();     // in "New episodes"
        // Continue watching holds an episode of a show in progress (its NextUp) and a movie; both shows are show cards too.
        var movie   = data.Catalog.OfType(CatalogItemType.Movie).First(m => m.Available && m.RatingRank == 0).Id;
        var episode = data.Catalog.OfType(CatalogItemType.Episode).First(e => e.GrandparentId == shows[0]).Id;
        await using (var db = data.Context())
        {
            db.UserItemStates.AddRange(
                new UserItemState { PlayerUserId = 1, CatalogItemId = movie, PositionSeconds = 600, LastPlayedAt = Now.AddHours(-1), UpdatedAt = Now },
                new UserItemState { PlayerUserId = 1, CatalogItemId = episode, PositionSeconds = 120, LastPlayedAt = Now.AddHours(-2), UpdatedAt = Now },
                new UserItemState { PlayerUserId = 1, CatalogItemId = shows[0], LastPlayedAt = Now.AddHours(-2), UpdatedAt = Now });
            await db.SaveChangesAsync();
        }
        await using var run = data.Context();
        data.Counter.Reset();
        var home = await HomeQuery.BuildAsync(run, TestPolicies.Principal(1, TestPolicies.Adult), Now, new HomeOptions { MinGenreRowItems = 1 }, default);
        var commands = data.Counter.Commands;
        var all = string.Join("\n----\n", commands);

        home.Rows.Single(r => r.Id == "continue").Items.Select(i => i.Id).Should().Contain([movie, episode], "the movie and the episode resume");
        home.Rows.Single(r => r.Id == "recent-shows").Items.Where(i => i.EvidenceFrom == null).Should().Contain(i => i.NextEpisode != null && i.PlayTarget != null);
        commands.Count(c => c.Contains("AS \"Anchor\"", StringComparison.Ordinal)).Should().Be(1, "one NextUp pass for Continue and the show cards:\n" + all);
        commands.Where(c => c.Contains("\"c\".\"Overview\"", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Contain("\"c\".\"BadgesMask\"", "the evidence columns are read with the summary columns");
        commands.Where(c => c.Contains("\"c\".\"ReleaseDate\"", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Contain("\"c\".\"SortTitle\"", "the NextUp episode's facts come with the decisive episodes");
    }
}
