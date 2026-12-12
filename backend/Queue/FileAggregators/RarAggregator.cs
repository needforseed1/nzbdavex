using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Queue.NestedRarExpansion;
using NzbWebDAV.Utils;
using NzbWebDAV.Services;

namespace NzbWebDAV.Queue.FileAggregators;

public class RarAggregator(DavDatabaseClient dbClient, DavItem mountDirectory, bool checkedFullHealth,
    int healthRecheckIntervalDays = 7, bool? allowCompleteLazyMap = null) : BaseAggregator
{
    protected override DavDatabaseClient DBClient => dbClient;
    protected override DavItem MountDirectory => mountDirectory;

    public override void UpdateDatabase(List<BaseProcessor.Result> processorResults)
    {
        var segments = processorResults
            .OfType<RarProcessor.Result>()
            .SelectMany(x => x.StoredFileSegments)
            .ToList();
        var archiveFiles = segments
            .GroupBy(RarProcessor.ArchiveIdentitySelector(segments), StringComparer.OrdinalIgnoreCase)
            .SelectMany(archive => archive.GroupBy(s => (
                s.PathWithinArchive,
                // Complete entries are independent even if obfuscated archives
                // have the same member path. Only continuations are joined.
                Single: s.IsSplitBefore || s.IsSplitAfter ? null : s)))
            .Select(group => RarProcessor.AssembleMember(group.ToList()))
            .ToList();

        var nestedFiles = processorResults
            .OfType<NestedRarResult>()
            .SelectMany(x => x.Files)
            .ToList();

        var totalEagerFiles = archiveFiles.Count + nestedFiles.Count;
        ProcessArchive(archiveFiles, totalEagerFiles);
        ProcessNestedFiles(nestedFiles, totalEagerFiles);

        foreach (var lazy in processorResults.OfType<LazyRarProcessor.Result>())
            ProcessLazyArchive(lazy);
    }

    private void ProcessLazyArchive(LazyRarProcessor.Result result)
    {
        var pathInArchive = result.PathInArchive;
        var parentDirectory = EnsureParentDirectory(pathInArchive);
        var name = Path.GetFileName(pathInArchive);

        // Mirror the eager path's obfuscation rename: when the archive
        // contains a single obfuscated file, name it after the mount folder.
        if (ObfuscationUtil.IsProbablyObfuscated(name))
            name = mountDirectory.Name + Path.GetExtension(name);

        var completeParts = result.UniformCompleteFileParts
            ?? ((allowCompleteLazyMap ?? checkedFullHealth) ? result.CompleteFileParts : null);
        var davMultipartFile = new DavMultipartFile
        {
            Id = Guid.NewGuid(),
            Metadata = new DavMultipartFile.Meta
            {
                AesParams = result.AesParams,
                FileParts = completeParts ?? [result.FirstPart],
                IsLazy = completeParts is null,
                PathInArchive = pathInArchive,
                ArchivePassword = result.Password,
                ExpectedRarFileSize = result.TotalFileSize,
                RarHeaderIdentity = result.FirstHeaderFingerprint?.Identity,
                PendingParts = completeParts is null ? result.PendingParts : [],
            }
        };

        if (completeParts is null && result.PrefetchedPrefixes is { } prefixes)
            DeferredRarPrefixWarmup.Publish(davMultipartFile.Id, prefixes);

        var davItem = DavItem.New(
            id: Guid.NewGuid(),
            parent: parentDirectory,
            name: name,
            fileSize: result.TotalFileSize,
            type: DavItem.ItemType.UsenetFile,
            subType: DavItem.ItemSubType.MultipartFile,
            releaseDate: result.ReleaseDate,
            lastHealthCheck: checkedFullHealth ? DateTimeOffset.UtcNow : null,
            historyItemId: MountDirectory.HistoryItemId,
            fileBlobId: davMultipartFile.Id,
            nzbBlobId: MountDirectory.HistoryItemId,
            healthRecheckIntervalDays: healthRecheckIntervalDays
        );

        dbClient.Ctx.Items.Add(davItem);
        dbClient.Ctx.BlobMultipartFiles.Add(davMultipartFile);

        foreach (var leading in result.LeadingFiles)
        {
            var leadingParent = EnsureParentDirectory(leading.PathInArchive);
            var leadingName = Path.GetFileName(leading.PathInArchive);
            var leadingBlob = new DavMultipartFile
            {
                Id = Guid.NewGuid(),
                Metadata = new DavMultipartFile.Meta
                {
                    AesParams = leading.AesParams,
                    FileParts = [leading.Part],
                }
            };
            var leadingItem = DavItem.New(
                id: Guid.NewGuid(),
                parent: leadingParent,
                name: leadingName,
                fileSize: leading.TotalFileSize,
                type: DavItem.ItemType.UsenetFile,
                subType: DavItem.ItemSubType.MultipartFile,
                releaseDate: result.ReleaseDate,
                lastHealthCheck: checkedFullHealth ? DateTimeOffset.UtcNow : null,
                historyItemId: MountDirectory.HistoryItemId,
                fileBlobId: leadingBlob.Id,
                nzbBlobId: MountDirectory.HistoryItemId,
                healthRecheckIntervalDays: healthRecheckIntervalDays
            );
            dbClient.Ctx.Items.Add(leadingItem);
            dbClient.Ctx.BlobMultipartFiles.Add(leadingBlob);
        }
    }

    private void ProcessNestedFiles(List<NestedRarFile> nestedFiles, int totalEagerFiles)
    {
        foreach (var nestedFile in nestedFiles)
        {
            var pathWithinArchive = nestedFile.PathWithinArchive;
            var parentDirectory = EnsureParentDirectory(pathWithinArchive);
            var name = Path.GetFileName(pathWithinArchive);

            if (totalEagerFiles == 1 && ObfuscationUtil.IsProbablyObfuscated(name))
                name = mountDirectory.Name + Path.GetExtension(name);

            var davMultipartFile = new DavMultipartFile
            {
                Id = Guid.NewGuid(),
                Metadata = new DavMultipartFile.Meta
                {
                    AesParams = null,
                    FileParts = nestedFile.FileParts,
                    PathInArchive = pathWithinArchive,
                }
            };

            var davItem = DavItem.New(
                id: Guid.NewGuid(),
                parent: parentDirectory,
                name: name,
                fileSize: nestedFile.FileSize,
                type: DavItem.ItemType.UsenetFile,
                subType: DavItem.ItemSubType.MultipartFile,
                releaseDate: nestedFile.ReleaseDate,
                lastHealthCheck: checkedFullHealth ? DateTimeOffset.UtcNow : null,
                historyItemId: MountDirectory.HistoryItemId,
                fileBlobId: davMultipartFile.Id,
                nzbBlobId: MountDirectory.HistoryItemId,
                healthRecheckIntervalDays: healthRecheckIntervalDays
            );

            dbClient.Ctx.Items.Add(davItem);
            dbClient.Ctx.BlobMultipartFiles.Add(davMultipartFile);
        }
    }

    private void ProcessArchive(List<RarProcessor.StoredFileSegment[]> archiveFiles, int totalEagerFiles)
    {
        foreach (var fileParts in archiveFiles)
        {
            var pathWithinArchive = fileParts[0].PathWithinArchive;
            var aesParams = fileParts[0].AesParams;
            var fileSize = fileParts[0].FileUncompressedSize;
            var parentDirectory = EnsureParentDirectory(pathWithinArchive);
            var name = Path.GetFileName(pathWithinArchive);

            // If there is only one file in the archive and the file-name is obfuscated,
            // then rename the file to the same name as the containing mount directory.
            if (totalEagerFiles == 1 && ObfuscationUtil.IsProbablyObfuscated(name))
                name = mountDirectory.Name + Path.GetExtension(name);

            var davMultipartFile = new DavMultipartFile()
            {
                Id = Guid.NewGuid(),
                Metadata = new DavMultipartFile.Meta()
                {
                    AesParams = aesParams,
                    FileParts = fileParts.Select(x => new DavMultipartFile.FilePart()
                    {
                        SegmentIds = x.NzbFile.GetSegmentIds(),
                        SegmentIdByteRange = LongRange.FromStartAndSize(0, x.PartSize),
                        FilePartByteRange = x.ByteRangeWithinPart
                    }).ToArray(),
                }
            };

            var davItem = DavItem.New(
                id: Guid.NewGuid(),
                parent: parentDirectory,
                name: name,
                fileSize: fileSize,
                type: DavItem.ItemType.UsenetFile,
                subType: DavItem.ItemSubType.MultipartFile,
                releaseDate: fileParts.First().ReleaseDate,
                lastHealthCheck: checkedFullHealth ? DateTimeOffset.UtcNow : null,
                historyItemId: MountDirectory.HistoryItemId,
                fileBlobId: davMultipartFile.Id,
                nzbBlobId: MountDirectory.HistoryItemId,
                healthRecheckIntervalDays: healthRecheckIntervalDays
            );

            dbClient.Ctx.Items.Add(davItem);
            dbClient.Ctx.BlobMultipartFiles.Add(davMultipartFile);
        }
    }
}
