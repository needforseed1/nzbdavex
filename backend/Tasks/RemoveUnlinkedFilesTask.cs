using System.Collections.Concurrent;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Tasks;

public class RemoveUnlinkedFilesTask(
    ConfigManager configManager,
    WebsocketManager websocketManager,
    bool isDryRun
) : BaseTask
{
    private static ConcurrentQueue<string> _allRemovedPaths = new();
    private readonly object _reportLock = new();
    private Task _reportQueue = Task.CompletedTask;

    protected override async Task ExecuteInternal()
    {
        _allRemovedPaths = new();
        try
        {
            await RemoveUnlinkedFiles().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await Report($"Failed: {e.Message}").ConfigureAwait(false);
            Log.Error(e, "Failed to remove unlinked files.");
        }
    }

    private async Task RemoveUnlinkedFiles()
    {
        // get linked file paths
        await Report("Scanning all linked files...").ConfigureAwait(false);
        var startTime = DateTime.Now;
        var linkedIdCount = await WriteLinkedIdsToTable();
        if (linkedIdCount < 5)
        {
            await Report($"Aborted: " +
                         $"There are less than five unique linked files found in your library. " +
                         $"Cancelling operation to prevent accidental bulk deletion.").ConfigureAwait(false);
            return;
        }

        await Report("Searching for unlinked webdav items...").ConfigureAwait(false);
        var unlinkedItems = await CountUnlinkedItems(startTime);
        await Report($"Found {unlinkedItems} webdav items to remove.").ConfigureAwait(false);

        if (isDryRun)
        {
            await DryRunIdentifyUnlinkedFiles(startTime);
            await Report($"Done. Identified {_allRemovedPaths.Count} unlinked files.").ConfigureAwait(false);
        }
        else
        {
            await RemoveUnlinkedItems(startTime, unlinkedItems);
            await RemoveEmptyDirectories(startTime);
            await Report($"Done. Removed {_allRemovedPaths.Count} unlinked files.").ConfigureAwait(false);
        }
    }

    private async Task<int> WriteLinkedIdsToTable()
    {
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

        await using var dbContext = new DavDatabaseContext();

        await UnlinkedFileCleanup.StageLinkedIdsAsync(dbContext, scan.UniqueDavItemIds, CancellationToken)
            .ConfigureAwait(false);

        return scan.UniqueDavItemIds.Count;
    }

    private async Task<int> CountUnlinkedItems(DateTime createdBefore)
    {
        await using var dbContext = new DavDatabaseContext();
        return await UnlinkedFileCleanup.CountAsync(dbContext, createdBefore, CancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RemoveUnlinkedItems(DateTime createdBefore, int totalCount)
    {
        await Report("Removing unlinked items...").ConfigureAwait(false);
        _allRemovedPaths.Clear();
        await using var dbContext = new DavDatabaseContext();
        var removed = 0;

        while (true)
        {
            var itemsToDelete = await UnlinkedFileCleanup.RemoveFilesAsync(dbContext, createdBefore, CancellationToken)
                .ConfigureAwait(false);
            if (itemsToDelete.Count == 0) break;

            // Trigger rclone vfs/forget for deleted items
            _ = DavDatabaseContext.RcloneVfsForget(itemsToDelete.Select(x => new DavItem
            {
                Id = x.Id,
                Type = (DavItem.ItemType)x.Type,
                Path = x.Path
            }).ToList());

            // Track removed paths
            foreach (var item in itemsToDelete) _allRemovedPaths.Enqueue(item.Path);
            removed += itemsToDelete.Count;

            await Report($"Removing unlinked items...\nRemoved {removed}/{totalCount}...").ConfigureAwait(false);
        }

        await Report($"Removing unlinked items...\nRemoved {removed}/{totalCount}...").ConfigureAwait(false);
    }

    private async Task RemoveEmptyDirectories(DateTime createdBefore)
    {
        await Report($"Removing empty directories...").ConfigureAwait(false);
        await using var dbContext = new DavDatabaseContext();
        var removed = 0;

        while (true)
        {
            var emptyDirs = await UnlinkedFileCleanup.RemoveEmptyDirectoriesAsync(dbContext, createdBefore, CancellationToken)
                .ConfigureAwait(false);
            if (emptyDirs.Count == 0) break;

            // Trigger rclone vfs/forget for deleted directories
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

    private async Task DryRunIdentifyUnlinkedFiles(DateTime createdBefore)
    {
        await using var dbContext = new DavDatabaseContext();
        var unlinkedFiles = await UnlinkedFileCleanup.FindAsync(dbContext, createdBefore, CancellationToken)
            .ConfigureAwait(false);

        _allRemovedPaths = new ConcurrentQueue<string>(unlinkedFiles.Select(x => x.Path));
    }

    private Task Report(string message)
    {
        var dryRun = isDryRun ? "Dry Run - " : string.Empty;
        lock (_reportLock)
        {
            var previous = _reportQueue;
            _reportQueue = SendAfter(previous, $"{dryRun}{message}");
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

    public static string GetAuditReport()
    {
        var paths = _allRemovedPaths.ToArray();
        return paths.Length > 0
            ? string.Join("\n", paths)
            : "This list is Empty.\nYou must first run the task.";
    }
}
