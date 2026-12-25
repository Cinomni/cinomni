using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Operations.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAdministrationSurface : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "triggered_by_user_id",
                schema: "operations",
                table: "backup_run",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "admin_audit",
                schema: "operations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    action = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    subject_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    subject_id = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    subject_label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    detail = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_admin_audit", x => x.id);
                    table.CheckConstraint("ck_admin_audit_outcome", "outcome IN ('Succeeded','Failed')");
                });

            migrationBuilder.CreateTable(
                name: "backup_verification",
                schema: "operations",
                columns: table => new
                {
                    stamp = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    verified_by = table.Column<Guid>(type: "uuid", nullable: true),
                    outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    reason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_backup_verification", x => x.stamp);
                    table.CheckConstraint("ck_backup_verification_outcome", "outcome IN ('Verified','Failed')");
                });

            migrationBuilder.CreateTable(
                name: "setup_decision",
                schema: "operations",
                columns: table => new
                {
                    step = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_setup_decision", x => x.step);
                });

            migrationBuilder.CreateIndex(
                name: "ix_admin_audit_at",
                schema: "operations",
                table: "admin_audit",
                column: "at",
                descending: new bool[0]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_audit",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "backup_verification",
                schema: "operations");

            migrationBuilder.DropTable(
                name: "setup_decision",
                schema: "operations");

            migrationBuilder.DropColumn(
                name: "triggered_by_user_id",
                schema: "operations",
                table: "backup_run");
        }
    }
}
