using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetPlaybackSessions;
using NzbWebDAV.Database.Models.Metrics;

namespace NzbWebDAV.Tests.Api;

public class PlaybackHistoryPagingTests
{
    [Fact]
    public void DeepHistoryBoundsTheRawSampleEvenWhenEveryReadIsAProbe()
    {
        var rows = Enumerable.Range(0, 100_000).AsQueryable();
        Assert.Equal(2_000, GetPlaybackSessionsController.ApplyRawSessionLimit(rows, true, 200).Count());
        Assert.Equal(5_000, GetPlaybackSessionsController.ApplyRawSessionLimit(rows, true, int.MaxValue).Count());
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("-1:00000000-0000-0000-0000-000000000000")]
    [InlineData("100:not-a-guid")]
    public void InvalidCursorsAreRejected(string cursor) =>
        Assert.False(GetPlaybackSessionsController.TryParseCursor(cursor, out _));

    [Fact]
    public async Task SQLiteCursorPagesDoNotSkipEqualTimestampsOrRepeatNewerInserts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new HistoryContext(new DbContextOptionsBuilder<HistoryContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        for (var i = 0; i < 13; i++)
            db.ReadSessions.Add(new ReadSession { Id = Guid.NewGuid(), Path = "/movie", StartedAt = 1_000 + i / 5 });
        await db.SaveChangesAsync();
        var expected = await db.ReadSessions.OrderByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id).Select(row => row.Id).ToListAsync();
        var actual = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await GetPlaybackSessionsController.ApplyCursor(db.ReadSessions, cursor)
                .AsNoTracking().OrderByDescending(row => row.StartedAt).ThenByDescending(row => row.Id)
                .Take(3).ToListAsync();
            if (page.Count == 0) break;
            actual.AddRange(page.Select(row => row.Id));
            cursor = GetPlaybackSessionsController.CursorFor(page[^1]);
            if (actual.Count == 3)
            {
                db.ReadSessions.Add(new ReadSession { Id = Guid.NewGuid(), Path = "/new", StartedAt = 2_000 });
                await db.SaveChangesAsync();
            }
        } while (actual.Count <= expected.Count);
        Assert.Equal(expected, actual);
    }

    private sealed class HistoryContext(DbContextOptions<HistoryContext> options) : DbContext(options)
    {
        public DbSet<ReadSession> ReadSessions => Set<ReadSession>();
    }
}
