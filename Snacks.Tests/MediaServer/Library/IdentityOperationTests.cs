using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Cataloging;
using Snacks.MediaServer.Library.Classification;
using Snacks.MediaServer.Library.Scanning;
using Xunit;

namespace Snacks.Tests.MediaServer.MediaLibrary;

/// <summary>
///     Identity primitives: MergeItems, SplitFile, ReKey, alias resolution — and the
///     invariant that merges and purges never lose user state.
/// </summary>
[Collection("EnvConfigOverrides")]
public sealed class IdentityOperationTests : IDisposable
{
    private readonly LibraryHarness _h = new();
    private int _fileCounter;

    public void Dispose() => _h.Dispose();

    /******************************************************************
     *  Fixture builders (rows only; files need not exist on disk)
     ******************************************************************/

    private static CatalogItem Item(CatalogItemType type, string title, string? key = null) => new()
    {
        Type = type, Title = title, NormalizedTitle = TitleNormalizer.Normalize(title), SortTitle = TitleNormalizer.SortTitle(title),
        IdentityKey = key, MatchState = MatchState.Unmatched, AddedAt = DateTime.UtcNow.AddDays(-10), UpdatedAt = DateTime.UtcNow,
    };

    private async Task<int> AddFileAsync(MediaServerDbContext db, int libraryId, int itemId, bool missing = false, int height = 1080)
    {
        var n = Interlocked.Increment(ref _fileCounter);
        var path = _h.PathOf($"rows/file-{n}.mkv");
        var file = new LibraryFile
        {
            Path = path, PathKey = PathKeys.Create(path), Directory = Path.GetDirectoryName(path)!, FileName = Path.GetFileName(path),
            Size = 1000 + n, Mtime = n, Kind = LibraryFileKind.Video, Width = height * 16 / 9, Height = height, Bitrate = 1000 * n,
            AddedAt = DateTime.UtcNow.AddDays(-n % 7), MissingSince = missing ? DateTime.UtcNow.AddDays(-1) : null,
        };
        db.LibraryFiles.Add(file);
        await db.SaveChangesAsync();
        db.LibraryFileMembers.Add(new LibraryFileMember { LibraryId = libraryId, LibraryFileId = file.Id });
        db.CatalogItemFiles.Add(new CatalogItemFile { CatalogItemId = itemId, LibraryFileId = file.Id });
        await db.SaveChangesAsync();
        return file.Id;
    }

    private async Task<int> MovieAsync(int libraryId, string title, string key, int files = 1)
    {
        await using var db = _h.Db();
        var movie = Item(CatalogItemType.Movie, title, key);
        db.CatalogItems.Add(movie);
        await db.SaveChangesAsync();
        for (var i = 0; i < files; i++) await AddFileAsync(db, libraryId, movie.Id, height: 720 + 360 * i);
        return movie.Id;
    }

    private async Task RefreshAllAsync()
    {
        await using var db = _h.Db();
        await CatalogRollups.RecomputeAllAsync(db, DateTime.UtcNow, CancellationToken.None);
    }

    /******************************************************************
     *  Aliases
     ******************************************************************/

    [Fact]
    public async Task Alias_chain_A_to_B_to_C_resolves_A_directly_to_C()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var a = await MovieAsync(library, "Same Film", "movie:local:a");
        var b = await MovieAsync(library, "Same Film", "movie:local:b");
        var c = await MovieAsync(library, "Same Film", "movie:tmdb:42");

        (await _h.Identity.MergeItemsAsync(a, b)).Succeeded.Should().BeTrue();
        (await _h.Identity.MergeItemsAsync(b, c)).Succeeded.Should().BeTrue();

