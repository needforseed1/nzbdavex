using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Middlewares;
using NzbWebDAV.Services;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Services;

public class HealthCheckQueueTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private DavDatabaseContext _db = null!;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task FailureQueuesOnlySiblingsThatAreDueForEvidence()
    {
        var nzb = Guid.NewGuid();
        var failed = File("failed", nzb, Now);
        var stale = File("stale", nzb, Now.AddDays(-6));
        var recent = File("recent", nzb, Now.AddHours(-2));
        var queued = File("queued", nzb, Now.AddDays(-6));
        var unlinked = File("unlinked", nzb, Now.AddDays(-6));
        var deferred = File("deferred", nzb, Now.AddDays(-6), next: Now.AddHours(20));
        var otherNzb = File("other", Guid.NewGuid(), Now.AddDays(-6));
        var checkpoint = Job(queued, "Pending");
        checkpoint.CheckedSegments = 500;
        Job(deferred, "Cancelled");
        await _db.SaveChangesAsync();

        Assert.Equal(1, await HealthCheckQueue.QueueSiblingsAsync(_db, failed, new HashSet<Guid> { unlinked.Id }, default));

        var jobs = await _db.HealthCheckJobs.AsNoTracking().ToDictionaryAsync(x => x.DavItemId);
        Assert.Equal("Pending", jobs[stale.Id].State);
        Assert.False(jobs[stale.Id].Manual);
        Assert.Equal(500, jobs[queued.Id].CheckedSegments); // Existing work keeps its checkpoint.
        Assert.Equal("Cancelled", jobs[deferred.Id].State);
        Assert.False(jobs.ContainsKey(recent.Id));
        Assert.False(jobs.ContainsKey(unlinked.Id));
        Assert.False(jobs.ContainsKey(otherNzb.Id));
        Assert.False(jobs.ContainsKey(failed.Id));
    }

    [Theory]
    [InlineData(new HealthResult[0], 7, 1)]
    [InlineData(new[] { HealthResult.Healthy }, 7, 1)]
    [InlineData(new[] { HealthResult.Healthy, HealthResult.Unhealthy }, 7, 3)]
    [InlineData(new[] { HealthResult.Unhealthy, HealthResult.Unverified, HealthResult.Unhealthy }, 7, 30)]
    [InlineData(new[] { HealthResult.Unhealthy, HealthResult.Unhealthy }, 45, 45)]
    [InlineData(new[] { HealthResult.Unhealthy, HealthResult.Unhealthy, HealthResult.Healthy }, 7, 1)]
    [InlineData(new[] { HealthResult.Unhealthy }, 2, 3)]
    public async Task RepeatedFailuresBackOffToThirtyDaysOrLongerInterval(HealthResult[] history, int intervalDays, int expectedDays)
    {
        var file = File("file", Guid.NewGuid(), Now);
        for (var i = 0; i < history.Length; i++)
            _db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
                CreatedAt = Now.AddDays(i - history.Length), Result = history[i] });
        await _db.SaveChangesAsync();

        Assert.Equal(TimeSpan.FromDays(expectedDays),
            await HealthCheckService.UnhealthyRetryDelayAsync(_db, file.Id, intervalDays, default));
    }

    [Theory]
    [InlineData(new HealthResult[0], false, 1)]
    [InlineData(new[] { HealthResult.Healthy }, false, 1)]
    [InlineData(new[] { HealthResult.Unverified }, false, 6)]
    [InlineData(new[] { HealthResult.Unverified, HealthResult.Unverified }, false, 24)]
    [InlineData(new[] { HealthResult.Unverified, HealthResult.Healthy }, false, 1)]
    [InlineData(new HealthResult[0], true, 24)]
    public async Task RepeatedUnverifiedChecksBackOffAndUnusableMetadataSkipsTo24Hours(
        HealthResult[] history, bool invalidMetadata, int expectedHours)
    {
        var file = File("unverified", Guid.NewGuid(), Now);
        for (var i = 0; i < history.Length; i++)
            _db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
                CreatedAt = Now.AddHours(i - history.Length), Result = history[i] });
        await _db.SaveChangesAsync();

        Exception error = invalidMetadata ? new InvalidDataException("File has no usable article metadata.") : new TimeoutException("timeout");
        Assert.Equal(TimeSpan.FromHours(expectedHours),
            await HealthCheckSchedule.UnverifiedRetryDelayAsync(_db, file.Id, error, default));
    }

    [Fact]
    public async Task PlaybackMissQueuesOneCheckUnlessTheFileIsKnownDamaged()
    {
        var file = File("playing", Guid.NewGuid(), Now.AddDays(-3));
        var damaged = File("damaged", Guid.NewGuid(), Now.AddDays(-1));
        _db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = damaged.Id,
            Path = damaged.Path, CreatedAt = Now, Result = HealthResult.Unhealthy });
        await _db.SaveChangesAsync();
        var stats = new PlaybackSessionStats();
        var reads = new ActiveReadRegistry();
        var session = reads.GetOrCreate(file.Path, "client", file.Name, null);
        reads.UpdateContentIds(session, file.Id, null);
        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "repair.enable", ConfigValue = "true" }]);
        var service = new PlaybackDamageRecheckService(stats, reads,
            new HealthRecheckCoordinator(config, null!, null!, null!));
        stats.ArticleMissing += service.OnArticleMissing;

        stats.RecordZeroFill(session, 750_000);
        stats.RecordZeroFill(session, 750_000, isNewSegment: false);
        stats.RecordZeroFill(session, 750_000);
        Assert.True(service.TryReadQueued(out var queued));
        Assert.False(service.TryReadQueued(out _)); // Repeats within the grace period are dropped.
        Assert.Equal(file.Id, queued);

        Assert.True(await service.QueueAsync(_db, file.Id, default));
        var job = await _db.HealthCheckJobs.AsNoTracking().SingleAsync();
        Assert.Equal(("Pending", false), (job.State, job.Manual));
        Assert.False(await service.QueueAsync(_db, damaged.Id, default));
    }

    [Fact]
    public async Task ConflictingPlaybackQueuesOnceAndRequiresMatchingContentBeforeHealthCanRecover()
    {
        var file = File("conflicting", Guid.NewGuid(), Now);
        var coordinator = new HealthRecheckCoordinator(new ConfigManager(), null!, null!, null!);
        var notifications = new List<Guid>();
        coordinator.ContentChecks.Reported += notifications.Add;
        var middleware = new ExceptionMiddleware(_ =>
            throw new ArticleContentMismatchException("first", 40_000_000, 53), coordinator);
        for (var i = 0; i < 3; i++)
        {
            var context = new DefaultHttpContext();
            context.Items["DavItem"] = file;
            await middleware.InvokeAsync(context);
            Assert.Equal(404, context.Response.StatusCode);
        }
        Assert.Equal([file.Id], notifications);

        var checks = coordinator.ContentChecks;
        var seen = new List<(string, long, int)>();
        Task Verify(string segment, long size, int count, CancellationToken ct)
        {
            seen.Add((segment, size, count));
            if (seen.Count == 1) throw new UsenetArticleNotFoundException(segment);
            return Task.CompletedTask;
        }
        var segments = new[] { "first", "second" };
        await checks.VerifyAsync(Guid.NewGuid(), segments, Verify, default);
        Assert.Empty(seen);
        var failure = await Assert.ThrowsAsync<IOException>(() => checks.VerifyAsync(file.Id, segments, Verify, default));
        Assert.Equal(HealthResult.Unverified, HealthCheckService.IncompleteVerdict(0, failure).Result);
        Assert.DoesNotContain("first", failure.Message);
        await checks.VerifyAsync(file.Id, segments, Verify, default);
        await checks.VerifyAsync(file.Id, segments, Verify, default);
        Assert.Equal(2, seen.Count);
        Assert.All(seen, entry => Assert.Equal(("first", 40_000_000L, 53), entry));
    }

    [Fact]
    public async Task PlaybackRechecksSkipUnlinkedFiles()
    {
        var file = File("unlinked", Guid.NewGuid(), Now);
        await _db.SaveChangesAsync();
        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "repair.enable", ConfigValue = "true" }]);
        var service = new PlaybackDamageRecheckService(new PlaybackSessionStats(), new ActiveReadRegistry(),
            new HealthRecheckCoordinator(config, null!, null!, null!),
            new HealthCheckLinkFilter(config, new HashSet<Guid> { file.Id }));
        Assert.False(await service.QueueAsync(_db, file.Id, default));
        Assert.Empty(await _db.HealthCheckJobs.ToListAsync());
    }

    [Fact]
    public async Task PlaybackMissDoesNotQueueWhenAutomaticChecksAreDisabled()
    {
        var file = File("playing", Guid.NewGuid(), Now.AddDays(-3));
        await _db.SaveChangesAsync();
        var stats = new PlaybackSessionStats();
        var reads = new ActiveReadRegistry();
        var session = reads.GetOrCreate(file.Path, "client", file.Name, null);
        reads.UpdateContentIds(session, file.Id, null);
        var service = new PlaybackDamageRecheckService(stats, reads,
            new HealthRecheckCoordinator(new ConfigManager(), null!, null!, null!));
        stats.ArticleMissing += service.OnArticleMissing;

        stats.RecordZeroFill(session, 750_000);
        Assert.False(service.TryReadQueued(out _));
        Assert.False(await service.QueueAsync(_db, file.Id, default));
        Assert.Empty(await _db.HealthCheckJobs.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task PlaybackMissUsesInsertionOrderForSameSecondHealthResults()
    {
        var file = File("rechecked", Guid.NewGuid(), Now);
        var sameSecond = DateTimeOffset.FromUnixTimeSeconds(Now.ToUnixTimeSeconds());
        // Older Unhealthy followed by newer Healthy at the same second.
        _db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id,
            Path = file.Path, CreatedAt = sameSecond, Result = HealthResult.Unhealthy });
        await _db.SaveChangesAsync();
        _db.HealthCheckResults.Add(new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id,
            Path = file.Path, CreatedAt = sameSecond, Result = HealthResult.Healthy });
        await _db.SaveChangesAsync();

        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "repair.enable", ConfigValue = "true" }]);
        var service = new PlaybackDamageRecheckService(new PlaybackSessionStats(), new ActiveReadRegistry(),
            new HealthRecheckCoordinator(config, null!, null!, null!));

        Assert.True(await service.QueueAsync(_db, file.Id, default));
        Assert.Single(await _db.HealthCheckJobs.AsNoTracking().ToListAsync());
    }

    private DavItem File(string name, Guid nzb, DateTimeOffset lastCheck, DateTimeOffset? next = null)
    {
        var item = new DavItem { Id = Guid.NewGuid(), ParentId = Guid.NewGuid(), IdPrefix = name[..1], Name = $"{name}.mkv",
            Type = DavItem.ItemType.UsenetFile, Path = $"/content/movies/{name}.mkv", NzbBlobId = nzb,
            LastHealthCheck = lastCheck, NextHealthCheck = next ?? lastCheck.AddDays(7) };
        _db.Items.Add(item);
        return item;
    }

    private HealthCheckJob Job(DavItem item, string state)
    {
        var job = new HealthCheckJob { DavItemId = item.Id };
        HealthCheckService.ResetJob(job, item.Path, false, false);
        job.State = state;
        _db.HealthCheckJobs.Add(job);
        return job;
    }
}
