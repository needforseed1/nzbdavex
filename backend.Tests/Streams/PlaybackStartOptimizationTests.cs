using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Metrics;
using NzbWebDAV.Streams;
using NzbWebDAV.Websocket;
using UsenetSharp.Clients;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Streams;

public class PlaybackStartOptimizationTests
{
    [Fact]
    public async Task BoundedRangeProbeAtOffsetZeroFetchesOnlyFirstSegment()
    {
        var client = new CountingGridClient(segmentCount: 20, segmentSize: 1000);
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 10_000);
        stream.SetReadBudget(128);

        var buffer = new byte[128];
        await stream.ReadExactlyAsync(buffer);
        await Task.Delay(50);

        Assert.Equal(Expected(0, 128), buffer);
        Assert.Equal(["0"], client.BodyRequests.ToArray());
    }

    [Fact]
    public async Task BoundedFastSeekWithinSingleSegmentSkipsFollowUpReadAhead()
    {
        var client = new CountingGridClient(segmentCount: 20, segmentSize: 1000);
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 10_000);
        stream.Seek(5200, SeekOrigin.Begin);
        stream.SetReadBudget(300);

        var buffer = new byte[300];
        await stream.ReadExactlyAsync(buffer);
        await Task.Delay(50);

        Assert.Equal(Expected(5200, 300), buffer);
        Assert.Equal(["5"], client.BodyRequests.ToArray());
    }

    [Fact]
    public async Task OpenEndedStreamRampsInitialBurstUntilFirstSegmentIsConsumed()
    {
        var client = new CountingGridClient(segmentCount: 20, segmentSize: 1000);
        await using var stream = MultiSegmentStream.Create(
            client.Ids, client, bufferedArticleCapacity: 15, readAheadTargetBytes: 15_000,
            expectedSegmentSize: 1000, failFastOnFirstSegment: true, CancellationToken.None);

        // Give the producer a moment to fill its initial ramp window before any reads.
        await Task.Delay(80);
        Assert.InRange(client.BodyRequests.Count, 1, 3);

        // Consuming past segment 0 opens the ramp window to read further ahead.
        var firstSegment = new byte[1000];
        await stream.ReadExactlyAsync(firstSegment);
        await stream.ReadExactlyAsync(new byte[1]); // triggers segment 0 completion

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (client.BodyRequests.Count <= 3 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(client.BodyRequests.Count > 3,
            $"Expected read-ahead to ramp beyond 3 segments after segment 0 was consumed, saw {client.BodyRequests.Count}.");
    }

    [Fact]
    public async Task UrgentReadBypassesSaturatedNonUrgentStreamingReadAheadPermits()
    {
        var inner = new BlockingBodyClient();
        var config = BuildProviderConfig(maxDownloadConnections: 6); // urgentReserve = 2, non-urgent cap = 4
        using var client = new DownloadingNntpClient(inner, config);
        using var highCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        highCts.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });

        var held = new List<UsenetExclusiveConnection>();
        for (var i = 0; i < 4; i++)
            held.Add(await client.AcquireExclusiveConnectionAsync($"ra-{i}", highCts.Token));

        // 5th non-urgent read-ahead must block to keep 2 urgent slots free.
        var fifthReadAhead = client.AcquireExclusiveConnectionAsync("ra-4", highCts.Token);
        await Task.Delay(40);
        Assert.False(fifthReadAhead.IsCompleted);

        // Urgent seek acquires immediately without waiting for read-ahead to finish.
        using (UrgentRead.Scope(true))
        {
            var urgent1 = await client.AcquireExclusiveConnectionAsync("urgent-1", highCts.Token)
                .WaitAsync(TimeSpan.FromSeconds(1));
            var urgent2 = await client.AcquireExclusiveConnectionAsync("urgent-2", highCts.Token)
                .WaitAsync(TimeSpan.FromSeconds(1));
            urgent1.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            urgent2.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        }

        foreach (var conn in held)
            conn.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        var fifth = await fifthReadAhead.WaitAsync(TimeSpan.FromSeconds(1));
        fifth.OnConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
    }

    [Fact]
    public async Task FastSeekJumpsByPartSizeAcrossWideMissAndCachesUniformStride()
    {
        // 20 segments of 1000 bytes, but stored file size is inflated by a short
        // average skew: simulate 10 segments of 1000 bytes + 10 tiny 100-byte tail
        // segments so ExpectedSegmentSize = 550, making offset 7500 guess index 13
        // (6 segments away from true index 7).
        var ranges = new List<(long Start, long Size)>();
        long cursor = 0;
        for (var i = 0; i < 10; i++) { ranges.Add((cursor, 1000)); cursor += 1000; }
        for (var i = 10; i < 20; i++) { ranges.Add((cursor, 100)); cursor += 100; }

        var client = new VariableGridClient(ranges);
        await using var stream = new NzbFileStream(client.Ids, cursor, client, readAheadBytes: 0);
        stream.Seek(7500, SeekOrigin.Begin);
        stream.SetReadBudget(50);

        var buf = new byte[50];
        await stream.ReadExactlyAsync(buf);

        Assert.Equal(Expected(7500, 50), buf);
        // Should jump straight from wrong guess to segment 7 (<= 3 fetches, zero InterpolationSearch header probes).
        Assert.Empty(client.HeaderProbes);
        Assert.True(client.BodyRequests.Count <= 3,
            $"Expected direct PartSize jump in <= 3 body fetches, saw {client.BodyRequests.Count}.");

        // Second stream sharing the same segment array reuses the learned uniform stride (1000)
        // and hits offset 4200 on the very first try!
        var beforeSecond = client.BodyRequests.Count;
        await using var stream2 = new NzbFileStream(client.Ids, cursor, client, readAheadBytes: 0);
        stream2.Seek(4200, SeekOrigin.Begin);
        stream2.SetReadBudget(50);
        var buf2 = new byte[50];
        await stream2.ReadExactlyAsync(buf2);

        Assert.Equal(Expected(4200, 50), buf2);
        Assert.Equal(1, client.BodyRequests.Count - beforeSecond);
    }

    [Fact]
    public async Task FastSeekTailOnShortFinalSegmentDoesNotOvershoot()
    {
        // 269 full 768 KB segments + 1 short 50 KB tail segment (common MKV shape).
        // Seeking to EOF - 256 KB (inside segment 268) initially guesses segment 269
        // because fileSize / 270 < 768,000; dividing by the 50 KB tail PartSize used
        // to overshoot backwards to 264. Using start / index must jump straight to 268.
        const int fullSize = 768_000;
        const int tailSize = 50_000;
        var ranges = new List<(long Start, long Size)>(270);
        long cursor = 0;
        for (var i = 0; i < 269; i++) { ranges.Add((cursor, fullSize)); cursor += fullSize; }
        ranges.Add((cursor, tailSize));
        cursor += tailSize;

        var targetOffset = cursor - 256_000;
        var client = new VariableGridClient(ranges);
        await using var stream = new NzbFileStream(client.Ids, cursor, client, readAheadBytes: 0);
        stream.Seek(targetOffset, SeekOrigin.Begin);
        stream.SetReadBudget(64);

        var buf = new byte[64];
        await stream.ReadExactlyAsync(buf);

        Assert.Equal(Expected(targetOffset, 64), buf);
        Assert.Empty(client.HeaderProbes);
        Assert.Equal(["269", "268"], client.BodyRequests.ToArray());
    }

    [Fact]
    public async Task FastSeekUsesHotCachedFirstSegmentHeaderForSingleShotTailHit()
    {
        const int fullSize = 768_000;
        const int tailSize = 50_000;
        var ranges = new List<(long Start, long Size)>(270);
        long cursor = 0;
        for (var i = 0; i < 269; i++) { ranges.Add((cursor, fullSize)); cursor += fullSize; }
        ranges.Add((cursor, tailSize));
        cursor += tailSize;

        var inner = new VariableGridClient(ranges);
        using var hotCache = new HotSegmentCacheNntpClient(inner, maxBytes: 4 * 1024 * 1024);
        hotCache.Seed(
            inner.Ids[0],
            new UsenetYencHeader
            {
                FileName = "movie.mkv",
                FileSize = cursor,
                PartOffset = 0,
                PartSize = fullSize,
                PartNumber = 1,
                TotalParts = ranges.Count,
                LineLength = 128,
            },
            Expected(0, fullSize));

        using var highCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        highCts.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });

        var targetOffset = cursor - 256_000;
        await using var stream = new NzbFileStream(inner.Ids, cursor, hotCache, readAheadBytes: 0);
        stream.Seek(targetOffset, SeekOrigin.Begin);
        stream.SetReadBudget(64);

        var buf = new byte[64];
        await stream.ReadExactlyAsync(buf, highCts.Token);

        Assert.Equal(Expected(targetOffset, 64), buf);
        Assert.Empty(inner.HeaderProbes);
        Assert.Equal(["268"], inner.BodyRequests.ToArray());
    }

    [Fact]
    public async Task PipelinedOpenEndedStreamRampsInitialBatchUntilFirstSegmentConsumed()
    {
        const int segSize = 512;
        var client = new PipelinedCountingGridClient(segmentCount: 16, segmentSize: segSize, pipeliningDepth: 8);
        // Mirrors GetWebdavItemController / GetAndHeadHandlerPatch calling SetReadBudget(fileSize)
        // on open-ended streams where fileSize > readAheadBytes.
        await using var stream = new NzbFileStream(client.Ids, client.FileSize, client, readAheadBytes: 12 * segSize);
        stream.SetReadBudget(client.FileSize);

        var firstChunk = new byte[64];
        await stream.ReadExactlyAsync(firstChunk);
        await Task.Delay(50);

        // Before segment 0 finishes draining, only the initial 3-segment startup batch should run.
        Assert.Equal(3, client.BodyRequests.Count);
        Assert.Equal(Expected(0, 64), firstChunk);

        // Consuming segment 0 unlocks the second ramp window without blocking on batchTasks.
        var restOfFirst = new byte[segSize - 64];
        await stream.ReadExactlyAsync(restOfFirst);
        var nextByte = new byte[1];
        await stream.ReadExactlyAsync(nextByte);
        await Task.Delay(50);

        Assert.True(client.BodyRequests.Count > 3 && client.BodyRequests.Count <= 9,
            $"Expected ramped pipelined batch count in (3..9], saw {client.BodyRequests.Count}.");
    }

    [Fact]
    public async Task PlaybackFastVerifierPreservesHighPriorityContext()
    {
        var recorder = new PriorityRecordingStatClient();
        var verifier = new PlaybackFastVerifier(recorder);
        var nzb = Encoding.UTF8.GetBytes("""
            <?xml version="1.0" encoding="utf-8"?>
            <nzb xmlns="http://www.newzbin.com/DTD/2003/nzb">
              <file subject="movie.mkv" date="1700000000" poster="p@example">
                <groups><group>alt.binaries.test</group></groups>
                <segments>
                  <segment bytes="1000" number="1">seg-1@test</segment>
                  <segment bytes="1000" number="2">seg-2@test</segment>
                </segments>
              </file>
            </nzb>
            """);

        using var highCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        highCts.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        using var urgent = UrgentRead.Scope(true);
        using var ms = new MemoryStream(nzb);

        var outcome = await verifier.VerifyAsync(ms, "stat", sampleCount: 2, highCts.Token);

        Assert.Equal(PlaybackFastVerifier.Verdict.Available, outcome.Verdict);
        Assert.NotEmpty(recorder.ObservedPriorities);
        Assert.All(recorder.ObservedPriorities, p => Assert.Equal(SemaphorePriority.High, p));
        Assert.All(recorder.ObservedUrgent, Assert.True);
    }

    [Fact]
    public async Task HotSegmentCacheServesRepeatedHighPriorityReadsFromRamAndSkipsPartialOrLowPriority()
    {
        var inner = new CountingGridClient(segmentCount: 3, segmentSize: 512);
        using var cache = new HotSegmentCacheNntpClient(inner, maxBytes: 2 * 1024 * 1024);

        // Low-priority read is never cached.
        var lowBody = await cache.DecodedBodyAsync("0", CancellationToken.None);
        await using (lowBody.Stream) await lowBody.Stream.CopyToAsync(Stream.Null);
        Assert.Single(inner.BodyRequests);

        using var highCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        highCts.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });

        // Aborted partial High-priority read must NOT poison cache.
        var partialBody = await cache.DecodedBodyAsync("1", highCts.Token);
        await using (partialBody.Stream) await partialBody.Stream.ReadExactlyAsync(new byte[16]);
        Assert.Equal(2, inner.BodyRequests.Count);

        // Complete High-priority read populates cache.
        var fullBody = await cache.DecodedBodyAsync("1", highCts.Token);
        var firstRead = new MemoryStream();
        await using (fullBody.Stream) await fullBody.Stream.CopyToAsync(firstRead);
        Assert.Equal(3, inner.BodyRequests.Count);

        // Repeated High-priority read hits RAM with 0 upstream calls and skips permit acquisition.
        var permit = await cache.AcquireExclusiveConnectionAsync("1", highCts.Token);
        Assert.Null(permit.OnConnectionReadyAgain);
        var cachedBody = await cache.DecodedBodyAsync("1", permit, highCts.Token);
        var secondRead = new MemoryStream();
        await using (cachedBody.Stream) await cachedBody.Stream.CopyToAsync(secondRead);

        Assert.Equal(3, inner.BodyRequests.Count);
        Assert.Equal(firstRead.ToArray(), secondRead.ToArray());
    }

    [Fact]
    public async Task UsenetClientBatchedBodyPipeDecodesMultiHundredLineYencArticleCleanly()
    {
        var payload = Expected(0, 64 * 1024); // ~512 yEnc lines
        var encodedLines = EncodeYencLines(payload, lineLength: 128);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            using var net = tcp.GetStream();
            using var reader = new StreamReader(net, Encoding.Latin1, leaveOpen: true);
            using var writer = new StreamWriter(net, Encoding.Latin1, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("200 test nntp ready");
            var cmd = await reader.ReadLineAsync();
            Assert.Equal("BODY <big@test>", cmd);
            await writer.WriteLineAsync("222 0 <big@test> body");
            await writer.WriteLineAsync($"=ybegin part=1 total=1 line=128 size={payload.Length} name=big.bin");
            await writer.WriteLineAsync($"=ypart begin=1 end={payload.Length}");
            foreach (var line in encodedLines)
            {
                await writer.WriteLineAsync(line.StartsWith('.') ? "." + line : line);
            }
            await writer.WriteLineAsync($"=yend size={payload.Length} part=1");
            await writer.WriteLineAsync(".");
        });

        using var client = new UsenetClient();
        await client.ConnectAsync("127.0.0.1", port, useSsl: false, CancellationToken.None);
        var body = await client.BodyAsync("big@test", CancellationToken.None);
        Assert.NotNull(body.Stream);
        await using var yenc = new YencStream(body.Stream!);
        yenc.ArmReadInactivityWatchdog(TimeSpan.FromSeconds(5));
        using var decoded = new MemoryStream();
        await yenc.CopyToAsync(decoded);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(payload, decoded.ToArray());
    }

    [Fact]
    public async Task QueueManagerWaitForItemSettledWakesImmediatelyOnNotification()
    {
        var signal = new QueueManager.ItemSettlementSignal();
        var itemId = Guid.NewGuid();
        var sw = Stopwatch.StartNew();
        var waitTask = signal.WaitAsync(itemId, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Task.Delay(25);
        signal.Notify(itemId);
        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1),
            $"Expected immediate wakeup on Notify, took {sw.ElapsedMilliseconds}ms.");
    }

    private static byte[] Expected(long offset, int count) =>
        Enumerable.Range(0, count).Select(i => (byte)((offset + i) % 251)).ToArray();

    private static List<string> EncodeYencLines(byte[] data, int lineLength)
    {
        var lines = new List<string>();
        var current = new List<byte>(lineLength + 2);
        foreach (var b in data)
        {
            var encoded = (byte)((b + 42) & 0xFF);
            if (encoded is 0x00 or 0x0A or 0x0D or (byte)'=')
            {
                current.Add((byte)'=');
                current.Add((byte)((encoded + 64) & 0xFF));
            }
            else
            {
                current.Add(encoded);
            }

            if (current.Count >= lineLength)
            {
                lines.Add(Encoding.Latin1.GetString(current.ToArray()));
                current.Clear();
            }
        }
        if (current.Count > 0)
            lines.Add(Encoding.Latin1.GetString(current.ToArray()));
        return lines;
    }

    private static ConfigManager BuildProviderConfig(int maxDownloadConnections)
    {
        var providers = new UsenetProviderConfig
        {
            Providers =
            [
                new UsenetProviderConfig.ConnectionDetails
                {
                    Type = ProviderType.Pooled, Host = "news.example", Port = 563, UseSsl = true,
                    User = "user", Pass = "pass", MaxConnections = Math.Max(maxDownloadConnections, 6),
                },
            ],
        };
        var config = new ConfigManager();
        config.UpdateValues([
            new ConfigItem { ConfigName = "usenet.providers", ConfigValue = JsonSerializer.Serialize(providers) },
            new ConfigItem { ConfigName = "usenet.max-download-connections", ConfigValue = maxDownloadConnections.ToString() },
        ]);
        return config;
    }

    private sealed class CountingGridClient(int segmentCount, int segmentSize) : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = Enumerable.Range(0, segmentCount).Select(i => i.ToString()).ToArray();
        public long FileSize => (long)segmentCount * segmentSize;
        public ConcurrentQueue<string> BodyRequests { get; } = new();
        public override int PipeliningDepth => 0;

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id, CancellationToken ct) =>
            Task.FromResult(new UsenetExclusiveConnection(null));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId id, UsenetExclusiveConnection connection, CancellationToken ct) => DecodedBodyAsync(id, ct);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId id, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return DecodedBodyAsync(id, ct);
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            BodyRequests.Enqueue(id.ToString());
            var index = int.Parse(id.ToString());
            var header = new UsenetYencHeader
            {
                FileName = "movie.mkv",
                FileSize = FileSize,
                PartOffset = (long)index * segmentSize,
                PartSize = segmentSize,
                PartNumber = index + 1,
                TotalParts = segmentCount,
                LineLength = 128,
            };
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = 222,
                ResponseMessage = "222 body",
                Stream = new CachedYencStream(header, new MemoryStream(Expected(header.PartOffset, segmentSize))),
            });
        }

        public override void Dispose() { }
    }

    private sealed class VariableGridClient(IReadOnlyList<(long Start, long Size)> ranges) : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = Enumerable.Range(0, ranges.Count).Select(i => i.ToString()).ToArray();
        public ConcurrentQueue<string> BodyRequests { get; } = new();
        public ConcurrentQueue<int> HeaderProbes { get; } = new();
        public override int PipeliningDepth => 0;

        private UsenetYencHeader Header(int index) => new()
        {
            FileName = "var.mkv",
            FileSize = ranges[^1].Start + ranges[^1].Size,
            PartOffset = ranges[index].Start,
            PartSize = ranges[index].Size,
            PartNumber = index + 1,
            TotalParts = ranges.Count,
            LineLength = 128,
        };

        public override Task<UsenetYencHeader> GetYencHeadersAsync(string segmentId, CancellationToken ct)
        {
            var index = int.Parse(segmentId);
            HeaderProbes.Enqueue(index);
            return Task.FromResult(Header(index));
        }

        public override Task<UsenetExclusiveConnection> AcquireExclusiveConnectionAsync(string id, CancellationToken ct) =>
            Task.FromResult(new UsenetExclusiveConnection(null));

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId id, UsenetExclusiveConnection connection, CancellationToken ct) => DecodedBodyAsync(id, ct);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId id, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
            return DecodedBodyAsync(id, ct);
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct)
        {
            BodyRequests.Enqueue(id.ToString());
            var index = int.Parse(id.ToString());
            var h = Header(index);
            return Task.FromResult(new UsenetDecodedBodyResponse
            {
                SegmentId = id,
                ResponseCode = 222,
                ResponseMessage = "222 body",
                Stream = new CachedYencStream(h, new MemoryStream(Expected(h.PartOffset, (int)h.PartSize))),
            });
        }

        public override void Dispose() { }
    }

    private sealed class BlockingBodyClient : NntpClient
    {
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class PriorityRecordingStatClient : NntpClient
    {
        public ConcurrentBag<SemaphorePriority> ObservedPriorities { get; } = [];
        public ConcurrentBag<bool> ObservedUrgent { get; } = [];

        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct)
        {
            ObservedPriorities.Add(ct.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low);
            ObservedUrgent.Add(UrgentRead.IsActive);
            return Task.FromResult(new UsenetStatResponse
            {
                ArticleExists = true,
                ResponseCode = (int)UsenetResponseType.ArticleExists,
                ResponseMessage = "223 exists",
            });
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class PipelinedCountingGridClient(int segmentCount, int segmentSize, int pipeliningDepth)
        : WrappingNntpClient(null!)
    {
        public string[] Ids { get; } = Enumerable.Range(0, segmentCount).Select(i => i.ToString()).ToArray();
        public long FileSize => (long)segmentCount * segmentSize;
        public ConcurrentQueue<string> BodyRequests { get; } = new();
        public override int PipeliningDepth => pipeliningDepth;

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var id in segmentIds)
            {
                ct.ThrowIfCancellationRequested();
                BodyRequests.Enqueue(id);
                var index = int.Parse(id);
                var header = new UsenetYencHeader
                {
                    FileName = "movie.mkv",
                    FileSize = FileSize,
                    PartOffset = (long)index * segmentSize,
                    PartSize = segmentSize,
                    PartNumber = index + 1,
                    TotalParts = segmentCount,
                    LineLength = 128,
                };
                yield return new PipelinedBodyResult
                {
                    SegmentId = id,
                    Found = true,
                    Stream = new CachedYencStream(header, new MemoryStream(Expected(header.PartOffset, segmentSize))),
                };
                await Task.Yield();
            }
        }

        public override void Dispose() { }
    }
}
