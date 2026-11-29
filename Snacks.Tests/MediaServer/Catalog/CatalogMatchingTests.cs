using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;
using Snacks.MediaServer;
using Snacks.MediaServer.Admin;
using Snacks.MediaServer.Catalog;
using Snacks.MediaServer.Catalog.Arr;
using Snacks.MediaServer.Catalog.Artwork;
using Snacks.MediaServer.Catalog.Matching;
using Snacks.MediaServer.Catalog.Providers;
using Snacks.MediaServer.Catalog.Providers.Fixtures;
using Snacks.MediaServer.Catalog.Providers.Tmdb;
using Snacks.MediaServer.Catalog.Ratings;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Identity;
using Snacks.Models;
using Snacks.Tests.MediaServer.MediaLibrary;
using Xunit;

namespace Snacks.Tests.MediaServer.Catalog;

/// <summary>
///     The matching and refresh worker: resolving, writing metadata, fix match, split, lock, refresh, backoff and
///     the gate rule; Arr folder evidence, an atomic fix match, rating country and metadata language changes, ratings after a merge
///     into a locked show, date-named episodes, a store that cannot be written, GC-safe and persistent image records, Arr refreshes
///     only when needed and never waited on for long (a slow list downloaded once), Refresh all past the response cache, weekly
///     season subsets, refresh jitter, splits that never lock a title they did not create, and demo fixtures stored in the
///     configured language. Media files are the fake probe's JSON documents; the provider is programmable (or the real demo
///     fixture provider / the real TMDB client over a recording handler); the network is blocked. Names are synthetic.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class CatalogMatchingTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static async Task<int> VideoLibraryAsync(MatchingHarness h, params string[] files)
    {
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Video);
        foreach (var file in files) h.Library.Write(file);
        await h.Library.ScanAndProbeAsync(library);
        return library;
    }

    private static async Task<CatalogItem> EpisodeAsync(MatchingHarness h, int showId, int season, int number)
    {
        await using var db = h.Library.Db();
        return await db.CatalogItems.AsNoTracking()
                       .SingleAsync(i => i.Type == CatalogItemType.Episode && i.GrandparentId == showId && i.ParentIndex == season && i.Index == number);
    }

    private sealed record StateRow(int User, int Item, int PlayCount, bool Completed, bool InMyList, double Position);

    private static async Task<List<StateRow>> StatesAsync(MatchingHarness h)
    {
        await using var db = h.Library.Db();
        return await db.UserItemStates.AsNoTracking().OrderBy(s => s.PlayerUserId).ThenBy(s => s.CatalogItemId)
                       .Select(s => new StateRow(s.PlayerUserId, s.CatalogItemId, s.PlayCount, s.Completed, s.InMyList, s.PositionSeconds)).ToListAsync();
    }

    private static string Snapshot(CatalogItem item) => JsonSerializer.Serialize(item);

    /******************************************************************
     *  Fix match (show level) — re-key + merge, user state kept
     ******************************************************************/

    [Fact]
    public async Task A_show_level_fix_match_rekeys_and_merges_the_whole_show_and_never_reduces_UserItemState_rows()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7101, "Northwind Station", 2011, seasons: 1, episodesPerSeason: 3);
        await VideoLibraryAsync(h,
            "TV/Northwind Station (2011)/Season 01/Northwind Station - S01E01.mkv",
            "TV/Northwind Station (2011)/Season 01/Northwind Station - S01E02.mkv",
            "TV/NW Station/Season 01/NW Station - S01E02.mkv",
            "TV/NW Station/Season 01/NW Station - S01E03.mkv");
        await h.RunUntilIdleAsync();

        var matched = await h.RootAsync(CatalogItemType.Show, "Northwind Station");
        matched.IdentityKey.Should().Be("show:tmdb:7101");
        var local = await h.RootAsync(CatalogItemType.Show, "NW Station");
        local.MatchState.Should().Be(MatchState.Unmatched);
        local.MatchIssue.Should().Be(MatchIssue.NotFound);

        // Two players with progress on both shows (no player has a row on both sides of a pair) and a My List entry on the local show.
        var alice = await h.Library.AddUserAsync("alice");
        var bob   = await h.Library.AddUserAsync("bob");
        var matchedE2 = await EpisodeAsync(h, matched.Id, 1, 2);
        var localE2   = await EpisodeAsync(h, local.Id, 1, 2);
        var localE3   = await EpisodeAsync(h, local.Id, 1, 3);
        await h.Library.SetStateAsync(alice, matchedE2.Id, playCount: 3, completed: true);
        await h.Library.SetStateAsync(bob, localE2.Id, playCount: 2, position: 300);
        await h.Library.SetStateAsync(alice, localE3.Id, playCount: 1, position: 120);
        await h.Library.SetStateAsync(bob, local.Id, playCount: 0, inMyList: true);
        var before = await StatesAsync(h);

        var result = await h.Matcher.FixMatchAsync(local.Id, 7101, None);

        result.Succeeded.Should().BeTrue(result.Message);
        result.ItemId.Should().Be(matched.Id, "the current holder of show:tmdb:7101 survives the merge");
        var after = await StatesAsync(h);
        after.Should().HaveCount(before.Count, "a show-level fix never reduces the number of UserItemState rows");
        foreach (var row in before)
        {
            var live = await h.Library.Identity.ResolveAliasAsync(row.Item);
            after.Should().ContainSingle(a => a.User == row.User && a.Item == live && a.PlayCount == row.PlayCount && a.Completed == row.Completed
                                              && a.InMyList == row.InMyList && a.Position == row.Position);
        }
        (await h.Library.Identity.ResolveAliasAsync(local.Id)).Should().Be(matched.Id);

        var survivor = await h.Library.ItemAsync(matched.Id);
        survivor.MatchState.Should().Be(MatchState.Manual);
        survivor.MatchLocked.Should().BeTrue();
        survivor.TmdbId.Should().Be(7101);
        var episodes = (await h.ChildrenAsync(matched.Id)).Where(i => i.Type == CatalogItemType.Episode).ToList();
        episodes.Select(e => e.Index).Should().Equal(1, 2, 3);
        episodes.Select(e => e.Title).Should().Equal("Northwind Station Chapter 1.1", "Northwind Station Chapter 1.2", "Northwind Station Chapter 1.3");
        (await h.Library.ItemsOfFileAsync((await h.Library.FileAsync("TV/NW Station/Season 01/NW Station - S01E02.mkv")).Id))
            .Should().Equal(matchedE2.Id);
        (await h.Library.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_fix_match_merging_one_players_rows_on_both_shows_keeps_every_play_in_one_row()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7102, "Lighthouse Keepers", 2014, seasons: 1, episodesPerSeason: 2);
        await VideoLibraryAsync(h,
            "TV/Lighthouse Keepers (2014)/Season 01/Lighthouse Keepers - S01E01.mkv",
            "TV/Keepers/Season 01/Keepers - S01E01.mkv");
        await h.RunUntilIdleAsync();
        var matched = await h.RootAsync(CatalogItemType.Show, "Lighthouse Keepers");
        var local   = await h.RootAsync(CatalogItemType.Show, "Keepers");
        var alice   = await h.Library.AddUserAsync("alice");
        var early   = DateTime.UtcNow.AddDays(-3);
        await h.Library.SetStateAsync(alice, (await EpisodeAsync(h, matched.Id, 1, 1)).Id, playCount: 2, lastPlayed: early, position: 50);
        await h.Library.SetStateAsync(alice, (await EpisodeAsync(h, local.Id, 1, 1)).Id, playCount: 1, completed: true, lastPlayed: early.AddDays(1), position: 900);
        var before = await StatesAsync(h);

        (await h.Matcher.FixMatchAsync(local.Id, 7102, None)).Succeeded.Should().BeTrue();

        var after = await StatesAsync(h);
        var distinctPairs = new HashSet<(int, int)>();
        foreach (var row in before) distinctPairs.Add((row.User, (await h.Library.Identity.ResolveAliasAsync(row.Item))!.Value));
        after.Should().HaveCount(distinctPairs.Count, "the merge combines one player's two rows of one episode, losslessly");
        var merged = after.Single();
        merged.PlayCount.Should().Be(3);
        merged.Completed.Should().BeTrue();
        merged.Position.Should().Be(900, "position comes from the later play");
    }

    /******************************************************************
     *  Locks
     ******************************************************************/

    [Fact]
    public async Task A_locked_item_is_untouched_by_the_worker_after_a_conflicting_hint()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91001, "Lantern Row", 2003);
        h.Provider.AddMovie(91002, "Copper Hour", 2015);
        await VideoLibraryAsync(h, "Movies/Lantern Row (2003)/Lantern Row (2003).mkv", "Movies/Unknown Reel (1999)/Unknown Reel (1999).mkv");
        await h.RunUntilIdleAsync();

        var lantern = await h.RootAsync(CatalogItemType.Movie, "Lantern Row");
        (await h.Matcher.FixMatchAsync(lantern.Id, 91001, None)).Succeeded.Should().BeTrue();
        var reel = await h.RootAsync(CatalogItemType.Movie, "Unknown Reel");
        reel.MatchState.Should().Be(MatchState.Unmatched);
        (await h.Admin.SetLockedAsync(reel.Id, true, None)).Succeeded.Should().BeTrue();

        // Conflicting hints: Radarr says both files are another film, a search would now find "Unknown Reel", and both are overdue.
        h.Arr.Movie(h.Library.PathOf("Movies/Lantern Row (2003)/Lantern Row (2003).mkv"), 91002);
        h.Arr.Movie(h.Library.PathOf("Movies/Unknown Reel (1999)/Unknown Reel (1999).mkv"), 91002);
        h.Provider.ExtraResults.Add(new MetadataSearchResult(MetadataMediaKind.Movie, 91002, "Unknown Reel", null, "en", 1999, null, null, 1, null));
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == lantern.Id || i.Id == reel.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, DateTime.UtcNow.AddDays(-1)));
        var lockedRows = new[] { Snapshot(await h.Library.ItemAsync(lantern.Id)), Snapshot(await h.Library.ItemAsync(reel.Id)) };
        int credits;
        await using (var db = h.Library.Db()) credits = await db.Credits.CountAsync(c => c.CatalogItemId == lantern.Id);
        h.Provider.Calls.Clear();

        h.Advance(TimeSpan.FromDays(60));
        await h.RunUntilIdleAsync();
        await h.Matcher.RequestRefreshAllAsync(None);
        await h.RunUntilIdleAsync();

        new[] { Snapshot(await h.Library.ItemAsync(lantern.Id)), Snapshot(await h.Library.ItemAsync(reel.Id)) }
            .Should().Equal(lockedRows, "the worker never touches a locked title, whatever a hint says");
        h.Provider.Calls.Should().BeEmpty("nothing was even looked up for locked titles");
        await using (var db = h.Library.Db()) (await db.Credits.CountAsync(c => c.CatalogItemId == lantern.Id)).Should().Be(credits);
    }

    [Fact]
    public async Task Unlocking_an_unmatched_title_retries_it_and_a_hint_from_Radarr_is_used_before_any_search()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91040, "Real Title", 2000);
        await VideoLibraryAsync(h, "Movies/Wrong Name (2001)/Wrong Name (2001).mkv");
        var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
        await h.Admin.SetLockedAsync(item.Id, true, None);
        h.Arr.Movie(h.Library.PathOf("Movies/Wrong Name (2001)/Wrong Name (2001).mkv"), 91040);

        (await h.RunUntilIdleAsync()).Should().ContainSingle().Which.Stop.Should().Be(MatchPassStop.NoWork);
        await h.Admin.SetLockedAsync(item.Id, false, None);
        await h.RunUntilIdleAsync();

        var matched = await h.Library.ItemAsync(item.Id);
        matched.TmdbId.Should().Be(91040);
        matched.Title.Should().Be("Real Title");
        matched.IdentityKey.Should().Be("movie:tmdb:91040");
        h.Provider.CallsTo("search:").Should().Be(0, "Sonarr/Radarr's id comes before a title search");
    }

    /******************************************************************
     *  Failures and backoff
     ******************************************************************/

    [Fact]
    public async Task A_transient_provider_failure_leaves_MatchState_unchanged_and_advances_NextMatchAttemptAt_with_backoff()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91003, "Quiet Pier", 2010);
        h.Provider.Fail = call => call.StartsWith("search:", StringComparison.Ordinal) ? FakeMetadataProvider.Transient(TimeSpan.FromSeconds(30)) : null;
        await VideoLibraryAsync(h, "Movies/Quiet Pier (2010)/Quiet Pier (2010).mkv");
        var id = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single().Id;

        var first = await h.Matcher.RunPassAsync(None);
        first.Stop.Should().Be(MatchPassStop.Transient);
        var item = await h.Library.ItemAsync(id);
        item.MatchState.Should().Be(MatchState.Unmatched);
        item.MatchAttempts.Should().Be(0, "a transient failure is never the item's fault");
        item.MatchIssue.Should().Be(MatchIssue.None);
        var firstDelay = item.NextMatchAttemptAt!.Value - h.Library.Time.GetUtcNow().UtcDateTime;
        firstDelay.Should().BeGreaterThan(TimeSpan.FromSeconds(90)).And.BeLessThan(TimeSpan.FromMinutes(3));
        h.MatchStatus.State.Should().Be(CatalogMatchActivity.Waiting);

        var searches = h.Provider.CallsTo("search:");
        (await h.Matcher.RunPassAsync(None)).Stop.Should().Be(MatchPassStop.NoWork, "the item waits for its next attempt");
        h.Provider.CallsTo("search:").Should().Be(searches);

        h.Advance(firstDelay + TimeSpan.FromSeconds(5));
        (await h.Matcher.RunPassAsync(None)).Stop.Should().Be(MatchPassStop.Transient);
        item = await h.Library.ItemAsync(id);
        item.MatchState.Should().Be(MatchState.Unmatched);
        (item.NextMatchAttemptAt!.Value - h.Library.Time.GetUtcNow().UtcDateTime).Should().BeGreaterThan(firstDelay * 1.9, "consecutive failures back off further");

        h.Provider.Fail = null;
        h.Advance(TimeSpan.FromMinutes(10));
        await h.RunUntilIdleAsync();
        item = await h.Library.ItemAsync(id);
        item.MatchState.Should().Be(MatchState.Matched);
        item.MatchAttempts.Should().Be(0);
    }

    [Fact]
    public async Task A_transient_failure_during_a_refresh_keeps_the_match()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91004, "Tide Clock", 2012);
        await VideoLibraryAsync(h, "Movies/Tide Clock (2012)/Tide Clock (2012).mkv");
        await h.RunUntilIdleAsync();
        var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
        item.MatchState.Should().Be(MatchState.Matched);

        h.Provider.Fail = call => call.StartsWith("movie:", StringComparison.Ordinal) ? FakeMetadataProvider.Transient() : null;
        h.Advance(TimeSpan.FromDays(31));
        (await h.Matcher.RunPassAsync(None)).Stop.Should().Be(MatchPassStop.Transient);

        var after = await h.Library.ItemAsync(item.Id);
        after.MatchState.Should().Be(MatchState.Matched);
        after.Title.Should().Be("Tide Clock");
        after.NextMatchAttemptAt.Should().BeAfter(h.Library.Time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task An_ambiguous_search_never_auto_matches()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91010, "Twin Harbors", 2011);
        h.Provider.ExtraResults.Add(new MetadataSearchResult(MetadataMediaKind.Movie, 91011, "Twin Harbors", null, "en", 2011, null, null, 99, null));
        await VideoLibraryAsync(h, "Movies/Twin Harbors (2011)/Twin Harbors (2011).mkv");

        await h.RunUntilIdleAsync();
        var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
        item.MatchState.Should().Be(MatchState.Unmatched);
        item.TmdbId.Should().BeNull();
        item.IdentityKey.Should().StartWith("movie:local:");
        item.MatchIssue.Should().Be(MatchIssue.Ambiguous);
        item.MatchNote.Should().Contain("91010").And.Contain("91011");
        item.MatchAttempts.Should().Be(1);
        (item.NextMatchAttemptAt!.Value - h.Library.Time.GetUtcNow().UtcDateTime).Should().BeCloseTo(TimeSpan.FromHours(1), TimeSpan.FromMinutes(1));
        h.Provider.CallsTo("movie:").Should().Be(0, "popularity never breaks a tie");

        h.Advance(TimeSpan.FromHours(2));
        await h.RunUntilIdleAsync();
        item = await h.Library.ItemAsync(item.Id);
        item.MatchState.Should().Be(MatchState.Unmatched);
        item.MatchAttempts.Should().Be(2);
        (item.NextMatchAttemptAt!.Value - h.Library.Time.GetUtcNow().UtcDateTime).Should().BeCloseTo(TimeSpan.FromHours(6), TimeSpan.FromMinutes(1));
        h.Provider.CallsTo("movie:").Should().Be(0);
    }

    [Fact]
    public async Task The_exact_title_wins_over_an_original_title_and_the_original_title_is_the_fallback()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91013, "Glass Orchard", 2011);
        h.Provider.ExtraResults.Add(new MetadataSearchResult(MetadataMediaKind.Movie, 91014, "Le Verger", "Glass Orchard", "fr", 2011, null, null, 50, null));
        h.Provider.AddMovie(91012, "Wandering Sky", 1999, originalTitle: "Le Ciel Errant");
        await VideoLibraryAsync(h, "Movies/Glass Orchard (2011)/Glass Orchard (2011).mkv", "Movies/Le Ciel Errant (1999)/Le Ciel Errant (1999).mkv",
                                "Movies/No Year Here/No Year Here.mkv");
        await h.RunUntilIdleAsync();

        (await h.RootAsync(CatalogItemType.Movie, "Glass Orchard")).TmdbId.Should().Be(91013);
        (await h.RootAsync(CatalogItemType.Movie, "Wandering Sky")).TmdbId.Should().Be(91012);
        var yearless = await h.RootAsync(CatalogItemType.Movie, "No Year Here");
        yearless.MatchIssue.Should().Be(MatchIssue.NeedsYear);
        h.Provider.CallsTo("search:No Year Here").Should().Be(0, "movies without a year are never searched");
    }

    [Fact]
    public async Task Passes_work_in_bounded_batches_that_advance_past_unmatchable_titles()
    {
        using var h = new MatchingHarness();
        var files = Enumerable.Range(0, 20).Select(i => $"Movies/Lost Reel {i} (2020)/Lost Reel {i} (2020).mkv").ToArray();
        await VideoLibraryAsync(h, files);

        var passes = await h.RunUntilIdleAsync();

        passes.Select(p => p.Selected).Should().Equal(8, 8, 4, 0);
        (await h.Library.ItemsAsync(CatalogItemType.Movie)).Should().OnlyContain(m => m.MatchAttempts == 1 && m.MatchIssue == MatchIssue.NotFound);
    }

    /******************************************************************
     *  Refresh
     ******************************************************************/

    [Fact]
    public async Task Refresh_bypasses_caches()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.Host == "image.tmdb.org"
            ? Responses.Image(request.RequestUri.AbsolutePath.EndsWith(".png", StringComparison.Ordinal)
                                  ? TestImages.Logo(400, 120, SKColors.Gold)
                                  : TestImages.Solid(300, 450, SKColors.SteelBlue), request.RequestUri.AbsolutePath.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg")
            : TmdbRoutes.Standard(request));
        TmdbMetadataProvider? tmdb = null;
        using var h = new MatchingHarness(configure: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<ICatalogIntegrations>(new FakeIntegrations
            {
                Tmdb = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
            }));
        });
        tmdb = new TmdbMetadataProvider(new HandlerFactory(handler), h.Services.GetRequiredService<ICatalogIntegrations>(), new ProviderRequestLimiter(),
                                        h.Services.GetRequiredService<MediaServerSettingsStore>());
        h.Selector.Provider = tmdb;
        await VideoLibraryAsync(h, "Movies/Harbor Lights (1984)/Harbor Lights (1984) {tmdb-9001}.mkv");
        int MovieRequests() => handler.Requests.Count(r => r.PathAndQuery.StartsWith("/3/movie/9001", StringComparison.Ordinal));
        int ImageRequests() => handler.Requests.Count(r => r.Url.StartsWith("https://image.tmdb.org/", StringComparison.Ordinal));

        await h.RunUntilIdleAsync();
        var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
        item.MatchState.Should().Be(MatchState.Matched);
        item.Title.Should().Be("Harbor Lights");
        item.PosterKey.Should().NotBeNull();
        MovieRequests().Should().Be(1);
        var images = ImageRequests();
        images.Should().BeGreaterThan(0);

        // A scheduled refresh within the cache lifetime: cached details, remembered images.
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, DateTime.UtcNow.AddMinutes(-1)));
        (await h.Matcher.RunPassAsync(None)).Written.Should().Be(1);
        MovieRequests().Should().Be(1, "a routine refresh may use the response cache");
        ImageRequests().Should().Be(images, "unchanged TMDB image paths are not downloaded again");

        var refresh = await h.Matcher.RefreshItemAsync(item.Id, None);

        refresh.Succeeded.Should().BeTrue(refresh.Message);
        MovieRequests().Should().Be(2, "Refresh bypasses the response cache");
        ImageRequests().Should().Be(images * 2, "Refresh fetches every image again");
        handler.Requests.Should().OnlyContain(r => !r.Url.Contains(TmdbHarness.V3Key) || r.Url.StartsWith("https://api.themoviedb.org/", StringComparison.Ordinal),
                                              "the key never goes to the image host");
        tmdb.Dispose();
    }

    /******************************************************************
     *  What the matcher writes (and what it leaves alone)
     ******************************************************************/

    private sealed record Structure(int Id, CatalogItemType Type, int? ParentId, int? GrandparentId, int? Index, int? ParentIndex, string NormalizedTitle,
                                    bool IsAvailable, int LeafCount, DateTime AddedAt, DateTime? LastLeafAddedAt, int? DefaultFileId,
                                    double? DurationSeconds, int BadgesMask);

    private static async Task<List<Structure>> StructureAsync(MatchingHarness h)
    {
        await using var db = h.Library.Db();
        return await db.CatalogItems.AsNoTracking().OrderBy(i => i.Id)
                       .Select(i => new Structure(i.Id, i.Type, i.ParentId, i.GrandparentId, i.Index, i.ParentIndex, i.NormalizedTitle, i.IsAvailable,
                                                  i.LeafCount, i.AddedAt, i.LastLeafAddedAt, i.DefaultFileId, i.DurationSeconds, i.BadgesMask))
                       .ToListAsync();
    }

    [Fact]
    public async Task The_matcher_writes_episode_titles_over_Episode_N_but_leaves_identity_and_rollup_columns_alone()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7201, "Ember Coast", 2018, seasons: 2, episodesPerSeason: 2);
        h.Provider.AddMovie(91060, "Paper Lantern", 2016);
        await VideoLibraryAsync(h,
            "TV/Ember Coast (2018)/Season 01/Ember Coast - S01E01.mkv",
            "TV/Ember Coast (2018)/Season 01/Ember Coast - S01E02.mkv",
            "TV/Ember Coast (2018)/Season 02/Ember Coast - S02E01.mkv",
            "Movies/Paper Lantern (2016)/Paper Lantern (2016).mkv");
        var show = await h.RootAsync(CatalogItemType.Show, "Ember Coast");
        (await h.ChildrenAsync(show.Id)).Where(i => i.Type == CatalogItemType.Episode).Select(e => e.Title)
            .Should().Equal("Episode 1", "Episode 2", "Episode 1");
        var structure = await StructureAsync(h);

        await h.RunUntilIdleAsync();

        (await StructureAsync(h)).Should().Equal(structure, "identity, hierarchy and rollup columns belong to the scanner");
        (await h.Library.RecomputeAllAsync()).Should().Be(0, "the incremental state equals a full recompute after a match pass");
        (await h.Library.ItemAsync(show.Id)).IdentityKey.Should().Be("show:tmdb:7201");
        var children = await h.ChildrenAsync(show.Id);
        children.Where(i => i.Type == CatalogItemType.Season).Select(s => s.Title).Should().Equal("Book 1", "Book 2");
        var episodes = children.Where(i => i.Type == CatalogItemType.Episode).ToList();
        episodes.Select(e => e.Title).Should().Equal("Ember Coast Chapter 1.1", "Ember Coast Chapter 1.2", "Ember Coast Chapter 2.1");
        episodes.Should().OnlyContain(e => e.ThumbKey != null && e.Overview != null && e.ReleaseDate != null && e.MatchState == MatchState.Matched
                                           && e.ColorsJson != null && e.TmdbId != null);

        var movie = await h.RootAsync(CatalogItemType.Movie, "Paper Lantern");
        movie.TrailersJson.Should().Be("""[{"name":"Official Trailer","site":"YouTube","key":"Abc123Def45"}]""");
        movie.ColorsJson.Should().MatchRegex("^\\{\"background\":\"#[0-9a-f]{6}\",\"accent\":\"#[0-9a-f]{6}\"\\}$");
        movie.ColorsJson.Should().Be(h.Store.GetInfo(movie.BackdropKey!)!.Colors!.ToJson(), "colors come from the backdrop");
        movie.LogoKey.Should().NotBeNull();
        movie.CollectionTmdbId.Should().Be(8860);
        movie.Status.Should().BeNull();
        await using var db = h.Library.Db();
        (await db.ItemGenres.Where(g => g.CatalogItemId == movie.Id).Join(db.Genres, l => l.GenreId, g => g.Id, (l, g) => g.Name).OrderBy(n => n).ToListAsync())
            .Should().Equal("Drama", "Mystery");
        (await db.ItemKeywords.CountAsync(k => k.CatalogItemId == movie.Id)).Should().Be(2);
        var credits = await db.Credits.Where(c => c.CatalogItemId == movie.Id).Join(db.People, c => c.PersonId, p => p.Id, (c, p) => new { c.Kind, c.Character, c.Job, p.Name, p.ProfileKey })
                              .ToListAsync();
        credits.Should().HaveCount(3);
        credits.Where(c => c.Kind == CreditKind.Cast).Should().OnlyContain(c => c.ProfileKey != null, "the first cast members' photos are prefetched");
        credits.Single(c => c.Kind == CreditKind.Crew).Job.Should().Be("Director");
    }

    [Fact]
    public async Task Seasons_and_episodes_inherit_the_shows_RatingRank()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7301, "Ridge Line", 2019, seasons: 1, episodesPerSeason: 2, certification: "TV-MA");
        h.Provider.AddMovie(91020, "Salt Road", 2001, certification: "R");
        var library = await VideoLibraryAsync(h,
            "TV/Ridge Line (2019)/Season 01/Ridge Line - S01E01.mkv",
            "TV/Ridge Line (2019)/Season 01/Ridge Line - S01E02.mkv",
            "Movies/Salt Road (2001)/Salt Road (2001).mkv");
        await h.RunUntilIdleAsync();

        var show = await h.RootAsync(CatalogItemType.Show, "Ridge Line");
        show.ContentRating.Should().Be("TV-MA");
        show.RatingSystem.Should().Be(RatingSystem.Tv);
        show.RatingRank.Should().Be(17);
        show.RatingCountry.Should().Be("US");
        (await h.ChildrenAsync(show.Id)).Should().OnlyContain(c => c.RatingRank == 17 && c.RatingSystem == RatingSystem.Tv && c.ContentRating == "TV-MA");
        var movie = await h.RootAsync(CatalogItemType.Movie, "Salt Road");
        movie.RatingSystem.Should().Be(RatingSystem.Movie);
        movie.RatingRank.Should().Be(17);

        // A new episode is rated from the moment it is scanned, and keeps the rating although TMDB has no data for it.
        h.Library.Write("TV/Ridge Line (2019)/Season 01/Ridge Line - S01E03.mkv");
        await h.Library.ScanAndProbeAsync(library);
        var fresh = await EpisodeAsync(h, show.Id, 1, 3);
        fresh.RatingRank.Should().Be(17);
        fresh.RatingSystem.Should().Be(RatingSystem.Tv);
        await h.RunUntilIdleAsync();
        fresh = await EpisodeAsync(h, show.Id, 1, 3);
        fresh.MatchState.Should().Be(MatchState.Unmatched);
        fresh.MatchIssue.Should().Be(MatchIssue.NotFound);
        fresh.Title.Should().Be("Episode 3");
        fresh.RatingRank.Should().Be(17);

        // Another rating country: the show's certification there, inherited again.
        var settings = h.Services.GetRequiredService<MediaServerSettingsStore>();
        var changed = settings.Current.Clone();
        changed.RatingCountry = "GB";
        settings.Save(changed);
        (await h.Matcher.RefreshItemAsync(show.Id, None)).Succeeded.Should().BeTrue();
        (await h.Library.ItemAsync(show.Id)).RatingRank.Should().Be(15);
        (await h.ChildrenAsync(show.Id)).Should().OnlyContain(c => c.RatingRank == 15 && c.ContentRating == "15" && c.RatingCountry == "GB");
    }

    [Fact]
    public async Task New_episodes_of_a_matched_show_get_their_titles_without_a_full_refresh()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7401, "Copper Bay", 2020, seasons: 2, episodesPerSeason: 2);
        var library = await VideoLibraryAsync(h, "TV/Copper Bay (2020)/Season 01/Copper Bay - S01E01.mkv");
        await h.RunUntilIdleAsync();
        var show = await h.RootAsync(CatalogItemType.Show, "Copper Bay");
        h.Provider.Calls.Clear();

        h.Library.Write("TV/Copper Bay (2020)/Season 02/Copper Bay - S02E02.mkv");
        await h.Library.ScanAndProbeAsync(library);
        var passes = await h.RunUntilIdleAsync();

        passes.First().Written.Should().Be(1);
        (await EpisodeAsync(h, show.Id, 2, 2)).Title.Should().Be("Copper Bay Chapter 2.2");
        h.Provider.CallsTo("season:7401:2").Should().Be(1);
        h.Provider.CallsTo("season:7401:1").Should().Be(0, "only the season with the new episode is fetched");
        (await h.Library.ItemAsync(show.Id)).MetadataRefreshedAt.Should().Be(show.MetadataRefreshedAt, "the show row itself is not rewritten");
    }

    [Fact]
    public async Task Date_named_episodes_take_their_metadata_from_the_episode_that_aired_that_day()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7501, "Evening Ledger", 2021, seasons: 1, episodesPerSeason: 3);   // aired 2021-01-10, -17, -24
        await VideoLibraryAsync(h, "TV/Evening Ledger (2021)/Evening Ledger - 2021-01-17.mkv");
        await h.RunUntilIdleAsync();

        var show = await h.RootAsync(CatalogItemType.Show, "Evening Ledger");
        var episode = (await h.ChildrenAsync(show.Id)).Single(i => i.Type == CatalogItemType.Episode);
        episode.Title.Should().Be("Evening Ledger Chapter 1.2");
        episode.ParentIndex.Should().Be(2021, "the date-based identity (season = year) is kept");
        episode.MatchState.Should().Be(MatchState.Matched);
    }

    /******************************************************************
     *  Split
     ******************************************************************/

    [Fact]
    public async Task Splitting_a_movie_version_keeps_the_state_on_the_original_and_the_split_title_is_never_merged_back()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91050, "Gull Point", 2012);
        h.Provider.AddMovie(91051, "Gull Point Returns", 2014);
        await VideoLibraryAsync(h, "Movies/Gull Point (2012)/Gull Point (2012).mkv", "Movies/Gull Point (2012)/Gull Point (2012) - Extended.mkv",
                                "Movies/Gull Point (2012)/Gull Point (2012) - Sequel.mkv");
        await h.RunUntilIdleAsync();
        var movie = await h.RootAsync(CatalogItemType.Movie, "Gull Point");
        var alice = await h.Library.AddUserAsync("alice");
        await h.Library.SetStateAsync(alice, movie.Id, playCount: 4, completed: true);
        var extended = await h.Library.FileAsync("Movies/Gull Point (2012)/Gull Point (2012) - Extended.mkv");
        var sequel = await h.Library.FileAsync("Movies/Gull Point (2012)/Gull Point (2012) - Sequel.mkv");

        var local = await h.Admin.SplitAsync(movie.Id, new CatalogSplitRequest { FileId = extended.Id, Title = "Gull Point Outtakes", Year = 2012 }, None);
        var matched = await h.Admin.SplitAsync(movie.Id, new CatalogSplitRequest { FileId = sequel.Id, TmdbId = 91051 }, None);

        local.Succeeded.Should().BeTrue(local.Message);
        matched.Succeeded.Should().BeTrue(matched.Message);
        (await h.Library.ItemsOfFileAsync(extended.Id)).Should().Equal(local.ItemId);
        (await h.Library.ItemsOfFileAsync(sequel.Id)).Should().Equal(matched.ItemId);
        var outtakes = await h.Library.ItemAsync(local.ItemId);
        outtakes.MatchLocked.Should().BeTrue();
        var returns = await h.Library.ItemAsync(matched.ItemId);
        returns.MatchState.Should().Be(MatchState.Manual);
        returns.Title.Should().Be("Gull Point Returns");
        (await StatesAsync(h)).Should().ContainSingle(s => s.Item == movie.Id && s.PlayCount == 4, "user state stays on the original");

        h.Provider.Calls.Clear();
        h.Advance(TimeSpan.FromDays(40));
        await h.RunUntilIdleAsync();
        (await h.Library.ItemsOfFileAsync(extended.Id)).Should().ContainSingle().Which.Should().Be(local.ItemId, "a locked split title is never merged back");
        h.Provider.CallsTo("search:Gull Point Outtakes").Should().Be(0);
        (await h.Library.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Splitting_an_episode_file_moves_it_to_the_right_episode_which_then_gets_its_metadata()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7601, "Quarry Hill", 2016, seasons: 1, episodesPerSeason: 4);
        await VideoLibraryAsync(h, "TV/Quarry Hill (2016)/Season 01/Quarry Hill - S01E01.mkv", "TV/Quarry Hill (2016)/Season 01/Quarry Hill - S01E01 - Alt.mkv");
        await h.RunUntilIdleAsync();
        var show = await h.RootAsync(CatalogItemType.Show, "Quarry Hill");
        var e1 = await EpisodeAsync(h, show.Id, 1, 1);
        var alt = await h.Library.FileAsync("TV/Quarry Hill (2016)/Season 01/Quarry Hill - S01E01 - Alt.mkv");

        var split = await h.Admin.SplitAsync(e1.Id, new CatalogSplitRequest { FileId = alt.Id, Season = 1, Episode = 4 }, None);
        split.Succeeded.Should().BeTrue(split.Message);
        await h.RunUntilIdleAsync();

        var e4 = await EpisodeAsync(h, show.Id, 1, 4);
        e4.Id.Should().Be(split.ItemId);
        e4.Title.Should().Be("Quarry Hill Chapter 1.4");
        (await h.Library.ItemsOfFileAsync(alt.Id)).Should().Equal(e4.Id);
        (await h.Admin.SplitAsync(e1.Id, new CatalogSplitRequest { FileId = alt.Id, Season = 1, Episode = 2 }, None)).Error
            .Should().Be(CatalogActionError.BadRequest, "the file is no longer a version of episode 1");
    }

    [Fact]
    public async Task A_music_split_sets_MatchLocked_so_a_rescan_keeps_the_file_on_its_new_track_and_keeps_its_performers()
    {
        using var h = new MatchingHarness();
        var library = await h.Library.CreateLibraryAsync(LibraryKind.Music, "music");
        FakeMedia Track(string title) => new() { Duration = 200, Tags = new MusicTrackTags { Title = title, Track = 1, Album = "Tide Songs", Artists = ["Harbor Choir"], Year = 2004 } };
        var studio = h.Library.Write("music/Harbor Choir/Tide Songs/01 - Dawn.flac", Track("Dawn"));
        var live = h.Library.Write("music/Harbor Choir/Tide Songs/01 - Dawn (take 2).flac", Track("Dawn"));
        await h.Library.ScanAndProbeAsync(library);
        var track = (await h.Library.ItemsAsync(CatalogItemType.Track)).Single();
        var liveFile = await h.Library.FileAsync("music/Harbor Choir/Tide Songs/01 - Dawn (take 2).flac");

        var split = await h.Admin.SplitAsync(track.Id, new CatalogSplitRequest { FileId = liveFile.Id, Title = "Dawn (Take 2)" }, None);

        split.Succeeded.Should().BeTrue(split.Message);
        var separate = await h.Library.ItemAsync(split.ItemId);
        separate.MatchLocked.Should().BeTrue();
        separate.ParentId.Should().Be(track.ParentId);
        await using (var db = h.Library.Db())
        {
            var performers = await db.TrackArtists.Where(l => l.TrackId == track.Id).Select(l => l.ArtistId).OrderBy(a => a).ToListAsync();
            performers.Should().NotBeEmpty();
            (await db.TrackArtists.Where(l => l.TrackId == split.ItemId).Select(l => l.ArtistId).OrderBy(a => a).ToListAsync())
                .Should().Equal(performers, "the separate track keeps the original's performers (the scan never syncs a locked track's)");
        }
        await h.Library.Probes.ClassifyMusicFoldersAsync([(library, studio)], None);
        (await h.Library.ItemsOfFileAsync(liveFile.Id)).Should().ContainSingle().Which.Should().Be(split.ItemId, "the folder scan keeps a file on a locked track");
        (await h.Library.RecomputeAllAsync()).Should().Be(0);
        _ = live;
    }

    /******************************************************************
     *  The gate rule
     ******************************************************************/

    [Fact]
    public async Task The_worker_never_holds_the_gate_while_a_provider_call_is_blocked_so_a_scan_completes()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91030, "Long Wait", 2005);
        var library = await VideoLibraryAsync(h, "Movies/Long Wait (2005)/Long Wait (2005).mkv");
        h.Provider.BlockPrefix = "movie:";
        h.Provider.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pass = h.Matcher.RunPassAsync(None);
        await h.Provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.Library.Write("Movies/Second Wait (2006)/Second Wait (2006).mkv");
        var scan = await h.Library.ScanAsync(library).WaitAsync(TimeSpan.FromSeconds(20));

        scan.Counts.FilesAdded.Should().Be(1, "the scan needs the gate and got it while the provider call was blocked");
        pass.IsCompleted.Should().BeFalse();
        h.Provider.Block.SetResult();
        (await pass.WaitAsync(TimeSpan.FromSeconds(20))).Written.Should().Be(1);
    }

    [Fact]
    public async Task The_worker_never_holds_the_gate_while_an_artwork_ingest_is_blocked_so_a_scan_completes()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91031, "Slow Paint", 2007);
        var library = await VideoLibraryAsync(h, "Movies/Slow Paint (2007)/Slow Paint (2007).mkv");
        h.Store.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var pass = h.Matcher.RunPassAsync(None);
        await h.Store.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.Library.Write("Movies/Fresh Paint (2008)/Fresh Paint (2008).mkv");
        (await h.Library.ScanAsync(library).WaitAsync(TimeSpan.FromSeconds(20))).Counts.FilesAdded.Should().Be(1);

        h.Store.Block.SetResult();
        h.Store.Block = null;
        (await pass.WaitAsync(TimeSpan.FromSeconds(20))).Written.Should().Be(1);
    }

    [Fact]
    public async Task No_provider_call_or_artwork_ingest_ever_runs_while_the_gate_is_held()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(91070, "Cold Front", 2009);
        h.Provider.AddMovie(91071, "Warm Front", 2010);
        h.Provider.AddShow(7701, "Pine Ward", 2015, seasons: 2, episodesPerSeason: 2);
        await VideoLibraryAsync(h,
            "Movies/Cold Front (2009)/Cold Front (2009).mkv", "Movies/Cold Front (2009)/Cold Front (2009) - Other.mkv",
            "TV/Pine Ward (2015)/Season 01/Pine Ward - S01E01.mkv", "TV/Pine Ward (2015)/Season 02/Pine Ward - S02E02.mkv",
            "TV/PW/Season 01/PW - S01E02.mkv");
        await h.RunUntilIdleAsync();
        var cold = await h.RootAsync(CatalogItemType.Movie, "Cold Front");
        var other = await h.Library.FileAsync("Movies/Cold Front (2009)/Cold Front (2009) - Other.mkv");

        (await h.Matcher.RefreshItemAsync(cold.Id, None)).Succeeded.Should().BeTrue();
        (await h.Matcher.FixMatchAsync((await h.RootAsync(CatalogItemType.Show, "PW")).Id, 7701, None)).Succeeded.Should().BeTrue();
        (await h.Admin.SplitAsync(cold.Id, new CatalogSplitRequest { FileId = other.Id, TmdbId = 91071 }, None)).Succeeded.Should().BeTrue();
        await h.Matcher.RequestRefreshAllAsync(None);
        await h.RunUntilIdleAsync();

        h.Provider.Calls.Should().NotBeEmpty();
        h.Store.Ingests.Should().BeGreaterThan(0);
        h.Provider.GateViolations.Should().Be(0, "providers are never called while LibraryMutationGate is held");
        h.Store.Violations.Should().Be(0, "artwork is never ingested while LibraryMutationGate is held");
    }

    /******************************************************************
     *  Demo mode end to end (real fixture provider, network blocked)
     ******************************************************************/

    [Fact]
    public async Task Demo_mode_matches_fixture_titles_ingests_artwork_and_sets_colors_with_the_network_blocked()
    {
        var fixtures = CatalogFixtures.CopyDemo();
        var priorMode = Environment.GetEnvironmentVariable(DemoMode.ModeVariable);
        var priorDir  = Environment.GetEnvironmentVariable(DemoMode.FixturesVariable);
        Environment.SetEnvironmentVariable(DemoMode.ModeVariable, "1");
        Environment.SetEnvironmentVariable(DemoMode.FixturesVariable, fixtures);
        try
        {
            // The real selector, with a TMDB key configured: demo mode must still win and never touch the network.
            using var h = new MatchingHarness(replaceSelector: false, configure: services =>
                services.Replace(ServiceDescriptor.Singleton<ICatalogIntegrations>(new FakeIntegrations
                {
                    Tmdb = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
                })));
            await VideoLibraryAsync(h,
                "Movies/Lantern Row (2003)/Lantern Row (2003).mkv",
                "Movies/The Copper Hour (2015)/The Copper Hour (2015).mkv",
                "TV/Saltmarsh (2020)/Season 01/Saltmarsh - S01E01.mkv",
                "TV/Paper Comets (2018)/Season 01/Paper Comets - S01E01.mkv",
                "TV/Paper Comets (2018)/Season 01/Paper Comets - S01E02.mkv",
                "TV/Paper Comets (2018)/Season 02/Paper Comets - S02E01.mkv");

            await h.RunUntilIdleAsync();

            h.Network.Attempts.Should().Be(0, "demo mode never uses the network");
            h.MatchStatus.DemoMode.Should().BeTrue();
            var colors = new Regex("^\\{\"background\":\"#[0-9a-f]{6}\",\"accent\":\"#[0-9a-f]{6}\"\\}$");

            var lantern = await h.RootAsync(CatalogItemType.Movie, "Lantern Row");
            lantern.MatchState.Should().Be(MatchState.Matched);
            lantern.TmdbId.Should().Be(91001);
            lantern.IdentityKey.Should().Be("movie:tmdb:91001");
            lantern.Overview.Should().Be("Two neighbours trade letters across a flooded street.");
            lantern.ContentRating.Should().Be("PG-13");
            lantern.RatingRank.Should().Be(13);
            lantern.ImdbId.Should().Be("tt0091001");
            foreach (var key in new[] { lantern.PosterKey, lantern.BackdropKey, lantern.LogoKey })
                h.Store.GetInfo(key!).Should().NotBeNull("poster, backdrop and logo are ingested (featured needs backdrop and logo)");
            lantern.ColorsJson.Should().MatchRegex(colors.ToString());
            lantern.ColorsJson.Should().Be(h.Store.GetInfo(lantern.BackdropKey!)!.Colors!.ToJson());
            lantern.TrailersJson.Should().Be("""[{"name":"Trailer","site":"YouTube","key":"LantRow1234"}]""");
            await using (var db = h.Library.Db())
            {
                var cast = await db.Credits.Where(c => c.CatalogItemId == lantern.Id && c.Kind == CreditKind.Cast).OrderBy(c => c.Order)
                                   .Join(db.People, c => c.PersonId, p => p.Id, (c, p) => new { p.Name, p.TmdbId, p.ProfileKey, c.Character }).ToListAsync();
                cast.Select(c => c.Name).Should().Equal("Mira Holt", "Bram Quill");
                cast[0].ProfileKey.Should().NotBeNull();
                cast[1].ProfileKey.Should().BeNull("its profile file does not exist");
            }

            var copper = await h.RootAsync(CatalogItemType.Movie, "The Copper Hour");
            copper.TmdbId.Should().Be(91002);
            copper.PosterKey.Should().NotBeNull();
            copper.LogoKey.Should().BeNull("an SVG logo is never used");
            copper.BackdropKey.Should().BeNull("a file outside the fixture folder is refused");
            copper.ColorsJson.Should().Be(h.Store.GetInfo(copper.PosterKey!)!.Colors!.ToJson(), "without a backdrop the poster gives the colors");
            copper.RatingSystem.Should().Be(RatingSystem.Movie);
            copper.RatingRank.Should().BeNull("only a GB certification exists and the rating country is US");

            var saltmarsh = await h.RootAsync(CatalogItemType.Show, "Saltmarsh");
            saltmarsh.TmdbId.Should().Be(93001);
            (await EpisodeAsync(h, saltmarsh.Id, 1, 1)).Title.Should().Be("High Water");
            (await EpisodeAsync(h, saltmarsh.Id, 1, 1)).RatingRank.Should().Be(17);
            saltmarsh.LogoKey.Should().NotBeNull();
            saltmarsh.ColorsJson.Should().MatchRegex(colors.ToString());

            var comets = await h.RootAsync(CatalogItemType.Show, "Paper Comets");
            comets.Status.Should().Be("Ended");
            // Monthly, spread by up to ±10 % per title (refresh jitter).
            (comets.NextMatchAttemptAt!.Value - h.Library.Time.GetUtcNow().UtcDateTime).Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromDays(3.1));
            var first = await EpisodeAsync(h, comets.Id, 1, 1);
            first.Title.Should().Be("Crease");
            first.ThumbKey.Should().NotBeNull();
            first.ColorsJson.Should().MatchRegex(colors.ToString());
            (await EpisodeAsync(h, comets.Id, 1, 2)).Title.Should().Be("Glue");
            (await EpisodeAsync(h, comets.Id, 2, 1)).Title.Should().Be("Ink");
            (await h.Library.RecomputeAllAsync()).Should().Be(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DemoMode.ModeVariable, priorMode);
            Environment.SetEnvironmentVariable(DemoMode.FixturesVariable, priorDir);
            try { Directory.Delete(fixtures, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Without_a_provider_nothing_is_touched_and_the_admin_sees_why()
    {
        using var h = new MatchingHarness();
        h.Selector.Provider = null;
        await VideoLibraryAsync(h, "Movies/Kept Local (2001)/Kept Local (2001).mkv");
        var before = Snapshot((await h.Library.ItemsAsync(CatalogItemType.Movie)).Single());

        (await h.Matcher.RunPassAsync(None)).Stop.Should().Be(MatchPassStop.ProviderUnavailable);

        Snapshot((await h.Library.ItemsAsync(CatalogItemType.Movie)).Single()).Should().Be(before);
        h.MatchStatus.State.Should().Be(CatalogMatchActivity.Unavailable);
        h.MatchStatus.Message.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task With_TMDB_turned_off_nothing_is_sent_and_turning_it_on_looks_for_the_unmatched_titles_at_once()
    {
        var priorMode = Environment.GetEnvironmentVariable(DemoMode.ModeVariable);
        Environment.SetEnvironmentVariable(DemoMode.ModeVariable, null);
        try
        {
            // The real selector and TMDB client with a user key configured, over a recording handler.
            Action? onSearch = null;
            var handler = new RecordingHandler(request =>
            {
                if (request.RequestUri!.AbsolutePath.StartsWith("/3/search/", StringComparison.Ordinal)) Interlocked.Exchange(ref onSearch, null)?.Invoke();
                return TmdbRoutes.Standard(request);
            });
            using var h = new MatchingHarness(replaceSelector: false, configure: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IHttpClientFactory>(new HandlerFactory(handler)));
                services.Replace(ServiceDescriptor.Singleton<ICatalogIntegrations>(new FakeIntegrations
                {
                    Tmdb = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
                }));
            });
            SaveSettings(h, s => s.FetchTmdbMetadata = false);
            await VideoLibraryAsync(h, "Movies/Harbor Lights (1984)/Harbor Lights (1984).mkv");
            var before = Snapshot((await h.Library.ItemsAsync(CatalogItemType.Movie)).Single());

            (await h.Matcher.RunPassAsync(None)).Stop.Should().Be(MatchPassStop.ProviderUnavailable);

            handler.Count.Should().Be(0, "nothing is sent to TMDB while it is turned off");
            Snapshot((await h.Library.ItemsAsync(CatalogItemType.Movie)).Single()).Should().Be(before);
            h.MatchStatus.ProviderState.Should().Be(MetadataProviderState.Disabled);
            h.MatchStatus.Message.Should().Be("TMDB is turned off in the media server settings.");

            while (await h.Matcher.WaitForWakeAsync(TimeSpan.Zero, None)) { }
            SaveSettings(h, s => s.FetchTmdbMetadata = true);
            (await h.Matcher.WaitForWakeAsync(TimeSpan.Zero, None)).Should().BeTrue("turning TMDB on wakes the matcher");

            await h.RunUntilIdleAsync();
            handler.Count.Should().BeGreaterThan(0);
            var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
            (item.MatchState, item.TmdbId).Should().Be((MatchState.Matched, 9001));

            // Turned off while a pass runs: no credentials pause, and turning it back on wakes the matcher again.
            onSearch = () => SaveSettings(h, s => s.FetchTmdbMetadata = false);
            await VideoLibraryAsync(h, "Movies/Le Ciel Errant (1999)/Le Ciel Errant (1999).mkv");
            (await h.RunUntilIdleAsync()).Last().Stop.Should().Be(MatchPassStop.ProviderUnavailable);
            h.MatchStatus.State.Should().Be(CatalogMatchActivity.Unavailable);
            h.MatchStatus.ProviderState.Should().Be(MetadataProviderState.Disabled);
            h.MatchStatus.Message.Should().Be("TMDB is turned off in the media server settings.");
            handler.Requests.Should().NotContain(r => r.PathAndQuery.StartsWith("/3/movie/9101", StringComparison.Ordinal));

            while (await h.Matcher.WaitForWakeAsync(TimeSpan.Zero, None)) { }
            SaveSettings(h, s => s.FetchTmdbMetadata = true);
            (await h.Matcher.WaitForWakeAsync(TimeSpan.Zero, None)).Should().BeTrue();
            await h.RunUntilIdleAsync();
            handler.Requests.Should().Contain(r => r.PathAndQuery.StartsWith("/3/movie/9101", StringComparison.Ordinal), "the title goes to TMDB at once");
        }
        finally
        {
            Environment.SetEnvironmentVariable(DemoMode.ModeVariable, priorMode);
        }
    }

    private static async Task MakeDueAsync(MatchingHarness h, params int[] ids)
    {
        await using var db = h.Library.Db();
        var due = h.Library.Time.GetUtcNow().UtcDateTime.AddMinutes(-1);
        await db.CatalogItems.Where(i => ids.Contains(i.Id)).ExecuteUpdateAsync(u => u.SetProperty(i => i.NextMatchAttemptAt, due));
    }

    private static void SaveSettings(MatchingHarness h, Action<MediaServerSettings> change)
    {
        var store = h.Services.GetRequiredService<MediaServerSettingsStore>();
        var settings = store.Current.Clone();
        change(settings);
        store.Save(settings);
    }

    /******************************************************************
     *  Sonarr / Radarr folder evidence
     ******************************************************************/

    [Fact]
    public async Task A_Radarr_folder_match_whose_title_differs_is_never_used_so_an_untracked_second_film_is_not_merged_into_the_tracked_one()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94101, "Harbor Night", 2003);
        h.Provider.AddMovie(94102, "Harbor Dawn", 2004);
        const string tracked = "Movies/Harbor Night (2003)/Harbor Night (2003).mkv";
        const string untracked = "Movies/Harbor Night (2003)/Harbor Dawn (2004).mkv";
        h.Arr.Movie(h.Library.PathOf(tracked), 94101);
        // Radarr does not track the second film: only its folder is known, as Harbor Night's.
        h.Arr.MovieFolder(h.Library.PathOf(untracked), 94101, "Harbor Night", 2003);
        await VideoLibraryAsync(h, tracked, untracked);
        var dawnFile = await h.Library.FileAsync(untracked);
        var dawnRoot = (await h.Library.ItemsOfFileAsync(dawnFile.Id)).Single();
        var alice = await h.Library.AddUserAsync("alice");
        await h.Library.SetStateAsync(alice, dawnRoot, playCount: 2, position: 600);

        await h.RunUntilIdleAsync();

        var night = await h.RootAsync(CatalogItemType.Movie, "Harbor Night");
        night.TmdbId.Should().Be(94101);
        (await h.Library.ItemsOfFileAsync(dawnFile.Id)).Should().Equal([dawnRoot], "the second film keeps its own title");
        var dawn = await h.Library.ItemAsync(dawnRoot);
        dawn.TmdbId.Should().Be(94102, "it is matched on its own title, not on the folder's");
        dawn.IdentityKey.Should().Be("movie:tmdb:94102");
        await using var db = h.Library.Db();
        (await db.UserItemStates.SingleAsync(s => s.PlayerUserId == alice)).CatalogItemId.Should().Be(dawnRoot, "nobody's progress is merged into another film");
    }

    [Fact]
    public async Task A_Radarr_folder_match_whose_title_agrees_is_used_before_any_search()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94103, "Quiet Bay", 2010);
        const string file = "Movies/Quiet Bay (2010)/Quiet Bay (2010).mkv";
        h.Arr.MovieFolder(h.Library.PathOf(file), 94103, "Quiet Bay", 2010);
        await VideoLibraryAsync(h, file);

        await h.RunUntilIdleAsync();

        (await h.RootAsync(CatalogItemType.Movie, "Quiet Bay")).TmdbId.Should().Be(94103);
        h.Provider.CallsTo("search:").Should().Be(0, "agreeing folder evidence from Radarr comes before a title search");
    }

    /******************************************************************
     *  Fix match is one transaction
     ******************************************************************/

    [Fact]
    public async Task A_fix_match_that_cannot_be_saved_changes_nothing_not_even_the_identity_key()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94201, "Tin Lantern", 2007);
        h.Provider.AddMovie(94202, "Tin Lantern Returns", 2009);
        await VideoLibraryAsync(h, "Movies/Tin Lantern (2007)/Tin Lantern (2007).mkv");
        await h.RunUntilIdleAsync();
        var before = await h.RootAsync(CatalogItemType.Movie, "Tin Lantern");
        before.IdentityKey.Should().Be("movie:tmdb:94201");

        h.Library.Writes.FailWhen = text => text.Contains("INSERT INTO \"Credits\"", StringComparison.Ordinal);
        var failed = await h.Matcher.FixMatchAsync(before.Id, 94202, None);
        h.Library.Writes.FailWhen = null;

        failed.Succeeded.Should().BeFalse();
        var after = await h.Library.ItemAsync(before.Id);
        after.IdentityKey.Should().Be("movie:tmdb:94201", "the re-key and the match are one unit: nothing of a failed fix is committed");
        after.TmdbId.Should().Be(94201);
        after.MatchState.Should().Be(MatchState.Matched);
        after.MatchLocked.Should().BeFalse();

        var retried = await h.Matcher.FixMatchAsync(before.Id, 94202, None);
        retried.Succeeded.Should().BeTrue(retried.Message);
        var fixedUp = await h.Library.ItemAsync(before.Id);
        (fixedUp.IdentityKey, fixedUp.TmdbId, fixedUp.MatchState, fixedUp.MatchLocked).Should().Be(("movie:tmdb:94202", 94202, MatchState.Manual, true));
    }

    [Fact]
    public async Task A_refresh_takes_the_TMDB_id_from_the_identity_key_so_a_stale_TmdbId_never_rekeys_the_title_back()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94211, "Rust Harbor", 2011);
        h.Provider.AddMovie(94212, "Rust Harbor Redux", 2012);
        await VideoLibraryAsync(h, "Movies/Rust Harbor (2011)/Rust Harbor (2011).mkv");
        await h.RunUntilIdleAsync();
        var item = await h.RootAsync(CatalogItemType.Movie, "Rust Harbor");

        // What an interrupted two-step fix used to leave: the new key with the old TMDB id, matched and unlocked.
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.IdentityKey, "movie:tmdb:94212"));
        h.Advance(TimeSpan.FromDays(40));

        await h.RunUntilIdleAsync();

        var after = await h.Library.ItemAsync(item.Id);
        after.IdentityKey.Should().Be("movie:tmdb:94212", "the key identifies the title; the refresh never re-keys it back");
        after.TmdbId.Should().Be(94212);
        after.Title.Should().Be("Rust Harbor Redux");
        h.Provider.CallsTo("movie:94211").Should().Be(1, "only the first match fetched the old id");
    }

    /******************************************************************
     *  Rating country and metadata language changes
     ******************************************************************/

    [Fact]
    public async Task Changing_the_rating_country_rerates_every_title_locally_locked_ones_and_episodes_included()
    {
        using var h = new MatchingHarness();
        var paper = h.Provider.AddMovie(94301, "Paper Kite", 2008);
        h.Provider.Movies[94301] = paper with { Certifications = [new MetadataCertification("US", "PG"), new MetadataCertification("GB", "12A")] };
        var copper = h.Provider.AddMovie(94302, "Copper Kite", 2009);
        h.Provider.Movies[94302] = copper with { Certifications = [new MetadataCertification("US", "PG-13"), new MetadataCertification("GB", "15")] };
        h.Provider.AddShow(7911, "Kite Harbor", 2015, seasons: 1, episodesPerSeason: 2, certification: "TV-14");
        await VideoLibraryAsync(h,
            "Movies/Paper Kite (2008)/Paper Kite (2008).mkv",
            "Movies/Copper Kite (2009)/Copper Kite (2009).mkv",
            "TV/Kite Harbor (2015)/Season 01/Kite Harbor - S01E01.mkv",
            "TV/Kite Harbor (2015)/Season 01/Kite Harbor - S01E02.mkv");
        await h.RunUntilIdleAsync();
        var copperItem = await h.RootAsync(CatalogItemType.Movie, "Copper Kite");
        (await h.Matcher.FixMatchAsync(copperItem.Id, 94302, None)).Succeeded.Should().BeTrue();
        (await h.Library.ItemAsync(copperItem.Id)).MatchLocked.Should().BeTrue();
        (await h.RootAsync(CatalogItemType.Movie, "Paper Kite")).RatingRank.Should().Be(CertificationLadder.Find("US", RatingSystem.Movie, "PG")!.Rank);

        // No provider at all and no request: the stored certifications are enough.
        h.Provider.Calls.Clear();
        h.Selector.Provider = null;
        SaveSettings(h, s => s.RatingCountry = "GB");
        await h.Matcher.RunPassAsync(None);

        var paperItem = await h.RootAsync(CatalogItemType.Movie, "Paper Kite");
        (paperItem.ContentRating, paperItem.RatingCountry, paperItem.RatingRank)
            .Should().Be(("12A", "GB", CertificationLadder.Find("GB", RatingSystem.Movie, "12A")!.Rank));
        var locked = await h.Library.ItemAsync(copperItem.Id);
        (locked.ContentRating, locked.RatingCountry, locked.RatingRank)
            .Should().Be(("15", "GB", 15), "a locked title is re-rated too: a rating is never an administrator's choice");
        locked.MatchLocked.Should().BeTrue();
        var show = await h.RootAsync(CatalogItemType.Show, "Kite Harbor");
        (show.ContentRating, show.RatingRank).Should().Be(("15", 15));
        (await h.ChildrenAsync(show.Id)).Should().OnlyContain(c => c.ContentRating == "15" && c.RatingCountry == "GB" && c.RatingRank == 15);
        h.Provider.Calls.Should().BeEmpty();

        // And back.
        SaveSettings(h, s => s.RatingCountry = "US");
        await h.Matcher.RunPassAsync(None);
        (await h.RootAsync(CatalogItemType.Movie, "Paper Kite")).ContentRating.Should().Be("PG");
        (await h.ChildrenAsync(show.Id)).Should().OnlyContain(c => c.ContentRating == "TV-14");
    }

    [Fact]
    public async Task Changing_the_metadata_language_refreshes_unlocked_matches_in_the_new_language()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94311, "Lantern Fields", 2005);
        h.Provider.AddMovie(94312, "Lantern Hills", 2006);
        await VideoLibraryAsync(h, "Movies/Lantern Fields (2005)/Lantern Fields (2005).mkv", "Movies/Lantern Hills (2006)/Lantern Hills (2006).mkv");
        await h.RunUntilIdleAsync();
        var hills = await h.RootAsync(CatalogItemType.Movie, "Lantern Hills");
        (await h.Matcher.FixMatchAsync(hills.Id, 94312, None)).Succeeded.Should().BeTrue();
        (await h.RootAsync(CatalogItemType.Movie, "Lantern Fields")).MetadataLanguage.Should().Be("en-US");

        h.Provider.Language = "de-DE";
        h.Provider.Calls.Clear();
        SaveSettings(h, s => s.MetadataLanguage = "de-DE");
        await h.RunUntilIdleAsync();

        h.Provider.CallsTo("movie:94311").Should().Be(1, "a match in another language is refreshed at once");
        (await h.RootAsync(CatalogItemType.Movie, "Lantern Fields")).MetadataLanguage.Should().Be("de-DE");
        h.Provider.CallsTo("movie:94312").Should().Be(0, "the worker never touches a locked title");
        (await h.Library.ItemAsync(hills.Id)).MetadataLanguage.Should().Be("en-US");

        h.Provider.Calls.Clear();
        await h.RunUntilIdleAsync();
        h.Provider.Calls.Should().BeEmpty("once refreshed in the new language nothing is due");
    }

    [Fact]
    public async Task Demo_fixtures_in_a_non_English_language_are_not_refreshed_again_after_each_restart()
    {
        using var h = new MatchingHarness();
        SaveSettings(h, s => s.MetadataLanguage = "de-DE");
        var fixtures = CatalogFixtures.CopyDemo();
        try
        {
            // Loaded without the settings store: the language the matcher asks for is what gets stored.
            h.Selector.Provider = FixtureMetadataProvider.Load(fixtures);
            await VideoLibraryAsync(h, "Movies/Lantern Row (2003)/Lantern Row (2003).mkv");
            await h.RunUntilIdleAsync();
            var first = await h.RootAsync(CatalogItemType.Movie, "Lantern Row");
            first.MatchState.Should().Be(MatchState.Matched);
            first.MetadataLanguage.Should().Be("de-DE", "the text was asked for in the configured language");

            for (var restart = 1; restart <= 2; restart++)
            {
                h.Advance(TimeSpan.FromHours(1));
                var restarted = ActivatorUtilities.CreateInstance<CatalogMatcher>(h.Services);
                for (var pass = 0; pass < 5 && (await restarted.RunPassAsync(None)).Stop == MatchPassStop.Continue; pass++) { }

                var now = await h.Library.ItemAsync(first.Id);
                now.MetadataRefreshedAt.Should().Be(first.MetadataRefreshedAt, $"restart {restart} alone refreshes nothing");
                now.MetadataLanguage.Should().Be("de-DE");
            }
        }
        finally
        {
            try { Directory.Delete(fixtures, recursive: true); } catch (IOException) { /* best effort */ }
        }
    }

    /******************************************************************
     *  Ratings after a merge into a locked show
     ******************************************************************/

    [Fact]
    public async Task Episodes_merged_into_a_locked_show_take_its_rating_in_the_same_write()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7901, "Signal Hill", 2012, seasons: 1, episodesPerSeason: 3, certification: "TV-MA");
        var library = await VideoLibraryAsync(h, "TV/Signal Hill (2012)/Season 01/Signal Hill - S01E01.mkv");
        await h.RunUntilIdleAsync();
        var locked = await h.RootAsync(CatalogItemType.Show, "Signal Hill");
        (await h.Matcher.FixMatchAsync(locked.Id, 7901, None)).Succeeded.Should().BeTrue();

        // Another folder of the same show appears: a local, unrated show until the matcher merges it.
        h.Library.Write("TV/Signal Hill/Season 01/Signal Hill - S01E02.mkv");
        await h.Library.ScanAndProbeAsync(library);
        var local = (await h.Library.ItemsAsync(CatalogItemType.Show)).Single(s => s.Id != locked.Id);
        (await h.ChildrenAsync(local.Id)).Should().OnlyContain(c => c.RatingRank == null);

        (await h.Matcher.RunPassAsync(None)).Written.Should().Be(1);

        (await h.Library.Identity.ResolveAliasAsync(local.Id)).Should().Be(locked.Id, "it merged into the locked holder");
        var children = await h.ChildrenAsync(locked.Id);
        children.Where(c => c.Type == CatalogItemType.Episode).Select(e => e.Index).Should().Equal(1, 2);
        children.Should().OnlyContain(c => c.RatingRank == 17 && c.ContentRating == "TV-MA" && c.RatingSystem == RatingSystem.Tv,
                                      "re-parented episodes carry the surviving show's rating at once, not after a later pass");
    }

    /******************************************************************
     *  Date-named episodes
     ******************************************************************/

    [Fact]
    public async Task A_date_named_episode_is_looked_up_by_air_date_even_when_TMDB_lists_that_years_season_and_keeps_its_date()
    {
        using var h = new MatchingHarness();
        var show = h.Provider.AddShow(7801, "Morning Wire", 2021, seasons: 1, episodesPerSeason: 1);
        h.Provider.Seasons.Remove((7801, 1));
        var still = FakeMetadataProvider.Image("/mw-still.jpg", MetadataImageKind.Still);
        // TMDB lists this show by year; its "episode 117" aired in April, the episode of 17 January is number 3.
        h.Provider.Seasons[(7801, 2021)] = new SeasonMetadata
        {
            ShowTmdbId = 7801, SeasonNumber = 2021, TmdbId = 78012021, Name = "2021", AirDate = new DateOnly(2021, 1, 3), Language = "en-US",
            Episodes =
            [
                new EpisodeMetadata(2021, 3, 78010003, "Morning Wire: January 17", "The 17 January edition.", new DateOnly(2021, 1, 17), 30, 6.1, still),
                new EpisodeMetadata(2021, 117, 78010117, "Morning Wire: April 27", "The 27 April edition.", new DateOnly(2021, 4, 27), 30, 6.2, still),
            ],
        };
        h.Provider.Shows[7801] = show with { Seasons = [new MetadataSeasonSummary(2021, 78012021, "2021", null, new DateOnly(2021, 1, 3), 2, null)] };
        await VideoLibraryAsync(h, "TV/Morning Wire (2021)/Morning Wire - 2021-01-17.mkv");

        await h.RunUntilIdleAsync();

        var root = await h.RootAsync(CatalogItemType.Show, "Morning Wire");
        var episode = (await h.ChildrenAsync(root.Id)).Single(i => i.Type == CatalogItemType.Episode);
        (episode.ParentIndex, episode.Index).Should().Be((2021, 117), "the date-based identity is kept");
        episode.Title.Should().Be("Morning Wire: January 17", "the episode that aired that day, never TMDB's unrelated episode 117");
        episode.ReleaseDate.Should().Be(new DateOnly(2021, 1, 17), "the date from the file name is never replaced");
        episode.TmdbId.Should().Be(78010003);
    }

    /******************************************************************
     *  A store that cannot be written
     ******************************************************************/

    [Fact]
    public async Task An_artwork_store_that_cannot_be_written_is_a_transient_failure_not_a_failed_match()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94401, "Full Disk", 2013);
        await VideoLibraryAsync(h, "Movies/Full Disk (2013)/Full Disk (2013).mkv");
        h.Store.WriteFailure = () => new IOException("No space left on device");

        var pass = await h.Matcher.RunPassAsync(None);

        pass.Stop.Should().Be(MatchPassStop.Transient, "the pass stops instead of charging every title an attempt");
        var item = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single();
        item.MatchState.Should().Be(MatchState.Unmatched);
        item.MatchAttempts.Should().Be(0);
        item.MatchIssue.Should().Be(MatchIssue.None);
        item.NextMatchAttemptAt.Should().BeAfter(h.Library.Time.GetUtcNow().UtcDateTime);

        h.Store.WriteFailure = null;
        h.Advance(TimeSpan.FromMinutes(10));
        await h.RunUntilIdleAsync();
        (await h.Library.ItemAsync(item.Id)).MatchState.Should().Be(MatchState.Matched);
    }

    /******************************************************************
     *  Image records: GC-safe and persistent
     ******************************************************************/

    [Fact]
    public async Task A_remembered_image_restarts_its_originals_grace_period_so_garbage_collection_keeps_it()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94501, "Grace Note", 2014);
        await VideoLibraryAsync(h, "Movies/Grace Note (2014)/Grace Note (2014).mkv");
        await h.RunUntilIdleAsync();
        var item = await h.RootAsync(CatalogItemType.Movie, "Grace Note");
        var poster = item.PosterKey!;
        var store = h.Services.GetRequiredService<ArtworkStore>();
        var original = ArtworkStore.OriginalPath(store.RootDirectory, poster);

        // The poster is unreferenced and old (its title was purged and comes back), then a refresh reuses it from the record.
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Id == item.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.PosterKey, (string?)null));
        File.SetLastWriteTimeUtc(original, DateTime.UtcNow.AddDays(-3));
        await MakeDueAsync(h, item.Id);
        var images = h.Provider.CallsTo("image:");

        (await h.Matcher.RunPassAsync(None)).Written.Should().Be(1);

        h.Provider.CallsTo("image:").Should().Be(images, "the record answered without a download");
        (await h.Library.ItemAsync(item.Id)).PosterKey.Should().Be(poster);
        File.GetLastWriteTimeUtc(original).Should().BeAfter(DateTime.UtcNow.AddHours(-1), "reusing an original restarts its grace period");
        // A collection whose reference snapshot was taken before the write must still keep it.
        await store.CollectGarbageAsync(new HashSet<string>(), None);
        store.GetInfo(poster).Should().NotBeNull();
    }

    [Fact]
    public async Task Remembered_images_survive_a_restart_so_a_routine_refresh_downloads_nothing()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94511, "Second Wind", 2016);
        h.Provider.AddShow(7951, "Tidewater", 2017, seasons: 1, episodesPerSeason: 2);
        await VideoLibraryAsync(h, "Movies/Second Wind (2016)/Second Wind (2016).mkv",
                                "TV/Tidewater (2017)/Season 01/Tidewater - S01E01.mkv", "TV/Tidewater (2017)/Season 01/Tidewater - S01E02.mkv");
        await h.RunUntilIdleAsync();
        var images = h.Provider.CallsTo("image:");
        images.Should().BeGreaterThan(5);

        // A new matcher has none of the old one's memory (a restart); the store's records remain.
        var restarted = ActivatorUtilities.CreateInstance<CatalogMatcher>(h.Services);
        await MakeDueAsync(h, (await h.RootAsync(CatalogItemType.Movie, "Second Wind")).Id, (await h.RootAsync(CatalogItemType.Show, "Tidewater")).Id);
        (await restarted.RunPassAsync(None)).Written.Should().Be(2);

        h.Provider.CallsTo("image:").Should().Be(images, "posters, backdrops, logos, season posters, stills and photos are not downloaded again");
    }

    /******************************************************************
     *  Sonarr / Radarr refreshes
     ******************************************************************/

    [Fact]
    public async Task Only_a_pass_that_needs_them_refreshes_the_Sonarr_Radarr_catalogs()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94601, "Iron Pier", 2001);
        await VideoLibraryAsync(h, "Movies/Iron Pier (2001)/Iron Pier (2001).mkv");
        await h.RunUntilIdleAsync();
        h.Arr.Refreshes.Should().BeGreaterThan(0, "an unmatched title without a TMDB id may use Radarr's");
        new CatalogMatchingOptions().ArrMaxAge.Should().BeGreaterThanOrEqualTo(ArrIdentityCatalog.RefreshInterval,
            "a long import pulls the whole Radarr list at most as often as the refresh worker does");

        Interlocked.Exchange(ref h.Arr.Refreshes, 0);
        h.Advance(TimeSpan.FromDays(40));
        (await h.Matcher.RunPassAsync(None)).Written.Should().Be(1);

        h.Arr.Refreshes.Should().Be(0, "a refresh by TMDB id never consults Sonarr/Radarr");
    }

    [Fact]
    public async Task A_slow_Sonarr_Radarr_refresh_never_holds_the_matching_pass()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94611, "Paused Box", 2002);
        await VideoLibraryAsync(h, "Movies/Paused Box (2002)/Paused Box (2002).mkv");
        h.Options.ArrRefreshWait = TimeSpan.FromMilliseconds(200);
        h.Arr.RefreshBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var pass = await h.Matcher.RunPassAsync(None).WaitAsync(TimeSpan.FromSeconds(15));
            pass.Written.Should().Be(1, "the pass went on with the cached catalogs");
        }
        finally
        {
            h.Arr.RefreshBlock.TrySetResult();
        }
    }

    [Fact]
    public async Task A_slow_Radarr_list_is_downloaded_once_however_many_passes_stop_waiting_for_it()
    {
        // The real catalog over a Radarr whose list takes longer than the passes are willing to wait.
        var pulls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var radarr = new RecordingHandler(async (request, cancellationToken) =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/v3/movie" && Interlocked.Increment(ref pulls) == 2) secondPull.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return Responses.Json("""[{"id":4,"title":"Field Notes","year":1999,"path":"/movies/Field Notes (1999)","tmdbId":94701}]""");
        });
        var time = new OffsetTimeProvider();
        var arr = new ArrIdentityCatalog(new FakeIntegrations
        {
            Radarr = new ArrIntegration { Enabled = true, BaseUrl = "http://radarr.test:7878", ApiKey = "radarr-synthetic-key" },
        }, new HandlerFactory(radarr), new ProviderRequestLimiter(), time);
        using var h = new MatchingHarness(configure: services => services.Replace(ServiceDescriptor.Singleton<IArrIdentityLookup>(arr)));
        h.Options.BatchSize = 1;
        h.Options.ArrRefreshWait = TimeSpan.FromMilliseconds(100);
        var files = Enumerable.Range(0, 5).Select(i => $"Movies/Quarry Light {i} ({2000 + i})/Quarry Light {i} ({2000 + i}).mkv").ToArray();
        for (var i = 0; i < 5; i++) h.Provider.AddMovie(94710 + i, $"Quarry Light {i}", 2000 + i);
        await VideoLibraryAsync(h, files);

        try
        {
            var passes = await h.RunUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(60));
            passes.Sum(p => p.Written).Should().Be(5, "every pass went on with the cached catalogs");
        }
        finally
        {
            release.TrySetResult();
        }

        // The passes that queued behind the running download find the catalog fresh once it ends.
        await Task.WhenAny(secondPull.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        await arr.RefreshDueAsync(force: false, None).WaitAsync(TimeSpan.FromSeconds(20));   // queued after every earlier caller
        Volatile.Read(ref pulls).Should().Be(1, "one stale catalog needs one download, however many passes stopped waiting for it");
        arr.GetStatus(ArrSource.Radarr).Titles.Should().Be(1);
    }

    /******************************************************************
     *  Refresh all past the response cache
     ******************************************************************/

    [Fact]
    public async Task Refresh_all_fetches_past_the_response_cache_and_reuses_stored_images()
    {
        var handler = new RecordingHandler(request => request.RequestUri!.Host == "image.tmdb.org"
            ? Responses.Image(request.RequestUri.AbsolutePath.EndsWith(".png", StringComparison.Ordinal)
                                  ? TestImages.Logo(400, 120, SKColors.Gold)
                                  : TestImages.Solid(300, 450, SKColors.SteelBlue), request.RequestUri.AbsolutePath.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg")
            : TmdbRoutes.Standard(request));
        using var h = new MatchingHarness(configure: services =>
            services.Replace(ServiceDescriptor.Singleton<ICatalogIntegrations>(new FakeIntegrations
            {
                Tmdb = new TmdbIntegration { Enabled = true, ApiKey = TmdbHarness.V3Key },
            })));
        using var tmdb = new TmdbMetadataProvider(new HandlerFactory(handler), h.Services.GetRequiredService<ICatalogIntegrations>(), new ProviderRequestLimiter(),
                                                  h.Services.GetRequiredService<MediaServerSettingsStore>());
        h.Selector.Provider = tmdb;
        await VideoLibraryAsync(h, "Movies/Harbor Lights (1984)/Harbor Lights (1984) {tmdb-9001}.mkv");
        int MovieRequests() => handler.Requests.Count(r => r.PathAndQuery.StartsWith("/3/movie/9001", StringComparison.Ordinal));
        int ImageRequests() => handler.Requests.Count(r => r.Url.StartsWith("https://image.tmdb.org/", StringComparison.Ordinal));
        await h.RunUntilIdleAsync();
        MovieRequests().Should().Be(1);
        var images = ImageRequests();

        (await h.Matcher.RequestRefreshAllAsync(None)).Should().Be(1);
        await h.RunUntilIdleAsync();

        MovieRequests().Should().Be(2, "Refresh all asks TMDB again instead of answering from the 2-hour cache");
        ImageRequests().Should().Be(images, "a TMDB image path never changes content, so stored images are reused");

        // The bypass was for that one refresh: the next routine refresh may use the (fresh) cached answer again.
        await MakeDueAsync(h, (await h.Library.ItemsAsync(CatalogItemType.Movie)).Single().Id);
        (await h.Matcher.RunPassAsync(None)).Written.Should().Be(1);
        MovieRequests().Should().Be(2);
    }

    /******************************************************************
     *  Weekly refreshes of long shows and refresh jitter
     ******************************************************************/

    [Fact]
    public async Task A_weekly_refresh_of_a_continuing_show_rereads_only_its_latest_and_stale_seasons()
    {
        using var h = new MatchingHarness();
        h.Provider.AddShow(7921, "Long Haul", 2010, seasons: 4, episodesPerSeason: 1);
        await VideoLibraryAsync(h,
            "TV/Long Haul (2010)/Season 01/Long Haul - S01E01.mkv", "TV/Long Haul (2010)/Season 02/Long Haul - S02E01.mkv",
            "TV/Long Haul (2010)/Season 03/Long Haul - S03E01.mkv", "TV/Long Haul (2010)/Season 04/Long Haul - S04E01.mkv");
        await h.RunUntilIdleAsync();
        var show = await h.RootAsync(CatalogItemType.Show, "Long Haul");
        Enumerable.Range(1, 4).Select(s => h.Provider.CallsTo($"season:7921:{s}")).Should().OnlyContain(c => c == 1);
        h.Provider.Calls.Clear();

        h.Advance(TimeSpan.FromDays(8));
        await h.RunUntilIdleAsync();
        Enumerable.Range(1, 4).Select(s => h.Provider.CallsTo($"season:7921:{s}")).Should().Equal(0, 0, 1, 1);

        // A season not re-read for a month is re-read with the latest ones.
        await using (var db = h.Library.Db())
            await db.CatalogItems.Where(i => i.Type == CatalogItemType.Season && i.ParentId == show.Id && i.Index == 1)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.MetadataRefreshedAt, DateTime.UtcNow.AddDays(-40)));
        h.Provider.Calls.Clear();
        h.Advance(TimeSpan.FromDays(8));
        await h.RunUntilIdleAsync();
        Enumerable.Range(1, 4).Select(s => h.Provider.CallsTo($"season:7921:{s}")).Should().Equal(1, 0, 1, 1);

        // An administrator's Refresh re-reads everything.
        h.Provider.Calls.Clear();
        (await h.Matcher.RefreshItemAsync(show.Id, None)).Succeeded.Should().BeTrue();
        Enumerable.Range(1, 4).Select(s => h.Provider.CallsTo($"season:7921:{s}")).Should().OnlyContain(c => c == 1);
    }

    [Fact]
    public async Task Refreshes_of_titles_matched_together_are_spread_around_their_interval()
    {
        using var h = new MatchingHarness();
        var files = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            h.Provider.AddMovie(94701 + i, $"Spread Reel {i}", 2000 + i);
            files.Add($"Movies/Spread Reel {i} ({2000 + i})/Spread Reel {i} ({2000 + i}).mkv");
        }
        await VideoLibraryAsync(h, files.ToArray());
        await h.RunUntilIdleAsync();

        var now = h.Library.Time.GetUtcNow().UtcDateTime;
        var offsets = (await h.Library.ItemsAsync(CatalogItemType.Movie)).Select(m => m.NextMatchAttemptAt!.Value - now).ToList();
        offsets.Should().OnlyContain(o => o > TimeSpan.FromDays(26.9) && o < TimeSpan.FromDays(33.1), "monthly, within ±10 %");
        offsets.Select(o => (long)o.TotalMinutes).Distinct().Count().Should().BeGreaterThan(3, "titles matched together do not fall due together");
    }

    /******************************************************************
     *  Splits never lock a title they did not create
     ******************************************************************/

    [Fact]
    public async Task Splitting_a_version_onto_an_existing_matched_movie_moves_the_file_and_leaves_that_movie_unlocked()
    {
        using var h = new MatchingHarness();
        h.Provider.AddMovie(94001, "Quarry Light", 2001);
        h.Provider.AddMovie(94002, "Quarry Dark", 2002);
        await VideoLibraryAsync(h, "Movies/Quarry Light (2001)/Quarry Light (2001).mkv", "Movies/Quarry Light (2001)/Quarry Light (2001) - Copy.mkv",
                                "Movies/Quarry Dark (2002)/Quarry Dark (2002).mkv");
        await h.RunUntilIdleAsync();
        var light = await h.RootAsync(CatalogItemType.Movie, "Quarry Light");
        var dark = await h.RootAsync(CatalogItemType.Movie, "Quarry Dark");
        dark.MatchState.Should().Be(MatchState.Matched);
        var copy = await h.Library.FileAsync("Movies/Quarry Light (2001)/Quarry Light (2001) - Copy.mkv");

        var split = await h.Admin.SplitAsync(light.Id, new CatalogSplitRequest { FileId = copy.Id, TmdbId = 94002 }, None);

        split.Succeeded.Should().BeTrue(split.Message);
        split.ItemId.Should().Be(dark.Id);
        split.Message.Should().Contain("Quarry Dark");
        (await h.Library.ItemsOfFileAsync(copy.Id)).Should().Equal(dark.Id);
        var after = await h.Library.ItemAsync(dark.Id);
        after.MatchState.Should().Be(MatchState.Matched, "the existing title's match is left as it was");
        after.MatchLocked.Should().BeFalse("a split never locks a title it did not create");
    }

    [Fact]
    public async Task Splitting_a_version_off_as_an_existing_local_title_joins_it_without_locking_it()
    {
        using var h = new MatchingHarness();
        await VideoLibraryAsync(h, "Movies/Foo Field (2001)/Foo Field (2001).mkv", "Movies/Foo Field (2001)/Foo Field (2001) - Other.mkv",
                                "Movies/Bar Field (2005)/Bar Field (2005).mkv");
        await h.RunUntilIdleAsync();
        var foo = await h.RootAsync(CatalogItemType.Movie, "Foo Field");
        var bar = await h.RootAsync(CatalogItemType.Movie, "Bar Field");
        bar.IdentityKey.Should().Be(IdentityKeys.MovieLocal("Bar Field", 2005));
        bar.MatchState.Should().Be(MatchState.Unmatched);
        var other = await h.Library.FileAsync("Movies/Foo Field (2001)/Foo Field (2001) - Other.mkv");

        var split = await h.Admin.SplitAsync(foo.Id, new CatalogSplitRequest { FileId = other.Id, Title = "Bar Field", Year = 2005 }, None);

        split.Succeeded.Should().BeTrue(split.Message);
        split.ItemId.Should().Be(bar.Id);
        (await h.Library.ItemsOfFileAsync(other.Id)).Should().Equal(bar.Id);
        (await h.Library.ItemAsync(bar.Id)).MatchLocked.Should().BeFalse("the waiting title is still matched automatically");

        // A title the split creates is still locked as before.
        var created = await h.Admin.SplitAsync(bar.Id, new CatalogSplitRequest { FileId = other.Id, Title = "Bar Field Outtakes", Year = 2005 }, None);
        created.Succeeded.Should().BeTrue(created.Message);
        (await h.Library.ItemAsync(created.ItemId)).MatchLocked.Should().BeTrue();
    }
}
