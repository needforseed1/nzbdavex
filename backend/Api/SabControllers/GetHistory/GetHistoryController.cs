using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.SabControllers.GetHistory;

public class GetHistoryController(
    HttpContext httpContext,
    DavDatabaseClient dbClient,
    ConfigManager configManager,
    ProviderUsageTracker providerUsageTracker
) : SabApiController.BaseController(httpContext, configManager)
{
    internal async Task<GetHistoryResponse> GetHistoryAsync(GetHistoryRequest request)
    {
        // get query
        IQueryable<HistoryItem> query = dbClient.Ctx.HistoryItems.AsNoTracking();
        if (request.NzoIds.Count > 0)
            query = query.Where(q => request.NzoIds.Contains(q.Id));
        var isStreamingClient = SabRequestSource.IsStreamingApiKey(
            httpContext.GetRequestApiKey(), configManager.GetApiKey());
        query = HistoryCategoryClassifier.ApplyFilter(
            query, request.Category, usePhysicalCategories: isStreamingClient);

        int totalCount;
        HistoryItem[] historyItems;
        List<string> categories;
        if (request.NzoIds.Count == 1 && request.Start >= 0 && request.Limit >= 0)
        {
            // Completion polls need only one indexed lookup. Derive count and
            // targeted categories before paging so an empty page keeps its total.
            var matches = await query.ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
            totalCount = matches.Length;
            historyItems = matches.Skip(request.Start).Take(request.Limit).ToArray();
            categories = matches.Select(item => HistoryCategoryClassifier.GetDisplayCategory(
                item.Category, item.SubmissionSource)).Distinct(StringComparer.Ordinal)
                .OrderBy(category => category, StringComparer.Ordinal).ToList();
        }
        else
        {
            totalCount = await query.CountAsync(request.CancellationToken).ConfigureAwait(false);
            historyItems = await query.OrderByDescending(q => q.CreatedAt).ThenBy(q => q.Id)
                .Skip(request.Start).Take(request.Limit)
                .ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
            // Browse responses retain the global category menu, including when
            // a category filter or an empty page hides some history rows.
            var categoryPairs = await dbClient.Ctx.HistoryItems
                .Select(q => new { q.Category, q.SubmissionSource }).Distinct()
                .ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
            categories = categoryPairs.Select(item => HistoryCategoryClassifier.GetDisplayCategory(
                item.Category, item.SubmissionSource)).Distinct(StringComparer.Ordinal)
                .OrderBy(category => category, StringComparer.Ordinal).ToList();
        }

        // get download folders
        var downloadFolderIds = historyItems.Where(x => x.DownloadDirId.HasValue)
            .Select(x => x.DownloadDirId!.Value).ToHashSet();
        var davItems = downloadFolderIds.Count == 0 ? [] : await dbClient.Ctx.Items.AsNoTracking()
            .Where(x => downloadFolderIds.Contains(x.Id))
            .ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
        var davItemsDict = davItems
            .ToDictionary(x => x.Id, x => x);

        // get slots (in-memory provider counts only survive until app restart)
        var providerUsages = providerUsageTracker.SnapshotMany(historyItems.Select(x => x.Id));
        var configuredProviders = configManager.GetUsenetProviderConfig().Providers;
        var nicknamesByHost = configuredProviders
            .SelectMany(p => new[]
            {
                new KeyValuePair<string, string?>(p.Id, p.Nickname ?? p.Host),
                new KeyValuePair<string, string?>(p.Host, p.Nickname),
            })
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);
        var slots = historyItems
            .Select(x =>
            {
                var displayUsage = ProviderUsageTracker.ToDisplayHosts(
                    providerUsages.GetValueOrDefault(x.Id) ?? new Dictionary<string, long>(),
                    configuredProviders);
                return GetHistoryResponse.HistorySlot.FromHistoryItem(
                    x,
                    x.DownloadDirId != null ? davItemsDict.GetValueOrDefault(x.DownloadDirId.Value) : null,
                    configManager,
                    displayUsage,
                    nicknamesByHost
                );
            })
            .ToList();

        if (request.IncludeFileManifest && historyItems.Length == 1)
        {
            var item = historyItems[0];
            slots[0].FileManifest = await CompletedFileManifest.BuildAsync(
                item, item.DownloadDirId is { } id ? davItemsDict.GetValueOrDefault(id) : null,
                dbClient.Ctx.Items, request.CancellationToken).ConfigureAwait(false);
        }

        // return response
        return new GetHistoryResponse()
        {
            History = new GetHistoryResponse.HistoryObject()
            {
                Slots = slots,
                TotalCount = totalCount,
                Categories = categories,
            }
        };
    }

    protected override async Task<IActionResult> Handle()
    {
        var request = new GetHistoryRequest(httpContext, configManager);
        return Ok(await GetHistoryAsync(request).ConfigureAwait(false));
    }
}
