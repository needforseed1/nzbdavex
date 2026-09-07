using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Migrations;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Services;

public class HealthRecoveryVerificationReceiptTests
{
    [Fact]
    public async Task MigrationPreservesLegacyReceiptAndNormalizesMixedCaseDownloadIds()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE HealthRecoveries (VerifiedDownloadId TEXT, SubmittedAt INTEGER NOT NULL)");
        var lower = Guid.NewGuid().ToString();
        var upper = Guid.NewGuid().ToString().ToUpperInvariant();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO HealthRecoveries VALUES ({lower}, {100L}), ({upper}, {200L}), ({upper.ToLowerInvariant()}, {200L}), (NULL, {300L})");

        foreach (var operation in new AddRecoveryVerificationReceipts().UpOperations.Cast<SqlOperation>())
            await db.Database.ExecuteSqlRawAsync(operation.Sql);

        var receipts = await db.HealthRecoveryDownloadVerifications.ToDictionaryAsync(v => v.DownloadId);
        Assert.Equal(2, receipts.Count);
        Assert.Equal(100L, receipts[lower].VerifiedAt);
        Assert.Equal(200L, receipts[upper.ToLowerInvariant()].VerifiedAt);
    }

    [Fact]
    public async Task RemovingSabHistoryPreservesDownloadVerificationReceipt()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DavDatabaseContext(new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var downloadId = Guid.NewGuid();
        db.HistoryItems.Add(new HistoryItem { Id = downloadId, FileName = "Replacement.nzb", JobName = "Replacement",
            Category = "tv", CreatedAt = DateTime.UtcNow, DownloadStatus = HistoryItem.DownloadStatusOption.Completed });
        db.HealthRecoveryDownloadVerifications.Add(new HealthRecoveryDownloadVerification
        {
            DownloadId = downloadId.ToString(), VerifiedAt = 100
        });
        await db.SaveChangesAsync();

        await db.HistoryItems.Where(h => h.Id == downloadId).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();

        Assert.Empty(await db.HistoryItems.ToListAsync());
        Assert.Equal(downloadId.ToString(), (await db.HealthRecoveryDownloadVerifications.SingleAsync()).DownloadId);
    }
}
