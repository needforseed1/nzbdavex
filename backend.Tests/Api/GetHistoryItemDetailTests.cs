using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetHistoryItemDetail;
using NzbWebDAV.Api.Controllers.GetWatchdogEntries;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Api.SabControllers.GetQueue;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Api;

public class GetHistoryItemDetailTests
{
    [Fact]
    public async Task BuildDetailAsync_ReturnsMountedFilesHealthAndWatchdogAttempts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigManager();
        config.UpdateValues([
            new() { ConfigName = "api.key", ConfigValue = "test-key" },
            new() { ConfigName = "api.strm-key", ConfigValue = "strm-secret" },
        ]);

        var historyId = Guid.NewGuid();
        var clickId = Guid.NewGuid();
        var folder = DavItem.New(
            Guid.NewGuid(),
            DavItem.ContentFolder,
            "uncategorized",
            null,
            DavItem.ItemType.Directory,
            DavItem.ItemSubType.Directory,
            null, null, null, null);
        var releaseFolder = DavItem.New(
            Guid.NewGuid(),
            folder,
            "Practical.Magic.2.2026",
            null,
            DavItem.ItemType.Directory,
            DavItem.ItemSubType.Directory,
            null, null, historyId, null);
        var lastCheck = DateTimeOffset.UtcNow.AddMinutes(-10);
        var file = DavItem.New(
            Guid.NewGuid(),
            releaseFolder,
            "Practical.Magic.2.2026.mkv",
            72_500_000_000,
            DavItem.ItemType.UsenetFile,
            DavItem.ItemSubType.NzbFile,
            DateTimeOffset.UtcNow.AddDays(-5),
            lastCheck,
            historyId,
            null);

        var history = new HistoryItem
        {
            Id = historyId,
            CreatedAt = DateTime.Now.AddMinutes(-15),
            FileName = "Practical.Magic.2.2026.nzb",
            JobName = "Practical.Magic.2.2026",
            Category = "uncategorized",
            DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
            TotalSegmentBytes = 72_500_000_000,
            DownloadTimeSeconds = 5,
            PrepDurationMs = 2500,
            HealthDurationMs = 5000,
            HealthWaitDurationMs = 1500,
            DownloadDirId = releaseFolder.Id,
            NzbBlobId = historyId,
            IndexerName = "NZBGeek",
        };

        var prepJson = JsonSerializer.Serialize(new PrepUsageSnapshot(
            FileCount: 2,
            Connections: 2,
            QueueWaitMs: 0,
            FirstSegmentsMs: 1900,
            Par2Ms: 200,
            RarMs: 0,
            ProcessorsMs: 100,
            HealthQualificationMs: 2500,
            LazyRarMounted: false,
            FirstSegmentFallbacks: 1,
            LastStage: null,
            Providers: [
                new PrepProviderStat("p1", Articles: 2, Bytes: 283_648, Attempts: 2, Missing: 0, Timeouts: 0, Errors: 0, WorkMs: 1900),
            ]));

