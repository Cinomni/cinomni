using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Discovery.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecordIndexerHealth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "consecutive_failures",
                schema: "discovery",
                table: "indexers",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_failure_at",
                schema: "discovery",
                table: "indexers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_failure_code",
                schema: "discovery",
                table: "indexers",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_success_at",
                schema: "discovery",
                table: "indexers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                schema: "discovery",
                table: "indexers",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "consecutive_failures",
                schema: "discovery",
                table: "indexers");

            migrationBuilder.DropColumn(
                name: "last_failure_at",
                schema: "discovery",
                table: "indexers");

            migrationBuilder.DropColumn(
                name: "last_failure_code",
                schema: "discovery",
                table: "indexers");

            migrationBuilder.DropColumn(
                name: "last_success_at",
                schema: "discovery",
                table: "indexers");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                schema: "discovery",
                table: "indexers");
        }
    }
}
