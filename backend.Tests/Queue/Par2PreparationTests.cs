using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._2.GetPar2FileDescriptors;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Queue;

public class Par2PreparationTests
{
    [Fact]
    public async Task ObfuscatedParityIdentifiesVideoWithoutPublishingIndexOrRecoveryVolumes()
    {
        using var client = new SyntheticNntpClient();
        var video = SyntheticRarArchiveBuilder.CreateDeterministicBytes(48_000, 3);
        var media = client.AddFile("xQ6jL8cAYMvTyq1o", video, 16_384, "media");
        var index = client.AddFile("bA9xq4uYKfhx0e3p",
            SyntheticRarArchiveBuilder.BuildPar2Index([("Episode.mkv", video)]), 1024, "index");
        var parity = client.AddFile("p4QpcDPuEAxSTmjA83rqINz97qlXzS0m",
            Packet("PAR 2.0\0RecvSlic", new byte[48_000]), 16_384, "parity");
        var subtitle = client.AddFile("Episode.srt", "1\n00:00:01,000 --> 00:00:02,000\nHello"u8.ToArray(), 1024, "sub");
        var audio = client.AddFile("Episode.flac", new byte[256], 1024, "audio");
        await using var harness = await QueueImportHarness.CreateAsync(true, ensureArticleExistenceCategories: "tv");

        var history = await harness.ImportNzbAsync(client, [parity, media, subtitle, index, audio]);

        Assert.True(history.DownloadStatus == HistoryItem.DownloadStatusOption.Completed, history.FailMessage);
        var mounted = await harness.GetPublishedFilesAsync(history.Id);
        Assert.Equal(["Episode.flac", "Episode.mkv", "Episode.srt"], mounted.Select(file => file.Name));
        Assert.Equal(video.Length, mounted.Single(file => file.Name == "Episode.mkv").FileSize);
        Assert.DoesNotContain(client.StatChecks, id => id.StartsWith("parity-") || id.StartsWith("index-"));
    }

    [Fact]
    public async Task IndependentIndexesContributeDescriptorsWithoutRepeatingPackets()
    {
        var first = Descriptor("episode1.mkv", 101);
        var second = Descriptor("episode2.mkv", 102, set: 1);
        using var client = new CachedRarImportTests.VolumeClient(new());

        var descriptors = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(
            [.. Files(first, first.Length), .. Files(second, second.Length), .. Files(first, first.Length)], client);

        Assert.Equal(["episode1.mkv", "episode2.mkv"], descriptors.Select(d => d.FileName));
        Assert.Empty(client.BodyReads);
    }

    [Fact]
    public async Task OnlySmallestOversizedFilePerRecoverySetIsDownloaded()
    {
        using var client = new SyntheticNntpClient();
        var recovery = client.AddFile("obfuscated1", Packet("PAR 2.0\0RecvSlic", new byte[48_000]), 65536, "recovery");
        var index = client.AddFile("obfuscated2",
            Join(Packet("PAR 2.0\0Main", new byte[20_000]), Descriptor("movie.mkv", 100)), 65536, "index");
        var other = client.AddFile("obfuscated3",
            Join(Descriptor("other.mkv", 100, set: 1), Packet("PAR 2.0\0Main", new byte[24_000])), 65536, "other");
        var files = await FetchFirstSegmentsStep.FetchFirstSegments(
            [recovery, other, index], client, new ConfigManager(), CancellationToken.None);
        var probeReads = client.BodyReads.Count;

        var descriptors = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(files, client);

        Assert.Equal(["movie.mkv", "other.mkv"], descriptors.Select(d => d.FileName));
        Assert.Equal([index.Segments[0].MessageId, other.Segments[0].MessageId], client.BodyReads.Skip(probeReads));
    }

