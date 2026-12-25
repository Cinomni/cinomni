using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cinomni.Requests.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestVersionToken : Migration
    {
        /// <inheritdoc />
        /// <remarks>
        /// Nothing to do: <c>xmin</c> is a column every PostgreSQL row already has, maintained by the
        /// server on each write. The model now names it as the request's concurrency token, which the
        /// generator would otherwise try to create.
        /// </remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
