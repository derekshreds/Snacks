using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Newtonsoft.Json;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Library.Probing;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     mediaserver.db schema: InitialCreate applies, every foreign key has the explicit delete
///     behaviour (in the model and in SQLite), deleting a catalog item that carries
///     watch state is refused, per-connection pragmas, partial unique indexes, and the FTS5 index
///     staying in sync through its triggers.
/// </summary>
public sealed class MediaServerDatabaseTests : IDisposable
{
    private readonly TempMediaDatabase _db = new();

    public void Dispose() => _db.Dispose();

    /******************************************************************
     *  Migration & connection setup
     ******************************************************************/

    [Fact]
    public void InitialCreate_applies_with_every_table_and_the_search_index()
    {
        using var context = _db.CreateContext();

        context.Database.GetPendingMigrations().Should().BeEmpty();
        var applied = context.Database.GetAppliedMigrations().ToList();
        applied.Should().Equal(context.Database.GetMigrations(), "the whole chain applies, in order");
        applied.First().Should().EndWith("_InitialCreate");
        applied.Should().Contain(m => m.EndsWith("_AddMusicMetadataColumns", StringComparison.Ordinal));

        var tables = Query(context, "SELECT name FROM sqlite_master WHERE type = 'table'");
        tables.Should().Contain(new[]
        {
            "Libraries", "LibraryFiles", "LibraryFileMembers",
            "CatalogItems", "CatalogItemFiles", "CatalogItemLibraries", "CatalogItemAliases",
            "Genres", "ItemGenres", "Keywords", "ItemKeywords", "People", "Credits", "TrackArtists",
            "Households", "PlayerUsers", "PlayerUserLibraries", "PlayerDevices", "PlayerAccessTokens",
            "UserItemStates", "PlaybackHistory", "MediaAssets", MediaServerSearchSchema.TableName,
        });
        Query(context, "SELECT name FROM sqlite_master WHERE type = 'trigger'").Should().BeEquivalentTo(
            MediaServerSearchSchema.InsertTrigger, MediaServerSearchSchema.UpdateTrigger,
            MediaServerSearchSchema.ShowRenameTrigger, MediaServerSearchSchema.DeleteTrigger);

        Query(context, "PRAGMA foreign_key_check").Should().BeEmpty();
        Query(context, "PRAGMA integrity_check").Should().Equal("ok");
    }

    [Fact]
    public void A_database_made_by_InitialCreate_upgrades_to_the_music_columns_with_its_rows_intact()
    {
        var directory = Directory.CreateTempSubdirectory("snacks-msdb-upgrade-").FullName;
        try
        {
            var options = new DbContextOptionsBuilder<MediaServerDbContext>()
                .UseSqlite($"Data Source={Path.Combine(directory, "mediaserver.db")};Pooling=False").Options;
            using (var context = new MediaServerDbContext(options))
            {
                var initial = context.Database.GetMigrations().First();
                initial.Should().EndWith("_InitialCreate");
                context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().Migrate(initial);
                Query(context, "SELECT name FROM pragma_table_info('CatalogItems') WHERE name IN ('MusicBrainzMatchId', 'CreditsJson')").Should().BeEmpty();
                context.Database.ExecuteSqlRaw("""
                    INSERT INTO "CatalogItems" ("Type", "Title", "SortTitle", "NormalizedTitle", "RatingSystem", "MatchState", "MatchLocked", "MatchAttempts",
                                                "MatchIssue", "IsAvailable", "LeafCount", "BadgesMask", "AddedAt", "UpdatedAt", "IdentityKey", "MusicBrainzId")
                    VALUES ('artist', 'Kept Artist', 'kept artist', 'kept artist', 'none', 'local', 0, 0, 'none', 1, 3, 0,
                            '2026-11-01 00:00:00', '2026-11-01 00:00:00', 'artist:name:kept', NULL);
                    """);
            }

            using (var context = new MediaServerDbContext(options))
            {
                context.Database.Migrate();
                context.Database.GetPendingMigrations().Should().BeEmpty();
                Query(context, "SELECT name FROM pragma_table_info('CatalogItems') WHERE name IN ('MusicBrainzMatchId', 'CreditsJson') ORDER BY name")
                    .Should().Equal("CreditsJson", "MusicBrainzMatchId");
                var row = context.CatalogItems.AsNoTracking().Single();
                row.Title.Should().Be("Kept Artist");
                row.IdentityKey.Should().Be("artist:name:kept");
                row.LeafCount.Should().Be(3);
                row.MusicBrainzMatchId.Should().BeNull();
                row.CreditsJson.Should().BeNull();
                Query(context, "PRAGMA integrity_check").Should().Equal("ok");
            }
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { /* best effort */ }
        }
    }

