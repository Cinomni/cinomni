using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Import.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWaitingImportsAndAdministratorActions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "deferrals",
                schema: "import",
                table: "import_jobs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "driven_by_hand",
                schema: "import",
                table: "import_jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "failure_class",
                schema: "import",
                table: "import_jobs",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "files_discarded",
                schema: "import",
                table: "import_jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                schema: "import",
                table: "import_jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reason_code",
                schema: "import",
                table: "import_jobs",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "waiting_since",
                schema: "import",
                table: "import_jobs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "duplicate_of_asset_id",
                schema: "import",
                table: "import_file_matches",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reason_code",
                schema: "import",
                table: "import_file_matches",
                type: "character varying(60)",
                maxLength: 60,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "units_chosen_by_hand",
                schema: "import",
                table: "import_file_matches",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "stood_down_attempts",
                schema: "import",
                columns: table => new
                {
                    attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                    intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_stood_down_attempts", x => x.attempt_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_import_jobs_pending",
                schema: "import",
                table: "import_jobs",
                column: "next_attempt_at",
                filter: "state = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_import_file_matches_hash",
                schema: "import",
                table: "import_file_matches",
                column: "hash");

            migrationBuilder.CreateIndex(
                name: "ix_stood_down_attempts_intent_id",
                schema: "import",
                table: "stood_down_attempts",
                column: "intent_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "stood_down_attempts",
                schema: "import");

            migrationBuilder.DropIndex(
                name: "ix_import_jobs_pending",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropIndex(
                name: "ix_import_file_matches_hash",
                schema: "import",
                table: "import_file_matches");

            migrationBuilder.DropColumn(
                name: "deferrals",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "driven_by_hand",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "failure_class",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "files_discarded",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "reason_code",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "waiting_since",
                schema: "import",
                table: "import_jobs");

            migrationBuilder.DropColumn(
                name: "duplicate_of_asset_id",
                schema: "import",
                table: "import_file_matches");

            migrationBuilder.DropColumn(
                name: "reason_code",
                schema: "import",
                table: "import_file_matches");

            migrationBuilder.DropColumn(
                name: "units_chosen_by_hand",
                schema: "import",
                table: "import_file_matches");
        }
    }
}
