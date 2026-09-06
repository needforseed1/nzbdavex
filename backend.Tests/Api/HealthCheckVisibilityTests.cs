using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Api.Controllers.GetHealthCheckHistory;
using NzbWebDAV.Api.Controllers.GetHealthCheckQueue;
using NzbWebDAV.Database.Models;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Api;

public class HealthCheckVisibilityTests
{
    [Fact]
    public async Task SuccessfulRecheckClearsEarlierFailureEvenWithinTheSameSecond()
    {
        await using var db = await TestDatabase.Create();
        var item = await db.AddFile("recovered");
        await db.AddResult(item, HealthResult.Unhealthy, "ffffffff-ffff-ffff-ffff-ffffffffffff");
        var success = await db.AddResult(item, HealthResult.Healthy, "00000000-0000-0000-0000-000000000001");

        Assert.Empty(await HealthCheckQueries.VisibleResults(db.Results, false).ToListAsync());
        Assert.Empty(await HealthCheckQueries.VisibleFiles(db.Items, db.Results, false).ToListAsync());
        Assert.Equal(success.Id, (await HealthCheckQueries.VisibleResults(db.Results, true).SingleAsync()).Id);
        Assert.Equal(item.Id, (await HealthCheckQueries.VisibleFiles(db.Items, db.Results, true).SingleAsync()).Id);
        Assert.Equal(2, await db.Results.CountAsync()); // Preserve history for aggregate statistics.
    }

    [Fact]
    public async Task NewFailureReappearsAndRepeatedFailuresProduceOneLatestEntry()
    {
        await using var db = await TestDatabase.Create();
        var item = await db.AddFile("failing");
        await db.AddResult(item, HealthResult.Healthy);
        await db.AddResult(item, HealthResult.Unhealthy);
        var latest = await db.AddResult(item, HealthResult.Unverified);

        Assert.Equal(latest.Id, (await HealthCheckQueries.VisibleResults(db.Results, false).SingleAsync()).Id);
        Assert.Equal(item.Id, (await HealthCheckQueries.VisibleFiles(db.Items, db.Results, false).SingleAsync()).Id);
    }

    [Fact]
    public async Task FilteringPrecedesPageLimitsOffsetsAndCounts()
    {
        await using var db = await TestDatabase.Create();
        var healthy = await db.AddFile("a-healthy");
        var failed = await db.AddFile("b-failed");
        var unverified = await db.AddFile("c-unverified");
        var uncheckedItem = await db.AddFile("d-unchecked");
        var failedResult = await db.AddResult(failed, HealthResult.Unhealthy);
        await db.AddResult(unverified, HealthResult.Unverified);
        await db.AddResult(healthy, HealthResult.Healthy, seconds: 5);

        var files = HealthCheckQueries.VisibleFiles(db.Items, db.Results, false);
        Assert.Equal(3, await files.CountAsync());
        Assert.Equal(unverified.Id, (await files.OrderBy(x => x.Name).Skip(1).Take(1).SingleAsync()).Id);
        Assert.Contains(await files.ToListAsync(), x => x.Id == uncheckedItem.Id);
        Assert.Equal(4, await HealthCheckQueries.VisibleFiles(db.Items, db.Results, true).CountAsync());

        var results = HealthCheckQueries.VisibleResults(db.Results, false);
        Assert.Equal(2, await results.CountAsync());
        Assert.Equal(failedResult.Id, (await results.OrderBy(x => x.Path).Take(1).SingleAsync()).Id);
        Assert.Equal(3, await HealthCheckQueries.VisibleResults(db.Results, true).CountAsync());
    }

    [Fact]
    public async Task ConfirmedReplacementsMoveToDedicatedListWithoutRewritingFailure()
    {
        await using var db = await TestDatabase.Create();
        var repaired = await db.AddFile("repaired");
        var completed = await db.AddResult(repaired, HealthResult.Unhealthy);
        completed.RepairStatus = RepairAction.Replaced;
        db.Recoveries.Add(new HealthRecovery { DavItemId = repaired.Id, ResultId = completed.Id,
            SourceNzbId = Guid.NewGuid(), State = "Replaced" });
        completed.Message = "Confirmed missing article. Replacement needs attention.";
        var pending = await db.AddFile("pending");
        var failure = await db.AddResult(pending, HealthResult.Unhealthy);
        // Old destructive repair attempts are not proof of a verified replacement.
        failure.RepairStatus = RepairAction.Repaired;
        await db.SaveChangesAsync();

        Assert.Equal(failure.Id, (await HealthCheckQueries.VisibleResults(db.Results, false).SingleAsync()).Id);
        var replacements = HealthCheckQueries.RepairedResults(db.Results, db.Recoveries);
        Assert.Equal(1, await replacements.CountAsync());
        Assert.Equal(completed.Id, (await replacements.OrderBy(x => x.CreatedAt).Take(1).SingleAsync()).Id);
        Assert.Empty(await replacements.OrderBy(x => x.CreatedAt).Skip(1).Take(1).ToListAsync());
        Assert.Equal(2, await HealthCheckQueries.VisibleResults(db.Results, true).CountAsync());
        Assert.Equal(HealthResult.Unhealthy, completed.Result);
        Assert.Contains("missing article", completed.Message);

        db.Items.Remove(repaired); // History remains visible after archived file cleanup.
        await db.SaveChangesAsync();
        Assert.Equal(completed.Id, (await replacements.SingleAsync()).Id);
    }

