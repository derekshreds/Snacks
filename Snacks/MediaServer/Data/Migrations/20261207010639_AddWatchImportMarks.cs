using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Snacks.MediaServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWatchImportMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "WatchImportMarks",
                columns: table => new
                {
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    MarkedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WatchImportMarks", x => new { x.PlayerUserId, x.CatalogItemId });
                    table.ForeignKey(
                        name: "FK_WatchImportMarks_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_WatchImportMarks_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WatchImportMarks_CatalogItemId",
                table: "WatchImportMarks",
                column: "CatalogItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WatchImportMarks");
        }
    }
}
