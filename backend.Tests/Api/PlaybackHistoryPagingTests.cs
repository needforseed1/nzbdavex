using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetPlaybackSessions;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models.Metrics;
using static NzbWebDAV.Api.Controllers.GetPlaybackSessions.GetPlaybackSessionsResponse;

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

    [Fact]
    public async Task SQLitePageBoundaryKeepsBothSmallFragmentsOfASubstantialPlayVisible()
    {
        await using var db = await CreateDatabaseAsync();
        db.ReadSessions.AddRange(Read(100_000), Read(161_000));
        db.ReadSessions.AddRange(Enumerable.Range(0, 1_999)
            .Select(index => Read(200_000 + index, $"/probe/{index}", bytes: 100)));
        await db.SaveChangesAsync();

        var firstPage = await GetPlaybackSessionsController.ApplyRawSessionLimit(
                db.ReadSessions.AsNoTracking().OrderByDescending(row => row.StartedAt)
                    .ThenByDescending(row => row.Id), true, 200)
            .ToListAsync();
        Assert.Equal(2_000, firstPage.Count);
        var secondPage = await GetPlaybackSessionsController.ApplyCursor(
                db.ReadSessions, GetPlaybackSessionsController.CursorFor(firstPage[^1]))
            .AsNoTracking().OrderByDescending(row => row.StartedAt).ThenByDescending(row => row.Id)
            .Take(2_000).ToListAsync();
        Assert.Single(secondPage);

        foreach (var page in new[] { firstPage, secondPage })
        {
            var plays = BuildPlays(page);
            Assert.DoesNotContain(plays, play => PlaybackHistory.MatchesFilter(play, "playback"));

            await PlaybackPageClassification.PromotePlaybackFragmentsAsync(db, plays, null);

            var playback = Assert.Single(plays, play => PlaybackHistory.MatchesFilter(play, "playback"));
            Assert.Equal("/movie", playback.Path);
            Assert.False(playback.IsProbe);
            Assert.Single(playback.Sessions);
            Assert.Equal(6_000_000, playback.BytesServed);
            Assert.Equal(1_000, playback.WatchedMs);
        }
    }

    [Theory]
    [InlineData("same-client", true)]
    [InlineData("different-ip", false)]
    [InlineData("different-user-agent", false)]
    [InlineData("user-agent-case", false)]
    [InlineData("different-path", false)]
    [InlineData("same-dav-different-path", true)]
    [InlineData("different-dav-same-path", false)]
    [InlineData("long-gap", false)]
    [InlineData("exact-gap", true)]
    [InlineData("android-stacks", true)]
    [InlineData("null-and-empty-client", false)]
    [InlineData("null-and-empty-client-sustained", true)]
    [InlineData("mount-read", false)]
    [InlineData("since-excludes-older", false)]
    [InlineData("since-includes-end", true)]
    public async Task SQLiteClassificationUsesTheSameContentClientAndGapRules(
        string scenario, bool expectedPlayback)
    {
        await using var db = await CreateDatabaseAsync();
        var older = Read(100_000);
        var newer = Read(161_000);
        long? sinceMs = null;
        switch (scenario)
        {
            case "different-ip": older.ClientIp = "other-client"; break;
            case "different-user-agent": older.ClientUserAgent = "VLC"; break;
            case "user-agent-case": older.ClientUserAgent = "infuse"; break;
            case "different-path": older.Path = "/other-movie"; break;
            case "same-dav-different-path":
                older.DavItemId = newer.DavItemId = Guid.NewGuid();
                older.Path = "/alias";
                break;
            case "different-dav-same-path":
                older.DavItemId = Guid.NewGuid();
                newer.DavItemId = Guid.NewGuid();
                break;
            case "long-gap":
            case "exact-gap":
                newer.StartedAt = older.EndedAt + 600_000 + (scenario == "long-gap" ? 1 : 0);
                newer.EndedAt = newer.StartedAt + newer.DurationMs;
                break;
            case "android-stacks":
                older.ClientUserAgent = "Dalvik/2.1.0";
                newer.ClientUserAgent = "STAGEFRIGHT/1.2";
                break;
            case "null-and-empty-client":
                // An unidentified client needs sustained reading, not just bytes.
                older.ClientIp = older.ClientUserAgent = null;
                newer.ClientIp = newer.ClientUserAgent = "";
                break;
            case "null-and-empty-client-sustained":
                older.ClientIp = older.ClientUserAgent = null;
                newer.ClientIp = newer.ClientUserAgent = "";
                newer.StartedAt = older.EndedAt + 200_000;
                newer.EndedAt = newer.StartedAt + newer.DurationMs;
                break;
            case "mount-read":
                older.ClientUserAgent = newer.ClientUserAgent = "rclone/v1.75";
                break;
            case "since-excludes-older": sinceMs = older.EndedAt + 1; break;
            case "since-includes-end": sinceMs = older.EndedAt; break;
        }
        db.ReadSessions.AddRange(older, newer);
        await db.SaveChangesAsync();
        var page = BuildPlays([newer]);
        Assert.True(Assert.Single(page).IsProbe);

        await PlaybackPageClassification.PromotePlaybackFragmentsAsync(db, page, sinceMs);

        var play = Assert.Single(page);
        Assert.Equal(expectedPlayback, PlaybackHistory.MatchesFilter(play, "playback"));
        Assert.Equal(!expectedPlayback, play.IsProbe);
        Assert.Equal(6_000_000, play.BytesServed);
        Assert.Single(play.Sessions);
    }

    [Fact]
    public async Task SQLiteClassificationKeepsOverlappingReadsInTheSamePlay()
    {
        await using var db = await CreateDatabaseAsync();
        var longRead = Read(100_000, bytes: 4_000_000);
        longRead.EndedAt = 2_000_000;
        longRead.DurationMs = (int)(longRead.EndedAt - longRead.StartedAt);
        var shortRead = Read(101_000, bytes: 1_000_000);
        var lastRead = Read(1_700_000, bytes: 3_000_000);
        db.ReadSessions.AddRange(longRead, shortRead, lastRead);
        await db.SaveChangesAsync();
        var page = BuildPlays([lastRead]);

        await PlaybackPageClassification.PromotePlaybackFragmentsAsync(db, page, null);

        Assert.True(Assert.Single(page).IsReliablePlayback);
        Assert.Equal(3_000_000, page[0].BytesServed);
    }

    private static List<PlayDto> BuildPlays(IEnumerable<ReadSession> rows)
    {
        var providers = new Dictionary<string, UsenetProviderConfig.ConnectionDetails>();
        return PlaybackHistory.GroupIntoPlays(rows.Select(row => PlaybackHistory.BuildSession(row, providers)));
    }

    private static ReadSession Read(long startedAt, string path = "/movie", long bytes = 6_000_000) => new()
    {
        Id = Guid.NewGuid(), Path = path, StartedAt = startedAt, EndedAt = startedAt + 1_000,
        DurationMs = 1_000, BytesServed = bytes, ClientIp = "client", ClientUserAgent = "Infuse",
    };

    private static async Task<HistoryContext> CreateDatabaseAsync()
    {
        var db = new HistoryContext(new DbContextOptionsBuilder<HistoryContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private sealed class HistoryContext(DbContextOptions<HistoryContext> options) : DbContext(options)
    {
        public DbSet<ReadSession> ReadSessions => Set<ReadSession>();
    }
}
