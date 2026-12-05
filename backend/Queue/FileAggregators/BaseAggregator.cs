using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Queue.FileProcessors;

namespace NzbWebDAV.Queue.FileAggregators;

public abstract class BaseAggregator
{
    public abstract void UpdateDatabase(List<BaseProcessor.Result> processorResults);
    protected abstract DavDatabaseClient DBClient { get; }
    protected abstract DavItem MountDirectory { get; }

    private static readonly char[] DirectorySeparators =
    [
        Path.DirectorySeparatorChar,
        Path.AltDirectorySeparatorChar
    ];

    /// <summary>
    /// Ensures that all parent-directories for the given `relativePath` exist.
    /// </summary>
    /// <param name="relativePath">The path at which to place a file, relative to the `MountDirectory`.</param>
    /// <returns>The parentDirectory DavItem</returns>
    protected DavItem EnsureParentDirectory(string relativePath)
    {
        var pathSegments = relativePath
            .Split(DirectorySeparators, StringSplitOptions.RemoveEmptyEntries)
            .ToArray();
        var parentDirectory = MountDirectory;
        var pathKey = "";
        for (var i = 0; i < pathSegments.Length - 1; i++)
        {
            pathKey = Path.Join(pathKey, pathSegments[i]);
            parentDirectory = EnsureDirectory(parentDirectory, pathSegments[i], pathKey);
        }

        return parentDirectory;
    }

    private readonly Dictionary<string, DavItem> _directoryCache = new();

    protected DavItem EnsureDirectory(DavItem parentDirectory, string directoryName, string pathKey)
    {
        if (_directoryCache.TryGetValue(pathKey, out var cachedDirectory)) return cachedDirectory;

        // Reuse directories already staged in this DbContext by another
        // aggregator (e.g. a RAR extracting Subs/en.srt alongside a loose Subs/fr.srt)
        // so we never violate the unique (ParentId, Name) index on SaveChanges.
        var existingStaged = DBClient.Ctx.ChangeTracker.Entries<DavItem>()
            .Select(e => e.Entity)
            .FirstOrDefault(d => d.ParentId == parentDirectory.Id
                                 && d.Type == DavItem.ItemType.Directory
                                 && d.Name == directoryName);
        if (existingStaged is not null)
        {
            _directoryCache.Add(pathKey, existingStaged);
            return existingStaged;
        }

        var directory = DavItem.New(
            id: Guid.NewGuid(),
            parent: parentDirectory,
            name: directoryName,
            fileSize: null,
            type: DavItem.ItemType.Directory,
            subType: DavItem.ItemSubType.Directory,
            releaseDate: null,
            lastHealthCheck: null,
            historyItemId: MountDirectory.HistoryItemId,
            fileBlobId: null
        );
        _directoryCache.Add(pathKey, directory);
        DBClient.Ctx.Items.Add(directory);
        return directory;
    }
}