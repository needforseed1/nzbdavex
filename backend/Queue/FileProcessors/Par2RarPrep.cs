using System.Security.Cryptography;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using FileInfo = NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos.GetFileInfosStep.FileInfo;

namespace NzbWebDAV.Queue.FileProcessors;

// A hexadecimal subject is only a candidate. Require one consistent naming
// convention and a one-to-one mapping across a complete numbered archive.
internal sealed record Par2RarPrep(
    LazyRarProcessor.RarPrepPlan Plan, Dictionary<NzbFile, FileDesc> Matches)
{
    internal static NzbFile? FindIndex(IReadOnlyList<NzbFile> files)
    {
        NzbFile? index = null;
        if (files.Count < 5) return null;
        foreach (var file in files)
        {
            var name = file.GetSubjectFileName();
            if (name.EndsWith(".par2", StringComparison.OrdinalIgnoreCase))
            {
                if (index is not null || file.Segments.Count != 1) return null;
                index = file;
            }
            else if (name.Length != 32 || !name.All(Uri.IsHexDigit)) return null;
        }
        return index;
    }

    internal static Par2RarPrep? Match(IReadOnlyList<NzbFile> files, NzbFile index, List<FileDesc> descriptors)
    {
        if (descriptors.Count != files.Count - 1 ||
            descriptors.Select(d => new Guid(d.Header.RecoverySetID)).Distinct().Count() != 1)
            return null;

        var subjects = new Dictionary<string, NzbFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            if (file != index && !subjects.TryAdd(file.GetSubjectFileName(), file)) return null;

        Par2RarPrep? result = null;
        foreach (var kind in new[] { "file", "prefix", "id" })
        {
            var matches = new Dictionary<NzbFile, FileDesc>();
            var volumes = new List<(NzbFile, LazyRarProcessor.ParsedVolume)>();
            var hashes = new HashSet<Guid>();
            foreach (var desc in descriptors)
            {
                var hash = kind switch { "file" => desc.FileHash, "prefix" => desc.File16kHash, _ => desc.FileID };
                if (!subjects.TryGetValue(Convert.ToHexString(hash), out var file) ||
                    desc.FileLength is 0 or > long.MaxValue ||
                    !GetFileInfosStep.IsCloseToYencodedSize((long)desc.FileLength, file.GetTotalYencodedSize()) ||
                    desc.File16kHash.All(b => b == 0) || !hashes.Add(new Guid(desc.File16kHash)) ||
                    !matches.TryAdd(file, desc))
                    break;
                var volume = LazyRarProcessor.ParseVolumeFromFilename(desc.FileName)
                    ?? LazyRarProcessor.ParseExtendedLegacyVolume(desc.FileName);
                if (volume is null) break;
                volumes.Add((file, volume.Value));
            }

            if (volumes.Count != subjects.Count) continue;
            var plan = LazyRarProcessor.OrderForPrep(volumes, $"par2-{kind}");
            if (plan.DeferredVolumes.Count == 0) continue;
            if (result is not null) return null;
            result = new(plan, matches);
        }
        return result;
    }

    internal bool ConfirmProbes(List<FileInfo> infos)
    {
        // A probe identified as parity is absent from the payload list.
        // Never accept the shortcut if any expected volume disappeared.
        if (infos.Count(info => Matches.ContainsKey(info.NzbFile)) != Matches.Count) return false;
        foreach (var info in infos)
        {
            if (!Matches.TryGetValue(info.NzbFile, out var desc) || Plan.DeferredVolumes.Contains(info.NzbFile))
                continue;
            if (!info.IsRar || info.First16KB is not { } prefix ||
                info.FileName != desc.FileName || info.FileSize != (long)desc.FileLength ||
                !MD5.HashData(prefix).AsSpan().SequenceEqual(desc.File16kHash))
                return false;
        }

        for (var i = 0; i < infos.Count; i++)
        {
            var info = infos[i];
            if (!Plan.DeferredVolumes.Contains(info.NzbFile)) continue;
            var desc = Matches[info.NzbFile];
            infos[i] = info with
            {
                FileName = desc.FileName, FileSize = (long)desc.FileLength, ExpectedPrefixHash = desc.File16kHash,
            };
        }
        return true;
    }
}
