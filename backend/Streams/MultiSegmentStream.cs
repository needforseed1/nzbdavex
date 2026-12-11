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
    private const int StartupInitialWindow = 3;
    private const int StartupSecondWindow = 8;

    private readonly Memory<string> _segmentIds;
    private readonly INntpClient _usenetClient;
    private readonly long _expectedSegmentSize;
    private readonly int _bufferedArticleCapacity;
    private readonly long _readAheadTargetBytes;
    private readonly long? _maxBytesToRead;
    private readonly bool _failFastOnFirstSegment;
    private readonly bool _urgentFirstSegment;
    private readonly int _pipeliningDepth;
    private readonly Channel<Task<Stream>> _streamTasks;
    private readonly SemaphoreSlim? _slotFreed;
    private readonly TaskCompletionSource _firstSegmentConsumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _secondSegmentConsumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ContextualCancellationTokenSource _cts;
    private readonly PlaybackRequestDiagnostics? _playbackDiagnostics;
    private int _consumedSegments;
    private long _observedSegmentSize;
    private Task<Stream>? _pendingStreamTask;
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
        bool urgentFirstSegment = true,
        long? maxBytesToRead = null,
        bool throwOnMissingArticle = false
    )
    {
        if (bufferedArticleCapacity == 0)
            return new UnbufferedMultiSegmentStream(
                segmentIds, usenetClient, expectedSegmentSize, failFastOnFirstSegment, throwOnMissingArticle);

        return new MultiSegmentStream(segmentIds, usenetClient, bufferedArticleCapacity, usenetClient.PipeliningDepth,
            readAheadTargetBytes, expectedSegmentSize, failFastOnFirstSegment, urgentFirstSegment,
            maxBytesToRead, cancellationToken);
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
        long? maxBytesToRead,
        CancellationToken cancellationToken
    )
    {
        _segmentIds = segmentIds;
        _usenetClient = usenetClient;
        _bufferedArticleCapacity = Math.Max(1, bufferedArticleCapacity);
        _pipeliningDepth = pipeliningDepth;
        _readAheadTargetBytes = Math.Max(1, readAheadTargetBytes);
        _maxBytesToRead = maxBytesToRead is > 0 ? maxBytesToRead : null;
        _expectedSegmentSize = expectedSegmentSize;
        _failFastOnFirstSegment = failFastOnFirstSegment;
        _urgentFirstSegment = urgentFirstSegment;
        _streamTasks = Channel.CreateBounded<Task<Stream>>(_bufferedArticleCapacity);
        _slotFreed = pipeliningDepth > 0 ? new SemaphoreSlim(0) : null;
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
            var isSmallBoundedRange = _maxBytesToRead is { } rangeLimit
                && _expectedSegmentSize > 0
                && rangeLimit <= _readAheadTargetBytes;
            List<Task<Stream>>? budgetTasks = isSmallBoundedRange ? new List<Task<Stream>>() : null;
            var accountedBudgetTasks = 0;
            var producedBudgetBytes = 0L;

            for (var i = 0; i < _segmentIds.Length; i++)
            {
                if (isSmallBoundedRange && _maxBytesToRead is { } limit && i > 0)
                {
                    var expectedCovered = EstimateCoveredBytes(i, _expectedSegmentSize);
                    if (expectedCovered >= limit)
                    {
                        while (accountedBudgetTasks < budgetTasks!.Count)
                        {
                            try
                            {
                                var completed = await budgetTasks[accountedBudgetTasks]
                                    .WaitAsync(cancellationToken)
                                    .ConfigureAwait(false);
                                producedBudgetBytes += GetBufferedLength(completed);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                                // Consumer will observe this segment's fault from the channel.
                                return;
                            }
                            accountedBudgetTasks++;
                        }

                        if (producedBudgetBytes >= limit)
                            break;
                    }
                }
                else if (!isSmallBoundedRange && _bufferedArticleCapacity > StartupInitialWindow)
                {
                    // Ramp open-ended streams smoothly so aborted container probes
                    // do not launch 15+ parallel BODY fetches before byte 0 is read.
                    if (i >= StartupInitialWindow && Volatile.Read(ref _consumedSegments) == 0)
                        await _firstSegmentConsumed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (i >= 1 + StartupSecondWindow && Volatile.Read(ref _consumedSegments) < 2)
                        await _secondSegmentConsumed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                var segmentId = _segmentIds.Span[i];

                await _streamTasks.Writer.WaitToWriteAsync(cancellationToken);
                // The reader is blocked only on the first segment; the rest is
                // read-ahead. Set this explicitly: a stream created inside a
                // seek's urgent scope must not make all its read-ahead urgent.
                using var urgency = UrgentRead.Scope(i == 0 && _urgentFirstSegment);
                var connection = await _usenetClient.AcquireExclusiveConnectionAsync(segmentId, cancellationToken);
                var streamTask = DownloadSegmentTracked(
                    segmentId, connection, isFirstSegment: i == 0, isLastSegment: i == _segmentIds.Length - 1,
                    cancellationToken);
                if (_streamTasks.Writer.TryWrite(streamTask))
                {
                    budgetTasks?.Add(streamTask);
                    continue;
                }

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

    private static long EstimateCoveredBytes(int segmentCount, long expectedSegmentSize)
    {
        if (segmentCount <= 0 || expectedSegmentSize <= 0) return 0;
        return segmentCount > long.MaxValue / expectedSegmentSize
            ? long.MaxValue
            : segmentCount * expectedSegmentSize;
    }

    private async Task<Stream> DownloadSegmentTracked(
        string segmentId,
        UsenetExclusiveConnection exclusiveConnection,
        bool isFirstSegment,
        bool isLastSegment,
        CancellationToken cancellationToken)
    {
        _playbackDiagnostics?.UpstreamOperationStarted();
        try
        {
            var stream = await DownloadSegment(
                    segmentId, exclusiveConnection, isFirstSegment, isLastSegment, cancellationToken)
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
        bool isLastSegment,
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

                if (bodyResponse.Stream is null)
                {
                    if (shortest is not null)
                        return PadShortSegment(segmentId, shortest, new UsenetArticleNotFoundException(segmentId));
                    if (_failFastOnFirstSegment && isFirstSegment)
                        throw new UsenetArticleNotFoundException(segmentId);
                    return ZeroFillSegment(segmentId);
                }

                return await DrainSegmentAsync(bodyResponse.Stream, isLastSegment, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException e)
            {
                if (shortest is not null)
                    return PadShortSegment(segmentId, shortest, e);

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
        Exception? failure = null;
        try
        {
            var allSegmentIds = _segmentIds.ToArray();
            var index = 0;
            var fullBatchSize = Math.Max(2, depth);
            var isSmallBoundedRange = _maxBytesToRead is { } rangeLimit
                && _expectedSegmentSize > 0
                && rangeLimit <= _readAheadTargetBytes;
            var producedBudgetBytes = 0L;

            while (index < allSegmentIds.Length)
            {
                if (isSmallBoundedRange && _maxBytesToRead is { } limit && producedBudgetBytes >= limit)
                    break;

                if (!isSmallBoundedRange && _bufferedArticleCapacity > StartupInitialWindow)
                {
                    if (index >= StartupInitialWindow && Volatile.Read(ref _consumedSegments) == 0)
                        await _firstSegmentConsumed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (index >= 1 + StartupSecondWindow && Volatile.Read(ref _consumedSegments) < 2)
                        await _secondSegmentConsumed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                // Wait for channel space BEFORE opening a pipelined batch so a
                // paused viewer or fast download does not pin an exclusive NNTP
                // connection and streaming permit across read-ahead backpressure.
                // When the buffer can hold at least a full pipeline depth, wait
                // until a full batch fits (while keeping the buffer >=50% full)
                // so steady-state refills still run at full pipeline depth
                // instead of shrinking to tiny 2-segment batches.
                if (!await _streamTasks.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
                    break;

                var remaining = allSegmentIds.Length - index;
                var fullBatch = Math.Min(remaining, fullBatchSize);
                // Keep at least half the read-ahead buffer full while avoiding
                // mid-batch backpressure stalls: wait until enough slots are free
                // for a clean batch (capped at half the buffer so small buffers
                // never drain to zero before refilling).
                var targetBatch = Math.Min(fullBatch, Math.Max(2, _bufferedArticleCapacity / 2));
                if (_bufferedArticleCapacity >= 4 && _streamTasks.Reader.CanCount && _slotFreed is not null)
                {
                    var minFreeSlots = Math.Min(targetBatch, _bufferedArticleCapacity / 2);
                    while (_bufferedArticleCapacity - _streamTasks.Reader.Count < minFreeSlots)
                        await _slotFreed.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                var batchCount = _bufferedArticleCapacity >= 4
                    ? Math.Min(remaining, Math.Min(fullBatchSize, Math.Max(targetBatch, _bufferedArticleCapacity - _streamTasks.Reader.Count)))
                    : Math.Min(remaining, fullBatchSize);
                if (!isSmallBoundedRange && _bufferedArticleCapacity > StartupInitialWindow)
                {
                    if (Volatile.Read(ref _consumedSegments) == 0 && index < StartupInitialWindow)
                        batchCount = Math.Min(batchCount, StartupInitialWindow - index);
                    else if (Volatile.Read(ref _consumedSegments) < 2 && index < 1 + StartupSecondWindow)
                        batchCount = Math.Min(batchCount, (1 + StartupSecondWindow) - index);
                }
                if (isSmallBoundedRange && _maxBytesToRead is { } boundedLimit && _expectedSegmentSize > 0)
                {
                    var remainingBytes = Math.Max(1L, boundedLimit - producedBudgetBytes);
                    var neededSegments = NzbFileStream.CalculateBufferedArticleCapacity(
                        remainingBytes, _expectedSegmentSize);
                    batchCount = Math.Min(batchCount, Math.Max(1, neededSegments));
                }
                var batch = index == 0 && batchCount == allSegmentIds.Length
                    ? allSegmentIds
                    : allSegmentIds.AsSpan(index, batchCount).ToArray();

                // Only the initial batch carrying segment 0 is blocking startup.
                using var urgency = UrgentRead.Scope(index == 0 && _urgentFirstSegment);
                _playbackDiagnostics?.UpstreamOperationStarted();
                try
                {
                    List<Task<Stream>>? batchTasks = isSmallBoundedRange ? new List<Task<Stream>>(batch.Length) : null;
                    await foreach (var result in _usenetClient.DecodedBodiesPipelinedAsync(batch, depth, cancellationToken)
                                       .WithCancellation(cancellationToken).ConfigureAwait(false))
                    {
                        var transferred = false;
                        try
                        {
                            if (!await _streamTasks.Writer.WaitToWriteAsync(cancellationToken).ConfigureAwait(false))
                                return;
                            var isFirstSegment = index == 0;
                            var isLastSegment = index == allSegmentIds.Length - 1;
                            index++;
                            var streamTask = MaterializeSegmentTracked(
                                result, isFirstSegment, isLastSegment, cancellationToken);
                            transferred = true;
                            if (_streamTasks.Writer.TryWrite(streamTask))
                            {
                                batchTasks?.Add(streamTask);
                                continue;
                            }

                            _ = DisposeBufferedTaskAsync(streamTask);
                            return;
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

                    if (batchTasks is not null)
                    {
                        foreach (var task in batchTasks)
                        {
                            try
                            {
                                var completed = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                                producedBudgetBytes += GetBufferedLength(completed);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch
                            {
                                return;
                            }
                        }
                    }
                }
                finally
                {
                    _playbackDiagnostics?.UpstreamOperationCompleted();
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
            _playbackDiagnostics?.ReadAheadProducerCompleted(_readAheadTargetBytes);
        }
    }

    private async Task<Stream> MaterializeSegmentTracked(
        PipelinedBodyResult result,
        bool isFirstSegment,
        bool isLastSegment,
        CancellationToken cancellationToken)
    {
        var stream = await MaterializeSegment(result, isFirstSegment, isLastSegment, cancellationToken)
            .ConfigureAwait(false);
        _playbackDiagnostics?.SegmentBuffered(GetBufferedLength(stream));
        return stream;
    }

    private async Task<Stream> MaterializeSegment(PipelinedBodyResult result, bool isFirstSegment,
        bool isLastSegment, CancellationToken cancellationToken)
    {
        if (result is { Found: true, Stream: not null })
        {
            try
            {
                return await DrainSegmentAsync(result.Stream, isLastSegment, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // A body that started and then broke — a wedged socket, or a part
                // that decoded short — is refetchable. Substituting zeros on the
                // first failure corrupts the file for a fault the sequential path
                // routinely recovers from on the next attempt.
                return await RefetchSegmentAsync(result.SegmentId, e,
                        failFast: _failFastOnFirstSegment && isFirstSegment,
                        isLastSegment: isLastSegment, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (result.Failure is not null)
        {
            return await RefetchSegmentAsync(result.SegmentId, result.Failure,
                    failFast: _failFastOnFirstSegment && isFirstSegment,
                    isLastSegment: isLastSegment, cancellationToken)
                .ConfigureAwait(false);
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
        bool isLastSegment,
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
                    if (shortest is not null)
                        return PadShortSegment(segmentId, shortest, new UsenetArticleNotFoundException(segmentId));
                    if (failFast) throw new UsenetArticleNotFoundException(segmentId);
                    return ZeroFillSegment(segmentId);
                }
                return await DrainSegmentAsync(response.Stream, isLastSegment, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException e)
            {
                if (shortest is not null)
                    return PadShortSegment(segmentId, shortest, e);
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
        var observed = Volatile.Read(ref _observedSegmentSize);
        var fill = observed > 0 ? observed : (_expectedSegmentSize > 0 ? _expectedSegmentSize : 1);
        return new ZeroFilledSegmentStream(fill, segmentId, _playbackDiagnostics, exception);
    }

    private async Task<Stream> DrainSegmentAsync(Stream source, bool isLastSegment, CancellationToken cancellationToken)
    {
        var observed = Volatile.Read(ref _observedSegmentSize);
        var hint = observed > 0 ? observed : _expectedSegmentSize;
        var capacity = hint is > 0 and <= int.MaxValue ? (int)hint : 0;
        var buffer = new MemoryStream(capacity);
        try
        {
            await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (!isLastSegment && buffer.Length > 0)
                Volatile.Write(ref _observedSegmentSize, buffer.Length);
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
                if (_pendingStreamTask == null)
                {
                    if (!await _streamTasks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                        return 0;
                    if (!_streamTasks.Reader.TryRead(out _pendingStreamTask))
                        return 0;
                    if (_slotFreed is not null)
                        try { _slotFreed.Release(); } catch (ObjectDisposedException) { }
                }

                var resolved = await _pendingStreamTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                _pendingStreamTask = null;
                _stream = resolved;
                _playbackDiagnostics?.SegmentDequeued(GetBufferedLength(_stream));
            }

            // read from the stream
            var read = await _stream.ReadAsync(buffer, cancellationToken);
            if (read > 0) return read;

            // if the stream ended, continue to the next stream.
            await _stream.DisposeAsync();
            _stream = null;
            var consumed = Interlocked.Increment(ref _consumedSegments);
            if (consumed == 1) _firstSegmentConsumed.TrySetResult();
            else if (consumed == 2) _secondSegmentConsumed.TrySetResult();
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
        _slotFreed?.Dispose();
        _stream?.Dispose();
        if (_pendingStreamTask is { } pendingTask)
        {
            _pendingStreamTask = null;
            _ = DisposeBufferedTaskAsync(pendingTask);
        }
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
