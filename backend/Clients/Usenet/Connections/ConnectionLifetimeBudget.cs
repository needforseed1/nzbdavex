using NzbWebDAV.Clients.Usenet.Concurrency;

namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>
/// Bounds NNTP sockets and connection handshakes across every provider pool and
/// across client-graph reloads. A successful reservation remains charged until
/// the owning pool disposes the corresponding connection.
/// </summary>
public sealed class ConnectionLifetimeBudget
{
    private readonly SemaphoreSlim _connectionSlots;
    private readonly SemaphoreSlim _standardConnectionSlots;
    private readonly object _handshakeLock = new();
    private readonly LinkedList<TaskCompletionSource> _highHandshakeWaiters = [];
    private readonly LinkedList<TaskCompletionSource> _lowHandshakeWaiters = [];
    private int _activeCreations;
    private int _activeForegroundCreations;
    private int _activeSpeculativeCreations;
    private readonly int _maxConnections;
    private readonly int _maxConcurrentCreations;
    private readonly int _maxConcurrentForegroundCreations;
    private readonly int _maxConcurrentSpeculativeCreations;
    private int _foregroundWaiters;

    public ConnectionLifetimeBudget(int maxConnections, int maxConcurrentCreations)
    {
        if (maxConnections <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        if (maxConcurrentCreations <= 0 || maxConcurrentCreations > maxConnections)
            throw new ArgumentOutOfRangeException(nameof(maxConcurrentCreations));

        _maxConnections = maxConnections;
        _maxConcurrentCreations = maxConcurrentCreations;
        _maxConcurrentSpeculativeCreations = maxConcurrentCreations == 1
            ? 1
            : Math.Max(1, maxConcurrentCreations / 4);
        _maxConcurrentForegroundCreations = maxConcurrentCreations == 1
            ? 1
            : maxConcurrentCreations - _maxConcurrentSpeculativeCreations;
        _connectionSlots = new SemaphoreSlim(maxConnections, maxConnections);
        _standardConnectionSlots = new SemaphoreSlim(maxConnections, maxConnections);
    }

    internal int ReservedConnections => _maxConnections - _connectionSlots.CurrentCount;
    internal int ActiveCreations => Volatile.Read(ref _activeCreations);
    internal int ActiveSpeculativeCreations => Volatile.Read(ref _activeSpeculativeCreations);
    internal int ForegroundWaiters => Volatile.Read(ref _foregroundWaiters);
    internal int PlaybackCreationWaiters
    {
        get { lock (_handshakeLock) return _highHandshakeWaiters.Count; }
    }
    internal int BackgroundCreationWaiters
    {
        get { lock (_handshakeLock) return _lowHandshakeWaiters.Count; }
    }
    internal int AvailableStandardCapacity => _standardConnectionSlots.CurrentCount;

    internal async ValueTask<CreationReservation> ReserveCreationAsync(CancellationToken cancellationToken)
        => await ReserveCreationAsync(useRecoveryCapacity: false, cancellationToken).ConfigureAwait(false);

    internal async ValueTask<CreationReservation> ReserveCreationAsync(
        bool useRecoveryCapacity,
        CancellationToken cancellationToken)
        => await ReserveCreationAsync(useRecoveryCapacity, SemaphorePriority.Low, cancellationToken)
            .ConfigureAwait(false);

    internal async ValueTask<CreationReservation> ReserveCreationAsync(
        bool useRecoveryCapacity,
        SemaphorePriority priority,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _foregroundWaiters);
        try
        {
            // A task that is only waiting for handshake capacity must not consume
            // one of the longer-lived socket reservations. With the opposite
            // ordering, a saturated handshake gate could let queued attempts claim
            // every remaining socket slot without starting a single connection.
            await AcquireForegroundHandshakeAsync(priority, cancellationToken).ConfigureAwait(false);
            try
            {
                if (!useRecoveryCapacity)
                    await _standardConnectionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await _connectionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return new CreationReservation(this, !useRecoveryCapacity, speculative: false);
                }
                catch
                {
                    if (!useRecoveryCapacity) _standardConnectionSlots.Release();
                    throw;
                }
            }
            catch
            {
                ReleaseHandshake(speculative: false);
                throw;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _foregroundWaiters);
        }
    }

    private async Task AcquireForegroundHandshakeAsync(
        SemaphorePriority priority, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LinkedListNode<TaskCompletionSource> waiter;
        lock (_handshakeLock)
        {
            // Admit both handshake quotas together. With sequential gates, low
            // priority work can own the foreground quota while still waiting for
            // the global quota, preventing playback from taking the next slot.
            if (_activeCreations < _maxConcurrentCreations &&
                _activeForegroundCreations < _maxConcurrentForegroundCreations)
            {
                _activeCreations++;
                _activeForegroundCreations++;
                return;
            }

            var queue = priority == SemaphorePriority.High
                ? _highHandshakeWaiters : _lowHandshakeWaiters;
            waiter = queue.AddLast(new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously));
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_handshakeLock)
            {
                // If admission won the race, the caller owns the permit and its
                // normal cancellation cleanup releases it after the socket wait.
                if (waiter.List is not { } queue) return;
                queue.Remove(waiter);
                waiter.Value.TrySetCanceled(cancellationToken);
            }
        });
        await waiter.Value.Task.ConfigureAwait(false);
    }

    private bool TryAcquireSpeculativeHandshake()
    {
        lock (_handshakeLock)
        {
            if (_activeCreations >= _maxConcurrentCreations ||
                _activeSpeculativeCreations >= _maxConcurrentSpeculativeCreations)
                return false;
            _activeCreations++;
            _activeSpeculativeCreations++;
            return true;
        }
    }

    private void ReleaseHandshake(bool speculative)
    {
        lock (_handshakeLock)
        {
            _activeCreations--;
            if (speculative) _activeSpeculativeCreations--;
            else _activeForegroundCreations--;

            while (_activeCreations < _maxConcurrentCreations &&
                   _activeForegroundCreations < _maxConcurrentForegroundCreations)
            {
                // Playback wins the next admission; running handshakes are never
                // interrupted. Background work resumes as soon as no playback is
                // queued, retaining its separate speculative warming quota.
                var queue = _highHandshakeWaiters.Count > 0
                    ? _highHandshakeWaiters : _lowHandshakeWaiters;
                if (queue.First is not { } waiter) break;
                queue.RemoveFirst();
                _activeCreations++;
                _activeForegroundCreations++;
                waiter.Value.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Reserves immediately available capacity for speculative background work.
    /// Prewarming must never queue ahead of a real acquisition or wait for a
    /// provider that is already using the application-wide socket budget.
    /// </summary>
    internal bool TryReserveCreation(out CreationReservation reservation)
        => TryReserveCreation(
            useRecoveryCapacity: false,
            allowWhileForegroundWaiting: false,
            out reservation);

    internal bool TryReserveCreation(
        bool useRecoveryCapacity,
        bool allowWhileForegroundWaiting,
        out CreationReservation reservation)
    {
        reservation = null!;
        var foregroundWaiting = Volatile.Read(ref _foregroundWaiters) > 0;
        if (!allowWhileForegroundWaiting && foregroundWaiting)
            return false;
        if (allowWhileForegroundWaiting &&
            foregroundWaiting &&
            !useRecoveryCapacity &&
            _standardConnectionSlots.CurrentCount <= _maxConcurrentForegroundCreations)
            return false;
        if (!TryAcquireSpeculativeHandshake()) return false;

        var standardReserved = false;
        if (!useRecoveryCapacity)
        {
            if (!_standardConnectionSlots.Wait(0))
            {
                ReleaseHandshake(speculative: true);
                return false;
            }
            standardReserved = true;
        }

        foregroundWaiting = Volatile.Read(ref _foregroundWaiters) > 0;
        if ((!allowWhileForegroundWaiting && foregroundWaiting) ||
            (allowWhileForegroundWaiting &&
             foregroundWaiting &&
             !useRecoveryCapacity &&
             _standardConnectionSlots.CurrentCount < _maxConcurrentForegroundCreations) ||
            !_connectionSlots.Wait(0))
        {
            if (standardReserved) _standardConnectionSlots.Release();
            ReleaseHandshake(speculative: true);
            return false;
        }

        if (!allowWhileForegroundWaiting && Volatile.Read(ref _foregroundWaiters) > 0)
        {
            _connectionSlots.Release();
            if (standardReserved) _standardConnectionSlots.Release();
            ReleaseHandshake(speculative: true);
            return false;
        }

        reservation = new CreationReservation(
            this,
            standardReserved,
            speculative: true);
        return true;
    }

    internal bool TryReserveStandardCapacity(int count, out IDisposable reservation)
    {
        reservation = EmptyReservation.Instance;
        if (count <= 0) return true;

        var acquired = 0;
        while (acquired < count && _standardConnectionSlots.Wait(0))
            acquired++;
        if (acquired != count)
        {
            if (acquired > 0) _standardConnectionSlots.Release(acquired);
            return false;
        }

        reservation = new StandardCapacityReservation(_standardConnectionSlots, count);
        return true;
    }

    public void ReleaseConnection(bool usedRecoveryCapacity = false)
    {
        _connectionSlots.Release();
        if (!usedRecoveryCapacity) _standardConnectionSlots.Release();
    }

    internal sealed class CreationReservation : IDisposable
    {
        private ConnectionLifetimeBudget? _owner;
        private readonly bool _standardReserved;
        private readonly bool _speculative;

        public CreationReservation(
            ConnectionLifetimeBudget owner,
            bool standardReserved,
            bool speculative)
        {
            _owner = owner;
            _standardReserved = standardReserved;
            _speculative = speculative;
        }

        /// <summary>
        /// Transfers the lifetime slot to the newly created connection while
        /// releasing the shorter-lived handshake slot.
        /// </summary>
        public void Commit()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is null) return;
            current.ReleaseHandshake(_speculative);
        }

        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null);
            if (current is null) return;
            current.ReleaseHandshake(_speculative);
            current._connectionSlots.Release();
            if (_standardReserved) current._standardConnectionSlots.Release();
        }
    }

    private sealed class StandardCapacityReservation(
        SemaphoreSlim slots,
        int count) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose()
        {
            Interlocked.Exchange(ref _slots, null)?.Release(count);
        }
    }

    private sealed class EmptyReservation : IDisposable
    {
        public static readonly EmptyReservation Instance = new();

        public void Dispose()
        {
        }
    }
}
