using System.Runtime.CompilerServices;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Streams;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

/// <summary>
/// Some posts store a part that decodes a few bytes short of its declared
/// size: every provider serves the same copy, and the loss is at the end of
/// the part. Serving the bytes that did arrive and padding only the shortfall
/// keeps the file aligned and damages one byte instead of the whole part.
/// </summary>
public class ShortArticleTests
{
    private const int PartSize = 256;

    [Fact]
    public async Task ShortPartKeepsItsDecodedBytesAndPadsOnlyTheShortfall()
    {
        var client = new ShortPartClient(shortIndex: 1, missingBytes: 1);
        await using var stream = new NzbFileStream(client.Ids, 3 * PartSize, client, readAheadBytes: 3 * PartSize);

        var bytes = new byte[3 * PartSize];
        await stream.ReadExactlyAsync(bytes);

        Assert.All(bytes[..PartSize], b => Assert.Equal((byte)'A', b));
        Assert.All(bytes[PartSize..(2 * PartSize - 1)], b => Assert.Equal((byte)'B', b));
        Assert.Equal(0, bytes[2 * PartSize - 1]);
        Assert.All(bytes[(2 * PartSize)..], b => Assert.Equal((byte)'C', b));
    }

    // The first part is fetched with fail-fast at playback start. A short copy
    // is real data, so it is padded there too, whether or not pipelining is on.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ShortFirstPartIsPaddedAtPlaybackStart(int pipeliningDepth)
    {
        var client = new ShortPartClient(shortIndex: 0, missingBytes: 1, pipeliningDepth);
        await using var stream = new NzbFileStream(client.Ids, 3 * PartSize, client, readAheadBytes: 3 * PartSize);

        var bytes = new byte[3 * PartSize];
        await stream.ReadExactlyAsync(bytes);

        Assert.All(bytes[..(PartSize - 1)], b => Assert.Equal((byte)'A', b));
        Assert.Equal(0, bytes[PartSize - 1]);
        Assert.All(bytes[PartSize..(2 * PartSize)], b => Assert.Equal((byte)'B', b));
    }

    private sealed class ShortPartClient(int shortIndex, int missingBytes, int pipeliningDepth = 0)
        : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = ["0", "1", "2"];

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var index = int.Parse((string)id);
            var decoded = index == shortIndex ? PartSize - missingBytes : PartSize;
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = 222,
                ResponseMessage = "test",
                Stream = new YencStream(new MemoryStream(Article(index, decoded))),
            });
        }

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id,
            CancellationToken ct) => Task.FromResult(new UsenetExclusiveConnection(null));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id,
            UsenetExclusiveConnection connection, CancellationToken ct) => DecodedBodyAsync(id, ct);

        public override int PipeliningDepth => pipeliningDepth;

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> ids, int depth, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var id in ids)
            {
                var body = await DecodedBodyAsync(id, ct);
                yield return new PipelinedBodyResult { SegmentId = id, Found = true, Stream = body.Stream };
            }
        }

        // Like the posts seen in the wild: no =yend, and the final data line is
        // missing its last characters.
        private static byte[] Article(int index, int decodedBytes)
        {
            var value = (char)('A' + index + 42); // yEnc offset; no escaping needed
            var begin = index * PartSize + 1;
            var body = new StringBuilder()
                .Append($"=ybegin part={index + 1} total=3 line=128 size={3 * PartSize} name=f.bin\r\n")
                .Append($"=ypart begin={begin} end={begin + PartSize - 1}\r\n");
            for (var remaining = decodedBytes; remaining > 0; remaining -= 128)
                body.Append(new string(value, Math.Min(128, remaining))).Append("\r\n");
            return Encoding.Latin1.GetBytes(body.ToString());
        }
    }
}
