using HookRelay.Core.Delivery;
using HookRelay.Core.Options;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class RetryAfterPolicyTests
{
    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public void ApplyRetryAfter_DelayExceedsBackoff_UsesRetryAfterUpToCap(int statusCode)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var backoffAt = now.AddSeconds(5);
        var options = new DeliveryOptions { BackoffCapSeconds = 120 };

        var effective = RetryAfterPolicy.ApplyRetryAfter(now, backoffAt, statusCode, TimeSpan.FromSeconds(45), options);
        effective.ShouldBe(now.AddSeconds(45));

        var capped = RetryAfterPolicy.ApplyRetryAfter(now, backoffAt, statusCode, TimeSpan.FromSeconds(600), options);
        capped.ShouldBe(now.AddSeconds(120));
    }

    [Fact]
    public void ApplyRetryAfter_BackoffLargerThanRetryAfter_KeepsBackoff()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var backoffAt = now.AddSeconds(60);
        var options = new DeliveryOptions { BackoffCapSeconds = 3600 };

        var effective = RetryAfterPolicy.ApplyRetryAfter(now, backoffAt, 429, TimeSpan.FromSeconds(10), options);

        effective.ShouldBe(backoffAt);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(null)]
    public void ApplyRetryAfter_NonRetryAfterStatus_IgnoresHeaderDelay(int? statusCode)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var backoffAt = now.AddSeconds(5);
        var options = new DeliveryOptions { BackoffCapSeconds = 3600 };

        var effective = RetryAfterPolicy.ApplyRetryAfter(now, backoffAt, statusCode, TimeSpan.FromSeconds(100), options);

        effective.ShouldBe(backoffAt);
    }
}

