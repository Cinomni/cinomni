using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Playback.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddViewingState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "finished_at",
                schema: "playback",
                table: "playback_progress",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "last_report_sequence",
                schema: "playback",
                table: "playback_progress",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "last_session_id",
                schema: "playback",
                table: "playback_progress",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_session_started_at",
                schema: "playback",
                table: "playback_progress",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "subtitle_choice_made",
                schema: "playback",
                table: "playback_progress",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "viewer_playback_settings",
                schema: "playback",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    audio_language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    subtitle_mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    subtitle_language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    autoplay_next = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_viewer_playback_settings", x => x.user_id);
                });

            migrationBuilder.CreateTable(
                name: "work_track_choices",
                schema: "playback",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    work_id = table.Column<Guid>(type: "uuid", nullable: false),
                    audio_language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    subtitles_on = table.Column<bool>(type: "boolean", nullable: true),
                    subtitle_language = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    subtitle_forced = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_work_track_choices", x => new { x.user_id, x.work_id });
                });

            // What was finished before this release keeps the day it was last touched as the day it was finished.
            migrationBuilder.Sql("UPDATE playback.playback_progress SET finished_at = updated_at WHERE played");

            migrationBuilder.CreateIndex(
                name: "ix_playback_progress_user_updated",
                schema: "playback",
                table: "playback_progress",
                columns: new[] { "user_id", "updated_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "viewer_playback_settings",
                schema: "playback");

            migrationBuilder.DropTable(
                name: "work_track_choices",
                schema: "playback");

            migrationBuilder.DropIndex(
                name: "ix_playback_progress_user_updated",
                schema: "playback",
                table: "playback_progress");

            migrationBuilder.DropColumn(
                name: "finished_at",
                schema: "playback",
                table: "playback_progress");

            migrationBuilder.DropColumn(
                name: "last_report_sequence",
                schema: "playback",
                table: "playback_progress");

            migrationBuilder.DropColumn(
                name: "last_session_id",
                schema: "playback",
                table: "playback_progress");

            migrationBuilder.DropColumn(
                name: "last_session_started_at",
                schema: "playback",
                table: "playback_progress");

            migrationBuilder.DropColumn(
                name: "subtitle_choice_made",
                schema: "playback",
                table: "playback_progress");
        }
    }
}
