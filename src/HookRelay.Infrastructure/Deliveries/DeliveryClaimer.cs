using System.Data;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HookRelay.Infrastructure.Deliveries;

public sealed partial class DeliveryClaimer
{
    public const string ClaimSql = """
        WITH due AS (
            SELECT d.id
            FROM deliveries d
            JOIN endpoints e ON e.id = d.endpoint_id
            WHERE (
                    (d.status = 'pending'   AND d.next_attempt_at <= now())
                 OR (d.status = 'in_flight' AND d.locked_until   <  now())
                  )
              AND e.status = 'active'
              AND e.deleted_at IS NULL
            ORDER BY d.next_attempt_at
            LIMIT @batch
            FOR UPDATE OF d SKIP LOCKED
        )
        UPDATE deliveries d
        SET status        = 'in_flight',
            locked_by     = @worker_id,
            locked_until  = now() + make_interval(secs => @lease_seconds),
            attempt_count = d.attempt_count + 1
        FROM due
        WHERE d.id = due.id
        RETURNING d.id, d.tenant_id, d.event_id, d.endpoint_id, d.attempt_count;
        """;

    private readonly HookRelayDbContext _dbContext;
    private readonly EndpointSecretProtector _secretProtector;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryClaimer> _logger;

    public DeliveryClaimer(
        HookRelayDbContext dbContext,
        EndpointSecretProtector secretProtector,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryClaimer> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(secretProtector);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _secretProtector = secretProtector;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<bool> EnsureSchemaReadyAsync(CancellationToken cancellationToken = default)
    {
        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand("SELECT 1 FROM deliveries LIMIT 0;", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimBatchAsync(
        string workerId,
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        var options = _deliveryOptions.Value;
        var rows = await ClaimRowsAsync(workerId, batchSize, options.LeaseSeconds, cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var eventIds = rows.Select(r => r.EventId).Distinct().ToArray();
        var endpointIds = rows.Select(r => r.EndpointId).Distinct().ToArray();

        var events = await _dbContext.Events
            .AsNoTracking()
            .Where(e => eventIds.Contains(e.Id))
            .Select(e => new
            {
                e.Id,
                e.EventType,
                e.Payload,
                e.CreatedAt,
                e.Traceparent
            })
            .ToDictionaryAsync(e => e.Id, cancellationToken);

        var endpoints = await _dbContext.Endpoints
            .AsNoTracking()
            .Where(e => endpointIds.Contains(e.Id))
            .Select(e => new
            {
                e.Id,
                e.TargetUri,
                e.SecretProtected,
                e.PreviousSecretProtected,
                e.PreviousSecretExpiresAt
            })
            .ToDictionaryAsync(e => e.Id, cancellationToken);

        var now = _timeProvider.GetUtcNow();
        var endpointSecrets = new Dictionary<Guid, (IReadOnlyList<string> Secrets, string? Error)>(endpoints.Count);

        foreach (var endpoint in endpoints.Values)
        {
            try
            {
                var secrets = new List<string>(2)
                {
                    _secretProtector.Unprotect(endpoint.SecretProtected)
                };

                if (!string.IsNullOrEmpty(endpoint.PreviousSecretProtected) &&
                    endpoint.PreviousSecretExpiresAt.HasValue &&
                    endpoint.PreviousSecretExpiresAt.Value > now)
                {
                    secrets.Add(_secretProtector.Unprotect(endpoint.PreviousSecretProtected));
                }

                endpointSecrets[endpoint.Id] = (secrets, null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSecretUnprotectFailed(_logger, endpoint.Id, ex);
                endpointSecrets[endpoint.Id] = ([], "Failed to decrypt endpoint signing secret.");
            }
        }

        var claimed = new List<ClaimedDelivery>(rows.Count);
        foreach (var row in rows)
        {
            if (!events.TryGetValue(row.EventId, out var ev) ||
                !endpoints.TryGetValue(row.EndpointId, out var ep))
            {
                LogMissingClaimedNavigation(_logger, row.DeliveryId, row.EventId, row.EndpointId);
                continue;
            }

            var (secrets, secretError) = endpointSecrets[row.EndpointId];
            claimed.Add(new ClaimedDelivery(
                row.DeliveryId,
                row.TenantId,
                row.EventId,
                row.EndpointId,
                row.AttemptCount,
                ep.TargetUri,
                ev.EventType,
                ev.Payload,
                ev.CreatedAt,
                ev.Traceparent,
                secrets,
                secretError));
        }

        return claimed;
    }

    internal async Task<IReadOnlyList<ClaimedDeliveryRow>> ClaimRowsAsync(
        string workerId,
        int batchSize,
        int leaseSeconds,
        CancellationToken cancellationToken)
    {
        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand(ClaimSql, connection);
        command.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = batchSize });
        command.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = workerId });
        command.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = (double)leaseSeconds });

        var rows = new List<ClaimedDeliveryRow>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ClaimedDeliveryRow(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetInt32(4)));
        }

        return rows;
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failed to decrypt signing secret for endpoint {EndpointId}")]
    private static partial void LogSecretUnprotectFailed(
        ILogger logger,
        Guid endpointId,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Claimed delivery {DeliveryId} is missing event {EventId} or endpoint {EndpointId}")]
    private static partial void LogMissingClaimedNavigation(
        ILogger logger,
        Guid deliveryId,
        Guid eventId,
        Guid endpointId);
}
