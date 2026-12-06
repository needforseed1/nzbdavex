using System.Security.Cryptography;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Streams;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Streams;

public class NzbSeekRecoveryTests
{
    private const long ActualSize = 103809024;
    private const long StoredSize = 98738536;
    private const long FailedOffset = 95984824;

    [Theory]
    [InlineData(0)]
    [InlineData(1433600)]
    public async Task HistoricalVolumeLengthRecoversExactPlaybackSeekWithoutExposingTrailer(long readAhead)
    {
        var client = new VolumeClient(ActualSize, 716800);
        await using var stream = new NzbFileStream(client.Ids, StoredSize, client, readAhead);
        stream.Position = FailedOffset;
        var bytes = new byte[1024];
        await stream.ReadExactlyAsync(bytes);
        Assert.Equal(Expected(FailedOffset, bytes.Length), bytes);
        Assert.Contains(144, client.HeaderProbes); // Final-segment confirmation.
        Assert.Equal(StoredSize, stream.Length);

        stream.Position = StoredSize - 17;
        Assert.Equal(17, await stream.ReadAsync(bytes));
        Assert.Equal(Expected(StoredSize - 17, 17), bytes[..17]);
        Assert.Equal(0, await stream.ReadAsync(bytes));
        Assert.Equal(StoredSize, stream.Position);
    }

