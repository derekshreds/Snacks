using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Snacks.MediaServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPlayerPinLength : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PinLength",
                table: "PlayerUsers",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PinLength",
                table: "PlayerUsers");
        }
    }
}
