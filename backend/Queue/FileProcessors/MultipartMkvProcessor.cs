using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Queue.FileProcessors;

public class MultipartMkvProcessor : BaseProcessor
{
    private static readonly Regex MultiVolumeMkvRegex = new(
        @"^(?<base>.+\.mkv)\.(?<part>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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

    internal static bool TryIdentifySingleContiguousMultipartMkv(
        IReadOnlyList<NzbFile> files,
        HashSet<string> blocklistedFiles,
        out HashSet<NzbFile> deferredMiddleVolumes)
    {
        deferredMiddleVolumes = [];
        if (files.Count < 3) return false;

        var parsed = new List<(NzbFile File, string BaseName, int PartNumber)>();
        foreach (var file in files)
        {
            if (file.Segments.Count == 0) continue;
            var name = file.GetSubjectFileName();
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (Par2.IsRecoveryVolumeFileName(name) ||
                name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
                continue;
            if (BlocklistedFilePostProcessor.MatchesAnyPattern(name, blocklistedFiles))
                continue;
            if (ObfuscationUtil.IsProbablyObfuscated(name))
                return false;

            var match = MultiVolumeMkvRegex.Match(name);
            if (match.Success)
            {
                if (!int.TryParse(match.Groups["part"].Value, out var part) || part < 1)
                    return false;
                parsed.Add((file, match.Groups["base"].Value, part));
            }
            else if (FilenameUtil.IsMultipartMkv(name))
            {
                return false;
            }
        }

        if (parsed.Count < 3) return false;

        var firstBase = parsed[0].BaseName;
        foreach (var item in parsed)
        {
            if (!string.Equals(item.BaseName, firstBase, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var ordered = parsed.OrderBy(x => x.PartNumber).ToList();
        if (ordered[0].PartNumber != 1) return false;
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].PartNumber != ordered[i - 1].PartNumber + 1)
                return false;
        }

        deferredMiddleVolumes = ordered
            .Skip(1)
            .Take(ordered.Count - 2)
            .Select(x => x.File)
            .ToHashSet();
        return true;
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
