using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NzbWebDAV.Api.Controllers.GetOverviewStats;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services.Metrics;
using Xunit;

namespace NzbWebDAV.Tests.Services;

public class OverviewMetricsTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;
    private static readonly long Now = new DateTimeOffset(2026, 9, 4, 12, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Fact]
    public void DailySparkIncludesBothPartialHours()
    {
        var (start, size, count) = GetOverviewStatsController.ResolveSparkWindow(Now - Day, Now, Hour);
        Assert.Equal(25, count);
        Assert.Equal(0, (Now - Day - start) / size);
        Assert.Equal(count - 1, (Now - start) / size);
    }

    [Fact]
    public void RetainedSparkCoversRecentYearIncludingToday()
    {
        var (start, size, count) = GetOverviewStatsController.ResolveSparkWindow(0, Now, Day);
        Assert.Equal(366, count);
        Assert.Equal(count - 1, (Now - start) / size);
        Assert.True(start <= Now - 365 * Day);
        Assert.True(start > Now - 366 * Day);
    }

    [Fact]
    public void ActivityPreservesIdleBucketsAndWindowEdges()
    {
        var start = Now - Day;
        var points = new List<GetOverviewStatsResponse.ThroughputPoint>
        {
            new() { Bucket = start + Minute, Articles = 5, Errors = 2 },
            new() { Bucket = Now - Minute, Articles = 3, BytesServed = 100 },
        };
        var result = GetOverviewStatsController.FillThroughputGaps(points, start, Now, Minute);
        Assert.Equal(1441, result.Count);
        Assert.Equal(start, result[0].Bucket);
        Assert.Equal(Now, result[^1].Bucket);
        Assert.Equal(0, result[720].Articles);
        Assert.Equal(8, result.Sum(p => p.Articles));
        Assert.Equal(2, result.Sum(p => p.Errors));
        Assert.Equal(100, result.Sum(p => p.BytesServed));
    }

    [Fact]
    public void RetainedActivityStartsAtFirstDataAndEmptyHistoryStaysEmpty()
    {
        var today = Now - Now % Day;
        var points = new List<GetOverviewStatsResponse.ThroughputPoint> { new() { Bucket = today - 2 * Day, Articles = 1 } };
        var result = GetOverviewStatsController.FillThroughputGaps(points, 0, Now, Day);
        Assert.Equal(3, result.Count);
        Assert.Equal(today, result[^1].Bucket);
        Assert.Empty(GetOverviewStatsController.FillThroughputGaps([], 0, Now, Day));
    }

    [Fact]
    public async Task HourlyRefreshIncludesOpenHourAndIsIdempotent()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>().UseSqlite(connection).Options;
        await using var db = new MetricsDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var hour = Now - Now % Hour;
        db.ProviderMinutes.AddRange(
            new ProviderMinute { Minute = hour - Minute, Provider = "test", Articles = 2, Errors = 1, BytesFetched = 10 },
            new ProviderMinute { Minute = hour + Minute, Provider = "test", Articles = 4, Errors = 1, BytesFetched = 20, FailoverSaves = 1 });
        await db.SaveChangesAsync();
        await MetricsRollupService.RefreshRecentHoursAsync(db, Now - Minute);
        await MetricsRollupService.RefreshRecentHoursAsync(db, Now - Minute);
        var rows = await db.ProviderHourly.OrderBy(x => x.Hour).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows[0].Articles);
        Assert.Equal(hour, rows[1].Hour);
        Assert.Equal(4, rows[1].Articles);
        Assert.Equal(1, rows[1].Errors);
        Assert.Equal(20, rows[1].BytesFetched);
        Assert.Equal(1, rows[1].FailoverSaves);
    }

    [Fact]
    public async Task RollupsKeepMissingArticlesApartFromFailures()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>().UseSqlite(connection).Options;
        await using var db = new MetricsDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var minute = Now - Now % Minute - Minute;
        db.SegmentFetches.AddRange(
            Fetch(minute, SegmentFetch.FetchStatus.Missing, retries: 1),
            Fetch(minute + 1, SegmentFetch.FetchStatus.Missing, retries: 1),
            Fetch(minute + 2, SegmentFetch.FetchStatus.Timeout, retries: 1),
            Fetch(minute + 3, SegmentFetch.FetchStatus.Ok, retries: 1));
        await db.SaveChangesAsync();

        await MetricsRollupService.RollupMinuteAsync(db, minute);
        await MetricsRollupService.RefreshRecentHoursAsync(db, minute);

        var row = Assert.Single(await db.ProviderHourly.ToListAsync());
        Assert.Equal(4, row.Articles);
        Assert.Equal(3, row.Errors);
        Assert.Equal(2, row.Missing);
        Assert.Equal(1, row.FailoverSaves);
    }

    [Fact]
    public async Task MissingMigrationBackfillsRetainedFetches()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>()
            .UseSqlite(connection)
            .ReplaceService<IMigrationsSqlGenerator,
                NzbWebDAV.Database.MigrationHelpers.SqliteMigrationsSqlGenerator<SqliteMigrationsSqlGenerator>>()
            .Options;
        await using var db = new MetricsDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20260812010000_Add-Playback-Read-Ahead");

        var hour = Now - Now % Hour;
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO SegmentFetches (At, Provider, Bytes, DurationMs, Status, Retries)
            VALUES ({0}, 'backup', 0, 1, 1, 1), ({0}, 'backup', 0, 1, 2, 1), ({1}, 'backup', 0, 1, 1, 1);
            INSERT INTO ProviderMinutes (Minute, Provider, Articles, BytesFetched, Errors, Retries, FailoverSaves, SumDurationMs)
            VALUES ({2}, 'backup', 2, 0, 2, 2, 0, 2), ({3}, 'backup', 1, 0, 1, 1, 0, 1);
            INSERT INTO ProviderHourly (Hour, Provider, Articles, BytesFetched, Errors, Retries, FailoverSaves, SumDurationMs)
            VALUES ({4}, 'backup', 3, 0, 3, 3, 0, 3), ({5}, 'backup', 5, 0, 5, 5, 0, 5);
            """,
            hour + 10, hour + Minute + 10, hour, hour + Minute, hour, hour - 30 * Day);

        await migrator.MigrateAsync();

        var minutes = await db.ProviderMinutes.OrderBy(m => m.Minute).ToListAsync();
        Assert.Equal([1L, 1L], minutes.Select(m => m.Missing));
        var hours = await db.ProviderHourly.OrderBy(h => h.Hour).ToListAsync();
        // Raw fetches no longer exist for the older hour; its split stays unknown.
        Assert.Equal([0L, 2L], hours.Select(h => h.Missing));
    }

    private static SegmentFetch Fetch(long at, SegmentFetch.FetchStatus status, int retries) => new()
    {
        At = at,
        Provider = "backup",
        DurationMs = 10,
        Status = status,
        Retries = retries,
    };
}
