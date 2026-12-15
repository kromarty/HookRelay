using System.Diagnostics;
using System.Text.Json;
using HookRelay.Core.Entities;
using HookRelay.Core.Events;
using HookRelay.Core.Matching;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace HookRelay.Infrastructure.Services;

public sealed record IngestEventInput(
    string? EventType,
    JsonElement? Payload,
    string? IdempotencyKey,
    string? Traceparent);

public sealed record IngestEventResult(
    Guid EventId,
    int Deliveries,
    bool Replayed);

public enum IngestEventStatus
{
    Succeeded = 0,
    ValidationFailed = 1,
    PayloadTooLarge = 2
}

public sealed record IngestEventOutcome(
    IngestEventStatus Status,
    IngestEventResult? Result,
    ValidationFailure? Validation)
{
    public static IngestEventOutcome Success(IngestEventResult result) =>
        new(IngestEventStatus.Succeeded, result, null);

    public static IngestEventOutcome ValidationFailed(IReadOnlyDictionary<string, string[]> errors) =>
        new(IngestEventStatus.ValidationFailed, null, new ValidationFailure(errors));

    public static IngestEventOutcome PayloadTooLarge(IReadOnlyDictionary<string, string[]> errors) =>
        new(IngestEventStatus.PayloadTooLarge, null, new ValidationFailure(errors));
}

public sealed record EventListFilter(
    string? EventType,
    DateTimeOffset? From,
    DateTimeOffset? To);

public sealed record EventSummaryItem(
    Guid Id,
    string EventType,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    int DeliveriesCount);

public sealed record EventDeliverySummary(
    int Total,
    int Pending,
    int InFlight,
    int Succeeded,
    int Failed);

public sealed record EventDetailsItem(
    Guid Id,
    string EventType,
    string PayloadJson,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    EventDeliverySummary Deliveries);

public sealed partial class EventService
{
    private const string IdempotencyConstraintName = "ux_events_tenant_idempotency_key";

    private readonly HookRelayDbContext _dbContext;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EventService> _logger;

    public EventService(
        HookRelayDbContext dbContext,
        IOptions<DeliveryOptions> deliveryOptions,
        TimeProvider timeProvider,
        ILogger<EventService> logger)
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

    public async Task<IngestEventOutcome> IngestEventAsync(
        Guid tenantId,
        IngestEventInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        Activity? ingestActivity;
        if (Activity.Current is null
            && !string.IsNullOrWhiteSpace(input.Traceparent)
            && ActivityContext.TryParse(input.Traceparent.Trim(), null, out var parentContext))
        {
            ingestActivity = HookRelayTelemetry.ActivitySource.StartActivity("ingest", ActivityKind.Internal, parentContext);
        }
        else
        {
            ingestActivity = HookRelayTelemetry.ActivitySource.StartActivity("ingest", ActivityKind.Internal);
        }

        using var activityScope = ingestActivity;
        ingestActivity?.SetTag("hookrelay.event.type", input.EventType);

        var validation = EventValidator.Validate(
            input.EventType,
            input.Payload,
            input.IdempotencyKey,
            _deliveryOptions.Value.MaxPayloadBytes);

        if (!validation.IsValid)
        {
            var isTooLarge = validation.FailureKind == EventValidationFailureKind.PayloadTooLarge;
            ingestActivity?.SetTag(
                "hookrelay.ingest.status",
                isTooLarge ? "payload_too_large" : "validation_failed");
            return isTooLarge
                ? IngestEventOutcome.PayloadTooLarge(validation.Errors)
                : IngestEventOutcome.ValidationFailed(validation.Errors);
        }

        if (validation.NormalizedIdempotencyKey is not null)
        {
            var existingResult = await LoadExistingIdempotentResultAsync(
                tenantId,
                validation.NormalizedIdempotencyKey,
                cancellationToken);

            if (existingResult is not null)
            {
                HookRelayTelemetry.RecordEventIngested(replayed: true);
                ingestActivity?.SetTag("hookrelay.ingest.status", "replayed");
                ingestActivity?.SetTag("hookrelay.idempotent.replayed", true);
                ingestActivity?.SetTag("hookrelay.deliveries.count", existingResult.Deliveries);
                LogEventReplayed(_logger, existingResult.EventId, tenantId, existingResult.Deliveries);
                return IngestEventOutcome.Success(existingResult);
            }
        }

        var now = _timeProvider.GetUtcNow();
        var traceparent = NormalizeTraceparent(ingestActivity?.Id) ?? NormalizeTraceparent(input.Traceparent);

        var webhookEvent = new WebhookEvent
        {
            Id = Guid.CreateVersion7(now),
            TenantId = tenantId,
            EventType = input.EventType!,
            Payload = validation.NormalizedPayloadJson!,
            IdempotencyKey = validation.NormalizedIdempotencyKey,
            Traceparent = traceparent,
            CreatedAt = now
        };

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        _dbContext.Events.Add(webhookEvent);

        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (
            validation.NormalizedIdempotencyKey is not null
            && ex.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: IdempotencyConstraintName
            })
        {
            await transaction.RollbackAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            var replayed = await LoadExistingIdempotentResultAsync(
                tenantId,
                validation.NormalizedIdempotencyKey,
                cancellationToken);

            if (replayed is not null)
            {
                HookRelayTelemetry.RecordEventIngested(replayed: true);
                ingestActivity?.SetTag("hookrelay.ingest.status", "replayed");
                ingestActivity?.SetTag("hookrelay.idempotent.replayed", true);
                ingestActivity?.SetTag("hookrelay.deliveries.count", replayed.Deliveries);
                LogEventReplayed(_logger, replayed.EventId, tenantId, replayed.Deliveries);
                return IngestEventOutcome.Success(replayed);
            }

            throw;
        }

