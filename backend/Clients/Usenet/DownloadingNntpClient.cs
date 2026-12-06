using System.Diagnostics;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// This client is only responsible for limiting download operations (BODY/ARTICLE)
/// to the configured number of maximum download connections.
/// </summary>
/// <param name="usenetClient"></param>
public class DownloadingNntpClient : WrappingNntpClient
{
    private readonly ConfigManager _configManager;
    private readonly PrioritizedSemaphore _streamingSemaphore;
    private readonly PrioritizedSemaphore _queueSemaphore;
    private readonly Action<SemaphorePriorityOdds>? _connectionPriorityUpdater;
    private volatile bool _limitQueueDownloads;

    public DownloadingNntpClient(
        INntpClient usenetClient,
        ConfigManager configManager,
        Action<SemaphorePriorityOdds>? connectionPriorityUpdater = null) : base(usenetClient)
    {
        var maxDownloadConnections = configManager.GetMaxDownloadConnections();
        var maxQueueConnections = configManager.GetMaxQueueConnections();
        var streamingPriority = configManager.GetStreamingPriority();
        _configManager = configManager;
        _connectionPriorityUpdater = connectionPriorityUpdater;
        _streamingSemaphore = new PrioritizedSemaphore(
            maxDownloadConnections,
            maxDownloadConnections,
            urgentReserve: ComputeUrgentPermitReserve(maxDownloadConnections));
        _queueSemaphore = new PrioritizedSemaphore(maxQueueConnections, maxQueueConnections);
        _limitQueueDownloads = maxQueueConnections < configManager.GetUsenetProviderConfig().TotalPooledConnections;
        _connectionPriorityUpdater?.Invoke(streamingPriority);
        configManager.OnConfigChanged += OnConfigChanged;
    }

    public override int PipeliningDepth =>
        _configManager.IsPlaybackPipeliningEnabled() ? _configManager.GetPipeliningDepth() : 0;

