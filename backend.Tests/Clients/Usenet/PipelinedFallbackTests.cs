using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PipelinedFallbackTests
{
    // Lanes are admitted on a short ramp as connections come up, so under a
    // loaded test run the last lane can arrive late. This only guards a hang.
    private static readonly TimeSpan LaneArrivalTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task MissingSegmentsFailOverAsOnePipelinedBatch()
    {
        var primaryClient = new RecordingPipelineClient([true, false, false]);
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = CreateClient(primaryClient, backupClient);

        var results = await CollectAsync(client.StatsPipelinedAsync(["a", "b", "c"], 3, CancellationToken.None));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Equal(["a", "b", "c"], primaryClient.Batches.Single());
        Assert.Equal(["b", "c"], backupClient.Batches.Single());
        Assert.Equal(0, primaryClient.SequentialStatCalls);
        Assert.Equal(0, backupClient.SequentialStatCalls);
    }

    [Fact]
    public async Task FailedBatchRetriesOnlyUnreturnedSegmentsAsPipeline()
    {
        var primaryClient = new RecordingPipelineClient([true], failAfterResults: true);
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = CreateClient(primaryClient, backupClient);

        var results = await CollectAsync(client.StatsPipelinedAsync(["a", "b", "c"], 3, CancellationToken.None));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Equal(["a", "b", "c"], primaryClient.Batches.Single());
        Assert.Equal(["b", "c"], backupClient.Batches.Single());
        Assert.Equal(0, primaryClient.SequentialStatCalls);
        Assert.Equal(0, backupClient.SequentialStatCalls);
    }

    [Fact]
    public async Task StalledBatchTimesOutAndRetriesOnNextProvider()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(50),
            providerOperationTimeout: TimeSpan.FromSeconds(1));

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b"], 2, CancellationToken.None));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Single(stalledClient.Batches);
        Assert.Equal(["a", "b"], backupClient.Batches.Single());
    }

    [Fact]
    public async Task SlowSteadyMissesFinishInsteadOfTimingOutTheBatch()
    {
        // Some backends answer each miss in ~0.5 s, one after another. Ten
        // 30 ms misses outlast the 100 ms base window but fit once the window
        // grows by a fifth of the attempt timeout per requested article.
        var slowClient = new CoveragePipelineClient(
            _ => false, responseDelay: TimeSpan.FromMilliseconds(30));
        using var client = new MultiProviderNntpClient([
            CreateProvider(slowClient, ProviderType.Pooled, "slow-misses", 0),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(250),
            providerOperationTimeout: TimeSpan.FromMilliseconds(100));
        var segments = Enumerable.Range(0, 10).Select(index => $"s{index}").ToArray();

        var results = await CollectAsync(
            client.StatsPipelinedAsync(segments, segments.Length, CancellationToken.None));

        Assert.Equal(segments, results.Select(result => result.SegmentId));
        Assert.All(results, result => Assert.False(result.Exists));
        Assert.Single(slowClient.Batches);
    }

    [Fact]
    public async Task TimedOutBatchRetriesOnlyResponsesThatWereNotResolved()
    {
        var stalledClient = new RecordingPipelineClient(
            [true], stallAfterResults: true);
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(50),
            providerOperationTimeout: TimeSpan.FromSeconds(1));

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b", "c"], 3, CancellationToken.None));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Equal(["b", "c"], backupClient.Batches.Single());
    }

    [Fact]
    public async Task DefaultHealthStatAllowsBriefResponseGapWithinBatchDeadline()
    {
        var brieflyPausedClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(
                TimeSpan.FromMilliseconds(1650), cancellationToken));
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(brieflyPausedClient, ProviderType.Pooled, "briefly-paused", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromSeconds(3),
            providerOperationTimeout: TimeSpan.FromSeconds(4));

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b"], 2, CancellationToken.None));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Single(brieflyPausedClient.Batches);
        Assert.Empty(backupClient.Batches);
    }

    [Fact]
    public async Task ResponseInactivityRetriesSilentBatchBeforeAbsoluteDeadline()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromSeconds(1),
            providerOperationTimeout: TimeSpan.FromSeconds(2),
            pipelinedStatResponseInactivityTimeout: TimeSpan.FromMilliseconds(40));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b"], 2, deadline.Token));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Single(stalledClient.Batches);
        Assert.Equal(["a", "b"], backupClient.Batches.Single());
    }

    [Fact]
    public async Task ResponseInactivityRetriesOnlyUnreturnedSegments()
    {
        var stalledClient = new RecordingPipelineClient(
            [true], stallAfterResults: true);
        var backupClient = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromSeconds(1),
            providerOperationTimeout: TimeSpan.FromSeconds(2),
            pipelinedStatResponseInactivityTimeout: TimeSpan.FromMilliseconds(40));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b", "c"], 3, deadline.Token));

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Equal(["b", "c"], backupClient.Batches.Single());
    }

    [Fact]
    public async Task TransportStallRetriesOnlyUnreadTailWithoutTrippingProvider()
    {
        var stalledClient = new RecordingPipelineClient(
            [true], transportStallAfterResults: true);
        var backupClient = new RecordingPipelineClient([true, true]);
        var stalledProvider = CreateProvider(
            stalledClient, ProviderType.Pooled, "stalled", 0);
        using var client = new MultiProviderNntpClient([
            stalledProvider,
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ], new ProviderUsageTracker());

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["a", "b", "c"], 3, CancellationToken.None));
        Assert.All(results, result => Assert.True(result.Exists));

        Assert.Equal(["b", "c"], backupClient.Batches.Single());

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var failure =
                await Assert.ThrowsAsync<NzbWebDAV.Exceptions.PipelinedResponseStalledException>(
                    () => CollectAsync(stalledProvider.StatsPipelinedAsync(
                        ["a", "b", "c"], 3, CancellationToken.None)));
            Assert.Equal(1, failure.ReceivedResponses);
        }

        Assert.Equal(4, stalledClient.Batches.Count);
        Assert.All(stalledClient.Batches, batch => Assert.Equal(["a", "b", "c"], batch));
        Assert.False(stalledProvider.IsTripped);
    }

    [Fact]
    public async Task ResponseInactivityAcrossAllProvidersRemainsUnverifiable()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromSeconds(1),
            providerOperationTimeout: TimeSpan.FromSeconds(2),
            pipelinedStatResponseInactivityTimeout: TimeSpan.FromMilliseconds(40));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var exception = await Assert.ThrowsAsync<NzbWebDAV.Exceptions.UsenetArticleUnverifiableException>(
            () => CollectAsync(client.StatsPipelinedAsync(["a"], 1, deadline.Token)));

        var timeout = Assert.IsType<NzbWebDAV.Exceptions.PipelinedResponseStalledException>(
            exception.InnerException);
        Assert.Contains("next pipelined response", timeout.Message);
    }

    [Fact]
    public async Task StalledFinalProviderCannotHoldPipelinedHealthForever()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(25),
            providerOperationTimeout: TimeSpan.FromMilliseconds(75));

        // Total outage aborts in bounded time and is classified as provider
        // unavailability — not a timeout mistaken for evidence about the
        // article — with the underlying timeout kept as the inner exception.
        var exception = await Assert.ThrowsAsync<NzbWebDAV.Exceptions.UsenetArticleUnverifiableException>(
            () => CollectAsync(
                client.StatsPipelinedAsync(["a"], 1, CancellationToken.None)));
        Assert.IsType<TimeoutException>(exception.InnerException);
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToPipelinedProviderTimeout()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        var backupClient = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0),
            CreateProvider(backupClient, ProviderType.Pooled, "backup", 1),
        ],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromSeconds(1),
            providerOperationTimeout: TimeSpan.FromSeconds(2));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CollectAsync(
            client.StatsPipelinedAsync(["a"], 1, cancellation.Token)));

        Assert.Empty(backupClient.Batches);
    }

    [Fact]
    public async Task FailedBodyBatchRotatesTheNextChunkToAnotherProvider()
    {
        var primaryClient = new RecordingPipelineClient([], failBodyAfterResults: 1);
        var backupClient = new RecordingPipelineClient([]);
        using var client = CreateClient(primaryClient, backupClient);

        await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
            ["a", "b", "c", "d"], 2, CancellationToken.None));

        Assert.Equal(["a", "b"], primaryClient.BodyBatches.Single());
        Assert.Equal(["c", "d"], backupClient.BodyBatches.Single());
    }

    [Fact]
    public async Task PlaybackDiagnosticsRecordWhenBackupOnlyProviderTakesOverPipeline()
    {
        var primaryClient = new RecordingPipelineClient([], failBodyAfterResults: 1);
        var backupClient = new RecordingPipelineClient([]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primaryClient, ProviderType.Pooled, "primary", 0),
            CreateProvider(backupClient, ProviderType.BackupOnly, "backup", 1),
        ], new ProviderUsageTracker());
        var diagnostics = new PlaybackRequestDiagnostics(
            Guid.NewGuid(), "/media/test.mkv", "test.mkv", requestedRange: null);

        using (PlaybackDiagnosticContext.Begin(diagnostics))
            await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
                ["a", "b", "c", "d"], 2, CancellationToken.None));

        var snapshot = diagnostics.Snapshot();
        Assert.Equal(1, snapshot.ProviderRotations);
        Assert.Contains("backup:attempts=1,rescued=2", snapshot.BackupSummary);
    }

    [Fact]
    public async Task CompletedBodyBatchReturnsItsConnectionToThePool()
    {
        var transport = new RecordingPipelineClient([]);
        var provider = CreateProvider(transport, ProviderType.Pooled, "complete", 0);
        using var client = new MultiProviderNntpClient([provider], new ProviderUsageTracker());

        await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
            ["a", "b"], 2, CancellationToken.None));

        Assert.Equal(1, provider.LiveConnections);
        Assert.Equal(1, provider.IdleConnections);
    }

    [Fact]
    public async Task MissingBodyOnSingleSegmentChunkDoesNotRetryPrimaryOrTearDownConnection()
    {
        var primaryClient = new RecordingPipelineClient([], missingBodies: new HashSet<string> { "a" });
        var backupClient = new RecordingPipelineClient([]);
        var primary = CreateProvider(primaryClient, ProviderType.Pooled, "primary", 0);
        var backup = CreateProvider(backupClient, ProviderType.BackupAndStats, "backup", 1);
        using var client = new MultiProviderNntpClient([primary, backup], new ProviderUsageTracker());

        await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
            ["a", "b", "c"], 1, CancellationToken.None));

        Assert.Equal(0, primaryClient.BodyCalls);
        Assert.Equal(1, backupClient.BodyCalls);
        Assert.Equal([["a"], ["b"], ["c"]], primaryClient.BodyBatches);
        Assert.Equal(1, primary.LiveConnections);
        Assert.Equal(1, primary.IdleConnections);
    }

    [Fact]
    public async Task ConsecutiveMissingBodiesRotateToBackupAndPersistForPlaybackSessionOnly()
    {
        var allMissing = new HashSet<string> { "a", "b", "c", "d", "e", "f", "g" };
        var primaryClient = new RecordingPipelineClient([], missingBodies: allMissing);
        var backupClient = new RecordingPipelineClient([]);
        var primary = CreateProvider(primaryClient, ProviderType.Pooled, "primary", 0);
        var backup = CreateProvider(backupClient, ProviderType.BackupAndStats, "backup", 1);
        using var client = new MultiProviderNntpClient([primary, backup], new ProviderUsageTracker());
        var sessionId = Guid.NewGuid();
        var request1 = new PlaybackRequestDiagnostics(
            sessionId, "/media/ep.mkv", "ep.mkv", requestedRange: "bytes=0-100");
        var request2 = new PlaybackRequestDiagnostics(
            sessionId, "/media/ep.mkv", "ep.mkv", requestedRange: "bytes=101-200");
        var otherSession = new PlaybackRequestDiagnostics(
            Guid.NewGuid(), "/media/other.mkv", "other.mkv", requestedRange: "bytes=0-100");

        using var highPriority = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        highPriority.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });

        // First request: 2 consecutive misses on primary ("a", "b") rescue directly on backup
        // without re-querying primary, then rotate the remaining segments ("c", "d") to backup.
        using (PlaybackDiagnosticContext.Begin(request1))
            await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
                ["a", "b", "c", "d"], 2, highPriority.Token));

        Assert.Equal(0, primaryClient.BodyCalls);
        Assert.Equal(2, backupClient.BodyCalls);
        Assert.Equal([["a", "b"], ["b", "c"]], primaryClient.BodyBatches);
        Assert.Equal([["c", "d"]], backupClient.BodyBatches);
        Assert.Equal(1, request1.Snapshot().ProviderRotations);

        // Second range request in the same playback session starts directly on backup.
        using (PlaybackDiagnosticContext.Begin(request2))
            await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
                ["e", "f"], 2, highPriority.Token));

        Assert.Equal(2, primaryClient.BodyBatches.Count);
        Assert.Equal([["c", "d"], ["e", "f"]], backupClient.BodyBatches);

        // A separate playback session is unaffected and still tries primary first.
        using (PlaybackDiagnosticContext.Begin(otherSession))
            await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
                ["g"], 1, highPriority.Token));

        Assert.Equal(3, primaryClient.BodyBatches.Count);
        Assert.Equal(["g"], primaryClient.BodyBatches[^1]);
    }

    [Fact]
    public async Task SingleIsolatedMissingBodyRescuesOnceWithoutDemotingPrimary()
    {
        var primaryClient = new RecordingPipelineClient([], missingBodies: new HashSet<string> { "a" });
        var backupClient = new RecordingPipelineClient([]);
        var primary = CreateProvider(primaryClient, ProviderType.Pooled, "primary", 0);
        var backup = CreateProvider(backupClient, ProviderType.BackupAndStats, "backup", 1);
        using var client = new MultiProviderNntpClient([primary, backup], new ProviderUsageTracker());
        var diagnostics = new PlaybackRequestDiagnostics(
            Guid.NewGuid(), "/media/test.mkv", "test.mkv", requestedRange: null);

        using (PlaybackDiagnosticContext.Begin(diagnostics))
            await DisposeBodiesAsync(client.DecodedBodiesPipelinedAsync(
                ["a", "b", "c", "d"], 2, CancellationToken.None));

        Assert.Equal(0, primaryClient.BodyCalls);
        Assert.Equal(1, backupClient.BodyCalls);
        Assert.Empty(backupClient.BodyBatches);
        Assert.Equal([["a", "b"], ["b", "c"], ["d"]], primaryClient.BodyBatches);
        Assert.Equal(0, diagnostics.Snapshot().ProviderRotations);
    }

    [Fact]
    public async Task RepeatedPartialBatchFailuresTripProviderCircuitBreaker()
    {
        var transport = new RecordingPipelineClient([true], failAfterResults: true);
        using var provider = CreateProvider(transport, ProviderType.Pooled, "partial", 0);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Assert.ThrowsAsync<IOException>(() => CollectAsync(
                provider.StatsPipelinedAsync(["a", "b"], 2, CancellationToken.None)));
        }

        Assert.True(provider.IsTripped);
    }

    [Fact]
    public async Task ConcurrentHealthLanesSpreadToBackupAndStatsCapacity()
    {
        var coordinator = new LaneCoordinator(2);
        var pooledClient = new CoordinatedPipelineClient(coordinator);
        var healthBackupClient = new CoordinatedPipelineClient(coordinator);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 0),
            CreateProvider(healthBackupClient, ProviderType.BackupAndStats, "health-backup", 1),
        ], new ProviderUsageTracker());
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);

        await client.CheckAllSegmentsPipelinedAsync(
            ["a", "b"], depth: 1, fallbackConcurrency: 2, progress: null, timeout.Token);

        Assert.Single(pooledClient.Batches);
        Assert.Single(healthBackupClient.Batches);
    }

    [Fact]
    public async Task NormalHealthSkipsColdProviderUntilPrewarmMakesItLive()
    {
        var coldFactoryCalls = 0;
        var releaseColdFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coldTransport = new CoveragePipelineClient(_ => true);
        var coldPool = new ConnectionPool<INntpClient>(
            50,
            async cancellationToken =>
            {
                Interlocked.Increment(ref coldFactoryCalls);
                await releaseColdFactory.Task.WaitAsync(cancellationToken);
                return coldTransport;
            });
        var cold = CreateProvider(coldPool, ProviderType.Pooled, "cold", 0);

        var readyTransport = new CoveragePipelineClient(_ => true);
        var readyPool = new ConnectionPool<INntpClient>(
            4, _ => ValueTask.FromResult<INntpClient>(readyTransport));
        await readyPool.PrewarmAsync(4);
        var ready = CreateProvider(readyPool, ProviderType.Pooled, "ready", 1);
        using var client = new MultiProviderNntpClient(
            [cold, ready], new ProviderUsageTracker());

        var readyResult = await CollectAsync(
            client.StatsPipelinedAsync(["ready-segment"], 1, CancellationToken.None));

        Assert.True(readyResult.Single().Exists);
        Assert.Equal(0, Volatile.Read(ref coldFactoryCalls));
        Assert.Single(readyTransport.Batches);

        releaseColdFactory.TrySetResult();
        await cold.PrewarmAsync(1, CancellationToken.None);
        var recoveredResult = await CollectAsync(
            client.StatsPipelinedAsync(["cold-segment"], 1, CancellationToken.None));

        Assert.True(recoveredResult.Single().Exists);
        Assert.Equal(1, Volatile.Read(ref coldFactoryCalls));
        Assert.Single(coldTransport.Batches);
    }

    [Fact]
    public async Task NormalHealthDistributesLanesByEstablishedLiveCapacity()
    {
        var coordinator = new LaneCoordinator(5);
        var sparseTransport = new CoordinatedPipelineClient(coordinator);
        var sparseFactoryCalls = 0;
        var sparsePool = new ConnectionPool<INntpClient>(
            50,
            async cancellationToken =>
            {
                if (Interlocked.Increment(ref sparseFactoryCalls) > 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return sparseTransport;
            });
        await sparsePool.PrewarmAsync(1);
        var sparse = CreateProvider(sparsePool, ProviderType.Pooled, "sparse", 0);

        var denseTransport = new CoordinatedPipelineClient(coordinator);
        var densePool = new ConnectionPool<INntpClient>(
            4, _ => ValueTask.FromResult<INntpClient>(denseTransport));
        await densePool.PrewarmAsync(4);
        var dense = CreateProvider(densePool, ProviderType.Pooled, "dense", 1);
        using var client = new MultiProviderNntpClient(
            [sparse, dense],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(50),
            providerOperationTimeout: TimeSpan.FromSeconds(1));
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);

        await client.CheckAllSegmentsPipelinedAsync(
            ["a", "b", "c", "d", "e"],
            depth: 1,
            fallbackConcurrency: 5,
            progress: null,
            timeout.Token);

        Assert.Equal(1, Volatile.Read(ref sparseFactoryCalls));
        Assert.Single(sparseTransport.Batches);
        Assert.Equal(4, denseTransport.Batches.Count);
    }

    [Fact]
    public async Task DedicatedAndPooledProvidersSharePrimaryHealthLanes()
    {
        var coordinator = new LaneCoordinator(2);
        var firstHealthClient = new CoordinatedPipelineClient(coordinator);
        var secondHealthClient = new CoordinatedPipelineClient(coordinator);
        var pooledClient = new CoordinatedPipelineClient(coordinator);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 0),
            CreateProvider(firstHealthClient, ProviderType.HealthChecksOnly, "health-1", 1),
            CreateProvider(secondHealthClient, ProviderType.HealthChecksOnly, "health-2", 2),
        ], new ProviderUsageTracker());
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);

        await client.CheckAllSegmentsPipelinedAsync(
            ["a", "b"], depth: 1, fallbackConcurrency: 2, progress: null, timeout.Token);

        Assert.Single(pooledClient.Batches);
        Assert.Single(firstHealthClient.Batches);
        Assert.Empty(secondHealthClient.Batches);
    }

    [Fact]
    public async Task BackupAndStatsProvidersJoinPrimaryHealthLanes()
    {
        var coordinator = new LaneCoordinator(2);
        var pooledClient = new CoordinatedPipelineClient(coordinator);
        var backupClient = new CoordinatedPipelineClient(coordinator);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 0),
            CreateProvider(backupClient, ProviderType.BackupAndStats, "backup-health", 1),
        ], new ProviderUsageTracker());
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);

        await client.CheckAllSegmentsPipelinedAsync(
            ["a", "b"], depth: 1, fallbackConcurrency: 2, progress: null, timeout.Token);

        Assert.Single(pooledClient.Batches);
        Assert.Single(backupClient.Batches);
    }

    [Fact]
    public async Task BackupOnlyProvidersDoNotJoinPrimaryHealthLanes()
    {
        var pooledClient = new RecordingPipelineClient([true]);
        var backupClient = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 0),
            CreateProvider(backupClient, ProviderType.BackupOnly, "backup", 1),
        ], new ProviderUsageTracker());

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["article"], 8, CancellationToken.None));

        Assert.True(results.Single().Exists);
        Assert.Single(pooledClient.Batches);
        Assert.Empty(backupClient.Batches);
    }

    [Fact]
    public async Task BackgroundHealthScanSkipsBackupAndStatsWhenPrimaryCarriesArticles()
    {
        var pooledClient = new RecordingPipelineClient([true]);
        var backupStatsClient = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 1),
            CreateProvider(backupStatsClient, ProviderType.BackupAndStats, "backup-health", 0),
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var missing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["seg-1", "seg-2", "seg-3"], depth: 1, CancellationToken.None);
            var stat = await client.StatAsync("seg-seq", CancellationToken.None);

            Assert.Empty(missing);
            Assert.Equal(223, stat.ResponseCode);
        }

        Assert.Equal(3, pooledClient.Batches.Count);
        Assert.Equal(1, pooledClient.SequentialStatCalls);
        Assert.Empty(backupStatsClient.Batches);
        Assert.Equal(0, backupStatsClient.SequentialStatCalls);
    }

    [Fact]
    public async Task BackgroundHealthScanTriesSecondPrimaryBeforeBackupAndStatsOnMiss()
    {
        var primaryOne = new RecordingPipelineClient([false]);
        var primaryTwo = new RecordingPipelineClient([true]);
        var backupStats = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primaryOne, ProviderType.Pooled, "primary-1", 0),
            CreateProvider(primaryTwo, ProviderType.Pooled, "primary-2", 2),
            CreateProvider(backupStats, ProviderType.BackupAndStats, "backup-health", 1),
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var missing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["missing-on-p1"], depth: 8, CancellationToken.None);
            Assert.Empty(missing);
        }

        Assert.Single(primaryOne.Batches);
        Assert.Single(primaryTwo.Batches);
        Assert.Empty(backupStats.Batches);
    }

    [Fact]
    public async Task BackgroundHealthScanFallsBackToBackupAndStatsBeforeBackupOnlyOnPrimaryMiss()
    {
        var primary = new RecordingPipelineClient([false]);
        var backupStats = new RecordingPipelineClient([true]);
        var backupOnly = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0),
            CreateProvider(backupStats, ProviderType.BackupAndStats, "backup-health", 1),
            CreateProvider(backupOnly, ProviderType.BackupOnly, "backup-only", 2),
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var missing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["missing-on-primary"], depth: 8, CancellationToken.None);
            Assert.Empty(missing);
        }

        Assert.Single(primary.Batches);
        Assert.Single(backupStats.Batches);
        Assert.Empty(backupOnly.Batches);
    }

    [Fact]
    public async Task BackgroundHealthScanUsesBackupAndStatsWhenNoPrimaryExists()
    {
        var backupStats = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(backupStats, ProviderType.BackupAndStats, "backup-health", 0),
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var missing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["only-on-backup-stats"], depth: 8, CancellationToken.None);
            Assert.Empty(missing);
        }

        Assert.Single(backupStats.Batches);
    }

    [Fact]
    public async Task BackgroundHealthScanSkipsBackupOnlyWhenPrimaryHasArticlesAndFallsBackOnMiss()
    {
        var primary = new CoveragePipelineClient(id => !id.StartsWith("miss-", StringComparison.Ordinal));
        var backupOnly = new CoveragePipelineClient(_ => true);
        var backupProvider = CreateProvider(backupOnly, ProviderType.BackupOnly, "backup-only", 1);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0),
            backupProvider,
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var foundMissing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["ok-1", "ok-2", "ok-3"], depth: 8, CancellationToken.None);
            var foundSeq = await client.StatAsync("ok-seq", CancellationToken.None);

            Assert.Empty(foundMissing);
            Assert.Equal(223, foundSeq.ResponseCode);
            Assert.Empty(backupOnly.Batches);
            Assert.Equal(0, backupOnly.SequentialStatCalls);

            var rescuedMissing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["miss-1", "ok-4"], depth: 8, CancellationToken.None);
            var rescuedSeq = await client.StatAsync("miss-seq", CancellationToken.None);

            Assert.Empty(rescuedMissing);
            Assert.Equal(223, rescuedSeq.ResponseCode);
            Assert.Equal(["miss-1"], backupOnly.Batches.SelectMany(b => b).ToArray());
            Assert.Equal(1, backupOnly.SequentialStatCalls);
        }

        // Scope exit closes BackupOnly idle connections opened during both pipelined and sequential fallback.
        Assert.Equal(0, backupProvider.IdleConnections);
    }

    [Fact]
    public async Task WithoutBackgroundBudgetBackupOnlyDoesNotDisplacePrimaryAfterRepeatedMisses()
    {
        // Primary misses the first 64 articles (triggering LacksCurrentFile >= 95%),
        // then carries the remaining articles. Without a background budget
        // the shared recovery gate remains the only admission path.
        var primary = new CoveragePipelineClient(id => id.StartsWith("present-", StringComparison.Ordinal));
        var backupOnly = new CoveragePipelineClient(_ => true);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0),
            CreateProvider(backupOnly, ProviderType.BackupOnly, "backup-only", 1),
        ], new ProviderUsageTracker());

        var firstHole = Enumerable.Range(0, 64).Select(i => $"miss-{i}").ToArray();
        var laterPresent = Enumerable.Range(0, 16).Select(i => $"present-{i}").ToArray();

        using (StatCoverageTracker.BeginFile())
        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            Assert.Empty(await client.CheckSegmentsCollectMissingPipelinedAsync(
                firstHole, depth: 32, CancellationToken.None));
            Assert.True(client.StatCoverage.LacksCurrentFile("primary"));

            var backupCallsBefore = backupOnly.Batches.Count;
            Assert.Empty(await client.CheckSegmentsCollectMissingPipelinedAsync(
                laterPresent, depth: 32, CancellationToken.None));

            // Primary still answered the later batch; BackupOnly was not queried.
            Assert.Equal(backupCallsBefore, backupOnly.Batches.Count);
        }
    }

    [Fact]
    public async Task BackgroundRecheckGroupsOnlyUnresolvedIdsAndDoesNotLeakRoutingToNextFile()
    {
        var primary = new CoveragePipelineClient(id => id == "primary-hit");
        var backup = new CoveragePipelineClient(id => id != "primary-hit" && id != "missing");
        var backupProvider = CreateProvider(backup, ProviderType.BackupOnly, "backup", 1);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0), backupProvider,
        ], new ProviderUsageTracker());
        using var budget = new BackgroundHealthBudget(1).Enter();
        using (StatCoverageTracker.BeginFile())
        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            for (var i = 0; i < 2; i++)
                Assert.Empty(await client.CheckSegmentsCollectMissingPipelinedAsync(
                    Enumerable.Range(i * 32, 32).Select(n => $"seed-{n}").ToArray(), 32, CancellationToken.None));

            var before = primary.Batches.Count;
            var result = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["a", "primary-hit", "b", "c", "missing", "d"], 2, CancellationToken.None)
                .WaitAsync(LaneArrivalTimeout);

            Assert.Equal(["missing"], result);
            Assert.Equal(["primary-hit", "missing"], Assert.Single(primary.Batches.Skip(before)));
            Assert.True(StatCoverageTracker.UsingRescueProvider);
        }

        Assert.Equal(0, backupProvider.IdleConnections);
        using (StatCoverageTracker.BeginFile())
        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var before = backup.Batches.Count;
            Assert.Empty(await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["primary-hit"], 32, CancellationToken.None));
            Assert.Equal(before, backup.Batches.Count);
        }
    }

    [Fact]
    public async Task BackgroundRecheckNeverConfirmsMissingFromSilentPrimaryAfterPromotion()
    {
        var offline = false;
        var primary = new CoveragePipelineClient(_ => false,
            beforeBatch: (_, _) => offline ? Task.FromException(new IOException("offline")) : Task.CompletedTask);
        var backup = new CoveragePipelineClient(id => id != "gap");
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0),
            CreateProvider(backup, ProviderType.BackupOnly, "backup", 1),
        ], new ProviderUsageTracker());
        using var budget = new BackgroundHealthBudget(2).Enter();
        using var file = StatCoverageTracker.BeginFile();
        using var scope = MultiProviderNntpClient.BeginHealthCheckBackupScope();

        for (var i = 0; i < 2; i++)
            Assert.Empty(await client.CheckSegmentsCollectMissingPipelinedAsync(
                Enumerable.Range(i * 32, 32).Select(n => $"seed-{n}").ToArray(), 32, CancellationToken.None));

        offline = true;
        await Assert.ThrowsAsync<NzbWebDAV.Exceptions.UsenetArticleUnverifiableException>(() =>
            client.CheckSegmentsCollectMissingPipelinedAsync(["good", "gap"], 32, CancellationToken.None));
        Assert.True(StatCoverageTracker.UsingRescueProvider);
    }

    [Fact]
    public async Task BackgroundScanKeepsWireDepthAndCheckpointsThroughGroupedGaps()
    {
        var primary = new CoveragePipelineClient(_ => false);
        var backup = new CoveragePipelineClient(id => !id.StartsWith("hole-"));
        var lastResort = new CoveragePipelineClient(_ => false);
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "primary", 0),
            CreateProvider(backup, ProviderType.BackupAndStats, "stats", 1),
            CreateProvider(lastResort, ProviderType.BackupOnly, "backup", 2),
        ], new ProviderUsageTracker());
        using var budget = new BackgroundHealthBudget(1).Enter();
        using var file = StatCoverageTracker.BeginFile();
        using var scope = MultiProviderNntpClient.BeginHealthCheckBackupScope();

        var ids = Enumerable.Range(0, 231)
            .Select(i => i is 99 or 210 ? $"hole-{i}" : $"article-{i}").ToArray();
        var damage = new HealthDamageScan();
        var checkpoint = 0;
        var stopped = await damage.ScanMissingAsync(ids, 0, 1, 32, 50,
            (batch, ct) => client.CheckSegmentsCollectMissingPipelinedAsync(batch, 32, ct),
            (offset, _) => { checkpoint = offset; return Task.CompletedTask; }, CancellationToken.None,
            nextBatchSize: () => StatCoverageTracker.UsingRescueProvider ? 128 : 32)
            .WaitAsync(LaneArrivalTimeout);

        Assert.False(stopped);
        Assert.Equal(ids.Length, checkpoint);
        Assert.Equal(ids.Length, damage.CheckedCount);
        Assert.Equal(["hole-210", "hole-99"], damage.MissingArticles);
        Assert.Equal(ids, backup.Batches.SelectMany(batch => batch));
        Assert.All(backup.Batches, batch => Assert.InRange(batch.Length, 1, 32));
        Assert.Equal(["hole-99", "hole-210"], Assert.Single(lastResort.Batches));
    }

    [Fact]
    public async Task BackgroundHealthRecoveryTriesSilentPrimaryBeforeBackupOnly()
    {
        var missingPrimary = new RecordingPipelineClient([false, false]);
        var trippedPrimaryClient = new RecordingPipelineClient([true, true]);
        var trippedBreaker = new ProviderCircuitBreaker("primary-2");
        for (var i = 0; i < 3; i++) trippedBreaker.RecordFailure();
        var backupOnly = new RecordingPipelineClient([true, true]);

        using var client = new MultiProviderNntpClient([
            CreateProvider(missingPrimary, ProviderType.Pooled, "primary-1", 0),
            CreateProvider(trippedPrimaryClient, ProviderType.Pooled, "primary-2", 1, circuitBreaker: trippedBreaker),
            CreateProvider(backupOnly, ProviderType.BackupOnly, "backup-only", 2),
        ], new ProviderUsageTracker());

        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var missing = await client.CheckSegmentsCollectMissingPipelinedAsync(
                ["seg-1", "seg-2"], depth: 8, CancellationToken.None);
            Assert.Empty(missing);
        }

        Assert.Single(missingPrimary.Batches);
        Assert.Single(trippedPrimaryClient.Batches);
        Assert.Empty(backupOnly.Batches);
    }

    [Fact]
    public async Task DedicatedHealthMissesStillFallBackToPooledProvider()
    {
        var healthClient = new RecordingPipelineClient([false]);
        var pooledClient = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 1),
            CreateProvider(healthClient, ProviderType.HealthChecksOnly, "health-only", 0),
        ], new ProviderUsageTracker());

        var results = await CollectAsync(
            client.StatsPipelinedAsync(["missing-on-health"], 8, CancellationToken.None));

        Assert.True(results.Single().Exists);
        Assert.Single(healthClient.Batches);
        Assert.Single(pooledClient.Batches);
    }

    [Fact]
    public async Task HealthChecksOnlyProviderServesStatsButNeverBodies()
    {
        var healthClient = new RecordingPipelineClient([true]);
        var pooledClient = new RecordingPipelineClient([true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(healthClient, ProviderType.HealthChecksOnly, "health-only", 0),
            CreateProvider(pooledClient, ProviderType.Pooled, "pooled", 1),
        ], new ProviderUsageTracker());

        var stat = await client.StatAsync("sequential", CancellationToken.None);
        var pipelinedStats = await CollectAsync(
            client.StatsPipelinedAsync(["pipelined"], 8, CancellationToken.None));
        var body = await client.DecodedBodyAsync("body", CancellationToken.None);
        await body.Stream.DisposeAsync();
        await foreach (var pipelinedBody in client.DecodedBodiesPipelinedAsync(
                           ["pipelined-body"], 8, CancellationToken.None))
            if (pipelinedBody.Stream is not null) await pipelinedBody.Stream.DisposeAsync();

        Assert.True(stat.ArticleExists);
        Assert.True(pipelinedStats.Single().Exists);
        Assert.Equal(1, healthClient.SequentialStatCalls);
        Assert.Single(healthClient.Batches);
        Assert.Equal(0, healthClient.BodyCalls);
        Assert.Empty(healthClient.BodyDepths);
        Assert.Equal(0, pooledClient.SequentialStatCalls);
        Assert.Empty(pooledClient.Batches);
        Assert.Equal(1, pooledClient.BodyCalls);
        Assert.Single(pooledClient.BodyDepths);
    }

    [Fact]
    public async Task BulkHealthQualificationPinsWorkToProviderWithReleaseCoverage()
    {
        var missingClient = new CoveragePipelineClient(_ => false);
        var completeClient = new CoveragePipelineClient(_ => true);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(missingClient, ProviderType.Pooled, "missing", 0, maxConnections: 8),
            CreateProvider(completeClient, ProviderType.Pooled, "complete", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        using var wrapped = new WrappingNntpClient(multiProvider);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        var progress = new MaximumProgress();

        await wrapped.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 4, progress, CancellationToken.None);

        Assert.Single(missingClient.Batches);
        Assert.True(completeClient.Batches.Count > 1);
        Assert.Equal(segments.Length, progress.Maximum);
    }

    [Fact]
    public async Task BulkHealthQualificationUsesBoundedEstablishedConnectionsPerProvider()
    {
        var firstClient = new CoveragePipelineClient(_ => true);
        var secondClient = new CoveragePipelineClient(_ => true);
        using var first = CreateProvider(
            firstClient, ProviderType.Pooled, "first", 0, maxConnections: 8);
        using var second = CreateProvider(
            secondClient, ProviderType.Pooled, "second", 1, maxConnections: 8);
        using var multiProvider = new MultiProviderNntpClient(
            [first, second], new ProviderUsageTracker());
        using var wrapped = new WrappingNntpClient(multiProvider);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        var progress = new MaximumProgress();

        await Task.WhenAll(
            first.PrewarmAsync(4, CancellationToken.None),
            second.PrewarmAsync(4, CancellationToken.None));
        await wrapped.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 4, progress, CancellationToken.None);

        AssertQualificationUsedFourLanes(firstClient);
        AssertQualificationUsedFourLanes(secondClient);
        Assert.Equal(segments.Length, progress.Maximum);

        static void AssertQualificationUsedFourLanes(CoveragePipelineClient client)
        {
            var wave1Batches = client.Batches
                .Take(4)
                .ToArray();
            var wave2Batches = client.Batches
                .Where(batch => batch.Length == 30)
                .ToArray();
            Assert.Equal(4, wave1Batches.Length);
            Assert.All(wave1Batches, batch => Assert.Equal(2, batch.Length));
            Assert.Equal(4, wave2Batches.Length);
            Assert.Equal(128, wave1Batches.Concat(wave2Batches).SelectMany(batch => batch).Distinct().Count());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SampledStreamTailOnlyCancelsStalledStatOnPeerHit(bool hit)
    {
        var releasePrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new CoveragePipelineClient(_ => true, (batch, token) =>
            batch == 1 ? releasePrimary.Task.WaitAsync(token) : Task.CompletedTask);
        var peer = new CoveragePipelineClient(id =>
        {
            if (id != "segment-0") return true;
            peerAnswered.TrySetResult();
            return hit;
        });
        var first = CreateProvider(primary, ProviderType.Pooled, "first", 0);
        var second = CreateProvider(peer, ProviderType.HealthChecksOnly, "second", 1);
        using var client = new MultiProviderNntpClient([first, second], new ProviderUsageTracker());
        await Task.WhenAll(first.PrewarmAsync(1, CancellationToken.None),
            second.PrewarmAsync(1, CancellationToken.None));
        var ids = Enumerable.Range(0, 128).Select(i => $"segment-{i}").ToArray();
        var progress = new MaximumProgress();
        using var scope = MultiProviderNntpClient.BeginSampledStreamHealthScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = client.CheckAllSegmentsPipelinedAsync(ids, 1, 2, progress, timeout.Token, qualifyProviders: false);
        await peerAnswered.Task.WaitAsync(timeout.Token);
        if (!hit)
        {
            Assert.False(run.IsCompleted);
            releasePrimary.SetResult();
        }
        await run;
        Assert.Equal(hit, primary.ProbeCancelled);
        Assert.Equal(ids.Length, progress.Maximum);
        Assert.Equal(129, primary.Batches.Count + peer.Batches.Count);
        Assert.Equal(0, first.PendingSelections + second.PendingSelections);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullHealthTailRetriesOnlyUnansweredIdsOnPromotedPeer(bool complete)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = -1;
        var cancelled = false;
        var backups = Enumerable.Range(0, 2).Select(index => new CoveragePipelineClient(id =>
        {
            if (index == stalled) return true;
            if (id == "bulk-3") retried.TrySetResult();
            return complete || id != "bulk-2";
        }, beforeResponse: async (id, token) =>
        {
            if (id != "bulk-1" || Interlocked.CompareExchange(ref stalled, index, -1) != -1) return;
            try { await release.Task.WaitAsync(token); }
            catch (OperationCanceledException) { cancelled = true; throw; }
        })).ToArray();
        var primary = new CoveragePipelineClient(_ => false);
        var providers = backups.Select((b, i) => CreateProvider(b, ProviderType.BackupOnly, $"peer-{i}", i)).ToArray();
        using var client = new MultiProviderNntpClient([
            CreateProvider(primary, ProviderType.Pooled, "empty", 0), .. providers], new ProviderUsageTracker());
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);
        var admission = await client.QualifyHealthCheckAsync(
            Enumerable.Range(0, 128).Select(i => $"probe-{i}").ToArray(), 4, 2, timeout.Token);
        var ids = Enumerable.Range(0, 400).Select(i => $"bulk-{i}").ToArray();
        var progress = new MaximumProgress();
        var run = client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            admission, ids, 4, 2, progress, timeout.Token);

        await retried.Task.WaitAsync(timeout.Token);
        if (!complete)
        {
            Assert.Equal(396, progress.Maximum);
            release.SetResult();
        }
        await run;
        Assert.Equal(complete, cancelled);
        Assert.Equal(ids.Length, progress.Maximum);
        Assert.Equal(8, primary.Batches.Sum(b => b.Length));
        var all = backups.SelectMany(b => b.Batches).SelectMany(b => b).Where(id => id.StartsWith("bulk-"));
        Assert.Equal(ids.Concat(ids[1..4]).Order(), all.Order());
        Assert.All(providers, p => Assert.Equal(0, p.ActiveConnections + p.PendingSelections));
    }

    [Fact]
    public async Task CancellingSampledStreamDrainsBothOutstandingStatAttempts()
    {
        var hedgeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primary = new CoveragePipelineClient(_ => true,
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var peer = new CoveragePipelineClient(_ => true, (batch, token) =>
        {
            if (batch < 128) return Task.CompletedTask;
            hedgeStarted.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var first = CreateProvider(primary, ProviderType.Pooled, "first", 0);
        var second = CreateProvider(peer, ProviderType.HealthChecksOnly, "second", 1);
        using var client = new MultiProviderNntpClient([first, second], new ProviderUsageTracker());
        await Task.WhenAll(first.PrewarmAsync(1, CancellationToken.None),
            second.PrewarmAsync(1, CancellationToken.None));
        var ids = Enumerable.Range(0, 128).Select(i => $"segment-{i}").ToArray();
        using var scope = MultiProviderNntpClient.BeginSampledStreamHealthScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = client.CheckAllSegmentsPipelinedAsync(ids, 1, 2, null, timeout.Token, qualifyProviders: false);
        await hedgeStarted.Task.WaitAsync(timeout.Token);
        await timeout.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(primary.ProbeCancelled);
        Assert.True(peer.ProbeCancelled);
        Assert.Equal(0, first.PendingSelections + second.PendingSelections);
        Assert.Equal(0, first.ActiveConnections + second.ActiveConnections);
    }

    [Fact]
    public async Task PrePrepQualificationIsReusedByFullHealthCheck()
    {
        var firstClient = new CoveragePipelineClient(_ => true);
        var secondClient = new CoveragePipelineClient(_ => true);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstClient, ProviderType.Pooled, "first", 0, maxConnections: 8),
            CreateProvider(secondClient, ProviderType.Pooled, "second", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        var progress = new MaximumProgress();

        var qualification = await multiProvider.QualifyHealthCheckAsync(
            segments.Take(128).ToArray(), depth: 8, fallbackConcurrency: 8,
            CancellationToken.None);
        await multiProvider.CheckAllSegmentsPipelinedAfterQualificationAsync(
            qualification, segments, depth: 8, fallbackConcurrency: 8,
            progress, CancellationToken.None);

        Assert.Equal(8, firstClient.Batches.First().Length);
        Assert.Single(firstClient.Batches, batch => batch.Length == 120);
        Assert.Equal(8, secondClient.Batches.First().Length);
        Assert.Single(secondClient.Batches, batch => batch.Length == 120);
        Assert.Equal(segments.Length, progress.Maximum);
    }

    [Fact]
    public async Task BulkHealthQualificationAcceptsComplementaryProviderCoverage()
    {
        static int SegmentNumber(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length));

        var evenClient = new CoveragePipelineClient(
            segmentId => SegmentNumber(segmentId) % 2 == 0);
        var oddClient = new CoveragePipelineClient(
            segmentId => SegmentNumber(segmentId) % 2 != 0);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(evenClient, ProviderType.Pooled, "even", 0, maxConnections: 8),
            CreateProvider(oddClient, ProviderType.Pooled, "odd", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        var progress = new MaximumProgress();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 8,
                progress, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(8, evenClient.Batches.First().Length);
        Assert.Single(evenClient.Batches, batch => batch.Length == 120);
        Assert.Equal(8, oddClient.Batches.First().Length);
        Assert.Single(oddClient.Batches, batch => batch.Length == 120);
        Assert.Equal(segments.Length, progress.Maximum);
    }

    [Fact]
    public async Task BulkHealthWithoutQualificationAdmitsProvidersThatBecomeLiveDuringTheRun()
    {
        var firstStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClient = new CoveragePipelineClient(
            _ => true,
            async (_, cancellationToken) =>
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
            });
        var secondClient = new CoveragePipelineClient(
            _ => true,
            (_, _) =>
            {
                secondStarted.TrySetResult();
                return Task.CompletedTask;
            });
        var firstPool = new ConnectionPool<INntpClient>(
            1, _ => ValueTask.FromResult<INntpClient>(firstClient));
        var secondPool = new ConnectionPool<INntpClient>(
            1, _ => ValueTask.FromResult<INntpClient>(secondClient));
        using var first = CreateProvider(firstPool, ProviderType.Pooled, "first", 0);
        using var second = CreateProvider(secondPool, ProviderType.HealthChecksOnly, "second", 1);
        using var multiProvider = new MultiProviderNntpClient(
            [first, second], new ProviderUsageTracker());
        using var wrapped = new WrappingNntpClient(multiProvider);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        var progress = new MaximumProgress();

        await first.PrewarmAsync(1, CancellationToken.None);
        var check = wrapped.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 2, progress, CancellationToken.None,
            qualifyProviders: false);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.False(secondStarted.Task.IsCompleted);

            await second.PrewarmAsync(1, CancellationToken.None);
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            releaseFirst.TrySetResult();
        }

        await check.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.DoesNotContain(firstClient.Batches, batch => batch.Length == 32);
        Assert.DoesNotContain(secondClient.Batches, batch => batch.Length == 32);
        Assert.NotEmpty(firstClient.Batches);
        Assert.NotEmpty(secondClient.Batches);
        Assert.Equal(segments.Length, progress.Maximum);
    }

    [Fact]
    public async Task BulkHealthZeroCoverageFailsAfterQualificationWithoutFullSweep()
    {
        var firstMissing = new CoveragePipelineClient(_ => false);
        var secondMissing = new CoveragePipelineClient(_ => false);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstMissing, ProviderType.Pooled, "missing-1", 0, maxConnections: 8),
            CreateProvider(secondMissing, ProviderType.Pooled, "missing-2", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await Assert.ThrowsAsync<NzbWebDAV.Exceptions.UsenetHealthQualificationException>(() =>
            multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 8,
                progress: null, CancellationToken.None));

        Assert.Single(firstMissing.Batches);
        Assert.Single(secondMissing.Batches);
        Assert.Equal(8, firstMissing.Batches.Single().Length);
        Assert.Equal(8, secondMissing.Batches.Single().Length);
    }

    [Fact]
    public async Task BulkHealthPartialCoverageFailsAfterQualificationWithoutFullSweep()
    {
        static bool SparseCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 16 == 0;

        var firstPartial = new CoveragePipelineClient(SparseCoverage);
        var secondPartial = new CoveragePipelineClient(SparseCoverage);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstPartial, ProviderType.Pooled, "partial-1", 0, maxConnections: 8),
            CreateProvider(secondPartial, ProviderType.Pooled, "partial-2", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        var exception = await Assert.ThrowsAsync<
            NzbWebDAV.Exceptions.UsenetHealthQualificationException>(() =>
            multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 8,
                progress: null, CancellationToken.None));

        Assert.Equal(8, exception.SampleSize);
        Assert.InRange(exception.AggregateCoverage, 1, 7);
        Assert.Single(firstPartial.Batches);
        Assert.Single(secondPartial.Batches);
        Assert.Equal(8, firstPartial.Batches.Single().Length);
        Assert.Equal(8, secondPartial.Batches.Single().Length);
    }

    [Fact]
    public async Task BulkHealthPartialPrimaryCoverageStillChecksCompleteBackupOnlyCoverage()
    {
        static bool SparseCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 16 == 0;

        var firstPartial = new CoveragePipelineClient(SparseCoverage);
        var secondPartial = new CoveragePipelineClient(SparseCoverage);
        var rescue = new CoveragePipelineClient(_ => true);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstPartial, ProviderType.Pooled, "partial-1", 0, maxConnections: 8),
            CreateProvider(secondPartial, ProviderType.Pooled, "partial-2", 1, maxConnections: 8),
            CreateProvider(rescue, ProviderType.BackupOnly, "rescue", 2, maxConnections: 1),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 8,
                progress: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(rescue.Batches.First());
        Assert.DoesNotContain(rescue.Batches.Take(2).SelectMany(batch => batch), SparseCoverage);
        Assert.Contains(rescue.Batches, batch => batch.Length > 100 && batch.Length < 128);
        Assert.Contains(rescue.Batches, batch => batch.Length > 128);
    }

    [Fact]
    public async Task BulkHealthZeroPrimaryCoverageStillChecksBackupOnlyCoverage()
    {
        var firstMissing = new CoveragePipelineClient(_ => false);
        var secondMissing = new CoveragePipelineClient(_ => false);
        var rescue = new CoveragePipelineClient(_ => true);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstMissing, ProviderType.Pooled, "missing-1", 0, maxConnections: 8),
            CreateProvider(secondMissing, ProviderType.Pooled, "missing-2", 1, maxConnections: 8),
            CreateProvider(rescue, ProviderType.BackupOnly, "rescue", 2, maxConnections: 1),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 8,
                progress: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Single(rescue.Batches.First());
        Assert.Equal(7, rescue.Batches.ElementAt(1).Length);
        Assert.Contains(rescue.Batches, batch => batch.Length == 120);
    }

    [Fact]
    public async Task BulkPlanDoesNotAssignPrimaryLanesToPreferredProviderThatWentCold()
    {
        static bool PartialCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 4 != 0;

        var coldFactoryCalls = 0;
        var coldTransport = new CoveragePipelineClient(PartialCoverage);
        var coldPool = new ConnectionPool<INntpClient>(
            50,
            async cancellationToken =>
            {
                if (Interlocked.Increment(ref coldFactoryCalls) > 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return coldTransport;
            });
        var cold = CreateProvider(coldPool, ProviderType.Pooled, "cold", 0);

        var releaseReadyProbe = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var readyTransport = new CoveragePipelineClient(
            _ => true,
            (batch, cancellationToken) => batch == 1
                ? releaseReadyProbe.Task.WaitAsync(cancellationToken)
                : Task.CompletedTask);
        var readyPool = new ConnectionPool<INntpClient>(
            4, _ => ValueTask.FromResult<INntpClient>(readyTransport));
        await readyPool.PrewarmAsync(4);
        var ready = CreateProvider(readyPool, ProviderType.Pooled, "ready", 1);
        using var client = new MultiProviderNntpClient(
            [cold, ready],
            new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(50),
            providerOperationTimeout: TimeSpan.FromSeconds(1));
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        var check = client.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 4,
            progress: null, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (cold.IdleConnections == 0)
            await Task.Delay(10, timeout.Token);

        cold.CloseIdleConnections();
        Assert.Equal(0, cold.LiveConnections);
        releaseReadyProbe.TrySetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, Volatile.Read(ref coldFactoryCalls));
        Assert.Single(coldTransport.Batches);
        Assert.True(readyTransport.Batches.Count > 1);
    }

    [Fact]
    public async Task BulkHealthStartsAfterJoinWindowWithoutWaitingForLateCoverage()
    {
        var releaseLateProbe = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var lateProbeCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var bulkStartedTooSoon = 0;
        var firstClient = new CoveragePipelineClient(
            _ => true,
            (batch, _) =>
            {
                if (batch > 1 && !lateProbeCompleted.Task.IsCompleted)
                    Volatile.Write(ref bulkStartedTooSoon, 1);
                return Task.CompletedTask;
            });
        var lateClient = new CoveragePipelineClient(
            _ => true,
            async (batch, cancellationToken) =>
            {
                if (batch != 1) return;
                await releaseLateProbe.Task.WaitAsync(cancellationToken);
                lateProbeCompleted.TrySetResult();
            });
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstClient, ProviderType.Pooled, "first", 0, maxConnections: 2),
            CreateProvider(lateClient, ProviderType.Pooled, "late", 1, maxConnections: 6),
        ], new ProviderUsageTracker(), applicationConnectionLimit: 8);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 8, progress: null, CancellationToken.None);

        Assert.False(lateProbeCompleted.Task.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref bulkStartedTooSoon));

        releaseLateProbe.TrySetResult();
        await lateProbeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task BulkHealthRestoresReclaimedProviderOnlyToPersistentReadyTarget()
    {
        var bulkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBulk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var missingClient = new CoveragePipelineClient(_ => false);
        var completeClient = new CoveragePipelineClient(
            _ => true,
            async (batch, cancellationToken) =>
            {
                if (batch <= 8) return; // Wave 1 (4 lanes) + Wave 2 (4 lanes) qualification
                bulkStarted.TrySetResult();
                await releaseBulk.Task.WaitAsync(cancellationToken);
            });
        using var missing = CreateProvider(
            missingClient, ProviderType.HealthChecksOnly, "missing", 0, maxConnections: 8,
            minimumIdleConnections: 5);
        using var complete = CreateProvider(
            completeClient, ProviderType.HealthChecksOnly, "complete", 1, maxConnections: 8);
        using var multiProvider = new MultiProviderNntpClient(
            [missing, complete], new ProviderUsageTracker(), applicationConnectionLimit: 12);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await missing.PrewarmAsync(8, CancellationToken.None);
        await complete.PrewarmAsync(4, CancellationToken.None);
        var check = multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 16, progress: null, CancellationToken.None);

        await bulkStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(4, missing.LiveConnections);
        Assert.Equal(4, missing.IdleConnections);

        releaseBulk.TrySetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(1));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (missing.LiveConnections < 5)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(5, missing.IdleConnections);
    }

    [Fact]
    public async Task ConfirmedZeroCoverageQuiescesWarmupWithoutNeedingSocketReclamation()
    {
        var blockedCreationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var missingClient = new CoveragePipelineClient(_ => false);
        var creationAttempt = 0;
        var missingPool = new ConnectionPool<INntpClient>(
            maxConnections: 8,
            async cancellationToken =>
            {
                if (Interlocked.Increment(ref creationAttempt) == 1)
                    return missingClient;

                blockedCreationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return missingClient;
            });
        using var missing = CreateProvider(
            missingPool, ProviderType.HealthChecksOnly, "missing", priority: 0);
        using var complete = CreateProvider(
            new CoveragePipelineClient(_ => true),
            ProviderType.HealthChecksOnly,
            "complete",
            priority: 1,
            maxConnections: 8);
        using var multiProvider = new MultiProviderNntpClient(
            [missing, complete],
            new ProviderUsageTracker(),
            applicationConnectionLimit: 16);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await missing.PrewarmAsync(1, CancellationToken.None);
        await complete.PrewarmAsync(1, CancellationToken.None);
        var missingWarmup = missing.PrewarmAsync(8, CancellationToken.None);
        await blockedCreationStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments,
            depth: 8,
            fallbackConcurrency: 16,
            progress: null,
            CancellationToken.None);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => missingWarmup);
        Assert.Equal(1, missing.LiveConnections);
    }

    [Fact]
    public async Task BulkHealthSummaryIncludesUnprobedBackupThatRescuesAMiss()
    {
        static bool PrimaryCoverage(string segmentId) => segmentId != "segment-318";

        var firstPrimary = new CoveragePipelineClient(PrimaryCoverage);
        var secondPrimary = new CoveragePipelineClient(PrimaryCoverage);
        var backup = new CoveragePipelineClient(_ => true);
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstPrimary, ProviderType.Pooled, "primary-1", 0, maxConnections: 8),
            CreateProvider(secondPrimary, ProviderType.Pooled, "primary-2", 1, maxConnections: 8),
            CreateProvider(backup, ProviderType.BackupOnly, "rescue", 2, maxConnections: 1),
        ], tracker);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        using (tracker.BeginScope(queueId))
            await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 12, progress: null, CancellationToken.None);

        var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(tracker.SnapshotHealthCheck(queueId));
        var rescue = Assert.Single(snapshot.Providers, provider => provider.Host == "rescue");
        Assert.Equal(segments.Length, snapshot.FoundArticles);
        Assert.Equal(0, snapshot.MissingArticles);
        Assert.False(rescue.Preferred);
        Assert.Equal(0, rescue.ProbeReceived);
        Assert.Equal(1, rescue.Attempted);
        Assert.Equal(1, rescue.Found);
        Assert.Equal(0, rescue.Missing);
    }

    [Fact]
    public async Task BulkHealthKeepsFourGlobalSlotsAvailableForBackupOnlyRecovery()
    {
        static bool PrimaryCoverage(string segmentId) => segmentId != "segment-318";

        var budget = new ConnectionLifetimeBudget(12, 12);
        var firstPrimaryClient = new CoveragePipelineClient(PrimaryCoverage);
        var secondPrimaryClient = new CoveragePipelineClient(PrimaryCoverage);
        var backupClient = new CoveragePipelineClient(_ => true);
        using var firstPrimary = CreateProvider(
            firstPrimaryClient, ProviderType.Pooled, "primary-1", 0,
            maxConnections: 8, connectionBudget: budget);
        using var secondPrimary = CreateProvider(
            secondPrimaryClient, ProviderType.Pooled, "primary-2", 1,
            maxConnections: 4, connectionBudget: budget);
        using var backup = CreateProvider(
            backupClient, ProviderType.BackupOnly, "rescue", 2,
            maxConnections: 4, connectionBudget: budget);
        using var multiProvider = new MultiProviderNntpClient(
            [firstPrimary, secondPrimary, backup],
            new ProviderUsageTracker(),
            applicationConnectionLimit: 12,
            connectionBudget: budget);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await firstPrimary.PrewarmAsync(8, CancellationToken.None);
        await secondPrimary.PrewarmAsync(4, CancellationToken.None);
        await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 12,
                progress: null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains(
            backupClient.Batches.SelectMany(batch => batch),
            segment => segment == "segment-318");
        Assert.Equal(0, backup.LiveConnections);
        Assert.Equal(8, budget.ReservedConnections);
    }

    [Fact]
    public async Task BulkHealthQualificationDoesNotWaitForStalledProbe()
    {
        var stalledClient = new CoveragePipelineClient(
            _ => true,
            (batch, cancellationToken) => batch == 1
                ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                : Task.CompletedTask);
        var completeClient = new CoveragePipelineClient(_ => true);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(stalledClient, ProviderType.Pooled, "stalled", 0, maxConnections: 8),
            CreateProvider(completeClient, ProviderType.Pooled, "complete", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        using var requestCts = new CancellationTokenSource();
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        var timer = System.Diagnostics.Stopwatch.StartNew();
        await multiProvider.CheckAllSegmentsPipelinedAsync(
                segments, depth: 8, fallbackConcurrency: 12, progress: null, requestCts.Token)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(stalledClient.ProbeCancelled);
        Assert.True(completeClient.Batches.Count > 1);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1.5));
        await requestCts.CancelAsync();
        await stalledClient.ProbeCancellation.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task BulkHealthQualificationIgnoresWarmValidationLimit()
    {
        var lanes = new LaneCoordinator(2);
        var firstClient = new CoordinatedPipelineClient(lanes);
        var secondClient = new CoordinatedPipelineClient(lanes);
        var warmValidation = new WarmValidationCoordinator(() => 1);
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstClient, ProviderType.Pooled, "first", 0),
            CreateProvider(secondClient, ProviderType.Pooled, "second", 1),
        ], new ProviderUsageTracker(), validationCoordinator: warmValidation);
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();
        using var timeout = new CancellationTokenSource(LaneArrivalTimeout);

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 2,
            progress: null, timeout.Token);

        Assert.NotEmpty(firstClient.Batches);
        Assert.NotEmpty(secondClient.Batches);
    }

    [Fact]
    public async Task BulkHealthRecoversPrepTrippedProviderWithControlledStatProbe()
    {
        var recoveredClient = new CoveragePipelineClient(_ => true);
        var healthyClient = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(20, cancellationToken));
        var breaker = new ProviderCircuitBreaker("prep-tripped");
        breaker.RecordFailure();
        breaker.RecordFailure();
        breaker.RecordFailure();
        var recoveredProvider = CreateProvider(
            recoveredClient, ProviderType.Pooled, "prep-tripped", 0,
            maxConnections: 8, circuitBreaker: breaker);
        using var multiProvider = new MultiProviderNntpClient([
            recoveredProvider,
            CreateProvider(healthyClient, ProviderType.Pooled, "healthy", 1, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 8, progress: null, CancellationToken.None);

        Assert.False(recoveredProvider.IsTripped);
        Assert.True(recoveredClient.Batches.Count > 1);
    }

    [Fact]
    public async Task EconomicallyUsefulSeventyFivePercentProvidersJoinBulkHealth()
    {
        static bool FarmCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 4 != 0;

        var firstFarm = new CoveragePipelineClient(FarmCoverage);
        var secondFarm = new CoveragePipelineClient(FarmCoverage);
        var complete = new CoveragePipelineClient(
            _ => true,
            (_, cancellationToken) => Task.Delay(20, cancellationToken));
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(firstFarm, ProviderType.HealthChecksOnly, "farm-1", 0, maxConnections: 8),
            CreateProvider(secondFarm, ProviderType.HealthChecksOnly, "farm-2", 1, maxConnections: 8),
            CreateProvider(complete, ProviderType.Pooled, "complete", 2, maxConnections: 8),
        ], new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 320).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 12, progress: null, CancellationToken.None);

        Assert.True(firstFarm.Batches.Count > 1);
        Assert.True(secondFarm.Batches.Count > 1);

        // After qualification (Wave 1 + Wave 2), partial peers receive disjoint
        // primary work. A miss on one goes directly to the complete provider
        // rather than repeating through the other account with identical coverage.
        var firstFarmBulkSegments = firstFarm.Batches.Skip(2).SelectMany(x => x).ToHashSet();
        var secondFarmBulkSegments = secondFarm.Batches.Skip(2).SelectMany(x => x).ToHashSet();
        Assert.Empty(firstFarmBulkSegments.Intersect(secondFarmBulkSegments));
    }

    [Fact]
    public async Task BulkHealthSpreadsPartialMissesAcrossCompleteFallbackProviders()
    {
        static bool PartialCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 2 != 0;

        var partial = new CoveragePipelineClient(PartialCoverage);
        static Task HoldCompleteBatch(int batch, CancellationToken cancellationToken) =>
            batch > 1
                ? Task.Delay(20, cancellationToken)
                : Task.CompletedTask;
        var completeClients = Enumerable.Range(0, 3)
            .Select(_ => new CoveragePipelineClient(_ => true, HoldCompleteBatch))
            .ToArray();
        using var multiProvider = new MultiProviderNntpClient([
            CreateProvider(partial, ProviderType.HealthChecksOnly, "partial", 0,
                maxConnections: 8),
            .. completeClients.Select((client, index) =>
                CreateProvider(client, ProviderType.Pooled, $"complete-{index}", index + 1,
                    maxConnections: 4)),
        ], new ProviderUsageTracker(), applicationConnectionLimit: 20);
        var segments = Enumerable.Range(0, 640).Select(x => $"segment-{x}").ToArray();

        await multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: 20,
            progress: null, CancellationToken.None);

        var partialMisses = partial.Batches
            .Skip(1) // qualification probe
            .SelectMany(batch => batch)
            .Where(segment => !PartialCoverage(segment))
            .ToHashSet();
        Assert.NotEmpty(partialMisses);

        var fallbackCounts = completeClients
            .Select(client => client.Batches
                .Skip(1) // qualification probe
                .SelectMany(batch => batch)
                .Count(partialMisses.Contains))
            .ToArray();
        Assert.All(fallbackCounts, count => Assert.True(count > 0));
    }

    [Fact]
    public async Task BulkHealthBoundsPendingPoolGrowthPerProvider()
    {
        const int lanes = 16;
        static bool PartialCoverage(string segmentId) =>
            int.Parse(segmentId.AsSpan("segment-".Length)) % 4 != 0;
        var releaseBulk = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allBulkLanesStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var activeBulkLanes = 0;
        async Task HoldBulkLane(int batch, CancellationToken cancellationToken)
        {
            if (batch <= 2) return; // Wave 1 + Wave 2 qualification probes
            if (Interlocked.Increment(ref activeBulkLanes) == lanes)
                allBulkLanesStarted.TrySetResult();
            try
            {
                await releaseBulk.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref activeBulkLanes);
            }
        }

        var transport = new CoveragePipelineClient(
            PartialCoverage,
            HoldBulkLane);
        var peerTransport = new CoveragePipelineClient(
            _ => true,
            HoldBulkLane);
        var pool = new ConnectionPool<INntpClient>(
            maxConnections: 50,
            async cancellationToken =>
            {
                await Task.Delay(75, cancellationToken);
                return transport;
            });
        var provider = CreateProvider(
            pool, ProviderType.Pooled, "bounded-growth", priority: 0);
        var peer = CreateProvider(
            peerTransport, ProviderType.Pooled, "bounded-growth-peer", priority: 1,
            maxConnections: 1);
        await provider.PrewarmAsync(1, CancellationToken.None);
        await peer.PrewarmAsync(1, CancellationToken.None);
        using var multiProvider = new MultiProviderNntpClient(
            [provider, peer],
            new ProviderUsageTracker());
        var segments = Enumerable.Range(0, 640).Select(x => $"segment-{x}").ToArray();
        var peakPendingAcquisitions = 0;

        var run = multiProvider.CheckAllSegmentsPipelinedAsync(
            segments, depth: 8, fallbackConcurrency: lanes,
            progress: null, CancellationToken.None);
        using var samplerCts = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            try
            {
                while (!samplerCts.IsCancellationRequested)
                {
                    UpdateMaximum(ref peakPendingAcquisitions, provider.PendingAcquisitions);
                    await Task.Delay(2, samplerCts.Token);
                }
            }
            catch (OperationCanceledException) when (samplerCts.IsCancellationRequested)
            {
            }
        });

        try
        {
            await allBulkLanesStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseBulk.TrySetResult();
        }

        await run.WaitAsync(TimeSpan.FromSeconds(10));
        await samplerCts.CancelAsync();
        await sampler;

        // Four speculative growth lanes are allowed. A connection can become
        // live just before its pending counter is cleared, so tolerate that
        // single transition without allowing an unbounded waiter burst.
        Assert.InRange(peakPendingAcquisitions, 1, 5);
    }

    [Fact]
    public async Task HealthAndBodyPipelineDepthOverridesAreIndependent()
    {
        var transport = new RecordingPipelineClient([true, true]);
        using var client = new MultiProviderNntpClient([
            CreateProvider(transport, ProviderType.Pooled, "provider", 0,
                pipeliningDepth: 48, healthPipeliningDepth: 64),
        ], new ProviderUsageTracker());

        _ = await CollectAsync(client.StatsPipelinedAsync(["a", "b"], 8, CancellationToken.None));
        await foreach (var body in client.DecodedBodiesPipelinedAsync(["a", "b"], 8, CancellationToken.None))
            if (body.Stream is not null) await body.Stream.DisposeAsync();

        Assert.Equal(64, transport.StatDepths.Single());
        Assert.Equal(48, transport.BodyDepths.Single());
    }

    private static MultiProviderNntpClient CreateClient(params RecordingPipelineClient[] clients)
    {
        var providers = clients
            .Select((client, index) => CreateProvider(
                client, ProviderType.Pooled, $"provider-{index}", index))
            .ToList();
        return new MultiProviderNntpClient(providers, new ProviderUsageTracker());
    }

    private static MultiConnectionNntpClient CreateProvider(
        INntpClient client, ProviderType type, string host, int priority, int maxConnections = 1,
        int? pipeliningDepth = null, int? healthPipeliningDepth = null,
        ProviderCircuitBreaker? circuitBreaker = null,
        ConnectionLifetimeBudget? connectionBudget = null,
        int minimumIdleConnections = 0)
    {
        var pool = new ConnectionPool<INntpClient>(
            maxConnections,
            _ => ValueTask.FromResult(client),
            minimumIdleConnections: minimumIdleConnections,
            connectionBudget: connectionBudget,
            useRecoveryCapacity: type == ProviderType.BackupOnly);
        return new MultiConnectionNntpClient(
            pool,
            type,
            circuitBreaker ?? new ProviderCircuitBreaker(host),
            host,
            byteLimit: null,
            bytesUsedOffset: 0,
            priority,
            prepOnly: false,
            prepSpreadEnabled: true,
            pipeliningDepth: pipeliningDepth,
            healthPipeliningDepth: healthPipeliningDepth);
    }

    private static MultiConnectionNntpClient CreateProvider(
        ConnectionPool<INntpClient> pool,
        ProviderType type,
        string host,
        int priority) =>
        new(
            pool,
            type,
            new ProviderCircuitBreaker(host),
            host,
            byteLimit: null,
            bytesUsedOffset: 0,
            priority,
            prepOnly: false,
            prepSpreadEnabled: true);

    private static async Task<List<PipelinedStatResult>> CollectAsync(
        IAsyncEnumerable<PipelinedStatResult> source)
    {
        var results = new List<PipelinedStatResult>();
        await foreach (var result in source) results.Add(result);
        return results;
    }

    private static void UpdateMaximum(ref int maximum, int value)
    {
        var observed = Volatile.Read(ref maximum);
        while (value > observed)
        {
            var previous = Interlocked.CompareExchange(ref maximum, value, observed);
            if (previous == observed) return;
            observed = previous;
        }
    }

    private static async Task DisposeBodiesAsync(IAsyncEnumerable<PipelinedBodyResult> source)
    {
        await foreach (var result in source)
            if (result.Stream is not null)
                await result.Stream.DisposeAsync();
    }

    private static void RecordPrepFallback(ProviderUsageTracker tracker) =>
        tracker.RecordPrepStats(new PrepUsageSnapshot(
            FileCount: 1,
            Connections: 1,
            QueueWaitMs: 0,
            FirstSegmentsMs: 1,
            Par2Ms: 0,
            RarMs: 0,
            ProcessorsMs: 0,
            LazyRarMounted: false,
            FirstSegmentFallbacks: 1,
            Providers: [],
            LastStage: "first-segments"));

    private sealed class RecordingPipelineClient(
        IReadOnlyList<bool> results,
        bool failAfterResults = false,
        int? failBodyAfterResults = null,
        bool stallAfterResults = false,
        bool transportStallAfterResults = false,
        IReadOnlySet<string>? missingBodies = null) : NntpClient
    {
        public List<string[]> Batches { get; } = [];
        public List<string[]> BodyBatches { get; } = [];
        public List<int> StatDepths { get; } = [];
        public List<int> BodyDepths { get; } = [];
        public int SequentialStatCalls { get; private set; }
        public int BodyCalls { get; private set; }

        public override Task<UsenetStatResponse> StatAsync(
            SegmentId segmentId, CancellationToken cancellationToken)
        {
            SequentialStatCalls++;
            return Task.FromResult(new UsenetStatResponse
            {
                ResponseCode = (int)UsenetResponseType.ArticleExists,
                ResponseMessage = "223 article exists",
                ArticleExists = true,
            });
        }

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Batches.Add(segmentIds.ToArray());
            StatDepths.Add(depth);
            for (var i = 0; i < results.Count; i++)
            {
                yield return new PipelinedStatResult
                {
                    SegmentId = segmentIds[i],
                    Exists = results[i],
                };
                await Task.Yield();
            }

            if (stallAfterResults)
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            if (transportStallAfterResults)
                throw new UsenetPipelinedStatStalledException(
                    "Simulated transport stall.",
                    results.Count);

            if (failAfterResults)
                throw new IOException("Simulated batch failure.");
        }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            BodyBatches.Add(segmentIds.ToArray());
            BodyDepths.Add(depth);
            for (var index = 0; index < segmentIds.Count; index++)
            {
                if (index == failBodyAfterResults)
                    throw new IOException("Simulated BODY batch failure.");

                var missing = missingBodies?.Contains(segmentIds[index]) == true;
                yield return new PipelinedBodyResult
                {
                    SegmentId = segmentIds[index],
                    Found = !missing,
                    Stream = missing ? null : new YencStream(new MemoryStream()),
                };
                await Task.Yield();
            }
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
        {
            BodyCalls++;
            if (missingBodies?.Contains((string)segmentId) == true)
                throw new UsenetArticleNotFoundException((string)segmentId);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId,
                ResponseCode = (int)UsenetResponseType.ArticleRetrievedBodyFollows,
                ResponseMessage = "222 body follows",
                Stream = new YencStream(new MemoryStream()),
            });
        }
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
        {
            var response = DecodedBodyAsync(segmentId, cancellationToken);
            callback?.Invoke(ArticleBodyResult.Retrieved);
            return response;
        }
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose()
        {
        }
    }

    private sealed class LaneCoordinator(int target)
    {
        private readonly TaskCompletionSource _ready =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public async Task ArriveAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _started) == target) _ready.TrySetResult();
            await _ready.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class CoordinatedPipelineClient(LaneCoordinator coordinator) : NntpClient
    {
        public List<string[]> Batches { get; } = [];

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Batches.Add(segmentIds.ToArray());
            await coordinator.ArriveAsync(cancellationToken);
            foreach (var segmentId in segmentIds)
                yield return new PipelinedStatResult { SegmentId = segmentId, Exists = true };
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose()
        {
        }
    }

    private sealed class CoveragePipelineClient(
        Func<string, bool> exists,
        Func<int, CancellationToken, Task>? beforeBatch = null,
        Func<int, int, Exception?>? responseFailure = null,
        TimeSpan responseDelay = default,
        Func<string, CancellationToken, Task>? beforeResponse = null) : NntpClient
    {
        private int _batchCount;
        private int _sequentialStatCalls;

        public ConcurrentQueue<string[]> Batches { get; } = [];
        public ConcurrentQueue<(int Call, string[] Segments)> CallBatches { get; } = [];
        public int SequentialStatCalls => Volatile.Read(ref _sequentialStatCalls);
        public bool ProbeCancelled { get; private set; }
        public TaskCompletionSource ProbeCancellation { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var batch = Interlocked.Increment(ref _batchCount);
            var copiedSegments = segmentIds.ToArray();
            Batches.Enqueue(copiedSegments);
            CallBatches.Enqueue((batch, copiedSegments));
            try
            {
                if (beforeBatch is not null) await beforeBatch(batch, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ProbeCancelled = true;
                ProbeCancellation.TrySetResult();
                throw;
            }

            for (var received = 0; received < segmentIds.Count; received++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (responseFailure?.Invoke(batch, received) is { } exception)
                    throw exception;
                if (responseDelay > TimeSpan.Zero) await Task.Delay(responseDelay, cancellationToken);
                var segmentId = segmentIds[received];
                if (beforeResponse is not null) await beforeResponse(segmentId, cancellationToken);
                yield return new PipelinedStatResult { SegmentId = segmentId, Exists = exists(segmentId) };
                await Task.Yield();
            }
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sequentialStatCalls);
            var found = exists((string)segmentId);
            return Task.FromResult(new UsenetStatResponse
            {
                ResponseCode = found
                    ? (int)UsenetResponseType.ArticleExists
                    : (int)UsenetResponseType.NoArticleWithThatMessageId,
                ResponseMessage = found ? "223 article exists" : "430 no such article",
                ArticleExists = found,
            });
        }
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose()
        {
        }
    }

    private sealed class MaximumProgress : IProgress<int>
    {
        private int _maximum;
        public int Maximum => Volatile.Read(ref _maximum);

        public void Report(int value)
        {
            var observed = Volatile.Read(ref _maximum);
            while (value > observed)
            {
                var previous = Interlocked.CompareExchange(ref _maximum, value, observed);
                if (previous == observed) return;
                observed = previous;
            }
        }
    }
}
