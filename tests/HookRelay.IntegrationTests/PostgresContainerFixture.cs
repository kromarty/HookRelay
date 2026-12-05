using Testcontainers.PostgreSql;

namespace HookRelay.IntegrationTests;

public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17")
        .WithDatabase("hookrelay_test")
        .WithUsername("hookrelay")
        .WithPassword("hookrelay_test")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseSuite : ICollectionFixture<PostgresContainerFixture>
{
    public const string Name = "Postgres";
}
