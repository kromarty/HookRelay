using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HookRelay.Infrastructure.Observability;

public sealed class DatabaseConnectivityProbe
{
    private readonly IOptions<DatabaseOptions> _databaseOptions;
    private readonly TimeProvider _timeProvider;

    public DatabaseConnectivityProbe(
        IOptions<DatabaseOptions> databaseOptions,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(databaseOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _databaseOptions = databaseOptions;
        _timeProvider = timeProvider;
    }

    public Task CheckDatabaseAsync(CancellationToken cancellationToken = default) =>
        ExecuteCheckAsync("SELECT 1;", cancellationToken);

    public Task CheckSchemaAsync(CancellationToken cancellationToken = default) =>
        ExecuteCheckAsync(DeliveryClaimer.SchemaCheckSql, cancellationToken);

    private async Task ExecuteCheckAsync(string sql, CancellationToken cancellationToken)
    {
        var timeoutSeconds = _databaseOptions.Value.HealthCheckTimeoutSeconds;
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds), _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        await using var connection = new NpgsqlConnection(_databaseOptions.Value.ConnectionString);
        await connection.OpenAsync(linkedCts.Token);

        await using var command = new NpgsqlCommand(sql, connection)
        {
            CommandTimeout = timeoutSeconds
        };
        await command.ExecuteNonQueryAsync(linkedCts.Token);
    }
}
