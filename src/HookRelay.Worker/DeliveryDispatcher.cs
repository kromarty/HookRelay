using System.Threading.Channels;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class DeliveryDispatcher
{
    private const int MaxWorkerIdLength = 128;
    private static readonly TimeSpan ResultWriteGracePeriod = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryDispatcher> _logger;

    [ActivatorUtilitiesConstructor]
    public DeliveryDispatcher(
        IServiceScopeFactory scopeFactory,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryDispatcher> logger)
        : this(
            scopeFactory,
            deliveryOptions,
            workerOptions,
            timeProvider,
            logger,
            GenerateWorkerId(timeProvider))
    {
    }

    public DeliveryDispatcher(
        IServiceScopeFactory scopeFactory,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryDispatcher> logger,
        string workerId)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        _scopeFactory = scopeFactory;
        _deliveryOptions = deliveryOptions;
        _workerOptions = workerOptions;
        _timeProvider = timeProvider;
        _logger = logger;
        WorkerId = workerId.Length <= MaxWorkerIdLength ? workerId : workerId[..MaxWorkerIdLength];
    }

    public string WorkerId { get; }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var deliveryOptions = _deliveryOptions.Value;
        var workerOptions = _workerOptions.Value;

        var capacity = deliveryOptions.ClaimBatchSize * 2;
        var channel = Channel.CreateBounded<ClaimedDelivery>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var availableSlots = new SemaphoreSlim(capacity, capacity);

        LogDispatcherStarted(_logger, WorkerId, deliveryOptions.ClaimBatchSize, capacity, deliveryOptions.SenderConcurrency);

        var senderTasks = Enumerable
            .Range(0, deliveryOptions.SenderConcurrency)
            .Select(_ => RunSenderLoopAsync(channel.Reader, availableSlots, stoppingToken))
            .ToArray();

        try
        {
            await RunClaimerLoopAsync(
                channel.Writer,
                availableSlots,
                deliveryOptions.ClaimBatchSize,
                TimeSpan.FromMilliseconds(workerOptions.ClaimPollIntervalMilliseconds),
                stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(senderTasks);
            LogDispatcherStopped(_logger, WorkerId);
        }
    }

    private async Task RunClaimerLoopAsync(
        ChannelWriter<ClaimedDelivery> writer,
        SemaphoreSlim availableSlots,
        int batchSize,
        TimeSpan pollInterval,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var reservedSlots = 0;

            try
            {
                await availableSlots.WaitAsync(stoppingToken);
                reservedSlots = 1;

                while (reservedSlots < batchSize && availableSlots.Wait(0, stoppingToken))
                {
                    reservedSlots++;
                }

                var requestedCount = reservedSlots;

                IReadOnlyList<ClaimedDelivery> claimed;
                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
                    claimed = await claimer.ClaimBatchAsync(WorkerId, requestedCount, stoppingToken);
                }

                if (claimed.Count > 0)
                {
                    LogBatchClaimed(_logger, WorkerId, claimed.Count);
                }

                var unusedSlots = requestedCount - claimed.Count;
                if (unusedSlots > 0)
                {
                    availableSlots.Release(unusedSlots);
                    reservedSlots -= unusedSlots;
                }

                foreach (var item in claimed)
                {
                    if (!writer.TryWrite(item))
                    {
                        availableSlots.Release();
                    }

                    reservedSlots--;
                }

                if (claimed.Count < requestedCount)
                {
                    await Task.Delay(pollInterval, _timeProvider, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                if (reservedSlots > 0)
                {
                    availableSlots.Release(reservedSlots);
                }

                break;
            }
            catch (Exception ex)
            {
                if (reservedSlots > 0)
                {
                    availableSlots.Release(reservedSlots);
                }

                LogClaimCycleFailed(_logger, WorkerId, ex);
                await Task.Delay(pollInterval, _timeProvider, stoppingToken);
            }
        }
    }

    private async Task RunSenderLoopAsync(
        ChannelReader<ClaimedDelivery> reader,
        SemaphoreSlim availableSlots,
        CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var delivery in reader.ReadAllAsync(stoppingToken))
            {
                availableSlots.Release();
                await ProcessSingleDeliveryAsync(delivery, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
    }

    private async Task ProcessSingleDeliveryAsync(
        ClaimedDelivery delivery,
        CancellationToken stoppingToken)
    {
        var startedAt = _timeProvider.GetUtcNow();
        var startTick = _timeProvider.GetTimestamp();
        DeliveryAttemptResult attemptResult;

        try
        {
            await using var sendScope = _scopeFactory.CreateAsyncScope();
            var sender = sendScope.ServiceProvider.GetRequiredService<WebhookSender>();
            attemptResult = await sender.SendAsync(delivery, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogDeliveryProcessingFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
            var durationMs = (int)Math.Clamp(
                Math.Round(_timeProvider.GetElapsedTime(startTick).TotalMilliseconds),
                0,
                int.MaxValue);
            attemptResult = new DeliveryAttemptResult(
                DeliveryOutcomeKind.InternalError,
                startedAt,
                durationMs,
                null,
                WebhookSender.TruncateError(ex.Message) ?? "Unexpected error while sending webhook.",
                null);
        }

        try
        {
            // Give already-executed HTTP attempts a short grace period to persist during host shutdown.
            using var writeCts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
            using var registration = stoppingToken.Register(
                static state => ((CancellationTokenSource)state!).CancelAfter(ResultWriteGracePeriod),
                writeCts);

            await using var writeScope = _scopeFactory.CreateAsyncScope();
            var resultWriter = writeScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await resultWriter.WriteResultAsync(delivery, WorkerId, attemptResult, writeCts.Token);
        }
        catch (Exception ex)
        {
            LogDeliveryResultWriteFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
        }
    }

    private static string GenerateWorkerId(TimeProvider timeProvider)
    {
        var raw = $"{Environment.MachineName}-{Guid.CreateVersion7(timeProvider.GetUtcNow()):N}";
        return raw.Length <= MaxWorkerIdLength ? raw : raw[..MaxWorkerIdLength];
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Delivery dispatcher {WorkerId} started (batch={BatchSize}, capacity={Capacity}, concurrency={Concurrency})")]
    private static partial void LogDispatcherStarted(
        ILogger logger,
        string workerId,
        int batchSize,
        int capacity,
        int concurrency);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Delivery dispatcher {WorkerId} stopped")]
    private static partial void LogDispatcherStopped(
        ILogger logger,
        string workerId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Claim cycle failed in worker {WorkerId}")]
    private static partial void LogClaimCycleFailed(
        ILogger logger,
        string workerId,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Worker {WorkerId} claimed {BatchCount} deliveries")]
    private static partial void LogBatchClaimed(
        ILogger logger,
        string workerId,
        int batchCount);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Unhandled error processing delivery {DeliveryId} on attempt {AttemptCount} in worker {WorkerId}")]
    private static partial void LogDeliveryProcessingFailed(
        ILogger logger,
        string workerId,
        Guid deliveryId,
        int attemptCount,
        Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failed to persist attempt result for delivery {DeliveryId} on attempt {AttemptCount} in worker {WorkerId}")]
    private static partial void LogDeliveryResultWriteFailed(
        ILogger logger,
        string workerId,
        Guid deliveryId,
        int attemptCount,
        Exception exception);
}
