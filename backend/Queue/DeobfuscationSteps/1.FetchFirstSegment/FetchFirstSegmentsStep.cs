// ReSharper disable InconsistentNaming

using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Utils;
using Serilog;
using UsenetSharp.Models;

namespace NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;

public static class FetchFirstSegmentsStep
{
    // First-segment ARTICLE reads consume only the metadata prefix, while the
    // remaining article body is drained in the background before its socket is
    // reusable. Bound the job-wide fan-out so those drains do not turn a cold
    // pool into a connection and bandwidth burst.
    private const int MaxConcurrentFirstSegmentFetches = 64;
    private const int MaxPrepHotSeedFiles = 4;
    private static readonly TimeSpan FirstSegmentPrepRunTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan HotCacheSeedDrainTimeout = TimeSpan.FromSeconds(2);

    public static Task<List<NzbFileWithFirstSegment>> FetchFirstSegments
    (
        List<NzbFile> nzbFiles,
        INntpClient usenetClient,
        ConfigManager configManager,
        CancellationToken cancellationToken,
        IProgress<int>? progress = null,
        IReadOnlySet<NzbFile>? deferredRarVolumes = null,
        bool probeDirectVideoSizes = false,
        IReadOnlySet<NzbFile>? deferredMultipartVolumes = null
    ) => FetchFirstSegments(
        nzbFiles,
        usenetClient,
        configManager,
        cancellationToken,
        FirstSegmentPrepRunTimeout,
        progress,
        deferredRarVolumes,
        probeDirectVideoSizes,
        deferredMultipartVolumes);

