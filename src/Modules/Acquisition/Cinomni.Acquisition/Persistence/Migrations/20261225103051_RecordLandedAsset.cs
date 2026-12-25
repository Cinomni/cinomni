using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Acquisition.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecordLandedAsset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "landed_asset_id",
                schema: "acquisition",
                table: "acquisition_attempts",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "landed_asset_id",
                schema: "acquisition",
                table: "acquisition_attempts");
        }
    }
}
