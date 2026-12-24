using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Downloads.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFailureClassStorageHoldAndWaitingDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "deletes_files_after_seeding",
                schema: "downloads",
                table: "download_tasks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "last_failure_class",
                schema: "downloads",
                table: "download_tasks",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_failure_code",
                schema: "downloads",
                table: "download_tasks",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "storage_hold_reason",
                schema: "downloads",
                table: "download_tasks",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "storage_hold_since",
                schema: "downloads",
                table: "download_tasks",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "waiting_downloads",
                schema: "downloads",
                columns: table => new
                {
                    attempt_id = table.Column<Guid>(type: "uuid", nullable: false),
                    intent_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    failure_class = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    tries = table.Column<int>(type: "integer", nullable: false),
                    since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_tried_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_try_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    abandoned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_waiting_downloads", x => x.attempt_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_download_tasks_storage_hold",
                schema: "downloads",
                table: "download_tasks",
                column: "storage_hold_since",
                filter: "storage_hold_since IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_waiting_downloads_intent_id",
                schema: "downloads",
                table: "waiting_downloads",
                column: "intent_id");

            // Downloads that stopped before this version kept the engine's last sample: a finished one went
            // on showing the speed of its final second. From here on a stop clears it; this clears the ones
            // that already stopped, because nothing will ever report on them again.
            migrationBuilder.Sql(
                """
                UPDATE downloads.download_tasks
                SET download_rate = 0,
                    upload_rate = CASE WHEN state IN ('Completed', 'Seeding') THEN upload_rate ELSE 0 END
                WHERE state IN ('Completed', 'Seeding', 'Paused', 'Removed', 'Error')
                  AND (download_rate <> 0 OR upload_rate <> 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "waiting_downloads",
                schema: "downloads");

            migrationBuilder.DropIndex(
                name: "ix_download_tasks_storage_hold",
                schema: "downloads",
                table: "download_tasks");

            migrationBuilder.DropColumn(
                name: "deletes_files_after_seeding",
                schema: "downloads",
                table: "download_tasks");

            migrationBuilder.DropColumn(
                name: "last_failure_class",
                schema: "downloads",
                table: "download_tasks");

            migrationBuilder.DropColumn(
                name: "last_failure_code",
                schema: "downloads",
                table: "download_tasks");

            migrationBuilder.DropColumn(
                name: "storage_hold_reason",
                schema: "downloads",
                table: "download_tasks");

            migrationBuilder.DropColumn(
                name: "storage_hold_since",
                schema: "downloads",
                table: "download_tasks");
        }
    }
}
