using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Services;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

public class UnbufferedMultiSegmentStream : FastReadOnlyNonSeekableStream
{
    private readonly Memory<string> _segmentIds;
    private readonly INntpClient _usenetClient;
    private readonly long _expectedSegmentSize;
    private readonly bool _failFastOnFirstSegment;
    private readonly bool _throwOnMissingArticle;
    private readonly PlaybackRequestDiagnostics? _playbackDiagnostics;
    private Stream? _stream;
    private int _currentIndex;
    private long _currentSegmentBytes;
    private long _observedSegmentSize;
    private bool _disposed;
    private bool _upstreamOperationActive;


    public UnbufferedMultiSegmentStream(
        Memory<string> segmentIds,
        INntpClient usenetClient,
        long expectedSegmentSize,
        bool failFastOnFirstSegment = false,
        bool throwOnMissingArticle = false)
    {
        _segmentIds = segmentIds;
        _usenetClient = usenetClient;
        _expectedSegmentSize = expectedSegmentSize;
        _failFastOnFirstSegment = failFastOnFirstSegment;
        _throwOnMissingArticle = throwOnMissingArticle;
        _playbackDiagnostics = PlaybackDiagnosticContext.Current;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // if the stream is null, get the next stream.
            if (_stream == null)
            {
                if (_currentIndex >= _segmentIds.Length) return 0;
                var segmentId = _segmentIds.Span[_currentIndex];
                var isFirstSegment = _currentIndex == 0;
                _currentSegmentBytes = 0;
                _playbackDiagnostics?.UpstreamOperationStarted();
                _upstreamOperationActive = true;
                try
                {
                    var body = await _usenetClient.DecodedBodyAsync(segmentId, cancellationToken);
                    if (body.Stream is null)
                    {
                        CompleteUpstreamOperation();
                        if (_throwOnMissingArticle || (_failFastOnFirstSegment && isFirstSegment))
                            throw new UsenetArticleNotFoundException(segmentId);
                        _stream = CreateZeroFillStream(segmentId, null);
                    }
                    else
                    {
                        _stream = body.Stream;
                    }
                }
                catch (UsenetArticleNotFoundException e)
                {
                    CompleteUpstreamOperation();
                    if (_throwOnMissingArticle || (_failFastOnFirstSegment && isFirstSegment))
                        throw;
                    _stream = CreateZeroFillStream(e.SegmentId, e);
                }
                catch
                {
                    CompleteUpstreamOperation();
                    throw;
                }
                _currentIndex++;
            }

            // read from the stream
            var read = await _stream.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                _currentSegmentBytes += read;
                return read;
            }

            if (_stream is not ZeroFilledSegmentStream && _currentIndex < _segmentIds.Length && _currentSegmentBytes > 0)
                _observedSegmentSize = _currentSegmentBytes;

            // if the stream ended, continue to the next stream.
            await _stream.DisposeAsync();
            _stream = null;
            CompleteUpstreamOperation();
        }
    }

    private Stream CreateZeroFillStream(string segmentId, Exception? exception)
    {
        var fill = _observedSegmentSize > 0
            ? _observedSegmentSize
            : (_expectedSegmentSize > 0 ? _expectedSegmentSize : 1);
        return new ZeroFilledSegmentStream(fill, segmentId, _playbackDiagnostics, exception);
    }

    private void CompleteUpstreamOperation()
    {
        if (!_upstreamOperationActive) return;
        _upstreamOperationActive = false;
        _playbackDiagnostics?.UpstreamOperationCompleted();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (!disposing) return;
        _disposed = true;
        CompleteUpstreamOperation();
        _stream?.Dispose();
        base.Dispose();
    }
}
