using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NzbWebDAV.Api.Controllers.BenchmarkUsenetConnection;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Benchmark;
using NzbWebDAV.Streams;
using NzbWebDAV.Websocket;
using UsenetSharp.Models;
using UsenetSharp.Streams;

namespace NzbWebDAV.Tests.Services.Benchmark;

public class UsenetBenchmarkServiceTests
{
    private static UsenetProviderConfig.ConnectionDetails TestProvider => new()
    {
        Host = "news.example.test",
        Port = 563,
        UseSsl = true,
        User = "user",
        Pass = "pass",
        MaxConnections = 1,
        Type = ProviderType.Pooled,
    };

    [Fact]
    public void BenchmarkGateTryEnterRejectsConcurrentRunsAndReleasesOnDispose()
    {
        var gate = new BenchmarkGate();

        Assert.True(gate.TryEnter(out var first));
        Assert.NotNull(first);
        Assert.True(gate.IsPaused);
        Assert.False(gate.TryEnter(out var second));
        Assert.Null(second);

        first!.Dispose();
        first.Dispose(); // idempotent
        Assert.False(gate.IsPaused);

        Assert.True(gate.TryEnter(out var third));
        Assert.NotNull(third);
        third!.Dispose();
        Assert.False(gate.IsPaused);
    }

    [Fact]
    public void BuildLevelsAvoidsNearDuplicateIntermediateLevelsAndRespectsHighCeiling()
    {
        var quick = BenchmarkProfile.For(BenchmarkIntensity.Quick);
        var levels50 = UsenetBenchmarkService.BuildLevels(50, quick);
        var levels40 = UsenetBenchmarkService.BuildLevels(40, quick);
        var levels10 = UsenetBenchmarkService.BuildLevels(10, quick);

        Assert.Contains(50, levels50);
        Assert.Equal(50, levels50[^1]);
        Assert.DoesNotContain(25, levels50); // 24 is already present
        Assert.Equal(levels50.OrderBy(x => x), levels50);

        Assert.Equal(40, levels40[^1]); // does not probe above configured plan limit

        Assert.Contains(10, levels10);
        Assert.Equal(24, levels10[^1]); // low default still probes up to 24
    }

    [Fact]
    public void BuildLevelsAndTargetBytesStayLeanForMeteredAccounts()
    {
        var quick = BenchmarkProfile.For(BenchmarkIntensity.Quick);

        Assert.Equal([2, 6, 12, 24, 50], UsenetBenchmarkService.BuildLevels(50, quick, isMetered: true));
        Assert.Equal([2, 6, 12, 24, 40], UsenetBenchmarkService.BuildLevels(40, quick, isMetered: true));
        Assert.Equal([2, 6, 10], UsenetBenchmarkService.BuildLevels(10, quick, isMetered: true));
        Assert.Equal([1, 2], UsenetBenchmarkService.BuildLevels(2, quick, isMetered: true));
        Assert.Equal([1], UsenetBenchmarkService.BuildLevels(1, quick, isMetered: true));

        Assert.Equal(quick.PerLevelBytes, UsenetBenchmarkService.TargetBytes(40, quick, isMetered: true));
        Assert.Equal(quick.PerLevelBytes * 3, UsenetBenchmarkService.TargetBytes(40, quick, isMetered: false));
    }

