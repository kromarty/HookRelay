using HookRelay.Core.Entities;
using HookRelay.Core.Options;

namespace HookRelay.Core.Delivery;

public sealed record CircuitBreakerSnapshot(
    EndpointStatus Status,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    int CircuitTrips,
    DateTimeOffset? ProbeLockedUntil,
    string? DisabledReason);

public sealed record CircuitBreakerTransition(
    EndpointStatus Status,
    int ConsecutiveFailures,
    DateTimeOffset? CircuitOpenUntil,
    int CircuitTrips,
    DateTimeOffset? ProbeLockedUntil,
    string? DisabledReason,
    bool CircuitOpened,
    bool EndpointDisabled);

public static class CircuitBreakerPolicy
{
    public const string GoneDisabledReason = "gone";
    public const string CircuitBrokenDisabledReason = "circuit_broken";
    public const string ManualDisabledReason = "manual";
    public const string DeletedDisabledReason = "deleted";

    public static TimeSpan CalculateCooldown(int trips, CircuitOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(trips, 1);
        ArgumentNullException.ThrowIfNull(options);

        long seconds = options.CooldownSeconds;
        long maxSeconds = options.MaxCooldownSeconds;

        for (var i = 1; i < trips && seconds < maxSeconds; i++)
        {
            seconds = Math.Min(maxSeconds, seconds * 2);
        }

        return TimeSpan.FromSeconds(Math.Min(maxSeconds, seconds));
    }

    public static CircuitBreakerTransition Evaluate(
        CircuitBreakerSnapshot snapshot,
        bool isSuccess,
        int? statusCode,
        bool isActiveProbe,
        DateTimeOffset now,
        CircuitOptions options)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);

        var utcNow = now.ToUniversalTime();

        if (isSuccess)
        {
            if (snapshot.Status == EndpointStatus.Active ||
                (snapshot.Status == EndpointStatus.CircuitOpen && isActiveProbe))
            {
                return new CircuitBreakerTransition(
                    EndpointStatus.Active,
                    0,
                    null,
                    0,
                    null,
                    null,
                    CircuitOpened: false,
                    EndpointDisabled: false);
            }

            // Late pre-outage 2xx must not bypass cooldown/probe on circuit_open or re-enable disabled endpoints.
            return new CircuitBreakerTransition(
                snapshot.Status,
                snapshot.ConsecutiveFailures,
                snapshot.CircuitOpenUntil,
                snapshot.CircuitTrips,
                snapshot.ProbeLockedUntil,
                snapshot.DisabledReason,
                CircuitOpened: false,
                EndpointDisabled: false);
        }

        var nextFailures = snapshot.ConsecutiveFailures + 1;

        if (snapshot.Status == EndpointStatus.Disabled)
        {
            return new CircuitBreakerTransition(
                EndpointStatus.Disabled,
                nextFailures,
                snapshot.CircuitOpenUntil,
                snapshot.CircuitTrips,
                snapshot.ProbeLockedUntil,
                snapshot.DisabledReason,
                CircuitOpened: false,
                EndpointDisabled: false);
        }

        if (statusCode == 410)
        {
            return new CircuitBreakerTransition(
                EndpointStatus.Disabled,
                nextFailures,
                null,
                snapshot.CircuitTrips,
                null,
                GoneDisabledReason,
                CircuitOpened: false,
                EndpointDisabled: true);
        }

        if (snapshot.Status == EndpointStatus.Active)
        {
            if (nextFailures >= options.FailureThreshold)
            {
                var cooldown = CalculateCooldown(1, options);
                return new CircuitBreakerTransition(
                    EndpointStatus.CircuitOpen,
                    nextFailures,
                    utcNow + cooldown,
                    1,
                    null,
                    null,
                    CircuitOpened: true,
                    EndpointDisabled: false);
            }

            return new CircuitBreakerTransition(
                EndpointStatus.Active,
                nextFailures,
                null,
                snapshot.CircuitTrips,
                null,
                null,
                CircuitOpened: false,
                EndpointDisabled: false);
        }

        // Status == CircuitOpen
        if (!isActiveProbe)
        {
            // Non-probe in-flight failure or stale probe must not escalate trips or overwrite cooldown.
            return new CircuitBreakerTransition(
                EndpointStatus.CircuitOpen,
                nextFailures,
                snapshot.CircuitOpenUntil,
                snapshot.CircuitTrips,
                snapshot.ProbeLockedUntil,
                null,
                CircuitOpened: false,
                EndpointDisabled: false);
        }

        var nextTrips = snapshot.CircuitTrips + 1;
        if (nextTrips > options.MaxTripsBeforeDisable)
        {
            return new CircuitBreakerTransition(
                EndpointStatus.Disabled,
                nextFailures,
                null,
                nextTrips,
                null,
                CircuitBrokenDisabledReason,
                CircuitOpened: false,
                EndpointDisabled: true);
        }

        var nextCooldown = CalculateCooldown(nextTrips, options);
        return new CircuitBreakerTransition(
            EndpointStatus.CircuitOpen,
            nextFailures,
            utcNow + nextCooldown,
            nextTrips,
            null,
            null,
            CircuitOpened: true,
            EndpointDisabled: false);
    }
}

