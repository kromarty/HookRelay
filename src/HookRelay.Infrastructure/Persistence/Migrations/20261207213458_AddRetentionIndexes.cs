using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookRelay.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRetentionIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_events_created_at",
                table: "events",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_deliveries_retention",
                table: "deliveries",
                columns: new[] { "created_at", "id" },
                filter: "status IN ('succeeded','failed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_events_created_at",
                table: "events");

            migrationBuilder.DropIndex(
                name: "ix_deliveries_retention",
                table: "deliveries");
        }
    }
}
