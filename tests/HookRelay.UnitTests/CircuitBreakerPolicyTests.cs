using HookRelay.Core.Delivery;
using HookRelay.Core.Entities;
using HookRelay.Core.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace HookRelay.UnitTests;

public sealed class CircuitBreakerPolicyTests
{
    [Fact]
    public void Evaluate_FailuresBelowThreshold_RemainsActiveAndIncrementsCounter()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(EndpointStatus.Active, 0, null, 0, null, null);

        for (var i = 1; i < options.FailureThreshold; i++)
        {
            var next = CircuitBreakerPolicy.Evaluate(
                state,
                isSuccess: false,
                statusCode: 500,
                isActiveProbe: false,
                timeProvider.GetUtcNow(),
                options);

            next.Status.ShouldBe(EndpointStatus.Active);
            next.ConsecutiveFailures.ShouldBe(i);
            next.CircuitTrips.ShouldBe(0);
            next.CircuitOpenUntil.ShouldBeNull();
            next.CircuitOpened.ShouldBeFalse();
            next.EndpointDisabled.ShouldBeFalse();

            state = ToSnapshot(next);
        }
    }

    [Fact]
    public void Evaluate_DefaultOptionsFullFailureChain_OpensFiveTimesWithDoublingUpToCapThenDisables()
    {
        var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var timeProvider = new FakeTimeProvider(start);
        var options = new CircuitOptions(); // 10, 300, 3600, 5
        var state = new CircuitBreakerSnapshot(EndpointStatus.Active, 9, null, 0, null, null);

        // Trip 1 (10th consecutive failure) -> 300s
        var trip1 = CircuitBreakerPolicy.Evaluate(state, false, 503, false, timeProvider.GetUtcNow(), options);
        trip1.Status.ShouldBe(EndpointStatus.CircuitOpen);
        trip1.ConsecutiveFailures.ShouldBe(10);
        trip1.CircuitTrips.ShouldBe(1);
        trip1.CircuitOpenUntil.ShouldBe(start.AddSeconds(300));
        trip1.CircuitOpened.ShouldBeTrue();
        trip1.EndpointDisabled.ShouldBeFalse();

        // Expected cooldown sequence across 4 subsequent failed probes: 600, 1200, 2400, 3600 (cap)
        int[] expectedSeconds = [600, 1200, 2400, 3600];
        state = ToSnapshot(trip1);

        for (var i = 0; i < expectedSeconds.Length; i++)
        {
            timeProvider.Advance(TimeSpan.FromSeconds(300));
            var now = timeProvider.GetUtcNow();
            state = state with { ProbeLockedUntil = now.AddSeconds(60) };

            var next = CircuitBreakerPolicy.Evaluate(state, false, 500, isActiveProbe: true, now, options);
            next.Status.ShouldBe(EndpointStatus.CircuitOpen);
            next.CircuitTrips.ShouldBe(i + 2);
            next.CircuitOpenUntil.ShouldBe(now.AddSeconds(expectedSeconds[i]));
            next.ProbeLockedUntil.ShouldBeNull();
            next.CircuitOpened.ShouldBeTrue();
            next.EndpointDisabled.ShouldBeFalse();
            state = ToSnapshot(next);
        }

        // 5th failed probe -> Disabled (circuit_broken)
        timeProvider.Advance(TimeSpan.FromSeconds(3600));
        var disableNow = timeProvider.GetUtcNow();
        state = state with { ProbeLockedUntil = disableNow.AddSeconds(60) };

        var disabled = CircuitBreakerPolicy.Evaluate(state, false, 500, isActiveProbe: true, disableNow, options);
        disabled.Status.ShouldBe(EndpointStatus.Disabled);
        disabled.DisabledReason.ShouldBe(CircuitBreakerPolicy.CircuitBrokenDisabledReason);
        disabled.CircuitTrips.ShouldBe(6);
        disabled.CircuitOpenUntil.ShouldBeNull();
        disabled.ProbeLockedUntil.ShouldBeNull();
        disabled.CircuitOpened.ShouldBeFalse();
        disabled.EndpointDisabled.ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_MaxTripsBeforeDisableOne_OpensOnceThenDisablesOnFirstProbeFailure()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var options = new CircuitOptions { FailureThreshold = 2, MaxTripsBeforeDisable = 1 };

        var opened = CircuitBreakerPolicy.Evaluate(
            new CircuitBreakerSnapshot(EndpointStatus.Active, 1, null, 0, null, null),
            false,
            500,
            false,
            now,
            options);

        opened.Status.ShouldBe(EndpointStatus.CircuitOpen);
        opened.CircuitTrips.ShouldBe(1);
        opened.CircuitOpened.ShouldBeTrue();
        opened.EndpointDisabled.ShouldBeFalse();

        var disabled = CircuitBreakerPolicy.Evaluate(
            ToSnapshot(opened) with { ProbeLockedUntil = now.AddMinutes(6) },
            false,
            500,
            isActiveProbe: true,
            now.AddMinutes(5),
            options);

        disabled.Status.ShouldBe(EndpointStatus.Disabled);
        disabled.DisabledReason.ShouldBe(CircuitBreakerPolicy.CircuitBrokenDisabledReason);
        disabled.EndpointDisabled.ShouldBeTrue();
    }

    [Fact]
    public void Evaluate_ActiveProbeSucceeds_ReturnsActiveAndResetsCounters()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 10, 0, TimeSpan.Zero);
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(
            EndpointStatus.CircuitOpen,
            12,
            now.AddMinutes(-1),
            3,
            now.AddSeconds(50),
            null);

        var recovered = CircuitBreakerPolicy.Evaluate(state, true, 200, isActiveProbe: true, now, options);

        recovered.Status.ShouldBe(EndpointStatus.Active);
        recovered.ConsecutiveFailures.ShouldBe(0);
        recovered.CircuitTrips.ShouldBe(0);
        recovered.CircuitOpenUntil.ShouldBeNull();
        recovered.ProbeLockedUntil.ShouldBeNull();
        recovered.DisabledReason.ShouldBeNull();
        recovered.CircuitOpened.ShouldBeFalse();
    }

    [Fact]
    public void Evaluate_LateNonProbe2xxWhileCircuitOpen_DoesNotCloseCircuit()
    {
        var openUntil = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero);
        var now = openUntil.AddMinutes(-4);
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(EndpointStatus.CircuitOpen, 10, openUntil, 1, null, null);

        var unchanged = CircuitBreakerPolicy.Evaluate(state, true, 200, isActiveProbe: false, now, options);

        unchanged.Status.ShouldBe(EndpointStatus.CircuitOpen);
        unchanged.ConsecutiveFailures.ShouldBe(10);
        unchanged.CircuitTrips.ShouldBe(1);
        unchanged.CircuitOpenUntil.ShouldBe(openUntil);
        unchanged.CircuitOpened.ShouldBeFalse();
    }

    [Fact]
    public void Evaluate_NonProbeFailureWhileCircuitOpen_DoesNotEscalateTripsOrCooldown()
    {
        var openUntil = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero);
        var now = openUntil.AddMinutes(-4);
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(EndpointStatus.CircuitOpen, 10, openUntil, 1, null, null);

        var result = CircuitBreakerPolicy.Evaluate(state, false, 502, isActiveProbe: false, now, options);

        result.Status.ShouldBe(EndpointStatus.CircuitOpen);
        result.ConsecutiveFailures.ShouldBe(11);
        result.CircuitTrips.ShouldBe(1);
        result.CircuitOpenUntil.ShouldBe(openUntil);
        result.CircuitOpened.ShouldBeFalse();
        result.EndpointDisabled.ShouldBeFalse();
    }

    [Theory]
    [InlineData(EndpointStatus.Active)]
    [InlineData(EndpointStatus.CircuitOpen)]
    public void Evaluate_Http410Gone_DisablesEndpointImmediately(EndpointStatus initialStatus)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(
            initialStatus,
            3,
            initialStatus == EndpointStatus.CircuitOpen ? now.AddMinutes(5) : null,
            initialStatus == EndpointStatus.CircuitOpen ? 2 : 0,
            initialStatus == EndpointStatus.CircuitOpen ? now.AddSeconds(30) : null,
            null);

        var result = CircuitBreakerPolicy.Evaluate(state, false, 410, isActiveProbe: initialStatus == EndpointStatus.CircuitOpen, now, options);

        result.Status.ShouldBe(EndpointStatus.Disabled);
        result.DisabledReason.ShouldBe(CircuitBreakerPolicy.GoneDisabledReason);
        result.ConsecutiveFailures.ShouldBe(4);
        result.CircuitOpenUntil.ShouldBeNull();
        result.ProbeLockedUntil.ShouldBeNull();
        result.EndpointDisabled.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 500)]
    [InlineData(false, 410)]
    public void Evaluate_WhenAlreadyDisabled_PreservesDisabledStatusAndReason(bool isSuccess, int statusCode)
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var options = new CircuitOptions();
        var state = new CircuitBreakerSnapshot(EndpointStatus.Disabled, 4, null, 2, null, CircuitBreakerPolicy.ManualDisabledReason);

        var result = CircuitBreakerPolicy.Evaluate(state, isSuccess, statusCode, isActiveProbe: false, now, options);

        result.Status.ShouldBe(EndpointStatus.Disabled);
        result.DisabledReason.ShouldBe(CircuitBreakerPolicy.ManualDisabledReason);
        result.ConsecutiveFailures.ShouldBe(isSuccess ? 4 : 5);
        result.EndpointDisabled.ShouldBeFalse();
    }

    [Fact]
    public void CalculateCooldown_LargeTripCount_CapsWithoutOverflow()
    {
        var options = new CircuitOptions { CooldownSeconds = 300, MaxCooldownSeconds = 3600 };

        var cooldown = CircuitBreakerPolicy.CalculateCooldown(100, options);

        cooldown.ShouldBe(TimeSpan.FromSeconds(3600));
    }

    private static CircuitBreakerSnapshot ToSnapshot(CircuitBreakerTransition transition) =>
        new(
            transition.Status,
            transition.ConsecutiveFailures,
            transition.CircuitOpenUntil,
            transition.CircuitTrips,
            transition.ProbeLockedUntil,
            transition.DisabledReason);
}

