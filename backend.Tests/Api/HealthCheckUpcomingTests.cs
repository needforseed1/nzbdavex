using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetHealthCheckUpcoming;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Api;

public class HealthCheckUpcomingTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private DavDatabaseContext _db = null!;
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 15, 0, 0, TimeSpan.Zero);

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
    public async Task SummarizesDueNowAndNext24HoursGroupedByNzbInExecutionOrder()
    {
        var activeNzb = Guid.NewGuid();
        var manualNzb = Guid.NewGuid();
        var queuedNzb = Guid.NewGuid();
        var mixedPackNzb = Guid.NewGuid();
        var initialNzb = Guid.NewGuid();
        var upcomingNzb = Guid.NewGuid();
        var farFutureNzb = Guid.NewGuid();
        var skippedNzb = Guid.NewGuid();
        var retiredNzb = Guid.NewGuid();

        var activeFile = AddFile("active.mkv", activeNzb, 1_000, Now.AddDays(5));
        var manualFile = AddFile("manual.mkv", manualNzb, 2_000, Now.AddDays(5));
        var queuedFile = AddFile("queued.mkv", queuedNzb, 3_000, Now.AddDays(5));
        var initialFile = AddFile("initial.mkv", initialNzb, 4_000, null);
        var packDue = AddFile("Show.S01E01.mkv", mixedPackNzb, 5_000, Now.AddMinutes(-30));
        var packUpcoming = AddFile("Show.S01E02.mkv", mixedPackNzb, 6_000, Now.AddHours(6));
        var upcomingFile = AddFile("upcoming.mkv", upcomingNzb, 7_000, Now.AddHours(12));
        AddFile("far-future.mkv", farFutureNzb, 8_000, Now.AddDays(3));
        var skippedFile = AddFile("unlinked.mkv", skippedNzb, 9_000, Now.AddHours(-1));
        var retiredFile = AddFile("retired.mkv", retiredNzb, 10_000, Now.AddHours(-1));

        var activeJob = AddPendingJob(activeFile, manual: false, requestedAt: 100);
        AddPendingJob(manualFile, manual: true, requestedAt: 200);
        AddPendingJob(queuedFile, manual: false, requestedAt: 150);
        _db.HealthRecoveries.Add(new HealthRecovery
        {
            DavItemId = retiredFile.Id, SourceNzbId = retiredNzb, Scope = "Movie",
            ResultId = Guid.NewGuid(), RunId = Guid.NewGuid(), State = "Replaced",
        });
        await _db.SaveChangesAsync();

        AddPendingJob(skippedFile, manual: true, requestedAt: 300);
        await _db.SaveChangesAsync();
        var skipped = new HashSet<Guid> { skippedFile.Id };
        var full = await GetHealthCheckUpcomingController.QueryAsync(
            new DavDatabaseClient(_db), automaticEnabled: true, activeJob.RunId, skipped,
            new GetHealthCheckUpcomingRequest { Scope = "24h", PageSize = 30 }, Now);

        Assert.True(full.AutomaticEnabled);
        // Due now: active (1k) + manual (2k) + queued (3k) + initial (4k) + packDue (5k) = 5 NZBs, 5 files, 15,000 bytes.
        Assert.Equal(new(5, 5, 15_000), full.DueNow);
        // Next 24h: packUpcoming (6k) + upcoming (7k) = 2 NZBs, 2 files, 13,000 bytes.
        Assert.Equal(new(2, 2, 13_000), full.Next24Hours);
        // Grouped across Due + 24h: 6 distinct NZBs (mixedPackNzb combines packDue + packUpcoming).
        Assert.Equal(6, full.TotalCount);
        Assert.Equal(
            ["Checking", "Manual", "Queued", "Initial", "Due", "Upcoming"],
            full.Items.Select(x => x.Status).ToArray());

        var mixedRow = Assert.Single(full.Items, x => x.GroupKey == mixedPackNzb.ToString("D"));
        Assert.Equal(2, mixedRow.FileCount);
        Assert.Equal(1, mixedRow.DueFileCount);
        Assert.Equal(11_000, mixedRow.TotalBytes);
        Assert.Equal("Due", mixedRow.Status);
        Assert.Equal(packDue.NextHealthCheck, mixedRow.NextCheckAt);

        // Due-only scope returns only due files/NZBs.
        var dueOnly = await GetHealthCheckUpcomingController.QueryAsync(
            new DavDatabaseClient(_db), automaticEnabled: true, activeJob.RunId, skipped,
            new GetHealthCheckUpcomingRequest { Scope = "due", PageSize = 30 }, Now);
        Assert.Equal(5, dueOnly.TotalCount);
        var mixedDueRow = Assert.Single(dueOnly.Items, x => x.GroupKey == mixedPackNzb.ToString("D"));
        Assert.Equal(1, mixedDueRow.FileCount);
        Assert.Equal(5_000, mixedDueRow.TotalBytes);

        // Summary-only omits paged items while preserving totals.
        var summary = await GetHealthCheckUpcomingController.QueryAsync(
            new DavDatabaseClient(_db), automaticEnabled: true, activeJob.RunId, skipped,
            new GetHealthCheckUpcomingRequest { Scope = "24h", SummaryOnly = true }, Now);
        Assert.Equal(full.DueNow, summary.DueNow);
        Assert.Equal(full.Next24Hours, summary.Next24Hours);
        Assert.Equal(6, summary.TotalCount);
        Assert.Empty(summary.Items);

        // When automatic checks are disabled, only manual pending jobs are reported.
        var disabled = await GetHealthCheckUpcomingController.QueryAsync(
            new DavDatabaseClient(_db), automaticEnabled: false, activeJob.RunId, skipped,
            new GetHealthCheckUpcomingRequest { Scope = "24h", PageSize = 30 }, Now);
        Assert.False(disabled.AutomaticEnabled);
        Assert.Equal(new(1, 1, 2_000), disabled.DueNow);
        Assert.Equal(new(0, 0, 0), disabled.Next24Hours);
        var onlyManual = Assert.Single(disabled.Items);
        Assert.Equal("Manual", onlyManual.Status);
    }

    [Theory]
    [InlineData("scope=7d")]
    [InlineData("offset=-1")]
    [InlineData("pageSize=0")]
    [InlineData("pageSize=101")]
    public void RequestRejectsInvalidQueryParameters(string query)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?" + query);
        Assert.Throws<BadHttpRequestException>(() => new GetHealthCheckUpcomingRequest(context));
    }

    private DavItem AddFile(string name, Guid nzbId, long size, DateTimeOffset? nextCheck)
    {
        var item = new DavItem
        {
            Id = Guid.NewGuid(),
            ParentId = Guid.NewGuid(),
            IdPrefix = name[..1],
            Name = name,
            Type = DavItem.ItemType.UsenetFile,
            SubType = DavItem.ItemSubType.NzbFile,
            Path = $"/content/movies/{nzbId:N}/{name}",
            FileSize = size,
            NzbBlobId = nzbId,
            ReleaseDate = Now.AddDays(-10),
            NextHealthCheck = nextCheck,
        };
        _db.Items.Add(item);
        return item;
    }

    private HealthCheckJob AddPendingJob(DavItem item, bool manual, long requestedAt)
    {
        var job = new HealthCheckJob { DavItemId = item.Id };
        HealthCheckService.ResetJob(job, item.Path, manual, false);
        job.RequestedAt = requestedAt;
        _db.HealthCheckJobs.Add(job);
        return job;
    }
}
