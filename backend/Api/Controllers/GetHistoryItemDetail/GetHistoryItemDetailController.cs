using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetWatchdogEntries;
using NzbWebDAV.Api.Controllers.GetWebdavItem;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using NzbWebDAV.WebDav;

namespace NzbWebDAV.Api.Controllers.GetHistoryItemDetail;

[ApiController]
[Route("api/get-history-item-detail")]
public class GetHistoryItemDetailController(
    DavDatabaseClient dbClient,
    ConfigManager configManager
) : BaseApiController
{
    private const int MaxReturnedFiles = 100;

    protected override async Task<IActionResult> HandleRequest()
    {
        var rawId = HttpContext.Request.Query["id"].ToString();
        if (!Guid.TryParse(rawId, out var historyId))
            return BadRequest(new BaseApiResponse { Status = false, Error = "Invalid history item id." });

        var detail = await BuildDetailAsync(historyId, dbClient.Ctx, configManager, includeReads: true, HttpContext.RequestAborted)
            .ConfigureAwait(false);
        if (detail is null)
            return NotFound(new BaseApiResponse { Status = false, Error = "History item not found." });

        return Ok(new GetHistoryItemDetailResponse
        {
            Status = true,
            Item = detail,
        });
    }

    internal static async Task<GetHistoryItemDetailResponse.ItemDetailDto?> BuildDetailAsync(
        Guid historyId,
        DavDatabaseContext ctx,
        ConfigManager configManager,
        bool includeReads,
        CancellationToken ct = default,
        Func<Guid, bool>? blobExists = null)
    {
        var historyItem = await ctx.HistoryItems.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == historyId, ct)
            .ConfigureAwait(false);

        if (historyItem is null)
        {
            return await BuildDetachedDetailAsync(historyId, ctx, configManager, includeReads, ct, blobExists)
                .ConfigureAwait(false);
        }

        DavItem? downloadFolder = historyItem.DownloadDirId is { } dirId
            ? await ctx.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == dirId, ct).ConfigureAwait(false)
            : null;

        var mountedFilesQuery = BuildMountedFilesQuery(ctx, historyItem.Id, historyItem.NzbBlobId, downloadFolder);
        var mountedFiles = await mountedFilesQuery
            .OrderBy(x => x.Path)
            .ThenBy(x => x.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var fileDtos = BuildMountedFileDtos(mountedFiles, configManager);
        var healthSummary = await BuildHealthSummaryAsync(ctx, mountedFiles, ct).ConfigureAwait(false);
        var (clickId, watchdogAttempts) = await BuildWatchdogAttemptsAsync(ctx, configManager, historyId, ct, blobExists).ConfigureAwait(false);
        var readsSummary = includeReads
            ? await TryBuildReadsSummaryAsync(historyId, mountedFiles, ct).ConfigureAwait(false)
            : null;

        var (explorePath, mountPath) = ResolvePaths(downloadFolder, mountedFiles);

        return new GetHistoryItemDetailResponse.ItemDetailDto
        {
            Id = historyItem.Id.ToString(),
            JobName = historyItem.JobName,
            FileName = historyItem.FileName,
            Category = historyItem.Category,
            DisplayCategory = HistoryCategoryClassifier.GetDisplayCategory(historyItem.Category, historyItem.SubmissionSource),
            Status = historyItem.DownloadStatus.ToString(),
            SizeBytes = historyItem.TotalSegmentBytes,
            CreatedAtUnix = new DateTimeOffset(DateTime.SpecifyKind(historyItem.CreatedAt, DateTimeKind.Local)).ToUnixTimeSeconds(),
            DownloadTimeSeconds = historyItem.DownloadTimeSeconds,
            PrepDurationMs = historyItem.PrepDurationMs,
            HealthDurationMs = historyItem.HealthDurationMs,
            HealthWaitDurationMs = historyItem.HealthWaitDurationMs,
            FailMessage = string.IsNullOrWhiteSpace(historyItem.FailMessage) ? null : historyItem.FailMessage,
            Indexer = string.IsNullOrWhiteSpace(historyItem.IndexerName) ? null : historyItem.IndexerName,
            NzbBlobId = historyItem.NzbBlobId?.ToString(),
            LastPlayedAtUnix = historyItem.LastPlayedAt?.ToUnixTimeSeconds(),
            MountPath = mountPath,
            ExplorePath = explorePath,
            Health = healthSummary,
            Files = fileDtos,
            TotalFileCount = mountedFiles.Count,
            TotalMountedSizeBytes = mountedFiles.Sum(x => x.FileSize ?? 0),
            Reads = readsSummary,
            WatchdogClickId = clickId?.ToString(),
            WatchdogAttempts = watchdogAttempts,
        };
    }

    private static async Task<GetHistoryItemDetailResponse.ItemDetailDto?> BuildDetachedDetailAsync(
        Guid itemId,
        DavDatabaseContext ctx,
        ConfigManager configManager,
        bool includeReads,
        CancellationToken ct,
        Func<Guid, bool>? blobExists)
    {
        var (clickId, watchdogAttempts) = await BuildWatchdogAttemptsAsync(ctx, configManager, itemId, ct, blobExists)
            .ConfigureAwait(false);

        DavItem? downloadFolder = await ctx.Items.AsNoTracking()
            .Where(x => x.Type == DavItem.ItemType.Directory && x.HistoryItemId == itemId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var mountedFiles = await BuildMountedFilesQuery(ctx, itemId, itemId, downloadFolder)
            .OrderBy(x => x.Path)
            .ThenBy(x => x.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (downloadFolder is null && mountedFiles.Count > 0 && mountedFiles[0].ParentId is { } parentId)
        {
            downloadFolder = await ctx.Items.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == parentId, ct)
                .ConfigureAwait(false);
        }

        if (watchdogAttempts.Count == 0 && mountedFiles.Count == 0 && downloadFolder is null)
            return null;

        var nzbName = await ctx.NzbNames.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == itemId, ct)
            .ConfigureAwait(false);
        var exists = blobExists ?? BlobStore.Exists;
        Guid? downloadableBlobId = nzbName is not null && exists(itemId)
            ? itemId
            : watchdogAttempts.FirstOrDefault(a => a.IsWinner && a.NzbBlobId.HasValue)?.NzbBlobId
                ?? watchdogAttempts.LastOrDefault(a => a.NzbBlobId.HasValue)?.NzbBlobId;

        var primaryAttempt = watchdogAttempts.FirstOrDefault(a => a.QueueItemId == itemId && a.IsWinner)
            ?? watchdogAttempts.FirstOrDefault(a => a.IsWinner)
            ?? watchdogAttempts.FirstOrDefault(a => a.QueueItemId == itemId)
            ?? watchdogAttempts.FirstOrDefault();

        var fileDtos = BuildMountedFileDtos(mountedFiles, configManager);
        var healthSummary = await BuildHealthSummaryAsync(ctx, mountedFiles, ct).ConfigureAwait(false);
        var readsSummary = includeReads
            ? await TryBuildReadsSummaryAsync(itemId, mountedFiles, ct).ConfigureAwait(false)
            : null;

        var (explorePath, mountPath) = ResolvePaths(downloadFolder, mountedFiles);
        var category = primaryAttempt?.ContentType
            ?? ExtractCategoryFromContentPath(downloadFolder?.Path ?? mountedFiles.FirstOrDefault()?.Path)
            ?? "uncategorized";
        var jobName = primaryAttempt?.RequestedTitle
            ?? downloadFolder?.Name
            ?? (nzbName is not null ? Path.GetFileNameWithoutExtension(nzbName.FileName) : null)
            ?? mountedFiles.FirstOrDefault()?.Name
            ?? itemId.ToString();
        var fileName = nzbName?.FileName ?? primaryAttempt?.CandidateTitle ?? jobName;
        var status = primaryAttempt is null
            ? "Completed"
            : primaryAttempt.IsWinner
                ? "Completed"
                : primaryAttempt.Outcome == WatchdogEntry.Outcome.ExcludedByPattern
                    ? "Excluded"
                    : "Failed";
        var totalMountedBytes = mountedFiles.Sum(x => x.FileSize ?? 0);

        return new GetHistoryItemDetailResponse.ItemDetailDto
        {
            Id = itemId.ToString(),
            JobName = jobName,
            FileName = fileName,
            Category = category,
            DisplayCategory = category,
            Status = status,
            SizeBytes = primaryAttempt?.Size > 0 ? primaryAttempt.Size : totalMountedBytes,
            CreatedAtUnix = primaryAttempt?.AttemptedAtUnix ?? 0,
            DownloadTimeSeconds = primaryAttempt is not null ? (int)Math.Round(primaryAttempt.DurationMs / 1000.0) : 0,
            PrepDurationMs = primaryAttempt?.PrepDurationMs,
            HealthDurationMs = primaryAttempt?.HealthDurationMs,
            HealthWaitDurationMs = primaryAttempt?.HealthWaitDurationMs,
            FailMessage = string.IsNullOrWhiteSpace(primaryAttempt?.FailReason) ? null : primaryAttempt.FailReason,
            Indexer = string.IsNullOrWhiteSpace(primaryAttempt?.IndexerName) || primaryAttempt.IndexerName == "—"
                ? null
                : primaryAttempt.IndexerName,
            NzbBlobId = downloadableBlobId?.ToString(),
            LastPlayedAtUnix = null,
            MountPath = mountPath,
            ExplorePath = explorePath,
            Health = healthSummary,
            Files = fileDtos,
            TotalFileCount = mountedFiles.Count,
            TotalMountedSizeBytes = totalMountedBytes,
            Reads = readsSummary,
            WatchdogClickId = clickId?.ToString(),
            WatchdogAttempts = watchdogAttempts,
        };
    }

    private static List<GetHistoryItemDetailResponse.MountedFileDto> BuildMountedFileDtos(
        List<DavItem> mountedFiles,
        ConfigManager configManager)
    {
        string? strmKey = null;
        try { strmKey = configManager.GetStrmKey(); }
        catch { /* strm key not yet initialized */ }

        return mountedFiles.Take(MaxReturnedFiles).Select(file =>
        {
            string? streamUrl = null;
            if (!string.IsNullOrEmpty(strmKey))
            {
                var idPath = DatabaseStoreSymlinkFile.GetTargetPath(file.Id, "", '/').TrimStart('/');
                var dlKey = GetWebdavItemRequest.GenerateDownloadKey(strmKey, idPath);
                var ext = Path.GetExtension(file.Name);
                var extQuery = string.IsNullOrEmpty(ext) ? "" : $"&extension={Uri.EscapeDataString(ext)}";
                streamUrl = $"/view/{idPath}?downloadKey={dlKey}{extQuery}";
            }
            return new GetHistoryItemDetailResponse.MountedFileDto
            {
                Id = file.Id.ToString(),
                Name = file.Name,
                Path = file.Path,
                SizeBytes = file.FileSize ?? 0,
                SubType = file.SubType.ToString(),
                LastHealthCheckUnix = file.LastHealthCheck?.ToUnixTimeSeconds(),
                NextHealthCheckUnix = file.NextHealthCheck?.ToUnixTimeSeconds(),
                StreamUrl = streamUrl,
            };
        }).ToList();
    }

    private static (string? ExplorePath, string? MountPath) ResolvePaths(
        DavItem? downloadFolder,
        List<DavItem> mountedFiles)
    {
        var folderPath = downloadFolder is not null && downloadFolder.Path.StartsWith("/content/", StringComparison.Ordinal)
            ? downloadFolder.Path
            : null;
        if (folderPath is null && mountedFiles.Count > 0 && mountedFiles[0].Path.StartsWith("/content/", StringComparison.Ordinal))
        {
            var lastSlash = mountedFiles[0].Path.LastIndexOf('/');
            if (lastSlash > "/content/".Length)
                folderPath = mountedFiles[0].Path[..lastSlash];
        }

        var explorePath = folderPath is not null
            ? "/explore/" + string.Join("/", folderPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString))
            : null;
        var mountPath = mountedFiles.Count == 1 ? mountedFiles[0].Path : (downloadFolder?.Path ?? folderPath);
        return (explorePath, mountPath);
    }

    private static string? ExtractCategoryFromContentPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || !path.StartsWith("/content/", StringComparison.Ordinal))
            return null;
        var parts = path.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[1] : null;
    }

    private static IQueryable<DavItem> BuildMountedFilesQuery(
        DavDatabaseContext ctx,
        Guid historyId,
        Guid? nzbBlobId,
        DavItem? downloadFolder)
    {
        if (downloadFolder is not null &&
            downloadFolder.Type == DavItem.ItemType.Directory &&
            downloadFolder.Path.StartsWith("/content/", StringComparison.Ordinal))
        {
            var prefix = downloadFolder.Path.TrimEnd('/') + "/";
            return ctx.Items.AsNoTracking()
                .Where(x => x.Type == DavItem.ItemType.UsenetFile &&
                            (x.Path.StartsWith(prefix)
                             || x.HistoryItemId == historyId
                             || (nzbBlobId != null && x.NzbBlobId == nzbBlobId)));
        }

        return ctx.Items.AsNoTracking()
            .Where(x => x.Type == DavItem.ItemType.UsenetFile &&
                        (x.HistoryItemId == historyId || (nzbBlobId != null && x.NzbBlobId == nzbBlobId)));
    }

    private static async Task<GetHistoryItemDetailResponse.HealthSummaryDto?> BuildHealthSummaryAsync(
        DavDatabaseContext ctx,
        List<DavItem> mountedFiles,
        CancellationToken ct)
    {
        if (mountedFiles.Count == 0) return null;

        var fileIds = mountedFiles.Select(x => x.Id).ToArray();
        var latestResults = await HealthCheckQueries.LatestResults(ctx.HealthCheckResults)
            .AsNoTracking()
            .Where(x => fileIds.Contains(x.DavItemId))
            .Select(x => new { x.DavItemId, x.Result, x.RepairStatus })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var unhealthyCount = latestResults.Count(x =>
            x.Result == HealthCheckResult.HealthResult.Unhealthy &&
            x.RepairStatus != HealthCheckResult.RepairAction.Replaced);
        var unverifiedCount = latestResults.Count(x =>
            x.Result == HealthCheckResult.HealthResult.Unverified &&
            x.RepairStatus != HealthCheckResult.RepairAction.Replaced);

        var lastCheck = mountedFiles
            .Where(x => x.LastHealthCheck.HasValue)
            .Select(x => x.LastHealthCheck!.Value)
            .OrderByDescending(x => x)
            .FirstOrDefault();
        var hasLastCheck = mountedFiles.Any(x => x.LastHealthCheck.HasValue);

        var nextCheck = mountedFiles
            .Where(x => x.NextHealthCheck.HasValue)
            .Select(x => x.NextHealthCheck!.Value)
            .OrderBy(x => x)
            .FirstOrDefault();
        var hasNextCheck = mountedFiles.Any(x => x.NextHealthCheck.HasValue);

        var status = unhealthyCount > 0 ? "Unhealthy"
            : unverifiedCount > 0 ? "Unverified"
            : hasLastCheck || latestResults.Any(x => x.Result == HealthCheckResult.HealthResult.Healthy) ? "Healthy"
            : "Unchecked";

        return new GetHistoryItemDetailResponse.HealthSummaryDto
        {
            Status = status,
            LastCheckUnix = hasLastCheck ? lastCheck.ToUnixTimeSeconds() : null,
            NextCheckUnix = hasNextCheck ? nextCheck.ToUnixTimeSeconds() : null,
            UnhealthyFileCount = unhealthyCount,
            RecheckItemIds = fileIds.Select(x => x.ToString()).ToList(),
        };
    }

    private static async Task<(Guid? ClickId, List<GetWatchdogEntriesResponse.EntryDto> Attempts)> BuildWatchdogAttemptsAsync(
        DavDatabaseContext ctx,
        ConfigManager configManager,
        Guid historyId,
        CancellationToken ct,
        Func<Guid, bool>? blobExists = null)
    {
        var anchor = await ctx.WatchdogEntries.AsNoTracking()
            .Where(x => x.QueueItemId == historyId || x.ClickId == historyId)
            .OrderByDescending(x => x.AttemptedAt)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (anchor is null) return (null, []);

        var clickEntries = await ctx.WatchdogEntries.AsNoTracking()
            .Where(x => x.ClickId == anchor.ClickId)
            .OrderBy(x => x.RankIndex)
            .ThenBy(x => x.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var configuredProviders = configManager.GetUsenetProviderConfig().Providers;
        var nicknamesByHost = configuredProviders
            .Where(p => !string.IsNullOrWhiteSpace(p.Nickname))
            .GroupBy(p => p.Host, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Nickname, StringComparer.OrdinalIgnoreCase);
        var providersById = configuredProviders
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var eventIds = clickEntries.Select(x => x.Id).ToHashSet();
        var retrySources = await ctx.QueueItems.AsNoTracking()
            .Where(x => x.SubmissionSource != null && x.SubmissionSource.StartsWith(WatchdogNzbRetryService.SubmissionSourcePrefix))
            .Select(x => new { x.Id, x.SubmissionSource })
            .Concat(ctx.HistoryItems.AsNoTracking()
                .Where(x => x.SubmissionSource != null && x.SubmissionSource.StartsWith(WatchdogNzbRetryService.SubmissionSourcePrefix))
                .Select(x => new { x.Id, x.SubmissionSource }))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var retriesByEvent = retrySources
            .Select(x => new { x.Id, Parsed = WatchdogNzbRetryService.TryParseRetryEventId(x.SubmissionSource, out var eventId), EventId = eventId })
            .Where(x => x.Parsed && eventIds.Contains(x.EventId))
            .GroupBy(x => x.EventId)
            .ToDictionary(x => x.Key, x => (Guid?)x.OrderByDescending(y => y.Id).First().Id);

        var downloadableNzbBlobs = await GetWatchdogEntriesController
            .ResolveDownloadableNzbBlobsAsync(ctx, clickEntries, ct, blobExists)
            .ConfigureAwait(false);

        var dtos = clickEntries.Select(a => new GetWatchdogEntriesResponse.EntryDto
        {
            Id = a.Id,
            ClickId = a.ClickId.ToString(),
            AttemptedAtUnix = a.AttemptedAt.ToUnixTimeSeconds(),
            ContentType = a.ContentType,
            RequestedTitle = a.RequestedTitle,
            CandidateTitle = a.CandidateTitle,
            IndexerName = a.IndexerName,
            Size = a.Size,
            RankIndex = a.RankIndex,
            Outcome = a.Result,
            FailReason = a.FailReason,
            DurationMs = a.DurationMs,
            PrepDurationMs = a.PrepDurationMs,
            HealthDurationMs = a.HealthDurationMs,
            HealthWaitDurationMs = a.HealthWaitDurationMs,
            PrepStats = GetWatchdogEntriesController.BuildPrepStats(a.PrepStatsJson, providersById),
            HealthStats = GetWatchdogEntriesController.BuildHealthStats(a.HealthStatsJson, providersById),
            IsWinner = a.IsWinner,
            ProviderHost = a.ProviderHost,
            ProviderNickname = GetWatchdogEntriesController.ResolveNickname(a.ProviderHost, nicknamesByHost),
            QueueItemId = a.QueueItemId,
            NzbBlobId = downloadableNzbBlobs.TryGetValue(a.Id, out var blobId) ? blobId : null,
            RetryQueueItemId = retriesByEvent.GetValueOrDefault(a.Id),
        }).ToList();

        return (anchor.ClickId, dtos);
    }

    private static async Task<GetHistoryItemDetailResponse.ReadsSummaryDto?> TryBuildReadsSummaryAsync(
        Guid historyId,
        List<DavItem> mountedFiles,
        CancellationToken ct)
    {
        try
        {
            var fileIds = mountedFiles.Select(x => x.Id).ToArray();
            await using var metrics = new MetricsDbContext();
            var sessions = await metrics.ReadSessions.AsNoTracking()
                .Where(x => x.HistoryItemId == historyId || (x.DavItemId != null && fileIds.Contains(x.DavItemId.Value)))
                .OrderByDescending(x => x.EndedAt)
                .Select(x => new { x.EndedAt, x.BytesServed, x.PlexPlayer, x.PlexProduct, x.ClientUserAgent })
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (sessions.Count == 0)
            {
                return new GetHistoryItemDetailResponse.ReadsSummaryDto
                {
                    Count = 0,
                    LastReadAtUnix = null,
                    TotalBytesServed = 0,
                    LastClient = null,
                };
            }

            var latest = sessions[0];
            var client = !string.IsNullOrWhiteSpace(latest.PlexPlayer) ? latest.PlexPlayer
                : !string.IsNullOrWhiteSpace(latest.PlexProduct) ? latest.PlexProduct
                : !string.IsNullOrWhiteSpace(latest.ClientUserAgent) ? latest.ClientUserAgent
                : null;

            return new GetHistoryItemDetailResponse.ReadsSummaryDto
            {
                Count = sessions.Count,
                LastReadAtUnix = latest.EndedAt > 0 ? latest.EndedAt / 1000 : null,
                TotalBytesServed = sessions.Sum(x => x.BytesServed),
                LastClient = client,
            };
        }
        catch
        {
            return null;
        }
    }
}
