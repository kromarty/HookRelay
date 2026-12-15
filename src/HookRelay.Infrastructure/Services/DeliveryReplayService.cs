using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HookRelay.Infrastructure.Services;

public enum ReplayOutcomeStatus
{
    Succeeded = 0,
    NotFound = 1,
    EndpointDisabled = 2,
    DeliveryNotCompleted = 3,
    TooManyDeliveries = 4
}

public sealed record ReplayDeliveryResult(
    ReplayOutcomeStatus Status,
    Guid? DeliveryId = null,
    Guid? ReplayOf = null);

public sealed record BulkReplayResult(
    ReplayOutcomeStatus Status,
    int Replayed = 0,
    int? MaxAllowed = null);

public sealed partial class DeliveryReplayService
{
    private readonly HookRelayDbContext _dbContext;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryReplayService> _logger;

    public DeliveryReplayService(
        HookRelayDbContext dbContext,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryReplayService> logger)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _dbContext = dbContext;
        _deliveryOptions = deliveryOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<ReplayDeliveryResult> ReplayDeliveryAsync(
        Guid tenantId,
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        var endpointId = await _dbContext.Deliveries
            .AsNoTracking()
            .Where(d => d.Id == deliveryId && d.TenantId == tenantId)
            .Select(d => (Guid?)d.EndpointId)
            .FirstOrDefaultAsync(cancellationToken);

        if (!endpointId.HasValue)
        {
            return new ReplayDeliveryResult(ReplayOutcomeStatus.NotFound);
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Lock endpoints FOR KEY SHARE and deliveries FOR SHARE so concurrent DELETE/PATCH (FOR UPDATE) or Retention cannot race.
        var endpoint = await _dbContext.Endpoints
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM endpoints
                WHERE id = {endpointId.Value}
                  AND tenant_id = {tenantId}
                FOR KEY SHARE
                """)
            .AsNoTracking()
            .Select(e => new { e.Id, e.Status, e.DeletedAt })
            .FirstOrDefaultAsync(cancellationToken);

        if (endpoint is null || endpoint.DeletedAt.HasValue)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ReplayDeliveryResult(ReplayOutcomeStatus.NotFound);
        }

        if (endpoint.Status == EndpointStatus.Disabled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ReplayDeliveryResult(ReplayOutcomeStatus.EndpointDisabled);
        }

        var delivery = await _dbContext.Deliveries
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM deliveries
                WHERE id = {deliveryId}
                  AND tenant_id = {tenantId}
                  AND endpoint_id = {endpointId.Value}
                FOR SHARE
                """)
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.EventId,
                d.EndpointId,
                d.Status
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (delivery is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ReplayDeliveryResult(ReplayOutcomeStatus.NotFound);
        }

        if (delivery.Status is not (DeliveryStatus.Succeeded or DeliveryStatus.Failed))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new ReplayDeliveryResult(ReplayOutcomeStatus.DeliveryNotCompleted);
        }

        var now = _timeProvider.GetUtcNow();
        var replayedDelivery = new Delivery
        {
            Id = Guid.CreateVersion7(now),
            TenantId = tenantId,
            EventId = delivery.EventId,
            EndpointId = delivery.EndpointId,
            Status = DeliveryStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = now,
            ReplayOf = delivery.Id,
            CreatedAt = now
        };

