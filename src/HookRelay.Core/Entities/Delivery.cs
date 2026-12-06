namespace HookRelay.Core.Entities;

public sealed class Delivery
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public Guid EventId { get; init; }

    public Guid EndpointId { get; init; }

    public DeliveryStatus Status { get; set; } = DeliveryStatus.Pending;

    public int AttemptCount { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public string? LockedBy { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public int? LastStatusCode { get; set; }

    public string? LastError { get; set; }

    public Guid? ReplayOf { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Tenant? Tenant { get; init; }

    public WebhookEvent? Event { get; init; }

    public WebhookEndpoint? Endpoint { get; init; }

    public ICollection<DeliveryAttempt> Attempts { get; } = new List<DeliveryAttempt>();
}

