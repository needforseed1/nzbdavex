namespace NzbWebDAV.Services;

/// <summary>
/// Holds integrity reports until a playback write succeeds. A nested discard
/// scope excludes bytes read only to position a stream within an article.
/// </summary>
internal sealed class PlaybackZeroFillScope : IDisposable
{
    private static readonly AsyncLocal<PlaybackZeroFillScope?> CurrentScope = new();
    private readonly object _lock = new();
    private readonly PlaybackZeroFillScope? _previous = CurrentScope.Value;
    private readonly bool _discard;
    private List<(Action<int> Report, int Bytes)>? _pending;
    private bool _closed;

    public PlaybackZeroFillScope(bool discard = false)
    {
        _discard = discard;
        CurrentScope.Value = this;
    }

    public static void Record(Action<int> report, int bytes)
    {
        if (CurrentScope.Value is not { } scope)
        {
            report(bytes);
            return;
        }

        lock (scope._lock)
        {
            if (!scope._discard && !scope._closed)
                (scope._pending ??= []).Add((report, bytes));
        }
    }

    public void Commit()
    {
        List<(Action<int> Report, int Bytes)>? pending;
        lock (_lock)
        {
            _closed = true;
            pending = _pending;
            _pending = null;
        }
        if (pending is null) return;
        foreach (var (report, bytes) in pending) report(bytes);
    }

    public void Dispose()
    {
        // Child execution contexts may outlive the transfer that created them.
        // Late reads cannot change the integrity result of that finished write.
        lock (_lock)
        {
            _closed = true;
            _pending = null;
        }
        CurrentScope.Value = _previous;
    }
}