        // Acquire FOR KEY SHARE locks on active/circuit_open endpoints so concurrent DELETE/PATCH (FOR UPDATE)
        // cannot race with fan-out without blocking DeliveryResultWriter (FOR NO KEY UPDATE) on non-key columns.
        var candidateEndpoints = await _dbContext.Endpoints
            .FromSqlInterpolated(
                $"""
                SELECT *
                FROM endpoints
                WHERE tenant_id = {tenantId}
                  AND deleted_at IS NULL
                  AND status IN ('active', 'circuit_open')
                ORDER BY id
                FOR KEY SHARE
                """)
            .AsNoTracking()
            .Select(e => new { e.Id, e.EventTypes })
            .ToListAsync(cancellationToken);

        var deliveries = new List<Delivery>();
        foreach (var endpoint in candidateEndpoints)
        {
            if (EventTypeMatcher.MatchesAny(endpoint.EventTypes, webhookEvent.EventType))
            {
                deliveries.Add(new Delivery
                {
                    Id = Guid.CreateVersion7(now),
                    TenantId = tenantId,
                    EventId = webhookEvent.Id,
                    EndpointId = endpoint.Id,
                    Status = DeliveryStatus.Pending,
                    AttemptCount = 0,
                    NextAttemptAt = now,
                    CreatedAt = now
                });
            }
        }

        if (deliveries.Count > 0)
        {
            _dbContext.Deliveries.AddRange(deliveries);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        HookRelayTelemetry.RecordEventIngested(replayed: false);
        ingestActivity?.SetTag("hookrelay.ingest.status", "created");
        ingestActivity?.SetTag("hookrelay.idempotent.replayed", false);
        ingestActivity?.SetTag("hookrelay.deliveries.count", deliveries.Count);
        LogEventIngested(_logger, webhookEvent.Id, tenantId, webhookEvent.EventType, deliveries.Count);

        return IngestEventOutcome.Success(new IngestEventResult(webhookEvent.Id, deliveries.Count, Replayed: false));
    }

    public async Task<CursorPage<EventSummaryItem>> ListEventsAsync(
        Guid tenantId,
        EventListFilter filter,
        int limit,
        Guid? cursorId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var query = _dbContext.Events
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId);

        if (!string.IsNullOrWhiteSpace(filter.EventType))
        {
            query = query.Where(e => e.EventType == filter.EventType);
        }

        if (filter.From.HasValue)
        {
            var fromUtc = filter.From.Value.ToUniversalTime();
            query = query.Where(e => e.CreatedAt >= fromUtc);
        }

        if (filter.To.HasValue)
        {
            var toUtc = filter.To.Value.ToUniversalTime();
            query = query.Where(e => e.CreatedAt <= toUtc);
        }

