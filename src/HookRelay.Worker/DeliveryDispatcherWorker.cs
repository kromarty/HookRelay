namespace HookRelay.Worker;

public sealed class DeliveryDispatcherWorker : BackgroundService
{
    private readonly DatabaseSchemaWaiter _schemaWaiter;
    private readonly DeliveryDispatcher _dispatcher;

    public DeliveryDispatcherWorker(
        DatabaseSchemaWaiter schemaWaiter,
        DeliveryDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(schemaWaiter);
        ArgumentNullException.ThrowIfNull(dispatcher);

        _schemaWaiter = schemaWaiter;
        _dispatcher = dispatcher;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _schemaWaiter.WaitUntilReadyAsync(stoppingToken);
            await _dispatcher.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on host shutdown.
        }
    }
}

