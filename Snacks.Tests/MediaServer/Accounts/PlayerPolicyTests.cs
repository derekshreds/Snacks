using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Snacks.MediaServer.Accounts;
using Snacks.MediaServer.Data;
using Xunit;

namespace Snacks.Tests.MediaServer.Accounts;

/// <summary>
///     <see cref="PlayerPolicy"/> on a synthetic catalog: movie and TV limits, seasons/episodes carrying their show's rank,
///     unrated (incl. unmatched) titles, music never rating-filtered, library access through <see cref="CatalogItemLibrary"/>,
///     availability (not required by default; library-restricted profiles never see unavailable items), counts and paging
///     after filtering, versions only through a visible item, the in-memory rule matching the SQL, and the fail-closed
///     null policy. Plus the source scan that keeps player-API code on the policy.
/// </summary>
public sealed class PlayerPolicyTests : IAsyncLifetime
{
    private readonly TempMediaDatabase _database = new();
    private SyntheticCatalog _catalog = null!;

    public async Task InitializeAsync()
    {
        await using var db = _database.CreateContext();
        _catalog = await SyntheticCatalog.SeedAsync(db, new SyntheticCatalogSpec(Movies: 36, Shows: 6, SeasonsPerShow: 2, EpisodesPerSeason: 2, Albums: 4, TracksPerAlbum: 2));
    }

    public Task DisposeAsync()
    {
        _database.Dispose();
        return Task.CompletedTask;
    }

    /******************************************************************
     *  Matrix
     ******************************************************************/

    public static TheoryData<int?, int?, bool> RatingPolicies => new()
    {
        { null, null, true },   // unrestricted
        { null, null, false },  // only unrated hidden
        { 8, null, true },      // movies ≤ PG
        { null, 10, false },    // TV ≤ TV-PG, no unrated
        { 13, 7, false },       // PG-13 / TV-Y7, no unrated
        { 0, 0, true },         // the youngest ladder step, unrated allowed
        { 18, 17, true },       // highest limits = everything rated
    };

    [Theory]
    [MemberData(nameof(RatingPolicies))]
    public async Task Rating_limits_inheritance_unrated_and_music_follow_the_rules(int? maxMovie, int? maxTv, bool allowUnrated)
    {
        var policy = new PlayerViewerPolicy(maxMovie, maxTv, allowUnrated, true, []);
        await using var db = _database.CreateContext();

        var visible = (await PlayerPolicy.Items(db, Principal(policy)).Select(i => i.Id).ToListAsync()).ToHashSet();

        var expected = _catalog.Items.Where(item => Expected(item, policy)).Select(item => item.Id).ToHashSet();
        visible.Should().BeEquivalentTo(expected);

        // Seasons and episodes follow their show; music is never filtered; unrated follows AllowUnrated.
        foreach (var episode in _catalog.OfType(CatalogItemType.Episode))
            visible.Contains(episode.Id).Should().Be(visible.Contains(episode.GrandparentId!.Value), "episodes carry the show's rank");
        _catalog.Items.Where(i => i.Type is CatalogItemType.Artist or CatalogItemType.Album or CatalogItemType.Track)
            .Should().OnlyContain(i => visible.Contains(i.Id));
        _catalog.OfType(CatalogItemType.Movie).Where(m => m.RatingRank == null).Should().OnlyContain(m => visible.Contains(m.Id) == allowUnrated);
    }

    [Theory]
    [MemberData(nameof(RatingPolicies))]
    public async Task The_in_memory_rule_matches_the_sql_predicate(int? maxMovie, int? maxTv, bool allowUnrated)
    {
        var policy = new PlayerViewerPolicy(maxMovie, maxTv, allowUnrated, true, []);
        await using var db = _database.CreateContext();
        var visible = (await PlayerPolicy.Items(db, Principal(policy)).Select(i => i.Id).ToListAsync()).ToHashSet();

        foreach (var item in _catalog.Items)
            PlayerPolicy.AllowsRating(policy, item.Type, item.RatingRank).Should().Be(visible.Contains(item.Id), $"item {item.Id} ({item.Type}, rank {item.RatingRank})");
    }

