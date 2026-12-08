using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookRelay.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCircuitBreakerIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_endpoints_circuit_open",
                table: "endpoints",
                column: "circuit_open_until",
                filter: "status = 'circuit_open' AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_deliveries_endpoint_due",
                table: "deliveries",
                columns: new[] { "endpoint_id", "next_attempt_at" },
                filter: "status IN ('pending','in_flight')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_endpoints_circuit_open",
                table: "endpoints");

            migrationBuilder.DropIndex(
                name: "ix_deliveries_endpoint_due",
                table: "deliveries");
        }
    }
}
