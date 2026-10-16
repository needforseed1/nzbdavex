using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// Removes streaming (AIOStreams) jobs whose files a health check confirmed damaged. No Arr
/// knows these files, so Arr recovery cannot replace them. AIOStreams reuses a job folder while
/// it exists; once it is gone, the next play searches again, and download-time article
/// verification rejects the same broken release. Removal covers the whole job, including
/// healthy episodes of a pack, which are fetched again when played.
/// </summary>
public sealed class StreamedDamageRemovalService(
    ConfigManager config,
    ActiveReadRegistry activeReads,
    WebsocketManager websocket) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    // A paused player sends no requests for a while; leave recently read jobs alone.
    internal static readonly TimeSpan RecentReadGrace = TimeSpan.FromMinutes(10);
    internal const string RemovedMessage =
        "Removed the damaged streamed download. The next play searches for it again.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (config.IsStreamedDamageRemovalEnabled())
                {
                    await using var db = new DavDatabaseContext();
                    await RemoveDamagedAsync(new DavDatabaseClient(db), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) when (!e.IsCancellationException())
            {
                Log.Warning(e, "Damaged streamed downloads could not be removed");
            }
            try { await Task.Delay(Interval, stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    internal async Task<int> RemoveDamagedAsync(DavDatabaseClient db, CancellationToken ct)
    {
        var damaged = await (
                from result in HealthCheckQueries.LatestResults(db.Ctx.HealthCheckResults)
                join file in db.Ctx.Items on result.DavItemId equals file.Id
                join job in db.Ctx.HistoryItems on file.HistoryItemId equals (Guid?)job.Id
                where result.Result == HealthCheckResult.HealthResult.Unhealthy
                    && job.SubmissionSource == SabRequestSource.StreamingSubmissionSource
                select new { ResultId = result.Id, FileId = file.Id, JobId = job.Id, job.JobName })
            .ToListAsync(ct).ConfigureAwait(false);
        if (damaged.Count == 0) return 0;

        var recent = DateTimeOffset.UtcNow - RecentReadGrace;
        var inUse = activeReads.Snapshot().Where(read => read.LastActivityAt >= recent)
            .SelectMany(read => new[] { read.DavItemId, read.HistoryItemId }).OfType<Guid>().ToHashSet();
        var removed = 0;
        foreach (var job in damaged.GroupBy(x => x.JobId))
        {
            if (inUse.Contains(job.Key) || job.Any(x => inUse.Contains(x.FileId))) continue;
            var resultIds = job.Select(x => x.ResultId).ToArray();
            var results = await db.Ctx.HealthCheckResults.Where(x => resultIds.Contains(x.Id))
                .ToListAsync(ct).ConfigureAwait(false);
            foreach (var result in results)
            {
                result.RepairStatus = HealthCheckResult.RepairAction.Deleted;
                result.Message = RemovedMessage;
            }
            // One save: the verdict records the removal only if the job is actually removed.
            await db.RemoveHistoryItemsAsync([job.Key], deleteFiles: true, ct).ConfigureAwait(false);
            await db.Ctx.SaveChangesAsync(ct).ConfigureAwait(false);
            _ = websocket.SendMessage(WebsocketTopic.HistoryItemRemoved, job.Key.ToString());
            Log.Information("Removed damaged streamed download {Job} ({Files} damaged files) so the next play fetches it again",
                job.First().JobName, job.Count());
            removed++;
        }
        return removed;
    }
}
