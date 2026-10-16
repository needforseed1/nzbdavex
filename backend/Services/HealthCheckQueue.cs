using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Services;

/// <summary>
/// Queues automatic checks ahead of the schedule, for files with fresh evidence
/// of damage. Callers hold <see cref="HealthRecheckCoordinator.Mutation"/>.
/// </summary>
internal static class HealthCheckQueue
{
    internal static readonly TimeSpan SiblingRecheckAge = TimeSpan.FromDays(1);

    internal static async Task<int> QueueAsync(DavDatabaseContext db, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return 0;
        var items = await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(db))
            .Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.Path })
            .ToListAsync(ct).ConfigureAwait(false);
        var jobs = await db.HealthCheckJobs.Where(x => ids.Contains(x.DavItemId))
            .ToDictionaryAsync(x => x.DavItemId, ct).ConfigureAwait(false);
        var queued = 0;
        foreach (var item in items)
        {
            // Queued work keeps its checkpoint and its manual priority.
            if (jobs.TryGetValue(item.Id, out var job) && job.State == "Pending") continue;
            if (job is null) { job = new HealthCheckJob { DavItemId = item.Id }; db.HealthCheckJobs.Add(job); }
            HealthCheckService.ResetJob(job, item.Path, false, false);
            queued++;
        }
        if (queued > 0) await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return queued;
    }

    /// <summary>
    /// Damage usually hits a whole post, so a failed file's NZB siblings are
    /// checked now instead of on their own schedule. Siblings checked within a
    /// day, deferred by a cancel, or skipped for having no library link stay put.
    /// </summary>
    internal static async Task<int> QueueSiblingsAsync(DavDatabaseContext db, DavItem failed,
        IReadOnlySet<Guid>? unlinked, CancellationToken ct)
    {
        if (failed.NzbBlobId is not { } nzb) return 0;
        var now = DateTimeOffset.UtcNow;
        var checkedSince = now - SiblingRecheckAge;
        var ids = await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(db))
            .Where(x => x.NzbBlobId == nzb && x.Id != failed.Id
                && (x.LastHealthCheck == null || x.LastHealthCheck < checkedSince)
                && (x.NextHealthCheck == null || x.NextHealthCheck <= now
                    || !db.HealthCheckJobs.Any(j => j.DavItemId == x.Id && j.State == "Cancelled")))
            .Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);
        return await QueueAsync(db, ids.Where(id => unlinked?.Contains(id) != true).ToArray(), ct)
            .ConfigureAwait(false);
    }
}
