using System.Net;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.WatchImport;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Xunit;

namespace Snacks.Tests.MediaServer.WatchImport;

/// <summary> A source in memory: its accounts, their titles and its library folders. </summary>
internal sealed class FakeWatchSource(WatchSourceKind kind) : IWatchSource
{
    public WatchSourceKind Kind => kind;

    public bool Configured { get; set; } = true;

    public string Server { get; set; } = "server-1";

    public List<WatchSourceUser> Users { get; } = [];

    public Dictionary<string, List<SourceTitle>> Titles { get; } = new();

    public List<string> Roots { get; } = [];

    public Task<string> ServerIdAsync(CancellationToken cancellationToken) => Task.FromResult(Server);

    public Task<IReadOnlyList<WatchSourceUser>> UsersAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<WatchSourceUser>>(Users.ToList());

    public Task<SourceHistory> HistoryAsync(string userId, CancellationToken cancellationToken)
        => Task.FromResult(new SourceHistory(Server, Roots.ToList(), Titles.GetValueOrDefault(userId)?.ToList() ?? []));
}

/// <summary>
///     The watch-history import through the control-panel API with a source in memory and the synthetic catalog: accounts mapped
///     to profiles or given new ones (with the password typed for them), additive writes (nothing watched in Snacks is un-marked;
///     an un-watch in Snacks is respected), resume points, the sign-in gate, validation, the opt-in schedule, and title matching by
///     file and by ids. Synthetic names only.
/// </summary>
[Collection("EnvConfigOverrides")]                    // the harnesses set SNACKS_WORK_DIR (MediaServerTestSupport)
public sealed class WatchImportApiTests
{
    private const string Base = "/api/media-server/watch-import";

    private sealed record Seeded(int WatchedThere, int InProgressThere, int WatchedHereOnly, int Episode, int Show);

    private static async Task<(BrowseHarness Browse, FakeWatchSource Source)> StartAsync()
    {
        var source = new FakeWatchSource(WatchSourceKind.Jellyfin);
        var browse = await BrowseHarness.StartAsync(services: s => s.AddSingleton<IWatchSource>(source));
        await browse.Accounts.EnableAdminAuthAsync();
        return (browse, source);
    }

    /// <summary> Three movies and an episode given known provider ids; the source's two readable accounts and a disabled one. </summary>
    private static async Task<Seeded> SeedAsync(BrowseHarness browse, FakeWatchSource source)
    {
        await using var db = browse.Db();
        var movies = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie && i.IsAvailable).OrderBy(i => i.Id).Select(i => i.Id).Take(3).ToListAsync();
        var episode = await db.CatalogItems.Where(e => e.Type == CatalogItemType.Episode && e.ParentIndex != null && e.Index != null).OrderBy(e => e.Id)
                              .Select(e => new { e.Id, Show = e.GrandparentId!.Value, Season = e.ParentIndex!.Value, Number = e.Index!.Value }).FirstAsync();
        for (var i = 0; i < movies.Count; i++)
        {
            var id = movies[i];
            var tmdb = 990_001 + i;
            await db.CatalogItems.Where(c => c.Id == id).ExecuteUpdateAsync(set => set.SetProperty(c => c.TmdbId, tmdb));
        }
        await db.CatalogItems.Where(c => c.Id == episode.Show).ExecuteUpdateAsync(set => set.SetProperty(c => c.TmdbId, 880_001));

        source.Users.AddRange([
            new WatchSourceUser("a1", "Alice", null, Owner: true, Importable: true),
            new WatchSourceUser("b2", "Bob", null, Owner: false, Importable: true),
            new WatchSourceUser("c3", "Carol", null, Owner: false, Importable: false, Note: "This user is disabled in Jellyfin."),
        ]);
        var now = DateTime.UtcNow;
        source.Titles["a1"] =
        [
            new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Watched there", TmdbId = 990_001, Watched = true, PlayCount = 2, LastPlayedAt = now.AddDays(-10) },
            new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Half watched", TmdbId = 990_002, PositionSeconds = 1200, LastPlayedAt = now.AddDays(-1) },
            new SourceTitle { Kind = SourceTitleKind.Episode, Title = "An episode", ShowTitle = "A show", ShowTmdbId = 880_001, Season = episode.Season, Episode = episode.Number,
                              Watched = true, PlayCount = 1, LastPlayedAt = now.AddDays(-5) },
            new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Not in Snacks", Year = 1999, TmdbId = 1, Watched = true, PlayCount = 1, LastPlayedAt = now.AddDays(-3) },
        ];
        source.Titles["b2"] = [new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Watched there", TmdbId = 990_001, Watched = true, PlayCount = 1, LastPlayedAt = now.AddDays(-2) }];
        return new Seeded(movies[0], movies[1], movies[2], episode.Id, episode.Show);
    }