    [Fact]
    public async Task CorruptDescriptorIsSkippedWithoutLosingFollowingPacket()
    {
        var damaged = Descriptor("damaged.mkv", 42);
        damaged[96] ^= 1; // First 16 KiB digest inside a now invalid packet.
        using var stream = new MemoryStream(Join(damaged, Descriptor("good.mkv", 42)));
        Assert.Equal("good.mkv", Assert.Single(await ReadAll(stream)).FileName);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MissingMiddleOrLastIndexArticleDoesNotDiscardAnotherIndex(int missing)
    {
        using var client = new SyntheticNntpClient();
        var incomplete = client.AddFile("incomplete.par2", Descriptor("damaged.mkv", 42), 64, "incomplete");
        var complete = client.AddFile("complete.par2", Descriptor("good.mkv", 42, set: 1), 512, "complete");
        var files = await FetchFirstSegmentsStep.FetchFirstSegments(
            [incomplete, complete], client, new ConfigManager(), CancellationToken.None);
        client.OnBodyRead = id => id == incomplete.Segments[missing].MessageId
            ? new UsenetArticleNotFoundException(id) : null;

        var descriptors = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(files, client);

        Assert.Contains(incomplete.Segments[missing].MessageId, client.BodyReads);
        Assert.Equal("good.mkv", Assert.Single(descriptors).FileName);
    }

    [Fact]
    public async Task CompleteRetainedIndexAvoidsProviderReadsAndMatchesStreamFallback()
    {
        var bytes = Join(Packet("PAR 2.0\0Main", new byte[16]), Descriptor("folder/movie.mkv", 123456789));
        using var cachedClient = new CachedRarImportTests.VolumeClient(new() { ["index"] = bytes });
        var cached = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(Files(bytes, bytes.Length), cachedClient);
        Assert.Empty(cachedClient.BodyReads);
        Assert.Equal(0, cachedClient.HeaderCalls);
        var descriptor = Assert.Single(cached);
        Assert.Equal("folder/movie.mkv", descriptor.FileName);
        Assert.Equal(123456789UL, descriptor.FileLength);

        // A prefix ending on a valid packet boundary still cannot prove the
        // whole index has been read: its later descriptor must not be lost.
        using var fallbackClient = new CachedRarImportTests.VolumeClient(new() { ["index"] = bytes });
        var fallback = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(Files(bytes[..80], bytes.Length), fallbackClient);
        Assert.Equal(new[] { "index" }, fallbackClient.BodyReads);
        AssertSame(descriptor, Assert.Single(fallback));
    }

    [Fact]
    public async Task NonzeroFirstPartOffsetCannotUseRetainedIndexAsCompleteFile()
    {
        var bytes = Descriptor("movie.mkv", 42);
        using var client = new CachedRarImportTests.VolumeClient(new() { ["index"] = bytes });
        var descriptors = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(Files(bytes, bytes.Length, offset: 1), client);
        Assert.Equal(new[] { "index" }, client.BodyReads);
        Assert.Equal("movie.mkv", Assert.Single(descriptors).FileName);
    }

    [Fact]
    public async Task CancelledPreparationDoesNotReadProvider()
    {
        var bytes = Descriptor("movie.mkv", 42);
        using var client = new CachedRarImportTests.VolumeClient(new() { ["index"] = bytes });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GetPar2FileDescriptorsStep.GetPar2FileDescriptors(Files(bytes, bytes.Length), client, cancellation.Token));
        Assert.Empty(client.BodyReads);
    }

    [Fact]
    public async Task LargeIgnoredPacketUsesBoundedReadsAndPreservesFollowingDescriptor()
    {
        var bytes = Join(Packet("PAR 2.0\0RecvSlic", new byte[2 * 1024 * 1024]), Descriptor("movie.mkv", 987));
        using var stream = new ObservedStream(bytes);
        var descriptor = Assert.Single(await ReadAll(stream));
        Assert.Equal("movie.mkv", descriptor.FileName);
        Assert.Equal(987UL, descriptor.FileLength);
        Assert.InRange(stream.MaximumReadSize, 1, 64 * 1024);
        Assert.Equal(bytes.Length, stream.TotalRead);
        Assert.Equal(0, stream.SeekCount);
    }

