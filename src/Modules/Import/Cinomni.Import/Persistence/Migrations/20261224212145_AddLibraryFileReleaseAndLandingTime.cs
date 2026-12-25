using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Import.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLibraryFileReleaseAndLandingTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "let_go_by_work_id",
                schema: "import",
                table: "library_files",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "landed_at",
                schema: "import",
                table: "import_file_matches",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "let_go_by_work_id",
                schema: "import",
                table: "library_files");

            migrationBuilder.DropColumn(
                name: "landed_at",
                schema: "import",
                table: "import_file_matches");
        }
    }
}
