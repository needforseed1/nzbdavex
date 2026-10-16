using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Services;

public sealed partial class HealthRecoveryService
{
    public Task<IReadOnlyList<HealthRecovery>> EnqueueBatchAsync(DavDatabaseContext db, Guid anchorResultId,
        IReadOnlyList<Guid>? resultIds, string? scope, Guid? previousRunId, CancellationToken ct) =>
        EnqueueBatchAsync(db, anchorResultId, resultIds, scope, previousRunId, false, ct);

    private async Task<IReadOnlyList<HealthRecovery>> EnqueueBatchAsync(DavDatabaseContext db, Guid anchorResultId,
        IReadOnlyList<Guid>? resultIds, string? scope, Guid? previousRunId, bool automatic, CancellationToken ct)
    {
        var ids = resultIds?.ToArray() ?? [anchorResultId];
        if (anchorResultId == Guid.Empty || ids.Length is < 1 or > 100 || ids.Any(id => id == Guid.Empty)
            || ids.Distinct().Count() != ids.Length)
            throw new BadHttpRequestException("Select between 1 and 100 distinct failed files.");
        if (scope is not (null or "episode" or "season-pack"))
            throw new BadHttpRequestException("Choose damaged episodes or a full season pack.");
        await _mutation.WaitAsync(ct);
        try
        {
            var anchor = await db.HealthCheckResults.AsNoTracking().SingleOrDefaultAsync(x => x.Id == anchorResultId, ct)
                ?? throw new BadHttpRequestException("The health result no longer exists. Refresh health checks.");
            var anchorJob = await db.HealthRecoveries.AsNoTracking().SingleOrDefaultAsync(x => x.DavItemId == anchor.DavItemId, ct);
            var savedAnchor = SavedDeletionTarget(anchorJob);
            scope ??= savedAnchor is not null && anchorJob!.Scope == "SeasonPack" ? "season-pack" : "episode";
            if (savedAnchor is not null && (ids.Length != 1 || ids[0] != anchorResultId
                || anchorResultId != anchorJob!.ResultId || scope != (savedAnchor.SeasonPack ? "season-pack" : "episode")))
                throw new BadHttpRequestException("Retry the saved repair scope separately. Its files were already selected for deletion.");
            var sourceId = await db.Items.Where(x => x.Id == anchor.DavItemId && x.HistoryItemId == null)
                .Select(x => x.NzbBlobId).SingleOrDefaultAsync(ct) ?? anchorJob?.SourceNzbId
                ?? throw new BadHttpRequestException("The original NZB identity is unavailable. Refresh health checks.");
            // Recheck under the mutation lock: a candidate list may predate a manual dismissal.
            if (automatic && await db.HealthRecoveryDismissals.AnyAsync(x => x.DavItemId == anchor.DavItemId
                    || (x.SourceNzbId == sourceId && (x.Scope != "Episode" || scope == "season-pack")), ct))
                throw new BadHttpRequestException("Automatic repair was dismissed for this scope. A new repair must be requested manually.");
            if (savedAnchor is null && (anchor.Result != HealthCheckResult.HealthResult.Unhealthy
                || !await HealthCheckQueries.LatestResults(db.HealthCheckResults).AnyAsync(x => x.Id == anchorResultId, ct)))
                throw new BadHttpRequestException("The health verdict changed. Refresh the repair choices.");
            if (scope == "season-pack")
            {
                if (ids.Length != 1 || ids[0] != anchorResultId)
                    throw new BadHttpRequestException("A full-season repair uses the original season selection.");
                if (savedAnchor is null)
                {
                    var name = await db.NzbNames.Where(x => x.Id == sourceId).Select(x => x.FileName).SingleOrDefaultAsync(ct);
                    if (name is null || FilenameMatcher.ParseEpisode(name) is not { Episode: null })
                        throw new BadHttpRequestException("This NZB is not a recognized season pack. Select individual files.");
                }
            }
            var selected = await db.HealthCheckResults.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
            if (selected.Count != ids.Length)
                throw new BadHttpRequestException("A selected health result no longer exists. Refresh the repair choices.");
            var itemIds = selected.Select(x => x.DavItemId).ToArray();
            if (await db.HealthRecoveries.AnyAsync(x => x.SourceNzbId == sourceId && x.State != "Replaced"
                && !itemIds.Contains(x.DavItemId) && (scope != "episode" || x.Scope != "Episode"), ct))
                throw new BadHttpRequestException("Another repair has an overlapping saved scope. Finish or retry that repair first.");
            var items = await db.Items.AsNoTracking().Where(x => itemIds.Contains(x.Id)
                && x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null).ToDictionaryAsync(x => x.Id, ct);
            var jobs = await db.HealthRecoveries.AsNoTracking().Where(x => itemIds.Contains(x.DavItemId)).ToDictionaryAsync(x => x.DavItemId, ct);
            var latestIds = (await HealthCheckQueries.LatestResults(db.HealthCheckResults).Where(x => ids.Contains(x.Id))
                .Select(x => x.Id).ToListAsync(ct)).ToHashSet();
            foreach (var result in selected)
            {
                jobs.TryGetValue(result.DavItemId, out var prior);
                var saved = SavedDeletionTarget(prior);
                if (saved is not null)
                {
                    var savedScope = prior!.Scope == "SeasonPack" ? "season-pack" : "episode";
                    if (ids.Length != 1 || result.Id != anchorResultId || result.Id != prior.ResultId || scope != savedScope)
                        throw new BadHttpRequestException("Retry the saved repair scope separately. Its files were already selected for deletion.");
                }
                if (result.Result != HealthCheckResult.HealthResult.Unhealthy
                    || result.RepairStatus == HealthCheckResult.RepairAction.Replaced
                    || prior?.State == "Replaced"
                    || (saved is null && (!latestIds.Contains(result.Id) || !items.TryGetValue(result.DavItemId, out var file)
                        || file.NzbBlobId != sourceId))
                    || (saved is not null && prior!.SourceNzbId != sourceId))
                    throw new BadHttpRequestException("Select current confirmed failures from this NZB only. Refresh the repair choices.");
                if (prior is not null && HealthRecovery.CanRetry(prior.State) && result.Id != anchorResultId)
                    throw new BadHttpRequestException("Retry an existing failed repair separately from new selections.");
            }

            // Validate every selection first, then persist the whole batch atomically. The worker
            // cannot delete anything until this method releases its mutation lock after commit.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                var queued = new List<HealthRecovery>();
                foreach (var resultId in ids)
                {
                    var job = await EnqueueCoreAsync(db, resultId, resultId == anchorResultId ? previousRunId : null,
                        scope, automatic, true, ct);
                    if (queued.All(x => x.DavItemId != job.DavItemId)) queued.Add(job);
                }
                await transaction.CommitAsync(ct);
                return queued;
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                throw;
            }
        }
        finally { _mutation.Release(); }
    }

    private static Target? SavedDeletionTarget(HealthRecovery? job) =>
        job?.TargetJson is { } json && JsonSerializer.Deserialize<Target>(json) is { DeleteBeforeSearch: true } target ? target : null;

    internal async Task<int> EnqueueAutomaticAsync(DavDatabaseContext db, CancellationToken ct)
    {
        if (!config.IsAutomaticHealthRecoveryEnabled() || config.GetArrConfig().GetInstanceCount() == 0
            || config.GetLibraryDir() is null) return 0;
        var scope = config.GetHealthRecoveryScope();
        var episodeConflicts = db.HealthRecoveries.Where(x => x.Scope == "Episode" && x.State != "Replaced")
            .Select(x => x.SourceNzbId)
            .Concat(db.HealthRecoveryDismissals.Where(x => x.Scope == "Episode").Select(x => x.SourceNzbId));
        var overlappingSources = scope == "season-pack"
            ? await db.NzbNames.Where(x => episodeConflicts.Contains(x.Id))
                .Select(x => new { x.Id, x.FileName }).ToListAsync(ct)
            : [];
        var blockedSeasons = overlappingSources.Where(x => FilenameMatcher.ParseEpisode(x.FileName) is { Episode: null })
            .Select(x => x.Id).ToArray();
        // A durable recovery row is the attempt marker. A newer failed health check does not
        // authorize another delete/search cycle after NoMatch, failure, or an uncertain grab.
        var candidates = await (from result in HealthCheckQueries.LatestResults(db.HealthCheckResults)
                join file in HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(db)) on result.DavItemId equals file.Id
                // Streamed files have no Arr record; StreamedDamageRemovalService handles them.
                where result.Result == HealthCheckResult.HealthResult.Unhealthy && file.HistoryItemId == null
                    && result.RepairStatus != HealthCheckResult.RepairAction.Replaced && file.NzbBlobId != null
                    && !blockedSeasons.Contains(file.NzbBlobId.Value)
                    && !db.HealthRecoveries.Any(job => job.DavItemId == file.Id
                        || (job.SourceNzbId == file.NzbBlobId && job.Scope != "Episode"))
                    && !db.HealthRecoveryDismissals.Any(dismissal => dismissal.DavItemId == file.Id
                        || (dismissal.SourceNzbId == file.NzbBlobId && dismissal.Scope != "Episode"))
                orderby result.CreatedAt, result.Id
                select new { result.Id, file.NzbBlobId }).Take(100).ToListAsync(ct);
        var queued = (await RetryLibraryLinkFailuresAsync(db, ct)).ToHashSet();
        foreach (var candidate in candidates)
        {
            if (!config.IsAutomaticHealthRecoveryEnabled()) break;
            // Full-season policy still repairs a standalone episode or movie as its own scope.
            var name = await db.NzbNames.Where(x => x.Id == candidate.NzbBlobId).Select(x => x.FileName).SingleOrDefaultAsync(ct);
            var selectedScope = scope == "season-pack" && name is not null
                && FilenameMatcher.ParseEpisode(name) is { Episode: null } ? "season-pack" : "episode";
            try
            {
                var jobs = await EnqueueBatchAsync(db, candidate.Id, null, selectedScope, null, true, ct);
                foreach (var job in jobs.Where(x => x.Automatic && x.State == "Queued")) queued.Add(job.RunId);
            }
            catch (BadHttpRequestException) { /* A manual request, changed verdict, or full queue wins. */ }
        }
        return queued.Count;
    }

    // Retry automatic repairs that stopped because the library scan showed no link. They
    // failed before deleting anything, and the usual cause is a library folder that was
    // not mounted at the time.
    private async Task<List<Guid>> RetryLibraryLinkFailuresAsync(DavDatabaseContext db, CancellationToken ct)
    {
        var before = (DateTimeOffset.UtcNow - LibraryLinkRetryDelay).ToUnixTimeMilliseconds();
        var failed = await db.HealthRecoveries.AsNoTracking()
            .Where(x => x.Automatic && x.State == "Failed" && x.TargetJson == null && x.RequestedAt < before
                && (x.Message.StartsWith(NoLibraryLinkMessage) || x.Message.StartsWith(LibraryScanDoubtMessage)))
            .OrderBy(x => x.RequestedAt).Select(x => new { x.DavItemId, x.RunId, x.Scope })
            .Take(20).ToListAsync(ct);
        var queued = new List<Guid>();
        foreach (var job in failed)
        {
            if (!config.IsAutomaticHealthRecoveryEnabled()) break;
            var resultId = await HealthCheckQueries.LatestResults(db.HealthCheckResults)
                .Where(x => x.DavItemId == job.DavItemId && x.Result == HealthCheckResult.HealthResult.Unhealthy)
                .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
            if (resultId is null) continue;
            try
            {
                var jobs = await EnqueueBatchAsync(db, resultId.Value, null,
                    job.Scope == "Episode" ? "episode" : "season-pack", job.RunId, true, ct);
                queued.AddRange(jobs.Where(x => x.Automatic && x.State == "Queued").Select(x => x.RunId));
            }
            catch (BadHttpRequestException) { /* A changed verdict or overlapping repair wins. */ }
        }
        return queued;
    }
}
