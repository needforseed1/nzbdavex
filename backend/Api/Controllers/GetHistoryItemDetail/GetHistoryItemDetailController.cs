using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetWatchdogEntries;
using NzbWebDAV.Api.Controllers.GetWebdavItem;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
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
    private const int MaxInspectedFiles = 25;
    private const int MaxHealthHistoryEntries = 10;
    private const int MaxRecentReads = 10;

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

        var candidateIds = historyItem.NzbBlobId is { } blobId && blobId != historyItem.Id
            ? new[] { historyItem.Id, blobId }
            : new[] { historyItem.Id };
        var mountedFilesQuery = BuildMountedFilesQuery(ctx, candidateIds, downloadFolder);
        var mountedFiles = await mountedFilesQuery
            .OrderBy(x => x.Path)
            .ThenBy(x => x.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var fileMetadata = await InspectMountedFilesAsync(ctx, mountedFiles, ct).ConfigureAwait(false);
        var fileDtos = BuildMountedFileDtos(mountedFiles, fileMetadata, configManager);
        var (clickId, watchdogAttempts) = await BuildWatchdogAttemptsAsync(ctx, configManager, historyId, ct, blobExists).ConfigureAwait(false);
        var (kind, encrypted, segmentCount, releaseDateUnix) = SummarizeFiles(mountedFiles, downloadFolder, fileMetadata);
        var healthSummary = await BuildHealthSummaryAsync(ctx, configManager, mountedFiles, watchdogAttempts, segmentCount, ct).ConfigureAwait(false);
        var readsSummary = includeReads
            ? await TryBuildReadsSummaryAsync(candidateIds, mountedFiles, ct).ConfigureAwait(false)
            : null;

        var (explorePath, mountPath) = ResolvePaths(downloadFolder, mountedFiles);
        var mountPaths = BuildMountPaths(configManager, mountPath, mountedFiles);
        var downloadableBlobId = await ResolveDownloadableHistoryBlobIdAsync(
                ctx, historyItem.NzbBlobId, watchdogAttempts, ct, blobExists)
            .ConfigureAwait(false);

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
            NzbBlobId = downloadableBlobId?.ToString(),
            LastPlayedAtUnix = historyItem.LastPlayedAt?.ToUnixTimeSeconds(),
            Kind = kind,
            Encrypted = encrypted,
            SegmentCount = segmentCount,
            ReleaseDateUnix = releaseDateUnix,
            MountPath = mountPath,
            MountPaths = mountPaths,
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

        var candidateIdList = new List<Guid> { itemId };
        foreach (var attempt in watchdogAttempts.OrderByDescending(a => a.IsWinner))
        {
            if (attempt.QueueItemId is { } qid && !candidateIdList.Contains(qid)) candidateIdList.Add(qid);
            if (attempt.NzbBlobId is { } bid && !candidateIdList.Contains(bid)) candidateIdList.Add(bid);
        }
        var candidateIds = candidateIdList.ToArray();

        DavItem? downloadFolder = await ctx.Items.AsNoTracking()
            .Where(x => x.Type == DavItem.ItemType.Directory
                        && x.HistoryItemId != null
                        && candidateIds.Contains(x.HistoryItemId.Value))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var mountedFiles = await BuildMountedFilesQuery(ctx, candidateIds, downloadFolder)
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
            .Where(x => candidateIds.Contains(x.Id))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var exists = blobExists ?? BlobStore.Exists;
        Guid? downloadableBlobId = nzbName is not null && exists(nzbName.Id)
            ? nzbName.Id
            : watchdogAttempts.FirstOrDefault(a => a.IsWinner && a.NzbBlobId.HasValue)?.NzbBlobId
                ?? watchdogAttempts.LastOrDefault(a => a.NzbBlobId.HasValue)?.NzbBlobId;

        var primaryAttempt = watchdogAttempts.FirstOrDefault(a => a.QueueItemId == itemId && a.IsWinner)
            ?? watchdogAttempts.FirstOrDefault(a => a.IsWinner)
            ?? watchdogAttempts.FirstOrDefault(a => a.QueueItemId == itemId)
            ?? watchdogAttempts.FirstOrDefault();

        var fileMetadata = await InspectMountedFilesAsync(ctx, mountedFiles, ct).ConfigureAwait(false);
        var fileDtos = BuildMountedFileDtos(mountedFiles, fileMetadata, configManager);
        var (kind, encrypted, segmentCount, releaseDateUnix) = SummarizeFiles(mountedFiles, downloadFolder, fileMetadata);
        var healthSummary = await BuildHealthSummaryAsync(ctx, configManager, mountedFiles, watchdogAttempts, segmentCount, ct).ConfigureAwait(false);
        var readsSummary = includeReads
            ? await TryBuildReadsSummaryAsync(candidateIds, mountedFiles, ct).ConfigureAwait(false)
            : null;

        var (explorePath, mountPath) = ResolvePaths(downloadFolder, mountedFiles);
        var mountPaths = BuildMountPaths(configManager, mountPath, mountedFiles);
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
            Kind = kind,
            Encrypted = encrypted,
            SegmentCount = segmentCount,
            ReleaseDateUnix = releaseDateUnix,
            MountPath = mountPath,
            MountPaths = mountPaths,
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

    private sealed record FileTechMetadata(int? SegmentCount, bool? Encrypted);

    private static async Task<Dictionary<Guid, FileTechMetadata>> InspectMountedFilesAsync(
        DavDatabaseContext ctx,
        List<DavItem> mountedFiles,
        CancellationToken ct)
    {
        var results = new Dictionary<Guid, FileTechMetadata>();
        if (mountedFiles.Count == 0) return results;

        var toInspect = mountedFiles.Take(MaxInspectedFiles).ToList();
        var dbFallbackNzbIds = new List<Guid>();
        var dbFallbackRarIds = new List<Guid>();
        var dbFallbackMultipartIds = new List<Guid>();

        foreach (var file in toInspect)
        {
            if (file.FileBlobId is not { } blobId)
            {
                AddFallbackId(file, dbFallbackNzbIds, dbFallbackRarIds, dbFallbackMultipartIds);
                continue;
            }

            try
            {
                switch (file.SubType)
                {
                    case DavItem.ItemSubType.NzbFile:
                        var nzb = await BlobStore.ReadBlob<DavNzbFile>(blobId).ConfigureAwait(false);
                        if (nzb is not null)
                            results[file.Id] = new FileTechMetadata(nzb.SegmentIds.Length, false);
                        else
                            dbFallbackNzbIds.Add(file.Id);
                        break;
                    case DavItem.ItemSubType.RarFile:
                        var rar = await BlobStore.ReadBlob<DavRarFile>(blobId).ConfigureAwait(false);
                        if (rar is not null)
                            results[file.Id] = new FileTechMetadata(rar.RarParts.Sum(p => p.SegmentIds.Length), false);
                        else
                            dbFallbackRarIds.Add(file.Id);
                        break;
                    case DavItem.ItemSubType.MultipartFile:
                        var mp = await BlobStore.ReadBlob<DavMultipartFile>(blobId).ConfigureAwait(false);
                        if (mp is not null)
                        {
                            var segments = mp.Metadata.FileParts.Sum(p => p.SegmentIds.Length)
                                + mp.Metadata.PendingParts.Sum(p => p.SegmentIds.Length);
                            var encrypted = mp.Metadata.AesParams is not null
                                || !string.IsNullOrEmpty(mp.Metadata.ArchivePassword);
                            results[file.Id] = new FileTechMetadata(segments, encrypted);
                        }
                        else
                        {
                            dbFallbackMultipartIds.Add(file.Id);
                        }
                        break;
                }
            }
            catch
            {
                AddFallbackId(file, dbFallbackNzbIds, dbFallbackRarIds, dbFallbackMultipartIds);
            }
        }

        if (dbFallbackNzbIds.Count > 0)
        {
            var rows = await ctx.NzbFiles.AsNoTracking()
                .Where(x => dbFallbackNzbIds.Contains(x.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var row in rows)
                results[row.Id] = new FileTechMetadata(row.SegmentIds.Length, false);
        }

        if (dbFallbackRarIds.Count > 0)
        {
            var rows = await ctx.RarFiles.AsNoTracking()
                .Where(x => dbFallbackRarIds.Contains(x.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var row in rows)
                results[row.Id] = new FileTechMetadata(row.RarParts.Sum(p => p.SegmentIds.Length), false);
        }

        if (dbFallbackMultipartIds.Count > 0)
        {
            var rows = await ctx.MultipartFiles.AsNoTracking()
                .Where(x => dbFallbackMultipartIds.Contains(x.Id))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                var segments = row.Metadata.FileParts.Sum(p => p.SegmentIds.Length)
                    + row.Metadata.PendingParts.Sum(p => p.SegmentIds.Length);
                var encrypted = row.Metadata.AesParams is not null
                    || !string.IsNullOrEmpty(row.Metadata.ArchivePassword);
                results[row.Id] = new FileTechMetadata(segments, encrypted);
            }
        }

        return results;
    }

    private static void AddFallbackId(
        DavItem file,
        List<Guid> nzbIds,
        List<Guid> rarIds,
        List<Guid> multipartIds)
    {
        switch (file.SubType)
        {
            case DavItem.ItemSubType.NzbFile:
                nzbIds.Add(file.Id);
                break;
            case DavItem.ItemSubType.RarFile:
                rarIds.Add(file.Id);
                break;
            case DavItem.ItemSubType.MultipartFile:
                multipartIds.Add(file.Id);
                break;
        }
    }

    private static (string? Kind, bool? Encrypted, int? SegmentCount, long? ReleaseDateUnix) SummarizeFiles(
        List<DavItem> mountedFiles,
        DavItem? downloadFolder,
        Dictionary<Guid, FileTechMetadata> metadata)
    {
        var kind = mountedFiles.Count == 1
            ? "File"
            : mountedFiles.Count > 1 || downloadFolder is not null
                ? "Folder"
                : null;

        bool? encrypted = null;
        if (metadata.Values.Any(m => m.Encrypted == true))
            encrypted = true;
        else if (metadata.Values.Any(m => m.Encrypted == false))
            encrypted = false;

        int? segmentCount = null;
        // Only report an aggregate count when every mounted file was inspected so we don't under-report.
        if (mountedFiles.Count > 0 && mountedFiles.Count <= MaxInspectedFiles && metadata.Count > 0)
        {
            var total = metadata.Values.Where(m => m.SegmentCount.HasValue).Sum(m => m.SegmentCount!.Value);
            if (total > 0) segmentCount = total;
        }

        var releaseDate = mountedFiles
            .Where(x => x.ReleaseDate.HasValue)
            .Select(x => x.ReleaseDate!.Value)
            .OrderBy(x => x)
            .FirstOrDefault();
        long? releaseDateUnix = mountedFiles.Any(x => x.ReleaseDate.HasValue)
            ? releaseDate.ToUnixTimeSeconds()
            : null;

        return (kind, encrypted, segmentCount, releaseDateUnix);
    }

    private static async Task<Guid?> ResolveDownloadableHistoryBlobIdAsync(
        DavDatabaseContext ctx,
        Guid? historyBlobId,
        IReadOnlyList<GetWatchdogEntriesResponse.EntryDto> watchdogAttempts,
        CancellationToken ct,
        Func<Guid, bool>? blobExists)
    {
        var exists = blobExists ?? BlobStore.Exists;
        if (historyBlobId is { } id && exists(id))
        {
            var hasMetadata = await ctx.NzbNames.AsNoTracking()
                .AnyAsync(x => x.Id == id, ct)
                .ConfigureAwait(false);
            if (hasMetadata) return id;
        }

        return watchdogAttempts.FirstOrDefault(a => a.IsWinner && a.NzbBlobId.HasValue)?.NzbBlobId
            ?? watchdogAttempts.LastOrDefault(a => a.NzbBlobId.HasValue)?.NzbBlobId;
    }

    internal static DavItem? SelectPrimaryFile(List<DavItem> mountedFiles)
    {
        if (mountedFiles.Count == 1) return mountedFiles[0];
        if (mountedFiles.Count == 0) return null;

        var videos = mountedFiles.Where(f => FilenameUtil.IsVideoFile(f.Name)).ToList();
        if (videos.Count == 1) return videos[0];
        if (videos.Count > 1)
        {
            var totalVideoBytes = videos.Sum(v => Math.Max(0L, v.FileSize ?? 0L));
            var largest = videos.OrderByDescending(v => v.FileSize ?? 0L).First();
            var largestBytes = Math.Max(0L, largest.FileSize ?? 0L);
            if (largestBytes > 0 && largestBytes * 5 >= totalVideoBytes * 4)
                return largest;
        }
        return null;
    }

    private static List<string> BuildMountPaths(
        ConfigManager configManager,
        string? mountPath,
        List<DavItem> mountedFiles)
    {
        var paths = new List<string>();
        var importStrategy = configManager.GetImportStrategy();
        if (string.Equals(importStrategy, "strm", StringComparison.OrdinalIgnoreCase))
        {
            var strmDir = configManager.GetStrmCompletedDownloadDir().TrimEnd('/');
            if (!string.IsNullOrWhiteSpace(strmDir)
                && !string.IsNullOrEmpty(mountPath)
                && mountPath.StartsWith("/content/", StringComparison.Ordinal))
            {
                var suffix = mountPath["/content".Length..];
                if (mountedFiles.Count == 1 && FilenameUtil.IsVideoFile(mountedFiles[0].Name))
                    paths.Add($"{strmDir}{suffix}.strm");
                else
                    paths.Add($"{strmDir}{suffix}");
            }
            return paths;
        }

        var mountDir = configManager.GetRcloneMountDir().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(mountDir)) return paths;

        if (!string.IsNullOrEmpty(mountPath) && mountPath.StartsWith("/content/", StringComparison.Ordinal))
        {
            paths.Add($"{mountDir}/completed-symlinks{mountPath["/content".Length..]}");
        }
        var primaryFile = SelectPrimaryFile(mountedFiles);
        if (primaryFile is not null)
        {
            paths.Add(DatabaseStoreSymlinkFile.GetTargetPath(primaryFile.Id, mountDir, '/'));
        }
        return paths;
    }

    private static List<GetHistoryItemDetailResponse.MountedFileDto> BuildMountedFileDtos(
        List<DavItem> mountedFiles,
        Dictionary<Guid, FileTechMetadata> fileMetadata,
        ConfigManager configManager)
    {
        string? strmKey = null;
        try { strmKey = configManager.GetStrmKey(); }
        catch { /* strm key not yet initialized */ }
        var mountDir = configManager.GetRcloneMountDir().TrimEnd('/');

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
            var meta = fileMetadata.GetValueOrDefault(file.Id);
            var fullIdPath = string.IsNullOrWhiteSpace(mountDir)
                ? null
                : DatabaseStoreSymlinkFile.GetTargetPath(file.Id, mountDir, '/');
            return new GetHistoryItemDetailResponse.MountedFileDto
            {
                Id = file.Id.ToString(),
                Name = file.Name,
                Path = file.Path,
                SizeBytes = file.FileSize ?? 0,
                SubType = file.SubType.ToString(),
                SegmentCount = meta?.SegmentCount,
                Encrypted = meta?.Encrypted,
                IdPath = fullIdPath,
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
        Guid[] candidateIds,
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
                             || (x.HistoryItemId != null && candidateIds.Contains(x.HistoryItemId.Value))
                             || (x.NzbBlobId != null && candidateIds.Contains(x.NzbBlobId.Value))));
        }

        return ctx.Items.AsNoTracking()
            .Where(x => x.Type == DavItem.ItemType.UsenetFile &&
                        ((x.HistoryItemId != null && candidateIds.Contains(x.HistoryItemId.Value))
                         || (x.NzbBlobId != null && candidateIds.Contains(x.NzbBlobId.Value))));
    }

    private static async Task<GetHistoryItemDetailResponse.HealthSummaryDto?> BuildHealthSummaryAsync(
        DavDatabaseContext ctx,
        ConfigManager configManager,
        List<DavItem> mountedFiles,
        IReadOnlyList<GetWatchdogEntriesResponse.EntryDto> watchdogAttempts,
        int? totalSegments,
        CancellationToken ct)
    {
        if (mountedFiles.Count == 0) return null;

        var fileIds = mountedFiles.Select(x => x.Id).ToArray();
        var importedFileIds = mountedFiles.Where(x => x.HistoryItemId == null).Select(x => x.Id).ToHashSet();
        var latestResults = await HealthCheckQueries.LatestResults(ctx.HealthCheckResults)
            .AsNoTracking()
            .Where(x => fileIds.Contains(x.DavItemId))
            .Select(x => new { x.Id, x.DavItemId, x.Result, x.RepairStatus })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var recentChecks = await ctx.HealthCheckResults.AsNoTracking()
            .Where(x => fileIds.Contains(x.DavItemId))
            .OrderByDescending(x => x.CreatedAt)
            .Take(MaxHealthHistoryEntries)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var unhealthyResults = latestResults.Where(x =>
            x.Result == HealthCheckResult.HealthResult.Unhealthy &&
            x.RepairStatus != HealthCheckResult.RepairAction.Replaced).ToList();
        var unhealthyCount = unhealthyResults.Count;
        var unverifiedCount = latestResults.Count(x =>
            x.Result == HealthCheckResult.HealthResult.Unverified &&
            x.RepairStatus != HealthCheckResult.RepairAction.Replaced);

        var repairableResult = unhealthyResults.FirstOrDefault(x => importedFileIds.Contains(x.DavItemId));
        var arrConfigured = configManager.GetArrConfig().GetInstanceCount() > 0
            && configManager.GetLibraryDir() is not null;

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

        string? scope = null;
        int? checkedArticles = null;
        int? totalArticles = totalSegments is > 0 ? totalSegments : null;
        long? sampledCheckUnix = null;

        var latestCheckDetails = recentChecks.FirstOrDefault()?.Details;
        if (status is "Unhealthy" or "Unverified")
        {
            if (latestCheckDetails is { TotalSegments: > 0 })
            {
                scope = latestCheckDetails.ScanComplete ? "full" : "partial";
                checkedArticles = latestCheckDetails.CheckedSegments;
                totalArticles ??= latestCheckDetails.TotalSegments;
            }
        }
        else if (status == "Healthy")
        {
            scope = "full";
            totalArticles ??= latestCheckDetails is { TotalSegments: > 0 } ? latestCheckDetails.TotalSegments : null;
            checkedArticles = totalArticles ?? (latestCheckDetails is { CheckedSegments: > 0 } ? latestCheckDetails.CheckedSegments : null);
        }
        else
        {
            // No background/full health check yet — reflect a passed import-time sampled check
            // instead of claiming the item is completely unchecked.
            var importAttempt = watchdogAttempts
                .FirstOrDefault(a => (a.IsWinner || a.Outcome == WatchdogEntry.Outcome.QueueCompleted)
                                     && a.HealthStats is { FoundArticles: > 0, MissingArticles: 0 });
            if (importAttempt?.HealthStats is { FoundArticles: { } found } importHealth)
            {
                status = "Healthy";
                checkedArticles = found;
                totalArticles ??= importHealth.TotalArticles > 0 ? importHealth.TotalArticles : null;
                scope = totalSegments is > 0 && found >= totalSegments.Value ? "full" : "sampled";
                if (importAttempt.AttemptedAtUnix > 0)
                    sampledCheckUnix = importAttempt.AttemptedAtUnix;
            }
        }

        var historyDtos = recentChecks.Select(entry =>
        {
            var details = entry.Details;
            return new GetHistoryItemDetailResponse.HealthHistoryEntryDto
            {
                Id = entry.Id.ToString(),
                CreatedAtUnix = entry.CreatedAt.ToUnixTimeSeconds(),
                Result = entry.Result.ToString(),
                RepairStatus = entry.RepairStatus.ToString(),
                Message = string.IsNullOrWhiteSpace(entry.Message) ? null : entry.Message,
                DurationMs = details?.DurationMs > 0 ? details.DurationMs : null,
                CheckedSegments = details?.TotalSegments > 0 ? details.CheckedSegments : null,
                TotalSegments = details?.TotalSegments > 0 ? details.TotalSegments : null,
                Manual = details?.Manual ?? false,
            };
        }).ToList();

        return new GetHistoryItemDetailResponse.HealthSummaryDto
        {
            Status = status,
            Scope = scope,
            CheckedArticles = checkedArticles,
            TotalArticles = totalArticles,
            LastCheckUnix = hasLastCheck ? lastCheck.ToUnixTimeSeconds() : sampledCheckUnix,
            NextCheckUnix = hasNextCheck ? nextCheck.ToUnixTimeSeconds() : null,
            UnhealthyFileCount = unhealthyCount,
            RecheckItemIds = fileIds.Select(x => x.ToString()).ToList(),
            RepairResultId = repairableResult?.Id.ToString(),
            CanRepairViaArr = repairableResult is not null && arrConfigured,
            History = historyDtos,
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
        Guid[] candidateHistoryIds,
        List<DavItem> mountedFiles,
        CancellationToken ct)
    {
        try
        {
            var fileIds = mountedFiles.Select(x => x.Id).ToArray();
            await using var metrics = new MetricsDbContext();
            var sessions = await metrics.ReadSessions.AsNoTracking()
                .Where(x => (x.HistoryItemId != null && candidateHistoryIds.Contains(x.HistoryItemId.Value))
                            || (x.DavItemId != null && fileIds.Contains(x.DavItemId.Value)))
                .OrderByDescending(x => x.EndedAt)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return BuildReadsSummary(sessions);
        }
        catch
        {
            return null;
        }
    }

    internal static GetHistoryItemDetailResponse.ReadsSummaryDto BuildReadsSummary(IReadOnlyList<ReadSession> sessions)
    {
        if (sessions.Count == 0)
        {
            return new GetHistoryItemDetailResponse.ReadsSummaryDto
            {
                Count = 0,
                LastReadAtUnix = null,
                TotalBytesServed = 0,
                LastClient = null,
                MedianFirstByteMs = null,
                Recent = [],
            };
        }

        var latest = sessions[0];
        var lastClient = FormatReadSource(latest);
        var firstBytes = sessions
            .Where(x => x.FirstByteMs.HasValue && x.FirstByteMs.Value >= 0)
            .Select(x => x.FirstByteMs!.Value)
            .OrderBy(x => x)
            .ToList();
        int? medianFirstByteMs = null;
        if (firstBytes.Count > 0)
        {
            var mid = firstBytes.Count / 2;
            medianFirstByteMs = firstBytes.Count % 2 == 1
                ? firstBytes[mid]
                : (int)Math.Round((firstBytes[mid - 1] + firstBytes[mid]) / 2.0);
        }

        var recent = sessions.Take(MaxRecentReads).Select(s => new GetHistoryItemDetailResponse.ReadSessionEntryDto
        {
            Id = s.Id.ToString(),
            EndedAtUnix = s.EndedAt > 0 ? s.EndedAt / 1000 : (s.StartedAt > 0 ? s.StartedAt / 1000 : 0),
            Source = FormatReadSource(s),
            BytesServed = s.BytesServed,
            FirstByteMs = s.FirstByteMs,
            DurationMs = s.DurationMs,
            EndReason = s.EndReason.ToString().ToLowerInvariant(),
        }).ToList();

        return new GetHistoryItemDetailResponse.ReadsSummaryDto
        {
            Count = sessions.Count,
            LastReadAtUnix = latest.EndedAt > 0 ? latest.EndedAt / 1000 : null,
            TotalBytesServed = sessions.Sum(x => x.BytesServed),
            LastClient = lastClient,
            MedianFirstByteMs = medianFirstByteMs,
            Recent = recent,
        };
    }

    internal static string FormatReadSource(ReadSession session)
    {
        if (!string.IsNullOrWhiteSpace(session.PlexPlayer))
            return session.PlexPlayer.Trim();
        if (!string.IsNullOrWhiteSpace(session.PlexProduct))
            return session.PlexProduct.Trim();
        if (!string.IsNullOrWhiteSpace(session.PlexPurpose))
            return $"Plex · {session.PlexPurpose.Trim().Replace('-', ' ')}";
        if (string.IsNullOrWhiteSpace(session.ClientUserAgent))
            return "WebDAV";
        var ua = session.ClientUserAgent.Trim();
        if (ua.Contains("rclone", StringComparison.OrdinalIgnoreCase))
            return "WebDAV";
        var slash = ua.IndexOf('/');
        var token = slash > 0 ? ua[..slash].Trim() : ua;
        if (token.Length is > 0 and <= 24)
            return token;
        return "WebDAV";
    }
}