    [Fact]
    public async Task RecoveryPreservesMultipartPayloadBoundaries()
    {
        var client = new VolumeClient(ActualSize, 716800);
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, StoredSize), FilePartByteRange = new(286, StoredSize) },
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, ActualSize), FilePartByteRange = new(0, 64) },
        ] } };
        await using var stream = new DavMultipartFileStream(file, client, 0, null);
        stream.Position = FailedOffset - 286;
        var bytes = new byte[64];
        await stream.ReadExactlyAsync(bytes);
        Assert.Equal(Expected(FailedOffset, 64), bytes);
        stream.Position = StoredSize - 286 - 32;
        await stream.ReadExactlyAsync(bytes);
        Assert.Equal(Expected(StoredSize - 32, 32).Concat(Expected(0, 32)), bytes);
    }

    [Fact]
    public async Task RecoveryPreservesEncryptedPayloadAndUnalignedSeek()
    {
        const int payloadStart = 288;
        const int payloadLength = 987088;
        var plain = Expected(0, payloadLength);
        using var aes = Aes.Create();
        aes.Key = new byte[32];
        aes.IV = new byte[16];
        var cipher = aes.EncryptCbc(plain, aes.IV, PaddingMode.None);
        var volume = new byte[1038096];
        cipher.CopyTo(volume, payloadStart);
        var client = new VolumeClient(volume.Length, 7168) { Data = volume };
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, payloadStart + payloadLength),
                FilePartByteRange = new(payloadStart, payloadStart + payloadLength) },
        ] } };
        await using var stream = new AesDecoderStream(new DavMultipartFileStream(file, client, 0, null),
            new AesParams { Key = aes.Key, Iv = aes.IV, DecodedSize = payloadLength });
        stream.Position = 959553;
        var result = new byte[2048];
        await stream.ReadExactlyAsync(result);
        Assert.Equal(plain[959553..(959553 + result.Length)], result);
        Assert.Contains(144, client.HeaderProbes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("invalid-final")]
    [InlineData("inconsistent-target")]
    [InlineData("gap")]
    public async Task RecoveryDoesNotAcceptMissingOrInconsistentHeaders(string failure)
    {
        var client = new VolumeClient(ActualSize, 716800) { Failure = failure };
        await using var stream = new NzbFileStream(client.Ids, StoredSize, client, 0);
        stream.Position = FailedOffset;
        var error = await Record.ExceptionAsync(() => stream.ReadAsync(new byte[1]).AsTask());
        if (failure == "missing") Assert.IsType<UsenetArticleNotFoundException>(error);
        else if (failure == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<SeekPositionNotFoundException>(error);
        Assert.Equal(FailedOffset, stream.Position);
        Assert.Equal(StoredSize, stream.Length);
        Assert.Equal(1, client.HeaderProbes.Count(x => x == 144));
    }

    [Fact]
    public async Task HealthySeekDoesNotProbeTheFinalSegment()
    {
        var client = new VolumeClient(ActualSize, 716800);
        await using var stream = new NzbFileStream(client.Ids, ActualSize, client, 0);
        stream.Position = FailedOffset;
        var result = new byte[128];
        await stream.ReadExactlyAsync(result);
        Assert.Equal(Expected(FailedOffset, result.Length), result);
        Assert.Empty(client.HeaderProbes);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(14336, false)]
    [InlineData(0, true)]
    [InlineData(14336, true)]
    public async Task UndersizedImportedVolumePreservesBytesAcrossCutoffAndVolumeBoundary(long readAhead, bool encrypted)
    {
        const int payloadStart = 288;
        const int payloadLength = 200000;
        const int cutoff = 6580;
        var plain = Expected(0, payloadLength);
        using var aes = Aes.Create();
        aes.Key = new byte[32];
        aes.IV = new byte[16];
        var payload = encrypted ? aes.EncryptCbc(plain, aes.IV, PaddingMode.None) : plain;
        var volume = new byte[208000];
        payload.CopyTo(volume, payloadStart);
        var client = new VolumeClient(volume.Length, 7168) { Data = volume, VaryTotals = true, FakeTotalParts = 908 };
        var firstLength = encrypted ? payloadLength - 64 : payloadLength;
        var secondStart = encrypted ? payloadStart + firstLength : payloadStart;
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, cutoff),
                FilePartByteRange = new(payloadStart, payloadStart + firstLength) },
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, volume.Length),
                FilePartByteRange = new(secondStart, secondStart + 64) },
        ] } };
        await using var multipart = new DavMultipartFileStream(file, client, readAhead, null);
        await using Stream stream = encrypted
            ? new AesDecoderStream(multipart, new AesParams { Key = aes.Key, Iv = aes.IV, DecodedSize = payloadLength })
            : multipart;
        var sequential = new byte[payloadLength];
        await stream.ReadExactlyAsync(sequential);
        Assert.Equal(plain, sequential);
        foreach (var offset in new[] { cutoff - payloadStart - 17, cutoff + 117, payloadLength - 97 })
        {
            stream.Position = offset;
            var result = new byte[97];
            await stream.ReadExactlyAsync(result);
            Assert.Equal(plain[offset..(offset + result.Length)], result);
        }
        Assert.Equal(firstLength + 64, multipart.Length);
        Assert.Equal(cutoff, file.Metadata.FileParts[0].SegmentIdByteRange.Count); // No database rewrite.
        if (!encrypted)
        {
            multipart.Position = payloadLength - 32;
            var boundary = new byte[96];
            await multipart.ReadExactlyAsync(boundary);
            Assert.Equal(plain[^32..].Concat(plain[..64]), boundary);
            Assert.Equal(0, await multipart.ReadAsync(new byte[1]));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cancelled")]
    [InlineData("short-final")]
    [InlineData("overflow-final")]
    public async Task UndersizedImportDoesNotHideInvalidOrUnavailableFinalArticle(string failure)
    {
        var client = new VolumeClient(208000, 7168) { Failure = failure };
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, 6580),
                FilePartByteRange = new(288, 200288) },
        ] } };
        await using var stream = new DavMultipartFileStream(file, client, 0, null);
        var error = await Record.ExceptionAsync(() => stream.ReadAsync(new byte[1]).AsTask());
        if (failure == "missing") Assert.IsType<UsenetArticleNotFoundException>(error);
        else if (failure == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<InvalidDataException>(error);
        Assert.Equal(0, stream.Position);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(14336, true)]
    public async Task DisagreeingYencFileSizeHeadersWithMissingTrailerStillRecoverSeek(long readAhead, bool encrypted)
    {
        // Stored SegmentIdByteRange covers payloadEnd (so RarVolumeBounds leaves
        // it unchanged) but omits the RAR end trailer, while yEnc FileSize headers
        // disagree with PartOffset + PartSize across valid contiguous segments.
        const int payloadStart = 288;
        const int payloadLength = 200000;
        var plain = Expected(0, payloadLength);
        using var aes = Aes.Create();
        aes.Key = new byte[32];
        aes.IV = new byte[16];
        var payload = encrypted ? aes.EncryptCbc(plain, aes.IV, PaddingMode.None) : plain;
        var volume = new byte[208000];
        payload.CopyTo(volume, payloadStart);
        var client = new VolumeClient(volume.Length, 7168) { Data = volume, VaryTotals = true, FakeTotalParts = 908 };
        var storedSize = payloadStart + payloadLength;
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, storedSize),
                FilePartByteRange = new(payloadStart, storedSize) },
        ] } };
        await using var multipart = new DavMultipartFileStream(file, client, readAhead, null);
        await using Stream stream = encrypted
            ? new AesDecoderStream(multipart, new AesParams { Key = aes.Key, Iv = aes.IV, DecodedSize = payloadLength })
            : multipart;

        var offset = payloadLength - 97;
        stream.Position = offset;
        var result = new byte[97];
        await stream.ReadExactlyAsync(result);
        Assert.Equal(plain[offset..], result);
        Assert.Contains(client.Ids.Length - 1, client.HeaderProbes);
    }

    [Fact]
    public async Task RecoveredVolumeSizeHintAvoidsRepeatFinalSegmentProbeOnSubsequentStreams()
    {
        const int payloadStart = 288;
        const int payloadLength = 200000;
        var plain = Expected(0, payloadLength);
        var volume = new byte[208000];
        plain.CopyTo(volume, payloadStart);
        var client = new VolumeClient(volume.Length, 7168) { Data = volume, VaryTotals = true, FakeTotalParts = 908 };
        var storedSize = payloadStart + payloadLength;
        var file = new DavMultipartFile { Metadata = new() { FileParts = [
            new() { SegmentIds = client.Ids, SegmentIdByteRange = new(0, storedSize),
                FilePartByteRange = new(payloadStart, storedSize) },
        ] } };

        var offset = payloadLength - 97;
        var first = new byte[97];
        await using (var s1 = new DavMultipartFileStream(file, client, 0, null))
        {
            s1.Position = offset;
            await s1.ReadExactlyAsync(first);
        }
        Assert.Equal(plain[offset..], first);
        Assert.Contains(client.Ids.Length - 1, client.HeaderProbes);

        // Second HTTP range request reuses the cached DavMultipartFile part
        // SegmentIds array and hits the fast path directly without re-probing.
        client.HeaderProbes.Clear();
        var second = new byte[97];
        await using (var s2 = new DavMultipartFileStream(file, client, 0, null))
        {
            s2.Position = offset;
            await s2.ReadExactlyAsync(second);
        }
        Assert.Equal(plain[offset..], second);
        Assert.Empty(client.HeaderProbes);
    }

    private static byte[] Expected(long offset, int count) =>
        Enumerable.Range(0, count).Select(i => (byte)((offset + i) % 251)).ToArray();

    private sealed class VolumeClient(long size, int segmentSize) : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = Enumerable.Range(0, (int)((size + segmentSize - 1) / segmentSize))
            .Select(i => i.ToString()).ToArray();
        public List<int> HeaderProbes { get; } = [];
        public string? Failure { get; init; }
        public byte[]? Data { get; init; }
        public bool VaryTotals { get; init; }
        public int? FakeTotalParts { get; init; }

        private UsenetYencHeader Header(int index) => new() {
            FileName = "volume.rar", FileSize = VaryTotals ? 6580 + index * 113 : size,
            PartOffset = (long)index * segmentSize,
            PartSize = Math.Min(segmentSize, size - (long)index * segmentSize),
            PartNumber = index + 1, TotalParts = FakeTotalParts ?? Ids.Length, LineLength = 128,
        };

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var index = int.Parse(id);
            HeaderProbes.Add(index);
            if (index == Ids.Length - 1 && Failure == "missing") throw new UsenetArticleNotFoundException(id);
            if (index == Ids.Length - 1 && Failure == "cancelled") throw new OperationCanceledException();
            var h = Header(index);
            if (index == Ids.Length - 1 && Failure == "invalid-final") h.PartSize--;
            if (index == Ids.Length - 1 && Failure == "short-final") { h.PartOffset = 100; h.PartSize = 10; }
            if (index == Ids.Length - 1 && Failure == "overflow-final") h.PartOffset = long.MaxValue;
            if (index == 133 && Failure == "inconsistent-target") h.FileSize++;
            if (index == 133 && Failure == "gap") h.PartSize = 1;
            return Task.FromResult(h);
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var h = Header(int.Parse((string)id));
            var data = Data is null ? Expected(h.PartOffset, (int)h.PartSize)
                : Data[(int)h.PartOffset..(int)(h.PartOffset + h.PartSize)];
            return Task.FromResult(new UsenetDecodedBodyResponse { SegmentId = id, ResponseCode = 222,
                ResponseMessage = "test", Stream = new CachedYencStream(h, new MemoryStream(data)) });
        }

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id, CancellationToken ct) =>
            Task.FromResult(new UsenetExclusiveConnection(null));
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, UsenetExclusiveConnection connection,
            CancellationToken ct) => DecodedBodyAsync(id, ct);
        public override int PipeliningDepth => 0;
    }
}