    [Fact]
    public async Task SeasonPackAppearsOnceBeforeCountingAndPagingEvenAfterFileCleanup()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var episodes = new List<DavItem>();
        HealthCheckResult? anchor = null;
        for (var episode = 1; episode <= 5; episode++)
        {
            var file = await db.AddFile($"House.S08/episode-{episode}");
            file.NzbBlobId = source;
            episodes.Add(file);
            var result = await db.AddResult(file, HealthResult.Unhealthy, seconds: episode);
            result.RepairStatus = RepairAction.Replaced;
            anchor ??= result;
        }
        db.Recoveries.Add(new HealthRecovery { DavItemId = episodes[0].Id, ResultId = anchor!.Id,
            SourceNzbId = source, State = "Replaced" });
        // Identical display name, different NZB: must remain a separate recovery.
        var other = await db.AddFile("House.S08/episode-1");
        var otherResult = await db.AddResult(other, HealthResult.Unhealthy, seconds: 10);
        otherResult.RepairStatus = RepairAction.Replaced;
        db.Recoveries.Add(new HealthRecovery { DavItemId = other.Id, ResultId = otherResult.Id,
            SourceNzbId = Guid.NewGuid(), State = "Replaced" });
        var partial = await db.AddFile("partial");
        var partialResult = await db.AddResult(partial, HealthResult.Unhealthy);
        db.Recoveries.Add(new HealthRecovery { DavItemId = partial.Id, ResultId = partialResult.Id,
            SourceNzbId = Guid.NewGuid(), State = "Partial" });
        await db.SaveChangesAsync();

