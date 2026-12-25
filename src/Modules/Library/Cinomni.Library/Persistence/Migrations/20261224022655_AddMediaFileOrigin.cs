using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Library.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaFileOrigin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "edition",
                schema: "library",
                table: "media_versions",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "origin",
                schema: "library",
                table: "media_versions",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Imported");

            migrationBuilder.AddColumn<int>(
                name: "file_revision",
                schema: "library",
                table: "media_assets",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "edition",
                schema: "library",
                table: "media_versions");

            migrationBuilder.DropColumn(
                name: "origin",
                schema: "library",
                table: "media_versions");

            migrationBuilder.DropColumn(
                name: "file_revision",
                schema: "library",
                table: "media_assets");
        }
    }
}
