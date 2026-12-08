namespace HookRelay.Infrastructure.Deliveries;

public enum DeliveryOutcomeKind
{
    Success = 0,
    HttpError = 1,
    Timeout = 2,
    Network = 3,
    InternalError = 4,
    Blocked = 5
}

public sealed record DeliveryAttemptResult(
    DeliveryOutcomeKind Outcome,
    DateTimeOffset StartedAt,
    int DurationMs,
    int? StatusCode,
    string? Error,
    string? ResponseSnippet,
    TimeSpan? RetryAfterDelay = null);
