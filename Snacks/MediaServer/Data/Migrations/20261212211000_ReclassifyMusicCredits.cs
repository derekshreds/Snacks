using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Snacks.MediaServer.Data.Migrations;

/// <summary>
/// Queue affected releases for the normal folder classifier using the tags already stored on disk.
/// One marked track suffices for the whole disc root. The worker clears the mark when it commits.
/// </summary>
[DbContext(typeof(MediaServerDbContext))]
[Migration("20261212211000_ReclassifyMusicCredits")]
public sealed class ReclassifyMusicCredits : Migration
{
    /// <inheritdoc/>
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            WITH credits AS (
                SELECT "Id", "Type", lower(CASE "Type" WHEN 'track' THEN "ArtistName" ELSE "Title" END) AS name
                FROM "CatalogItems" WHERE "Type" IN ('track', 'artist')
            ), joined AS (
                SELECT "Id" FROM credits
                WHERE name GLOB '*[&,/|+×]*' OR name LIKE '% feat%' OR name LIKE '% ft%'
                   OR name LIKE '%(feat%' OR name LIKE '%(ft%' OR name LIKE '%[feat%' OR name LIKE '%[ft%'
                   OR name LIKE '% x %' OR name LIKE '% vs%' OR name LIKE '% and %' OR name LIKE '%with %'
            )
            UPDATE "LibraryFiles" SET "MusicClassifyDueAt" = '1970-01-01 00:00:00'
            WHERE "Kind" = 'audio' AND "IsExternalOutput" = 0 AND "ProbedAt" IS NOT NULL
              AND "MusicClassifyDueAt" IS NULL AND "Id" IN (
                SELECT f."LibraryFileId" FROM "CatalogItemFiles" f
                JOIN "CatalogItems" t ON t."Id" = f."CatalogItemId"
                WHERE t."Type" = 'track' AND (t."Id" IN joined OR t."GrandparentId" IN joined)
              );
            """);
    }

    /// <inheritdoc/>
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No schema change. A pending mark may also belong to a scan and must survive a downgrade.
    }
}
