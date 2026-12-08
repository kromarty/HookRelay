using HookRelay.Core.Entities;
using HookRelay.Infrastructure.Services;

namespace HookRelay.Api.Contracts;

public sealed record DeliverySummaryResponse(
    Guid Id,
    Guid EventId,
    Guid EndpointId,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    Guid? ReplayOf);

public sealed record DeliveryAttemptResponse(
    int AttemptNo,
    DateTimeOffset StartedAt,
    int DurationMs,
    int? StatusCode,
    string? Error,
    string? ResponseSnippet);

public sealed record DeliveryDetailsResponse(
    Guid Id,
    Guid EventId,
    Guid EndpointId,
    string Status,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    int? LastStatusCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    Guid? ReplayOf,
    IReadOnlyList<DeliveryAttemptResponse> Attempts);

public sealed record ReplayDeliveryResponse(
    Guid DeliveryId,
    Guid ReplayOf);

internal static class DeliveryContractMappings
{
    public static string FormatStatus(DeliveryStatus status) => status switch
    {
        DeliveryStatus.Pending => "pending",
        DeliveryStatus.InFlight => "in_flight",
        DeliveryStatus.Succeeded => "succeeded",
        DeliveryStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported delivery status.")
    };

    public static bool TryParseStatus(string? value, out DeliveryStatus status)
    {
        switch (value)
        {
            case "pending":
                status = DeliveryStatus.Pending;
                return true;
            case "in_flight":
                status = DeliveryStatus.InFlight;
                return true;
            case "succeeded":
                status = DeliveryStatus.Succeeded;
                return true;
            case "failed":
                status = DeliveryStatus.Failed;
                return true;
            default:
                status = default;
                return false;
        }
    }

    public static DeliverySummaryResponse ToSummaryResponse(DeliverySummaryItem item) =>
        new(
            item.Id,
            item.EventId,
            item.EndpointId,
            FormatStatus(item.Status),
            item.AttemptCount,
            item.NextAttemptAt?.ToUniversalTime(),
            item.LastStatusCode,
            item.LastError,
            item.CreatedAt.ToUniversalTime(),
            item.CompletedAt?.ToUniversalTime(),
            item.ReplayOf);

    public static DeliveryDetailsResponse ToDetailsResponse(DeliveryDetailsItem item) =>
        new(
            item.Id,
            item.EventId,
            item.EndpointId,
            FormatStatus(item.Status),
            item.AttemptCount,
            item.NextAttemptAt?.ToUniversalTime(),
            item.LastStatusCode,
            item.LastError,
            item.CreatedAt.ToUniversalTime(),
            item.CompletedAt?.ToUniversalTime(),
            item.ReplayOf,
            item.Attempts
                .Select(a => new DeliveryAttemptResponse(
                    a.AttemptNo,
                    a.StartedAt.ToUniversalTime(),
                    a.DurationMs,
                    a.StatusCode,
                    a.Error,
                    a.ResponseSnippet))
                .ToList());
}

