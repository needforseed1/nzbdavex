using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.SabControllers.AddFile;

/// <summary>
/// Queue items are unique per (Category, FileName). A client can submit the
/// same NZB twice at once, for example one add per player request. The second
/// add gets the job already queued, as an idempotent add, instead of failing.
/// </summary>
internal static class QueueIntakeStore
{
    private const int SqliteConstraintUnique = 2067;

    internal static async Task<Guid?> FindQueuedAsync(
        DavDatabaseContext db, string category, string fileName, CancellationToken ct)
    {
        var id = await db.QueueItems.AsNoTracking()
            .Where(x => x.Category == category && x.FileName == fileName)
            .Select(x => x.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        return id == Guid.Empty ? null : id;
    }

    /// <summary>
    /// Stores the job and returns its id, or returns the id of the matching job
    /// that another request queued first.
    /// </summary>
    internal static async Task<Guid> AddOrGetQueuedAsync(
        DavDatabaseContext db, QueueItem queueItem, NzbName nzbName, CancellationToken ct)
    {
        db.QueueItems.Add(queueItem);
        db.NzbNames.Add(nzbName);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return queueItem.Id;
        }
        catch (DbUpdateException e) when (
            e.InnerException is SqliteException { SqliteExtendedErrorCode: SqliteConstraintUnique })
        {
            // Lost the race to a concurrent add of the same NZB. Leave the
            // context as it was so the request can still use it.
            db.Entry(queueItem).State = EntityState.Detached;
            db.Entry(nzbName).State = EntityState.Detached;
            return await FindQueuedAsync(db, queueItem.Category, queueItem.FileName, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException(
                       "A queued job with the same category and file name conflicted, but it is no longer queued.",
                       e);
        }
    }
}
