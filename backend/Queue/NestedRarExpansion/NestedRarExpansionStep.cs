using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Utils;
using Serilog;
using SharpCompress.Common;
using SharpCompress.Common.Rar.Headers;

namespace NzbWebDAV.Queue.NestedRarExpansion;

public sealed class NestedRarResult : BaseProcessor.Result
{
    public required NestedRarFile[] Files { get; init; }
}

public sealed class NestedRarFile
{
    public required string OuterArchiveIdentity { get; init; }
    public required string InnerSetIdentity { get; init; }
    public required string PathWithinArchive { get; init; }
    public required long FileSize { get; init; }
    public required DateTimeOffset ReleaseDate { get; init; }
    public required DavMultipartFile.FilePart[] FileParts { get; init; }
}

public enum NestedRarSkipReasonKind
{
    OuterEncrypted,
    UnsupportedOuterLayout,
    MissingOuterVolume,
    MissingInnerVolume,
    InvalidSignature,
    InnerEncrypted,
    SolidInnerArchive,
    CompressedInnerVideo,
    DeeperNesting,
    InvalidInnerSet,
    IncompleteInnerVolume,
}

public sealed record NestedRarSkipReason(
    NestedRarSkipReasonKind Kind,
    string SetDisplayName,
    string Message);

public sealed record NestedRarExpansionOutcome(
    List<BaseProcessor.Result> Results,
    int ExpandedFileCount,
    int ConsumedSegmentCount,
    List<NestedRarSkipReason> SkipReasons)
{
    public string? FormatNoImportableVideoFailureMessage()
    {
        if (SkipReasons.Count == 0)
            return null;

        var uniqueMessages = SkipReasons
            .Select(r => r.Message)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();

        return uniqueMessages.Count == 1
            ? $"No importable videos found: {uniqueMessages[0]}"
            : $"No importable videos found: {string.Join("; ", uniqueMessages)}";
    }
}

public static class NestedRarExpansionStep
{
    private const int MaxInnerVolumeScanConcurrency = 16;