    private static async Task<JsonObject> JsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<JsonObject> FinishedRunAsync(BrowseHarness browse)
    {
        await browse.Services.GetRequiredService<WatchImportService>().Current.WaitAsync(TimeSpan.FromSeconds(30));
        var run = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, $"{Base}/run"), HttpStatusCode.OK);
        run["state"]!.GetValue<string>().Should().Be("done", run.ToJsonString());
        return run;
    }

    private static async Task<UserItemState?> RowAsync(BrowseHarness browse, int userId, int itemId)
    {
        await using var db = browse.Db();
        return await db.UserItemStates.AsNoTracking().FirstOrDefaultAsync(s => s.PlayerUserId == userId && s.CatalogItemId == itemId);
    }

    [Fact]
    public async Task An_import_maps_and_creates_profiles_is_additive_brings_resume_points_and_respects_an_unwatch_in_snacks()
    {
        var (browse, source) = await StartAsync();
        await using var _ = browse;
        var seeded = await SeedAsync(browse, source);
        var adult = browse.Adult.UserId;
        (await browse.SendAsync(browse.Adult, HttpMethod.Post, $"items/{seeded.WatchedHereOnly}/watched")).IsSuccessStatusCode.Should().BeTrue();

        var overview = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, Base), HttpStatusCode.OK);
        var jellyfin = overview["sources"]!.AsArray().Single(s => s!["source"]!.GetValue<string>() == "jellyfin")!;
        jellyfin["configured"]!.GetValue<bool>().Should().BeTrue();
        jellyfin["schedule"]!["enabled"]!.GetValue<bool>().Should().BeFalse("the scheduled sync is opt-in");

        var users = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, $"{Base}/jellyfin/users"), HttpStatusCode.OK);
        users["users"]!.AsArray().Should().HaveCount(3);
        users["users"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "c3")!["importable"]!.GetValue<bool>().Should().BeFalse();
        users["users"]!.AsArray().Should().OnlyContain(u => u!["mappedTo"] == null, "nothing is mapped before an import, whatever the names");

        var start = await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", new
        {
            users = new object[]
            {
                new { sourceUserId = "a1", playerUserId = adult },
                new { sourceUserId = "b2", create = new { username = "bob.import", displayName = "Bob", password = "correct horse battery", household = true } },
            },
        });
        var started = await JsonAsync(start, HttpStatusCode.Accepted);
        started.ToJsonString().Should().NotContain("correct horse", "a password never comes back");
        var run = await FinishedRunAsync(browse);
        run.ToJsonString().Should().NotContain("correct horse");

        var alice = run["users"]!.AsArray().Single(u => u!["sourceUserId"]!.GetValue<string>() == "a1")!["counts"]!;
        (alice["newlyWatched"]!.GetValue<int>(), alice["resumeImported"]!.GetValue<int>(), alice["unmatched"]!.GetValue<int>()).Should().Be((2, 1, 1));
        run["users"]!.AsArray().Single(u => u!["sourceUserId"]!.GetValue<string>() == "a1")!["unmatched"]!.AsArray()
            .Select(t => t!.GetValue<string>()).Should().Equal("Not in Snacks (1999)");

        // Alice → the adult profile: watched with the source's plays and date; a resume point; the episode by its show's ids.
        var watched = (await RowAsync(browse, adult, seeded.WatchedThere))!;
        (watched.Completed, watched.PlayCount).Should().Be((true, 2));
        watched.LastPlayedAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(-10), TimeSpan.FromMinutes(5));
        var resumed = (await RowAsync(browse, adult, seeded.InProgressThere))!;
        (resumed.Completed, resumed.PositionSeconds).Should().Be((false, 1200d));
        (await RowAsync(browse, adult, seeded.Episode))!.Completed.Should().BeTrue();
        (await RowAsync(browse, adult, seeded.Show))!.LastPlayedAt.Should().NotBeNull("the show carries the latest play below it");
        (await RowAsync(browse, adult, seeded.WatchedHereOnly))!.Completed.Should().BeTrue("additive: what Snacks has watched stays watched");

        // Bob → a new profile, created with the password typed for it.
        int bob;
        await using (var db = browse.Db())
            bob = await db.PlayerUsers.Where(u => u.Username == "bob.import").Select(u => u.Id).SingleAsync();
        (await browse.Accounts.LoginAsync("bob.import", "correct horse battery")).Should().NotBeNull();
        (await RowAsync(browse, bob, seeded.WatchedThere))!.Completed.Should().BeTrue();
        await using (var db = browse.Db())
        {
            var others = (await db.PlayerUsers.Where(u => u.Id != bob).Select(u => new { u.AvatarColor, u.Username }).ToListAsync())
                .Select(u => u.AvatarColor ?? PlayerCredentialRules.DefaultAvatarColor(u.Username)).ToList();
            (await db.PlayerUsers.Where(u => u.Id == bob).Select(u => u.IsHouseholdProfile).SingleAsync()).Should().BeTrue("created as a household profile, as asked");
            var color = await db.PlayerUsers.Where(u => u.Id == bob).Select(u => u.AvatarColor).SingleAsync();
            color.Should().NotBeNull("the import picks the profile's color");
            others.Should().NotContain(color, "a color no other profile shows");
        }

        // The mappings are remembered for this server.
        users = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, $"{Base}/jellyfin/users"), HttpStatusCode.OK);
        users["users"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "a1")!["mappedTo"]!.GetValue<int>().Should().Be(adult);
        users["users"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "b2")!["mappedTo"]!.GetValue<int>().Should().Be(bob);

        // The adult un-watches an imported title in Snacks: importing again leaves it un-watched (still watched on the source).
        (await browse.SendAsync(browse.Adult, HttpMethod.Delete, $"items/{seeded.WatchedThere}/watched")).IsSuccessStatusCode.Should().BeTrue();
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", new { users = new object[] { new { sourceUserId = "a1", playerUserId = adult } } }),
                        HttpStatusCode.Accepted);
        run = await FinishedRunAsync(browse);
        run["users"]![0]!["counts"]!["keptUnwatched"]!.GetValue<int>().Should().Be(1);
        (await RowAsync(browse, adult, seeded.WatchedThere))!.Completed.Should().BeFalse("an un-watch in Snacks is respected");
        // Watched there again after that (after the un-watch; the server's clock is the harness's): the next import marks it again.
        browse.Accounts.Clock.Advance(TimeSpan.FromHours(1));
        source.Titles["a1"][0] = source.Titles["a1"][0] with { LastPlayedAt = browse.Accounts.Clock.GetUtcNow().UtcDateTime.AddMinutes(-5), PlayCount = 3 };
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", new { users = new object[] { new { sourceUserId = "a1", playerUserId = adult } } }),
                        HttpStatusCode.Accepted);
        await FinishedRunAsync(browse);
        (await RowAsync(browse, adult, seeded.WatchedThere))!.Completed.Should().BeTrue();
    }

    [Fact]
    public async Task An_unwatch_in_snacks_is_respected_for_a_title_snacks_had_watched_before_the_first_import_too()
    {
        var (browse, source) = await StartAsync();
        await using var _ = browse;
        var seeded = await SeedAsync(browse, source);
        var adult = browse.Adult.UserId;
        object Alice() => new { users = new object[] { new { sourceUserId = "a1", playerUserId = adult } } };
        (await browse.SendAsync(browse.Adult, HttpMethod.Post, $"items/{seeded.WatchedThere}/watched")).IsSuccessStatusCode.Should().BeTrue();
        var watchedHere = (await RowAsync(browse, adult, seeded.WatchedThere))!;

        // The source has nothing newer than Snacks (one play, before Snacks' watch), so the import's only write is the mark.
        source.Titles["a1"] = [source.Titles["a1"][0] with { PlayCount = 1, LastPlayedAt = browse.Accounts.Clock.GetUtcNow().UtcDateTime.AddDays(-10) }];
        browse.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", Alice()), HttpStatusCode.Accepted);
        var run = await FinishedRunAsync(browse);
        run["users"]![0]!["counts"]!["alreadyWatched"]!.GetValue<int>().Should().Be(1);
        run["users"]![0]!["counts"]!["newlyWatched"]!.GetValue<int>().Should().Be(0);
        var untouched = (await RowAsync(browse, adult, seeded.WatchedThere))!;
        (untouched.UpdatedAt, untouched.PlayCount, untouched.LastPlayedAt).Should().Be((watchedHere.UpdatedAt, 1, watchedHere.LastPlayedAt), "its row is not touched");
        await using (var db = browse.Db())
            (await db.WatchImportMarks.AnyAsync(m => m.PlayerUserId == adult && m.CatalogItemId == seeded.WatchedThere)).Should().BeTrue("a run whose only write is the mark saves it");

        browse.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        (await browse.SendAsync(browse.Adult, HttpMethod.Delete, $"items/{seeded.WatchedThere}/watched")).IsSuccessStatusCode.Should().BeTrue();
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", Alice()), HttpStatusCode.Accepted);
        run = await FinishedRunAsync(browse);
        run["users"]![0]!["counts"]!["keptUnwatched"]!.GetValue<int>().Should().Be(1);
        (await RowAsync(browse, adult, seeded.WatchedThere))!.Completed.Should().BeFalse("watched in Snacks before the import, un-watched since: left un-watched");

        // A later run with nothing new on the source writes nothing: no row and no mark changes (the marks are recorded once).
        async Task<List<string>> WrittenAsync()
        {
            await using var db = browse.Db();
            var rows = await db.UserItemStates.AsNoTracking().Where(s => s.PlayerUserId == adult).Select(s => new { s.CatalogItemId, s.UpdatedAt }).ToListAsync();
            var marks = await db.WatchImportMarks.AsNoTracking().Where(m => m.PlayerUserId == adult).Select(m => new { m.CatalogItemId, m.MarkedAt }).ToListAsync();
            return rows.Select(r => $"row {r.CatalogItemId} {r.UpdatedAt:O}").Concat(marks.Select(m => $"mark {m.CatalogItemId} {m.MarkedAt:O}")).Order().ToList();
        }
        var before = await WrittenAsync();
        before.Should().Contain(w => w.StartsWith($"mark {seeded.WatchedThere} "), "the title Snacks had watched got its mark at the first import");
        browse.Accounts.Clock.Advance(TimeSpan.FromMinutes(1));
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", Alice()), HttpStatusCode.Accepted);
        await FinishedRunAsync(browse);
        (await WrittenAsync()).Should().Equal(before);
    }

    [Fact]
    public async Task Sign_in_off_hides_it_bad_input_is_refused_with_why_and_a_preview_writes_nothing()
    {
        var (browse, source) = await StartAsync();
        await using var _ = browse;
        var seeded = await SeedAsync(browse, source);

        (await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, Base + "/plex/users"), HttpStatusCode.BadRequest))["message"]!.GetValue<string>()
            .Should().Contain("not set up", "the real Plex source has no connection here");
        (await browse.Accounts.AdminAsync(HttpMethod.Get, Base + "/emby/users")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        async Task<string> Refused(object body)
            => (await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import", body), HttpStatusCode.BadRequest))["message"]!.GetValue<string>();
        (await Refused(new { users = Array.Empty<object>() })).Should().Contain("at least one");
        (await Refused(new { users = new object[] { new { sourceUserId = "b2", create = new { username = "bob.import", password = "short" } } } })).Should().Contain("password");
        (await Refused(new { users = new object[] { new { sourceUserId = "b2", create = new { username = "adult-profile", password = "long enough pass" } } } })).Should().Contain("taken");
        (await Refused(new { users = new object[] { new { sourceUserId = "c3", playerUserId = browse.Adult.UserId } } })).Should().Contain("disabled");
        (await Refused(new { users = new object[] { new { sourceUserId = "a1", playerUserId = 999_999 } } })).Should().Contain("choose a profile");

        // A preview of a profile to create: counts, and nothing written or created.
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/preview", new
        {
            users = new object[] { new { sourceUserId = "a1", create = new { username = "preview.only", displayName = "Preview" } } },
        }), HttpStatusCode.Accepted);
        var run = await FinishedRunAsync(browse);
        run["kind"]!.GetValue<string>().Should().Be("preview");
        run["users"]![0]!["counts"]!["newlyWatched"]!.GetValue<int>().Should().Be(2);
        await using (var db = browse.Db())
        {
            (await db.PlayerUsers.AnyAsync(u => u.Username == "preview.only")).Should().BeFalse();
            (await db.UserItemStates.AnyAsync(s => s.CatalogItemId == seeded.WatchedThere)).Should().BeFalse();
            (await db.WatchImportMarks.AnyAsync()).Should().BeFalse();
        }

        await browse.Accounts.DisableAdminAuthAsync();
        (await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, Base), HttpStatusCode.BadRequest))["error"]!.GetValue<string>().Should().Be("admin_auth_required");
    }

    [Fact]
    public async Task The_schedule_is_opt_in_and_syncs_the_mapped_accounts_only_never_creating_a_profile()
    {
        var (browse, source) = await StartAsync();
        await using var _ = browse;
        var seeded = await SeedAsync(browse, source);
        var imports = browse.Services.GetRequiredService<WatchImportService>();
        (await imports.SyncAsync(WatchSourceKind.Jellyfin, CancellationToken.None)).Should().BeFalse("off by default, and nothing is mapped");

        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Put, $"{Base}/jellyfin/schedule", new { enabled = true, intervalHours = 5 }), HttpStatusCode.BadRequest);
        var saved = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Put, $"{Base}/jellyfin/schedule", new { enabled = true, intervalHours = 12 }), HttpStatusCode.OK);
        (saved["schedule"]!["enabled"]!.GetValue<bool>(), saved["schedule"]!["intervalHours"]!.GetValue<int>()).Should().Be((true, 12));
        (await imports.SyncAsync(WatchSourceKind.Jellyfin, CancellationToken.None)).Should().BeFalse("on, but no account is mapped yet");

        // Map Alice by an import of nothing new (her titles minus one), then the source gains a watch: the sync brings it over.
        await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Post, $"{Base}/jellyfin/import",
                                                        new { users = new object[] { new { sourceUserId = "a1", playerUserId = browse.Adult.UserId } } }), HttpStatusCode.Accepted);
        await FinishedRunAsync(browse);
        source.Titles["a1"].Add(new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Watched later", TmdbId = 990_003, Watched = true, PlayCount = 1, LastPlayedAt = DateTime.UtcNow });
        (await imports.SyncAsync(WatchSourceKind.Jellyfin, CancellationToken.None)).Should().BeTrue();
        (await RowAsync(browse, browse.Adult.UserId, seeded.WatchedHereOnly))!.Completed.Should().BeTrue();
        await using var db = browse.Db();
        (await db.PlayerUsers.CountAsync(u => u.Username.Contains("bob"))).Should().Be(0, "a sync never creates a profile (Bob was never mapped)");

        var overview = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, Base), HttpStatusCode.OK);
        var last = overview["sources"]!.AsArray().Single(s => s!["source"]!.GetValue<string>() == "jellyfin")!["lastRun"]!;
        (last["kind"]!.GetValue<string>(), last["succeeded"]!.GetValue<bool>(), last["newlyWatched"]!.GetValue<int>()).Should().Be(("sync", true, 1));

        // Another server behind the integration: the mappings no longer apply, and the sync says so instead of importing.
        source.Server = "server-2";
        (await imports.SyncAsync(WatchSourceKind.Jellyfin, CancellationToken.None)).Should().BeTrue();
        overview = await JsonAsync(await browse.Accounts.AdminAsync(HttpMethod.Get, Base), HttpStatusCode.OK);
        overview["sources"]!.AsArray().Single(s => s!["source"]!.GetValue<string>() == "jellyfin")!["lastRun"]!["error"]!.GetValue<string>().Should().Contain("another server");
    }

    [Fact]
    public async Task Titles_match_by_file_through_the_path_mapping_then_by_their_ids_and_an_episode_by_its_show_and_numbers()
    {
        await using var browse = await BrowseHarness.StartAsync();
        await using var db = browse.Db();
        var movie = await db.CatalogItems.Where(i => i.Type == CatalogItemType.Movie && i.DefaultFileId != null).OrderBy(i => i.Id).Select(i => new { i.Id, File = i.DefaultFileId!.Value }).FirstAsync();
        var episodes = await db.CatalogItems.Where(e => e.Type == CatalogItemType.Episode && e.DefaultFileId != null).OrderBy(e => e.GrandparentId).ThenBy(e => e.ParentIndex).ThenBy(e => e.Index)
                               .Select(e => new { e.Id, File = e.DefaultFileId!.Value, Show = e.GrandparentId!.Value, Season = e.ParentIndex!.Value, Number = e.Index!.Value }).Take(3).ToListAsync();
        await db.LibraryFiles.Where(f => f.Id == movie.File).ExecuteUpdateAsync(set => set.SetProperty(f => f.Path, "/media/movies/Path Movie (2001)/Path Movie (2001).mkv"));
        await db.LibraryFiles.Where(f => f.Id == episodes[0].File).ExecuteUpdateAsync(set => set.SetProperty(f => f.Path, "/media/tv/A Show/Season 01/A Show - S01E01-E02.mkv"));
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = episodes[1].Id, LibraryFileId = episodes[0].File });       // a multi-episode file
        await db.SaveChangesAsync();
        await db.CatalogItems.Where(e => e.Id == episodes[2].Id).ExecuteUpdateAsync(set => set.SetProperty(e => e.TvdbId, 770_003));

        var matcher = await WatchTitleMatcher.BuildAsync(db, ["/data/movies", @"D:\TV"], CancellationToken.None);
        MatchedTitle Match(SourceTitle title) => matcher.Match(title);

        var byFile = Match(new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Path Movie", Paths = ["/DATA/movies/Path Movie (2001)/Path Movie (2001).mkv"] });
        (byFile.ItemIds.Single(), byFile.FileId).Should().Be((movie.Id, (int?)movie.File), "Docker layouts share the 'movies' folder; case is ignored");
        var windows = Match(new SourceTitle { Kind = SourceTitleKind.Episode, Title = "E2", Season = episodes[1].Season, Episode = episodes[1].Number,
                                              Paths = [@"D:\TV\A Show\Season 01\A Show - S01E01-E02.mkv"] });
        windows.ItemIds.Should().Equal([episodes[1].Id], "the multi-episode file's episode the source names, through a Windows path");
        windows.FileId.Should().Be(episodes[0].File);

        Match(new SourceTitle { Kind = SourceTitleKind.Episode, Title = "By id", TvdbId = 770_003 }).ItemIds.Should().Equal([episodes[2].Id]);
        await db.CatalogItems.Where(s => s.Id == episodes[0].Show).ExecuteUpdateAsync(set => set.SetProperty(s => s.ImdbId, "tt7700001"));
        matcher = await WatchTitleMatcher.BuildAsync(db, [], CancellationToken.None);
        matcher.Match(new SourceTitle { Kind = SourceTitleKind.Episode, Title = "By show", ShowImdbId = "tt7700001", Season = episodes[0].Season, Episode = episodes[0].Number })
               .ItemIds.Should().Equal([episodes[0].Id]);
        matcher.Match(new SourceTitle { Kind = SourceTitleKind.Movie, Title = "Unknown", TmdbId = 1, Paths = ["/data/movies/Unknown/Unknown.mkv"] }).ItemIds.Should().BeEmpty();
    }
}
