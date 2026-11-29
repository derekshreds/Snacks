using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Snacks.MediaServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMusicMetadataColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CreditsJson",
                table: "CatalogItems",
                type: "TEXT",
                maxLength: 2048,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MusicBrainzMatchId",
                table: "CatalogItems",
                type: "TEXT",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreditsJson",
                table: "CatalogItems");

            migrationBuilder.DropColumn(
                name: "MusicBrainzMatchId",
                table: "CatalogItems");
        }
    }
}
