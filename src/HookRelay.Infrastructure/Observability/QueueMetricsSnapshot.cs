namespace HookRelay.Infrastructure.Observability;

public readonly record struct QueueMetricsValues(
    long PendingDeliveries,
    long ActiveEndpoints,
    long CircuitOpenEndpoints,
    long DisabledEndpoints);

public sealed class QueueMetricsSnapshot
{
    private readonly TimeProvider _timeProvider;
    private Snapshot? _current;

    public QueueMetricsSnapshot(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public void Update(
        long pendingDeliveries,
        long activeEndpoints,
        long circuitOpenEndpoints,
        long disabledEndpoints,
        TimeSpan stalenessThreshold)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(stalenessThreshold, TimeSpan.Zero);

        var next = new Snapshot(
            Math.Max(0, pendingDeliveries),
            Math.Max(0, activeEndpoints),
            Math.Max(0, circuitOpenEndpoints),
            Math.Max(0, disabledEndpoints),
            _timeProvider.GetUtcNow(),
            stalenessThreshold);

        Volatile.Write(ref _current, next);
    }

    public bool TryGetFresh(out QueueMetricsValues values)
    {
        var current = Volatile.Read(ref _current);
        if (current is null)
        {
            values = default;
            return false;
        }

        var age = _timeProvider.GetUtcNow() - current.UpdatedAt;
        if (age > current.StalenessThreshold)
        {
            values = default;
            return false;
        }

        values = new QueueMetricsValues(
            current.PendingDeliveries,
            current.ActiveEndpoints,
            current.CircuitOpenEndpoints,
            current.DisabledEndpoints);
        return true;
    }

    private sealed record Snapshot(
        long PendingDeliveries,
        long ActiveEndpoints,
        long CircuitOpenEndpoints,
        long DisabledEndpoints,
        DateTimeOffset UpdatedAt,
        TimeSpan StalenessThreshold);
}

