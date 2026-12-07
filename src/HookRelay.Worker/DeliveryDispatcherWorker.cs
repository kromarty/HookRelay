using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class DeliveryDispatcherWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DeliveryDispatcher _dispatcher;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryDispatcherWorker> _logger;

    public DeliveryDispatcherWorker(
        IServiceScopeFactory scopeFactory,
        DeliveryDispatcher dispatcher,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryDispatcherWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _dispatcher = dispatcher;
        _workerOptions = workerOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await WaitForDatabaseSchemaAsync(stoppingToken);
            await _dispatcher.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on host shutdown.
        }
    }

    private async Task WaitForDatabaseSchemaAsync(CancellationToken stoppingToken)
    {
        var retryDelay = TimeSpan.FromSeconds(_workerOptions.Value.DatabaseReadyRetrySeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
                await claimer.EnsureSchemaReadyAsync(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDatabaseNotReady(_logger, _workerOptions.Value.DatabaseReadyRetrySeconds, ex);
                await Task.Delay(retryDelay, _timeProvider, stoppingToken);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Database schema is not ready yet; retrying in {RetrySeconds}s")]
    private static partial void LogDatabaseNotReady(
        ILogger logger,
        int retrySeconds,
        Exception exception);
}

