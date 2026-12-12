using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;
using SharpCompress.Common.Rar;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Services;

// Resolves PendingParts of a lazy multipart RAR archive on demand.
// First reader to need part N parses its prep-cached header prefix (or fetches
// the segment for older blobs); subsequent readers reuse the resolved
// FilePart. The whole resolved archive is written back to the blob-store so
// restarts also reuse it.
public class LazyRarResolver : IDisposable
{
    private readonly INntpClient usenetClient;
    private readonly ConfigManager configManager;

    public LazyRarResolver(UsenetStreamingClient usenetClient, ConfigManager configManager)
        : this((INntpClient)usenetClient, configManager) { }

    internal LazyRarResolver(INntpClient usenetClient, ConfigManager configManager)
    {
        this.usenetClient = usenetClient;
        this.configManager = configManager;
    }

    private const int MaxConcurrentPasswordedHeaderParses = 1;
    private const int MaxConcurrentPasswordedNetworkFetches = 8;
    private const int MaxConcurrentPasswordedNetworkHeaderParses = 2;
    private static readonly TimeSpan SharedResolutionTimeout = TimeSpan.FromSeconds(90);

    private readonly LazyRarResolutionCache _resolutionCache = new();
    private readonly SemaphoreSlim _passwordedCpuHeaderParses =
        new(MaxConcurrentPasswordedHeaderParses);
    private readonly SemaphoreSlim _passwordedNetworkHeaderParses =
        new(MaxConcurrentPasswordedNetworkHeaderParses);

    private readonly ConcurrentDictionary<Guid, Persistor> _persistors = new();

    private sealed class Persistor
    {
        public readonly SemaphoreSlim Sem = new(1, 1);
        public int ActiveWriters;
        public int MaxResolvedPartCount;
        public long LatestStamp;
    }

