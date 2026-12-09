using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Clients.Usenet;

public interface IHotSegmentCacheSeeder
{
    long MaxEntryBytes { get; }
    bool Contains(string segmentId);
    bool TryGetCachedHeader(string segmentId, out UsenetYencHeader? header);
    void Seed(string segmentId, UsenetYencHeader header, byte[] decodedBytes);
}

/// <summary>
/// Small, bounded in-memory LRU cache for recently decoded playback segments.
/// Eliminates repeated NNTP fetches during the startup probe dance (header
/// probe -> tail Cues/moov seek -> sequential play) even when the optional
/// disk segment cache is disabled.
/// </summary>
public sealed class HotSegmentCacheNntpClient : WrappingNntpClient, IHotSegmentCacheSeeder
{
    internal const long DefaultMaxBytes = 24L * 1024 * 1024;
    internal const long DiskBackedMaxBytes = 16L * 1024 * 1024;
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(2);

    private readonly MemoryCache _cache;
    private readonly long _maxEntryBytes;
    private readonly bool _reportCacheHits;

    public HotSegmentCacheNntpClient(
        INntpClient inner,
        long maxBytes = DefaultMaxBytes,
        bool reportCacheHits = false) : base(inner)
    {
        var effectiveMaxBytes = Math.Max(1024 * 1024, maxBytes);
        _maxEntryBytes = Math.Max(1, effectiveMaxBytes / 4);
        _reportCacheHits = reportCacheHits;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = effectiveMaxBytes,
        });
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
        DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, ct);

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
        ct.ThrowIfCancellationRequested();

        if (!IsEligibleForPlaybackCache(ct))
            return await base.DecodedBodyAsync(segmentId, onConnectionReadyAgain, ct).ConfigureAwait(false);

        string id = segmentId;
        if (TryServeFromCache(id, out var cached))
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return cached!;
        }

        var response = await base.DecodedBodyAsync(segmentId, onConnectionReadyAgain, ct).ConfigureAwait(false);
        return WrapForCaching(id, response);
    }

    public override async Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(
        string segmentId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsEligibleForPlaybackCache(ct) && _cache.TryGetValue(segmentId, out _))
            return new UsenetExclusiveConnection(onConnectionReadyAgain: null);
        return await base.AcquireExclusiveConnectionAsync(segmentId, ct).ConfigureAwait(false);
    }

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, UsenetExclusiveConnection exclusiveConnection, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            exclusiveConnection.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
        ct.ThrowIfCancellationRequested();

        if (!IsEligibleForPlaybackCache(ct))
            return await base.DecodedBodyAsync(segmentId, exclusiveConnection, ct).ConfigureAwait(false);

        string id = segmentId;
        if (TryServeFromCache(id, out var cached))
        {
            exclusiveConnection.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return cached!;
        }

        var response = await base.DecodedBodyAsync(segmentId, exclusiveConnection, ct).ConfigureAwait(false);
        return WrapForCaching(id, response);
    }

    public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsEligibleForPlaybackCache(ct))
        {
            await foreach (var result in base.DecodedBodiesPipelinedAsync(segmentIds, depth, ct)
                               .WithCancellation(ct).ConfigureAwait(false))
                yield return result;
            yield break;
        }

        for (var offset = 0; offset < segmentIds.Count;)
        {
            ct.ThrowIfCancellationRequested();
            var id = segmentIds[offset];
            if (TryServeFromCache(id, out var cached))
            {
                offset++;
                yield return new PipelinedBodyResult { SegmentId = id, Found = true, Stream = cached!.Stream };
                continue;
            }

            var missing = new List<string> { id };
            for (var next = offset + 1;
                 next < segmentIds.Count && missing.Count < UsenetProviderConfig.MaximumPipeliningDepth
                                         && !_cache.TryGetValue(segmentIds[next], out _); next++)
                missing.Add(segmentIds[next]);

            var received = 0;
            await foreach (var result in base.DecodedBodiesPipelinedAsync(missing, depth, ct)
                               .WithCancellation(ct).ConfigureAwait(false))
            {
                YencStream? stream = result.Stream;
                if (result.Found && stream is not null)
                    stream = new MemoryCachingYencStream(stream, result.SegmentId, _maxEntryBytes, Store);
                received++;
                offset++;
                yield return result with { Stream = stream };
            }

            if (received != missing.Count)
                throw new EndOfStreamException("Pipelined hot segment cache did not receive every requested article.");
        }
    }

    private static bool IsEligibleForPlaybackCache(CancellationToken ct) =>
        MultiProviderNntpClient.AttributionContext.Value == null &&
        ct.GetContext<DownloadPriorityContext>()?.Priority == SemaphorePriority.High;

    private bool TryServeFromCache(string id, out UsenetDecodedBodyResponse? response)
    {
        if (_cache.TryGetValue(id, out CachedSegment? entry) && entry is not null)
        {
            if (_reportCacheHits)
                PlaybackDiagnosticContext.Current?.RecordCacheHit();
            response = new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedBodyFollows,
                ResponseMessage = "222 - Article retrieved from hot segment cache",
                Stream = new CachedYencStream(entry.Header, new MemoryStream(entry.Bytes, writable: false)),
            };
            return true;
        }

        response = null;
        return false;
    }

    private UsenetDecodedBodyResponse WrapForCaching(string id, UsenetDecodedBodyResponse response)
    {
        if (response.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows || response.Stream is null)
            return response;

        return response with
        {
            Stream = new MemoryCachingYencStream(response.Stream, id, _maxEntryBytes, Store),
        };
    }

    public override long MaxEntryBytes => _maxEntryBytes;

    public override bool Contains(string segmentId) =>
        !string.IsNullOrEmpty(segmentId) && _cache.TryGetValue(segmentId, out _);

    public override bool TryGetCachedHeader(string segmentId, out UsenetYencHeader? header)
    {
        if (!string.IsNullOrEmpty(segmentId)
            && _cache.TryGetValue(segmentId, out CachedSegment? entry)
            && entry is not null)
        {
            header = entry.Header;
            return true;
        }

        header = null;
        return false;
    }

    public override void Seed(string segmentId, UsenetYencHeader header, byte[] decodedBytes)
    {
        if (string.IsNullOrEmpty(segmentId) || header is null) return;
        Store(segmentId, header, decodedBytes);
    }

    private void Store(string segmentId, UsenetYencHeader header, byte[] decodedBytes)
    {
        if (decodedBytes.Length == 0 || decodedBytes.Length > _maxEntryBytes) return;
        _cache.Set(
            segmentId,
            new CachedSegment(header, decodedBytes),
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = EntryLifetime,
                Size = decodedBytes.Length,
            });
    }

    public override void Dispose()
    {
        try
        {
            base.Dispose();
        }
        finally
        {
            _cache.Dispose();
        }
    }

    private sealed record CachedSegment(UsenetYencHeader Header, byte[] Bytes);

    private sealed class MemoryCachingYencStream : YencStream
    {
        private readonly YencStream _source;
        private readonly string _segmentId;
        private readonly long _maxEntryBytes;
        private readonly Action<string, UsenetYencHeader, byte[]> _store;
        private UsenetYencHeader? _header;
        private MemoryStream? _buffer;
        private bool _eof;
        private bool _disabled;
        private int _disposed;

        public MemoryCachingYencStream(
            YencStream source,
            string segmentId,
            long maxEntryBytes,
            Action<string, UsenetYencHeader, byte[]> store) : base()
        {
            _source = source;
            _segmentId = segmentId;
            _maxEntryBytes = maxEntryBytes;
            _store = store;
        }

        public override void ArmReadInactivityWatchdog(TimeSpan inactivity) =>
            _source.ArmReadInactivityWatchdog(inactivity);

        public override long DecodedBytes => _source.DecodedBytes;

        public override async ValueTask<UsenetYencHeader?> GetYencHeadersAsync(
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var header = await _source.GetYencHeadersAsync(cancellationToken).ConfigureAwait(false);
            CaptureHeader(header);
            return header;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;

            if (_header is null && !_disabled)
                CaptureHeader(await _source.GetYencHeadersAsync(cancellationToken).ConfigureAwait(false));

            int read;
            try
            {
                read = await _source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                DisableCapture();
                throw;
            }

            if (read > 0)
            {
                if (!_disabled)
                {
                    if (_buffer is null)
                    {
                        var initialCapacity = _header is { PartSize: > 0 } h && h.PartSize <= _maxEntryBytes
                            ? (int)h.PartSize
                            : 0;
                        _buffer = new MemoryStream(initialCapacity);
                    }

                    if (_buffer.Length + read > _maxEntryBytes)
                        DisableCapture();
                    else
                        _buffer.Write(buffer.Span[..read]);
                }
            }
            else
            {
                _eof = true;
            }

            return read;
        }

        private void CaptureHeader(UsenetYencHeader? header)
        {
            _header = header;
            if (header is null || header.PartSize <= 0 || header.PartSize > _maxEntryBytes)
                DisableCapture();
        }

        private void DisableCapture()
        {
            _disabled = true;
            _buffer?.Dispose();
            _buffer = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _source.Dispose();
                }
                catch
                {
                    DisableCapture();
                    throw;
                }
                finally
                {
                    try
                    {
                        if (_eof && !_disabled && _header is not null && _buffer is not null
                            && _buffer.Length == _header.PartSize)
                        {
                            _store(_segmentId, _header, _buffer.ToArray());
                        }
                    }
                    finally
                    {
                        _buffer?.Dispose();
                        _buffer = null;
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}
