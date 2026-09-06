namespace NzbWebDAV.Clients.Usenet.Connections;

/// <summary>
/// Disposable wrapper that automatically returns a borrowed connection to the
/// originating <see cref="ConnectionPool{T}"/>.
///
/// Note: This class was authored by ChatGPT 3o
/// </summary>
public sealed class ConnectionLock<T> : IDisposable
{
    private readonly Action<T> _syncReturn;
    private readonly Action<T, string> _syncDestroy;
    private T? _connection;
    private int _disposed; // 0 == false, 1 == true
    private int _replace; // 0 == false, 1 == true
    private string? _replacementReason;

    internal ConnectionLock
    (
        T connection,
        Action<T> syncReturn,
        Action<T, string> syncDestroy
    )
    {
        _connection = connection;
        _syncReturn = syncReturn;
        _syncDestroy = syncDestroy;
    }

    public T Connection
        => _connection ?? throw new ObjectDisposedException(nameof(ConnectionLock<T>));

    /// <summary>
    /// Marks the underlying connection to be replaced. When this lock is disposed,
    /// the underlying connection will be destroyed instead of returned to the pool.
    /// </summary>
    public void Replace()
        => Replace("lease-replaced");

    /// <summary>Marks replacement with a fixed diagnostic reason, never server text.</summary>
    public void Replace(string reason)
    {
        Interlocked.CompareExchange(ref _replacementReason, reason, null);
        Volatile.Write(ref _replace, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return; // already done
        var conn = Interlocked.Exchange(ref _connection, default);
        if (conn is not null)
        {
            var replace = Volatile.Read(ref _replace) == 1;
            if (replace)
                _syncDestroy(conn, _replacementReason ?? "lease-replaced");
            else
                _syncReturn(conn);
        }

        GC.SuppressFinalize(this);
    }
}
