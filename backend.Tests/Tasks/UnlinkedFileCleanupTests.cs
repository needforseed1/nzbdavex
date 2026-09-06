using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Tasks;

namespace NzbWebDAV.Tests.Tasks;

public class UnlinkedFileCleanupTests
{
    private static readonly DateTime Cutoff = new(2026, 1, 1);

    [Fact]
    public async Task BatchedDeletionMatchesDryRunAndPreservesLinkedRecentAndHistoryFiles()
    {
        await using var fixture = await Fixture.CreateAsync();
        var linked = await fixture.AddAsync();
        await fixture.AddAsync(historyId: Guid.NewGuid());
        await fixture.AddAsync(createdAt: Cutoff.AddDays(1));
        var expected = new List<Guid>();
        for (var i = 0; i < 105; i++) expected.Add(await fixture.AddAsync());
        await UnlinkedFileCleanup.StageLinkedIdsAsync(fixture.Db, [linked], CancellationToken.None);

        Assert.Equal(105, await UnlinkedFileCleanup.CountAsync(fixture.Db, Cutoff, CancellationToken.None));
        var preview = await UnlinkedFileCleanup.FindAsync(fixture.Db, Cutoff, CancellationToken.None);
        Assert.Equal(expected.Order(), preview.Select(row => row.Id).Order());
        var deleted = new List<UnlinkedFileCleanup.Item>();
        while (true)
        {
            var batch = await UnlinkedFileCleanup.RemoveFilesAsync(fixture.Db, Cutoff, CancellationToken.None);
            if (batch.Count == 0) break;
            Assert.InRange(batch.Count, 1, 100);
            deleted.AddRange(batch);
        }

        Assert.Equal(expected.Order(), deleted.Select(row => row.Id).Order());
        Assert.Equal(3, await fixture.Db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM DavItems").SingleAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RechecksEligibilityWhenAFileOrDirectoryChangesBeforeDeletion(bool directory)
    {
        var interceptor = new BeforeDelete();
        await using var fixture = await Fixture.CreateAsync(interceptor);
        var id = await fixture.AddAsync(directory: directory);
        await UnlinkedFileCleanup.StageLinkedIdsAsync(fixture.Db, [], CancellationToken.None);
        interceptor.Action = async () =>
        {
            if (directory) await fixture.AddAsync(parentId: id);
            else await fixture.Db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE DavItems SET HistoryItemId = {Guid.NewGuid()} WHERE Id = {id}");
        };

        var deleted = directory
            ? await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(fixture.Db, Cutoff, CancellationToken.None)
            : await UnlinkedFileCleanup.RemoveFilesAsync(fixture.Db, Cutoff, CancellationToken.None);

        Assert.True(interceptor.Invoked);
        Assert.Empty(deleted);
        Assert.Equal(1, await fixture.Db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM DavItems WHERE Id = {id}").SingleAsync());
    }

    [Fact]
    public async Task EmptyDirectoryCleanupPreservesRootsRecentDirectoriesAndDirectoriesWithChildren()
    {
        await using var fixture = await Fixture.CreateAsync();
        var parent = await fixture.AddAsync(directory: true);
        var leaf = await fixture.AddAsync(directory: true, parentId: parent);
        var occupied = await fixture.AddAsync(directory: true);
        await fixture.AddAsync(parentId: occupied);
        await fixture.AddAsync(directory: true, createdAt: Cutoff.AddDays(1));
        var root = await fixture.AddAsync(directory: true);
        await fixture.Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE DavItems SET SubType = {(int)DavItem.ItemSubType.ContentRoot} WHERE Id = {root}");

        var first = await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(fixture.Db, Cutoff, CancellationToken.None);
        var second = await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(fixture.Db, Cutoff, CancellationToken.None);
        var third = await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(fixture.Db, Cutoff, CancellationToken.None);

        Assert.Equal(leaf, Assert.Single(first).Id);
        Assert.Equal(parent, Assert.Single(second).Id);
        Assert.Empty(third);
    }

    [Fact]
    public async Task CancelledStagingRollsBackTheWholeReplacement()
    {
        using var cancellation = new CancellationTokenSource();
        var interceptor = new CancelAfterInsert(cancellation);
        await using var fixture = await Fixture.CreateAsync(interceptor);
        var original = Guid.NewGuid();
        await UnlinkedFileCleanup.StageLinkedIdsAsync(fixture.Db, [original], CancellationToken.None);
        interceptor.Enabled = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UnlinkedFileCleanup.StageLinkedIdsAsync(
            fixture.Db, Enumerable.Range(0, 150).Select(_ => Guid.NewGuid()).ToArray(), cancellation.Token));

        var retained = await fixture.Db.Database.SqlQuery<Guid>($"SELECT Id AS Value FROM TMP_LINKED_FILES").ToListAsync();
        Assert.Equal(original, Assert.Single(retained));
    }

    private sealed class BeforeDelete : DbCommandInterceptor
    {
        public Func<Task>? Action { get; set; }
        public bool Invoked { get; private set; }

        private async Task InvokeAsync(DbCommand command)
        {
            if (Invoked || !command.CommandText.TrimStart().StartsWith("DELETE FROM DavItems")) return;
            Invoked = true;
            await Action!();
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await InvokeAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await InvokeAsync(command);
            return result;
        }
    }

    private sealed class CancelAfterInsert(CancellationTokenSource cancellation) : DbCommandInterceptor
    {
        public bool Enabled { get; set; }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.StartsWith("INSERT INTO TMP_LINKED_FILES")) cancellation.Cancel();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Fixture(SqliteConnection connection, DbContext db) : IAsyncDisposable
    {
        public DbContext Db { get; } = db;

        public static async Task<Fixture> CreateAsync(params IInterceptor[] interceptors)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder().UseSqlite(connection).AddInterceptors(interceptors).Options;
            var db = new DbContext(options);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE DavItems (
                    Id TEXT PRIMARY KEY, Type INTEGER, SubType INTEGER, Path TEXT,
                    ParentId TEXT, HistoryItemId TEXT, CreatedAt TEXT
                );
                """);
            return new Fixture(connection, db);
        }

        public async Task<Guid> AddAsync(bool directory = false, Guid? parentId = null, Guid? historyId = null, DateTime? createdAt = null)
        {
            var id = Guid.NewGuid();
            var type = (int)(directory ? DavItem.ItemType.Directory : DavItem.ItemType.UsenetFile);
            var subtype = (int)(directory ? DavItem.ItemSubType.Directory : DavItem.ItemSubType.NzbFile);
            await Db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO DavItems (Id, Type, SubType, Path, ParentId, HistoryItemId, CreatedAt)
                VALUES ({id}, {type}, {subtype}, {"/test/" + id}, {parentId}, {historyId}, {createdAt ?? Cutoff.AddDays(-1)})
                """);
            return id;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
