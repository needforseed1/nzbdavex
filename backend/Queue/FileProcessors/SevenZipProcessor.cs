using System.Buffers.Binary;
using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;
using SharpCompress.Common;

namespace NzbWebDAV.Queue.FileProcessors;

public class SevenZipProcessor : BaseProcessor
{
    private static readonly byte[] SevenZipSignature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];
    private const int SevenZipSignatureHeaderSize = 32;
    private static readonly Regex MultiVolume7zRegex = new(
        @"^(?<base>.+)\.7z\.(?<part>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly List<GetFileInfosStep.FileInfo> _fileInfos;
    private readonly INntpClient _usenetClient;
    private readonly ConfigManager _configManager;
    private readonly string? _archivePassword;
    private readonly CancellationToken _ct;

    public SevenZipProcessor
    (
        List<GetFileInfosStep.FileInfo> fileInfos,
        INntpClient usenetClient,
        ConfigManager configManager,
        string? archivePassword,
        CancellationToken ct
    )
    {
        _fileInfos = fileInfos;
        _usenetClient = usenetClient;
        _configManager = configManager;
        _archivePassword = archivePassword;
        _ct = ct;
    }

    public override async Task<BaseProcessor.Result?> ProcessAsync(IProgress<int> progress)
    {
        try
        {
            var progress95 = progress.Scale(95, 100);
            var (multipartFile, firstPartPrefix, releaseDate) = await GetMultipartFile(progress95).ConfigureAwait(false);
            await using var stream = new MultipartFileStream(multipartFile, _usenetClient, firstPartPrefix);
            var sevenZipEntries = await SevenZipUtil
                .GetSevenZipEntriesAsync(stream, _archivePassword, _ct)
                .ConfigureAwait(false);

            var archiveName = _fileInfos.MinBy(f => GetPartNumber(f.FileName))?.FileName ?? "unknown.7z";
            var uncompressedEntries = new List<SevenZipUtil.SevenZipEntry>(sevenZipEntries.Count);
            var compressedEntries = new List<SevenZipUtil.SevenZipEntry>();
            foreach (var entry in sevenZipEntries)
            {
                if (entry.CompressionType == CompressionType.None)
                    uncompressedEntries.Add(entry);
                else
                    compressedEntries.Add(entry);
            }

            if (compressedEntries.Count > 0)
            {
                var compressedSummary = FormatCompressedEntries(compressedEntries);
                var hasCompressedVideo = compressedEntries.Any(x => FilenameUtil.IsVideoFile(x.PathWithinArchive));
                var hasUncompressedVideo = uncompressedEntries.Any(x => FilenameUtil.IsVideoFile(x.PathWithinArchive));

                if (uncompressedEntries.Count == 0 || (hasCompressedVideo && !hasUncompressedVideo))
                {
                    Log.Warning(
                        "SevenZipProcessor: rejecting 7z archive {Archive}; {CompressedCount}/{TotalCount} entry(s) use unsupported compression ({KeptCount} uncompressed): {CompressedEntries}",
                        archiveName, compressedEntries.Count, sevenZipEntries.Count, uncompressedEntries.Count, compressedSummary);
                    const string message = "Only uncompressed 7z files are supported.";
                    throw new Unsupported7zCompressionMethodException(message);
                }

                Log.Warning(
                    "SevenZipProcessor: skipping {CompressedCount}/{TotalCount} compressed 7z entry(s) in {Archive} and mounting {KeptCount} uncompressed entry(s): {CompressedEntries}",
                    compressedEntries.Count, sevenZipEntries.Count, archiveName, uncompressedEntries.Count, compressedSummary);
            }

            if (uncompressedEntries.Any(x => x.IsEncrypted && x.IsSolid))
            {
                // TODO: Add support for solid 7z archives
                const string message = "Password-protected 7z archives cannot be solid.";
                throw new NonRetryableDownloadException(message);
            }

            if (uncompressedEntries.Any(x => x.IsEncrypted && x.AesParams is null))
            {
                const string message = "Encrypted 7z archive requires a password.";
                throw new NonRetryableDownloadException(message);
            }

            return new Result()
            {
                SevenZipFiles = uncompressedEntries.Select(x => new SevenZipFile()
                {
                    PathWithinArchive = x.PathWithinArchive,
                    DavMultipartFileMeta = GetDavMultipartFileMeta(x, multipartFile),
                    ReleaseDate = releaseDate,
                }).ToList(),
            };
        }
        finally
        {
            progress.Report(100);
        }
    }

    internal static bool TryIdentifySingleContiguous7zArchive(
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

            var match = MultiVolume7zRegex.Match(name);
            if (match.Success)
            {
                if (!int.TryParse(match.Groups["part"].Value, out var part) || part < 1)
                    return false;
                parsed.Add((file, match.Groups["base"].Value, part));
            }
            else if (FilenameUtil.Is7zFile(name))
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

        // Keep vol[0] (.7z.001) for the 32-byte 7z signature header and vol[n-1]
        // for the end header. Resolve missing middle sizes before mapping entries.
        deferredMiddleVolumes = ordered
            .Skip(1)
            .Take(ordered.Count - 2)
            .Select(x => x.File)
            .ToHashSet();
        return true;
    }

    internal static bool TryReadSignatureHeaderTotalSize(
        ReadOnlySpan<byte> prefix,
        out long totalArchiveSize)
    {
        totalArchiveSize = 0;
        if (prefix.Length < SevenZipSignatureHeaderSize) return false;
        if (!prefix[..SevenZipSignature.Length].SequenceEqual(SevenZipSignature)) return false;

        var expectedStartHeaderCrc = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
        var actualStartHeaderCrc = RapidYencSharp.Crc32.Compute(prefix.Slice(12, 20), 0);
        if (actualStartHeaderCrc != expectedStartHeaderCrc) return false;

        var nextHeaderOffset = BinaryPrimitives.ReadUInt64LittleEndian(prefix.Slice(12, 8));
        var nextHeaderSize = BinaryPrimitives.ReadUInt64LittleEndian(prefix.Slice(20, 8));
        if (nextHeaderSize == 0) return false;
        if (nextHeaderOffset > long.MaxValue - SevenZipSignatureHeaderSize) return false;
        var offsetPlusHeader = SevenZipSignatureHeaderSize + (long)nextHeaderOffset;
        if (nextHeaderSize > (ulong)(long.MaxValue - offsetPlusHeader)) return false;

        totalArchiveSize = offsetPlusHeader + (long)nextHeaderSize;
        return true;
    }

    private async Task<(MultipartFile MultipartFile, byte[]? FirstPartPrefix, DateTimeOffset ReleaseDate)> GetMultipartFile(
        IProgress<int> progress)
    {
        // Reject definite gaps/duplicates before spending provider work on sizes.
        var ordered = MultipartVolumeOrder.SortAndValidate(_fileInfos, GetPartNumber);
        // The signature gives the total length only. Different middle volumes can
        // be longer and shorter by the same amount, shifting every range between them.
        var percentage = progress.ToPercentage(ordered.Count);
        var completed = 0;
        var progressLock = new Lock();
        var sizes = await BoundedTaskGroup.RunAsync(
            ordered,
            async (info, token) =>
            {
                var size = info.FileSize ?? await _usenetClient
                    .GetFileSizeAsync(info.NzbFile, token).ConfigureAwait(false);
                lock (progressLock) percentage.Report(++completed);
                return size;
            },
            _configManager.GetMaxQueueConnections(),
            _ct).ConfigureAwait(false);

        var fileParts = new List<MultipartFile.FilePart>(ordered.Count);
        long position = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            var info = ordered[i];
            var size = sizes[i];
            if (size <= 0)
                throw new NonRetryableDownloadException($"Invalid 7z volume size for '{info.FileName}'.");
            var end = checked(position + size);
            fileParts.Add(new MultipartFile.FilePart
            {
                NzbFile = info.NzbFile,
                ByteRange = new LongRange(position, end),
            });
            position = end;
        }

        if (TryReadSignatureHeaderTotalSize(ordered[0].First16KB, out var expectedSize) && position < expectedSize)
            throw new NonRetryableDownloadException($"Incomplete 7z archive '{ordered[0].FileName}'.");

        return (
            new MultipartFile { FileParts = fileParts },
            ordered[0].First16KB,
            ordered[0].ReleaseDate);
    }

    private static string FormatCompressedEntries(List<SevenZipUtil.SevenZipEntry> compressedEntries)
    {
        const int maxLogged = 5;
        var summary = string.Join(
            ", ",
            compressedEntries
                .Take(maxLogged)
                .Select(x => $"{x.PathWithinArchive} ({x.CompressionMethod}, {x.Size}B)"));
        return compressedEntries.Count > maxLogged
            ? $"{summary}, +{compressedEntries.Count - maxLogged} more"
            : summary;
    }

    private static int GetPartNumber(string filename)
    {
        var match = Regex.Match(filename, @"\.7z(\.(\d+))?$", RegexOptions.IgnoreCase);
        if (string.IsNullOrEmpty(match.Groups[2].Value)) return -1;
        if (!int.TryParse(match.Groups[2].Value, out var partNum))
            throw new NonRetryableDownloadException($"Invalid 7z volume number in '{filename}'.");
        return partNum;
    }

    private DavMultipartFile.Meta GetDavMultipartFileMeta
    (
        SevenZipUtil.SevenZipEntry sevenZipEntry,
        MultipartFile multipartFile
    )
    {
        if (sevenZipEntry.ByteRangeWithinArchive.Count == 0)
        {
            return new DavMultipartFile.Meta()
            {
                AesParams = null,
                FileParts = [],
            };
        }
        var (startIndexInclusive, startIndexByteRange) = InterpolationSearch.Find(
            sevenZipEntry.ByteRangeWithinArchive.StartInclusive,
            new LongRange(0, multipartFile.FileParts.Count),
            new LongRange(0, multipartFile.FileSize),
            guess => multipartFile.FileParts[guess].ByteRange
        );

        var (endIndexInclusive, endIndexByteRange) = InterpolationSearch.Find(
            sevenZipEntry.ByteRangeWithinArchive.EndExclusive - 1,
            new LongRange(0, multipartFile.FileParts.Count),
            new LongRange(0, multipartFile.FileSize),
            guess => multipartFile.FileParts[guess].ByteRange
        );

        var endIndexExclusive = endIndexInclusive + 1;
        var indexCount = endIndexExclusive - startIndexInclusive;
        var fileParts = Enumerable
            .Range(startIndexInclusive, indexCount)
            .Select(index =>
            {
                var partStartInclusive = index == startIndexInclusive
                    ? sevenZipEntry.ByteRangeWithinArchive.StartInclusive - startIndexByteRange.StartInclusive
                    : 0;
                var partEndExclusive = index == endIndexInclusive
                    ? sevenZipEntry.ByteRangeWithinArchive.EndExclusive - endIndexByteRange.StartInclusive
                    : multipartFile.FileParts[index].PartSize;
                var partByteCount = partEndExclusive - partStartInclusive;

                return new DavMultipartFile.FilePart()
                {
                    SegmentIds = multipartFile.FileParts[index].NzbFile.GetSegmentIds(),
                    SegmentIdByteRange = LongRange.FromStartAndSize(0, multipartFile.FileParts[index].PartSize),
                    FilePartByteRange = LongRange.FromStartAndSize(partStartInclusive, partByteCount),
                };
            })
            .ToArray();

        return new DavMultipartFile.Meta()
        {
            AesParams = sevenZipEntry.AesParams,
            FileParts = fileParts,
        };
    }

    public new class Result : BaseProcessor.Result
    {
        public required List<SevenZipFile> SevenZipFiles { get; init; }
    }

    public class SevenZipFile
    {
        public required string PathWithinArchive { get; init; }
        public required DavMultipartFile.Meta DavMultipartFileMeta { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }
    }
}
