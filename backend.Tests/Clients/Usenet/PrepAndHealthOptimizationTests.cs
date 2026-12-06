using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Services;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PrepAndHealthOptimizationTests
{
    [Theory]
    [InlineData("400 Service discontinued")]
    [InlineData("480 Authentication required")]
    [InlineData("503 Program fault")]
    public async Task BaseNntpClientThrowsProtocolExceptionForTransientArticleErrors(string response)
    {
        await using var server = LoopbackNntpServer.Start((_, line) =>
            line.StartsWith("ARTICLE", StringComparison.Ordinal) ||
            line.StartsWith("BODY", StringComparison.Ordinal) ||
            line.StartsWith("HEAD", StringComparison.Ordinal)
                ? [response]
                : ["500 unknown"]);
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        await Assert.ThrowsAsync<UsenetProtocolException>(
            () => client.DecodedArticleAsync("seg-1", server.Timeout));
        await Assert.ThrowsAsync<UsenetProtocolException>(
            () => client.DecodedBodyAsync("seg-1", server.Timeout));
        await Assert.ThrowsAsync<UsenetProtocolException>(
            () => client.HeadAsync("seg-1", server.Timeout));
    }

    [Fact]
    public async Task BaseNntpClientThrowsConnectionLimitFor502ArticleResponse()
    {
        await using var server = LoopbackNntpServer.Start((_, _) => ["502 Too many connections"]);
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        await Assert.ThrowsAsync<UsenetConnectionLimitException>(
            () => client.DecodedBodyAsync("seg-1", server.Timeout));
    }

    [Fact]
    public async Task BaseNntpClientStillThrowsArticleNotFoundFor430()
    {
        await using var server = LoopbackNntpServer.Start((_, _) => ["430 No such article"]);
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(
            () => client.DecodedArticleAsync("seg-1", server.Timeout));
    }

    [Fact]
    public async Task BufferedPipelinedStatBatchDoesNotTripPerLineInactivityWhenSlowButSteady()
    {
        // 8 STAT responses spaced 35ms apart = ~280ms total batch (>120ms per-line timeout),
        // verifying the per-line timer resets on each line instead of capping the whole batch.
        await using var server = LoopbackNntpServer.StartAsync(async (writer, line, ct) =>
        {
            if (line.StartsWith("STAT ", StringComparison.Ordinal))
            {
                await Task.Delay(35, ct);
                var id = line["STAT ".Length..].Trim();
                await writer.WriteLineAsync($"223 0 {id}");
            }
        });
        await using var pool = new ConnectionPool<INntpClient>(1, async ct =>
        {
            var c = new BaseNntpClient();
            await c.ConnectAsync("127.0.0.1", server.Port, false, ct);
            return c;
        });
        using var provider = new MultiConnectionNntpClient(
            pool, ProviderType.Pooled, new ProviderCircuitBreaker("slow-steady"),
            "slow-steady", null, 0, 0, false, true);
        using var cts = ContextualCancellationTokenSource.CreateLinkedTokenSource(server.Timeout);
        cts.SetContext(new ProviderAttemptContext(
            AcquisitionTimeout: TimeSpan.FromSeconds(2),
            CommandTimeout: TimeSpan.FromSeconds(5),
            ResponseInactivityTimeout: TimeSpan.FromMilliseconds(120)));

        var ids = Enumerable.Range(0, 8).Select(i => $"seg-{i}@example").ToArray();
        var received = new List<PipelinedStatResult>();
        await foreach (var item in provider.StatsPipelinedAsync(ids, 8, cts.Token))
            received.Add(item);

        Assert.Equal(8, received.Count);
        Assert.All(received, r => Assert.True(r.Exists));
    }

    [Theory]
    [InlineData(111, true)]
    [InlineData(500, true)]
    [InlineData(400, false)]
    [InlineData(480, false)]
    [InlineData(502, false)]
    [InlineData(503, false)]
    public async Task ValidateConnectionChecksDateResponseCode(int responseCode, bool expectedHealthy)
    {
        var stub = new DateResponseClient(responseCode);
        var healthy = await UsenetStreamingClient.ValidateConnection(stub, CancellationToken.None);
        Assert.Equal(expectedHealthy, healthy);
    }

    [Fact]
    public async Task MultiVerdictBatchScanConfirmsDeadFileWithoutBinarySplitOrRepeatedBackupHandshakes()
    {
        var primaryCalls = 0;
        var backupHandshakes = 0;
        var backupCalls = 0;
        await using var primaryPool = new ConnectionPool<INntpClient>(2, _ =>
            ValueTask.FromResult<INntpClient>(new MissingBatchStatClient(() => Interlocked.Increment(ref primaryCalls))));
        await primaryPool.PrewarmAsync(2);
        await using var backupPool = new ConnectionPool<INntpClient>(2, _ =>
        {
            Interlocked.Increment(ref backupHandshakes);
            return ValueTask.FromResult<INntpClient>(new MissingBatchStatClient(() => Interlocked.Increment(ref backupCalls)));
        });
        using var primary = new MultiConnectionNntpClient(
            primaryPool, ProviderType.Pooled, new ProviderCircuitBreaker("primary"),
            "primary", null, 0, 0, false, true);
        using var backup = new MultiConnectionNntpClient(
            backupPool, ProviderType.BackupOnly, new ProviderCircuitBreaker("backup"),
            "backup", null, 0, 1, false, false);
        using var client = new MultiProviderNntpClient([primary, backup], new ProviderUsageTracker());

        var segments = Enumerable.Range(0, 64).Select(i => $"dead-{i}").ToArray();
        var scan = new HealthDamageScan();
        using (MultiProviderNntpClient.BeginHealthCheckBackupScope())
        {
            var stopped = await scan.ScanMissingAsync(
                segments, 0, concurrency: 1, batchSize: 32, threshold: 50,
                (batch, ct) => client.CheckSegmentsCollectMissingPipelinedAsync(batch, 32, ct),
                (_, _) => Task.CompletedTask,
                CancellationToken.None);

            Assert.True(stopped);
            Assert.Equal(64, scan.MissingCount);
            // 2 batches of 32 = exactly 2 primary calls and 2 backup calls (not ~50 binary-split calls).
            Assert.Equal(2, primaryCalls);
            Assert.Equal(2, backupCalls);
            // BackupOnly socket was reused across both batches within the scope.
            Assert.Equal(1, backupHandshakes);
            Assert.Equal(1, backupPool.IdleConnections);
        }

        // Scope disposal closes BackupOnly idle connections cleanly.
        Assert.Equal(0, backupPool.IdleConnections);
    }

    [Fact]
    public async Task BackgroundHealthVerifierRetriesDeferredBatchMidFileSoCheckpointAdvances()
    {
        var checkpointReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedOnce = 0;
        var maxCheckpoint = 0;
        var articles = Enumerable.Range(0, 10).Select(i => i.ToString()).ToArray();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run = BackgroundHealthVerifier.CheckAsync(
            articles, 0, concurrency: 2, batchSize: 1,
            async (batch, ct) =>
            {
                if (batch[0] == "0" && Interlocked.Exchange(ref failedOnce, 1) == 0)
                    throw new TimeoutException("transient blip");
                if (batch[0] == "5")
                    await Task.Delay(35, ct); // allow deferredRetryDelay (20ms) to elapse before tail
                if (batch[0] == "9")
                    await releaseTail.Task.WaitAsync(ct);
            },
            (position, _) =>
            {
                if (position > maxCheckpoint) maxCheckpoint = position;
                if (position >= 5) checkpointReached.TrySetResult();
                return Task.CompletedTask;
            },
            timeout.Token,
            checkpointInterval: TimeSpan.FromMilliseconds(10),
            deferrable: e => e is TimeoutException,
            deferredRetryDelay: TimeSpan.FromMilliseconds(20));

        try
        {
            // Even while item "9" is still blocked, batch "0" is retried after 20ms
            // and the checkpoint frontier advances past it before EOF.
            await checkpointReached.Task.WaitAsync(timeout.Token);
            Assert.False(run.IsCompleted);
            Assert.True(maxCheckpoint >= 5);
        }
        finally
        {
            releaseTail.TrySetResult();
        }

        await run;
        Assert.Equal(10, maxCheckpoint);
    }

    [Fact]
    public async Task ConnectionPoolReusesFreshIdleSocketAfterExpiredIdleSocketIsDiscarded()
    {
        var created = 0;
        await using var pool = new ConnectionPool<ToggleConnection>(
            3,
            _ => ValueTask.FromResult(new ToggleConnection(Interlocked.Increment(ref created))),
            idleTimeout: TimeSpan.FromMilliseconds(160),
            connectionValidator: (_, _) => ValueTask.FromResult(true),
            validateAfterIdle: TimeSpan.FromSeconds(5),
            minimumIdleConnections: 1,
            minimumWarmConnections: 1);

        var a = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var b = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var c = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var expiredId = a.Connection.Id;
        Assert.Equal(3, Volatile.Read(ref created));

        // Return `a` at t=0, then `b` and `c` at t=90ms (not yet expired).
        a.Dispose();
        await Task.Delay(90);
        b.Dispose();
        c.Dispose();

        // Refresh validates oldest (`a`, still < 160ms) with preserveIdleAge: true,
        // pushing `a` (LastUsed=t0) onto the top of the LIFO stack above `b` and `c` (LastUsed=t90).
        await pool.RefreshWarmConnectionsAsync(1);
        Assert.Equal(3, Volatile.Read(ref created));

        // Wait until `a` crosses idleTimeout (t >= 180ms > 160ms) while `b`/`c` stay fresh (~90ms < 160ms).
        await Task.Delay(90);

        // Foreground borrow pops expired `a`, discards it, and immediately reuses
        // a fresh idle socket instead of running a cold creation handshake.
        using var borrowed = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        Assert.Equal(3, Volatile.Read(ref created));
        Assert.NotEqual(expiredId, borrowed.Connection.Id);
    }

    [Fact]
    public async Task ConnectionPoolRefreshesIdleSocketsWhileAnotherConnectionIsActive()
    {
        var validations = 0;
        await using var pool = new ConnectionPool<ToggleConnection>(
            3,
            _ => ValueTask.FromResult(new ToggleConnection(1)),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validations);
                return ValueTask.FromResult(true);
            },
            validateAfterIdle: TimeSpan.FromMilliseconds(40),
            minimumIdleConnections: 2,
            minimumWarmConnections: 2,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(25),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(25));

        await pool.PrewarmAsync(3);
        using var activeStream = await pool.GetConnectionLockAsync(SemaphorePriority.High);
        Assert.Equal(1, pool.ActiveConnections);
        Assert.Equal(2, pool.IdleConnections);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (Volatile.Read(ref validations) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        Assert.True(Volatile.Read(ref validations) > 0);
    }

    [Fact]
    public void GetFileInfosStepReusesSingleSegmentYencSizeWhenPar2IsAbsent()
    {
        var singlePartNzb = new NzbFile { Subject = "movie.srt" };
        singlePartNzb.Segments.Add(new NzbSegment { MessageId = "srt-1", Bytes = 4200 });
        var singleFile = new FetchFirstSegmentsStep.NzbFileWithFirstSegment
        {
            NzbFile = singlePartNzb,
            First16KB = new byte[100],
            MissingFirstSegment = false,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            Header = new UsenetYencHeader
            {
                FileName = "movie.srt",
                FileSize = 4096,
                PartOffset = 0,
                PartSize = 4096,
                PartNumber = 1,
                TotalParts = 1,
                LineLength = 128,
            },
        };

        var multiPartNzb = new NzbFile { Subject = "truncated.mkv" };
        multiPartNzb.Segments.Add(new NzbSegment { MessageId = "mkv-1", Bytes = 750000 });
        var truncatedFile = new FetchFirstSegmentsStep.NzbFileWithFirstSegment
        {
            NzbFile = multiPartNzb,
            First16KB = new byte[100],
            MissingFirstSegment = false,
            ReleaseDate = DateTimeOffset.UnixEpoch,
            Header = new UsenetYencHeader
            {
                FileName = "truncated.mkv",
                FileSize = 50_000_000,
                PartOffset = 0,
                PartSize = 716800,
                PartNumber = 1,
                TotalParts = 70,
                LineLength = 128,
            },
        };

        var infos = GetFileInfosStep.GetFileInfos([singleFile, truncatedFile], []);
        Assert.Equal(4096L, infos[0].FileSize);
        Assert.Null(infos[1].FileSize);
    }

    [Fact]
    public async Task PrepFallbackContextSkipsBlackholedProviderAfterTwoTimeoutsAndToleratesLateLeaseDispose()
    {
        await using var pool1 = new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult<INntpClient>(new DateResponseClient(111)));
        await using var pool2 = new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult<INntpClient>(new DateResponseClient(111)));
        using var blackholed = new MultiConnectionNntpClient(
            pool1, ProviderType.BackupOnly, new ProviderCircuitBreaker("host"),
            "host", null, 0, 1, false, false, providerId: "acct-1");
        using var sibling = new MultiConnectionNntpClient(
            pool2, ProviderType.BackupOnly, new ProviderCircuitBreaker("host"),
            "host", null, 0, 2, false, false, providerId: "acct-2");

        var context = new PrepFallbackContext();
        context.RecordTimeout(blackholed);
        using (var secondTry = await context.EnterAsync(blackholed, CancellationToken.None))
            Assert.NotNull(secondTry);

        context.RecordTimeout(blackholed);
        Assert.Null(await context.EnterAsync(blackholed, CancellationToken.None));

        // Sibling account on the same host remains admissible.
        var siblingLease = await context.EnterAsync(sibling, CancellationToken.None);
        Assert.NotNull(siblingLease);

        // Disposing context before an outstanding lease unwinds must not throw.
        context.Dispose();
        siblingLease!.Dispose();
    }

    private sealed class ToggleConnection(int id) : IDisposable
    {
        public int Id { get; } = id;
        public bool Healthy { get; set; } = true;
        public void Dispose() { }
    }

    private sealed class DateResponseClient(int responseCode) : NntpClient
    {
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) =>
            Task.FromResult(new UsenetResponse { ResponseCode = 281, ResponseMessage = "281 ok" });
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) =>
            Task.FromResult(new UsenetStatResponse { ResponseCode = 223, ResponseMessage = "223", ArticleExists = true });
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) =>
            Task.FromResult(new UsenetDateResponse
            {
                ResponseCode = responseCode,
                ResponseMessage = $"{responseCode} test",
                DateTime = responseCode == 111 ? DateTimeOffset.UtcNow : null,
            });
        public override void Dispose() { }
    }

    private sealed class MissingBatchStatClient(Action onBatch) : NntpClient
    {
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) =>
            Task.FromResult(new UsenetResponse { ResponseCode = 281, ResponseMessage = "281 ok" });
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) =>
            Task.FromResult(new UsenetStatResponse { ResponseCode = 430, ResponseMessage = "430 missing", ArticleExists = false });
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? cb, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) =>
            Task.FromResult(new UsenetDateResponse { ResponseCode = 111, ResponseMessage = "111 20261205120000", DateTime = DateTimeOffset.UtcNow });
        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds, int depth,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            onBatch();
            await Task.Yield();
            foreach (var id in segmentIds)
                yield return new PipelinedStatResult { SegmentId = id, Exists = false };
        }
        public override void Dispose() { }
    }

    private sealed class LoopbackNntpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(5));
        private readonly Task _loop;

        private LoopbackNntpServer(Func<StreamWriter, string, CancellationToken, Task> handler)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = RunAsync(handler, _cts.Token);
        }

        public int Port { get; }
        public CancellationToken Timeout => _cts.Token;

        public static LoopbackNntpServer Start(Func<StreamWriter, string, string[]> handler) =>
            new(async (writer, line, _) =>
            {
                foreach (var reply in handler(writer, line))
                    await writer.WriteLineAsync(reply);
            });

        public static LoopbackNntpServer StartAsync(Func<StreamWriter, string, CancellationToken, Task> handler) =>
            new(handler);

        private async Task RunAsync(Func<StreamWriter, string, CancellationToken, Task> handler, CancellationToken ct)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(ct);
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                await using var writer = new StreamWriter(stream, Encoding.Latin1, leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync("200 ready");
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null) break;
                    await handler(writer, line, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _loop; } catch { }
            _cts.Dispose();
        }
    }
}
