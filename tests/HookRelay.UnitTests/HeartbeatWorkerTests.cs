using System.Collections.Concurrent;
using HookRelay.Core.Options;
using HookRelay.Worker;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class HeartbeatWorkerTests
{
    [Fact]
    public async Task ExecuteAsync_WhenTimeAdvances_LogsHeartbeatsAndStopsCleanly()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var logger = new RecordingLogger<HeartbeatWorker>();
        var options = Options.Create(new WorkerOptions { HeartbeatIntervalSeconds = 10 });
        using var worker = new HeartbeatWorker(logger, options, timeProvider);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await worker.StartAsync(cts.Token);

        await EventuallyAsync(
            () => logger.Messages.Any(m => m.Contains("started", StringComparison.OrdinalIgnoreCase)),
            cts.Token);

        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await EventuallyAsync(() => HeartbeatCount(logger) >= 1, cts.Token);

        HeartbeatCount(logger).ShouldBe(1);

        timeProvider.Advance(TimeSpan.FromSeconds(10));
        await EventuallyAsync(() => HeartbeatCount(logger) >= 2, cts.Token);

        HeartbeatCount(logger).ShouldBe(2);

        await worker.StopAsync(cts.Token);

        logger.Messages.ShouldContain(m => m.Contains("stopping gracefully", StringComparison.OrdinalIgnoreCase));
    }

    private static int HeartbeatCount(RecordingLogger<HeartbeatWorker> logger) =>
        logger.Messages.Count(m => m.Contains("heartbeat at", StringComparison.OrdinalIgnoreCase));

    private static async Task EventuallyAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Enqueue(formatter(state, exception));
        }
    }
}
