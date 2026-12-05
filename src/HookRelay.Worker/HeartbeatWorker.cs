using HookRelay.Core.Options;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class HeartbeatWorker : BackgroundService
{
    private readonly ILogger<HeartbeatWorker> _logger;
    private readonly IOptions<WorkerOptions> _options;
    private readonly TimeProvider _timeProvider;

    public HeartbeatWorker(
        ILogger<HeartbeatWorker> logger,
        IOptions<WorkerOptions> options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _logger = logger;
        _options = options;
        _timeProvider = timeProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = _options.Value.HeartbeatIntervalSeconds;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds), _timeProvider);

        LogStarted(intervalSeconds);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    var timestamp = _timeProvider.GetUtcNow();
                    LogHeartbeat(timestamp);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogStopped();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HookRelay Worker started with heartbeat interval {IntervalSeconds}s")]
    private partial void LogStarted(int intervalSeconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "Worker heartbeat at {TimestampUtc}")]
    private partial void LogHeartbeat(DateTimeOffset timestampUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "HookRelay Worker stopping gracefully")]
    private partial void LogStopped();
}
