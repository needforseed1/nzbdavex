using Microsoft.Extensions.DependencyInjection;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Queue;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Services.Benchmark;

/// <summary>
/// Runs a multi-provider benchmark sequentially in the background on the server
/// so mobile screen-lock, tab switches, or VPN blips cannot interrupt it.
/// Holds a single <see cref="BenchmarkGate"/> across the entire batch and
/// suspends idle pool prewarming per target host.
/// </summary>
public sealed class BenchmarkAllCoordinator
{
    internal delegate Task<BenchmarkResult> StepRunner(
        UsenetProviderConfig.ConnectionDetails provider,
        int configuredMaxConnections,
        BenchmarkIntensity intensity,
        BenchmarkMode mode,
        bool isMetered,
        Action<BenchmarkProgressUpdate> onProgress,
        CancellationToken ct);

    private sealed record PlannedStep(BenchmarkAllProviderInput Provider, BenchmarkMode Mode);

    private static readonly TimeSpan DefaultPrewarmSettleDelay = TimeSpan.FromMilliseconds(500);

    private readonly BenchmarkGate _benchmarkGate;
    private readonly Func<string?, IDisposable> _suspendPrewarming;
    private readonly Func<Task> _pauseHealthChecksAsync;
    private readonly Func<string?> _getActiveTrafficWarning;
    private readonly StepRunner _stepRunner;
    private readonly TimeSpan _prewarmSettleDelay;

    private readonly object _sync = new();
    private string _runId = "";
    private string _state = "idle";
    private BenchmarkIntensity _intensity = BenchmarkIntensity.Quick;
    private bool _includeMeteredBodyTests;
    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _finishedAtUtc;
    private int _totalSteps;
    private int _completedSteps;
    private BenchmarkAllActiveStep? _activeStep;
    private BenchmarkProgressUpdate? _stepProgress;
    private Dictionary<string, BenchmarkAllProviderOutcome> _outcomes = new(StringComparer.Ordinal);
    private string? _error;
    private CancellationTokenSource? _cts;
    private Task _runTask = Task.CompletedTask;

    public BenchmarkAllCoordinator(
        IServiceScopeFactory scopeFactory,
        BenchmarkGate benchmarkGate,
        ActiveReadRegistry activeReads,
        QueueManager queueManager,
        HealthRecheckCoordinator healthRecheckCoordinator,
        UsenetStreamingClient usenetClient)
        : this(
            benchmarkGate,
            host => usenetClient.SuspendIdlePrewarming(host),
            async () =>
            {
                if (healthRecheckCoordinator.ActiveRun is null) return;
                healthRecheckCoordinator.RequestPause();
                for (var waited = 0; waited < 10 && healthRecheckCoordinator.ActiveRun is not null; waited++)
                    await Task.Delay(25).ConfigureAwait(false);
            },
            () => BuildActiveTrafficWarning(activeReads, queueManager, healthRecheckCoordinator),
            async (provider, maxConnections, intensity, mode, isMetered, onProgress, ct) =>
            {
                using var scope = scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<UsenetBenchmarkService>();
                return await service.RunAsync(
                    provider, maxConnections, intensity, mode, ct, isMetered, onProgress).ConfigureAwait(false);
            },
            DefaultPrewarmSettleDelay)
    {
    }

    internal BenchmarkAllCoordinator(
        BenchmarkGate benchmarkGate,
        Func<string?, IDisposable> suspendPrewarming,
        Func<Task> pauseHealthChecksAsync,
        Func<string?> getActiveTrafficWarning,
        StepRunner stepRunner,
        TimeSpan? prewarmSettleDelay = null)
    {
        _benchmarkGate = benchmarkGate;
        _suspendPrewarming = suspendPrewarming;
        _pauseHealthChecksAsync = pauseHealthChecksAsync;
        _getActiveTrafficWarning = getActiveTrafficWarning;
        _stepRunner = stepRunner;
        _prewarmSettleDelay = prewarmSettleDelay ?? TimeSpan.Zero;
    }

