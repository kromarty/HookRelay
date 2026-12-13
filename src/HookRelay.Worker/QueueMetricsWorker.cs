using System.Diagnostics.Metrics;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class QueueMetricsWorker : BackgroundService
{
    // Allow up to 3 missed poll intervals before suppressing stale gauges during transient DB outages.
    public const int StalenessMultiplier = 3;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DatabaseSchemaWaiter _schemaWaiter;
    private readonly QueueMetricsSnapshot _snapshot;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<QueueMetricsWorker> _logger;
    private readonly Meter _meter;

    public QueueMetricsWorker(
        IServiceScopeFactory scopeFactory,
        DatabaseSchemaWaiter schemaWaiter,
        QueueMetricsSnapshot snapshot,
        IMeterFactory meterFactory,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<QueueMetricsWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(schemaWaiter);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _scopeFactory = scopeFactory;
        _schemaWaiter = schemaWaiter;
        _snapshot = snapshot;
        _workerOptions = workerOptions;
        _timeProvider = timeProvider;
        _logger = logger;

        _meter = meterFactory.Create(HookRelayTelemetry.MeterName);
        _meter.CreateObservableGauge(
            "hookrelay.deliveries.pending",
            ObservePendingDeliveries,
            unit: "{deliveries}",
            description: "Global number of deliveries currently in pending status.");
        _meter.CreateObservableGauge(
            "hookrelay.endpoints.by_status",
            ObserveEndpointsByStatus,
            unit: "{endpoints}",
            description: "Global number of active (non-deleted) endpoints grouped by status.");
    }

    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<HookRelayDbContext>();

        var pendingDeliveries = await dbContext.Deliveries
            .AsNoTracking()
            .LongCountAsync(d => d.Status == DeliveryStatus.Pending, cancellationToken);

        var endpointCounts = await dbContext.Endpoints
            .AsNoTracking()
            .Where(e => e.DeletedAt == null)
            .GroupBy(e => e.Status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToListAsync(cancellationToken);

        long active = 0;
        long circuitOpen = 0;
        long disabled = 0;

        foreach (var entry in endpointCounts)
        {
            switch (entry.Status)
            {
                case EndpointStatus.Active:
                    active = entry.Count;
                    break;
                case EndpointStatus.CircuitOpen:
                    circuitOpen = entry.Count;
                    break;
                case EndpointStatus.Disabled:
                    disabled = entry.Count;
                    break;
            }
        }

        var stalenessThreshold = TimeSpan.FromSeconds(
            _workerOptions.Value.QueueMetricsIntervalSeconds * (long)StalenessMultiplier);
        _snapshot.Update(pendingDeliveries, active, circuitOpen, disabled, stalenessThreshold);
    }

    public override void Dispose()
    {
        _meter.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _schemaWaiter.WaitUntilReadyAsync(stoppingToken);

            var interval = TimeSpan.FromSeconds(_workerOptions.Value.QueueMetricsIntervalSeconds);
            using var timer = new PeriodicTimer(interval, _timeProvider);

            await TryPollOnceAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await TryPollOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on host shutdown.
        }
    }

    private IEnumerable<Measurement<long>> ObservePendingDeliveries() =>
        _snapshot.TryGetFresh(out var values)
            ? [new Measurement<long>(values.PendingDeliveries)]
            : [];

    private IEnumerable<Measurement<long>> ObserveEndpointsByStatus() =>
        _snapshot.TryGetFresh(out var values)
            ?
            [
                new Measurement<long>(values.ActiveEndpoints, new KeyValuePair<string, object?>("status", "active")),
                new Measurement<long>(values.CircuitOpenEndpoints, new KeyValuePair<string, object?>("status", "circuit_open")),
                new Measurement<long>(values.DisabledEndpoints, new KeyValuePair<string, object?>("status", "disabled"))
            ]
            : [];

    private async Task TryPollOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PollOnceAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogMetricsPollFailed(_logger, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Queue and endpoint status metrics poll failed")]
    private static partial void LogMetricsPollFailed(ILogger logger, Exception exception);
}
