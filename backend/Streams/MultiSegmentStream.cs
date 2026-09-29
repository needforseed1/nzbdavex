using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using Serilog;
using UsenetSharp.Exceptions;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

public class MultiSegmentStream : FastReadOnlyNonSeekableStream
{
    internal const int MaxBodyRetries = 2;

    private readonly Memory<string> _segmentIds;
    private readonly INntpClient _usenetClient;
    private readonly long _expectedSegmentSize;
    private readonly long _readAheadTargetBytes;
    private readonly bool _failFastOnFirstSegment;
    private readonly bool _urgentFirstSegment;
    private readonly int _pipeliningDepth;
    private readonly Channel<Task<Stream>> _streamTasks;
    private readonly ContextualCancellationTokenSource _cts;
    private readonly PlaybackRequestDiagnostics? _playbackDiagnostics;
    private Stream? _stream;
    private bool _disposed;

    public static Stream Create
    (
        Memory<string> segmentIds,
        INntpClient usenetClient,
        int bufferedArticleCapacity,
        long readAheadTargetBytes,
        long expectedSegmentSize,
        bool failFastOnFirstSegment,
        CancellationToken cancellationToken,
        bool urgentFirstSegment = true
    )
    {
        if (bufferedArticleCapacity == 0)
            return new UnbufferedMultiSegmentStream(segmentIds, usenetClient, expectedSegmentSize);

        return new MultiSegmentStream(segmentIds, usenetClient, bufferedArticleCapacity, usenetClient.PipeliningDepth,
            readAheadTargetBytes, expectedSegmentSize, failFastOnFirstSegment, urgentFirstSegment, cancellationToken);
    }

    private MultiSegmentStream
    (
        Memory<string> segmentIds,
        INntpClient usenetClient,
        int bufferedArticleCapacity,
        int pipeliningDepth,
        long readAheadTargetBytes,
        long expectedSegmentSize,
        bool failFastOnFirstSegment,
        bool urgentFirstSegment,
        CancellationToken cancellationToken
    )
    {
        _segmentIds = segmentIds;
        _usenetClient = usenetClient;
        _pipeliningDepth = pipeliningDepth;
        _readAheadTargetBytes = Math.Max(1, readAheadTargetBytes);
        _expectedSegmentSize = expectedSegmentSize;
        _failFastOnFirstSegment = failFastOnFirstSegment;
        _urgentFirstSegment = urgentFirstSegment;
        _streamTasks = Channel.CreateBounded<Task<Stream>>(bufferedArticleCapacity);
        _cts = ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _playbackDiagnostics = PlaybackDiagnosticContext.Current;
        _playbackDiagnostics?.ReadAheadProducerStarted(_readAheadTargetBytes);
        _ = pipeliningDepth > 0
            ? DownloadSegmentsPipelined(pipeliningDepth, _cts.Token)
            : DownloadSegments(_cts.Token);
    }

    private async Task DownloadSegments(CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            for (var i = 0; i < _segmentIds.Length; i++)
            {
                var segmentId = _segmentIds.Span[i];

                await _streamTasks.Writer.WaitToWriteAsync(cancellationToken);
                // The reader is blocked only on the first segment; the rest is
                // read-ahead. Set this explicitly: a stream created inside a
                // seek's urgent scope must not make all its read-ahead urgent.
                using var urgency = UrgentRead.Scope(i == 0 && _urgentFirstSegment);
                var connection = await _usenetClient.AcquireExclusiveConnectionAsync(segmentId, cancellationToken);
                var streamTask = DownloadSegmentTracked(
                    segmentId, connection, isFirstSegment: i == 0, cancellationToken);
                if (_streamTasks.Writer.TryWrite(streamTask)) continue;

                // if we never get a chance to write the stream to the writer
                // then make sure the stream gets disposed.
                _ = DisposeBufferedTaskAsync(streamTask);
                break;
            }
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            failure = e;
        }
        finally
        {
            _streamTasks.Writer.TryComplete(failure);
            _playbackDiagnostics?.ReadAheadProducerCompleted(_readAheadTargetBytes);
        }

