using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Benchmark;

namespace NzbWebDAV.Tests.Services.Benchmark;

public class BenchmarkAllCoordinatorTests
{
    private static BenchmarkAllProviderInput MakeProvider(
        string id,
        ProviderType type = ProviderType.Pooled,
        bool isMetered = false,
        int maxConnections = 40) => new()
    {
        Id = id,
        Label = id,
        Type = type,
        Host = $"{id}.example.test",
        Port = 563,
        UseSsl = true,
        User = "user",
        Pass = "pass",
        MaxConnections = maxConnections,
        IsMetered = isMetered,
    };

    [Fact]
    public async Task RunsEligibleStepsSequentiallyUnderSingleGateAndChainsRecommendedConnections()
    {
        var gate = new BenchmarkGate();
        var observedSteps = new List<(string Host, BenchmarkMode Mode, int MaxConns, bool GatePaused)>();
        var suspendedHosts = new List<string?>();

        var coordinator = new BenchmarkAllCoordinator(
            gate,
            host =>
            {
                suspendedHosts.Add(host);
                return new ActionDisposable(() => { });
            },
            () => Task.CompletedTask,
            () => null,
            (provider, maxConns, _, mode, _, _, _) =>
            {
                observedSteps.Add((provider.Host, mode, maxConns, gate.IsPaused));
                return Task.FromResult(mode switch
                {
                    BenchmarkMode.Speed => new BenchmarkResult
                    {
                        ThroughputTested = true,
                        RecommendedConnections = 12,
                        Sweep = [new BenchmarkSweepPoint { Connections = 12, MbPerSec = 95 }],
                        DataUsedBytes = 50_000_000,
                    },
                    BenchmarkMode.Startup => new BenchmarkResult
                    {
                        ThroughputTested = true,
                        StartupOnly = true,
                        Startup = new BenchmarkStartup
                        {
                            Segments = 8,
                            NonPipelinedConnections = maxConns,
                            NonPipelinedFirstMs = 100,
                            NonPipelinedReadyMs = 400,
                            RecommendPlaybackPipelining = true,
                            RecommendedDepth = 8,
                        },
                        DataUsedBytes = 6_000_000,
                    },
                    _ => new BenchmarkResult
                    {
                        ThroughputTested = true,
                        HealthOnly = true,
                        HealthPipelining = new BenchmarkHealthPipelining
                        {
                            ArticlesPerRound = 64,
                            Rounds = 2,
                            Reliable = true,
                            RecommendedDepth = 32,
                            Tested = [new BenchmarkHealthPipeliningPoint { Depth = 32, Found = 63, Reliable = true }],
                        },
                    },
                });
            });

        var providers = new[]
        {
            MakeProvider("primary", ProviderType.Pooled, maxConnections: 50),
            MakeProvider("block", ProviderType.BackupAndStats, isMetered: true, maxConnections: 20),
            MakeProvider("backup-only", ProviderType.BackupOnly, isMetered: true, maxConnections: 15),
            MakeProvider("disabled", ProviderType.Disabled),
        };

        var (started, error, _) = coordinator.Start(
            providers, BenchmarkIntensity.Quick, includeMeteredBodyTests: false, playbackConnectionLimit: 15);

        Assert.True(started);
        Assert.Null(error);

        await coordinator.CurrentRunTask;

        Assert.False(gate.IsPaused);
        Assert.Equal(5, observedSteps.Count);
        Assert.All(observedSteps, s => Assert.True(s.GatePaused));
        // Primary runs speed (50), startup (chained to recommended 12, clamped by 15), health (50).
        Assert.Equal(("primary.example.test", BenchmarkMode.Speed, 50), (observedSteps[0].Host, observedSteps[0].Mode, observedSteps[0].MaxConns));
        Assert.Equal(("primary.example.test", BenchmarkMode.Startup, 12), (observedSteps[1].Host, observedSteps[1].Mode, observedSteps[1].MaxConns));
        Assert.Equal(("primary.example.test", BenchmarkMode.Health, 50), (observedSteps[2].Host, observedSteps[2].Mode, observedSteps[2].MaxConns));
        // Metered BackupAndStats and BackupOnly skip body tests and run 0-byte health STAT tests.
        Assert.Equal(("block.example.test", BenchmarkMode.Health, 20), (observedSteps[3].Host, observedSteps[3].Mode, observedSteps[3].MaxConns));
        Assert.Equal(("backup-only.example.test", BenchmarkMode.Health, 15), (observedSteps[4].Host, observedSteps[4].Mode, observedSteps[4].MaxConns));

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal("completed", snapshot.State);
        Assert.Equal(5, snapshot.CompletedSteps);
        Assert.Equal(12, snapshot.Outcomes["primary"].Speed!.RecommendedConnections);
        Assert.Equal(95, snapshot.Outcomes["primary"].Speed!.BestMbPerSec);
        Assert.Single(snapshot.Outcomes["primary"].Speed!.Sweep);
        Assert.Equal(12, snapshot.Outcomes["primary"].Speed!.Sweep[0].Connections);
        Assert.True(snapshot.Outcomes["primary"].Startup!.RecommendPlaybackPipelining);
        Assert.Equal(32, snapshot.Outcomes["block"].Health!.RecommendedDepth);
        // Prewarming is suspended once across ALL providers (host == null) for the full batch.
        Assert.Equal(new string?[] { null }, suspendedHosts);
    }

