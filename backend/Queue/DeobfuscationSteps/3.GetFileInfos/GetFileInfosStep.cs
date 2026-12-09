using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Utils;

namespace NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;

public static class GetFileInfosStep
{
    private static readonly Regex MultipartVolumeRegex = new(
        @"^(?<base>.+\.(?:7z|mkv))\.(?<part>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<FileInfo> GetFileInfos
    (
        List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> files,
        List<FileDesc> par2FileDescriptors
    )
    {
        using var md5 = MD5.Create();
        var hashToFileDescMap = GetHashToFileDescMap(par2FileDescriptors);
        ValidatePar2First16KbChecksums(files, par2FileDescriptors, hashToFileDescMap, md5);
        var nameToFileDescMap = GetNameToFileDescMap(par2FileDescriptors);
        var volumeToFileDescMap = GetVolumeToFileDescMap(par2FileDescriptors);
        var multipartToFileDescMap = GetMultipartToFileDescMap(par2FileDescriptors);
        var firstVerifiedRar = files.FirstOrDefault(x => !x.MissingFirstSegment && x.GetRarFormat() is not null);
        var deferredRarFormat = firstVerifiedRar?.GetRarFormat();
        var deferredRarReleaseDate = firstVerifiedRar?.ReleaseDate;

        // If volume 0's subject used an obfuscated basename (e.g. randomId.part001.rar)
        // while PAR2 or yEnc gave the real basename (e.g. Movie.part001.rar), map
        // deferred trailing volumes by sequence number so LazyRarProcessor sees one
        // consistent archive basename and exact PAR2 sizes without fetching all volumes.
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme)? deferredVolumeRename = null;
        if (firstVerifiedRar is not null)
        {
            var firstSubject = firstVerifiedRar.NzbFile.GetSubjectFileName();
            var firstSubjectVol = LazyRarProcessor.ParseVolumeFromFilename(firstSubject);
            if (firstSubjectVol is { } subjVol)
            {
                var firstPar2Desc = PeekMatchingPar2ByHash(firstVerifiedRar, hashToFileDescMap, md5);
                var firstResolvedName = SelectFilename(
                    firstPar2Desc?.FileName ?? "",
                    firstSubject,
                    firstVerifiedRar.Header?.FileName ?? "",
                    isRar: true);
                var firstTargetVol = LazyRarProcessor.ParseVolumeFromFilename(firstResolvedName);
                if (firstTargetVol is { } targetVol && targetVol.Sequence == subjVol.Sequence)
                {
                    deferredVolumeRename = (subjVol.BaseName, subjVol.Scheme, targetVol.BaseName, targetVol.Scheme);
                }
            }
        }

        DateTimeOffset? deferredMultipartReleaseDate = null;
        (string SubjectBase, string TargetBase)? deferredMultipartRename = null;
        if (files.Any(x => x.DeferredMultipartVolume))
        {
            var firstVerifiedMultipart = files.FirstOrDefault(x =>
                !x.MissingFirstSegment &&
                TryParseMultipartVolume(x.NzbFile.GetSubjectFileName(), out _, out var part, out _) &&
                part == 1)
                ?? files.FirstOrDefault(x => !x.MissingFirstSegment);
            deferredMultipartReleaseDate = firstVerifiedMultipart?.ReleaseDate;
            if (firstVerifiedMultipart is not null &&
                TryParseMultipartVolume(firstVerifiedMultipart.NzbFile.GetSubjectFileName(), out var subjBase, out var subjPart, out _))
            {
                var firstPar2Desc = PeekMatchingPar2ByHash(firstVerifiedMultipart, hashToFileDescMap, md5);
                var firstResolvedName = SelectFilename(
                    firstPar2Desc?.FileName ?? "",
                    firstVerifiedMultipart.NzbFile.GetSubjectFileName(),
                    firstVerifiedMultipart.Header?.FileName ?? "",
                    isRar: false);
                if (TryParseMultipartVolume(firstResolvedName, out var targetBase, out var targetPart, out _) &&
                    targetPart == subjPart)
                {
                    deferredMultipartRename = (subjBase, targetBase);
                }
            }
        }

        var filesInfos = files
            .Select(x => GetFileInfo(
                x, hashToFileDescMap, nameToFileDescMap, volumeToFileDescMap, multipartToFileDescMap,
                deferredRarFormat, deferredRarReleaseDate, deferredVolumeRename,
                deferredMultipartReleaseDate, deferredMultipartRename, md5))
            .ToList();

        return filesInfos;
    }

