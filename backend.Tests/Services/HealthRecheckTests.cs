using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.HealthRechecks;
using NzbWebDAV.Api.Controllers.UpdateConfig;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class HealthRecheckTests
{
    private static HealthCheckOptions Window(string start, string end, string zone = "UTC") =>
        new(true, 2, true, HealthCheckOptions.ParseTime(start), HealthCheckOptions.ParseTime(end),
            TimeZoneInfo.FindSystemTimeZoneById(zone));

    [Theory]
    [InlineData("00:59", false)]
    [InlineData("01:00", true)]
    [InlineData("06:59", true)]
    [InlineData("07:00", false)]
    public void WindowIncludesStartAndExcludesEnd(string time, bool allowed) =>
        Assert.Equal(allowed, Window("01:00", "07:00").Allows(DateTimeOffset.Parse($"2026-09-05T{time}:00Z")));

    [Theory]
    [InlineData("22:59", false)]
    [InlineData("23:00", true)]
    [InlineData("00:30", true)]
    [InlineData("06:00", false)]
    public void OvernightWindowCrossesMidnight(string time, bool allowed) =>
        Assert.Equal(allowed, Window("23:00", "06:00").Allows(DateTimeOffset.Parse($"2026-09-05T{time}:00Z")));

    [Fact]
    public void NextOpeningHandlesSkippedAndRepeatedLocalTimes()
    {
        var spring = Window("02:30", "04:00", "Europe/Oslo");
        Assert.Equal(DateTimeOffset.Parse("2026-03-29T01:00:00Z"),
            spring.NextOpening(DateTimeOffset.Parse("2026-03-29T00:59:00Z")));
        var autumn = Window("02:30", "02:45", "Europe/Oslo");
        Assert.Equal(DateTimeOffset.Parse("2026-10-25T01:30:00Z"),
            autumn.NextOpening(DateTimeOffset.Parse("2026-10-25T00:50:00Z")));
    }

    [Fact]
    public void EmptyOrDamagedMetadataCannotBecomeHealthy()
    {
        Assert.Throws<InvalidDataException>(() => HealthCheckService.ValidateSegments([]));
        Assert.Throws<InvalidDataException>(() => HealthCheckService.ValidateSegments(["valid", ""]));
        HealthCheckService.ValidateSegments(["article"]);
    }

    [Fact]
    public void LazyMultipartChecksIncludePendingArticlesAndRejectEmptyParts()
    {
        var metadata = new DavMultipartFile.Meta
        {
            IsLazy = true,
            FileParts = [new() { SegmentIds = ["first", "shared"] }],
            PendingParts = [new() { SegmentIds = ["shared", "last"] }],
        };
        Assert.Equal(["first", "shared", "last"], HealthCheckService.MultipartSegments(metadata));
        metadata.PendingParts[0].SegmentIds = [];
        Assert.Throws<InvalidDataException>(() => HealthCheckService.MultipartSegments(metadata));
    }

    [Theory]
    [InlineData("repair.connections", "0")]
    [InlineData("repair.connections", "65")]
    [InlineData("repair.interval-days", "0")]
    [InlineData("repair.interval-days", "366")]
    [InlineData("repair.interval-days", "1.5")]
    [InlineData("repair.window.start", "25:00")]
    [InlineData("repair.window.timezone", "Bad/Zone")]
    public void SettingsApiRejectsInvalidHealthSettings(string key, string value) =>
        Assert.Throws<BadHttpRequestException>(() => ConfigUpdateValidator.Validate([
            new ConfigItem { ConfigName = key, ConfigValue = value },
        ]));

    [Fact]
    public void RequestsAreBoundedAndCancellationRequiresRunIdentity()
    {
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("enqueue", [])));
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("enqueue", Enumerable.Repeat(Guid.NewGuid(), 101).ToArray())));
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("cancel", [Guid.NewGuid()])));
        HealthRechecksController.Validate(new("enqueue", [Guid.NewGuid()]));
    }

    [Fact]
    public async Task CheckpointSurvivesReloadAndStaleCompletionCannotOverwriteCancellation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<JobContext>().UseSqlite(connection).Options;
        await using var worker = new JobContext(options);
        await worker.Database.EnsureCreatedAsync();
        var job = new HealthCheckJob { DavItemId = Guid.NewGuid() };
        HealthCheckService.ResetJob(job, "/content/movie.mkv", true, false);
        job.CheckedSegments = 128; job.TotalSegments = 1000; job.Fingerprint = "provider-and-articles";
        worker.Jobs.Add(job);
        await worker.SaveChangesAsync();
        await using var browser = new JobContext(options);
        var reloaded = await browser.Jobs.SingleAsync();
        Assert.Equal(128, reloaded.CheckedSegments);
        Assert.Equal("provider-and-articles", reloaded.Fingerprint);
        Assert.Equal(job.RunId, reloaded.RunId);
        reloaded.State = "Cancelled"; reloaded.Revision++;
        await browser.SaveChangesAsync();
        job.State = "Completed"; job.Revision++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => worker.SaveChangesAsync());
        await using var final = new JobContext(options);
        Assert.Equal("Cancelled", (await final.Jobs.SingleAsync()).State);
    }

    private sealed class JobContext(DbContextOptions<JobContext> options) : DbContext(options)
    {
        public DbSet<HealthCheckJob> Jobs => Set<HealthCheckJob>();
        protected override void OnModelCreating(ModelBuilder modelBuilder) => HealthCheckJob.Configure(modelBuilder);
    }
}
