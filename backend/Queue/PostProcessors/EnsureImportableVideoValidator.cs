using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Queue.PostProcessors;

public class EnsureImportableVideoValidator(DavDatabaseClient dbClient, string? failureReason = null)
{
    public void ThrowIfValidationFails()
    {
        if (!IsValid())
        {
            var message = string.IsNullOrWhiteSpace(failureReason)
                ? "No importable videos found."
                : failureReason;
            throw new NoVideoFilesFoundException(message);
        }
    }

    private bool IsValid()
    {
        // Check the staged blobs before they are saved. A filename alone can
        // represent an empty archive entry with no playable bytes.
        var backedFiles = dbClient.Ctx.BlobNzbFiles
            .Where(file => file.SegmentIds.Length > 0)
            .Select(file => file.Id)
            .Concat(dbClient.Ctx.BlobMultipartFiles
                .Where(file => file.Metadata.FileParts.Any(part =>
                    part.SegmentIds.Length > 0 && part.FilePartByteRange.Count > 0))
                .Select(file => file.Id))
            .ToHashSet();

        return dbClient.Ctx.ChangeTracker.Entries<DavItem>()
            .Where(x => x.State == EntityState.Added)
            .Select(x => x.Entity)
            .Where(x => x.Type != DavItem.ItemType.Directory)
            .Any(x => x.FileSize > 0 && x.FileBlobId is { } id &&
                      backedFiles.Contains(id) && FilenameUtil.IsVideoFile(x.Name));
    }
}
