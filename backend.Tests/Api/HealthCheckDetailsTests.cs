using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetHealthCheckHistory;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Api;

public class HealthCheckDetailsTests
{
    [Fact]
    public async Task CompletedDetailsSurvivePersistenceAndLaterRequeue()
    {
        await using var db = await TestDatabase.Create();
        var job = new HealthCheckJob { DavItemId = Guid.NewGuid() };
        HealthCheckService.ResetJob(job, "/content/movies/release/video.mkv", true, false);
        job.CheckedSegments = 128;
        job.TotalSegments = 1000;
        var details = new HealthCheckDetails
        {
            DurationMs = 4500, CheckedSegments = job.CheckedSegments, TotalSegments = job.TotalSegments,
            ConnectionLimit = 2, Manual = job.Manual, ResumedFrom = 64,
            MissingArticleId = "missing@example", ErrorType = "UsenetArticleNotFoundException",
            Providers = [new("provider", "news.example", 150, 149, 148, 1, 1, 7000)],
        };
        db.Jobs.Add(job);
        db.Results.Add(new HealthCheckResult
        {
            Id = Guid.NewGuid(), DavItemId = job.DavItemId, Path = job.Path,
            CreatedAt = DateTimeOffset.UtcNow, Result = HealthCheckResult.HealthResult.Unhealthy,
            Details = details,
        });
        await db.SaveChangesAsync();
        HealthCheckService.ResetJob(job, job.Path, false, false);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var saved = await db.Results.SingleAsync();
        Assert.Equal(JsonSerializer.Serialize(details), JsonSerializer.Serialize(saved.Details));
        Assert.Equal(0, (await db.Jobs.SingleAsync()).CheckedSegments);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(saved, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(128, json.RootElement.GetProperty("details").GetProperty("checkedSegments").GetInt32());
        Assert.False(json.RootElement.TryGetProperty("detailsJson", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid-json")]
    public void LegacyOrUnreadableDetailsAreUnavailable(string? detailsJson) =>
        Assert.Null(new HealthCheckResult { DetailsJson = detailsJson }.Details);

    [Fact]
    public async Task DownloadLinksRequireBothCurrentFileAndRetainedNzbMetadata()
    {
        await using var db = await TestDatabase.Create();
        var available = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = "video", Path = "/content/movie/video", NzbBlobId = Guid.NewGuid() };
        var missingMetadata = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = "other", Path = "/content/other/video", NzbBlobId = Guid.NewGuid() };
        db.Items.AddRange(available, missingMetadata);
        db.Names.Add(new NzbName { Id = available.NzbBlobId!.Value, FileName = "Original.Release.nzb" });
        await db.SaveChangesAsync();
        var results = new List<HealthCheckResult>
        {
            new() { Id = Guid.NewGuid(), DavItemId = available.Id, Path = available.Path },
            new() { Id = Guid.NewGuid(), DavItemId = missingMetadata.Id, Path = missingMetadata.Path },
            new() { Id = Guid.NewGuid(), DavItemId = Guid.NewGuid(), Path = "/content/deleted/video" },
        };

        var response = await GetHealthCheckHistoryController.EnrichResults(results, db.Items, db.Names);
        Assert.Equal(available.NzbBlobId, response[0].NzbBlobId);
        Assert.Equal("Original.Release.nzb", response[0].NzbName);
        Assert.All(response.Skip(1), x => { Assert.Null(x.NzbBlobId); Assert.Null(x.NzbName); });
        Assert.All(response, x => Assert.Null(x.Details));
    }

    private sealed class TestDatabase(SqliteConnection connection) : DbContext(
        new DbContextOptionsBuilder<TestDatabase>().UseSqlite(connection).Options)
    {
        public DbSet<HealthCheckResult> Results => Set<HealthCheckResult>();
        public DbSet<HealthCheckJob> Jobs => Set<HealthCheckJob>();
        public DbSet<DavItem> Items => Set<DavItem>();
        public DbSet<NzbName> Names => Set<NzbName>();

        public static async Task<TestDatabase> Create()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new TestDatabase(connection);
            await db.Database.EnsureCreatedAsync();
            return db;
        }

        protected override void OnModelCreating(ModelBuilder builder) => HealthCheckJob.Configure(builder);

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
