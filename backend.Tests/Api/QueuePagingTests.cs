using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tests.Api;

public class QueuePagingTests
{
    [Fact]
    public async Task ActiveJobIsOrderedBeforePagingEvenWhenNewJobsHaveHigherPriority()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();
        var active = Item(1, "tv", QueueItem.PriorityOption.Normal);
        var high = Item(2, "tv", QueueItem.PriorityOption.High);
        var next = Item(3, "tv", QueueItem.PriorityOption.Normal);
        db.QueueItems.AddRange(active, high, next);
        await db.SaveChangesAsync();
        var client = new DavDatabaseClient(db);

        var first = await client.GetQueueItems(null, 0, 2, inProgressId: active.Id);
        var second = await client.GetQueueItems(null, 2, 2, inProgressId: active.Id);

        Assert.Equal(new[] { active.Id, high.Id }, first.Select(x => x.Id));
        Assert.Equal(next.Id, Assert.Single(second).Id);
        Assert.Equal(3, await client.GetQueueItemsCount(null));
        Assert.Empty(await client.GetQueueItems(null, 0, 0, inProgressId: active.Id));
    }

    [Fact]
    public async Task ActiveJobFromAnotherCategoryDoesNotEnterFilteredPages()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();
        var active = Item(1, "streaming-movie", QueueItem.PriorityOption.Force);
        var first = Item(2, "tv", QueueItem.PriorityOption.Normal);
        var second = Item(3, "tv", QueueItem.PriorityOption.Normal);
        db.QueueItems.AddRange(active, first, second);
        await db.SaveChangesAsync();
        var client = new DavDatabaseClient(db);

        Assert.Equal(first.Id, Assert.Single(await client.GetQueueItems("tv", 0, 1,
            inProgressId: active.Id)).Id);
        Assert.Equal(second.Id, Assert.Single(await client.GetQueueItems("tv", 1, 1,
            inProgressId: active.Id)).Id);
        Assert.Equal(2, await client.GetQueueItemsCount("tv"));
        Assert.Empty(await client.GetQueueItems("unknown", inProgressId: active.Id));
    }

    [Fact]
    public async Task CompletedActiveSnapshotDoesNotReintroduceAJobRemovedFromTheDatabase()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = CreateContext(connection);
        await db.Database.EnsureCreatedAsync();
        var remaining = Item(1, "tv", QueueItem.PriorityOption.Normal);
        db.QueueItems.Add(remaining);
        await db.SaveChangesAsync();
        var client = new DavDatabaseClient(db);

        Assert.Equal(remaining.Id, Assert.Single(await client.GetQueueItems(null, 0, 1,
            inProgressId: Guid.NewGuid())).Id);
        Assert.Empty(await client.GetQueueItems(null, 1, 1, inProgressId: Guid.NewGuid()));
    }

    private static DavDatabaseContext CreateContext(SqliteConnection connection) => new(
        new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite(connection).Options);

    private static QueueItem Item(int sequence, string category, QueueItem.PriorityOption priority) => new()
    {
        Id = Guid.NewGuid(), FileName = $"release-{sequence}.nzb", JobName = $"release-{sequence}",
        CreatedAt = new DateTime(2026, 9, 7).AddSeconds(sequence), Category = category, Priority = priority,
    };
}
