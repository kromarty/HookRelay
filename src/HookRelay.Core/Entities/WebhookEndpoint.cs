namespace HookRelay.Core.Entities;

public sealed class WebhookEndpoint
{
    public const int DefaultMaxConcurrency = 8;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid TenantId { get; init; }

    public required Uri TargetUri { get; set; }

    public string Url
    {
        get => TargetUri.OriginalString;
        set => TargetUri = new Uri(value, UriKind.Absolute);
    }

    public string? Description { get; set; }

    public IReadOnlyList<string> EventTypes { get; set; } = [];

    public required string SecretProtected { get; set; }

    public string? PreviousSecretProtected { get; set; }

    public DateTimeOffset? PreviousSecretExpiresAt { get; set; }

    public EndpointStatus Status { get; set; } = EndpointStatus.Active;

    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    public int ConsecutiveFailures { get; set; }

    public DateTimeOffset? CircuitOpenUntil { get; set; }

    public int CircuitTrips { get; set; }

    public DateTimeOffset? ProbeLockedUntil { get; set; }

    public string? DisabledReason { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }

    public Tenant? Tenant { get; init; }
}