        _dbContext.Deliveries.Add(replayedDelivery);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            _dbContext.ChangeTracker.Clear();
            await transaction.RollbackAsync(cancellationToken);
            return new ReplayDeliveryResult(ReplayOutcomeStatus.NotFound);
        }

        await transaction.CommitAsync(cancellationToken);

        LogDeliveryReplayed(_logger, replayedDelivery.Id, delivery.Id, tenantId);

        return new ReplayDeliveryResult(
            ReplayOutcomeStatus.Succeeded,
            replayedDelivery.Id,
            delivery.Id);
    }

    public async Task<BulkReplayResult> ReplayFailedForEndpointAsync(
        Guid tenantId,
        Guid endpointId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        var endpoint = await _dbContext.Endpoints
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM endpoints
                WHERE id = {endpointId}
                  AND tenant_id = {tenantId}
                FOR KEY SHARE
                """)
            .AsNoTracking()
            .Select(e => new { e.Id, e.Status, e.DeletedAt })
            .FirstOrDefaultAsync(cancellationToken);

        if (endpoint is null || endpoint.DeletedAt.HasValue)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BulkReplayResult(ReplayOutcomeStatus.NotFound);
        }

        if (endpoint.Status == EndpointStatus.Disabled)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BulkReplayResult(ReplayOutcomeStatus.EndpointDisabled);
        }

        var maxCount = _deliveryOptions.Value.MaxBulkReplayCount;
        var fetchLimit = maxCount + 1;
        DateTimeOffset? fromUtc = from?.ToUniversalTime();
        DateTimeOffset? toUtc = to?.ToUniversalTime();

        var lockedQuery = (fromUtc, toUtc) switch
        {
            (null, null) => _dbContext.Deliveries.FromSqlInterpolated(
                $"""
                SELECT *
                FROM deliveries
                WHERE tenant_id = {tenantId}
                  AND endpoint_id = {endpointId}
                  AND status = 'failed'
                ORDER BY id
                LIMIT {fetchLimit}
                FOR SHARE
                """),
            (not null, null) => _dbContext.Deliveries.FromSqlInterpolated(
                $"""
                SELECT *
                FROM deliveries
                WHERE tenant_id = {tenantId}
                  AND endpoint_id = {endpointId}
                  AND status = 'failed'
                  AND created_at >= {fromUtc.Value}
                ORDER BY id
                LIMIT {fetchLimit}
                FOR SHARE
                """),
            (null, not null) => _dbContext.Deliveries.FromSqlInterpolated(
                $"""
                SELECT *
                FROM deliveries
                WHERE tenant_id = {tenantId}
                  AND endpoint_id = {endpointId}
                  AND status = 'failed'
                  AND created_at <= {toUtc.Value}
                ORDER BY id
                LIMIT {fetchLimit}
                FOR SHARE
                """),
            (not null, not null) => _dbContext.Deliveries.FromSqlInterpolated(
                $"""
                SELECT *
                FROM deliveries
                WHERE tenant_id = {tenantId}
                  AND endpoint_id = {endpointId}
                  AND status = 'failed'
                  AND created_at >= {fromUtc.Value}
                  AND created_at <= {toUtc.Value}
                ORDER BY id
                LIMIT {fetchLimit}
                FOR SHARE
                """)
        };

        var failedDeliveries = await lockedQuery
            .AsNoTracking()
            .Select(d => new { d.Id, d.EventId })
            .ToListAsync(cancellationToken);

        if (failedDeliveries.Count > maxCount)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new BulkReplayResult(ReplayOutcomeStatus.TooManyDeliveries, 0, maxCount);
        }

        if (failedDeliveries.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new BulkReplayResult(ReplayOutcomeStatus.Succeeded, 0);
        }

        var now = _timeProvider.GetUtcNow();
        var replayed = new List<Delivery>(failedDeliveries.Count);
        foreach (var failed in failedDeliveries)
        {
            replayed.Add(new Delivery
            {
                Id = Guid.CreateVersion7(now),
                TenantId = tenantId,
                EventId = failed.EventId,
                EndpointId = endpointId,
                Status = DeliveryStatus.Pending,
                AttemptCount = 0,
                NextAttemptAt = now,
                ReplayOf = failed.Id,
                CreatedAt = now
            });
        }

        _dbContext.Deliveries.AddRange(replayed);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            _dbContext.ChangeTracker.Clear();
            await transaction.RollbackAsync(cancellationToken);
            return new BulkReplayResult(ReplayOutcomeStatus.NotFound);
        }

        await transaction.CommitAsync(cancellationToken);

        LogBulkReplayCompleted(_logger, endpointId, tenantId, replayed.Count);

        return new BulkReplayResult(ReplayOutcomeStatus.Succeeded, replayed.Count);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Created replay delivery {DeliveryId} for original delivery {OriginalDeliveryId} (tenant {TenantId})")]
    private static partial void LogDeliveryReplayed(
        ILogger logger,
        Guid deliveryId,
        Guid originalDeliveryId,
        Guid tenantId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Replayed {ReplayedCount} failed deliveries for endpoint {EndpointId} (tenant {TenantId})")]
    private static partial void LogBulkReplayCompleted(
        ILogger logger,
        Guid endpointId,
        Guid tenantId,
        int replayedCount);
}

