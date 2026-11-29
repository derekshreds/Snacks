using FluentAssertions;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Snacks.MediaServer.Data.Migrations;
using Xunit;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     The media server's one <c>InitialCreate</c> carries its full-text search DDL as frozen text — a later change to
///     <c>MediaServerSearchSchema</c> (names only now) can never change what the shipped migration does on a fresh install, so one
///     migration chain always yields one FTS schema. This is the checked-in copy of that text; a migration that differs fails here.
/// </summary>
public sealed class MediaServerMigrationGoldenTests
{
    /// <summary> The search statements of <c>InitialCreate.Up</c>, in order (frozen 2026-11-01). </summary>
    private static readonly string[] Up =
    [
        "CREATE VIRTUAL TABLE \"CatalogItemSearch\" USING fts5(\"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\", tokenize = 'unicode61 remove_diacritics 2', prefix = '2 3');",
        "CREATE TRIGGER \"TR_CatalogItems_Search_Insert\" AFTER INSERT ON \"CatalogItems\" BEGIN INSERT INTO \"CatalogItemSearch\" (rowid, \"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\") VALUES (NEW.\"Id\", NEW.\"Title\", NEW.\"OriginalTitle\", NEW.\"ArtistName\", CASE WHEN NEW.\"Type\" = 'episode' THEN (SELECT s.\"Title\" FROM \"CatalogItems\" AS s WHERE s.\"Id\" = NEW.\"GrandparentId\") END); END;",
        "CREATE TRIGGER \"TR_CatalogItems_Search_Update\" AFTER UPDATE OF \"Title\", \"OriginalTitle\", \"ArtistName\", \"Type\", \"GrandparentId\" ON \"CatalogItems\" BEGIN DELETE FROM \"CatalogItemSearch\" WHERE rowid = OLD.\"Id\"; INSERT INTO \"CatalogItemSearch\" (rowid, \"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\") VALUES (NEW.\"Id\", NEW.\"Title\", NEW.\"OriginalTitle\", NEW.\"ArtistName\", CASE WHEN NEW.\"Type\" = 'episode' THEN (SELECT s.\"Title\" FROM \"CatalogItems\" AS s WHERE s.\"Id\" = NEW.\"GrandparentId\") END); END;",
        "CREATE TRIGGER \"TR_CatalogItems_Search_ShowRename\" AFTER UPDATE OF \"Title\" ON \"CatalogItems\" WHEN NEW.\"Type\" = 'show' AND NEW.\"Title\" IS NOT OLD.\"Title\" BEGIN UPDATE \"CatalogItemSearch\" SET \"SeriesTitle\" = NEW.\"Title\" WHERE rowid IN (SELECT e.\"Id\" FROM \"CatalogItems\" AS e WHERE e.\"GrandparentId\" = NEW.\"Id\" AND e.\"Type\" = 'episode'); END;",
        "CREATE TRIGGER \"TR_CatalogItems_Search_Delete\" AFTER DELETE ON \"CatalogItems\" BEGIN DELETE FROM \"CatalogItemSearch\" WHERE rowid = OLD.\"Id\"; END;",
    ];

    /// <summary> The search statements of <c>InitialCreate.Down</c>, in order. </summary>
    private static readonly string[] Down =
    [
        "DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Delete\";",
        "DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_ShowRename\";",
        "DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Update\";",
        "DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Insert\";",
        "DROP TABLE IF EXISTS \"CatalogItemSearch\";",
    ];

    [Fact]
    public void The_initial_migrations_search_sql_is_the_frozen_text()
    {
        var migration = new InitialCreate();
        migration.UpOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(Up, "Up creates the FTS table and its triggers last, as frozen");
        migration.UpOperations.Last().Should().BeOfType<SqlOperation>();
        migration.DownOperations.OfType<SqlOperation>().Select(o => o.Sql).Should().Equal(Down, "Down drops them first");
        migration.DownOperations.First().Should().BeOfType<SqlOperation>();
    }
}
