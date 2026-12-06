using UsenetSharp.Concurrency;
using UsenetSharp.Exceptions;

namespace UsenetSharp.Clients;

public partial class UsenetClient
{
    private static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromSeconds(10);

    private void CleanupConnection(bool reinitialize = true)
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        _reader?.Dispose();
        _writer?.Dispose();
        _stream?.Dispose();
        _tcpClient?.Dispose();
        _commandLock?.Dispose();
        _cts?.Dispose();

        _reader = null;
        _writer = null;
        _stream = null;
        _tcpClient = null;
        if (reinitialize)
        {
            _commandLock = new AsyncSemaphore(1);
            _cts = new CancellationTokenSource();
        }
        lock (this)
        {
            _backgroundException = null;
        }
    }

    private void ReleaseCommandLockSafe()
    {
        try
        {
            _commandLock?.Release();
        }
        catch (ObjectDisposedException)
        {
            // Connection was disposed while an in-flight background body pump finished.
        }
    }

    private int ParseResponseCode(string? response)
    {
        if (string.IsNullOrEmpty(response) || response.Length < 3)
        {
            throw new UsenetProtocolException($"Invalid NNTP Response: {response}");
        }

        if (int.TryParse(response.AsSpan(0, 3), out var code))
        {
            return code;
        }

        throw new UsenetProtocolException($"Invalid NNTP Response: {response}");
    }

    private void ThrowIfNotConnected()
    {
        if (_writer == null || _reader == null || _tcpClient == null || !_tcpClient.Connected)
        {
            throw new UsenetNotConnectedException("Not connected to server. Call ConnectAsync first.");
        }
    }

    private void ThrowIfUnhealthy()
    {
        lock (this)
        {
            _backgroundException?.Throw();
        }
    }

    private CancellationTokenSource CreateCtsWithTimeout(CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(DefaultIoTimeout);
        return cts;
    }

    private CancellationTokenSource CreateOperationCts(CancellationToken cancellationToken)
    {
        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
    }

    private async Task WriteLineAsync(ReadOnlyMemory<char> line, CancellationToken ct)
    {
        using var cts = CreateCtsWithTimeout(ct);
        try
        {
            await _writer!.WriteLineAsync(line, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (cts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timeout writing to NNTP stream.");
        }
    }

    private async ValueTask<string?> ReadLineAsync(CancellationToken ct)
    {
        using var cts = CreateCtsWithTimeout(ct);
        try
        {
            return await _reader!.ReadLineAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (cts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timeout reading from NNTP stream.");
        }
    }

    private async ValueTask<T> RunWithTimeoutAsync<T>(Func<CancellationToken, ValueTask<T>> func, CancellationToken ct)
    {
        using var cts = CreateCtsWithTimeout(ct);
        try
        {
            return await func(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (cts.Token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timeout encountered within NNTP stream.");
        }
    }
}
