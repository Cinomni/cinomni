using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Playback.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPictureAreas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "picture_areas",
                schema: "playback",
                columns: table => new
                {
                    version_id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    frame_width = table.Column<int>(type: "integer", nullable: true),
                    frame_height = table.Column<int>(type: "integer", nullable: true),
                    area_x = table.Column<int>(type: "integer", nullable: true),
                    area_y = table.Column<int>(type: "integer", nullable: true),
                    area_width = table.Column<int>(type: "integer", nullable: true),
                    area_height = table.Column<int>(type: "integer", nullable: true),
                    valid_samples = table.Column<int>(type: "integer", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_picture_areas", x => x.version_id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_picture_areas_pending",
                schema: "playback",
                table: "picture_areas",
                column: "requested_at",
                filter: "state = 'Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "picture_areas",
                schema: "playback");
        }
    }
}
