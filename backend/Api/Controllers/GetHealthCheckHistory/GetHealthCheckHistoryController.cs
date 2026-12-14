using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Database;
using NzbWebDAV.Services;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckHistory;

[ApiController]
[Route("api/get-health-check-history")]
public class GetHealthCheckHistoryController(DavDatabaseClient dbClient, HealthCheckLinkFilter? linkFilter = null) : BaseApiController
{
    private async Task<GetHealthCheckHistoryResponse> GetHealthCheckHistory(GetHealthCheckHistoryRequest request)
    {
        // Daily statistics cover today in UTC plus the preceding 29 dates.
        // Align both bounds so a partial oldest day cannot add a 31st bucket.
        var today = DateTime.UtcNow.Date;
        var tomorrow = today.AddDays(1);
        var firstDay = today.AddDays(-29);
        var stats = request.IncludeStats && !request.CountOnly && request.ResultId is null
            ? await dbClient.GetHealthCheckStatsAsync(firstDay, tomorrow, request.CancellationToken).ConfigureAwait(false)
            : [];
        var skipped = linkFilter?.CachedSkipped;
        var query = request.ResultId is { } resultId
            ? dbClient.Ctx.HealthCheckResults.Where(x => x.Id == resultId)
            : request.RepairedOnly
            ? HealthCheckQueries.RepairedResults(dbClient.Ctx.HealthCheckResults, dbClient.Ctx.HealthRecoveries)
            : request.IncludeSuccessful
                ? HealthCheckQueries.VisibleResults(dbClient.Ctx.HealthCheckResults, true)
                : HealthCheckQueries.IssueResults(dbClient.Ctx.HealthCheckResults, skipped);
        var totalCount = request.ResultId is null || request.CountOnly
            ? await query.CountAsync(request.CancellationToken).ConfigureAwait(false) : 0;
        if (request.CountOnly)
            return new GetHealthCheckHistoryResponse { Stats = [], TotalCount = totalCount, Items = [] };
        var page = query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.DavItemId)
            .Skip(request.ResultId is null ? request.Offset : 0).Take(request.ResultId is null ? request.PageSize : 1);
        var items = await SelectResults(page, request.SummaryOnly)
            .ToListAsync(request.CancellationToken).ConfigureAwait(false);
        if (request.ResultId is not null) totalCount = items.Count;