    // Rejects corrupted or tampered media/archive uploads early when a fetched
    // file matches a unique PAR2 descriptor by filename and size, yet its first
    // 16KB MD5 disagrees with PAR2's recorded File16kHash.
    internal static void ValidatePar2First16KbChecksums(
        List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> files,
        List<FileDesc> par2FileDescriptors,
        Dictionary<string, LinkedList<FileDesc>> hashToFileDescMap,
        MD5 md5)
    {
        if (par2FileDescriptors.Count == 0) return;

        // Track descriptors already matched by an actual First16KB MD5 across any file.
        var claimed = new HashSet<FileDesc>();
        foreach (var file in files)
        {
            if (file.MissingFirstSegment || file.First16KB is null) continue;
            var match = PeekMatchingPar2ByHash(file, hashToFileDescMap, md5);
            if (match is not null) claimed.Add(match);
        }

        // Only consider unambiguous PAR2 filenames (unique basename across descriptors).
        var uniqueByBaseName = new Dictionary<string, FileDesc?>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            uniqueByBaseName[baseName] = uniqueByBaseName.ContainsKey(baseName) ? null : descriptor;
        }

        foreach (var file in files)
        {
            if (file.MissingFirstSegment || file.First16KB is not { Length: > 0 }) continue;
            if (file.Header?.PartOffset != 0) continue;
            if (PeekMatchingPar2ByHash(file, hashToFileDescMap, md5) is not null) continue;

            var candidateName = file.NzbFile.GetSubjectFileName();
            FileDesc? par2Desc = null;
            if (!string.IsNullOrWhiteSpace(candidateName) &&
                uniqueByBaseName.TryGetValue(Path.GetFileName(candidateName), out var bySubject))
                par2Desc = bySubject;
            if (par2Desc is null &&
                !string.IsNullOrWhiteSpace(file.Header?.FileName) &&
                uniqueByBaseName.TryGetValue(Path.GetFileName(file.Header.FileName), out var byHeader))
                par2Desc = byHeader;

            if (par2Desc is null || claimed.Contains(par2Desc)) continue;
            if (par2Desc.File16kHash is not { Length: 16 } || IsAllZero(par2Desc.File16kHash)) continue;
            if (par2Desc.FileLength > long.MaxValue) continue;
            if (file.GetRarFormat() is null && !FilenameUtil.IsImportantFileType(par2Desc.FileName)) continue;
            if (!IsCloseToYencodedSize((long)par2Desc.FileLength, file.NzbFile.GetTotalYencodedSize())) continue;

            var expectedPrefixLength = (int)Math.Min(16 * 1024L, (long)par2Desc.FileLength);
            if (file.First16KB.Length != expectedPrefixLength) continue;

            var actualHash = md5.ComputeHash(file.First16KB);
            if (!actualHash.AsSpan().SequenceEqual(par2Desc.File16kHash))
            {
                throw new NonRetryableDownloadException(
                    $"Preparation failed: first 16KB of `{Path.GetFileName(par2Desc.FileName)}` does not match its PAR2 checksum.");
            }
        }
    }

    private static bool IsAllZero(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0) return false;
        }
        return true;
    }

    private static Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc> GetVolumeToFileDescMap(
        List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<(string, LazyRarProcessor.VolumeScheme, int), FileDesc>();
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            var parsed = LazyRarProcessor.ParseVolumeFromFilename(baseName);
            if (parsed is { } vol)
                map.TryAdd((vol.BaseName.ToLowerInvariant(), vol.Scheme, vol.Sequence), descriptor);
        }
        return map;
    }

    private static Dictionary<(string BaseName, int PartNumber), FileDesc> GetMultipartToFileDescMap(
        List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<(string, int), FileDesc>();
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            if (TryParseMultipartVolume(baseName, out var archiveBase, out var partNumber, out _))
                map.TryAdd((archiveBase.ToLowerInvariant(), partNumber), descriptor);
        }
        return map;
    }

    private static bool TryParseMultipartVolume(
        string filename,
        out string baseName,
        out int partNumber,
        out string partDigits)
    {
        baseName = "";
        partNumber = 0;
        partDigits = "";
        if (string.IsNullOrWhiteSpace(filename)) return false;
        var match = MultipartVolumeRegex.Match(filename);
        if (!match.Success) return false;
        partDigits = match.Groups["part"].Value;
        if (!int.TryParse(partDigits, out partNumber) || partNumber < 1) return false;
        baseName = match.Groups["base"].Value;
        return true;
    }

    private static FileDesc? PeekMatchingPar2ByHash(
        FetchFirstSegmentsStep.NzbFileWithFirstSegment file,
        Dictionary<string, LinkedList<FileDesc>> hashToFiledescMap,
        MD5 md5)
    {
        if (file.MissingFirstSegment || file.First16KB is null) return null;
        var hash = BitConverter.ToString(md5.ComputeHash(file.First16KB));
        if (!hashToFiledescMap.TryGetValue(hash, out var fileDescs)) return null;
        var totalYencodedSize = file.NzbFile.GetTotalYencodedSize();
        foreach (var fileDesc in fileDescs)
        {
            if (fileDesc.FileLength <= long.MaxValue &&
                IsCloseToYencodedSize((long)fileDesc.FileLength, totalYencodedSize))
                return fileDesc;
        }
        return null;
    }

    private static Dictionary<string, FileDesc> GetNameToFileDescMap(List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<string, FileDesc>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in par2FileDescriptors)
        {
            if (string.IsNullOrWhiteSpace(descriptor.FileName)) continue;
            map.TryAdd(descriptor.FileName, descriptor);
            var baseName = Path.GetFileName(descriptor.FileName);
            if (!string.IsNullOrWhiteSpace(baseName))
                map.TryAdd(baseName, descriptor);
        }
        return map;
    }

    private static Dictionary<string, LinkedList<FileDesc>> GetHashToFileDescMap(List<FileDesc> par2FileDescriptors)
    {
        var hashToFileDescMap = new Dictionary<string, LinkedList<FileDesc>>();
        foreach (var descriptor in par2FileDescriptors)
        {
            var hash = BitConverter.ToString(descriptor.File16kHash);
            if (!hashToFileDescMap.TryGetValue(hash, out var list))
            {
                list = new LinkedList<FileDesc>();
                hashToFileDescMap[hash] = list;
            }
            list.AddLast(descriptor);
        }

        return hashToFileDescMap;
    }

    private static FileInfo GetFileInfo(
        FetchFirstSegmentsStep.NzbFileWithFirstSegment file,
        Dictionary<string, LinkedList<FileDesc>> hashToFiledescMap,
        Dictionary<string, FileDesc> nameToFileDescMap,
        Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc> volumeToFileDescMap,
        Dictionary<(string BaseName, int PartNumber), FileDesc> multipartToFileDescMap,
        string? deferredRarFormat,
        DateTimeOffset? deferredRarReleaseDate,
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme)? deferredVolumeRename,
        DateTimeOffset? deferredMultipartReleaseDate,
        (string SubjectBase, string TargetBase)? deferredMultipartRename,
        MD5 md5
    )
    {
        var subjectFileName = file.NzbFile.GetSubjectFileName();
        var fileDesc = GetMatchingFileDescriptor(
            file, hashToFiledescMap, nameToFileDescMap, volumeToFileDescMap, multipartToFileDescMap,
            subjectFileName, deferredVolumeRename, deferredMultipartRename, md5);
        var headerFileName = file.Header?.FileName ?? "";
        var par2FileName = fileDesc?.FileName ?? "";
        var rarFormat = file.DeferredRarVolume
            ? deferredRarFormat
            : file.GetRarFormat();
        var isRar = rarFormat is not null;
        var effectiveSubjectName = file.DeferredRarVolume &&
                                   string.IsNullOrEmpty(par2FileName) &&
                                   deferredVolumeRename is { } rename
            ? RewriteDeferredVolumeName(subjectFileName, rename)
            : file.DeferredMultipartVolume &&
              string.IsNullOrEmpty(par2FileName) &&
              deferredMultipartRename is { } multipartRename
                ? RewriteDeferredMultipartVolumeName(subjectFileName, multipartRename)
                : subjectFileName;
        var filename = SelectFilename(par2FileName, effectiveSubjectName, headerFileName, isRar);

        return new FileInfo()
        {
            NzbFile = file.NzbFile,
            FileName = filename,
            First16KB = file.First16KB,
            ReleaseDate = file.DeferredRarVolume && deferredRarReleaseDate is { } rd
                ? rd
                : file.DeferredMultipartVolume && deferredMultipartReleaseDate is { } mrd
                    ? mrd
                    : file.ReleaseDate,
            // Prefer PAR2 descriptor size, then parallel pre-probed size. For genuine
            // single-part files without PAR2, reuse the already-decoded first segment's
            // exact yEnc part size instead of re-fetching the same segment in FileProcessor.
            FileSize = fileDesc?.FileLength is { } par2Length
                ? (long)par2Length
                : file.KnownFileSize is { } knownSize
                    ? knownSize
                    : file.NzbFile.Segments.Count == 1 &&
                      file.Header is { PartOffset: 0, PartSize: > 0, TotalParts: <= 1 } singlePartHeader
                        ? singlePartHeader.PartSize
                        : null,
            IsRar = isRar,
            RarFormat = rarFormat,
        };
    }

    internal static string SelectFilename(
        string? par2FileName,
        string? subjectFileName,
        string? headerFileName,
        bool isRar)
    {
        var candidates = new List<(string? FileName, int Priority)>
        {
            (FileName: par2FileName, Priority: GetFilenamePriority(par2FileName, 3)),
            (FileName: subjectFileName, Priority: GetFilenamePriority(subjectFileName, 2)),
            (FileName: headerFileName, Priority: GetFilenamePriority(headerFileName, 1)),
        }.Where(x => x.FileName is not null).ToList();

        // The first bytes are stronger evidence than an NZB subject. Some
        // indexers label every posted file with the final MKV name even though
        // the yEnc/PAR2 filename contains the real RAR volume name. Retaining
        // that misleading subject leaves the RAR processor with no part number.
        // When the payload is definitively RAR, prefer any candidate that can
        // identify a RAR volume before applying the normal priorities.
        if (isRar)
        {
            var rarCandidates = candidates
                .Where(x => FilenameUtil.IsRarFile(x.FileName))
                .ToList();
            if (rarCandidates.Count > 0) candidates = rarCandidates;
        }

        return candidates.MaxBy(x => x.Priority).FileName ?? "";
    }

    private static int GetFilenamePriority(string? filename, int startingPriority)
    {
        var priority = startingPriority;
        if (string.IsNullOrWhiteSpace(filename)) return priority - 5000;
        if (ObfuscationUtil.IsProbablyObfuscated(filename)) priority -= 1000;
        if (FilenameUtil.IsImportantFileType(filename)) priority += 50;
        if (Path.GetExtension(filename).TrimStart('.').Length is >= 2 and <= 4) priority += 10;
        return priority;
    }

    private static string RewriteDeferredVolumeName(
        string subjectFileName,
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme) rename)
    {
        if (string.Equals(rename.SubjectBase, rename.TargetBase, StringComparison.OrdinalIgnoreCase))
            return subjectFileName;
        var parsed = LazyRarProcessor.ParseVolumeFromFilename(subjectFileName);
        if (parsed is not { } vol ||
            vol.Scheme != rename.SubjectScheme ||
            !string.Equals(vol.BaseName, rename.SubjectBase, StringComparison.OrdinalIgnoreCase))
            return subjectFileName;

        return rename.TargetScheme == LazyRarProcessor.VolumeScheme.PartRar
            ? $"{rename.TargetBase}.part{vol.Sequence}.rar"
            : vol.Sequence == 0
                ? $"{rename.TargetBase}.rar"
                : $"{rename.TargetBase}.r{vol.Sequence - 1:D2}";
    }

    private static string RewriteDeferredMultipartVolumeName(
        string subjectFileName,
        (string SubjectBase, string TargetBase) rename)
    {
        if (string.Equals(rename.SubjectBase, rename.TargetBase, StringComparison.OrdinalIgnoreCase))
            return subjectFileName;
        if (!TryParseMultipartVolume(subjectFileName, out var subjectBase, out _, out var partDigits) ||
            !string.Equals(subjectBase, rename.SubjectBase, StringComparison.OrdinalIgnoreCase))
            return subjectFileName;

        return $"{rename.TargetBase}.{partDigits}";
    }

    private static FileDesc? GetMatchingFileDescriptor
    (
        FetchFirstSegmentsStep.NzbFileWithFirstSegment file,
        Dictionary<string, LinkedList<FileDesc>> hashToFiledescMap,
        Dictionary<string, FileDesc> nameToFileDescMap,
        Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc> volumeToFileDescMap,
        Dictionary<(string BaseName, int PartNumber), FileDesc> multipartToFileDescMap,
        string subjectFileName,
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme)? deferredVolumeRename,
        (string SubjectBase, string TargetBase)? deferredMultipartRename,
        MD5 md5
    )
    {
        if (file.DeferredRarVolume)
        {
            if (string.IsNullOrWhiteSpace(subjectFileName)) return null;
            var yencoded = file.NzbFile.GetTotalYencodedSize();
            if (nameToFileDescMap.TryGetValue(subjectFileName, out var byName) &&
                byName.FileLength <= long.MaxValue &&
                IsCloseToYencodedSize((long)byName.FileLength, yencoded))
                return byName;

            if (deferredVolumeRename is { } rename)
            {
                var parsed = LazyRarProcessor.ParseVolumeFromFilename(subjectFileName);
                if (parsed is { } vol &&
                    vol.Scheme == rename.SubjectScheme &&
                    string.Equals(vol.BaseName, rename.SubjectBase, StringComparison.OrdinalIgnoreCase) &&
                    volumeToFileDescMap.TryGetValue(
                        (rename.TargetBase.ToLowerInvariant(), rename.TargetScheme, vol.Sequence),
                        out var bySeq) &&
                    bySeq.FileLength <= long.MaxValue &&
                    IsCloseToYencodedSize((long)bySeq.FileLength, yencoded))
                {
                    return bySeq;
                }
            }
            return null;
        }

        if (file.DeferredMultipartVolume)
        {
            if (string.IsNullOrWhiteSpace(subjectFileName)) return null;
            var yencoded = file.NzbFile.GetTotalYencodedSize();
            if (nameToFileDescMap.TryGetValue(subjectFileName, out var byName) &&
                byName.FileLength <= long.MaxValue &&
                IsCloseToYencodedSize((long)byName.FileLength, yencoded))
                return byName;

            if (deferredMultipartRename is { } mRename &&
                TryParseMultipartVolume(subjectFileName, out var subjectBase, out var partNumber, out _) &&
                string.Equals(subjectBase, mRename.SubjectBase, StringComparison.OrdinalIgnoreCase) &&
                multipartToFileDescMap.TryGetValue(
                    (mRename.TargetBase.ToLowerInvariant(), partNumber),
                    out var byPart) &&
                byPart.FileLength <= long.MaxValue &&
                IsCloseToYencodedSize((long)byPart.FileLength, yencoded))
            {
                return byPart;
            }
            return null;
        }

        var hash = !file.MissingFirstSegment ? BitConverter.ToString(md5.ComputeHash(file.First16KB!)) : "";
        if (!hashToFiledescMap.TryGetValue(hash, out var fileDescs)) return null;
        var totalYencodedSize = file.NzbFile.GetTotalYencodedSize();
        for (var candidate = fileDescs.First; candidate is not null; candidate = candidate.Next)
        {
            var fileDesc = candidate.Value;
            if (fileDesc.FileLength > long.MaxValue ||
                !IsCloseToYencodedSize((long)fileDesc.FileLength, totalYencodedSize)) continue;

            // Different files can share an identical prefix. Only consume a
            // descriptor once its size matches too; an NZB may order those files
            // differently from the PAR2 index.
            if (fileDescs.Count > 1) fileDescs.Remove(candidate);
            return fileDesc;
        }

        return null;
    }

    private static bool IsCloseToYencodedSize(long fileSize, long totalYencodedSize)
    {
        var range = new LongRange(95 * totalYencodedSize / 100, totalYencodedSize);
        return range.Contains(fileSize);
    }

    public record FileInfo
    {
        public required NzbFile NzbFile { get; init; }
        public required string FileName { get; init; }
        public byte[]? First16KB { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }
        public long? FileSize { get; init; }
        public bool IsRar { get; init; }
        public string? RarFormat { get; init; }
    }
}
