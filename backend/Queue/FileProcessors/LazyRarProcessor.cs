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

        var uniformParts = aesParams is null
            ? await TryBuildUniformFilePartsAsync(sorted, firstPart, fileHeader, pathInArchive, totalFileSize)
                .ConfigureAwait(false)
            : null;
        if (uniformParts is not null)
        {
            Log.Information(
                "LazyRarProcessor: verified uniform {Format} layout for {File} across {Volumes} volumes (leadingCompanions={Leading})",
                (bool)fileHeader.GetReflectionProperty("IsRar5")! ? "rar5" : "rar4",
                firstInfo.FileName,
                uniformParts.Length,
                leadingFiles.Length);
            return new Result
            {
                PathInArchive = pathInArchive,
                TotalFileSize = totalFileSize,
                Password = password,
                AesParams = null,
                FirstPart = firstPart,
                PendingParts = [],
                LeadingFiles = leadingFiles,
                ReleaseDate = firstInfo.ReleaseDate,
                ArchiveName = GetArchiveName(firstInfo.FileName),
                FirstHeaderFingerprint = TryCaptureWarmupFingerprint(fileHeader),
                UniformCompleteFileParts = uniformParts,
            };
        }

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
            LeadingFiles = leadingFiles,
            ReleaseDate = firstInfo.ReleaseDate,
            ArchiveName = GetArchiveName(firstInfo.FileName),
            FirstHeaderFingerprint = TryCaptureWarmupFingerprint(fileHeader),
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

    // Mirrors Ether's 3-volume uniform RAR layout model: probe vol[1] and
    // vol[n-1] (already prefetched into First16KB when clean/contiguous),
    // project middle volumes vol[2..n-2] from vol[1] (accounting for RAR5's
    // vint volume-number byte growth at 128 and 16384), and accept the map
    // only when the summed payload bytes match totalFileSize byte-for-byte.
    private async Task<DavMultipartFile.FilePart[]?> TryBuildUniformFilePartsAsync(
        List<GetFileInfosStep.FileInfo> sorted,
        DavMultipartFile.FilePart firstPart,
        IRarHeader firstFileHeader,
        string pathInArchive,
        long totalFileSize)
    {
        if (firstFileHeader.GetIsEncrypted() || totalFileSize <= 0)
            return null;

        var isSplitBefore = (bool)firstFileHeader.GetReflectionProperty("IsSplitBefore")!;
        var isSplitAfter = firstFileHeader.GetIsSplitAfter();
        if (isSplitBefore) return null;

        var n = sorted.Count;
        if (n == 1)
        {
            return !isSplitAfter && firstPart.FilePartByteRange.Count == totalFileSize
                ? [firstPart]
                : null;
        }
        if (!isSplitAfter) return null;

        if (sorted[1].First16KB is not { Length: > 0 } ||
            (n > 2 && sorted[n - 1].First16KB is not { Length: > 0 }))
            return null;

        var isRar5 = (bool)firstFileHeader.GetReflectionProperty("IsRar5")!;

        try
        {
            var probe1Task = ReadVolumeHeadersFromPrefixAsync(sorted[1]);
            var probeLastTask = n > 2
                ? ReadVolumeHeadersFromPrefixAsync(sorted[n - 1])
                : Task.FromResult<List<IRarHeader>?>(null);
            await Task.WhenAll(probe1Task, probeLastTask).ConfigureAwait(false);

            var v1Headers = await probe1Task.ConfigureAwait(false);
            var f1 = ValidateContinuationVolume(
                v1Headers, expectedVolumeIndex: 1, isLastVolume: n == 2,
                isRar5, pathInArchive, totalFileSize);
            if (f1 is null) return null;

            IRarHeader? fl = f1;
            if (n > 2)
            {
                var vlHeaders = await probeLastTask.ConfigureAwait(false);
                fl = ValidateContinuationVolume(
                    vlHeaders, expectedVolumeIndex: n - 1, isLastVolume: true,
                    isRar5, pathInArchive, totalFileSize);
                if (fl is null) return null;
            }

            var v1DataOff = f1.GetDataStartPosition();
            var v1DataSize = f1.GetAdditionalDataSize();
            if (v1DataOff < 0 || v1DataSize <= 0) return null;
            var v1PayloadEnd = checked(v1DataOff + v1DataSize);

            var vlDataOff = fl.GetDataStartPosition();
            var vlDataSize = fl.GetAdditionalDataSize();
            if (vlDataOff < 0 || vlDataSize <= 0) return null;
            var vlPayloadEnd = checked(vlDataOff + vlDataSize);

            var v1VolSizeTask = ResolveVolumeSizeAsync(sorted[1], v1PayloadEnd);
            var vlVolSizeTask = n > 2
                ? ResolveVolumeSizeAsync(sorted[n - 1], vlPayloadEnd)
                : v1VolSizeTask;
            await Task.WhenAll(v1VolSizeTask, vlVolSizeTask).ConfigureAwait(false);

            var v1VolSize = await v1VolSizeTask.ConfigureAwait(false);
            var vlVolSize = await vlVolSizeTask.ConfigureAwait(false);

            var parts = new DavMultipartFile.FilePart[n];
            parts[0] = firstPart;
            parts[1] = new DavMultipartFile.FilePart
            {
                SegmentIds = sorted[1].NzbFile.GetSegmentIds(),
                SegmentIdByteRange = LongRange.FromStartAndSize(0, v1VolSize),
                FilePartByteRange = LongRange.FromStartAndSize(v1DataOff, v1DataSize),
            };
            if (n > 2)
            {
                parts[n - 1] = new DavMultipartFile.FilePart
                {
                    SegmentIds = sorted[n - 1].NzbFile.GetSegmentIds(),
                    SegmentIdByteRange = LongRange.FromStartAndSize(0, vlVolSize),
                    FilePartByteRange = LongRange.FromStartAndSize(vlDataOff, vlDataSize),
                };
            }

            var baseVintLen = Rar5VintLength(1UL);
            for (var k = 2; k < n - 1; k++)
            {
                if (sorted[k].FileSize is { } knownSize && knownSize != v1VolSize)
                    return null;

                var delta = isRar5 ? Rar5VintLength((ulong)k) - baseVintLen : 0;
                var dataOff = checked(v1DataOff + delta);
                var dataSize = checked(v1DataSize - delta);
                if (dataOff < 0 || dataSize <= 0 || checked(dataOff + dataSize) > v1VolSize)
                    return null;

                parts[k] = new DavMultipartFile.FilePart
                {
                    SegmentIds = sorted[k].NzbFile.GetSegmentIds(),
                    SegmentIdByteRange = LongRange.FromStartAndSize(0, v1VolSize),
                    FilePartByteRange = LongRange.FromStartAndSize(dataOff, dataSize),
                };
            }

            long totalMapped = 0;
            for (var i = 0; i < parts.Length; i++)
                totalMapped = checked(totalMapped + parts[i].FilePartByteRange.Count);

            if (totalMapped != totalFileSize)
            {
                Log.Debug(
                    "LazyRarProcessor: uniform layout rejected for {File} (mapped={Mapped} != unpacked={Unpacked}); keeping lazy resolution",
                    sorted[0].FileName, totalMapped, totalFileSize);
                return null;
            }

            return parts;
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Debug(e,
                "LazyRarProcessor: uniform layout probe fell back to lazy resolution for {File}",
                sorted[0].FileName);
            return null;
        }
    }

    private async Task<List<IRarHeader>?> ReadVolumeHeadersFromPrefixAsync(GetFileInfosStep.FileInfo volumeInfo)
    {
        ct.ThrowIfCancellationRequested();
        if (volumeInfo.First16KB is not { Length: > 0 } prefixBytes)
            return null;

        try
        {
            await using var prefix = new LongSeekablePrefixStream(prefixBytes);
            var headers = await RarUtil.ReadHeadersUntilFirstFileAsync(prefix, password, ct)
                .ConfigureAwait(false);
            if (headers.Any(h => h.HeaderType == HeaderType.Archive)
                && headers.Any(h => h.HeaderType == HeaderType.File && !h.IsDirectory()))
                return headers;
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Debug("LazyRarProcessor: retained prefix unavailable for {File} ({ErrorType}); skipping uniform layout",
                volumeInfo.FileName, e.GetType().Name);
        }

        return null;
    }

    private async Task<long> ResolveVolumeSizeAsync(GetFileInfosStep.FileInfo volumeInfo, long payloadEnd)
    {
        if (volumeInfo.FileSize is { } known && known >= payloadEnd)
            return known;
        return await RarVolumeBounds.EnsureContainsPayloadAsync(
            volumeInfo.NzbFile.GetSegmentIds(), volumeInfo.FileSize ?? 0, payloadEnd, usenetClient, ct)
            .ConfigureAwait(false);
    }

    private static IRarHeader? ValidateContinuationVolume(
        List<IRarHeader>? headers,
        int expectedVolumeIndex,
        bool isLastVolume,
        bool expectedIsRar5,
        string expectedPathInArchive,
        long expectedTotalFileSize)
    {
        if (headers is null || headers.Count == 0) return null;
        var archive = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
        if (archive is null) return null;
        if (archive.GetIsFirstVolume()) return null;
        var volNum = archive.GetVolumeNumber();
        if (volNum is >= 0 && volNum.Value != expectedVolumeIndex) return null;

        var file = headers.LastOrDefault(h => h.HeaderType == HeaderType.File && !h.IsDirectory());
        if (file is null) return null;
        if (file.GetFileName() != expectedPathInArchive) return null;
        if (file.GetCompressionMethod() != 0 || file.GetIsSolid() || file.GetIsEncrypted()) return null;
        if ((bool)file.GetReflectionProperty("IsRar5")! != expectedIsRar5) return null;
        if (file.GetUncompressedSize() != expectedTotalFileSize) return null;
        if (!(bool)file.GetReflectionProperty("IsSplitBefore")!) return null;
        if (file.GetIsSplitAfter() != !isLastVolume) return null;
        return file;
    }

    internal static int Rar5VintLength(ulong value)
    {
        var len = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            len++;
        }
        return len;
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
        // Keep vol[0], vol[1], and vol[n-1] in prep so LazyRarProcessor can prove
        // the 3-volume uniform layout in parallel without blocking playback start;
        // defer all middle volumes vol[2..n-2].
        deferredTrailingVolumes = ordered.Count > 3
            ? ordered.Skip(2).Take(ordered.Count - 3).Select(x => x.File).ToHashSet()
            : [];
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

        // Transient, exclusively owned map; populated only at successful full
        // verification. No background worker mutates processor results.
        internal DavMultipartFile.FilePart[]? CompleteFileParts { get; set; }

        // Byte-exact map proved directly by the 3-volume uniform RAR layout model
        // (vol[0], vol[1], vol[n-1] summing exactly to TotalFileSize).
        internal DavMultipartFile.FilePart[]? UniformCompleteFileParts { get; init; }
    }
}
