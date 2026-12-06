namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>
/// Applies the live warm-validation setting across every provider pool in one
/// client graph. The limit is read for each admission so a settings update can
/// lower the cap without rebuilding the pools; existing work is allowed to
/// finish and no replacement work is admitted until it falls below the new cap.
/// </summary>
public sealed class WarmValidationCoordinator(Func<int> concurrencyLimit)
{
    private static readonly TimeSpan DynamicLimitPollInterval = TimeSpan.FromMilliseconds(250);
    private readonly object _lock = new();
    private int _active;
    private TaskCompletionSource _released = NewSignal();

    public async ValueTask<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task signal;
            lock (_lock)
            {
                var limit = Math.Max(1, concurrencyLimit());
                if (_active < limit)
                {
                    _active++;
                    return new Lease(this);
                }
                signal = _released.Task;
            }

            try
            {
                await signal.WaitAsync(DynamicLimitPollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Re-check dynamic concurrencyLimit even when no lease released.
            }
        }
    }

    private void Release()
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            if (_active <= 0)
                throw new InvalidOperationException("Warm-validation lease released too many times.");
            _active--;
            signal = _released;
            _released = NewSignal();
        }
        signal.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease(WarmValidationCoordinator owner) : IDisposable
    {
        private WarmValidationCoordinator? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
