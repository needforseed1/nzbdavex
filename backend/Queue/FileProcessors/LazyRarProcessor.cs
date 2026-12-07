using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Queue.FileProcessors;

// Altmount-style lazy RAR processor: parses only the first volume at import
// to learn the inner file name + size, and defers parsing of trailing
// volumes to first read (see LazyRarResolver). Returns null whenever the
// archive doesn't match the supported shape — caller falls back to the
// per-part eager RarProcessor in that case.
public class LazyRarProcessor(
    List<GetFileInfosStep.FileInfo> fileInfos,
    INntpClient usenetClient,
    ConfigManager configManager,
    string? password,
    CancellationToken ct
) : BaseProcessor
{
    // Conservative upper bound for the RAR continuation header at the start
    // of trailing volumes. Real values are typically 30-70 bytes. Wrong
    // estimates only affect seek targeting before resolution; the lazy
    // resolver overwrites with exact ranges on first read.
    private const int ContinuationHeaderGuess = 80;

    private const double YencDecodeRatio = 0.95;

    // We dropped the explicit "must be a single-file archive" check because
    // detecting it required walking past the first file header — which is
    // the slow seek that dominates first-volume parse cost. This sanity
    // check replaces it: if the matched file isn't large enough to span
    // most of the NZB, it's likely a companion file (.nfo, sample, etc.)
    // sitting in front of the actual video inside a multi-file archive,
    // so we bail out to let the eager processor pick the right one.
    private const double InnerFileSizeRatioThreshold = 0.70;

    public override async Task<BaseProcessor.Result?> ProcessAsync()
    {
        var sorted = SortByFilename(fileInfos, out var filenameOrderFailure);
        if (sorted is null || sorted.Count == 0)
        {
            Log.Information(
                "LazyRarProcessor: filename ordering unavailable ({Reason}), falling back to eager",
                filenameOrderFailure ?? "no RAR volumes");
            return null;
        }

        var firstInfo = sorted[0];
        var firstFileSize = firstInfo.FileSize
            ?? await usenetClient.GetFileSizeAsync(firstInfo.NzbFile, ct).ConfigureAwait(false);

        List<IRarHeader> headers;
        try
        {
            headers = await ReadFirstHeadersAsync(firstInfo, firstFileSize).ConfigureAwait(false);
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Information(
                "LazyRarProcessor: first-volume parse failed for {File}, falling back to eager: {Msg}",
                firstInfo.FileName, e.Message);
            return null;
        }

        var archiveHeader = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
        if (archiveHeader is null)
        {
            Log.Information("LazyRarProcessor: no archive header in {File}, falling back to eager",
                firstInfo.FileName);
            return null;
        }
        if (!archiveHeader.GetIsFirstVolume())
        {
            Log.Information("LazyRarProcessor: {File} is not the first volume, falling back to eager",
                firstInfo.FileName);
            return null;
        }

        var fileHeader = headers.LastOrDefault(h => h.HeaderType == HeaderType.File && !h.IsDirectory());
        if (fileHeader is null)
        {
            Log.Information("LazyRarProcessor: no file header in {File}, falling back to eager",
                firstInfo.FileName);
            return null;
        }
        if (fileHeader.GetCompressionMethod() != 0)
        {
            Log.Information("LazyRarProcessor: {File} uses compression, falling back to eager",
                firstInfo.FileName);
            return null;
        }
        if (fileHeader.GetIsSolid())
        {
            Log.Information("LazyRarProcessor: {File} is solid, falling back to eager", firstInfo.FileName);
            return null;
        }

        var pathInArchive = fileHeader.GetFileName();
        var aesParams = fileHeader.GetAesParams(password, ct);
        if (fileHeader.GetIsEncrypted() && aesParams is null)
        {
            Log.Information(
                "LazyRarProcessor: {File} is encrypted without usable AES params, falling back to eager",
                firstInfo.FileName);
            return null;
        }
        var totalFileSize = aesParams?.DecodedSize ?? fileHeader.GetUncompressedSize();

        // Inner-file-vs-NZB-size sanity check (replaces the dropped
        // multi-file count check). Only compares when we have PAR2 sizes
        // for every part; otherwise the comparison is unreliable.
        if (sorted.All(x => x.FileSize.HasValue))
        {
            var totalNzbSize = sorted.Sum(x => x.FileSize!.Value);
            if (totalNzbSize > 0 && totalFileSize < totalNzbSize * InnerFileSizeRatioThreshold)
            {
                Log.Information(
                    "LazyRarProcessor: {File} inner file {Inner} bytes is <{Ratio:P0} of NZB {Total}, " +
                    "likely a companion file in a multi-file archive — falling back to eager",
                    firstInfo.FileName, totalFileSize, InnerFileSizeRatioThreshold, totalNzbSize);
                return null;
            }
        }

        var firstPartByteRange = LongRange.FromStartAndSize(
            fileHeader.GetDataStartPosition(),
            fileHeader.GetAdditionalDataSize()
        );

        firstFileSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
            firstInfo.NzbFile.GetSegmentIds(), firstFileSize, firstPartByteRange.EndExclusive,
            usenetClient, ct).ConfigureAwait(false);

        var firstPart = new DavMultipartFile.FilePart
        {
            SegmentIds = firstInfo.NzbFile.GetSegmentIds(),
            SegmentIdByteRange = LongRange.FromStartAndSize(0, firstFileSize),
            FilePartByteRange = firstPartByteRange,
        };

        var trailingInfos = sorted.Skip(1).ToList();
        var partSizes = trailingInfos
            .Select(pi => pi.FileSize ?? (long)(pi.NzbFile.GetTotalYencodedSize() * YencDecodeRatio))
            .ToArray();

        var pending = new List<DavMultipartFile.PendingPart>(trailingInfos.Count);
        var pendingSum = 0L;
        for (var i = 0; i < trailingInfos.Count; i++)
        {
            var partInfo = trailingInfos[i];
            var partSize = partSizes[i];
            var estimate = Math.Max(0, partSize - ContinuationHeaderGuess);
            pending.Add(new DavMultipartFile.PendingPart
            {
                SegmentIds = partInfo.NzbFile.GetSegmentIds(),
                SegmentIdByteRange = LongRange.FromStartAndSize(0, partSize),
                EstimatedDataSize = estimate,
                HeaderPrefix = partInfo.First16KB,
            });
            pendingSum += estimate;
        }

        // Force the sum of estimates to match the inner file size exactly by
        // adjusting the last pending part. This keeps SeekFilePart aligned at
        // the file-end boundary even before any lazy resolution happens.
        if (pending.Count > 0)
        {
            var expectedPendingSum = totalFileSize - firstPartByteRange.Count;
            var adjustment = expectedPendingSum - pendingSum;
            var last = pending[^1];
            var adjusted = last.EstimatedDataSize + adjustment;
            if (adjusted < 0)
            {
                Log.Information(
                    "LazyRarProcessor: estimate overshoot for {File} ({Adjusted} bytes), falling back to eager",
                    firstInfo.FileName, adjusted);
                return null;
            }
            last.EstimatedDataSize = adjusted;
        }

        return new Result
        {
            PathInArchive = pathInArchive,
            TotalFileSize = totalFileSize,
            Password = password,
            AesParams = aesParams,
            FirstPart = firstPart,
            PendingParts = pending.ToArray(),
            ReleaseDate = firstInfo.ReleaseDate,
            ArchiveName = GetArchiveName(firstInfo.FileName),
            FirstHeaderFingerprint = TryCaptureWarmupFingerprint(fileHeader),
        };
    }

    private async Task<List<IRarHeader>> ReadFirstHeadersAsync(
        GetFileInfosStep.FileInfo firstInfo, long firstFileSize)
    {
        ct.ThrowIfCancellationRequested();
        if (firstInfo.First16KB is { Length: > 0 } bytes)
        {
            try
            {
                await using var prefix = new LongSeekablePrefixStream(bytes);
                var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(prefix, password, ct)
                    .ConfigureAwait(false);
                // EOF can return a partial list without throwing. Only a complete
                // archive/file header pair can replace the full-volume parse.
                if (headers.Any(h => h.HeaderType == HeaderType.Archive)
                    && headers.Any(h => h.HeaderType == HeaderType.File && !h.IsDirectory()))
                    return headers;
            }
            catch (Exception error) when (!error.IsCancellationException())
            {
                Log.Debug("LazyRarProcessor: retained header prefix unavailable ({ErrorType}); opening first volume",
                    error.GetType().Name);
            }
        }

        ct.ThrowIfCancellationRequested();
        await using var stream = usenetClient.GetFileStream(
            firstInfo.NzbFile, firstFileSize, readAheadBytes: 0);
        // Stop at the first file header; walking the payload can trigger costly
        // article-position probes. Size and eligibility checks remain in ProcessAsync.
        return await RarUtil.ReadHeadersUntilFirstFileAsync(stream, password, ct).ConfigureAwait(false);
    }

    private static CachedRarHeaderParser.HeaderFingerprint? TryCaptureWarmupFingerprint(IRarHeader header)
    {
        try
        {
            return CachedRarHeaderParser.CaptureFingerprint(header);
        }
        catch (Exception error)
        {
            // Optional evidence must never make an otherwise supported lazy
            // import fail. The warmup declines if this fingerprint is absent.
            Log.Debug("Cached RAR fingerprint unavailable: {ErrorType}", error.GetType().Name);
            return null;
        }
    }

    private static string GetArchiveName(string firstFileName)
    {
        var sansExtension = Path.GetFileNameWithoutExtension(firstFileName);
        return Regex.Replace(sansExtension, @"\.part\d+$", "", RegexOptions.IgnoreCase);
    }

    internal enum VolumeScheme { PartRar, LegacyRar }

    internal readonly record struct ParsedVolume(string BaseName, VolumeScheme Scheme, int Sequence);

    // Identifies a clean, unambiguous single multi-volume RAR archive from NZB
    // subject filenames so FetchFirstSegmentsStep can fetch only volume 0 while
    // LazyRarProcessor handles the rest. Returns false whenever any non-blocklisted
    // non-PAR2 file looks obfuscated or the RAR filenames are mixed/incomplete.
    internal static bool TryIdentifySingleContiguousRarArchive(
        IReadOnlyList<NzbFile> files,
        HashSet<string> blocklistedFiles,
        out NzbFile? firstVolume,
        out HashSet<NzbFile> deferredTrailingVolumes)
    {
        firstVolume = null;
        deferredTrailingVolumes = [];
        if (files.Count < 2) return false;

        var rarParsed = new List<(NzbFile File, ParsedVolume Volume)>();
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

            var parsed = ParseVolumeFromFilename(name);
            if (parsed is not null)
            {
                rarParsed.Add((file, parsed.Value));
            }
            else if (FilenameUtil.IsRarFile(name))
            {
                // Looks like a RAR file but doesn't match a supported contiguous pattern.
                return false;
            }
        }

        if (rarParsed.Count < 2) return false;

        var firstBase = rarParsed[0].Volume.BaseName;
        var firstScheme = rarParsed[0].Volume.Scheme;
        foreach (var (_, volume) in rarParsed)
        {
            if (!string.Equals(volume.BaseName, firstBase, StringComparison.OrdinalIgnoreCase))
                return false;
            if (volume.Scheme != firstScheme)
                return false;
        }

        var ordered = rarParsed.OrderBy(r => r.Volume.Sequence).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].Volume.Sequence != ordered[i - 1].Volume.Sequence + 1)
                return false;
        }

        firstVolume = ordered[0].File;
        deferredTrailingVolumes = ordered.Skip(1).Select(x => x.File).ToHashSet();
        return true;
    }

    // Returns null if filenames don't all belong to the same archive basename,
    // use the same RAR naming scheme, or form a contiguous volume sequence
    // without gaps (mixed/multi-archive NZBs fall back to eager RarProcessor).
    private static List<GetFileInfosStep.FileInfo>? SortByFilename(
        List<GetFileInfosStep.FileInfo> infos,
        out string? failureReason)
    {
        if (infos.Count == 0)
        {
            failureReason = "no RAR volumes";
            return null;
        }

        var parsed = infos.Select(x => (Info: x, Volume: ParseVolumeFromFilename(x.FileName))).ToList();
        var unknown = parsed.Where(r => r.Volume is null).ToList();
        if (unknown.Count > 0)
        {
            failureReason = $"{unknown.Count} filename(s) do not match a supported RAR volume pattern; " +
                            $"examples: {string.Join(", ", unknown.Take(3).Select(x => x.Info.FileName))}";
            return null;
        }

        var baseNames = parsed
            .Select(r => r.Volume!.Value.BaseName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (baseNames.Count > 1)
        {
            failureReason = $"multiple RAR archive basenames in NZB ({string.Join(", ", baseNames.Take(3))})";
            return null;
        }

        var schemes = parsed
            .Select(r => r.Volume!.Value.Scheme)
            .Distinct()
            .ToList();
        if (schemes.Count > 1)
        {
            failureReason = "mixed RAR volume naming schemes (.partNN.rar and .rar/.rNN)";
            return null;
        }

        var duplicates = parsed
            .GroupBy(r => r.Volume!.Value.Sequence)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        if (duplicates.Count > 0)
        {
            failureReason = $"duplicate inferred volume number(s): {string.Join(", ", duplicates.Take(5))}";
            return null;
        }

        var ordered = parsed.OrderBy(r => r.Volume!.Value.Sequence).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1].Volume!.Value.Sequence;
            var curr = ordered[i].Volume!.Value.Sequence;
            if (curr != prev + 1)
            {
                failureReason = $"missing RAR volume gap between sequence {prev} and {curr}";
                return null;
            }
        }

        failureReason = null;
        return ordered.Select(r => r.Info).ToList();
    }

    internal static ParsedVolume? ParseVolumeFromFilename(string filename)
    {
        var partMatch = Regex.Match(filename, @"^(?<base>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase);
        if (partMatch.Success)
        {
            if (!int.TryParse(partMatch.Groups["num"].Value, out var partNum) || partNum < 0)
                return null;
            return new ParsedVolume(partMatch.Groups["base"].Value, VolumeScheme.PartRar, partNum);
        }

        var rMatch = Regex.Match(filename, @"^(?<base>.+)\.r(?<num>\d+)$", RegexOptions.IgnoreCase);
        if (rMatch.Success)
        {
            if (!int.TryParse(rMatch.Groups["num"].Value, out var rNum) || rNum < 0 || rNum == int.MaxValue)
                return null;
            // .rar is sequence 0; .r00 is 1, .r01 is 2, ...
            return new ParsedVolume(rMatch.Groups["base"].Value, VolumeScheme.LegacyRar, rNum + 1);
        }

        if (filename.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) && filename.Length > 4)
            return new ParsedVolume(filename[..^4], VolumeScheme.LegacyRar, 0);

        return null;
    }

    public new class Result : BaseProcessor.Result
    {
        public required string PathInArchive { get; init; }
        public required long TotalFileSize { get; init; }
        public required string? Password { get; init; }
        public required AesParams? AesParams { get; init; }
        public required DavMultipartFile.FilePart FirstPart { get; init; }
        public required DavMultipartFile.PendingPart[] PendingParts { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }
        public required string ArchiveName { get; init; }

        internal CachedRarHeaderParser.HeaderFingerprint? FirstHeaderFingerprint { get; init; }

        // Transient, exclusively owned map; populated only at successful full
        // verification. No background worker mutates processor results.
        internal DavMultipartFile.FilePart[]? CompleteFileParts { get; set; }
    }
}
