using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class DatabaseSchemaWaiter
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DatabaseSchemaWaiter> _logger;

    public DatabaseSchemaWaiter(
        IServiceScopeFactory scopeFactory,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DatabaseSchemaWaiter> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _workerOptions = workerOptions;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task WaitUntilReadyAsync(CancellationToken stoppingToken)
    {
        var retrySeconds = _workerOptions.Value.DatabaseReadyRetrySeconds;
        var retryDelay = TimeSpan.FromSeconds(retrySeconds);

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
                LogDatabaseNotReady(_logger, retrySeconds, ex);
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

