using System.Data;
using System.Diagnostics;
using HookRelay.Core.Delivery;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Observability;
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
    public const string SchemaCheckSql = "SELECT 1 FROM deliveries LIMIT 0;";

    public const string ClaimSql = """
        WITH worker_load AS (
            SELECT endpoint_id, in_worker
            FROM unnest(@in_flight_endpoint_ids, @in_flight_counts) AS w(endpoint_id, in_worker)
        ),
        due_endpoints AS (
            SELECT e.id,
                   e.max_concurrency - COALESCE(w.in_worker, 0) AS allowance,
                   oldest.min_next_attempt_at
            FROM endpoints e
            LEFT JOIN worker_load w ON w.endpoint_id = e.id
            CROSS JOIN LATERAL (
                SELECT d0.next_attempt_at AS min_next_attempt_at
                FROM deliveries d0
                WHERE d0.endpoint_id = e.id
                  AND (
                        (d0.status = 'pending'   AND d0.next_attempt_at <= @now)
                     OR (d0.status = 'in_flight' AND d0.locked_until    <  now() AND d0.attempt_count < @max_attempts)
                      )
                ORDER BY d0.next_attempt_at
                LIMIT 1
            ) oldest
            WHERE e.status = 'active'
              AND e.deleted_at IS NULL
              AND e.max_concurrency > COALESCE(w.in_worker, 0)
            ORDER BY oldest.min_next_attempt_at
        ),
        due AS (
            SELECT picked.id, picked.previous_status
            FROM due_endpoints de
            CROSS JOIN LATERAL (
                SELECT d1.id, d1.status AS previous_status
                FROM deliveries d1
                WHERE d1.endpoint_id = de.id
                  AND (
                        (d1.status = 'pending'   AND d1.next_attempt_at <= @now)
                     OR (d1.status = 'in_flight' AND d1.locked_until    <  now() AND d1.attempt_count < @max_attempts)
                      )
                ORDER BY d1.next_attempt_at
                LIMIT LEAST(de.allowance, @batch)
                FOR UPDATE OF d1 SKIP LOCKED
            ) picked
            LIMIT @batch
        )
        UPDATE deliveries d
        SET status        = 'in_flight',
            locked_by     = @worker_id,
            locked_until  = now() + make_interval(secs => @lease_seconds),
            attempt_count = d.attempt_count + 1
        FROM due
        WHERE d.id = due.id
        RETURNING d.id, d.tenant_id, d.event_id, d.endpoint_id, d.attempt_count, d.locked_until, d.next_attempt_at, due.previous_status;
        """;

    public const string ProbeClaimSql = """
        WITH due_endpoints AS (
            SELECT e.id
            FROM endpoints e
            WHERE e.status = 'circuit_open'
              AND e.deleted_at IS NULL
              AND e.circuit_open_until <= @now
              AND (e.probe_locked_until IS NULL OR e.probe_locked_until < now())
              AND EXISTS (
                  SELECT 1
                  FROM deliveries d_chk
                  WHERE d_chk.endpoint_id = e.id
                    AND (
                          (d_chk.status = 'pending'   AND d_chk.next_attempt_at <= @now)
                       OR (d_chk.status = 'in_flight' AND d_chk.locked_until    <  now() AND d_chk.attempt_count < @max_attempts)
                        )
              )
            ORDER BY e.circuit_open_until
            LIMIT @max_probes
            FOR NO KEY UPDATE OF e SKIP LOCKED
        ),
        picked_probes AS (
            SELECT picked.id, picked.endpoint_id, picked.previous_status
            FROM due_endpoints de
            CROSS JOIN LATERAL (
                SELECT d1.id, d1.endpoint_id, d1.status AS previous_status
                FROM deliveries d1
                WHERE d1.endpoint_id = de.id
                  AND (
                        (d1.status = 'pending'   AND d1.next_attempt_at <= @now)
                     OR (d1.status = 'in_flight' AND d1.locked_until    <  now() AND d1.attempt_count < @max_attempts)
                      )
                ORDER BY d1.next_attempt_at
                LIMIT 1
                FOR UPDATE OF d1 SKIP LOCKED
            ) picked
        ),
        locked_endpoints AS (
            UPDATE endpoints e
            SET probe_locked_until = now() + make_interval(secs => @lease_seconds)
            FROM picked_probes p
            WHERE e.id = p.endpoint_id
            RETURNING p.id AS delivery_id, p.previous_status
        )
        UPDATE deliveries d
        SET status        = 'in_flight',
            locked_by     = @worker_id,
            locked_until  = now() + make_interval(secs => @lease_seconds),
            attempt_count = d.attempt_count + 1
        FROM locked_endpoints le
        WHERE d.id = le.delivery_id
        RETURNING d.id, d.tenant_id, d.event_id, d.endpoint_id, d.attempt_count, d.locked_until, d.next_attempt_at, le.previous_status;
        """;

    public const string FailExpiredMaxAttemptSql = """
        WITH expired AS (
            SELECT d.id
            FROM deliveries d
            WHERE d.status = 'in_flight'
              AND d.locked_until < now()
              AND d.attempt_count >= @max_attempts
            ORDER BY d.locked_until
            LIMIT @batch
            FOR UPDATE OF d SKIP LOCKED
        )
        UPDATE deliveries d
        SET status          = 'failed',
            completed_at    = @now,
            next_attempt_at = NULL,
            locked_by       = NULL,
            locked_until    = NULL,
            last_error      = 'lease_expired_max_attempts'
        FROM expired
        WHERE d.id = expired.id;
        """;

    private readonly HookRelayDbContext _dbContext;
    private readonly EndpointSecretProtector _secretProtector;
    private readonly BackoffCalculator _backoffCalculator;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryClaimer> _logger;

    public DeliveryClaimer(
        HookRelayDbContext dbContext,
        EndpointSecretProtector secretProtector,
        BackoffCalculator backoffCalculator,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryClaimer> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(secretProtector);
        ArgumentNullException.ThrowIfNull(backoffCalculator);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _secretProtector = secretProtector;
        _backoffCalculator = backoffCalculator;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<bool> EnsureSchemaReadyAsync(CancellationToken cancellationToken = default)
    {
        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand(SchemaCheckSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    public Task<IReadOnlyList<ClaimedDelivery>> ClaimBatchAsync(
        string workerId,
        int batchSize,
        CancellationToken cancellationToken = default) =>
        ClaimBatchAsync(workerId, batchSize, inFlightByEndpoint: null, cancellationToken);

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimBatchAsync(
        string workerId,
        int batchSize,
        IReadOnlyDictionary<Guid, int>? inFlightByEndpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        using var claimActivity = HookRelayTelemetry.ActivitySource.StartActivity("claim", ActivityKind.Internal);
        claimActivity?.SetTag("hookrelay.claim.kind", "batch");
        claimActivity?.SetTag("hookrelay.claim.requested", batchSize);

        var options = _deliveryOptions.Value;
        var now = _timeProvider.GetUtcNow();
        var rows = await ClaimRowsAsync(
            workerId,
            batchSize,
            options.LeaseSeconds,
            options.MaxAttempts,
            now,
            inFlightByEndpoint,
            cancellationToken);

        claimActivity?.SetTag("hookrelay.claim.claimed", rows.Count);
        if (rows.Count == 0)
        {
            return [];
        }

        RecordClaimMetrics(rows, now);
        return await HydrateClaimedDeliveriesAsync(rows, isProbe: false, now, cancellationToken);
    }

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimProbesAsync(
        string workerId,
        int maxProbes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxProbes, 1);

        using var claimActivity = HookRelayTelemetry.ActivitySource.StartActivity("claim", ActivityKind.Internal);
        claimActivity?.SetTag("hookrelay.claim.kind", "probe");
        claimActivity?.SetTag("hookrelay.claim.requested", maxProbes);

        var options = _deliveryOptions.Value;
        var now = _timeProvider.GetUtcNow();
        var rows = await ClaimProbeRowsAsync(workerId, maxProbes, options.LeaseSeconds, options.MaxAttempts, now, cancellationToken);

        claimActivity?.SetTag("hookrelay.claim.claimed", rows.Count);
        if (rows.Count == 0)
        {
            return [];
        }

        RecordClaimMetrics(rows, now);
        return await HydrateClaimedDeliveriesAsync(rows, isProbe: true, now, cancellationToken);
    }

    public async Task<int> FailExpiredMaxAttemptDeliveriesAsync(
        int batchSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        var options = _deliveryOptions.Value;
        var now = _timeProvider.GetUtcNow();

        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand(FailExpiredMaxAttemptSql, connection);
        command.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = batchSize });
        command.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = options.MaxAttempts });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() });

        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected > 0)
        {
            HookRelayTelemetry.RecordDeliveriesFailed(affected);
            LogExpiredMaxAttemptDeliveriesFailed(_logger, affected, options.MaxAttempts);
        }

        return affected;
    }

    public async Task<bool> ReleaseUnstartedLeaseAsync(
        ClaimedDelivery delivery,
        string workerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var now = _timeProvider.GetUtcNow();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        await ClearProbeLockIfHeldAsync(delivery, cancellationToken);

        var updatedRows = await _dbContext.Deliveries
            .Where(d => d.Id == delivery.DeliveryId
                && d.LockedBy == workerId
                && d.Status == DeliveryStatus.InFlight
                && d.AttemptCount == delivery.AttemptCount)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, DeliveryStatus.Pending)
                    .SetProperty(d => d.AttemptCount, d => d.AttemptCount > 0 ? d.AttemptCount - 1 : 0)
                    .SetProperty(d => d.NextAttemptAt, now)
                    .SetProperty(d => d.LockedBy, (string?)null)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null),
                cancellationToken);

        if (updatedRows == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ReleaseTimedOutShutdownAttemptAsync(
        ClaimedDelivery delivery,
        string workerId,
        DateTimeOffset startedAt,
        int durationMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        var options = _deliveryOptions.Value;
        var now = _timeProvider.GetUtcNow();
        var exhausted = delivery.AttemptCount >= options.MaxAttempts;
        var nextStatus = exhausted ? DeliveryStatus.Failed : DeliveryStatus.Pending;
        DateTimeOffset? completedAt = exhausted ? now : null;
        DateTimeOffset? nextAttemptAt = exhausted
            ? null
            : _backoffCalculator.CalculateNextAttemptAt(delivery.AttemptCount, options);

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        await ClearProbeLockIfHeldAsync(delivery, cancellationToken);

        var updatedRows = await _dbContext.Deliveries
            .Where(d => d.Id == delivery.DeliveryId
                && d.LockedBy == workerId
                && d.Status == DeliveryStatus.InFlight
                && d.AttemptCount == delivery.AttemptCount)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(d => d.Status, nextStatus)
                    .SetProperty(d => d.CompletedAt, completedAt)
                    .SetProperty(d => d.NextAttemptAt, nextAttemptAt)
                    .SetProperty(d => d.LockedBy, (string?)null)
                    .SetProperty(d => d.LockedUntil, (DateTimeOffset?)null)
                    .SetProperty(d => d.LastStatusCode, (int?)null)
                    .SetProperty(d => d.LastError, "shutdown_timeout"),
                cancellationToken);

        if (updatedRows == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        _dbContext.DeliveryAttempts.Add(new DeliveryAttempt
        {
            Id = Guid.CreateVersion7(startedAt),
            DeliveryId = delivery.DeliveryId,
            AttemptNo = delivery.AttemptCount,
            StartedAt = startedAt.ToUniversalTime(),
            DurationMs = durationMs,
            StatusCode = null,
            Error = "shutdown_timeout",
            ResponseSnippet = null
        });

        await _dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (exhausted)
        {
            HookRelayTelemetry.RecordDeliveriesFailed(1);
        }

        return true;
    }

    private async Task ClearProbeLockIfHeldAsync(ClaimedDelivery delivery, CancellationToken cancellationToken)
    {
        // Maintain endpoints -> deliveries lock order across all writers to prevent 40P01 deadlocks.
        if (!delivery.ProbeLockedUntil.HasValue)
        {
            return;
        }

        var probeToken = delivery.ProbeLockedUntil.Value;
        await _dbContext.Endpoints
            .Where(e => e.Id == delivery.EndpointId
                && e.Status == EndpointStatus.CircuitOpen
                && e.ProbeLockedUntil == probeToken)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(e => e.ProbeLockedUntil, (DateTimeOffset?)null),
                cancellationToken);
    }

    internal async Task<IReadOnlyList<ClaimedDeliveryRow>> ClaimRowsAsync(
        string workerId,
        int batchSize,
        int leaseSeconds,
        int maxAttempts,
        DateTimeOffset now,
        IReadOnlyDictionary<Guid, int>? inFlightByEndpoint,
        CancellationToken cancellationToken)
    {
        Guid[] endpointIds;
        int[] counts;
        if (inFlightByEndpoint is null || inFlightByEndpoint.Count == 0)
        {
            endpointIds = [];
            counts = [];
        }
        else
        {
            endpointIds = new Guid[inFlightByEndpoint.Count];
            counts = new int[inFlightByEndpoint.Count];
            var index = 0;
            foreach (var kvp in inFlightByEndpoint)
            {
                endpointIds[index] = kvp.Key;
                counts[index] = kvp.Value;
                index++;
            }
        }

        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand(ClaimSql, connection);
        command.Parameters.Add(new NpgsqlParameter("batch", NpgsqlDbType.Integer) { Value = batchSize });
        command.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = workerId });
        command.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = (double)leaseSeconds });
        command.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = maxAttempts });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() });
        command.Parameters.Add(new NpgsqlParameter("in_flight_endpoint_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = endpointIds });
        command.Parameters.Add(new NpgsqlParameter("in_flight_counts", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = counts });

        return await ReadClaimedRowsAsync(command, cancellationToken);
    }

    internal async Task<IReadOnlyList<ClaimedDeliveryRow>> ClaimProbeRowsAsync(
        string workerId,
        int maxProbes,
        int leaseSeconds,
        int maxAttempts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

        await using var command = new NpgsqlCommand(ProbeClaimSql, connection);
        command.Parameters.Add(new NpgsqlParameter("max_probes", NpgsqlDbType.Integer) { Value = maxProbes });
        command.Parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = workerId });
        command.Parameters.Add(new NpgsqlParameter("lease_seconds", NpgsqlDbType.Double) { Value = (double)leaseSeconds });
        command.Parameters.Add(new NpgsqlParameter("max_attempts", NpgsqlDbType.Integer) { Value = maxAttempts });
        command.Parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() });

        return await ReadClaimedRowsAsync(command, cancellationToken);
    }

    private static void RecordClaimMetrics(IReadOnlyList<ClaimedDeliveryRow> rows, DateTimeOffset claimTime)
    {
        if (rows.Count == 0)
        {
            return;
        }

        HookRelayTelemetry.RecordClaimBatchSize(rows.Count);
        foreach (var row in rows)
        {
            // Expired in-flight reclaims retain their original next_attempt_at; record lag only for pending rows.
            if (row.ClaimedFromPending && row.NextAttemptAt.HasValue)
            {
                HookRelayTelemetry.RecordDeliveryLag(claimTime - row.NextAttemptAt.Value);
            }
        }
    }

    private static async Task<IReadOnlyList<ClaimedDeliveryRow>> ReadClaimedRowsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var rows = new List<ClaimedDeliveryRow>();
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var deliveryId = reader.GetGuid(0);
            var tenantId = reader.GetGuid(1);
            var eventId = reader.GetGuid(2);
            var endpointId = reader.GetGuid(3);
            var attemptCount = reader.GetInt32(4);
            var lockedUntil = reader.GetFieldValue<DateTimeOffset>(5);
            var nextAttemptAt = await reader.IsDBNullAsync(6, cancellationToken)
                ? (DateTimeOffset?)null
                : reader.GetFieldValue<DateTimeOffset>(6);
            var previousStatus = reader.GetString(7);

            rows.Add(new ClaimedDeliveryRow(
                deliveryId,
                tenantId,
                eventId,
                endpointId,
                attemptCount,
                lockedUntil,
                nextAttemptAt,
                string.Equals(previousStatus, "pending", StringComparison.Ordinal)));
        }

        return rows;
    }

    private async Task<IReadOnlyList<ClaimedDelivery>> HydrateClaimedDeliveriesAsync(
        IReadOnlyList<ClaimedDeliveryRow> rows,
        bool isProbe,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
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
                e.MaxConcurrency,
                e.SecretProtected,
                e.PreviousSecretProtected,
                e.PreviousSecretExpiresAt
            })
            .ToDictionaryAsync(e => e.Id, cancellationToken);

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
                secretError,
                ep.MaxConcurrency,
                isProbe ? row.LockedUntil : null));
        }

        return claimed;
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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Marked {FailedCount} expired in-flight deliveries as failed because attempt count reached MaxAttempts={MaxAttempts}")]
    private static partial void LogExpiredMaxAttemptDeliveriesFailed(
        ILogger logger,
        int failedCount,
        int maxAttempts);
}
