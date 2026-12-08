using HookRelay.Core.Options;

namespace HookRelay.Core.Delivery;

public static class RetryAfterPolicy
{
    public static DateTimeOffset ApplyRetryAfter(
        DateTimeOffset now,
        DateTimeOffset backoffNextAttemptAt,
        int? statusCode,
        TimeSpan? retryAfterDelay,
        DeliveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (statusCode is not (429 or 503) ||
            !retryAfterDelay.HasValue ||
            retryAfterDelay.Value <= TimeSpan.Zero)
        {
            return backoffNextAttemptAt;
        }

        var cap = TimeSpan.FromSeconds(options.BackoffCapSeconds);
        var cappedDelay = retryAfterDelay.Value > cap ? cap : retryAfterDelay.Value;
        var retryAfterAt = now.ToUniversalTime() + cappedDelay;

        return retryAfterAt > backoffNextAttemptAt
            ? retryAfterAt
            : backoffNextAttemptAt;
    }
}

