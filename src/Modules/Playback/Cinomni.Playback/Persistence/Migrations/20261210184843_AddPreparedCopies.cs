using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Playback.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPreparedCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "prepared_copy_id",
                schema: "playback",
                table: "playback_sessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "prepared_copies",
                schema: "playback",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    audio_key = table.Column<int>(type: "integer", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    duration_seconds = table.Column<double>(type: "double precision", nullable: false),
                    prepared_seconds = table.Column<double>(type: "double precision", nullable: false),
                    speed = table.Column<double>(type: "double precision", nullable: true),
                    source_size = table.Column<long>(type: "bigint", nullable: true),
                    plan_json = table.Column<string>(type: "jsonb", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    process_id = table.Column<int>(type: "integer", nullable: true),
                    process_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    diagnostics = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_played_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_prepared_copies", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_prepared_copies_queued",
                schema: "playback",
                table: "prepared_copies",
                column: "requested_at",
                filter: "state = 'Queued'");

            migrationBuilder.CreateIndex(
                name: "ux_prepared_copies_version_audio",
                schema: "playback",
                table: "prepared_copies",
                columns: new[] { "version_id", "audio_key" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "prepared_copies",
                schema: "playback");

            migrationBuilder.DropColumn(
                name: "prepared_copy_id",
                schema: "playback",
                table: "playback_sessions");
        }
    }
}