    internal Task CurrentRunTask
    {
        get { lock (_sync) return _runTask; }
    }

    public BenchmarkAllStatusSnapshot GetSnapshot()
    {
        lock (_sync) return BuildSnapshotLocked();
    }

    public (bool Started, string? Error, BenchmarkAllStatusSnapshot Snapshot) Start(
        IReadOnlyList<BenchmarkAllProviderInput> providers,
        BenchmarkIntensity intensity,
        bool includeMeteredBodyTests,
        int playbackConnectionLimit)
    {
        var steps = BuildSteps(providers, includeMeteredBodyTests);
        if (steps.Count == 0)
            return (false, "No eligible providers to benchmark.", GetSnapshot());

        IDisposable? gateScope = null;
        string runId;
        CancellationTokenSource cts;

        lock (_sync)
        {
            if (_state == "running")
                return (false, "A full provider benchmark is already running.", BuildSnapshotLocked());

            if (!_benchmarkGate.TryEnter(out gateScope))
                return (false, "Another provider benchmark is already running. Wait for it to finish before starting a new one.", BuildSnapshotLocked());

            runId = Guid.NewGuid().ToString("N");
            cts = CancellationTokenSource.CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
            _runId = runId;
            _state = "running";
            _intensity = intensity;
            _includeMeteredBodyTests = includeMeteredBodyTests;
            _startedAtUtc = DateTimeOffset.UtcNow;
            _finishedAtUtc = null;
            _totalSteps = steps.Count;
            _completedSteps = 0;
            _activeStep = null;
            _stepProgress = null;
            _outcomes = new Dictionary<string, BenchmarkAllProviderOutcome>(StringComparer.Ordinal);
            _error = null;
            _cts = cts;

            var effectivePlaybackLimit = playbackConnectionLimit > 0 ? playbackConnectionLimit : 15;
            _runTask = Task.Run(() => RunBatchAsync(runId, gateScope!, cts, steps, intensity, effectivePlaybackLimit));
            return (true, null, BuildSnapshotLocked());
        }
    }

