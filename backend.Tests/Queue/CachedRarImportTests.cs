using System.Security.Cryptography;
using MemoryPack;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.FileAggregators;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Queue;

public class CachedRarImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FullVerificationIncludesEveryRequiredVolumeArticleRegardlessOfCachedHeaders(bool hasCachedHeaders)
    {
        var files = new[]
        {
            File("release.part001.rar", true, "first-header", "first-middle", "first-tail"),
            File("obfuscated-volume", true, "middle-header", "missing-middle", "duplicate"),
            File("release.part003.rar", true, "last-header", "duplicate", "last-tail"),
            File("feature.mkv", false, "direct-media"),
            File("subtitles.srt", false, "excluded-subtitle"),
            File("sample.mkv", false, "excluded-sample"),
            File("release.vol00+01.par2", false, "excluded-par2"),
            File("release.nfo", false, "excluded-nfo"),
            File("excluded.part004.rar", true, "archived-media"),
            File("excluded.7z.001", false, "7z-media"),
            File("excluded.mkv.001", false, "split-media"),
        };

        var required = QueueItemProcessor.GetRequiredHealthSegmentIds(files,
            ["sample.*", "*.par2", "*.nfo", "excluded.*"]);

        Assert.Equal(new[]
        {
            "first-header", "first-middle", "first-tail",
            "middle-header", "missing-middle", "duplicate",
            "last-header", "duplicate", "last-tail", "direct-media",
            "archived-media", "7z-media", "split-media",
        }, required);

        GetFileInfosStep.FileInfo File(string name, bool isRar, params string[] ids)
        {
            var nzb = new NzbFile { Subject = name };
            nzb.Segments.AddRange(ids.Select(id => new NzbSegment { MessageId = id, Bytes = 100 }));
            return new GetFileInfosStep.FileInfo
            {
                NzbFile = nzb, FileName = name, IsRar = isRar, ReleaseDate = DateTimeOffset.UnixEpoch,
                First16KB = hasCachedHeaders ? [0x52, 0x61, 0x72, 0x21] : null,
            };
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)] // RAR3 payload representation
    [InlineData(256)] // RAR5 payload representation
    public async Task CompleteMappingPreservesMetadataAndBytesAcrossReloadAndVolumeSeeks(int keyBits)
    {
        var fixture = CreateFixture(keyBits);
        using var context = CreateContext();
        var mount = MountDirectory();
        new RarAggregator(new DavDatabaseClient(context), mount, checkedFullHealth: true)
            .UpdateDatabase([fixture.Result]);

        var imported = Assert.Single(context.BlobMultipartFiles);
        var item = Assert.Single(context.Items.Local);
        Assert.Equal("Feature Film.mkv", item.Name);
        Assert.Equal(mount.Id, item.ParentId);
        Assert.Equal(fixture.Bytes.Length, item.FileSize);
        Assert.Equal(fixture.Result.ReleaseDate, item.ReleaseDate);
        Assert.Equal(mount.HistoryItemId, item.HistoryItemId);
        Assert.Equal(mount.HistoryItemId, item.NzbBlobId);
        Assert.Equal(imported.Id, item.FileBlobId);
        // Full import verification covers every RAR volume (including pending parts),
        // so verified imports record their initial health check and schedule.
        Assert.NotNull(item.LastHealthCheck);
        Assert.NotNull(item.NextHealthCheck);

        var reloaded = MemoryPackSerializer.Deserialize<DavMultipartFile>(
            MemoryPackSerializer.Serialize(imported));
        Assert.NotNull(reloaded);
        Assert.Equal(imported.Id, reloaded.Id);
        Assert.False(reloaded.Metadata.IsLazy);
        Assert.Empty(reloaded.Metadata.PendingParts);
        Assert.Equal(fixture.Result.PathInArchive, reloaded.Metadata.PathInArchive);
        Assert.Equal(fixture.Result.Password, reloaded.Metadata.ArchivePassword);
        Assert.Equal(3, reloaded.Metadata.FileParts.Length);
        for (var i = 0; i < reloaded.Metadata.FileParts.Length; i++)
        {
            var expected = fixture.Result.CompleteFileParts![i];
            var actual = reloaded.Metadata.FileParts[i];
            Assert.Equal(expected.SegmentIds, actual.SegmentIds);
            Assert.Equal(expected.SegmentIdByteRange, actual.SegmentIdByteRange);
            Assert.Equal(expected.FilePartByteRange, actual.FilePartByteRange);
        }
        if (keyBits != 0)
        {
            Assert.Equal(fixture.Result.AesParams!.Key, reloaded.Metadata.AesParams!.Key);
            Assert.Equal(fixture.Result.AesParams.Iv, reloaded.Metadata.AesParams.Iv);
            Assert.Equal(fixture.Bytes.Length, reloaded.Metadata.AesParams.DecodedSize);
        }

        foreach (var file in new[] { imported, reloaded })
        {
            using var client = new VolumeClient(fixture.Volumes);
            var multipart = new DavMultipartFileStream(file, client, readAheadBytes: 0, resolver: null);
            await using Stream stream = file.Metadata.AesParams is { } aes
                ? new AesDecoderStream(multipart, aes)
                : multipart;
            Assert.Equal(fixture.Bytes.Length, stream.Length);
            var all = new byte[fixture.Bytes.Length];
            await stream.ReadExactlyAsync(all);
            Assert.Equal(fixture.Bytes, all);
            Assert.Equal(0, await stream.ReadAsync(new byte[1]));

            // Cross every volume edge, restart on each edge, and seek backwards
            // to non-AES-aligned offsets after reading the complete file.
            foreach (var start in new[] { 0, 1, 15, 17, 61, 64, 65, 157, 160, 161, 223 })
            {
                stream.Position = start;
                var actual = new byte[Math.Min(35, fixture.Bytes.Length - start)];
                await stream.ReadExactlyAsync(actual);
                Assert.Equal(fixture.Bytes[start..(start + actual.Length)], actual);
                Assert.Equal(start + actual.Length, stream.Position);
            }
            Assert.Equal(0, client.HeaderCalls);
            Assert.Contains("volume-1", client.BodyReads);
            Assert.Contains("volume-2", client.BodyReads);
            Assert.Contains("volume-3", client.BodyReads);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void UnavailableOrUnverifiedMappingRetainsOriginalLazyBlob(bool checkedHealth, bool hasMapping)
    {
        var fixture = CreateFixture(256);
        if (!hasMapping) fixture.Result.CompleteFileParts = null;
        using var context = CreateContext();
        new RarAggregator(new DavDatabaseClient(context), MountDirectory(), checkedHealth)
            .UpdateDatabase([fixture.Result]);

        var imported = Assert.Single(context.BlobMultipartFiles);
        var reloaded = MemoryPackSerializer.Deserialize<DavMultipartFile>(MemoryPackSerializer.Serialize(imported));
        Assert.NotNull(reloaded);
        Assert.True(reloaded.Metadata.IsLazy);
        Assert.Single(reloaded.Metadata.FileParts);
        Assert.Equal(fixture.Result.FirstPart.FilePartByteRange,
            reloaded.Metadata.FileParts[0].FilePartByteRange);
        Assert.Equal(fixture.Result.PendingParts.Length, reloaded.Metadata.PendingParts.Length);
        for (var i = 0; i < fixture.Result.PendingParts.Length; i++)
        {
            var expected = fixture.Result.PendingParts[i];
            var actual = reloaded.Metadata.PendingParts[i];
            Assert.Equal(expected.HeaderPrefix, actual.HeaderPrefix);
            Assert.Equal(expected.SegmentIds, actual.SegmentIds);
            Assert.Equal(expected.SegmentIdByteRange, actual.SegmentIdByteRange);
            Assert.Equal(expected.EstimatedDataSize, actual.EstimatedDataSize);
        }
    }

    [Fact]
    public void SampledImportHandsOffNetworkPrefixesByBlobIdWithoutPersistingThem()
    {
        var fixture = CreateFixture(256);
        fixture.Result.CompleteFileParts = null;
        var pending = fixture.Result.PendingParts[0];
        var id = pending.SegmentIds[0];
        var bytes = pending.HeaderPrefix!;
        pending.HeaderPrefix = null;
        fixture.Result.PrefetchedPrefixes = new Dictionary<string, byte[]> { [id] = bytes };
        using var context = CreateContext();
        new RarAggregator(new DavDatabaseClient(context), MountDirectory(),
            checkedFullHealth: false, allowCompleteLazyMap: true).UpdateDatabase([fixture.Result]);

        var blob = Assert.Single(context.BlobMultipartFiles);
        var reloaded = MemoryPackSerializer.Deserialize<DavMultipartFile>(MemoryPackSerializer.Serialize(blob))!;
        Assert.True(reloaded.Metadata.IsLazy);
        Assert.Null(reloaded.Metadata.PendingParts[0].HeaderPrefix);
        Assert.Equal(bytes, DeferredRarPrefixWarmup.Find(reloaded.Id, id));
        Assert.Null(Assert.Single(context.Items.Local).LastHealthCheck);
    }

    [Fact]
    public void SampledHealthCompletionAppliesValidatedCompleteMapWithoutStampingFullHealth()
    {
        var fixture = CreateFixture(256);
        using var context = CreateContext();
        new RarAggregator(
                new DavDatabaseClient(context),
                MountDirectory(),
                checkedFullHealth: false,
                allowCompleteLazyMap: true)
            .UpdateDatabase([fixture.Result]);

        var imported = Assert.Single(context.BlobMultipartFiles);
        var item = Assert.Single(context.Items.Local);
        Assert.False(imported.Metadata.IsLazy);
        Assert.Empty(imported.Metadata.PendingParts);
        Assert.Equal(3, imported.Metadata.FileParts.Length);
        Assert.Null(item.LastHealthCheck);
    }

    private static DavDatabaseContext CreateContext() => new(
        new DbContextOptionsBuilder<DavDatabaseContext>().UseSqlite("Data Source=:memory:").Options);

    private static DavItem MountDirectory() => new()
    {
        Id = Guid.NewGuid(), Name = "Release", Path = "/content/Release",
        Type = DavItem.ItemType.Directory, SubType = DavItem.ItemSubType.Directory,
        HistoryItemId = Guid.NewGuid(),
    };

    private static Fixture CreateFixture(int keyBits)
    {
        var bytes = Enumerable.Range(0, 237).Select(i => (byte)(i * 37 + i / 7)).ToArray();
        AesParams? aesParams = null;
        var packed = bytes;
        if (keyBits != 0)
        {
            aesParams = new AesParams
            {
                DecodedSize = bytes.Length,
                Key = Enumerable.Range(1, keyBits / 8).Select(i => (byte)i).ToArray(),
                Iv = Enumerable.Range(31, 16).Select(i => (byte)i).ToArray(),
            };
            using var aes = Aes.Create();
            aes.Key = aesParams.Key;
            var padded = new byte[(bytes.Length + 15) / 16 * 16];
            bytes.CopyTo(padded, 0);
            packed = aes.EncryptCbc(padded, aesParams.Iv, PaddingMode.None);
        }

        var parts = new List<DavMultipartFile.FilePart>();
        var volumes = new Dictionary<string, byte[]>();
        var offset = 0;
        foreach (var length in new[] { 64, 96, packed.Length - 160 })
        {
            var id = $"volume-{parts.Count + 1}";
            var headerLength = 37 + parts.Count * 13;
            var volume = Enumerable.Repeat((byte)0xFE, headerLength + length + 21).ToArray();
            packed.AsSpan(offset, length).CopyTo(volume.AsSpan(headerLength));
            volumes.Add(id, volume);
            parts.Add(new DavMultipartFile.FilePart
            {
                SegmentIds = [id], SegmentIdByteRange = new LongRange(0, volume.Length),
                FilePartByteRange = LongRange.FromStartAndSize(headerLength, length),
            });
            offset += length;
        }
        return new Fixture(new LazyRarProcessor.Result
        {
            PathInArchive = "Feature Film.mkv", TotalFileSize = bytes.Length,
            ArchiveName = "release", Password = keyBits == 0 ? null : "test password",
            AesParams = aesParams, FirstPart = parts[0], CompleteFileParts = parts.ToArray(),
            ReleaseDate = DateTimeOffset.FromUnixTimeSeconds(1234567890),
            PendingParts = parts.Skip(1).Select((part, index) => new DavMultipartFile.PendingPart
            {
                SegmentIds = part.SegmentIds.ToArray(), SegmentIdByteRange = part.SegmentIdByteRange with { },
                EstimatedDataSize = index == 0 ? 80 : bytes.Length - 144,
                HeaderPrefix = volumes[part.SegmentIds[0]][..16],
            }).ToArray(),
        }, bytes, volumes);
    }

    private sealed record Fixture(LazyRarProcessor.Result Result, byte[] Bytes, Dictionary<string, byte[]> Volumes);

    internal sealed class VolumeClient(Dictionary<string, byte[]> volumes) : NntpClient
    {
        public int HeaderCalls { get; private set; }
        public List<string> BodyReads { get; } = [];

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var id = segmentId.ToString();
            BodyReads.Add(id);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = segmentId, ResponseCode = 222, ResponseMessage = "body follows",
                Stream = new CachedBody(volumes[id]),
            });
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, cancellationToken);

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
        {
            HeaderCalls++;
            throw new InvalidOperationException("Exact stored volume bounds should not need repair.");
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class CachedBody(byte[] bytes) : YencStream(Stream.Null)
    {
        private readonly MemoryStream _body = new(bytes, writable: false);
        public override ValueTask<UsenetYencHeader?> GetYencHeadersAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<UsenetYencHeader?>(new UsenetYencHeader
            {
                FileName = "volume.rar", FileSize = bytes.Length, PartSize = bytes.Length,
                PartOffset = 0, PartNumber = 1, TotalParts = 1, LineLength = 128,
            });
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _body.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _body.ReadAsync(buffer, offset, count, cancellationToken);
    }
}