    internal static async Task<List<NzbFileWithFirstSegment>> FetchFirstSegments
    (
        List<NzbFile> nzbFiles,
        INntpClient usenetClient,
        ConfigManager configManager,
        CancellationToken cancellationToken,
        TimeSpan prepRunTimeout,
        IProgress<int>? progress = null,
        IReadOnlySet<NzbFile>? deferredRarVolumes = null,
        bool probeDirectVideoSizes = false,
        IReadOnlySet<NzbFile>? deferredMultipartVolumes = null
    )
    {
        var files = nzbFiles.Where(x => x.Segments.Count > 0).ToList();
        var probeClient = usenetClient is ArticleCachingNntpClient cachingClient
            ? cachingClient.FirstSegmentProbeClient
            : usenetClient;
        var blocklistedFiles = configManager.GetBlocklistedFiles();
        var prepFiles = SelectFilesForPrep(files, blocklistedFiles, deferredRarVolumes, deferredMultipartVolumes).ToHashSet();
        var hotSeedFiles = SelectFilesForHotCacheSeed(prepFiles);
        // Finish one small, single-article index on its existing connection.
        // Otherwise the PAR2 stage reopens the same article after the 16 KiB probe.
        var index = prepFiles.FirstOrDefault(f => f.Segments.Count == 1 &&
            f.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        var concurrency = ResolveConcurrency(prepFiles.Count, configManager.GetMaxQueueConnections());
        using var prepCts =
            ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prepCts.CancelAfter(prepRunTimeout);
        using var fallbackContext = new PrepFallbackContext(prepFiles
            .Where(f => f.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Segments[0].MessageId)
            .ToHashSet(StringComparer.Ordinal), cancellationToken.GetContext<PrepProviderHints>());
        prepCts.SetContext(fallbackContext);
        try
        {
            var results = await files
                .Select(x => prepFiles.Contains(x)
                    ? FetchFirstSegment(
                        x,
                        probeClient,
                        ShouldPreProbeVideoSize(x, probeDirectVideoSizes),
                        hotSeedFiles.Contains(x), x == index,
                        prepCts.Token)
                    : deferredRarVolumes is not null && deferredRarVolumes.Contains(x)
                        ? Task.FromResult(BuildDeferredRarVolume(x))
                        : deferredMultipartVolumes is not null && deferredMultipartVolumes.Contains(x)
                            ? Task.FromResult(BuildDeferredMultipartVolume(x))
                            : Task.FromResult(BuildMissingFirstSegment(x)))
                .WithConcurrencyAsync(
                    concurrency,
                    drainOnFailure: true,
                    onFailureBeforeDrain: error =>
                    {
                        if (error is NonRetryableDownloadException)
                            prepCts.Cancel();
                    })
                .GetAllAsync(cancellationToken, progress).ConfigureAwait(false);

            // Preserve the original NZB file ordering so downstream sampled health
            // checks align 1-for-1 with the pre-prep qualification sample.
            var indexByFile = new Dictionary<NzbFile, int>(files.Count);
            for (var i = 0; i < files.Count; i++)
                indexByFile[files[i]] = i;
            results.Sort((a, b) => indexByFile[a.NzbFile].CompareTo(indexByFile[b.NzbFile]));
            return results;
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RetryableDownloadException(
                $"Preparation stopped after {prepRunTimeout.TotalSeconds:0} seconds " +
                "while checking first segments; provider work did not finish in time.",
                e);
        }
    }

    internal static int ResolveConcurrency(int fileCount, int configuredConnections) =>
        Math.Max(1, Math.Min(
            fileCount,
            Math.Min(MaxConcurrentFirstSegmentFetches, configuredConnections + 5)));

    internal static IReadOnlyList<NzbFile> SelectFilesForPrep(
        IReadOnlyList<NzbFile> files,
        HashSet<string> blocklistedFiles,
        IReadOnlySet<NzbFile>? deferredRarVolumes = null,
        IReadOnlySet<NzbFile>? deferredMultipartVolumes = null) =>
        files
            .Where(file => deferredRarVolumes is null || !deferredRarVolumes.Contains(file))
            .Where(file => deferredMultipartVolumes is null || !deferredMultipartVolumes.Contains(file))
            .Where(file => RequiresFirstSegment(file, blocklistedFiles))
            .ToList();

    private static HashSet<NzbFile> SelectFilesForHotCacheSeed(HashSet<NzbFile> prepFiles)
    {
        var nonPar2 = prepFiles
            .Where(f =>
            {
                var name = f.GetSubjectFileName();
                return !Par2.IsRecoveryVolumeFileName(name) &&
                       !name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
        if (nonPar2.Count == 0 || nonPar2.Count > MaxPrepHotSeedFiles)
            return [];
        return nonPar2.ToHashSet();
    }

    private static bool ShouldPreProbeVideoSize(NzbFile file, bool probeDirectVideoSizes)
    {
        if (!probeDirectVideoSizes || file.Segments.Count <= 1) return false;
        var name = file.GetSubjectFileName();
        return !string.IsNullOrWhiteSpace(name) &&
               !ObfuscationUtil.IsProbablyObfuscated(name) &&
               FilenameUtil.IsVideoFile(name);
    }

    private static bool RequiresFirstSegment(
        NzbFile file,
        HashSet<string> blocklistedFiles)
    {
        var fileName = file.GetSubjectFileName();
        if (Par2.IsRecoveryVolumeFileName(fileName)) return false;

        // The base PAR2 index supplies deobfuscation descriptors even when PAR2
        // files are hidden from the final mount. Everything else that the user
        // has configured to discard cannot contribute useful prep metadata.
        if (fileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase)) return true;
        return !BlocklistedFilePostProcessor.MatchesAnyPattern(fileName, blocklistedFiles);
    }

    private static NzbFileWithFirstSegment BuildMissingFirstSegment(NzbFile nzbFile) => new()
    {
        NzbFile = nzbFile,
        First16KB = null,
        Header = null,
        MissingFirstSegment = true,
        ReleaseDate = DateTimeOffset.UtcNow,
    };

    private static NzbFileWithFirstSegment BuildDeferredRarVolume(NzbFile nzbFile) => new()
    {
        NzbFile = nzbFile,
        First16KB = null,
        Header = null,
        MissingFirstSegment = true,
        DeferredRarVolume = true,
        ReleaseDate = DateTimeOffset.UtcNow,
    };

    private static NzbFileWithFirstSegment BuildDeferredMultipartVolume(NzbFile nzbFile) => new()
    {
        NzbFile = nzbFile,
        First16KB = null,
        Header = null,
        MissingFirstSegment = true,
        DeferredMultipartVolume = true,
        ReleaseDate = DateTimeOffset.UtcNow,
    };

    private static async Task<NzbFileWithFirstSegment> FetchFirstSegment
    (
        NzbFile nzbFile,
        INntpClient usenetClient,
        bool probeFileSizeInParallel,
        bool seedHotCache,
        bool retainIndex,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // A single attempt already walks the configured primary and backup
            // provider chain. Repeating it here only duplicates the same burst
            // and delays a useful Watchdog result when capacity is unavailable.
            if (!probeFileSizeInParallel)
                return await FetchFirstSegmentOnce(nzbFile, usenetClient, seedHotCache, cancellationToken, retainIndex)
                    .ConfigureAwait(false);

            var firstSegmentTask = FetchFirstSegmentOnce(nzbFile, usenetClient, seedHotCache, cancellationToken, retainIndex);
            var sizeTask = TryProbeFileSizeAsync(nzbFile, usenetClient, seedHotCache, cancellationToken);
            await Task.WhenAll(firstSegmentTask, sizeTask).ConfigureAwait(false);
            var result = await firstSegmentTask.ConfigureAwait(false);
            var knownSize = await sizeTask.ConfigureAwait(false);
            return knownSize is > 0
                ? new NzbFileWithFirstSegment
                {
                    NzbFile = result.NzbFile,
                    Header = result.Header,
                    First16KB = result.First16KB,
                    MissingFirstSegment = result.MissingFirstSegment,
                    DeferredRarVolume = result.DeferredRarVolume,
                    DeferredMultipartVolume = result.DeferredMultipartVolume,
                    KnownFileSize = knownSize,
                    ReleaseDate = result.ReleaseDate,
                }
                : result;
        }
        catch (Exception e) when (
            !e.IsCancellationException() &&
            e.IsRetryableDownloadException())
        {
            var firstSegment = nzbFile.Segments[0].MessageId;
            var message =
                $"Preparation could not verify required first segment `{firstSegment}` for " +
                $"`{nzbFile.Subject}` after one provider pass: one or more provider " +
                "checks returned no result.";
            Log.Warning(e, "{Error}", message);
            throw new RetryableDownloadException(message, e);
        }
    }

    private static async Task<long?> TryProbeFileSizeAsync(
        NzbFile nzbFile,
        INntpClient usenetClient,
        bool seedHotCache,
        CancellationToken cancellationToken)
    {
        try
        {
            if (seedHotCache &&
                nzbFile.Segments.Count > 1 &&
                usenetClient is IHotSegmentCacheSeeder { MaxEntryBytes: > 0 } seeder)
            {
                var lastSegment = nzbFile.Segments[^1].MessageId;
                if (!seeder.Contains(lastSegment))
                {
                    var response = await usenetClient.DecodedBodyAsync(lastSegment, cancellationToken)
                        .ConfigureAwait(false);
                    var bodyStream = response.Stream;
                    if (response.ResponseType == UsenetResponseType.ArticleRetrievedBodyFollows && bodyStream is not null)
                    {
                        var handoffOwnership = false;
                        try
                        {
                            var header = await bodyStream.GetYencHeadersAsync(cancellationToken)
                                .ConfigureAwait(false);
                            if (header is { PartSize: > 0 })
                            {
                                var totalSize = header.PartOffset + header.PartSize;
                                handoffOwnership = true;
                                _ = DrainAndSeedHotCacheAsync(seeder, lastSegment, header, [], bodyStream);
                                return totalSize;
                            }
                        }
                        finally
                        {
                            if (!handoffOwnership)
                                await bodyStream.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else if (bodyStream is not null)
                    {
                        await bodyStream.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }

            return await usenetClient.GetFileSizeAsync(nzbFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            // Fall back to FileProcessor's normal size probe and error handling.
            Log.Debug("Parallel file-size pre-probe deferred for {Subject}: {Error}", nzbFile.Subject, e.Message);
            return null;
        }
    }

    private static async Task<NzbFileWithFirstSegment> FetchFirstSegmentOnce
    (
        NzbFile nzbFile,
        INntpClient usenetClient,
        bool seedHotCache,
        CancellationToken cancellationToken,
        bool retainIndex
    )
    {
        try
        {
            // get the first article stream
            var firstSegment = nzbFile.Segments[0].MessageId;
            var article = await usenetClient.DecodedArticleAsync(firstSegment, cancellationToken).ConfigureAwait(false);
            var bodyStream = article.Stream!;
            var handoffOwnership = false;
            try
            {
                // read up to the first 16KB from the stream
                var totalRead = 0;
                var buffer = new byte[16 * 1024];
                while (totalRead < buffer.Length)
                {
                    var read = await bodyStream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead),
                        cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    totalRead += read;
                }

                // determine bytes read
                var first16KB = totalRead < buffer.Length
                    ? buffer.AsSpan(0, totalRead).ToArray()
                    : buffer;

                // get the yencHeaders
                var yencHeaders = await bodyStream
                    .GetYencHeadersAsync(cancellationToken)
                    .ConfigureAwait(false);

                byte[]? indexBytes = null;
                if (retainIndex && totalRead == buffer.Length && Par2.HasPar2MagicBytes(first16KB) &&
                    yencHeaders is { PartOffset: 0, PartSize: > 16384 and <= 1048576 })
                {
                    indexBytes = new byte[(int)yencHeaders.PartSize];
                    first16KB.CopyTo(indexBytes, 0);
                    var read = await bodyStream.ReadAtLeastAsync(indexBytes.AsMemory(totalRead),
                        indexBytes.Length - totalRead, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                    if (read != indexBytes.Length - totalRead) indexBytes = null;
                }

                // Seed the hot playback cache asynchronously from the already-draining
                // socket so playback's opening header read hits RAM with 0ms prep delay.
                if (seedHotCache &&
                    yencHeaders is not null &&
                    usenetClient is IHotSegmentCacheSeeder { MaxEntryBytes: > 0 } seeder &&
                    !seeder.Contains(firstSegment))
                {
                    if (totalRead < buffer.Length)
                    {
                        seeder.Seed(firstSegment, yencHeaders, first16KB);
                    }
                    else
                    {
                        handoffOwnership = true;
                        _ = DrainAndSeedHotCacheAsync(seeder, firstSegment, yencHeaders, first16KB, bodyStream);
                    }
                }

                // return
                return new NzbFileWithFirstSegment
                {
                    NzbFile = nzbFile,
                    First16KB = first16KB,
                    IndexBytes = indexBytes,
                    Header = yencHeaders,
                    MissingFirstSegment = false,
                    ReleaseDate = article.ArticleHeaders!.Date
                };
            }
            finally
            {
                if (!handoffOwnership)
                    await bodyStream.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (UsenetArticleNotFoundException) when (
            nzbFile.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.Warning("Optional PAR2 index {Subject} is missing its first article. Continuing without it.",
                nzbFile.Subject);
            return BuildMissingFirstSegment(nzbFile);
        }
        catch (UsenetArticleNotFoundException e)
        {
            var firstSegment = nzbFile.Segments[0].MessageId;
            var message =
                $"Preparation failed: required first segment `{firstSegment}` for " +
                $"`{nzbFile.Subject}` is missing from every available Usenet provider.";
            Log.Error(e, "{Error}", message);
            throw new NonRetryableDownloadException(message, e);
        }
    }

    internal static void TrySeedSegmentInBackground(INntpClient usenetClient, string segmentId)
    {
        if (string.IsNullOrEmpty(segmentId)) return;
        var probeClient = usenetClient is ArticleCachingNntpClient cachingClient
            ? cachingClient.FirstSegmentProbeClient
            : usenetClient;
        if (probeClient is not IHotSegmentCacheSeeder { MaxEntryBytes: > 0 } seeder || seeder.Contains(segmentId))
            return;

        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
                    cts.CancelAfter(HotCacheSeedDrainTimeout);
                    var response = await probeClient.DecodedBodyAsync(segmentId, cts.Token).ConfigureAwait(false);
                    var bodyStream = response.Stream;
                    if (response.ResponseType == UsenetResponseType.ArticleRetrievedBodyFollows && bodyStream is not null)
                    {
                        var handoffOwnership = false;
                        try
                        {
                            var header = await bodyStream.GetYencHeadersAsync(cts.Token).ConfigureAwait(false);
                            if (header is { PartSize: > 0 })
                            {
                                handoffOwnership = true;
                                await DrainAndSeedHotCacheAsync(seeder, segmentId, header, [], bodyStream)
                                    .ConfigureAwait(false);
                            }
                        }
                        finally
                        {
                            if (!handoffOwnership)
                                await bodyStream.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    else if (bodyStream is not null)
                    {
                        await bodyStream.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort tail warm-up; playback fetches directly on miss.
                }
            });
        }
    }

    private static async Task DrainAndSeedHotCacheAsync(
        IHotSegmentCacheSeeder seeder,
        string segmentId,
        UsenetYencHeader header,
        byte[] prefix,
        Stream bodyStream)
    {
        try
        {
            using var drainCts = new CancellationTokenSource(HotCacheSeedDrainTimeout);
            var maxBytes = seeder.MaxEntryBytes;
            var initialCapacity = header.PartSize > 0 && header.PartSize <= maxBytes
                ? (int)header.PartSize
                : Math.Max(prefix.Length, 64 * 1024);
            using var ms = new MemoryStream(initialCapacity);
            if (prefix.Length > 0)
                ms.Write(prefix, 0, prefix.Length);

            var scratch = new byte[32 * 1024];
            while (true)
            {
                var read = await bodyStream.ReadAsync(scratch, drainCts.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (ms.Length + read > maxBytes)
                    return;
                ms.Write(scratch, 0, read);
            }

            if (ms.Length > 0)
                seeder.Seed(segmentId, header, ms.ToArray());
        }
        catch
        {
            // Best-effort cache warm-up; ignore timeouts/errors and dispose cleanly.
        }
        finally
        {
            try { await bodyStream.DisposeAsync().ConfigureAwait(false); }
            catch { /* ignore disposal errors on background drain */ }
        }
    }

    public class NzbFileWithFirstSegment
    {
        private static readonly byte[] Rar4Magic = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
        private static readonly byte[] Rar5Magic = [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];

        public required NzbFile NzbFile { get; init; }
        public required UsenetYencHeader? Header { get; init; }
        public required byte[]? First16KB { get; init; }
        internal byte[]? IndexBytes { get; init; }
        public required bool MissingFirstSegment { get; init; }
        public bool DeferredRarVolume { get; init; }
        public bool DeferredMultipartVolume { get; init; }
        public long? KnownFileSize { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }

        public bool HasRar4Magic() => HasMagic(Rar4Magic);
        public bool HasRar5Magic() => HasMagic(Rar5Magic);

        // Pre-RAR5 archives use SharpCompress's RAR3 key-derivation path,
        // which is the distinction we need when diagnosing encrypted imports.
        public string? GetRarFormat() => HasRar5Magic() ? "rar5" : HasRar4Magic() ? "rar3" : null;

        private bool HasMagic(byte[] sequence)
        {
            return First16KB?.Length >= sequence.Length &&
                   First16KB.AsSpan(0, sequence.Length).SequenceEqual(sequence);
        }
    }
}
