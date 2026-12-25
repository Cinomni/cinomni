using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Import.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddLibraryFolders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "library_roots",
                schema: "import",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    auto_adopt = table.Column<bool>(type: "boolean", nullable: false),
                    removal_requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_library_roots", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "library_works",
                schema: "import",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "character varying(700)", maxLength: 700, nullable: false),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    year = table.Column<int>(type: "integer", nullable: true),
                    work_id = table.Column<Guid>(type: "uuid", nullable: false),
                    enrichment = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    refreshed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_library_works", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "library_files",
                schema: "import",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    root_id = table.Column<Guid>(type: "uuid", nullable: false),
                    relative_path = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    path_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    modified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    identity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    media_info_json = table.Column<string>(type: "jsonb", nullable: true),
                    kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    parsed_title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    parsed_year = table.Column<int>(type: "integer", nullable: true),
                    title_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    edition = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    quality_json = table.Column<string>(type: "jsonb", nullable: true),
                    season_number = table.Column<int>(type: "integer", nullable: true),
                    episode_numbers = table.Column<int[]>(type: "integer[]", nullable: false),
                    absolute_numbers = table.Column<int[]>(type: "integer[]", nullable: false),
                    air_date = table.Column<DateOnly>(type: "date", nullable: true),
                    match_source = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    confidence = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    match_locked = table.Column<bool>(type: "boolean", nullable: false),
                    match_provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    match_external_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    match_title = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    match_year = table.Column<int>(type: "integer", nullable: true),
                    work_id = table.Column<Guid>(type: "uuid", nullable: true),
                    unit_ids = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    candidates_json = table.Column<string>(type: "jsonb", nullable: true),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    returns_to = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    reason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    detail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    duplicate_kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    duplicate_of_id = table.Column<Guid>(type: "uuid", nullable: true),
                    asset_id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_revision = table.Column<int>(type: "integer", nullable: false),
                    origin = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    takes_over = table.Column<bool>(type: "boolean", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    first_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    missing_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_library_files", x => x.id);
                    table.ForeignKey(
                        name: "fk_library_files_library_roots_root_id",
                        column: x => x.root_id,
                        principalSchema: "import",
                        principalTable: "library_roots",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "library_scans",
                schema: "import",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    root_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    state = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    phase = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    cursor = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: true),
                    missing_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    cancel_requested = table.Column<bool>(type: "boolean", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    expected = table.Column<int>(type: "integer", nullable: true),
                    seen = table.Column<int>(type: "integer", nullable: false),
                    @new = table.Column<int>(name: "new", type: "integer", nullable: false),
                    changed = table.Column<int>(type: "integer", nullable: false),
                    moved = table.Column<int>(type: "integer", nullable: false),
                    unchanged = table.Column<int>(type: "integer", nullable: false),
                    matched = table.Column<int>(type: "integer", nullable: false),
                    needs_review = table.Column<int>(type: "integer", nullable: false),
                    duplicates = table.Column<int>(type: "integer", nullable: false),
                    skipped = table.Column<int>(type: "integer", nullable: false),
                    links = table.Column<int>(type: "integer", nullable: false),
                    missing = table.Column<int>(type: "integer", nullable: false),
                    failed = table.Column<int>(type: "integer", nullable: false),
                    adopted = table.Column<int>(type: "integer", nullable: false),
                    missing_unconfirmed = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    detail = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_library_scans", x => x.id);
                    table.ForeignKey(
                        name: "fk_library_scans_library_roots_root_id",
                        column: x => x.root_id,
                        principalSchema: "import",
                        principalTable: "library_roots",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_library_files_adopting",
                schema: "import",
                table: "library_files",
                column: "next_attempt_at",
                filter: "state = 'Adopting'");

            migrationBuilder.CreateIndex(
                name: "ix_library_files_fingerprint",
                schema: "import",
                table: "library_files",
                column: "fingerprint");

            migrationBuilder.CreateIndex(
                name: "ix_library_files_identity",
                schema: "import",
                table: "library_files",
                column: "identity");

            migrationBuilder.CreateIndex(
                name: "ix_library_files_match",
                schema: "import",
                table: "library_files",
                columns: new[] { "match_provider", "match_external_id" });

            migrationBuilder.CreateIndex(
                name: "ix_library_files_root_state",
                schema: "import",
                table: "library_files",
                columns: new[] { "root_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_library_files_work_id",
                schema: "import",
                table: "library_files",
                column: "work_id");

            migrationBuilder.CreateIndex(
                name: "ux_library_files_registered_asset",
                schema: "import",
                table: "library_files",
                column: "asset_id",
                unique: true,
                filter: "state = 'Registered'");

            migrationBuilder.CreateIndex(
                name: "ux_library_files_root_path",
                schema: "import",
                table: "library_files",
                columns: new[] { "root_id", "path_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_library_roots_managed",
                schema: "import",
                table: "library_roots",
                column: "kind",
                unique: true,
                filter: "kind = 'Managed'");

            migrationBuilder.CreateIndex(
                name: "ux_library_roots_path",
                schema: "import",
                table: "library_roots",
                column: "path",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_library_scans_root_created",
                schema: "import",
                table: "library_scans",
                columns: new[] { "root_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_library_scans_active",
                schema: "import",
                table: "library_scans",
                column: "root_id",
                unique: true,
                filter: "state IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "ix_library_works_pending",
                schema: "import",
                table: "library_works",
                column: "next_attempt_at",
                filter: "enrichment = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "ix_library_works_work_id",
                schema: "import",
                table: "library_works",
                column: "work_id");

            migrationBuilder.CreateIndex(
                name: "ux_library_works_key",
                schema: "import",
                table: "library_works",
                column: "key",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "library_files",
                schema: "import");

            migrationBuilder.DropTable(
                name: "library_scans",
                schema: "import");

            migrationBuilder.DropTable(
                name: "library_works",
                schema: "import");

            migrationBuilder.DropTable(
                name: "library_roots",
                schema: "import");
        }
    }
}
