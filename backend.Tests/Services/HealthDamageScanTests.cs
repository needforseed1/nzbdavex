using System.Text.Json;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Services;
using Xunit;

namespace NzbWebDAV.Tests.Services;

public class HealthDamageScanTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OnlyAutomaticChecksStopAfterFiftyConfirmedMisses(bool manual, bool pipelined)
    {
        var ids = Enumerable.Range(0, 81).Select(i => $"article-{i}").ToArray();
        var scan = new HealthDamageScan(ids.Take(49));
        var threshold = HealthCheckService.DamageThreshold(manual);
        var checkpoint = 49;
        Task Save(int through, CancellationToken _) { checkpoint = through; return Task.CompletedTask; }

        var stopped = pipelined
            ? await scan.ScanMissingAsync(ids, 49, 1, 8, threshold,
                (batch, _) => Task.FromResult(batch), Save, default)
            : await scan.ScanAsync(ids, 49, 1, 8, threshold,
                (batch, _) => throw new UsenetArticleNotFoundException(batch[0]), Save, default);

        Assert.Equal(!manual, stopped);
        Assert.Equal(manual ? ids.Length : pipelined ? 57 : 50, scan.MissingCount);
        if (manual) Assert.Equal(ids.Length, checkpoint);
    }

    [Theory]
    [InlineData(10, false)] // Light damage is counted exactly.
    [InlineData(300, true)] // Heavy damage stops once the threshold is confirmed.
    public async Task ScanStopsOnceEnoughMissingArticlesAreConfirmed(int missingCount, bool stops)
    {
        var ids = Enumerable.Range(0, 3000).Select(x => $"article-{x}").ToArray();
        var missing = ids.Where((_, i) => i % 10 == 0).Take(missingCount).ToHashSet();
        var asked = 0;
        var scan = new HealthDamageScan();

        var stopped = await scan.ScanAsync(ids, 0, 4, 16, 50, (part, _) =>
        {
            Interlocked.Add(ref asked, part.Count);
            var miss = part.FirstOrDefault(missing.Contains);
            return miss is null ? Task.CompletedTask : throw new UsenetArticleNotFoundException(miss);
        }, (_, _) => Task.CompletedTask, default);

        Assert.Equal(stops, stopped);
        if (stops)
        {
            Assert.InRange(scan.MissingCount, 50, 50 + 4 * 16); // At most one batch per lane past the threshold.
            Assert.True(asked < ids.Length / 2);
        }
        else Assert.Equal(missing.Order(), scan.MissingArticles);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task MissingArticlesDoNotStopScanningAndProgressReachesTheEnd(int concurrency)
    {
        var ids = Enumerable.Range(0, 101).Select(x => $"article-{x}").ToArray();
        var missing = ids.Where((_, i) => i % 3 == 0).ToHashSet();
        var observed = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var scan = new HealthDamageScan();
        var progress = 0;
        await BackgroundHealthVerifier.CheckAsync(ids, 0, concurrency, 16,
            (batch, ct) => scan.CheckBatchAsync(batch, (part, token) =>
            {
                foreach (var id in part)
                {
                    observed.TryAdd(id, 0);
                    if (missing.Contains(id)) throw new UsenetArticleNotFoundException(id);
                }
                return Task.CompletedTask;
            }, ct), (value, _) => { progress = value; return Task.CompletedTask; }, default);
        Assert.Equal(ids.Length, progress);
        Assert.Equal(ids.Length, observed.Count);
        Assert.Equal(missing.Order(), scan.MissingArticles);
    }

    [Fact]
    public async Task MissingEvidenceSurvivesCheckpointAndResume()
    {
        var scan = new HealthDamageScan();
        await scan.CheckBatchAsync(["missing", "available"], (batch, _) =>
        {
            if (batch.Contains("missing")) throw new UsenetArticleNotFoundException("missing");
            return Task.CompletedTask;
        }, default);
        var stored = JsonSerializer.Serialize(scan.MissingArticles);
        var resumed = new HealthDamageScan(JsonSerializer.Deserialize<string[]>(stored));
        await resumed.CheckBatchAsync(["another-missing"], (_, _) => throw new UsenetArticleNotFoundException("another-missing"), default);
        Assert.Equal(["another-missing", "missing"], resumed.MissingArticles);
    }

    [Fact]
    public async Task ResumedSuccessfulBatchClearsOnlyMissingEvidenceItRechecks()
    {
        // An interrupted run saved the prefix through "earlier-missing", while
        // a later lane had already reported "now-available" missing.
        var resumed = new HealthDamageScan(["earlier-missing", "now-available"]);
        await resumed.CheckBatchAsync(["now-available", "still-missing"], (batch, _) =>
        {
            if (batch.Contains("still-missing")) throw new UsenetArticleNotFoundException("still-missing");
            return Task.CompletedTask;
        }, default);

        Assert.Equal(["earlier-missing", "still-missing"], resumed.MissingArticles);
        Assert.Equal(2, resumed.CheckedCount);
    }

    [Fact]
    public async Task ResumedTimeoutPreservesMissingEvidence()
    {
        var resumed = new HealthDamageScan(["missing"]);
        await Assert.ThrowsAsync<TimeoutException>(() => resumed.CheckBatchAsync(
            ["missing"], (_, _) => throw new TimeoutException(), default));

        Assert.Equal(["missing"], resumed.MissingArticles);
        Assert.Equal(0, resumed.CheckedCount);
    }

    [Fact]
    public async Task TimeoutDoesNotBecomeAMissingArticleOrCompletedBatch()
    {
        var scan = new HealthDamageScan();
        var progress = 0;
        await Assert.ThrowsAsync<TimeoutException>(() => BackgroundHealthVerifier.CheckAsync(
            ["missing", "timeout"], 0, 1, 2,
            (batch, ct) => scan.CheckBatchAsync(batch, (part, _) =>
            {
                if (part.Contains("missing")) throw new UsenetArticleNotFoundException("missing");
                throw new TimeoutException();
            }, ct), (value, _) => { progress = value; return Task.CompletedTask; }, default));
        Assert.Equal(0, progress);
        Assert.Equal(["missing"], scan.MissingArticles);
    }

    [Fact]
    public async Task LiveCountAdvancesWhileAnEarlierLaneBlocksTheCheckpoint()
    {
        var scan = new HealthDamageScan();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = 0;
        var run = BackgroundHealthVerifier.CheckAsync(["a", "b", "c", "d", "e", "f"], 0, 2, 3,
            async (batch, ct) =>
            {
                await scan.CheckBatchAsync(batch, async (part, token) =>
                {
                    if (part.Contains("a")) await release.Task.WaitAsync(token);
                }, ct);
                if (batch.Contains("d")) fastDone.SetResult();
            }, (value, _) => { saved = value; return Task.CompletedTask; }, default);
        try
        {
            await fastDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, saved);
            Assert.Equal(3, scan.CheckedCount);
        }
        finally { release.TrySetResult(); await run; }
        Assert.Equal(6, saved);
        Assert.Equal(6, scan.CheckedCount);
        await scan.CheckBatchAsync(["a", "b"], (_, _) => Task.CompletedTask, default);
        Assert.Equal(6, scan.CheckedCount); // Retries cannot inflate progress.
    }

    [Fact]
    public void LiveProgressIsMonotonicAndCannotLeakBetweenRuns()
    {
        var coordinator = new HealthRecheckCoordinator(null!, null!, null!, null!);
        using var cancellation = new CancellationTokenSource();
        var first = Guid.NewGuid();
        coordinator.Start(first, cancellation);
        coordinator.ReportProgress(first, 20, 100);
        coordinator.ReportProgress(first, 10, 100); // An older concurrent callback arrives late.
        Assert.Equal(20, coordinator.Progress(first)!.Value.Checked);
        coordinator.Finish();
        var second = Guid.NewGuid();
        coordinator.Start(second, cancellation);
        coordinator.ReportProgress(first, 100, 100);
        Assert.Null(coordinator.Progress(second));
        coordinator.ReportProgress(second, 200, 100);
        Assert.Equal(100, coordinator.Progress(second)!.Value.Checked);
    }

    [Fact]
    public void FreshRecheckClearsOldMissingEvidence()
    {
        var job = new NzbWebDAV.Database.Models.HealthCheckJob { MissingArticleIdsJson = "[\"old\"]", CheckedSegments = 10 };
        HealthCheckService.ResetJob(job, "/file", true, false);
        Assert.Equal("[]", job.MissingArticleIdsJson);
        Assert.Equal(0, job.CheckedSegments);
    }

    [Fact]
    public async Task MigrationPreservesExistingJobsAndInitializesMissingEvidence()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE HealthCheckJobs (CheckedSegments INTEGER); INSERT INTO HealthCheckJobs VALUES (8704);";
        await command.ExecuteNonQueryAsync();
        foreach (var operation in new NzbWebDAV.Database.Migrations.AddHealthDamageScan().UpOperations
            .Cast<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
        {
            command.CommandText = operation.Sql;
            await command.ExecuteNonQueryAsync();
        }
        command.CommandText = "SELECT MissingArticleIdsJson FROM HealthCheckJobs WHERE CheckedSegments = 8704";
        Assert.Equal("[]", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task CancellationAndUnexpectedArticleIdsAreNotSwallowed()
    {
        var scan = new HealthDamageScan();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan.CheckBatchAsync(
            ["article"], (_, _) => Task.CompletedTask, cancelled.Token));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => scan.CheckBatchAsync(
            ["article"], (_, _) => throw new UsenetArticleNotFoundException("unknown"), default));
        Assert.IsType<UsenetArticleNotFoundException>(error.InnerException);
        Assert.Empty(scan.MissingArticles);
    }

    [Fact]
    public async Task ResumedScanAlreadyAtThresholdStopsImmediately()
    {
        var existing = Enumerable.Range(0, 50).Select(i => $"miss-{i}").ToArray();
        var scan = new HealthDamageScan(existing);
        var asked = 0;
        var stopped = await scan.ScanAsync(["next-1", "next-2"], 0, 2, 2, 50,
            (_, _) => { Interlocked.Increment(ref asked); return Task.CompletedTask; },
            (_, _) => Task.CompletedTask, default);
        Assert.True(stopped);
        Assert.Equal(0, asked);
        Assert.Equal(50, scan.MissingCount);
    }
}