    // Resolve enough trailing volumes to cover targetByteOffset and return
    // the updated Meta. Needed volumes run in bounded parallel — critical for
    // the end-of-file metadata read a player issues on open, which otherwise
    // serializes one volume at a time and stalls playback for seconds.
    public async Task<DavMultipartFile.Meta> EnsureResolvedThroughAsync(
        DavMultipartFile mpf,
        long targetByteOffset,
        CancellationToken ct)
    {
        var meta = mpf.Metadata;
        if (!meta.IsLazy) return meta;
        if ((meta.PendingParts?.Length ?? 0) > 0)
            CachedRarHeaderWarmup.CancelActivePostHealthTail();

        // Reuse derived keys when consecutive header parameters match. Each walk
        // owns its keys until all of its shared resolution work has drained.
        var rar3DerivedKeyCache = meta.ArchivePassword is null
            ? null
            : new Rar3DerivedKeyCache();
        var rar5DerivedKeyCache = meta.ArchivePassword is null
            ? null
            : new Rar5DerivedKeyCache(deferPswCheck: (meta.FileParts?.Length ?? 0) > 0);

        var metrics = new LazyRarResolutionMetrics(mpf.Id, rar3DerivedKeyCache, rar5DerivedKeyCache);
        var outcome = "failed";
        try
        {
            while (true)
            {
                // Old MemoryPack blobs may deserialize PendingParts as null despite
                // the property initializer; treat that as "nothing to resolve".
                var pending = meta.PendingParts ?? [];
                if (pending.Length == 0) { outcome = "resolved"; return meta; }

                var resolvedBytes = SumResolvedBytes(meta);
                if (resolvedBytes > targetByteOffset) { outcome = "covered"; return meta; }

                // Decide how many trailing parts to resolve based on estimates. The
                // estimates are adjusted at import time so cumulative sums match the
                // true file length. Real RAR continuation headers can still differ
                // from the import-time estimate, so after committing exact ranges we
                // loop until the exact resolved map really covers targetByteOffset.
                var count = 0;
                var runningTotal = resolvedBytes;
                foreach (var p in pending)
                {
                    count++;
                    runningTotal += p.EstimatedDataSize;
                    if (runningTotal > targetByteOffset) break;
                }

                var evidence = CachedRarHeaderEvidenceCache.Shared.ForArchive(meta);
                var partsToResolve = new DavMultipartFile.PendingPart[count];
                Array.Copy(pending, partsToResolve, count);

                // Preserve configured fan-out for ordinary RARs. For passworded RARs
                // with cached prefixes, keep CPU KDF work serialized; when trailing
                // volumes were deferred (no cached prefix), allow bounded parallel
                // NNTP prefix fetches while _passwordedCpuHeaderParses keeps CPU
                // header decryption capped to a single slot.
                var hasNetworkFetches = partsToResolve.Any(p => p.HeaderPrefix is not { Length: > 0 });
                var maxConcurrency = GetResolutionConcurrency(
                    configManager.GetMaxDownloadConnections(),
                    meta.ArchivePassword,
                    hasNetworkFetches);
                using var semaphore = new SemaphoreSlim(maxConcurrency);
                using var batchCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(ct);
                var batchToken = batchCts.Token;

                var resolveTasks = partsToResolve.Select(async (part, index) =>
                {
                    await semaphore.WaitAsync(batchToken).ConfigureAwait(false);
                    try
                    {
                        return await GetOrStartResolutionAsync(
                            mpf,
                            part,
                            (meta.FileParts?.Length ?? 0) + index,
                            rar3DerivedKeyCache,
                            rar5DerivedKeyCache,
                            evidence, metrics, batchToken).ConfigureAwait(false);
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        // Fail fast: cancel unstarted sibling volume waits once any
                        // volume fails with a non-cancellation error.
                        try { batchCts.Cancel(); } catch (ObjectDisposedException) { }
                        throw;
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                }).ToArray();

                var beforeResolvedBytes = resolvedBytes;
                var beforePendingCount = pending.Length;
                DavMultipartFile.FilePart[] resolveds;
                try
                {
                    resolveds = await Task.WhenAll(resolveTasks).ConfigureAwait(false);
                }
                catch
                {
                    // Surface the real non-cancellation fault if one triggered batch abort.
                    var primaryFault = resolveTasks
                        .Where(t => t.IsFaulted && t.Exception is not null)
                        .SelectMany(t => t.Exception!.InnerExceptions)
                        .FirstOrDefault(e => !e.IsCancellationException());
                    if (primaryFault is not null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(primaryFault).Throw();
                    throw;
                }
                meta = CommitResolvedBatch(mpf, resolveds);

                var afterPendingCount = (meta.PendingParts ?? []).Length;
                if (SumResolvedBytes(meta) == beforeResolvedBytes && afterPendingCount == beforePendingCount)
                {
                    Log.Warning(
                        "Lazy RAR resolver made no progress for {Id} while seeking to {Offset}; archive mapping may be invalid.",
                        mpf.Id, targetByteOffset);
                    return meta;
                }
            }
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally { metrics.Finish(outcome); }
    }

    internal static int GetResolutionConcurrency(
        int configuredConcurrency,
        string? archivePassword) =>
        GetResolutionConcurrency(configuredConcurrency, archivePassword, hasNetworkFetches: false);

    internal static int GetResolutionConcurrency(
        int configuredConcurrency,
        string? archivePassword,
        bool hasNetworkFetches)
    {
        var concurrency = Math.Max(1, configuredConcurrency);
        if (archivePassword is null) return concurrency;
        return hasNetworkFetches
            ? Math.Min(concurrency, MaxConcurrentPasswordedNetworkFetches)
            : Math.Min(concurrency, MaxConcurrentPasswordedHeaderParses);
    }

    // Convenience for the sequential read path (DavMultipartFileStream
    // crossing a single volume boundary during playback). Resolves just one
    // part — enough to keep the iterator advancing.
    public async Task<DavMultipartFile.Meta> ResolveNextAsync(
        DavMultipartFile mpf,
        CancellationToken ct)
    {
        var meta = mpf.Metadata;
        var pending = meta.PendingParts ?? [];
        if (!meta.IsLazy || pending.Length == 0) return meta;
        CachedRarHeaderWarmup.CancelActivePostHealthTail();

        var rar3DerivedKeyCache = meta.ArchivePassword is null
            ? null
            : new Rar3DerivedKeyCache();
        var rar5DerivedKeyCache = meta.ArchivePassword is null
            ? null
            : new Rar5DerivedKeyCache(deferPswCheck: (meta.FileParts?.Length ?? 0) > 0);
        var metrics = new LazyRarResolutionMetrics(mpf.Id, rar3DerivedKeyCache, rar5DerivedKeyCache);
        var outcome = "failed";
        try
        {
            var resolved = await GetOrStartResolutionAsync(
                mpf, pending[0], meta.FileParts?.Length ?? 0, rar3DerivedKeyCache, rar5DerivedKeyCache,
                CachedRarHeaderEvidenceCache.Shared.ForArchive(meta), metrics, ct).ConfigureAwait(false);
            var result = CommitResolvedBatch(mpf, [resolved]);
            outcome = "resolved";
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally { metrics.Finish(outcome); }
    }

    // Coalesce by absolute ordinal and first segment ID. Two concurrent readers
    // asking for the same volume share one resolution regardless of where
    // it currently sits in PendingParts.
    private Task<DavMultipartFile.FilePart> GetOrStartResolutionAsync(
        DavMultipartFile mpf,
        DavMultipartFile.PendingPart pending,
        int volumeIndex,
        Rar3DerivedKeyCache? rar3DerivedKeyCache,
        Rar5DerivedKeyCache? rar5DerivedKeyCache,
        CachedRarHeaderEvidenceCache.Scope? evidence,
        LazyRarResolutionMetrics metrics,
        CancellationToken callerCt)
    {
        var firstSeg = pending.SegmentIds.FirstOrDefault()
            ?? throw new InvalidDataException("Lazy RAR pending volume has no segment IDs.");

        // Decouple shared work from a single caller's cancellation so one
        // request bailing out doesn't kill resolution for others, while still
        // preserving High playback priority and enforcing a bounded timeout.
        var callerPriority = callerCt.GetContext<DownloadPriorityContext>();
        return _resolutionCache.GetOrCreateAsync(
            mpf.Id,
            $"{volumeIndex}:{firstSeg}",
            async () =>
            {
                using var workCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
                workCts.CancelAfter(SharedResolutionTimeout);
                if (callerPriority is not null)
                    workCts.SetContext(callerPriority);
                return await DoResolveAsync(
                    mpf,
                    pending,
                    rar3DerivedKeyCache,
                    rar5DerivedKeyCache,
                    workCts.Token, evidence, metrics, volumeIndex).ConfigureAwait(false);
            },
            callerCt);
    }

    internal async Task<DavMultipartFile.FilePart> DoResolveAsync(
        DavMultipartFile mpf,
        DavMultipartFile.PendingPart pending,
        Rar3DerivedKeyCache? rar3DerivedKeyCache,
        Rar5DerivedKeyCache? rar5DerivedKeyCache,
        CancellationToken ct,
        CachedRarHeaderEvidenceCache.Scope? evidence = null,
        LazyRarResolutionMetrics? metrics = null,
        int? volumeIndex = null)
    {
        using var work = metrics?.StartWork();
        ct.ThrowIfCancellationRequested();
        if (pending.ExpectedPrefixHash is null && evidence?.TryGet(pending, out var reused) == true)
        {
            metrics?.RecordWarmupReuse();
            return reused;
        }

        var meta = mpf.Metadata;
        var filePartsCount = meta.FileParts?.Length ?? 0;
        var pendingParts = meta.PendingParts ?? [];
        var expectedVolume = volumeIndex ?? (filePartsCount + Array.IndexOf(pendingParts, pending));
        var isLastVolume = expectedVolume == filePartsCount + pendingParts.Length - 1;
        var pathInArchive = meta.PathInArchive
            ?? throw new InvalidOperationException("Lazy RAR meta missing PathInArchive.");

        IRarHeader? match = null;
        var retainedPrefix = pending.HeaderPrefix;
        var warmed = retainedPrefix is null && meta.AesParams is not null
            ? DeferredRarPrefixWarmup.Find(mpf.Id, pending.SegmentIds[0]) : null;
        if (warmed is not null) metrics?.RecordWarmupReuse();
        if (pending.ExpectedPrefixHash is { } expectedHash)
        {
            retainedPrefix ??= warmed ?? await FetchHeaderPrefixAsync(usenetClient, pending.SegmentIds[0], ct).ConfigureAwait(false);
            if (retainedPrefix is null ||
                !System.Security.Cryptography.MD5.HashData(retainedPrefix).AsSpan().SequenceEqual(expectedHash))
                throw new InvalidDataException($"RAR volume {expectedVolume} failed its PAR2 prefix check.");
        }
        if (retainedPrefix is { Length: > 0 } prefix)
        {
            try
            {
                using var prefixTiming = metrics?.CachedPrefix();
                await using var prefixStream = new LongSeekablePrefixStream(prefix);
                match = await RarUtil.FindContinuationHeaderAsync(
                    prefixStream,
                    meta.ArchivePassword,
                    pathInArchive,
                    rar3DerivedKeyCache,
                    rar5DerivedKeyCache,
                    ct, expectedVolume).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not InvalidDataException && !e.IsCancellationException())
            {
                // Prefix parsing is an optimization. Unusual oversized headers
                // and old/corrupt cached prefixes remain supported by opening
                // the authoritative volume stream below.
                Log.Debug(e,
                    "Cached lazy RAR header prefix was insufficient for {Id}; retrying from Usenet.",
                    mpf.Id);
            }
        }

        if (match is null && (meta.ArchivePassword is not null || warmed is not null) && retainedPrefix is not { Length: > 0 })
        {
            // Deferred passworded volume: fetch only the 16 KB header prefix over
            // NNTP in parallel, then serialize the CPU header decryption behind
            // _passwordedCpuHeaderParses so network RTTs overlap without spiking CPU.
            byte[]? fetchedPrefix = warmed;
            if (fetchedPrefix is null)
            {
                try
                {
                    using var networkTiming = metrics?.NetworkHeader();
                    using var discardZeroFill = new PlaybackZeroFillScope(discard: true);
                    fetchedPrefix = await FetchHeaderPrefixAsync(usenetClient, pending.SegmentIds[0], ct).ConfigureAwait(false);
                }
                catch (Exception e) when (!e.IsCancellationException())
                {
                    Log.Debug(e,
                        "Network prefix fetch failed for lazy RAR {Id}; falling back to full volume stream.",
                        mpf.Id);
                }
            }

            if (fetchedPrefix is { Length: > 0 })
            {
                await _passwordedCpuHeaderParses.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await using var prefixStream = new LongSeekablePrefixStream(fetchedPrefix);
                    match = await RarUtil.FindContinuationHeaderAsync(
                        prefixStream,
                        meta.ArchivePassword,
                        pathInArchive,
                        rar3DerivedKeyCache,
                        rar5DerivedKeyCache,
                        ct, expectedVolume).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not InvalidDataException && !e.IsCancellationException())
                {
                    Log.Debug(e,
                        "Fetched 16 KB lazy RAR header prefix was insufficient for {Id}; retrying full volume stream.",
                        mpf.Id);
                }
                finally
                {
                    _passwordedCpuHeaderParses.Release();
                }
            }
        }

        if (match is null)
        {
            var gateNetworkParse = meta.ArchivePassword is not null;
            if (gateNetworkParse)
                await _passwordedNetworkHeaderParses.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var networkTiming = metrics?.NetworkHeader();
                using var discardZeroFill = new PlaybackZeroFillScope(discard: true);
                var initialSize = pending.SegmentIdByteRange.Count;
                if (initialSize > 0)
                {
                    await using var stream = usenetClient.GetFileStream(
                        pending.SegmentIds, initialSize, readAheadBytes: 0);
                    match = await RarUtil.FindContinuationHeaderAsync(
                        stream,
                        meta.ArchivePassword,
                        pathInArchive,
                        rar3DerivedKeyCache,
                        rar5DerivedKeyCache,
                        ct, expectedVolume).ConfigureAwait(false);
                }

                // If the stored SegmentIdByteRange was underestimated and caused
                // premature EOF before the continuation header, probe the true
                // volume size from Usenet and retry once.
                if (match is null)
                {
                    var probedSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
                        pending.SegmentIds, initialSize, Math.Max(initialSize + 1, 1),
                        usenetClient, ct).ConfigureAwait(false);
                    if (probedSize > initialSize)
                    {
                        await using var retryStream = usenetClient.GetFileStream(
                            pending.SegmentIds, probedSize, readAheadBytes: 0);
                        match = await RarUtil.FindContinuationHeaderAsync(
                            retryStream,
                            meta.ArchivePassword,
                            pathInArchive,
                            rar3DerivedKeyCache,
                            rar5DerivedKeyCache,
                            ct, expectedVolume).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (gateNetworkParse) _passwordedNetworkHeaderParses.Release();
            }
        }

        if (match is null)
            throw new InvalidDataException(
                $"Lazy RAR resolution: continuation header for '{pathInArchive}' not found in trailing volume.");

        if (match.GetIsSolid())
            throw new InvalidDataException(
                $"Lazy RAR resolution: trailing volume for '{pathInArchive}' is solid and unsupported.");

        if (!match.GetIsSplitBefore() || match.GetIsSplitAfter() == isLastVolume)
            throw new InvalidDataException(
                $"Lazy RAR resolution: invalid split flags for '{pathInArchive}' in volume {expectedVolume}.");
        var expectedSize = meta.ExpectedRarFileSize ?? meta.AesParams?.DecodedSize;
        if (expectedSize is { } size && match.GetUncompressedSize() != size ||
            match.GetIsEncrypted() != (meta.AesParams is not null) ||
            meta.RarHeaderIdentity is { } identity && CachedRarHeaderParser.CaptureFingerprint(match).Identity != identity)
            throw new InvalidDataException(
                $"Lazy RAR resolution: inconsistent member header for '{pathInArchive}' in volume {expectedVolume}.");

        var dataStart = match.GetDataStartPosition();
        var dataSize = match.GetAdditionalDataSize();
        if (dataStart < 0 || dataSize <= 0)
            throw new InvalidDataException(
                $"Lazy RAR resolution: invalid payload bounds ({dataStart}, {dataSize}) for '{pathInArchive}'.");
        var payloadEnd = checked(dataStart + dataSize);
        long volumeSize;
        using (pending.SegmentIdByteRange.Count < payloadEnd ? metrics?.BoundsRepair() : null)
            volumeSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
                pending.SegmentIds, pending.SegmentIdByteRange.Count, payloadEnd,
                usenetClient, ct).ConfigureAwait(false);
        return new DavMultipartFile.FilePart
        {
            SegmentIds = pending.SegmentIds,
            // Retain the full volume size: recovery records and archive end
            // blocks may follow the movie payload in the same Usenet file.
            SegmentIdByteRange = LongRange.FromStartAndSize(0, volumeSize),
            FilePartByteRange = LongRange.FromStartAndSize(dataStart, dataSize),
        };
    }

    internal static async Task<byte[]?> FetchHeaderPrefixAsync(INntpClient usenetClient, string firstSegmentId, CancellationToken ct)
    {
        var response = await usenetClient.DecodedBodyAsync(firstSegmentId, ct).ConfigureAwait(false);
        if (response.Stream is null) return null;

        await using var bodyStream = response.Stream;
        var buffer = new byte[CachedRarHeaderParser.MaximumPrefixLength];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await bodyStream
                .ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct)
                .ConfigureAwait(false);
            if (read == 0) break;
            totalRead += read;
        }

        if (totalRead == 0) return null;
        return totalRead == buffer.Length ? buffer : buffer.AsSpan(0, totalRead).ToArray();
    }

