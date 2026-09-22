using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NzbWebDAV.Api.Controllers.GetHealthCheckHistory;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

public class HealthCheckLoadingTests
{
    [Fact]
    public async Task OverviewStatsCoverThirtyUtcDatesIncludingToday()
    {
        await using var fixture = await Fixture.Create();
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        foreach (var (offset, result, count) in new[]
        {
            (-30, HealthCheckResult.HealthResult.Healthy, 100), // The extra day previously included.
            (-29, HealthCheckResult.HealthResult.Unverified, 4),
            (-1, HealthCheckResult.HealthResult.Unhealthy, 8),
            (0, HealthCheckResult.HealthResult.Healthy, 2),
            (1, HealthCheckResult.HealthResult.Healthy, 200), // Upper bound is exclusive.
        })
        {
            fixture.Db.HealthCheckStats.Add(new HealthCheckStat
            {
                DateStartInclusive = today.AddDays(offset),
                DateEndExclusive = today.AddDays(offset + 1),
                Result = result,
                RepairStatus = HealthCheckResult.RepairAction.None,
                Count = count,
            });
        }
        await fixture.Db.SaveChangesAsync();

        var response = await fixture.Get("?summaryOnly=true");

        Assert.Equal(14, response.Stats.Sum(x => x.Count));
        Assert.Equal(2, response.Stats.Single(x => x.Result == HealthCheckResult.HealthResult.Healthy).Count);
        Assert.Equal(4, response.Stats.Single(x => x.Result == HealthCheckResult.HealthResult.Unverified).Count);
        Assert.Equal(8, response.Stats.Single(x => x.Result == HealthCheckResult.HealthResult.Unhealthy).Count);
    }

    [Fact]
    public async Task RollingStatsIncludeTheCurrentUtcDayBucket()
    {
        await using var fixture = await Fixture.Create();
        var now = DateTimeOffset.UtcNow;
        var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        fixture.Db.HealthCheckStats.Add(new HealthCheckStat
        {
            DateStartInclusive = dayStart,
            DateEndExclusive = dayStart.AddDays(1),
            Result = HealthCheckResult.HealthResult.Healthy,
            RepairStatus = HealthCheckResult.RepairAction.None,
            Count = 3,
        });
        await fixture.Db.SaveChangesAsync();

        var stats = await new DavDatabaseClient(fixture.Db).GetHealthCheckStatsAsync(
            now.AddDays(-30), now.AddDays(1));

        Assert.Equal(3, Assert.Single(stats).Count);
    }

