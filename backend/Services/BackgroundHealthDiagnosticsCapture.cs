namespace NzbWebDAV.Services;

/// <summary>
/// Attempt counters for one background verification, including retries and fallback.
/// Attempted includes work admitted to a provider even when connection acquisition fails;
/// Received counts valid availability responses, and WorkMs includes acquisition waits.
/// </summary>
public sealed class BackgroundHealthDiagnosticsCapture : IDisposable
{
    private static readonly AsyncLocal<BackgroundHealthDiagnosticsCapture?> Current = new();
    private readonly BackgroundHealthDiagnosticsCapture? _previous;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, BackgroundHealthProviderDiagnostics> _providers = new();
    private bool _disposed;

    private BackgroundHealthDiagnosticsCapture()
    {
        _previous = Current.Value;
        Current.Value = this;
    }

    public static BackgroundHealthDiagnosticsCapture Begin() => new();

    internal static bool IsActive => Current.Value is not null;

    internal static void Record(
        string providerId, string host, long attempted, long received,
        long found, long missing, long failures, long workMs)
    {
        var capture = Current.Value;
        if (capture is null) return;
        lock (capture._lock)
        {
            if (capture._disposed) return;
            var previous = capture._providers.GetValueOrDefault(providerId);
            capture._providers[providerId] = new BackgroundHealthProviderDiagnostics(
                providerId, host,
                (previous?.Attempted ?? 0) + attempted,
                (previous?.Received ?? 0) + received,
                (previous?.Found ?? 0) + found,
                (previous?.Missing ?? 0) + missing,
                (previous?.Failures ?? 0) + failures,
                (previous?.WorkMs ?? 0) + workMs);
        }
    }

    public IReadOnlyList<BackgroundHealthProviderDiagnostics> Snapshot()
    {
        lock (_lock)
            return _providers.Values.OrderBy(x => x.Host, StringComparer.Ordinal)
                .ThenBy(x => x.ProviderId, StringComparer.Ordinal).ToArray();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Current.Value = _previous;
    }
}

public sealed record BackgroundHealthProviderDiagnostics(
    string ProviderId,
    string Host,
    long Attempted,
    long Received,
    long Found,
    long Missing,
    long Failures,
    long WorkMs);
