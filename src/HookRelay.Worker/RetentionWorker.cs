using HookRelay.Core.Options;
using HookRelay.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class RetentionWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DatabaseSchemaWaiter _schemaWaiter;
    private readonly IOptions<RetentionOptions> _retentionOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<RetentionWorker> _logger;

    public RetentionWorker(
        IServiceScopeFactory scopeFactory,
        DatabaseSchemaWaiter schemaWaiter,
        IOptions<RetentionOptions> retentionOptions,
        TimeProvider timeProvider,
        ILogger<RetentionWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(schemaWaiter);
        ArgumentNullException.ThrowIfNull(retentionOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _schemaWaiter = schemaWaiter;
        _retentionOptions = retentionOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _schemaWaiter.WaitUntilReadyAsync(stoppingToken);

            var interval = TimeSpan.FromMinutes(_retentionOptions.Value.IntervalMinutes);
            using var timer = new PeriodicTimer(interval, _timeProvider);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = _scopeFactory.CreateAsyncScope();
                    var cleanupService = scope.ServiceProvider.GetRequiredService<RetentionCleanupService>();
                    await cleanupService.CleanupAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    LogRetentionFailed(_logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on host shutdown.
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Retention cleanup cycle failed")]
    private static partial void LogRetentionFailed(ILogger logger, Exception exception);
}

