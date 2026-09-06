using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Tasks;

internal static class UnlinkedFileCleanup
{
    internal sealed record Item(Guid Id, int Type, string Path);

    public static async Task StageLinkedIdsAsync(DbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE IF EXISTS TMP_LINKED_FILES;
            DROP TABLE IF EXISTS TMP_LINKED_FILES_UNIQUE;
            CREATE TABLE TMP_LINKED_FILES (Id TEXT NOT NULL PRIMARY KEY);
            """, ct).ConfigureAwait(false);

        // The scanner already deduplicates IDs. Build the index while inserting
        // and commit once, avoiding a second table copy and a commit per batch.
        foreach (var batch in ids.Chunk(100))
        {
            var values = string.Join(",", batch.Select((_, i) => $"({{{i}}})"));
            var command = FormattableStringFactory.Create($"INSERT INTO TMP_LINKED_FILES (Id) VALUES {values}",
                batch.Cast<object>().ToArray());
            await db.Database.ExecuteSqlInterpolatedAsync(command, ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public static Task<int> CountAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
              AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
            """).SingleAsync(ct);

    public static Task<List<Item>> FindAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            SELECT Id, Type, Path FROM DavItems i
            WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
              AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
              AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
            """).ToListAsync(ct);

    public static Task<List<Item>> RemoveFilesAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            DELETE FROM DavItems WHERE Id IN (
                SELECT i.Id FROM DavItems i
                WHERE i.Type = {(int)DavItem.ItemType.UsenetFile}
                  AND i.HistoryItemId IS NULL AND i.CreatedAt < {createdBefore}
                  AND NOT EXISTS (SELECT 1 FROM TMP_LINKED_FILES t WHERE t.Id = i.Id)
                LIMIT 100
            ) RETURNING Id, Type, Path
            """).ToListAsync(ct);

    public static Task<List<Item>> RemoveEmptyDirectoriesAsync(DbContext db, DateTime createdBefore, CancellationToken ct) =>
        db.Database.SqlQuery<Item>($"""
            DELETE FROM DavItems WHERE Id IN (
                SELECT d.Id FROM DavItems d
                WHERE d.SubType = {(int)DavItem.ItemSubType.Directory}
                  AND d.CreatedAt < {createdBefore}
                  AND NOT EXISTS (SELECT 1 FROM DavItems c WHERE c.ParentId = d.Id)
                LIMIT 100
            ) RETURNING Id, Type, Path
            """).ToListAsync(ct);
}
