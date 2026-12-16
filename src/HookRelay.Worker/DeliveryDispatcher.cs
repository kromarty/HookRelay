using System.Diagnostics;
using System.Threading.Channels;
using HookRelay.Core.Options;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Observability;
using Microsoft.Extensions.Options;

namespace HookRelay.Worker;

public sealed partial class DeliveryDispatcher
{
    private const int MaxWorkerIdLength = 128;
    private static readonly TimeSpan ResultWriteGracePeriod = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EndpointConcurrencyLimiter _concurrencyLimiter;
    private readonly IOptions<DeliveryOptions> _deliveryOptions;
    private readonly IOptions<WorkerOptions> _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DeliveryDispatcher> _logger;

    [ActivatorUtilitiesConstructor]
    public DeliveryDispatcher(
        IServiceScopeFactory scopeFactory,
        EndpointConcurrencyLimiter concurrencyLimiter,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryDispatcher> logger)
        : this(
            scopeFactory,
            concurrencyLimiter,
            deliveryOptions,
            workerOptions,
            timeProvider,
            logger,
            GenerateWorkerId(timeProvider))
    {
    }

    public DeliveryDispatcher(
        IServiceScopeFactory scopeFactory,
        EndpointConcurrencyLimiter concurrencyLimiter,
        IOptions<DeliveryOptions> deliveryOptions,
        IOptions<WorkerOptions> workerOptions,
        TimeProvider timeProvider,
        ILogger<DeliveryDispatcher> logger,
        string workerId)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        ArgumentNullException.ThrowIfNull(concurrencyLimiter);
        ArgumentNullException.ThrowIfNull(deliveryOptions);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        _scopeFactory = scopeFactory;
        _concurrencyLimiter = concurrencyLimiter;
        _deliveryOptions = deliveryOptions;
        _workerOptions = workerOptions;
        _timeProvider = timeProvider;
        _logger = logger;
        WorkerId = workerId.Length <= MaxWorkerIdLength ? workerId : workerId[..MaxWorkerIdLength];
    }

    public string WorkerId { get; }

    public Task RunAsync(CancellationToken stoppingToken) =>
        RunAsync(stoppingToken, CancellationToken.None);

    public async Task RunAsync(CancellationToken stoppingToken, CancellationToken abortToken)
    {
        var deliveryOptions = _deliveryOptions.Value;
        var workerOptions = _workerOptions.Value;

        var capacity = Math.Max(deliveryOptions.ClaimBatchSize * 2, deliveryOptions.SenderConcurrency);
        var channel = Channel.CreateBounded<ClaimedDelivery>(new BoundedChannelOptions(capacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var availableSlots = new SemaphoreSlim(capacity, capacity);
        using var workCompletedSignal = new SemaphoreSlim(0, 1);
        using var stopOrAbortCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, abortToken);
        using var drainCts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
        using var sendCts = CancellationTokenSource.CreateLinkedTokenSource(drainCts.Token, abortToken);

        var drainState = new DrainTimerState(
            drainCts,
            TimeSpan.FromSeconds(workerOptions.ShutdownDrainTimeoutSeconds));
        using var stopRegistration = stoppingToken.Register(
            static state =>
            {
                var s = (DrainTimerState)state!;
                try
                {
                    s.Cts.CancelAfter(s.Timeout);
                }
                catch (ObjectDisposedException)
                {
                    // Dispatcher already exited.
                }
            },
            drainState);

        LogDispatcherStarted(_logger, WorkerId, deliveryOptions.ClaimBatchSize, capacity, deliveryOptions.SenderConcurrency);

        var senderTasks = Enumerable
            .Range(0, deliveryOptions.SenderConcurrency)
            .Select(_ => RunSenderLoopAsync(
                channel.Reader,
                availableSlots,
                workCompletedSignal,
                stoppingToken,
                stopOrAbortCts.Token,
                sendCts.Token,
                abortToken))
            .ToArray();

        try
        {
            await RunClaimerLoopAsync(
                channel.Writer,
                availableSlots,
                workCompletedSignal,
                deliveryOptions.ClaimBatchSize,
                TimeSpan.FromMilliseconds(workerOptions.ClaimPollIntervalMilliseconds),
                TimeSpan.FromMilliseconds(workerOptions.ProbePollIntervalMilliseconds),
                stopOrAbortCts.Token);
        }
        catch (OperationCanceledException) when (stopOrAbortCts.IsCancellationRequested)
        {
            // Expected on shutdown or forced abort.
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
        SemaphoreSlim workCompletedSignal,
        int batchSize,
        TimeSpan pollInterval,
        TimeSpan probeInterval,
        CancellationToken stopToken)
    {
        var nextProbeAt = _timeProvider.GetUtcNow();

        while (!stopToken.IsCancellationRequested)
        {
            var reservedSlots = 0;

            try
            {
                await availableSlots.WaitAsync(stopToken);
                reservedSlots = 1;

                while (reservedSlots < batchSize && availableSlots.Wait(0, stopToken))
                {
                    reservedSlots++;
                }

                // Drain any completion permit accumulated prior to this claim so we only wake on new completions.
                _ = workCompletedSignal.Wait(0, stopToken);

                var requestedCount = reservedSlots;
                var totalClaimed = 0;
                var hadSaturatedBeforeClaim = false;
                var hitConcurrencyCap = false;
                var now = _timeProvider.GetUtcNow();

                await using (var scope = _scopeFactory.CreateAsyncScope())
                {
                    var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();

                    if (now >= nextProbeAt)
                    {
                        nextProbeAt = now + probeInterval;
                        await claimer.FailExpiredMaxAttemptDeliveriesAsync(batchSize, stopToken);
                        var probes = await claimer.ClaimProbesAsync(WorkerId, requestedCount, stopToken);
                        if (probes.Count > 0)
                        {
                            LogProbesClaimed(_logger, WorkerId, probes.Count);
                            totalClaimed += EnqueueClaimed(writer, availableSlots, probes, ref reservedSlots);
                        }
                    }

                    var remainingSlots = requestedCount - totalClaimed;
                    if (remainingSlots > 0 && !stopToken.IsCancellationRequested)
                    {
                        var (snapshot, saturated) = _concurrencyLimiter.GetClaimedCountsSnapshotWithSaturation();
                        hadSaturatedBeforeClaim = saturated;
                        var claimed = await claimer.ClaimBatchAsync(WorkerId, remainingSlots, snapshot, stopToken);
                        if (claimed.Count > 0)
                        {
                            hitConcurrencyCap = DidAnyEndpointReachConcurrencyCap(claimed, snapshot);
                            LogBatchClaimed(_logger, WorkerId, claimed.Count);
                            totalClaimed += EnqueueClaimed(writer, availableSlots, claimed, ref reservedSlots);
                        }
                    }
                }

                if (reservedSlots > 0)
                {
                    availableSlots.Release(reservedSlots);
                    reservedSlots = 0;
                }

                if (totalClaimed < requestedCount)
                {
                    var saturatedNow = _concurrencyLimiter.HasSaturatedEndpoint();
                    if (hitConcurrencyCap && !saturatedNow)
                    {
                        // A capped endpoint already completed and freed its slot during enqueue; claim next batch immediately.
                        continue;
                    }

                    var shouldWakeOnCompletion = hadSaturatedBeforeClaim || hitConcurrencyCap || saturatedNow;
                    await WaitForNextPollOrWorkCompletedAsync(
                        workCompletedSignal,
                        pollInterval,
                        wakeOnCompletion: shouldWakeOnCompletion,
                        stopToken);
                }
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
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
                await Task.Delay(pollInterval, _timeProvider, stopToken);
            }
        }
    }

    private static bool DidAnyEndpointReachConcurrencyCap(
        IReadOnlyList<ClaimedDelivery> claimed,
        IReadOnlyDictionary<Guid, int>? inFlightSnapshot)
    {
        Dictionary<Guid, int>? batchCounts = null;
        foreach (var item in claimed)
        {
            var effectiveMax = Math.Max(1, item.MaxConcurrency);
            var existing = inFlightSnapshot is not null && inFlightSnapshot.TryGetValue(item.EndpointId, out var prev)
                ? prev
                : 0;

            batchCounts ??= new Dictionary<Guid, int>();
            var updatedBatchCount = batchCounts.GetValueOrDefault(item.EndpointId) + 1;
            batchCounts[item.EndpointId] = updatedBatchCount;

            if (existing + updatedBatchCount >= effectiveMax)
            {
                return true;
            }
        }

        return false;
    }

    private int EnqueueClaimed(
        ChannelWriter<ClaimedDelivery> writer,
        SemaphoreSlim availableSlots,
        IReadOnlyList<ClaimedDelivery> items,
        ref int reservedSlots)
    {
        var enqueued = 0;
        foreach (var item in items)
        {
            _concurrencyLimiter.RegisterClaimed(item.EndpointId, item.MaxConcurrency);
            if (!writer.TryWrite(item))
            {
                _concurrencyLimiter.UnregisterClaimed(item.EndpointId);
                availableSlots.Release();
            }
            else
            {
                enqueued++;
            }

            reservedSlots--;
        }

        return enqueued;
    }

    private async Task WaitForNextPollOrWorkCompletedAsync(
        SemaphoreSlim workCompletedSignal,
        TimeSpan pollInterval,
        bool wakeOnCompletion,
        CancellationToken stopToken)
    {
        if (!wakeOnCompletion)
        {
            await Task.Delay(pollInterval, _timeProvider, stopToken);
            return;
        }

        using var timeoutCts = new CancellationTokenSource(pollInterval, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken, timeoutCts.Token);
        try
        {
            await workCompletedSignal.WaitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !stopToken.IsCancellationRequested)
        {
            // Poll interval elapsed without a completion signal; proceed to next claim cycle.
        }
    }

    private async Task RunSenderLoopAsync(
        ChannelReader<ClaimedDelivery> reader,
        SemaphoreSlim availableSlots,
        SemaphoreSlim workCompletedSignal,
        CancellationToken stoppingToken,
        CancellationToken stopOrAbortToken,
        CancellationToken sendToken,
        CancellationToken abortToken)
    {
        await foreach (var delivery in reader.ReadAllAsync(CancellationToken.None))
        {
            try
            {
                if (abortToken.IsCancellationRequested)
                {
                    continue;
                }

                if (stoppingToken.IsCancellationRequested)
                {
                    await TryReleaseUnstartedLeaseAsync(delivery);
                    continue;
                }

                await ProcessSingleDeliveryAsync(
                    delivery,
                    stoppingToken,
                    stopOrAbortToken,
                    sendToken,
                    abortToken);
            }
            finally
            {
                var wasSaturated = _concurrencyLimiter.UnregisterClaimed(delivery.EndpointId);
                availableSlots.Release();
                if (wasSaturated && workCompletedSignal.CurrentCount == 0)
                {
                    try
                    {
                        workCompletedSignal.Release();
                    }
                    catch (SemaphoreFullException)
                    {
                        // Another sender already signalled claimer wakeup.
                    }
                }
            }
        }
    }

    private async Task ProcessSingleDeliveryAsync(
        ClaimedDelivery delivery,
        CancellationToken stoppingToken,
        CancellationToken acquireToken,
        CancellationToken sendToken,
        CancellationToken abortToken)
    {
        IDisposable? concurrencyLease = null;
        try
        {
            concurrencyLease = await _concurrencyLimiter.AcquireSendSlotAsync(
                delivery.EndpointId,
                delivery.MaxConcurrency,
                acquireToken);
        }
        catch (OperationCanceledException) when (acquireToken.IsCancellationRequested)
        {
            if (!abortToken.IsCancellationRequested)
            {
                // Delivery never started an HTTP call; release its lease cleanly for another worker.
                await TryReleaseUnstartedLeaseAsync(delivery);
            }

            return;
        }

        var startedAt = _timeProvider.GetUtcNow();
        var startTick = _timeProvider.GetTimestamp();
        DeliveryAttemptResult attemptResult;

        // Keep the "deliver" span active through result persistence so dead-letter, circuit-open, and lease-lost logs carry TraceId.
        using var deliveryActivity = HookRelayTelemetry.StartDeliveryActivity(delivery.Traceparent, delivery.AttemptCount);

        try
        {
            await using var sendScope = _scopeFactory.CreateAsyncScope();
            var sender = sendScope.ServiceProvider.GetRequiredService<WebhookSender>();
            attemptResult = await sender.SendAsync(delivery, sendToken);
        }
        catch (OperationCanceledException) when (sendToken.IsCancellationRequested)
        {
            if (!abortToken.IsCancellationRequested)
            {
                await TryReleaseTimedOutShutdownAttemptAsync(delivery, startedAt, GetElapsedMilliseconds(startTick));
            }

            return;
        }
        catch (Exception ex)
        {
            LogDeliveryProcessingFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
            attemptResult = new DeliveryAttemptResult(
                DeliveryOutcomeKind.InternalError,
                startedAt,
                GetElapsedMilliseconds(startTick),
                null,
                WebhookSender.TruncateError(ex.Message) ?? "Unexpected error while sending webhook.",
                null);
            HookRelayTelemetry.RecordDeliveryAttempt(
                attemptResult.Outcome,
                attemptResult.StatusCode,
                attemptResult.DurationMs);
            deliveryActivity?.SetTag("hookrelay.delivery.outcome", HookRelayTelemetry.FormatOutcome(attemptResult.Outcome));
            deliveryActivity?.SetStatus(ActivityStatusCode.Error, attemptResult.Error);
        }
        finally
        {
            concurrencyLease.Dispose();
        }

        if (abortToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            // Give already-executed HTTP attempts a short grace period to persist during host shutdown.
            using var writeCts = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _timeProvider);
            using var registration = stoppingToken.Register(
                static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).CancelAfter(ResultWriteGracePeriod);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Write already completed.
                    }
                },
                writeCts);
            using var linkedWriteCts = CancellationTokenSource.CreateLinkedTokenSource(writeCts.Token, abortToken);

            await using var writeScope = _scopeFactory.CreateAsyncScope();
            var resultWriter = writeScope.ServiceProvider.GetRequiredService<DeliveryResultWriter>();
            await resultWriter.WriteResultAsync(delivery, WorkerId, attemptResult, linkedWriteCts.Token);
        }
        catch (OperationCanceledException) when (abortToken.IsCancellationRequested)
        {
            // Forced abort simulation.
        }
        catch (Exception ex)
        {
            LogDeliveryResultWriteFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
        }
    }

    private int GetElapsedMilliseconds(long startTick) =>
        (int)Math.Clamp(Math.Round(_timeProvider.GetElapsedTime(startTick).TotalMilliseconds), 0, int.MaxValue);

    private async Task TryReleaseUnstartedLeaseAsync(ClaimedDelivery delivery)
    {
        try
        {
            using var releaseCts = new CancellationTokenSource(ResultWriteGracePeriod, _timeProvider);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            await claimer.ReleaseUnstartedLeaseAsync(delivery, WorkerId, releaseCts.Token);
        }
        catch (Exception ex)
        {
            LogLeaseReleaseFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
        }
    }

    private async Task TryReleaseTimedOutShutdownAttemptAsync(
        ClaimedDelivery delivery,
        DateTimeOffset startedAt,
        int durationMs)
    {
        try
        {
            using var releaseCts = new CancellationTokenSource(ResultWriteGracePeriod, _timeProvider);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var claimer = scope.ServiceProvider.GetRequiredService<DeliveryClaimer>();
            var released = await claimer.ReleaseTimedOutShutdownAttemptAsync(
                delivery,
                WorkerId,
                startedAt,
                durationMs,
                releaseCts.Token);

            if (released)
            {
                HookRelayTelemetry.RecordDeliveryAttempt(
                    DeliveryOutcomeKind.Timeout,
                    null,
                    durationMs);
            }
        }
        catch (Exception ex)
        {
            LogLeaseReleaseFailed(_logger, WorkerId, delivery.DeliveryId, delivery.AttemptCount, ex);
        }
    }

    private static string GenerateWorkerId(TimeProvider timeProvider)
    {
        var raw = $"{Environment.MachineName}-{Guid.CreateVersion7(timeProvider.GetUtcNow()):N}";
        return raw.Length <= MaxWorkerIdLength ? raw : raw[..MaxWorkerIdLength];
    }

    private sealed record DrainTimerState(CancellationTokenSource Cts, TimeSpan Timeout);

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
        Level = LogLevel.Debug,
        Message = "Worker {WorkerId} claimed {ProbeCount} half-open probes")]
    private static partial void LogProbesClaimed(
        ILogger logger,
        string workerId,
        int probeCount);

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

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to release lease for delivery {DeliveryId} on attempt {AttemptCount} in worker {WorkerId}")]
    private static partial void LogLeaseReleaseFailed(
        ILogger logger,
        string workerId,
        Guid deliveryId,
        int attemptCount,
        Exception exception);
}