        if (cursorId.HasValue)
        {
            var cursor = cursorId.Value;
            query = query.Where(e => e.Id.CompareTo(cursor) < 0);
        }

        var rows = await query
            .OrderByDescending(e => e.Id)
            .Take(limit + 1)
            .Select(e => new
            {
                e.Id,
                e.EventType,
                e.IdempotencyKey,
                e.CreatedAt
            })
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = CursorPagination.EncodeCursor(rows[^1].Id);
        }

        if (rows.Count == 0)
        {
            return new CursorPage<EventSummaryItem>([], null);
        }

        var eventIds = rows.Select(r => r.Id).ToArray();
        var deliveryCounts = await _dbContext.Deliveries
            .AsNoTracking()
            .Where(d => d.TenantId == tenantId && eventIds.Contains(d.EventId))
            .GroupBy(d => d.EventId)
            .Select(g => new { EventId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.EventId, x => x.Count, cancellationToken);

        var items = rows
            .Select(r => new EventSummaryItem(
                r.Id,
                r.EventType,
                r.IdempotencyKey,
                r.CreatedAt,
                deliveryCounts.GetValueOrDefault(r.Id, 0)))
            .ToList();

        return new CursorPage<EventSummaryItem>(items, nextCursor);
    }

    public async Task<EventDetailsItem?> GetEventAsync(
        Guid tenantId,
        Guid eventId,
        CancellationToken cancellationToken = default)
    {
        var ev = await _dbContext.Events
            .AsNoTracking()
            .Where(e => e.Id == eventId && e.TenantId == tenantId)
            .Select(e => new
            {
                e.Id,
                e.EventType,
                e.Payload,
                e.IdempotencyKey,
                e.CreatedAt
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (ev is null)
        {
            return null;
        }

        var groupedCounts = await _dbContext.Deliveries
            .AsNoTracking()
            .Where(d => d.TenantId == tenantId && d.EventId == eventId)
            .GroupBy(d => d.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var pending = 0;
        var inFlight = 0;
        var succeeded = 0;
        var failed = 0;

        foreach (var entry in groupedCounts)
        {
            switch (entry.Status)
            {
                case DeliveryStatus.Pending:
                    pending = entry.Count;
                    break;
                case DeliveryStatus.InFlight:
                    inFlight = entry.Count;
                    break;
                case DeliveryStatus.Succeeded:
                    succeeded = entry.Count;
                    break;
                case DeliveryStatus.Failed:
                    failed = entry.Count;
                    break;
            }
        }

        var total = pending + inFlight + succeeded + failed;

        return new EventDetailsItem(
            ev.Id,
            ev.EventType,
            ev.Payload,
            ev.IdempotencyKey,
            ev.CreatedAt,
            new EventDeliverySummary(total, pending, inFlight, succeeded, failed));
    }

    private async Task<IngestEventResult?> LoadExistingIdempotentResultAsync(
        Guid tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        var existing = await _dbContext.Events
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId && e.IdempotencyKey == idempotencyKey)
            .Select(e => new
            {
                e.Id,
                Deliveries = _dbContext.Deliveries.Count(
                    d => d.TenantId == tenantId && d.EventId == e.Id && d.ReplayOf == null)
            })
            .FirstOrDefaultAsync(cancellationToken);

        return existing is null
            ? null
            : new IngestEventResult(existing.Id, existing.Deliveries, Replayed: true);
    }

    private static string? NormalizeTraceparent(string? traceparent)
    {
        if (string.IsNullOrWhiteSpace(traceparent))
        {
            return null;
        }

        var trimmed = traceparent.Trim();
        return trimmed.Length <= 128 && ActivityContext.TryParse(trimmed, null, out _)
            ? trimmed
            : null;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Ingested event {EventId} for tenant {TenantId} with type {EventType} and {DeliveriesCount} deliveries")]
    private static partial void LogEventIngested(
        ILogger logger,
        Guid eventId,
        Guid tenantId,
        string eventType,
        int deliveriesCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Replayed idempotent event {EventId} for tenant {TenantId} with {DeliveriesCount} deliveries")]
    private static partial void LogEventReplayed(
        ILogger logger,
        Guid eventId,
        Guid tenantId,
        int deliveriesCount);
}