    // Atomically appends consecutive resolveds that match the head of
    // PendingParts. Race-safe: another reader's concurrent commit may have
    // already moved some/all of our resolveds across, in which case we
    // skip them silently. Persists fire-and-forget — a failed write only
    // costs us a re-resolve after restart.
    internal DavMultipartFile.Meta CommitResolvedBatch(DavMultipartFile mpf, DavMultipartFile.FilePart[] resolveds)
    {
        if (resolveds.Length == 0) return mpf.Metadata;

        lock (mpf)
        {
            var meta = mpf.Metadata;
            var fileParts = meta.FileParts ?? [];
            var pendingParts = meta.PendingParts ?? [];

            // Find where our batch lines up with the current pending head.
            // A concurrent commit may have already advanced past the leading
            // resolveds; skip them and start matching from wherever the
            // current pending[0] is in our batch.
            var startIdx = 0;
            while (startIdx < resolveds.Length)
            {
                if (pendingParts.Length > 0
                    && pendingParts[0].SegmentIds.SequenceEqual(resolveds[startIdx].SegmentIds))
                {
                    break;
                }
                startIdx++;
            }

            // Match consecutive resolveds against consecutive pending head.
            var matchedCount = 0;
            while (startIdx + matchedCount < resolveds.Length
                   && matchedCount < pendingParts.Length
                   && pendingParts[matchedCount].SegmentIds
                       .SequenceEqual(resolveds[startIdx + matchedCount].SegmentIds))
            {
                matchedCount++;
            }

            if (matchedCount == 0) return meta;

            var newParts = new DavMultipartFile.FilePart[fileParts.Length + matchedCount];
            Array.Copy(fileParts, newParts, fileParts.Length);
            for (var i = 0; i < matchedCount; i++)
                newParts[fileParts.Length + i] = resolveds[startIdx + i];

            var newPending = new DavMultipartFile.PendingPart[pendingParts.Length - matchedCount];
            Array.Copy(pendingParts, matchedCount, newPending, 0, newPending.Length);

            if (meta.ExpectedRarFileSize is { } expected)
            {
                var packed = RarVolumeBounds.ExpectedPackedSize(expected, meta.AesParams is not null);
                var mapped = newParts.Sum(p => p.FilePartByteRange.Count);
                if (newPending.Length == 0 ? mapped != packed : mapped >= packed)
                    throw new InvalidDataException("Resolved RAR payload length does not match its file header.");
            }
            if (newPending.Length == 0)
                ValidateCompleteEncryptedMap(meta.AesParams, newParts);

            var newMeta = new DavMultipartFile.Meta
            {
                AesParams = meta.AesParams,
                FileParts = newParts,
                IsLazy = newPending.Length > 0,
                PathInArchive = meta.PathInArchive,
                ArchivePassword = meta.ArchivePassword,
                ExpectedRarFileSize = meta.ExpectedRarFileSize,
                RarHeaderIdentity = meta.RarHeaderIdentity,
                PendingParts = newPending,
            };

            mpf.Metadata = newMeta;
            var snapshot = new DavMultipartFile { Id = mpf.Id, Metadata = newMeta };
            _ = SchedulePersistAsync(snapshot, newParts.Length);
            return newMeta;
        }
    }

