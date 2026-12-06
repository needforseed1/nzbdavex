namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>Operation-scoped admission shared by every provider, probe and retry.</summary>
internal sealed class BackgroundHealthBudget(Func<int> connections)
{
    private static readonly AsyncLocal<BackgroundHealthBudget?> Context = new();
    private static readonly AsyncLocal<bool> PermitAlreadyHeld = new();
    private readonly object _sync = new();
    private int _active;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BackgroundHealthBudget(int connections) : this(() => connections) { }

    public static BackgroundHealthBudget? Current => Context.Value;

    internal static bool IsPermitHeldByCaller => PermitAlreadyHeld.Value;

    internal int Limit => Math.Clamp(connections(), 1, 64);

    internal static IDisposable SuppressNestedAcquisition()
    {
        var previous = PermitAlreadyHeld.Value;
        PermitAlreadyHeld.Value = true;
        return new Release(() => PermitAlreadyHeld.Value = previous);
    }

    public IDisposable Enter()
    {
        var previous = Context.Value;
        Context.Value = this;
        return new Release(() => Context.Value = previous);
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task changed;
            lock (_sync)
            {
                if (_active < Math.Clamp(connections(), 1, 64))
                {
                    _active++;
                    return new Release(ReleaseSlot);
                }
                changed = _changed.Task;
            }
            // Also observe a raised limit when no borrowed connection returns.
            try { await changed.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    private void ReleaseSlot()
    {
        lock (_sync)
        {
            _active--;
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class Release(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }
}
