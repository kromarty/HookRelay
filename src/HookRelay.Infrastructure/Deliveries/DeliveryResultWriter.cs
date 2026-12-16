using HookRelay.Core.Delivery;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HookRelay.Infrastructure.Deliveries;

public enum DeliveryWriteStatus
{
    Recorded = 0,
    LeaseLost = 1
}

public sealed partial class DeliveryResultWriter
{
    // A success on a pristine active endpoint leaves the circuit state unchanged, so the endpoint row needs no lock.
    // The endpoint predicate must match exactly the state CircuitBreakerPolicy would write for that success.
    // 0 affected rows means "not eligible or lease lost"; the locked path then decides which.
    public const string RecordSuccessWithoutEndpointLockSql = """
        WITH recorded AS (
            UPDATE deliveries d
            SET status           = 'succeeded',
                completed_at     = @now,
                next_attempt_at  = NULL,
                locked_by        = NULL,
                locked_until     = NULL,
                last_status_code = @status_code,
                last_error       = NULL
            FROM endpoints e
            WHERE d.id = @delivery_id
              AND d.locked_by = @worker_id
              AND d.status = 'in_flight'
              AND d.attempt_count = @attempt_count
              AND e.id = d.endpoint_id
              AND e.deleted_at IS NULL
              AND e.status = 'active'
              AND e.consecutive_failures = 0
              AND e.circuit_trips = 0
              AND e.circuit_open_until IS NULL
              AND e.probe_locked_until IS NULL
              AND e.disabled_reason IS NULL
            RETURNING d.id
        )
        INSERT INTO delivery_attempts
            (id, delivery_id, attempt_no, started_at, duration_ms, status_code, error, response_snippet)
        SELECT @attempt_id, recorded.id, @attempt_count, @started_at, @duration_ms, @status_code, @error, @response_snippet
        FROM recorded;
        """;

    private readonly HookRelayDbContext _dbContext;
    private readonly BackoffCalculator _backoffCalculator;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly IOptions<CircuitOptions> _circuitOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryResultWriter> _logger;

