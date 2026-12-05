using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Database;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// Background service that processes the NZB blob cleanup queue.
/// An NZB blob is only deleted once it is no longer referenced by any
/// QueueItem, HistoryItem, or DavItem.
/// </summary>
public class NzbBlobCleanupService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var dbContext = new DavDatabaseContext();
                if (!await ProcessNextAsync(dbContext, stoppingToken).ConfigureAwait(false))
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
                    continue;
                }

                // Continue immediately to next iteration to process more items
            }
            catch (OperationCanceledException) when (SigtermUtil.IsSigtermTriggered())
            {
                // OperationCanceledException is expected on sigterm
                return;
            }
            catch (Exception e)
            {
                Log.Error(e, $"Error processing NZB blob cleanup queue: {e.Message}");

                // Wait 10 seconds before continuing on exception
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<bool> ProcessNextAsync(
        DavDatabaseContext dbContext, CancellationToken ct, Action<Guid>? deleteBlob = null)
    {
        // Get the first item from the queue
        var cleanupItem = await dbContext.NzbBlobCleanupItems
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (cleanupItem == null) return false;

        var blobId = cleanupItem.Id;

        // Use a serializable (BEGIN IMMEDIATE) transaction so that the reference checks
        // and the removal of the cleanup item are atomic.
        await using var tx = await dbContext.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, ct)
            .ConfigureAwait(false);

        // Only delete the blob if it is no longer referenced anywhere.
        // QueueItem.Id IS the NZB blob ID (the blob is stored at that GUID).
        var isReferencedByQueue = await dbContext.QueueItems
            .AnyAsync(x => x.Id == blobId, ct)
            .ConfigureAwait(false);

        var isReferencedByHistory = await dbContext.HistoryItems
            .AnyAsync(x => x.NzbBlobId == blobId, ct)
            .ConfigureAwait(false);

        var isReferencedByDavItems = await dbContext.Items
            .AnyAsync(x => x.NzbBlobId == blobId, ct)
            .ConfigureAwait(false);

        var isReferencedByActiveRecovery = await dbContext.HealthRecoveries
            .AnyAsync(x => x.SourceNzbId == blobId && x.State != "Replaced", ct)
            .ConfigureAwait(false);

        if (!isReferencedByQueue && !isReferencedByHistory && !isReferencedByDavItems && !isReferencedByActiveRecovery)
        {
            // Delete the blob before SaveChangesAsync so that if SaveChangesAsync
            // fails, the cleanup item remains in the DB and the service retries.
            // On retry, BlobStore.Delete succeeds even if the file is already gone.
            (deleteBlob ?? BlobStore.Delete)(blobId);

            var nzbName = await dbContext.NzbNames.FindAsync([blobId], ct).ConfigureAwait(false);
            if (nzbName != null)
                dbContext.NzbNames.Remove(nzbName);
        }

        // Remove the cleanup queue item and commit.
        dbContext.NzbBlobCleanupItems.Remove(cleanupItem);
        await dbContext.SaveChangesAsync(ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }
}
