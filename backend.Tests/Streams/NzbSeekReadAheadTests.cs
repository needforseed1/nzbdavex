using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Streams;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Streams;

public class NzbSeekReadAheadTests
{
    [Fact]
    public async Task FastSeekStartsReadAheadBeforeTheSeekedSegmentIsConsumed()
    {
        var client = new GridClient(segmentCount: 10, segmentSize: 1000, lastSegmentSize: 1000);
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 4000);
        stream.Position = 3500;

        var first = new byte[1];
        await stream.ReadExactlyAsync(first);
        Assert.Equal(Expected(3500, 1), first);

        // The seeked segment is already in memory. The following segment must
        // be in flight now, not only once the player has drained that head.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (!client.BodyRequests.Contains("4"))
            await Task.Delay(10, timeout.Token);
    }

    [Fact]
    public async Task TransientSeekProbeFailureDoesNotServeBytesFromAnEstimatedOffset()
    {
        // A short final segment makes the average segment size smaller than
        // the real one, so an estimated range drifts away from the real grid.
        var client = new GridClient(segmentCount: 100, segmentSize: 1000, lastSegmentSize: 100);
        client.FailOnce("body", 91);
        client.FailOnce("header", 91);
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 4000);
        stream.Position = 90_500;

        var bytes = new byte[64];
        await stream.ReadExactlyAsync(bytes);

        Assert.Equal(Expected(90_500, bytes.Length), bytes);
    }

    [Fact]
    public async Task PersistentSeekProbeFailureFailsTheRequestInsteadOfGuessing()
    {
        var client = new GridClient(segmentCount: 100, segmentSize: 1000, lastSegmentSize: 100);
        client.FailOnce("body", 91);
        client.FailAlways("header", 91);
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 4000);
        stream.Position = 90_500;

        await Assert.ThrowsAsync<TimeoutException>(() => stream.ReadAsync(new byte[64]).AsTask());
    }

    private static byte[] Expected(long offset, int count) =>
        Enumerable.Range(0, count).Select(i => (byte)((offset + i) % 251)).ToArray();

    private sealed class GridClient(int segmentCount, int segmentSize, int lastSegmentSize)
        : WrappingNntpClient(null!)
    {
        private readonly ConcurrentDictionary<string, int> _failures = new();

        public string[] Ids { get; } = Enumerable.Range(0, segmentCount).Select(i => i.ToString()).ToArray();
        public long FileSize => (long)(segmentCount - 1) * segmentSize + lastSegmentSize;
        public ConcurrentBag<string> BodyRequests { get; } = [];

        public void FailOnce(string kind, int index) => _failures[$"{kind}:{index}"] = 1;
        public void FailAlways(string kind, int index) => _failures[$"{kind}:{index}"] = int.MaxValue;

        private void ThrowIfFailing(string kind, int index)
        {
            var key = $"{kind}:{index}";
            if (!_failures.TryGetValue(key, out var remaining) || remaining <= 0) return;
            _failures[key] = remaining - 1;
            throw new TimeoutException($"Simulated {kind} timeout for segment {index}.");
        }

        private UsenetYencHeader Header(int index) => new()
        {
            FileName = "file.mkv",
            FileSize = FileSize,
            PartOffset = (long)index * segmentSize,
            PartSize = index == segmentCount - 1 ? lastSegmentSize : segmentSize,
            PartNumber = index + 1,
            TotalParts = segmentCount,
            LineLength = 128,
        };

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var index = int.Parse(id);
            ThrowIfFailing("header", index);
            return Task.FromResult(Header(index));
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var index = int.Parse((string)id);
            BodyRequests.Add(id);
            ThrowIfFailing("body", index);
            var header = Header(index);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = 222,
                ResponseMessage = "test",
                Stream = new CachedYencStream(header,
                    new MemoryStream(Expected(header.PartOffset, (int)header.PartSize))),
            });
        }

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id,
            CancellationToken ct) => Task.FromResult(new UsenetExclusiveConnection(null));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id,
            UsenetExclusiveConnection connection, CancellationToken ct) => DecodedBodyAsync(id, ct);

        public override int PipeliningDepth => 0;
    }
}
