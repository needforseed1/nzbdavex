using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Api.Controllers.GetHealthCheckHistory;

[ApiController]
[Route("api/get-health-check-history")]
public class GetHealthCheckHistoryController(DavDatabaseClient dbClient) : BaseApiController
{
    private async Task<GetHealthCheckHistoryResponse> GetHealthCheckHistory(GetHealthCheckHistoryRequest request)
    {
        var now = DateTime.UtcNow;
        var tomorrow = now.AddDays(1);
        var thirtyDaysAgo = now.AddDays(-30);
        var stats = await dbClient.GetHealthCheckStatsAsync(thirtyDaysAgo, tomorrow).ConfigureAwait(false);
        var query = request.RepairedOnly
            ? HealthCheckQueries.RepairedResults(dbClient.Ctx.HealthCheckResults, dbClient.Ctx.HealthRecoveries)
            : request.IncludeSuccessful
                ? HealthCheckQueries.VisibleResults(dbClient.Ctx.HealthCheckResults, true)
                : HealthCheckQueries.IssueResults(dbClient.Ctx.HealthCheckResults);
        var totalCount = await query.CountAsync(request.CancellationToken).ConfigureAwait(false);
        var items = await query.OrderByDescending(x => x.CreatedAt)
            .ThenBy(x => x.DavItemId)
            .Skip(request.Offset).Take(request.PageSize)
            .ToListAsync(request.CancellationToken).ConfigureAwait(false);

        var enriched = await EnrichResults(items, dbClient.Ctx.Items, dbClient.Ctx.NzbNames,
            request.CancellationToken).ConfigureAwait(false);
        if (!request.RepairedOnly && !request.IncludeSuccessful)
            enriched = await EnrichIssueGroups(enriched, dbClient.Ctx.Items, dbClient.Ctx.HealthCheckResults,
                request.CancellationToken, dbClient.Ctx.HealthRecoveries).ConfigureAwait(false);
        return new GetHealthCheckHistoryResponse()
        {
            Stats = stats,
            TotalCount = totalCount,
            Items = enriched
        };
    }

    internal static async Task<List<HealthCheckHistoryItem>> EnrichResults(
        List<HealthCheckResult> results, IQueryable<DavItem> files, IQueryable<NzbName> nzbNames,
        CancellationToken ct = default)
    {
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
        IQueryable<HealthRecovery>? recoveries = null)
    {
        if (page.Count == 0) return page;
        var anchors = page.Select(x => x.DavItemId).ToArray();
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
        var recheckIds = (await files.Where(x => fileIds.Contains(x.Id) && x.Type == DavItem.ItemType.UsenetFile
            && x.HistoryItemId == null).Select(x => x.Id).ToListAsync(ct)).Where(id => !retiredIds.Contains(id)).ToHashSet();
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
            select new { result.Id, SourceNzbId = file.NzbBlobId!.Value, file.Path }).ToListAsync(ct);
        var newRecoveryIds = newRecoveryResults.Where(x => FilenameUtil.IsVideoFile(x.Path))
            .GroupBy(x => x.SourceNzbId).ToDictionary(x => x.Key, x => (Guid?)x.First().Id);
        // Include all recorded failures, not only the latest check or the visible page.
        // Repeated observations of the same article are counted once per source NZB.
        var failures = await results.AsNoTracking().Where(x => fileIds.Contains(x.DavItemId) &&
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
            return item with { NzbBlobId = item.NzbBlobId ?? sourceIds.GetValueOrDefault(item.DavItemId),
                IssueGroup = new HealthIssueGroup(
                fileDetails.SelectMany(x => x.MissingArticleIds).Distinct(StringComparer.Ordinal).Count(),
                recorded.Count, fileDetails) { NewRecoveryResultId = newRecoveryIds.GetValueOrDefault(key),
                    FileIds = members.Where(x => x.Value == key)
                    .Select(x => x.Key).Append(item.DavItemId).Where(recheckIds.Contains).Distinct().ToArray() } };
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
