using Npgsql;
using Shouldly;

namespace HookRelay.IntegrationTests;

[Collection(PostgresDatabaseSuite.Name)]
public sealed class PostgresConnectivityTests
{
    private readonly PostgresContainerFixture _fixture;

    public PostgresConnectivityTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task SelectOne_AgainstPostgresContainer_ReturnsOne()
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand("SELECT 1;", connection);
        var result = await command.ExecuteScalarAsync();

        result.ShouldBe(1);
    }
}
