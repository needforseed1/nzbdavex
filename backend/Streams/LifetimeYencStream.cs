using NzbWebDAV.Exceptions;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

/// <summary>
/// Keeps a cancellation-link lifetime attached to a lazily consumed yEnc body.
/// The lifetime is released with the stream, after the underlying NNTP body has
/// been disposed and its connection callback has had a chance to run.
///
/// When an inactivity timeout is supplied, the stream also enforces progress on
/// the body transfer. The provider attempt deadline is disarmed once a body
/// response returns, so without this a socket that stops delivering bytes
/// mid-body pins the read for as long as it stays open.
/// </summary>
internal sealed class LifetimeYencStream : YencStream
{
    private readonly YencStream _inner;
    private readonly IDisposable _lifetime;
    private readonly IDisposable? _immediateLifetime;
    private readonly Action? _onStall;
    private readonly Action? _onCompleted;
    private readonly Action<Exception, long>? _onFailure;
    private readonly string? _providerId;
    private readonly string? _providerHost;
    private readonly TimeSpan? _abandonedDrainGrace;
    private int _disposed;
    private int _lifetimeReleased;
    private int _immediateLifetimeReleased;
    private int _terminalReported;

    public LifetimeYencStream(
        YencStream inner,
        IDisposable lifetime,
        TimeSpan? inactivityTimeout = null,
        Action? onStall = null,
        Action? onCompleted = null,
        Action<Exception, long>? onFailure = null,
        string? providerId = null,
        string? providerHost = null,
        TimeSpan? abandonedDrainGrace = null,
        IDisposable? immediateLifetime = null) : base()
    {
        _inner = inner;
        _lifetime = lifetime;
        _immediateLifetime = immediateLifetime;
        _onStall = onStall;
        _onCompleted = onCompleted;
        _onFailure = onFailure;
        _providerId = providerId;
        _providerHost = providerHost;
        _abandonedDrainGrace = abandonedDrainGrace;
        // Armed on the decoder, not here: one read of this stream can pull many
        // reads from the socket, so a deadline at this level would measure how
        // long a whole buffer takes to fill rather than how long the transfer
        // has been silent.
        if (inactivityTimeout is not null) inner.ArmReadInactivityWatchdog(inactivityTimeout.Value);
    }

    public override void ArmReadInactivityWatchdog(TimeSpan inactivity) =>
        _inner.ArmReadInactivityWatchdog(inactivity);

    public override long DecodedBytes => _inner.DecodedBytes;

    public override async ValueTask<UsenetYencHeader?> GetYencHeadersAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await _inner.GetYencHeadersAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ReadInactivityTimeoutException e)
        {
            _onStall?.Invoke();
            var stalled = new BodyProgressStalledException(
                $"The article body delivered {_inner.DecodedBytes} bytes and then stopped.",
                _inner.DecodedBytes,
                _providerId,
                _providerHost,
                e);
            ReportFailure(stalled);
            throw stalled;
        }
        catch (Exception e)
        {
            if (e is not OperationCanceledException)
            {
                _onStall?.Invoke();
                ReportFailure(e);
            }
            throw;
        }
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        // A zero-length probe says nothing about EOF. Releasing the lifetime
        // here would detach caller cancellation from a body still in progress.
        if (buffer.IsEmpty) return 0;

        int read;
        try
        {
            read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (ReadInactivityTimeoutException e)
        {
            // Cancel the attempt so the connection stops waiting on a socket that
            // has gone quiet. Its background body pump then reports the body as
            // not retrieved, which is what replaces the connection.
            _onStall?.Invoke();
            var stalled = new BodyProgressStalledException(
                $"The article body delivered {_inner.DecodedBytes} bytes and then stopped.",
                _inner.DecodedBytes,
                _providerId,
                _providerHost,
                e);
            ReportFailure(stalled);
            throw stalled;
        }
        catch (Exception e)
        {
            // A player closing its range request is not a failed provider body.
            // The request's terminal diagnostics account for the abort.
            // Fatal decode/transport errors must also stop the background body
            // pump instead of leaving the socket uncancelled until its read timeout.
            if (e is not OperationCanceledException)
            {
                _onStall?.Invoke();
                ReportFailure(e);
            }
            throw;
        }

        if (read == 0)
        {
            if (Interlocked.Exchange(ref _terminalReported, 1) == 0)
                _onCompleted?.Invoke();
            ReleaseImmediateLifetime();
            ReleaseLifetime();
        }
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                _inner.Dispose();
            }
            finally
            {
                ReleaseImmediateLifetime();
                // Closed before its end without a failure: the transport is
                // finishing the article on the wire to keep its socket. Give it
                // the grace, then cancel the attempt as for a stall.
                if (_abandonedDrainGrace is { } grace && Volatile.Read(ref _terminalReported) == 0)
                    _ = ReleaseAfterDrainAsync(grace);
                else
                    ReleaseLifetime();
            }
        }

        base.Dispose(disposing);
    }

    private async Task ReleaseAfterDrainAsync(TimeSpan grace)
    {
        try
        {
            await Task.Delay(grace).ConfigureAwait(false);
            _onStall?.Invoke();
        }
        finally
        {
            ReleaseLifetime();
        }
    }

    private void ReleaseImmediateLifetime()
    {
        if (Interlocked.Exchange(ref _immediateLifetimeReleased, 1) == 0)
            _immediateLifetime?.Dispose();
    }

    private void ReleaseLifetime()
    {
        if (Interlocked.Exchange(ref _lifetimeReleased, 1) == 0)
            _lifetime.Dispose();
    }

    private void ReportFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _terminalReported, 1) == 0)
            _onFailure?.Invoke(exception, _inner.DecodedBytes);
    }
}
