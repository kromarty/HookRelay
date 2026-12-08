using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class SchemaMigrationTests
{
    private readonly PostgresContainerFixture _fixture;

    public SchemaMigrationTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AutoMigrate_OnCleanDatabase_CreatesAllTablesAndExpectedIndexes()
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var tables = new List<string>();
        await using (var tableCmd = new NpgsqlCommand(
            """
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = 'public' AND table_type = 'BASE TABLE'
            ORDER BY table_name;
            """,
            connection))
        await using (var reader = await tableCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        tables.ShouldContain("tenants");
        tables.ShouldContain("api_keys");
        tables.ShouldContain("endpoints");
        tables.ShouldContain("events");
        tables.ShouldContain("deliveries");
        tables.ShouldContain("delivery_attempts");

        var indexes = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var indexCmd = new NpgsqlCommand(
            """
            SELECT indexname, indexdef
            FROM pg_indexes
            WHERE schemaname = 'public';
            """,
            connection))
        await using (var reader = await indexCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                indexes[reader.GetString(0)] = reader.GetString(1);
            }
        }

        indexes.Keys.ShouldContain("ux_api_keys_key_hash");
        indexes.Keys.ShouldContain("ux_events_tenant_idempotency_key");
        indexes.Keys.ShouldContain("ix_deliveries_due");
        indexes.Keys.ShouldContain("ix_deliveries_endpoint_due");
        indexes.Keys.ShouldContain("ix_deliveries_inflight_lease");
        indexes.Keys.ShouldContain("ix_deliveries_tenant_created");
        indexes.Keys.ShouldContain("ix_deliveries_endpoint");
        indexes.Keys.ShouldContain("ix_deliveries_retention");
        indexes.Keys.ShouldContain("ix_events_created_at");
        indexes.Keys.ShouldContain("ix_endpoints_circuit_open");

        indexes["ux_events_tenant_idempotency_key"].ShouldContain("WHERE (idempotency_key IS NOT NULL)");
        indexes["ix_deliveries_due"].ShouldContain("pending");
        indexes["ix_deliveries_due"].ShouldContain("in_flight");
        indexes["ix_deliveries_endpoint_due"].ShouldContain("pending");
        indexes["ix_deliveries_endpoint_due"].ShouldContain("in_flight");
        indexes["ix_deliveries_inflight_lease"].ShouldContain("in_flight");
        indexes["ix_deliveries_retention"].ShouldContain("succeeded");
        indexes["ix_deliveries_retention"].ShouldContain("failed");
        indexes["ix_endpoints_circuit_open"].ShouldContain("circuit_open");
        indexes["ix_endpoints_circuit_open"].ShouldContain("deleted_at IS NULL");
    }
}