    [Fact]
    public async Task SummariesKeepActionTargetsWithoutLoadingHistoricalEvidence()
    {
        await using var fixture = await Fixture.Create();
        var db = fixture.Db;
        var source = Guid.NewGuid();
        var removed = File(source, "removed.mkv");
        var living = File(source, "living.mkv");
        db.Items.AddRange(removed, living);
        var anchor = Result(removed, ["old-anchor"]);
        db.HealthCheckResults.Add(anchor);
        db.HealthRecoveries.Add(new HealthRecovery { DavItemId = removed.Id, ResultId = anchor.Id,
            SourceNzbId = source, Scope = "Episode", State = "Monitoring", TargetJson = "{}" });
        var articles = Enumerable.Range(0, 3000).Select(x => $"article-{x}@test").ToArray();
        var old = Result(living, articles);
        var latest = Result(living, ["current-article"], 1);
        db.HealthCheckResults.AddRange(old, latest);
        await db.SaveChangesAsync();
        db.Items.Remove(removed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var summary = await fixture.Get("?summaryOnly=true");
        var row = Assert.Single(summary.Items);
        Assert.Equal(anchor.Id, row.Id); // Saved deletion target, not the newer sibling.
        Assert.Equal(source, row.NzbBlobId); // No retained NzbName is required.
        Assert.Null(row.Details);
        Assert.Null(row.Message);
        var group = Assert.IsType<HealthIssueGroup>(row.IssueGroup);
        Assert.Equal([living.Id], group.FileIds);
        Assert.Equal(latest.Id, group.NewRecoveryResultId);
        Assert.Null(group.ConfirmedMissingArticles); // Unknown is not zero.
        Assert.Null(group.RecordedFailedChecks);
        Assert.Empty(group.Files);
        Assert.True(JsonSerializer.Serialize(summary).Length < 2000);

        fixture.Queries.Clear();
        var detailed = await fixture.Get($"?resultId={anchor.Id}&includeStats=false");
        var full = Assert.Single(detailed.Items);
        Assert.Equal(anchor.Id, full.Id);
        Assert.Equal(group.FileIds, full.IssueGroup!.FileIds);
        Assert.Equal(group.NewRecoveryResultId, full.IssueGroup.NewRecoveryResultId);
        Assert.Equal(3002, full.IssueGroup.ConfirmedMissingArticles);
        Assert.Contains(full.IssueGroup.Files, file => file.MissingArticleIds.Contains("article-2999@test"));
        Assert.NotNull(full.Details);
        Assert.Empty(detailed.Stats);
        Assert.DoesNotContain(fixture.Queries, sql => sql.Contains("HealthCheckStats") || sql.Contains("ROW_NUMBER()"));
    }

    [Fact]
    public async Task CollapsedRepairedSectionOnlyCountsAndExpandedDetailsRetainDeletedAnchor()
    {
        await using var fixture = await Fixture.Create();
        var original = File(Guid.NewGuid(), "retired.mkv");
        var result = Result(original, ["original-failure"]);
        result.RepairStatus = HealthCheckResult.RepairAction.Replaced;
        fixture.Db.HealthCheckResults.Add(result); // Original file has already been removed.
        fixture.Db.HealthRecoveries.Add(new HealthRecovery { DavItemId = original.Id,
            ResultId = result.Id, SourceNzbId = original.NzbBlobId, Scope = "Episode", State = "Replaced" });
        await fixture.Db.SaveChangesAsync();
        fixture.Queries.Clear();

        var collapsed = await fixture.Get("?repairedOnly=true&countOnly=true");
        Assert.Equal(1, collapsed.TotalCount);
        Assert.Empty(collapsed.Items);
        Assert.Empty(collapsed.Stats);
        Assert.Contains("COUNT", Assert.Single(fixture.Queries));

        var detail = await fixture.Get($"?repairedOnly=true&resultId={result.Id}");
        Assert.Equal(result.Id, Assert.Single(detail.Items).Id);
        Assert.Equal("original-failure", detail.Items[0].Details!.MissingArticleIds.Single());
        Assert.Null(detail.Items[0].IssueGroup);
    }

    [Fact]
    public async Task MissingDetailDoesNotFallBackToAnotherCheck()
    {
        await using var fixture = await Fixture.Create();
        var file = File(Guid.NewGuid(), "other.mkv");
        fixture.Db.HealthCheckResults.Add(Result(file, ["other-evidence"]));
        await fixture.Db.SaveChangesAsync();
        var response = await fixture.Get($"?resultId={Guid.NewGuid()}");
        Assert.Equal(0, response.TotalCount);
        Assert.Empty(response.Items);
        Assert.Empty(response.Stats);
    }

    [Theory]
    [InlineData("bad-id")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void InvalidDetailIdentityIsRejected(string id)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString($"?resultId={id}");
        Assert.Throws<BadHttpRequestException>(() => new GetHealthCheckHistoryRequest(context));
    }

    private static DavItem File(Guid source, string name) => new()
    {
        Id = Guid.NewGuid(), IdPrefix = "test", NzbBlobId = source, Type = DavItem.ItemType.UsenetFile,
        Name = name, Path = $"/content/tv/season/{name}",
    };

    private static HealthCheckResult Result(DavItem file, string[] articles, int seconds = 0) => new()
    {
        Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
        CreatedAt = DateTimeOffset.UtcNow.AddSeconds(seconds), Result = HealthCheckResult.HealthResult.Unhealthy,
        Message = "Recorded failure", Details = new HealthCheckDetails { MissingArticleIds = articles, ScanComplete = true },
    };

    private sealed class Fixture(SqliteConnection connection, DavDatabaseContext db, Capture capture) : IAsyncDisposable
    {
        public DavDatabaseContext Db => db;
        public List<string> Queries => capture.Queries;

        public static async Task<Fixture> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var capture = new Capture();
            var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
                .UseSqlite(connection).AddInterceptors(capture).Options);
            await db.Database.EnsureCreatedAsync();
            capture.Queries.Clear();
            return new Fixture(connection, db, capture);
        }

        public async Task<GetHealthCheckHistoryResponse> Get(string query)
        {
            var controller = new TestController(new DavDatabaseClient(db));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            controller.Request.QueryString = new QueryString(query);
            var response = Assert.IsType<OkObjectResult>(await controller.Read());
            return Assert.IsType<GetHealthCheckHistoryResponse>(response.Value);
        }

        public async ValueTask DisposeAsync() { await db.DisposeAsync(); await connection.DisposeAsync(); }
    }

    private sealed class TestController(DavDatabaseClient db) : GetHealthCheckHistoryController(db)
    {
        public Task<IActionResult> Read() => HandleRequest();
    }

    private sealed class Capture : DbCommandInterceptor
    {
        public List<string> Queries { get; } = [];
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Queries.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
