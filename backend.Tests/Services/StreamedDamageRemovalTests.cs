using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Websocket;
using static NzbWebDAV.Database.Models.HealthCheckResult;

namespace NzbWebDAV.Tests.Services;

public class StreamedDamageRemovalTests
{
    [Fact]
    public async Task RemovesOnlyDamagedStreamedJobsThatNobodyIsPlaying()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var damaged = AddJob(db, SabRequestSource.StreamingSubmissionSource, HealthResult.Unhealthy);
        var playing = AddJob(db, SabRequestSource.StreamingSubmissionSource, HealthResult.Unhealthy);
        var arr = AddJob(db, SabRequestSource.RadarrSubmissionSource, HealthResult.Unhealthy);
        var healthy = AddJob(db, SabRequestSource.StreamingSubmissionSource, HealthResult.Healthy);
        await db.SaveChangesAsync();
        var reads = new ActiveReadRegistry();
        var read = reads.GetOrCreate(playing.File.Path, "client", playing.File.Name, null);
        reads.UpdateContentIds(read, playing.File.Id, playing.Job.Id);
        reads.Touch(read, 1024);
        var service = new StreamedDamageRemovalService(new ConfigManager(), reads, new WebsocketManager());

        Assert.Equal(1, await service.RemoveDamagedAsync(new DavDatabaseClient(db), default));

        var remaining = await db.HistoryItems.Select(x => x.Id).ToListAsync();
        Assert.DoesNotContain(damaged.Job.Id, remaining);
        Assert.Contains(playing.Job.Id, remaining);
        Assert.Contains(arr.Job.Id, remaining); // Arr-owned files are never removed this way.
        Assert.Contains(healthy.Job.Id, remaining);
        var cleanup = Assert.Single(await db.HistoryCleanupItems.ToListAsync());
        Assert.Equal(damaged.Job.Id, cleanup.Id);
        Assert.True(cleanup.DeleteMountedFiles);
        var result = await db.HealthCheckResults.SingleAsync(x => x.Id == damaged.Result.Id);
        Assert.Equal(RepairAction.Deleted, result.RepairStatus);
        Assert.Equal(StreamedDamageRemovalService.RemovedMessage, result.Message);
        Assert.Equal(RepairAction.ActionNeeded,
            (await db.HealthCheckResults.SingleAsync(x => x.Id == playing.Result.Id)).RepairStatus);
    }

    [Fact]
    public async Task RespectsTenMinuteGracePeriodAfterActiveReadSessionExpires()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var paused = AddJob(db, SabRequestSource.StreamingSubmissionSource, HealthResult.Unhealthy);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var reads = new ActiveReadRegistry(() => now);
        var read = reads.GetOrCreate(paused.File.Path, "client", paused.File.Name, null);
        reads.UpdateContentIds(read, paused.File.Id, paused.Job.Id);
        reads.Touch(read, 1024);

        // Advance past the 15-second ActiveReadRegistry window and prune the session.
        now = now.AddMinutes(2);
        Assert.Single(reads.PruneExpired());
        Assert.Empty(reads.Snapshot());

        var service = new StreamedDamageRemovalService(new ConfigManager(), reads, new WebsocketManager());
        Assert.Equal(0, await service.RemoveDamagedAsync(new DavDatabaseClient(db), default));
        Assert.Single(await db.HistoryItems.ToListAsync());

        // Once past the 10-minute grace window, removal proceeds.
        now = now.AddMinutes(9);
        Assert.Equal(1, await service.RemoveDamagedAsync(new DavDatabaseClient(db), default));
        Assert.Empty(await db.HistoryItems.ToListAsync());
    }

    private static (HistoryItem Job, DavItem File, HealthCheckResult Result) AddJob(
        DavDatabaseContext db, string source, HealthResult health)
    {
        var job = new HistoryItem { Id = Guid.NewGuid(), FileName = "job.nzb", JobName = $"job-{source}",
            Category = "TV", SubmissionSource = source, DownloadStatus = HistoryItem.DownloadStatusOption.Completed };
        var folder = new DavItem { Id = Guid.NewGuid(), ParentId = Guid.NewGuid(), IdPrefix = "a", Name = job.JobName,
            Type = DavItem.ItemType.Directory, Path = $"/content/TV/{job.JobName}", HistoryItemId = job.Id };
        var file = new DavItem { Id = Guid.NewGuid(), ParentId = folder.Id, IdPrefix = "b", Name = "episode.mkv",
            Type = DavItem.ItemType.UsenetFile, Path = $"{folder.Path}/episode.mkv", HistoryItemId = job.Id };
        job.DownloadDirId = folder.Id;
        var result = new HealthCheckResult { Id = Guid.NewGuid(), DavItemId = file.Id, Path = file.Path,
            CreatedAt = DateTimeOffset.UtcNow, Result = health,
            RepairStatus = health == HealthResult.Unhealthy ? RepairAction.ActionNeeded : RepairAction.None };
        db.HistoryItems.Add(job);
        db.Items.AddRange(folder, file);
        db.HealthCheckResults.Add(result);
        return (job, file, result);
    }
}