    [Fact]
    public async Task ThroughputWindowExcludesPostStopTailDrainFromSpeedWhileCountingTotalBytes()
    {
        var window = new UsenetBenchmarkService.ThroughputWindow(
            minTargetBytes: 2_000_000,
            maxTargetBytes: 2_000_000,
            minDuration: TimeSpan.Zero);

        // First chunk starts the steady-state clock.
        window.RecordBytes(500_000);
        await Task.Delay(50);
        // Reaching target triggers the steady-state snapshot (~1.5 MB over ~50 ms => ~30 MB/s).
        window.RecordBytes(1_500_000);
        Assert.True(window.IsStopping);

        var speedRightAtStop = window.ComputeMbPerSec(fallbackElapsedSeconds: 1.0);

        // Simulate a slow straggler finishing 200 ms later while other sockets sit idle.
        await Task.Delay(200);
        window.RecordBytes(500_000);
        window.MarkStopped();

        var speedAfterTailDrain = window.ComputeMbPerSec(fallbackElapsedSeconds: 1.0);
        Assert.Equal(speedRightAtStop, speedAfterTailDrain);
        Assert.Equal(2_500_000, window.TotalBytes);
        Assert.True(speedAfterTailDrain > 10.0, $"Expected steady-state speed > 10 MB/s, got {speedAfterTailDrain:F2}");
    }

    [Fact]
    public void ShouldRecommendPlaybackPipeliningRequiresMeaningfulAbsoluteAndRelativeGain()
    {
        // 30 ms saved on a fast 200 ms baseline is 15% relative, but below the 100 ms absolute floor.
        Assert.False(UsenetBenchmarkService.ShouldRecommendPlaybackPipelining(
            baselineFirstMs: 80, baselineReadyMs: 200, pipelinedFirstMs: 80, pipelinedReadyMs: 170));

        // 120 ms saved on 1000 ms is >= 100 ms absolute, but only 12% relative (< 15%).
        Assert.False(UsenetBenchmarkService.ShouldRecommendPlaybackPipelining(
            baselineFirstMs: 200, baselineReadyMs: 1000, pipelinedFirstMs: 200, pipelinedReadyMs: 880));

        // First segment regressed > 5% despite faster total buffer.
        Assert.False(UsenetBenchmarkService.ShouldRecommendPlaybackPipelining(
            baselineFirstMs: 200, baselineReadyMs: 1000, pipelinedFirstMs: 220, pipelinedReadyMs: 600));

        // Meaningful improvement: >= 100 ms saved, >= 15% faster, first segment preserved.
        Assert.True(UsenetBenchmarkService.ShouldRecommendPlaybackPipelining(
            baselineFirstMs: 200, baselineReadyMs: 1000, pipelinedFirstMs: 205, pipelinedReadyMs: 700));

        // A single Round 1 baseline straggler must not carry a depth that lost Round 2.
        Assert.False(UsenetBenchmarkService.AllRoundsFaster([950, 485], [580, 580]));
        Assert.True(UsenetBenchmarkService.AllRoundsFaster([900, 850], [580, 560]));
    }

    [Fact]
    public void DetectKneePicksSmallestLevelAtNinetyTwoPercentAndRespectsCap()
    {
        var sweep = new List<BenchmarkSweepPoint>
        {
            new() { Connections = 8, MbPerSec = 70 },
            new() { Connections = 16, MbPerSec = 93 },
            new() { Connections = 24, MbPerSec = 91 },
            new() { Connections = 34, MbPerSec = 88 },
            new() { Connections = 45, MbPerSec = 100 },
        };

        Assert.Equal(16, UsenetBenchmarkService.DetectKnee(sweep, providerCap: null));
        Assert.Equal(12, UsenetBenchmarkService.DetectKnee(sweep, providerCap: 12));
    }

