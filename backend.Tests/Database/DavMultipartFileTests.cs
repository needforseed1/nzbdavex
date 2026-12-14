using MemoryPack;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;

namespace NzbWebDAV.Tests.Database;

public partial class DavMultipartFileTests
{
    // Serialized with the original f255fee model, independent of the compatibility reader.
    [Fact]
    public void AugustEmptyTailReadsAsCompleteFile()
    {
        var bytes = Convert.FromBase64String(
            "AhBYAAAAAAAAAAAAAAAAAAAAAAcBPgEEBAQE/wEAAAADEBMTAQAAAPv///8EAAAAaGVhZAIICAAAAAAAAAAAZAAAAAAAAAACCAgKAAAAAAAAAGQAAAAAAAAAAP//////////AAAAAAAAAAA=");
        var meta = MemoryPackSerializer.Deserialize<DavMultipartFile>(bytes)!.Metadata;

        Assert.False(meta.IsLazy);
        Assert.Equal("head", Assert.Single(Assert.Single(meta.FileParts).SegmentIds));
        Assert.Empty(meta.PendingParts);
        Assert.Null(meta.ExpectedRarFileSize);
    }

    [Fact]
    public void AugustResolvedTailFollowsPendingMiddleAfterReload()
    {
        var bytes = Convert.FromBase64String(
            "AhCEzAAAAAAAAAAAAAAAAAAAAAAABwE+AQ0ENT7/AQAAAAMQExMBAAAA+////wQAAABoZWFkAggIAAAAAAAAAABkAAAAAAAAAAIICAoAAAAAAAAAZAAAAAAAAAAB+v///wUAAABhLm1rdv////8BAAAAAxITCAEAAAD5////BgAAAG1pZGRsZQIICAAAAAAAAAAAZAAAAAAAAABVAAAAAAAAAAEAAAADEBMTAQAAAPv///8EAAAAdGFpbAIICAAAAAAAAAAAZAAAAAAAAAACCAgKAAAAAAAAAGQAAAAAAAAA");
        var file = MemoryPackSerializer.Deserialize<DavMultipartFile>(bytes)!;
        var meta = MemoryPackSerializer.Deserialize<DavMultipartFile>(MemoryPackSerializer.Serialize(file))!.Metadata;

        Assert.True(meta.IsLazy);
        Assert.Equal("a.mkv", meta.PathInArchive);
        Assert.Equal("head", Assert.Single(Assert.Single(meta.FileParts).SegmentIds));
        Assert.Equal(["middle", "tail"], meta.PendingParts.Select(p => p.SegmentIds.Single()));
        Assert.Equal(90, meta.PendingParts[1].EstimatedDataSize);
        Assert.Equal(new LongRange(0, 100), meta.PendingParts[1].SegmentIdByteRange);
        Assert.Null(meta.ExpectedRarFileSize);
    }

    [Fact]
    public void CurrentMetadataRetainsHeaderEvidence()
    {
        var file = new DavMultipartFile
        {
            Metadata = new() { ExpectedRarFileSize = 5_000_000_000, RarHeaderIdentity = "fingerprint" }
        };
        var bytes = MemoryPackSerializer.Serialize(file);
        var meta = MemoryPackSerializer.Deserialize<DavMultipartFile>(bytes)!.Metadata;

        Assert.Equal(5_000_000_000, meta.ExpectedRarFileSize);
        Assert.Equal("fingerprint", meta.RarHeaderIdentity);
    }

    [Fact]
    public void PendingHeaderPrefixSurvivesBlobRoundTrip()
    {
        var source = new DavMultipartFile
        {
            Id = Guid.NewGuid(),
            Metadata = new DavMultipartFile.Meta
            {
                IsLazy = true,
                PendingParts =
                [
                    new DavMultipartFile.PendingPart
                    {
                        SegmentIds = ["segment"],
                        SegmentIdByteRange = LongRange.FromStartAndSize(0, 100),
                        EstimatedDataSize = 90,
                        HeaderPrefix = [1, 2, 3, 4],
                    },
                ],
            },
        };

        var bytes = MemoryPackSerializer.Serialize(source);
        var roundTripped = MemoryPackSerializer.Deserialize<DavMultipartFile>(bytes);

        Assert.NotNull(roundTripped);
        Assert.Equal([1, 2, 3, 4], roundTripped.Metadata.PendingParts[0].HeaderPrefix);
    }

    [Fact]
    public void PendingHeaderPrefixDefaultsToNullForOlderBlobs()
    {
        var legacy = new LegacyPendingPart
        {
            SegmentIds = ["segment"],
            SegmentIdByteRange = LongRange.FromStartAndSize(0, 100),
            EstimatedDataSize = 90,
        };

        var bytes = MemoryPackSerializer.Serialize(legacy);
        var current = MemoryPackSerializer.Deserialize<DavMultipartFile.PendingPart>(bytes);

        Assert.NotNull(current);
        Assert.Equal(["segment"], current.SegmentIds);
        Assert.Equal(90, current.EstimatedDataSize);
        Assert.Null(current.HeaderPrefix);
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LegacyPendingPart
    {
        [MemoryPackOrder(0)]
        public string[] SegmentIds { get; set; } = [];

        [MemoryPackOrder(1)]
        public LongRange? SegmentIdByteRange { get; set; }

        [MemoryPackOrder(2)]
        public long EstimatedDataSize { get; set; }
    }
}
