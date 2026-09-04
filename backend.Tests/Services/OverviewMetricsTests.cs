using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
}
