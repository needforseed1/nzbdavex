using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Queue.FileProcessors;

// Verify the first and final volumes at import. Interior volumes without
// retained headers resolve on demand (see LazyRarResolver). Return null when the
// archive doesn't match the supported shape — caller falls back to the
// per-part eager RarProcessor in that case.
public class LazyRarProcessor(
    List<GetFileInfosStep.FileInfo> fileInfos,
    INntpClient usenetClient,
    ConfigManager configManager,
    string? password,
    CancellationToken ct,
    IReadOnlyList<NzbFile>? expectedVolumeOrder = null
) : BaseProcessor
{
    internal Action<IEnumerable<string>>? OnEncryptedContinuations { get; init; }

    // Conservative upper bound for the RAR continuation header at the start
    // of trailing volumes. Real values are typically 30-70 bytes. Wrong
    // estimates only affect seek targeting before resolution; the lazy
    // resolver overwrites with exact ranges on first read.
    private const int ContinuationHeaderGuess = 80;

    private const double YencDecodeRatio = 0.95;

    // If the first entry in vol[0] is a tiny non-split companion file (.nfo,
    // .srt, cover art, etc.), scan past up to this many entries / bytes inside
    // vol[0] sequentially (using the hot-cached first segment) to locate the
    // main split media file instead of falling back to eager across all volumes.
    private const double InnerFileSizeRatioThreshold = 0.70;
    private const int MaxLeadingCompanionFiles = 16;
    private const long MaxLeadingCompanionScanBytes = 2L * 1024 * 1024;
    private const int CompanionHeaderPaddingBytes = 16 * 1024;
    private const int InitialStreamReadBytes = 64 * 1024;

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

        // Subject names only decide which headers to fetch. If the probed
        // signatures or resolved names disagree, fetch the remaining headers
        // before allowing a different grouping or order.
        if (expectedVolumeOrder is not null &&
            (sorted.Any(info => !info.IsRar) ||
             !sorted.Select(info => info.NzbFile).SequenceEqual(expectedVolumeOrder)))
        {
            Log.Information("LazyRarProcessor: RAR probes disagree with the subject sequence, falling back to eager");
            return null;
        }

        var firstInfo = sorted[0];
        var firstFileSize = firstInfo.FileSize
            ?? await usenetClient.GetFileSizeAsync(firstInfo.NzbFile, ct).ConfigureAwait(false);
        long? totalNzbSize = sorted.All(x => x.FileSize.HasValue)
            ? sorted.Sum(x => x.FileSize!.Value)
            : null;

        List<IRarHeader> headers;
        try
        {
            headers = await ReadFirstHeadersAsync(
                firstInfo, firstFileSize, totalNzbSize, isMultiVolume: sorted.Count > 1).ConfigureAwait(false);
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

        var fileHeaders = headers
            .Where(h => h.HeaderType == HeaderType.File && !h.IsDirectory() && h.GetFileName() != "QO")
            .ToList();
        var fileHeader = fileHeaders.LastOrDefault();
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
        if (fileHeaders.Any(h => FilenameUtil.IsRarFile(h.GetFileName())))
        {
            var nestedMember = fileHeaders.First(h => FilenameUtil.IsRarFile(h.GetFileName())).GetFileName();
            Log.Information(
                "LazyRarProcessor: {File} contains nested RAR member {Inner}, falling back to eager",
                firstInfo.FileName, nestedMember);
            return null;
        }

        // Key derivation and the final-volume check can outlast sampled health.
        // Only speculate on missing interior articles after verifying the first
        // member and volume order. The last header is checked here regardless.
        if (OnEncryptedContinuations is not null && password is not null && sorted.Count > 2 &&
            fileHeader.GetIsEncrypted() && fileHeader.GetIsSplitAfter() && !fileHeader.GetIsSplitBefore())
        {
            OnEncryptedContinuations(sorted.Skip(1).Take(sorted.Count - 2)
                .Where(v => v.First16KB is not { Length: > 0 } && v.NzbFile.Segments.Count > 0)
                .Select(v => v.NzbFile.Segments[0].MessageId));
        }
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
        if (totalNzbSize is > 0 && totalFileSize < totalNzbSize.Value * InnerFileSizeRatioThreshold)
        {
            Log.Information(
                "LazyRarProcessor: {File} inner file {Inner} bytes is <{Ratio:P0} of NZB {Total}, " +
                "likely a companion file in a multi-file archive — falling back to eager",
                firstInfo.FileName, totalFileSize, InnerFileSizeRatioThreshold, totalNzbSize.Value);
            return null;
        }

        var leadingCompanionHeaders = fileHeaders.Count > 1
            ? fileHeaders.GetRange(0, fileHeaders.Count - 1)
            : [];
        if (leadingCompanionHeaders.Count > 0 && sorted.Count > 1 && !totalNzbSize.HasValue &&
            !fileHeader.GetIsSplitAfter())
        {
            Log.Information(
                "LazyRarProcessor: {File} did not reach a split main file after {Count} leading companion(s), falling back to eager",
                firstInfo.FileName, leadingCompanionHeaders.Count);
            return null;
        }

        var firstPartByteRange = LongRange.FromStartAndSize(
            fileHeader.GetDataStartPosition(),
            fileHeader.GetAdditionalDataSize()
        );

        firstFileSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
            firstInfo.NzbFile.GetSegmentIds(), firstFileSize, firstPartByteRange.EndExclusive,
            usenetClient, ct).ConfigureAwait(false);

        var leadingFiles = BuildLeadingFiles(leadingCompanionHeaders, firstInfo, firstFileSize);
        if (leadingFiles is null)
        {
            Log.Information(
                "LazyRarProcessor: {File} has unsupported leading companion entries, falling back to eager",
                firstInfo.FileName);
            return null;
        }

        var firstPart = new DavMultipartFile.FilePart
        {
            SegmentIds = firstInfo.NzbFile.GetSegmentIds(),
            SegmentIdByteRange = LongRange.FromStartAndSize(0, firstFileSize),
            FilePartByteRange = firstPartByteRange,
        };

        var fingerprint = TryCaptureWarmupFingerprint(fileHeader);
        if (fingerprint is null || totalFileSize <= 0 || fingerprint.IsSplitBefore ||
            fingerprint.IsSplitAfter != (sorted.Count > 1) ||
            firstPartByteRange.StartInclusive < 0 || firstPartByteRange.Count <= 0 ||
            firstPartByteRange.EndExclusive <= firstPartByteRange.StartInclusive)
            return null;

        // A matching total alone cannot prove the offsets or ordering of interior
        // volumes. Only publish a complete map when every range came from its header.
        var verified = new DavMultipartFile.FilePart?[sorted.Count];
        verified[0] = firstPart;
        try
        {
            if (!await VerifyLayoutAsync(sorted, verified, fingerprint, pathInArchive, fileHeaders.Count)
                    .ConfigureAwait(false))
                return null;
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Debug("Lazy RAR layout could not be verified for {File} ({ErrorType}), falling back to eager",
                firstInfo.FileName, e.GetType().Name);
            return null;
        }

        var complete = verified.All(part => part is not null);
        var pending = new List<DavMultipartFile.PendingPart>();
        var pendingSum = 0L;
        for (var i = 1; !complete && i < sorted.Count; i++)
        {
            var partInfo = sorted[i];
            var known = verified[i];
            var partSize = known?.SegmentIdByteRange.Count ?? partInfo.FileSize
                ?? (long)(partInfo.NzbFile.GetTotalYencodedSize() * YencDecodeRatio);
            var estimate = known?.FilePartByteRange.Count ?? Math.Max(0, partSize - ContinuationHeaderGuess);
            pending.Add(new DavMultipartFile.PendingPart
            {
                SegmentIds = partInfo.NzbFile.GetSegmentIds(),
                SegmentIdByteRange = LongRange.FromStartAndSize(0, partSize),
                EstimatedDataSize = estimate,
                HeaderPrefix = partInfo.First16KB,
                ExpectedPrefixHash = partInfo.ExpectedPrefixHash,
            });
            pendingSum = checked(pendingSum + estimate);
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
            LeadingFiles = leadingFiles,
            ReleaseDate = firstInfo.ReleaseDate,
            ArchiveName = GetArchiveName(firstInfo.FileName),
            FirstHeaderFingerprint = fingerprint,
            UniformCompleteFileParts = complete ? verified.Select(part => part!).ToArray() : null,
        };
    }

    private LeadingFile[]? BuildLeadingFiles(
        List<IRarHeader> companionHeaders,
        GetFileInfosStep.FileInfo firstInfo,
        long firstFileSize)
    {
        if (companionHeaders.Count == 0) return [];
        var segmentIds = firstInfo.NzbFile.GetSegmentIds();
        var segmentRange = LongRange.FromStartAndSize(0, firstFileSize);
        var result = new LeadingFile[companionHeaders.Count];
        for (var i = 0; i < companionHeaders.Count; i++)
        {
            var header = companionHeaders[i];
            if (header.GetCompressionMethod() != 0 ||
                header.GetIsSolid() ||
                (bool)header.GetReflectionProperty("IsSplitBefore")! ||
                header.GetIsSplitAfter())
                return null;

            var aes = header.GetAesParams(password, ct);
            if (header.GetIsEncrypted() && aes is null)
                return null;

            var start = header.GetDataStartPosition();
            var dataSize = header.GetAdditionalDataSize();
            if (start < 0 || dataSize < 0 || checked(start + dataSize) > firstFileSize)
                return null;

            result[i] = new LeadingFile
            {
                PathInArchive = header.GetFileName(),
                TotalFileSize = aes?.DecodedSize ?? header.GetUncompressedSize(),
                AesParams = aes,
                Part = new DavMultipartFile.FilePart
                {
                    SegmentIds = segmentIds,
                    SegmentIdByteRange = segmentRange,
                    FilePartByteRange = LongRange.FromStartAndSize(start, dataSize),
                },
            };
        }
        return result;
    }

    private async Task<List<IRarHeader>> ReadFirstHeadersAsync(
        GetFileInfosStep.FileInfo firstInfo,
        long firstFileSize,
        long? totalNzbSize,
        bool isMultiVolume)
    {
        ct.ThrowIfCancellationRequested();
        var minMainFileSize = totalNzbSize is > 0
            ? (long)(totalNzbSize.Value * InnerFileSizeRatioThreshold)
            : (long?)null;
        var maxScanBytes = firstFileSize > 0
            ? Math.Min(firstFileSize, MaxLeadingCompanionScanBytes)
            : MaxLeadingCompanionScanBytes;

        bool IsSkippableLeadingCompanion(IRarHeader header)
        {
            if (FilenameUtil.IsRarFile(header.GetFileName()))
                return false;
            if (header.GetIsSolid() || header.GetCompressionMethod() != 0)
                return false;
            if (header.GetIsSplitBefore() || header.GetIsSplitAfter())
                return false;

            var aes = header.GetAesParams(password, ct);
            if (header.GetIsEncrypted() && aes is null)
                return false;

            var unpacked = aes?.DecodedSize ?? header.GetUncompressedSize();
            if (minMainFileSize.HasValue)
            {
                if (unpacked >= minMainFileSize.Value) return false;
            }
            else if (!isMultiVolume)
            {
                return false;
            }

            var start = header.GetDataStartPosition();
            var dataSize = header.GetAdditionalDataSize();
            if (start < 0 || dataSize < 0) return false;
            var payloadEnd = checked(start + dataSize);
            return payloadEnd <= maxScanBytes;
        }

        Func<IRarHeader, bool> BuildStopPredicate()
        {
            var companionsSeen = 0;
            return header =>
            {
                if (!IsSkippableLeadingCompanion(header)) return true;
                companionsSeen++;
                return companionsSeen > MaxLeadingCompanionFiles;
            };
        }

        bool HasCompletedScan(List<IRarHeader> headers, out long nextNeededBytes)
        {
            nextNeededBytes = 0;
            var archive = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
            if (archive is null) return false;
            if (!archive.GetIsFirstVolume()) return true;
            if (headers.Any(h => h.HeaderType == HeaderType.EndArchive)) return true;

            var files = headers
                .Where(h => h.HeaderType == HeaderType.File && !h.IsDirectory() && h.GetFileName() != "QO")
                .ToList();
            if (files.Count == 0) return false;

            var lastFile = files[^1];
            if (files.Count > MaxLeadingCompanionFiles || !IsSkippableLeadingCompanion(lastFile))
                return true;

            nextNeededBytes = checked(lastFile.GetDataStartPosition() + lastFile.GetAdditionalDataSize() +
                                      CompanionHeaderPaddingBytes);
            return false;
        }

        long initialNeededBytes = 0;
        if (firstInfo.First16KB is { Length: > 0 } bytes)
        {
            try
            {
                await using var prefix = new LongSeekablePrefixStream(bytes);
                var headers = await RarUtil.ReadHeadersUntilMatchingFileAsync(
                    prefix, password, BuildStopPredicate(), ct).ConfigureAwait(false);
                if (HasCompletedScan(headers, out initialNeededBytes))
                    return headers;
            }
            catch (UnsupportedRarCompressionMethodException)
            {
                throw;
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
        if (firstFileSize <= 0)
            return await RarUtil.ReadHeadersUntilMatchingFileAsync(
                stream, password, BuildStopPredicate(), ct).ConfigureAwait(false);

        // Read sequentially into an in-memory buffer so SharpCompress can seek
        // past small leading companion files without triggering NzbFileStream's
        // interpolation-search STAT probes. When vol[0] segment 0 was seeded
        // into the hot cache during prep, this stays completely in RAM.
        var maxScanInt = (int)Math.Min(int.MaxValue, maxScanBytes);
        var targetBytes = (int)Math.Clamp(
            initialNeededBytes > 0 ? initialNeededBytes : InitialStreamReadBytes,
            1,
            maxScanInt);
        using var buffered = new MemoryStream(targetBytes);
        var chunk = new byte[16 * 1024];
        var reachedEof = false;

        while (true)
        {
            while (!reachedEof && buffered.Length < targetBytes)
            {
                var toRead = (int)Math.Min(chunk.Length, targetBytes - buffered.Length);
                var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    reachedEof = true;
                    break;
                }
                buffered.Write(chunk, 0, read);
            }

            List<IRarHeader> headers;
            try
            {
                await using var prefix = new LongSeekablePrefixStream(buffered.GetBuffer(), (int)buffered.Length);
                headers = await RarUtil.ReadHeadersUntilMatchingFileAsync(
                    prefix, password, BuildStopPredicate(), ct).ConfigureAwait(false);
            }
            catch (UnsupportedRarCompressionMethodException)
            {
                throw;
            }
            catch (Exception) when (!reachedEof && buffered.Length < maxScanInt)
            {
                // A RAR header may have been split right across targetBytes;
                // grow the sequential window and retry before giving up.
                targetBytes = (int)Math.Min(maxScanInt, buffered.Length + InitialStreamReadBytes);
                continue;
            }

            if (HasCompletedScan(headers, out var nextNeededBytes) || reachedEof || buffered.Length >= maxScanInt)
                return headers;

            var grownTarget = nextNeededBytes > buffered.Length
                ? (int)Math.Min(maxScanInt, Math.Min(int.MaxValue, nextNeededBytes))
                : (int)Math.Min(maxScanInt, buffered.Length + InitialStreamReadBytes);
            if (grownTarget <= buffered.Length)
                return headers;
            targetBytes = grownTarget;
        }
    }

    private async Task<bool> VerifyLayoutAsync(
        List<GetFileInfosStep.FileInfo> sorted,
        DavMultipartFile.FilePart?[] verified,
        CachedRarHeaderParser.HeaderFingerprint first,
        string path,
        int firstFileCount)
    {
        var total = verified[0]!.FilePartByteRange.Count;
        var expected = RarVolumeBounds.ExpectedPackedSize(first.UncompressedSize, first.IsEncrypted);
        var missing = 0;
        for (var i = 1; i < sorted.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var volume = sorted[i];
            var last = i == sorted.Count - 1;
            // Keep expensive encrypted interior headers on the bounded warmup /
            // resolver path. The last header is mandatory even for encrypted sets.
            if (!last && (volume.First16KB is not { Length: > 0 } || password is not null))
            {
                missing++;
                continue;
            }
            if (volume.First16KB is not { Length: > 0 } prefix) return false;
            await using var stream = new LongSeekablePrefixStream(prefix);
            var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(stream, password, ct).ConfigureAwait(false);
            var archive = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
            if (archive is null || archive.GetIsFirstVolume() ||
                archive.GetVolumeNumber() is { } number && number != i)
                return false;
            var file = headers.LastOrDefault(h => h.HeaderType == HeaderType.File && !h.IsDirectory());
            if (file is null || file.GetFileName() != path || file.GetIsSolid() ||
                file.GetCompressionMethod() != 0 || file.GetCompressedSize() != file.GetAdditionalDataSize())
                return false;
            var fingerprint = CachedRarHeaderParser.CaptureFingerprint(file);
            if (fingerprint != (first with { IsSplitBefore = true, IsSplitAfter = !last })) return false;
            var start = file.GetDataStartPosition();
            var size = file.GetAdditionalDataSize();
            if (start < 0 || size <= 0 || start > prefix.Length) return false;
            var end = checked(start + size);
            total = checked(total + size);
            // For an interior volume an unknown or underestimated size can
            // be repaired on demand. Never probe every last article serially.
            if (!last && !(volume.FileSize >= end)) continue;
            var ids = volume.NzbFile.GetSegmentIds();
            var volumeSize = await RarVolumeBounds.EnsureContainsPayloadAsync(
                ids, volume.FileSize ?? 0, end, usenetClient, ct).ConfigureAwait(false);
            verified[i] = new DavMultipartFile.FilePart
            {
                SegmentIds = ids,
                SegmentIdByteRange = new LongRange(0, volumeSize),
                FilePartByteRange = new LongRange(start, end),
            };
        }

        if (missing == 0 ? total != expected : total >= expected) return false;
        var final = verified[^1]!;
        var tailBytes = final.SegmentIdByteRange.EndExclusive - final.FilePartByteRange.EndExclusive;
        // RAR4 file headers require at least 32 bytes. Even a RAR5 file header
        // needs a CRC, size, type, flags and file metadata. A short EndArchive
        // trailer cannot contain another member, so keep that path network-free.
        if (tailBytes < (first.IsRar5 ? 13 : 32)) return true;

        // A large main file may still be followed by subtitles, other media or
        // another archive. Inspect only the final volume, stopping at the first
        // extra member. Let eager processing handle the entire set in that case.
        var expectedFiles = sorted.Count == 1 ? firstFileCount : 1;
        var seen = 0;
        var finalInfo = sorted[^1];
        await using Stream finalStream = finalInfo.First16KB is { } bytes && bytes.Length >= final.SegmentIdByteRange.Count
            ? new MemoryStream(bytes, writable: false)
            : usenetClient.GetFileStream(finalInfo.NzbFile, final.SegmentIdByteRange.Count, readAheadBytes: 0);
        await RarUtil.ReadHeadersUntilMatchingFileAsync(finalStream, password,
            _ => ++seen > expectedFiles, ct).ConfigureAwait(false);
        return seen == expectedFiles;
    }

    private static CachedRarHeaderParser.HeaderFingerprint? TryCaptureWarmupFingerprint(IRarHeader header)
    {
        try
        {
            return CachedRarHeaderParser.CaptureFingerprint(header);
        }
        catch (Exception error)
        {
            Log.Debug("RAR fingerprint unavailable, falling back to eager parsing: {ErrorType}", error.GetType().Name);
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

    internal sealed record RarPrepPlan(string Reason, NzbFile[] OrderedVolumes)
    {
        // Probe the first volume, first continuation and final volume. Resolve
        // each remaining payload from its own header before reading it.
        public HashSet<NzbFile> DeferredVolumes { get; } =
            OrderedVolumes.Length > 3 ? OrderedVolumes[2..^1].ToHashSet() : [];
    }

    // Only the sequence has to be identifiable. A random shared basename is
    // common and has no bearing on the order of explicitly numbered volumes.
    internal static RarPrepPlan PlanFirstSegmentFetches(
        IReadOnlyList<NzbFile> files,
        HashSet<string> blocklistedFiles)
    {
        var rarParsed = new List<(NzbFile File, ParsedVolume Volume)>();
        foreach (var file in files)
        {
            if (file.Segments.Count == 0) continue;
            var name = file.GetSubjectFileName();
            if (name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase) ||
                BlocklistedFilePostProcessor.MatchesAnyPattern(name, blocklistedFiles))
                continue;

            var parsed = ParseVolumeFromFilename(name) ?? ParseExtendedLegacyVolume(name);
            if (parsed is null)
            {
                // Companions are still fetched. An opaque file without a
                // recognizable extension could be a missing archive volume.
                if (FilenameUtil.IsRarFile(name) || string.IsNullOrWhiteSpace(name) ||
                    (ObfuscationUtil.IsProbablyObfuscated(name) && !IsCompanion(name)))
                    return new("unrecognized-subject", []);
                continue;
            }

            rarParsed.Add((file, parsed.Value));
        }

        return OrderForPrep(rarParsed);

        static bool IsCompanion(string name) =>
            Path.GetExtension(name).ToLowerInvariant() is ".nfo" or ".sfv" or ".srt" or ".sub" or ".idx" or ".txt";
    }

    internal static RarPrepPlan OrderForPrep(List<(NzbFile File, ParsedVolume Volume)> rarParsed,
        string reason = "deferred")
    {
        if (rarParsed.Count < 2)
            return new("no-volume-set", []);

        if (rarParsed.Any(r => r.Volume.Scheme != rarParsed[0].Volume.Scheme ||
            !string.Equals(r.Volume.BaseName, rarParsed[0].Volume.BaseName, StringComparison.OrdinalIgnoreCase)))
            return new("mixed-archives", []);

        var ordered = rarParsed.OrderBy(r => r.Volume.Sequence).ToList();
        var first = ordered[0].Volume;
        // Classic sets must start with .rar. The extended .s00 through
        // .z99 suffixes are only accepted after a continuous run to .r99.
        if (first.Sequence != 0 && !(first.Scheme == VolumeScheme.PartRar && first.Sequence == 1))
            return new("missing-start", []);
        for (var i = 1; i < ordered.Count; i++)
        {
            if (ordered[i].Volume.Sequence != first.Sequence + i)
                return new("gap-or-duplicate", []);
        }

        return new(ordered.Count > 3 ? reason : "small-set", ordered.Select(r => r.File).ToArray());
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

        var parsed = infos.Select(x => (Info: x, Volume: ParseVolumeFromFilename(x.FileName)
            ?? (x.IsRar ? ParseExtendedLegacyVolume(x.FileName) : null))).ToList();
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

    private static readonly Regex ExtendedLegacyRarRegex = new(
        @"^(?<base>.+)\.(?<letter>[s-z])(?<num>\d{2})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Only use these ambiguous extensions with a verified RAR signature or
    // an established classic .r99 set. Loose .sNN files may be unrelated.
    internal static ParsedVolume? ParseExtendedLegacyVolume(string filename)
    {
        var match = ExtendedLegacyRarRegex.Match(filename);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups["num"].Value, out var num) || num is < 0 or > 99)
            return null;
        var letterOffset = char.ToLowerInvariant(match.Groups["letter"].Value[0]) - 'r';
        if (letterOffset < 1) return null;
        // .rar = 0, .r00..r99 = 1..100, .s00..s99 = 101..200, .t00..t99 = 201..300, ...
        return new ParsedVolume(
            match.Groups["base"].Value,
            VolumeScheme.LegacyRar,
            1 + letterOffset * 100 + num);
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

    public sealed class LeadingFile
    {
        public required string PathInArchive { get; init; }
        public required long TotalFileSize { get; init; }
        public required AesParams? AesParams { get; init; }
        public required DavMultipartFile.FilePart Part { get; init; }
    }

    public new class Result : BaseProcessor.Result
    {
        public required string PathInArchive { get; init; }
        public required long TotalFileSize { get; init; }
        public required string? Password { get; init; }
        public required AesParams? AesParams { get; init; }
        public required DavMultipartFile.FilePart FirstPart { get; init; }
        public required DavMultipartFile.PendingPart[] PendingParts { get; init; }
        public LeadingFile[] LeadingFiles { get; init; } = [];
        public required DateTimeOffset ReleaseDate { get; init; }
        public required string ArchiveName { get; init; }

        internal CachedRarHeaderParser.HeaderFingerprint? FirstHeaderFingerprint { get; init; }

        internal IReadOnlyDictionary<string, byte[]>? PrefetchedPrefixes { get; set; }

        // Transient, exclusively owned map; populated only at successful full
        // verification. No background worker mutates processor results.
        internal DavMultipartFile.FilePart[]? CompleteFileParts { get; set; }

        // Complete import-time map verified against every volume header.
        internal DavMultipartFile.FilePart[]? UniformCompleteFileParts { get; init; }
    }
}
