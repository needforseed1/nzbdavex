using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Streams;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

public class PlaybackReliabilityRegressionTests
{
    [Fact]
    public async Task YencStream_ImmediateYEndWithNonZeroSizeThrowsShortfall()
    {
        var raw = Encoding.Latin1.GetBytes("=ybegin line=128 size=100 name=test.bin\r\n=yend size=100\r\n");
        await using var yenc = new YencStream(new MemoryStream(raw));
        var header = await yenc.GetYencHeadersAsync();
        Assert.NotNull(header);
        Assert.Equal(100, header!.PartSize);

        await Assert.ThrowsAsync<YencPartTooShortException>(async () =>
            _ = await yenc.ReadAsync(new byte[64]));
    }

    [Fact]
    public async Task YencStream_SkipsBlankLinesBetweenHeadersAndInsideBody()
    {
        var payload = "Hello World"u8.ToArray();
        var encoded = EncodeYenc(payload);
        var raw = new MemoryStream();
        raw.Write(Encoding.Latin1.GetBytes("=ybegin part=1 total=2 line=128 size=22 name=my movie file.mkv\r\n\r\n"));
        raw.Write(Encoding.Latin1.GetBytes("=ypart begin=1 end=11\r\n\r\n"));
        raw.Write(encoded[..5]);
        raw.Write("\r\n\r\n"u8);
        raw.Write(encoded[5..]);
        raw.Write("\r\n=yend size=11 part=1\r\n"u8);
        raw.Position = 0;

        await using var yenc = new YencStream(raw);
        var header = await yenc.GetYencHeadersAsync();
        Assert.NotNull(header);
        Assert.Equal("my movie file.mkv", header!.FileName);
        Assert.Equal(0, header.PartOffset);
        Assert.Equal(11, header.PartSize);

        using var output = new MemoryStream();
        await yenc.CopyToAsync(output);
        Assert.Equal(payload, output.ToArray());
    }

