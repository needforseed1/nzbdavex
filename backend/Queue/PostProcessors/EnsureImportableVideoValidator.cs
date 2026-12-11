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
        return dbClient.Ctx.ChangeTracker.Entries<DavItem>()
            .Where(x => x.State == EntityState.Added)
            .Select(x => x.Entity)
            .Where(x => x.Type != DavItem.ItemType.Directory)
            .Any(x => FilenameUtil.IsVideoFile(x.Name));
    }
}