using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Infrastructure.Services;

public sealed record DeliveryListFilter(
    Guid? EndpointId,
    Guid? EventId,
    DeliveryStatus? Status,
    DateTimeOffset? From,
    DateTimeOffset? To);

public sealed record DeliverySummaryItem(
    Guid Id,
    Guid EventId,
    Guid EndpointId,
    DeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    Guid? ReplayOf);

public sealed record DeliveryAttemptItem(
    int AttemptNo,
    DateTimeOffset StartedAt,
    int DurationMs,
    int? StatusCode,
    string? Error,
    string? ResponseSnippet);

public sealed record DeliveryDetailsItem(
    Guid Id,
    Guid EventId,
    Guid EndpointId,
    DeliveryStatus Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    Guid? ReplayOf,
    IReadOnlyList<DeliveryAttemptItem> Attempts);

public sealed class DeliveryQueryService
{
    private readonly HookRelayDbContext _dbContext;

    public DeliveryQueryService(HookRelayDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        _dbContext = dbContext;
    }

    public async Task<CursorPage<DeliverySummaryItem>> ListDeliveriesAsync(
        Guid tenantId,
        DeliveryListFilter filter,
        int limit,
        Guid? cursorId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var query = _dbContext.Deliveries
            .AsNoTracking()
            .Where(d => d.TenantId == tenantId);

        if (filter.EndpointId.HasValue)
        {
            var endpointId = filter.EndpointId.Value;
            query = query.Where(d => d.EndpointId == endpointId);
        }

        if (filter.EventId.HasValue)
        {
            var eventId = filter.EventId.Value;
            query = query.Where(d => d.EventId == eventId);
        }

        if (filter.Status.HasValue)
        {
            var status = filter.Status.Value;
            query = query.Where(d => d.Status == status);
        }

        if (filter.From.HasValue)
        {
            var fromUtc = filter.From.Value.ToUniversalTime();
            query = query.Where(d => d.CreatedAt >= fromUtc);
        }

        if (filter.To.HasValue)
        {
            var toUtc = filter.To.Value.ToUniversalTime();
            query = query.Where(d => d.CreatedAt <= toUtc);
        }

        if (cursorId.HasValue)
        {
            var cursor = cursorId.Value;
            query = query.Where(d => d.Id.CompareTo(cursor) < 0);
        }

        var rows = await query
            .OrderByDescending(d => d.Id)
            .Take(limit + 1)
            .Select(d => new DeliverySummaryItem(
                d.Id,
                d.EventId,
                d.EndpointId,
                d.Status,
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastStatusCode,
                d.LastError,
                d.CreatedAt,
                d.CompletedAt,
                d.ReplayOf))
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = CursorPagination.EncodeCursor(rows[^1].Id);
        }

        return new CursorPage<DeliverySummaryItem>(rows, nextCursor);
    }

    public async Task<DeliveryDetailsItem?> GetDeliveryAsync(
        Guid tenantId,
        Guid deliveryId,
        CancellationToken cancellationToken = default)
    {
        var delivery = await _dbContext.Deliveries
            .AsNoTracking()
            .Where(d => d.Id == deliveryId && d.TenantId == tenantId)
            .Select(d => new
            {
                d.Id,
                d.EventId,
                d.EndpointId,
                d.Status,
                d.AttemptCount,
                d.NextAttemptAt,
                d.LastStatusCode,
                d.LastError,
                d.CreatedAt,
                d.CompletedAt,
                d.ReplayOf
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (delivery is null)
        {
            return null;
        }

        var attempts = await _dbContext.DeliveryAttempts
            .AsNoTracking()
            .Where(a => a.DeliveryId == deliveryId)
            .OrderBy(a => a.AttemptNo)
            .Select(a => new DeliveryAttemptItem(
                a.AttemptNo,
                a.StartedAt,
                a.DurationMs,
                a.StatusCode,
                a.Error,
                a.ResponseSnippet))
            .ToListAsync(cancellationToken);

        return new DeliveryDetailsItem(
            delivery.Id,
            delivery.EventId,
            delivery.EndpointId,
            delivery.Status,
            delivery.AttemptCount,
            delivery.NextAttemptAt,
            delivery.LastStatusCode,
            delivery.LastError,
            delivery.CreatedAt,
            delivery.CompletedAt,
            delivery.ReplayOf,
            attempts);
    }
}