    public BenchmarkAllStatusSnapshot Cancel(string? runId = null)
    {
        CancellationTokenSource? toCancel = null;
        BenchmarkAllStatusSnapshot snapshot;
        lock (_sync)
        {
            if (_state == "running" && (string.IsNullOrWhiteSpace(runId) || string.Equals(_runId, runId, StringComparison.Ordinal)))
                toCancel = _cts;
            snapshot = BuildSnapshotLocked();
        }

        if (toCancel is not null)
        {
            try { toCancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        return snapshot;
    }

    private async Task RunBatchAsync(
        string runId,
        IDisposable gateScope,
        CancellationTokenSource cts,
        List<PlannedStep> steps,
        BenchmarkIntensity intensity,
        int playbackConnectionLimit)
    {
        var ct = cts.Token;
        var finalState = "completed";
        string? topLevelError = null;
        var recommendedConnectionsById = new Dictionary<string, int>(StringComparer.Ordinal);

        try
        {
            using (gateScope)
            {
                await _pauseHealthChecksAsync().ConfigureAwait(false);

                // Suspend prewarming and close idle sockets across ALL providers
                // once for the entire batch so no provider reopens warm sockets
                // between steps or competes during another provider's test.
                using var prewarmSuspension = _suspendPrewarming(null);
                if (_prewarmSettleDelay > TimeSpan.Zero)
                    await Task.Delay(_prewarmSettleDelay, ct).ConfigureAwait(false);

                for (var stepIndex = 0; stepIndex < steps.Count; stepIndex++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        finalState = "cancelled";
                        break;
                    }

                    var step = steps[stepIndex];
                    var provider = step.Provider;
                    var modeWire = ToWireMode(step.Mode);

                    // Give the remote NNTP server a brief settle window after a
                    // multi-connection speed sweep closes sockets on the same
                    // provider before opening startup baseline connections.
                    if (_prewarmSettleDelay > TimeSpan.Zero
                        && step.Mode == BenchmarkMode.Startup
                        && stepIndex > 0
                        && steps[stepIndex - 1].Mode == BenchmarkMode.Speed
                        && string.Equals(steps[stepIndex - 1].Provider.Id, provider.Id, StringComparison.Ordinal))
                    {
                        await Task.Delay(_prewarmSettleDelay, ct).ConfigureAwait(false);
                    }

                    lock (_sync)
                    {
                        if (_runId != runId) break;
                        _activeStep = new BenchmarkAllActiveStep
                        {
                            StepIndex = stepIndex,
                            TotalSteps = steps.Count,
                            ProviderId = provider.Id,
                            ProviderLabel = provider.Label,
                            Mode = modeWire,
                        };
                        _stepProgress = new BenchmarkProgressUpdate
                        {
                            Phase = "latency",
                            Status = $"Starting {FormatModeLabel(step.Mode)}…",
                            Percent = 0,
                            DataUsedBytes = 0,
                            Sweep = [],
                        };
                    }

                    var maxConns = step.Mode == BenchmarkMode.Startup
                        ? Math.Max(1, Math.Min(
                            recommendedConnectionsById.TryGetValue(provider.Id, out var rec)
                                ? rec
                                : (provider.MaxConnections > 0 ? provider.MaxConnections : 10),
                            playbackConnectionLimit))
                        : (provider.MaxConnections > 0 ? provider.MaxConnections : 10);

                    var trafficWarning = _getActiveTrafficWarning();

                    try
                    {
                        var result = await _stepRunner(
                            provider.ToConnectionDetails(),
                            maxConns,
                            intensity,
                            step.Mode,
                            provider.IsMetered,
                            update => UpdateStepProgress(runId, update),
                            ct).ConfigureAwait(false);

                        if (trafficWarning is not null)
                            result.Warnings.Insert(0, trafficWarning);

                        if (step.Mode == BenchmarkMode.Speed
                            && result.ThroughputTested
                            && result.RecommendedConnections is int recConns and > 0)
                        {
                            recommendedConnectionsById[provider.Id] = recConns;
                        }

                        RecordStepResult(runId, provider, step.Mode, result);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        finalState = "cancelled";
                        break;
                    }
                    catch (Exception e)
                    {
                        var message = MapStepError(e);
                        Log.Debug(e, "Benchmark-all step {Mode} failed for {Provider}", step.Mode, provider.Label);
                        RecordStepError(runId, provider, step.Mode, message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            finalState = "cancelled";
        }
        catch (Exception e)
        {
            finalState = "failed";
            topLevelError = e.Message;
            Log.Warning(e, "Benchmark-all background run failed unexpectedly.");
        }
        finally
        {
            lock (_sync)
            {
                if (_runId == runId)
                {
                    _state = finalState;
                    _error = topLevelError;
                    _activeStep = null;
                    _stepProgress = null;
                    _finishedAtUtc = DateTimeOffset.UtcNow;
                    _cts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void UpdateStepProgress(string runId, BenchmarkProgressUpdate update)
    {
        if (string.Equals(update.Phase, "done", StringComparison.Ordinal)) return;
        lock (_sync)
        {
            if (_runId != runId || _state != "running") return;
            _stepProgress = new BenchmarkProgressUpdate
            {
                Phase = update.Phase,
                Status = update.Status,
                Percent = update.Percent,
                CurrentConnections = update.CurrentConnections,
                DataUsedBytes = update.DataUsedBytes,
                Sweep = update.Sweep.Select(p => new BenchmarkSweepPoint
                {
                    Connections = p.Connections,
                    MbPerSec = p.MbPerSec,
                }).ToList(),
            };
        }
    }

    private void RecordStepResult(string runId, BenchmarkAllProviderInput provider, BenchmarkMode mode, BenchmarkResult result)
    {
        lock (_sync)
        {
            if (_runId != runId) return;
            var outcome = GetOrCreateOutcomeLocked(provider);
            if (mode == BenchmarkMode.Speed)
            {
                double? bestSpeed = result.ThroughputTested && result.Sweep.Count > 0
                    ? result.Sweep.Max(p => p.MbPerSec)
                    : null;
                outcome.Speed = new BenchmarkAllSpeedOutcome
                {
                    RecommendedConnections = result.ThroughputTested ? result.RecommendedConnections : null,
                    BestMbPerSec = bestSpeed,
                    Sweep = result.Sweep.Select(p => new BenchmarkSweepPoint
                    {
                        Connections = p.Connections,
                        MbPerSec = p.MbPerSec,
                    }).ToList(),
                    ProviderCap = result.ProviderConnectionCap,
                    LatencyAvgMs = result.Latency?.AvgMs,
                    DataUsedBytes = result.DataUsedBytes,
                    Warnings = [.. result.Warnings],
                };
            }
            else if (mode == BenchmarkMode.Startup)
            {
                var startup = result.Startup;
                var tested = startup is { NonPipelinedReadyMs: > 0, NonPipelinedFirstMs: > 0 };
                outcome.Startup = new BenchmarkAllStartupOutcome
                {
                    Tested = tested,
                    RecommendPlaybackPipelining = startup?.RecommendPlaybackPipelining == true,
                    RecommendedDepth = startup?.RecommendedDepth ?? 0,
                    NonPipelinedFirstMs = startup?.NonPipelinedFirstMs ?? 0,
                    NonPipelinedReadyMs = startup?.NonPipelinedReadyMs ?? 0,
                    Pipelined = startup?.Pipelined.Select(p => new BenchmarkStartupPipeliningPoint
                    {
                        Depth = p.Depth,
                        FirstMs = p.FirstMs,
                        ReadyMs = p.ReadyMs,
                    }).ToList() ?? [],
                    DataUsedBytes = result.DataUsedBytes,
                    Warnings = [.. result.Warnings],
                };
            }
            else
            {
                var health = result.HealthPipelining;
                outcome.Health = new BenchmarkAllHealthOutcome
                {
                    Tested = health is not null,
                    Reliable = health?.Reliable == true,
                    RecommendedDepth = health?.RecommendedDepth ?? 0,
                    AnyFound = health?.Tested.Any(p => p.Found > 0) == true,
                    LatencyAvgMs = result.Latency?.AvgMs,
                    Warnings = [.. result.Warnings],
                };
            }

            _completedSteps++;
        }
    }

    private void RecordStepError(string runId, BenchmarkAllProviderInput provider, BenchmarkMode mode, string error)
    {
        lock (_sync)
        {
            if (_runId != runId) return;
            var outcome = GetOrCreateOutcomeLocked(provider);
            if (mode == BenchmarkMode.Speed)
                outcome.Speed = new BenchmarkAllSpeedOutcome { Error = error };
            else if (mode == BenchmarkMode.Startup)
                outcome.Startup = new BenchmarkAllStartupOutcome { Error = error };
            else
                outcome.Health = new BenchmarkAllHealthOutcome { Error = error };

            _completedSteps++;
        }
    }

    private BenchmarkAllProviderOutcome GetOrCreateOutcomeLocked(BenchmarkAllProviderInput provider)
    {
        if (!_outcomes.TryGetValue(provider.Id, out var outcome))
        {
            outcome = new BenchmarkAllProviderOutcome
            {
                ProviderId = provider.Id,
                ProviderLabel = provider.Label,
            };
            _outcomes[provider.Id] = outcome;
        }

        return outcome;
    }

    private BenchmarkAllStatusSnapshot BuildSnapshotLocked()
    {
        var outcomesCopy = new Dictionary<string, BenchmarkAllProviderOutcome>(_outcomes.Count, StringComparer.Ordinal);
        foreach (var (id, o) in _outcomes)
        {
            outcomesCopy[id] = new BenchmarkAllProviderOutcome
            {
                ProviderId = o.ProviderId,
                ProviderLabel = o.ProviderLabel,
                Speed = o.Speed is null
                    ? null
                    : new BenchmarkAllSpeedOutcome
                    {
                        RecommendedConnections = o.Speed.RecommendedConnections,
                        BestMbPerSec = o.Speed.BestMbPerSec,
                        Sweep = o.Speed.Sweep.Select(p => new BenchmarkSweepPoint
                        {
                            Connections = p.Connections,
                            MbPerSec = p.MbPerSec,
                        }).ToList(),
                        ProviderCap = o.Speed.ProviderCap,
                        LatencyAvgMs = o.Speed.LatencyAvgMs,
                        DataUsedBytes = o.Speed.DataUsedBytes,
                        Warnings = [.. o.Speed.Warnings],
                        Error = o.Speed.Error,
                    },
                Startup = o.Startup is null
                    ? null
                    : new BenchmarkAllStartupOutcome
                    {
                        Tested = o.Startup.Tested,
                        RecommendPlaybackPipelining = o.Startup.RecommendPlaybackPipelining,
                        RecommendedDepth = o.Startup.RecommendedDepth,
                        NonPipelinedFirstMs = o.Startup.NonPipelinedFirstMs,
                        NonPipelinedReadyMs = o.Startup.NonPipelinedReadyMs,
                        Pipelined = o.Startup.Pipelined.Select(p => new BenchmarkStartupPipeliningPoint
                        {
                            Depth = p.Depth,
                            FirstMs = p.FirstMs,
                            ReadyMs = p.ReadyMs,
                        }).ToList(),
                        DataUsedBytes = o.Startup.DataUsedBytes,
                        Warnings = [.. o.Startup.Warnings],
                        Error = o.Startup.Error,
                    },
                Health = o.Health is null
                    ? null
                    : new BenchmarkAllHealthOutcome
                    {
                        Tested = o.Health.Tested,
                        Reliable = o.Health.Reliable,
                        RecommendedDepth = o.Health.RecommendedDepth,
                        AnyFound = o.Health.AnyFound,
                        LatencyAvgMs = o.Health.LatencyAvgMs,
                        Warnings = [.. o.Health.Warnings],
                        Error = o.Health.Error,
                    },
            };
        }

        return new BenchmarkAllStatusSnapshot
        {
            RunId = _runId,
            State = _state,
            Intensity = _intensity == BenchmarkIntensity.Thorough ? "thorough" : "quick",
            IncludeMeteredBodyTests = _includeMeteredBodyTests,
            StartedAtUtc = _startedAtUtc,
            FinishedAtUtc = _finishedAtUtc,
            TotalSteps = _totalSteps,
            CompletedSteps = _completedSteps,
            ActiveStep = _activeStep is null
                ? null
                : new BenchmarkAllActiveStep
                {
                    StepIndex = _activeStep.StepIndex,
                    TotalSteps = _activeStep.TotalSteps,
                    ProviderId = _activeStep.ProviderId,
                    ProviderLabel = _activeStep.ProviderLabel,
                    Mode = _activeStep.Mode,
                },
            StepProgress = _stepProgress is null
                ? null
                : new BenchmarkProgressUpdate
                {
                    Phase = _stepProgress.Phase,
                    Status = _stepProgress.Status,
                    Percent = _stepProgress.Percent,
                    CurrentConnections = _stepProgress.CurrentConnections,
                    DataUsedBytes = _stepProgress.DataUsedBytes,
                    Sweep = _stepProgress.Sweep.Select(p => new BenchmarkSweepPoint
                    {
                        Connections = p.Connections,
                        MbPerSec = p.MbPerSec,
                    }).ToList(),
                },
            Outcomes = outcomesCopy,
            Error = _error,
        };
    }

    private static List<PlannedStep> BuildSteps(
        IReadOnlyList<BenchmarkAllProviderInput> providers,
        bool includeMeteredBodyTests)
    {
        var steps = new List<PlannedStep>();
        foreach (var provider in providers)
        {
            if (provider.Type == ProviderType.Disabled) continue;
            if (string.IsNullOrWhiteSpace(provider.Id)
                || string.IsNullOrWhiteSpace(provider.Host)
                || provider.Port is < 1 or > 65_535
                || string.IsNullOrWhiteSpace(provider.User)
                || string.IsNullOrEmpty(provider.Pass))
                continue;

            var label = string.IsNullOrWhiteSpace(provider.Label) ? provider.Host.Trim() : provider.Label.Trim();
            var normalized = new BenchmarkAllProviderInput
            {
                Id = provider.Id,
                Label = label,
                Type = provider.Type,
                Host = provider.Host.Trim(),
                Port = provider.Port,
                UseSsl = provider.UseSsl,
                User = provider.User.Trim(),
                Pass = provider.Pass,
                MaxConnections = provider.MaxConnections > 0 ? provider.MaxConnections : 10,
                PrepOnly = provider.PrepOnly,
                IsMetered = provider.IsMetered,
            };

            var canSpeed = normalized.Type != ProviderType.HealthChecksOnly;
            var canPlayback = !normalized.PrepOnly && normalized.Type is ProviderType.Pooled
                or ProviderType.BackupAndStats or ProviderType.BackupOnly;
            var canHealth = normalized.Type is ProviderType.Pooled
                or ProviderType.BackupAndStats
                or ProviderType.BackupOnly
                or ProviderType.HealthChecksOnly;
            var allowBody = !normalized.IsMetered || includeMeteredBodyTests;

            if (canSpeed && allowBody) steps.Add(new PlannedStep(normalized, BenchmarkMode.Speed));
            if (canPlayback && allowBody) steps.Add(new PlannedStep(normalized, BenchmarkMode.Startup));
            if (canHealth) steps.Add(new PlannedStep(normalized, BenchmarkMode.Health));
        }

        return steps;
    }

    private static string? BuildActiveTrafficWarning(
        ActiveReadRegistry activeReads,
        QueueManager queueManager,
        HealthRecheckCoordinator healthRecheckCoordinator)
    {
        var streamsActive = activeReads.Count;
        var (inProgressItem, _) = queueManager.GetInProgressQueueItem();
        var healthCheckActive = healthRecheckCoordinator.ActiveRun is not null;
        if (inProgressItem is null && streamsActive == 0 && !healthCheckActive)
            return null;

        var bits = new List<string>();
        if (inProgressItem is not null) bits.Add("a download was still finishing");
        if (streamsActive > 0) bits.Add($"{streamsActive} active stream{(streamsActive == 1 ? "" : "s")}");
        if (healthCheckActive) bits.Add("a background health check was still pausing");
        return $"Heads up: {string.Join(" and ", bits)} during the test — those connections couldn't be paused, " +
               "so the numbers may read a little low. Re-run when fully idle for the cleanest result.";
    }

    private static string MapStepError(Exception e) => e switch
    {
        CouldNotConnectToUsenetException => "Couldn't connect to the provider. Check the host, port and SSL settings.",
        CouldNotLoginToUsenetException => "Couldn't log in to the provider. Check the username and password.",
        TimeoutException => "Connection to the provider timed out. Check the host, port, SSL settings and network.",
        _ => string.IsNullOrWhiteSpace(e.Message) ? "Benchmark step failed." : e.Message,
    };

    private static string ToWireMode(BenchmarkMode mode) => mode switch
    {
        BenchmarkMode.Startup => "startup",
        BenchmarkMode.Health => "health",
        _ => "speed",
    };

    private static string FormatModeLabel(BenchmarkMode mode) => mode switch
    {
        BenchmarkMode.Startup => "playback pipeline",
        BenchmarkMode.Health => "article checks",
        _ => "connections",
    };
}
