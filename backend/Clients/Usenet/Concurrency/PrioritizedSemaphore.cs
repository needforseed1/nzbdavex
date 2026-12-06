namespace NzbWebDAV.Clients.Usenet.Concurrency;

/// <summary>
/// This semaphore maintains two separate queues for waiters:
///   1. A high-priority queue
///   2. A low-priority queue
///
/// Urgent high-priority waiters, reads a player is blocked on, are served
/// before other high-priority waiters, in arrival order among themselves.
///
/// When there are both high- and low- priority waiters in their respective queues,
/// weighted scheduling chooses which to release, subject to playback reservation.
/// Reservation applies only while high-priority work is active or waiting.
///
/// These configurable odds prevent the high-priority queue from fully starving the
/// low-priority queue.
/// </summary>
public class PrioritizedSemaphore : IDisposable
{
    private readonly LinkedList<TaskCompletionSource<bool>> _urgentWaiters = [];
    private readonly LinkedList<TaskCompletionSource<bool>> _highPriorityWaiters = [];
    private readonly LinkedList<TaskCompletionSource<bool>> _lowPriorityWaiters = [];
    private SemaphorePriorityOdds _priorityOdds;
    private int _maxAllowed;
    private readonly int _highPriorityReserve;
    private int _urgentReserve;
    private int _enteredCount;
    private int _highPriorityEnteredCount;
    private int _urgentEnteredCount;
    private bool _disposed = false;
    private readonly Lock _lock = new();
    private int _accumulatedOdds;

