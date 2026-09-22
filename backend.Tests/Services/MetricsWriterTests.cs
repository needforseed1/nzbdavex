using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services.Metrics;

namespace NzbWebDAV.Tests.Services;

public class MetricsWriterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCommitRetainsRecordsAndRetryDoesNotDuplicateCommittedRows(bool failAfterCommit)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var failure = new CommitFailure(failAfterCommit);
        var options = new DbContextOptionsBuilder<MetricsDbContext>()
            .UseSqlite(connection).AddInterceptors(failure).Options;
        await using (var setup = new MetricsDbContext(options)) await setup.Database.EnsureCreatedAsync();
        using var writer = new MetricsWriter(() => new MetricsDbContext(options));
        var sessionId = Guid.NewGuid();
        writer.RecordFetch(new SegmentFetch { Provider = "primary", At = 1, Bytes = 100 });
        writer.RecordEvent(new MetricEvent { Kind = "test", At = 1 });
        writer.RecordSession(new ReadSession { Id = sessionId, Path = "/test", StartedAt = 1 });
        writer.RecordFailoverMiss(new FailoverMiss { FromProvider = "primary", ToProvider = "backup", At = 1 });
        failure.Enabled = true;

        await Assert.ThrowsAsync<IOException>(() => writer.FlushAsync());

        Assert.Equal(1, writer.Stats.QueuedFetches);
        Assert.Equal(1, writer.Stats.QueuedEvents);
        Assert.Equal(1, writer.Stats.QueuedSessions);
        Assert.Equal(1, writer.Stats.QueuedFailoverMisses);
        writer.RecordFetch(new SegmentFetch { Provider = "primary", At = 2, Bytes = 200 });
        await writer.FlushAsync();
        await writer.FlushAsync();

        await using var verify = new MetricsDbContext(options);
        var bytes = await verify.SegmentFetches.OrderBy(row => row.At).Select(row => row.Bytes).ToArrayAsync();
        Assert.Equal([100L, 200L], bytes);
        Assert.Equal(1, await verify.MetricEvents.CountAsync());
        Assert.Equal(sessionId, (await verify.ReadSessions.SingleAsync()).Id);
        Assert.Equal(1, await verify.FailoverMisses.CountAsync());
        Assert.Equal(0, writer.Stats.QueuedFetches);
        Assert.Equal(0, writer.Stats.QueuedEvents);
        Assert.Equal(0, writer.Stats.QueuedSessions);
        Assert.Equal(0, writer.Stats.QueuedFailoverMisses);
        Assert.Equal(0, writer.Stats.DroppedFetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDrainsMoreThanOneBatch(bool cancelStartup)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>().UseSqlite(connection).Options;
        await using (var setup = new MetricsDbContext(options)) await setup.Database.EnsureCreatedAsync();
        using var writer = new MetricsWriter(() => new MetricsDbContext(options));
        for (var i = 0; i < 4_001; i++) writer.RecordEvent(new MetricEvent { At = i, Kind = "test" });

        using var startup = new CancellationTokenSource();
        if (cancelStartup) startup.Cancel();
        await writer.StartAsync(startup.Token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await writer.StopAsync(timeout.Token);

        await using var verify = new MetricsDbContext(options);
        Assert.Equal(4_001, await verify.MetricEvents.CountAsync());
        Assert.Equal(0, writer.Stats.QueuedEvents);
    }

    [Fact]
    public async Task ExpiredShutdownDoesNotStartAFallbackDatabaseWrite()
    {
        var contextsCreated = 0;
        using var writer = new MetricsWriter(() =>
        {
            contextsCreated++;
            throw new InvalidOperationException("The stop deadline has expired.");
        });
        writer.RecordEvent(new MetricEvent { Kind = "test" });
        await writer.StartAsync(new CancellationToken(canceled: true));

        await writer.StopAsync(new CancellationToken(canceled: true));

        Assert.Equal(0, contextsCreated);
        Assert.Equal(1, writer.Stats.QueuedEvents);
    }

    [Fact]
    public async Task StopDeadlineDoesNotWaitForOrDuplicateAnInFlightFallbackDrain()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>().UseSqlite(connection).Options;
        await using (var setup = new MetricsDbContext(options)) await setup.Database.EnsureCreatedAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var contextsCreated = 0;
        using var writer = new MetricsWriter(() =>
        {
            Interlocked.Increment(ref contextsCreated);
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test drain was not released.");
            return new MetricsDbContext(options);
        });
        writer.RecordEvent(new MetricEvent { Kind = "test" });
        await writer.StartAsync(new CancellationToken(canceled: true));
        using var stopping = new CancellationTokenSource();
        try
        {
            var stop = writer.StopAsync(stopping.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            stopping.Cancel();
            await stop.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, writer.Stats.QueuedEvents);
        }
        finally
        {
            release.Set();
            await writer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(1, contextsCreated);
        Assert.Equal(0, writer.Stats.QueuedEvents);
        await using var verify = new MetricsDbContext(options);
        Assert.Equal(1, await verify.MetricEvents.CountAsync());
    }

    [Fact]
    public void ConcurrentProducersRespectTheMemoryBoundAndReportDroppedRecords()
    {
        using var writer = new MetricsWriter();
        Parallel.For(0, 20_000, i => writer.RecordEvent(new MetricEvent { At = i, Kind = "test" }));

        Assert.Equal(10_000, writer.Stats.QueuedEvents);
        Assert.Equal(10_000, writer.Stats.DroppedEvents);
    }

    private sealed class CommitFailure(bool failAfterCommit) : DbTransactionInterceptor
    {
        public bool Enabled { get; set; }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!failAfterCommit) ThrowOnce();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (failAfterCommit) ThrowOnce();
            return Task.CompletedTask;
        }

        private void ThrowOnce()
        {
            if (!Enabled) return;
            Enabled = false;
            throw new IOException("Injected commit failure");
        }
    }
}
