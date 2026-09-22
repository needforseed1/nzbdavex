using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Database;

public class ReleaseMigrationTests
{
    // Last application database migration shipped in v1.5.1.
    private const string Release151 = "20260723000000_Add-Submission-Source";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradePreservesReleasedDataAndSupportsEpisodeRecoveries(bool withEarlierRecovery)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<DavDatabaseContext>()
            .UseSqlite(connection)
            .ReplaceService<IMigrationsSqlGenerator,
                NzbWebDAV.Database.MigrationHelpers.SqliteMigrationsSqlGenerator<SqliteMigrationsSqlGenerator>>()
            .Options;
        await using var db = new DavDatabaseContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Release151);
        Assert.Equal(Release151, (await db.Database.GetAppliedMigrationsAsync()).Last());

        var sourceId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var resultId = Guid.NewGuid();
        var blobId = Guid.NewGuid();
        var checkedAt = DateTimeOffset.FromUnixTimeSeconds(1788739200);
        const string path = "/nzbs/Show.S01/Show.S01E01.mkv";
        db.NzbNames.Add(new NzbName { Id = sourceId, FileName = "Show.S01.nzb" });
        db.Items.Add(new DavItem
        {
            Id = itemId, IdPrefix = "abcde", CreatedAt = checkedAt.UtcDateTime,
            Name = "Show.S01E01.mkv", Path = path, Type = DavItem.ItemType.UsenetFile,
            SubType = DavItem.ItemSubType.NzbFile, NzbBlobId = sourceId, FileBlobId = blobId,
            FileSize = 123456, LastHealthCheck = checkedAt, NextHealthCheck = checkedAt.AddDays(7),
        });
        await db.SaveChangesAsync();
        // Insert through the old schema: DetailsJson does not exist in v1.5.1.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "HealthCheckResults"
                ("Id", "CreatedAt", "DavItemId", "Path", "Result", "RepairStatus", "Message")
            VALUES ({resultId}, {checkedAt.ToUnixTimeSeconds()}, {itemId}, {path}, 1, 3, 'missing article');
            """);

        var verifiedDownload = Guid.NewGuid().ToString().ToUpperInvariant();
        if (withEarlierRecovery)
        {
            await migrator.MigrateAsync("20260906000000_Add-Health-Recoveries");
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "HealthRecoveries"
                    ("DavItemId", "ResultId", "RunId", "Revision", "RequestedAt", "SubmittedAt",
                     "State", "Message", "IndexerId", "HistoryBaseline", "VerifiedDownloadId", "ExcludedTitlesJson")
                VALUES ({itemId}, {resultId}, {Guid.NewGuid()}, 1, 100, 200,
                    'Imported', 'old recovery', 0, 0, {verifiedDownload}, '[]');
                INSERT INTO "HealthCheckJobs"
                    ("DavItemId", "RunId", "Revision", "Path", "RequestedAt", "Manual", "OverrideWindow",
                     "State", "CheckedSegments", "TotalSegments", "Fingerprint")
                VALUES ({itemId}, {Guid.NewGuid()}, 1, {path}, 100, 1, 0, 'Pending', 2, 10, 'saved-progress');
                """);
        }

        await migrator.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Empty(await db.HealthRecoveryDismissals.ToListAsync());
        db.ChangeTracker.Clear();

        var file = await db.Items.SingleAsync(x => x.Id == itemId);
        Assert.Equal(path, file.Path);
        Assert.Equal(sourceId, file.NzbBlobId);
        Assert.Equal(blobId, file.FileBlobId);
        Assert.Equal(123456L, file.FileSize);
        Assert.Equal(checkedAt, file.LastHealthCheck);
        Assert.Equal(checkedAt.AddDays(7), file.NextHealthCheck);
        Assert.Equal("Show.S01.nzb", (await db.NzbNames.SingleAsync(x => x.Id == sourceId)).FileName);
        var failure = await db.HealthCheckResults.SingleAsync(x => x.Id == resultId);
        Assert.Equal(itemId, failure.DavItemId);
        Assert.Equal(checkedAt, failure.CreatedAt);
        Assert.Equal(path, failure.Path);
        Assert.Equal(HealthCheckResult.HealthResult.Unhealthy, failure.Result);
        Assert.Equal(HealthCheckResult.RepairAction.ActionNeeded, failure.RepairStatus);
        Assert.Equal("missing article", failure.Message);
        Assert.Null(failure.DetailsJson);

        if (withEarlierRecovery)
        {
            var legacy = await db.HealthRecoveries.SingleAsync();
            Assert.Equal("Partial", legacy.State);
            Assert.Equal("Legacy", legacy.Scope);
            Assert.False(legacy.Automatic);
            Assert.Null(legacy.SourceNzbId);
            Assert.Equal(2, legacy.Revision);
            var receipt = await db.HealthRecoveryDownloadVerifications.SingleAsync();
            Assert.Equal(verifiedDownload.ToLowerInvariant(), receipt.DownloadId);
            Assert.Equal(200, receipt.VerifiedAt);
            var recheck = await db.HealthCheckJobs.SingleAsync();
            Assert.Equal("[]", recheck.MissingArticleIdsJson);
            Assert.Equal(2, recheck.CheckedSegments);
            Assert.Equal("saved-progress", recheck.Fingerprint);
        }

        // Exercise the migrated index and EF model, rather than merely checking that DDL ran.
        var firstEpisode = new HealthRecovery
        {
            DavItemId = Guid.NewGuid(), SourceNzbId = sourceId, Scope = "Episode",
            ResultId = resultId, RunId = Guid.NewGuid(), Automatic = true,
        };
        var secondEpisode = new HealthRecovery
        {
            DavItemId = Guid.NewGuid(), SourceNzbId = sourceId, Scope = "Episode",
            ResultId = resultId, RunId = Guid.NewGuid(),
        };
        db.HealthRecoveries.AddRange(firstEpisode, secondEpisode);
        db.HealthRecoveryDownloadVerifications.Add(new HealthRecoveryDownloadVerification
        {
            DownloadId = Guid.NewGuid().ToString(), VerifiedAt = 300,
        });
        db.HealthRecoveryDismissals.Add(new HealthRecoveryDismissal
        {
            DavItemId = itemId, SourceNzbId = sourceId, Scope = "SeasonPack", DismissedAt = 400,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.HealthRecoveries.CountAsync(x => x.SourceNzbId == sourceId));
        Assert.True((await db.HealthRecoveries.FindAsync(firstEpisode.DavItemId))!.Automatic);
        Assert.False((await db.HealthRecoveries.FindAsync(secondEpisode.DavItemId))!.Automatic);

        var cleanupRunId = Guid.NewGuid();
        db.UnlinkedCleanupRuns.Add(new UnlinkedCleanupRun
        {
            Id = cleanupRunId,
            CreatedAt = checkedAt,
            Status = UnlinkedCleanupRunStatus.Ready,
            CandidateCount = 1,
            RawLinkCount = 5,
            UniqueLinkedFileCount = 5,
        });
        db.Set<UnlinkedCleanupCandidate>().Add(new UnlinkedCleanupCandidate
        {
            RunId = cleanupRunId,
            DavItemId = itemId,
            Path = path,
            CapturedType = (int)DavItem.ItemType.UsenetFile,
            CapturedSubType = (int)DavItem.ItemSubType.NzbFile,
            CapturedCreatedAt = checkedAt.UtcDateTime,
            Outcome = UnlinkedCleanupCandidateOutcome.Pending,
        });
        await db.SaveChangesAsync();

        // Preserve the released cleanup triggers as well as its rows.
        db.Items.Remove(file);
        await db.SaveChangesAsync();
        Assert.True(await db.BlobCleanupItems.AnyAsync(x => x.Id == blobId));
        Assert.True(await db.NzbBlobCleanupItems.AnyAsync(x => x.Id == sourceId));
        Assert.True(await db.HealthCheckResults.AnyAsync(x => x.Id == resultId));
        Assert.True(await db.Set<UnlinkedCleanupCandidate>()
            .AnyAsync(x => x.RunId == cleanupRunId && x.DavItemId == itemId));
        // Dismissal memory survives original-file cleanup and reopening the upgraded database.
        await using var reopened = new DavDatabaseContext(options);
        var dismissal = await reopened.HealthRecoveryDismissals.SingleAsync(x => x.SourceNzbId == sourceId);
        Assert.Equal(itemId, dismissal.DavItemId);
        Assert.Equal("SeasonPack", dismissal.Scope);
        Assert.Equal(400, dismissal.DismissedAt);
    }
}