    [Fact]
    public void Every_connection_gets_foreign_keys_normal_sync_and_a_busy_timeout()
    {
        for (var i = 0; i < 2; i++)
        {
            using var context = _db.CreateContext();
            Query(context, "PRAGMA foreign_keys").Should().Equal("1");
            Query(context, "PRAGMA synchronous").Should().Equal("1"); // NORMAL
            Query(context, "PRAGMA busy_timeout").Should().Equal("5000");
        }
    }

    [Fact]
    public void Migration_down_removes_the_search_index_and_tables()
    {
        using var context = _db.CreateContext();
        context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().Migrate("0");

        Query(context, "SELECT name FROM sqlite_master WHERE type IN ('table','trigger') AND name NOT LIKE '\\_\\_EF%' ESCAPE '\\' AND name NOT LIKE 'sqlite%'")
            .Should().BeEmpty();
    }

    /******************************************************************
     *  Delete behaviour
     ******************************************************************/

    private static readonly Dictionary<string, string> ExpectedOnDelete = new()
    {
        ["LibraryFileMembers.LibraryId"]       = "CASCADE",
        ["LibraryFileMembers.LibraryFileId"]   = "CASCADE",
        ["CatalogItems.ParentId"]              = "RESTRICT",
        ["CatalogItems.GrandparentId"]         = "RESTRICT",
        ["CatalogItems.DefaultFileId"]         = "SET NULL",
        ["CatalogItemFiles.CatalogItemId"]     = "CASCADE",
        ["CatalogItemFiles.LibraryFileId"]     = "CASCADE",
        ["CatalogItemLibraries.LibraryId"]     = "CASCADE",
        ["CatalogItemLibraries.CatalogItemId"] = "CASCADE",
        ["CatalogItemAliases.NewId"]           = "RESTRICT",
        ["ItemGenres.GenreId"]                 = "CASCADE",
        ["ItemGenres.CatalogItemId"]           = "CASCADE",
        ["ItemKeywords.KeywordId"]             = "CASCADE",
        ["ItemKeywords.CatalogItemId"]         = "CASCADE",
        ["Credits.CatalogItemId"]              = "CASCADE",
        ["Credits.PersonId"]                   = "CASCADE",
        ["TrackArtists.TrackId"]               = "CASCADE",
        ["TrackArtists.ArtistId"]              = "CASCADE",
        ["PlayerUserLibraries.PlayerUserId"]   = "CASCADE",
        ["PlayerUserLibraries.LibraryId"]      = "CASCADE",
        ["PlayerDevices.PlayerUserId"]         = "CASCADE",
        ["PlayerAccessTokens.PlayerUserId"]    = "CASCADE",
        ["PlayerAccessTokens.PlayerDeviceId"]  = "CASCADE",
        ["UserItemStates.PlayerUserId"]        = "CASCADE",
        ["UserItemStates.CatalogItemId"]       = "RESTRICT",
        ["UserItemStates.LastFileId"]          = "SET NULL",
        ["PlaybackHistory.PlayerUserId"]       = "CASCADE",
        ["PlaybackHistory.CatalogItemId"]      = "RESTRICT",
        ["PlaybackHistory.LibraryFileId"]      = "SET NULL",
        ["PlaybackHistory.DeviceId"]           = "SET NULL",
        // A purged file takes its extras with it; a removed title leaves its rows to the file's cascade; a deleted profile
        // takes its resume frames.
        ["MediaAssets.LibraryFileId"]          = "CASCADE",
        ["MediaAssets.CatalogItemId"]          = "SET NULL",
        ["MediaAssets.PlayerUserId"]           = "CASCADE",
        // What the watch-history import marked: a record of its own (merges re-point it; a deletion takes it, never watch state).
        ["WatchImportMarks.PlayerUserId"]      = "CASCADE",
        ["WatchImportMarks.CatalogItemId"]     = "CASCADE",
};

