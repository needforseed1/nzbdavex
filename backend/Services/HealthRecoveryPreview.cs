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
    public sealed record RecoveryPreview(Guid ResultId, string Name, bool IsSeasonPack, bool CanReplaceSeason,
        int TotalEpisodes, int DamagedEpisodes,
        string? SavedScope, Guid? PreviousRunId, IReadOnlyList<RecoveryPreviewFile> Files);

    public sealed record RecoveryPreviewFile(Guid DavItemId, string Path, Guid? ResultId,
        HealthCheckResult.HealthResult? Result, bool CanRepair);

    /// <summary>Current local health evidence for a manual selection. No Arr requests or mutations.</summary>
    public async Task<RecoveryPreview> PreviewAsync(DavDatabaseContext db, Guid resultId, CancellationToken ct)
    {
        if (resultId == Guid.Empty) throw new BadHttpRequestException("A failed health result is required.");
        var result = await db.HealthCheckResults.AsNoTracking().SingleOrDefaultAsync(x => x.Id == resultId, ct)
            ?? throw new BadHttpRequestException("The health result no longer exists. Refresh health checks.");
        var initiatingJob = await db.HealthRecoveries.AsNoTracking()
            .SingleOrDefaultAsync(x => x.DavItemId == result.DavItemId, ct);
        var saved = initiatingJob?.TargetJson is { } json ? JsonSerializer.Deserialize<Target>(json) : null;
        if (saved?.DeleteBeforeSearch == true && initiatingJob!.ResultId != resultId)
            throw new BadHttpRequestException("Retry the original recovery request to preserve its saved deletion target.");
        // Without a saved target nothing was deleted, so a retry follows the file's current verdict:
        // a later confirmed failure from a background recheck supersedes the attempted check.
        if (saved?.DeleteBeforeSearch != true && initiatingJob?.ResultId == resultId && HealthRecovery.CanRetry(initiatingJob.State)
            && await HealthCheckQueries.LatestResults(db.HealthCheckResults).AsNoTracking()
                .SingleOrDefaultAsync(x => x.DavItemId == result.DavItemId, ct) is
                { Result: HealthCheckResult.HealthResult.Unhealthy } current
            && current.RepairStatus != HealthCheckResult.RepairAction.Replaced)
            (result, resultId) = (current, current.Id);
        var resuming = saved?.DeleteBeforeSearch == true && initiatingJob!.ResultId == resultId
            && HealthRecovery.CanRetry(initiatingJob.State);
        var skipped = linkFilter is null ? null : await linkFilter.GetSkippedAsync(ct);
        if (!resuming && skipped?.Contains(result.DavItemId) == true)
            throw new BadHttpRequestException(NoLibraryLinkMessage);
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(x => x.Id == result.DavItemId
            && x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null, ct);
        if (result.Result != HealthCheckResult.HealthResult.Unhealthy
            || result.RepairStatus == HealthCheckResult.RepairAction.Replaced
            || (!resuming && (item is null || !await HealthCheckQueries.LatestResults(db.HealthCheckResults)
                .AnyAsync(x => x.Id == resultId, ct))))
            throw new BadHttpRequestException("This is no longer the latest missing-article failure for an existing file. Refresh health checks.");
        var sourceNzbId = resuming ? initiatingJob!.SourceNzbId : item?.NzbBlobId;
        if (sourceNzbId is null)
            throw new BadHttpRequestException("The original NZB identity is unavailable. Recovery cannot determine its coverage.");
        var jobs = await db.HealthRecoveries.AsNoTracking().Where(x => x.SourceNzbId == sourceNzbId).ToListAsync(ct);
        var sourceFiles = await db.Items.AsNoTracking().Where(x => x.NzbBlobId == sourceNzbId
            && x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null).ToListAsync(ct);
        var fileIds = sourceFiles.Select(x => x.Id).ToArray();
        var latest = await HealthCheckQueries.LatestResults(db.HealthCheckResults).AsNoTracking()
            .Where(x => fileIds.Contains(x.DavItemId)).ToDictionaryAsync(x => x.DavItemId, ct);
        var name = await db.NzbNames.Where(x => x.Id == sourceNzbId).Select(x => x.FileName).SingleOrDefaultAsync(ct)
            ?? Path.GetFileName(Path.GetDirectoryName(result.Path)) ?? result.Path;
        bool Retired(Guid id) => jobs.Any(x => x.State == "Replaced" && (x.Scope != "Episode" || x.DavItemId == id));
        if (Retired(result.DavItemId))
            throw new BadHttpRequestException("This file has already been replaced. Refresh health checks.");
        bool Available(Guid id) => !jobs.Any(x => (x.Scope != "Episode" || x.DavItemId == id)
            && (x.DavItemId != result.DavItemId || !HealthRecovery.CanRetry(x.State)));
        var files = sourceFiles.Where(x => !Retired(x.Id) && skipped?.Contains(x.Id) != true).Select(file =>
        {
            var health = latest.GetValueOrDefault(file.Id);
            return new RecoveryPreviewFile(file.Id, file.Path, health?.Id, health?.Result,
                !resuming && FilenameUtil.IsVideoFile(file.Path)
                && health?.Result == HealthCheckResult.HealthResult.Unhealthy
                && health.RepairStatus != HealthCheckResult.RepairAction.Replaced && Available(file.Id));
        }).ToList();
        if (resuming)
        {
            // Cleanup may have removed the initiating file. Its durable deletion target still owns the retry;
            // neither a sibling nor a newer verdict can silently change what was already deleted.
            files.RemoveAll(x => x.DavItemId == result.DavItemId);
            files.Add(new(result.DavItemId, result.Path, result.Id, result.Result, true));
        }
        var savedScope = resuming ? saved!.SeasonPack ? "season-pack" : "episode" : null;
        var isSeasonPack = FilenameMatcher.ParseEpisode(name) is { Episode: null } || saved?.SeasonPack == true;
        var canReplaceSeason = isSeasonPack
            && (savedScope is null or "season-pack")
            && (initiatingJob is null || HealthRecovery.CanRetry(initiatingJob.State))
            && !jobs.Any(x => x.DavItemId != result.DavItemId && x.State != "Replaced");
        var episodes = new HashSet<(int Season, int Episode, Guid FileId)>();
        var damagedEpisodes = new HashSet<(int Season, int Episode, Guid FileId)>();
        foreach (var file in files.Where(x => FilenameUtil.IsVideoFile(x.Path)))
        {
            var tag = FilenameMatcher.ParseEpisode(Path.GetFileName(file.Path));
            var first = tag?.Episode ?? 0;
            var last = Math.Max(first, tag?.EpisodeEnd ?? first);
            for (var episode = first; episode <= last; episode++)
            {
                // Distinct encodes and multi-episode files share episode identities. A video without
                // an episode tag still contributes one file so obfuscated names do not disappear.
                var identity = (tag?.Season ?? 0, episode, tag?.Episode is null ? file.DavItemId : Guid.Empty);
                episodes.Add(identity);
                if (file.Result == HealthCheckResult.HealthResult.Unhealthy) damagedEpisodes.Add(identity);
            }
        }
        return new(resultId, name, isSeasonPack, canReplaceSeason, episodes.Count, damagedEpisodes.Count, savedScope,
            initiatingJob is not null && HealthRecovery.CanRetry(initiatingJob.State) ? initiatingJob.RunId : null,
            files.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray());
    }
}
