using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.ClearWatchdogEntries;
using NzbWebDAV.Api.Controllers.GetHistoryItemDetail;
using NzbWebDAV.Api.Controllers.GetWatchdogEntries;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Api.SabControllers.GetQueue;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Database.Models.Metrics;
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

    [Fact]
    public async Task BuildDetailAsync_IncludesSegmentsEncryptedMountPathsAndHealthHistory()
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
            new() { ConfigName = "rclone.mount-dir", ConfigValue = "/mnt/user/media/remote/nzbdav" },
            new() { ConfigName = "media.library-dir", ConfigValue = "/mnt/user/media" },
            new() { ConfigName = "arr.instances", ConfigValue = "{\"RadarrInstances\":[{\"Host\":\"http://radarr:7878\",\"ApiKey\":\"abc\"}],\"SonarrInstances\":[],\"QueueRules\":[]}" },
        ]);

        var clickId = Guid.NewGuid();
        var winningQueueItemId = Guid.NewGuid();
        var catFolder = DavItem.New(
            Guid.NewGuid(), DavItem.ContentFolder, "movies", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, null, null);
        var releaseFolder = DavItem.New(
            Guid.NewGuid(), catFolder, "Practical.Magic.2.2026", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, null, null);
        var releaseDate = DateTimeOffset.UtcNow.AddDays(-5);
        var lastCheck = DateTimeOffset.UtcNow.AddMinutes(-15);
        // Simulate post-import state: HistoryItemId is null, NzbBlobId links to winningQueueItemId.
        var videoFile = DavItem.New(
            Guid.NewGuid(), releaseFolder, "Practical.Magic.2.2026.mkv", 69_900_000_000,
            DavItem.ItemType.UsenetFile, DavItem.ItemSubType.MultipartFile,
            releaseDate, lastCheck, historyItemId: null, fileBlobId: null, nzbBlobId: winningQueueItemId);

        db.Items.AddRange(catFolder, releaseFolder, videoFile);
        db.MultipartFiles.Add(new DavMultipartFile
        {
            Id = videoFile.Id,
            Metadata = new DavMultipartFile.Meta
            {
                ArchivePassword = "secret",
                FileParts =
                [
                    new DavMultipartFile.FilePart { SegmentIds = ["seg1", "seg2", "seg3"] },
                ],
                PendingParts =
                [
                    new DavMultipartFile.PendingPart { SegmentIds = ["seg4", "seg5"] },
                ],
            },
        });
        db.NzbNames.Add(new NzbName { Id = winningQueueItemId, FileName = "Practical.Magic.2.2026.nzb" });
        db.WatchdogEntries.Add(new WatchdogEntry
        {
            ClickId = clickId,
            QueueItemId = winningQueueItemId,
            AttemptedAt = DateTimeOffset.UtcNow.AddHours(-2),
            ContentType = "movies",
            RequestedTitle = "Practical.Magic.2.2026",
            CandidateTitle = "Practical.Magic.2.2026",
            IndexerName = "NZBGeek",
            Size = 69_900_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 450,
            IsWinner = true,
        });
        var olderCheck = new HealthCheckResult
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            DavItemId = videoFile.Id,
            Path = videoFile.Path,
            Result = HealthCheckResult.HealthResult.Healthy,
            RepairStatus = HealthCheckResult.RepairAction.None,
            Details = new HealthCheckDetails { DurationMs = 1200, CheckedSegments = 5, TotalSegments = 5 },
        };
        var latestUnhealthy = new HealthCheckResult
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-15),
            DavItemId = videoFile.Id,
            Path = videoFile.Path,
            Result = HealthCheckResult.HealthResult.Unhealthy,
            RepairStatus = HealthCheckResult.RepairAction.ActionNeeded,
            Message = "Missing article seg4",
            Details = new HealthCheckDetails { DurationMs = 800, CheckedSegments = 3, TotalSegments = 5, Manual = true },
        };
        db.HealthCheckResults.AddRange(olderCheck, latestUnhealthy);
        await db.SaveChangesAsync();

        // Lookup by ClickId (distinct from winningQueueItemId) still finds mounted file via winner's QueueItemId!
        var detail = await GetHistoryItemDetailController.BuildDetailAsync(
            clickId, db, config, includeReads: false, blobExists: id => id == winningQueueItemId);

        Assert.NotNull(detail);
        Assert.Equal("File", detail.Kind);
        Assert.True(detail.Encrypted);
        Assert.Equal(5, detail.SegmentCount);
        Assert.Equal(releaseDate.ToUnixTimeSeconds(), detail.ReleaseDateUnix);
        Assert.Equal(2, detail.MountPaths.Count);
        Assert.Equal("/mnt/user/media/remote/nzbdav/completed-symlinks/movies/Practical.Magic.2.2026/Practical.Magic.2.2026.mkv", detail.MountPaths[0]);
        Assert.Contains("/mnt/user/media/remote/nzbdav/.ids/", detail.MountPaths[1]);
        Assert.EndsWith(videoFile.Id.ToString(), detail.MountPaths[1]);

        Assert.NotNull(detail.Health);
        Assert.Equal("Unhealthy", detail.Health.Status);
        Assert.Equal(latestUnhealthy.Id.ToString(), detail.Health.RepairResultId);
        Assert.True(detail.Health.CanRepairViaArr);
        Assert.Equal(2, detail.Health.History.Count);
        Assert.Equal("Unhealthy", detail.Health.History[0].Result);
        Assert.True(detail.Health.History[0].Manual);
        Assert.Equal("Missing article seg4", detail.Health.History[0].Message);
        Assert.Equal("Healthy", detail.Health.History[1].Result);
    }

    [Fact]
    public void BuildReadsSummary_ComputesMedianFirstByteAndRecentSessions()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sessions = new List<ReadSession>
        {
            new()
            {
                Id = Guid.NewGuid(),
                EndedAt = nowMs - 60_000,
                DurationMs = 15_000,
                Path = "/content/movies/test.mkv",
                BytesServed = 330_900_000,
                FirstByteMs = 2196,
                ClientUserAgent = "rclone/v1.68.2",
                EndReason = ReadSession.EndReasonCode.Completed,
            },
            new()
            {
                Id = Guid.NewGuid(),
                EndedAt = nowMs - 120_000,
                DurationMs = 12_000,
                Path = "/content/movies/test.mkv",
                BytesServed = 331_700_000,
                FirstByteMs = 1017,
                ClientUserAgent = "rclone/v1.68.2",
                EndReason = ReadSession.EndReasonCode.Completed,
            },
            new()
            {
                Id = Guid.NewGuid(),
                EndedAt = nowMs - 180_000,
                DurationMs = 10_000,
                Path = "/content/movies/test.mkv",
                BytesServed = 336_700_000,
                FirstByteMs = 0,
                PlexPlayer = "Apple TV",
                EndReason = ReadSession.EndReasonCode.Completed,
            },
        };

        var summary = GetHistoryItemDetailController.BuildReadsSummary(sessions);
        Assert.Equal(3, summary.Count);
        Assert.Equal(999_300_000, summary.TotalBytesServed);
        Assert.Equal(1017, summary.MedianFirstByteMs);
        Assert.Equal("WebDAV", summary.LastClient);
        Assert.Equal(3, summary.Recent.Count);
        Assert.Equal("WebDAV", summary.Recent[0].Source);
        Assert.Equal(2196, summary.Recent[0].FirstByteMs);
        Assert.Equal("Apple TV", summary.Recent[2].Source);
        Assert.Equal(0, summary.Recent[2].FirstByteMs);
    }

    [Fact]
    public async Task BuildDetailAsync_ReportsPartialImportSampledHealthInsteadOfUnchecked()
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
            Guid.NewGuid(), catFolder, "Sopranos.S02E13", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, null, null);
        var videoFile = DavItem.New(
            Guid.NewGuid(), releaseFolder, "Sopranos.S02E13.mkv", 28_340_000_000,
            DavItem.ItemType.UsenetFile, DavItem.ItemSubType.NzbFile,
            DateTimeOffset.UtcNow, lastHealthCheck: null, historyItemId: null, fileBlobId: null, nzbBlobId: queueItemId);

        db.Items.AddRange(catFolder, releaseFolder, videoFile);
        db.NzbFiles.Add(new DavNzbFile
        {
            Id = videoFile.Id,
            SegmentIds = Enumerable.Range(0, 1000).Select(i => $"seg-{i}").ToArray(),
        });
        db.WatchdogEntries.Add(new WatchdogEntry
        {
            ClickId = queueItemId,
            QueueItemId = queueItemId,
            AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            ContentType = "tv-dav",
            RequestedTitle = "Sopranos.S02E13",
            CandidateTitle = "Sopranos.S02E13",
            IndexerName = "NZBGeek",
            Size = 28_340_000_000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 500,
            HealthStatsJson = JsonSerializer.Serialize(new
            {
                TotalArticles = 504,
                FoundArticles = 504,
                MissingArticles = 0,
                Providers = Array.Empty<object>(),
            }),
            IsWinner = true,
        });
        await db.SaveChangesAsync();

        var detail = await GetHistoryItemDetailController.BuildDetailAsync(
            queueItemId, db, config, includeReads: false, blobExists: _ => false);

        Assert.NotNull(detail?.Health);
        Assert.Equal("Healthy", detail.Health.Status);
        Assert.Equal("sampled", detail.Health.Scope);
        Assert.Equal(504, detail.Health.CheckedArticles);
        Assert.Equal(1000, detail.Health.TotalArticles);
        Assert.NotNull(detail.Health.LastCheckUnix);
    }

    [Fact]
    public async Task BuildDetailAndHistory_HidesNzbBlobIdWhenBlobMissingOnDisk()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "api.key", ConfigValue = "test-key" }]);

        var presentId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        db.NzbNames.AddRange(
            new NzbName { Id = presentId, FileName = "Present.nzb" },
            new NzbName { Id = missingId, FileName = "Pruned.nzb" });
        db.HistoryItems.AddRange(
            new HistoryItem
            {
                Id = presentId,
                CreatedAt = DateTime.Now.AddMinutes(-2),
                FileName = "Present.nzb",
                JobName = "Present",
                Category = "movies",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 1000,
                NzbBlobId = presentId,
            },
            new HistoryItem
            {
                Id = missingId,
                CreatedAt = DateTime.Now.AddMinutes(-1),
                FileName = "Pruned.nzb",
                JobName = "Pruned",
                Category = "movies",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 1000,
                NzbBlobId = missingId,
            });
        await db.SaveChangesAsync();

        bool BlobExists(Guid id) => id == presentId;

        var presentDetail = await GetHistoryItemDetailController.BuildDetailAsync(
            presentId, db, config, includeReads: false, blobExists: BlobExists);
        var missingDetail = await GetHistoryItemDetailController.BuildDetailAsync(
            missingId, db, config, includeReads: false, blobExists: BlobExists);

        Assert.Equal(presentId.ToString(), presentDetail?.NzbBlobId);
        Assert.Null(missingDetail?.NzbBlobId);

        var controller = new GetHistoryController(
            new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            new DavDatabaseClient(db),
            config,
            new ProviderUsageTracker(),
            settlementSignal: null,
            longPollTimeout: null,
            blobExists: BlobExists);
        var history = await controller.GetHistoryAsync(new GetHistoryRequest { Limit = 10 });
        var slotsById = history.History.Slots.ToDictionary(s => s.NzoId);

        Assert.Equal(presentId.ToString(), slotsById[presentId.ToString()].NzbBlobId);
        Assert.Null(slotsById[missingId.ToString()].NzbBlobId);
    }

    [Fact]
    public async Task BuildDetailAsync_HandlesSidecarPrimaryFileAndStrmMountPaths()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var symlinkConfig = new ConfigManager();
        symlinkConfig.UpdateValues([
            new() { ConfigName = "api.key", ConfigValue = "test-key" },
            new() { ConfigName = "api.strm-key", ConfigValue = "strm-secret" },
            new() { ConfigName = "api.import-strategy", ConfigValue = "symlinks" },
            new() { ConfigName = "rclone.mount-dir", ConfigValue = "/mnt/remote/nzbdav" },
        ]);

        var historyId = Guid.NewGuid();
        var catFolder = DavItem.New(
            Guid.NewGuid(), DavItem.ContentFolder, "movies", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, null, null);
        var releaseFolder = DavItem.New(
            Guid.NewGuid(), catFolder, "Dune.2021", null,
            DavItem.ItemType.Directory, DavItem.ItemSubType.Directory,
            null, null, historyId, null);
        var videoFile = DavItem.New(
            Guid.NewGuid(), releaseFolder, "Dune.2021.mkv", 25_000_000_000,
            DavItem.ItemType.UsenetFile, DavItem.ItemSubType.NzbFile,
            null, null, historyId, null);
        var subtitleFile = DavItem.New(
            Guid.NewGuid(), releaseFolder, "Dune.2021.en.srt", 45_000,
            DavItem.ItemType.UsenetFile, DavItem.ItemSubType.NzbFile,
            null, null, historyId, null);

        db.Items.AddRange(catFolder, releaseFolder, videoFile, subtitleFile);
        db.HistoryItems.Add(new HistoryItem
        {
            Id = historyId,
            CreatedAt = DateTime.Now,
            FileName = "Dune.2021.nzb",
            JobName = "Dune.2021",
            Category = "movies",
            DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
            TotalSegmentBytes = 25_000_045_000,
            DownloadDirId = releaseFolder.Id,
        });
        await db.SaveChangesAsync();

        var symlinkDetail = await GetHistoryItemDetailController.BuildDetailAsync(
            historyId, db, symlinkConfig, includeReads: false, blobExists: _ => false);

        Assert.NotNull(symlinkDetail);
        Assert.Equal("Folder", symlinkDetail.Kind);
        Assert.Equal(2, symlinkDetail.MountPaths.Count);
        Assert.Equal("/mnt/remote/nzbdav/completed-symlinks/movies/Dune.2021", symlinkDetail.MountPaths[0]);
        Assert.Contains($"/.ids/", symlinkDetail.MountPaths[1]);
        Assert.Contains(videoFile.Id.ToString(), symlinkDetail.MountPaths[1]);

        var strmConfig = new ConfigManager();
        strmConfig.UpdateValues([
            new() { ConfigName = "api.key", ConfigValue = "test-key" },
            new() { ConfigName = "api.import-strategy", ConfigValue = "strm" },
            new() { ConfigName = "api.completed-downloads-dir", ConfigValue = "/data/strm-completed" },
        ]);

        var strmDetail = await GetHistoryItemDetailController.BuildDetailAsync(
            historyId, db, strmConfig, includeReads: false, blobExists: _ => false);

        Assert.NotNull(strmDetail);
        var strmPath = Assert.Single(strmDetail.MountPaths);
        Assert.Equal("/data/strm-completed/movies/Dune.2021", strmPath);
    }

    [Fact]
    public async Task GetHistoryAsync_SearchMatchesWatchdogCandidateAndProviderHost()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigManager();
        config.UpdateValues([new() { ConfigName = "api.key", ConfigValue = "test-key" }]);

        var matchedId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        db.HistoryItems.AddRange(
            new HistoryItem
            {
                Id = matchedId,
                CreatedAt = DateTime.Now.AddMinutes(-10),
                FileName = "Show.S01E01.nzb",
                JobName = "Show.S01E01",
                Category = "tv",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 1000,
            },
            new HistoryItem
            {
                Id = otherId,
                CreatedAt = DateTime.Now.AddMinutes(-5),
                FileName = "Other.Show.nzb",
                JobName = "Other.Show",
                Category = "tv",
                DownloadStatus = HistoryItem.DownloadStatusOption.Completed,
                TotalSegmentBytes = 1000,
            });
        db.WatchdogEntries.Add(new WatchdogEntry
        {
            ClickId = matchedId,
            QueueItemId = matchedId,
            AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ContentType = "tv",
            RequestedTitle = "Show.S01E01",
            CandidateTitle = "Show.S01E01.PROPER.2160p",
            IndexerName = "NZBGeek",
            ProviderHost = "news.eweka.nl (100%)",
            Size = 1000,
            RankIndex = 0,
            Result = WatchdogEntry.Outcome.QueueCompleted,
            DurationMs = 500,
            IsWinner = true,
        });
        await db.SaveChangesAsync();

        var controller = new GetHistoryController(
            new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            new DavDatabaseClient(db),
            config,
            new ProviderUsageTracker(),
            settlementSignal: null,
            longPollTimeout: null,
            blobExists: _ => false);

        var byProvider = await controller.GetHistoryAsync(new GetHistoryRequest { Limit = 10, Search = "eweka" });
        Assert.Equal(matchedId.ToString(), Assert.Single(byProvider.History.Slots).NzoId);

        var byCandidate = await controller.GetHistoryAsync(new GetHistoryRequest { Limit = 10, Search = "PROPER.2160p" });
        Assert.Equal(matchedId.ToString(), Assert.Single(byCandidate.History.Slots).NzoId);
    }

    [Fact]
    public async Task ClearWatchdogEntries_DeletesTargetedClickIdsWithoutAffectingOthers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var clickA = Guid.NewGuid();
        var clickB = Guid.NewGuid();
        db.WatchdogEntries.AddRange(
            new WatchdogEntry
            {
                ClickId = clickA,
                AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                ContentType = "tv-dav",
                RequestedTitle = "Show.A",
                CandidateTitle = "Show.A.Attempt1",
                IndexerName = "NZBGeek",
                Size = 1000,
                RankIndex = 0,
                Result = WatchdogEntry.Outcome.PreVerifyDead,
                DurationMs = 100,
                IsWinner = false,
            },
            new WatchdogEntry
            {
                ClickId = clickA,
                QueueItemId = clickA,
                AttemptedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                ContentType = "tv-dav",
                RequestedTitle = "Show.A",
                CandidateTitle = "Show.A.Attempt2",
                IndexerName = "NZBGeek",
                Size = 1000,
                RankIndex = 1,
                Result = WatchdogEntry.Outcome.QueueCompleted,
                DurationMs = 500,
                IsWinner = true,
            },
            new WatchdogEntry
            {
                ClickId = clickB,
                QueueItemId = clickB,
                AttemptedAt = DateTimeOffset.UtcNow,
                ContentType = "tv-dav",
                RequestedTitle = "Show.B",
                CandidateTitle = "Show.B",
                IndexerName = "DrunkenSlug",
                Size = 2000,
                RankIndex = 0,
                Result = WatchdogEntry.Outcome.QueueCompleted,
                DurationMs = 400,
                IsWinner = true,
            });
        await db.SaveChangesAsync();

        var deleted = await ClearWatchdogEntriesController.DeleteAsync(db, [clickA]);
        Assert.Equal(2, deleted);

        var remaining = await db.WatchdogEntries.AsNoTracking().ToListAsync();
        Assert.Equal(clickB, Assert.Single(remaining).ClickId);

        var clearedAll = await ClearWatchdogEntriesController.DeleteAsync(db, clickIds: null);
        Assert.Equal(1, clearedAll);
        Assert.Empty(await db.WatchdogEntries.AsNoTracking().ToListAsync());
    }
}
