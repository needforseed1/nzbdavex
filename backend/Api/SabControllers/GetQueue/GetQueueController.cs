using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;

namespace NzbWebDAV.Api.SabControllers.GetQueue;

public class GetQueueController(
    HttpContext httpContext,
    DavDatabaseClient dbClient,
    QueueManager queueManager,
    ConfigManager configManager,
    ProviderUsageTracker providerUsageTracker
) : SabApiController.BaseController(httpContext, configManager)
{
    private async Task<GetQueueResponse> GetQueueAsync(GetQueueRequest request)
    {
        // get in progress item
        var (inProgressQueueItem, progressPercentage) = queueManager.GetInProgressQueueItem();
        var healthProgressPercentage = queueManager.GetInProgressQueueHealthProgress();

        // get total count
        var ct = request.CancellationToken;
        var totalCount = await dbClient.GetQueueItemsCount(request.Category, ct).ConfigureAwait(false);

        // get queued items
        var queueItems = await dbClient.GetQueueItems(
            request.Category, request.Start, request.Limit, ct, inProgressQueueItem?.Id)
            .ConfigureAwait(false);

        var configuredProviders = configManager.GetUsenetProviderConfig().Providers;
        var nicknamesByHost = configuredProviders
            .SelectMany(p => new[]
            {
                new KeyValuePair<string, string?>(p.Id, p.Nickname ?? p.Host),
                new KeyValuePair<string, string?>(p.Host, p.Nickname),
            })
            .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

        // get slots
        var slots = queueItems
            .Select((queueItem, index) =>
            {
                var isInProgress = queueItem.Id == inProgressQueueItem?.Id;
                var percentage = isInProgress ? progressPercentage ?? 0 : 0;
                var status = isInProgress ? "Downloading" : "Queued";
                var providerUsage = ProviderUsageTracker.ToDisplayHosts(
                    providerUsageTracker.Snapshot(queueItem!.Id), configuredProviders);
                var recoveryNotice = providerUsageTracker.SnapshotRecoveryNotice(queueItem.Id);
                return GetQueueResponse.QueueSlot.FromQueueItem(
                    queueItem, request.Start + index, percentage, status, providerUsage, nicknamesByHost,
                    recoveryNotice,
                    isInProgress ? healthProgressPercentage : null);
            })
            .ToList();

        // return response
        return new GetQueueResponse()
        {
            Queue = new GetQueueResponse.QueueObject()
            {
                Paused = false,
                Slots = slots,
                TotalCount = totalCount,
            }
        };
    }

    protected override async Task<IActionResult> Handle()
    {
        var request = new GetQueueRequest(httpContext);
        return Ok(await GetQueueAsync(request).ConfigureAwait(false));
    }
}