        (await _h.Identity.ResolveAliasAsync(a)).Should().Be(c);
        (await _h.Identity.ResolveAliasAsync(b)).Should().Be(c);
        (await _h.Identity.ResolveAliasAsync(c)).Should().Be(c);
        (await _h.Identity.ResolveAliasAsync(999_999)).Should().BeNull();
        await using var db = _h.Db();
        var aliases = await db.CatalogItemAliases.AsNoTracking().OrderBy(x => x.OldId).ToListAsync();
        aliases.Select(x => (x.OldId, x.NewId)).Should().Equal((a, c), (b, c));
        (await db.CatalogItemFiles.CountAsync(l => l.CatalogItemId == c)).Should().Be(3);

        // Restrict: the alias target cannot be deleted behind the aliases' back.
        var delete = async () => await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "CatalogItems" WHERE "Id" = {c}""");
        await delete.Should().ThrowAsync<Microsoft.Data.Sqlite.SqliteException>();
    }

    /******************************************************************
     *  Merge semantics
     ******************************************************************/

    [Fact]
    public async Task Merging_shows_merges_seasons_and_episodes_by_index_and_user_state_per_user()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var u1 = await _h.AddUserAsync("viewer-1");
        var u2 = await _h.AddUserAsync("viewer-2");
        int source, target, sE1, tE1, sE2, sBonus, tBonus;
        await using (var db = _h.Db())
        {
            var s = Item(CatalogItemType.Show, "Example", "show:local:s");
            var t = Item(CatalogItemType.Show, "Example", "show:tmdb:7");
            db.CatalogItems.AddRange(s, t);
            await db.SaveChangesAsync();
            var s1 = Item(CatalogItemType.Season, "Season 1"); s1.ParentId = s.Id; s1.Index = 1;
            var t1 = Item(CatalogItemType.Season, "Season 1"); t1.ParentId = t.Id; t1.Index = 1;
            var s0 = Item(CatalogItemType.Season, "Specials"); s0.ParentId = s.Id; s0.Index = 0;
            var t0 = Item(CatalogItemType.Season, "Specials"); t0.ParentId = t.Id; t0.Index = 0;
            db.CatalogItems.AddRange(s1, t1, s0, t0);
            await db.SaveChangesAsync();
            CatalogItem Ep(CatalogItem season, int showId, int? n, string title)
            {
                var e = Item(CatalogItemType.Episode, title); e.ParentId = season.Id; e.GrandparentId = showId; e.ParentIndex = season.Index; e.Index = n;
                return e;
            }
            var se1 = Ep(s1, s.Id, 1, "Pilot"); var te1 = Ep(t1, t.Id, 1, "Pilot"); var se2 = Ep(s1, s.Id, 2, "Second");
            var sb = Ep(s0, s.Id, null, "Behind the Magic"); var tb = Ep(t0, t.Id, null, "Behind the Magic");
            db.CatalogItems.AddRange(se1, te1, se2, sb, tb);
            await db.SaveChangesAsync();
            (source, target, sE1, tE1, sE2, sBonus, tBonus) = (s.Id, t.Id, se1.Id, te1.Id, se2.Id, sb.Id, tb.Id);
            await AddFileAsync(db, library, sE1);
            await AddFileAsync(db, library, tE1);
            await AddFileAsync(db, library, sE2);
            await AddFileAsync(db, library, sBonus);
        }
        var early = DateTime.UtcNow.AddDays(-5);
        var late  = DateTime.UtcNow.AddDays(-1);
        await _h.SetStateAsync(u1, sE1, playCount: 2, completed: false, position: 900, lastPlayed: late, inMyList: true, listAdded: early.AddDays(-3));
        await _h.SetStateAsync(u1, tE1, playCount: 1, completed: true, position: 10, lastPlayed: early, inMyList: true, listAdded: early);
        await _h.SetStateAsync(u2, sE2, playCount: 4);
        await _h.SetStateAsync(u1, source, playCount: 0, inMyList: true, listAdded: early);
        await using (var db = _h.Db())
        {
            db.PlaybackHistory.Add(new PlaybackHistory { PlayerUserId = u2, CatalogItemId = sE2, TitleSnapshot = "Second", StartedAt = early });
            await db.SaveChangesAsync();
        }
        await RefreshAllAsync();

        var result = await _h.Identity.MergeItemsAsync(source, target);

        result.ItemId.Should().Be(target);
        await using var check = _h.Db();
        (await check.CatalogItems.AnyAsync(i => i.Id == source || i.Id == sE1 || i.Id == sBonus)).Should().BeFalse();
        (await check.CatalogItems.CountAsync(i => i.Type == CatalogItemType.Season)).Should().Be(2);
        var e2 = await check.CatalogItems.SingleAsync(i => i.Id == sE2);
        (e2.GrandparentId, e2.ParentIndex).Should().Be((target, 1), "an unmatched episode is re-parented under the target show");
        (await check.CatalogItemFiles.CountAsync(l => l.CatalogItemId == tE1)).Should().Be(2);
        (await check.CatalogItemFiles.CountAsync(l => l.CatalogItemId == tBonus)).Should().Be(1, "unnumbered episodes merge by normalized title");

        var merged = await check.UserItemStates.SingleAsync(s => s.PlayerUserId == u1 && s.CatalogItemId == tE1);
        merged.Completed.Should().BeTrue("Completed = OR");
        merged.PlayCount.Should().Be(3, "PlayCount = sum");
        merged.PositionSeconds.Should().Be(900, "position comes from the later play");
        merged.LastPlayedAt.Should().BeCloseTo(late, TimeSpan.FromSeconds(1));
        merged.InMyList.Should().BeTrue();
        merged.MyListAddedAt.Should().BeCloseTo(early.AddDays(-3), TimeSpan.FromSeconds(1), "the earliest My List date");
        (await check.UserItemStates.SingleAsync(s => s.PlayerUserId == u1 && s.CatalogItemId == target)).InMyList.Should().BeTrue();
        (await check.PlaybackHistory.SingleAsync()).CatalogItemId.Should().Be(sE2);
        (await _h.Identity.ResolveAliasAsync(sE1)).Should().Be(tE1);
        (await _h.Identity.ResolveAliasAsync(source)).Should().Be(target);
        var show = await check.CatalogItems.SingleAsync(i => i.Id == target);
        show.LeafCount.Should().Be(3);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public void Per_user_state_merge_follows_the_rules()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var target = new UserItemState { PlayerUserId = 1, CatalogItemId = 2, PositionSeconds = 50, Completed = false, PlayCount = 2,
                                         LastPlayedAt = t0.AddDays(5), LastFileId = 11, InMyList = false, HiddenFromContinueAt = t0.AddDays(1) };
        var source = new UserItemState { PlayerUserId = 1, CatalogItemId = 3, PositionSeconds = 70, Completed = true, PlayCount = 1,
                                         LastPlayedAt = t0.AddDays(2), LastFileId = 12, InMyList = true, MyListAddedAt = t0 };
        var merged = CatalogIdentityService.MergeStates(target, source, t0.AddDays(9));
        merged.Should().BeEquivalentTo(new UserItemState
        {
            PlayerUserId = 1, CatalogItemId = 2, PositionSeconds = 50, Completed = true, PlayCount = 3, LastPlayedAt = t0.AddDays(5),
            LastFileId = 11, InMyList = true, MyListAddedAt = t0, HiddenFromContinueAt = null, UpdatedAt = t0.AddDays(9),
        }, "a play after the hide un-hides; the later play wins the position");

        target.HiddenFromContinueAt = t0.AddDays(8);
        var hiddenLater = CatalogIdentityService.MergeStates(target, source, t0);
        hiddenLater.HiddenFromContinueAt.Should().Be(t0.AddDays(8), "a hide newer than every play survives");
    }

    /******************************************************************
     *  Property: merge and purge never lose user state
     ******************************************************************/

    [Fact]
    public async Task Merge_and_purge_never_reduce_the_number_of_UserItemState_rows()
    {
        // The literal row count drops by exactly the number of (user, merged pair) overlaps — two rows
        // of one user on two items that become one item must become one row (PK is user + item). What
        // must hold: every (user, item) state survives on the alias-resolved item, nothing else is
        // removed, and purge never removes any.
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var users = new List<int>();
        for (var u = 0; u < 3; u++) users.Add(await _h.AddUserAsync($"prop-user-{u}"));

        for (var seed = 1; seed <= 12; seed++)
        {
            var rng = new Random(seed);
            var source = await BuildRandomShowAsync(rng, library, users, $"show:local:src{seed}");
            var target = await BuildRandomShowAsync(rng, library, users, $"show:tmdb:{1000 + seed}");
            await RefreshAllAsync();

            List<(int User, int Item, int PlayCount, bool Completed)> before;
            await using (var db = _h.Db())
            {
                var rows = await db.UserItemStates.AsNoTracking().ToListAsync();
                before = rows.Select(r => (r.PlayerUserId, r.CatalogItemId, r.PlayCount, r.Completed)).ToList();
            }
            int historyBefore;
            await using (var db = _h.Db()) historyBefore = await db.PlaybackHistory.CountAsync();

            var merge = seed % 2 == 0
                ? await _h.Identity.MergeItemsAsync(source, target)
                : await _h.Identity.ReKeyAsync(source, $"show:tmdb:{1000 + seed}");   // re-key collision = merge into the holder
            merge.ItemId.Should().Be(target);

            var resolved = new Dictionary<int, int>();
            foreach (var item in before.Select(b => b.Item).Distinct())
                resolved[item] = (await _h.Identity.ResolveAliasAsync(item))!.Value;
            var expectedPairs = before.Select(b => (b.User, resolved[b.Item])).Distinct().ToList();

            await using (var db = _h.Db())
            {
                var after = await db.UserItemStates.AsNoTracking().ToListAsync();
                after.Should().HaveCount(expectedPairs.Count, $"seed {seed}: one row per (user, resolved item)");
                after.Select(s => (s.PlayerUserId, s.CatalogItemId)).Should().BeEquivalentTo(expectedPairs);
                foreach (var user in users)
                    after.Where(s => s.PlayerUserId == user).Sum(s => s.PlayCount)
                         .Should().Be(before.Where(b => b.User == user).Sum(b => b.PlayCount), $"seed {seed}: play counts add up");
                foreach (var group in before.GroupBy(b => (b.User, resolved[b.Item])))
                    after.Single(s => s.PlayerUserId == group.Key.User && s.CatalogItemId == group.Key.Item2).Completed
                         .Should().Be(group.Any(g => g.Completed));
                (await db.PlaybackHistory.CountAsync()).Should().Be(historyBefore);
            }
            (await _h.RecomputeAllAsync()).Should().Be(0, $"seed {seed}: rollups stay exact");

            // Purge everything purgeable (all files gone for good): no state row may disappear.
            int statesBeforePurge;
            await using (var db = _h.Db())
            {
                statesBeforePurge = await db.UserItemStates.CountAsync();
                await db.LibraryFiles.ExecuteUpdateAsync(u => u.SetProperty(f => f.MissingSince, DateTime.UtcNow.AddDays(-400)));
                await using var tx = await db.Database.BeginTransactionAsync();
                var session = new CatalogWriteSession(db, DateTime.UtcNow);
                await LibraryPurger.PurgeAsync(session, null, DateTime.UtcNow.AddDays(-30), CancellationToken.None);
                await session.CommitAsync(CancellationToken.None);
                await tx.CommitAsync();
            }
            await using (var db = _h.Db())
            {
                (await db.UserItemStates.CountAsync()).Should().Be(statesBeforePurge, $"seed {seed}: purge never removes state");
                (await db.LibraryFiles.CountAsync()).Should().Be(0);
                var orphans = await db.UserItemStates.Where(s => !db.CatalogItems.Any(i => i.Id == s.CatalogItemId)).CountAsync();
                orphans.Should().Be(0);
            }
            (await _h.RecomputeAllAsync()).Should().Be(0);
        }
    }

    private async Task<int> BuildRandomShowAsync(Random rng, int library, List<int> users, string key)
    {
        await using var db = _h.Db();
        var show = Item(CatalogItemType.Show, "Random Show", key);
        db.CatalogItems.Add(show);
        await db.SaveChangesAsync();
        var items = new List<int> { show.Id };
        foreach (var seasonIndex in new[] { 0, 1, 2 }.Where(_ => rng.NextDouble() < 0.7))
        {
            var season = Item(CatalogItemType.Season, $"Season {seasonIndex}");
            season.ParentId = show.Id;
            season.Index = seasonIndex;
            db.CatalogItems.Add(season);
            await db.SaveChangesAsync();
            items.Add(season.Id);
            var numbers = new int?[] { 1, 2, 3, null }.Where(_ => rng.NextDouble() < 0.6).ToList();
            foreach (var number in numbers)
            {
                var title = number == null ? "Bonus Scene" : $"Episode {number}";
                var episode = Item(CatalogItemType.Episode, title);
                episode.ParentId = season.Id;
                episode.GrandparentId = show.Id;
                episode.ParentIndex = seasonIndex;
                episode.Index = number;
                db.CatalogItems.Add(episode);
                await db.SaveChangesAsync();
                items.Add(episode.Id);
                for (var f = rng.Next(0, 3); f > 0; f--)
                    await AddFileAsync(db, library, episode.Id, missing: rng.NextDouble() < 0.3, height: rng.Next(0, 2) == 0 ? 1080 : 2160);
            }
        }
        foreach (var user in users)
            foreach (var item in items.Where(_ => rng.NextDouble() < 0.35))
            {
                db.UserItemStates.Add(new UserItemState
                {
                    PlayerUserId = user, CatalogItemId = item, PlayCount = rng.Next(0, 4), Completed = rng.NextDouble() < 0.5,
                    PositionSeconds = rng.Next(0, 3000), LastPlayedAt = DateTime.UtcNow.AddHours(-rng.Next(1, 500)),
                    InMyList = rng.NextDouble() < 0.3, MyListAddedAt = DateTime.UtcNow.AddDays(-rng.Next(1, 30)), UpdatedAt = DateTime.UtcNow,
                });
                if (rng.NextDouble() < 0.3)
                    db.PlaybackHistory.Add(new PlaybackHistory { PlayerUserId = user, CatalogItemId = item, TitleSnapshot = "x", StartedAt = DateTime.UtcNow });
            }
        await db.SaveChangesAsync();
        return show.Id;
    }

    /******************************************************************
     *  Split & re-key
     ******************************************************************/

    [Fact]
    public async Task Split_moves_one_version_and_leaves_user_state_on_the_original()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var original = await MovieAsync(library, "Mixed Up", "movie:local:mixed", files: 2);
        var other = await MovieAsync(library, "Actually Different", "movie:local:different", files: 0);
        await RefreshAllAsync();
        int moved;
        await using (var db = _h.Db())
            moved = await db.CatalogItemFiles.Where(l => l.CatalogItemId == original).Select(l => l.LibraryFileId).MaxAsync();
        var user = await _h.AddUserAsync("viewer-split");
        await _h.SetStateAsync(user, original, playCount: 3, lastFileId: moved);

        var result = await _h.Identity.SplitFileAsync(moved, original, other);

        result.Succeeded.Should().BeTrue();
        (await _h.ItemsOfFileAsync(moved)).Should().Equal(other);
        await using var check = _h.Db();
        var state = await check.UserItemStates.SingleAsync();
        (state.CatalogItemId, state.PlayCount, state.LastFileId).Should().Be((original, 3, (int?)null));
        (await check.CatalogItems.SingleAsync(i => i.Id == other)).IsAvailable.Should().BeTrue();
        (await check.CatalogItems.SingleAsync(i => i.Id == original)).DefaultFileId.Should().NotBe(moved);
        (await _h.Identity.SplitFileAsync(moved, original, other)).Error.Should().Be(IdentityOperationError.NotLinked);
        (await _h.RecomputeAllAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ReKey_updates_the_key_merges_on_collision_and_respects_locks()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var local = await MovieAsync(library, "Nu", "movie:local:nu");
        var holder = await MovieAsync(library, "Nu", "movie:tmdb:77");
        var free = await MovieAsync(library, "Xi", "movie:local:xi");

        var plain = await _h.Identity.ReKeyAsync(free, "movie:tmdb:78");
        plain.ItemId.Should().Be(free);
        (await _h.ItemAsync(free)).IdentityKey.Should().Be("movie:tmdb:78");

        await using (var db = _h.Db())
            await db.CatalogItems.Where(i => i.Id == local).ExecuteUpdateAsync(u => u.SetProperty(i => i.MatchLocked, true));
        (await _h.Identity.ReKeyAsync(local, "movie:tmdb:77")).Error.Should().Be(IdentityOperationError.Locked);

        var forced = await _h.Identity.ReKeyAsync(local, "movie:tmdb:77", allowLocked: true);
        forced.ItemId.Should().Be(holder, "the current holder of the key survives");
        (await _h.Identity.ResolveAliasAsync(local)).Should().Be(holder);
        (await _h.ItemAsync(holder)).MatchLocked.Should().BeTrue("a manual lock survives the merge");
    }

    [Fact]
    public async Task Find_or_create_survives_losing_a_uniqueness_race()
    {
        // Writer A holds an uncommitted insert of the key; writer B looks it up (not visible), tries to
        // insert, waits for A's lock, hits the unique index and must re-read A's row instead of failing.
        await using var a = _h.Db();
        await using var tx = await a.Database.BeginTransactionAsync();
        var winner = Item(CatalogItemType.Movie, "Raced", "movie:local:raced");
        a.CatalogItems.Add(winner);
        await a.SaveChangesAsync();

        var writer = _h.Services.GetRequiredService<CatalogWriter>();
        await using var b = _h.Db();
        var session = new CatalogWriteSession(b, DateTime.UtcNow);
        // Microsoft.Data.Sqlite completes "async" calls synchronously, so the racing writer needs its own thread.
        var racing = Task.Run(() => writer.EnsureRootAsync(session,
            new CatalogWriter.RootSpec(CatalogItemType.Movie, "movie:local:raced", "Raced", null, MatchState.Unmatched), CancellationToken.None));
        await Task.Delay(300);
        await tx.CommitAsync();

        var result = await racing;
        result.Id.Should().Be(winner.Id);
        await using var check = _h.Db();
        (await check.CatalogItems.CountAsync(i => i.IdentityKey == "movie:local:raced")).Should().Be(1);
    }

    [Fact]
    public async Task Merging_items_of_different_types_is_refused()
    {
        var library = await _h.CreateLibraryAsync(LibraryKind.Video);
        var movie = await MovieAsync(library, "Omicron", "movie:local:o");
        int show;
        await using (var db = _h.Db())
        {
            var item = Item(CatalogItemType.Show, "Omicron", "show:local:o");
            db.CatalogItems.Add(item);
            await db.SaveChangesAsync();
            show = item.Id;
        }
        (await _h.Identity.MergeItemsAsync(movie, show)).Error.Should().Be(IdentityOperationError.TypeMismatch);
        (await _h.ItemAsync(movie)).Should().NotBeNull();
    }
}
