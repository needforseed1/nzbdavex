using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Queue.FileProcessors;

public class MultipartMkvProcessor : BaseProcessor
{
    private readonly List<GetFileInfosStep.FileInfo> _fileInfos;
    private readonly INntpClient _usenetClient;
    private readonly CancellationToken _ct;
    private readonly int _maxConcurrentSizeProbes;

    public MultipartMkvProcessor
    (
        List<GetFileInfosStep.FileInfo> fileInfos,
        INntpClient usenetClient,
        CancellationToken ct,
        int maxConcurrentSizeProbes = 1
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrentSizeProbes, 1);
        _fileInfos = fileInfos;
        _usenetClient = usenetClient;
        _ct = ct;
        _maxConcurrentSizeProbes = maxConcurrentSizeProbes;
    }

    public override async Task<BaseProcessor.Result?> ProcessAsync()
    {
        var sortedFileInfos = MultipartVolumeOrder.SortAndValidate(_fileInfos, GetPartNumber);
        // Preserve numerical volume order even when size probes finish out of order.
        // The group owns cancellation and drains in-flight probes before returning.
        var fileParts = await BoundedTaskGroup.RunAsync(
            sortedFileInfos,
            async (fileInfo, token) =>
            {
                var partSize = fileInfo.FileSize ?? await _usenetClient
                    .GetFileSizeAsync(fileInfo.NzbFile, token)
                    .ConfigureAwait(false);

                return new DavMultipartFile.FilePart
                {
                    SegmentIds = fileInfo.NzbFile.GetSegmentIds(),
                    SegmentIdByteRange = LongRange.FromStartAndSize(0, partSize),
                    FilePartByteRange = LongRange.FromStartAndSize(0, partSize),
                };
            },
            _maxConcurrentSizeProbes,
            _ct).ConfigureAwait(false);

        return new Result
        {
            Filename = GetBaseName(sortedFileInfos.First().FileName),
            Parts = fileParts,
            ReleaseDate = sortedFileInfos.First().ReleaseDate,
        };
    }

    private static string GetBaseName(string filename)
    {
        var extensionIndex = filename.LastIndexOf(".mkv", StringComparison.OrdinalIgnoreCase);
        return filename[..(extensionIndex + 4)];
    }

    private static int GetPartNumber(string filename)
    {
        var match = Regex.Match(filename, @"\.mkv\.(\d+)?$", RegexOptions.IgnoreCase);
        return string.IsNullOrEmpty(match.Groups[1].Value) ? -1 : int.Parse(match.Groups[1].Value);
    }

    public new class Result : BaseProcessor.Result
    {
        public required string Filename { get; init; }
        public required List<DavMultipartFile.FilePart> Parts { get; init; } = [];
        public required DateTimeOffset ReleaseDate { get; init; }
    }
}
