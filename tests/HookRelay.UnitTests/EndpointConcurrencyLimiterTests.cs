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

    [Fact]
    public void UnregisterClaimed_ReturnsTrueOnlyWhenEndpointWasSaturated()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var endpointId = Guid.NewGuid();

        limiter.UnregisterClaimed(endpointId).ShouldBeFalse();

        limiter.RegisterClaimed(endpointId, 2);
        limiter.UnregisterClaimed(endpointId).ShouldBeFalse();
        limiter.TrackedEndpointCount.ShouldBe(0);

        limiter.RegisterClaimed(endpointId, 2);
        limiter.RegisterClaimed(endpointId, 2);
        limiter.UnregisterClaimed(endpointId).ShouldBeTrue();
        limiter.UnregisterClaimed(endpointId).ShouldBeFalse();
        limiter.TrackedEndpointCount.ShouldBe(0);

        // Dynamic max decrease below existing claimed count marks every release down to max as saturated.
        limiter.RegisterClaimed(endpointId, 3);
        limiter.RegisterClaimed(endpointId, 3);
        limiter.RegisterClaimed(endpointId, 1);
        limiter.UnregisterClaimed(endpointId).ShouldBeTrue();
        limiter.UnregisterClaimed(endpointId).ShouldBeTrue();
        limiter.UnregisterClaimed(endpointId).ShouldBeTrue();
        limiter.TrackedEndpointCount.ShouldBe(0);
    }

    [Fact]
    public void HasSaturatedEndpoint_ReflectsClaimedCountAgainstDynamicMaxConcurrency()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();

        limiter.HasSaturatedEndpoint().ShouldBeFalse();

        limiter.RegisterClaimed(ep1, 2);
        limiter.HasSaturatedEndpoint().ShouldBeFalse();

        limiter.RegisterClaimed(ep1, 2);
        limiter.HasSaturatedEndpoint().ShouldBeTrue();

        limiter.RegisterClaimed(ep2, 4);
        limiter.HasSaturatedEndpoint().ShouldBeTrue();

        // Dynamically raising ep1 maxConcurrency to 4 brings claimed=3 below 4.
        limiter.RegisterClaimed(ep1, 4);
        limiter.HasSaturatedEndpoint().ShouldBeFalse();

        limiter.RegisterClaimed(ep1, 4);
        limiter.HasSaturatedEndpoint().ShouldBeTrue();

        limiter.UnregisterClaimed(ep1).ShouldBeTrue();
        limiter.HasSaturatedEndpoint().ShouldBeFalse();
    }

    [Fact]
    public async Task GetClaimedCountsSnapshotWithSaturation_ReturnsCountsAndSaturationFlag()
    {
        var limiter = new EndpointConcurrencyLimiter();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();

        var empty = limiter.GetClaimedCountsSnapshotWithSaturation();
        empty.Snapshot.ShouldBeNull();
        empty.HasSaturatedEndpoint.ShouldBeFalse();

        // Active send slot without claimed entries does not populate snapshot.
        using (var slot = await limiter.AcquireSendSlotAsync(ep1, 2))
        {
            var sendOnly = limiter.GetClaimedCountsSnapshotWithSaturation();
            sendOnly.Snapshot.ShouldBeNull();
            sendOnly.HasSaturatedEndpoint.ShouldBeFalse();
        }

        limiter.RegisterClaimed(ep1, 2);
        limiter.RegisterClaimed(ep1, 2);
        limiter.RegisterClaimed(ep2, 3);

        var saturated = limiter.GetClaimedCountsSnapshotWithSaturation();
        saturated.HasSaturatedEndpoint.ShouldBeTrue();
        saturated.Snapshot.ShouldNotBeNull();
        saturated.Snapshot[ep1].ShouldBe(2);
        saturated.Snapshot[ep2].ShouldBe(1);

        limiter.UnregisterClaimed(ep1).ShouldBeTrue();
        var unsaturated = limiter.GetClaimedCountsSnapshotWithSaturation();
        unsaturated.HasSaturatedEndpoint.ShouldBeFalse();
        unsaturated.Snapshot.ShouldNotBeNull();
        unsaturated.Snapshot[ep1].ShouldBe(1);
        unsaturated.Snapshot[ep2].ShouldBe(1);

        limiter.UnregisterClaimed(ep1).ShouldBeFalse();
        limiter.UnregisterClaimed(ep2).ShouldBeFalse();

        var finalSnapshot = limiter.GetClaimedCountsSnapshotWithSaturation();
        finalSnapshot.Snapshot.ShouldBeNull();
        finalSnapshot.HasSaturatedEndpoint.ShouldBeFalse();
        limiter.TrackedEndpointCount.ShouldBe(0);
    }
}

