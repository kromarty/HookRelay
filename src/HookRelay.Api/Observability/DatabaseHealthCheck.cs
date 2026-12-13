using System.Net.Sockets;
using HookRelay.Infrastructure.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace HookRelay.Api.Observability;

internal sealed class DatabaseHealthCheck : IHealthCheck
{
    private readonly DatabaseConnectivityProbe _probe;

    public DatabaseHealthCheck(DatabaseConnectivityProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        _probe = probe;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _probe.CheckDatabaseAsync(cancellationToken);
            return HealthCheckResult.Healthy("PostgreSQL connection succeeded.");
        }
        catch (Exception ex) when (
            ex is NpgsqlException or TimeoutException or SocketException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return HealthCheckResult.Unhealthy("PostgreSQL is unavailable.", ex);
        }
    }
}
