using System.Net.Sockets;
using HookRelay.Infrastructure.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace HookRelay.Worker.Observability;

internal sealed class WorkerSchemaHealthCheck : IHealthCheck
{
    private readonly DatabaseConnectivityProbe _probe;

    public WorkerSchemaHealthCheck(DatabaseConnectivityProbe probe)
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
            await _probe.CheckSchemaAsync(cancellationToken);
            return HealthCheckResult.Healthy("PostgreSQL HookRelay schema is ready.");
        }
        catch (Exception ex) when (
            ex is NpgsqlException or TimeoutException or SocketException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return HealthCheckResult.Unhealthy("Database or HookRelay schema is not ready.", ex);
        }
    }
}
