using NzbWebDAV.Clients.Usenet.Contexts;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

public class CancellableStream(Stream innerStream, CancellationToken token) : FastReadOnlyStream
{
    private readonly Stream _innerStream = innerStream ?? throw new ArgumentNullException(nameof(innerStream));
    private bool _disposed;

    public override bool CanSeek => _innerStream.CanSeek;
    public override long Length => _innerStream.Length;

    public override long Position
    {
        get => _innerStream.Position;
        set => _innerStream.Position = value;
    }

    public override void Flush()
    {
        CheckDisposed();
        _innerStream.Flush();
    }

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        CheckDisposed();
        using var linked = LinkTokensIfNeeded(cancellationToken);
        await _innerStream.FlushAsync(linked?.Token ?? GetEffectiveToken(cancellationToken)).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        CheckDisposed();
        using var linked = LinkTokensIfNeeded(cancellationToken);
        return await _innerStream.ReadAsync(buffer, linked?.Token ?? GetEffectiveToken(cancellationToken))
            .ConfigureAwait(false);
    }

    private ContextualCancellationTokenSource? LinkTokensIfNeeded(CancellationToken cancellationToken) =>
        token.CanBeCanceled && cancellationToken.CanBeCanceled && token != cancellationToken
            ? ContextualCancellationTokenSource.CreateLinkedTokenSource(token, cancellationToken)
            : null;

    // Some third-party async readers call Stream.ReadAsync with
    // CancellationToken.None even when their outer iterator was given a
    // token. This wrapper is explicitly bound to `token`, so preserve that
    // cancellation boundary, linking distinct caller tokens for operations
    // that also have their own deadline.
    private CancellationToken GetEffectiveToken(CancellationToken cancellationToken) =>
        token.CanBeCanceled ? token : cancellationToken;

    public override void SetLength(long value)
    {
        CheckDisposed();
        _innerStream.SetLength(value);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        CheckDisposed();
        return _innerStream.Seek(offset, origin);
    }

    private void CheckDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(CancellableStream));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (!disposing) return;
        _disposed = true;
        _innerStream.Dispose();
        base.Dispose();
    }
}