    [Fact]
    public void Every_foreign_key_in_the_database_has_the_specified_delete_behaviour()
    {
        using var context = _db.CreateContext();
        var actual = new Dictionary<string, string>();
        foreach (var table in Query(context, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite%'"))
        {
            foreach (var row in QueryRows(context, $"SELECT \"from\", on_delete FROM pragma_foreign_key_list('{table}')"))
                actual[$"{table}.{row[0]}"] = row[1]!;
        }

        actual.Should().BeEquivalentTo(ExpectedOnDelete);
    }

    [Fact]
    public void Every_foreign_key_delete_behaviour_is_configured_explicitly_in_the_model()
    {
        using var context = _db.CreateContext();
        var model = context.GetService<IDesignTimeModel>().Model;

        var foreignKeys = model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()).ToList();
        foreignKeys.Should().HaveCount(ExpectedOnDelete.Count);
        foreach (var fk in foreignKeys)
        {
            var name = $"{fk.DeclaringEntityType.GetTableName()}.{fk.Properties.Single().GetColumnName()}";
            ((IConventionForeignKey)fk).GetDeleteBehaviorConfigurationSource()
                .Should().Be(ConfigurationSource.Explicit, $"{name} must not rely on an EF convention");
        }
    }

    [Fact]
    public async Task Deleting_a_catalog_item_with_watch_state_is_refused()
    {
        var (_, movie, _) = await SeedMovieWithStateAsync();

        await using var context = _db.CreateContext();
        context.CatalogItems.Remove(new CatalogItem { Id = movie });
        var act = () => context.SaveChangesAsync();

        (await act.Should().ThrowAsync<DbUpdateException>()).WithInnerException<Microsoft.Data.Sqlite.SqliteException>()
            .Which.Message.Should().Contain("FOREIGN KEY");
        await using var verify = _db.CreateContext();
        (await verify.UserItemStates.CountAsync()).Should().Be(1);
        (await verify.CatalogItems.CountAsync(c => c.Id == movie)).Should().Be(1);
    }

    [Fact]
    public async Task Deleting_a_catalog_item_with_history_or_children_is_refused()
    {
        await using var context = _db.CreateContext();
        var user  = AddUser(context);
        var show  = Item(CatalogItemType.Show, "Severance");
        var movie = Item(CatalogItemType.Movie, "Heat");
        context.CatalogItems.AddRange(show, movie);
        await context.SaveChangesAsync();
        context.CatalogItems.Add(new CatalogItem { Type = CatalogItemType.Season, Title = "Season 1", SortTitle = "season 1", NormalizedTitle = "season 1", ParentId = show.Id, Index = 1 });
        context.PlaybackHistory.Add(new PlaybackHistory { PlayerUserId = user.Id, CatalogItemId = movie.Id, TitleSnapshot = "Heat", StartedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();

        (await Rows(c => c.CatalogItems.Where(i => i.Id == show.Id).ExecuteDeleteAsync())).Should().BeNull("a show with seasons cannot be deleted");
        (await Rows(c => c.CatalogItems.Where(i => i.Id == movie.Id).ExecuteDeleteAsync())).Should().BeNull("history keeps its item");
    }

    [Fact]
    public async Task Purging_a_file_unlinks_it_and_nulls_pointers_without_losing_state_or_history()
    {
        var (file, movie, user) = await SeedMovieWithStateAsync();

        await using (var context = _db.CreateContext())
            (await context.LibraryFiles.Where(f => f.Id == file).ExecuteDeleteAsync()).Should().Be(1);

        await using var verify = _db.CreateContext();
        (await verify.CatalogItemFiles.CountAsync()).Should().Be(0);
        (await verify.LibraryFileMembers.CountAsync()).Should().Be(0);
        (await verify.CatalogItems.SingleAsync(c => c.Id == movie)).DefaultFileId.Should().BeNull();
        var state = await verify.UserItemStates.SingleAsync();
        state.LastFileId.Should().BeNull();
        state.PositionSeconds.Should().Be(812);
        (await verify.PlaybackHistory.SingleAsync()).LibraryFileId.Should().BeNull();
        (await verify.PlayerUsers.CountAsync(u => u.Id == user)).Should().Be(1);
    }

    [Fact]
    public async Task Revoking_a_device_deletes_its_tokens_and_keeps_history()
    {
        var (_, _, user) = await SeedMovieWithStateAsync();
        await using (var context = _db.CreateContext())
        {
            var device = await context.PlayerDevices.SingleAsync();
            context.PlayerAccessTokens.Add(new PlayerAccessToken { TokenHash = "t1", PlayerUserId = user, PlayerDeviceId = device.Id, CreatedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddHours(12) });
            await context.SaveChangesAsync();
            (await context.PlayerDevices.Where(d => d.Id == device.Id).ExecuteDeleteAsync()).Should().Be(1);
        }

        await using var verify = _db.CreateContext();
        (await verify.PlayerAccessTokens.CountAsync()).Should().Be(0);
        (await verify.PlaybackHistory.SingleAsync()).DeviceId.Should().BeNull();
    }

    /******************************************************************
     *  Indexes
     ******************************************************************/

    [Fact]
    public async Task Structural_partial_unique_indexes_apply_per_type()
    {
        await using var context = _db.CreateContext();
        var showA = Item(CatalogItemType.Show, "A", identityKey: "show:tmdb:1");
        var showB = Item(CatalogItemType.Show, "B", identityKey: "show:tmdb:2");
        context.CatalogItems.AddRange(showA, showB, Item(CatalogItemType.Movie, "No key 1"), Item(CatalogItemType.Movie, "No key 2"));
        await context.SaveChangesAsync();

        context.CatalogItems.AddRange(Season(showA.Id, 1), Season(showB.Id, 1));
        await context.SaveChangesAsync(); // same season number under different shows is fine

        (await Rows(c => { c.CatalogItems.Add(Season(showA.Id, 1)); return c.SaveChangesAsync(); }))
            .Should().BeNull("a show cannot have two season 1 rows");
        (await Rows(c => { c.CatalogItems.Add(Item(CatalogItemType.Show, "Dup", identityKey: "show:tmdb:1")); return c.SaveChangesAsync(); }))
            .Should().BeNull("root identity keys are unique");
    }

    [Fact]
    public void Browse_indexes_exist()
    {
        using var context = _db.CreateContext();
        var indexes = Query(context, "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'CatalogItems'");

        indexes.Should().Contain(new[]
        {
            "IX_CatalogItems_Type_IsAvailable_SortTitle", "IX_CatalogItems_Type_IsAvailable_AddedAt",
            "IX_CatalogItems_Type_IsAvailable_LastLeafAddedAt", "IX_CatalogItems_ParentId_ParentIndex_Index",
            "IX_CatalogItems_GrandparentId", "IX_CatalogItems_TmdbId", "IX_CatalogItems_RatingSystem_RatingRank",
            "UX_CatalogItems_IdentityKey", "UX_CatalogItems_Season", "UX_CatalogItems_Episode", "UX_CatalogItems_Track",
        });
        Query(context, "SELECT sql FROM sqlite_master WHERE name = 'UX_CatalogItems_Episode'").Single()
            .Should().Contain("WHERE \"Type\" = 'episode'");
    }

    [Fact]
    public async Task Enums_are_stored_as_lower_case_names()
    {
        await using var context = _db.CreateContext();
        context.CatalogItems.Add(Item(CatalogItemType.Episode, "Pilot"));
        await context.SaveChangesAsync();

        Query(context, "SELECT Type || '|' || MatchState || '|' || RatingSystem FROM CatalogItems").Should().Equal("episode|unmatched|none");
        (await context.CatalogItems.SingleAsync()).Type.Should().Be(CatalogItemType.Episode);
    }

    /******************************************************************
     *  Full-text search
     ******************************************************************/

    [Fact]
    public async Task Search_index_follows_inserts_updates_and_deletes()
    {
        await using var context = _db.CreateContext();
        var movie = Item(CatalogItemType.Movie, "Amélie");
        movie.OriginalTitle = "Le Fabuleux Destin d'Amélie Poulain";
        context.CatalogItems.Add(movie);
        await context.SaveChangesAsync();

        Search(context, "amelie").Should().Equal(movie.Id);       // diacritics folded
        Search(context, "fabul*").Should().Equal(movie.Id);       // original title + prefix

        movie.Title = "Delicatessen";
        await context.SaveChangesAsync();
        Search(context, "delicatessen").Should().Equal(movie.Id);
        Search(context, "\"Title\" : amelie").Should().BeEmpty();

        context.CatalogItems.Remove(movie);
        await context.SaveChangesAsync();
        Search(context, "delicatessen").Should().BeEmpty();
        Query(context, $"SELECT count(*) FROM \"{MediaServerSearchSchema.TableName}\"").Should().Equal("0");
    }

    [Fact]
    public async Task Episodes_are_found_by_their_show_title_including_after_a_rename()
    {
        await using var context = _db.CreateContext();
        var show = Item(CatalogItemType.Show, "Severance");
        context.CatalogItems.Add(show);
        await context.SaveChangesAsync();
        var season = Season(show.Id, 1);
        context.CatalogItems.Add(season);
        await context.SaveChangesAsync();
        var episode = Item(CatalogItemType.Episode, "Good News About Hell");
        episode.ParentId = season.Id; episode.GrandparentId = show.Id; episode.ParentIndex = 1; episode.Index = 1;
        var track = Item(CatalogItemType.Track, "Lazarus");
        track.ArtistName = "David Bowie";
        context.CatalogItems.AddRange(episode, track);
        await context.SaveChangesAsync();

        Search(context, "\"SeriesTitle\" : severance").Should().Equal(episode.Id);
        Search(context, "bowie").Should().Equal(track.Id);

        show.Title = "Lumon";
        await context.SaveChangesAsync();
        Search(context, "\"SeriesTitle\" : lumon").Should().Equal(episode.Id);
        Search(context, "\"SeriesTitle\" : severance").Should().BeEmpty();
    }

    /******************************************************************
     *  Helpers
     ******************************************************************/

    private async Task<(int File, int Movie, int User)> SeedMovieWithStateAsync()
    {
        await using var context = _db.CreateContext();
        var library = new Library { Name = "Movies", Kind = LibraryKind.Video, CreatedAt = DateTime.UtcNow };
        var file    = new LibraryFile { Path = "/m/Heat (1995).mkv", PathKey = "/m/heat (1995).mkv", Directory = "/m", FileName = "Heat (1995).mkv", Kind = LibraryFileKind.Video, AddedAt = DateTime.UtcNow };
        var user    = AddUser(context);
        context.AddRange(library, file);
        await context.SaveChangesAsync();

        var movie = Item(CatalogItemType.Movie, "Heat");
        movie.DefaultFileId = file.Id;
        var device = new PlayerDevice { PlayerUserId = user.Id, Name = "Den", Platform = "linux", RefreshTokenHash = "r1", CreatedAt = DateTime.UtcNow, LastSeenAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddDays(90) };
        context.AddRange(movie, device);
        await context.SaveChangesAsync();

        context.AddRange(
            new LibraryFileMember { LibraryId = library.Id, LibraryFileId = file.Id },
            new CatalogItemFile { CatalogItemId = movie.Id, LibraryFileId = file.Id },
            new UserItemState { PlayerUserId = user.Id, CatalogItemId = movie.Id, PositionSeconds = 812, LastFileId = file.Id, UpdatedAt = DateTime.UtcNow },
            new PlaybackHistory { PlayerUserId = user.Id, CatalogItemId = movie.Id, TitleSnapshot = "Heat", LibraryFileId = file.Id, DeviceId = device.Id, StartedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();
        return (file.Id, movie.Id, user.Id);
    }

    private static PlayerUser AddUser(MediaServerDbContext context)
    {
        var user = new PlayerUser { Username = "kid", DisplayName = "Kid", PasswordHash = "x", CreatedAt = DateTime.UtcNow };
        context.PlayerUsers.Add(user);
        context.SaveChanges();
        return user;
    }

    private static CatalogItem Item(CatalogItemType type, string title, string? identityKey = null) => new()
    {
        Type            = type,
        Title           = title,
        SortTitle       = title.ToLowerInvariant(),
        NormalizedTitle = title.ToLowerInvariant(),
        IdentityKey     = identityKey,
        AddedAt         = DateTime.UtcNow,
        UpdatedAt       = DateTime.UtcNow,
    };

    private static CatalogItem Season(int showId, int number)
    {
        var season = Item(CatalogItemType.Season, $"Season {number}");
        season.ParentId = showId;
        season.Index    = number;
        return season;
    }

    /// <summary> Runs a write in a fresh context; returns its result, or null when SQLite refused it. </summary>
    private async Task<object?> Rows(Func<MediaServerDbContext, Task<int>> write)
    {
        await using var context = _db.CreateContext();
        try { return await write(context); }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    private static List<int> Search(MediaServerDbContext context, string match)
        => QueryRows(context, $"SELECT rowid FROM \"{MediaServerSearchSchema.TableName}\" WHERE \"{MediaServerSearchSchema.TableName}\" MATCH @p0 ORDER BY rowid", match)
            .Select(r => int.Parse(r[0]!)).ToList();

    private static List<string> Query(MediaServerDbContext context, string sql)
        => QueryRows(context, sql).Select(r => r[0] ?? "").ToList();

    private static List<string?[]> QueryRows(MediaServerDbContext context, string sql, params object[] parameters)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) context.Database.OpenConnection();
        using DbCommand command = connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@p{i}";
            parameter.Value         = parameters[i];
            command.Parameters.Add(parameter);
        }
        var rows = new List<string?[]>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var row = new string?[reader.FieldCount];
            for (var c = 0; c < reader.FieldCount; c++) row[c] = reader.IsDBNull(c) ? null : Convert.ToString(reader.GetValue(c), System.Globalization.CultureInfo.InvariantCulture);
            rows.Add(row);
        }
        return rows;
    }

    /******************************************************************
     *  Files cataloged under an older mapping heal without a migration or a rescan
     ******************************************************************/

    [Fact]
    public async Task Files_cataloged_under_an_older_probe_mapping_are_queued_for_one_more_probe_once()
    {
        using var database = new TempMediaDatabase();
        var now = new DateTime(2026, 11, 4, 1, 0, 0, DateTimeKind.Utc);
        await using (var db = database.CreateContext())
        {
            LibraryFile File(string name, string container, string? subtitles, double duration, bool missing = false, LibraryFileKind kind = LibraryFileKind.Video) => new()
            {
                Path = "/media/" + name, PathKey = "/media/" + name, Directory = "/media", FileName = name, Size = 1000, Mtime = 1, Kind = kind,
                AddedAt = now, ProbedAt = now, Container = container, SubtitleStreamsJson = subtitles, DurationSeconds = duration,
                MissingSince = missing ? now : null,
            };
            db.LibraryFiles.AddRange(
                File("subbed.mkv", "matroska", "[{\"id\":\"e2\"}]", 4294989.295),
                File("plain.mkv", "matroska", "[]", 60),
                File("nosubs.webm", "webm", null, 60),
                File("long.mp4", "mp4", null, 200_000),
                File("plain.mp4", "mp4", "[{\"id\":\"e2\"}]", 60),
                File("gone.mkv", "matroska", "[{\"id\":\"e2\"}]", 60, missing: true),
                File("song.mka", "matroska", "[{\"id\":\"e2\"}]", 60, kind: LibraryFileKind.Audio));
            await db.SaveChangesAsync();
        }

        await using (var db = database.CreateContext())
        {
            (await MediaServerDatabase.ReprobeForMappingAsync(db, now, CancellationToken.None)).Should().Be(2);
            (await db.LibraryFiles.Where(f => f.NextProbeAt == now).Select(f => f.FileName).ToListAsync()).Should().BeEquivalentTo("subbed.mkv", "long.mp4");
            (await db.Database.SqlQueryRaw<int>("SELECT user_version AS \"Value\" FROM pragma_user_version").SingleAsync()).Should().Be(ProbeFactsMapper.Revision);
        }
        // Once per mapping revision: the next start queues nothing.
        await using (var db = database.CreateContext())
        {
            await db.LibraryFiles.ExecuteUpdateAsync(u => u.SetProperty(f => f.NextProbeAt, (DateTime?)null));
            (await MediaServerDatabase.ReprobeForMappingAsync(db, now, CancellationToken.None)).Should().Be(0);
            (await db.LibraryFiles.CountAsync(f => f.NextProbeAt != null)).Should().Be(0);
        }
    }
}
