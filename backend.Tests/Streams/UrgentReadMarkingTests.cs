using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Streams;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Streams;

/// <summary>
/// Only the reads a player is blocked on are urgent: a stream's first segment
/// and the lookups a seek makes. Read-ahead after that must stay ordinary, or
/// every request would be urgent and the ordering would mean nothing.
/// </summary>
public class UrgentReadMarkingTests
{
    private const int SegmentSize = 64;

    [Fact]
    public async Task StreamMarksOnlyItsFirstSegmentUrgent()
    {
        var client = new RecordingClient(4);
        await using var stream = MultiSegmentStream.Create(client.Ids, client, 4, SegmentSize * 4, SegmentSize,
            failFastOnFirstSegment: false, CancellationToken.None);

        await stream.CopyToAsync(Stream.Null);

        Assert.True(client.Permits["0"]);
        Assert.True(client.Bodies["0"]);
        Assert.All(client.Ids[1..], id => Assert.False(client.Permits[id]));
        Assert.All(client.Ids[1..], id => Assert.False(client.Bodies[id]));
    }

    [Fact]
    public async Task SeekLookupsAreUrgentAndLaterReadAheadIsNot()
    {
        var client = new RecordingClient(8);
        await using var stream = new NzbFileStream(client.Ids, SegmentSize * 8, client, SegmentSize * 4);
        stream.Position = SegmentSize * 5 + 3;

        await stream.CopyToAsync(Stream.Null);

        Assert.True(client.Bodies["5"]);
        // A fast seek already holds the target segment, so the read-ahead it
        // starts is not urgent, including its first segment.
        Assert.False(client.Permits["6"]);
        Assert.False(client.Bodies["6"]);
        Assert.False(client.Bodies["7"]);
    }

    private sealed class RecordingClient(int segments) : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = Enumerable.Range(0, segments).Select(i => i.ToString()).ToArray();
        public ConcurrentDictionary<string, bool> Permits { get; } = new();
        public ConcurrentDictionary<string, bool> Bodies { get; } = new();
        public override int PipeliningDepth => 0;

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id, CancellationToken ct)
        {
            Permits.TryAdd(id, UrgentRead.IsActive);
            return Task.FromResult(new UsenetExclusiveConnection(null));
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId id, UsenetExclusiveConnection connection, CancellationToken ct) => DecodedBodyAsync(id, ct);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            Bodies.TryAdd(id.ToString(), UrgentRead.IsActive);
            var index = int.Parse(id.ToString());
            var header = new UsenetYencHeader
            {
                FileName = "movie.mkv", FileSize = SegmentSize * segments, PartSize = SegmentSize,
                PartOffset = (long)index * SegmentSize, PartNumber = index + 1, TotalParts = segments,
                LineLength = 128,
            };
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = id, ResponseCode = 222, ResponseMessage = "body",
                Stream = new CachedYencStream(header, new MemoryStream(new byte[SegmentSize])),
            });
        }

        public override void Dispose() { }
    }
}
