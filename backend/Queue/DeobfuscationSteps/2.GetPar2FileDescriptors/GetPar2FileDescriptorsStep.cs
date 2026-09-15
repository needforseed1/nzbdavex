using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Extensions;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;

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

        // return all file descriptors
        var fileDescriptors = new List<FileDesc>();
        var segments = par2Index.NzbFile.GetSegmentIds();
        var filesize = par2Index.NzbFile.Segments.Count == 1
            ? par2Index.Header!.PartOffset + par2Index.Header!.PartSize
            : await usenetClient.GetFileSizeAsync(par2Index.NzbFile, cancellationToken).ConfigureAwait(false);
        // A fully retained index needs no second article fetch. Partial prefixes
        // cannot prove that all descriptors were seen; keep the complete scan.
        var prefix = par2Index.First16KB;
        await using Stream stream = par2Index.Header?.PartOffset == 0
            && filesize >= 0 && prefix is not null && filesize <= prefix.LongLength
            ? new MemoryStream(prefix, 0, (int)filesize, writable: false)
            : usenetClient.GetFileStream(segments, filesize, readAheadBytes: 0);
        await foreach (var fileDescriptor in Par2.ReadFileDescriptions(stream, cancellationToken).ConfigureAwait(false))
            fileDescriptors.Add(fileDescriptor);
        return fileDescriptors;
    }
}
