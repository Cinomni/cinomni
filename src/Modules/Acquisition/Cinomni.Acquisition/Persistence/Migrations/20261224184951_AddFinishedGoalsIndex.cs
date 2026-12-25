using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Acquisition.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddFinishedGoalsIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_acquisition_intents_finished_newest",
                schema: "acquisition",
                table: "acquisition_intents",
                columns: new[] { "created_at", "id" },
                filter: "state IN ('Available', 'Cancelled')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_acquisition_intents_finished_newest",
                schema: "acquisition",
                table: "acquisition_intents");
        }
    }
}
