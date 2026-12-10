using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Streams;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// Abstract base class for NNTP clients with default implementations of utility methods.
/// </summary>
public abstract class NntpClient : INntpClient
{
    public virtual int PipeliningDepth => 0;

    public abstract Task ConnectAsync(
        string host, int port, bool useSsl, CancellationToken cancellationToken);

    public abstract Task<UsenetResponse> AuthenticateAsync(
        string user, string pass, CancellationToken cancellationToken);

    public abstract Task<UsenetStatResponse> StatAsync(
        SegmentId segmentId, CancellationToken cancellationToken);

    public abstract Task<UsenetHeadResponse> HeadAsync(
        SegmentId segmentId, CancellationToken cancellationToken);

    public abstract Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, CancellationToken cancellationToken);

    public abstract Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken);

    public abstract Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, CancellationToken cancellationToken);

    public abstract Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken);

    public abstract Task<UsenetDateResponse> DateAsync(
        CancellationToken cancellationToken);

    public virtual void CloseIdleConnections(string? host = null)
    {
    }

    public virtual IDisposable SuspendIdlePrewarming(string? host = null)
    {
        CloseIdleConnections(host);
        return NoOpDisposable.Instance;
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }

    public abstract void Dispose();

    public virtual Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync
    (
        string segmentId,
        CancellationToken cancellationToken
    )
    {
        var message = $"{GetType().Name} does not support acquiring exclusive connections.";
        throw new NotSupportedException(message);
    }

    public virtual Task<UsenetDecodedBodyResponse> DecodedBodyAsync
    (
        SegmentId segmentId,
        UsenetExclusiveConnection exclusiveConnection,
        CancellationToken cancellationToken
    )
    {
        var message = $"{GetType().Name} does not support DecodedBodyAsync with exclusive connections.";
        throw new NotSupportedException(message);
    }

    public virtual Task<UsenetDecodedArticleResponse> DecodedArticleAsync
    (
        SegmentId segmentId,
        UsenetExclusiveConnection exclusiveConnection,
        CancellationToken cancellationToken
    )
    {
        var message = $"{GetType().Name} does not support DecodedArticleAsync with exclusive connections.";
        throw new NotSupportedException(message);
    }

    public virtual async Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
    {
        var decodedBodyResponse = await DecodedBodyAsync(segmentId, ct).ConfigureAwait(false);
        await using var stream = decodedBodyResponse.Stream;
        var headers = await stream.GetYencHeadersAsync(ct).ConfigureAwait(false);
        return headers!;
    }

    public virtual async Task<long> GetFileSizeAsync(NzbFile file, CancellationToken ct)
    {
        if (file.Segments.Count == 0) return 0;
        var headers = await GetYencHeadersAsync(file.Segments[^1].MessageId, ct).ConfigureAwait(false);
        return headers!.PartOffset + headers!.PartSize;
    }

    public virtual async Task<NzbFileStream> GetFileStream(NzbFile nzbFile, long readAheadBytes, CancellationToken ct)
    {
        var segmentIds = nzbFile.GetSegmentIds();
        var fileSize = await GetFileSizeAsync(nzbFile, ct).ConfigureAwait(false);
        return new NzbFileStream(segmentIds, fileSize, this, readAheadBytes);
    }

    public virtual NzbFileStream GetFileStream(NzbFile nzbFile, long fileSize, long readAheadBytes)
    {
        return new NzbFileStream(nzbFile.GetSegmentIds(), fileSize, this, readAheadBytes);
    }

    public virtual NzbFileStream GetFileStream(string[] segmentIds, long fileSize, long readAheadBytes)
    {
        return new NzbFileStream(segmentIds, fileSize, this, readAheadBytes);
    }

    public virtual async Task CheckAllSegmentsAsync
    (
        IEnumerable<string> segmentIds,
        int concurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken
    )
    {
        using var childCt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = childCt.Token;

        var tasks = segmentIds
            .Select(async segmentId => (
                SegmentId: segmentId,
                Result: await StatAsync(segmentId, token).ConfigureAwait(false)
            ))
            .WithConcurrencyAsync(concurrency);

        var processed = 0;
        await foreach (var task in tasks.ConfigureAwait(false))
        {
            progress?.Report(++processed);
            if (task.Result.ResponseType == UsenetResponseType.ArticleExists) continue;
            await childCt.CancelAsync().ConfigureAwait(false);
            // An operational response cannot establish that the article is absent.
            GetStatArticleExists(task.Result);
            throw new UsenetArticleNotFoundException(task.SegmentId);
        }
    }

    public virtual async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync
    (
        IReadOnlyList<string> segmentIds,
        int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        foreach (var segmentId in segmentIds)
        {
            var response = await StatAsync(segmentId, cancellationToken).ConfigureAwait(false);
            yield return new PipelinedStatResult
            {
                SegmentId = segmentId,
                Exists = GetStatArticleExists(response),
            };
        }
    }

    protected static bool GetStatArticleExists(UsenetStatResponse response) =>
        response.ResponseType switch
        {
            UsenetResponseType.ArticleExists => true,
            UsenetResponseType.NoArticleWithThatMessageId => false,
            _ => throw new UsenetProtocolException(
                $"Unexpected STAT response code {response.ResponseCode}; article availability is unknown."),
        };

    public virtual async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync
    (
        IReadOnlyList<string> segmentIds,
        int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        foreach (var segmentId in segmentIds)
        {
            PipelinedBodyResult result;
            try
            {
                var response = await DecodedBodyAsync(segmentId, cancellationToken).ConfigureAwait(false);
                result = new PipelinedBodyResult { SegmentId = segmentId, Found = true, Stream = response.Stream };
            }
            catch (UsenetArticleNotFoundException)
            {
                result = new PipelinedBodyResult { SegmentId = segmentId, Found = false, Stream = null };
            }

            yield return result;
        }
    }

    public virtual async IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync
    (
        IReadOnlyList<string> segmentIds,
        int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        foreach (var segmentId in segmentIds)
        {
            PipelinedArticleResult result;
            try
            {
                var response = await DecodedArticleAsync(segmentId, cancellationToken).ConfigureAwait(false);
                result = new PipelinedArticleResult
                {
                    SegmentId = segmentId,
                    Found = true,
                    Stream = response.Stream,
                    ArticleHeaders = response.ArticleHeaders,
                };
            }
            catch (UsenetArticleNotFoundException)
            {
                result = new PipelinedArticleResult { SegmentId = segmentId, Found = false };
            }

            yield return result;
        }
    }

    public virtual async Task CheckAllSegmentsPipelinedAsync
    (
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        bool qualifyProviders = true
    )
    {
        if (segmentIds.Count == 0) return;
        var lanes = ResolvePipelinedStatLanes(segmentIds.Count, fallbackConcurrency);
        if (lanes > 1)
        {
            using var childCt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = childCt.Token;
            var processedCount = 0;
            var nextSegment = 0;
            var schedulerLock = new object();
            var pipelineDepth = Math.Clamp(depth, 1, UsenetProviderConfig.MaximumPipeliningDepth);
            var batchSize = Math.Clamp(GetPipelinedStatBatchSize(pipelineDepth, cancellationToken),
                1, UsenetProviderConfig.MaximumPipeliningDepth);
            var indeterminateSegments = new System.Collections.Concurrent.ConcurrentQueue<string>();

            IReadOnlyList<string>? TakeNextBatch()
            {
                lock (schedulerLock)
                {
                    if (nextSegment >= segmentIds.Count) return null;

                    var remaining = segmentIds.Count - nextSegment;
                    // Keep roughly two waves of work available. Full-depth batches
                    // dominate the run, then shrink near completion so fast lanes can
                    // absorb work from slow providers instead of waiting on stragglers.
                    var targetBatchSize = Math.Max(1, (remaining + lanes * 2 - 1) / (lanes * 2));
                    var count = Math.Min(remaining, Math.Min(batchSize, targetBatchSize));
                    var batch = new string[count];
                    for (var i = 0; i < count; i++) batch[i] = segmentIds[nextSegment + i];
                    nextSegment += count;
                    return batch;
                }
            }

            bool HasUnclaimedWork()
            {
                lock (schedulerLock) return nextSegment < segmentIds.Count;
            }

            var laneTasks = new List<Task>(lanes);

            void StartAdmittedLanes()
            {
                var admitted = Math.Clamp(GetPipelinedStatLaneTarget(lanes), 1, lanes);
                while (laneTasks.Count < admitted)
                {
                    var laneIndex = laneTasks.Count;
                    laneTasks.Add(CheckPipelinedStatLaneAsync(
                        TakeNextBatch,
                        pipelineDepth,
                        laneIndex,
                        lanes,
                        HasUnclaimedWork,
                        progress,
                        childCt,
                        token,
                        () => Interlocked.Increment(ref processedCount),
                        indeterminateSegments.Enqueue));
                }
            }

            try
            {
                StartAdmittedLanes();
                while (true)
                {
                    var allLanes = Task.WhenAll(laneTasks);
                    if (allLanes.IsCompleted || laneTasks.Count == lanes)
                    {
                        await allLanes.ConfigureAwait(false);
                        break;
                    }

                    // Multi-provider health starts only a bounded number of
                    // lanes beyond established usable capacity. As successful
                    // handshakes publish more sockets, admit more lanes without
                    // ever pinning the run to its initial pool size.
                    var rampDelay = Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
                    if (await Task.WhenAny(allLanes, rampDelay).ConfigureAwait(false) == allLanes)
                    {
                        await allLanes.ConfigureAwait(false);
                        break;
                    }

                    await rampDelay.ConfigureAwait(false);
                    StartAdmittedLanes();
                }
            }
            catch (Exception e) when (TryRethrowMissingArticle(e) || TryRethrowUnverifiableArticles(e))
            {
                throw;
            }

            if (indeterminateSegments.IsEmpty) return;
            // Some segments could not be confirmed missing because one or more
            // eligible providers never answered for them. Give unavailable
            // providers one coordinated, bounded chance to answer before the
            // operation concludes.
            await ResolveIndeterminateSegmentsAsync(
                indeterminateSegments.Distinct().ToArray(), depth, progress, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var processed = 0;
        var indeterminate = new List<string>();
        await foreach (var result in StatsPipelinedAsync(segmentIds, depth, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (result.Exists)
            {
                progress?.Report(++processed);
                continue;
            }

            if (result.Indeterminate)
            {
                indeterminate.Add(result.SegmentId);
                continue;
            }

            throw new UsenetArticleNotFoundException(result.SegmentId);
        }

        if (indeterminate.Count > 0)
        {
            // A single lane needs the same provider recovery as parallel lanes.
            // Ordinary STAT may skip unavailable providers and cannot establish
            // a missing verdict for articles they have not answered for.
            var recoveryProgress = progress == null
                ? null
                : new InlineProgress<int>(x => progress.Report(processed + x));
            await ResolveIndeterminateSegmentsAsync(
                    indeterminate.Distinct().ToArray(), depth, recoveryProgress, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task CheckPipelinedStatLaneAsync(
        Func<IReadOnlyList<string>?> takeNextBatch,
        int depth,
        int laneIndex,
        int requestedLanes,
        Func<bool> hasUnclaimedWork,
        IProgress<int>? progress,
        CancellationTokenSource childCt,
        CancellationToken cancellationToken,
        Func<int> incrementProcessed,
        Action<string> reportIndeterminate)
    {
        try
        {
            while (true)
            {
                // Admission can shrink after lanes have started. A paused lane
                // finishes its current batch, then waits without claiming more
                // work. If capacity recovers it can resume; otherwise the lower
                // lanes drain the shared queue and let it exit.
                while (laneIndex >= Math.Clamp(
                           GetPipelinedStatLaneTarget(requestedLanes), 1, requestedLanes))
                {
                    if (!hasUnclaimedWork()) return;
                    await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken)
                        .ConfigureAwait(false);
                }

                if (takeNextBatch() is not { } segmentIds) return;
                await foreach (var result in StatsPipelinedAsync(segmentIds, depth, cancellationToken)
                                   .WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    if (result.Exists)
                    {
                        progress?.Report(incrementProcessed());
                        continue;
                    }

                    if (result.Indeterminate)
                    {
                        // Not every eligible provider answered for this segment;
                        // defer to the coordinated recovery pass instead of
                        // declaring the article missing on incomplete evidence.
                        reportIndeterminate(result.SegmentId);
                        continue;
                    }

                    await childCt.CancelAsync().ConfigureAwait(false);
                    throw new UsenetArticleNotFoundException(result.SegmentId);
                }
            }
        }
        catch
        {
            await childCt.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    public virtual async Task<IReadOnlyList<string>> CheckSegmentsCollectMissingPipelinedAsync
    (
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken
    )
    {
        if (segmentIds.Count == 0) return [];
        var confirmedMissing = new List<string>();
        var indeterminate = new List<string>();
        await foreach (var result in StatsPipelinedAsync(segmentIds, depth, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (result.Exists) continue;
            if (result.Indeterminate)
                indeterminate.Add(result.SegmentId);
            else
                confirmedMissing.Add(result.SegmentId);
        }

        if (indeterminate.Count > 0)
        {
            var recoveredMissing = await ResolveIndeterminateCollectMissingAsync(
                    indeterminate.Distinct(StringComparer.Ordinal).ToArray(),
                    depth,
                    cancellationToken)
                .ConfigureAwait(false);
            confirmedMissing.AddRange(recoveredMissing);
        }

        return confirmedMissing.Count <= 1
            ? confirmedMissing
            : confirmedMissing.Distinct(StringComparer.Ordinal).ToArray();
    }

    protected virtual Task<IReadOnlyList<string>> ResolveIndeterminateCollectMissingAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken)
    {
        throw new UsenetArticleUnverifiableException(segmentIds, []);
    }

    /// <summary>
    /// Called once per pipelined check when segments finished indeterminate:
    /// no provider found them, but not every eligible provider answered.
    /// Implementations must either resolve every segment (report progress for
    /// segments confirmed found), throw <see cref="UsenetArticleNotFoundException"/>
    /// when a segment is confirmed missing by every eligible provider, or throw
    /// <see cref="UsenetArticleUnverifiableException"/> for what remains
    /// unconfirmed. The default has no extra providers to consult, so it
    /// reports the segments as unverifiable.
    /// </summary>
    protected virtual Task ResolveIndeterminateSegmentsAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        throw new UsenetArticleUnverifiableException(segmentIds, []);
    }

    /// <summary>
    /// Returns how many of the requested pipelined STAT lanes may currently run.
    /// Implementations can raise this value as usable connection capacity grows
    /// or lower it when live feedback indicates overload. The scheduler polls it
    /// while work remains; lanes above a reduced target pause between batches.
    /// </summary>
    protected virtual int GetPipelinedStatLaneTarget(int requestedLanes) => requestedLanes;

    // Supply enough IDs for a provider's override without changing the default
    // wire depth used by providers that have no override. Individual transports
    // still bound their outstanding requests to their own configured depth.
    protected virtual int GetPipelinedStatBatchSize(int defaultDepth, CancellationToken cancellationToken) =>
        defaultDepth;

    private static int ResolvePipelinedStatLanes(int segmentCount, int fallbackConcurrency)
    {
        return Math.Max(1, Math.Min(fallbackConcurrency, segmentCount));
    }

    private static bool TryRethrowMissingArticle(Exception e)
    {
        if (!e.TryGetCausingException(out UsenetArticleNotFoundException? missing) || missing is null) return false;
        ExceptionDispatchInfo.Capture(missing).Throw();
        return true;
    }

    private static bool TryRethrowUnverifiableArticles(Exception e)
    {
        if (!e.TryGetCausingException(out UsenetArticleUnverifiableException? unverifiable) ||
            unverifiable is null) return false;
        ExceptionDispatchInfo.Capture(unverifiable).Throw();
        return true;
    }

}