    [Fact]
    public async Task HealthBenchmarkUsesExact64ArticlesPerRoundInQuickMode()
    {
        var pool = Enumerable.Range(0, 64).Select(i => $"seg-{i}@test").ToList();
        var observedRoundSizes = new List<int>();
        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                statHandler: (ids, depth, _) =>
                {
                    observedRoundSizes.Add(ids.Count);
                    return ids.Select(id => new PipelinedStatResult
                    {
                        SegmentId = id,
                        Exists = !id.Contains("@invalid.local", StringComparison.Ordinal),
                    });
                })));

        var result = await service.RunAsync(
            TestProvider, 10, BenchmarkIntensity.Quick, BenchmarkMode.Health, CancellationToken.None);

        Assert.NotNull(result.HealthPipelining);
        Assert.Equal(64, result.HealthPipelining!.ArticlesPerRound);
        Assert.Equal(1, result.HealthPipelining.KnownMissingArticles);
        Assert.All(observedRoundSizes, count => Assert.Equal(64, count));
        Assert.True(result.HealthPipelining.Reliable);
        Assert.True(result.HealthPipelining.RecommendedDepth > 1);
    }

    [Fact]
    public async Task HealthBenchmarkRejectsReliabilityWhenNoArticlesAreFound()
    {
        var pool = Enumerable.Range(0, 64).Select(i => $"missing-{i}@test").ToList();
        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                statHandler: (ids, _, _) => ids.Select(id => new PipelinedStatResult
                {
                    SegmentId = id,
                    Exists = false,
                }))));

        var result = await service.RunAsync(
            TestProvider, 10, BenchmarkIntensity.Quick, BenchmarkMode.Health, CancellationToken.None);

        Assert.NotNull(result.HealthPipelining);
        Assert.False(result.HealthPipelining!.Reliable);
        Assert.Equal(0, result.HealthPipelining.RecommendedDepth);
        Assert.Contains(result.Warnings, w => w.Contains("None of the test articles were found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthBenchmarkDoesNotRecommendWhenOnlyDepth1Succeeds()
    {
        var pool = Enumerable.Range(0, 64).Select(i => $"seg-{i}@test").ToList();
        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                statHandler: (ids, depth, _) =>
                {
                    if (depth > 1) throw new InvalidOperationException("Pipelined STAT unsupported.");
                    return ids.Select(id => new PipelinedStatResult
                    {
                        SegmentId = id,
                        Exists = !id.Contains("@invalid.local", StringComparison.Ordinal),
                    });
                })));

        var result = await service.RunAsync(
            TestProvider, 10, BenchmarkIntensity.Quick, BenchmarkMode.Health, CancellationToken.None);

        Assert.NotNull(result.HealthPipelining);
        Assert.False(result.HealthPipelining!.Reliable);
        Assert.Equal(0, result.HealthPipelining.RecommendedDepth);
        Assert.Contains(result.Warnings, w => w.Contains("Only non-pipelined STAT (depth 1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthBenchmarkSkipsMissingCandidateReleaseAndSelectsPresentRelease()
    {
        var missingRelease = Enumerable.Range(0, 64).Select(i => $"backbone-a-{i}@test").ToList();
        var presentRelease = Enumerable.Range(0, 64).Select(i => $"backbone-b-{i}@test").ToList();
        var testedIds = new List<string>();

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(new List<List<string>> { missingRelease, presentRelease }),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                singleStatHandler: (id, _) => Task.FromResult(new UsenetStatResponse
                {
                    ResponseCode = id.StartsWith("backbone-b-", StringComparison.Ordinal) ? 223 : 430,
                    ResponseMessage = id.StartsWith("backbone-b-", StringComparison.Ordinal) ? "223 OK" : "430 missing",
                    ArticleExists = id.StartsWith("backbone-b-", StringComparison.Ordinal),
                }),
                statHandler: (ids, _, _) =>
                {
                    testedIds.AddRange(ids);
                    return ids.Select(id => new PipelinedStatResult
                    {
                        SegmentId = id,
                        Exists = id.StartsWith("backbone-b-", StringComparison.Ordinal),
                    });
                })));

        var result = await service.RunAsync(
            TestProvider, 10, BenchmarkIntensity.Quick, BenchmarkMode.Health, CancellationToken.None);

        Assert.NotNull(result.HealthPipelining);
        Assert.True(result.HealthPipelining!.Reliable);
        Assert.Contains(testedIds, id => id.StartsWith("backbone-b-", StringComparison.Ordinal));
        Assert.DoesNotContain(testedIds, id => id.StartsWith("backbone-a-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartupBenchmarkSkipsMissingCandidateReleaseAndSelectsPresentRelease()
    {
        var missingRelease = Enumerable.Range(0, 24).Select(i => $"missing-rel-{i}@test").ToList();
        var presentRelease = Enumerable.Range(0, 24).Select(i => $"present-rel-{i}@test").ToList();
        var fetchedIds = new List<string>();
        var payload = new byte[4096];

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(new List<List<string>> { missingRelease, presentRelease }),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                singleStatHandler: (id, _) => Task.FromResult(new UsenetStatResponse
                {
                    ResponseCode = id.StartsWith("present-rel-", StringComparison.Ordinal) ? 223 : 430,
                    ResponseMessage = id.StartsWith("present-rel-", StringComparison.Ordinal) ? "223 OK" : "430 missing",
                    ArticleExists = id.StartsWith("present-rel-", StringComparison.Ordinal),
                }),
                bodyHandler: (id, _) =>
                {
                    lock (fetchedIds) fetchedIds.Add(id);
                    return Task.FromResult(new UsenetDecodedBodyResponse
                    {
                        SegmentId = id,
                        ResponseCode = 222,
                        ResponseMessage = "222 body",
                        Stream = MakeYencStream(payload),
                    });
                },
                pipelinedBodyHandler: (ids, _, _) =>
                {
                    lock (fetchedIds) fetchedIds.AddRange(ids);
                    return ids.Select(id => new PipelinedBodyResult
                    {
                        SegmentId = id,
                        Found = true,
                        Stream = MakeYencStream(payload),
                    });
                })));

        var result = await service.RunAsync(
            TestProvider, 4, BenchmarkIntensity.Quick, BenchmarkMode.Startup, CancellationToken.None);

        Assert.NotNull(result.Startup);
        Assert.True(result.Startup!.NonPipelinedFirstMs > 0);
        Assert.All(fetchedIds, id => Assert.StartsWith("present-rel-", id, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthBenchmarkFallsBackCleanlyWhenCandidateProbeThrows()
    {
        var candidateA = Enumerable.Range(0, 64).Select(i => $"cand-a-{i}@test").ToList();
        var candidateB = Enumerable.Range(0, 64).Select(i => $"cand-b-{i}@test").ToList();

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(new List<List<string>> { candidateA, candidateB }),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                singleStatHandler: (_, _) => throw new InvalidOperationException("Transient STAT probe error"),
                statHandler: (ids, _, _) => ids.Select(id => new PipelinedStatResult
                {
                    SegmentId = id,
                    Exists = id.StartsWith("cand-a-", StringComparison.Ordinal),
                }))));

        var result = await service.RunAsync(
            TestProvider, 10, BenchmarkIntensity.Quick, BenchmarkMode.Health, CancellationToken.None);

        Assert.NotNull(result.HealthPipelining);
        Assert.True(result.HealthPipelining!.Reliable);
    }

    [Fact]
    public async Task StartupBenchmarkSurvivesSingleDepthFailureAndUsesDistinctBatches()
    {
        var pool = Enumerable.Range(0, 24).Select(i => $"startup-{i}@test").ToList();
        var baselineSeen = new HashSet<string>(StringComparer.Ordinal);
        var pipelinedSeen = new Dictionary<int, List<string>>();
        var payload = new byte[4096];

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                bodyHandler: (id, _) =>
                {
                    lock (baselineSeen) baselineSeen.Add(id);
                    return Task.FromResult(new UsenetDecodedBodyResponse
                    {
                        SegmentId = id,
                        ResponseCode = 222,
                        ResponseMessage = "222 body",
                        Stream = MakeYencStream(payload),
                    });
                },
                pipelinedBodyHandler: (ids, depth, _) =>
                {
                    lock (pipelinedSeen) pipelinedSeen[depth] = ids.ToList();
                    if (depth == 16) throw new InvalidOperationException("Depth 16 failed.");
                    return ids.Select(id => new PipelinedBodyResult
                    {
                        SegmentId = id,
                        Found = true,
                        Stream = MakeYencStream(payload),
                    });
                })));

        var result = await service.RunAsync(
            TestProvider, 4, BenchmarkIntensity.Quick, BenchmarkMode.Startup, CancellationToken.None);

        Assert.NotNull(result.Startup);
        Assert.Equal(8, result.Startup!.Segments);
        Assert.Equal(2, result.Startup.Pipelined.Count);
        var d8 = result.Startup.Pipelined.Single(p => p.Depth == 8);
        var d16 = result.Startup.Pipelined.Single(p => p.Depth == 16);
        Assert.True(d8.ReadyMs > 0);
        Assert.Equal(0, d16.ReadyMs);
        Assert.Contains(result.Warnings, w => w.Contains("16", StringComparison.Ordinal));
        Assert.Empty(baselineSeen.Intersect(pipelinedSeen[8]));
        Assert.Empty(pipelinedSeen[8].Intersect(pipelinedSeen[16]));
    }

    [Fact]
    public async Task SpeedSweepReusesHealthyConnectionsAndAvoidsDuplicateCapPoints()
    {
        var pool = Enumerable.Range(0, 250).Select(i => $"speed-{i}@test").ToList();
        var payload = new byte[512 * 1024];
        var activeConnections = 0;
        var totalOpened = 0;
        const int providerLimit = 2;

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) =>
            {
                var current = Interlocked.Increment(ref activeConnections);
                if (current > providerLimit)
                {
                    Interlocked.Decrement(ref activeConnections);
                    throw new CouldNotLoginToUsenetException("502 too many connections");
                }

                Interlocked.Increment(ref totalOpened);
                return ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                    bodyHandler: (id, _) => Task.FromResult(new UsenetDecodedBodyResponse
                    {
                        SegmentId = id,
                        ResponseCode = 222,
                        ResponseMessage = "222 body",
                        Stream = MakeYencStream(payload),
                    }),
                    onDispose: () => Interlocked.Decrement(ref activeConnections)));
            });

        var result = await service.RunAsync(
            TestProvider, 4, BenchmarkIntensity.Quick, BenchmarkMode.Speed, CancellationToken.None);

        Assert.Equal(providerLimit, result.ProviderConnectionCap);
        Assert.Contains("Provider capped connections at 2 (configured 4).", result.Warnings);
        Assert.Equal([1, 2], result.Sweep.Select(p => p.Connections).ToArray());
        // 1 latency connection + 2 reused sweep connections (no teardown between levels 1 -> 2 -> 4).
        Assert.Equal(3, totalOpened);
        Assert.Equal(0, activeConnections);
    }

    [Fact]
    public async Task SpeedSweepPropagatesCallerCancellation()
    {
        var pool = Enumerable.Range(0, 250).Select(i => $"cancel-{i}@test").ToList();
        using var cts = new CancellationTokenSource();
        var bodyCalls = 0;

        var service = new UsenetBenchmarkService(
            new WebsocketManager(),
            (_, _, _) => Task.FromResult(pool),
            (_, _) => ValueTask.FromResult<INntpClient>(new FakeBenchmarkNntpClient(
                bodyHandler: async (id, ct) =>
                {
                    if (Interlocked.Increment(ref bodyCalls) == 2)
                        await cts.CancelAsync();
                    await Task.Delay(50, ct);
                    return new UsenetDecodedBodyResponse
                    {
                        SegmentId = id,
                        ResponseCode = 222,
                        ResponseMessage = "222 body",
                        Stream = MakeYencStream(new byte[1024]),
                    };
                })));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RunAsync(TestProvider, 2, BenchmarkIntensity.Quick, BenchmarkMode.Speed, cts.Token));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("not-a-port")]
    public void RequestRejectsInvalidPort(string port)
    {
        var context = BuildFormContext(new Dictionary<string, string>
        {
            ["host"] = "news.example.com",
            ["user"] = "u",
            ["pass"] = "p",
            ["port"] = port,
            ["use-ssl"] = "true",
        });

        Assert.Throws<BadHttpRequestException>(() => new BenchmarkUsenetConnectionRequest(context));
    }

    [Fact]
    public void RequestParsesExplicitModeAndLegacyFallback()
    {
        var explicitContext = BuildFormContext(new Dictionary<string, string>
        {
            ["host"] = " news.example.com ",
            ["user"] = " user ",
            ["pass"] = " pass ",
            ["port"] = "563",
            ["use-ssl"] = "true",
            ["mode"] = "startup",
            ["is-metered"] = "true",
        });
        var explicitRequest = new BenchmarkUsenetConnectionRequest(explicitContext);
        Assert.Equal("news.example.com", explicitRequest.Host);
        Assert.Equal("user", explicitRequest.User);
        Assert.Equal(" pass ", explicitRequest.Pass);
        Assert.Equal(BenchmarkMode.Startup, explicitRequest.Mode);
        Assert.True(explicitRequest.IsMetered);

        var legacyContext = BuildFormContext(new Dictionary<string, string>
        {
            ["host"] = "news.example.com",
            ["user"] = "user",
            ["pass"] = "pass",
            ["port"] = "563",
            ["use-ssl"] = "true",
            ["health-only"] = "true",
        });
        var legacyRequest = new BenchmarkUsenetConnectionRequest(legacyContext);
        Assert.Equal(BenchmarkMode.Health, legacyRequest.Mode);
        Assert.False(legacyRequest.IsMetered);
    }

    private static YencStream MakeYencStream(byte[] payload) =>
        new CachedYencStream(
            new UsenetYencHeader
            {
                FileName = "benchmark.bin",
                FileSize = payload.Length,
                LineLength = 128,
                PartNumber = 1,
                TotalParts = 1,
                PartSize = payload.Length,
                PartOffset = 0,
            },
            new MemoryStream(payload, writable: false));

    private static DefaultHttpContext BuildFormContext(Dictionary<string, string> values)
    {
        var context = new DefaultHttpContext();
        context.Request.Form = new FormCollection(
            values.ToDictionary(kv => kv.Key, kv => new StringValues(kv.Value)));
        return context;
    }

    private sealed class FakeBenchmarkNntpClient(
        Func<string, CancellationToken, Task<UsenetDecodedBodyResponse>>? bodyHandler = null,
        Func<string, CancellationToken, Task<UsenetStatResponse>>? singleStatHandler = null,
        Func<IReadOnlyList<string>, int, CancellationToken, IEnumerable<PipelinedStatResult>>? statHandler = null,
        Func<IReadOnlyList<string>, int, CancellationToken, IEnumerable<PipelinedBodyResult>>? pipelinedBodyHandler = null,
        Action? onDispose = null) : NntpClient
    {
        private int _disposed;

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) =>
            Task.FromResult(new UsenetResponse { ResponseCode = 281, ResponseMessage = "281 OK" });

        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            singleStatHandler is not null
                ? singleStatHandler((string)segmentId, cancellationToken)
                : Task.FromResult(new UsenetStatResponse { ResponseCode = 223, ResponseMessage = "223 OK", ArticleExists = true });

        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            bodyHandler is not null
                ? bodyHandler((string)segmentId, cancellationToken)
                : throw new UsenetArticleNotFoundException((string)segmentId);

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
            DecodedBodyAsync(segmentId, cancellationToken);

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new UsenetDateResponse
            {
                ResponseCode = 111,
                ResponseMessage = "111 20261210120000",
                DateTime = DateTimeOffset.UtcNow,
            });

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (statHandler is null) yield break;
            foreach (var item in statHandler(segmentIds, depth, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
            IReadOnlyList<string> segmentIds,
            int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (pipelinedBodyHandler is null) yield break;
            foreach (var item in pipelinedBodyHandler(segmentIds, depth, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose?.Invoke();
        }
    }
}
