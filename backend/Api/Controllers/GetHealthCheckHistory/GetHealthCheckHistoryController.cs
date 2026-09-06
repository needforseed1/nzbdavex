using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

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
                request.CancellationToken).ConfigureAwait(false);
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
        IQueryable<HealthCheckResult> results, CancellationToken ct = default)
    {
        if (page.Count == 0) return page;
        var anchors = page.Select(x => x.DavItemId).ToArray();
        // Read identity independently of retained NZB downloads: the NzbNames row may be gone.
        var sourceIds = await files.Where(x => anchors.Contains(x.Id))
            .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, x => x.NzbBlobId, ct);
        var nzbIds = sourceIds.Values.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        var members = await files.Where(x => x.NzbBlobId != null && nzbIds.Contains(x.NzbBlobId.Value))
            .Select(x => new { x.Id, x.NzbBlobId }).ToDictionaryAsync(x => x.Id, x => x.NzbBlobId!.Value, ct);
        var fileIds = members.Keys.Concat(anchors).Distinct().ToArray();
        var recheckIds = (await files.Where(x => fileIds.Contains(x.Id) && x.Type == DavItem.ItemType.UsenetFile
            && x.HistoryItemId == null).Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        // Include all recorded failures, not only the latest check or the visible page.
        // Repeated observations of the same article are counted once per source NZB.
        var failures = await results.AsNoTracking().Where(x => fileIds.Contains(x.DavItemId) &&
                x.Result != HealthCheckResult.HealthResult.Healthy)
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
            return item with { IssueGroup = new HealthIssueGroup(
                fileDetails.SelectMany(x => x.MissingArticleIds).Distinct(StringComparer.Ordinal).Count(),
                recorded.Count, fileDetails) { FileIds = members.Where(x => x.Value == key)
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