    private void OnConfigChanged(object? sender, ConfigManager.ConfigEventArgs e)
    {
        if (e.ChangedConfig.ContainsKey("usenet.max-download-connections"))
        {
            var maxDownloadConnections = _configManager.GetMaxDownloadConnections();
            _streamingSemaphore.UpdateMaxAllowed(
                maxDownloadConnections,
                ComputeUrgentPermitReserve(maxDownloadConnections));
        }

        if (e.ChangedConfig.ContainsKey("usenet.max-queue-connections")
            || e.ChangedConfig.ContainsKey("usenet.max-download-connections")
            || e.ChangedConfig.ContainsKey("usenet.providers"))
        {
            _queueSemaphore.UpdateMaxAllowed(_configManager.GetMaxQueueConnections());
            _limitQueueDownloads = _configManager.GetMaxQueueConnections()
                                   < _configManager.GetUsenetProviderConfig().TotalPooledConnections;
        }

        if (e.ChangedConfig.ContainsKey("usenet.streaming-priority"))
            _connectionPriorityUpdater?.Invoke(_configManager.GetStreamingPriority());
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
        CancellationToken cancellationToken)
    {
        return DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, cancellationToken);
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
        CancellationToken cancellationToken)
    {
        return DecodedArticleAsync(segmentId, onConnectionReadyAgain: null, cancellationToken);
    }

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
    {
        var semaphore = await AcquireExclusiveConnectionAsync(onConnectionReadyAgain, cancellationToken).ConfigureAwait(false);
        var releasePermit = ReleaseOnceOrWhenCallerLeaves(_ => semaphore.Release(), cancellationToken);
        return await base.DecodedBodyAsync(segmentId, OnConnectionReadyAgain, cancellationToken).ConfigureAwait(false);

        void OnConnectionReadyAgain(ArticleBodyResult articleBodyResult)
        {
            releasePermit(articleBodyResult);
            onConnectionReadyAgain?.Invoke(articleBodyResult);
        }
    }

    public override async Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
    {
        var semaphore = await AcquireExclusiveConnectionAsync(onConnectionReadyAgain, cancellationToken).ConfigureAwait(false);
        return await base.DecodedArticleAsync(segmentId, OnConnectionReadyAgain, cancellationToken)
            .ConfigureAwait(false);

        void OnConnectionReadyAgain(ArticleBodyResult articleBodyResult)
        {
            semaphore.Release();
            onConnectionReadyAgain?.Invoke(articleBodyResult);
        }
    }

    private async Task<DownloadPermit> AcquireExclusiveConnectionAsync(Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken)
    {
        try
        {
            return await AcquireExclusiveConnectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
            throw;
        }
    }

    private async Task<DownloadPermit> AcquireExclusiveConnectionAsync(CancellationToken cancellationToken)
    {
        var downloadPriorityContext = cancellationToken.GetContext<DownloadPriorityContext>();
        var semaphorePriority = downloadPriorityContext?.Priority ?? SemaphorePriority.Low;
        if (semaphorePriority == SemaphorePriority.Low && !_limitQueueDownloads)
            return default;

        var semaphore = semaphorePriority == SemaphorePriority.High ? _streamingSemaphore : _queueSemaphore;
        var urgent = semaphorePriority == SemaphorePriority.High && UrgentRead.IsActive;
        await WaitForPermitAsync(semaphore, semaphorePriority, urgent, cancellationToken).ConfigureAwait(false);
        return new DownloadPermit(semaphore, semaphorePriority, urgent);
    }

    internal static int ComputeUrgentPermitReserve(int maxDownloadConnections) =>
        maxDownloadConnections >= 6 ? 2 : maxDownloadConnections >= 3 ? 1 : 0;

    public override async Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync
    (
        string segmentId,
        CancellationToken cancellationToken
    )
    {
        var semaphore = await AcquireExclusiveConnectionAsync(cancellationToken).ConfigureAwait(false);
        var released = 0;
        void ReleasePermitOnce()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                semaphore.Release();
        }
        return new UsenetExclusiveConnection(
            _ => ReleasePermitOnce(),
            owner: null,
            onCallCompleted: null,
            onPermitRelease: ReleasePermitOnce);
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
        UsenetExclusiveConnection exclusiveConnection, CancellationToken cancellationToken)
    {
        if (exclusiveConnection.OnPermitRelease is { } releasePermit)
        {
            // Release only our semaphore permit when the caller leaves. Keep
            // OnConnectionReadyAgain tied to the actual wire callback so outer
            // generation leases (DrainingNntpClient) wait for the body drain grace.
            var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(releasePermit)
                : default;
            Action<ArticleBodyResult>? onConnectionReadyAgain = exclusiveConnection.OnConnectionReadyAgain is { } wireReady
                ? result =>
                {
                    registration.Unregister();
                    releasePermit();
                    wireReady(result);
                }
                : null;
            return base.DecodedBodyAsync(segmentId, onConnectionReadyAgain, cancellationToken);
        }

        var fallbackReady = exclusiveConnection.OnConnectionReadyAgain is { } release
            ? ReleaseOnceOrWhenCallerLeaves(release, cancellationToken)
            : null;
        return base.DecodedBodyAsync(segmentId, fallbackReady, cancellationToken);
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
        UsenetExclusiveConnection exclusiveConnection, CancellationToken cancellationToken)
    {
        var onConnectionReadyAgain = exclusiveConnection.OnConnectionReadyAgain;
        return base.DecodedArticleAsync(segmentId, onConnectionReadyAgain, cancellationToken);
    }

    public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
        var semaphore = priority == SemaphorePriority.High ? _streamingSemaphore : _queueSemaphore;
        var urgent = priority == SemaphorePriority.High && UrgentRead.IsActive;
        await WaitForPermitAsync(semaphore, priority, urgent, cancellationToken).ConfigureAwait(false);
        try
        {
            await foreach (var result in base.DecodedBodiesPipelinedAsync(segmentIds, depth, cancellationToken)
                               .WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return result;
        }
        finally
        {
            semaphore.Release(priority, urgent);
        }
    }

    public override async IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
        var semaphore = priority == SemaphorePriority.High ? _streamingSemaphore : _queueSemaphore;
        var urgent = priority == SemaphorePriority.High && UrgentRead.IsActive;
        await WaitForPermitAsync(semaphore, priority, urgent, cancellationToken).ConfigureAwait(false);
        try
        {
            await foreach (var result in base.DecodedArticlesPipelinedAsync(segmentIds, depth, cancellationToken)
                               .WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return result;
        }
        finally
        {
            semaphore.Release(priority, urgent);
        }
    }

    /// <summary>
    /// A command already on the wire may finish after its caller has gone, so
    /// the connection stays in sync. The caller's permit is not needed for
    /// that. Hand it back when the caller leaves, and only once.
    /// </summary>
    private static Action<ArticleBodyResult> ReleaseOnceOrWhenCallerLeaves(
        Action<ArticleBodyResult> release,
        CancellationToken callerToken)
    {
        var released = 0;
        var registration = default(CancellationTokenRegistration);

        void ReleaseOnce(ArticleBodyResult result)
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            registration.Unregister();
            release(result);
        }

        if (callerToken.CanBeCanceled)
            registration = callerToken.Register(() => ReleaseOnce(ArticleBodyResult.NotRetrieved));
        return ReleaseOnce;
    }

    private static async Task WaitForPermitAsync(
        PrioritizedSemaphore semaphore,
        SemaphorePriority priority,
        bool urgent,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var acquired = false;
        try
        {
            await semaphore.WaitAsync(priority, cancellationToken, urgent).ConfigureAwait(false);
            acquired = true;
        }
        finally
        {
            timer.Stop();
            PlaybackDiagnosticContext.Current?.RecordConnectionPermitWait(
                timer.ElapsedMilliseconds,
                priority.ToString(),
                acquired ? "acquired" : "interrupted");
        }
    }

    public override void Dispose()
    {
        _configManager.OnConfigChanged -= OnConfigChanged;
        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private readonly struct DownloadPermit(PrioritizedSemaphore? semaphore, SemaphorePriority priority, bool urgent)
    {
        public void Release() => semaphore?.Release(priority, urgent);
    }
}
