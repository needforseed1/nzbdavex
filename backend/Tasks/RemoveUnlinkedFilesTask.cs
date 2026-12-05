using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Tasks;

public enum RemoveUnlinkedFilesMode
{
    ManualDryRun,
    ManualDeleteReviewed,
    // Scans on a schedule and saves a report. Removal always needs a person to
    // review that report: one wrong mount would otherwise delete a library.
    ScheduledScan,
}

public class RemoveUnlinkedFilesTask(
    ConfigManager configManager,
    WebsocketManager websocketManager,
    RemoveUnlinkedFilesMode mode,
    Guid? reviewedRunId = null,
    ActiveReadRegistry? activeReads = null
) : BaseTask
{
    private readonly object _reportLock = new();
    private Task _reportQueue = Task.CompletedTask;
    private bool _snapshotClaimed;

    internal Guid? SnapshotId { get; private set; }
    internal UnlinkedFileCleanup.SnapshotReport? SnapshotReport { get; private set; }
    internal bool Succeeded { get; private set; }
    internal string? ErrorMessage { get; private set; }

    protected override async Task ExecuteInternal()
    {
        try
        {
            switch (mode)
            {
                case RemoveUnlinkedFilesMode.ManualDryRun:
                case RemoveUnlinkedFilesMode.ScheduledScan:
                    await CreateSnapshotAsync().ConfigureAwait(false);
                    break;
                case RemoveUnlinkedFilesMode.ManualDeleteReviewed:
                    await DeleteReviewedSnapshotAsync().ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), mode, null);
            }
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            if (_snapshotClaimed && reviewedRunId.HasValue)
            {
                try
                {
                    await using var dbContext = new DavDatabaseContext();
                    await UnlinkedFileCleanup.CompleteSnapshotAsync(
                        dbContext,
                        reviewedRunId.Value,
                        UnlinkedCleanupRunStatus.Failed,
                        DateTimeOffset.UtcNow,
                        e.Message,
                        CancellationToken).ConfigureAwait(false);
                    SnapshotReport = await UnlinkedFileCleanup.GetSnapshotReportAsync(
                        dbContext, reviewedRunId.Value, CancellationToken).ConfigureAwait(false);
                }
                catch (Exception auditException)
                {
                    Log.Error(auditException, "Failed to record reviewed cleanup run failure.");
                }
            }

            await Report($"Failed: {e.Message}").ConfigureAwait(false);
            Log.Error(e, "Failed to remove unlinked files.");
        }
    }

    private async Task CreateSnapshotAsync()
    {
        var cutoff = DateTime.Now;
        var scan = await ScanLibraryAsync().ConfigureAwait(false);
        if (!await ValidateLinkedFileGuardAsync(scan).ConfigureAwait(false))
        {
            if (mode == RemoveUnlinkedFilesMode.ScheduledScan)
                Log.Warning("Scheduled orphaned-file scan stopped: {Reason}", ErrorMessage);
            return;
        }

        await using var dbContext = new DavDatabaseContext();
        await UnlinkedFileCleanup.StageLinkedIdsAsync(dbContext, scan.UniqueDavItemIds, CancellationToken)
            .ConfigureAwait(false);

        await Report("Searching for unlinked webdav items...").ConfigureAwait(false);
        var count = await UnlinkedFileCleanup.CountAsync(dbContext, cutoff, CancellationToken).ConfigureAwait(false);
        await Report($"Found {count} webdav items to review.").ConfigureAwait(false);

        SnapshotId = Guid.NewGuid();
        SnapshotReport = await UnlinkedFileCleanup.CreateSnapshotAsync(
            dbContext,
            SnapshotId.Value,
            DateTimeOffset.UtcNow,
            cutoff,
            scan.RawLinkCount,
            scan.UniqueDavItemIds.Count,
            CancellationToken,
            UnlinkedFileCleanup.ScanDetails.From(scan)).ConfigureAwait(false);
        Succeeded = true;
        if (mode == RemoveUnlinkedFilesMode.ScheduledScan)
            Log.Information(
                "Scheduled orphaned-file scan found {Candidates} of {Mounted} mounted files without a library link. " +
                "Nothing was removed; review them under Settings > Advanced > Maintenance.",
                SnapshotReport.CandidateCount, SnapshotReport.MountedFileCount);
        await Report($"Done. Captured {SnapshotReport.CandidateCount} reviewed candidates in dry-run {SnapshotId}.")
            .ConfigureAwait(false);
    }

    private async Task DeleteReviewedSnapshotAsync()
    {
        if (!reviewedRunId.HasValue)
        {
            ErrorMessage = "A reviewed dry-run ID is required.";
            await Report($"Aborted: {ErrorMessage}").ConfigureAwait(false);
            return;
        }

        SnapshotId = reviewedRunId;
        await using var dbContext = new DavDatabaseContext();
        var claim = await UnlinkedFileCleanup.ClaimSnapshotAsync(
            dbContext, reviewedRunId.Value, DateTimeOffset.UtcNow, CancellationToken).ConfigureAwait(false);
        if (!claim.Claimed)
        {
            if (claim.Exists)
            {
                SnapshotReport = await UnlinkedFileCleanup.GetSnapshotReportAsync(
                    dbContext, reviewedRunId.Value, CancellationToken).ConfigureAwait(false);
            }
            ErrorMessage = claim.Exists
                ? $"Dry-run {reviewedRunId} cannot be used because its state is {claim.Status}."
                : $"Dry-run {reviewedRunId} does not exist.";
            await Report($"Aborted: {ErrorMessage}").ConfigureAwait(false);
            return;
        }
        _snapshotClaimed = true;

        SnapshotReport = await UnlinkedFileCleanup.GetSnapshotReportAsync(
            dbContext, reviewedRunId.Value, CancellationToken).ConfigureAwait(false);
        await Report($"Revalidating {SnapshotReport!.CandidateCount} reviewed candidates against a fresh library scan...")
            .ConfigureAwait(false);

        var emptyDirectoryCutoff = DateTime.Now.AddMinutes(-5);
        var scan = await ScanLibraryAsync().ConfigureAwait(false);
        if (!await ValidateLinkedFileGuardAsync(scan).ConfigureAwait(false))
        {
            await UnlinkedFileCleanup.CompleteSnapshotAsync(
                dbContext,
                reviewedRunId.Value,
                UnlinkedCleanupRunStatus.Aborted,
                DateTimeOffset.UtcNow,
                ErrorMessage,
                CancellationToken).ConfigureAwait(false);
            SnapshotReport = await UnlinkedFileCleanup.GetSnapshotReportAsync(
                dbContext, reviewedRunId.Value, CancellationToken).ConfigureAwait(false);
            return;
        }

        await UnlinkedFileCleanup.StageLinkedIdsAsync(dbContext, scan.UniqueDavItemIds, CancellationToken)
            .ConfigureAwait(false);
        var linkedIds = scan.UniqueDavItemIds.ToHashSet();
        var activeReadIds = activeReads?.GetRecentlyReadIds(StreamedDamageRemovalService.RecentReadGrace);
        var processedAt = DateTimeOffset.UtcNow;
        var deleted = await UnlinkedFileCleanup.DeleteSnapshotCandidatesAsync(
            dbContext, reviewedRunId.Value, linkedIds, processedAt, CancellationToken, activeReadIds)
            .ConfigureAwait(false);

        if (deleted.Count > 0)
        {
            _ = DavDatabaseContext.RcloneVfsForget(deleted.Select(x => new DavItem
            {
                Id = x.Id,
                Type = (DavItem.ItemType)x.Type,
                Path = x.Path
            }).ToList());
        }

        await RemoveEmptyDirectoriesAsync(emptyDirectoryCutoff).ConfigureAwait(false);
        await UnlinkedFileCleanup.CompleteSnapshotAsync(
            dbContext,
            reviewedRunId.Value,
            UnlinkedCleanupRunStatus.Consumed,
            DateTimeOffset.UtcNow,
            "Reviewed candidates processed with current-state safety checks.",
            CancellationToken).ConfigureAwait(false);
        SnapshotReport = await UnlinkedFileCleanup.GetSnapshotReportAsync(
            dbContext, reviewedRunId.Value, CancellationToken).ConfigureAwait(false);
        Succeeded = true;
        await Report($"Done. Deleted {SnapshotReport!.DeletedCount} reviewed files; " +
                     $"skipped {SnapshotReport.SkippedCount} because their state changed.").ConfigureAwait(false);
    }

    private async Task<LibraryLinkScanner.ScanResult> ScanLibraryAsync()
    {
        await Report("Scanning all linked files...").ConfigureAwait(false);
        using var debounce = DebounceUtil.CreateCancellableDebounce(TimeSpan.FromMilliseconds(500));
        var scan = await LibraryLinkScanner.ScanAsync(
            configManager,
            count => debounce.Invoke(() => _ = Report($"Scanning all linked files...\nFound {count}...")),
            CancellationToken).ConfigureAwait(false);
        debounce.CancelPending();
        if (!scan.IsComplete)
            throw new IOException($"Library link discovery failed: {scan.ErrorMessage}");

        await Report($"Scanning all linked files...\nFound {scan.RawLinkCount} links " +
                     $"to {scan.UniqueDavItemIds.Count} unique files.").ConfigureAwait(false);
        return scan;
    }

    internal static string? ValidateScanForCleanup(LibraryLinkScanner.ScanResult scan)
    {
        if (HealthCheckLinkFilter.Distrust(scan) is { } doubt)
            return $"The library link scan cannot be trusted ({doubt}). " +
                   "The operation was cancelled to prevent accidental bulk deletion.";
        if (scan.UniqueDavItemIds.Count < 5)
            return "There are fewer than five unique linked files in the library. " +
                   "The operation was cancelled to prevent accidental bulk deletion.";
        return null;
    }

    private async Task<bool> ValidateLinkedFileGuardAsync(LibraryLinkScanner.ScanResult scan)
    {
        if (ValidateScanForCleanup(scan) is not { } error) return true;
        ErrorMessage = error;
        await Report($"Aborted: {ErrorMessage}").ConfigureAwait(false);
        return false;
    }

    private async Task RemoveEmptyDirectoriesAsync(DateTime createdBefore)
    {
        await Report("Removing empty directories...").ConfigureAwait(false);
        await using var dbContext = new DavDatabaseContext();
        var removed = 0;
        while (true)
        {
            var emptyDirs = await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(
                dbContext, createdBefore, CancellationToken).ConfigureAwait(false);
            if (emptyDirs.Count == 0) break;
            _ = DavDatabaseContext.RcloneVfsForget(emptyDirs.Select(x => new DavItem
            {
                Id = x.Id,
                Type = (DavItem.ItemType)x.Type,
                Path = x.Path
            }).ToList());
            removed += emptyDirs.Count;
            await Report($"Removing empty directories...\nRemoved {removed}...").ConfigureAwait(false);
        }
    }

    private Task Report(string message)
    {
        var prefix = mode switch
        {
            RemoveUnlinkedFilesMode.ManualDryRun => "Dry Run - ",
            RemoveUnlinkedFilesMode.ScheduledScan => "Scheduled Scan - ",
            _ => string.Empty,
        };
        lock (_reportLock)
        {
            var previous = _reportQueue;
            _reportQueue = SendAfter(previous, $"{prefix}{message}");
            return _reportQueue;
        }
    }

    private async Task SendAfter(Task previous, string message)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // A failed progress update must not prevent later terminal state delivery.
        }

        await websocketManager.SendMessage(WebsocketTopic.CleanupTaskProgress, message).ConfigureAwait(false);
    }
}
