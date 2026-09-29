using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers.AddFile;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

/// <summary>
/// Clients can submit the same NZB twice at once (for example, one add per
/// player request). The second add must get the queued job, not a 500 from the
/// unique (Category, FileName) index.
/// </summary>
public class QueueIntakeStoreTests
{
    [Fact]
    public async Task AddingANewJobStoresIt()
    {
        await using var connection = await OpenAsync();
        await using var db = CreateContext(connection);
        var item = Item("tv", "release.nzb");

        var id = await QueueIntakeStore.AddOrGetQueuedAsync(db, item, Name(item), CancellationToken.None);

        Assert.Equal(item.Id, id);
        Assert.Equal(item.Id, Assert.Single(await db.QueueItems.ToListAsync()).Id);
    }

    [Fact]
    public async Task ConcurrentDuplicateGetsTheQueuedJobInsteadOfFailing()
    {
        await using var connection = await OpenAsync();
        await using var winner = CreateContext(connection);
        await using var loser = CreateContext(connection);
        var first = Item("tv", "release.nzb");
        var second = Item("tv", "release.nzb");
        // The loser's lookup ran before the winner committed, so only the
        // insert itself can reveal the duplicate.
        await QueueIntakeStore.AddOrGetQueuedAsync(winner, first, Name(first), CancellationToken.None);

        var id = await QueueIntakeStore.AddOrGetQueuedAsync(loser, second, Name(second), CancellationToken.None);

        Assert.Equal(first.Id, id);
        Assert.Equal(first.Id, Assert.Single(await loser.QueueItems.AsNoTracking().ToListAsync()).Id);
        Assert.DoesNotContain(loser.ChangeTracker.Entries(), entry => entry.State == EntityState.Added);
    }

    [Fact]
    public async Task SameFileInAnotherCategoryIsASeparateJob()
    {
        await using var connection = await OpenAsync();
        await using var db = CreateContext(connection);
        var tv = Item("tv", "release.nzb");
        var movies = Item("movies", "release.nzb");
        await QueueIntakeStore.AddOrGetQueuedAsync(db, tv, Name(tv), CancellationToken.None);

        var id = await QueueIntakeStore.AddOrGetQueuedAsync(db, movies, Name(movies), CancellationToken.None);

        Assert.Equal(movies.Id, id);
        Assert.Equal(2, await db.QueueItems.CountAsync());
    }

    [Fact]
    public async Task FindsAQueuedDuplicateBeforeAnyWork()
    {
        await using var connection = await OpenAsync();
        await using var db = CreateContext(connection);
        var queued = Item("tv", "release.nzb");
        await QueueIntakeStore.AddOrGetQueuedAsync(db, queued, Name(queued), CancellationToken.None);

        Assert.Equal(queued.Id,
            await QueueIntakeStore.FindQueuedAsync(db, "tv", "release.nzb", CancellationToken.None));
        Assert.Null(await QueueIntakeStore.FindQueuedAsync(db, "movies", "release.nzb", CancellationToken.None));
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();
        return connection;
    }

    private static DavDatabaseContext CreateContext(SqliteConnection connection) => new(
        new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);

    private static QueueItem Item(string category, string fileName) => new()
    {
        Id = Guid.NewGuid(), FileName = fileName, JobName = Path.GetFileNameWithoutExtension(fileName),
        CreatedAt = new DateTime(2026, 9, 28), Category = category,
    };

    private static NzbName Name(QueueItem item) => new() { Id = item.Id, FileName = item.FileName };
}
