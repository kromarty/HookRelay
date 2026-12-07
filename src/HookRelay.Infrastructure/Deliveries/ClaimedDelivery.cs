namespace HookRelay.Infrastructure.Deliveries;

public sealed record ClaimedDeliveryRow(
    Guid DeliveryId,
    Guid TenantId,
    Guid EventId,
    Guid EndpointId,
    int AttemptCount);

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
    string? PreparationError = null);
