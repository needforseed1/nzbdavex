using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Streams;

public class DavMultipartFileStream : Stream, IPlaybackRangeHintStream
{
    private const long DeferredPreWarmThresholdBytes = 1024 * 1024;

    private readonly DavMultipartFile _mpf;
    private readonly INntpClient _usenetClient;
    private readonly long _readAheadBytes;
    private readonly LazyRarResolver? _resolver;
    private readonly long _length;

    private long _position;
    private long? _readBudgetBytes;
    private int _currentPartIndex = -1;
    private Stream? _currentPartStream;
    private long _currentPartRemaining;
    private bool _currentPartIsPadding;
    private int _preWarmStarted;
    private bool _disposed;

    public DavMultipartFileStream(
        DavMultipartFile mpf,
        INntpClient usenetClient,
        long readAheadBytes,
        LazyRarResolver? resolver)
    {
        _mpf = mpf;
        _usenetClient = usenetClient;
        _readAheadBytes = readAheadBytes;
        _resolver = resolver;
        _length = ComputeLength(mpf.Metadata);

        if (_resolver != null && ShouldPreWarmImmediately(_mpf.Metadata))
            TryStartPreWarm();
    }

    internal static bool ShouldPreWarmImmediately(DavMultipartFile.Meta meta)
    {
        if (!meta.IsLazy || meta.PendingParts is not { Length: > 0 } pending)
            return false;
        // Cached prefixes parse in memory with zero NNTP I/O, so warming in the
        // constructor is free. Deferred volumes (HeaderPrefix == null) require
        // NNTP BODY fetches; deferring background pre-warm until sequential reads
        // are underway prevents startup probes and high-priority tail seeks
        // (MKV Cues / MP4 moov) from contending with or coalescing onto
        // Low-priority pre-warm work.
        foreach (var part in pending)
        {
            if (part.HeaderPrefix is not { Length: > 0 })
                return false;
        }
        return true;
    }

    private bool ShouldStartDeferredPreWarm()
    {
        if (_readBudgetBytes is { } remaining && remaining <= 0)
            return false;
        if (_position >= DeferredPreWarmThresholdBytes)
            return true;
        var firstPartLen = _mpf.Metadata.FileParts is { Length: > 0 } parts
            ? parts[0].FilePartByteRange.Count
            : 0L;
        return firstPartLen > 0
            && firstPartLen < DeferredPreWarmThresholdBytes * 2
            && _position > 0
            && (_readBudgetBytes is null || _readBudgetBytes.Value + _position >= firstPartLen);
    }

