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
        // for the end header + uniform total-size proof; defer middle vol[1..n-2].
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
        var fileInfos = await PopulateMissingFileSizes(ordered, progress).ConfigureAwait(false);
        var sortedFileInfos = fileInfos.OrderBy(f => GetPartNumber(f.FileName)).ToList();
        var fileParts = new List<MultipartFile.FilePart>();
        long startInclusive = 0;
        foreach (var fileInfo in sortedFileInfos)
        {
            var nzbFile = fileInfo.NzbFile;
            var fileSize = fileInfo.FileSize ?? await _usenetClient
                .GetFileSizeAsync(nzbFile, _ct)
                .ConfigureAwait(false);
            var endExclusive = startInclusive + fileSize;
            fileParts.Add(new MultipartFile.FilePart()
            {
                NzbFile = fileInfo.NzbFile,
                ByteRange = new LongRange(startInclusive, endExclusive),
            });
            startInclusive = endExclusive;
        }

        return (
            new MultipartFile() { FileParts = fileParts },
            sortedFileInfos[0].First16KB,
            sortedFileInfos[0].ReleaseDate);
    }

    private async Task<List<GetFileInfosStep.FileInfo>> PopulateMissingFileSizes
    (
        List<GetFileInfosStep.FileInfo> ordered,
        IProgress<int> progress
    )
    {
        var resolved = ordered.ToList();

        // 2-endpoint uniform 7z size shortcut: when vol[0]'s 32-byte signature
        // header gives the exact archive total (32 + NextHeaderOffset + NextHeaderSize)
        // and middle volumes are missing sizes, probe only vol[0] and vol[n-1] first.
        // If (n - 1) * size(vol[0]) + size(vol[n-1]) matches the header total
        // byte-for-byte (and agrees with any known middle-volume PAR2 size), skip
        // probing the remaining middle volumes.
        var hasMissingMiddle = false;
        for (var i = 1; i < resolved.Count - 1; i++)
        {
            if (resolved[i].FileSize == null)
            {
                hasMissingMiddle = true;
                break;
            }
        }

        if (hasMissingMiddle &&
            resolved.Count >= 3 &&
            resolved[0].First16KB is { Length: >= SevenZipSignatureHeaderSize } firstPrefix &&
            TryReadSignatureHeaderTotalSize(firstPrefix, out var expectedArchiveSize))
        {
            var endpointIndices = new List<int>(2);
            if (resolved[0].FileSize == null) endpointIndices.Add(0);
            if (resolved[^1].FileSize == null) endpointIndices.Add(resolved.Count - 1);

            if (endpointIndices.Count > 0)
            {
                var probedEndpoints = await BoundedTaskGroup.RunAsync(
                    endpointIndices,
                    async (idx, token) => (
                        Index: idx,
                        Info: await PopulateMissingFileSize(resolved[idx], token).ConfigureAwait(false)),
                    _configManager.GetMaxQueueConnections(),
                    _ct).ConfigureAwait(false);
                foreach (var (idx, info) in probedEndpoints)
                    resolved[idx] = info;
            }

            var firstSize = resolved[0].FileSize!.Value;
            var lastSize = resolved[^1].FileSize!.Value;
            if (firstSize > 0 && lastSize > 0 &&
                TryVerifyUniformVolumeSizes(resolved, firstSize, lastSize, expectedArchiveSize))
            {
                for (var i = 1; i < resolved.Count - 1; i++)
                {
                    if (resolved[i].FileSize == null)
                        resolved[i] = resolved[i] with { FileSize = firstSize };
                }

                Log.Information(
                    "SevenZipProcessor: verified uniform 7z layout for {File} across {Volumes} volumes ({TotalBytes} bytes) via 2-endpoint probe",
                    resolved[0].FileName, resolved.Count, expectedArchiveSize);
                progress.Report(100);
                return resolved;
            }

            Log.Debug(
                "SevenZipProcessor: 2-endpoint uniform size check did not match for {File} (first={First}, last={Last}, expected={Expected}); probing remaining volumes",
                resolved[0].FileName, firstSize, lastSize, expectedArchiveSize);
        }

        var missingFileSizes = new List<GetFileInfosStep.FileInfo>();
        var withFileSizes = new List<GetFileInfosStep.FileInfo>();
        foreach (var fileInfo in resolved)
        {
            if (fileInfo.FileSize == null) missingFileSizes.Add(fileInfo);
            else withFileSizes.Add(fileInfo);
        }

        // if all files already have file sizes,
        // then we can return immediately.
        if (missingFileSizes.Count == 0)
        {
            progress.Report(100);
            return withFileSizes;
        }

        // otherwise, let's populate the missing file sizes.
        var progressPercentage = progress.ToPercentage(missingFileSizes.Count);
        var completed = 0;
        var progressLock = new Lock();
        var populatedFileSizes = await BoundedTaskGroup.RunAsync(
            missingFileSizes,
            async (fileInfo, token) =>
            {
                var populated = await PopulateMissingFileSize(fileInfo, token).ConfigureAwait(false);
                // The parent aggregate expects ordered, serial reports from
                // each processor even though its size probes complete in parallel.
                lock (progressLock) progressPercentage.Report(++completed);
                return populated;
            },
            _configManager.GetMaxQueueConnections(),
            _ct).ConfigureAwait(false);
        progress.Report(100);
        return withFileSizes.Concat(populatedFileSizes).ToList();
    }

    private static bool TryVerifyUniformVolumeSizes(
        List<GetFileInfosStep.FileInfo> resolved,
        long firstSize,
        long lastSize,
        long expectedArchiveSize)
    {
        for (var i = 1; i < resolved.Count - 1; i++)
        {
            if (resolved[i].FileSize is { } knownSize && knownSize != firstSize)
                return false;
        }

        try
        {
            var projectedTotal = checked(firstSize * (resolved.Count - 1L) + lastSize);
            return projectedTotal == expectedArchiveSize;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private async Task<GetFileInfosStep.FileInfo> PopulateMissingFileSize(GetFileInfosStep.FileInfo fileInfo, CancellationToken cancellationToken)
    {
        return fileInfo with
        {
            FileSize = await _usenetClient
                .GetFileSizeAsync(fileInfo.NzbFile, cancellationToken)
                .ConfigureAwait(false)
        };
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
