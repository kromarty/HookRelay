namespace HookRelay.Worker;

public sealed class EndpointConcurrencyLimiter
{
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, EndpointSlotState> _states = [];

    public int TrackedEndpointCount
    {
        get
        {
            lock (_lock)
            {
                return _states.Count;
            }
        }
    }

    public void RegisterClaimed(Guid endpointId, int maxConcurrency)
    {
        var effectiveMax = Math.Max(1, maxConcurrency);

        lock (_lock)
        {
            if (!_states.TryGetValue(endpointId, out var state))
            {
                state = new EndpointSlotState { MaxConcurrency = effectiveMax };
                _states[endpointId] = state;
            }
            else
            {
                state.MaxConcurrency = effectiveMax;
            }

            state.ClaimedCount++;
            DrainWaitersLocked(state);
        }
    }

    public bool UnregisterClaimed(Guid endpointId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(endpointId, out var state))
            {
                return false;
            }

            var wasSaturated = state.ClaimedCount >= state.MaxConcurrency;

            if (state.ClaimedCount > 0)
            {
                state.ClaimedCount--;
            }

            CleanupIfIdleLocked(endpointId, state);
            return wasSaturated;
        }
    }

    public bool HasSaturatedEndpoint()
    {
        lock (_lock)
        {
            foreach (var state in _states.Values)
            {
                if (state.ClaimedCount >= state.MaxConcurrency)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public (IReadOnlyDictionary<Guid, int>? Snapshot, bool HasSaturatedEndpoint) GetClaimedCountsSnapshotWithSaturation()
    {
        lock (_lock)
        {
            if (_states.Count == 0)
            {
                return (null, false);
            }

            Dictionary<Guid, int>? snapshot = null;
            var hasSaturated = false;

            foreach (var (endpointId, state) in _states)
            {
                if (state.ClaimedCount > 0)
                {
                    snapshot ??= new Dictionary<Guid, int>(_states.Count);
                    snapshot[endpointId] = state.ClaimedCount;

                    if (state.ClaimedCount >= state.MaxConcurrency)
                    {
                        hasSaturated = true;
                    }
                }
            }

            return (snapshot, hasSaturated);
        }
    }

    public ValueTask<IDisposable> AcquireSendSlotAsync(
        Guid endpointId,
        int maxConcurrency,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IDisposable>(cancellationToken);
        }

        var effectiveMax = Math.Max(1, maxConcurrency);
        TaskCompletionSource<bool> waiterTcs;

        lock (_lock)
        {
            if (!_states.TryGetValue(endpointId, out var state))
            {
                state = new EndpointSlotState { MaxConcurrency = effectiveMax };
                _states[endpointId] = state;
            }
            else
            {
                state.MaxConcurrency = effectiveMax;
            }

            DrainWaitersLocked(state);

            if (state.Waiters.Count == 0 && state.ActiveSendCount < state.MaxConcurrency)
            {
                state.ActiveSendCount++;
                return ValueTask.FromResult<IDisposable>(new SendSlotLease(this, endpointId));
            }

            waiterTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.Waiters.Enqueue(waiterTcs);
        }

        return WaitForSlotAsync(endpointId, waiterTcs, cancellationToken);
    }

    private async ValueTask<IDisposable> WaitForSlotAsync(
        Guid endpointId,
        TaskCompletionSource<bool> waiterTcs,
        CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(
            static state =>
            {
                var (limiter, epId, tcs, ct) = ((EndpointConcurrencyLimiter, Guid, TaskCompletionSource<bool>, CancellationToken))state!;
                limiter.CancelWaiter(epId, tcs, ct);
            },
            (this, endpointId, waiterTcs, cancellationToken));

        await waiterTcs.Task;

        if (cancellationToken.IsCancellationRequested)
        {
            ReleaseSendSlot(endpointId);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return new SendSlotLease(this, endpointId);
    }

    private void CancelWaiter(
        Guid endpointId,
        TaskCompletionSource<bool> waiterTcs,
        CancellationToken cancellationToken)
    {
        if (!waiterTcs.TrySetCanceled(cancellationToken))
        {
            return;
        }

        lock (_lock)
        {
            if (_states.TryGetValue(endpointId, out var state))
            {
                CleanupIfIdleLocked(endpointId, state);
            }
        }
    }

    private void ReleaseSendSlot(Guid endpointId)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(endpointId, out var state))
            {
                return;
            }

            if (state.ActiveSendCount > 0)
            {
                state.ActiveSendCount--;
            }

            DrainWaitersLocked(state);
            CleanupIfIdleLocked(endpointId, state);
        }
    }

    private static void DrainWaitersLocked(EndpointSlotState state)
    {
        while (state.ActiveSendCount < state.MaxConcurrency && state.Waiters.Count > 0)
        {
            var waiter = state.Waiters.Dequeue();
            if (waiter.TrySetResult(true))
            {
                state.ActiveSendCount++;
            }
        }
    }

    private void CleanupIfIdleLocked(Guid endpointId, EndpointSlotState state)
    {
        if (state.ClaimedCount == 0 && state.ActiveSendCount == 0 && state.Waiters.Count == 0)
        {
            _states.Remove(endpointId);
        }
    }

    private sealed class EndpointSlotState
    {
        public int ClaimedCount { get; set; }

        public int ActiveSendCount { get; set; }

        public int MaxConcurrency { get; set; } = 1;

        public Queue<TaskCompletionSource<bool>> Waiters { get; } = new();
    }

    private sealed class SendSlotLease(EndpointConcurrencyLimiter limiter, Guid endpointId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                limiter.ReleaseSendSlot(endpointId);
            }
        }
    }
}

