using HookRelay.Core.Delivery;
using HookRelay.Core.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class BackoffCalculatorTests
{
    private sealed class FixedRandomSource(double value) : IRandomSource
    {
        public double NextDouble() => value;
    }

    [Theory]
    [InlineData(1, 5.0)]
    [InlineData(2, 15.0)]
    [InlineData(3, 45.0)]
    [InlineData(4, 135.0)]
    [InlineData(8, 3600.0)]
    public void CalculateDelay_WithMidpointRandom_AppliesExponentialFormulaAndCap(int attempt, double expectedSeconds)
    {
        var calculator = new BackoffCalculator(new FakeTimeProvider(), new FixedRandomSource(0.5));
        var options = new DeliveryOptions();

        var delay = calculator.CalculateDelay(attempt, options);

        delay.TotalSeconds.ShouldBe(expectedSeconds, 1e-6);
    }

    [Theory]
    [InlineData(0.0, 4.0)]
    [InlineData(0.5, 5.0)]
    [InlineData(1.0, 6.0)]
    public void CalculateDelay_JitterBounds_RespectsPlusMinusTwentyPercent(double randomSample, double expectedSeconds)
    {
        var calculator = new BackoffCalculator(new FakeTimeProvider(), new FixedRandomSource(randomSample));
        var options = new DeliveryOptions
        {
            BackoffBaseSeconds = 5.0,
            BackoffFactor = 3.0,
            BackoffCapSeconds = 3600.0,
            BackoffJitter = 0.2
        };

        var delay = calculator.CalculateDelay(1, options);

        delay.TotalSeconds.ShouldBe(expectedSeconds, 1e-6);
    }

    [Fact]
    public void CalculateDelay_LargeAttemptNumber_CapsWithoutOverflow()
    {
        var calculator = new BackoffCalculator(new FakeTimeProvider(), new FixedRandomSource(1.0));
        var options = new DeliveryOptions
        {
            BackoffBaseSeconds = 5.0,
            BackoffFactor = 3.0,
            BackoffCapSeconds = 60.0,
            BackoffJitter = 0.2
        };

        var delay = calculator.CalculateDelay(1000, options);

        delay.TotalSeconds.ShouldBe(72.0, 1e-6);
    }

    [Fact]
    public void CalculateNextAttemptAt_UsesInjectedTimeProvider()
    {
        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(now);
        var calculator = new BackoffCalculator(timeProvider, new FixedRandomSource(0.5));
        var options = new DeliveryOptions
        {
            BackoffBaseSeconds = 0.2,
            BackoffFactor = 2.0,
            BackoffCapSeconds = 10.0,
            BackoffJitter = 0.0
        };

        var nextAttemptAt = calculator.CalculateNextAttemptAt(2, options);

        nextAttemptAt.ShouldBe(now.AddSeconds(0.4));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CalculateDelay_InvalidAttemptNumber_ThrowsArgumentOutOfRangeException(int attempt)
    {
        var calculator = new BackoffCalculator(new FakeTimeProvider(), new FixedRandomSource(0.5));

        Should.Throw<ArgumentOutOfRangeException>(() =>
            calculator.CalculateDelay(attempt, new DeliveryOptions()));
    }
}

