namespace HookRelay.Core.Entities;

public sealed class WebhookEvent
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public required string EventType { get; init; }

    public required string Payload { get; init; }

    public string? IdempotencyKey { get; init; }

    public string? Traceparent { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public Tenant? Tenant { get; init; }
}

