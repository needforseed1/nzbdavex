using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Utils;
using Serilog;
using ProbedFile = NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment.FetchFirstSegmentsStep.NzbFileWithFirstSegment;

namespace NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;

public static class GetFileInfosStep
{
    private static readonly Regex MultipartVolumeRegex = new(
        @"^(?<base>.+\.(?:7z|mkv))\.(?<part>\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<FileInfo> GetFileInfos
    (
        List<ProbedFile> files,
        List<FileDesc> par2FileDescriptors
    )
    {
        // Descriptor extraction has already used these files. Keep the descriptors,
        // but don't let an obfuscated index or recovery volume become a mountable
        // file or compete with real payloads for a descriptor.
        files = files.Where(file => file.MissingFirstSegment
            ? !file.NzbFile.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase)
            : !Par2.HasPar2MagicBytes(file.First16KB)).ToList();
        var nameToFileDescMap = GetNameToFileDescMap(par2FileDescriptors);
        var matches = MatchAndValidatePrefixes(files, par2FileDescriptors, nameToFileDescMap);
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
                var firstPar2Desc = matches.GetValueOrDefault(firstVerifiedRar);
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
                var firstPar2Desc = matches.GetValueOrDefault(firstVerifiedMultipart);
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
                x, matches.GetValueOrDefault(x), nameToFileDescMap, volumeToFileDescMap, multipartToFileDescMap,
                deferredRarFormat, deferredRarReleaseDate, deferredVolumeRename,
                deferredMultipartReleaseDate, deferredMultipartRename))
            .ToList();

        return filesInfos;
    }

    // Resolve each prefix once. Neither NZB ordering nor the order of PAR2 packets
    // can break ties when files share a prefix and have similar encoded sizes.
    private static Dictionary<ProbedFile, FileDesc> MatchAndValidatePrefixes(
        List<ProbedFile> files, List<FileDesc> descriptors, Dictionary<string, FileDesc?> uniqueByBaseName)
    {
        var matches = new Dictionary<ProbedFile, FileDesc>();
        if (descriptors.Count == 0) return matches;

        var byHash = descriptors.ToLookup(d => new Guid(d.File16kHash));
        var claims = new List<(ProbedFile File, FileDesc Descriptor, int Score)>();
        var unmatched = new List<ProbedFile>();
        foreach (var file in files)
        {
            if (file.MissingFirstSegment || file.First16KB is not { Length: > 0 } prefix ||
                file.Header is { PartOffset: not 0 }) continue;

            var encodedSize = file.NzbFile.GetTotalYencodedSize();
            var subject = file.NzbFile.GetSubjectFileName();
            var headerName = Path.GetFileName(file.Header?.FileName);
            var exactSize = GetVerifiedSize(file);
            var hash = new Guid(MD5.HashData(prefix));
            FileDesc? best = null;
            var bestScore = -1;
            foreach (var descriptor in byHash[hash])
            {
                if (descriptor.FileLength > long.MaxValue) continue;
                var size = (long)descriptor.FileLength;
                if (size != exactSize && !IsCloseToYencodedSize(size, encodedSize)) continue;

                // Multipart yEnc totals are sometimes wrong. Use them as a
                // tie-breaker only, below a verified length or a matching name.
                var name = Path.GetFileName(descriptor.FileName);
                var nameMatches = !string.IsNullOrWhiteSpace(name) &&
                    (string.Equals(name, subject, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, headerName, StringComparison.OrdinalIgnoreCase));
                var score = (size == exactSize ? 4 : 0) + (nameMatches ? 2 : 0) +
                            (file.Header?.FileSize == size ? 1 : 0);
                if (score < bestScore) continue;
                best = score == bestScore ? null : descriptor;
                bestScore = score;
            }

            if (best is not null)
                claims.Add((file, best, bestScore));
            else if (bestScore < 0)
                unmatched.Add(file);
            else
                Log.Warning("Ambiguous PAR2 prefix for {Subject}. Using article metadata.", file.NzbFile.Subject);
        }

        // A descriptor also cannot identify two different NZB files. Only a
        // unique strongest claim may supply its name and size.
        foreach (var group in claims.GroupBy(x => x.Descriptor))
        {
            var top = group.OrderByDescending(x => x.Score).Take(2).ToArray();
            if (top.Length == 1 || top[0].Score > top[1].Score)
                matches.Add(top[0].File, group.Key);
            else
                Log.Warning("Multiple files match PAR2 descriptor {Name}. Using article metadata.", group.Key.FileName);
        }

        var claimed = matches.Values.ToHashSet();
        foreach (var file in unmatched)
        {
            if (file.Header?.PartOffset != 0) continue;
            var par2Desc = uniqueByBaseName.GetValueOrDefault(file.NzbFile.GetSubjectFileName()) ??
                           uniqueByBaseName.GetValueOrDefault(Path.GetFileName(file.Header.FileName) ?? "");
            if (par2Desc is null || claimed.Contains(par2Desc)) continue;
            if (par2Desc.File16kHash is not { Length: 16 } || IsAllZero(par2Desc.File16kHash)) continue;
            if (par2Desc.FileLength > long.MaxValue) continue;
            if (file.GetRarFormat() is null && !FilenameUtil.IsImportantFileType(par2Desc.FileName)) continue;
            if (!IsCloseToYencodedSize((long)par2Desc.FileLength, file.NzbFile.GetTotalYencodedSize())) continue;

            var expectedPrefixLength = (int)Math.Min(16 * 1024L, (long)par2Desc.FileLength);
            if (file.First16KB!.Length != expectedPrefixLength) continue;

            throw new NonRetryableDownloadException(
                $"Preparation failed: first 16KB of `{Path.GetFileName(par2Desc.FileName)}` does not match its PAR2 checksum.");
        }
        return matches;
    }

    private static long? GetVerifiedSize(ProbedFile file) =>
        file.KnownFileSize ?? (file.NzbFile.Segments.Count == 1 &&
            file.Header is { PartOffset: 0, PartSize: > 0, TotalParts: <= 1 } header
                ? header.PartSize
                : null);

    private static bool IsAllZero(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0) return false;
        }
        return true;
    }

    private static Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc?> GetVolumeToFileDescMap(
        List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<(string, LazyRarProcessor.VolumeScheme, int), FileDesc?>();
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            var parsed = LazyRarProcessor.ParseVolumeFromFilename(baseName);
            if (parsed is { } vol)
                AddUnique(map, (vol.BaseName.ToLowerInvariant(), vol.Scheme, vol.Sequence), descriptor);
        }
        return map;
    }

    private static Dictionary<(string BaseName, int PartNumber), FileDesc?> GetMultipartToFileDescMap(
        List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<(string, int), FileDesc?>();
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            if (TryParseMultipartVolume(baseName, out var archiveBase, out var partNumber, out _))
                AddUnique(map, (archiveBase.ToLowerInvariant(), partNumber), descriptor);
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

    private static void AddUnique<TKey>(Dictionary<TKey, FileDesc?> map, TKey key, FileDesc descriptor)
        where TKey : notnull
    {
        if (!map.TryAdd(key, descriptor) && map[key] != descriptor)
            map[key] = null;
    }

    private static Dictionary<string, FileDesc?> GetNameToFileDescMap(List<FileDesc> par2FileDescriptors)
    {
        var map = new Dictionary<string, FileDesc?>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in par2FileDescriptors)
        {
            var baseName = Path.GetFileName(descriptor.FileName);
            if (!string.IsNullOrWhiteSpace(baseName))
                AddUnique(map, baseName, descriptor);
        }
        return map;
    }

    private static FileInfo GetFileInfo(
        ProbedFile file,
        FileDesc? prefixMatch,
        Dictionary<string, FileDesc?> nameToFileDescMap,
        Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc?> volumeToFileDescMap,
        Dictionary<(string BaseName, int PartNumber), FileDesc?> multipartToFileDescMap,
        string? deferredRarFormat,
        DateTimeOffset? deferredRarReleaseDate,
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme)? deferredVolumeRename,
        DateTimeOffset? deferredMultipartReleaseDate,
        (string SubjectBase, string TargetBase)? deferredMultipartRename
    )
    {
        var subjectFileName = file.NzbFile.GetSubjectFileName();
        var fileDesc = prefixMatch ?? GetDeferredFileDescriptor(
            file, nameToFileDescMap, volumeToFileDescMap, multipartToFileDescMap,
            subjectFileName, deferredVolumeRename, deferredMultipartRename);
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
            FileSize = GetVerifiedSize(file) ?? (long?)fileDesc?.FileLength,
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
                .Where(x => FilenameUtil.IsRarFile(x.FileName) ||
                            LazyRarProcessor.ParseExtendedLegacyVolume(x.FileName!) is not null)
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

    private static FileDesc? GetDeferredFileDescriptor
    (
        ProbedFile file,
        Dictionary<string, FileDesc?> nameToFileDescMap,
        Dictionary<(string BaseName, LazyRarProcessor.VolumeScheme Scheme, int Sequence), FileDesc?> volumeToFileDescMap,
        Dictionary<(string BaseName, int PartNumber), FileDesc?> multipartToFileDescMap,
        string subjectFileName,
        (string SubjectBase, LazyRarProcessor.VolumeScheme SubjectScheme, string TargetBase, LazyRarProcessor.VolumeScheme TargetScheme)? deferredVolumeRename,
        (string SubjectBase, string TargetBase)? deferredMultipartRename
    )
    {
        if (file.DeferredRarVolume)
        {
            if (string.IsNullOrWhiteSpace(subjectFileName)) return null;
            var yencoded = file.NzbFile.GetTotalYencodedSize();
            if (nameToFileDescMap.TryGetValue(subjectFileName, out var byName) &&
                byName is { FileLength: <= long.MaxValue } &&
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
                    bySeq is { FileLength: <= long.MaxValue } &&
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
                byName is { FileLength: <= long.MaxValue } &&
                IsCloseToYencodedSize((long)byName.FileLength, yencoded))
                return byName;

            if (deferredMultipartRename is { } mRename &&
                TryParseMultipartVolume(subjectFileName, out var subjectBase, out var partNumber, out _) &&
                string.Equals(subjectBase, mRename.SubjectBase, StringComparison.OrdinalIgnoreCase) &&
                multipartToFileDescMap.TryGetValue(
                    (mRename.TargetBase.ToLowerInvariant(), partNumber),
                    out var byPart) &&
                byPart is { FileLength: <= long.MaxValue } &&
                IsCloseToYencodedSize((long)byPart.FileLength, yencoded))
            {
                return byPart;
            }
            return null;
        }

        return null;
    }

    // Some NZBs report decoded bytes, so equality at the upper bound is valid.
    internal static bool IsCloseToYencodedSize(long fileSize, long totalYencodedSize) =>
        fileSize <= totalYencodedSize && fileSize >= (long)(totalYencodedSize * 0.95m);

    public record FileInfo
    {
        public required NzbFile NzbFile { get; init; }
        public required string FileName { get; init; }
        public byte[]? First16KB { get; init; }
        internal byte[]? ExpectedPrefixHash { get; init; }
        public required DateTimeOffset ReleaseDate { get; init; }
        public long? FileSize { get; init; }
        public bool IsRar { get; init; }
        public string? RarFormat { get; init; }
    }
}