    [Theory]
    [InlineData(0UL)]
    [InlineData(60UL)]
    [InlineData(65UL)]
    [InlineData(ulong.MaxValue)]
    [InlineData(4096UL)]
    public async Task InvalidPacketLengthStopsBeforeReadingBody(ulong length)
    {
        var bytes = Packet("PAR 2.0\0Main", new byte[16]);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), length);
        using var stream = new ObservedStream(bytes);
        Assert.Empty(await ReadAll(stream));
        Assert.Equal(64, stream.TotalRead);
    }

    [Fact]
    public async Task UndersizedDescriptorIsRejectedWithoutConsumingFollowingPacket()
    {
        using var stream = new ObservedStream(Join(Packet(FileDesc.PacketType, new byte[52]), Descriptor("later.mkv", 10)));
        Assert.Empty(await ReadAll(stream));
        Assert.Equal(64, stream.TotalRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TruncatedPacketBodyDoesNotYieldPartialDescriptor(bool ignored)
    {
        var packet = ignored ? Packet("PAR 2.0\0Main", new byte[1024]) : Descriptor("movie.mkv", 42);
        using var stream = new ObservedStream(packet[..^4], advertisedLength: packet.Length);
        Assert.Empty(await ReadAll(stream));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 64)]
    [InlineData(true, 64)]
    [InlineData(true, 65600)]
    public async Task CancellationDuringHeaderOrBodyReadPropagates(bool ignored, int cancelAt)
    {
        var bytes = ignored ? Packet("PAR 2.0\0Main", new byte[2 * 1024 * 1024]) : Descriptor("movie.mkv", 42);
        using var cancellation = new CancellationTokenSource();
        using var stream = new ObservedStream(bytes, beforeRead: position =>
        {
            if (position >= cancelAt) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadAll(stream, cancellation.Token));
        Assert.True(cancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellationBetweenYieldedDescriptorsPropagates()
    {
        using var stream = new MemoryStream(Join(Descriptor("one.mkv", 1), Descriptor("two.mkv", 2)));
        using var cancellation = new CancellationTokenSource();
        await using var enumerator = Par2.ReadFileDescriptions(stream, cancellation.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
    }

    private static async Task<List<FileDesc>> ReadAll(Stream stream, CancellationToken ct = default)
    {
        var result = new List<FileDesc>();
        await foreach (var descriptor in Par2.ReadFileDescriptions(stream, ct)) result.Add(descriptor);
        return result;
    }

    private static List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> Files(byte[] prefix, int size, long offset = 0) =>
    [
        new()
        {
            NzbFile = new NzbFile { Subject = "index.par2", Segments = { new NzbSegment { MessageId = "index", Bytes = size } } },
            Header = new UsenetYencHeader
            {
                FileName = "index.par2", FileSize = size, PartSize = size - offset, PartOffset = offset,
                PartNumber = 1, TotalParts = 1, LineLength = 128,
            },
            First16KB = prefix, MissingFirstSegment = false, ReleaseDate = DateTimeOffset.UnixEpoch,
        },
    ];

    private static void AssertSame(FileDesc expected, FileDesc actual)
    {
        Assert.Equal(expected.FileName, actual.FileName);
        Assert.Equal(expected.FileLength, actual.FileLength);
        Assert.Equal(expected.FileID, actual.FileID);
        Assert.Equal(expected.FileHash, actual.FileHash);
        Assert.Equal(expected.File16kHash, actual.File16kHash);
    }

    private static byte[] Descriptor(string name, ulong size, byte set = 0)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var body = new byte[56 + (nameBytes.Length + 3) / 4 * 4];
        for (var i = 0; i < 48; i++) body[i] = (byte)(i + 1);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(48), size);
        nameBytes.CopyTo(body, 56);
        return Packet(FileDesc.PacketType, body, set);
    }

    internal static byte[] Packet(string type, byte[] body, byte set = 0)
    {
        var bytes = new byte[64 + body.Length];
        Encoding.ASCII.GetBytes("PAR2\0PKT").CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), (ulong)bytes.Length);
        bytes[32] = set;
        Encoding.ASCII.GetBytes(type).CopyTo(bytes, 48);
        body.CopyTo(bytes, 64);
        MD5.HashData(bytes.AsSpan(32)).CopyTo(bytes, 16);
        return bytes;
    }

    private static byte[] Join(byte[] first, byte[] second) => [.. first, .. second];

    // A seek-capable custom stream represents provider streams whose seek
    // discards data or reopens articles, rather than a cheap local seek.
    private sealed class ObservedStream(byte[] bytes, long? advertisedLength = null, Action<long>? beforeRead = null) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);
        public int MaximumReadSize { get; private set; }
        public long TotalRead { get; private set; }
        public int SeekCount { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => advertisedLength ?? bytes.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            MaximumReadSize = Math.Max(MaximumReadSize, buffer.Length);
            beforeRead?.Invoke(Position);
            ct.ThrowIfCancellationRequested();
            var count = await _inner.ReadAsync(buffer, ct);
            TotalRead += count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin)
        {
            SeekCount++;
            throw new InvalidOperationException("Provider-like streams must discard ignored packets with bounded reads.");
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