    private void TryStartPreWarm()
    {
        if (_resolver == null
            || !_mpf.Metadata.IsLazy
            || (_mpf.Metadata.PendingParts?.Length ?? 0) == 0)
            return;
        if (Interlocked.Exchange(ref _preWarmStarted, 1) != 0)
            return;

        // Fire-and-forget: resolve every trailing volume's header in the
        // BACKGROUND so reads never block on it. Suppress ExecutionContext
        // flow so request-scoped AsyncLocals (PlaybackDiagnosticContext,
        // ProviderUsageTracker, ReadSessionScope) never leak into background
        // pre-warming.
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(PreWarmAsync);
        }
    }

    // Background resolution of every trailing volume. Self-observing: a missing
    // or unreachable trailing volume must neither surface as an unobserved task
    // fault nor break playback — byte 0 and every volume up to the failure still
    // stream fine. If the player actually reaches the bad volume, the on-demand
    // read path raises the error there, in context.
    private async Task PreWarmAsync()
    {
        try
        {
            await _resolver!
                .EnsureResolvedThroughAsync(_mpf, long.MaxValue, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Debug(e,
                "Background RAR pre-warm for {Id} did not finish; trailing volumes will resolve on demand.",
                _mpf.Id);
        }
    }

    public override void Flush()
    {
        _currentPartStream?.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        return ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_position >= _length || buffer.IsEmpty) return 0;

        var bytesToRead = (int)Math.Min(buffer.Length, _length - _position);
        var slice = buffer[..bytesToRead];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_currentPartStream is null)
            {
                if (!await OpenNextPartStreamAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
            }

            var readLimit = (int)Math.Min(slice.Length, _currentPartRemaining);
            var read = readLimit > 0
                ? await _currentPartStream!.ReadAsync(slice[..readLimit], cancellationToken).ConfigureAwait(false)
                : 0;
            if (read > 0)
            {
                _position += read;
                _currentPartRemaining -= read;
                if (_readBudgetBytes.HasValue)
                    _readBudgetBytes = Math.Max(0L, _readBudgetBytes.Value - read);
                if (_resolver != null
                    && _mpf.Metadata.IsLazy
                    && Volatile.Read(ref _preWarmStarted) == 0
                    && ShouldStartDeferredPreWarm())
                {
                    TryStartPreWarm();
                }
                if (_currentPartRemaining == 0)
                    await CloseCurrentPartAsync(advancePart: true).ConfigureAwait(false);
                return read;
            }

            // Underlying part returned EOF before its declared FilePartByteRange
            // was exhausted (e.g., short zero-filled segment or truncated volume).
            // Never silently concatenate the next volume at a shifted offset.
            if (_currentPartRemaining > 0 && !_currentPartIsPadding)
            {
                if (_mpf.Metadata.AesParams is not null)
                    throw new EndOfStreamException(
                        $"Encrypted archive volume {_currentPartIndex} ended {_currentPartRemaining} bytes short of its declared length.");

                await _currentPartStream!.DisposeAsync().ConfigureAwait(false);
                _currentPartStream = new ZeroFilledSegmentStream(
                    _currentPartRemaining,
                    $"multipart-volume-{_currentPartIndex}",
                    PlaybackDiagnosticContext.Current);
                _currentPartIsPadding = true;
                continue;
            }

            await CloseCurrentPartAsync(advancePart: true).ConfigureAwait(false);
        }
    }

    public void SetReadBudget(long? maxBytes)
    {
        _readBudgetBytes = maxBytes is >= 0 ? maxBytes : null;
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
        _currentPartStream?.Dispose();
        _currentPartStream = null;
        _currentPartIndex = -1;
        _currentPartRemaining = 0;
        _currentPartIsPadding = false;
        return _position;
    }

    public override void SetLength(long value)
    {
        throw new InvalidOperationException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new InvalidOperationException();
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    // Walks resolved FileParts + pending estimates so HEAD/Length-aware
    // clients see the stable inner-file size from the moment of mount. The
    // estimates are adjusted at import time so this matches the real
    // uncompressed size byte-exact.
    // Old MemoryPack blobs predate the lazy fields, so PendingParts can be
    // null after deserialization despite the property initializer. Guard
    // every iteration with ?? [] to stay safe.
    private static long ComputeLength(DavMultipartFile.Meta meta)
    {
        // Resolving one part replaces its estimate with the true payload size.
        // The remaining estimates can then drift from the original file size.
        if (meta.IsLazy && meta.AesParams is null && meta.ExpectedRarFileSize is { } expected)
            return expected;

        var sum = 0L;
        foreach (var p in meta.FileParts ?? []) sum += p.FilePartByteRange.Count;
        foreach (var p in meta.PendingParts ?? []) sum += p.EstimatedDataSize;
        return sum;
    }

    private (int filePartIndex, long filePartOffset) SeekFilePart(
        DavMultipartFile.Meta meta,
        long byteOffset)
    {
        long offset = 0;
        var fileParts = meta.FileParts ?? [];
        for (var i = 0; i < fileParts.Length; i++)
        {
            var filePart = fileParts[i];
            var nextOffset = offset + filePart.FilePartByteRange.Count;
            if (byteOffset < nextOffset)
                return (i, offset);
            offset = nextOffset;
        }

        throw new SeekPositionNotFoundException($"Corrupt file. Cannot seek to byte position {byteOffset}.");
    }

    private async Task<bool> OpenNextPartStreamAsync(CancellationToken ct)
    {
        long extraOffset = 0;
        if (_currentPartIndex < 0)
        {
            var meta = await EnsureCoveringAsync(_position, ct).ConfigureAwait(false);
            if (_position == 0)
            {
                _currentPartIndex = 0;
                extraOffset = 0;
            }
            else
            {
                var (partIdx, partOffset) = SeekFilePart(meta, _position);
                _currentPartIndex = partIdx;
                extraOffset = _position - partOffset;
            }
        }

        var currentMeta = _mpf.Metadata;
        var fileParts = currentMeta.FileParts ?? [];
        if (_currentPartIndex >= fileParts.Length)
        {
            if (_resolver != null && currentMeta.IsLazy && (currentMeta.PendingParts?.Length ?? 0) > 0)
            {
                currentMeta = await _resolver.ResolveNextAsync(_mpf, ct).ConfigureAwait(false);
                fileParts = currentMeta.FileParts ?? [];
            }

            if (_currentPartIndex >= fileParts.Length)
                return false;
        }

        var part = fileParts[_currentPartIndex];
        var remaining = part.FilePartByteRange.Count - extraOffset;
        var stream = await OpenPartAsync(part, extraOffset, ct).ConfigureAwait(false);
        _currentPartStream = stream;
        _currentPartRemaining = remaining;
        _currentPartIsPadding = false;
        return true;
    }

    private async Task CloseCurrentPartAsync(bool advancePart)
    {
        if (_currentPartStream is not null)
        {
            await _currentPartStream.DisposeAsync().ConfigureAwait(false);
            _currentPartStream = null;
        }
        _currentPartRemaining = 0;
        _currentPartIsPadding = false;
        if (advancePart) _currentPartIndex++;
    }

    // Resolve trailing volumes up to (and including) the one that contains
    // `byteOffset` so SeekFilePart can map the offset to an exact slot.
    // No-op for non-lazy archives.
    private async Task<DavMultipartFile.Meta> EnsureCoveringAsync(long byteOffset, CancellationToken ct)
    {
        if (_resolver is null || !_mpf.Metadata.IsLazy) return _mpf.Metadata;
        return await _resolver.EnsureResolvedThroughAsync(_mpf, byteOffset, ct).ConfigureAwait(false);
    }

    private async Task<Stream> OpenPartAsync(DavMultipartFile.FilePart part, long extraOffset, CancellationToken ct)
    {
        var volumeSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
            part.SegmentIds, part.SegmentIdByteRange.Count, part.FilePartByteRange.EndExclusive,
            _usenetClient, ct).ConfigureAwait(false);
        var stream = _usenetClient.GetFileStream(part.SegmentIds, volumeSize, _readAheadBytes);
        var partRemaining = Math.Max(0L, part.FilePartByteRange.Count - extraOffset);
        var partBudget = _readBudgetBytes is { } budget
            ? Math.Min(partRemaining, budget)
            : partRemaining;
        stream.SetReadBudget(partBudget);
        stream.Seek(part.FilePartByteRange.StartInclusive + extraOffset, SeekOrigin.Begin);
        return stream.LimitLength(partRemaining);
    }

    protected override void Dispose(bool disposing)
    {
        if (_disposed) return;
        _currentPartStream?.Dispose();
        _currentPartStream = null;
        _disposed = true;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        if (_currentPartStream != null)
        {
            await _currentPartStream.DisposeAsync().ConfigureAwait(false);
            _currentPartStream = null;
        }
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
