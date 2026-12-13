using HookRelay.Core.Entities;

namespace HookRelay.Infrastructure.Deliveries;

public sealed record ClaimedDeliveryRow(
    Guid DeliveryId,
    Guid TenantId,
    Guid EventId,
    Guid EndpointId,
    int AttemptCount,
    DateTimeOffset LockedUntil,
    DateTimeOffset? NextAttemptAt,
    bool ClaimedFromPending);

public sealed record ClaimedDelivery(
    Guid DeliveryId,
    Guid TenantId,
    Guid EventId,
    Guid EndpointId,
    int AttemptCount,
    Uri TargetUri,
    string EventType,
    string PayloadJson,
    DateTimeOffset EventCreatedAt,
    string? Traceparent,
    IReadOnlyList<string> SigningSecrets,
    string? PreparationError = null,
    int MaxConcurrency = WebhookEndpoint.DefaultMaxConcurrency,
    DateTimeOffset? ProbeLockedUntil = null)
{
    public bool IsProbe => ProbeLockedUntil.HasValue;
}