        db.Items.AddRange(folder, releaseFolder, file);
        db.HistoryItems.Add(history);
        db.WatchdogEntries.AddRange(
            new WatchdogEntry
            {
                ClickId = clickId,
                AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-16),
                ContentType = "uncategorized",
                RequestedTitle = "Practical.Magic.2.2026",
                CandidateTitle = "Bad.Candidate",
                IndexerName = "DrunkenSlug",
                Size = 70_000_000_000,
                RankIndex = 0,
                Result = WatchdogEntry.Outcome.PreVerifyDead,
                FailReason = "Missing articles",
                DurationMs = 400,
                IsWinner = false,
            },
            new WatchdogEntry
            {
                ClickId = clickId,
                AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-15),
                ContentType = "uncategorized",
                RequestedTitle = "Practical.Magic.2.2026",
                CandidateTitle = "Practical.Magic.2.2026",
                IndexerName = "NZBGeek",
                Size = 72_500_000_000,
                RankIndex = 1,
                Result = WatchdogEntry.Outcome.QueueCompleted,
                DurationMs = 5100,
                PrepDurationMs = 2500,
                HealthDurationMs = 5000,
                HealthWaitDurationMs = 1500,
                PrepStatsJson = prepJson,
                IsWinner = true,
                QueueItemId = historyId,
            });
        await db.SaveChangesAsync();

        var detail = await GetHistoryItemDetailController.BuildDetailAsync(
            historyId, db, config, includeReads: false);

        Assert.NotNull(detail);
        Assert.Equal("Practical.Magic.2.2026", detail.JobName);
        Assert.Equal("NZBGeek", detail.Indexer);
        Assert.Equal(2500, detail.PrepDurationMs);
        Assert.Equal(5000, detail.HealthDurationMs);
        Assert.Equal(1500, detail.HealthWaitDurationMs);
        Assert.Equal("/explore/content/uncategorized/Practical.Magic.2.2026", detail.ExplorePath);
        Assert.Equal("/content/uncategorized/Practical.Magic.2.2026/Practical.Magic.2.2026.mkv", detail.MountPath);
        var mounted = Assert.Single(detail.Files);
        Assert.Equal("Practical.Magic.2.2026.mkv", mounted.Name);
        Assert.Contains("/view/.ids/", mounted.StreamUrl);
        Assert.Contains("downloadKey=", mounted.StreamUrl);
        Assert.NotNull(detail.Health);
        Assert.Equal("Healthy", detail.Health.Status);
        Assert.Equal([file.Id.ToString()], detail.Health.RecheckItemIds);
        Assert.Equal(clickId.ToString(), detail.WatchdogClickId);
        Assert.Equal(2, detail.WatchdogAttempts.Count);
        Assert.Equal(0, detail.WatchdogAttempts[0].RankIndex);
        Assert.Equal(1, detail.WatchdogAttempts[1].RankIndex);
        Assert.NotNull(detail.WatchdogAttempts[1].PrepStats);
        Assert.Equal(2, detail.WatchdogAttempts[1].PrepStats!.FileCount);
    }

    [Fact]
    public async Task BuildDetailAsync_ReturnsNullForUnknownId()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var detail = await GetHistoryItemDetailController.BuildDetailAsync(
            Guid.NewGuid(), db, new ConfigManager(), includeReads: false);

        Assert.Null(detail);
    }

    [Fact]
    public void HistorySlot_ExposesTimingAndCreatedAtUnix()
    {
        var config = new ConfigManager();
        var created = new DateTime(2026, 12, 12, 10, 30, 0, DateTimeKind.Local);
        var history = new HistoryItem
        {
            Id = Guid.NewGuid(),
            CreatedAt = created,
            FileName = "release.nzb",
            JobName = "release",
            Category = "movies",
            DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
            TotalSegmentBytes = 1024,
            DownloadTimeSeconds = 12,
            PrepDurationMs = 2100,
            HealthDurationMs = 4300,
            HealthWaitDurationMs = 1200,
        };

        var slot = GetHistoryResponse.HistorySlot.FromHistoryItem(history, null, config);

        Assert.Equal(new DateTimeOffset(created).ToUnixTimeSeconds(), slot.CreatedAtUnix);
        Assert.Equal(2100, slot.PrepDurationMs);
        Assert.Equal(4300, slot.HealthDurationMs);
        Assert.Equal(1200, slot.HealthWaitDurationMs);
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("tv-dav")]
    [InlineData("dvd")]
    [InlineData("movies")]
    [InlineData("uncategorized")]
    public void QueueSlot_ExposesNzbBlobIdAcrossCategories(string category)
    {
        var id = Guid.NewGuid();
        var item = new QueueItem
        {
            Id = id,
            CreatedAt = DateTime.Now,
            FileName = "Example.Release.nzb",
            JobName = "Example.Release",
            Category = category,
            NzbFileSize = 1024,
            TotalSegmentBytes = 10_000_000,
            Priority = QueueItem.PriorityOption.Normal,
            PostProcessing = QueueItem.PostProcessingOption.None,
        };

        var slot = GetQueueResponse.QueueSlot.FromQueueItem(item);

        Assert.Equal(id.ToString(), slot.NzoId);
        Assert.Equal(id.ToString(), slot.NzbBlobId);
    }

    [Fact]
    public async Task ResolveDownloadableNzbBlobsAsync_ResolvesForArrWatchdogEntriesWithoutHistory()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var tvArrId = Guid.NewGuid();
        var dvdLegacyClickId = Guid.NewGuid();
        var deletedBlobId = Guid.NewGuid();
        var preVerifyClickId = Guid.NewGuid();

        db.NzbNames.AddRange(
            new NzbName { Id = tvArrId, FileName = "Show.S01E01.nzb" },
            new NzbName { Id = dvdLegacyClickId, FileName = "Movie.DVDRip.nzb" },
            new NzbName { Id = deletedBlobId, FileName = "Cleaned.Up.nzb" });

        var tvEntry = new WatchdogEntry
        {
            ClickId = tvArrId,
            QueueItemId = tvArrId,
            AttemptedAt = DateTimeOffset.UtcNow,
            ContentType = "tv-dav",
            RequestedTitle = "Show.S01E01",
            CandidateTitle = "Show.S01E01",
            IndexerName = "NZBGeek",
            Size = 2_000_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 900,
            IsWinner = true,
        };
        var dvdLegacyEntry = new WatchdogEntry
        {
            ClickId = dvdLegacyClickId,
            QueueItemId = null,
            AttemptedAt = DateTimeOffset.UtcNow,
            ContentType = "dvd",
            RequestedTitle = "Movie.DVDRip",
            CandidateTitle = "Movie.DVDRip",
            IndexerName = "DrunkenSlug",
            Size = 4_500_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 1200,
            IsWinner = true,
        };
        var missingBlobEntry = new WatchdogEntry
        {
            ClickId = deletedBlobId,
            QueueItemId = deletedBlobId,
            AttemptedAt = DateTimeOffset.UtcNow,
            ContentType = "movies",
            RequestedTitle = "Cleaned.Up",
            CandidateTitle = "Cleaned.Up",
            IndexerName = "NZBGeek",
            Size = 1_000_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 500,
            IsWinner = true,
        };
        var preVerifyDeadEntry = new WatchdogEntry
        {
            ClickId = preVerifyClickId,
            QueueItemId = null,
            AttemptedAt = DateTimeOffset.UtcNow,
            ContentType = "tv",
            RequestedTitle = "Dead.Show.S01E01",
            CandidateTitle = "Dead.Show.S01E01",
            IndexerName = "NZBGeek",
            Size = 1_000_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.PreVerifyDead,
            DurationMs = 300,
            IsWinner = false,
        };

        db.WatchdogEntries.AddRange(tvEntry, dvdLegacyEntry, missingBlobEntry, preVerifyDeadEntry);
        await db.SaveChangesAsync();

        var existingOnDisk = new HashSet<Guid> { tvArrId, dvdLegacyClickId };
        var resolved = await GetWatchdogEntriesController.ResolveDownloadableNzbBlobsAsync(
            db,
            [tvEntry, dvdLegacyEntry, missingBlobEntry, preVerifyDeadEntry],
            CancellationToken.None,
            blobExists: id => existingOnDisk.Contains(id));

        Assert.Equal(tvArrId, resolved[tvEntry.Id]);
        Assert.Equal(dvdLegacyClickId, resolved[dvdLegacyEntry.Id]);
        Assert.False(resolved.ContainsKey(missingBlobEntry.Id));
        Assert.False(resolved.ContainsKey(preVerifyDeadEntry.Id));
    }

    [Fact]
    public async Task BuildDetailAsync_ResolvesPostImportArrWatchdogItemAfterHistoryDeleted()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigManager();
        config.UpdateValues([
            new() { ConfigName = "api.key", ConfigValue = "test-key" },
            new() { ConfigName = "api.strm-key", ConfigValue = "strm-secret" },
        ]);

        var queueItemId = Guid.NewGuid();
        var catFolder = DavItem.New(
            Guid.NewGuid(), DavItem.ContentFolder, "tv-dav", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, null, null);
        var releaseFolder = DavItem.New(
            Guid.NewGuid(), catFolder, "Show.S01E01.1080p", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, queueItemId, null);
        var lastCheck = DateTimeOffset.UtcNow.AddMinutes(-5);
        var videoFile = DavItem.New(
            Guid.NewGuid(), releaseFolder, "Show.S01E01.1080p.mkv", 2_500_000_000,
            DavItem.ItemType.UsenetFile, DavItem.ItemSubType.NzbFile,
            DateTimeOffset.UtcNow.AddDays(-2), lastCheck, queueItemId, queueItemId);

        db.Items.AddRange(catFolder, releaseFolder, videoFile);
        db.NzbNames.Add(new NzbName { Id = queueItemId, FileName = "Show.S01E01.1080p.nzb" });
        db.WatchdogEntries.Add(new WatchdogEntry
        {
            ClickId = queueItemId,
            QueueItemId = queueItemId,
            AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ContentType = "tv-dav",
            RequestedTitle = "Show.S01E01.1080p",
            CandidateTitle = "Show.S01E01.1080p",
            IndexerName = "NZBGeek",
            Size = 2_500_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 950,
            PrepDurationMs = 300,
            HealthDurationMs = 600,
            IsWinner = true,
        });
        await db.SaveChangesAsync();

        var detail = await GetHistoryItemDetailController.BuildDetailAsync(
            queueItemId, db, config, includeReads: false, blobExists: id => id == queueItemId);

        Assert.NotNull(detail);
        Assert.Equal("Show.S01E01.1080p", detail.JobName);
        Assert.Equal("Show.S01E01.1080p.nzb", detail.FileName);
        Assert.Equal("tv-dav", detail.Category);
        Assert.Equal("Completed", detail.Status);
        Assert.Equal("NZBGeek", detail.Indexer);
        Assert.Equal(queueItemId.ToString(), detail.NzbBlobId);
        Assert.Equal("/explore/content/tv-dav/Show.S01E01.1080p", detail.ExplorePath);
        Assert.Equal("/content/tv-dav/Show.S01E01.1080p/Show.S01E01.1080p.mkv", detail.MountPath);
        var mounted = Assert.Single(detail.Files);
        Assert.Contains("/view/.ids/", mounted.StreamUrl);
        Assert.NotNull(detail.Health);
        Assert.Equal("Healthy", detail.Health.Status);
        Assert.Equal([videoFile.Id.ToString()], detail.Health.RecheckItemIds);
        Assert.Single(detail.WatchdogAttempts);
    }

    [Fact]
    public async Task GetHistoryAsync_FiltersBySearchAndStatusAcrossAllPages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "api.key", ConfigValue = "test-key" }]);

        db.HistoryItems.AddRange(
            new HistoryItem
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.Now.AddMinutes(-30),
                FileName = "Older.Show.S01E01.nzb",
                JobName = "Older.Show.S01E01",
                Category = "tv-dav",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 1000,
                IndexerName = "DrunkenSlug",
            },
            new HistoryItem
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.Now.AddMinutes(-20),
                FileName = "Broken.Movie.2026.nzb",
                JobName = "Broken.Movie.2026",
                Category = "movies",
                DownloadStatus = HistoryItem.DownloadStatusOption.Failed,
                FailMessage = "Missing articles on primary",
                TotalSegmentBytes = 2000,
                IndexerName = "NZBGeek",
            },
            new HistoryItem
            {
                Id = Guid.NewGuid(),
                CreatedAt = DateTime.Now.AddMinutes(-10),
                FileName = "Recent.Movie.2026.nzb",
                JobName = "Recent.Movie.2026",
                Category = "movies",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 3000,
                IndexerName = "NZBGeek",
            });
        await db.SaveChangesAsync();

        var controller = new GetHistoryController(
            new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            new DavDatabaseClient(db),
            config,
            new ProviderUsageTracker());

        // Search by older job name (with pageSize=1 so page 1 normally excludes it)
        var bySearch = await controller.GetHistoryAsync(new GetHistoryRequest
        {
            Limit = 1,
            Search = "older.show",
        });
        Assert.Equal(1, bySearch.History.TotalCount);
        Assert.Equal("Older.Show.S01E01", Assert.Single(bySearch.History.Slots).JobName);

        // Search by fail message + failed status
        var byFailed = await controller.GetHistoryAsync(new GetHistoryRequest
        {
            Limit = 10,
            Search = "missing articles",
            Status = "failed",
        });
        Assert.Equal(1, byFailed.History.TotalCount);
        Assert.Equal("Broken.Movie.2026", Assert.Single(byFailed.History.Slots).JobName);

        // Importing status excludes finished history rows
        var byImporting = await controller.GetHistoryAsync(new GetHistoryRequest
        {
            Limit = 10,
            Status = "importing",
        });
        Assert.Equal(0, byImporting.History.TotalCount);
        Assert.Empty(byImporting.History.Slots);
    }
}
