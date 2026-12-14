using MemoryPack;
using NzbWebDAV.Models;
using static NzbWebDAV.Database.Models.DavMultipartFile;

namespace NzbWebDAV.Database.Models;

// Only the short-lived August 2026 writer emitted seven fields. It used
// slot 6 for a resolved tail. The later eight-field writer reused that slot
// for a nullable size. Dispatch before reading it, even for nonempty tails
// that are large enough to be mistaken for a size without throwing.
internal sealed class MultipartMetadataAttribute : MemoryPackCustomFormatterAttribute<Meta>
{
    public override IMemoryPackFormatter<Meta> GetFormatter() => new Formatter();

    private sealed class Formatter : MemoryPackFormatter<Meta>
    {
        public override void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, scoped ref Meta? value)
            => writer.WritePackable(value);

        public override void Deserialize(ref MemoryPackReader reader, scoped ref Meta? value)
        {
            if (reader.TryPeekObjectHeader(out var count) && count == 7)
                value = reader.ReadPackable<LegacyTailMetadata>()!.ToCurrent();
            else
                reader.ReadPackable(ref value);
        }
    }
}

[MemoryPackable(GenerateType.VersionTolerant)]
internal partial class LegacyTailMetadata
{
    [MemoryPackOrder(0)] public AesParams? AesParams { get; set; }
    [MemoryPackOrder(1)] public FilePart[] FileParts { get; set; } = [];
    [MemoryPackOrder(2)] public bool IsLazy { get; set; }
    [MemoryPackOrder(3)] public string? PathInArchive { get; set; }
    [MemoryPackOrder(4)] public string? ArchivePassword { get; set; }
    [MemoryPackOrder(5)] public PendingPart[] PendingParts { get; set; } = [];
    [MemoryPackOrder(6)] public FilePart[] TailFileParts { get; set; } = [];

    internal Meta ToCurrent()
    {
        var parts = FileParts ?? [];
        var pending = PendingParts ?? [];
        if (TailFileParts is { Length: > 0 })
        {
            if (pending.Length == 0)
                parts = [.. parts, .. TailFileParts];
            else
            {
                // August retained the full volume's segment IDs. Recheck its
                // header in sequence after the gap using the normal resolver.
                pending = [.. pending, .. TailFileParts.Select(part => new PendingPart
                {
                    SegmentIds = part.SegmentIds,
                    SegmentIdByteRange = part.SegmentIdByteRange,
                    EstimatedDataSize = part.FilePartByteRange.Count,
                })];
            }
        }

        return new Meta
        {
            AesParams = AesParams,
            FileParts = parts,
            IsLazy = pending.Length > 0,
            PathInArchive = PathInArchive,
            ArchivePassword = ArchivePassword,
            PendingParts = pending,
        };
    }
}
