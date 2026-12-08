using HookRelay.Worker;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class EndpointConcurrencyLimiterTests
{
    [Fact]
    public async Task AcquireSendSlotAsync_RespectsMaxConcurrencyAndWakesFifoWaiters()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var endpointId = Guid.NewGuid();

        limiter.RegisterClaimed(endpointId, 2);
        limiter.RegisterClaimed(endpointId, 2);
        limiter.RegisterClaimed(endpointId, 2);

        var slot1 = await limiter.AcquireSendSlotAsync(endpointId, 2);
        var slot2 = await limiter.AcquireSendSlotAsync(endpointId, 2);

        var waiterTask = limiter.AcquireSendSlotAsync(endpointId, 2).AsTask();
        waiterTask.IsCompleted.ShouldBeFalse();

        slot1.Dispose();
        using var slot3 = await waiterTask.WaitAsync(TimeSpan.FromSeconds(2));

        slot2.Dispose();
        slot3.Dispose();

        limiter.UnregisterClaimed(endpointId);
        limiter.UnregisterClaimed(endpointId);
        limiter.UnregisterClaimed(endpointId);

        limiter.TrackedEndpointCount.ShouldBe(0);
    }

    [Fact]
    public async Task AcquireSendSlotAsync_DynamicIncreaseAndDecrease_NeverThrowsAndWakesWaiters()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var endpointId = Guid.NewGuid();

        // Start with max=3, acquire 3 slots
        var s1 = await limiter.AcquireSendSlotAsync(endpointId, 3);
        var s2 = await limiter.AcquireSendSlotAsync(endpointId, 3);
        var s3 = await limiter.AcquireSendSlotAsync(endpointId, 3);

        // Decrease max to 1 while 3 are active -> waiter must block until active drops below 1
        var waiterTask = limiter.AcquireSendSlotAsync(endpointId, 1).AsTask();
        waiterTask.IsCompleted.ShouldBeFalse();

        s1.Dispose();
        s2.Dispose();
        waiterTask.IsCompleted.ShouldBeFalse(); // 1 still active >= max 1

        // Dynamically increase max back to 2 -> waiter wakes up immediately while s3 is still active
        limiter.RegisterClaimed(endpointId, 2);
        using var s4 = await waiterTask.WaitAsync(TimeSpan.FromSeconds(2));

        s3.Dispose();
        s4.Dispose();
        limiter.UnregisterClaimed(endpointId);

        limiter.TrackedEndpointCount.ShouldBe(0);
    }

    [Fact]
    public async Task AcquireSendSlotAsync_CancelledWhileQueued_CleansUpState()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var endpointId = Guid.NewGuid();

        using var held = await limiter.AcquireSendSlotAsync(endpointId, 1);
        using var cts = new CancellationTokenSource();
        var queued = limiter.AcquireSendSlotAsync(endpointId, 1, cts.Token).AsTask();
        queued.IsCompleted.ShouldBeFalse();

        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await queued);

        held.Dispose();
        limiter.TrackedEndpointCount.ShouldBe(0);
    }
}