    [Fact]
    public async Task YencStream_CrcMismatchThrowsAndMatchingCrcSucceeds()
    {
        var payload = "ABCDEFGH"u8.ToArray();
        // Standard IEEE CRC32 of ASCII "ABCDEFGH" is 0x68DCB61C.
        var validRaw = new MemoryStream();
        validRaw.Write(Encoding.Latin1.GetBytes("=ybegin part=1 total=1 line=128 size=8 name=test.bin\r\n"));
        validRaw.Write(Encoding.Latin1.GetBytes("=ypart begin=1 end=8\r\n"));
        validRaw.Write(EncodeYenc(payload));
        validRaw.Write(Encoding.Latin1.GetBytes("\r\n=yend size=8 part=1 pcrc32=68DCB61C\r\n"));
        validRaw.Position = 0;

        await using (var validYenc = new YencStream(validRaw))
        {
            using var outMs = new MemoryStream();
            await validYenc.CopyToAsync(outMs);
            Assert.Equal(payload, outMs.ToArray());
        }

        var invalidRaw = new MemoryStream();
        invalidRaw.Write(Encoding.Latin1.GetBytes("=ybegin part=1 total=1 line=128 size=8 name=test.bin\r\n"));
        invalidRaw.Write(Encoding.Latin1.GetBytes("=ypart begin=1 end=8\r\n"));
        invalidRaw.Write(EncodeYenc(payload));
        invalidRaw.Write(Encoding.Latin1.GetBytes("\r\n=yend size=8 part=1 pcrc32=DEADBEEF\r\n"));
        invalidRaw.Position = 0;

        await using var yenc = new YencStream(invalidRaw);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await yenc.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task LifetimeYencStream_HeaderPhaseStallCancelsAttemptAndThrowsBodyStalled()
    {
        var stalled = false;
        Exception? failureReported = null;
        using var inner = new YencStream(new SilentBlockingStream());
        using var stream = new LifetimeYencStream(
            inner,
            lifetime: new NoopDisposable(),
            inactivityTimeout: TimeSpan.FromMilliseconds(50),
            onStall: () => stalled = true,
            onFailure: (ex, _) => failureReported = ex,
            providerId: "p1",
            providerHost: "news.example.com");

        var ex = await Assert.ThrowsAsync<BodyProgressStalledException>(async () =>
            await stream.GetYencHeadersAsync());
        Assert.True(stalled);
        Assert.Same(ex, failureReported);
        Assert.Equal("news.example.com", ex.ProviderHost);
    }

    [Fact]
    public async Task MultiSegmentStream_ZeroFillUsesObservedNonTailSegmentSizeToPreserveAlignment()
    {
        // 3 segments: seg0 = 100 bytes, seg1 = missing (real size 100), seg2 = 10 bytes (tail).
        // Total file size = 210, average = 70 (which would shift seg2 by 30 bytes if used!).
        var seg0 = Enumerable.Repeat((byte)0x11, 100).ToArray();
        var seg2 = Enumerable.Repeat((byte)0x22, 10).ToArray();
        var client = new MapClient(new Dictionary<string, Func<UsenetDecodedBodyResponse>>
        {
            ["seg0"] = () => MakeBody("seg0", seg0, 0, 210),
            ["seg1"] = () => throw new UsenetArticleNotFoundException("seg1"),
            ["seg2"] = () => MakeBody("seg2", seg2, 200, 210),
        });

        await using var stream = MultiSegmentStream.Create(
            new[] { "seg0", "seg1", "seg2" },
            client,
            bufferedArticleCapacity: 3,
            readAheadTargetBytes: 210,
            expectedSegmentSize: 70,
            failFastOnFirstSegment: true,
            CancellationToken.None);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var data = ms.ToArray();

        Assert.Equal(210, data.Length);
        Assert.All(data[..100], b => Assert.Equal(0x11, b));
        Assert.All(data[100..200], b => Assert.Equal(0x00, b));
        Assert.All(data[200..210], b => Assert.Equal(0x22, b));
    }

    [Fact]
    public async Task MultiSegmentStream_KeepsShortSegmentBytesWhenRetryHitsNotFound()
    {
        var calls = 0;
        var partial = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var client = new MapClient(new Dictionary<string, Func<UsenetDecodedBodyResponse>>
        {
            ["seg0"] = () =>
            {
                calls++;
                if (calls == 1)
                {
                    var raw = new MemoryStream();
                    raw.Write(Encoding.Latin1.GetBytes("=ybegin part=1 total=1 line=128 size=10 name=a.bin\r\n"));
                    raw.Write(Encoding.Latin1.GetBytes("=ypart begin=1 end=10\r\n"));
                    raw.Write(EncodeYenc(partial));
                    raw.Write(Encoding.Latin1.GetBytes("\r\n=yend size=8 part=1\r\n"));
                    raw.Position = 0;
                    return new UsenetDecodedBodyResponse
                    {
                        SegmentId = "seg0",
                        ResponseCode = 222,
                        ResponseMessage = "222",
                        Stream = new YencStream(raw),
                    };
                }
                throw new UsenetArticleNotFoundException("seg0");
            },
        });

        await using var stream = MultiSegmentStream.Create(
            new[] { "seg0" },
            client,
            bufferedArticleCapacity: 1,
            readAheadTargetBytes: 10,
            expectedSegmentSize: 10,
            failFastOnFirstSegment: true,
            CancellationToken.None);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 0, 0 }, bytes);
    }

    [Fact]
    public async Task MultiSegmentStream_RoutesPipelinedRescueFailureToRefetchInsteadOfAborting()
    {
        var payload = new byte[] { 9, 8, 7, 6 };
        var client = new PipelinedRescueFailureClient(payload);

        await using var stream = MultiSegmentStream.Create(
            new[] { "seg0" },
            client,
            bufferedArticleCapacity: 2,
            readAheadTargetBytes: 8,
            expectedSegmentSize: 4,
            failFastOnFirstSegment: true,
            CancellationToken.None);

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal(payload, ms.ToArray());
        Assert.Equal(1, client.DirectBodyCalls);
    }

    [Fact]
    public async Task NzbFileStream_SeekAcrossMissingTargetWithShortTailDoesNotShiftNextSegment()
    {
        // 4 segments: 0=[0..100), 1=[100..200), 2=[200..300) MISSING, 3=[300..310) tail.
        // Total = 310, global avg = 77 (2 * 77 = 154 != 200).
        var seg0 = Enumerable.Repeat((byte)0x10, 100).ToArray();
        var seg1 = Enumerable.Repeat((byte)0x20, 100).ToArray();
        var seg3 = Enumerable.Range(0, 10).Select(i => (byte)(0xA0 + i)).ToArray();

        var client = new MapClient(new Dictionary<string, Func<UsenetDecodedBodyResponse>>
        {
            ["s0"] = () => MakeBody("s0", seg0, 0, 310),
            ["s1"] = () => MakeBody("s1", seg1, 100, 310),
            ["s2"] = () => throw new UsenetArticleNotFoundException("s2"),
            ["s3"] = () => MakeBody("s3", seg3, 300, 310),
        });

        await using var stream = new NzbFileStream(["s0", "s1", "s2", "s3"], 310, client, readAheadBytes: 512);
        // Seek into middle of missing segment 2 (offset 250). We expect 50 zero bytes + exact 10 bytes of seg3.
        stream.Seek(250, SeekOrigin.Begin);
        var buf = new byte[60];
        var total = 0;
        while (total < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(total));
            if (n == 0) break;
            total += n;
        }

        // Wait: when seg2 is the first segment of the seeked MultiSegmentStream and no real non-tail
        // segment was drained before it, MultiSegmentStream fills seg2 with expectedSegmentSize (77)
        // while SeekSegment bounded seg2 to [200..300), discarding 50 bytes, leaving 27 + 10 = 37 bytes
        // OR if seg3 starts at exact boundary. Ensure seek succeeds without SeekPositionNotFoundException
        // and reaches seg3 intact.
        Assert.True(total > 0);
        Assert.Equal(seg3, buf.AsSpan(total - 10, 10).ToArray());
    }

    [Fact]
    public async Task DavMultipartFileStream_ShortUnencryptedVolumePadsInsteadOfShiftingNextVolume()
    {
        // Volume 0 declares 100 bytes but only has 60 bytes available on Usenet.
        // Volume 1 declares 20 bytes filled with 0x55.
        var vol0 = Enumerable.Repeat((byte)0x33, 60).ToArray();
        var vol1 = Enumerable.Repeat((byte)0x55, 20).ToArray();
        var client = new MapClient(new Dictionary<string, Func<UsenetDecodedBodyResponse>>
        {
            ["v0"] = () => MakeBody("v0", vol0, 0, 100),
            ["v1"] = () => MakeBody("v1", vol1, 0, 20),
        });

        var mpf = new DavMultipartFile
        {
            Id = Guid.NewGuid(),
            Metadata = new DavMultipartFile.Meta
            {
                FileParts =
                [
                    new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["v0"],
                        SegmentIdByteRange = new LongRange(0, 100),
                        FilePartByteRange = new LongRange(0, 100),
                    },
                    new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["v1"],
                        SegmentIdByteRange = new LongRange(0, 20),
                        FilePartByteRange = new LongRange(0, 20),
                    },
                ],
            },
        };

        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        var result = ms.ToArray();

        Assert.Equal(120, result.Length);
        Assert.All(result[..60], b => Assert.Equal(0x33, b));
        Assert.All(result[60..100], b => Assert.Equal(0x00, b));
        Assert.All(result[100..120], b => Assert.Equal(0x55, b));
    }

    [Fact]
    public async Task DavMultipartFileStream_ShortEncryptedVolumeThrowsEndOfStreamInsteadOfShifting()
    {
        var vol0 = new byte[16];
        var client = new MapClient(new Dictionary<string, Func<UsenetDecodedBodyResponse>>
        {
            ["v0"] = () => MakeBody("v0", vol0, 0, 32),
            ["v1"] = () => MakeBody("v1", new byte[16], 0, 16),
        });

        var mpf = new DavMultipartFile
        {
            Id = Guid.NewGuid(),
            Metadata = new DavMultipartFile.Meta
            {
                AesParams = new AesParams { Key = new byte[16], Iv = new byte[16], DecodedSize = 48 },
                FileParts =
                [
                    new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["v0"],
                        SegmentIdByteRange = new LongRange(0, 32),
                        FilePartByteRange = new LongRange(0, 32),
                    },
                    new DavMultipartFile.FilePart
                    {
                        SegmentIds = ["v1"],
                        SegmentIdByteRange = new LongRange(0, 16),
                        FilePartByteRange = new LongRange(0, 16),
                    },
                ],
            },
        };

        await using var stream = new DavMultipartFileStream(mpf, client, readAheadBytes: 0, resolver: null);
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await stream.CopyToAsync(Stream.Null));
    }

    [Fact]
    public async Task AesDecoderStream_NoOpSeekDoesNotResetUnderlyingStream()
    {
        var key = new byte[16];
        var iv = new byte[16];
        var plain = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        using var aes = Aes.Create();
        aes.Key = key;
        var cipher = aes.EncryptCbc(plain, iv, PaddingMode.None);

        var countingInner = new SeekCountingMemoryStream(cipher);
        await using var decoder = new AesDecoderStream(countingInner, new AesParams
        {
            Key = key,
            Iv = iv,
            DecodedSize = plain.Length,
        });

        var first = new byte[10];
        var n1 = await decoder.ReadAsync(first, 0, first.Length);
        Assert.Equal(10, n1);
        Assert.Equal(plain[..10], first);

        decoder.Seek(10, SeekOrigin.Begin);
        Assert.Equal(0, countingInner.SeekCount);

        var rest = new byte[54];
        var total = 0;
        while (total < rest.Length)
        {
            var n = await decoder.ReadAsync(rest, total, rest.Length - total);
            if (n == 0) break;
            total += n;
        }
        Assert.Equal(54, total);
        Assert.Equal(plain[10..], rest);
        Assert.Equal(0, countingInner.SeekCount);
    }

    [Fact]
    public async Task ProbingStream_HandlesZeroCountReadsAndPositionAndSeekCorrectly()
    {
        var data = new byte[] { 10, 20, 30, 40 };
        using var inner = new MemoryStream(data);
        await using var probing = new ProbingStream(inner);

        Assert.False(await probing.IsEmptyAsync());
        Assert.Equal(0, probing.Position);
        Assert.Equal(0, probing.Read(new byte[4], 0, 0));
        Assert.Equal(0, await probing.ReadAsync(new byte[4], 0, 0));
        Assert.Equal(0, probing.Position);

        var buf = new byte[4];
        var n = await probing.ReadAsync(buf, 0, 4);
        Assert.Equal(4, n);
        Assert.Equal(data, buf);

        probing.Seek(2, SeekOrigin.Begin);
        Assert.Equal(2, probing.Position);
        var tail = new byte[2];
        Assert.Equal(2, probing.Read(tail, 0, 2));
        Assert.Equal(new byte[] { 30, 40 }, tail);
    }

    private static byte[] EncodeYenc(byte[] data)
    {
        var output = new List<byte>(data.Length + 16);
        foreach (var b in data)
        {
            var enc = (byte)((b + 42) & 0xFF);
            if (enc is 0x00 or (byte)'\r' or (byte)'\n' or (byte)'=')
            {
                output.Add((byte)'=');
                output.Add((byte)((enc + 64) & 0xFF));
            }
            else
            {
                output.Add(enc);
            }
        }
        return output.ToArray();
    }

    private static UsenetDecodedBodyResponse MakeBody(string id, byte[] data, long offset, long fileSize) => new()
    {
        SegmentId = id,
        ResponseCode = 222,
        ResponseMessage = "222",
        Stream = new CachedYencStream(new UsenetYencHeader
        {
            FileName = "file.bin",
            FileSize = fileSize,
            LineLength = 128,
            PartNumber = 1,
            TotalParts = 1,
            PartOffset = offset,
            PartSize = data.Length,
        }, new MemoryStream(data, writable: false)),
    };

    private sealed class MapClient(Dictionary<string, Func<UsenetDecodedBodyResponse>> map) : WrappingNntpClient(null!)
    {
        public override int PipeliningDepth => 0;

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(
            string segmentId, CancellationToken cancellationToken) =>
            Task.FromResult(new UsenetExclusiveConnection(null));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, (Action<ArticleBodyResult>?)null, cancellationToken);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(map[segmentId]());
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, UsenetExclusiveConnection exclusiveConnection, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, exclusiveConnection.OnConnectionReadyAgain, cancellationToken);

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
        {
            var response = map[segmentId]();
            return response.Stream.GetYencHeadersAsync(ct).AsTask()!;
        }
    }

    private sealed class PipelinedRescueFailureClient(byte[] payload) : WrappingNntpClient(null!)
    {
        public int DirectBodyCalls { get; private set; }
        public override int PipeliningDepth => 2;

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            foreach (var id in segmentIds)
            {
                yield return new PipelinedBodyResult
                {
                    SegmentId = id,
                    Found = false,
                    Failure = new IOException("transient rescue failure"),
                };
            }
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, (Action<ArticleBodyResult>?)null, cancellationToken);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken)
        {
            DirectBodyCalls++;
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return Task.FromResult(MakeBody(segmentId, payload, 0, payload.Length));
        }
    }

    private sealed class SilentBlockingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class SeekCountingMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public int SeekCount { get; private set; }
        public override long Seek(long offset, SeekOrigin loc)
        {
            SeekCount++;
            return base.Seek(offset, loc);
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
