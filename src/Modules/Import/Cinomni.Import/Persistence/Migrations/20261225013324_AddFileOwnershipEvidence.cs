using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Import.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFileOwnershipEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "mark_id",
                schema: "import",
                table: "library_roots",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "landed_content_written_at",
                schema: "import",
                table: "import_file_matches",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "recycled_at",
                schema: "import",
                table: "file_operations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "operations_under_way",
                schema: "import",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_job_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    from_path = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    to_path = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    content_written_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_operations_under_way", x => x.id);
                    table.ForeignKey(
                        name: "fk_operations_under_way_import_jobs_import_job_id",
                        column: x => x.import_job_id,
                        principalSchema: "import",
                        principalTable: "import_jobs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_operations_under_way_import_job_id",
                schema: "import",
                table: "operations_under_way",
                column: "import_job_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "operations_under_way",
                schema: "import");

            migrationBuilder.DropColumn(
                name: "mark_id",
                schema: "import",
                table: "library_roots");

            migrationBuilder.DropColumn(
                name: "landed_content_written_at",
                schema: "import",
                table: "import_file_matches");

            migrationBuilder.DropColumn(
                name: "recycled_at",
                schema: "import",
                table: "file_operations");
        }
    }
}
