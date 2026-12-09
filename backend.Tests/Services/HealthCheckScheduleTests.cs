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
    [InlineData(null, 7, 7, 50)]
    [InlineData(-7, 7, 7, 50)]
    [InlineData(-29, 7, 7, 50)]
    [InlineData(-30, 7, 14, 50)]
    [InlineData(-3650, 7, 14, 50)]
    [InlineData(-3650, 14, 28, 50)]
    [InlineData(-3650, 300, 365, 50)]
    [InlineData(5, 7, 7, 50)]
    [InlineData(-6, 7, 2, 25)]
    [InlineData(-1, 7, 2, 25)]
    [InlineData(0, 7, 2, 25)]
    [InlineData(1, 7, 2, 25)]
    [InlineData(-1, 1, 1, 25)]
    [InlineData(-40, 1, 2, 50)]
    public void HealthyImportUsesTieredBaseIntervalWithBoundedJitter(
        int? releaseOffsetDays, int intervalDays, int expectedBaseDays, int expectedMaxJitterPercent)
    {
        var id = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var release = releaseOffsetDays is { } days ? CheckedAt.AddDays(days) : (DateTimeOffset?)null;
        var item = Imported(release, CheckedAt, intervalDays, id);
        var minExpected = CheckedAt.AddDays(expectedBaseDays);
        var maxExpected = CheckedAt.AddSeconds(expectedBaseDays * 86_400L * (100 + expectedMaxJitterPercent) / 100);

        Assert.NotNull(item.NextHealthCheck);
        Assert.InRange(item.NextHealthCheck!.Value, minExpected, maxExpected);
        Assert.Equal(HealthCheckSchedule.NextHealthyCheck(id, release, CheckedAt, intervalDays), item.NextHealthCheck);
    }

    [Fact]
    public void UncheckedImportStaysImmediatelyEligibleAndBatchSpreadsDeterministically()
    {
        Assert.Null(Imported(CheckedAt.AddYears(-5), null).NextHealthCheck);

        var ids = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        var scheduled = ids.Select(id => Imported(CheckedAt.AddDays(-30), CheckedAt, 7, id).NextHealthCheck!.Value).ToArray();
        var repeated = ids.Select(id => Imported(CheckedAt.AddDays(-30), CheckedAt, 7, id).NextHealthCheck!.Value).ToArray();

        Assert.Equal(scheduled, repeated);
        Assert.True(scheduled.Distinct().Count() > 40);
        Assert.All(scheduled, next => Assert.InRange(next, CheckedAt.AddDays(14), CheckedAt.AddDays(21)));
        Assert.True(scheduled.Max() - scheduled.Min() > TimeSpan.FromDays(4),
            "Expected mature batch to spread broadly across the 7-day jitter window.");
    }

    private static DavItem Imported(DateTimeOffset? release, DateTimeOffset? last, int days = 7, Guid? id = null) =>
        DavItem.New(id ?? Guid.NewGuid(), DavItem.Root, "file.mkv", 100, DavItem.ItemType.UsenetFile,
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
                ReleaseDate INTEGER, LastHealthCheck INTEGER, NextHealthCheck INTEGER, NzbBlobId TEXT);
            CREATE TABLE HealthCheckResults (DavItemId TEXT, Result INTEGER, CreatedAt INTEGER);
            CREATE TABLE HealthCheckJobs (DavItemId TEXT, State TEXT);
            CREATE TABLE HealthRecoveries (SourceNzbId TEXT, State TEXT, DavItemId TEXT, Scope TEXT);
            CREATE TABLE HistoryItems (Id TEXT, SubmissionSource TEXT);
            INSERT INTO HistoryItems VALUES ('download',NULL),('stream','streaming');
            INSERT INTO DavItems (Id, Type, HistoryItemId, ReleaseDate, LastHealthCheck, NextHealthCheck) VALUES
                ('import',2,NULL,NULL,5000000,900000000),
                ('fresh-import',2,NULL,4913600,5000000,900000000),
                ('mature-import',2,NULL,1000000,5000000,900000000),
                ('healthy',2,NULL,4100000,5000000,900000000),
                ('missing',2,NULL,4100000,5000000,5086400),
                ('unverified',2,NULL,4100000,5000000,5003600),
                ('unchecked',2,NULL,4100000,NULL,NULL),
                ('pending',2,NULL,4100000,5000000,900000000),
                ('cancelled',2,NULL,4100000,5000000,5086400),
                ('history',2,'download',4100000,5000000,900000000),
                ('streamed',2,'stream',4100000,5000000,900000000),
                ('directory',1,NULL,NULL,5000000,900000000),
                ('retired',2,NULL,4100000,5000000,NULL),
                ('replaced-episode',2,NULL,4100000,5000000,NULL),
                ('healthy-sibling',2,NULL,4100000,5000000,900000000);
            UPDATE DavItems SET NzbBlobId = 'old-pack' WHERE Id = 'retired';
            UPDATE DavItems SET NzbBlobId = 'partial-pack' WHERE Id IN ('replaced-episode','healthy-sibling');
            INSERT INTO HealthRecoveries VALUES ('old-pack','Replaced','retired','SeasonPack'),
                ('partial-pack','Replaced','replaced-episode','Episode');
            INSERT INTO HealthCheckResults VALUES
                ('healthy',1,5000000),('healthy',0,5000000),
                ('missing',0,4900000),('missing',1,5000000),('unverified',2,5000000);
            INSERT INTO HealthCheckJobs VALUES ('pending','Pending'),('cancelled','Cancelled');
            """);

        Assert.Equal(6, await HealthCheckSchedule.RecalculateAsync(db, 7, default));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("import", null, 5000000, 7), await Next("import"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("fresh-import", 4913600, 5000000, 7), await Next("fresh-import"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("mature-import", 1000000, 5000000, 7), await Next("mature-import"));
        Assert.True((long)(await Next("mature-import"))! >= 5000000L + 14 * 86_400L);
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("healthy", 4100000, 5000000, 7), await Next("healthy"));
        Assert.Equal(5086400L, await Next("missing"));
        Assert.Equal(5003600L, await Next("unverified"));
        Assert.Equal(DBNull.Value, await Next("unchecked"));
        Assert.Equal(DBNull.Value, await Next("retired"));
        Assert.Equal(DBNull.Value, await Next("replaced-episode"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("healthy-sibling", 4100000, 5000000, 7), await Next("healthy-sibling"));
        Assert.Equal(900000000L, await Next("pending"));
        Assert.Equal(5086400L, await Next("cancelled"));
        Assert.Equal(900000000L, await Next("history"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("streamed", 4100000, 5000000, 7), await Next("streamed"));
        Assert.Equal(900000000L, await Next("directory"));

        // Fresh import uses 2-day base (< 7d), so changing interval 7 -> 3 leaves fresh-import unchanged and updates the other 5.
        Assert.Equal(0, await HealthCheckSchedule.RecalculateAsync(db, 7, default));
        Assert.Equal(5, await HealthCheckSchedule.RecalculateAsync(db, 3, default));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("import", null, 5000000, 3), await Next("import"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("fresh-import", 4913600, 5000000, 3), await Next("fresh-import"));
        Assert.Equal(HealthCheckSchedule.NextHealthyCheckUnixSeconds("mature-import", 1000000, 5000000, 3), await Next("mature-import"));

        // Dropping interval to 1 day also updates fresh-import.
        Assert.Equal(6, await HealthCheckSchedule.RecalculateAsync(db, 1, default));

        async Task<object?> Next(string id)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT NextHealthCheck FROM DavItems WHERE Id = $id";
            command.Parameters.AddWithValue("$id", id);
            return await command.ExecuteScalarAsync();
        }
    }
}
