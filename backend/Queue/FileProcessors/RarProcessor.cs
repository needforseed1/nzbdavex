using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using SharpCompress.Common;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Queue.FileProcessors;

public class RarProcessor(
    GetFileInfosStep.FileInfo fileInfo,
    INntpClient usenetClient,
    string? password,
    CancellationToken ct
) : BaseProcessor
{
    public override async Task<BaseProcessor.Result?> ProcessAsync()
    {
        List<IRarHeader> headers;
        long partSize;
        try
        {
            (headers, partSize) = await GetRequiredHeadersAsync().ConfigureAwait(false);
        }
        catch (InvalidFormatException e)
        {
            throw new NonRetryableDownloadException(
                $"Invalid RAR header in '{fileInfo.FileName}': {e.Message}", e);
        }

        if (headers.All(h => h.HeaderType != HeaderType.File))
            return new Result { StoredFileSegments = [] };

        var archiveName = GetArchiveName();
        var partNumber = GetPartNumber(headers);
        var isVolume = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive)?.GetIsVolume() == true;
        var storedSegments = headers
            .Where(x => x.HeaderType == HeaderType.File)
            .Select(x =>
            {
                var aesParams = x.GetAesParams(password, ct);
                if (x.GetIsEncrypted() && aesParams is null)
                    throw new NonRetryableDownloadException(
                        $"Encrypted RAR file '{x.GetFileName()}' in '{fileInfo.FileName}' requires a password.");
                return new StoredFileSegment()
                {
                    NzbFile = fileInfo.NzbFile,
                    PartSize = partSize,
                    ArchiveName = archiveName,
                    PartNumber = partNumber,
                    IsVolume = isVolume,
                    PathWithinArchive = x.GetFileName(),
                    ByteRangeWithinPart = LongRange.FromStartAndSize(
                        x.GetDataStartPosition(),
                        x.GetCompressedSize()
                    ),
                    AesParams = aesParams,
                    FileUncompressedSize = x.GetUncompressedSize(),
                    ReleaseDate = fileInfo.ReleaseDate,
                    IsSplitBefore = x.GetIsSplitBefore(),
                    IsSplitAfter = x.GetIsSplitAfter(),
                    IsSolid = x.GetIsSolid(),
                };
            }).ToArray();

        return new Result()
        {
            StoredFileSegments = storedSegments,
        };
    }

    private async Task<(List<IRarHeader> Headers, long PartSize)> GetRequiredHeadersAsync()
    {
        if (fileInfo.First16KB is { Length: > 0 } firstBytes)
        {
            try
            {
                await using var prefix = new LongSeekablePrefixStream(firstBytes);
                var firstHeaders = await RarUtil.ReadHeadersUntilFirstFileAsync(prefix, password, ct)
                    .ConfigureAwait(false);
                var firstFileHeader = firstHeaders.FirstOrDefault(x => x.HeaderType == HeaderType.File);

                if (firstFileHeader is not null && firstFileHeader.GetIsEncrypted() && firstFileHeader.GetIsSolid())
                    throw new Exception("Password-protected rar archives cannot be solid.");

                // A split-after file entry continues in the next RAR volume. By
                // RAR's volume layout it consumes the remainder of this volume, so
                // there cannot be another file entry here. Crucially, parse this
                // from the 16KB prefix retained by the initial prep stage before
                // opening NzbFileStream: the queue cache otherwise downloads the
                // entire first article before exposing a single header byte.
                // Obfuscated RAR4 continuations may identify their volume
                // only in EndArchive. In that case we still need a tail read.
                if (CanStopAfterFirstFileHeader(firstFileHeader?.GetIsSplitAfter() == true) &&
                    (GetPartNumberFromFilename(fileInfo.FileName) is >= 0 ||
                     GetPartNumberFromHeaders(firstHeaders) is not null))
                    return (firstHeaders, await GetFileSizeAsync().ConfigureAwait(false));
            }
            catch (Exception e) when (!e.IsCancellationException()
                                      && e.Message != "Password-protected rar archives cannot be solid.")
            {
                // The full scan also distinguishes unsupported compressed
                // video from a compressed companion that can be skipped.
            }
        }

        // A non-split entry can end before another file begins in this same
        // volume. Preserve the full scan for those boundary/final volumes so
        // multi-file archives retain every stored-file segment.
        await using var stream = await GetNzbFileStream().ConfigureAwait(false);
        var headers = await RarUtil.GetRarHeadersAsync(stream, password, ct).ConfigureAwait(false);
        return (headers, stream.Length);
    }

    internal static bool CanStopAfterFirstFileHeader(bool isSplitAfter) => isSplitAfter;

    private string GetArchiveName()
    {
        // remove the .rar extension and remove the .partXX if it exists
        var sansExtension = Path.GetFileNameWithoutExtension(fileInfo.FileName);
        sansExtension = Regex.Replace(sansExtension, @"\.part\d+$", "", RegexOptions.IgnoreCase);
        return sansExtension;
    }

    private PartNumber GetPartNumber(List<IRarHeader> rarHeaders)
    {
        var partNumber = new PartNumber()
        {
            PartNumberFromHeader = GetPartNumberFromHeaders(rarHeaders),
            PartNumberFromFilename = GetPartNumberFromFilename(fileInfo.FileName),
        };

        if (partNumber.PartNumberFromHeader == null && partNumber.PartNumberFromFilename == null)
            throw new NonRetryableDownloadException(
                $"Could not determine RAR volume number for '{fileInfo.FileName}': " +
                "the RAR header has no volume number and the filename does not match " +
                ".partNN.rar, .rar, or .r00 through .z99.");

        return partNumber;
    }

    private static int? GetPartNumberFromHeaders(List<IRarHeader> headers)
    {
        headers = headers.Where(x => x.HeaderType is HeaderType.Archive or HeaderType.EndArchive).ToList();

        var archiveHeader = headers.FirstOrDefault(x => x.HeaderType is HeaderType.Archive);
        var archiveVolumeNumber = archiveHeader?.GetVolumeNumber();
        if (archiveVolumeNumber != null) return archiveVolumeNumber!.Value;

        var endHeader = headers.FirstOrDefault(x => x.HeaderType == HeaderType.EndArchive);
        var endVolumeNumber = endHeader?.GetVolumeNumber();
        if (endVolumeNumber != null) return endVolumeNumber!.Value;

        if (archiveHeader?.GetIsFirstVolume() == true) return 0;
        return null;
    }

    internal static int? GetPartNumberFromFilename(string filename)
    {
        // handle the `.partXXX.rar` format
        var partMatch = Regex.Match(filename, @"\.part(\d+)\.rar$", RegexOptions.IgnoreCase);
        if (partMatch.Success)
            return int.TryParse(partMatch.Groups[1].Value, out var partNum) ? partNum : null;

        // handle the `.rXXX` format
        var rMatch = Regex.Match(filename, @"\.r(\d+)$", RegexOptions.IgnoreCase);
        if (rMatch.Success)
            return int.TryParse(rMatch.Groups[1].Value, out var rNum) ? rNum : null;

        // handle the `.rar` format.
        if (filename.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
            return -1;

        // Only called on a parsed RAR. Legacy filename numbering starts at .r00 = 0.
        return LazyRarProcessor.ParseExtendedLegacyVolume(filename)?.Sequence - 1;
    }

    private async Task<NzbFileStream> GetNzbFileStream()
    {
        var filesize = await GetFileSizeAsync().ConfigureAwait(false);
        return usenetClient.GetFileStream(fileInfo.NzbFile, filesize, readAheadBytes: 0);
    }

    private async Task<long> GetFileSizeAsync() => fileInfo.FileSize
        ?? await usenetClient.GetFileSizeAsync(fileInfo.NzbFile, ct).ConfigureAwait(false);

    internal static Func<StoredFileSegment, string> ArchiveIdentitySelector(
        IEnumerable<StoredFileSegment> segments)
    {
        var numbered = segments.Where(s => s.PartNumber.PartNumberFromFilename >= 0)
            .Select(s => s.ArchiveName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Random per-volume filenames may retain the .rar extension. Only
        // treat a multipart .rar basename as a set name if it has numbered
        // siblings. Ordinary standalone .rar archives remain independent.
        return s => s.PartNumber.PartNumberFromFilename is null ||
                    (s.PartNumber.PartNumberFromFilename == -1 && s.IsVolume && !numbered.Contains(s.ArchiveName))
            ? "obfuscated"
            : $"named:{s.ArchiveName}";
    }

    // Both ordinary members and nested RAR volumes must form a single,
    // complete chain before their ranges can be used for streaming.
    internal static StoredFileSegment[] AssembleMember(IReadOnlyList<StoredFileSegment> segments)
    {
        // Filename numbering starts at -1 for .rar or at 0/1 for .partNN.
        // Prefer actual header numbers, inferring the offset for RAR4 parts
        // whose headers omit a number.
        var delta = segments.Select(s => s.PartNumber)
            .Where(n => n.PartNumberFromHeader.HasValue && n.PartNumberFromFilename.HasValue)
            .Select(n => (long)n.PartNumberFromHeader!.Value - n.PartNumberFromFilename!.Value)
            .GroupBy(d => d)
            .MaxBy(g => g.Count())?.Key ?? 0;
        long Number(StoredFileSegment s) => s.PartNumber.PartNumberFromHeader ??
            (s.PartNumber.PartNumberFromFilename!.Value + delta);

        var ordered = segments.OrderBy(Number).ToArray();
        var declared = ordered[0].FileUncompressedSize;
        var aes = ordered[0].AesParams;
        var expected = RarVolumeBounds.ExpectedPackedSize(declared, aes is not null);
        long actual = 0;
        for (var i = 0; i < ordered.Length; i++)
        {
            var part = ordered[i];
            if (part.FileUncompressedSize != declared)
                throw new InvalidDataException("Inconsistent rar file size detected.");
            if (part.IsSplitBefore != (i > 0) || part.IsSplitAfter != (i < ordered.Length - 1) ||
                i > 0 && Number(part) != Number(ordered[i - 1]) + 1)
                throw new InvalidDataException("Missing rar volumes detected or invalid split sequence.");
            // Playback uses a single CBC stream across the entire member.
            if ((aes is null) != (part.AesParams is null) ||
                aes is not null && part.AesParams is { } other &&
                (!aes.Key.AsSpan().SequenceEqual(other.Key) || !aes.Iv.AsSpan().SequenceEqual(other.Iv)))
                throw new InvalidDataException("Inconsistent RAR member encryption.");

            var range = part.ByteRangeWithinPart;
            if (range.StartInclusive < 0 || range.EndExclusive < range.StartInclusive ||
                range.EndExclusive > part.PartSize || range.Count > expected - actual)
                throw new InvalidDataException("Invalid RAR member byte range.");
            actual += range.Count;
        }
        if (actual != expected)
            throw new InvalidDataException("Missing rar volumes detected.");
        return ordered;
    }

    public new class Result : BaseProcessor.Result
    {
        public required StoredFileSegment[] StoredFileSegments { get; init; }
    }

    public class StoredFileSegment
    {
        public required NzbFile NzbFile { get; init; }
        public required long PartSize { get; init; }
        public required string ArchiveName { get; init; }
        public required PartNumber PartNumber { get; init; }
        public bool IsVolume { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }

        public required string PathWithinArchive { get; init; }
        public required LongRange ByteRangeWithinPart { get; init; }
        public required AesParams? AesParams { get; init; }

        public required long FileUncompressedSize { get; init; }
        public bool IsSplitBefore { get; init; }
        public bool IsSplitAfter { get; init; }
        public bool IsSolid { get; init; }
    }

    public record PartNumber
    {
        public int? PartNumberFromHeader { get; init; }
        public int? PartNumberFromFilename { get; init; }
    }
}
