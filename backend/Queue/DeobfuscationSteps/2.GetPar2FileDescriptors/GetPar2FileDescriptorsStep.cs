using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;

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
        var descriptors = new List<FileDesc>();
        var seenPackets = new HashSet<Guid>();
        var scannedSets = new HashSet<Guid>();
        bool? fetchOversized = null;
        // An obfuscated recovery volume can have the same signature as the
        // index and be huge. Scan at most one provider-backed file per set,
        // starting with the smallest. Retained indexes are always cheap.
        var candidates = files
            .Where(file => !file.MissingFirstSegment && Par2.HasPar2MagicBytes(file.First16KB))
            .Where(file => !Par2.IsRecoveryVolumeFileName(file.Header?.FileName ?? ""))
            .OrderBy(file => file.NzbFile.GetTotalYencodedSize());
        foreach (var file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefix = file.IndexBytes ?? file.First16KB!;
            var setId = Par2.GetRecoverySetId(prefix);
            var singleSegmentSize = file.NzbFile.Segments.Count == 1 && file.Header is not null
                ? file.Header.PartOffset + file.Header.PartSize
                : -1L;
            var fitsInPrefix = file.Header?.PartOffset == 0 &&
                               singleSegmentSize > 0 && singleSegmentSize <= prefix.LongLength;
            if (!fitsInPrefix)
            {
                if (!(fetchOversized ??= ShouldFetchOversizedPar2Index(files)) || !scannedSets.Add(setId))
                    continue;
            }

            try
            {
                // A release may have independent PAR2 sets, including multiple
                // complete indexes already available from the first probes.
                var size = singleSegmentSize > 0 ? singleSegmentSize :
                    await usenetClient.GetFileSizeAsync(file.NzbFile, cancellationToken).ConfigureAwait(false);
                await using Stream stream = fitsInPrefix
                    ? new MemoryStream(prefix, 0, (int)size, writable: false)
                    : usenetClient.GetFileStream(file.NzbFile.GetSegmentIds(), size, readAheadBytes: 0);
                if (stream is NzbFileStream providerStream)
                    providerStream.ThrowOnMissingArticle = true;
                await foreach (var descriptor in Par2.ReadFileDescriptions(stream, cancellationToken).ConfigureAwait(false))
                {
                    scannedSets.Add(new Guid(descriptor.Header.RecoverySetID));
                    // The validated packet digest includes the set ID and descriptor.
                    if (seenPackets.Add(new Guid(descriptor.Header.PacketHash)))
                        descriptors.Add(descriptor);
                }
            }
            catch (UsenetArticleNotFoundException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Log.Warning("Optional PAR2 index {Subject} has missing articles. Continuing with available descriptors.",
                    file.NzbFile.Subject);
            }
        }
        return descriptors;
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