    public DeliveryResultWriter(
        HookRelayDbContext dbContext,
        BackoffCalculator backoffCalculator,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<CircuitOptions> circuitOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryResultWriter> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(backoffCalculator);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(circuitOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _backoffCalculator = backoffCalculator;
        _deliveryOptions = deliveryOptions;
        _circuitOptions = circuitOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<DeliveryWriteStatus> WriteResultAsync(
        ClaimedDelivery delivery,
        string workerId,
        DeliveryAttemptResult attemptResult,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(attemptResult);

        var deliveryOptions = _deliveryOptions.Value;
        var circuitOptions = _circuitOptions.Value;
        var now = _timeProvider.GetUtcNow();
        var isSuccess = attemptResult.Outcome == DeliveryOutcomeKind.Success;

        if (isSuccess
            && delivery.ProbeLockedUntil is null
            && await TryRecordSuccessWithoutEndpointLockAsync(delivery, workerId, attemptResult, now, cancellationToken))
        {
            return DeliveryWriteStatus.Recorded;
        }

        DeliveryStatus nextStatus;
        DateTimeOffset? completedAt;
        DateTimeOffset? nextAttemptAt;
        string? lastError;

        if (isSuccess)
        {
            nextStatus = DeliveryStatus.Succeeded;
            completedAt = now;
            nextAttemptAt = null;
            lastError = null;
        }
        else
        {
            lastError = WebhookSender.TruncateError(
                attemptResult.Error
                ?? (attemptResult.StatusCode.HasValue
                    ? $"HTTP {attemptResult.StatusCode.Value}"
                    : "Delivery failed."));

            if (delivery.AttemptCount >= deliveryOptions.MaxAttempts)
            {
                nextStatus = DeliveryStatus.Failed;
                completedAt = now;
                nextAttemptAt = null;
            }
            else
            {
                nextStatus = DeliveryStatus.Pending;
                completedAt = null;
                var backoffNextAttemptAt = _backoffCalculator.CalculateNextAttemptAt(
                    delivery.AttemptCount,
                    deliveryOptions);
                nextAttemptAt = RetryAfterPolicy.ApplyRetryAfter(
                    now,
                    backoffNextAttemptAt,
                    attemptResult.StatusCode,
                    attemptResult.RetryAfterDelay,
                    deliveryOptions);
            }
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Lock endpoints with FOR NO KEY UPDATE before deliveries so updates to circuit state
        // remain serialized with DELETE/PATCH (FOR UPDATE) without blocking concurrent fan-out (FOR KEY SHARE).
        var endpointSnapshot = await _dbContext.Endpoints
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM endpoints
                WHERE id = {delivery.EndpointId}
                  AND deleted_at IS NULL
                FOR NO KEY UPDATE
                """)
            .AsNoTracking()
            .Select(e => new CircuitBreakerSnapshot(
                e.Status,
                e.ConsecutiveFailures,
                e.CircuitOpenUntil,
                e.CircuitTrips,
                e.ProbeLockedUntil,
                e.DisabledReason))
            .SingleOrDefaultAsync(cancellationToken);

        if (endpointSnapshot is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            HookRelayTelemetry.RecordLeaseLost();
            LogLeaseLost(_logger, delivery.DeliveryId, workerId, delivery.AttemptCount);
            return DeliveryWriteStatus.LeaseLost;
        }

        var isActiveProbe = delivery.ProbeLockedUntil.HasValue
            && endpointSnapshot.Status == EndpointStatus.CircuitOpen
            && endpointSnapshot.ProbeLockedUntil == delivery.ProbeLockedUntil.Value;

        var transition = CircuitBreakerPolicy.Evaluate(
            endpointSnapshot,
            isSuccess,
            attemptResult.StatusCode,
            isActiveProbe,
            now,
            circuitOptions);

        var endpointStateChanged =
            transition.Status != endpointSnapshot.Status
            || transition.ConsecutiveFailures != endpointSnapshot.ConsecutiveFailures
            || transition.CircuitOpenUntil != endpointSnapshot.CircuitOpenUntil
            || transition.CircuitTrips != endpointSnapshot.CircuitTrips
            || transition.ProbeLockedUntil != endpointSnapshot.ProbeLockedUntil
            || !string.Equals(transition.DisabledReason, endpointSnapshot.DisabledReason, StringComparison.Ordinal);

        if (endpointStateChanged)
        {
            var updatedEndpoints = await _dbContext.Endpoints
                .Where(e => e.Id == delivery.EndpointId && e.DeletedAt == null)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(e => e.Status, transition.Status)
                        .SetProperty(e => e.ConsecutiveFailures, transition.ConsecutiveFailures)
                        .SetProperty(e => e.CircuitOpenUntil, transition.CircuitOpenUntil)
                        .SetProperty(e => e.CircuitTrips, transition.CircuitTrips)
                        .SetProperty(e => e.ProbeLockedUntil, transition.ProbeLockedUntil)
                        .SetProperty(e => e.DisabledReason, transition.DisabledReason)
                        .SetProperty(e => e.UpdatedAt, now),
                    cancellationToken);

            if (updatedEndpoints == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
                HookRelayTelemetry.RecordLeaseLost();
                LogLeaseLost(_logger, delivery.DeliveryId, workerId, delivery.AttemptCount);
                return DeliveryWriteStatus.LeaseLost;
            }
        }

        // Fencing check includes AttemptCount so a stalled task on the same worker cannot overwrite a reclaimed attempt.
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
                    .SetProperty(d => d.LastStatusCode, attemptResult.StatusCode)
                    .SetProperty(d => d.LastError, lastError),
                cancellationToken);

        if (updatedRows == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            HookRelayTelemetry.RecordLeaseLost();
            LogLeaseLost(_logger, delivery.DeliveryId, workerId, delivery.AttemptCount);
            return DeliveryWriteStatus.LeaseLost;
        }

        var attempt = new DeliveryAttempt
        {
            Id = Guid.CreateVersion7(attemptResult.StartedAt),
            DeliveryId = delivery.DeliveryId,
            AttemptNo = delivery.AttemptCount,
            StartedAt = attemptResult.StartedAt.ToUniversalTime(),
            DurationMs = attemptResult.DurationMs,
            StatusCode = attemptResult.StatusCode,
            Error = WebhookSender.TruncateError(attemptResult.Error),
            ResponseSnippet = attemptResult.ResponseSnippet
        };

        _dbContext.DeliveryAttempts.Add(attempt);
        await _dbContext.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        if (transition.CircuitOpened)
        {
            HookRelayTelemetry.RecordCircuitOpened();
            LogCircuitOpened(
                _logger,
                delivery.EndpointId,
                transition.CircuitTrips,
                transition.CircuitOpenUntil!.Value);
        }

        if (transition.EndpointDisabled)
        {
            LogEndpointAutoDisabled(
                _logger,
                delivery.EndpointId,
                transition.DisabledReason ?? "unknown");
        }

        if (nextStatus == DeliveryStatus.Failed)
        {
            HookRelayTelemetry.RecordDeliveriesFailed(1);
            LogDeliveryMovedToDeadLetter(_logger, delivery.DeliveryId, delivery.EndpointId, delivery.AttemptCount);
        }

        return DeliveryWriteStatus.Recorded;
    }

    private async Task<bool> TryRecordSuccessWithoutEndpointLockAsync(
        ClaimedDelivery delivery,
        string workerId,
        DeliveryAttemptResult attemptResult,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await _dbContext.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            var connection = (NpgsqlConnection)_dbContext.Database.GetDbConnection();

            // A single statement is its own transaction: the delivery update and the attempt insert commit atomically.
            await using var command = new NpgsqlCommand(RecordSuccessWithoutEndpointLockSql, connection);
            var parameters = command.Parameters;
            parameters.Add(new NpgsqlParameter("now", NpgsqlDbType.TimestampTz) { Value = now.ToUniversalTime() });
            parameters.Add(new NpgsqlParameter("delivery_id", NpgsqlDbType.Uuid) { Value = delivery.DeliveryId });
            parameters.Add(new NpgsqlParameter("worker_id", NpgsqlDbType.Text) { Value = workerId });
            parameters.Add(new NpgsqlParameter("attempt_count", NpgsqlDbType.Integer) { Value = delivery.AttemptCount });
            parameters.Add(new NpgsqlParameter("attempt_id", NpgsqlDbType.Uuid)
            {
                Value = Guid.CreateVersion7(attemptResult.StartedAt)
            });
            parameters.Add(new NpgsqlParameter("started_at", NpgsqlDbType.TimestampTz)
            {
                Value = attemptResult.StartedAt.ToUniversalTime()
            });
            parameters.Add(new NpgsqlParameter("duration_ms", NpgsqlDbType.Integer) { Value = attemptResult.DurationMs });
            parameters.Add(new NpgsqlParameter("status_code", NpgsqlDbType.Integer)
            {
                Value = (object?)attemptResult.StatusCode ?? DBNull.Value
            });
            parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text)
            {
                Value = (object?)WebhookSender.TruncateError(attemptResult.Error) ?? DBNull.Value
            });
            parameters.Add(new NpgsqlParameter("response_snippet", NpgsqlDbType.Text)
            {
                Value = (object?)attemptResult.ResponseSnippet ?? DBNull.Value
            });

            return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        }
        finally
        {
            await _dbContext.Database.CloseConnectionAsync();
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Lost lease for delivery {DeliveryId} held by worker {WorkerId} on attempt {AttemptCount}; discarding result")]
    private static partial void LogLeaseLost(
        ILogger logger,
        Guid deliveryId,
        string workerId,
        int attemptCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Delivery {DeliveryId} for endpoint {EndpointId} exhausted {AttemptCount} attempts and moved to failed")]
    private static partial void LogDeliveryMovedToDeadLetter(
        ILogger logger,
        Guid deliveryId,
        Guid endpointId,
        int attemptCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Circuit opened for endpoint {EndpointId} (trips={CircuitTrips}, openUntil={CircuitOpenUntil})")]
    private static partial void LogCircuitOpened(
        ILogger logger,
        Guid endpointId,
        int circuitTrips,
        DateTimeOffset circuitOpenUntil);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Endpoint {EndpointId} automatically disabled with reason {DisabledReason}")]
    private static partial void LogEndpointAutoDisabled(
        ILogger logger,
        Guid endpointId,
        string disabledReason);
}
