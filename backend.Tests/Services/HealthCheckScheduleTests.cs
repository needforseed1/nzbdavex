using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class HealthCheckScheduleTests
{
    private static readonly DateTimeOffset CheckedAt =
        new(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null)]
    [InlineData(-3650)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(5)]
    public void SuccessfulImportUsesSevenDaysRegardlessOfReleaseDate(int? releaseOffset)
    {
        var item = Imported(releaseOffset is { } days ? CheckedAt.AddDays(days) : null, CheckedAt);
        Assert.Equal(CheckedAt.AddDays(7), item.NextHealthCheck);
    }

    [Fact]
    public void CustomImportIntervalAndUncheckedImportsAreRespected()
    {
        Assert.Equal(CheckedAt.AddDays(3), Imported(null, CheckedAt, 3).NextHealthCheck);
        Assert.Null(Imported(CheckedAt.AddYears(-5), null).NextHealthCheck);
    }

    private static DavItem Imported(DateTimeOffset? release, DateTimeOffset? last, int days = 7) =>
        DavItem.New(Guid.NewGuid(), DavItem.Root, "file.mkv", 100, DavItem.ItemType.UsenetFile,
            DavItem.ItemSubType.NzbFile, release, last, null, Guid.NewGuid(),
            healthRecheckIntervalDays: days);

    [Fact]
    public async Task RecalculationUpdatesSuccessfulImportsAndLatestSuccessButPreservesOtherWork()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new DbContext(new DbContextOptionsBuilder().UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE DavItems (Id TEXT PRIMARY KEY, Type INTEGER, HistoryItemId TEXT,
                LastHealthCheck INTEGER, NextHealthCheck INTEGER, NzbBlobId TEXT);
            CREATE TABLE HealthCheckResults (DavItemId TEXT, Result INTEGER, CreatedAt INTEGER);
            CREATE TABLE HealthCheckJobs (DavItemId TEXT, State TEXT);
            CREATE TABLE HealthRecoveries (SourceNzbId TEXT, State TEXT, DavItemId TEXT, Scope TEXT);
            CREATE TABLE HistoryItems (Id TEXT, SubmissionSource TEXT);
            INSERT INTO HistoryItems VALUES ('download',NULL),('stream','streaming');
            INSERT INTO DavItems (Id, Type, HistoryItemId, LastHealthCheck, NextHealthCheck) VALUES
                ('import',2,NULL,1000000,900000000),
                ('healthy',2,NULL,1000000,900000000),
                ('missing',2,NULL,1000000,1086400),
                ('unverified',2,NULL,1000000,1003600),
                ('unchecked',2,NULL,NULL,NULL),
                ('pending',2,NULL,1000000,900000000),
                ('cancelled',2,NULL,1000000,1086400),
                ('history',2,'download',1000000,900000000),
                ('streamed',2,'stream',1000000,900000000),
                ('directory',1,NULL,1000000,900000000),
                ('retired',2,NULL,1000000,NULL),
                ('replaced-episode',2,NULL,1000000,NULL),
                ('healthy-sibling',2,NULL,1000000,900000000);
            UPDATE DavItems SET NzbBlobId = 'old-pack' WHERE Id = 'retired';
            UPDATE DavItems SET NzbBlobId = 'partial-pack' WHERE Id IN ('replaced-episode','healthy-sibling');
            INSERT INTO HealthRecoveries VALUES ('old-pack','Replaced','retired','SeasonPack'),
                ('partial-pack','Replaced','replaced-episode','Episode');
            INSERT INTO HealthCheckResults VALUES
                ('healthy',1,1000000),('healthy',0,1000000),
                ('missing',0,900000),('missing',1,1000000),('unverified',2,1000000);
            INSERT INTO HealthCheckJobs VALUES ('pending','Pending'),('cancelled','Cancelled');
            """);

        Assert.Equal(4, await HealthCheckSchedule.RecalculateAsync(db, 7, default));
        Assert.Equal(1604800L, await Next("import"));
        Assert.Equal(1604800L, await Next("healthy"));
        Assert.Equal(1086400L, await Next("missing"));
        Assert.Equal(1003600L, await Next("unverified"));
        Assert.Equal(DBNull.Value, await Next("unchecked"));
        Assert.Equal(DBNull.Value, await Next("retired"));
        Assert.Equal(DBNull.Value, await Next("replaced-episode"));
        Assert.Equal(1604800L, await Next("healthy-sibling"));
        Assert.Equal(900000000L, await Next("pending"));
        Assert.Equal(1086400L, await Next("cancelled"));
        Assert.Equal(900000000L, await Next("history"));
        Assert.Equal(1604800L, await Next("streamed"));
        Assert.Equal(900000000L, await Next("directory"));
        Assert.Equal(0, await HealthCheckSchedule.RecalculateAsync(db, 7, default));
        Assert.Equal(4, await HealthCheckSchedule.RecalculateAsync(db, 3, default));
        Assert.Equal(1259200L, await Next("import"));

        async Task<object?> Next(string id)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT NextHealthCheck FROM DavItems WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            return await command.ExecuteScalarAsync();
        }
    }
}