    public PrioritizedSemaphore(
        int initialAllowed,
        int maxAllowed,
        SemaphorePriorityOdds? priorityOdds = null,
        int highPriorityReserve = 0,
        int urgentReserve = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialAllowed);
        ArgumentOutOfRangeException.ThrowIfNegative(maxAllowed);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(initialAllowed, maxAllowed);
        ArgumentOutOfRangeException.ThrowIfNegative(highPriorityReserve);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(highPriorityReserve, maxAllowed);
        ArgumentOutOfRangeException.ThrowIfNegative(urgentReserve);
        _priorityOdds = priorityOdds ?? new SemaphorePriorityOdds { HighPriorityOdds = 100 };
        _highPriorityReserve = highPriorityReserve;
        _urgentReserve = urgentReserve;
        _enteredCount = maxAllowed - initialAllowed;
        _maxAllowed = maxAllowed;
    }

    public Task WaitAsync(
        SemaphorePriority priority, CancellationToken cancellationToken = default, bool urgent = false)
    {
        var isUrgent = urgent && priority == SemaphorePriority.High;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (HighWaiterCount == 0 && _lowPriorityWaiters.Count == 0
                && CanAdmitUnsafe(priority, isUrgent))
            {
                _enteredCount++;
                if (priority == SemaphorePriority.High) _highPriorityEnteredCount++;
                if (isUrgent) _urgentEnteredCount++;
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = priority == SemaphorePriority.Low ? _lowPriorityWaiters
                : isUrgent ? _urgentWaiters
                : _highPriorityWaiters;
            var node = queue.AddLast(tcs);
            DrainWaiters();

            if (cancellationToken.CanBeCanceled && !tcs.Task.IsCompleted)
            {
                var registration = cancellationToken.Register(() =>
                {
                    lock (_lock)
                    {
                        // Admission and cancellation both remove the node under this lock.
                        if (node.List is null) return;
                        queue.Remove(node);
                        tcs.TrySetCanceled(cancellationToken);
                        // Cancelling the last playback waiter removes its reservation.
                        DrainWaiters();
                    }
                });
                _ = tcs.Task.ContinueWith(_ => registration.Dispose(), TaskScheduler.Default);
            }

            return tcs.Task;
        }
    }

    private int HighWaiterCount => _urgentWaiters.Count + _highPriorityWaiters.Count;

    public void Release(SemaphorePriority priority) => Release(priority, urgent: false);

    public void Release(SemaphorePriority priority, bool urgent)
    {
        var isUrgent = urgent && priority == SemaphorePriority.High;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var owned = priority == SemaphorePriority.High
                ? _highPriorityEnteredCount
                : _enteredCount - _highPriorityEnteredCount;
            if (owned <= 0)
                throw new InvalidOperationException("The semaphore cannot be further released.");
            _enteredCount--;
            if (priority == SemaphorePriority.High) _highPriorityEnteredCount--;
            if (isUrgent && _urgentEnteredCount > 0) _urgentEnteredCount--;
            DrainWaiters();
        }
    }

    // Called with _lock held. More than one slot can become available when
    // playback ends, a waiter cancels, or the provider's capacity increases.
    private void DrainWaiters()
    {
        while (!_disposed && _enteredCount < _maxAllowed)
        {
            var urgentAllowed = _urgentWaiters.Count > 0;
            var regularHighAllowed = _highPriorityWaiters.Count > 0
                && CanAdmitNonUrgentHighUnsafe();
            var highAllowed = urgentAllowed || regularHighAllowed;
            var lowAllowed = _lowPriorityWaiters.Count > 0
                && GetAvailableCount(SemaphorePriority.Low) > 0;
            if (!highAllowed && !lowAllowed) return;

            var priority = highAllowed ? SemaphorePriority.High : SemaphorePriority.Low;
            if (highAllowed && lowAllowed)
            {
                _accumulatedOdds += _priorityOdds.LowPriorityOdds;
                if (_accumulatedOdds >= 100)
                {
                    priority = SemaphorePriority.Low;
                    _accumulatedOdds -= 100;
                }
            }

            var admitUrgent = priority == SemaphorePriority.High && urgentAllowed;
            var queue = priority == SemaphorePriority.Low ? _lowPriorityWaiters
                : admitUrgent ? _urgentWaiters
                : _highPriorityWaiters;
            var waiter = queue.First!.Value;
            queue.RemoveFirst();
            _enteredCount++;
            if (priority == SemaphorePriority.High) _highPriorityEnteredCount++;
            if (admitUrgent) _urgentEnteredCount++;
            waiter.TrySetResult(true);
        }
    }

    private bool CanAdmitUnsafe(SemaphorePriority priority, bool isUrgent)
    {
        if (_enteredCount >= _maxAllowed) return false;
        if (priority == SemaphorePriority.Low) return GetAvailableCount(SemaphorePriority.Low) > 0;
        return isUrgent || CanAdmitNonUrgentHighUnsafe();
    }

    private bool CanAdmitNonUrgentHighUnsafe()
    {
        if (_urgentReserve <= 0) return true;
        var effectiveReserve = Math.Min(_urgentReserve, Math.Max(0, _maxAllowed - 1));
        var nonUrgentHighLimit = _maxAllowed - effectiveReserve;
        var nonUrgentHighEntered = _highPriorityEnteredCount - _urgentEnteredCount;
        return nonUrgentHighEntered < nonUrgentHighLimit;
    }

    public int GetAvailableCount(SemaphorePriority priority)
    {
        lock (_lock)
        {
            var free = Math.Max(0, _maxAllowed - _enteredCount);
            return priority == SemaphorePriority.High
                ? free
                : Math.Min(free, Math.Max(0, GetPriorityLimit(priority)
                    - (_enteredCount - _highPriorityEnteredCount)));
        }
    }

    public int GetAllowedCount(SemaphorePriority priority)
    {
        lock (_lock)
        {
            return GetPriorityLimit(priority);
        }
    }

    private int GetPriorityLimit(SemaphorePriority priority)
    {
        if (priority == SemaphorePriority.High
            || (_highPriorityEnteredCount == 0 && HighWaiterCount == 0))
            return _maxAllowed;

        // This is the background concurrency ceiling, not a ceiling on total
        // occupancy. Active playback therefore counts toward its reservation.
        // Existing background leases drain normally when playback starts.
        var effectiveReserve = Math.Min(_highPriorityReserve, Math.Max(0, _maxAllowed - 1));
        return _maxAllowed - effectiveReserve;
    }

    public void UpdateMaxAllowed(int newMaxAllowed, int? newUrgentReserve = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(newMaxAllowed);
        if (newUrgentReserve.HasValue) ArgumentOutOfRangeException.ThrowIfNegative(newUrgentReserve.Value);
        lock (_lock)
        {
            _maxAllowed = newMaxAllowed;
            if (newUrgentReserve.HasValue) _urgentReserve = newUrgentReserve.Value;
            DrainWaiters();
        }
    }

    public void UpdatePriorityOdds(SemaphorePriorityOdds newPriorityOdds)
    {
        lock (_lock)
        {
            _priorityOdds = newPriorityOdds;
        }
    }

    public void Dispose()
    {
        List<TaskCompletionSource<bool>> waitersToCancel;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            waitersToCancel = _urgentWaiters.Concat(_highPriorityWaiters).Concat(_lowPriorityWaiters).ToList();
            _urgentWaiters.Clear();
            _highPriorityWaiters.Clear();
            _lowPriorityWaiters.Clear();
        }

        foreach (var tcs in waitersToCancel)
            tcs.TrySetException(new ObjectDisposedException(nameof(PrioritizedSemaphore)));
    }

}