        var query = HealthCheckQueries.RepairedResults(db.Results, db.Recoveries);
        Assert.Equal(2, await query.CountAsync());
        Assert.Equal(otherResult.Id, (await query.OrderByDescending(x => x.CreatedAt).Take(1).SingleAsync()).Id);
        Assert.Equal(anchor.Id, (await query.OrderByDescending(x => x.CreatedAt).Skip(1).Take(1).SingleAsync()).Id);
        db.Items.RemoveRange(episodes);
        await db.SaveChangesAsync();
        Assert.Equal(2, await query.CountAsync());
        Assert.Contains(await query.ToListAsync(), x => x.Id == anchor.Id);
    }

    [Fact]
    public async Task IssuesGroupByNzbBeforePagingAndAggregateAllRecordedArticles()
    {
        await using var db = await TestDatabase.Create();
        var source = Guid.NewGuid();
        var first = await db.AddFile("House.S07/episode-1");
        var second = await db.AddFile("House.S07/episode-2");
        var unverified = await db.AddFile("House.S07/episode-3");
        first.NzbBlobId = second.NzbBlobId = unverified.NzbBlobId = source;
        for (var i = 0; i < 60; i++)
        {
            await db.AddResult(first, HealthResult.Unhealthy, seconds: i, article: $"article-{i}@provider");
        }
        var older = await db.AddResult(second, HealthResult.Unhealthy, seconds: 65);
        older.Message = "Confirmed missing article: older@article.example. File retained; replacement needs attention.";
        var anchor = await db.AddResult(second, HealthResult.Unhealthy, seconds: 70,
            article: "article-0@provider"); // repeated across episodes
        await db.AddResult(unverified, HealthResult.Unverified, seconds: 80);
        // Same title from a different NZB must not be merged.
        var separate = await db.AddFile("House.S07/episode-1");
        separate.NzbBlobId = Guid.NewGuid();
        await db.AddResult(separate, HealthResult.Unhealthy, seconds: 90);
        var healthy = await db.AddFile("healthy");
        await db.AddResult(healthy, HealthResult.Unhealthy);
        await db.AddResult(healthy, HealthResult.Healthy);
        await db.SaveChangesAsync();

        var query = HealthCheckQueries.IssueResults(db.Results);
        Assert.Equal(2, await query.CountAsync());
        var row = await query.OrderByDescending(x => x.CreatedAt).Skip(1).Take(1).SingleAsync();
        Assert.Equal(anchor.Id, row.Id); // Confirmed failure wins over a newer unverified sibling.
        var page = new List<HealthCheckHistoryItem> { new(row.Id, row.CreatedAt, row.DavItemId,
            row.Path, row.Result, row.RepairStatus, row.Message, row.Details, null, null) };
        var enriched = await GetHealthCheckHistoryController.EnrichIssueGroups(page, db.Items, db.Results);
        var group = Assert.Single(enriched).IssueGroup!;
        Assert.Equal(61, group.ConfirmedMissingArticles); // Not truncated to 50 or latest checks.
        Assert.Equal(62, group.RecordedFailedChecks);
        Assert.Contains("older@article.example", group.Files.Single(x => x.DavItemId == second.Id).MissingArticleIds);
        Assert.Equal(2, group.Files.Count);
        Assert.Equal(3, group.FileIds.Length); // Recheck the whole source, including the unverified sibling.
        Assert.Contains(unverified.Id, group.FileIds);
        Assert.Equal(60, group.Files.Single(x => x.DavItemId == first.Id).MissingArticleIds.Count);
    }

    [Fact]
    public async Task CompleteAndInterruptedScansExposeAllConfirmedArticleIds()
    {
        await using var db = await TestDatabase.Create();
        var file = await db.AddFile("scan");
        file.NzbBlobId = Guid.NewGuid();
        var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
            Result = HealthResult.Unverified, Details = new HealthCheckDetails {
                MissingArticleIds = ["first", "second", "first"], ScanComplete = false } };
        db.Results.Add(result);
        await db.SaveChangesAsync();
        var page = new List<HealthCheckHistoryItem> { new(result.Id, result.CreatedAt, file.Id,
            file.Path, result.Result, result.RepairStatus, result.Message, result.Details, null, null) };
        var grouped = await GetHealthCheckHistoryController.EnrichIssueGroups(page, db.Items, db.Results);
        Assert.Equal(2, grouped[0].IssueGroup!.ConfirmedMissingArticles);
        Assert.Equal(["first", "second"], grouped[0].IssueGroup!.Files[0].MissingArticleIds);
        Assert.False(grouped[0].Details!.ScanComplete);
    }

    [Fact]
    public async Task MissingSourceIdentityDoesNotMergeFilesByName()
    {
        await using var db = await TestDatabase.Create();
        var first = await db.AddFile("same-title");
        var second = await db.AddFile("same-title");
        await db.AddResult(first, HealthResult.Unhealthy);
        await db.AddResult(second, HealthResult.Unhealthy);
        db.Items.Remove(first);
        await db.SaveChangesAsync();
        Assert.Equal(2, await HealthCheckQueries.IssueResults(db.Results).CountAsync());
    }

    [Fact]
    public void RepairedListRequestSupportsIndependentPagination()
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?repairedOnly=true&offset=50&pageSize=50");
        var request = new GetHealthCheckHistoryRequest(context);
        Assert.True(request.RepairedOnly);
        Assert.Equal(50, request.Offset);
        Assert.Equal(50, request.PageSize);
        Assert.False(request.IncludeSuccessful);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("invalid")]
    public void HistoryRejectsInvalidOffsets(string offset)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?offset=" + offset);
        Assert.Throws<BadHttpRequestException>(() => new GetHealthCheckHistoryRequest(context));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?includeSuccessful=false", false)]
    [InlineData("?includeSuccessful=true", true)]
    public void RequestsHideSuccessfulChecksByDefault(string query, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(query);
        Assert.Equal(expected, new GetHealthCheckHistoryRequest(context).IncludeSuccessful);
        Assert.Equal(expected, new GetHealthCheckQueueRequest(context).IncludeSuccessful);
    }

    private sealed class TestDatabase(SqliteConnection connection) : DbContext(
        new DbContextOptionsBuilder<TestDatabase>().UseSqlite(connection).Options)
    {
        public DbSet<DavItem> Items => Set<DavItem>();
        public DbSet<HealthCheckResult> Results => Set<HealthCheckResult>();
        public DbSet<HealthRecovery> Recoveries => Set<HealthRecovery>();

        public static async Task<TestDatabase> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new TestDatabase(connection);
            await db.Database.EnsureCreatedAsync();
            return db;
        }

        public async Task<DavItem> AddFile(string name)
        {
            var item = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = name, Path = $"/content/{name}", Type = DavItem.ItemType.UsenetFile };
            Items.Add(item);
            await SaveChangesAsync();
            return item;
        }

        public async Task<HealthCheckResult> AddResult(DavItem item, HealthResult result, string? id = null, int seconds = 0, string? article = null)
        {
            var entry = new HealthCheckResult
            {
                Id = id is null ? Guid.NewGuid() : Guid.Parse(id), DavItemId = item.Id, Path = item.Path,
                CreatedAt = DateTimeOffset.Parse("2026-09-05T12:00:00Z").AddSeconds(seconds), Result = result,
                Details = article is null ? null : new HealthCheckDetails { MissingArticleId = article },
            };
            Results.Add(entry);
            await SaveChangesAsync();
            return entry;
        }

        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.Entity<DavItem>().ToTable("DavItems");
            HealthRecovery.Configure(builder);
            builder.Entity<HealthCheckResult>().ToTable("HealthCheckResults");
            builder.Entity<HealthCheckResult>().Property(x => x.CreatedAt)
                .HasConversion(x => x.ToUnixTimeSeconds(), x => DateTimeOffset.FromUnixTimeSeconds(x));
            builder.Entity<HealthCheckResult>().HasIndex(x => new { x.DavItemId, x.CreatedAt });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
