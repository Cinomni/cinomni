using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Acquisition.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddGoalFailuresAndNextAction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_failure_at",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_failure_class",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_failure_code",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_action_at",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "outside_failures",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "unattended_checks",
                schema: "acquisition",
                table: "acquisition_intents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "failure_class",
                schema: "acquisition",
                table: "acquisition_attempts",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "failure_code",
                schema: "acquisition",
                table: "acquisition_attempts",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_acquisition_intents_state_next_action",
                schema: "acquisition",
                table: "acquisition_intents",
                columns: new[] { "state", "next_action_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_acquisition_intents_state_next_action",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "last_failure_at",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "last_failure_class",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "last_failure_code",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "next_action_at",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "outside_failures",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "unattended_checks",
                schema: "acquisition",
                table: "acquisition_intents");

            migrationBuilder.DropColumn(
                name: "failure_class",
                schema: "acquisition",
                table: "acquisition_attempts");

            migrationBuilder.DropColumn(
                name: "failure_code",
                schema: "acquisition",
                table: "acquisition_attempts");
        }
    }
}
