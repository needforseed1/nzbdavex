using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Extensions;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Queue.DeobfuscationSteps._2.GetPar2FileDescriptors;

public static class GetPar2FileDescriptorsStep
{
    public static async Task<List<FileDesc>> GetPar2FileDescriptors
    (
        List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> files,
        INntpClient usenetClient,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        // find the par2 index file
        var par2Index = files
            .Where(x => !x.MissingFirstSegment)
            .Where(x => Par2.HasPar2MagicBytes(x.First16KB!))
            .MinBy(x => x.NzbFile.Segments.Count);
        if (par2Index is null) return [];

        // If the PAR2 index fits inside the already-fetched 16KB prefix, parsing it
        // costs zero extra NNTP round-trips. Only check whether a multi-segment or
        // oversized PAR2 download is actually needed before issuing network calls.
        var prefix = par2Index.First16KB;
        var singleSegmentSize = par2Index.NzbFile.Segments.Count == 1 && par2Index.Header is not null
            ? par2Index.Header.PartOffset + par2Index.Header.PartSize
            : -1L;
        var fitsInPrefix = par2Index.Header?.PartOffset == 0
            && singleSegmentSize >= 0
            && prefix is not null
            && singleSegmentSize <= prefix.LongLength;

        if (!fitsInPrefix && !ShouldFetchOversizedPar2Index(files))
            return [];

        // return all file descriptors
        var fileDescriptors = new List<FileDesc>();
        var segments = par2Index.NzbFile.GetSegmentIds();
        var filesize = par2Index.NzbFile.Segments.Count == 1
            ? singleSegmentSize
            : await usenetClient.GetFileSizeAsync(par2Index.NzbFile, cancellationToken).ConfigureAwait(false);
        // A fully retained index needs no second article fetch. Partial prefixes
        // cannot prove that all descriptors were seen; keep the complete scan.
        await using Stream stream = fitsInPrefix
            ? new MemoryStream(prefix!, 0, (int)filesize, writable: false)
            : usenetClient.GetFileStream(segments, filesize, readAheadBytes: 0);
        await foreach (var fileDescriptor in Par2.ReadFileDescriptions(stream, cancellationToken).ConfigureAwait(false))
            fileDescriptors.Add(fileDescriptor);
        return fileDescriptors;
    }

    internal static bool ShouldFetchOversizedPar2Index(
        IReadOnlyList<FetchFirstSegmentsStep.NzbFileWithFirstSegment> files)
    {
        var nonPar2Count = 0;
        var unsizedMultiSegmentMediaCount = 0;
        foreach (var file in files)
        {
            if (!file.MissingFirstSegment && file.First16KB is not null && Par2.HasPar2MagicBytes(file.First16KB))
                continue;
            var subjectName = file.NzbFile.GetSubjectFileName();
            if (Par2.IsRecoveryVolumeFileName(subjectName) ||
                subjectName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
                continue;

            nonPar2Count++;

            if (file.DeferredRarVolume || file.HasRar4Magic() || file.HasRar5Magic())
                return true;

            if (file.MissingFirstSegment)
                continue;

            if (string.IsNullOrWhiteSpace(subjectName) || ObfuscationUtil.IsProbablyObfuscated(subjectName))
                return true;

            if (file.NzbFile.Segments.Count > 1 &&
                file.KnownFileSize is null &&
                FilenameUtil.IsImportantFileType(subjectName))
            {
                unsizedMultiSegmentMediaCount++;
                if (unsizedMultiSegmentMediaCount >= 2)
                    return true;
            }
        }

        // If a caller passed only PAR2 files, honor the explicit PAR2 parse request.
        return nonPar2Count == 0;
    }
}