    [Fact]
    public async Task Library_access_limits_to_allowed_libraries_and_hides_unavailable_items()
    {
        await using var db = _database.CreateContext();
        var kidsOnly = new PlayerViewerPolicy(null, null, true, false, [_catalog.KidsLibraryId]);

        var visible = (await PlayerPolicy.Items(db, Principal(kidsOnly)).Select(i => i.Id).ToListAsync()).ToHashSet();

        visible.Should().BeEquivalentTo(_catalog.Items.Where(i => i.Libraries.Contains(_catalog.KidsLibraryId)).Select(i => i.Id));
        visible.Should().NotBeEmpty();
        _catalog.Items.Where(i => !i.Available).Should().OnlyContain(i => !visible.Contains(i.Id), "unavailable items have no library membership");

        var unrestricted = (await PlayerPolicy.Items(db, Principal(PlayerViewerPolicy.Unrestricted)).Select(i => i.Id).ToListAsync()).ToHashSet();
        unrestricted.Should().HaveCount(_catalog.Items.Count, "an unrestricted profile sees unavailable items too (rendered as offline)");
        var available = await PlayerPolicy.Items(db, Principal(PlayerViewerPolicy.Unrestricted), requireAvailable: true).CountAsync();
        available.Should().Be(_catalog.Items.Count(i => i.Available));

        var musicAndKids = new PlayerViewerPolicy(8, 0, false, false, [_catalog.KidsLibraryId, _catalog.MusicLibraryId]);
        var combined = (await PlayerPolicy.Items(db, Principal(musicAndKids)).Select(i => i.Id).ToListAsync()).ToHashSet();
        combined.Should().BeEquivalentTo(_catalog.Items
            .Where(i => i.Libraries.Intersect(new[] { _catalog.KidsLibraryId, _catalog.MusicLibraryId }).Any() && Expected(i, musicAndKids))
            .Select(i => i.Id));
    }

    [Fact]
    public async Task Counts_and_pages_are_taken_after_filtering()
    {
        await using var db = _database.CreateContext();
        var policy = new PlayerViewerPolicy(8, 7, false, true, []);
        var allowedMovies = _catalog.OfType(CatalogItemType.Movie).Where(m => Expected(m, policy)).Select(m => m.Id).Order().ToList();

        var movies = PlayerPolicy.Items(db, Principal(policy)).Where(i => i.Type == CatalogItemType.Movie);
        (await movies.CountAsync()).Should().Be(allowedMovies.Count);
        (await movies.OrderBy(i => i.Id).Skip(2).Take(3).Select(i => i.Id).ToListAsync()).Should().Equal(allowedMovies.Skip(2).Take(3));
    }

    [Fact]
    public async Task Versions_are_reachable_only_through_their_own_visible_item()
    {
        await using var db = _database.CreateContext();
        var child  = new PlayerViewerPolicy(8, 7, false, true, []);
        var rated  = _catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 17 && m.Available);
        var family = _catalog.OfType(CatalogItemType.Movie).First(m => m.RatingRank == 0 && m.Available);
        var ratedFile = await db.CatalogItemFiles.Where(l => l.CatalogItemId == rated.Id).Select(l => l.LibraryFileId).SingleAsync();

