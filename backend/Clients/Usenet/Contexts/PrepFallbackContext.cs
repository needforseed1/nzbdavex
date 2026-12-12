using System.Collections.Concurrent;

namespace NzbWebDAV.Clients.Usenet.Contexts;

// Published once before the queue starts first-segment reads. The provider
// instances belong to this client, so a settings reload invalidates the hint.
internal sealed class PrepProviderHints
{
    public IReadOnlySet<MultiConnectionNntpClient>? Preferred { get; set; }
}

/// <summary>
/// Coordinates fallback ARTICLE/BODY work for one preparation run. Primary
/// requests remain unrestricted. Each fallback hostname starts with one
/// probation request and, after a clean response, may serve a small bounded
/// burst without consuming every warm connection configured for that host.
/// </summary>
internal sealed class PrepFallbackContext(
    IReadOnlySet<string>? optionalArticles = null,
    PrepProviderHints? hints = null) : IDisposable
{
    public bool IsPreferred(MultiConnectionNntpClient provider) => hints?.Preferred?.Contains(provider) == true;

    internal const int MaxConcurrentRequestsPerHost = 12;
    private static readonly TimeSpan CapacityRefreshInterval = TimeSpan.FromMilliseconds(25);

    private const int UnresponsiveTimeoutThreshold = 2;
    private readonly ConcurrentDictionary<string, HostAdmissionGate> _hosts =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<MultiConnectionNntpClient, int> _providerTimeouts = new();
    private readonly ConcurrentDictionary<MultiConnectionNntpClient, byte> _responsiveProviders = new();
    private int _disposed;
    private int _confirmationStarted;

    // One required article can establish that preparation cannot succeed.
    // Never fan out every file of a damaged upload or spend this on a PAR2 index.
    public bool TryStartConfirmation(string segmentId) =>
        optionalArticles?.Contains(segmentId) != true &&
        Interlocked.CompareExchange(ref _confirmationStarted, 1, 0) == 0;

    public async ValueTask<PrepFallbackLease?> EnterAsync(
        MultiConnectionNntpClient provider,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_providerTimeouts.TryGetValue(provider, out var timeouts) &&
            timeouts >= UnresponsiveTimeoutThreshold)
            return null;
        return await GetHost(provider)
            .EnterAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public void MarkResponsive(MultiConnectionNntpClient provider)
    {
        _responsiveProviders.TryAdd(provider, 0);
        _providerTimeouts.TryRemove(provider, out _);
        GetHost(provider).MarkResponsive();
    }

    /// <summary>
    /// Tracks consecutive timeouts for a fallback provider that has never
    /// responded during this prep run. A single stalled socket does not poison
    /// sibling accounts on the same host, while a blackholed provider stops
    /// consuming probation windows for every remaining file after repeated
    /// timeouts.
    /// </summary>
    public void RecordTimeout(MultiConnectionNntpClient provider)
    {
        if (_responsiveProviders.ContainsKey(provider)) return;
        _providerTimeouts.AddOrUpdate(provider, 1, static (_, count) => count + 1);
    }

    /// <summary>
    /// Marks every configured account using this hostname unavailable for the
    /// rest of the prep run. Returns true only to the first failing request;
    /// concurrent siblings are peer-aborted rather than counted as additional
    /// provider timeouts.
    /// </summary>
    public bool MarkUnavailable(MultiConnectionNntpClient provider) =>
        GetHost(provider).MarkUnavailable();

    private HostAdmissionGate GetHost(MultiConnectionNntpClient provider)
    {
        var host = _hosts.GetOrAdd(provider.Host, static _ => new HostAdmissionGate());
        host.ObserveCapacity(provider.MaxConnections);
        return host;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var host in _hosts.Values) host.Dispose();
        _hosts.Clear();
    }

    internal sealed class PrepFallbackLease(
        HostAdmissionGate owner,
        CancellationToken hostFailureToken) : IDisposable
    {
        private HostAdmissionGate? _owner = owner;

        public CancellationToken HostFailureToken { get; } = hostFailureToken;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Exit();
    }

    internal sealed class HostAdmissionGate : IDisposable
    {
        private readonly SemaphoreSlim _slots = new(1, MaxConcurrentRequestsPerHost);
        private readonly CancellationTokenSource _failureCts = new();
        private int _admissionLimit = 1;
        private int _maximumObservedCapacity = 1;
        private int _responsive;
        private int _unavailable;
        private int _disposed;

        public async ValueTask<PrepFallbackLease?> EnterAsync(
            CancellationToken cancellationToken)
        {
            while (true)
            {
                if (Volatile.Read(ref _unavailable) != 0) return null;
                if (await _slots.WaitAsync(CapacityRefreshInterval, cancellationToken)
                        .ConfigureAwait(false))
                {
                    if (Volatile.Read(ref _unavailable) != 0)
                    {
                        _slots.Release();
                        return null;
                    }

                    return new PrepFallbackLease(this, _failureCts.Token);
                }
            }
        }

        public void MarkResponsive()
        {
            if (Volatile.Read(ref _unavailable) != 0 ||
                Interlocked.Exchange(ref _responsive, 1) != 0)
                return;

            RaiseAdmissionLimit();
        }

        public void ObserveCapacity(int maximumConnections)
        {
            var observed = Math.Clamp(
                maximumConnections,
                1,
                MaxConcurrentRequestsPerHost);
            while (true)
            {
                var current = Volatile.Read(ref _maximumObservedCapacity);
                if (observed <= current) break;
                if (Interlocked.CompareExchange(
                        ref _maximumObservedCapacity,
                        observed,
                        current) == current)
                    break;
            }

            if (Volatile.Read(ref _responsive) != 0) RaiseAdmissionLimit();
        }

        private void RaiseAdmissionLimit()
        {
            var desired = Volatile.Read(ref _maximumObservedCapacity);
            while (true)
            {
                var current = Volatile.Read(ref _admissionLimit);
                if (desired <= current) return;
                if (Interlocked.CompareExchange(
                        ref _admissionLimit,
                        desired,
                        current) != current)
                    continue;
                _slots.Release(desired - current);
                return;
            }
        }

        public bool MarkUnavailable()
        {
            if (Interlocked.CompareExchange(ref _unavailable, 1, 0) != 0)
                return false;

            try
            {
                _failureCts.Cancel();
            }
            catch (AggregateException)
            {
                // Cancellation is advisory. Individual attempts still retain
                // their own bounded command deadline if a callback misbehaves.
            }

            return true;
        }

        public void Exit()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                _slots.Release();
            }
            catch (ObjectDisposedException)
            {
                // The prep context already ended while a stream finished unwinding.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _failureCts.Dispose();
            _slots.Dispose();
        }
    }
}