    [Fact]
    public async Task RejectsConcurrentStartAndCancelsCleanlyPreservingPartialResults()
    {
        var gate = new BenchmarkGate();
        var secondStepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var coordinator = new BenchmarkAllCoordinator(
            gate,
            _ => new ActionDisposable(() => { }),
            () => Task.CompletedTask,
            () => null,
            async (_, _, _, mode, _, _, ct) =>
            {
                if (mode == BenchmarkMode.Speed)
                {
                    return new BenchmarkResult
                    {
                        ThroughputTested = true,
                        RecommendedConnections = 16,
                        Sweep = [new BenchmarkSweepPoint { Connections = 16, MbPerSec = 80 }],
                    };
                }

                secondStepEntered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return new BenchmarkResult();
            });

        var providers = new[] { MakeProvider("primary", ProviderType.Pooled) };
        var (started, _, firstSnapshot) = coordinator.Start(
            providers, BenchmarkIntensity.Quick, includeMeteredBodyTests: false, playbackConnectionLimit: 15);
        Assert.True(started);

        await secondStepEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var (secondStarted, secondError, _) = coordinator.Start(
            providers, BenchmarkIntensity.Quick, includeMeteredBodyTests: false, playbackConnectionLimit: 15);
        Assert.False(secondStarted);
        Assert.NotNull(secondError);

        coordinator.Cancel(firstSnapshot.RunId);
        await coordinator.CurrentRunTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(gate.IsPaused);
        var finalSnapshot = coordinator.GetSnapshot();
        Assert.Equal("cancelled", finalSnapshot.State);
        Assert.Equal(16, finalSnapshot.Outcomes["primary"].Speed!.RecommendedConnections);
    }

    [Fact]
    public async Task IsolatesSingleProviderFailureAndContinuesRemainingProviders()
    {
        var gate = new BenchmarkGate();
        var coordinator = new BenchmarkAllCoordinator(
            gate,
            _ => new ActionDisposable(() => { }),
            () => Task.CompletedTask,
            () => null,
            (provider, _, _, _, _, _, _) =>
            {
                if (provider.Host.StartsWith("broken", StringComparison.Ordinal))
                    throw new TimeoutException("timed out");
                return Task.FromResult(new BenchmarkResult
                {
                    ThroughputTested = true,
                    HealthOnly = true,
                    HealthPipelining = new BenchmarkHealthPipelining
                    {
                        Reliable = true,
                        RecommendedDepth = 16,
                        Tested = [new BenchmarkHealthPipeliningPoint { Depth = 16, Found = 63, Reliable = true }],
                    },
                });
            });

        var providers = new[]
        {
            MakeProvider("broken", ProviderType.HealthChecksOnly),
            MakeProvider("good", ProviderType.HealthChecksOnly),
        };

        var (started, _, _) = coordinator.Start(
            providers, BenchmarkIntensity.Quick, includeMeteredBodyTests: false, playbackConnectionLimit: 15);
        Assert.True(started);

        await coordinator.CurrentRunTask;

        var snapshot = coordinator.GetSnapshot();
        Assert.Equal("completed", snapshot.State);
        Assert.Contains("timed out", snapshot.Outcomes["broken"].Health!.Error!, StringComparison.OrdinalIgnoreCase);
        Assert.True(snapshot.Outcomes["good"].Health!.Reliable);
        Assert.Equal(16, snapshot.Outcomes["good"].Health!.RecommendedDepth);
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }
}
