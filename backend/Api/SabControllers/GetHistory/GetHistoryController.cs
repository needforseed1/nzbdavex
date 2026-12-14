using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;
using Serilog;

namespace NzbWebDAV.Api.SabControllers.GetHistory;

public class GetHistoryController(
    HttpContext httpContext,
    DavDatabaseClient dbClient,
    ConfigManager configManager,
    ProviderUsageTracker providerUsageTracker,
    QueueManager? queueManager = null
) : SabApiController.BaseController(httpContext, configManager)
{
    internal static readonly TimeSpan DefaultStreamingLongPollTimeout = TimeSpan.FromSeconds(15);
    private readonly QueueManager.ItemSettlementSignal? _settlementSignal;
    private readonly TimeSpan? _longPollTimeout;
    private readonly Func<Guid, bool>? _blobExists;

    internal GetHistoryController(
        HttpContext httpContext,
        DavDatabaseClient dbClient,
        ConfigManager configManager,
        ProviderUsageTracker providerUsageTracker,
        QueueManager.ItemSettlementSignal? settlementSignal,
        TimeSpan? longPollTimeout,
        Func<Guid, bool>? blobExists = null)
        : this(httpContext, dbClient, configManager, providerUsageTracker)
    {
        _settlementSignal = settlementSignal;
        _longPollTimeout = longPollTimeout;
        _blobExists = blobExists;
    }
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
        if (request.NzoIds.Count == 0)
            query = ApplySearchAndStatusFilters(query, dbClient.Ctx, request.Search, request.Status);

        int totalCount;
        HistoryItem[] historyItems;
        List<string> categories;
        if (request.NzoIds.Count == 1 && request.Start >= 0 && request.Limit >= 0)
        {
            // Completion polls need only one indexed lookup. Derive count and
            // targeted categories before paging so an empty page keeps its total.
            var matches = await query.ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
            var activeSignal = _settlementSignal ?? queueManager?.SettlementSignal;
            if (matches.Length == 0 &&
                activeSignal is not null &&
                (isStreamingClient || request.IncludeFileManifest))
            {
                var nzoId = request.NzoIds[0];
                if (await IsActivelyQueuedAsync(nzoId, request.CancellationToken).ConfigureAwait(false))
                {
                    using var subscription = activeSignal.Subscribe(nzoId);
                    // Re-check after subscribing so a commit right before Subscribe cannot be missed.
                    matches = await query.ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
                    if (matches.Length == 0 &&
                        await IsActivelyQueuedAsync(nzoId, request.CancellationToken).ConfigureAwait(false))
                    {
                        var waitTimer = Stopwatch.StartNew();
                        await subscription.WaitAsync(
                                _longPollTimeout ?? DefaultStreamingLongPollTimeout,
                                request.CancellationToken)
                            .ConfigureAwait(false);
                        matches = await query.ToArrayAsync(request.CancellationToken).ConfigureAwait(false);
                        Log.Information(
                            "sab-history-longpoll nzo={NzoId} waitedMs={WaitedMs} found={Found}",
                            nzoId, waitTimer.ElapsedMilliseconds, matches.Length > 0);
                    }
                }
            }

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

        // verify NZB blobs still have metadata + disk file before exposing download links
        var blobIds = historyItems.Where(x => x.NzbBlobId.HasValue)
            .Select(x => x.NzbBlobId!.Value).Distinct().ToArray();
        var blobExists = _blobExists ?? BlobStore.Exists;
        HashSet<Guid> downloadableBlobIds;
        if (blobIds.Length == 0)
        {
            downloadableBlobIds = [];
        }
        else
        {
            var namedBlobIds = await dbClient.Ctx.NzbNames.AsNoTracking()
                .Where(x => blobIds.Contains(x.Id))
                .Select(x => x.Id)
                .ToListAsync(request.CancellationToken)
                .ConfigureAwait(false);
            downloadableBlobIds = namedBlobIds.Where(blobExists).ToHashSet();
        }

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
                    nicknamesByHost,
                    nzbBlobAvailable: x.NzbBlobId is { } bid && downloadableBlobIds.Contains(bid)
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

    private static IQueryable<HistoryItem> ApplySearchAndStatusFilters(
        IQueryable<HistoryItem> query,
        DavDatabaseContext ctx,
        string? search,
        string? status)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = status.Trim().ToLowerInvariant() switch
            {
                "completed" => query.Where(q => q.DownloadStatus == HistoryItem.DownloadStatusOption.Completed),
                "failed" => query.Where(q => q.DownloadStatus == HistoryItem.DownloadStatusOption.Failed),
                "importing" => query.Where(_ => false),
                "excluded" => query.Where(q => ctx.WatchdogEntries.Any(w =>
                    w.Result == WatchdogEntry.Outcome.ExcludedByPattern
                    && (w.QueueItemId == q.Id || w.ClickId == q.Id))),
                _ => query,
            };
        }

        var trimmedSearch = search?.Trim();
        if (!string.IsNullOrEmpty(trimmedSearch))
        {
            var escaped = trimmedSearch
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            var pattern = $"%{escaped}%";
            var lower = trimmedSearch.ToLowerInvariant();
            var matchesStreamingMovie = HistoryCategoryClassifier.StreamingMovieCategory
                .Contains(lower, StringComparison.Ordinal);
            var matchesStreamingSeries = HistoryCategoryClassifier.StreamingSeriesCategory
                .Contains(lower, StringComparison.Ordinal);

            query = query.Where(q =>
                EF.Functions.Like(q.JobName, pattern, "\\")
                || EF.Functions.Like(q.FileName, pattern, "\\")
                || EF.Functions.Like(q.Category, pattern, "\\")
                || (q.IndexerName != null && EF.Functions.Like(q.IndexerName, pattern, "\\"))
                || (q.FailMessage != null && EF.Functions.Like(q.FailMessage, pattern, "\\"))
                || (matchesStreamingMovie
                    && q.SubmissionSource == SabRequestSource.StreamingSubmissionSource
                    && q.Category == "Movies")
                || (matchesStreamingSeries
                    && q.SubmissionSource == SabRequestSource.StreamingSubmissionSource
                    && q.Category == "TV")
                || ctx.WatchdogEntries.Any(w =>
                    (w.QueueItemId == q.Id || w.ClickId == q.Id)
                    && (EF.Functions.Like(w.CandidateTitle, pattern, "\\")
                        || EF.Functions.Like(w.RequestedTitle, pattern, "\\")
                        || EF.Functions.Like(w.IndexerName, pattern, "\\")
                        || (w.ProviderHost != null && EF.Functions.Like(w.ProviderHost, pattern, "\\"))
                        || (w.FailReason != null && EF.Functions.Like(w.FailReason, pattern, "\\")))));
        }

        return query;
    }

    private async Task<bool> IsActivelyQueuedAsync(Guid nzoId, CancellationToken ct)
    {
        if (queueManager?.GetInProgressQueueItem().queueItem?.Id == nzoId)
            return true;

        var now = DateTime.Now;
        return await dbClient.Ctx.QueueItems.AsNoTracking()
            .AnyAsync(q => q.Id == nzoId && (q.PauseUntil == null || q.PauseUntil <= now), ct)
            .ConfigureAwait(false);
    }

    protected override async Task<IActionResult> Handle()
    {
        var request = new GetHistoryRequest(httpContext, configManager);
        return Ok(await GetHistoryAsync(request).ConfigureAwait(false));
    }
}