        return;
    }

    private async Task<Stream> DownloadSegmentTracked(
        string segmentId,
        UsenetExclusiveConnection exclusiveConnection,
        bool isFirstSegment,
        CancellationToken cancellationToken)
    {
        _playbackDiagnostics?.UpstreamOperationStarted();
        try
        {
            var stream = await DownloadSegment(
                    segmentId, exclusiveConnection, isFirstSegment, cancellationToken)
                .ConfigureAwait(false);
            _playbackDiagnostics?.SegmentBuffered(GetBufferedLength(stream));
            return stream;
        }
        finally
        {
            _playbackDiagnostics?.UpstreamOperationCompleted();
        }
    }

    private async Task<Stream> DownloadSegment
    (
        string segmentId,
        UsenetExclusiveConnection exclusiveConnection,
        bool isFirstSegment,
        CancellationToken cancellationToken
    )
    {
        ShortSegment? shortest = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var bodyResponse = attempt == 0
                    ? await _usenetClient
                        .DecodedBodyAsync(segmentId, exclusiveConnection, cancellationToken)
                        .ConfigureAwait(false)
                    : await _usenetClient
                        .DecodedBodyAsync(segmentId, cancellationToken)
                        .ConfigureAwait(false);

                return await DrainSegmentAsync(bodyResponse.Stream, cancellationToken).ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException e)
            {
                if (_failFastOnFirstSegment && isFirstSegment)
                {
                    Log.Warning(e, "First article {SegmentId} missing on all providers at playback start. " +
                                   "Failing the stream so the player surfaces an error.", segmentId);
                    throw;
                }

                return ZeroFillSegment(e.SegmentId, e);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                ShortSegment.Keep(ref shortest, e);
                if (attempt < MaxBodyRetries)
                {
                    ReportRetry(segmentId, e, attempt + 1);
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                // Every attempt found the same short copy. Its bytes are real,
                // so pad only what the post itself is missing.
                if (shortest is not null) return PadShortSegment(segmentId, shortest, e);

                if (_failFastOnFirstSegment && isFirstSegment)
                {
                    Log.Warning(e, "Segment {SegmentId} unavailable at playback start after {Attempts} attempts. " +
                                   "Failing the stream so the player surfaces an error.", segmentId, attempt + 1);
                    throw;
                }

                return ZeroFillSegment(segmentId, e);
            }
        }
    }

    private async Task DownloadSegmentsPipelined(int depth, CancellationToken cancellationToken)
    {
        // One pipeline carries every segment, so none of it can be urgent.
        using var urgency = UrgentRead.Scope(false);
        Exception? failure = null;
        _playbackDiagnostics?.UpstreamOperationStarted();
        try
        {
            var segmentIds = _segmentIds.ToArray();
            var index = 0;
            await foreach (var result in _usenetClient.DecodedBodiesPipelinedAsync(segmentIds, depth, cancellationToken)
                               .WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                var transferred = false;
                try
                {
                    if (!await _streamTasks.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
                        break;
                    var isFirstSegment = index == 0;
                    index++;
                    var streamTask = MaterializeSegmentTracked(result, isFirstSegment, cancellationToken);
                    transferred = true;
                    if (_streamTasks.Writer.TryWrite(streamTask)) continue;

                    _ = DisposeBufferedTaskAsync(streamTask);
                    break;
                }
                finally
                {
                    // A cached pipeline result already owns an open file. If
                    // backpressure ends through cancellation or channel closure,
                    // no materializer has taken responsibility for closing it.
                    if (!transferred && result.Stream is not null)
                        await result.Stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            failure = e;
        }
        finally
        {
            _streamTasks.Writer.TryComplete(failure);
            _playbackDiagnostics?.UpstreamOperationCompleted();
            _playbackDiagnostics?.ReadAheadProducerCompleted(_readAheadTargetBytes);
        }
    }

    private async Task<Stream> MaterializeSegmentTracked(
        PipelinedBodyResult result,
        bool isFirstSegment,
        CancellationToken cancellationToken)
    {
        var stream = await MaterializeSegment(result, isFirstSegment, cancellationToken)
            .ConfigureAwait(false);
        _playbackDiagnostics?.SegmentBuffered(GetBufferedLength(stream));
        return stream;
    }

    private async Task<Stream> MaterializeSegment(PipelinedBodyResult result, bool isFirstSegment,
        CancellationToken cancellationToken)
    {
        if (result is { Found: true, Stream: not null })
        {
            try
            {
                return await DrainSegmentAsync(result.Stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // A body that started and then broke — a wedged socket, or a part
                // that decoded short — is refetchable. Substituting zeros on the
                // first failure corrupts the file for a fault the sequential path
                // routinely recovers from on the next attempt.
                return await RefetchSegmentAsync(result.SegmentId, e,
                        failFast: _failFastOnFirstSegment && isFirstSegment, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (_failFastOnFirstSegment && isFirstSegment)
            throw new UsenetArticleNotFoundException(result.SegmentId);

        return ZeroFillSegment(result.SegmentId);
    }

    /// <summary>
    /// Fetches a segment again outside the pipeline after its pipelined body
    /// failed to materialize, giving it the same retry budget the sequential
    /// path has before any zeros are served. With <paramref name="failFast"/>,
    /// a segment that would be zero-filled fails the stream instead, as the
    /// sequential path does at playback start; a short copy is still padded.
    /// </summary>
    private async Task<Stream> RefetchSegmentAsync(
        string segmentId,
        Exception cause,
        bool failFast,
        CancellationToken cancellationToken)
    {
        ShortSegment? shortest = null;
        ShortSegment.Keep(ref shortest, cause);
        for (var attempt = 1; attempt <= MaxBodyRetries; attempt++)
        {
            ReportRetry(segmentId, cause, attempt);
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                    .ConfigureAwait(false);
                var response = await _usenetClient
                    .DecodedBodyAsync(segmentId, cancellationToken)
                    .ConfigureAwait(false);
                if (response.Stream is null)
                {
                    if (failFast) throw new UsenetArticleNotFoundException(segmentId);
                    return ZeroFillSegment(segmentId);
                }
                return await DrainSegmentAsync(response.Stream, cancellationToken).ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException e)
            {
                if (failFast) throw;
                return ZeroFillSegment(segmentId, e);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                ShortSegment.Keep(ref shortest, e);
                cause = e;
            }
        }

        if (shortest is not null) return PadShortSegment(segmentId, shortest, cause);
        if (failFast)
        {
            Log.Warning(cause, "Segment {SegmentId} unavailable at playback start after {Attempts} attempts. " +
                               "Failing the stream so the player surfaces an error.", segmentId, MaxBodyRetries + 1);
            ExceptionDispatchInfo.Capture(cause).Throw();
        }
        return ZeroFillSegment(segmentId, cause);
    }

    /// <summary>
    /// A retry is the stream recovering from something. Silence here is how a
    /// wedged provider socket becomes invisible the moment it heals, so the body
    /// watchdog's catches are counted on the session rather than only logged.
    /// </summary>
    private void ReportRetry(string segmentId, Exception cause, int attempt)
    {
        if (cause is BodyProgressStalledException stalled)
        {
            _playbackDiagnostics?.RecordBodyStallRecovery(
                stalled.ProviderId,
                stalled.ProviderHost,
                segmentId,
                stalled.TransferredBytes,
                attempt);
            if (_playbackDiagnostics is null)
                Log.Debug(cause, "Body for segment {SegmentId} stalled (attempt {Attempt}). Refetching.",
                    segmentId, attempt);
            return;
        }

        Log.Debug(cause, "Transient failure fetching segment {SegmentId} (attempt {Attempt}). Retrying.",
            segmentId, attempt);
    }

    private Stream ZeroFillSegment(string segmentId, Exception? exception = null)
    {
        var fill = _expectedSegmentSize > 0 ? _expectedSegmentSize : 1;
        return new ZeroFilledSegmentStream(fill, segmentId, _playbackDiagnostics, exception);
    }

    private async Task<Stream> DrainSegmentAsync(Stream source, CancellationToken cancellationToken)
    {
        var capacity = _expectedSegmentSize is > 0 and <= int.MaxValue ? (int)_expectedSegmentSize : 0;
        var buffer = new MemoryStream(capacity);
        try
        {
            await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            buffer.Position = 0;
            return buffer;
        }
        catch (Exception e) when (e.TryGetCausingException(out YencPartTooShortException? tooShort))
        {
            // The decoder only reports this once the whole article has arrived,
            // so the buffer holds every byte the post actually has.
            throw new ShortSegment.Exception(new ShortSegment(buffer, tooShort!.DeclaredBytes), e);
        }
        finally
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Stream PadShortSegment(string segmentId, ShortSegment segment, Exception cause)
    {
        var decoded = segment.Decoded;
        decoded.Position = 0;
        var missing = Math.Max(0, segment.DeclaredBytes - decoded.Length);
        if (missing == 0) return decoded;
        return new CombinedStream([
            Task.FromResult<Stream>(decoded),
            Task.FromResult<Stream>(new ZeroFilledSegmentStream(missing, segmentId, _playbackDiagnostics, cause)),
        ]);
    }

    /// <summary>
    /// The bytes a short article did deliver, and the size its part header
    /// declares. Kept across retries so a copy that is short everywhere is
    /// served with only its missing tail padded.
    /// </summary>
    private sealed class ShortSegment(MemoryStream decoded, long declaredBytes)
    {
        public MemoryStream Decoded { get; } = decoded;
        public long DeclaredBytes { get; } = declaredBytes;

        public static void Keep(ref ShortSegment? kept, System.Exception failure)
        {
            if (!failure.TryGetCausingException(out Exception? shortFailure)) return;
            var candidate = shortFailure!.Segment;
            if (kept is null || candidate.Decoded.Length > kept.Decoded.Length)
                kept = candidate;
        }

        public sealed class Exception(ShortSegment segment, System.Exception inner)
            : System.Exception(inner.Message, inner)
        {
            public ShortSegment Segment { get; } = segment;
        }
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
                if (!await _streamTasks.Reader.WaitToReadAsync(cancellationToken)) return 0;
                if (!_streamTasks.Reader.TryRead(out var streamTask)) return 0;
                _stream = await streamTask;
                _playbackDiagnostics?.SegmentDequeued(GetBufferedLength(_stream));
            }

            // read from the stream
            var read = await _stream.ReadAsync(buffer, cancellationToken);
            if (read > 0) return read;

            // if the stream ended, continue to the next stream.
            await _stream.DisposeAsync();
            _stream = null;
        }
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
        _cts.Cancel();
        _cts.Dispose();
        _stream?.Dispose();
        _streamTasks.Writer.TryComplete();

        // ensure that streams that were never read from the channel get disposed
        while (_streamTasks.Reader.TryRead(out var streamTask))
            _ = DisposeBufferedTaskAsync(streamTask);

        base.Dispose();
    }

    private async Task DisposeBufferedTaskAsync(Task<Stream> streamTask)
    {
        try
        {
            var stream = await streamTask.ConfigureAwait(false);
            _playbackDiagnostics?.SegmentDequeued(GetBufferedLength(stream));
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // The producer completes the channel with fetch failures. Cleanup
            // must not create a second unobserved task fault.
        }
    }

    private long GetBufferedLength(Stream stream)
    {
        try
        {
            return stream.CanSeek ? Math.Max(0, stream.Length) : Math.Max(0, _expectedSegmentSize);
        }
        catch (NotSupportedException)
        {
            return Math.Max(0, _expectedSegmentSize);
        }
    }
}