        (await PlayerPolicy.VersionsOf(db, Principal(child), rated.Id).AnyAsync()).Should().BeFalse("the R movie is hidden");
        (await PlayerPolicy.VersionsOf(db, Principal(child), family.Id).Where(f => f.Id == ratedFile).AnyAsync()).Should().BeFalse(
            "a version of another item cannot be reached through a visible one");
        (await PlayerPolicy.VersionsOf(db, Principal(child), family.Id).CountAsync()).Should().Be(1);
        (await PlayerPolicy.VersionsOf(db, Principal(PlayerViewerPolicy.Unrestricted), rated.Id).Select(f => f.Id).SingleAsync()).Should().Be(ratedFile);
    }

    [Fact]
    public async Task Batched_ids_and_the_null_policy()
    {
        await using var db = _database.CreateContext();
        var policy = new PlayerViewerPolicy(13, 10, true, false, [_catalog.MainLibraryId]);
        var ids    = _catalog.Items.Select(i => i.Id).Where(id => id % 3 == 0).ToList();

        var visible = await PlayerPolicy.VisibleIdsAsync(db, policy, ids, CancellationToken.None);

        visible.Should().BeEquivalentTo(ids.Where(id => Expected(_catalog[id], policy) && _catalog[id].Libraries.Contains(_catalog.MainLibraryId)));
        (await PlayerPolicy.Items(db, new PlayerPrincipal { AuthClass = PlayerAuthClass.Device, UserId = 1, DeviceId = 1 }).AnyAsync())
            .Should().BeFalse("a principal without a policy (device class) sees nothing");
        new PlayerViewerPolicy(13, null, false, false, [5, 2]).Key.Should().Be("m13|t*|u0|l5,2");
        PlayerViewerPolicy.For(new PlayerUser { MaxTvRank = 10, AllLibraries = false }, [5, 2, 5]).Key.Should().Be("m*|t10|u1|l2,5");
    }

    /******************************************************************
     *  Source scan: player-API code reaches catalog items only through PlayerPolicy
     ******************************************************************/

    /// <summary> Folders holding player-facing code: browse, state, stream and SSE code inside these (or add theirs here). </summary>
    public static readonly string[] PlayerFacingFolders = ["Snacks/MediaServer/Api", "Snacks/MediaServer/Events"];

    [Fact]
    public void Player_api_code_never_touches_the_catalog_items_set_except_through_the_policy()
    {
        var root  = RepoRoot();
        var files = PlayerFacingFolders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .ToList();
        files.Should().HaveCountGreaterThan(5, "the scan must actually see the player API sources");

        var offenders = files
            .Where(file => TouchesCatalogItems(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        offenders.Should().BeEmpty("player-API code must get catalog items from PlayerPolicy.Items/Visible");
    }

    [Theory]
    [InlineData("var q = db.CatalogItems.Where(i => i.Id == id);", true)]
    [InlineData("var q = db.Set<CatalogItem>();", true)]
    [InlineData("DbSet<CatalogItem> items = db.CatalogItems;", true)]
    [InlineData("db.Database.SqlQueryRaw<int>(\"SELECT Id FROM \\\"CatalogItems\\\"\");", true)]
    [InlineData("var q = PlayerPolicy.Items(db, principal);", false)]
    [InlineData("// db.CatalogItems is never used here\nvar x = 1;", false)]
    [InlineData("/// <see cref=\"MediaServerDbContext.CatalogItems\"/>\nvar x = 1;", false)]
    [InlineData("var q = db.CatalogItemLibraries;", false)]
    public void The_scanner_flags_direct_access_and_ignores_comments(string source, bool flagged)
        => TouchesCatalogItems(source).Should().Be(flagged);

    private static bool TouchesCatalogItems(string source)
    {
        var code = Regex.Replace(source, @"/\*.*?\*/", "", RegexOptions.Singleline);
        code = Regex.Replace(code, @"//[^\n]*", "");
        return Regex.IsMatch(code, @"\bCatalogItems\b|Set<\s*CatalogItem\s*>|DbSet<\s*CatalogItem\s*>");
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private static PlayerPrincipal Principal(PlayerViewerPolicy policy)
        => new() { AuthClass = PlayerAuthClass.Access, UserId = 1, DeviceId = 1, Policy = policy };

    /// <summary> The rules restated over the seeded facts (rating only; library access is asserted separately). </summary>
    private static bool Expected(SyntheticItem item, PlayerViewerPolicy policy)
    {
        if (item.Type is CatalogItemType.Artist or CatalogItemType.Album or CatalogItemType.Track) return true;
        if (item.RatingRank == null) return policy.AllowUnrated;
        var limit = item.Type == CatalogItemType.Movie ? policy.MaxMovieRank : policy.MaxTvRank;
        return limit == null || item.RatingRank <= limit;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Snacks.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Snacks.sln not found above the test output directory");
    }
}
