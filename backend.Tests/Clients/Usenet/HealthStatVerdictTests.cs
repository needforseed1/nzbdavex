using System.Runtime.CompilerServices;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

/// <summary>
/// Three-state STAT verdicts: found / confirmed missing / indeterminate.
/// A segment is confirmed missing only when every eligible provider answered
/// "missing"; a silent provider (timed out, quarantined, gate-busy backup)
/// makes the verdict indeterminate, resolved by the coordinated recovery pass
/// or reported as unverifiable — never as a missing article.
/// </summary>
public class HealthStatVerdictTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("Found")]
    [InlineData("Missing")]
    [InlineData("Stall")]
    public async Task SingleBackgroundLaneRecoversTrippedProviderBeforeDeciding(string recoveryAnswer)
    {
        var answer = Enum.Parse<StatAnswer>(recoveryAnswer);
        var recovering = new VerdictStatClient((_, _) => answer, resultDelay: TimeSpan.FromMilliseconds(10));
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing,
            sequentialScript: (_, _) => StatAnswer.Missing);
        var breaker = new ProviderCircuitBreaker("recovering");
        for (var i = 0; i < 3; i++) breaker.RecordFailure();
        using var client = CreateClient([
            Provider(recovering, "recovering", breaker: breaker),
            Provider(missing, "missing"),
        ]);
        using var budget = new BackgroundHealthBudget(1).Enter();
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        var check = client.CheckAllSegmentsPipelinedAsync(
            ["s1", "s2"], depth: 2, fallbackConcurrency: 1, null,
            CancellationToken.None, qualifyProviders: false).WaitAsync(TestTimeout);
        if (answer == StatAnswer.Found)
            await check;
        else if (answer == StatAnswer.Missing)
            await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => check);
        else
        {
            var error = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() => check);
            Assert.Contains("recovering", error.UnavailableProviders);
            Assert.Equal(["s1", "s2"], error.SegmentIds.Order());
        }

        Assert.True(recovering.Calls > 0);
        Assert.Equal(0, missing.SequentialCalls);
        var recovered = Assert.Single(capture.Snapshot(), provider => provider.Host == "recovering");
        Assert.Equal(2, recovered.Attempted);
        Assert.Equal(answer == StatAnswer.Stall ? 0 : 2, recovered.Received);
        Assert.Equal(answer == StatAnswer.Found ? 2 : 0, recovered.Found);
        Assert.Equal(answer == StatAnswer.Missing ? 2 : 0, recovered.Missing);
        Assert.Equal(answer == StatAnswer.Stall ? 1 : 0, recovered.Failures);
        Assert.True(recovered.WorkMs > 0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task ColdBackupRecoveryIsCapturedOnceWithOrWithoutABulkPlan(int lanes)
    {
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        var primary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var scope = tracker.BeginScope(queueId);
        using var client = CreateClient([
            Provider(primary, "primary"),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 1),
        ], usageTracker: tracker);
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();
        var segments = Enumerable.Range(0, 128).Select(index => $"s{index}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(segments, 16, lanes, null,
            CancellationToken.None, qualifyProviders: false).WaitAsync(TestTimeout);

        var recovered = Assert.Single(capture.Snapshot(), provider => provider.Host == "backup");
        Assert.Equal(segments.Length, recovered.Attempted);
        Assert.Equal(segments.Length, recovered.Received);
        Assert.Equal(segments.Length, recovered.Found);
        Assert.Equal(0, recovered.Missing);
        Assert.Equal(0, recovered.Failures);
        Assert.Equal(1, backup.Calls);
        if (lanes > 1)
        {
            var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(tracker.SnapshotHealthCheck(queueId));
            var bulk = Assert.Single(snapshot.Providers, provider => provider.ProviderId == "backup");
            Assert.Equal(recovered.Found, bulk.Found);
            Assert.Equal(1, bulk.Batches);
        }
    }

    [Fact]
    public async Task CancellingRecoveryPreservesPartialResponsesWithoutCountingAFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var primary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((id, _) =>
        {
            if (id == "s1") return StatAnswer.Found;
            cancellation.Cancel();
            return StatAnswer.Stall;
        });
        using var client = CreateClient([
            Provider(primary, "primary"),
            Provider(backup, "backup", ProviderType.BackupOnly),
        ]);
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CheckAllSegmentsPipelinedAsync(["s1", "s2"], 2, 1, null,
                cancellation.Token, qualifyProviders: false).WaitAsync(TestTimeout));

        var recovered = Assert.Single(capture.Snapshot(), provider => provider.Host == "backup");
        Assert.Equal(2, recovered.Attempted);
        Assert.Equal(1, recovered.Received);
        Assert.Equal(1, recovered.Found);
        Assert.Equal(0, recovered.Missing);
        Assert.Equal(0, recovered.Failures);
    }

    [Fact]
    public async Task MidChainProviderTimeoutWithLaterMissIsUnverifiableNotMissing()
    {
        var stalling = new VerdictStatClient((_, _) => StatAnswer.Stall);
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient(
            [Provider(stalling, "stalling"), Provider(missing, "missing")]);

        var exception = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    ["s1", "s2"], depth: 2, fallbackConcurrency: 2, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Contains("stalling", exception.UnavailableProviders);
    }

    [Fact]
    public async Task AllEligibleProvidersAnsweringMissingConfirmsMissing()
    {
        var first = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var second = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient(
            [Provider(first, "first"), Provider(second, "second")]);

        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    ["s1", "s2"], depth: 2, fallbackConcurrency: 2, null, CancellationToken.None)
                .WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task TimedOutProviderRecoveringInCoordinatorCompletesTheRun()
    {
        // The flaky provider stalls during lane work but answers when the
        // coordinated recovery pass consults it — and it finds the articles the
        // other provider missed. The run must complete without any exception.
        var flaky = new VerdictStatClient(
            (_, call) => call <= 2 ? StatAnswer.Stall : StatAnswer.Found);
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient(
            [Provider(flaky, "flaky"), Provider(missing, "missing")]);

        await client.CheckAllSegmentsPipelinedAsync(
                ["s1", "s2"], depth: 2, fallbackConcurrency: 2, null, CancellationToken.None)
            .WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task UnrecoverableProviderYieldsUnverifiableWithProviderAttribution()
    {
        var dead = new VerdictStatClient((_, _) => StatAnswer.Stall);
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient(
            [Provider(dead, "dead"), Provider(missing, "missing")]);

        var exception = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    ["s1", "s2"], depth: 2, fallbackConcurrency: 2, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(["s1", "s2"], exception.SegmentIds.OrderBy(x => x));
        Assert.Contains("dead", exception.UnavailableProviders);
    }

    [Fact]
    public async Task CallerCancellationDuringCoordinatedRecoveryRemainsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var stalling = new VerdictStatClient((_, call) =>
        {
            // Calls 1-2 are the two lane batches; call 3 is the coordinated
            // recovery attempt: cancel the caller while it is in flight.
            if (call >= 3) cancellation.Cancel();
            return StatAnswer.Stall;
        });
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient(
            [Provider(stalling, "stalling"), Provider(missing, "missing")],
            recoveryBudget: TimeSpan.FromSeconds(10));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    ["s1", "s2"], depth: 2, fallbackConcurrency: 2, null, cancellation.Token)
                .WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task BackupGateContentionCannotProduceMissingVerdicts()
    {
        // Every lane misses on the primary and descends into the BackupOnly
        // provider, which never answers. Whether a lane wins a recovery slot
        // (and times out) or is turned away at the gate, the outcome must be
        // unverifiable — never a confirmed-missing article.
        var primary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((_, _) => StatAnswer.Stall);
        using var client = CreateClient([
            Provider(primary, "primary"),
            Provider(backup, "backup", ProviderType.BackupOnly),
        ]);
        var segments = Enumerable.Range(0, 8).Select(i => $"s{i}").ToArray();

        await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 1, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));
    }

    [Theory]
    [InlineData(32, 32, 16)]
    [InlineData(6, 32, 6)]
    [InlineData(32, 12, 7)] // One other primary socket and four reserved for recovery.
    public async Task SlowPrimarySpreadsRemainingChecksWithinRequestedCapacity(
        int demand, int globalLimit, int expected)
    {
        var slow = new VerdictStatClient((_, _) => StatAnswer.Found, TimeSpan.FromMilliseconds(40));
        var backup = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = new MultiProviderNntpClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "missing"),
            Provider(slow, "slow", maxConnections: 24),
            Provider(backup, "backup", ProviderType.BackupOnly),
        ], new ProviderUsageTracker(), applicationConnectionLimit: globalLimit);
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        var result = await client.QualifyHealthCheckAsync(segments, 32, demand, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal(segments, result.VerifiedSegmentIds);
        Assert.Equal(expected, slow.MaxConcurrentCalls);
        Assert.Equal(128, slow.BatchSizes.Sum());
        Assert.Equal(0, backup.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupThatMissedCanaryOnlyChecksGapsLeftByRescuer(bool gap)
    {
        var rescuer = new VerdictStatClient((id, _) =>
            gap && id == "s1" ? StatAnswer.Missing : StatAnswer.Found, TimeSpan.FromMilliseconds(5));
        var extra = new VerdictStatClient((id, _) => id == "s1" ? StatAnswer.Found : StatAnswer.Missing);
        var primaries = Enumerable.Range(0, 2)
            .Select(_ => new VerdictStatClient((_, _) => StatAnswer.Missing)).ToArray();
        using var client = CreateClient([
            .. primaries.Select((p, i) => Provider(p, $"primary-{i}")),
            Provider(rescuer, "rescuer", ProviderType.BackupOnly, maxConnections: 12),
            Provider(extra, "extra", ProviderType.BackupOnly),
        ]);
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        var result = await client.QualifyHealthCheckAsync(segments, 32, 16, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal(segments, result.VerifiedSegmentIds);
        Assert.Equal(4, rescuer.MaxConcurrentCalls);
        Assert.Equal(gap ? new[] { 1, 7, 1 } : new[] { 1, 7 }, extra.BatchSizes);

        // Even when it missed one article, the rescuer has much stronger
        // evidence than the zero-hit primaries or the single-gap peer.
        await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            result, ["bulk"], 32, 16, null, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.All(primaries, primary => Assert.Equal(8, primary.BatchSizes.Sum()));
        Assert.Equal(129, rescuer.BatchSizes.Sum());
    }

    [Fact]
    public async Task DeadReleaseChecksOnlyOneCommonGapOnEveryBackup()
    {
        var first = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var second = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-a"),
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-b"),
            Provider(first, "backup-a", ProviderType.BackupOnly),
            Provider(second, "backup-b", ProviderType.BackupOnly),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var failure = await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
            client.QualifyHealthCheckAsync(segments, 16, 8, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(1, failure.SampleSize);
        Assert.Equal([1], first.BatchSizes);
        Assert.Equal([1], second.BatchSizes);
    }

    [Fact]
    public async Task BackupRescueCombinesDifferentProvidersAcrossBothSteps()
    {
        var head = new VerdictStatClient((id, _) => id == "s0" ? StatAnswer.Found : StatAnswer.Missing);
        var tail = new VerdictStatClient((id, _) => id == "s0" ? StatAnswer.Missing : StatAnswer.Found);
        using var client = CreateClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-a"),
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-b"),
            Provider(head, "head", ProviderType.BackupOnly),
            Provider(tail, "tail", ProviderType.BackupOnly),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var result = await client.QualifyHealthCheckAsync(segments, 16, 8, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal(segments, result.VerifiedSegmentIds);
        Assert.Equal([1, 7, 30, 30, 30, 30], tail.BatchSizes.Take(6));
    }

    [Fact]
    public async Task ZeroCoverageQualificationChecksColdBackupBeforeBulkRecovery()
    {
        // Two responsive zero-coverage primaries trigger the bounded BackupOnly
        // rescue sample. Once that sample finds coverage, only the unsampled
        // articles continue into the normal bulk path.
        var firstPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = CreateClient([
            Provider(firstPrimary, "first-primary", maxConnections: 8),
            Provider(secondPrimary, "second-primary", maxConnections: 8),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 4),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal(8, firstPrimary.BatchSizes.Sum());
        Assert.Equal(8, secondPrimary.BatchSizes.Sum());
        Assert.Equal([1, 7, 30, 30, 30, 30], backup.BatchSizes.Take(6));
        Assert.Equal(segments.Length - 128, backup.BatchSizes.Skip(6).Sum());
    }

    [Fact]
    public async Task ColdBackupRecoveryRetriesZeroResponseStallOnFreshSocket()
    {
        // Every primary answers "missing", then the cold BackupOnly sample
        // socket returns no STAT response. The pool rotates that socket and the
        // bounded sample retry finds coverage before bulk health proceeds.
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        var firstPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient(
            (_, call) => call == 1 ? StatAnswer.TransportStall : StatAnswer.Found);
        var backupProvider = Provider(
            backup, "backup", ProviderType.BackupOnly, maxConnections: 1);
        using var scope = tracker.BeginScope(queueId);
        using var client = CreateClient([
                Provider(firstPrimary, "first-primary", maxConnections: 8),
                Provider(secondPrimary, "second-primary", maxConnections: 8),
                backupProvider,
            ],
            usageTracker: tracker);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal([1, 1, 7, 120], backup.BatchSizes.Take(4));
        Assert.Equal(segments.Length - 128, backup.BatchSizes.Skip(4).Sum());
        var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(
            tracker.SnapshotHealthCheck(queueId));
        var backupStats = Assert.Single(
            snapshot.Providers, provider => provider.ProviderId == "backup");
        Assert.Equal(128, backupStats.ProbeFound);
        Assert.True(backupStats.Preferred);
        Assert.True(backupStats.Batches > 1);
        Assert.Equal(0, backupStats.Failures);
        Assert.Equal(segments.Length - 128, backupStats.Found);
        Assert.Null(tracker.SnapshotRecoveryNotice(queueId));
    }

    [Fact]
    public async Task TinyBackupRecoveryUsesSequentialStatAfterTwoSilentSockets()
    {
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        var firstPrimary = new VerdictStatClient(PrimaryAnswer);
        var secondPrimary = new VerdictStatClient(PrimaryAnswer);
        var backup = new VerdictStatClient(
            (_, _) => StatAnswer.TransportStall,
            sequentialScript: (_, _) => StatAnswer.Found);
        using var scope = tracker.BeginScope(queueId);
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();
        using var client = CreateClient([
                Provider(firstPrimary, "first-primary", maxConnections: 8),
                Provider(secondPrimary, "second-primary", maxConnections: 8),
                Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 1),
            ],
            usageTracker: tracker);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();
        segments[1] = "recovery-1";
        segments[2] = "recovery-2";

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None,
                qualifyProviders: false)
            .WaitAsync(TestTimeout);

        Assert.Equal(2, backup.Calls);
        Assert.Equal(2, backup.SequentialCalls);
        Assert.Equal([2, 2], backup.BatchSizes);
        var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(
            tracker.SnapshotHealthCheck(queueId));
        var backupStats = Assert.Single(
            snapshot.Providers, provider => provider.ProviderId == "backup");
        Assert.Equal(3, backupStats.Batches);
        Assert.Equal(2, backupStats.Failures);
        Assert.Equal(2, backupStats.Found);
        var recovered = Assert.Single(capture.Snapshot(), provider => provider.Host == "backup");
        Assert.Equal(6, recovered.Attempted);
        Assert.Equal(2, recovered.Received);
        Assert.Equal(2, recovered.Found);
        Assert.Equal(0, recovered.Missing);
        Assert.Equal(2, recovered.Failures);
        Assert.Null(tracker.SnapshotRecoveryNotice(queueId));

        static StatAnswer PrimaryAnswer(string segmentId, int _) =>
            segmentId.StartsWith("recovery-", StringComparison.Ordinal)
                ? StatAnswer.Missing
                : StatAnswer.Found;
    }

    [Fact]
    public async Task TinyBackupSequentialRecoveryFailureIsAttemptedOnlyOnce()
    {
        var firstPrimary = new VerdictStatClient(PrimaryAnswer);
        var secondPrimary = new VerdictStatClient(PrimaryAnswer);
        var backup = new VerdictStatClient(
            (_, _) => StatAnswer.TransportStall,
            sequentialScript: (_, _) => StatAnswer.Error);
        using var client = CreateClient([
            Provider(firstPrimary, "first-primary", maxConnections: 8),
            Provider(secondPrimary, "second-primary", maxConnections: 8),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 1),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();
        segments[1] = "recovery-1";
        segments[2] = "recovery-2";

        var exception = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None,
                    qualifyProviders: false)
                .WaitAsync(TestTimeout));

        Assert.Equal(2, backup.Calls);
        Assert.Equal(1, backup.SequentialCalls);
        Assert.Contains("backup", exception.UnavailableProviders);

        static StatAnswer PrimaryAnswer(string segmentId, int _) =>
            segmentId.StartsWith("recovery-", StringComparison.Ordinal)
                ? StatAnswer.Missing
                : StatAnswer.Found;
    }

    [Theory]
    [InlineData(480)]
    [InlineData(500)]
    [InlineData(502)]
    public async Task TinyBackupSequentialRecoveryErrorResponseRemainsUnverifiable(int responseCode)
    {
        var primary = new VerdictStatClient((id, _) =>
            id == "recovery" ? StatAnswer.Missing : StatAnswer.Found);
        var backup = new VerdictStatClient(
            (_, _) => StatAnswer.TransportStall,
            sequentialResponseCode: responseCode);
        using var client = CreateClient([
            Provider(primary, "primary", maxConnections: 8),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 1),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();
        segments[1] = "recovery";

        var error = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                segments, 16, 8, null, CancellationToken.None, qualifyProviders: false)
                .WaitAsync(TestTimeout));

        Assert.Contains("backup", error.UnavailableProviders);
        Assert.Equal(2, backup.Calls);
        Assert.Equal(1, backup.SequentialCalls);
    }

    [Fact]
    public async Task ZeroCoverageFastFailStopsAfterBackupFreshSocketRetry()
    {
        var firstPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((_, _) => StatAnswer.TransportStall);
        using var client = CreateClient([
            Provider(firstPrimary, "first-primary", maxConnections: 8),
            Provider(secondPrimary, "second-primary", maxConnections: 8),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 1),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var error = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(["s0"], error.SegmentIds);
        Assert.Equal([1, 1], backup.BatchSizes);
        Assert.Equal(0, backup.SequentialCalls);
    }

    [Fact]
    public async Task BackupSampleAndBulkFindsAppearInProviderStatistics()
    {
        // A warm BackupOnly socket stalls during the zero-coverage rescue
        // sample, then its fresh-socket retry succeeds. Probe and bulk findings
        // remain distinct in the provider statistics and cover the whole job.
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        var firstPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondPrimary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient(
            (_, call) => call == 1 ? StatAnswer.Stall : StatAnswer.Found);
        var backupProvider = Provider(
            backup, "backup", ProviderType.BackupOnly, maxConnections: 4);
        await backupProvider.PrewarmAsync(1, CancellationToken.None);
        using var scope = tracker.BeginScope(queueId);
        using var client = CreateClient([
                Provider(firstPrimary, "first-primary", maxConnections: 8),
                Provider(secondPrimary, "second-primary", maxConnections: 8),
                backupProvider,
            ],
            usageTracker: tracker);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(
            tracker.SnapshotHealthCheck(queueId));
        var backupStats = Assert.Single(snapshot.Providers, provider => provider.ProviderId == "backup");
        Assert.Equal(128, backupStats.ProbeFound);
        Assert.Equal(segments.Length - 128, backupStats.Found);
        Assert.Equal(0, backupStats.Missing);
        Assert.Equal(0, backupStats.Failures);
        Assert.True(backupStats.Preferred);
        Assert.True(backupStats.Batches > 1);
        Assert.Equal([1, 1, 7, 30, 30, 30, 30], backup.BatchSizes.Take(7));
        Assert.Equal(segments.Length - 128, backup.BatchSizes.Skip(7).Sum());
        Assert.Null(tracker.SnapshotRecoveryNotice(queueId));
    }

    [Fact]
    public async Task PartialPipelineResponsesRemainResolved()
    {
        // The first provider answers one segment and then dies mid-batch. Its
        // received answer must survive; only the unanswered tail is retried on
        // the second provider.
        var partial = new VerdictStatClient(
            (segmentId, _) => segmentId == "s1" ? StatAnswer.Found : StatAnswer.Error);
        var complete = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = CreateClient(
            [Provider(partial, "partial"), Provider(complete, "complete")]);

        var results = new List<PipelinedStatResult>();
        await foreach (var result in client.StatsPipelinedAsync(
                           ["s1", "s2"], 2, CancellationToken.None))
            results.Add(result);

        Assert.All(results, result => Assert.True(result.Exists));
        Assert.Equal(1, partial.Calls);
        Assert.Equal(1, complete.Calls);
    }

    [Fact]
    public async Task TwoZeroCoverageProbesFastFailDespiteAnotherProbeTimingOut()
    {
        // Missing responses from two providers cannot establish absence while
        // a third provider is unavailable. Stop the sweep, but allow queue retry.
        var firstResponsive = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondResponsive = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var unresponsive = new VerdictStatClient((_, _) => StatAnswer.Stall);
        using var client = CreateClient([
            Provider(firstResponsive, "first-responsive", maxConnections: 8),
            Provider(secondResponsive, "second-responsive", maxConnections: 8),
            Provider(unresponsive, "unresponsive", maxConnections: 8),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var exception = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(["unresponsive"], exception.UnavailableProviders);
        Assert.NotEmpty(exception.SegmentIds);
        Assert.Equal(1, unresponsive.Calls);
    }

    [Fact]
    public async Task PrePrepQualificationFailurePreservesProviderProbeStatistics()
    {
        var tracker = new ProviderUsageTracker();
        var queueId = Guid.NewGuid();
        var first = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var second = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var scope = tracker.BeginScope(queueId);
        using var client = CreateClient([
                Provider(first, "first", maxConnections: 8),
                Provider(second, "second", maxConnections: 8),
            ],
            usageTracker: tracker);
        var sample = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
            client.QualifyHealthCheckAsync(
                    sample, depth: 16, fallbackConcurrency: 8, CancellationToken.None)
                .WaitAsync(TestTimeout));

        var snapshot = Assert.IsType<HealthCheckUsageSnapshot>(
            tracker.SnapshotHealthCheck(queueId));
        Assert.Equal(sample.Length, snapshot.TotalArticles);
        Assert.Collection(
            snapshot.Providers.OrderBy(provider => provider.ProviderId),
            provider =>
            {
                Assert.Equal("first", provider.ProviderId);
                Assert.Equal(0, provider.ProbeFound);
                Assert.Equal(8, provider.ProbeReceived);
                Assert.Equal("ok", provider.ProbeStatus);
            },
            provider =>
            {
                Assert.Equal("second", provider.ProviderId);
                Assert.Equal(0, provider.ProbeFound);
                Assert.Equal(8, provider.ProbeReceived);
                Assert.Equal("ok", provider.ProbeStatus);
            });
    }

    [Fact]
    public async Task ZeroResponseProbeRetriesFreshSocketBeforeQuarantiningProvider()
    {
        // One stale socket must not quarantine an otherwise fast, full-coverage
        // provider. One qualification socket stalls; after it is evicted, the
        // bounded fresh-socket retry succeeds and the provider carries primary lanes.
        var flaky = new VerdictStatClient(
            (_, call) => call == 1 ? StatAnswer.Stall : StatAnswer.Found);
        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var flakyProvider = Provider(flaky, "flaky", maxConnections: 8);
        await flakyProvider.PrewarmAsync(2, CancellationToken.None);
        using var client = CreateClient([
            flakyProvider,
            Provider(missing, "missing", maxConnections: 8),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 32, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.True(flaky.Calls > 3);
        Assert.Equal([4, 4, 8], flaky.BatchSizes.Take(3));
    }

    [Fact]
    public async Task LargeIndeterminateRecoveryUsesSeveralEstablishedConnections()
    {
        // At two milliseconds per answer, one socket needs more than four seconds
        // for this recovery set. The four-second operation budget is deliberately
        // impossible serially but comfortable when the established idle pool is
        // partitioned across bounded recovery lanes.
        var recovering = new VerdictStatClient(
            (_, call) => call <= 4 ? StatAnswer.Stall : StatAnswer.Found,
            TimeSpan.FromMilliseconds(2));
        var recoveringProvider = Provider(recovering, "recovering", maxConnections: 8);
        await recoveringProvider.PrewarmAsync(8, CancellationToken.None);

        var missing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var qualifyingBackup = new VerdictStatClient(
            (_, call) => call == 1 ? StatAnswer.Found : StatAnswer.Missing);
        using var client = CreateClient([
                recoveringProvider,
                Provider(missing, "missing", maxConnections: 8),
                Provider(qualifyingBackup, "qualifying-backup", ProviderType.BackupOnly,
                    maxConnections: 1),
            ],
            recoveryBudget: TimeSpan.FromSeconds(4));
        var segments = Enumerable.Range(0, 2048).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 32, fallbackConcurrency: 8, null, CancellationToken.None,
                qualifyProviders: false)
            .WaitAsync(TestTimeout);

        Assert.True(recovering.MaxConcurrentCalls >= 4);
    }

    [Fact]
    public async Task ProviderDyingDuringBulkWorkIsQuarantinedAfterBoundedFailures()
    {
        // Passes qualification, then stops answering. After the quarantine
        // threshold it must leave the lane rotation instead of burning an
        // attempt timeout in every remaining batch.
        var dying = new VerdictStatClient(
            (_, call) => call <= 1 ? StatAnswer.Found : StatAnswer.Stall);
        var healthy = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = CreateClient([
            Provider(dying, "dying", maxConnections: 8),
            Provider(healthy, "healthy", maxConnections: 8),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        // Probe + at most a burst of concurrent lane picks before quarantine;
        // far fewer than the ~19 batches the workload contains.
        Assert.InRange(dying.Calls, 1, 16);
    }

    [Fact]
    public async Task PartialProbeStallWithConfirmedGlobalMissFailsImmediatelyInsteadOfUnverifiable()
    {
        // One provider stalls after answering only a prefix of the canary probe,
        // while peers confirm all canary articles missing. Because at least one
        // specific article was answered "missing" by every provider, qualification
        // must fail immediately instead of triggering a 60s unverifiable retry.
        var firstMissing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var secondMissing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var partialStall = new VerdictStatClient(
            (segmentId, _) => segmentId == "s0" ? StatAnswer.Missing : StatAnswer.Error);
        using var client = CreateClient([
            Provider(firstMissing, "first-missing", maxConnections: 8),
            Provider(secondMissing, "second-missing", maxConnections: 8),
            Provider(partialStall, "partial-stall", maxConnections: 8),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var exception = await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 16, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(8, exception.SampleSize);
        Assert.Equal(0, exception.AggregateCoverage);
    }

    [Fact]
    public async Task CanaryQualificationUsesUpToEightWarmLanesAndRejectsDeadReleaseWithoutWaveTwo()
    {
        var warmMissing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var peerMissing = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var warmProvider = Provider(warmMissing, "warm-missing", maxConnections: 16);
        await warmProvider.PrewarmAsync(8, CancellationToken.None);
        using var client = CreateClient([
            warmProvider,
            Provider(peerMissing, "peer-missing", maxConnections: 8),
        ]);
        var segments = Enumerable.Range(0, 300).Select(i => $"s{i}").ToArray();

        var exception = await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 32, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(8, exception.SampleSize);
        Assert.Equal(0, exception.AggregateCoverage);
        Assert.Equal(8, warmMissing.BatchSizes.Count());
        Assert.All(warmMissing.BatchSizes, size => Assert.Equal(1, size));
        Assert.Equal([8], peerMissing.BatchSizes);
    }

    [Fact]
    public async Task WaveTwoGapConfirmsMissingArticlesOnSkippedZeroCoveragePrimary()
    {
        // Primary A covers all 8 canary articles so Wave 1 passes while Primary B
        // returns 0/8 and skips Wave 2's 120-article probe. When Primary A misses
        // two Wave 2 articles, Primary B is queried only on those two gaps and
        // confirms them missing without triggering a false unverifiable retry.
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();
        var waveTwoGaps = new HashSet<string> { "s1", "s2" };
        var primaryA = new VerdictStatClient(
            (segmentId, _) => waveTwoGaps.Contains(segmentId) ? StatAnswer.Missing : StatAnswer.Found);
        var primaryB = new VerdictStatClient((_, _) => StatAnswer.Missing);
        using var client = CreateClient([
            Provider(primaryA, "primary-a", maxConnections: 8),
            Provider(primaryB, "primary-b", maxConnections: 8),
        ]);

        var exception = await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
            client.CheckAllSegmentsPipelinedAsync(
                    segments, depth: 32, fallbackConcurrency: 8, null, CancellationToken.None)
                .WaitAsync(TestTimeout));

        Assert.Equal(128, exception.SampleSize);
        Assert.Equal(126, exception.AggregateCoverage);
        Assert.Equal([8, 2], primaryB.BatchSizes);
    }

    [Fact]
    public async Task WaveTwoGapCanStillBeRescuedBySkippedZeroCoveragePrimary()
    {
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();
        var waveTwoGaps = new HashSet<string> { "s1", "s2" };
        var primaryA = new VerdictStatClient(
            (segmentId, _) => waveTwoGaps.Contains(segmentId) ? StatAnswer.Missing : StatAnswer.Found);
        var primaryB = new VerdictStatClient(
            (segmentId, _) => waveTwoGaps.Contains(segmentId) ? StatAnswer.Found : StatAnswer.Missing);
        using var client = CreateClient([
            Provider(primaryA, "primary-a", maxConnections: 8),
            Provider(primaryB, "primary-b", maxConnections: 8),
        ]);

        await client.CheckAllSegmentsPipelinedAsync(
                segments, depth: 32, fallbackConcurrency: 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal([8, 2], primaryB.BatchSizes);
    }

    [Fact]
    public async Task QualifyHealthCheckAsyncInvokesCanaryPassedOnlyWhenCanarySucceeds()
    {
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        // Dead release: canary fails and onCanaryPassed never fires.
        var deadCalls = 0;
        using (var deadClient = CreateClient([
                   Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "dead-1", maxConnections: 8),
                   Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "dead-2", maxConnections: 8),
               ]))
        {
            await Assert.ThrowsAsync<UsenetHealthQualificationException>(() =>
                deadClient.QualifyHealthCheckAsync(
                        segments, depth: 32, fallbackConcurrency: 8, CancellationToken.None,
                        onCanaryPassed: () => Interlocked.Increment(ref deadCalls))
                    .WaitAsync(TestTimeout));
        }
        Assert.Equal(0, deadCalls);

        // Healthy release: canary passes and fires onCanaryPassed once.
        var healthyCalls = 0;
        using (var healthyClient = CreateClient([
                   Provider(new VerdictStatClient((_, _) => StatAnswer.Found), "ok-1", maxConnections: 8),
                   Provider(new VerdictStatClient((_, _) => StatAnswer.Found), "ok-2", maxConnections: 8),
               ]))
        {
            await healthyClient.QualifyHealthCheckAsync(
                    segments, depth: 32, fallbackConcurrency: 8, CancellationToken.None,
                    onCanaryPassed: () => Interlocked.Increment(ref healthyCalls))
                .WaitAsync(TestTimeout);
        }
        Assert.Equal(1, healthyCalls);
    }

    [Fact]
    public async Task SingleProviderQualifyHealthCheckAsyncRunsOnlyEightArticleCanary()
    {
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        // Healthy single provider: verifies only the 8-article canary and fires onCanaryPassed.
        var healthyTransport = new VerdictStatClient((_, _) => StatAnswer.Found);
        var healthyCalls = 0;
        QueueHealthQualification qualification;
        using (var healthyClient = CreateClient([
                   Provider(healthyTransport, "solo-ok", maxConnections: 8),
               ]))
        {
            qualification = await healthyClient.QualifyHealthCheckAsync(
                    segments, depth: 32, fallbackConcurrency: 8, CancellationToken.None,
                    onCanaryPassed: () => Interlocked.Increment(ref healthyCalls))
                .WaitAsync(TestTimeout);
        }

        Assert.Equal(1, healthyCalls);
        Assert.Null(qualification.State);
        Assert.Equal(8, qualification.VerifiedSegmentIds.Count);
        Assert.Equal(8, healthyTransport.BatchSizes.Sum());

        // Dead single provider: fails fast on the 8-article canary without firing onCanaryPassed.
        var deadTransport = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var deadCalls = 0;
        using (var deadClient = CreateClient([
                   Provider(deadTransport, "solo-dead", maxConnections: 8),
               ]))
        {
            await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
                deadClient.QualifyHealthCheckAsync(
                        segments, depth: 32, fallbackConcurrency: 8, CancellationToken.None,
                        onCanaryPassed: () => Interlocked.Increment(ref deadCalls))
                    .WaitAsync(TestTimeout));
        }

        Assert.Equal(0, deadCalls);
        Assert.InRange(deadTransport.BatchSizes.Sum(), 1, 8);
    }

    [Fact]
    public async Task SampledAdmissionUsesProvenBackupForThisReleaseOnly()
    {
        var primary = new VerdictStatClient((id, _) =>
            id == "primary-only" || id.StartsWith("next") ? StatAnswer.Found : StatAnswer.Missing);
        var backup = new VerdictStatClient((id, _) =>
            id == "primary-only" ? StatAnswer.Missing : StatAnswer.Found,
            resultDelay: TimeSpan.FromMilliseconds(2));
        var backupProvider = Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 40);
        using var client = CreateClient([Provider(primary, "primary", maxConnections: 90), backupProvider]);
        var segments = Enumerable.Range(0, 512).Select(i => $"s{i}").ToArray();
        QueueHealthQualification admission;
        using (MultiProviderNntpClient.BeginSampledQueueHealthScope(90))
            admission = await client.QualifyHealthCheckAsync(segments[..128], 32, 90, CancellationToken.None);
        Assert.Equal(8, admission.VerifiedSegmentIds.Count);
        Assert.NotNull(admission.State);
        Assert.True(backupProvider.IdleConnections > 0);

        var rest = segments.Except(admission.VerifiedSegmentIds).Append("primary-only").ToArray();
        using (MultiProviderNntpClient.BeginSampledQueueHealthScope(90))
            await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
                admission, rest, 32, 90, null, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(9, primary.BatchSizes.Sum());
        Assert.Equal(513, backup.BatchSizes.Sum());
        Assert.InRange(backup.MaxConcurrentCalls, 9, 40);
        Assert.True(backupProvider.IdleConnections > 0);

        using (MultiProviderNntpClient.BeginSampledQueueHealthScope(90))
        {
            var next = await client.QualifyHealthCheckAsync(
                segments[..128].Select(id => "next" + id).ToArray(), 32, 90, CancellationToken.None);
            Assert.Null(next.State);
            Assert.Equal(513, backup.BatchSizes.Sum());
        }
    }

    [Fact]
    public async Task SampledMixedCoverageSpreadsOnlyMissingArticlesAcrossBackupConnections()
    {
        var primary = new VerdictStatClient((id, _) =>
            id.StartsWith("gap") ? StatAnswer.Missing : StatAnswer.Found);
        var backup = new VerdictStatClient((_, _) => StatAnswer.Found,
            resultDelay: TimeSpan.FromMilliseconds(2));
        using var client = CreateClient([
            Provider(primary, "primary", maxConnections: 16),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 40)]);
        using var scope = MultiProviderNntpClient.BeginSampledQueueHealthScope(16);
        var segments = Enumerable.Range(0, 256).Select(i => i % 2 == 0 ? $"gap{i}" : $"ok{i}").ToArray();
        await client.CheckAllSegmentsPipelinedAsync(segments, 32, 16, null, CancellationToken.None)
            .WaitAsync(TestTimeout);
        Assert.Equal(256, primary.BatchSizes.Sum());
        Assert.Equal(128, backup.BatchSizes.Sum());
        Assert.InRange(backup.MaxConcurrentCalls, 2, 16);
    }

    [Fact]
    public async Task SampledPromotionStillRejectsAnArticleMissingFromBothProviders()
    {
        var primary = new VerdictStatClient((_, _) => StatAnswer.Missing);
        var backup = new VerdictStatClient((id, _) => id == "gone" ? StatAnswer.Missing : StatAnswer.Found);
        using var client = CreateClient([
            Provider(primary, "primary", maxConnections: 8),
            Provider(backup, "backup", ProviderType.BackupOnly, maxConnections: 8)]);
        using var scope = MultiProviderNntpClient.BeginSampledQueueHealthScope(8);
        var segments = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();
        var admission = await client.QualifyHealthCheckAsync(segments, 32, 8, CancellationToken.None);
        Assert.NotNull(admission.State);
        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            client.CheckAllSegmentsPipelinedAfterQualificationAsync(
                admission, ["gone"], 32, 8, null, CancellationToken.None).WaitAsync(TestTimeout));
        Assert.Equal(9, primary.BatchSizes.Sum());
        Assert.Equal(9, backup.BatchSizes.Sum());
    }

    [Fact]
    public async Task SampledAdmissionPrefersReliableBackupButStillUsesPeerForGaps()
    {
        var reliable = new VerdictStatClient((id, _) =>
            id == "gap" ? StatAnswer.Missing : StatAnswer.Found);
        var patchy = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = CreateClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary"),
            Provider(patchy, "patchy", ProviderType.BackupOnly),
            Provider(reliable, "reliable", ProviderType.BackupOnly)]);
        client.StatCoverage.Record("patchy", 300, 200);
        client.StatCoverage.Record("reliable", 500, 0);
        using var scope = MultiProviderNntpClient.BeginSampledQueueHealthScope(8);
        var sample = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();
        var admission = await client.QualifyHealthCheckAsync(sample, 16, 8, CancellationToken.None);
        var rest = sample.Except(admission.VerifiedSegmentIds).Append("gap").ToArray();

        await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            admission, rest, 16, 8, null, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(129, reliable.BatchSizes.Sum());
        Assert.Equal(9, patchy.BatchSizes.Sum());
    }

    [Fact]
    public async Task FullAdmissionWaitsForSecondCompleteBackupBeyondSampledJoinWindow()
    {
        var leader = new VerdictStatClient((_, _) => StatAnswer.Found);
        var peer = new VerdictStatClient((_, _) => StatAnswer.Found, TimeSpan.FromMilliseconds(110));
        using var client = new MultiProviderNntpClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-a"),
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-b"),
            Provider(leader, "leader", ProviderType.BackupOnly),
            Provider(peer, "peer", ProviderType.BackupOnly)],
            new ProviderUsageTracker(), bulkStatProbeTimeout: TimeSpan.FromSeconds(3));
        var sample = Enumerable.Range(0, 128).Select(i => $"s{i}").ToArray();

        var admission = await client.QualifyHealthCheckAsync(sample, 16, 8, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.Equal(8, admission.VerifiedSegmentIds.Count);
        Assert.Equal(8, leader.BatchSizes.Sum());
        Assert.Equal(8, peer.BatchSizes.Sum());
    }

    [Fact]
    public async Task ExtendedQualificationRoutesBulkToBackupThatAnsweredEveryGap()
    {
        // Of 255 IDs, the 128 even IDs are sampled. Leave 31 holes outside
        // the eight canary positions for the backup cancelled in wave one.
        var segments = Enumerable.Range(0, 255).Select(i => $"s{i}").ToArray();
        var gaps = Enumerable.Range(1, 32).Where(i => i != 18).Select(i => $"s{i * 2}").ToHashSet();
        var primaries = Enumerable.Range(0, 2)
            .Select(_ => new VerdictStatClient((_, _) => StatAnswer.Missing)).ToArray();
        var partial = Enumerable.Range(0, 2).Select(_ => new VerdictStatClient((id, _) =>
            gaps.Contains(id) ? StatAnswer.Missing : StatAnswer.Found)).ToArray();
        var rescued = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var peer = new VerdictStatClient((id, call) =>
        {
            if (call == 1) return StatAnswer.Stall;
            rescued.Enqueue(id);
            return StatAnswer.Found;
        });
        using var client = new MultiProviderNntpClient([
            .. primaries.Select((p, i) => Provider(p, $"primary-{i}")),
            .. partial.Select((p, i) => Provider(p, $"partial-{i}", ProviderType.BackupOnly)),
            Provider(peer, "peer", ProviderType.BackupOnly)],
            new ProviderUsageTracker(), bulkStatProbeTimeout: TimeSpan.FromSeconds(3));

        await client.CheckAllSegmentsPipelinedAsync(segments, 16, 8, null, CancellationToken.None)
            .WaitAsync(TestTimeout);

        Assert.All(primaries, p => Assert.Equal(8, p.BatchSizes.Sum()));
        Assert.All(partial, p => Assert.Equal(128, p.BatchSizes.Sum()));
        Assert.Equal(gaps.Concat(segments.Where((_, i) => i % 2 == 1)).Order(), rescued.Order());
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task CompleteBackupsShareWorkAndDrainStalledCanary(bool sampled, int stallOnCall)
    {
        var stalled = new VerdictStatClient((_, call) =>
            call >= stallOnCall ? StatAnswer.Stall : StatAnswer.Found);
        var first = new VerdictStatClient((_, _) => StatAnswer.Found, TimeSpan.FromMilliseconds(1));
        var second = new VerdictStatClient((_, _) => StatAnswer.Found, TimeSpan.FromMilliseconds(2));
        using var client = new MultiProviderNntpClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-a"),
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary-b"),
            Provider(stalled, "stalled", ProviderType.BackupOnly),
            Provider(first, "first", ProviderType.BackupOnly),
            Provider(second, "second", ProviderType.BackupOnly)],
            new ProviderUsageTracker(), bulkStatProbeTimeout: TimeSpan.FromSeconds(10));
        using var scope = sampled ? MultiProviderNntpClient.BeginSampledQueueHealthScope(8) : null;
        var segments = Enumerable.Range(0, 512).Select(i => $"s{i}").ToArray();
        var admission = await client.QualifyHealthCheckAsync(segments[..128], 16, 8, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(8, admission.VerifiedSegmentIds.Count);
        Assert.True(stalled.Calls >= stallOnCall);
        Assert.Equal(0, stalled.ActiveCalls);
        Assert.Equal(8, first.BatchSizes.Sum());
        Assert.Equal(8, second.BatchSizes.Sum());

        var rest = segments.Except(admission.VerifiedSegmentIds).ToArray();
        await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            admission, rest, 16, 8, null, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.True(first.BatchSizes.Sum() > 8);
        Assert.True(second.BatchSizes.Sum() > 8);
        Assert.Equal(rest.Length + 16, first.BatchSizes.Sum() + second.BatchSizes.Sum());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FullImportSharesEveryArticleOnceAcrossProvenBackups(int primaryCount)
    {
        var primaries = Enumerable.Range(0, primaryCount)
            .Select(_ => new VerdictStatClient((_, _) => StatAnswer.Missing)).ToArray();
        var hits = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var backups = Enumerable.Range(0, 5).Select(_ => new VerdictStatClient((id, _) =>
        {
            if (id.StartsWith("bulk-")) hits.Enqueue(id);
            return StatAnswer.Found;
        })).ToArray();
        var partial = new VerdictStatClient((id, _) => id == "probe-0" ? StatAnswer.Missing : StatAnswer.Found);
        using var client = CreateClient([
            .. primaries.Select((p, i) => Provider(p, $"primary-{i}")),
            .. backups.Select((b, i) => Provider(b, $"backup-{i}", ProviderType.BackupOnly)),
            Provider(partial, "partial", ProviderType.BackupOnly)]);
        var sample = Enumerable.Range(0, 128).Select(i => $"probe-{i}").ToArray();
        var admission = await client.QualifyHealthCheckAsync(sample, 32, 24, CancellationToken.None);
        Assert.NotNull(admission.State);
        var before = backups.Select(b => b.BatchSizes.Sum()).ToArray();
        var partialBefore = partial.Calls;
        var articles = Enumerable.Range(0, 8516).Select(i => $"bulk-{i}").ToArray();

        await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            admission, articles, 32, 24, null, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.All(primaries, p => Assert.Equal(8, p.BatchSizes.Sum()));
        Assert.Equal(partialBefore, partial.Calls);
        Assert.All(backups, (b, i) => Assert.True(b.BatchSizes.Sum() > before[i]));
        Assert.Equal(articles.Order(), hits.Order());
    }

    [Fact]
    public async Task BackgroundQualificationKeepsBackupRescueOnlyDespitePerfectCoverage()
    {
        var first = new VerdictStatClient((id, _) => id == "later" ? StatAnswer.Found : StatAnswer.Missing);
        var other = new VerdictStatClient((id, _) => id == "later" ? StatAnswer.Found : StatAnswer.Missing);
        var backup = new VerdictStatClient((_, _) => StatAnswer.Found);
        using var client = CreateClient([
            Provider(first, "first"), Provider(other, "other"),
            Provider(backup, "backup", ProviderType.BackupOnly)]);
        using var scope = MultiProviderNntpClient.BeginHealthCheckBackupScope();
        using var budget = new BackgroundHealthBudget(2).Enter();
        var sample = Enumerable.Range(0, 128).Select(i => $"probe-{i}").ToArray();
        var admission = await client.QualifyHealthCheckAsync(sample, 32, 8, CancellationToken.None);
        var before = backup.Calls;
        Assert.True(before > 0);
        await client.CheckAllSegmentsPipelinedAfterQualificationAsync(
            admission, ["later"], 32, 8, null, CancellationToken.None).WaitAsync(TestTimeout);
        Assert.Equal(before, backup.Calls);
    }

    [Fact]
    public async Task FullRecoveryCancelsAndDrainsStalledPeerWhenEveryDistinctIdIsFound()
    {
        var stalled = new VerdictStatClient((_, _) => StatAnswer.Stall);
        var fast = new VerdictStatClient((_, _) => StatAnswer.Found, TimeSpan.FromMilliseconds(2));
        using var client = CreateClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary"),
            Provider(stalled, "stalled", ProviderType.BackupOnly),
            Provider(fast, "fast", ProviderType.BackupOnly, maxConnections: 12)],
            recoveryBudget: TimeSpan.FromSeconds(30));
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();
        var ids = Enumerable.Range(0, 256).Select(i => $"s{i % 255}").ToArray();

        await client.CheckAllSegmentsPipelinedAsync(ids, 32, 16, null, CancellationToken.None,
            qualifyProviders: false).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.InRange(fast.MaxConcurrentCalls, 2, 8);
        Assert.True(stalled.Calls > 0);
        Assert.Equal(0, stalled.ActiveCalls);
        Assert.All(capture.Snapshot(), row => Assert.Equal(0, row.Failures));
    }

    [Fact]
    public async Task DuplicatePositiveRepliesCannotHideAnUnansweredGap()
    {
        var first = new VerdictStatClient((id, _) => id == "gap" ? StatAnswer.Error : StatAnswer.Found);
        var second = new VerdictStatClient((id, _) => id == "gap" ? StatAnswer.Missing : StatAnswer.Found);
        using var client = CreateClient([
            Provider(new VerdictStatClient((_, _) => StatAnswer.Missing), "primary"),
            Provider(first, "first", ProviderType.BackupOnly),
            Provider(second, "second", ProviderType.BackupOnly)]);
        await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() =>
            client.CheckAllSegmentsPipelinedAsync(["present", "gap"], 2, 2, null,
                CancellationToken.None, qualifyProviders: false).WaitAsync(TestTimeout));
    }

    private static MultiProviderNntpClient CreateClient(
        List<MultiConnectionNntpClient> providers,
        TimeSpan? recoveryBudget = null,
        ProviderUsageTracker? usageTracker = null)
        => new(
            providers,
            usageTracker ?? new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(100),
            providerOperationTimeout: TimeSpan.FromMilliseconds(400),
            indeterminateRecoveryBudget: recoveryBudget ?? TimeSpan.FromMilliseconds(400),
            bulkStatProbeTimeout: TimeSpan.FromMilliseconds(75));

    private static MultiConnectionNntpClient Provider(
        INntpClient transport,
        string host,
        ProviderType type = ProviderType.Pooled,
        int maxConnections = 4,
        ProviderCircuitBreaker? breaker = null)
        => new(
            new ConnectionPool<INntpClient>(
                maxConnections, _ => ValueTask.FromResult(transport)),
            type,
            breaker ?? new ProviderCircuitBreaker(host),
            host,
            byteLimit: null,
            bytesUsedOffset: 0,
            priority: 0,
            prepOnly: false,
            prepSpreadEnabled: true);

    private enum StatAnswer
    {
        Found,
        Missing,
        Stall,
        TransportStall,
        Error,
    }

    /// <summary>
    /// Pipelined STAT transport scripted per (segment id, per-provider call
    /// number). Stall waits on the token; Error throws mid-stream after any
    /// previously yielded results.
    /// </summary>
    private sealed class VerdictStatClient(
        Func<string, int, StatAnswer> script,
        TimeSpan? resultDelay = null,
        Func<string, int, StatAnswer>? sequentialScript = null,
        int? sequentialResponseCode = null) : NntpClient
    {
        private int _calls;
        private int _sequentialCalls;
        private int _activeCalls;
        private int _maxConcurrentCalls;
        private readonly System.Collections.Concurrent.ConcurrentQueue<int> _batchSizes = new();
        public int Calls => Volatile.Read(ref _calls);
        public int SequentialCalls => Volatile.Read(ref _sequentialCalls);
        public int ActiveCalls => Volatile.Read(ref _activeCalls);
        public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrentCalls);
        public int[] BatchSizes => _batchSizes.ToArray();

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            _batchSizes.Enqueue(segmentIds.Count);
            var active = Interlocked.Increment(ref _activeCalls);
            int observed;
            while (active > (observed = Volatile.Read(ref _maxConcurrentCalls)))
                Interlocked.CompareExchange(ref _maxConcurrentCalls, active, observed);
            try
            {
                foreach (var segmentId in segmentIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (script(segmentId, call))
                    {
                        case StatAnswer.Stall:
                            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                            break;
                        case StatAnswer.TransportStall:
                            throw new UsenetPipelinedStatStalledException(
                                "Scripted zero-response transport stall.", 0);
                        case StatAnswer.Error:
                            throw new IOException("Scripted mid-batch failure.");
                        case StatAnswer.Found:
                            if (resultDelay is not null)
                                await Task.Delay(resultDelay.Value, cancellationToken);
                            yield return new PipelinedStatResult { SegmentId = segmentId, Exists = true };
                            break;
                        case StatAnswer.Missing:
                            if (resultDelay is not null)
                                await Task.Delay(resultDelay.Value, cancellationToken);
                            yield return new PipelinedStatResult { SegmentId = segmentId, Exists = false };
                            break;
                    }

                    await Task.Yield();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeCalls);
            }
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override async Task<UsenetStatResponse> StatAsync(
            SegmentId segmentId, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _sequentialCalls);
            if (sequentialResponseCode is { } code)
                return new UsenetStatResponse
                {
                    ResponseCode = code,
                    ResponseMessage = $"{code} scripted operational error",
                    ArticleExists = false,
                };
            var answer = sequentialScript?.Invoke(segmentId, call)
                ?? throw new NotSupportedException();
            switch (answer)
            {
                case StatAnswer.Stall:
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("Unreachable.");
                case StatAnswer.TransportStall:
                case StatAnswer.Error:
                    throw new IOException("Scripted sequential STAT failure.");
                case StatAnswer.Found:
                    return new UsenetStatResponse
                    {
                        ResponseCode = (int)UsenetResponseType.ArticleExists,
                        ResponseMessage = "223 article exists",
                        ArticleExists = true,
                    };
                case StatAnswer.Missing:
                    return new UsenetStatResponse
                    {
                        ResponseCode = (int)UsenetResponseType.NoArticleWithThatMessageId,
                        ResponseMessage = "430 no such article",
                        ArticleExists = false,
                    };
                default:
                    throw new ArgumentOutOfRangeException();
            }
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
}
