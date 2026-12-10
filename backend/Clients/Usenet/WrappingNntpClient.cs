using NzbWebDAV.Clients.Usenet.Models;
using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet;

public class WrappingNntpClient(INntpClient usenetClient) : NntpClient, IQueueConnectionWarmer, IHotSegmentCacheSeeder
{
    private INntpClient _usenetClient = usenetClient;
    protected INntpClient UnderlyingClient => _usenetClient;

    public override Task ConnectAsync(
        string host, int port, bool useSsl, CancellationToken cancellationToken) =>
        _usenetClient.ConnectAsync(host, port, useSsl, cancellationToken);

    public override Task<UsenetResponse> AuthenticateAsync(
        string user, string pass, CancellationToken cancellationToken) =>
        _usenetClient.AuthenticateAsync(user, pass, cancellationToken);

    public override Task<UsenetStatResponse> StatAsync(
        SegmentId segmentId, CancellationToken cancellationToken) =>
        _usenetClient.StatAsync(segmentId, cancellationToken);

    public override Task<UsenetHeadResponse> HeadAsync(
        SegmentId segmentId, CancellationToken cancellationToken) =>
        _usenetClient.HeadAsync(segmentId, cancellationToken);

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, CancellationToken cancellationToken) =>
        _usenetClient.DecodedBodyAsync(segmentId, cancellationToken);

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, CancellationToken cancellationToken) =>
        _usenetClient.DecodedArticleAsync(segmentId, cancellationToken);

    public override Task<UsenetDateResponse> DateAsync(
        CancellationToken cancellationToken) =>
        _usenetClient.DateAsync(cancellationToken);

    public override void CloseIdleConnections(string? host = null) =>
        _usenetClient.CloseIdleConnections(host);

    public override IDisposable SuspendIdlePrewarming(string? host = null) =>
        _usenetClient.SuspendIdlePrewarming(host);

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
        _usenetClient.DecodedBodyAsync(segmentId, onConnectionReadyAgain, cancellationToken);

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
        _usenetClient.DecodedArticleAsync(segmentId, onConnectionReadyAgain, cancellationToken);

    public override int PipeliningDepth => _usenetClient.PipeliningDepth;

    public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(
        string segmentId, CancellationToken cancellationToken) =>
        _usenetClient.AcquireExclusiveConnectionAsync(segmentId, cancellationToken);

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
        SegmentId segmentId, UsenetExclusiveConnection exclusiveConnection, CancellationToken cancellationToken) =>
        _usenetClient.DecodedBodyAsync(segmentId, exclusiveConnection, cancellationToken);

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
        SegmentId segmentId, UsenetExclusiveConnection exclusiveConnection, CancellationToken cancellationToken) =>
        _usenetClient.DecodedArticleAsync(segmentId, exclusiveConnection, cancellationToken);


    public override IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken) =>
        _usenetClient.StatsPipelinedAsync(segmentIds, depth, cancellationToken);

    public override IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken) =>
        _usenetClient.DecodedBodiesPipelinedAsync(segmentIds, depth, cancellationToken);

    public override IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken) =>
        _usenetClient.DecodedArticlesPipelinedAsync(segmentIds, depth, cancellationToken);

    public override Task CheckAllSegmentsAsync(
        IEnumerable<string> segmentIds,
        int concurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken) =>
        _usenetClient.CheckAllSegmentsAsync(segmentIds, concurrency, progress, cancellationToken);

    public override Task CheckAllSegmentsPipelinedAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        bool qualifyProviders = true) =>
        _usenetClient.CheckAllSegmentsPipelinedAsync(
            segmentIds, depth, fallbackConcurrency, progress, cancellationToken, qualifyProviders);

    public override Task<IReadOnlyList<string>> CheckSegmentsCollectMissingPipelinedAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken) =>
        _usenetClient.CheckSegmentsCollectMissingPipelinedAsync(
            segmentIds, depth, cancellationToken);

    public Task PrewarmQueueAsync(int targetConnections, CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.PrewarmQueueAsync(targetConnections, cancellationToken)
            : Task.CompletedTask;

    public Task PrewarmHealthCheckAsync(
        int connectionDemand, CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.PrewarmHealthCheckAsync(connectionDemand, cancellationToken)
            : Task.CompletedTask;

    public Task PrewarmPrimaryHealthCheckAsync(
        int connectionDemand, CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.PrewarmPrimaryHealthCheckAsync(connectionDemand, cancellationToken)
            : Task.CompletedTask;

    public Task PrimeHealthCheckAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.PrimeHealthCheckAsync(segmentIds, depth, cancellationToken)
            : Task.CompletedTask;

    public Task PrimePrimaryHealthCheckAsync(
        IReadOnlyList<string> segmentIds, int depth, CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.PrimePrimaryHealthCheckAsync(segmentIds, depth, cancellationToken)
            : Task.CompletedTask;

    public Task<QueueHealthQualification> QualifyHealthCheckAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        CancellationToken cancellationToken,
        Action? onCanaryPassed = null) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.QualifyHealthCheckAsync(
                segmentIds, depth, fallbackConcurrency, cancellationToken, onCanaryPassed)
            : Task.FromResult(QueueHealthQualification.None);

    public Task CheckAllSegmentsPipelinedAfterQualificationAsync(
        QueueHealthQualification qualification,
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken) =>
        _usenetClient is IQueueConnectionWarmer warmer
            ? warmer.CheckAllSegmentsPipelinedAfterQualificationAsync(
                qualification, segmentIds, depth, fallbackConcurrency, progress,
                cancellationToken)
            : _usenetClient.CheckAllSegmentsPipelinedAsync(
                segmentIds, depth, fallbackConcurrency, progress, cancellationToken);

    protected void ReplaceUnderlyingClient(INntpClient usenetClient)
    {
        var old = _usenetClient;
        _usenetClient = usenetClient;
        if (old is IDisposable disposable)
            disposable.Dispose();
    }

    public virtual long MaxEntryBytes =>
        _usenetClient is IHotSegmentCacheSeeder seeder ? seeder.MaxEntryBytes : 0;

    public virtual bool Contains(string segmentId) =>
        _usenetClient is IHotSegmentCacheSeeder seeder && seeder.Contains(segmentId);

    public virtual bool TryGetCachedHeader(string segmentId, out UsenetYencHeader? header)
    {
        if (_usenetClient is IHotSegmentCacheSeeder seeder)
            return seeder.TryGetCachedHeader(segmentId, out header);

        header = null;
        return false;
    }

    public virtual void Seed(string segmentId, UsenetYencHeader header, byte[] decodedBytes)
    {
        if (_usenetClient is IHotSegmentCacheSeeder seeder)
            seeder.Seed(segmentId, header, decodedBytes);
    }

    public override void Dispose()
    {
        _usenetClient.Dispose();
        GC.SuppressFinalize(this);
    }
}
