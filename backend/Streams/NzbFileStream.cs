using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using Serilog;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Streams;

public class NzbFileStream(
    string[] fileSegmentIds,
    long fileSize,
    INntpClient usenetClient,
    long readAheadBytes
) : FastReadOnlyStream, IPlaybackRangeHintStream
{
    internal const int MaxBufferedArticles = 512;
    private static readonly ConditionalWeakTable<string[], StrongBox<long>> UniformPartSizeHints = new();
    private static readonly ConditionalWeakTable<string[], StrongBox<long>> VerifiedVolumeSizeHints = new();

    private long _position;
    private long? _readBudgetBytes;
    private bool _disposed;
    private Stream? _innerStream;
    // The exposed length can be a historical payload limit. Segment headers
    // describe the complete underlying volume, including archive trailers.
    private long? _verifiedSegmentSize;
    private long SegmentSearchSize => _verifiedSegmentSize ?? TryGetVerifiedVolumeSizeHint() ?? fileSize;
    internal bool ThrowOnMissingArticle { get; set; }

    public void SetReadBudget(long? maxBytes)
    {
        _readBudgetBytes = maxBytes is >= 0 ? maxBytes : null;
    }

    // Average yEnc-decoded size per segment in this file. Used to (a) zero-fill
    // missing segments mid-stream so the demuxer can resync instead of the
    // player closing on a truncated body, and (b) synthesize a probe range
    // when SeekSegment can't fetch a missing segment's yEnc header. yEnc
    // segments within a single NzbFile are produced uniformly except for the
    // tail, so the average is within a few percent of any real segment.
    private long ExpectedSegmentSize =>
        fileSegmentIds.Length > 0 ? Math.Max(1, SegmentSearchSize / fileSegmentIds.Length) : 0;

    public override bool CanSeek => true;
    public override long Length => fileSize;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override void Flush()
    {
        _innerStream?.Flush();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_position >= fileSize || buffer.IsEmpty) return 0;
        _innerStream ??= await GetFileStream(_position, cancellationToken).ConfigureAwait(false);
        var bytesToRead = (int)Math.Min(buffer.Length, fileSize - _position);
        var read = await _innerStream.ReadAsync(buffer[..bytesToRead], cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var absoluteOffset = origin == SeekOrigin.Begin ? offset
            : origin == SeekOrigin.Current ? checked(_position + offset)
            : throw new InvalidOperationException("SeekOrigin must be Begin or Current.");
        ArgumentOutOfRangeException.ThrowIfNegative(absoluteOffset);
        if (_position == absoluteOffset) return _position;
        _position = absoluteOffset;
        _innerStream?.Dispose();
        _innerStream = null;
        return _position;
    }

    private async Task<InterpolationSearch.Result> SeekSegment(long byteOffset, CancellationToken ct,
        long? authoritativeSize = null, bool estimateTransientFailures = true,
        LongRange? initialIndexRange = null, LongRange? initialByteRange = null,
        bool requireMatchingFileSize = true)
    {
        var searchSize = authoritativeSize ?? SegmentSearchSize;
        var indexBounds = !authoritativeSize.HasValue && initialIndexRange is { Count: > 0 }
            ? initialIndexRange
            : new LongRange(0, fileSegmentIds.Length);
        var byteBounds = !authoritativeSize.HasValue && initialByteRange is { Count: > 0 } && initialByteRange.Contains(byteOffset)
            ? initialByteRange
            : new LongRange(0, searchSize);
        HashSet<int>? transientEstimates = null;
        HashSet<int>? missingEstimates = null;

        static LongRange EstimateWithinBounds(int guess, LongRange idxRange, LongRange byteRange)
        {
            var count = Math.Max(1L, idxRange.Count);
            var rel = guess - idxRange.StartInclusive;
            var start = byteRange.StartInclusive + (long)Math.Floor((double)byteRange.Count * rel / count);
            var end = guess >= idxRange.EndExclusive - 1
                ? byteRange.EndExclusive
                : byteRange.StartInclusive + (long)Math.Floor((double)byteRange.Count * (rel + 1) / count);
            if (end <= start) end = Math.Min(byteRange.EndExclusive, start + 1);
            return new LongRange(start, Math.Max(start, Math.Min(byteRange.EndExclusive, end)));
        }

        var result = await InterpolationSearch.Find(
            byteOffset,
            indexBounds,
            byteBounds,
            async (guess, currentIndexRange, currentByteRange) =>
            {
                try
                {
                    var header = await usenetClient.GetYencHeadersAsync(fileSegmentIds[guess], ct).ConfigureAwait(false);
                    if (authoritativeSize.HasValue &&
                        ((requireMatchingFileSize && header.FileSize != searchSize) ||
                         header.PartOffset < 0 || header.PartSize <= 0 ||
                         header.PartOffset > searchSize || header.PartSize > searchSize - header.PartOffset))
                    {
                        Log.Warning(
                            "Seek recovery rejected probed segment index={Index} offset={Offset} searchSize={SearchSize} " +
                            "headerFileSize={HeaderFileSize} partOffset={PartOffset} partSize={PartSize} requireMatchingFileSize={RequireMatchingFileSize}",
                            guess, byteOffset, searchSize, header.FileSize, header.PartOffset, header.PartSize, requireMatchingFileSize);
                        throw new SeekPositionNotFoundException("Inconsistent segment bounds during seek recovery.");
                    }
                    RecordUniformPartSizeHint(guess, header);
                    return new LongRange(header.PartOffset, header.PartOffset + header.PartSize);
                }
                catch (UsenetArticleNotFoundException e) when (!authoritativeSize.HasValue && !ThrowOnMissingArticle)
                {
                    // The probe segment itself is missing — synthesize a range strictly
                    // inside the current narrowed search bounds so interpolation converges
                    // cleanly even when the final segment is shorter than normal.
                    Log.Warning(
                        "Seek probe hit missing article {SegmentId} (segment index {Index}). Using estimated range.",
                        e.SegmentId, guess);
                    (missingEstimates ??= []).Add(guess);
                    return EstimateWithinBounds(guess, currentIndexRange, currentByteRange);
                }
                catch (Exception e) when (estimateTransientFailures && !authoritativeSize.HasValue &&
                                          readAheadBytes > 0 && !ct.IsCancellationRequested)
                {
                    Log.Warning(e,
                        "Seek probe transient failure on segment index {Index}. Using estimated range.", guess);
                    (transientEstimates ??= []).Add(guess);
                    return EstimateWithinBounds(guess, currentIndexRange, currentByteRange);
                }
            },
            ct
        ).ConfigureAwait(false);

        if (missingEstimates?.Contains(result.FoundIndex) == true)
        {
            // Bound the missing target segment using adjacent real headers when
            // available so the initial discard offset does not shift or bleed
            // into the next segment.
            var refinedStart = result.FoundByteRange.StartInclusive;
            var refinedEnd = result.FoundByteRange.EndExclusive;
            if (result.FoundIndex > 0)
            {
                try
                {
                    var prev = await usenetClient.GetYencHeadersAsync(fileSegmentIds[result.FoundIndex - 1], ct)
                        .ConfigureAwait(false);
                    var prevEnd = prev.PartOffset + prev.PartSize;
                    if (prevEnd >= 0 && prevEnd <= searchSize)
                        refinedStart = prevEnd;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && !e.IsCancellationException()) { }
            }
            if (result.FoundIndex + 1 < fileSegmentIds.Length)
            {
                try
                {
                    var next = await usenetClient.GetYencHeadersAsync(fileSegmentIds[result.FoundIndex + 1], ct)
                        .ConfigureAwait(false);
                    if (next.PartOffset > refinedStart && next.PartOffset <= searchSize)
                        refinedEnd = next.PartOffset;
                }
                catch (Exception e) when (!ct.IsCancellationRequested && !e.IsCancellationException()) { }
            }

            if (refinedEnd > refinedStart)
            {
                var refined = new LongRange(refinedStart, refinedEnd);
                if (refined.Contains(byteOffset))
                    return new InterpolationSearch.Result(result.FoundIndex, refined);
                if (byteOffset < refinedStart && result.FoundIndex > 0)
                {
                    var prevHeader = await usenetClient.GetYencHeadersAsync(fileSegmentIds[result.FoundIndex - 1], ct)
                        .ConfigureAwait(false);
                    var prevRange = new LongRange(prevHeader.PartOffset, prevHeader.PartOffset + prevHeader.PartSize);
                    if (prevRange.Contains(byteOffset))
                        return new InterpolationSearch.Result(result.FoundIndex - 1, prevRange);
                }
                else if (byteOffset >= refinedEnd && result.FoundIndex + 1 < fileSegmentIds.Length)
                {
                    var nextHeader = await usenetClient.GetYencHeadersAsync(fileSegmentIds[result.FoundIndex + 1], ct)
                        .ConfigureAwait(false);
                    var nextRange = new LongRange(nextHeader.PartOffset, nextHeader.PartOffset + nextHeader.PartSize);
                    if (nextRange.Contains(byteOffset))
                        return new InterpolationSearch.Result(result.FoundIndex + 1, nextRange);
                }
            }
        }

        if (transientEstimates?.Contains(result.FoundIndex) != true) return result;

        // An estimated range may steer the search, but serving from it would
        // shift real bytes by up to a segment. Confirm the chosen segment; if
        // it is still unreachable, fail the request rather than guess.
        var header = await usenetClient.GetYencHeadersAsync(fileSegmentIds[result.FoundIndex], ct)
            .ConfigureAwait(false);
        var actual = new LongRange(header.PartOffset, header.PartOffset + header.PartSize);
        if (header.PartSize > 0 && actual.Contains(byteOffset))
            return new InterpolationSearch.Result(result.FoundIndex, actual);
        return await SeekSegment(byteOffset, ct, authoritativeSize, estimateTransientFailures: false)
            .ConfigureAwait(false);
    }

    private async Task<Stream> GetFileStream(long rangeStart, CancellationToken cancellationToken)
    {
        if (rangeStart == 0)
            return GetMultiSegmentStream(0, failFastOnFirstSegment: true, cancellationToken,
                maxBytesToRead: _readBudgetBytes);
        // The request is blocked until the seek resolves.
        using var urgency = UrgentRead.Scope(true);
        var (fast, narrowedIndexRange, narrowedByteRange) =
            await TryGetSeekStreamFast(rangeStart, cancellationToken).ConfigureAwait(false);
        if (fast != null) return fast;

        InterpolationSearch.Result foundSegment;
        try
        {
            foundSegment = await SeekSegment(rangeStart, cancellationToken,
                initialIndexRange: narrowedIndexRange,
                initialByteRange: narrowedByteRange).ConfigureAwait(false);
        }
        catch (SeekPositionNotFoundException) when (fileSegmentIds.Length > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var last = await usenetClient.GetYencHeadersAsync(fileSegmentIds[^1], cancellationToken)
                .ConfigureAwait(false);
            var hasValidPartBounds = last.PartOffset >= 0 && last.PartSize > 0 &&
                                     last.PartOffset <= long.MaxValue - last.PartSize;
            var partEnd = hasValidPartBounds ? last.PartOffset + last.PartSize : -1L;

            long recoveredSize;
            bool requireMatchingFileSize;
            if (hasValidPartBounds && last.FileSize > 0 && partEnd == last.FileSize)
            {
                // Standard self-consistent final segment: PartOffset + PartSize == FileSize.
                recoveredSize = last.FileSize;
                requireMatchingFileSize = true;
            }
            else if (hasValidPartBounds &&
                     (last.FileSize <= 0 || partEnd > last.FileSize) &&
                     (last.PartNumber <= 0 || last.PartNumber == fileSegmentIds.Length) &&
                     partEnd > SegmentSearchSize)
            {
                // Some obfuscated posters emit bogus yEnc FileSize and TotalParts
                // headers across otherwise valid contiguous segments (matching
                // RarVolumeBounds). Verify PartNumber matches the segment count
                // and never accept a truncated final segment (partEnd < last.FileSize).
                recoveredSize = partEnd;
                requireMatchingFileSize = false;
            }
            else
            {
                Log.Warning(
                    "Seek recovery rejected at offset={Offset} storedSize={StoredSize} segments={SegmentCount} " +
                    "lastFileSize={LastFileSize} lastPartOffset={LastPartOffset} lastPartSize={LastPartSize} " +
                    "lastPartEnd={LastPartEnd} lastPart={LastPartNumber}/{LastTotalParts} reason=inconsistent-final-segment",
                    rangeStart, SegmentSearchSize, fileSegmentIds.Length,
                    last.FileSize, last.PartOffset, last.PartSize,
                    partEnd, last.PartNumber, last.TotalParts);
                throw;
            }

            if (recoveredSize == SegmentSearchSize || rangeStart >= recoveredSize)
            {
                Log.Warning(
                    "Seek recovery rejected at offset={Offset} storedSize={StoredSize} segments={SegmentCount} " +
                    "recoveredSize={RecoveredSize} lastFileSize={LastFileSize} lastPartOffset={LastPartOffset} " +
                    "lastPartSize={LastPartSize} lastPart={LastPartNumber}/{LastTotalParts} reason={Reason}",
                    rangeStart, SegmentSearchSize, fileSegmentIds.Length,
                    recoveredSize, last.FileSize, last.PartOffset,
                    last.PartSize, last.PartNumber, last.TotalParts,
                    rangeStart >= recoveredSize ? "offset-beyond-volume" : "unchanged-volume-size");
                throw;
            }

            foundSegment = await SeekSegment(
                    rangeStart, cancellationToken, recoveredSize,
                    requireMatchingFileSize: requireMatchingFileSize)
                .ConfigureAwait(false);
            Log.Warning(
                "Recovered seek at {Offset} using segment volume size {ActualSize} (fileSizeHeader={FileSizeHeader}); stored size was {StoredSize}.",
                rangeStart, recoveredSize, last.FileSize, SegmentSearchSize);
            _verifiedSegmentSize = recoveredSize;
            RecordVerifiedVolumeSizeHint(recoveredSize);
        }
        var rawDiscard = rangeStart - foundSegment.FoundByteRange.StartInclusive;
        var maxDiscard = Math.Max(0L, foundSegment.FoundByteRange.Count - 1);
        var discard = Math.Clamp(rawDiscard, 0L, maxDiscard);
        long? streamBudget = _readBudgetBytes is { } b
            ? (b > long.MaxValue - discard ? long.MaxValue : b + discard)
            : null;
        var stream = GetMultiSegmentStream(foundSegment.FoundIndex, failFastOnFirstSegment: false, cancellationToken,
            maxBytesToRead: streamBudget);
        try
        {
            if (discard > 0)
                await stream.DiscardBytesAsync(discard, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private const int MaxSeekGuessCorrection = 3;

    private async Task<(Stream? Stream, LongRange? NarrowedIndexRange, LongRange? NarrowedByteRange)> TryGetSeekStreamFast(
        long rangeStart, CancellationToken ct)
    {
        var initialStride = TryGetUniformPartSizeHint() ?? ExpectedSegmentSize;
        if (initialStride <= 0 || fileSegmentIds.Length == 0) return (null, null, null);

        var minIndex = 0;
        var maxIndex = fileSegmentIds.Length;
        var minByte = 0L;
        var maxByte = SegmentSearchSize;
        var narrowed = false;
        HashSet<int>? visited = null;
        var index = (int)Math.Clamp(rangeStart / initialStride, 0, fileSegmentIds.Length - 1);

        (Stream?, LongRange?, LongRange?) Fallback()
        {
            if (!narrowed || minIndex >= maxIndex || minByte >= maxByte || rangeStart < minByte || rangeStart >= maxByte)
                return (null, null, null);
            return (null, new LongRange(minIndex, maxIndex), new LongRange(minByte, maxByte));
        }

        for (var step = 0; step <= MaxSeekGuessCorrection; step++)
        {
            (visited ??= new HashSet<int>(MaxSeekGuessCorrection + 1)).Add(index);
            var id = fileSegmentIds[index];
            var first = index == 0 && fileSegmentIds.Length > 1;
            YencStream? body = null;
            UsenetYencHeader? header;
            try
            {
                if (first && ArticleContentRecovery.HasConflict(usenetClient, id, SegmentSearchSize, fileSegmentIds.Length))
                    body = await ArticleContentRecovery.RecoverAsync(usenetClient, id, SegmentSearchSize, fileSegmentIds.Length, ct);
                else
                    body = (await usenetClient.DecodedBodyAsync(id, ct).ConfigureAwait(false)).Stream;
                if (body is null) return Fallback();
                header = await body.GetYencHeadersAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not ArticleContentMismatchException && !ct.IsCancellationRequested && !e.IsCancellationException())
            {
                if (body != null) await body.DisposeAsync().ConfigureAwait(false);
                return Fallback();
            }
            catch
            {
                if (body != null) await body.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            if (header == null)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return Fallback();
            }

            // A stale volume size can be legitimate. A first article that begins
            // inside another volume cannot contain the requested leading bytes.
            if (first && header.PartOffset > rangeStart && header.PartNumber > 1)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                body = await ArticleContentRecovery.RecoverAsync(usenetClient, id, SegmentSearchSize, fileSegmentIds.Length, ct);
                header = (await body.GetYencHeadersAsync(ct).ConfigureAwait(false))!;
            }

            var start = header.PartOffset;
            var end = header.PartOffset + header.PartSize;

            // If a probed header extends past SegmentSearchSize, the stored file
            // size is out of date; let SeekSegment run authoritative size recovery.
            if (start < 0 || header.PartSize <= 0 || end > SegmentSearchSize)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return (null, null, null);
            }

            RecordUniformPartSizeHint(index, header);

            if (rangeStart < start || rangeStart >= end)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                if (header.PartSize > 0 && start >= minByte && end <= maxByte)
                {
                    if (rangeStart < start)
                    {
                        maxIndex = Math.Min(maxIndex, index);
                        maxByte = Math.Min(maxByte, start);
                        narrowed = true;
                    }
                    else
                    {
                        minIndex = Math.Max(minIndex, index + 1);
                        minByte = Math.Max(minByte, end);
                        narrowed = true;
                    }
                }

                if (minIndex >= maxIndex) return Fallback();

                int next;
                // The final segment is usually a short tail; dividing a backward miss
                // by its tiny PartSize would overshoot by several segments. Its PartOffset
                // is the exact cumulative size of segments 0..index-1, so start / index
                // gives the exact preceding uniform stride.
                var stride = index == fileSegmentIds.Length - 1 && index > 0 && start > 0
                    ? Math.Max(1L, start / index)
                    : header.PartSize;
                if (stride > 0)
                {
                    var delta = rangeStart < start
                        ? -Math.Max(1L, (start - rangeStart + stride - 1) / stride)
                        : Math.Max(1L, (rangeStart - end) / stride + 1);
                    next = (int)Math.Clamp(index + delta, minIndex, maxIndex - 1);
                }
                else
                {
                    next = rangeStart < start ? index - 1 : index + 1;
                    if (next < minIndex || next >= maxIndex) return Fallback();
                }

                if (visited.Contains(next)) return Fallback();
                index = next;
                continue;
            }

            MemoryStream head;
            try
            {
                await body.DiscardBytesAsync(rangeStart - start, ct).ConfigureAwait(false);
                var tail = end - rangeStart;
                var capacity = tail is > 0 and <= int.MaxValue ? (int)tail : 0;
                head = new MemoryStream(capacity);
                await body.CopyToAsync(head, ct).ConfigureAwait(false);
                head.Position = 0;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                // The fast seek is an optimization, not a separate reliability
                // tier. Falling back routes the same segment through
                // MultiSegmentStream's retry loop instead of failing the range
                // request on the first wedged body.
                if (e is BodyProgressStalledException stalled)
                    PlaybackDiagnosticContext.Current?.RecordBodyStallRecovery(
                        stalled.ProviderId,
                        stalled.ProviderHost,
                        fileSegmentIds[index],
                        stalled.TransferredBytes,
                        attempt: 1);
                return Fallback();
            }
            finally
            {
                await body.DisposeAsync().ConfigureAwait(false);
            }

            if (index + 1 >= fileSegmentIds.Length
                || (_readBudgetBytes is { } budget && head.Length >= budget))
            {
                return (head, null, null);
            }

            // Start read-ahead for the following segments now. The head is already
            // in memory, so waiting until it drains would add a serial fetch to
            // every seek. The wrapper owns the rest in case playback stops early.
            // The player is not blocked on the rest, so none of it is urgent.
            long? remainingBudget = _readBudgetBytes is { } b
                ? Math.Max(0L, b - head.Length)
                : null;
            var rest = GetMultiSegmentStream(index + 1, failFastOnFirstSegment: false, ct,
                urgentFirstSegment: false, maxBytesToRead: remainingBudget);
            return (new DisposableCallbackStream(
                new CombinedStream([Task.FromResult<Stream>(head), Task.FromResult(rest)]),
                onDispose: rest.Dispose,
                onDisposeAsync: rest.DisposeAsync), null, null);
        }

        return Fallback();
    }

    private long? TryGetVerifiedVolumeSizeHint()
    {
        if (fileSegmentIds.Length == 0) return null;
        return VerifiedVolumeSizeHints.TryGetValue(fileSegmentIds, out var hint) && hint.Value > fileSize
            ? hint.Value
            : null;
    }

    private void RecordVerifiedVolumeSizeHint(long verifiedSize)
    {
        if (fileSegmentIds.Length == 0 || verifiedSize <= fileSize) return;
        VerifiedVolumeSizeHints.AddOrUpdate(fileSegmentIds, new StrongBox<long>(verifiedSize));
    }

    private long? TryGetUniformPartSizeHint()
    {
        if (fileSegmentIds.Length <= 1) return null;
        if (UniformPartSizeHints.TryGetValue(fileSegmentIds, out var hint) && hint.Value > 0)
            return hint.Value;
        if (usenetClient is IHotSegmentCacheSeeder seeder
            && seeder.TryGetCachedHeader(fileSegmentIds[0], out var firstHeader)
            && firstHeader is { PartOffset: 0, PartSize: > 0 })
        {
            return firstHeader.PartSize;
        }
        return null;
    }

    private void RecordUniformPartSizeHint(int index, UsenetYencHeader header)
    {
        if (fileSegmentIds.Length <= 1) return;
        if (index == 0)
        {
            if (header.PartOffset == 0 && header.PartSize > 0)
                UniformPartSizeHints.AddOrUpdate(fileSegmentIds, new StrongBox<long>(header.PartSize));
            return;
        }
        if (index == fileSegmentIds.Length - 1)
        {
            if (header.PartOffset > 0 && header.PartOffset % index == 0)
                UniformPartSizeHints.AddOrUpdate(fileSegmentIds, new StrongBox<long>(header.PartOffset / index));
            return;
        }
        if (header.PartSize <= 0 || header.PartOffset != (long)index * header.PartSize) return;
        UniformPartSizeHints.AddOrUpdate(fileSegmentIds, new StrongBox<long>(header.PartSize));
    }

    private Stream GetMultiSegmentStream(int firstSegmentIndex, bool failFastOnFirstSegment,
        CancellationToken cancellationToken, bool urgentFirstSegment = true, long? maxBytesToRead = null)
    {
        if (maxBytesToRead is <= 0 || firstSegmentIndex >= fileSegmentIds.Length)
            return Stream.Null;
        var segmentIds = fileSegmentIds.AsMemory()[firstSegmentIndex..];
        var effectiveReadAheadBytes = maxBytesToRead is { } limit
            ? Math.Min(readAheadBytes, limit)
            : readAheadBytes;
        var bufferedArticleCapacity = CalculateBufferedArticleCapacity(effectiveReadAheadBytes, ExpectedSegmentSize);
        var effectiveArticleCapacity = Math.Min(bufferedArticleCapacity, segmentIds.Length);
        var capacityBytes = ExpectedSegmentSize > long.MaxValue / Math.Max(1, effectiveArticleCapacity)
            ? long.MaxValue
            : ExpectedSegmentSize * effectiveArticleCapacity;
        var effectiveTargetBytes = Math.Min(effectiveReadAheadBytes, capacityBytes);
        return MultiSegmentStream.Create(segmentIds, usenetClient, bufferedArticleCapacity, effectiveTargetBytes,
            ExpectedSegmentSize, failFastOnFirstSegment, cancellationToken, urgentFirstSegment, maxBytesToRead,
            throwOnMissingArticle: ThrowOnMissingArticle);
    }

    internal static int CalculateBufferedArticleCapacity(long targetBytes, long expectedSegmentSize)
    {
        if (targetBytes <= 0) return 0;
        if (expectedSegmentSize <= 0) return 1;

        var articles = targetBytes / expectedSegmentSize;
        if (targetBytes % expectedSegmentSize != 0) articles++;
        return (int)Math.Clamp(articles, 1, MaxBufferedArticles);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _innerStream?.Dispose();
        _disposed = true;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        if (_innerStream != null) await _innerStream.DisposeAsync().ConfigureAwait(false);
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
