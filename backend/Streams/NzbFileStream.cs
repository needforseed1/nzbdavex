using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Models;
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
) : FastReadOnlyStream
{
    internal const int MaxBufferedArticles = 512;

    private long _position;
    private bool _disposed;
    private Stream? _innerStream;
    // The exposed length can be a historical payload limit. Segment headers
    // describe the complete underlying volume, including archive trailers.
    private long? _verifiedSegmentSize;
    private long SegmentSearchSize => _verifiedSegmentSize ?? fileSize;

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
        long? authoritativeSize = null, bool estimateTransientFailures = true)
    {
        var searchSize = authoritativeSize ?? SegmentSearchSize;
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
            new LongRange(0, fileSegmentIds.Length),
            new LongRange(0, searchSize),
            async (guess, currentIndexRange, currentByteRange) =>
            {
                try
                {
                    var header = await usenetClient.GetYencHeadersAsync(fileSegmentIds[guess], ct).ConfigureAwait(false);
                    if (authoritativeSize.HasValue &&
                        (header.FileSize != searchSize || header.PartOffset < 0 || header.PartSize <= 0 ||
                         header.PartOffset > searchSize || header.PartSize > searchSize - header.PartOffset))
                        throw new SeekPositionNotFoundException("Inconsistent segment bounds during seek recovery.");
                    return new LongRange(header.PartOffset, header.PartOffset + header.PartSize);
                }
                catch (UsenetArticleNotFoundException e) when (!authoritativeSize.HasValue)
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
        if (rangeStart == 0) return GetMultiSegmentStream(0, failFastOnFirstSegment: true, cancellationToken);
        // The request is blocked until the seek resolves.
        using var urgency = UrgentRead.Scope(true);
        var fast = await TryGetSeekStreamFast(rangeStart, cancellationToken).ConfigureAwait(false);
        if (fast != null) return fast;

        InterpolationSearch.Result foundSegment;
        try
        {
            foundSegment = await SeekSegment(rangeStart, cancellationToken).ConfigureAwait(false);
        }
        catch (SeekPositionNotFoundException) when (fileSegmentIds.Length > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var last = await usenetClient.GetYencHeadersAsync(fileSegmentIds[^1], cancellationToken)
                .ConfigureAwait(false);
            // Only a self-consistent final segment can establish a new search
            // bound. Never turn unavailable articles into estimated recovery.
            if (last.FileSize <= 0 || last.PartOffset < 0 || last.PartOffset >= last.FileSize ||
                last.PartSize != last.FileSize - last.PartOffset ||
                last.FileSize == SegmentSearchSize || rangeStart >= last.FileSize)
                throw;

            foundSegment = await SeekSegment(rangeStart, cancellationToken, last.FileSize).ConfigureAwait(false);
            Log.Warning("Recovered seek at {Offset} using segment volume size {ActualSize}; stored size was {StoredSize}.",
                rangeStart, last.FileSize, SegmentSearchSize);
            _verifiedSegmentSize = last.FileSize;
        }
        var stream = GetMultiSegmentStream(foundSegment.FoundIndex, failFastOnFirstSegment: false, cancellationToken);
        try
        {
            var rawDiscard = rangeStart - foundSegment.FoundByteRange.StartInclusive;
            var maxDiscard = Math.Max(0L, foundSegment.FoundByteRange.Count - 1);
            var discard = Math.Clamp(rawDiscard, 0L, maxDiscard);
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

    private async Task<Stream?> TryGetSeekStreamFast(long rangeStart, CancellationToken ct)
    {
        var avg = ExpectedSegmentSize;
        if (avg <= 0 || fileSegmentIds.Length == 0) return null;

        var index = (int)Math.Clamp(rangeStart / avg, 0, fileSegmentIds.Length - 1);

        for (var step = 0; step <= MaxSeekGuessCorrection; step++)
        {
            UsenetDecodedBodyResponse response;
            try
            {
                response = await usenetClient.DecodedBodyAsync(fileSegmentIds[index], ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && !e.IsCancellationException())
            {
                return null;
            }

            var body = response.Stream;
            if (body is null) return null;
            UsenetYencHeader? header;
            try
            {
                header = await body.GetYencHeadersAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && !e.IsCancellationException())
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return null;
            }
            catch
            {
                await body.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            if (header == null)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            var start = header.PartOffset;
            var end = header.PartOffset + header.PartSize;

            if (rangeStart < start || rangeStart >= end)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                var next = rangeStart < start ? index - 1 : index + 1;
                if (next < 0 || next >= fileSegmentIds.Length) return null;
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
                return null;
            }
            finally
            {
                await body.DisposeAsync().ConfigureAwait(false);
            }

            // Start read-ahead for the following segments now. The head is already
            // in memory, so waiting until it drains would add a serial fetch to
            // every seek. The wrapper owns the rest in case playback stops early.
            // The player is not blocked on the rest, so none of it is urgent.
            var rest = GetMultiSegmentStream(index + 1, failFastOnFirstSegment: false, ct,
                urgentFirstSegment: false);
            return new DisposableCallbackStream(
                new CombinedStream([Task.FromResult<Stream>(head), Task.FromResult(rest)]),
                onDispose: rest.Dispose,
                onDisposeAsync: rest.DisposeAsync);
        }

        return null;
    }

    private Stream GetMultiSegmentStream(int firstSegmentIndex, bool failFastOnFirstSegment,
        CancellationToken cancellationToken, bool urgentFirstSegment = true)
    {
        var segmentIds = fileSegmentIds.AsMemory()[firstSegmentIndex..];
        var bufferedArticleCapacity = CalculateBufferedArticleCapacity(readAheadBytes, ExpectedSegmentSize);
        var effectiveArticleCapacity = Math.Min(bufferedArticleCapacity, segmentIds.Length);
        var capacityBytes = ExpectedSegmentSize > long.MaxValue / Math.Max(1, effectiveArticleCapacity)
            ? long.MaxValue
            : ExpectedSegmentSize * effectiveArticleCapacity;
        var effectiveTargetBytes = Math.Min(readAheadBytes, capacityBytes);
        return MultiSegmentStream.Create(segmentIds, usenetClient, bufferedArticleCapacity, effectiveTargetBytes,
            ExpectedSegmentSize, failFastOnFirstSegment, cancellationToken, urgentFirstSegment);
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