    internal static void ValidateCompleteEncryptedMap(AesParams? aes, IReadOnlyList<DavMultipartFile.FilePart> parts)
    {
        if (aes is null) return;
        try
        {
            if (aes.DecodedSize <= 0)
                throw new InvalidDataException("Encrypted RAR has an invalid decoded length.");
            var total = 0L;
            foreach (var part in parts)
            {
                if (part.FilePartByteRange.StartInclusive < 0 || part.FilePartByteRange.Count <= 0
                    || !part.SegmentIdByteRange.Contains(part.FilePartByteRange))
                    throw new InvalidDataException("Encrypted RAR has an invalid payload range.");
                total = checked(total + part.FilePartByteRange.Count);
            }
            var expected = RarVolumeBounds.ExpectedPackedSize(aes.DecodedSize, encrypted: true);
            if (total != expected)
                throw new InvalidDataException("Encrypted RAR packed length does not match its decoded length.");
        }
        catch (OverflowException error)
        {
            throw new InvalidDataException("Encrypted RAR length overflowed during validation.", error);
        }
    }

    private static long SumResolvedBytes(DavMultipartFile.Meta meta)
    {
        var sum = 0L;
        foreach (var p in meta.FileParts ?? []) sum += p.FilePartByteRange.Count;
        return sum;
    }