    private static ReadOnlySpan<byte> Rar4Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x00];
    private static ReadOnlySpan<byte> Rar5Signature => [0x52, 0x61, 0x72, 0x21, 0x1A, 0x07, 0x01, 0x00];
    private static readonly Regex ExtendedLegacyRarRegex = new(
        @"^(?<base>.+)\.(?<letter>[s-z])(?<num>\d{2})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private enum RarFormat
    {
        Invalid,
        Rar4,
        Rar5,
    }

    public static async Task<NestedRarExpansionOutcome> ExpandAsync(
        List<BaseProcessor.Result> processorResults,
        INntpClient usenetClient,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var allRarSegments = processorResults
            .OfType<RarProcessor.Result>()
            .SelectMany(r => r.StoredFileSegments)
            .ToList();

        // Collect legacy RAR4 sets that reach .r99 so classic >100-volume
        // continuation extensions (.s00..s99, .t00..z99) are included without
        // misclassifying unrelated files ending in .sNN/.tNN.
        var legacySetsWithR99 = new HashSet<InnerSetKey>();
        foreach (var seg in allRarSegments)
        {
            var normalized = NormalizeArchivePath(seg.PathWithinArchive);
            var (dir, name) = SplitArchivePath(normalized);
            var parsed = LazyRarProcessor.ParseVolumeFromFilename(name);
            if (parsed is { Scheme: LazyRarProcessor.VolumeScheme.LegacyRar, Sequence: 100 })
            {
                legacySetsWithR99.Add(new InnerSetKey(
                    GetOuterArchiveIdentity(seg),
                    dir,
                    parsed.Value.BaseName,
                    LazyRarProcessor.VolumeScheme.LegacyRar));
            }
        }

        var candidateInnerSegments = allRarSegments
            .Where(s => IsCandidateInnerRarSegment(s, legacySetsWithR99))
            .ToList();

        if (candidateInnerSegments.Count == 0)
        {
            return new NestedRarExpansionOutcome(
                processorResults,
                ExpandedFileCount: 0,
                ConsumedSegmentCount: 0,
                SkipReasons: []);
        }

        // Stage 1: assemble each inner volume's outer fragments keyed by
        // (outer archive identity, normalized full member path).
        var stage1Groups = candidateInnerSegments
            .GroupBy(s => new Stage1Key(
                GetOuterArchiveIdentity(s),
                NormalizeArchivePath(s.PathWithinArchive)))
            .ToList();

        var assembledVolumes = new List<AssembledInnerVolume>(stage1Groups.Count);
        foreach (var group in stage1Groups)
        {
            ct.ThrowIfCancellationRequested();
            assembledVolumes.Add(AssembleInnerVolume(group.Key, group.ToList()));
        }

        // Stage 2: group sibling inner volumes by
        // (outer archive identity, directory, normalized set name, naming scheme).
        var skipReasons = new List<NestedRarSkipReason>();
        var stage2Groups = new Dictionary<InnerSetKey, List<AssembledInnerVolume>>();

        foreach (var volume in assembledVolumes)
        {
            if (volume.ParsedVolume is null)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InvalidInnerSet,
                    volume.NormalizedFullPath,
                    $"nested RAR member '{volume.NormalizedFullPath}' does not match a supported RAR volume filename pattern."));
                continue;
            }

            var setKey = new InnerSetKey(
                volume.OuterArchiveIdentity,
                volume.Directory,
                volume.ParsedVolume.Value.BaseName,
                volume.ParsedVolume.Value.Scheme);

            if (!stage2Groups.TryGetValue(setKey, out var list))
            {
                list = [];
                stage2Groups[setKey] = list;
            }

            list.Add(volume);
        }

        // Stage 3: validate each inner set, scan headers, map byte ranges,
        // and collect validated inner files.
        var expandedFiles = new List<NestedRarFile>();
        var consumedSegments = new HashSet<RarProcessor.StoredFileSegment>(ReferenceEqualityComparer.Instance);

        foreach (var (setKey, volumes) in stage2Groups)
        {
            ct.ThrowIfCancellationRequested();
            var setDisplayName = string.IsNullOrEmpty(setKey.Directory)
                ? setKey.SetName
                : $"{setKey.Directory}/{setKey.SetName}";

            var setExpanded = await TryExpandInnerSetAsync(
                setKey,
                setDisplayName,
                volumes,
                usenetClient,
                skipReasons,
                ct).ConfigureAwait(false);

            if (setExpanded.Count > 0)
            {
                expandedFiles.AddRange(setExpanded);
                foreach (var vol in volumes)
                {
                    foreach (var seg in vol.SourceSegments)
                        consumedSegments.Add(seg);
                }
            }
        }

        foreach (var reason in skipReasons)
        {
            Log.Information(
                "NestedRarExpansion: skipped set={SetName} kind={Kind} reason={Reason}",
                reason.SetDisplayName, reason.Kind, reason.Message);
        }

        if (consumedSegments.Count == 0 && expandedFiles.Count == 0)
        {
            return new NestedRarExpansionOutcome(
                processorResults,
                ExpandedFileCount: 0,
                ConsumedSegmentCount: 0,
                SkipReasons: skipReasons);
        }

        var updatedResults = new List<BaseProcessor.Result>(processorResults.Count + 1);
        foreach (var result in processorResults)
        {
            if (result is RarProcessor.Result rarResult)
            {
                var remaining = rarResult.StoredFileSegments
                    .Where(s => !consumedSegments.Contains(s))
                    .ToArray();
                if (remaining.Length > 0)
                {
                    updatedResults.Add(new RarProcessor.Result
                    {
                        StoredFileSegments = remaining,
                    });
                }
            }
            else
            {
                updatedResults.Add(result);
            }
        }

        if (expandedFiles.Count > 0)
        {
            updatedResults.Add(new NestedRarResult
            {
                Files = expandedFiles.ToArray(),
            });
        }

        return new NestedRarExpansionOutcome(
            updatedResults,
            ExpandedFileCount: expandedFiles.Count,
            ConsumedSegmentCount: consumedSegments.Count,
            SkipReasons: skipReasons);
    }

    private static AssembledInnerVolume AssembleInnerVolume(
        Stage1Key key,
        List<RarProcessor.StoredFileSegment> segments)
    {
        var (directory, fileName) = SplitArchivePath(key.NormalizedFullPath);
        var parsed = ParseInnerVolumeFromFilename(fileName);
        var releaseDate = segments[0].ReleaseDate;

        if (segments.Any(s => s.AesParams is not null))
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.OuterEncrypted,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' is inside an encrypted outer RAR archive, which is not supported."));
        }

        if (segments.Any(s => s.IsSolid))
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.UnsupportedOuterLayout,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' is inside a solid outer RAR archive, which is not supported."));
        }

        if (!TryOrderOuterSegments(segments, out var ordered, out var orderError))
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.UnsupportedOuterLayout,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' has invalid outer volume numbering ({orderError})."));
        }

        var distinctSizes = ordered.Select(s => s.FileUncompressedSize).Distinct().ToList();
        if (distinctSizes.Count != 1 || distinctSizes[0] <= 0)
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingOuterVolume,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' has inconsistent or invalid outer size metadata."));
        }

        if (ordered[0].IsSplitBefore || ordered[^1].IsSplitAfter)
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingOuterVolume,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' is missing one or more outer archive volumes."));
        }

        for (var i = 0; i < ordered.Length - 1; i++)
        {
            if (!ordered[i].IsSplitAfter || !ordered[i + 1].IsSplitBefore)
            {
                return AssembledInnerVolume.Failed(
                    key.OuterArchiveIdentity,
                    key.NormalizedFullPath,
                    directory,
                    fileName,
                    parsed,
                    releaseDate,
                    segments,
                    new NestedRarSkipReason(
                        NestedRarSkipReasonKind.MissingOuterVolume,
                        key.NormalizedFullPath,
                        $"nested RAR volume '{key.NormalizedFullPath}' has discontinuous outer split flags."));
            }
        }

        OuterFragment[] outerFragments;
        try
        {
            outerFragments = NestedRarRangeMapper.BuildOuterFragments(ordered);
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException)
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.UnsupportedOuterLayout,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' has invalid outer byte ranges: {e.Message}"));
        }

        var virtualLength = outerFragments[^1].VirtualByteRange.EndExclusive;
        if (virtualLength != distinctSizes[0])
        {
            return AssembledInnerVolume.Failed(
                key.OuterArchiveIdentity,
                key.NormalizedFullPath,
                directory,
                fileName,
                parsed,
                releaseDate,
                segments,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingOuterVolume,
                    key.NormalizedFullPath,
                    $"nested RAR volume '{key.NormalizedFullPath}' is incomplete ({virtualLength} of {distinctSizes[0]} bytes available)."));
        }

        return new AssembledInnerVolume(
            key.OuterArchiveIdentity,
            key.NormalizedFullPath,
            directory,
            fileName,
            parsed,
            ordered[0].ReleaseDate,
            segments,
            outerFragments,
            virtualLength,
            Stage1Failure: null);
    }

    private static async Task<List<NestedRarFile>> TryExpandInnerSetAsync(
        InnerSetKey setKey,
        string setDisplayName,
        List<AssembledInnerVolume> volumes,
        INntpClient usenetClient,
        List<NestedRarSkipReason> skipReasons,
        CancellationToken ct)
    {
        var stage1Failure = volumes.Select(v => v.Stage1Failure).FirstOrDefault(f => f is not null);
        if (stage1Failure is not null)
        {
            skipReasons.Add(stage1Failure);
            return [];
        }

        var duplicateSeq = volumes
            .GroupBy(v => v.ParsedVolume!.Value.Sequence)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateSeq is not null)
        {
            skipReasons.Add(new NestedRarSkipReason(
                NestedRarSkipReasonKind.InvalidInnerSet,
                setDisplayName,
                $"nested RAR set '{setDisplayName}' has duplicate inner volume sequence {duplicateSeq.Key}."));
            return [];
        }

        var orderedVolumes = volumes
            .OrderBy(v => v.ParsedVolume!.Value.Sequence)
            .ToList();

        if (setKey.Scheme == LazyRarProcessor.VolumeScheme.LegacyRar &&
            orderedVolumes[0].ParsedVolume!.Value.Sequence != 0)
        {
            skipReasons.Add(new NestedRarSkipReason(
                NestedRarSkipReasonKind.MissingInnerVolume,
                setDisplayName,
                $"nested RAR set '{setDisplayName}' is incomplete: missing first inner volume '{setKey.SetName}.rar'."));
            return [];
        }

        if (setKey.Scheme == LazyRarProcessor.VolumeScheme.PartRar &&
            orderedVolumes[0].ParsedVolume!.Value.Sequence > 1)
        {
            skipReasons.Add(new NestedRarSkipReason(
                NestedRarSkipReasonKind.MissingInnerVolume,
                setDisplayName,
                $"nested RAR set '{setDisplayName}' is incomplete: missing first inner volume before '{orderedVolumes[0].FileName}'."));
            return [];
        }

        for (var i = 1; i < orderedVolumes.Count; i++)
        {
            var prev = orderedVolumes[i - 1];
            var curr = orderedVolumes[i];
            if (curr.ParsedVolume!.Value.Sequence != prev.ParsedVolume!.Value.Sequence + 1)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingInnerVolume,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' is incomplete: missing inner volume(s) between '{prev.FileName}' and '{curr.FileName}'."));
                return [];
            }
        }

        // Scan inner volume headers with bounded concurrency while preserving
        // exact volume index ordering for deterministic validation.
        var scanConcurrency = Math.Min(MaxInnerVolumeScanConcurrency, orderedVolumes.Count);
        var rawScans = await BoundedTaskGroup.RunAsync(
            orderedVolumes,
            (vol, token) => ScanSingleInnerVolumeAsync(vol, setDisplayName, usenetClient, token),
            scanConcurrency,
            ct).ConfigureAwait(false);

        var scannedVolumes = new List<ScannedInnerVolume>(orderedVolumes.Count);
        RarFormat? expectedFormat = null;
        var seenHeaderVolumeNumbers = new HashSet<int>();
        int? prevHeaderVolumeNumber = null;
        var prevHeaderVolumeIndex = -1;

        for (var volIdx = 0; volIdx < orderedVolumes.Count; volIdx++)
        {
            var volume = orderedVolumes[volIdx];
            var raw = rawScans[volIdx];
            if (raw.SkipReason is not null)
            {
                skipReasons.Add(raw.SkipReason);
                return [];
            }

            var format = raw.Format;
            if (expectedFormat is null)
            {
                expectedFormat = format;
            }
            else if (expectedFormat != format)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InvalidInnerSet,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' mixes RAR4 and RAR5 volumes."));
                return [];
            }

            var scanResult = raw.HeadersResult!;
            if (scanResult.HasEncryptedHeaders)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InnerEncrypted,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' has encrypted headers, which are not supported."));
                return [];
            }

            var archiveHeader = scanResult.Headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
            if (archiveHeader is null)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InvalidInnerSet,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' volume '{volume.FileName}' is missing an archive header."));
                return [];
            }

            if (archiveHeader.GetIsSolid())
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.SolidInnerArchive,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' is a solid RAR archive, which is not supported."));
                return [];
            }

            var isVolume = archiveHeader.GetIsVolume();
            var isFirstVolume = archiveHeader.GetIsFirstVolume();
            var headerVolumeNumber = GetInnerVolumeNumber(scanResult.Headers);

            if (orderedVolumes.Count == 1)
            {
                if ((format == RarFormat.Rar5 && isVolume && !isFirstVolume) || headerVolumeNumber is > 0)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.MissingInnerVolume,
                        setDisplayName,
                        $"nested RAR set '{setDisplayName}' is incomplete: '{volume.FileName}' is not the first volume."));
                    return [];
                }
            }
            else if (volIdx == 0)
            {
                // RAR5 always omits VolumeNumber on volume 0 (IsFirstVolume == true).
                // RAR4 ArchiveFlagsV4.FIRST_VOLUME (0x0100) was added in RAR 3.0 and is often
                // omitted by classic RAR 2.x/scene .rar/.r00 packers; for RAR4 volume 0,
                // headerVolumeNumber and file-level IsSplitBefore == false verify completeness.
                if ((format == RarFormat.Rar5 && !isFirstVolume) || headerVolumeNumber is > 0)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.MissingInnerVolume,
                        setDisplayName,
                        $"nested RAR set '{setDisplayName}' is incomplete: '{volume.FileName}' is not the first volume."));
                    return [];
                }

                if (headerVolumeNumber.HasValue)
                {
                    seenHeaderVolumeNumbers.Add(headerVolumeNumber.Value);
                    prevHeaderVolumeNumber = headerVolumeNumber.Value;
                    prevHeaderVolumeIndex = 0;
                }
            }
            else
            {
                if (isFirstVolume)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.InvalidInnerSet,
                        setDisplayName,
                        $"nested RAR set '{setDisplayName}' contains multiple first-volume headers ('{volume.FileName}')."));
                    return [];
                }

                if (headerVolumeNumber.HasValue)
                {
                    if (!seenHeaderVolumeNumbers.Add(headerVolumeNumber.Value))
                    {
                        skipReasons.Add(new NestedRarSkipReason(
                            NestedRarSkipReasonKind.InvalidInnerSet,
                            setDisplayName,
                            $"nested RAR set '{setDisplayName}' contains duplicate header volume number {headerVolumeNumber.Value}."));
                        return [];
                    }

                    if (format == RarFormat.Rar5 && headerVolumeNumber.Value != volIdx)
                    {
                        skipReasons.Add(new NestedRarSkipReason(
                            NestedRarSkipReasonKind.MissingInnerVolume,
                            setDisplayName,
                            $"nested RAR set '{setDisplayName}' is incomplete: expected inner volume {volIdx} but found volume {headerVolumeNumber.Value} in '{volume.FileName}'."));
                        return [];
                    }

                    if (prevHeaderVolumeNumber.HasValue)
                    {
                        var expectedDelta = volIdx - prevHeaderVolumeIndex;
                        if (headerVolumeNumber.Value != prevHeaderVolumeNumber.Value + expectedDelta)
                        {
                            skipReasons.Add(new NestedRarSkipReason(
                                NestedRarSkipReasonKind.MissingInnerVolume,
                                setDisplayName,
                                $"nested RAR set '{setDisplayName}' has non-contiguous header volume numbers at '{volume.FileName}'."));
                            return [];
                        }
                    }

                    prevHeaderVolumeNumber = headerVolumeNumber.Value;
                    prevHeaderVolumeIndex = volIdx;
                }
            }

            var fileHeaders = scanResult.Headers
                .Where(h => h.HeaderType == HeaderType.File)
                .ToList();

            scannedVolumes.Add(new ScannedInnerVolume(volume, volIdx, fileHeaders));
        }

        // Group inner file headers across ordered inner volumes by exact inner member path.
        var memberMap = new Dictionary<string, List<InnerMemberSlice>>(StringComparer.Ordinal);
        var memberOrder = new List<string>();

        foreach (var scanned in scannedVolumes)
        {
            foreach (var header in scanned.FileHeaders)
            {
                var innerPath = NormalizeArchivePath(header.GetFileName());
                if (string.IsNullOrEmpty(innerPath))
                    continue;

                if (!memberMap.TryGetValue(innerPath, out var slices))
                {
                    slices = [];
                    memberMap[innerPath] = slices;
                    memberOrder.Add(innerPath);
                }

                slices.Add(new InnerMemberSlice(scanned.Volume, scanned.VolumeIndex, header));
            }
        }

        var expandedFiles = new List<NestedRarFile>();
        var skipCountBeforeMembers = skipReasons.Count;

        foreach (var innerPath in memberOrder)
        {
            var slices = memberMap[innerPath];
            var innerFileName = GetFileNameFromArchivePath(innerPath);
            var isVideo = FilenameUtil.IsVideoFile(innerFileName);

            if (FilenameUtil.IsRarFile(innerFileName))
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.DeeperNesting,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' contains another RAR archive ('{innerPath}'); only one level of nested RAR is supported."));
                continue;
            }

            if (slices.Any(s => s.Header.GetIsEncrypted()))
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.InnerEncrypted,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' is encrypted, which is not supported."));
                }
                continue;
            }

            if (slices.Any(s => s.Header.GetIsSolid()))
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.SolidInnerArchive,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' is solid, which is not supported."));
                }
                continue;
            }

            var compressedSlice = slices.FirstOrDefault(s => s.Header.GetCompressionMethod() != 0);
            if (compressedSlice is not null)
            {
                if (isVideo)
                {
                    var method = compressedSlice.Header.GetCompressionMethod();
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.CompressedInnerVideo,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' uses compression method m{method}; only stored (m0) nested RAR archives are supported."));
                }
                else
                {
                    Log.Debug(
                        "NestedRarExpansion: skipping compressed non-video companion {InnerPath} (m{Method}) in {SetName}",
                        innerPath, compressedSlice.Header.GetCompressionMethod(), setDisplayName);
                }
                continue;
            }

            if (!ValidateMemberContinuations(slices, setDisplayName, innerPath, isVideo, skipReasons))
                continue;

            var distinctUncompressedSizes = slices
                .Select(s => s.Header.GetUncompressedSize())
                .Distinct()
                .ToList();
            if (distinctUncompressedSizes.Count != 1 ||
                distinctUncompressedSizes[0] < 0 ||
                distinctUncompressedSizes[0] == long.MaxValue)
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.IncompleteInnerVolume,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' has inconsistent or unknown uncompressed size."));
                }
                continue;
            }

            var declaredSize = distinctUncompressedSizes[0];
            var mappedParts = new List<DavMultipartFile.FilePart>();
            var mappingFailed = false;
            long mappedTotal = 0;

            foreach (var slice in slices)
            {
                var dataStart = slice.Header.GetDataStartPosition();
                var dataSize = slice.Header.GetCompressedSize();
                if (dataStart < 0 || dataSize < 0 || checked(dataStart + dataSize) > slice.Volume.VirtualLength)
                {
                    if (isVideo)
                    {
                        skipReasons.Add(new NestedRarSkipReason(
                            NestedRarSkipReasonKind.IncompleteInnerVolume,
                            setDisplayName,
                            $"nested RAR video '{innerPath}' in '{setDisplayName}' has payload range outside inner volume '{slice.Volume.FileName}'."));
                    }
                    mappingFailed = true;
                    break;
                }

                try
                {
                    var innerRange = LongRange.FromStartAndSize(dataStart, dataSize);
                    var outerParts = NestedRarRangeMapper.MapInnerRangeToOuterFileParts(
                        slice.Volume.OuterFragments!,
                        innerRange);
                    mappedParts.AddRange(outerParts);
                    mappedTotal = checked(mappedTotal + dataSize);
                }
                catch (Exception e) when (e is InvalidDataException or OverflowException)
                {
                    if (isVideo)
                    {
                        skipReasons.Add(new NestedRarSkipReason(
                            NestedRarSkipReasonKind.IncompleteInnerVolume,
                            setDisplayName,
                            $"nested RAR video '{innerPath}' in '{setDisplayName}' failed byte-range mapping: {e.Message}"));
                    }
                    mappingFailed = true;
                    break;
                }
            }

            if (mappingFailed)
                continue;

            if (mappedTotal != declaredSize)
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.IncompleteInnerVolume,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' mapped {mappedTotal} bytes but declared {declaredSize} bytes."));
                }
                continue;
            }

            var publishedPath = CombineArchivePath(setKey.Directory, innerPath);
            if (publishedPath is null)
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.InvalidInnerSet,
                        setDisplayName,
                        $"nested RAR video '{innerPath}' in '{setDisplayName}' has an invalid relative path."));
                }
                continue;
            }

            expandedFiles.Add(new NestedRarFile
            {
                OuterArchiveIdentity = setKey.OuterArchiveIdentity,
                InnerSetIdentity = $"{setDisplayName}:{setKey.Scheme}",
                PathWithinArchive = publishedPath,
                FileSize = declaredSize,
                ReleaseDate = orderedVolumes[0].ReleaseDate,
                FileParts = mappedParts.ToArray(),
            });
        }

        var hadMemberSkips = skipReasons.Count > skipCountBeforeMembers;
        if (hadMemberSkips &&
            !expandedFiles.Any(f => FilenameUtil.IsVideoFile(GetFileNameFromArchivePath(f.PathWithinArchive))))
        {
            return [];
        }

        return expandedFiles;
    }

    private static bool ValidateMemberContinuations(
        List<InnerMemberSlice> slices,
        string setDisplayName,
        string innerPath,
        bool isVideo,
        List<NestedRarSkipReason> skipReasons)
    {
        if (slices.Count == 0)
            return false;

        if (slices[0].Header.GetIsSplitBefore())
        {
            if (isVideo)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingInnerVolume,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' is incomplete: '{innerPath}' is split before '{slices[0].Volume.FileName}'."));
            }
            return false;
        }

        if (slices[^1].Header.GetIsSplitAfter())
        {
            if (isVideo)
            {
                skipReasons.Add(new NestedRarSkipReason(
                    NestedRarSkipReasonKind.MissingInnerVolume,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' is incomplete: '{innerPath}' continues past '{slices[^1].Volume.FileName}' but the next inner volume is missing."));
            }
            return false;
        }

        for (var i = 0; i < slices.Count - 1; i++)
        {
            var curr = slices[i];
            var next = slices[i + 1];
            if (next.VolumeIndex != curr.VolumeIndex + 1 ||
                !curr.Header.GetIsSplitAfter() ||
                !next.Header.GetIsSplitBefore())
            {
                if (isVideo)
                {
                    skipReasons.Add(new NestedRarSkipReason(
                        NestedRarSkipReasonKind.MissingInnerVolume,
                        setDisplayName,
                        $"nested RAR set '{setDisplayName}' is incomplete: '{innerPath}' has broken continuation between '{curr.Volume.FileName}' and '{next.Volume.FileName}'."));
                }
                return false;
            }
        }

        return true;
    }

    private static async Task<RawVolumeScan> ScanSingleInnerVolumeAsync(
        AssembledInnerVolume volume,
        string setDisplayName,
        INntpClient usenetClient,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var stream = new VirtualInnerVolumeStream(volume.OuterFragments!, usenetClient);
        var format = await DetectRarFormatAsync(stream, ct).ConfigureAwait(false);
        if (format == RarFormat.Invalid)
        {
            return new RawVolumeScan(
                RarFormat.Invalid,
                HeadersResult: null,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InvalidSignature,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' volume '{volume.FileName}' does not have a valid RAR4/RAR5 signature."));
        }

        stream.Seek(0, SeekOrigin.Begin);
        try
        {
            var scanResult = await RarUtil.ReadNestedVolumeHeadersAsync(stream, ct).ConfigureAwait(false);
            return new RawVolumeScan(format, scanResult, SkipReason: null);
        }
        catch (Exception e) when (IsProviderOrCancellationException(e, ct))
        {
            throw;
        }
        catch (Exception e) when (e is SharpCompress.Common.CryptographicException or System.Security.Cryptography.CryptographicException)
        {
            return new RawVolumeScan(
                format,
                HeadersResult: null,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InnerEncrypted,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' is encrypted, which is not supported."));
        }
        catch (Exception e) when (e is InvalidFormatException or EndOfStreamException)
        {
            return new RawVolumeScan(
                format,
                HeadersResult: null,
                new NestedRarSkipReason(
                    NestedRarSkipReasonKind.InvalidInnerSet,
                    setDisplayName,
                    $"nested RAR set '{setDisplayName}' volume '{volume.FileName}' has unreadable RAR headers: {e.Message}"));
        }
    }

    private static bool IsCandidateInnerRarSegment(
        RarProcessor.StoredFileSegment segment,
        HashSet<InnerSetKey> legacySetsWithR99)
    {
        var normalized = NormalizeArchivePath(segment.PathWithinArchive);
        var (dir, fileName) = SplitArchivePath(normalized);
        if (FilenameUtil.IsRarFile(fileName))
            return true;

        if (legacySetsWithR99.Count == 0)
            return false;

        var ext = ParseExtendedLegacyVolume(fileName);
        if (ext is null)
            return false;

        return legacySetsWithR99.Contains(new InnerSetKey(
            GetOuterArchiveIdentity(segment),
            dir,
            ext.Value.BaseName,
            LazyRarProcessor.VolumeScheme.LegacyRar));
    }

    private static LazyRarProcessor.ParsedVolume? ParseInnerVolumeFromFilename(string filename)
    {
        return LazyRarProcessor.ParseVolumeFromFilename(filename)
               ?? ParseExtendedLegacyVolume(filename);
    }

    private static LazyRarProcessor.ParsedVolume? ParseExtendedLegacyVolume(string filename)
    {
        var match = ExtendedLegacyRarRegex.Match(filename);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups["num"].Value, out var num) || num is < 0 or > 99)
            return null;
        var letterOffset = char.ToLowerInvariant(match.Groups["letter"].Value[0]) - 'r';
        if (letterOffset < 1) return null;
        // .rar = 0, .r00..r99 = 1..100, .s00..s99 = 101..200, .t00..t99 = 201..300, ...
        return new LazyRarProcessor.ParsedVolume(
            match.Groups["base"].Value,
            LazyRarProcessor.VolumeScheme.LegacyRar,
            1 + letterOffset * 100 + num);
    }

    private static async Task<RarFormat> DetectRarFormatAsync(Stream stream, CancellationToken ct)
    {
        if (stream.Length < Rar4Signature.Length)
            return RarFormat.Invalid;

        var header = new byte[Rar5Signature.Length];
        var toRead = (int)Math.Min(header.Length, stream.Length);
        var totalRead = 0;
        while (totalRead < toRead)
        {
            var read = await stream.ReadAsync(header.AsMemory(totalRead, toRead - totalRead), ct)
                .ConfigureAwait(false);
            if (read == 0) break;
            totalRead += read;
        }

        if (totalRead >= Rar5Signature.Length && header.AsSpan(0, Rar5Signature.Length).SequenceEqual(Rar5Signature))
            return RarFormat.Rar5;

        if (totalRead >= Rar4Signature.Length && header.AsSpan(0, Rar4Signature.Length).SequenceEqual(Rar4Signature))
            return RarFormat.Rar4;

        return RarFormat.Invalid;
    }

    private static bool IsProviderOrCancellationException(Exception e, CancellationToken ct)
    {
        if (ct.IsCancellationRequested && e.IsCancellationException())
            return true;
        if (e.IsCancellationException())
            return true;
        if (e is UsenetArticleNotFoundException or RetryableDownloadException or UsenetArticleUnverifiableException or TimeoutException)
            return true;
        if (e is IOException && e is not EndOfStreamException)
            return true;
        if (e.TryGetCausingException<UsenetArticleNotFoundException>(out _) ||
            e.TryGetCausingException<RetryableDownloadException>(out _) ||
            e.TryGetCausingException<UsenetArticleUnverifiableException>(out _) ||
            e.TryGetCausingException<OperationCanceledException>(out _))
            return true;
        return false;
    }

    private static int? GetInnerVolumeNumber(List<IRarHeader> headers)
    {
        var archiveHeader = headers.FirstOrDefault(h => h.HeaderType == HeaderType.Archive);
        var archiveVol = archiveHeader?.GetVolumeNumber();
        if (archiveVol.HasValue) return archiveVol.Value;

        var endHeader = headers.FirstOrDefault(h => h.HeaderType == HeaderType.EndArchive);
        var endVol = endHeader?.GetVolumeNumber();
        if (endVol.HasValue) return endVol.Value;

        return null;
    }

    private static bool TryOrderOuterSegments(
        List<RarProcessor.StoredFileSegment> segments,
        out RarProcessor.StoredFileSegment[] ordered,
        out string? error)
    {
        var delta = segments
            .Select(x => x.PartNumber)
            .Where(x => x is { PartNumberFromHeader: >= 0, PartNumberFromFilename: >= 0 })
            .Select(x => x.PartNumberFromHeader - x.PartNumberFromFilename)
            .GroupBy(x => x)
            .MaxBy(x => x.Count())?.Key;

        var withNumbers = segments
            .Select(s => (Segment: s, Number: GetNormalizedOuterPartNumber(s.PartNumber, delta)))
            .ToList();

        if (withNumbers.Select(x => x.Number).Distinct().Count() != withNumbers.Count)
        {
            ordered = [];
            error = "duplicate outer volume numbers";
            return false;
        }

        ordered = withNumbers
            .OrderBy(x => x.Number)
            .Select(x => x.Segment)
            .ToArray();
        error = null;
        return true;
    }

    private static int GetNormalizedOuterPartNumber(RarProcessor.PartNumber partNumber, int? delta)
    {
        if (partNumber.PartNumberFromHeader >= 0) return partNumber.PartNumberFromHeader!.Value;
        if (partNumber.PartNumberFromFilename >= 0) return partNumber.PartNumberFromFilename!.Value + (delta ?? 0);
        return -1;
    }

    private static string GetOuterArchiveIdentity(RarProcessor.StoredFileSegment segment)
    {
        // Obfuscated multi-volume outer RARs without recognizable volume filenames
        // (e.g. random per-volume hashes identified only by RAR5 header volume numbers)
        // share one outer identity so fragments still assemble across outer volumes.
        if (segment.PartNumber.PartNumberFromFilename is null)
            return "obfuscated";

        return $"named:{segment.ArchiveName}";
    }

    internal static string NormalizeArchivePath(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    private static (string Directory, string FileName) SplitArchivePath(string normalizedPath)
    {
        var idx = normalizedPath.LastIndexOf('/');
        return idx < 0
            ? ("", normalizedPath)
            : (normalizedPath[..idx], normalizedPath[(idx + 1)..]);
    }

    private static string GetFileNameFromArchivePath(string path)
    {
        var normalized = NormalizeArchivePath(path);
        var idx = normalized.LastIndexOf('/');
        return idx < 0 ? normalized : normalized[(idx + 1)..];
    }

    private static string? CombineArchivePath(string outerDirectory, string innerPath)
    {
        var combined = string.IsNullOrEmpty(outerDirectory)
            ? innerPath
            : $"{outerDirectory}/{innerPath}";

        var parts = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return null;

        var safeParts = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return null;
            safeParts.Add(part);
        }

        return safeParts.Count == 0 ? null : string.Join('/', safeParts);
    }

    private readonly record struct Stage1Key(string OuterArchiveIdentity, string NormalizedFullPath)
    {
        public bool Equals(Stage1Key other) =>
            string.Equals(OuterArchiveIdentity, other.OuterArchiveIdentity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(NormalizedFullPath, other.NormalizedFullPath, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(OuterArchiveIdentity),
            StringComparer.OrdinalIgnoreCase.GetHashCode(NormalizedFullPath));
    }

    private readonly record struct InnerSetKey(
        string OuterArchiveIdentity,
        string Directory,
        string SetName,
        LazyRarProcessor.VolumeScheme Scheme)
    {
        public bool Equals(InnerSetKey other) =>
            Scheme == other.Scheme &&
            string.Equals(OuterArchiveIdentity, other.OuterArchiveIdentity, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Directory, other.Directory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(SetName, other.SetName, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(OuterArchiveIdentity),
            StringComparer.OrdinalIgnoreCase.GetHashCode(Directory),
            StringComparer.OrdinalIgnoreCase.GetHashCode(SetName),
            Scheme);
    }

    private sealed record AssembledInnerVolume(
        string OuterArchiveIdentity,
        string NormalizedFullPath,
        string Directory,
        string FileName,
        LazyRarProcessor.ParsedVolume? ParsedVolume,
        DateTimeOffset ReleaseDate,
        List<RarProcessor.StoredFileSegment> SourceSegments,
        OuterFragment[]? OuterFragments,
        long VirtualLength,
        NestedRarSkipReason? Stage1Failure)
    {
        public static AssembledInnerVolume Failed(
            string outerArchiveIdentity,
            string normalizedFullPath,
            string directory,
            string fileName,
            LazyRarProcessor.ParsedVolume? parsedVolume,
            DateTimeOffset releaseDate,
            List<RarProcessor.StoredFileSegment> sourceSegments,
            NestedRarSkipReason failure) =>
            new(
                outerArchiveIdentity,
                normalizedFullPath,
                directory,
                fileName,
                parsedVolume,
                releaseDate,
                sourceSegments,
                OuterFragments: null,
                VirtualLength: 0,
                Stage1Failure: failure);
    }

    private sealed record RawVolumeScan(
        RarFormat Format,
        RarUtil.NestedVolumeHeadersResult? HeadersResult,
        NestedRarSkipReason? SkipReason);

    private sealed record ScannedInnerVolume(
        AssembledInnerVolume Volume,
        int VolumeIndex,
        List<IRarHeader> FileHeaders);

    private sealed record InnerMemberSlice(
        AssembledInnerVolume Volume,
        int VolumeIndex,
        IRarHeader Header);
}
