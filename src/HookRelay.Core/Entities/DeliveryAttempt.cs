namespace HookRelay.Core.Entities;

public sealed class DeliveryAttempt
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid DeliveryId { get; init; }

    public int AttemptNo { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public int DurationMs { get; init; }

    public int? StatusCode { get; init; }

    public string? Error { get; init; }

    public string? ResponseSnippet { get; init; }

    public Delivery? Delivery { get; init; }
}

