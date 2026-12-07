using HookRelay.Core.Options;

namespace HookRelay.Core.Delivery;

public sealed class BackoffCalculator
{
    private readonly TimeProvider _timeProvider;
    private readonly IRandomSource _randomSource;

    public BackoffCalculator(TimeProvider timeProvider, IRandomSource randomSource)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(randomSource);

        _timeProvider = timeProvider;
        _randomSource = randomSource;
    }

    public TimeSpan CalculateDelay(int attemptNumber, DeliveryOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptNumber, 1);
        ArgumentNullException.ThrowIfNull(options);

        var rawSeconds = options.BackoffBaseSeconds * Math.Pow(options.BackoffFactor, attemptNumber - 1);
        var cappedSeconds = double.IsNaN(rawSeconds) || double.IsInfinity(rawSeconds) || rawSeconds > options.BackoffCapSeconds
            ? options.BackoffCapSeconds
            : rawSeconds;

        var sample = Math.Clamp(_randomSource.NextDouble(), 0.0, 1.0);
        var jitterMultiplier = 1.0 + ((2.0 * sample) - 1.0) * options.BackoffJitter;
        var finalSeconds = Math.Max(0.0, cappedSeconds * jitterMultiplier);

        return TimeSpan.FromSeconds(finalSeconds);
    }

    public DateTimeOffset CalculateNextAttemptAt(int attemptNumber, DeliveryOptions options)
    {
        var delay = CalculateDelay(attemptNumber, options);
        return _timeProvider.GetUtcNow() + delay;
    }
}