    private async Task SchedulePersistAsync(DavMultipartFile snapshot, int resolvedPartCount)
    {
        Persistor p;
        while (true)
        {
            p = _persistors.GetOrAdd(snapshot.Id, _ => new Persistor());
            var cur = Volatile.Read(ref p.ActiveWriters);
            if (cur < 0)
            {
                _persistors.TryRemove(new KeyValuePair<Guid, Persistor>(snapshot.Id, p));
                continue;
            }
            if (Interlocked.CompareExchange(ref p.ActiveWriters, cur + 1, cur) == cur)
                break;
        }

        var myStamp = Interlocked.Increment(ref p.LatestStamp);
        var semaphoreAcquired = false;
        try
        {
            await p.Sem.WaitAsync().ConfigureAwait(false);
            semaphoreAcquired = true;
            if (resolvedPartCount < Volatile.Read(ref p.MaxResolvedPartCount))
                return;
            if (Volatile.Read(ref p.LatestStamp) != myStamp
                && resolvedPartCount <= Volatile.Read(ref p.MaxResolvedPartCount))
                return;

            // Check on-disk progress once per persistor lifetime so an older
            // request instance can never regress a more-resolved blob even
            // after an idle persistor eviction.
            if (p.MaxResolvedPartCount == 0)
            {
                var existing = await BlobStore.ReadBlob<DavMultipartFile>(snapshot.Id).ConfigureAwait(false);
                if (existing is null) return;
                var existingCount = existing.Metadata.FileParts?.Length ?? 0;
                p.MaxResolvedPartCount = existingCount;
                if (resolvedPartCount <= existingCount)
                    return;
            }

            var persisted = await BlobStore.WriteBlobIfExists(snapshot.Id, snapshot).ConfigureAwait(false);
            if (persisted && resolvedPartCount > p.MaxResolvedPartCount)
                p.MaxResolvedPartCount = resolvedPartCount;
        }
        catch (Exception e)
        {
            Log.Warning(e,
                "Failed to persist lazy-resolved RAR multipart {Id}; will re-resolve on next restart",
                snapshot.Id);
        }
        finally
        {
            if (semaphoreAcquired)
                p.Sem.Release();
            if (Interlocked.Decrement(ref p.ActiveWriters) == 0
                && Interlocked.CompareExchange(ref p.ActiveWriters, int.MinValue, 0) == 0)
            {
                _persistors.TryRemove(new KeyValuePair<Guid, Persistor>(snapshot.Id, p));
                p.Sem.Dispose();
            }
        }
    }

    public void Dispose()
    {
        _resolutionCache.Dispose();
        _passwordedCpuHeaderParses.Dispose();
        _passwordedNetworkHeaderParses.Dispose();
        foreach (var kv in _persistors)
        {
            if (Interlocked.CompareExchange(ref kv.Value.ActiveWriters, int.MinValue, 0) == 0
                && _persistors.TryRemove(kv))
            {
                kv.Value.Sem.Dispose();
            }
        }
    }
}
