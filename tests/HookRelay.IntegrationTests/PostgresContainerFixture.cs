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

    public DatabaseApiFactory Factory { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        Factory = new DatabaseApiFactory(ConnectionString);
        using var _ = Factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null)
        {
            await Factory.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PostgresDatabaseSuite : ICollectionFixture<PostgresContainerFixture>
{
    public const string Name = "Postgres";
}
