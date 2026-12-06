using System.Text.Json;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Contracts;

public sealed record IngestEventRequest(
    string? EventType,
    JsonElement? Payload);

public sealed record IngestEventResponse(
    Guid EventId,
    int Deliveries);

public sealed record EventSummaryResponse(
    Guid Id,
    string EventType,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    int DeliveriesCount);

public sealed record EventDeliverySummaryResponse(
    int Total,
    int Pending,
    int InFlight,
    int Succeeded,
    int Failed);

public sealed record EventDetailsResponse(
    Guid Id,
    string EventType,
    JsonElement Payload,
    string? IdempotencyKey,
    DateTimeOffset CreatedAt,
    EventDeliverySummaryResponse Deliveries);

internal static class EventContractMappings
{
    public static IngestEventResponse ToIngestResponse(IngestEventResult result) =>
        new(result.EventId, result.Deliveries);

    public static EventSummaryResponse ToSummaryResponse(EventSummaryItem item) =>
        new(item.Id, item.EventType, item.IdempotencyKey, item.CreatedAt, item.DeliveriesCount);

    public static EventDetailsResponse ToDetailsResponse(EventDetailsItem item)
    {
        using var document = JsonDocument.Parse(item.PayloadJson);
        return new EventDetailsResponse(
            item.Id,
            item.EventType,
            document.RootElement.Clone(),
            item.IdempotencyKey,
            item.CreatedAt,
            new EventDeliverySummaryResponse(
                item.Deliveries.Total,
                item.Deliveries.Pending,
                item.Deliveries.InFlight,
                item.Deliveries.Succeeded,
                item.Deliveries.Failed));
    }
}