        var enriched = await EnrichResults(items, dbClient.Ctx.Items, dbClient.Ctx.NzbNames,
            request.CancellationToken).ConfigureAwait(false);
        if (!request.RepairedOnly && !request.IncludeSuccessful)
            enriched = await EnrichIssueGroups(enriched, dbClient.Ctx.Items, dbClient.Ctx.HealthCheckResults,
                request.CancellationToken, dbClient.Ctx.HealthRecoveries, includeEvidence: !request.SummaryOnly,
                history: dbClient.Ctx.HistoryItems, skipped: skipped).ConfigureAwait(false);
        return new GetHealthCheckHistoryResponse()
        {
            Stats = stats,
            TotalCount = totalCount,
            Items = enriched
        };
    }

    // Project before materializing so collapsed rows never read large diagnostic JSON blobs.
    internal static IQueryable<HealthCheckResult> SelectResults(IQueryable<HealthCheckResult> query, bool summaryOnly) =>
        summaryOnly ? query.AsNoTracking().Select(x => new HealthCheckResult
        {
            Id = x.Id, CreatedAt = x.CreatedAt, DavItemId = x.DavItemId, Path = x.Path,
            Result = x.Result, RepairStatus = x.RepairStatus,
        }) : query.AsNoTracking();

    internal static async Task<List<HealthCheckHistoryItem>> EnrichResults(
        List<HealthCheckResult> results, IQueryable<DavItem> files, IQueryable<NzbName> nzbNames,
        CancellationToken ct = default)
    {
        if (results.Count == 0) return [];
        var ids = results.Select(x => x.DavItemId).Distinct().ToArray();
        // One metadata lookup for the page. Deleted files and absent retained NZBs have no download link.
        var downloads = await (from file in files
                join nzb in nzbNames on file.NzbBlobId equals (Guid?)nzb.Id
                where ids.Contains(file.Id)
                select new { file.Id, NzbBlobId = nzb.Id, nzb.FileName })
            .ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        return results.Select(result =>
        {
            downloads.TryGetValue(result.DavItemId, out var download);
            return new HealthCheckHistoryItem(result.Id, result.CreatedAt, result.DavItemId, result.Path,
                result.Result, result.RepairStatus, result.Message, result.Details,
                download?.NzbBlobId, download?.FileName);
        }).ToList();
    }

    internal static async Task<List<HealthCheckHistoryItem>> EnrichIssueGroups(
        List<HealthCheckHistoryItem> page, IQueryable<DavItem> files,
        DbSet<HealthCheckResult> results, CancellationToken ct = default,
        IQueryable<HealthRecovery>? recoveries = null, bool includeEvidence = true,
        IQueryable<HistoryItem>? history = null, IReadOnlySet<Guid>? skipped = null)
    {
        if (page.Count == 0) return page;
        var anchors = page.Select(x => x.DavItemId).ToArray();
        var streamedJobs = history is null ? new Dictionary<Guid, Guid>() : await (
                from file in files
                join job in history on file.HistoryItemId equals (Guid?)job.Id
                where anchors.Contains(file.Id) && job.SubmissionSource == SabRequestSource.StreamingSubmissionSource
                select new { file.Id, JobId = job.Id })
            .ToDictionaryAsync(x => x.Id, x => x.JobId, ct);
        // Read identity independently of retained NZB downloads: the NzbNames row may be gone.
        var sourceIds = await files.Where(x => anchors.Contains(x.Id))
            .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, x => x.NzbBlobId, ct);
        if (recoveries is not null)
        {
            var savedSources = await recoveries.Where(x => anchors.Contains(x.DavItemId) && x.SourceNzbId != null)
                .Select(x => new { x.DavItemId, x.SourceNzbId }).ToListAsync(ct);
            foreach (var saved in savedSources)
                if (sourceIds.GetValueOrDefault(saved.DavItemId) is null)
                    sourceIds[saved.DavItemId] = saved.SourceNzbId;
        }
        var nzbIds = sourceIds.Values.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var members = await files.Where(x => x.NzbBlobId != null && nzbIds.Contains(x.NzbBlobId.Value))
            .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, x => x.NzbBlobId!.Value, ct);
        // A saved recovery can anchor a group after its mounted file was cleaned up.
        foreach (var (id, source) in sourceIds)
            if (source is { } nzbId) members.TryAdd(id, nzbId);
        if (recoveries is not null)
        {
            var savedMembers = await recoveries.Where(x => x.SourceNzbId != null
                    && nzbIds.Contains(x.SourceNzbId.Value) && x.TargetJson != null && x.State != "Replaced")
                .Select(x => new { x.DavItemId, x.SourceNzbId }).ToListAsync(ct);
            foreach (var saved in savedMembers)
                members.TryAdd(saved.DavItemId, saved.SourceNzbId!.Value);
        }
        var fileIds = members.Keys.Concat(anchors).Distinct().ToArray();
        var replacements = recoveries is null ? [] : await recoveries.Where(x => x.State == "Replaced"
                && (fileIds.Contains(x.DavItemId) || (x.SourceNzbId != null && nzbIds.Contains(x.SourceNzbId.Value))))
            .Select(x => new { x.DavItemId, x.SourceNzbId, x.Scope }).ToListAsync(ct);
        var retiredIds = fileIds.Where(id => replacements.Any(recovery => recovery.Scope == "Episode"
            ? recovery.DavItemId == id
            : members.TryGetValue(id, out var source) && recovery.SourceNzbId == source)).ToHashSet();
        var checkable = history is null
            ? files.Where(x => x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null)
            : HealthCheckQueries.CheckableFiles(files, history);
        var recheckIds = (await checkable.Where(x => fileIds.Contains(x.Id)).Select(x => x.Id).ToListAsync(ct))
            .Where(id => !retiredIds.Contains(id) && skipped?.Contains(id) != true).ToHashSet();
        // The saved group anchor owns status and retries. A new repair needs a separate,
        // current failure so a pending episode cannot hide newly damaged siblings.
        var newRecoveryResults = recoveries is null ? [] : await (
            from result in HealthCheckQueries.LatestResults(results)
            join file in files on result.DavItemId equals file.Id
            where file.NzbBlobId != null && nzbIds.Contains(file.NzbBlobId.Value)
                && file.Type == DavItem.ItemType.UsenetFile && file.HistoryItemId == null
                && result.Result == HealthCheckResult.HealthResult.Unhealthy
                && result.RepairStatus != HealthCheckResult.RepairAction.Replaced
                && !recoveries.Any(recovery => recovery.DavItemId == file.Id
                    || (recovery.SourceNzbId == file.NzbBlobId && recovery.Scope != "Episode"))
            orderby result.CreatedAt descending, result.Id
            select new { result.Id, result.DavItemId, SourceNzbId = file.NzbBlobId!.Value, file.Path }).ToListAsync(ct);
        var newRecoveryIds = newRecoveryResults.Where(x => skipped?.Contains(x.DavItemId) != true && FilenameUtil.IsVideoFile(x.Path))
            .GroupBy(x => x.SourceNzbId).ToDictionary(x => x.Key, x => (Guid?)x.First().Id);
        // A pending replacement keeps its original result ID for actions. Show
        // newer checks of that same file independently, including healthy ones.
        var displayedIds = page.Select(x => x.Id).ToArray();
        var newerChecks = await SelectResults(HealthCheckQueries.LatestResults(results)
                .Where(x => anchors.Contains(x.DavItemId) && !displayedIds.Contains(x.Id)), !includeEvidence)
            .ToDictionaryAsync(x => x.DavItemId, x => new HealthCheckObservation(
                x.Id, x.CreatedAt, x.Result, x.Message, x.Details), ct).ConfigureAwait(false);

        HealthCheckHistoryItem WithGroup(HealthCheckHistoryItem item, HealthIssueGroup group)
        {
            var key = sourceIds.GetValueOrDefault(item.DavItemId) ?? item.DavItemId;
            return item with { NzbBlobId = item.NzbBlobId ?? sourceIds.GetValueOrDefault(item.DavItemId),
                LatestCheck = newerChecks.GetValueOrDefault(item.DavItemId),
                IssueGroup = group with { NewRecoveryResultId = newRecoveryIds.GetValueOrDefault(key),
                    StreamedJobId = streamedJobs.TryGetValue(item.DavItemId, out var jobId) ? jobId : null,
                    FileIds = members.Where(x => x.Value == key).Select(x => x.Key).Append(item.DavItemId)
                        .Where(recheckIds.Contains).Distinct().ToArray() } };
        }
        // Action targets are needed for collapsed rows, but historical evidence is not.
        // Null counts mean not loaded, never zero confirmed damage.
        if (!includeEvidence) return page.Select(item => WithGroup(item, new(null, null, []))).ToList();

        // Include all recorded failures, not only the latest check or the visible page.
        // Repeated observations of the same article are counted once per source NZB.
        var evidenceIds = fileIds.Where(id => skipped?.Contains(id) != true || anchors.Contains(id)).ToArray();
        var failures = await results.AsNoTracking().Where(x => evidenceIds.Contains(x.DavItemId) &&
                x.Result != HealthCheckResult.HealthResult.Healthy && x.RepairStatus != HealthCheckResult.RepairAction.Replaced
                && !retiredIds.Contains(x.DavItemId))
            .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        var grouped = failures.Where(x => x.Result == HealthCheckResult.HealthResult.Unhealthy || RecordedMissingArticles(x).Any())
            .GroupBy(x => members.GetValueOrDefault(x.DavItemId, x.DavItemId))
            .ToDictionary(x => x.Key, x => x.ToList());
        return page.Select(item =>
        {
            var key = sourceIds.GetValueOrDefault(item.DavItemId) ?? item.DavItemId;
            var recorded = grouped.GetValueOrDefault(key) ?? [];
            var fileDetails = recorded.GroupBy(x => x.DavItemId).Select(group => new HealthIssueFile(
                group.Key, group.First().Path, group.First().Message,
                group.SelectMany(RecordedMissingArticles)
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Order().ToList(), group.Count())).ToList();
            return WithGroup(item, new HealthIssueGroup(
                fileDetails.SelectMany(x => x.MissingArticleIds).Distinct(StringComparer.Ordinal).Count(),
                recorded.Count, fileDetails));
        }).ToList();
    }

    private static IEnumerable<string> RecordedMissingArticles(HealthCheckResult result)
    {
        var details = result.Details;
        if (details?.MissingArticleIds is { Length: > 0 } ids) return ids;
        if (details?.MissingArticleId is { Length: > 0 } id) return [id];
        // Older checks can have the confirmed ID in the message but no structured details.
        const string prefix = "Confirmed missing article: ";
        const string suffix = ". File retained;";
        if (result.Message?.StartsWith(prefix, StringComparison.Ordinal) != true) return [];
        var end = result.Message.IndexOf(suffix, prefix.Length, StringComparison.Ordinal);
        return end > prefix.Length ? [result.Message[prefix.Length..end]] : [];
    }

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new GetHealthCheckHistoryRequest(HttpContext);
        var response = await GetHealthCheckHistory(request).ConfigureAwait(false);
        return Ok(response);
    }
}
