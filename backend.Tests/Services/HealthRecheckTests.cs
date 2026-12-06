using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.HealthRechecks;
using NzbWebDAV.Api.Controllers.UpdateConfig;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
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
    public void EmptyOrCorruptHealthSettingsFallBackToDefaultsInsteadOfThrowing()
    {
        var config = new ConfigManager();
        config.UpdateValues([
            new() { ConfigName = "repair.enable", ConfigValue = "" },
            new() { ConfigName = "repair.connections", ConfigValue = "" },
            new() { ConfigName = "repair.window.enabled", ConfigValue = "" },
            new() { ConfigName = "repair.window.start", ConfigValue = "" },
            new() { ConfigName = "repair.window.end", ConfigValue = "bad" },
            new() { ConfigName = "repair.window.timezone", ConfigValue = "" },
            new() { ConfigName = "repair.interval-days", ConfigValue = "" },
        ]);

        var options = HealthCheckOptions.Read(config);
        Assert.False(options.Enabled);
        Assert.Equal(2, options.Connections);
        Assert.False(options.WindowEnabled);
        Assert.Equal(new TimeOnly(1, 0), options.Start);
        Assert.Equal(new TimeOnly(7, 0), options.End);
        Assert.Equal(TimeZoneInfo.Utc, options.TimeZone);
        Assert.Equal(7, options.RecheckIntervalDays);
    }

    [Fact]
    public void StoreItemContentIdentityResolvesBothIdsAndDirectContentFiles()
    {
        var item = new DavItem
        {
            Id = Guid.NewGuid(), HistoryItemId = Guid.NewGuid(), Name = "stream.mkv",
            Path = "/content/tv/show/stream.mkv", Type = DavItem.ItemType.UsenetFile, FileSize = 100,
        };
        var http = new DefaultHttpContext();
        var config = new ConfigManager();
        var items = new NWebDav.Server.Stores.IStoreItem[]
        {
            new NzbWebDAV.WebDav.DatabaseStoreIdFile(item, http, null!, null!, config, null!),
            new NzbWebDAV.WebDav.DatabaseStoreNzbFile(item, http, null!, null!, config),
            new NzbWebDAV.WebDav.DatabaseStoreRarFile(item, http, null!, null!, config),
            new NzbWebDAV.WebDav.DatabaseStoreMultipartFile(item, http, null!, null!, config, null!),
        };

        foreach (var storeItem in items)
        {
            var resolved = NzbWebDAV.WebDav.StoreItemContentIdentity.Resolve(storeItem);
            Assert.Equal((item.Id, item.HistoryItemId, item.Name), resolved);
        }
    }

    [Fact]
    public void RequestsAreBoundedAndCancellationRequiresRunIdentity()
    {
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("enqueue", [])));
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("enqueue", Enumerable.Repeat(Guid.NewGuid(), 101).ToArray())));
        Assert.Throws<BadHttpRequestException>(() => HealthRechecksController.Validate(new("cancel", [Guid.NewGuid()])));
        HealthRechecksController.Validate(new("enqueue", [Guid.NewGuid()]));
    }

    [Fact]
    public void ProviderErrorAfterConfirmedMissesStillFailsTheFile()
    {
        var error = new TimeoutException("Article availability check timed out.");
        Assert.Equal(HealthCheckResult.HealthResult.Unhealthy, HealthCheckService.IncompleteVerdict(1383, error).Result);
        var unverified = HealthCheckService.IncompleteVerdict(0, error);
        Assert.Equal(HealthCheckResult.HealthResult.Unverified, unverified.Result);
        Assert.EndsWith("Retry due in one hour.", unverified.Message);
        Assert.EndsWith("Retry due in 6 hours.", HealthCheckService.IncompleteVerdict(0, error, TimeSpan.FromHours(6)).Message);
        Assert.EndsWith("Retry due in 24 hours.", HealthCheckService.IncompleteVerdict(0, error, TimeSpan.FromHours(24)).Message);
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

    [Theory]
    [InlineData(false, false, false)] // A manual request can resume paused automatic work when monitoring is disabled.
    [InlineData(false, false, true)]
    [InlineData(false, true, false)] // Promotion preserves an existing override.
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)] // A queued manual check can be requested outside its schedule.
    [InlineData(true, true, false)] // A later ordinary request must not withdraw the override.
    [InlineData(true, true, true)]
    public async Task EnqueuePromotesPendingWorkWithoutResettingCheckpoint(
        bool manual, bool overrideWindow, bool runNow)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options;
        await using var worker = new DavDatabaseContext(options);
        await worker.Database.EnsureCreatedAsync();
        var file = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = "movie.mkv",
            Path = "/content/movies/release/movie.mkv", Type = DavItem.ItemType.UsenetFile };
        var job = new HealthCheckJob { DavItemId = file.Id };
        HealthCheckService.ResetJob(job, file.Path, manual, overrideWindow);
        job.CheckedSegments = 128;
        job.TotalSegments = 1000;
        job.Fingerprint = "provider-and-articles";
        job.MissingArticleIdsJson = "[\"missing@article\"]";
        worker.Items.Add(file);
        worker.HealthCheckJobs.Add(job);
        await worker.SaveChangesAsync();

        var config = new ConfigManager();
        var coordinator = new HealthRecheckCoordinator(config, null!, null!, null!);
        var command = new HealthRechecksController.Command("enqueue", [file.Id], RunNow: runNow);
        var changed = !manual || (runNow && !overrideWindow);
        Assert.Equal(changed ? 1 : 0, await Enqueue(command));
        await using var verification = new DavDatabaseContext(options);
        var saved = await verification.HealthCheckJobs.AsNoTracking().SingleAsync();
        Assert.True(saved.Manual);
        Assert.Equal(overrideWindow || runNow, saved.OverrideWindow);
        Assert.Equal("Pending", saved.State);
        Assert.Equal(job.RunId, saved.RunId);
        Assert.Equal(job.RequestedAt, saved.RequestedAt);
        Assert.Equal(job.Path, saved.Path);
        Assert.Equal(job.CheckedSegments, saved.CheckedSegments);
        Assert.Equal(job.TotalSegments, saved.TotalSegments);
        Assert.Equal(job.Fingerprint, saved.Fingerprint);
        Assert.Equal(job.MissingArticleIdsJson, saved.MissingArticleIdsJson);
        Assert.Equal(job.Revision + (changed ? 1 : 0), saved.Revision);

        Assert.Equal(0, await Enqueue(command));
        Assert.Equal(saved.Revision, (await verification.HealthCheckJobs.AsNoTracking().SingleAsync()).Revision);
        if (changed)
        {
            job.State = "Completed";
            job.Revision++;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => worker.SaveChangesAsync());
            Assert.Equal("Pending", (await verification.HealthCheckJobs.AsNoTracking().SingleAsync()).State);
        }

        async Task<int> Enqueue(HealthRechecksController.Command request)
        {
            await using var browser = new DavDatabaseContext(options);
            var context = new DefaultHttpContext();
            context.Request.Method = HttpMethods.Post;
            context.Request.ContentType = "application/json";
            using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
            context.Request.Body = body;
            var controller = new HealthRechecksController(new DavDatabaseClient(browser), config, coordinator)
            {
                ControllerContext = new ControllerContext { HttpContext = context },
            };
            // Exercise the HTTP handler and persisted database without changing process-wide API credentials.
            var handler = typeof(HealthRechecksController).GetMethod("HandleRequest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var response = Assert.IsType<OkObjectResult>(await (Task<IActionResult>)handler.Invoke(controller, null)!);
            var result = JsonSerializer.SerializeToElement(response.Value);
            Assert.True(result.GetProperty("Status").GetBoolean());
            var returnedJob = Assert.Single(result.GetProperty("Jobs").EnumerateArray());
            Assert.Equal(file.Id, returnedJob.GetProperty("DavItemId").GetGuid());
            Assert.Equal(job.RunId, returnedJob.GetProperty("RunId").GetGuid());
            Assert.Equal("Pending", returnedJob.GetProperty("State").GetString());
            return result.GetProperty("Changed").GetInt32();
        }
    }

    [Fact]
    public async Task TargetedProgressTracksCompletedCancelledAndSupersededRunsWithoutObservingActiveWork()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options;
        await using var db = new DavDatabaseContext(options);
        await db.Database.EnsureCreatedAsync();
        var file = new DavItem { Id = Guid.NewGuid(), IdPrefix = "test", Name = "quick.mkv",
            Path = "/content/movies/release/quick.mkv", Type = DavItem.ItemType.UsenetFile };
        db.Items.Add(file);
        // Targeted lookup must not depend on the ordinary 100-job page.
        db.HealthCheckJobs.AddRange(Enumerable.Range(0, 110).Select(_ => new HealthCheckJob
        {
            DavItemId = Guid.NewGuid(), RunId = Guid.NewGuid(), Path = "/content/unrelated.mkv",
            State = "Completed", RequestedAt = long.MaxValue,
        }));
        await db.SaveChangesAsync();
        var config = new ConfigManager();
        var benchmark = new BenchmarkGate();
        using var paused = benchmark.Enter();
        var coordinator = new HealthRecheckCoordinator(config, null!, null!, benchmark);

        var enqueued = await Request(new("enqueue", [file.Id]));
        var first = Assert.Single(enqueued.GetProperty("Jobs").EnumerateArray());
        var firstRun = first.GetProperty("RunId").GetGuid();
        Assert.NotEqual(Guid.Empty, firstRun);
        Assert.Equal("Pending", first.GetProperty("State").GetString());

        var job = await db.HealthCheckJobs.SingleAsync(job => job.DavItemId == file.Id);
        job.State = "Completed";
        job.Revision++;
        await db.SaveChangesAsync();
        var completed = await Request(query: $"?progressOnly=true&runIds={firstRun}&itemIds={file.Id}");
        Assert.Equal(JsonValueKind.Null, completed.GetProperty("ActiveJob").ValueKind);
        Assert.Equal("Completed", Assert.Single(completed.GetProperty("Jobs").EnumerateArray()).GetProperty("State").GetString());

        var requeued = await Request(new("enqueue", [file.Id]));
        var secondRun = Assert.Single(requeued.GetProperty("Jobs").EnumerateArray()).GetProperty("RunId").GetGuid();
        Assert.NotEqual(firstRun, secondRun);
        var superseded = await Request(query: $"?progressOnly=true&runIds={firstRun},{secondRun}&itemIds={file.Id}");
        var current = Assert.Single(superseded.GetProperty("Jobs").EnumerateArray());
        Assert.Equal(secondRun, current.GetProperty("RunId").GetGuid());
        Assert.Equal("Pending", current.GetProperty("State").GetString());
        Assert.Empty((await Request(query: $"?progressOnly=true&runIds={secondRun}&itemIds={Guid.NewGuid()}"))
            .GetProperty("Jobs").EnumerateArray());

        await Request(new("cancel", [file.Id], secondRun));
        var cancelled = await Request(query: $"?progressOnly=true&runIds={secondRun}&itemIds={file.Id}");
        Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("ActiveJob").ValueKind);
        Assert.Equal("Cancelled", Assert.Single(cancelled.GetProperty("Jobs").EnumerateArray()).GetProperty("State").GetString());
        Assert.Empty((await Request(query: "?progressOnly=true")).GetProperty("Jobs").EnumerateArray());
        await Assert.ThrowsAsync<BadHttpRequestException>(() => Request(query: "?progressOnly=true&runIds=invalid"));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => Request(query: $"?progressOnly=true&runIds={secondRun}&itemIds={Guid.Empty}"));
        await Assert.ThrowsAsync<BadHttpRequestException>(() => Request(query: "?progressOnly=true&runIds=" +
            string.Join(',', Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()))));

        async Task<JsonElement> Request(HealthRechecksController.Command? command = null, string query = "")
        {
            await using var browser = new DavDatabaseContext(options);
            var context = new DefaultHttpContext();
            context.Request.Method = command is null ? HttpMethods.Get : HttpMethods.Post;
            context.Request.QueryString = new QueryString(query);
            context.Request.ContentType = "application/json";
            using var body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(command)));
            context.Request.Body = body;
            var controller = new HealthRechecksController(new DavDatabaseClient(browser), config, coordinator)
            {
                ControllerContext = new ControllerContext { HttpContext = context },
            };
            var handler = typeof(HealthRechecksController).GetMethod("HandleRequest", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var response = Assert.IsType<OkObjectResult>(await (Task<IActionResult>)handler.Invoke(controller, null)!);
            return JsonSerializer.SerializeToElement(response.Value);
        }
    }

    private sealed class JobContext(DbContextOptions<JobContext> options) : DbContext(options)
    {
        public DbSet<HealthCheckJob> Jobs => Set<HealthCheckJob>();
        protected override void OnModelCreating(ModelBuilder modelBuilder) => HealthCheckJob.Configure(modelBuilder);
    }
}
