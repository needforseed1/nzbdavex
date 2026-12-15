using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Metrics;
using NzbWebDAV.Streams;
using NzbWebDAV.Utils;
using Serilog;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Clients.Usenet;

public class MultiProviderNntpClient(
    List<MultiConnectionNntpClient> providers,
    ProviderUsageTracker usageTracker,
    MetricsWriter? metricsWriter = null,
    ProviderBytesTracker? bytesTracker = null,
    Func<bool>? cascadeEnabled = null,
    int applicationConnectionLimit = UsenetStreamingClient.UnboundedConnectionLimit,
    Func<int>? warmValidationConnectionBudget = null,
    TimeSpan? providerAttemptTimeout = null,
    TimeSpan? providerOperationTimeout = null,
    ConnectionLifetimeBudget? connectionBudget = null,
    TimeSpan? indeterminateRecoveryBudget = null,
    TimeSpan? bulkStatProbeTimeout = null,
    TimeSpan? pipelinedStatResponseInactivityTimeout = null,
    TimeSpan? bodyProgressInactivityTimeout = null,
    WarmValidationCoordinator? validationCoordinator = null,
    TimeSpan? abandonedBodyDrainGrace = null,
    StatTrustTracker? statTrustTracker = null
) : NntpClient, IQueueConnectionWarmer
{
    private enum HealthConnectionAllocationMode
    {
        PreserveWarmup,
        ManageBulkHealth,
    }

    private const int HealthPrimeConnectionLimitPerProvider = 4;
    private const int BulkStatCanarySize = 8;
    private const int BulkStatCanaryLaneLimit = 8;
    private const int BulkStatProbeSize = 128;
    private const int BulkStatProbeThreshold = 128;
    private const int BulkStatProbeLaneLimit = 4;
    private const int SlowStatProbeLaneLimit = 16;
    private const int SlowStatCanaryMs = 250;
    private static readonly TimeSpan HealthConnectionPrimeTimeout = TimeSpan.FromSeconds(5);
    private const int HealthReclamationIdleFloor = 4;
    private const int HealthQuarantinedRecoveryIdleFloor = 8;
    private const int HealthRecoveryConnectionReserve = 4;
    private const int HealthRecoveryMaxConnectionsPerProvider = 8;
    // Recovery targets are usually misses, which some backends answer in
    // ~0.5 s each. Spread them so each connection finishes within the budget.
    private const int HealthRecoverySegmentsPerConnection = 64;
    private const int HealthSequentialRecoverySegmentLimit = 8;
    // Deliberately loose. The qualification probe samples a limited subset, so
    // its coverage estimate carries sampling error. A tighter bar here would
    // reject useful partial accounts on sampling noise alone.
    // Live coverage measured over the real batches is the sound signal for
    // demoting a provider mid-run; see BulkStatPlan.RecordAttempt.
    private const double PartialStatMinimumCoverage = 0.50;
    private static readonly TimeSpan BackupPeerJoinWindow = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan BulkStatProbeJoinWindow = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan BulkStatProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultProviderAttemptTimeout = TimeSpan.FromSeconds(5);
    // Silence, not slowness. A body that keeps delivering bytes is left alone
    // however slow it runs, because refetching costs more than finishing.
    private static readonly TimeSpan DefaultBodyProgressInactivityTimeout = TimeSpan.FromSeconds(5);
    // A healthy socket finishes the rest of one article well within this. A
    // slower one is not worth holding its connection and download permit for.
    private static readonly TimeSpan DefaultAbandonedBodyDrainGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultProviderOperationTimeout = TimeSpan.FromSeconds(15);
    // Long enough to absorb a player retrying the same seek, short enough that
    // a late-propagating article is found again soon.
    private static readonly TimeSpan PlaybackMissLifetime = TimeSpan.FromMinutes(2);
    private const int PlaybackMissCapacity = 4096;
    private const int PlaybackMissingRotationThreshold = 2;
    private static readonly TimeSpan PlaybackSessionMissingLifetime = TimeSpan.FromMinutes(30);
    private const int PlaybackSessionMissingCapacity = 128;
    private const int StatRecoveryConcurrencyLimit = 4;
    private const int HealthLaneGrowthHeadroom =
        UsenetStreamingClient.ConcurrentConnectionAttemptLimit;
    // Grow each provider in small waves. The operation-wide lane target may add
    // many lanes at once, but handing all of them to the fastest qualification
    // result can leave dozens waiting behind one pool while peers sit usable.
    private const int HealthProviderLaneGrowthHeadroom = 4;
    private static readonly TimeSpan HealthProviderLaneAdmissionPollInterval =
        TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan StatRecoveryAdmissionTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultIndeterminateRecoveryBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan IndeterminateRecoveryBudgetPerThousandSegments =
        TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxIndeterminateRecoveryBudget = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan SlowStatMissAllowance = TimeSpan.FromMilliseconds(750);
    // Cumulative, not consecutive: concurrent lanes complete out of order, so a
    // stale success must not erase a burst of failures. See RecordAttempt.
    private const int QuarantineFailureThreshold = 2;
    private const int PartialStallBackoffMinimumEvents = 4;
    private const int PartialStallBackoffMinimumLanes = 4;
    private const int PartialStallBackoffPercent = 1;
    private const int PartialStallBackoffNumerator = 3;
    private const int PartialStallBackoffDenominator = 4;
    private readonly SemaphoreSlim _statRecoveryGate = new(
        StatRecoveryConcurrencyLimit, StatRecoveryConcurrencyLimit);
    private static readonly AsyncLocal<Guid?> ReadSessionScope = new();
    private static readonly AsyncLocal<BulkStatPlan?> BulkStatPlanContext = new();
    private static readonly AsyncLocal<StatVerdictCollector?> VerdictCollectorContext = new();
    // Sampled queue checks include both direct streams and imports.
    // Library scans and full checks keep their bounded recovery policy.
    private static readonly AsyncLocal<int> SampledQueueHealth = new();

    internal static IDisposable BeginSampledQueueHealthScope(int lanes)
    {
        var previous = SampledQueueHealth.Value;
        SampledQueueHealth.Value = Math.Max(1, lanes);
        return new ScopeReleaser(() => SampledQueueHealth.Value = previous);
    }

    private static readonly AsyncLocal<bool> SampledStreamHealth = new();

    internal static IDisposable BeginSampledStreamHealthScope()
    {
        var previous = SampledStreamHealth.Value;
        SampledStreamHealth.Value = true;
        return new ScopeReleaser(() => SampledStreamHealth.Value = previous);
    }

    private readonly BackupRecoveryCoordinator _backupRecovery = new(
        HealthRecoveryConnectionReserve);
    private readonly ConcurrentDictionary<MultiConnectionNntpClient, long> _lastBackupFault = new();

    private bool RecentlyFaulted(MultiConnectionNntpClient provider) =>
        _lastBackupFault.TryGetValue(provider, out var timestamp) &&
        Stopwatch.GetElapsedTime(timestamp) < TimeSpan.FromMinutes(2);

    private readonly StatCoverageTracker _statCoverage = new();
    internal StatCoverageTracker StatCoverage => _statCoverage;
    private readonly StatTrustTracker _statTrust = statTrustTracker ?? new StatTrustTracker();
    internal StatTrustTracker StatTrust => _statTrust;
    private readonly WarmValidationCoordinator _warmValidationCoordinator =
        validationCoordinator ?? new WarmValidationCoordinator(() => Math.Max(
            1,
            Math.Min(
                applicationConnectionLimit,
                warmValidationConnectionBudget?.Invoke() ?? applicationConnectionLimit)));

    /// <summary>
    /// Tag the current async flow with a read-session id so SegmentFetch rows
    /// emitted while fulfilling this read can be correlated back to the session.
    /// Disposing the returned scope restores the previous value.
    /// </summary>
    public static IDisposable BeginReadSessionScope(Guid readSessionId)
    {
        var previous = ReadSessionScope.Value;
        ReadSessionScope.Value = readSessionId;
        return new ScopeReleaser(() => ReadSessionScope.Value = previous);
    }

    internal void UpdateConnectionPriorityOdds(SemaphorePriorityOdds priorityOdds)
    {
        foreach (var provider in providers)
            provider.UpdatePriorityOdds(priorityOdds);
    }

    private sealed class ScopeReleaser(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    // Per-call attribution. Caller (e.g. PlaybackFastVerifier) sets a mutable
    // holder on AttributionContext BEFORE invoking; we read it inside the call and
    // mutate Host on a non-"missing" response. AsyncLocal reliably flows the holder
    // reference DOWN to us; mutating its property is then visible to the caller via
    // their reference (which sidesteps AsyncLocal's child→parent non-propagation).
    public sealed class ResponderAttribution
    {
        public string? Host;
        internal string? ProviderId;
        internal IReadOnlySet<string>? ExcludedProviderIds { get; init; }
    }
    public static readonly AsyncLocal<ResponderAttribution?> AttributionContext = new();

    private readonly object _selectLock = new();
    private readonly MissingArticleCache _playbackMisses = new(PlaybackMissLifetime, PlaybackMissCapacity);
    private readonly PlaybackSessionMissingTracker _playbackSessionMissing = new(
        PlaybackMissingRotationThreshold,
        PlaybackSessionMissingLifetime,
        PlaybackSessionMissingCapacity);
    private int _prepSpreadCursor;
    private IReadOnlyList<MultiConnectionNntpClient> Providers => providers;
    private ConnectionLifetimeBudget? ConnectionBudget => connectionBudget;
    private int TotalLiveConnections => providers.Sum(provider => provider.LiveConnections);
    private int ApplicationConnectionLimit => Math.Min(
        applicationConnectionLimit,
        (int)Math.Min(
            providers.Sum(provider => (long)provider.MaxConnections),
            int.MaxValue));
    private TimeSpan ProviderAttemptTimeout => providerAttemptTimeout ?? DefaultProviderAttemptTimeout;
    private TimeSpan ProviderOperationTimeout => providerOperationTimeout ?? DefaultProviderOperationTimeout;
    private TimeSpan? PipelinedStatResponseInactivityTimeout =>
        pipelinedStatResponseInactivityTimeout;
    // Some backends answer each "no such article" STAT in ~0.5 s, one after
    // another, so a batch of misses outlasts a fixed window and never finishes.
    // Allow a fifth of the attempt timeout per article (1 s by default). A
    // silent socket is still cut by the transport's response inactivity limit.
    private TimeSpan PipelinedStatCommandTimeoutPerResponse => ProviderAttemptTimeout / 5;
    private TimeSpan BodyProgressInactivityTimeout =>
        bodyProgressInactivityTimeout ?? DefaultBodyProgressInactivityTimeout;
    private TimeSpan AbandonedBodyDrainGrace =>
        abandonedBodyDrainGrace ?? DefaultAbandonedBodyDrainGrace;
    private TimeSpan BulkProbeTimeout => bulkStatProbeTimeout ?? BulkStatProbeTimeout;
    private TimeSpan GetIndeterminateRecoveryBudget(int segmentCount) =>
        indeterminateRecoveryBudget ?? ResolveIndeterminateRecoveryBudget(segmentCount);

    /// <summary>
    /// A fixed budget cannot cover an arbitrary number of indeterminate
    /// segments: once the workload no longer fits, recovery expires every time
    /// and the item is reported unverifiable on every retry, forever. Grow the
    /// budget with the workload, with a ceiling so one slow provider still
    /// cannot hold a health check open indefinitely.
    /// </summary>
    internal static TimeSpan ResolveIndeterminateRecoveryBudget(int segmentCount)
    {
        if (segmentCount <= 0) return DefaultIndeterminateRecoveryBudget;
        var thousands = (segmentCount + 999) / 1000;
        var scaled = DefaultIndeterminateRecoveryBudget +
                     thousands * IndeterminateRecoveryBudgetPerThousandSegments;
        // Each provider splits its targets over at most
        // HealthRecoveryMaxConnectionsPerProvider connections; allow every
        // segment on the busiest connection to be a slow miss.
        var perConnection = (segmentCount + HealthRecoveryMaxConnectionsPerProvider - 1) /
                            HealthRecoveryMaxConnectionsPerProvider;
        var slowMisses = DefaultIndeterminateRecoveryBudget + perConnection * SlowStatMissAllowance;
        if (slowMisses > scaled) scaled = slowMisses;
        return scaled < MaxIndeterminateRecoveryBudget ? scaled : MaxIndeterminateRecoveryBudget;
    }

    internal void ActivateIdlePrewarming()
    {
        var idleTarget = 0;
        var warmTarget = 0;
        var activated = 0;
        foreach (var provider in providers)
        {
            var providerTarget = provider.PersistentIdleConnectionTarget;
            if (providerTarget <= 0) continue;
            provider.ActivateIdlePrewarming();
            idleTarget += providerTarget;
            warmTarget += provider.PersistentWarmConnectionTarget;
            activated++;
        }

        Log.Information(
            "usenet-startup-prewarm stage=activated providers={Providers} " +
            "idleTarget={IdleTarget} warmTarget={WarmTarget}",
            activated, idleTarget, warmTarget);
    }

    public async Task PrewarmQueueAsync(int targetConnections, CancellationToken cancellationToken)
    {
        var eligible = providers
            .Where(x => x.ProviderType == ProviderType.Pooled)
            .Where(x => !x.IsTripped)
            .Where(x => !IsOverLimit(x))
            .ToList();
        var totalCapacity = eligible.Sum(x => x.MaxConnections);
        var target = Math.Clamp(targetConnections, 0, totalCapacity);
        if (target == 0) return;

        var allocations = eligible.ToDictionary(x => x, _ => 0);
        for (var i = 0; i < target; i++)
        {
            var provider = eligible
                .Where(x => allocations[x] < x.MaxConnections)
                .OrderBy(x => allocations[x] / (double)x.MaxConnections)
                .ThenBy(x => x.Priority)
                .First();
            allocations[provider]++;
        }

        await Task.WhenAll(allocations
            .Where(x => x.Value > 0)
            .Select(async allocation =>
            {
                try
                {
                    await allocation.Key.PrewarmForDemandAsync(
                            allocation.Value, cancellationToken)
                        .ConfigureAwait(false);
                    Log.Debug(
                        "Queue prewarm provider={Provider} target={Target} live={Live} idle={Idle}",
                        allocation.Key.Host, allocation.Value,
                        allocation.Key.LiveConnections, allocation.Key.IdleConnections);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Log.Debug(e, "Queue prewarm failed for provider={Provider} target={Target}",
                        allocation.Key.Host, allocation.Value);
                }
            })).ConfigureAwait(false);
    }

    public async Task PrewarmHealthCheckAsync(
        int connectionDemand,
        CancellationToken cancellationToken)
    {
        await PrewarmHealthProvidersAsync(
                providers.Where(provider => provider.ProviderType is
                    ProviderType.HealthChecksOnly or ProviderType.BackupAndStats),
                connectionDemand,
                "dedicated",
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task PrewarmPrimaryHealthCheckAsync(
        int connectionDemand,
        CancellationToken cancellationToken)
    {
        await PrewarmHealthProvidersAsync(
                providers.Where(provider => provider.ProviderType == ProviderType.Pooled),
                connectionDemand,
                "primary",
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task PrewarmHealthProvidersAsync(
        IEnumerable<MultiConnectionNntpClient> candidates,
        int connectionDemand,
        string phase,
        CancellationToken cancellationToken)
    {
        var allocations = GetHealthBurstAllocations(connectionDemand);
        var eligible = candidates
            .Where(provider => allocations.GetValueOrDefault(provider) > 0)
            .ToArray();

        await Task.WhenAll(eligible.Select(async provider =>
        {
            var target = allocations[provider];
            try
            {
                await provider.PrewarmForDemandAsync(target, cancellationToken)
                    .ConfigureAwait(false);
                Log.Debug(
                    "Health prewarm phase={Phase} provider={Provider} target={Target} " +
                    "mode=lane-bounded establish-only warm={Warm} live={Live} idle={Idle}",
                    phase, provider.Host, target, provider.WarmConnections,
                    provider.LiveConnections, provider.IdleConnections);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Log.Debug(e,
                    "Health prewarm failed phase={Phase} provider={Provider} target={Target}",
                    phase, provider.Host, target);
            }
        })).ConfigureAwait(false);
    }

    private Dictionary<MultiConnectionNntpClient, int> GetHealthBurstAllocations(
        int connectionDemand)
    {
        var eligible = providers
            .Where(provider => provider.ProviderType is ProviderType.Pooled
                or ProviderType.BackupAndStats
                or ProviderType.HealthChecksOnly)
            .Where(provider => !provider.IsTripped)
            .Where(provider => !IsOverLimit(provider))
            .OrderBy(provider => provider.Priority)
            .ToArray();
        var allocations = AllocateHealthBurstTargets(
            eligible.Select(provider => provider.EffectiveMaxConnections).ToArray(),
            connectionDemand);
        return eligible
            .Select((provider, index) => new { Provider = provider, Allocation = allocations[index] })
            .ToDictionary(item => item.Provider, item => item.Allocation);
    }

    internal static int[] AllocateHealthBurstTargets(
        IReadOnlyList<int> capacities,
        int requestedConnections)
    {
        var normalized = capacities.Select(capacity => Math.Max(0, capacity)).ToArray();
        var totalCapacity = normalized.Sum(capacity => (long)capacity);
        if (totalCapacity == 0 || requestedConnections <= 0) return new int[normalized.Length];

        var remaining = (int)Math.Min(totalCapacity, requestedConnections);
        var allocations = new int[normalized.Length];

        // Retain one fallback lane per eligible provider before spreading the
        // remaining demand proportionally. When demand is smaller than the
        // provider count, configured priority determines which providers start.
        foreach (var index in Enumerable.Range(0, normalized.Length)
                     .Where(index => normalized[index] > 0))
        {
            if (remaining == 0) break;
            allocations[index] = 1;
            remaining--;
        }

        while (remaining > 0)
        {
            var index = Enumerable.Range(0, normalized.Length)
                .Where(candidate => allocations[candidate] < normalized[candidate])
                .OrderBy(candidate => allocations[candidate] / (double)normalized[candidate])
                .ThenBy(candidate => candidate)
                .First();
            allocations[index]++;
            remaining--;
        }

        return allocations;
    }

    public Task PrimeHealthCheckAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken) =>
        PrimeHealthProvidersAsync(
            providers.Where(provider => provider.ProviderType is
                ProviderType.HealthChecksOnly or ProviderType.BackupAndStats),
            segmentIds,
            depth,
            "dedicated",
            cancellationToken);

    public Task PrimePrimaryHealthCheckAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken) =>
        PrimeHealthProvidersAsync(
            providers.Where(provider => provider.ProviderType == ProviderType.Pooled),
            segmentIds,
            depth,
            "primary",
            cancellationToken);

    private async Task PrimeHealthProvidersAsync(
        IEnumerable<MultiConnectionNntpClient> candidates,
        IReadOnlyList<string> segmentIds,
        int depth,
        string phase,
        CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0) return;
        var effectiveDepth = Math.Clamp(depth, 1, segmentIds.Count);
        var eligible = candidates
            .Where(provider => !provider.IsTripped)
            .Where(provider => !IsOverLimit(provider))
            .ToArray();

        var probes = await Task.WhenAll(eligible.Select(provider =>
            ProbeHealthPrimeProviderAsync(
                provider, segmentIds, effectiveDepth, phase, cancellationToken)));
        var successful = probes
            .Where(probe => probe.Success && probe.Found > 0)
            .ToArray();
        if (successful.Length == 0) return;

        var bestCoverage = successful.Max(probe => probe.Found);
        var preferred = successful
            .Where(probe => probe.Found == bestCoverage ||
                            IsPartialStatProviderEligible(probe.Found, probe.Received))
            .Select(probe => probe.Provider)
            .ToHashSet();

        await Task.WhenAll(eligible.Where(preferred.Contains).Select(async provider =>
        {
            // The probe established that this provider is viable. Exercise a small
            // sample of distinct sockets on the real STAT path. Priming an entire
            // large pool can consume the capacity needed by foreground ARTICLE work
            // and turns one slow provider into a job-wide timeout burst.
            var concurrency = HealthPrimeConnectionLimitPerProvider;
            var connectionCount = Math.Min(provider.IdleConnections, concurrency);
            if (connectionCount == 0) return;
            var timer = Stopwatch.StartNew();
            using var primeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            primeCts.CancelAfter(HealthConnectionPrimeTimeout);
            try
            {
                await provider.PrimeHealthConnectionsAsync(
                        segmentIds, connectionCount, concurrency,
                        _warmValidationCoordinator, primeCts.Token)
                    .ConfigureAwait(false);
                Log.Debug(
                    "Health STAT prime phase={Phase} provider={Provider} connections={Connections} " +
                    "commandsPerConnection={CommandsPerConnection} ms={ElapsedMs}",
                    phase, provider.Host, connectionCount, 1, timer.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && primeCts.IsCancellationRequested)
            {
                Log.Debug(
                    "Health STAT prime timed out phase={Phase} provider={Provider} " +
                    "connections={Connections} commandsPerConnection={CommandsPerConnection} ms={ElapsedMs}",
                    phase, provider.Host, connectionCount, 1, timer.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Log.Debug(e,
                    "Health STAT prime failed phase={Phase} provider={Provider} " +
                    "connections={Connections} commandsPerConnection={CommandsPerConnection} ms={ElapsedMs}",
                    phase, provider.Host, connectionCount, 1, timer.ElapsedMilliseconds);
            }
        })).ConfigureAwait(false);
    }

    private async Task<HealthPrimeProbe> ProbeHealthPrimeProviderAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int depth,
        string phase,
        CancellationToken cancellationToken)
    {
        var received = 0;
        var found = 0;
        var timer = Stopwatch.StartNew();
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(HealthConnectionPrimeTimeout);
        try
        {
            (received, found) = await provider.ProbeHealthCoverageAsync(
                    segmentIds, ResolveHealthDepth(provider, depth),
                    _warmValidationCoordinator, probeCts.Token)
                .ConfigureAwait(false);
            Log.Debug(
                "Health warm probe phase={Phase} provider={Provider} found={Found}/{Received} " +
                "ms={ElapsedMs} status={Status}",
                phase, provider.Host, found, received, timer.ElapsedMilliseconds, "ok");
            return new HealthPrimeProbe(provider, received, found, true);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested && probeCts.IsCancellationRequested)
        {
            Log.Debug(
                "Health warm probe timed out phase={Phase} provider={Provider} " +
                "found={Found}/{Received} ms={ElapsedMs}",
                phase, provider.Host, found, received, timer.ElapsedMilliseconds);
            return new HealthPrimeProbe(provider, received, found, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Debug(e,
                "Health warm probe failed phase={Phase} provider={Provider} " +
                "found={Found}/{Received} ms={ElapsedMs}",
                phase, provider.Host, found, received, timer.ElapsedMilliseconds);
            return new HealthPrimeProbe(provider, received, found, false);
        }
    }

    public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct)
    {
        throw new NotSupportedException("Please connect within the connectionFactory");
    }

    public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct)
    {
        throw new NotSupportedException("Please authenticate within the connectionFactory");
    }

    public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
    {
        return RunFromPoolWithBackup(
            (x, attemptToken) => BackgroundHealthDiagnosticsCapture.IsActive &&
                x is MultiConnectionNntpClient provider
                    ? CaptureBackgroundStatAsync(provider, segmentId, attemptToken, cancellationToken)
                    : x.StatAsync(segmentId, attemptToken),
            cancellationToken,
            statOperation: true,
            playbackSegmentId: (string)segmentId);
    }

    private static async Task<UsenetStatResponse> CaptureBackgroundStatAsync(
        MultiConnectionNntpClient provider, SegmentId segmentId,
        CancellationToken attemptToken, CancellationToken callerToken)
    {
        var timer = Stopwatch.StartNew();
        var received = 0;
        var found = 0;
        var missing = 0;
        var failures = 0;
        try
        {
            var response = await provider.StatAsync(segmentId, attemptToken).ConfigureAwait(false);
            if (response.ResponseType == UsenetResponseType.ArticleExists)
                received = found = 1;
            else if (response.ResponseType == UsenetResponseType.NoArticleWithThatMessageId)
                received = missing = 1;
            else
                failures = 1;
            return response;
        }
        catch (UsenetArticleNotFoundException)
        {
            received = missing = 1;
            throw;
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            failures = 1;
            throw;
        }
        finally
        {
            BackgroundHealthDiagnosticsCapture.Record(provider.Id, provider.Host,
                1, received, found, missing, failures, timer.ElapsedMilliseconds);
        }
    }

    public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
    {
        return RunFromPoolWithBackup(
            (x, attemptToken) => x.HeadAsync(segmentId, attemptToken),
            cancellationToken,
            playbackSegmentId: (string)segmentId);
    }

    public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync
    (
        SegmentId segmentId,
        CancellationToken cancellationToken
    )
    {
        return RunFromPoolWithBackup(
            (x, attemptToken) => x.DecodedBodyAsync(segmentId, attemptToken),
            cancellationToken,
            playbackSegmentId: (string)segmentId,
            bodyOrArticleOperation: true);
    }

    public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync
    (
        SegmentId segmentId,
        CancellationToken cancellationToken
    )
    {
        return RunFromPoolWithBackup(
            (x, attemptToken) => x.DecodedArticleAsync(segmentId, attemptToken),
            cancellationToken,
            prepFallbackProbe: (x, attemptToken) =>
                VerifyArticleExistsAsync(x, segmentId, attemptToken),
            playbackSegmentId: (string)segmentId,
            bodyOrArticleOperation: true);
    }

    public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
    {
        return RunFromPoolWithBackup(
            (x, attemptToken) => x.DateAsync(attemptToken), cancellationToken);
    }

    public override void CloseIdleConnections(string? host = null)
    {
        foreach (var provider in providers)
            provider.CloseIdleConnections(host);
    }

    public override IDisposable SuspendIdlePrewarming(string? host = null)
    {
        var suspensions = new List<IDisposable>(providers.Count);
        try
        {
            foreach (var provider in providers)
                suspensions.Add(provider.SuspendIdlePrewarming(host));
            return new CompositePrewarmSuspension(suspensions);
        }
        catch
        {
            foreach (var suspension in suspensions)
                suspension.Dispose();
            throw;
        }
    }

    private sealed class CompositePrewarmSuspension(List<IDisposable> suspensions) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            foreach (var suspension in suspensions)
                suspension.Dispose();
        }
    }

    public override async Task<UsenetDecodedBodyResponse> DecodedBodyAsync
    (
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken
    )
    {
        UsenetDecodedBodyResponse? result;
        try
        {
            result = await RunFromPoolWithBackup(
                (x, attemptToken) => x.DecodedBodyAsync(segmentId, OnConnectionReadyAgain, attemptToken),
                cancellationToken,
                playbackSegmentId: (string)segmentId,
                bodyOrArticleOperation: true
            ).ConfigureAwait(false);
        }
        catch
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
            throw;
        }

        if (result.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows)
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);

        return result;

        void OnConnectionReadyAgain(ArticleBodyResult articleBodyResult)
        {
            if (articleBodyResult == ArticleBodyResult.Retrieved)
                onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        }
    }

    public override async Task<UsenetDecodedArticleResponse> DecodedArticleAsync
    (
        SegmentId segmentId,
        Action<ArticleBodyResult>? onConnectionReadyAgain,
        CancellationToken cancellationToken
    )
    {
        UsenetDecodedArticleResponse? result;
        try
        {
            result = await RunFromPoolWithBackup(
                (x, attemptToken) => x.DecodedArticleAsync(segmentId, OnConnectionReadyAgain, attemptToken),
                cancellationToken,
                prepFallbackProbe: (x, attemptToken) =>
                    VerifyArticleExistsAsync(x, segmentId, attemptToken),
                playbackSegmentId: (string)segmentId,
                bodyOrArticleOperation: true
            ).ConfigureAwait(false);
        }
        catch
        {
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);
            throw;
        }

        if (result.ResponseType != UsenetResponseType.ArticleRetrievedHeadAndBodyFollow)
            onConnectionReadyAgain?.Invoke(ArticleBodyResult.NotRetrieved);

        return result;

        void OnConnectionReadyAgain(ArticleBodyResult articleBodyResult)
        {
            if (articleBodyResult == ArticleBodyResult.Retrieved)
                onConnectionReadyAgain?.Invoke(ArticleBodyResult.Retrieved);
        }
    }

    private async Task<T> RunFromPoolWithBackup<T>
    (
        Func<INntpClient, CancellationToken, Task<T>> task,
        CancellationToken cancellationToken,
        bool statOperation = false,
        Func<INntpClient, CancellationToken, Task>? prepFallbackProbe = null,
        string? playbackSegmentId = null,
        bool bodyOrArticleOperation = false,
        MultiConnectionNntpClient? alreadyMissedProvider = null
    ) where T : UsenetResponse
    {
        var playback = PlaybackDiagnosticContext.Current;
        var attribution = AttributionContext.Value;
        if (attribution != null) attribution.Host = attribution.ProviderId = null;
        ExceptionDispatchInfo? lastException = null;
        List<(string Host, SegmentFetch.FetchStatus Reason)>? priorMisses =
            alreadyMissedProvider is null
                ? null
                : [(alreadyMissedProvider.Id, SegmentFetch.FetchStatus.Missing)];
        var attemptedProviders = alreadyMissedProvider is null ? 0 : 1;
        var providerCheckIncomplete = false;
        var prepFallback = cancellationToken.GetContext<PrepFallbackContext>();
        var playbackAcquisition = playbackSegmentId is not null && prepFallback is null &&
            cancellationToken.GetContext<DownloadPriorityContext>()?.Priority == SemaphorePriority.High;
        var playbackArticleRead = playbackAcquisition && !statOperation;
        if (playbackArticleRead && _playbackMisses.Contains(playbackSegmentId!))
            throw new UsenetArticleNotFoundException(playbackSegmentId!);
        var deferredPlaybackProviders = new HashSet<MultiConnectionNntpClient>();
        var excluded = attribution?.ExcludedProviderIds;
        HashSet<MultiConnectionNntpClient>? excludedProviders = null;
        if (excluded is not null || alreadyMissedProvider is not null)
        {
            excludedProviders = excluded is null
                ? []
                : providers.Where(p => excluded.Contains(p.Id) || p.PrepOnly).ToHashSet();
            if (alreadyMissedProvider is not null)
                excludedProviders.Add(alreadyMissedProvider);
        }
        var orderedProviders = statOperation
            ? SelectOrderedProvidersForStat(cancellationToken, out var reserved)
            : SelectOrderedProviders(cancellationToken, out reserved,
                excluded: excludedProviders,
                prep: prepFallback);
        if (orderedProviders.Count == 0)
        {
            if (excluded is not null)
                throw new UsenetArticleUnverifiableException([playbackSegmentId!], []);
            if (alreadyMissedProvider is not null)
                throw new UsenetArticleNotFoundException(playbackSegmentId!);
        }
        using var releasePending = new ScopeReleaser(() => reserved?.ReleasePending());
        // A circuit breaker or quarantine can omit an eligible STAT provider.
        // Its silence cannot establish that an article is missing everywhere.
        if (statOperation)
            providerCheckIncomplete = SelectStatEligibleProviders(cancellationToken)
                .Except(orderedProviders).Any();
        // Playback must not spend its entire operation budget on earlier tiers
        // and leave BackupOnly providers untried. Keep one normal attempt window
        // in reserve (at most half the total budget), while preserving the
        // configured provider order until that protected window is reached.
        var playbackBackupReserve = playback is not null &&
                                    prepFallback is null &&
                                    orderedProviders.Any(provider =>
                                        provider.ProviderType == ProviderType.BackupOnly)
            ? TimeSpan.FromTicks(Math.Min(
                ProviderAttemptTimeout.Ticks,
                ProviderOperationTimeout.Ticks / 2))
            : TimeSpan.Zero;
        var playbackBackupAttempted = false;
        HashSet<MultiConnectionNntpClient>? confirmedMissing = null;
        var operationStopwatch = Stopwatch.StartNew();
        for (var i = 0; i < orderedProviders.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provider = orderedProviders[i];
            var remainingOperationTime = ProviderOperationTimeout - operationStopwatch.Elapsed;
            var preservingPlaybackBackup =
                playbackBackupReserve > TimeSpan.Zero &&
                !playbackBackupAttempted &&
                provider.ProviderType != ProviderType.BackupOnly;
            if (preservingPlaybackBackup &&
                remainingOperationTime <= playbackBackupReserve)
            {
                var backupIndex = orderedProviders.FindIndex(
                    i + 1,
                    candidate => candidate.ProviderType == ProviderType.BackupOnly);
                if (backupIndex >= 0)
                {
                    // Providers skipped here remain unverified. If the protected
                    // backup also cannot retrieve the article, retain the
                    // retryable verdict instead of claiming a global miss.
                    providerCheckIncomplete |= backupIndex > i;
                    i = backupIndex;
                    provider = orderedProviders[i];
                    remainingOperationTime =
                        ProviderOperationTimeout - operationStopwatch.Elapsed;
                    preservingPlaybackBackup = false;
                }
            }
            if (prepFallback is null && remainingOperationTime <= TimeSpan.Zero)
            {
                if (playbackSegmentId is not null)
                    playback?.RecordFallbackBudgetExhausted(
                        attemptedProviders,
                        orderedProviders
                            .Skip(i)
                            .Count(candidate => candidate.ProviderType == ProviderType.BackupOnly));
                providerCheckIncomplete = true;
                break;
            }
            if (provider.ProviderType == ProviderType.BackupOnly)
                playbackBackupAttempted = true;
            if (playbackAcquisition && !ReferenceEquals(provider, reserved))
            {
                lock (_selectLock)
                {
                    reserved?.ReleasePending();
                    reserved = provider;
                    reserved.ReservePending();
                }
            }
            var isLastProvider = i == orderedProviders.Count - 1;
            // After two explicit misses, overlap the next STATs for one required
            // article. Keep ARTICLE requests, unsuccessful probes and any further
            // providers on the ordinary ordered rescue path.
            if (i == 2 && orderedProviders.Count - i >= 2 &&
                prepFallbackProbe is not null && playbackSegmentId is not null &&
                !providerCheckIncomplete && priorMisses is { Count: 2 } &&
                priorMisses.All(miss => miss.Reason == SegmentFetch.FetchStatus.Missing) &&
                prepFallback?.TryStartConfirmation(playbackSegmentId) == true)
            {
                confirmedMissing = await ConfirmPrepMissesAsync(
                    prepFallback, orderedProviders.Skip(i).Take(8), playbackSegmentId,
                    cancellationToken).ConfigureAwait(false);
            }
            if (confirmedMissing?.Contains(provider) == true && !_statTrust.IsStatUntrusted(provider.Host))
            {
                attemptedProviders++;
                priorMisses!.Add((provider.Id, SegmentFetch.FetchStatus.Missing));
                lastException = ExceptionDispatchInfo.Capture(new UsenetArticleNotFoundException(playbackSegmentId!));
                continue;
            }
            PrepFallbackContext.PrepFallbackLease? fallbackAdmission = null;

            // Even a backup selected first must respect the per-host prep cap.
            if (prepFallback is not null && (i > 0 || prepFallback.IsPreferred(provider)))
            {
                usageTracker.ReportRecoveryNotice(
                    new QueueRecoveryNotice("prep", 0));
                try
                {
                    fallbackAdmission = await prepFallback.EnterAsync(
                        provider, cancellationToken).ConfigureAwait(false);
                    if (fallbackAdmission is null)
                    {
                        providerCheckIncomplete = true;
                        lastException ??= ExceptionDispatchInfo.Capture(new TimeoutException(
                            $"Provider {provider.Host} was skipped after an earlier " +
                            $"fallback attempt failed during this preparation run."));
                        continue;
                    }
                }
                catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
                {
                    providerCheckIncomplete = true;
                    lastException = ExceptionDispatchInfo.Capture(new TimeoutException(
                        $"Preparation was cancelled before provider {provider.Host} " +
                        "could be attempted.", e));
                    break;
                }
            }

            attemptedProviders++;

            if (lastException is not null)
            {
                var msg = lastException.SourceException.Message;
                Log.Debug($"Encountered error during NNTP Operation: `{msg}`. Trying another provider.");
            }

            var phaseSplitFallback = fallbackAdmission is not null;
            var providerStopwatch = Stopwatch.StartNew();
            remainingOperationTime = ProviderOperationTimeout - operationStopwatch.Elapsed;
            var maximumAttemptTime = prepFallback is not null
                ? ProviderAttemptTimeout
                : isLastProvider
                ? ProviderOperationTimeout
                : ProviderAttemptTimeout;
            if (preservingPlaybackBackup)
            {
                var remainingBeforeBackup =
                    remainingOperationTime - playbackBackupReserve;
                if (remainingBeforeBackup < maximumAttemptTime)
                    maximumAttemptTime = remainingBeforeBackup;
            }
            var attemptTimeout = prepFallback is not null
                ? maximumAttemptTime
                : maximumAttemptTime < remainingOperationTime
                ? maximumAttemptTime
                : remainingOperationTime;
            // A playback read follows its caller only until the attempt ends. A
            // body already streaming then survives the player aborting its range
            // request, so the article can finish on the wire and keep the socket.
            var attemptCts = playbackArticleRead
                ? ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None)
                : ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var callerRegistration = default(CancellationTokenRegistration);
            if (playbackArticleRead)
            {
                attemptCts.SetContext(cancellationToken.GetContext<DownloadPriorityContext>());
                // Read-ahead is often abandoned while its BODY waits for the 222.
                // Before dispatch, stop at once. After it, cancelling would leave
                // the response unread and cost the socket, so give the command
                // the same grace an abandoned body gets to finish on the wire.
                var wire = new ProviderAttemptWireState();
                attemptCts.SetContext(wire);
                var attemptTimer = Stopwatch.StartNew();
                var attemptLimit = attemptTimeout;
                var grace = AbandonedBodyDrainGrace;
                callerRegistration = cancellationToken.Register(() =>
                {
                    try
                    {
                        if (wire.TryAbandonBeforeDispatch())
                        {
                            attemptCts.Cancel();
                            return;
                        }

                        var remaining = attemptLimit - attemptTimer.Elapsed;
                        attemptCts.CancelAfter(remaining < grace
                            ? remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero
                            : grace);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The attempt already ended.
                    }
                });
            }
            attemptCts.SetContext(new ProviderAttemptCallerContext(cancellationToken));
            var attemptLifetimeTransferred = false;
            if (phaseSplitFallback)
            {
                attemptCts.SetContext(new ProviderAttemptContext(
                    attemptTimeout,
                    attemptTimeout,
                    () => attemptCts.CancelAfter(attemptTimeout)));
            }
            else
                attemptCts.CancelAfter(attemptTimeout);
            if (playbackAcquisition && !deferredPlaybackProviders.Contains(provider))
                SetPlaybackAcquisitionContext(attemptCts, provider, orderedProviders.Skip(i + 1));
            CancellationTokenRegistration hostFailureRegistration = default;
            if (phaseSplitFallback)
            {
                hostFailureRegistration = fallbackAdmission!.HostFailureToken.Register(() =>
                {
                    try
                    {
                        attemptCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The response won the race and detached from host-level
                        // fail-fast cancellation before the callback ran.
                    }
                });
            }
            var checkingPrepAvailability =
                phaseSplitFallback && prepFallbackProbe is not null;
            var isPlaybackBackupAttempt =
                playbackSegmentId is not null &&
                provider.ProviderType == ProviderType.BackupOnly;
            if (isPlaybackBackupAttempt)
                playback?.RecordBackupAttempt(
                    provider.Id,
                    provider.Host,
                    playbackSegmentId,
                    DescribePriorFailures(priorMisses));
            IDisposable? backupStatLease = null;
            try
            {
                if (statOperation && provider.ProviderType == ProviderType.BackupOnly)
                    backupStatLease = await _backupRecovery.EnterAsync(provider, attemptCts.Token)
                        .ConfigureAwait(false);

                if (checkingPrepAvailability)
                {
                    await prepFallbackProbe!(provider, attemptCts.Token)
                        .ConfigureAwait(false);
                    checkingPrepAvailability = false;
                    // STAT and ARTICLE are independent NNTP commands. Stop
                    // STAT's command timer before ARTICLE waits for its own
                    // connection; MultiConnection arms a fresh command
                    // window after that connection has been acquired.
                    attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                }

                var result = await task.Invoke(provider, attemptCts.Token).ConfigureAwait(false);
                providerStopwatch.Stop();
                // Once ARTICLE/BODY has returned a stream, do not let a timeout
                // on another lane abort this successfully-started body. Its own
                // caller/operation cancellation still remains linked.
                hostFailureRegistration.Dispose();
                if (phaseSplitFallback)
                    prepFallback!.MarkResponsive(provider);

                if (statOperation && result.ResponseType is not
                    (UsenetResponseType.ArticleExists or UsenetResponseType.NoArticleWithThatMessageId))
                {
                    providerCheckIncomplete = true;
                    continue;
                }

                if (statOperation && result.ResponseType == UsenetResponseType.ArticleExists &&
                    playbackSegmentId is not null)
                {
                    _statTrust.RecordStatFound(provider.Host, playbackSegmentId);
                }

                // if no article with that message-id is found, try again with the next provider.
                if ((!isLastProvider || (statOperation && providerCheckIncomplete)) &&
                    result.ResponseType == UsenetResponseType.NoArticleWithThatMessageId)
                {
                    if (bodyOrArticleOperation && playbackSegmentId is not null)
                        _statTrust.RecordBodyOutcome(provider.Host, playbackSegmentId, found: false);
                    if (isPlaybackBackupAttempt)
                        playback?.RecordBackupOutcome(
                            provider.Id, provider.Host, playbackSegmentId,
                            "missing", providerStopwatch.ElapsedMilliseconds);
                    RecordFetch(provider.Id, SegmentFetch.FetchStatus.Missing,
                        providerStopwatch.ElapsedMilliseconds, priorMisses?.Count ?? 0);
                    (priorMisses ??= new()).Add((provider.Id, SegmentFetch.FetchStatus.Missing));
                    continue;
                }

                // attribute the response to this provider, unless it was a "missing" hit
                // from the last provider (in which case nobody actually answered).
                if (attribution != null && result.ResponseType != UsenetResponseType.NoArticleWithThatMessageId)
                {
                    attribution.Host = provider.Host;
                    attribution.ProviderId = provider.Id;
                }

                var returnedArticle =
                    result.ResponseType != UsenetResponseType.NoArticleWithThatMessageId;
                var streamingResponse =
                    result is UsenetDecodedBodyResponse or UsenetDecodedArticleResponse &&
                    result.ResponseType is UsenetResponseType.ArticleRetrievedBodyFollows
                        or UsenetResponseType.ArticleRetrievedHeadAndBodyFollow;
                if (bodyOrArticleOperation && playbackSegmentId is not null)
                {
                    if (streamingResponse)
                        _statTrust.RecordBodyOutcome(provider.Host, playbackSegmentId, found: true);
                    else if (result.ResponseType == UsenetResponseType.NoArticleWithThatMessageId)
                        _statTrust.RecordBodyOutcome(provider.Host, playbackSegmentId, found: false);
                }
                if (streamingResponse && playback is not null)
                {
                    _playbackSessionMissing.RecordHit(playback.SessionId, provider.Id);
                    if (priorMisses is not null)
                    {
                        foreach (var miss in priorMisses)
                        {
                            if (miss.Reason == SegmentFetch.FetchStatus.Missing)
                                _playbackSessionMissing.RecordRescuedMiss(playback.SessionId, miss.Host);
                        }
                    }
                }
                var priorFailureCount = priorMisses?.Count ?? 0;
                Action? onBodyCompleted = null;
                Action<Exception, long>? onBodyFailure = null;

                // A streaming response is only a success once its body reaches
                // EOF. Recording it when the 222 status arrives makes a body that
                // later wedges appear as Ok and as a successful rescue.
                if (!streamingResponse || playback is null)
                {
                    if (isPlaybackBackupAttempt)
                        playback?.RecordBackupOutcome(
                            provider.Id,
                            provider.Host,
                            playbackSegmentId,
                            returnedArticle ? "rescued" : "missing",
                            providerStopwatch.ElapsedMilliseconds);
                    if (returnedArticle && priorFailureCount > 0 && playbackSegmentId is not null)
                        playback?.RecordFallbackRescue(
                            provider.Host,
                            playbackSegmentId,
                            DescribePriorFailures(priorMisses),
                            providerStopwatch.ElapsedMilliseconds);
                }

                // record per-queue-item attribution only for bytes-bearing responses (BODY/ARTICLE).
                if (streamingResponse)
                {
                    var responseMs = providerStopwatch.ElapsedMilliseconds;
                    if (playback is null)
                    {
                        usageTracker.RecordSuccess(provider.Id);
                        RecordFetch(provider.Id, SegmentFetch.FetchStatus.Ok, responseMs, priorFailureCount);
                        if (priorFailureCount > 0)
                        {
                            usageTracker.RecordFailoverSave();
                            RecordFailoverMisses(priorMisses, rescuer: provider.Id);
                        }
                    }
                    else
                    {
                        var bodyTimer = Stopwatch.StartNew();
                        onBodyCompleted = () =>
                        {
                            try
                            {
                                usageTracker.RecordSuccess(provider.Id);
                                RecordFetch(
                                    provider.Id,
                                    SegmentFetch.FetchStatus.Ok,
                                    responseMs + bodyTimer.ElapsedMilliseconds,
                                    priorFailureCount);
                                if (isPlaybackBackupAttempt)
                                    playback.RecordBackupOutcome(
                                        provider.Id,
                                        provider.Host,
                                        playbackSegmentId,
                                        "rescued",
                                        responseMs + bodyTimer.ElapsedMilliseconds);
                                if (priorFailureCount > 0 && playbackSegmentId is not null)
                                {
                                    playback.RecordFallbackRescue(
                                        provider.Host,
                                        playbackSegmentId,
                                        DescribePriorFailures(priorMisses),
                                        responseMs + bodyTimer.ElapsedMilliseconds);
                                    usageTracker.RecordFailoverSave();
                                    RecordFailoverMisses(priorMisses, rescuer: provider.Id);
                                }
                            }
                            catch (Exception callbackError)
                            {
                                Log.Debug(
                                    callbackError,
                                    "Could not record completed playback body for provider {Provider}.",
                                    provider.Host);
                            }
                        };
                        onBodyFailure = (failure, _) =>
                        {
                            try
                            {
                                var status = ClassifyException(failure);
                                RecordFetch(
                                    provider.Id,
                                    status,
                                    responseMs + bodyTimer.ElapsedMilliseconds,
                                    priorFailureCount);
                                if (isPlaybackBackupAttempt)
                                    playback.RecordBackupOutcome(
                                        provider.Id,
                                        provider.Host,
                                        playbackSegmentId,
                                        status == SegmentFetch.FetchStatus.Timeout
                                            ? "timeout"
                                            : "error",
                                        responseMs + bodyTimer.ElapsedMilliseconds);
                            }
                            catch (Exception callbackError)
                            {
                                Log.Debug(
                                    callbackError,
                                    "Could not record failed playback body for provider {Provider}.",
                                    provider.Host);
                            }
                        };
                    }
                    result = WrapStreamForByteCounting(result, provider.Id);
                }
                else
                {
                    // STAT checks do not transfer article bodies or emit FailoverMisses; keep
                    // Retries at 0 so health checks do not inflate FailoverSaves.
                    RecordFetch(provider.Id, statOperation && result.ResponseType == UsenetResponseType.ArticleExists
                            ? SegmentFetch.FetchStatus.Ok : SegmentFetch.FetchStatus.Missing,
                        providerStopwatch.ElapsedMilliseconds, retries: 0);
                }

                result = PreserveCallerCancellationForStreamingResult(
                    result, attemptCts, fallbackAdmission,
                    // Queue downloads tolerate a slow body; a playback read cannot,
                    // because one wedged socket starves the whole stream.
                    playback is null ? null : BodyProgressInactivityTimeout,
                    playbackArticleRead || prepFallback is not null ? AbandonedBodyDrainGrace : null,
                    onBodyCompleted,
                    onBodyFailure,
                    provider.Id,
                    provider.Host,
                    out attemptLifetimeTransferred);
                if (attemptLifetimeTransferred) fallbackAdmission = null;
                return result;
            }
            catch (MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException e)
                when (e.IsPlaybackReroute)
            {
                // No NNTP command was sent. Reconsider the untried peers using
                // current ready capacity, without treating this as a missing
                // article or poisoning the provider's breaker/health evidence.
                lastException = ExceptionDispatchInfo.Capture(e);
                var remaining = OrderPlaybackProviders(orderedProviders.Skip(i + 1), playback?.SessionId);
                if (deferredPlaybackProviders.Add(provider))
                {
                    // A ready peer can still lack this article. Revisit the
                    // deferred primary once before spending backup capacity,
                    // with rerouting disabled and the original budget intact.
                    var backupIndex = remaining.FindIndex(peer => peer.ProviderType != ProviderType.Pooled);
                    remaining.Insert(backupIndex < 0 ? remaining.Count : backupIndex, provider);
                }
                orderedProviders.RemoveRange(i + 1, orderedProviders.Count - i - 1);
                orderedProviders.AddRange(remaining);
                Log.Debug("Playback connection acquisition rerouted from {Provider} to a ready peer.", provider.Host);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                providerStopwatch.Stop();
                providerCheckIncomplete = true;
                if (phaseSplitFallback)
                    prepFallback!.RecordTimeout(provider);
                var operationDescription = checkingPrepAvailability
                    ? "preparation availability check"
                    : prepFallback is not null
                        ? "preparation article request"
                        : "NNTP operation";
                var providerTimeout = new TimeoutException(
                    $"Provider {provider.Host} did not answer the {operationDescription} within " +
                    $"{attemptTimeout.TotalSeconds:0.#} seconds.", e);
                RecordFetch(provider.Id, SegmentFetch.FetchStatus.Timeout,
                    providerStopwatch.ElapsedMilliseconds, priorMisses?.Count ?? 0);
                if (isPlaybackBackupAttempt)
                    playback?.RecordBackupOutcome(
                        provider.Id, provider.Host, playbackSegmentId,
                        "timeout", providerStopwatch.ElapsedMilliseconds);
                (priorMisses ??= new()).Add((provider.Id, SegmentFetch.FetchStatus.Timeout));
                lastException = ExceptionDispatchInfo.Capture(providerTimeout);
                Log.Debug(providerTimeout,
                    "{Operation} received no response from NNTP provider {Provider}; " +
                    "discarding that connection and trying another provider.",
                    operationDescription,
                    provider.Host);
            }
            catch (Exception e) when (!e.IsCancellationException())
            {
                providerStopwatch.Stop();
                var reason = ClassifyException(e);
                if (reason == SegmentFetch.FetchStatus.Missing)
                {
                    if (bodyOrArticleOperation && !checkingPrepAvailability && playbackSegmentId is not null)
                        _statTrust.RecordBodyOutcome(provider.Host, playbackSegmentId, found: false);
                    if (phaseSplitFallback)
                        prepFallback!.MarkResponsive(provider);
                }
                else
                {
                    providerCheckIncomplete = true;
                    if (phaseSplitFallback && !prepFallback!.MarkUnavailable(provider))
                    {
                        lastException = ExceptionDispatchInfo.Capture(e);
                        continue;
                    }
                }
                RecordFetch(provider.Id, reason, providerStopwatch.ElapsedMilliseconds, priorMisses?.Count ?? 0);
                if (isPlaybackBackupAttempt)
                    playback?.RecordBackupOutcome(
                        provider.Id, provider.Host, playbackSegmentId,
                        reason == SegmentFetch.FetchStatus.Missing
                            ? "missing"
                            : reason == SegmentFetch.FetchStatus.Timeout
                                ? "timeout"
                                : "error",
                        providerStopwatch.ElapsedMilliseconds);
                (priorMisses ??= new()).Add((provider.Id, reason));
                lastException = ExceptionDispatchInfo.Capture(e);
            }
            finally
            {
                backupStatLease?.Dispose();
                hostFailureRegistration.Dispose();
                callerRegistration.Dispose();
                if (!attemptLifetimeTransferred) attemptCts.Dispose();
                fallbackAdmission?.Dispose();
            }

        }

        cancellationToken.ThrowIfCancellationRequested();
        if (providerCheckIncomplete || attemptedProviders < orderedProviders.Count)
        {
            var cause = lastException?.SourceException ?? new TimeoutException(
                "One or more provider checks did not complete.");
            throw new CouldNotConnectToUsenetException(
                "Article availability remains unverified because one or more " +
                "provider checks returned no result.",
                cause);
        }

        if (playbackArticleRead &&
            lastException?.SourceException.TryGetCausingException(out UsenetArticleNotFoundException? _) == true &&
            AskedEveryPlaybackProvider(orderedProviders))
            _playbackMisses.Add(playbackSegmentId!);
        lastException?.Throw();
        throw new Exception("There are no usenet providers configured.");
    }

    // A breaker, byte limit, or other exclusion can leave a provider unasked.
    // Its silence is not evidence, so that verdict is not remembered.
    private bool AskedEveryPlaybackProvider(List<MultiConnectionNntpClient> asked) =>
        providers
            .Where(provider => provider.ProviderType is not (ProviderType.Disabled or ProviderType.HealthChecksOnly))
            .Where(provider => !provider.PrepOnly)
            .All(asked.Contains);

    private async Task<HashSet<MultiConnectionNntpClient>> ConfirmPrepMissesAsync(
        PrepFallbackContext context,
        IEnumerable<MultiConnectionNntpClient> candidates,
        string segmentId,
        CancellationToken ct)
    {
        // A busy host or cold handshakes must not hold up a possible rescue
        // for the entire preparation deadline. Discard inconclusive probes.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(1));
        var elapsed = Stopwatch.StartNew();
        var results = await Task.WhenAll(candidates.Select(ProbeAsync)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var missing = results.OfType<MultiConnectionNntpClient>().ToHashSet();
        Log.Information("prep-confirmation candidates={Candidates} missing={Missing} ms={ElapsedMs}",
            results.Length, missing.Count, elapsed.ElapsedMilliseconds);
        return missing;

        async Task<MultiConnectionNntpClient?> ProbeAsync(MultiConnectionNntpClient provider)
        {
            if (_statTrust.IsStatUntrusted(provider.Host) || stop.IsCancellationRequested)
                return null;
            try
            {
                using var lease = await context.EnterAsync(provider, stop.Token).ConfigureAwait(false);
                if (lease is null) return null;
                using var attempt = ContextualCancellationTokenSource.CreateLinkedTokenSource(
                    stop.Token, lease.HostFailureToken);
                attempt.SetContext(new ProviderAttemptCallerContext(stop.Token));
                attempt.SetContext(new ProviderAttemptContext(
                    ProviderAttemptTimeout, ProviderAttemptTimeout,
                    () => attempt.CancelAfter(ProviderAttemptTimeout)));
                var timer = Stopwatch.StartNew();
                var response = await provider.StatRecoveryOnceAsync(segmentId, attempt.Token)
                    .ConfigureAwait(false);
                if (response.ResponseType == UsenetResponseType.NoArticleWithThatMessageId)
                {
                    context.MarkResponsive(provider);
                    RecordFetch(provider.Id, SegmentFetch.FetchStatus.Missing, timer.ElapsedMilliseconds, 0);
                    return provider;
                }
                // A possible rescue makes further speculation unnecessary.
                // Reuse the normal STAT + ARTICLE path to verify it in order.
                if (response.ResponseType == UsenetResponseType.ArticleExists)
                    await stop.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (!stop.IsCancellationRequested)
                    Log.Debug(e, "Preparation STAT inconclusive on {Provider}", provider.Host);
            }
            return null;
        }
    }

    private async Task VerifyArticleExistsAsync(
        INntpClient provider,
        SegmentId segmentId,
        CancellationToken cancellationToken)
    {
        if (provider is MultiConnectionNntpClient conn && _statTrust.IsStatUntrusted(conn.Host))
            return;

        var response = await provider.StatAsync(segmentId, cancellationToken)
            .ConfigureAwait(false);
        if (response.ResponseType == UsenetResponseType.NoArticleWithThatMessageId)
            throw new UsenetArticleNotFoundException(segmentId);
        if (response.ResponseType != UsenetResponseType.ArticleExists)
            return; // A non-verdict must still get its ARTICLE attempt.

        if (provider is MultiConnectionNntpClient trustedConn)
            _statTrust.RecordStatFound(trustedConn.Host, (string)segmentId);
    }

    private async Task VerifyCanaryWithBodyAsync(
        IReadOnlyList<string> canarySegmentIds,
        CancellationToken cancellationToken)
    {
        if (canarySegmentIds.Count == 0) return;

        // Do not burn paid block-account quota on active BODY canary probes.
        var hasUnmeteredBodyProvider = providers.Any(p =>
            p.ProviderType is not (ProviderType.Disabled or ProviderType.HealthChecksOnly) &&
            p.ByteLimit <= 0 &&
            !IsOverLimit(p));
        if (!hasUnmeteredBodyProvider) return;

        using var canaryCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(Math.Min(4, canarySegmentIds.Count));
        var tasks = canarySegmentIds.Select(async segmentId =>
        {
            await gate.WaitAsync(canaryCts.Token).ConfigureAwait(false);
            try
            {
                var response = await DecodedBodyAsync(segmentId, canaryCts.Token).ConfigureAwait(false);
                if (response.ResponseType != UsenetResponseType.ArticleRetrievedBodyFollows)
                {
                    await canaryCts.CancelAsync().ConfigureAwait(false);
                    throw new UsenetArticleNotFoundException(segmentId);
                }

                await using var stream = response.Stream;
                _ = await stream.GetYencHeadersAsync(canaryCts.Token).ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException)
            {
                await canaryCts.CancelAsync().ConfigureAwait(false);
                throw;
            }
            catch (Exception e) when (!e.IsCancellationException())
            {
                // Transient transport errors do not confirm the release is dead.
                Log.Debug("BODY canary probe inconclusive for {Segment}: {Error}", segmentId, e.Message);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void RecordFetch(string host, SegmentFetch.FetchStatus status, long durationMs, int retries)
    {
        usageTracker.RecordPrepAttempt(host, status, durationMs);
        PlaybackDiagnosticContext.Current?.RecordProviderOutcome(
            host, status, rescued: status == SegmentFetch.FetchStatus.Ok && retries > 0);
        if (metricsWriter == null) return;
        metricsWriter.RecordFetch(new SegmentFetch
        {
            At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Provider = host,
            ReadSessionId = ReadSessionScope.Value ?? PlaybackDiagnosticContext.Current?.SessionId,
            Bytes = 0, // bytes flow lazily through CountingYencStream → ProviderBytesTracker
            DurationMs = (int)Math.Min(int.MaxValue, durationMs),
            Status = status,
            Retries = retries,
        });
    }

    private void RecordFailoverMisses(
        List<(string Host, SegmentFetch.FetchStatus Reason)>? priorMisses,
        string rescuer)
    {
        if (metricsWriter == null || priorMisses == null) return;
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var (from, reason) in priorMisses)
        {
            metricsWriter.RecordFailoverMiss(new FailoverMiss
            {
                At = at,
                FromProvider = from,
                ToProvider = rescuer,
                Reason = reason,
            });
        }
    }

    private string DescribePriorFailures(
        IReadOnlyList<(string Host, SegmentFetch.FetchStatus Reason)>? priorMisses)
    {
        if (priorMisses is null || priorMisses.Count == 0) return "none";
        return string.Join(
            ',',
            priorMisses.Select(prior =>
            {
                var provider = providers.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, prior.Host, StringComparison.OrdinalIgnoreCase));
                return $"{provider?.Host ?? prior.Host}:{prior.Reason}";
            }));
    }

    private T WrapStreamForByteCounting<T>(T result, string host) where T : UsenetResponse
    {
        if (bytesTracker == null) return result;
        return result switch
        {
            UsenetDecodedBodyResponse b
                => (T)(object)(b with
                {
                    Stream = new CountingYencStream(
                        b.Stream, bytesTracker, host, bytes => usageTracker.RecordBytes(host, bytes))
                }),
            UsenetDecodedArticleResponse a
                => (T)(object)(a with
                {
                    Stream = new CountingYencStream(
                        a.Stream, bytesTracker, host, bytes => usageTracker.RecordBytes(host, bytes))
                }),
            _ => result,
        };
    }

    private static T PreserveCallerCancellationForStreamingResult<T>(
        T result,
        ContextualCancellationTokenSource attemptCts,
        IDisposable? accompanyingLifetime,
        TimeSpan? bodyProgressTimeout,
        TimeSpan? abandonedDrainGrace,
        Action? onBodyCompleted,
        Action<Exception, long>? onBodyFailure,
        string providerId,
        string providerHost,
        out bool lifetimeTransferred) where T : UsenetResponse
    {
        lifetimeTransferred = false;

        void OnStall()
        {
            try
            {
                attemptCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The body finished and released its lifetime while the stall was
                // being reported. Nothing left to cancel.
            }
        }

        switch (result)
        {
            case UsenetDecodedBodyResponse body when body.Stream is not null:
                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                lifetimeTransferred = true;
                return (T)(object)(body with
                {
                    Stream = new LifetimeYencStream(
                        body.Stream,
                        attemptCts,
                        bodyProgressTimeout,
                        OnStall,
                        onBodyCompleted,
                        onBodyFailure,
                        providerId,
                        providerHost,
                        abandonedDrainGrace,
                        immediateLifetime: accompanyingLifetime),
                });
            case UsenetDecodedArticleResponse article when article.Stream is not null:
                attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                lifetimeTransferred = true;
                return (T)(object)(article with
                {
                    Stream = new LifetimeYencStream(
                        article.Stream,
                        attemptCts,
                        bodyProgressTimeout,
                        OnStall,
                        onBodyCompleted,
                        onBodyFailure,
                        providerId,
                        providerHost,
                        abandonedDrainGrace,
                        immediateLifetime: accompanyingLifetime),
                });
            default:
                return result;
        }
    }

    private static SegmentFetch.FetchStatus ClassifyException(Exception ex)
    {
        if (ex.TryGetCausingException(out UsenetArticleNotFoundException? _))
            return SegmentFetch.FetchStatus.Missing;
        if (ex.TryGetCausingException(out ReadInactivityTimeoutException? _) ||
            ex is BodyProgressStalledException or TimeoutException)
            return SegmentFetch.FetchStatus.Timeout;
        if (ex.TryGetCausingException(out InvalidDataException? _))
            return SegmentFetch.FetchStatus.Corrupt;
        if (ex.TryGetCausingException(out UnauthorizedAccessException? _))
            return SegmentFetch.FetchStatus.Auth;
        if (ex.TryGetCausingException(out System.Net.Sockets.SocketException? _) ||
            ex is System.IO.IOException)
            return SegmentFetch.FetchStatus.Network;
        return SegmentFetch.FetchStatus.Other;
    }

    private List<MultiConnectionNntpClient> SelectOrderedProviders(
        CancellationToken cancellationToken,
        out MultiConnectionNntpClient? reserved,
        IReadOnlySet<MultiConnectionNntpClient>? excluded = null,
        PrepFallbackContext? prep = null)
    {
        lock (_selectLock)
        {
            var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
            var enabled = providers
                .Where(x => x.ProviderType is not (ProviderType.Disabled or ProviderType.HealthChecksOnly))
                .Where(x => priority != SemaphorePriority.High || !x.PrepOnly)
                .Where(x => !IsOverLimit(x))
                .Where(x => excluded?.Contains(x) != true)
                .ToList();

            var healthy = enabled.Where(x => !x.IsTripped).ToList();
            var pool = healthy.Count > 0 ? healthy : enabled;

            var playbackSessionId = PlaybackDiagnosticContext.Current?.SessionId;
            if (priority == SemaphorePriority.High)
            {
                var playbackOrdered = OrderPlaybackProviders(pool, playbackSessionId);
                reserved = playbackOrdered.FirstOrDefault();
                reserved?.ReservePending();
                return playbackOrdered;
            }

            // Reuse warm connections to providers that carried this release.
            // OrderPrepSpreadProviders retains the rest of the pool for misses.
            var ready = pool.Where(p => p.LiveConnections > 0).ToList();
            var spread = prep is null ? [] : ready.Where(prep.IsPreferred).ToList();
            if (spread.Count == 0)
                spread = ready.Where(p => p.ProviderType == ProviderType.Pooled && p.PrepSpreadEnabled).ToList();
            if (spread.Count > 0)
            {
                var orderedPrep = OrderPrepSpreadProviders(spread, pool);
                reserved = orderedPrep[0];
                reserved.ReservePending();
                return orderedPrep;
            }

            // Prefer capacity that exists now over waiting on a nominally
            // higher-tier provider with no viable sockets. Provider role still
            // orders equally-ready candidates, so backups remain rescue-only
            // while a pooled provider can serve the operation.
            var byTier = pool
                .OrderBy(x => GetPlaybackSessionMissingRank(playbackSessionId, x.Id))
                .ThenBy(ReadinessRank)
                .ThenBy(x => x.ProviderType);
            var prioritized = cascadeEnabled?.Invoke() == true
                ? byTier.ThenBy(provider => EffectivePriority(provider, priority))
                : byTier;
            var ordered = prioritized
                .ThenByDescending(x => GetRemainingBytes(x))
                .ThenBy(EstimatedDeliveryScore)
                .ToList();

            reserved = ordered.Count > 0 ? ordered[0] : null;
            reserved?.ReservePending();
            return ordered;
        }
    }

    private List<MultiConnectionNntpClient> OrderPrepSpreadProviders(
        IReadOnlyList<MultiConnectionNntpClient> spreadPool,
        IReadOnlyList<MultiConnectionNntpClient> pool)
    {
        var rotation = _prepSpreadCursor++ % spreadPool.Count;
        var spread = spreadPool
            .Select((provider, index) => new
            {
                Provider = provider,
                RotationRank = (index - rotation + spreadPool.Count) % spreadPool.Count,
            })
            .OrderBy(x => PrepSpreadScore(x.Provider))
            .ThenBy(x => x.RotationRank)
            .ThenByDescending(x => GetRemainingBytes(x.Provider))
            .ThenBy(x => EffectivePriority(x.Provider))
            .Select(x => x.Provider)
            .ToList();
        var spreadSet = spread.ToHashSet();
        var fallback = pool
            .Where(x => !spreadSet.Contains(x))
            .OrderBy(ReadinessRank)
            .ThenBy(x => x.ProviderType)
            .ThenBy(EffectivePriority)
            .ThenByDescending(GetRemainingBytes)
            .ThenBy(EstimatedDeliveryScore);
        return spread.Concat(fallback).ToList();
    }

    private List<MultiConnectionNntpClient> SelectOrderedProvidersForStat(
        CancellationToken cancellationToken,
        out MultiConnectionNntpClient? reserved)
        => SelectOrderedProvidersForStat(
            cancellationToken, out reserved, laneAdmissionPlan: null,
            out _, out _);

    private List<MultiConnectionNntpClient> SelectOrderedProvidersForStat(
        CancellationToken cancellationToken,
        out MultiConnectionNntpClient? reserved,
        BulkStatPlan? laneAdmissionPlan,
        out bool waitingForLaneAdmission,
        out bool laneReserved)
    {
        lock (_selectLock)
        {
            waitingForLaneAdmission = false;
            laneReserved = false;
            var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
            var enabled = providers
                .Where(x => x.ProviderType != ProviderType.Disabled)
                .Where(x => priority != SemaphorePriority.High || !x.PrepOnly ||
                            x.ProviderType == ProviderType.HealthChecksOnly)
                .Where(x => !IsOverLimit(x))
                .ToList();
            var healthy = enabled.Where(x => !x.IsTripped).ToList();
            var pool = healthy.Count > 0 ? healthy : enabled;
            var backgroundScan = BackupRecoveryCoordinator.IsScopeActive;

            var plan = BulkStatPlanContext.Value;
            if (plan is not null && ReferenceEquals(plan.Owner, this))
            {
                // Once a provider has failed qualification or crossed the
                // operation-scoped failure threshold, keep ordinary lanes off
                // it while any alternative remains.  Previously the preferred
                // branch filtered quarantine, but an empty preferred set fell
                // through to the generic spread below and immediately selected
                // the same provider again.
                var nonQuarantined = pool
                    .Where(x => !plan.IsQuarantined(x))
                    .ToList();
                var routablePool = nonQuarantined.Count > 0 ? nonQuarantined : pool;
                var preferredCandidates = routablePool
                    .Where(plan.IsPreferred)
                    .ToList();
                var trustedPreferred = preferredCandidates
                    .Where(x => !_statTrust.IsStatUntrusted(x.Host))
                    .ToList();
                if (trustedPreferred.Count > 0) preferredCandidates = trustedPreferred;
                // Backup probes normally release their idle sockets. Allow all
                // proven pools to grow, even after the first one reconnects.
                var preferred = (plan.HasPromotedBackups
                        ? preferredCandidates : PreferLiveStatProviders(preferredCandidates))
                    .OrderBy(plan.SelectionScore)
                    .ThenBy(plan.ProbeRank)
                    .ThenBy(provider => EffectivePriority(provider, priority))
                    .ToList();
                if (preferred.Count > 0)
                {
                    var preferredSet = preferred.ToHashSet();
                    var selectedPrimary = laneAdmissionPlan is null
                        ? preferred[0]
                        : preferred.FirstOrDefault(laneAdmissionPlan.TryReserveLane);
                    if (selectedPrimary is null)
                    {
                        // Every useful provider is carrying its established
                        // capacity plus a bounded growth wave. Wait for a lane
                        // to finish instead of turning excess work into pool
                        // acquisitions that can only expire locally.
                        waitingForLaneAdmission = true;
                        reserved = null;
                        return [];
                    }
                    laneReserved = laneAdmissionPlan is not null;
                    // Partial providers are valuable primary workers, but when
                    // one reports a miss, go straight to the highest-coverage
                    // peer. Do not repeat the same likely-backbone miss through
                    // several other partial accounts before reaching a complete
                    // provider. Quarantined providers get no lane traffic at
                    // all: their silence resolves through the coordinated
                    // recovery pass instead of burning attempt timeouts in
                    // every batch chain.
                    var preferredFallback = preferred
                        .Where(provider => !ReferenceEquals(provider, selectedPrimary))
                        .OrderByDescending(plan.Coverage)
                        .ThenBy(plan.ProbeRank)
                        .ThenBy(provider => EffectivePriority(provider, priority));
                    var plannedFallback = routablePool
                        .Where(x => !preferredSet.Contains(x))
                        .OrderBy(x => GetStatFallbackTier(x, backgroundScan))
                        .ThenBy(x => _statTrust.IsStatUntrusted(x.Host))
                        .ThenBy(plan.ProbeRank)
                        .ThenBy(x => x.ProviderType)
                        .ThenBy(provider => EffectivePriority(provider, priority))
                        .ThenByDescending(GetRemainingBytes);
                    var planned = new[] { selectedPrimary }
                        .Concat(preferredFallback)
                        .Concat(plannedFallback)
                        .ToList();
                    reserved = planned[0];
                    reserved.ReservePending();
                    return planned;
                }

                pool = routablePool;
            }

            if (VerdictCollectorContext.Value is { BackgroundWorkers: { } workers } collector &&
                ReferenceEquals(collector.Owner, this))
            {
                var worker = pool.Where(p => workers.Contains(p) && !p.IsTripped && !_statTrust.IsStatUntrusted(p.Host))
                    .OrderBy(p => StatSpreadScore(p, priority))
                    .ThenBy(p => EffectivePriority(p, priority)).FirstOrDefault();
                if (worker is not null)
                {
                    worker.ReservePending();
                    reserved = worker;
                    // Keep the ordinary pool available if this attempt fails.
                    return [worker, .. pool.Where(p => !ReferenceEquals(p, worker))];
                }
            }

            // STAT transfers no article bodies, so spread health-eligible traffic by
            // normalized occupancy. Pending reservations prevent a burst of lanes
            // from all selecting the same provider. Prefer capacity that has already
            // established a usable socket; cold providers remain in the fallback
            // chain and rejoin primary selection as soon as prewarm or a probe
            // publishes a connection. Unproven backups remain rescue-only.
            // Within a file, servers that lack nearly all of it are skipped so
            // the batch waits for one that carries it.
            var carrying = pool.Where(x => !_statCoverage.LacksCurrentFile(x.Host)).ToList();
            if (carrying.Any(IsPrimaryStatProvider)) pool = carrying;
            // First tries go only to servers that rarely answer "missing"; the
            // rest follow as fallbacks, best coverage first. During background
            // library scans, keep BackupAndStats out of first-try rotation while
            // Primary/HealthChecksOnly capacity carries the file so block
            // accounts are only queried when primaries actually miss an article.
            var primaryCandidates = _statCoverage.FirstTryTier(
                SelectStatFirstTryTier(pool, backgroundScan).ToList(), provider => provider.Host);
            var trustedPrimaryCandidates = primaryCandidates
                .Where(x => !_statTrust.IsStatUntrusted(x.Host))
                .ToList();
            if (trustedPrimaryCandidates.Count > 0) primaryCandidates = trustedPrimaryCandidates;
            var primary = PreferLiveStatProviders(primaryCandidates)
                .OrderBy(provider => StatSpreadScore(provider, priority))
                .ThenBy(provider => EffectivePriority(provider, priority))
                .ThenBy(EstimatedDeliveryScore)
                .ThenByDescending(GetRemainingBytes)
                .ToList();
            // The spread picks the first try; after a miss, the walk follows
            // coverage so a file's likeliest server is asked next.
            var fallback = pool
                .Where(x => primary.Count == 0 || !ReferenceEquals(x, primary[0]))
                .OrderBy(x => GetStatFallbackTier(x, backgroundScan))
                .ThenBy(x => _statTrust.IsStatUntrusted(x.Host))
                .ThenBy(x => _statCoverage.FallbackRank(x.Host))
                .ThenBy(x => x.ProviderType)
                .ThenBy(provider => EffectivePriority(provider, priority))
                .ThenBy(EstimatedDeliveryScore)
                .ThenByDescending(GetRemainingBytes);
            var ordered = primary.Take(1).Concat(fallback).ToList();

            reserved = ordered.Count > 0 ? ordered[0] : null;
            reserved?.ReservePending();
            return ordered;
        }
    }

    private async Task<PipelinedStatProviderReservation?> ReserveNextPipelinedStatFallbackAsync(
        IReadOnlyCollection<MultiConnectionNntpClient> candidates,
        BulkStatPlan? plan,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_selectLock)
            {
                var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority
                               ?? SemaphorePriority.Low;
                var backgroundScan = BackupRecoveryCoordinator.IsScopeActive;
                int Tier(MultiConnectionNntpClient provider) =>
                    plan?.IsPromotedBackup(provider) == true ? -1 : GetStatFallbackTier(provider, backgroundScan);
                IEnumerable<MultiConnectionNntpClient> ordered = candidates;
                if (plan is not null)
                {
                    // Fallback demand only exists after the primary reports
                    // misses. Spread it across complete peers, but apply the
                    // same pool admission guard as primary lane selection.
                    ordered = candidates
                        .Where(provider => !plan.IsQuarantined(provider))
                        .OrderBy(Tier)
                        .ThenByDescending(plan.Coverage)
                        .ThenBy(plan.SelectionScore)
                        .ThenBy(plan.ProbeRank)
                        .ThenBy(provider => EffectivePriority(provider, priority))
                        .ThenByDescending(GetRemainingBytes);
                }

                var orderedList = ordered.ToList();
                if (orderedList.Count == 0) return null;
                if (plan is not null)
                {
                    // Once a primary reports a miss, prefer the best available
                    // coverage tier and wait for it. Falling through to another
                    // partial provider both duplicates likely misses and can
                    // turn saturation into unnecessary provider chains.
                    var bestTier = Tier(orderedList[0]);
                    var bestCoverage = plan.Coverage(orderedList[0]);
                    orderedList = orderedList
                        .TakeWhile(provider =>
                            Tier(provider) == bestTier &&
                            Math.Abs(plan.Coverage(provider) - bestCoverage) < 0.000001)
                        .ToList();
                }
                var selected = plan is null
                    ? orderedList[0]
                    : orderedList.FirstOrDefault(plan.TryReserveLane);
                if (selected is not null)
                {
                    selected.ReservePending();
                    return new PipelinedStatProviderReservation(selected, plan);
                }
            }

            await plan!.WaitForLaneAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PipelinedStatProviderSelection> ReservePipelinedStatProvidersAsync(
        CancellationToken cancellationToken)
    {
        var plan = BulkStatPlanContext.Value;
        if (plan is not null && !ReferenceEquals(plan.Owner, this)) plan = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordered = SelectOrderedProvidersForStat(
                cancellationToken, out var reserved, plan,
                out var waitingForLaneAdmission, out var laneReserved);
            if (!waitingForLaneAdmission)
            {
                var reservation = reserved is null
                    ? null
                    : new PipelinedStatProviderReservation(
                        reserved, laneReserved ? plan : null);
                return new PipelinedStatProviderSelection(ordered, reservation);
            }

            await plan!.WaitForLaneAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record PipelinedStatProviderSelection(
        List<MultiConnectionNntpClient> Providers,
        PipelinedStatProviderReservation? InitialReservation) : IDisposable
    {
        private PipelinedStatProviderReservation? _reservation = InitialReservation;

        public PipelinedStatProviderReservation? TakeReservation() =>
            Interlocked.Exchange(ref _reservation, null);

        public void Dispose() =>
            Interlocked.Exchange(ref _reservation, null)?.Dispose();
    }

    private sealed class PipelinedStatProviderReservation : IDisposable
    {
        private readonly MultiConnectionNntpClient _provider;
        private readonly BulkStatPlan? _plan;
        private int _disposed;

        public PipelinedStatProviderReservation(
            MultiConnectionNntpClient provider,
            BulkStatPlan? plan)
        {
            _provider = provider;
            _plan = plan;
        }

        public MultiConnectionNntpClient Provider => _provider;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _provider.ReleasePending();
            _plan?.ReleaseLane(_provider);
        }
    }

    private static int EffectivePriority(MultiConnectionNntpClient provider) =>
        EffectivePriority(provider, SemaphorePriority.Low);

    private static int EffectivePriority(
        MultiConnectionNntpClient provider,
        SemaphorePriority priority)
    {
        const int saturationDemotion = 1 << 20;
        return provider.Priority +
               (provider.HasSpareConnection(priority) ? 0 : saturationDemotion);
    }

    private static int ReadinessRank(MultiConnectionNntpClient provider) =>
        provider.WarmConnections > 0 ? 0 : provider.LiveConnections > 0 ? 1 : 2;

    private int GetPlaybackSessionMissingRank(Guid? playbackSessionId, string providerId) =>
        playbackSessionId is { } sessionId
            ? _playbackSessionMissing.GetDemotionRank(sessionId, providerId)
            : 0;

    private List<MultiConnectionNntpClient> OrderPlaybackProviders(
        IEnumerable<MultiConnectionNntpClient> candidates,
        Guid? playbackSessionId = null) => candidates
        // Providers that repeatedly returned 430 Missing for this playback
        // session (while another provider rescued the articles) are demoted
        // behind remaining providers for the rest of this session only.
        .OrderBy(provider => GetPlaybackSessionMissingRank(playbackSessionId, provider.Id))
        // Preserve account roles: saturation of pooled accounts must not turn
        // rescue-only or metered backups into primary playback providers.
        .ThenBy(provider => provider.ProviderType)
        .ThenBy(provider => PlaybackReadyCapacity(provider) > 0 ? 0 : provider.LiveConnections > 0 ? 1 : 2)
        // When every peer is busy, spread demand against established sockets,
        // not the maximum number that might eventually finish connecting.
        .ThenBy(provider => PlaybackReadyCapacity(provider) > 0 ? 0 : PlaybackLoad(provider))
        .ThenBy(provider => cascadeEnabled?.Invoke() == true ? provider.Priority : 0)
        .ThenByDescending(GetRemainingBytes)
        .ThenBy(EstimatedDeliveryScore)
        .ToList();

    private static int PlaybackReadyCapacity(MultiConnectionNntpClient provider)
    {
        var warmIdle = Math.Min(provider.IdleConnections,
            Math.Max(0, provider.WarmConnections - provider.ActiveConnections));
        return Math.Max(0, Math.Min(warmIdle, provider.AvailableConnections) - PlaybackPendingDemand(provider));
    }

    private static int PlaybackPendingDemand(MultiConnectionNntpClient provider) =>
        // Acquisitions overlap selections, so do not add both. Selections may
        // already own active sockets, but active sockets can also belong to
        // unrelated health work: subtracting all active connections would let
        // new reservations claim the same idle capacity. Be conservative until
        // each selection exits, even if this spreads a request to a peer early.
        Math.Max(provider.PendingAcquisitions, provider.PendingSelections);

    private static double PlaybackLoad(MultiConnectionNntpClient provider) =>
        (provider.ActiveConnections + (double)PlaybackPendingDemand(provider)) /
        Math.Max(1, Math.Min(provider.LiveConnections, provider.EffectiveMaxConnections));

    private void SetPlaybackAcquisitionContext(
        ContextualCancellationTokenSource cts,
        MultiConnectionNntpClient selected,
        IEnumerable<MultiConnectionNntpClient> candidates)
    {
        if (selected.ProviderType != ProviderType.Pooled) return;
        var peers = candidates.Where(provider => provider != selected &&
            provider.ProviderType == ProviderType.Pooled && !provider.PrepOnly).ToArray();
        if (peers.Length == 0) return;
        cts.SetContext(new PlaybackAcquisitionContext(() =>
        {
            MultiConnectionNntpClient? peer;
            lock (_selectLock)
                peer = peers.FirstOrDefault(candidate =>
                    !candidate.IsTripped && !IsOverLimit(candidate) && PlaybackReadyCapacity(candidate) > 0);
            if (peer is null) return false;
            var playback = PlaybackDiagnosticContext.Current;
            Log.Debug(
                "nntp-ready-peer session={Session} request={Request} fromId={FromId} from={From} " +
                "peerId={PeerId} peer={Peer} live={Live} idle={Idle} " +
                "pending={Pending} pendingSelections={PendingSelections}",
                playback?.SessionId, playback?.RequestId, selected.Id, selected.Host,
                peer.Id, peer.Host, peer.LiveConnections, peer.IdleConnections,
                peer.PendingAcquisitions, peer.PendingSelections);
            return true;
        }));
    }

    private double EstimatedDeliveryScore(MultiConnectionNntpClient provider)
    {
        var inFlight = provider.ActiveConnections + provider.PendingSelections + 1;
        var bytesPerMs = bytesTracker?.GetBytesPerMs(provider.Id) ?? 0d;
        return bytesPerMs > 0 ? inFlight / bytesPerMs : inFlight;
    }

    private static double PrepSpreadScore(MultiConnectionNntpClient provider)
    {
        // Route against capacity that exists now, not the configured maximum.
        // Otherwise a provider with slow or stalled handshakes can accumulate a
        // full share of reservations while healthy providers sit idle.
        var capacity = Math.Max(
            1,
            Math.Min(provider.LiveConnections, provider.LowPriorityConnectionLimit));
        var committed = provider.ActiveConnections + provider.PendingSelections;
        return committed / (double)capacity;
    }

    private static double StatSpreadScore(
        MultiConnectionNntpClient provider,
        SemaphorePriority priority)
    {
        var capacity = Math.Max(
            1,
            Math.Min(
                provider.LiveConnections,
                priority == SemaphorePriority.High
                    ? provider.MaxConnections
                    : provider.LowPriorityConnectionLimit));
        var committed = StatCommittedDemand(provider);
        return committed / (double)capacity;
    }

    private static int StatCommittedDemand(MultiConnectionNntpClient provider)
    {
        // Acquisitions already queued on the pool gate are real congestion.
        // Without them, every lane sees only the borrowed sockets and herds
        // onto whichever provider probed fastest, queuing seconds of wait
        // behind a pool whose live count looks small and harmless.
        return provider.ActiveConnections +
               provider.PendingSelections +
               provider.PendingAcquisitions;
    }

    internal static int ResolveHealthProviderLaneAdmissionLimit(
        int liveConnections,
        int lowPriorityConnectionLimit,
        int? laneBackoffLimit = null,
        int growthHeadroom = HealthProviderLaneGrowthHeadroom)
    {
        var configuredCapacity = Math.Max(1, lowPriorityConnectionLimit);
        var establishedCapacity = Math.Clamp(
            liveConnections, 1, configuredCapacity);
        if (laneBackoffLimit is > 0)
            return Math.Clamp(
                Math.Min(establishedCapacity, laneBackoffLimit.Value),
                1,
                configuredCapacity);

        return Math.Min(
            configuredCapacity,
            establishedCapacity + growthHeadroom);
    }

    internal static bool ShouldQuiesceHealthPrewarm(
        bool probeSuccess,
        int received,
        int found) =>
        probeSuccess && received > 0 && found == 0;

    private static IReadOnlyList<MultiConnectionNntpClient> PreferLiveStatProviders(
        IReadOnlyList<MultiConnectionNntpClient> candidates)
    {
        var live = candidates.Where(provider => provider.LiveConnections > 0).ToList();
        return live.Count > 0 ? live : candidates;
    }

    private bool IsPrimaryStatProvider(MultiConnectionNntpClient provider) =>
        provider.ProviderType is (ProviderType.Pooled
            or ProviderType.BackupAndStats
            or ProviderType.HealthChecksOnly);

    internal static bool IsPartialStatProviderEligible(int found, int received)
    {
        if (found <= 0 || received <= 0 || found >= received)
            return false;

        var coverage = found / (double)received;
        return coverage >= PartialStatMinimumCoverage;
    }

    private static bool IsBackgroundHealthCheck =>
        BackgroundHealthBudget.Current is not null || BackupRecoveryCoordinator.IsScopeActive;

    // Promote only on positive evidence for this release. Timeouts, partial
    // primary coverage and library scans keep the ordinary fallback order.
    private IEnumerable<MultiConnectionNntpClient> ProvenBackups(
        IReadOnlyCollection<BulkStatProbe> probes, int primaryCount)
    {
        if (IsBackgroundHealthCheck || primaryCount == 0 || probes.Count(p => IsPrimaryStatProvider(p.Provider) &&
                p.Success && p.Received >= BulkStatCanarySize && p.Missing == p.Received) != primaryCount)
            return [];

        // A gap-only probe may have been asked for just 31 of 128 positions.
        // Judge coverage on actual replies, with at least a canary of hits.
        // This selects workers only. Verification still uses per-ID evidence.
        var eligible = probes.Where(p => p.Provider.ProviderType == ProviderType.BackupOnly &&
                p.Success && p.Found >= BulkStatCanarySize && !p.Provider.IsTripped &&
                !_statTrust.IsStatUntrusted(p.Provider.Host))
            .OrderBy(p => p.ElapsedMs)
            .ToArray();
        var complete = eligible.Where(p => p.Found == p.Received).ToArray();
        return complete.Length > 0
            ? complete.Select(p => p.Provider)
            : eligible.Where(p => IsPartialStatProviderEligible(p.Found, p.Received)).Select(p => p.Provider);
    }

    private HashSet<MultiConnectionNntpClient> SelectPreferredStatProviders(
        IEnumerable<BulkStatProbe> probes)
    {
        var responsive = probes
            .Where(x => x.Success && IsPrimaryStatProvider(x.Provider))
            .ToList();
        if (responsive.Count == 0) return [];

        var withCoverage = responsive.Where(x => x.Found > 0).ToList();
        if (withCoverage.Count == 0)
        {
            // Every responsive provider completed its probe with zero coverage —
            // the sampled articles are likely absent on these backbones, but the
            // providers themselves are healthy. They must still carry the bulk
            // workload; otherwise routing falls back to "everyone", including
            // providers whose probes just timed out, and each batch burns a full
            // attempt timeout on them.
            return responsive.Select(x => x.Provider).ToHashSet();
        }

        var bestCoverage = withCoverage.Max(x => x.Found);

        return withCoverage
            .Where(x => x.Found == bestCoverage ||
                        IsPartialStatProviderEligible(x.Found, x.Received))
            .Select(x => x.Provider)
            .ToHashSet();
    }

    private IEnumerable<MultiConnectionNntpClient> SelectPrimaryStatTier(
        IReadOnlyCollection<MultiConnectionNntpClient> pool)
    {
        // STAT traffic is tiny, so use every health-eligible provider. The bulk
        // plan weights lanes by measured rate and open capacity; dedicated
        // health accounts remain protected from BODY/ARTICLE traffic elsewhere.
        return pool.Where(IsPrimaryStatProvider);
    }

    private IEnumerable<MultiConnectionNntpClient> SelectStatFirstTryTier(
        IReadOnlyCollection<MultiConnectionNntpClient> pool,
        bool preferPrimaryOnly)
    {
        if (preferPrimaryOnly)
        {
            var primaryOnly = pool.Where(provider => provider.ProviderType is
                ProviderType.Pooled or ProviderType.HealthChecksOnly).ToList();
            if (primaryOnly.Count > 0) return primaryOnly;
        }

        return SelectPrimaryStatTier(pool);
    }

    private static int GetStatFallbackTier(
        MultiConnectionNntpClient provider,
        bool deferBackupAndStats) =>
        provider.ProviderType switch
        {
            ProviderType.BackupOnly => 2,
            ProviderType.BackupAndStats when deferBackupAndStats => 1,
            _ => 0,
        };

    private List<MultiConnectionNntpClient> SelectStatEligibleProviders(
        CancellationToken cancellationToken)
    {
        lock (_selectLock)
        {
            var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority
                           ?? SemaphorePriority.Low;
            return providers
                .Where(x => x.ProviderType != ProviderType.Disabled)
                .Where(x => priority != SemaphorePriority.High || !x.PrepOnly ||
                            x.ProviderType == ProviderType.HealthChecksOnly)
                .Where(x => !IsOverLimit(x))
                .ToList();
        }
    }

    /// <summary>
    /// Operation-scoped verdict bookkeeping for one pipelined health check.
    /// A segment may be reported as confirmed missing only when every provider
    /// in the eligible snapshot answered "missing" for it. Accounts on the same
    /// host are one server: one account's answer counts for all of them. Tripped providers
    /// stay in the snapshot: their silence makes segments indeterminate rather
    /// than missing, and the coordinated recovery pass gives them one bounded
    /// chance to answer.
    /// </summary>
    internal sealed class StatVerdictCollector
    {
        // long bitmask: at most 63 addressable providers. Any provider beyond
        // that never gets a bit, which can only widen indeterminate results,
        // never fabricate a missing verdict.
        private const int MaxAddressableProviders = 63;
        private readonly Dictionary<MultiConnectionNntpClient, int> _bits;
        private readonly Dictionary<MultiConnectionNntpClient, long> _serverMasks;
        private readonly long _fullMask;
        private readonly ConcurrentDictionary<string, long> _missingMasks =
            new(StringComparer.Ordinal);

        public StatVerdictCollector(
            object owner,
            IReadOnlyList<MultiConnectionNntpClient> eligibleProviders)
        {
            Owner = owner;
            if (eligibleProviders.Count > MaxAddressableProviders)
                Log.Warning(
                    "More than {Max} STAT-eligible providers; missing verdicts are disabled " +
                    "for the overflow and their segments resolve as indeterminate.",
                    MaxAddressableProviders);
            _bits = eligibleProviders
                .Take(MaxAddressableProviders)
                .Select((provider, index) => (provider, index))
                .ToDictionary(x => x.provider, x => x.index);
            _fullMask = _bits.Count == 0 ? 0 : (1L << _bits.Count) - 1;
            // Accounts on one host share its articles, so one account's
            // "missing" answers for all of them.
            _serverMasks = _bits.Keys.ToDictionary(provider => provider, provider => _bits
                .Where(x => string.Equals(x.Key.Host, provider.Host, StringComparison.OrdinalIgnoreCase))
                .Aggregate(0L, (mask, x) => mask | (1L << x.Value)));
        }

        public object Owner { get; }
        public int RecoveryLaneLimit { get; init; } = 1;
        public HashSet<MultiConnectionNntpClient>? BackgroundWorkers { get; init; }
        public int BackgroundBatchSize { get; init; }
        public IReadOnlyCollection<MultiConnectionNntpClient> EligibleProviders => _bits.Keys;

        public void RecordMissing(string segmentId, MultiConnectionNntpClient provider)
        {
            if (!_serverMasks.TryGetValue(provider, out var server)) return;
            _missingMasks.AddOrUpdate(segmentId, server, (_, mask) => mask | server);
        }

        public void RecordFound(string segmentId) =>
            _missingMasks.TryRemove(segmentId, out _);

        public bool HasFullCoverage(string segmentId) =>
            _fullMask != 0 &&
            _missingMasks.GetValueOrDefault(segmentId) == _fullMask;

        public bool HasAnsweredMissing(MultiConnectionNntpClient provider, string segmentId) =>
            _bits.TryGetValue(provider, out var bit) &&
            (_missingMasks.GetValueOrDefault(segmentId) & (1L << bit)) != 0;
    }

    private bool IsOverLimit(MultiConnectionNntpClient client)
    {
        var limit = client.ByteLimit;
        if (bytesTracker == null || !limit.HasValue || limit.Value <= 0) return false;
        var used = bytesTracker.GetLifetime(client.Id) + client.BytesUsedOffset;
        // Stop at the effective cutoff (95% of cap) so in-flight fetches that
        // already passed this check can't push the actual count past the cap.
        // See ProviderUsageHelper.EffectiveLimitFraction for the rationale.
        var effective = (long)(limit.Value * ProviderUsageHelper.EffectiveLimitFraction);
        return used >= effective;
    }

    private long GetRemainingBytes(MultiConnectionNntpClient client)
    {
        var limit = client.ByteLimit;
        if (bytesTracker == null || !limit.HasValue || limit.Value <= 0) return long.MaxValue;
        var used = bytesTracker.GetLifetime(client.Id) + client.BytesUsedOffset;
        return Math.Max(0, limit.Value - used);
    }

    private static int ResolveBodyDepth(MultiConnectionNntpClient primary, int fallbackDepth)
    {
        return primary.ConfiguredPipeliningDepth is int d and > 0
            ? Math.Clamp(d, 1, UsenetProviderConfig.MaximumPipeliningDepth)
            : fallbackDepth;
    }

    private static int ResolveHealthDepth(MultiConnectionNntpClient primary, int fallbackDepth)
    {
        return primary.ConfiguredHealthPipeliningDepth is int d and > 0
            ? Math.Clamp(d, 1, UsenetProviderConfig.MaximumPipeliningDepth)
            : fallbackDepth;
    }

    protected override int GetPipelinedStatBatchSize(int defaultDepth, CancellationToken cancellationToken) =>
        SelectStatEligibleProviders(cancellationToken)
            .Select(provider => ResolveHealthDepth(provider, defaultDepth))
            .DefaultIfEmpty(defaultDepth)
            .Max();

    private MultiConnectionNntpClient SelectReplacementPipelinedProvider(
        MultiConnectionNntpClient failedProvider,
        HashSet<MultiConnectionNntpClient> failedProviders,
        CancellationToken cancellationToken,
        ref MultiConnectionNntpClient? reserved)
    {
        failedProviders.Add(failedProvider);
        var replacements = SelectOrderedProviders(cancellationToken, out var replacementReservation, failedProviders);
        if (replacements.Count == 0) return failedProvider;

        reserved?.ReleasePending();
        reserved = replacementReservation;
        var replacement = replacements[0];
        Log.Debug(
            "Rotating pipelined BODY/ARTICLE traffic from failed provider {FailedProvider} to {ReplacementProvider}.",
            failedProvider.Host,
            replacement.Host);
        return replacement;
    }

    // Background rechecks learn from real replies rather than running a
    // second canary. Never promote on silence, a lone gap or global history.
    private HashSet<MultiConnectionNntpClient>? SelectBackgroundWorkers(List<MultiConnectionNntpClient> eligible)
    {
        if (BackgroundHealthBudget.Current is null || !BackupRecoveryCoordinator.IsScopeActive)
            return null;

        var primaries = SelectStatFirstTryTier(eligible, preferPrimaryOnly: true).ToList();
        HashSet<MultiConnectionNntpClient>? workers = null;
        if (primaries.Count > 0 && primaries.All(p =>
                StatCoverageTracker.FileBatchMissRate(p.Host) >= StatCoverageTracker.FileSkipRate))
        {
            // Keep the configured tier order. Only bypass BackupAndStats
            // when it too has returned near-total misses for this file.
            var candidates = eligible.Where(p => p.ProviderType == ProviderType.BackupAndStats).ToList();
            if (candidates.All(p => StatCoverageTracker.FileBatchMissRate(p.Host) >= StatCoverageTracker.FileSkipRate))
                candidates = eligible.Where(p => p.ProviderType == ProviderType.BackupOnly).ToList();
            var proven = candidates.Where(p => !p.IsTripped && !_statTrust.IsStatUntrusted(p.Host) &&
                StatCoverageTracker.FileBatchMissRate(p.Host) <= 0.10).ToList();
            if (proven.Count > 0)
            {
                var unmetered = proven.Where(p => p.ByteLimit is null or <= 0).ToHashSet();
                workers = unmetered.Count > 0 ? unmetered : proven.ToHashSet();
            }
        }
        if (workers is not null && !StatCoverageTracker.UsingRescueProvider)
            Log.Information("health-stat background promoted providers={Providers}",
                string.Join(',', workers.Select(p => p.Host)));
        StatCoverageTracker.UsingRescueProvider = workers is not null;
        return workers;
    }

    public override async Task<IReadOnlyList<string>> CheckSegmentsCollectMissingPipelinedAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0) return [];
        var previousCollector = VerdictCollectorContext.Value;
        var eligible = SelectStatEligibleProviders(cancellationToken);
        VerdictCollectorContext.Value = new StatVerdictCollector(this, eligible)
        {
            BackgroundWorkers = SelectBackgroundWorkers(eligible),
            BackgroundBatchSize = segmentIds.Count,
        };
        try
        {
            return await base.CheckSegmentsCollectMissingPipelinedAsync(
                    segmentIds, depth, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            VerdictCollectorContext.Value = previousCollector;
        }
    }

    public override Task CheckAllSegmentsPipelinedAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        bool qualifyProviders = true) =>
        RunTrackedHealthCheckAsync(
            segmentIds.Count,
            () => CheckAllSegmentsPipelinedCoreAsync(
                segmentIds, depth, fallbackConcurrency, progress, cancellationToken,
                qualifyProviders, reusablePlan: null,
                connectionAllocationMode: HealthConnectionAllocationMode.ManageBulkHealth));

    private async Task RunTrackedHealthCheckAsync(
        int segmentCount,
        Func<Task> healthCheck)
    {
        usageTracker.BeginHealthCheck(segmentCount);
        try
        {
            await healthCheck().ConfigureAwait(false);
            usageTracker.CompleteHealthCheck(segmentCount, 0);
        }
        catch (UsenetArticleNotFoundException)
        {
            // The health checker stops at the first globally unresolved article,
            // so the exact found total is unknown on failure but at least one
            // unique article is confirmed missing.
            usageTracker.CompleteHealthCheck(null, 1);
            throw;
        }
        catch (UsenetArticleUnverifiableException)
        {
            // Provider unavailability, not article absence: no article is
            // counted missing.
            usageTracker.CompleteHealthCheck(null, 0);
            throw;
        }
        catch (UsenetHealthQualificationException)
        {
            // Admission failures are deliberately not missing verdicts.
            // Preserve that distinction in health telemetry.
            usageTracker.CompleteHealthCheck(null, 0);
            throw;
        }
    }

    public async Task<QueueHealthQualification> QualifyHealthCheckAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        CancellationToken cancellationToken,
        Action? onCanaryPassed = null)
    {
        // Qualification can fail before the tracked bulk pass begins. Open the
        // snapshot here so its provider probe summaries still reach Watchdog.
        usageTracker.BeginHealthCheck(segmentIds.Count);
        var (plan, verifiedSegments) = await CheckAllSegmentsPipelinedCoreAsync(
                segmentIds,
                depth,
                fallbackConcurrency,
                progress: null,
                cancellationToken,
                qualifyProviders: true,
                reusablePlan: null,
                connectionAllocationMode: HealthConnectionAllocationMode.PreserveWarmup,
                onCanaryPassed: onCanaryPassed)
            .ConfigureAwait(false);
        return plan is null && verifiedSegments.Count == 0
            ? QueueHealthQualification.None
            : new QueueHealthQualification(plan, verifiedSegments);
    }

    public Task CheckAllSegmentsPipelinedAfterQualificationAsync(
        QueueHealthQualification qualification,
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken) =>
        RunTrackedHealthCheckAsync(
            segmentIds.Count,
            async () =>
            {
                await CheckAllSegmentsPipelinedCoreAsync(
                    segmentIds,
                    depth,
                    fallbackConcurrency,
                    progress,
                    cancellationToken,
                    qualifyProviders: true,
                    reusablePlan: qualification.State as BulkStatPlan,
                    connectionAllocationMode: HealthConnectionAllocationMode.ManageBulkHealth)
                    .ConfigureAwait(false);
            });

    private async Task<(BulkStatPlan? Plan, IReadOnlyList<string> VerifiedSegments)> CheckAllSegmentsPipelinedCoreAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        bool qualifyProviders,
        BulkStatPlan? reusablePlan,
        HealthConnectionAllocationMode connectionAllocationMode,
        Action? onCanaryPassed = null)
    {
        // One verdict collector per operation: a segment may only be confirmed
        // missing when every provider in this snapshot answered "missing".
        var previousCollector = VerdictCollectorContext.Value;
        VerdictCollectorContext.Value = new StatVerdictCollector(
            this, SelectStatEligibleProviders(cancellationToken)) { RecoveryLaneLimit = fallbackConcurrency };
        try
        {
            return await CheckAllSegmentsPipelinedWithCollectorAsync(
                segmentIds, depth, fallbackConcurrency, progress, cancellationToken,
                qualifyProviders, reusablePlan, connectionAllocationMode, onCanaryPassed).ConfigureAwait(false);
        }
        finally
        {
            VerdictCollectorContext.Value = previousCollector;
        }
    }

    private async Task<(BulkStatPlan? Plan, IReadOnlyList<string> VerifiedSegments)> CheckAllSegmentsPipelinedWithCollectorAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int fallbackConcurrency,
        IProgress<int>? progress,
        CancellationToken cancellationToken,
        bool qualifyProviders,
        BulkStatPlan? reusablePlan,
        HealthConnectionAllocationMode connectionAllocationMode,
        Action? onCanaryPassed = null)
    {
        if ((segmentIds.Count < BulkStatProbeThreshold && reusablePlan?.HasPromotedBackups != true) || fallbackConcurrency <= 1)
        {
            await base.CheckAllSegmentsPipelinedAsync(
                segmentIds, depth, fallbackConcurrency, progress, cancellationToken).ConfigureAwait(false);
            return (null, segmentIds);
        }

        var connectionPeaks = new HealthConnectionPeakTracker(this);
        using var connectionPeakCts =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectionPeakTask = connectionPeaks.SampleAsync(connectionPeakCts.Token);
        try
        {
            BulkStatQualification qualification;
            if (qualifyProviders && reusablePlan is { Owner: var owner } &&
                ReferenceEquals(owner, this))
            {
                qualification = new BulkStatQualification(
                    reusablePlan.CreateReusablePlan(), []);
                Log.Information(
                    "health-stat qualification action=reused sample={Sample} " +
                    "reason=pre-prep-admission",
                    BulkStatProbeSize);
            }
            else
            {
                qualification = qualifyProviders
                    ? await QualifyBulkStatProvidersAsync(
                            segmentIds, depth, fallbackConcurrency, cancellationToken, onCanaryPassed,
                            allowSingleProviderCanary: connectionAllocationMode == HealthConnectionAllocationMode.PreserveWarmup)
                        .ConfigureAwait(false)
                    : CreateUnqualifiedBulkStatPlan(segmentIds.Count, cancellationToken);
            }
            if (qualification.CanaryOnly)
            {
                var verifiedCanary = qualification.VerifiedIndexes
                    .OrderBy(index => index)
                    .Select(index => segmentIds[index])
                    .ToArray();
                return (qualification.Plan, verifiedCanary);
            }
            if (qualification.Plan is null)
            {
                await base.CheckAllSegmentsPipelinedAsync(
                    segmentIds, depth, fallbackConcurrency, progress, cancellationToken).ConfigureAwait(false);
                return (null, segmentIds);
            }

            var remaining = segmentIds
                .Where((_, index) => !qualification.VerifiedIndexes.Contains(index))
                .ToArray();
            var verifiedCount = segmentIds.Count - remaining.Length;
            if (verifiedCount > 0) progress?.Report(verifiedCount);

            var previousPlan = BulkStatPlanContext.Value;
            BulkStatPlanContext.Value = qualification.Plan;
            using var connectionAllocation =
                connectionAllocationMode == HealthConnectionAllocationMode.ManageBulkHealth
                ? qualification.Plan.BeginConnectionAllocation(fallbackConcurrency)
                : null;
            try
            {
                if (remaining.Length == 0) return (qualification.Plan, segmentIds);
                var laneAdmission = qualification.Plan.GetLaneAdmission(fallbackConcurrency);
                Log.Information(
                    "health-stat lane-admission requested={Requested} initial={Initial} " +
                    "preferredLive={PreferredLive} growthHeadroom={GrowthHeadroom}",
                    fallbackConcurrency,
                    laneAdmission.Target,
                    laneAdmission.PreferredLive,
                    HealthLaneGrowthHeadroom);
                if (!IsBackgroundHealthCheck &&
                    connectionAllocationMode == HealthConnectionAllocationMode.ManageBulkHealth)
                    qualification.Plan.EnableTailRetries(remaining.Length);
                var remainingProgress = progress is null ? null : new OffsetProgress(progress, verifiedCount);
                await base.CheckAllSegmentsPipelinedAsync(
                    remaining, depth, fallbackConcurrency, remainingProgress, cancellationToken).ConfigureAwait(false);
                return (qualification.Plan, segmentIds);
            }
            finally
            {
                qualification.Plan.LogSummary();
                BulkStatPlanContext.Value = previousPlan;
            }
        }
        finally
        {
            await connectionPeakCts.CancelAsync().ConfigureAwait(false);
            await connectionPeakTask.ConfigureAwait(false);
            connectionPeaks.LogSummary();
        }
    }

    private BulkStatQualification CreateUnqualifiedBulkStatPlan(
        int segmentCount,
        CancellationToken cancellationToken)
    {
        var eligible = SelectStatEligibleProviders(cancellationToken)
            .Where(IsPrimaryStatProvider)
            .ToList();
        var healthy = eligible.Where(provider => !provider.IsTripped).ToList();
        var routable = healthy.Count > 0 ? healthy : eligible;
        if (routable.Count == 0) return BulkStatQualification.None;

        // Keep the operation-scoped bulk scheduler even when sampling is off.
        // A synthetic 0/0 result carries no release assumptions; it simply marks
        // every health-capable provider as an equal primary candidate so lanes
        // can rebalance as cold pools publish connections during the run.
        var providersWithoutSamples = routable
            .Select(provider => new BulkStatProbe(
                provider,
                Exists: [],
                Answered: [],
                Received: 0,
                Found: 0,
                Missing: 0,
                ElapsedMs: 0,
                FirstResponseMs: -1,
                MaxResponseGapMs: 0,
                LaneMs: 0,
                Lanes: 0,
                Success: true,
                Status: "qualification-disabled"))
            .ToList();
        var plan = new BulkStatPlan(
            this,
            providersWithoutSamples,
            routable.ToHashSet(),
            useQualificationMetrics: false);
        Log.Information(
            "health-stat qualification action=skipped reason=disabled segments={Segments} " +
            "providers={Providers} capacity={Capacity} routing=all-health-capable",
            segmentCount,
            routable.Count,
            routable.Sum(provider => provider.MaxConnections));
        return new BulkStatQualification(plan, []);
    }

    protected override int GetPipelinedStatLaneTarget(int requestedLanes)
    {
        var plan = BulkStatPlanContext.Value;
        if (plan is null || !ReferenceEquals(plan.Owner, this))
            return requestedLanes;

        return plan.GetLaneAdmission(requestedLanes).Target;
    }

    private async Task<BulkStatQualification> QualifyBulkStatProvidersAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        int connectionDemand,
        CancellationToken cancellationToken,
        Action? onCanaryPassed = null,
        bool allowSingleProviderCanary = false)
    {
        List<MultiConnectionNntpClient> candidates;
        lock (_selectLock)
        {
            var priority = cancellationToken.GetContext<DownloadPriorityContext>()?.Priority ?? SemaphorePriority.Low;
            var enabled = providers
                .Where(x => x.ProviderType != ProviderType.Disabled)
                .Where(x => priority != SemaphorePriority.High || !x.PrepOnly ||
                            x.ProviderType == ProviderType.HealthChecksOnly)
                .Where(x => !IsOverLimit(x))
                .ToList();
            // Probe every eligible provider. A provider tripped by BODY prep is
            // allowed one controlled STAT recovery attempt below; excluding it
            // here would unnecessarily carry BODY state into the health phase.
            candidates = enabled;
        }

        var probeCandidates = SelectPrimaryStatTier(candidates).ToList();
        var trustedProbeCandidates = probeCandidates
            .Where(x => !_statTrust.IsStatUntrusted(x.Host))
            .ToList();
        if (trustedProbeCandidates.Count > 0)
        {
            probeCandidates = trustedProbeCandidates;
        }
        else if (probeCandidates.Count > 0)
        {
            // All primary STAT providers are currently marked STAT-untrusted.
            // Verify a bounded 8-article canary via real BODY fetches (skipping
            // metered accounts) before trusting STAT on the rest.
            var bodyCanaryIndexes = SelectProbeIndexes(segmentIds.Count, BulkStatCanarySize);
            var bodyCanarySample = bodyCanaryIndexes.Select(index => segmentIds[index]).ToArray();
            await VerifyCanaryWithBodyAsync(bodyCanarySample, cancellationToken).ConfigureAwait(false);
            onCanaryPassed?.Invoke();
            return BulkStatQualification.None;
        }
        if (probeCandidates.Count == 0)
            return BulkStatQualification.None;
        var canPromote = !IsBackgroundHealthCheck &&
                         candidates.Any(p => p.ProviderType == ProviderType.BackupOnly);
        var sampledFallback = canPromote && allowSingleProviderCanary && SampledQueueHealth.Value > 0;
        var singleHealthy = probeCandidates.Count == 1 && !probeCandidates[0].IsTripped;
        if (singleHealthy && !canPromote)
        {
            if (!allowSingleProviderCanary)
                return BulkStatQualification.None;

            // With a single healthy primary provider there is nothing for a
            // 128-article probe to rank. Run only the 8-article canary so dead
            // NZBs still fail fast before prep, then hand off immediately.
            var singleCanaryTimer = Stopwatch.StartNew();
            var singleCanaryIndexes = SelectProbeIndexes(segmentIds.Count, BulkStatCanarySize);
            var singleCanarySample = singleCanaryIndexes.Select(index => segmentIds[index]).ToArray();
            var singleCanaryLanes = Math.Min(Math.Max(1, connectionDemand), BulkStatCanaryLaneLimit);
            await base.CheckAllSegmentsPipelinedAsync(
                    singleCanarySample, depth, singleCanaryLanes, progress: null, cancellationToken)
                .ConfigureAwait(false);
            Log.Information(
                "health-stat qualification action=single-provider-canary provider={Provider} " +
                "sample={Sample} ms={ElapsedMs}",
                probeCandidates[0].Host, singleCanarySample.Length, singleCanaryTimer.ElapsedMilliseconds);
            onCanaryPassed?.Invoke();
            return new BulkStatQualification(null, [.. singleCanaryIndexes], CanaryOnly: true);
        }

        var sampleIndexes = SelectProbeIndexes(segmentIds.Count, BulkStatProbeSize);
        var sample = sampleIndexes.Select(index => segmentIds[index]).ToArray();
        var canaryPositions = SelectProbeIndexes(sample.Length, BulkStatCanarySize);
        var canaryPositionSet = canaryPositions.ToHashSet();
        var remainingPositions = Enumerable.Range(0, sample.Length)
            .Where(position => !canaryPositionSet.Contains(position))
            .ToArray();
        var canarySample = canaryPositions.Select(position => sample[position]).ToArray();
        var remainingSample = remainingPositions.Select(position => sample[position]).ToArray();

        var qualificationTimer = Stopwatch.StartNew();
        var capacityTarget = Math.Min(
            Math.Max(1, connectionDemand),
            ApplicationConnectionLimit);

        // Wave 1: probe a small canary subset across up to 8 lanes per provider
        // so dead releases fail in ~0.5-1.1 s even on slow-430 backends, without
        // aborting pipelined sockets mid-batch.
        // Preserve the single-primary fast path's parallelism even when
        // there are no warm sockets to start with.
        var growCanary = canPromote && singleHealthy;
        var canaryLanes = growCanary
            ? QualificationCapacity(probeCandidates[0], Math.Min(capacityTarget, BulkStatCanaryLaneLimit))
            : BulkStatCanaryLaneLimit;
        var pendingCanaryProbes = probeCandidates
            .Select(provider => ProbeStatProviderWithRetryAsync(
                provider, canarySample, depth, provider.IsTripped,
                canaryLanes, cancellationToken, allowGrowth: growCanary))
            .ToList();
        var canaryProbes = new List<BulkStatProbe>(pendingCanaryProbes.Count);

        while (pendingCanaryProbes.Count > 0)
        {
            var completedTask = await Task.WhenAny(pendingCanaryProbes).ConfigureAwait(false);
            pendingCanaryProbes.Remove(completedTask);
            var completedProbe = await completedTask.ConfigureAwait(false);
            canaryProbes.Add(completedProbe);

            if (GetAggregateCoverage(
                    canaryProbes.Where(probe => probe.Success), canarySample.Length) == canarySample.Length)
            {
                await CollectCompletedTasksAsync(pendingCanaryProbes, canaryProbes).ConfigureAwait(false);
                break;
            }
        }

        // Do not cancel the second carrier while full admission still needs it.
        var requiredBackups = sampledFallback || singleHealthy ? 1 : 2;
        var backupCanaryByProvider = new Dictionary<MultiConnectionNntpClient, BulkStatProbe>();
        var canaryCoverage = GetAggregateCoverage(canaryProbes, canarySample.Length);
        if (canaryCoverage < canarySample.Length)
        {
            var backupCanaryProbes = await ProbeBackupCanaryGapsAsync(
                    candidates, canaryProbes, canarySample, depth, capacityTarget,
                    canaryCoverage == 0 ? requiredBackups : 1, cancellationToken)
                .ConfigureAwait(false);
            foreach (var backupProbe in backupCanaryProbes)
            {
                canaryProbes.Add(backupProbe);
                backupCanaryByProvider[backupProbe.Provider] = backupProbe;
            }
            canaryCoverage = GetAggregateCoverage(canaryProbes, canarySample.Length);
            if (canaryCoverage < canarySample.Length)
            {
                foreach (var probe in canaryProbes)
                    LogBulkStatProbe(probe, canarySample.Length);

                var canarySuccessful = canaryProbes.Where(x => x.Success).ToList();
                var canaryBestCoverage = canaryProbes.Count == 0 ? 0 : canaryProbes.Max(x => x.Found);
                var canaryPreferred = SelectPreferredStatProviders(canarySuccessful);
                var failedCanaryPlan = new BulkStatPlan(this, canaryProbes, canaryPreferred);
                Log.Information(
                    "health-stat plan sample={Sample} preferred={Preferred} " +
                    "bestProviderCoverage={BestCoverage}/{Sample} aggregateCoverage={AggregateCoverage}/{Sample} " +
                    "preferredCapacity={PreferredCapacity}/{CapacityTarget} " +
                    "qualificationMs={QualificationMs} endedEarly=False",
                    canarySample.Length,
                    canaryPreferred.Count == 0
                        ? "default-routing"
                        : string.Join(',', canaryPreferred.Select(x => x.Host)),
                    canaryBestCoverage, canarySample.Length, canaryCoverage, canarySample.Length,
                    canaryPreferred.Sum(provider => provider.MaxConnections), capacityTarget,
                    qualificationTimer.ElapsedMilliseconds);
                Log.Warning(
                    "health-stat fast-fail sample={Sample} reason=incomplete-aggregate-coverage " +
                    "bestProviderCoverage={BestCoverage} aggregateCoverage={AggregateCoverage} " +
                    "successfulProbes={SuccessfulProbes}",
                    canarySample.Length, canaryBestCoverage, canaryCoverage, canarySuccessful.Count);
                failedCanaryPlan.LogSummary();
                ThrowQualificationFailure(candidates, canaryProbes, canarySample, canaryCoverage);
            }
        }

        if (canPromote && (allowSingleProviderCanary || singleHealthy))
        {
            // Two complete backups can share the bulk pass immediately. Only
            // the actual canary IDs are verified here, even for full imports.
            var backups = ProvenBackups(canaryProbes, probeCandidates.Count).ToArray();
            if (singleHealthy || backups.Length >= requiredBackups)
            {
                var healthy = backups.Where(p => !RecentlyFaulted(p)).ToArray();
                var eligible = healthy.Length > 0 ? healthy : backups;
                var promoted = eligible.Length > 1
                    ? _statCoverage.FirstTryTier(eligible, p => p.Host).ToHashSet()
                    : eligible.ToHashSet();
                // Publish before the callback releases prep. Only move unmetered
                // backups ahead when every primary actually answered and missed.
                if (promoted.Count > 0 && cancellationToken.GetContext<PrepProviderHints>() is { } hints &&
                    candidates.Count(IsPrimaryStatProvider) == probeCandidates.Count)
                    hints.Preferred = promoted.Where(p => p.ByteLimit is null or <= 0).ToHashSet();
                onCanaryPassed?.Invoke();
                BulkStatPlan? canaryPlan = null;
                if (promoted.Count > 0 || !sampledFallback)
                    canaryPlan = new BulkStatPlan(this, canaryProbes,
                        promoted.Count > 0 ? promoted : SelectPreferredStatProviders(canaryProbes));
                foreach (var probe in canaryProbes) LogBulkStatProbe(probe, canarySample.Length);
                Log.Information(
                    "health-stat canary verified={Verified} promotedBackups={Providers} ms={ElapsedMs}",
                    canarySample.Length, string.Join(',', promoted.Select(p => p.Host)),
                    qualificationTimer.ElapsedMilliseconds);
                return new BulkStatQualification(canaryPlan,
                    canaryPositions.Select(i => sampleIndexes[i]).ToHashSet(), CanaryOnly: allowSingleProviderCanary);
            }
        }

        onCanaryPassed?.Invoke();

        // Wave 2: probe the remaining 120 articles on providers that had canary
        // coverage (or are still finishing Wave 1). Providers that cleanly
        // returned 0/8 skip Wave 2 unless a Wave 2 gap needs confirming.
        var wave1HasCompleteLiveProvider = canaryProbes.Any(probe =>
            probe.Success &&
            IsPrimaryStatProvider(probe.Provider) &&
            probe.Found == canarySample.Length &&
            probe.Provider.LiveConnections > 0);
        var probes = new List<BulkStatProbe>(probeCandidates.Count);
        var pendingProbes = new List<Task<BulkStatProbe>>(probeCandidates.Count);

        foreach (var canaryProbe in canaryProbes.Where(probe => IsPrimaryStatProvider(probe.Provider)))
        {
            if (ShouldSkipWave2Probe(canaryProbe, wave1HasCompleteLiveProvider))
            {
                probes.Add(ExpandCanaryProbe(canaryProbe, sample.Length, canaryPositions));
                continue;
            }

            pendingProbes.Add(RunWave2AfterCanaryAsync(
                canaryProbe, remainingSample, depth, capacityTarget, sample.Length,
                canaryPositions, remainingPositions, cancellationToken));
        }

        foreach (var pendingCanaryTask in pendingCanaryProbes)
        {
            pendingProbes.Add(ChainCanaryToWave2Async(
                pendingCanaryTask, remainingSample, depth, capacityTarget, sample.Length,
                canaryPositions, remainingPositions, wave1HasCompleteLiveProvider, cancellationToken));
        }

        var endedEarly = false;
        while (pendingProbes.Count > 0)
        {
            var completedTask = await Task.WhenAny(pendingProbes).ConfigureAwait(false);
            pendingProbes.Remove(completedTask);
            var completedProbe = await completedTask.ConfigureAwait(false);
            probes.Add(completedProbe);

            var hasCompletePrimary = GetAggregateCoverage(
                probes.Where(probe => probe.Success), sample.Length) == sample.Length;
            if (!hasCompletePrimary) continue;

            // Complete collective coverage cannot be beaten. Give similarly fast peers a
            // brief chance to join the plan before launching the bulk STAT workload.
            if (pendingProbes.Count > 0)
                await Task.Delay(BulkStatProbeJoinWindow, cancellationToken).ConfigureAwait(false);

            await CollectCompletedTasksAsync(pendingProbes, probes).ConfigureAwait(false);

            endedEarly = pendingProbes.Count > 0;
            break;
        }

        foreach (var backupCanary in backupCanaryByProvider.Values)
            probes.Add(ExpandCanaryProbe(backupCanary, sample.Length, canaryPositions));

        var aggregateCoverage = GetAggregateCoverage(probes, sample.Length);
        var backupRescuedWave1 = backupCanaryByProvider.Count > 0;
        if (aggregateCoverage < sample.Length && !backupRescuedWave1)
        {
            // Primaries covered Wave 1, so check any primary that skipped Wave 2
            // (after 0/8 in Wave 1) on only the uncovered positions before using
            // BackupOnly or failing.
            await ProbeSkippedPrimariesForGapsAsync(
                    probes, sample, canarySample.Length, depth, cancellationToken)
                .ConfigureAwait(false);
            aggregateCoverage = GetAggregateCoverage(probes, sample.Length);
        }

        foreach (var probe in probes)
        {
            if (backupRescuedWave1 && !IsPrimaryStatProvider(probe.Provider))
                continue;
            LogBulkStatProbe(probe, sample.Length);
        }

        var successful = probes.Where(x => x.Success).ToList();

        // Every sampled article must exist somewhere, but no single provider
        // needs to retain the whole release. This is the same collective
        // coverage model used by the full health pass.
        if (aggregateCoverage < sample.Length)
        {
            // Try backups that already found canary articles first. If they
            // leave holes, every other backup still gets those exact positions.
            var tiers = candidates.Where(provider => provider.ProviderType == ProviderType.BackupOnly)
                .GroupBy(provider => backupCanaryByProvider.TryGetValue(provider, out var prior) && prior.Found > 0)
                .OrderByDescending(group => group.Key);
            foreach (var tier in tiers)
            {
                var uncoveredPositions = GetUncoveredPositions(probes, sample.Length);
                var backupGapSample = uncoveredPositions.Select(position => sample[position]).ToArray();
                var backupProbes = await Task.WhenAll(tier.Select(provider =>
                        ProbeBackupStatProviderAsync(provider, backupGapSample, depth, capacityTarget,
                            backupCanaryByProvider.GetValueOrDefault(provider), cancellationToken)))
                    .ConfigureAwait(false);
                foreach (var backupProbe in backupProbes)
                {
                    var existingIndex = probes.FindIndex(p => p.Provider == backupProbe.Provider);
                    var mergedBackup = existingIndex >= 0
                        ? MergePositionProbe(probes[existingIndex], backupProbe, uncoveredPositions)
                        : ExpandPositionProbe(backupProbe, sample.Length, uncoveredPositions);
                    if (existingIndex >= 0) probes[existingIndex] = mergedBackup;
                    else probes.Add(mergedBackup);
                    LogBulkStatProbe(mergedBackup, sample.Length);
                }
                aggregateCoverage = GetAggregateCoverage(probes, sample.Length);
                if (aggregateCoverage == sample.Length) break;
            }
            if (aggregateCoverage < sample.Length && backupRescuedWave1)
            {
                // Backup also missed some Wave 2 positions; confirm those specific
                // gaps on any 0/8 primary that skipped Wave 2 before failing.
                await ProbeSkippedPrimariesForGapsAsync(
                        probes, sample, canarySample.Length, depth, cancellationToken)
                    .ConfigureAwait(false);
                aggregateCoverage = GetAggregateCoverage(probes, sample.Length);
            }
            successful = probes.Where(x => x.Success).ToList();
        }

        var bestCoverage = probes.Count == 0 ? 0 : probes.Max(x => x.Found);
        var preferred = ProvenBackups(probes, probeCandidates.Count).ToHashSet();
        if (preferred.Count == 0) preferred = SelectPreferredStatProviders(successful);
        var plan = new BulkStatPlan(this, probes, preferred);
        plan.ObserveLateProbes(pendingProbes, sample.Length, cancellationToken);

        Log.Information(
            "health-stat plan sample={Sample} preferred={Preferred} " +
            "bestProviderCoverage={BestCoverage}/{Sample} aggregateCoverage={AggregateCoverage}/{Sample} " +
            "preferredCapacity={PreferredCapacity}/{CapacityTarget} " +
            "qualificationMs={QualificationMs} endedEarly={EndedEarly}",
            sample.Length,
            preferred.Count == 0 ? "default-routing" : string.Join(',', preferred.Select(x => x.Host)),
            bestCoverage, sample.Length, aggregateCoverage, sample.Length,
            preferred.Sum(provider => provider.MaxConnections), capacityTarget,
            qualificationTimer.ElapsedMilliseconds, endedEarly);

        if (aggregateCoverage < sample.Length)
        {
            Log.Warning(
                "health-stat fast-fail sample={Sample} reason=incomplete-aggregate-coverage " +
                "bestProviderCoverage={BestCoverage} aggregateCoverage={AggregateCoverage} " +
                "successfulProbes={SuccessfulProbes}",
                sample.Length, bestCoverage, aggregateCoverage, successful.Count);
            plan.LogSummary();
            ThrowQualificationFailure(candidates, probes, sample, aggregateCoverage);
        }

        var verified = new HashSet<int>();
        for (var sampleIndex = 0; sampleIndex < sampleIndexes.Count; sampleIndex++)
        {
            if (probes.Any(probe => sampleIndex < probe.Exists.Length && probe.Exists[sampleIndex]))
                verified.Add(sampleIndexes[sampleIndex]);
        }

        return new BulkStatQualification(plan, verified);
    }

    private async Task<BulkStatProbe[]> ProbeBackupCanaryGapsAsync(
        IReadOnlyList<MultiConnectionNntpClient> candidates,
        IReadOnlyList<BulkStatProbe> primaryProbes,
        string[] sample,
        int depth,
        int capacityTarget,
        int requiredBackups,
        CancellationToken cancellationToken)
    {
        var backups = candidates.Where(p => p.ProviderType == ProviderType.BackupOnly).ToArray();
        if (backups.Length == 0) return [];

        var gaps = GetUncoveredPositions(primaryProbes, sample.Length);
        // A slow provider can serialize negative STAT replies. Ask every backup
        // about the same gap first, so one unanimous miss can end qualification
        // without waiting for the rest of the batch. Silence is never a miss.
        var started = Stopwatch.GetTimestamp();
        var position = gaps[0];
        var remaining = gaps[1..];
        var rest = remaining.Select(i => sample[i]).ToArray();
        var race = !IsBackgroundHealthCheck && backups.Length > 1;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var firstHit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outstanding = backups.Length;
        var winners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<BulkStatProbe?> ProbeAsync(MultiConnectionNntpClient provider)
        {
            try
            {
                BulkStatProbe head;
                try
                {
                    head = await ProbeBackupStatProviderAsync(provider, [sample[position]], depth,
                        capacityTarget, null, stop.Token, race).ConfigureAwait(false);
                    if (head.Found > 0) firstHit.TrySetResult(true);
                }
                finally
                {
                    if (Interlocked.Decrement(ref outstanding) == 0) firstHit.TrySetResult(false);
                }

                var result = ExpandPositionProbe(head, sample.Length, [position]);
                if (remaining.Length > 0 && await firstHit.Task.ConfigureAwait(false))
                {
                    var tail = await ProbeBackupStatProviderAsync(provider, rest, depth,
                        capacityTarget, result, stop.Token, race).ConfigureAwait(false);
                    result = MergePositionProbe(result, tail, remaining);
                }

                // A complete, trusted result is sufficient evidence. Give a
                // second carrier time to join, then drain any redundant probes.
                if (race && result.Success && result.Found == gaps.Length &&
                    !provider.IsTripped && !_statTrust.IsStatUntrusted(provider.Host))
                {
                    lock (winners)
                    {
                        if (winners.Add(provider.Host))
                        {
                            if (winners.Count == 1 && requiredBackups == 1) stop.CancelAfter(BackupPeerJoinWindow);
                            else if (winners.Count == 2) stop.CancelAfter(BulkStatProbeJoinWindow);
                        }
                    }
                }
                return result;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        var results = await Task.WhenAll(backups.Select(ProbeAsync)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var completed = results.OfType<BulkStatProbe>().ToArray();
        if (gaps.Length == 1) return completed;

        if (completed.All(probe => probe.Found == 0))
        {
            // The first gap is still uncovered after the bounded retry. Project
            // just that position so an unavailable provider stays unverifiable
            // and unrequested articles never count as misses.
            foreach (var probe in primaryProbes) LogBulkStatProbe(probe, sample.Length);
            foreach (var probe in completed) LogBulkStatProbe(probe, 1);
            var allProbes = primaryProbes.Concat(completed).ToArray();
            var answers = allProbes.Select(probe => probe with
            {
                Answered = [probe.Answered[position]],
                Exists = [probe.Exists[position]],
            }).ToArray();
            Log.Information(
                "health-stat backup gap unresolved position={Position} gaps={Gaps} backupMs={BackupMs}",
                position, gaps.Length, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            new BulkStatPlan(this, allProbes, SelectPreferredStatProviders(
                allProbes.Where(probe => probe.Success).ToList())).LogSummary();
            ThrowQualificationFailure(candidates, answers, [sample[position]], 0);
        }

        return completed;
    }

    private async Task ProbeSkippedPrimariesForGapsAsync(
        List<BulkStatProbe> probes,
        IReadOnlyList<string> sample,
        int canarySampleLength,
        int depth,
        CancellationToken cancellationToken)
    {
        var uncoveredPositions = GetUncoveredPositions(probes, sample.Count);
        if (uncoveredPositions.Length == 0) return;

        var gapSample = uncoveredPositions.Select(position => sample[position]).ToArray();
        var skippedPrimaries = probes
            .Where(probe => IsPrimaryStatProvider(probe.Provider) &&
                            probe.Success &&
                            probe.Received == canarySampleLength &&
                            uncoveredPositions.Any(position => !probe.Answered[position]))
            .ToList();
        if (skippedPrimaries.Count == 0) return;

        var gapProbes = await Task.WhenAll(skippedPrimaries.Select(probe =>
                ProbeStatProviderWithRetryAsync(
                    probe.Provider, gapSample, depth, probe.Provider.IsTripped,
                    BulkStatCanaryLaneLimit, cancellationToken)))
            .ConfigureAwait(false);
        for (var i = 0; i < skippedPrimaries.Count; i++)
        {
            var merged = MergePositionProbe(
                skippedPrimaries[i], gapProbes[i], uncoveredPositions);
            var replaceIndex = probes.IndexOf(skippedPrimaries[i]);
            if (replaceIndex >= 0) probes[replaceIndex] = merged;
        }
    }

    private static async Task CollectCompletedTasksAsync(
        List<Task<BulkStatProbe>> pendingTasks,
        List<BulkStatProbe> destination)
    {
        var completed = pendingTasks.Where(x => x.IsCompleted).ToList();
        foreach (var task in completed)
        {
            pendingTasks.Remove(task);
            destination.Add(await task.ConfigureAwait(false));
        }
    }

    private static bool ShouldSkipWave2Probe(
        BulkStatProbe canaryProbe,
        bool wave1HasCompleteLiveProvider) =>
        (canaryProbe.Success && canaryProbe.Found == 0) ||
        (canaryProbe.Provider.LiveConnections == 0 && wave1HasCompleteLiveProvider);

    private async Task<BulkStatProbe> RunWave2AfterCanaryAsync(
        BulkStatProbe canaryProbe,
        IReadOnlyList<string> remainingSample,
        int depth,
        int capacityTarget,
        int fullSampleLength,
        IReadOnlyList<int> canaryPositions,
        IReadOnlyList<int> remainingPositions,
        CancellationToken cancellationToken)
    {
        var provider = canaryProbe.Provider;
        var slow = canaryProbe is { Success: true, Found: > 0, ElapsedMs: >= SlowStatCanaryMs };
        var probeLimit = SampledQueueHealth.Value > 0 ? HealthLaneGrowthHeadroom : SlowStatProbeLaneLimit;
        var lanes = slow
            ? QualificationCapacity(provider, Math.Min(capacityTarget, probeLimit))
            : Math.Min(BulkStatProbeLaneLimit, Math.Max(1, provider.IdleConnections));
        if (slow)
            Log.Information(
                "health-stat adaptive probe provider={Provider} canaryMs={CanaryMs} targetLanes={Lanes} idle={Idle}",
                provider.Host, canaryProbe.ElapsedMs, lanes, provider.IdleConnections);
        var remainingProbe = await ProbeStatProviderWithRetryAsync(
                provider, remainingSample, depth, provider.IsTripped, lanes, cancellationToken,
                allowGrowth: slow)
            .ConfigureAwait(false);
        return MergeCanaryAndRemainingProbes(
            canaryProbe, remainingProbe, fullSampleLength, canaryPositions, remainingPositions);
    }

    private async Task<BulkStatProbe> ChainCanaryToWave2Async(
        Task<BulkStatProbe> canaryTask,
        IReadOnlyList<string> remainingSample,
        int depth,
        int capacityTarget,
        int fullSampleLength,
        IReadOnlyList<int> canaryPositions,
        IReadOnlyList<int> remainingPositions,
        bool wave1HasCompleteLiveProvider,
        CancellationToken cancellationToken)
    {
        var canaryProbe = await canaryTask.ConfigureAwait(false);
        if (!canaryProbe.Success || ShouldSkipWave2Probe(canaryProbe, wave1HasCompleteLiveProvider))
            return ExpandCanaryProbe(canaryProbe, fullSampleLength, canaryPositions);

        return await RunWave2AfterCanaryAsync(
                canaryProbe, remainingSample, depth, capacityTarget, fullSampleLength,
                canaryPositions, remainingPositions, cancellationToken)
            .ConfigureAwait(false);
    }

    private static BulkStatProbe ExpandCanaryProbe(
        BulkStatProbe canaryProbe,
        int fullSampleLength,
        IReadOnlyList<int> canaryPositions) =>
        ExpandPositionProbe(canaryProbe, fullSampleLength, canaryPositions);

    private static BulkStatProbe ExpandPositionProbe(
        BulkStatProbe partialProbe,
        int fullSampleLength,
        IReadOnlyList<int> positions)
    {
        var exists = new bool[fullSampleLength];
        var answered = new bool[fullSampleLength];
        for (var i = 0; i < positions.Count && i < partialProbe.Answered.Length; i++)
        {
            exists[positions[i]] = partialProbe.Exists[i];
            answered[positions[i]] = partialProbe.Answered[i];
        }

        return partialProbe with
        {
            Exists = exists,
            Answered = answered,
        };
    }

    private static BulkStatProbe MergeCanaryAndRemainingProbes(
        BulkStatProbe canaryProbe,
        BulkStatProbe remainingProbe,
        int fullSampleLength,
        IReadOnlyList<int> canaryPositions,
        IReadOnlyList<int> remainingPositions)
    {
        var expandedCanary = ExpandCanaryProbe(canaryProbe, fullSampleLength, canaryPositions);
        return MergePositionProbe(expandedCanary, remainingProbe, remainingPositions);
    }

    private static BulkStatProbe MergePositionProbe(
        BulkStatProbe baseProbe,
        BulkStatProbe overlayProbe,
        IReadOnlyList<int> overlayPositions)
    {
        var exists = (bool[])baseProbe.Exists.Clone();
        var answered = (bool[])baseProbe.Answered.Clone();
        for (var i = 0; i < overlayPositions.Count && i < overlayProbe.Answered.Length; i++)
        {
            var target = overlayPositions[i];
            if (target >= answered.Length) continue;
            if (overlayProbe.Answered[i])
            {
                answered[target] = true;
                exists[target] = overlayProbe.Exists[i];
            }
        }

        var received = answered.Count(a => a);
        var found = exists.Count(e => e);
        var missing = received - found;
        var firstResponseMs = baseProbe.FirstResponseMs >= 0
            ? baseProbe.FirstResponseMs
            : overlayProbe.FirstResponseMs;
        var success = baseProbe.Success && overlayProbe.Success;
        var status = overlayProbe.Success
            ? (baseProbe.Success ? overlayProbe.Status : $"{baseProbe.Status}+{overlayProbe.Status}")
            : (baseProbe.Success ? overlayProbe.Status : $"{baseProbe.Status}+{overlayProbe.Status}");

        return baseProbe with
        {
            Exists = exists,
            Answered = answered,
            Received = received,
            Found = found,
            Missing = missing,
            ElapsedMs = baseProbe.ElapsedMs + overlayProbe.ElapsedMs,
            FirstResponseMs = firstResponseMs,
            MaxResponseGapMs = Math.Max(baseProbe.MaxResponseGapMs, overlayProbe.MaxResponseGapMs),
            LaneMs = baseProbe.LaneMs + overlayProbe.LaneMs,
            Lanes = Math.Max(baseProbe.Lanes, overlayProbe.Lanes),
            Success = success,
            Status = status,
        };
    }

    private static int[] GetUncoveredPositions(
        IEnumerable<BulkStatProbe> probes,
        int sampleSize)
    {
        var covered = new bool[sampleSize];
        foreach (var probe in probes)
        for (var index = 0; index < Math.Min(sampleSize, probe.Exists.Length); index++)
            covered[index] |= probe.Exists[index];

        var uncovered = new List<int>();
        for (var index = 0; index < sampleSize; index++)
        {
            if (!covered[index])
                uncovered.Add(index);
        }

        return uncovered.ToArray();
    }

    private static bool HasConfirmedGlobalMiss(
        IReadOnlyList<MultiConnectionNntpClient> candidates,
        IReadOnlyList<BulkStatProbe> probes,
        int sampleSize)
    {
        if (candidates.Count == 0 || sampleSize == 0) return false;
        var probeByProvider = new Dictionary<MultiConnectionNntpClient, BulkStatProbe>(probes.Count);
        foreach (var probe in probes)
            probeByProvider[probe.Provider] = probe;

        for (var index = 0; index < sampleSize; index++)
        {
            var confirmedMissingEverywhere = true;
            foreach (var candidate in candidates)
            {
                if (!probeByProvider.TryGetValue(candidate, out var probe) ||
                    index >= probe.Answered.Length ||
                    !probe.Answered[index] ||
                    probe.Exists[index])
                {
                    confirmedMissingEverywhere = false;
                    break;
                }
            }

            if (confirmedMissingEverywhere)
                return true;
        }

        return false;
    }

    private static void ThrowQualificationFailure(
        IReadOnlyList<MultiConnectionNntpClient> candidates,
        IReadOnlyList<BulkStatProbe> probes,
        IReadOnlyList<string> sample,
        int aggregateCoverage)
    {
        if (HasConfirmedGlobalMiss(candidates, probes, sample.Count))
            throw new UsenetHealthQualificationException(sample.Count, aggregateCoverage);

        var probeByProvider = new Dictionary<MultiConnectionNntpClient, BulkStatProbe>(probes.Count);
        foreach (var probe in probes)
            probeByProvider[probe.Provider] = probe;

        var unresolved = new List<string>();
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < sample.Count; index++)
        {
            if (probes.Any(probe => index < probe.Exists.Length && probe.Exists[index]))
                continue;

            unresolved.Add(sample[index]);
            foreach (var candidate in candidates)
            {
                if (!probeByProvider.TryGetValue(candidate, out var probe) ||
                    index >= probe.Answered.Length ||
                    !probe.Answered[index])
                {
                    unavailable.Add(candidate.Host);
                }
            }
        }

        if (unavailable.Count > 0)
            throw new UsenetArticleUnverifiableException(unresolved.ToArray(), unavailable.ToArray());

        throw new UsenetHealthQualificationException(sample.Count, aggregateCoverage);
    }

    private static int GetAggregateCoverage(
        IEnumerable<BulkStatProbe> probes,
        int sampleSize)
    {
        var covered = new bool[sampleSize];
        foreach (var probe in probes)
        for (var index = 0; index < Math.Min(sampleSize, probe.Exists.Length); index++)
            covered[index] |= probe.Exists[index];
        return covered.Count(exists => exists);
    }

    // Count available sockets plus spare standard capacity. Never reclaim
    // playback connections or grow a pool while foreground reads are waiting.
    private int QualificationCapacity(MultiConnectionNntpClient provider, int limit)
    {
        var spare = Math.Max(0, ApplicationConnectionLimit -
            (ConnectionBudget?.ReservedConnections ?? TotalLiveConnections));
        if (provider.ProviderType != ProviderType.BackupOnly)
        {
            // Qualification precedes the bulk pass's recovery reservation.
            // Keep space for a backup if later sample positions are missing.
            var reserve = providers.Where(p => p.ProviderType == ProviderType.BackupOnly &&
                    !p.IsTripped && !IsOverLimit(p))
                .Sum(p => (long)p.MaxConnections);
            spare = Math.Max(0, spare - (int)Math.Min(reserve, HealthRecoveryConnectionReserve));
            if (ConnectionBudget is { } budget)
                spare = Math.Min(spare, budget.AvailableStandardCapacity);
        }
        if (ConnectionBudget is { PlaybackCreationWaiters: > 0 } || provider.PendingAcquisitions > 0)
            spare = 0;
        var available = Math.Min(provider.AvailableConnections,
            provider.LowPriorityConnectionLimit - provider.ActiveConnections);
        return Math.Max(1, Math.Min(limit, Math.Min(available, provider.IdleConnections + spare)));
    }

    private Task<BulkStatProbe> ProbeBackupStatProviderAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int fallbackDepth,
        int capacityTarget,
        BulkStatProbe? prior,
        CancellationToken cancellationToken,
        bool racingCanary = false)
    {
        var spread = segmentIds.Count > BulkStatCanarySize || prior is { ElapsedMs: >= SlowStatCanaryMs };
        var lanes = SampledQueueHealth.Value > 0 && prior is { Found: > 0 }
            ? QualificationCapacity(provider, Math.Min(capacityTarget, BulkStatCanaryLaneLimit))
            : spread
                ? QualificationCapacity(provider, Math.Min(capacityTarget, HealthRecoveryConnectionReserve))
                : 1;
        return ProbeStatProviderOnceAsync(provider, segmentIds, fallbackDepth, provider.IsTripped,
            lanes, cancellationToken, allowGrowth: true, racingCanary: racingCanary);
    }

    private async Task<BulkStatProbe> ProbeBackupLaneAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int fallbackDepth,
        CancellationToken cancellationToken,
        bool racingCanary)
    {
        // Admission uses the pool's ordinary low-priority limits and leaves
        // authenticated sockets available for the ensuing sample and playback.
        using var lease = racingCanary || SampledQueueHealth.Value > 0
            ? null
            : await _backupRecovery.EnterAsync(provider, cancellationToken).ConfigureAwait(false);
        var first = await ProbeStatProviderLaneAsync(
                provider, segmentIds, fallbackDepth, provider.IsTripped,
                cancellationToken)
            .ConfigureAwait(false);
        if (first.Success)
            return first;

        // BackupOnly is the final bounded rescue check before failing the
        // release. Rotate one incomplete socket and retry once.
        Log.Debug(
            "health-stat backup probe retry provider={Provider} reason={Reason} received={Received}",
            provider.Host, first.Status, first.Received);
        var retry = await ProbeStatProviderLaneAsync(
                provider, segmentIds, fallbackDepth, provider.IsTripped,
                cancellationToken)
            .ConfigureAwait(false);
        return MergeRetryProbe(first, retry);
    }

    private async Task<BulkStatProbe> ProbeStatProviderWithRetryAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int fallbackDepth,
        bool recoveryProbe,
        int laneLimit,
        CancellationToken cancellationToken,
        bool allowGrowth = false)
    {
        var hadEstablishedIdleConnection = provider.IdleConnections > 0;
        var first = await ProbeStatProviderOnceAsync(
                provider, segmentIds, fallbackDepth, recoveryProbe, laneLimit, cancellationToken, allowGrowth)
            .ConfigureAwait(false);
        if (first.Success || !hadEstablishedIdleConnection)
            return first;

        // Qualification uses a bounded socket count per provider. A failed or
        // incomplete batch gets one fresh-socket retry; cold providers do not
        // get a second acquisition wait.
        Log.Debug(
            "health-stat probe retry provider={Provider} reason={Reason} received={Received}",
            provider.Host, first.Status, first.Received);
        var retry = await ProbeStatProviderOnceAsync(
                provider, segmentIds, fallbackDepth, recoveryProbe, laneLimit, cancellationToken, allowGrowth)
            .ConfigureAwait(false);
        return MergeRetryProbe(first, retry);
    }

    private static BulkStatProbe MergeRetryProbe(BulkStatProbe first, BulkStatProbe retry)
    {
        if (retry.Success)
        {
            return retry with
            {
                Status = "ok-after-fresh-socket-retry",
            };
        }

        if (first.Received == 0)
        {
            return retry with
            {
                Status = $"{retry.Status}-after-fresh-socket-retry",
            };
        }

        var exists = (bool[])retry.Exists.Clone();
        var answered = (bool[])retry.Answered.Clone();
        for (var i = 0; i < answered.Length && i < first.Answered.Length; i++)
        {
            if (!answered[i] && first.Answered[i])
            {
                answered[i] = true;
                exists[i] = first.Exists[i];
            }
        }

        var received = answered.Count(a => a);
        var found = exists.Count(e => e);
        var allAnswered = answered.Length > 0 && received == answered.Length;
        return retry with
        {
            Exists = exists,
            Answered = answered,
            Received = received,
            Found = found,
            Missing = received - found,
            Success = allAnswered,
            Status = allAnswered
                ? "ok-after-fresh-socket-retry"
                : $"{retry.Status}-after-fresh-socket-retry",
        };
    }

    private async Task<BulkStatProbe> ProbeStatProviderOnceAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int fallbackDepth,
        bool recoveryProbe,
        int laneLimit,
        CancellationToken cancellationToken,
        bool allowGrowth = false,
        bool racingCanary = false)
    {
        Task<BulkStatProbe> ProbeLaneAsync(IReadOnlyList<string> ids) =>
            provider.ProviderType == ProviderType.BackupOnly
                ? ProbeBackupLaneAsync(provider, ids, fallbackDepth, cancellationToken, racingCanary)
                : ProbeStatProviderLaneAsync(provider, ids, fallbackDepth, recoveryProbe, cancellationToken);

        var laneCount = recoveryProbe ? 1 : Math.Min(laneLimit, segmentIds.Count);
        if (!allowGrowth) laneCount = Math.Min(laneCount, Math.Max(1, provider.IdleConnections));
        if (laneCount <= 1)
            return await ProbeLaneAsync(segmentIds).ConfigureAwait(false);

        var stopwatch = Stopwatch.StartNew();
        var laneIndexes = Enumerable.Range(0, laneCount)
            .Select(lane => Enumerable.Range(0, segmentIds.Count)
                .Where(index => index % laneCount == lane)
                .ToArray())
            .ToArray();
        var lanes = await Task.WhenAll(laneIndexes.Select(indexes =>
                ProbeLaneAsync(indexes.Select(index => segmentIds[index]).ToArray())))
            .ConfigureAwait(false);
        var exists = new bool[segmentIds.Count];
        var answered = new bool[segmentIds.Count];
        for (var laneIndex = 0; laneIndex < lanes.Length; laneIndex++)
        {
            var lane = lanes[laneIndex];
            var indexes = laneIndexes[laneIndex];
            for (var resultIndex = 0; resultIndex < lane.Received; resultIndex++)
            {
                exists[indexes[resultIndex]] = lane.Exists[resultIndex];
                answered[indexes[resultIndex]] = lane.Answered[resultIndex];
            }
        }

        var success = lanes.All(lane => lane.Success);
        var firstResponseMs = lanes
            .Where(lane => lane.FirstResponseMs >= 0)
            .Select(lane => lane.FirstResponseMs)
            .DefaultIfEmpty(-1)
            .Min();
        return new BulkStatProbe(
            provider,
            exists,
            answered,
            lanes.Sum(lane => lane.Received),
            lanes.Sum(lane => lane.Found),
            lanes.Sum(lane => lane.Missing),
            stopwatch.ElapsedMilliseconds,
            firstResponseMs,
            lanes.Max(lane => lane.MaxResponseGapMs),
            lanes.Sum(lane => lane.LaneMs),
            lanes.Length,
            success,
            success
                ? $"ok-{laneCount}-lanes"
                : $"{string.Join(',', lanes.Select(lane => lane.Status))}-{laneCount}-lanes");
    }

    private async Task<BulkStatProbe> ProbeStatProviderLaneAsync(
        MultiConnectionNntpClient provider,
        IReadOnlyList<string> segmentIds,
        int fallbackDepth,
        bool recoveryProbe,
        CancellationToken cancellationToken)
    {
        var exists = new bool[segmentIds.Count];
        var answered = new bool[segmentIds.Count];
        var received = 0;
        var found = 0;
        var stopwatch = Stopwatch.StartNew();
        var firstResponseMs = -1L;
        var previousResponseMs = -1L;
        var maxResponseGapMs = 0L;
        using var probeCts =
            ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.SetContext(new ProviderAttemptContext(
            AcquisitionTimeout: BulkProbeTimeout,
            CommandTimeout: DefaultProviderOperationTimeout,
            ResponseInactivityTimeout: BulkProbeTimeout,
            CommandTimeoutPerResponse: PipelinedStatCommandTimeoutPerResponse));
        try
        {
            var providerDepth = ResolveHealthDepth(provider, fallbackDepth);
            var results = recoveryProbe
                ? provider.StatsPipelinedRecoveryProbeAsync(segmentIds, providerDepth, probeCts.Token)
                : provider.StatsPipelinedAsync(segmentIds, providerDepth, probeCts.Token);
            await foreach (var result in results
                               .WithCancellation(probeCts.Token).ConfigureAwait(false))
            {
                if (received >= segmentIds.Count ||
                    !string.Equals(result.SegmentId, segmentIds[received], StringComparison.Ordinal))
                    throw new InvalidDataException(
                        $"Provider {provider.Host} returned an invalid pipelined STAT probe response.");

                exists[received] = result.Exists;
                answered[received] = true;
                if (result.Exists) found++;
                var responseMs = stopwatch.ElapsedMilliseconds;
                if (firstResponseMs < 0) firstResponseMs = responseMs;
                if (previousResponseMs >= 0)
                    maxResponseGapMs = Math.Max(
                        maxResponseGapMs, responseMs - previousResponseMs);
                previousResponseMs = responseMs;
                received++;
            }

            if (found > 0)
            {
                var foundIds = new List<string>(found);
                for (var idx = 0; idx < received; idx++)
                {
                    if (exists[idx]) foundIds.Add(segmentIds[idx]);
                }
                _statTrust.RecordStatFoundBatch(provider.Host, foundIds);
            }

            if (received != segmentIds.Count)
                throw new IOException(
                    $"Provider {provider.Host} ended a STAT probe after {received} of {segmentIds.Count} responses.");
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            return new BulkStatProbe(provider, exists, answered, received, found,
                segmentIds.Count - found, elapsedMs, firstResponseMs, maxResponseGapMs,
                elapsedMs, 1, true, "ok");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            return new BulkStatProbe(provider, exists, answered, received, found,
                received - found, elapsedMs, firstResponseMs, maxResponseGapMs,
                elapsedMs, 1, false, "timeout");
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Debug(e, "Bulk STAT provider probe failed for {Provider}.", provider.Host);
            var elapsedMs = stopwatch.ElapsedMilliseconds;
            return new BulkStatProbe(provider, exists, answered, received, found,
                received - found, elapsedMs, firstResponseMs, maxResponseGapMs,
                elapsedMs, 1, false, "failed");
        }
    }

    private static void LogBulkStatProbe(BulkStatProbe probe, int sampleSize)
    {
        var rate = (int)Math.Round(probe.Rate);
        Log.Information(
            "health-stat probe provider={Provider} sample={Sample} found={Found} missing={Missing} " +
            "received={Received} lanes={Lanes} ms={ElapsedMs} firstResponseMs={FirstResponseMs} " +
            "maxResponseGapMs={MaxResponseGapMs} rate={StatRate}stat/s status={Status}",
            probe.Provider.Host, sampleSize, probe.Found, probe.Missing, probe.Received,
            probe.Lanes, probe.ElapsedMs, probe.FirstResponseMs, probe.MaxResponseGapMs,
            rate, probe.Status);
    }

    private static List<int> SelectProbeIndexes(int count, int targetCount)
    {
        var selected = Math.Min(count, targetCount);
        if (selected <= 1) return [0];
        return Enumerable.Range(0, selected)
            .Select(index => (int)((long)index * (count - 1) / (selected - 1)))
            .Distinct()
            .ToList();
    }

    public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0) yield break;

        for (var offset = 0; offset < segmentIds.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var selection = await ReservePipelinedStatProvidersAsync(cancellationToken)
                .ConfigureAwait(false);
            var orderedProviders = selection.Providers;
            var primary = orderedProviders.Count > 0 ? orderedProviders[0] : null;
            if (primary == null) throw new InvalidOperationException("There are no usenet providers configured.");

            var effectiveDepth = ResolveHealthDepth(primary, depth);
            var chunkSize = ResolvePipelinedChunkSize(effectiveDepth);
            var chunk = Slice(segmentIds, offset, chunkSize);
            var plan = BulkStatPlanContext.Value;
            if (plan is not null && !ReferenceEquals(plan.Owner, this)) plan = null;
            var collector = VerdictCollectorContext.Value;
            if (collector is not null && !ReferenceEquals(collector.Owner, this)) collector = null;
            var results = await ResolvePipelinedStatBatchAsync(
                chunk, orderedProviders, selection.TakeReservation(), depth,
                plan, collector, cancellationToken).ConfigureAwait(false);
            foreach (var result in results)
                yield return result;

            offset += chunk.Count;
        }
    }

    private async Task<IReadOnlyList<PipelinedStatResult>> ResolvePipelinedStatBatchAsync(
        IReadOnlyList<string> segmentIds,
        IReadOnlyList<MultiConnectionNntpClient> orderedProviders,
        PipelinedStatProviderReservation? initialReservation,
        int fallbackDepth,
        BulkStatPlan? plan,
        StatVerdictCollector? collector,
        CancellationToken cancellationToken)
    {
        var resolved = new PipelinedStatResult?[segmentIds.Count];
        var state = await RunPipelinedStatProviderPassAsync(
            segmentIds, orderedProviders, initialReservation, fallbackDepth, plan, collector, resolved,
            Enumerable.Range(0, segmentIds.Count).ToList(),
            cancellationToken).ConfigureAwait(false);

        // A pass with partial evidence (at least one provider completed an
        // attempt) never aborts the batch: whatever is unanswered materializes
        // as indeterminate and resolves through the operation-wide coordinated
        // recovery pass. The in-place retry below exists for a total outage —
        // no provider completed anything — where a bounded retry beats
        // crawling the whole workload against dead providers.
        if (state.Pending.Count > 0 && state.LastAttemptFailed && !state.AnyCompletedAttempt)
        {
            // Recovery is gated globally so that many simultaneously failing
            // lanes cannot multiply into a provider-wide retry and connection
            // storm.
            var recoveryAdmitted = await _statRecoveryGate
                .WaitAsync(StatRecoveryAdmissionTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!recoveryAdmitted)
                throw BuildUnverifiableBatchException(segmentIds, orderedProviders, state);

            try
            {
                Log.Warning(
                    "Pipelined STAT batch exhausted every provider; retrying {Count} " +
                    "unresolved segments in a coordinated recovery pass.",
                    state.Pending.Count);
                state = await RunPipelinedStatProviderPassAsync(
                    segmentIds, orderedProviders, initialReservation: null,
                    fallbackDepth, plan, collector, resolved,
                    state.Pending, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _statRecoveryGate.Release();
            }

            if (state.Pending.Count > 0 && state.LastAttemptFailed && !state.AnyCompletedAttempt)
                throw BuildUnverifiableBatchException(segmentIds, orderedProviders, state);
        }

        for (var i = 0; i < resolved.Length; i++)
        {
            var result = resolved[i];
            if (result is { Exists: true })
            {
                collector?.RecordFound(result.SegmentId);
                continue;
            }

            // Nobody found the segment. It is confirmed missing only when every
            // provider in the operation's eligible snapshot answered "missing";
            // any silent provider (quarantined, timed out, gate-busy backup)
            // makes the verdict indeterminate. With no collector in scope there
            // is no snapshot to judge against, so legacy semantics apply.
            var indeterminate = collector is not null &&
                                !collector.HasFullCoverage(segmentIds[i]);
            resolved[i] = new PipelinedStatResult
            {
                SegmentId = segmentIds[i],
                Exists = false,
                Indeterminate = indeterminate,
            };
        }

        return resolved!;
    }

    private static UsenetArticleUnverifiableException BuildUnverifiableBatchException(
        IReadOnlyList<string> segmentIds,
        IReadOnlyList<MultiConnectionNntpClient> orderedProviders,
        PipelinedStatPassState state)
    {
        // Both the primary walk and the gated recovery pass ended in provider
        // errors. Abort loudly, but classify it as provider unavailability:
        // nothing here is evidence that any article is missing.
        return new UsenetArticleUnverifiableException(
            state.Pending.Select(index => segmentIds[index]).ToArray(),
            orderedProviders.Select(provider => provider.Host).Distinct().ToArray(),
            state.LastException?.SourceException);
    }

    /// <summary>
    /// Operation-wide coordinated recovery: runs once after the bulk lanes
    /// drain, under a single bounded budget, and consults exactly the providers
    /// whose silence left segments indeterminate — quarantined providers,
    /// tripped providers (via a breaker recovery probe), and BackupOnly
    /// providers through the recovery gate. A provider that answers is
    /// re-admitted to the plan. Segments answered "missing" by every eligible
    /// provider become confirmed missing; anything else is unverifiable.
    /// </summary>
    protected override async Task ResolveIndeterminateSegmentsAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var confirmedMissing = await ResolveIndeterminateCoreAsync(
                segmentIds, depth, stopAtFirstMissing: true, cancellationToken)
            .ConfigureAwait(false);
        if (confirmedMissing.Count > 0)
            throw new UsenetArticleNotFoundException(confirmedMissing[0]);
    }

    protected override Task<IReadOnlyList<string>> ResolveIndeterminateCollectMissingAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        CancellationToken cancellationToken) =>
        ResolveIndeterminateCoreAsync(
            segmentIds, depth, stopAtFirstMissing: false, cancellationToken);

    private async Task<IReadOnlyList<string>> ResolveIndeterminateCoreAsync(
        IReadOnlyList<string> segmentIds,
        int depth,
        bool stopAtFirstMissing,
        CancellationToken cancellationToken)
    {
        var collector = VerdictCollectorContext.Value;
        if (collector is null || !ReferenceEquals(collector.Owner, this))
            throw new UsenetArticleUnverifiableException(segmentIds, []);

        var plan = BulkStatPlanContext.Value;
        if (plan is not null && !ReferenceEquals(plan.Owner, this)) plan = null;

        var uniqueIds = segmentIds.Distinct(StringComparer.Ordinal).ToArray();
        var candidates = collector.EligibleProviders
            .Where(provider => !IsOverLimit(provider))
            .Select(provider => (
                Provider: provider,
                Targets: uniqueIds
                    .Where(segmentId => !collector.HasAnsweredMissing(provider, segmentId))
                    .ToArray()))
            .Where(candidate => candidate.Targets.Length > 0)
            .ToList();

        var recoveryBudget = GetIndeterminateRecoveryBudget(segmentIds.Count);
        var timer = Stopwatch.StartNew();
        Log.Information(
            "health-stat recovery start segments={Segments} budgetMs={BudgetMs} providers={Providers}",
            segmentIds.Count,
            (long)recoveryBudget.TotalMilliseconds,
            string.Join(',', candidates.Select(candidate => candidate.Provider.Host)));
        usageTracker.ReportRecoveryNotice(
            new QueueRecoveryNotice("health", segmentIds.Count));

        var foundSegments = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var outstanding = uniqueIds.Length;
        var unavailableProviders = new ConcurrentDictionary<string, byte>();
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(recoveryBudget);

        // When a background health connection budget is active, bound provider
        // recovery fan-out to that budget so parallel recovery tasks do not
        // pile up waiting for permits and burn their own recovery budget.
        var healthBudget = BackgroundHealthBudget.Current;
        var maxConcurrentProviders = healthBudget is null
            ? Math.Max(1, candidates.Count)
            : Math.Max(1, Math.Min(candidates.Count, healthBudget.Limit));
        using var providerGate = maxConcurrentProviders < candidates.Count
            ? new SemaphoreSlim(maxConcurrentProviders, maxConcurrentProviders)
            : null;

        var backgroundScan = BackupRecoveryCoordinator.IsScopeActive;
        var candidateWaves = candidates
            .GroupBy(candidate => GetStatFallbackTier(candidate.Provider, backgroundScan))
            .OrderBy(group => group.Key)
            .ToList();

        // Run higher-priority tiers first so BackupOnly (and BackupAndStats
        // during background scans) are only queried for segments that earlier
        // tiers still did not find. Non-final waves are bounded to their fair
        // share of the remaining recovery budget so a hanging primary cannot
        // starve a rescue wave.
        for (var waveIndex = 0; waveIndex < candidateWaves.Count; waveIndex++)
        {
            var waveCandidates = candidateWaves[waveIndex]
                .Select(candidate => (
                    candidate.Provider,
                    Targets: candidate.Targets
                        .Where(segmentId => !foundSegments.ContainsKey(segmentId))
                        .ToArray()))
                .Where(candidate => candidate.Targets.Length > 0)
                .ToList();
            if (waveCandidates.Count == 0) continue;

            var remainingWaves = candidateWaves.Count - waveIndex;
            using var waveCts = remainingWaves > 1
                ? CancellationTokenSource.CreateLinkedTokenSource(budgetCts.Token)
                : null;
            if (waveCts is not null)
            {
                var remainingBudget = recoveryBudget - timer.Elapsed;
                var waveBudget = remainingBudget > TimeSpan.Zero
                    ? TimeSpan.FromTicks(Math.Max(1L, remainingBudget.Ticks / remainingWaves))
                    : TimeSpan.Zero;
                waveCts.CancelAfter(waveBudget);
            }
            using var coverageCts = CancellationTokenSource.CreateLinkedTokenSource(
                waveCts?.Token ?? budgetCts.Token);
            var waveToken = coverageCts.Token;
            var laneShare = backgroundScan || healthBudget is not null
                ? 1 : Math.Max(1, collector.RecoveryLaneLimit / waveCandidates.Count);

            // Count each ID once even if several providers reply together.
            // Only positive replies can end a wave early. Await all readers
            // below so the pool can retire interrupted pipelines before return.
            void RecordHit(string id)
            {
                if (foundSegments.TryAdd(id, 0) && Interlocked.Decrement(ref outstanding) == 0 &&
                    waveCandidates.Count > 1)
                    coverageCts.Cancel();
            }

            await Task.WhenAll(waveCandidates.Select(async candidate =>
            {
                var (provider, targets) = candidate;
                var gateEntered = false;
                IDisposable? lease = null;
                var received = 0;
                var found = 0;
                var missing = 0;
                var recoveryConnections = 0;
                var attemptFailed = false;
                var callerCancelled = false;
                Stopwatch? attemptTimer = null;
                try
                {
                    if (providerGate is not null)
                    {
                        await providerGate.WaitAsync(waveToken).ConfigureAwait(false);
                        gateEntered = true;
                    }
                    if (provider.ProviderType == ProviderType.BackupOnly && SampledQueueHealth.Value == 0)
                        lease = await _backupRecovery.EnterAsync(provider, waveToken)
                            .ConfigureAwait(false);

                    var providerDepth = ResolveHealthDepth(provider, depth);
                    // Other providers may have covered most of this batch
                    // while we waited for a recovery slot.
                    if (healthBudget is not null && !foundSegments.IsEmpty)
                    {
                        targets = targets.Where(id => !foundSegments.ContainsKey(id)).ToArray();
                        if (targets.Length == 0) return;
                    }
                    var recoveryConcurrency = healthBudget is not null
                        ? 1
                        : ResolveRecoveryConcurrency(provider, targets.Length, laneShare);
                    var recoveryBatches = PartitionRecoveryTargets(targets, recoveryConcurrency);
                    recoveryConnections = recoveryBatches.Count;
                    attemptTimer = Stopwatch.StartNew();
                    await Task.WhenAll(recoveryBatches.Select(async batch =>
                    {
                        var batchTimer = Stopwatch.StartNew();
                        try
                        {
                            await ExecuteRecoveryBatchAsync().ConfigureAwait(false);
                        }
                        catch (PipelinedResponseStalledException e) when (
                            provider.ProviderType == ProviderType.BackupOnly &&
                            e.ReceivedResponses == 0 &&
                            !waveToken.IsCancellationRequested)
                        {
                            // A zero-response socket would otherwise force a full
                            // health-check retry. RunPipelinedAsync has already
                            // evicted the silent connection. Account for that failed
                            // attempt, then use the remaining operation budget for
                            // exactly one fresh-socket retry.
                            var elapsedMs = batchTimer.ElapsedMilliseconds;
                            plan?.RecordAttempt(
                                provider, batch.Length, 0, 0, 0,
                                elapsedMs, failed: true);
                            BackgroundHealthDiagnosticsCapture.Record(provider.Id, provider.Host,
                                batch.Length, 0, 0, 0, 1, elapsedMs);
                            Log.Debug(
                                "health-stat recovery provider={Provider} " +
                                "action=fresh-socket-retry targets={Targets} " +
                                "reason=zero-response-stall",
                                provider.Host, batch.Length);
                            batchTimer.Restart();
                            try
                            {
                                await ExecuteRecoveryBatchAsync().ConfigureAwait(false);
                            }
                            catch (PipelinedResponseStalledException retryException) when (
                                retryException.ReceivedResponses == 0 &&
                                batch.Length <= HealthSequentialRecoverySegmentLimit &&
                                !waveToken.IsCancellationRequested)
                            {
                                // A second silent socket makes a stale pooled
                                // connection unlikely. Tiny recovery tails are still
                                // cheap to verify without pipelining, and some servers
                                // respond to one-at-a-time STAT even when they ignore
                                // a pipelined command burst. Keep this bounded to one
                                // sequential pass within the existing operation budget.
                                elapsedMs = batchTimer.ElapsedMilliseconds;
                                plan?.RecordAttempt(
                                    provider, batch.Length, 0, 0, 0,
                                    elapsedMs, failed: true);
                                BackgroundHealthDiagnosticsCapture.Record(provider.Id, provider.Host,
                                    batch.Length, 0, 0, 0, 1, elapsedMs);
                                Log.Debug(
                                    "health-stat recovery provider={Provider} " +
                                    "action=sequential-fallback targets={Targets} " +
                                    "reason=second-zero-response-stall",
                                    provider.Host, batch.Length);
                                batchTimer.Restart();
                                await ExecuteSequentialRecoveryBatchAsync().ConfigureAwait(false);
                            }
                        }

                        return;

                        async Task ExecuteRecoveryBatchAsync()
                        {
                            var results = provider.IsTripped
                                ? provider.StatsPipelinedRecoveryProbeAsync(
                                    batch, providerDepth, waveToken)
                                : provider.StatsPipelinedAsync(
                                    batch, providerDepth, waveToken);
                            var batchReceived = 0;
                            List<string>? batchFoundIds = null;
                            await foreach (var result in results
                                               .WithCancellation(waveToken).ConfigureAwait(false))
                            {
                                if (batchReceived >= batch.Length ||
                                    !string.Equals(
                                        result.SegmentId, batch[batchReceived], StringComparison.Ordinal))
                                    throw new InvalidDataException(
                                        $"Provider {provider.Host} returned an invalid recovery STAT response.");

                                if (result.Exists)
                                {
                                    RecordHit(result.SegmentId);
                                    (batchFoundIds ??= new()).Add(result.SegmentId);
                                    Interlocked.Increment(ref found);
                                }
                                else
                                {
                                    collector.RecordMissing(result.SegmentId, provider);
                                    Interlocked.Increment(ref missing);
                                }
                                batchReceived++;
                                Interlocked.Increment(ref received);
                            }
                            if (batchFoundIds is not null)
                                _statTrust.RecordStatFoundBatch(provider.Host, batchFoundIds);

                            if (batchReceived != batch.Length)
                                throw new IOException(
                                    $"Provider {provider.Host} ended a recovery STAT pass after " +
                                    $"{batchReceived} of {batch.Length} responses.");
                        }

                        async Task ExecuteSequentialRecoveryBatchAsync()
                        {
                            List<string>? seqFoundIds = null;
                            foreach (var segmentId in batch)
                            {
                                var response = await provider
                                    .StatRecoveryOnceAsync(segmentId, waveToken)
                                    .ConfigureAwait(false);
                                if (GetStatArticleExists(response))
                                {
                                    RecordHit(segmentId);
                                    (seqFoundIds ??= new()).Add(segmentId);
                                    Interlocked.Increment(ref found);
                                }
                                else
                                {
                                    collector.RecordMissing(segmentId, provider);
                                    Interlocked.Increment(ref missing);
                                }
                                Interlocked.Increment(ref received);
                            }
                            if (seqFoundIds is not null)
                                _statTrust.RecordStatFoundBatch(provider.Host, seqFoundIds);
                        }
                    })).ConfigureAwait(false);

                    plan?.Requalify(provider);
                    Log.Debug(
                        "health-stat recovery provider={Provider} status=ok targets={Targets} " +
                        "received={Received} connections={Connections}",
                        provider.Host, targets.Length, received, recoveryBatches.Count);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    callerCancelled = true;
                    throw;
                }
                catch (OperationCanceledException) when (Volatile.Read(ref outstanding) == 0)
                {
                    // A peer covered the last gap. This is not a provider failure.
                }
                catch (OperationCanceledException)
                {
                    attemptFailed = true;
                    unavailableProviders.TryAdd(provider.Host, 0);
                    Log.Debug(
                        "health-stat recovery provider={Provider} status=budget-expired " +
                        "targets={Targets} received={Received} connections={Connections}",
                        provider.Host, targets.Length, received, recoveryConnections);
                }
                catch (Exception e) when (!e.IsCancellationException())
                {
                    attemptFailed = true;
                    unavailableProviders.TryAdd(provider.Host, 0);
                    Log.Debug(e,
                        "health-stat recovery provider={Provider} status=failed targets={Targets} " +
                        "received={Received} connections={Connections}",
                        provider.Host, targets.Length, received, recoveryConnections);
                }
                finally
                {
                    lease?.Dispose();
                    if (gateEntered) providerGate!.Release();
                    // Bulk checks and background rechecks use separate diagnostics.
                    // Include recovery in both; background checks need its partial
                    // responses even when the caller pauses or cancels the run.
                    // No provider attempt began while waiting for the recovery gate.
                    if (attemptTimer is not null)
                    {
                        var elapsedMs = attemptTimer.ElapsedMilliseconds;
                        if (!callerCancelled)
                            plan?.RecordAttempt(
                                provider, targets.Length, received, found, missing,
                                elapsedMs, attemptFailed);
                        if (healthBudget is not null && !attemptFailed && !callerCancelled &&
                            received == collector.BackgroundBatchSize && collector.BackgroundWorkers is null)
                            StatCoverageTracker.RecordFileBatch(provider.Host, found, missing);
                        BackgroundHealthDiagnosticsCapture.Record(provider.Id, provider.Host,
                            targets.Length, received, found, missing, attemptFailed ? 1 : 0, elapsedMs);
                    }
                }
            })).ConfigureAwait(false);
            if (outstanding == 0) break;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var confirmedMissing = new List<string>();
        var stillUnresolved = new List<string>();
        foreach (var segmentId in segmentIds)
        {
            if (foundSegments.ContainsKey(segmentId))
            {
                collector.RecordFound(segmentId);
                continue;
            }

            if (collector.HasFullCoverage(segmentId))
            {
                confirmedMissing.Add(segmentId);
                if (stopAtFirstMissing) break;
                continue;
            }

            stillUnresolved.Add(segmentId);
        }

        Log.Information(
            "health-stat recovery done segments={Segments} found={Found} " +
            "confirmedMissing={ConfirmedMissing} unresolved={Unresolved} " +
            "unavailable={Unavailable} ms={ElapsedMs}",
            segmentIds.Count, foundSegments.Count, confirmedMissing.Count,
            stillUnresolved.Count,
            string.Join(',', unavailableProviders.Keys), timer.ElapsedMilliseconds);

        usageTracker.ReportRecoveryNotice(null);
        if (stopAtFirstMissing && confirmedMissing.Count > 0)
            return confirmedMissing;
        if (stillUnresolved.Count > 0)
            throw new UsenetArticleUnverifiableException(
                stillUnresolved,
                unavailableProviders.Keys.OrderBy(host => host).ToArray());
        return confirmedMissing;
    }

    private int ResolveRecoveryConcurrency(
        MultiConnectionNntpClient provider,
        int targetCount,
        int laneShare)
    {
        if (targetCount <= 1 || provider.IsTripped) return 1;
        if (provider.ProviderType == ProviderType.BackupOnly)
        {
            // Mixed coverage can still leave hundreds of gaps. Spread those
            // over spare sockets without opening a connection per article.
            if (laneShare <= 1) return 1;
            var demand = (targetCount + BulkStatCanarySize - 1) / BulkStatCanarySize;
            return QualificationCapacity(provider, Math.Min(laneShare, demand));
        }

        var usefulConnections = (targetCount + HealthRecoverySegmentsPerConnection - 1) /
                                HealthRecoverySegmentsPerConnection;
        var establishedIdle = Math.Max(1, provider.IdleConnections);
        return Math.Clamp(
            Math.Min(usefulConnections, establishedIdle),
            1,
            HealthRecoveryMaxConnectionsPerProvider);
    }

    internal static IReadOnlyList<string[]> PartitionRecoveryTargets(
        IReadOnlyList<string> targets,
        int requestedPartitions)
    {
        if (targets.Count == 0) return [];
        var partitions = Math.Clamp(requestedPartitions, 1, targets.Count);
        var result = new string[partitions][];
        var offset = 0;
        for (var index = 0; index < partitions; index++)
        {
            var remaining = targets.Count - offset;
            var remainingPartitions = partitions - index;
            var count = (remaining + remainingPartitions - 1) / remainingPartitions;
            result[index] = targets.Skip(offset).Take(count).ToArray();
            offset += count;
        }

        return result;
    }

    // Count confirmed IDs as responses arrive. A stalled batch may already
    // have delivered most of its results before the transport stops replying.
    private sealed class StatTail(int count, int threshold)
    {
        private int _remaining = count;
        private readonly TaskCompletionSource? _ready = count <= threshold
            ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ready => _ready?.Task ?? Task.CompletedTask;

        public void RecordHit()
        {
            if (Interlocked.Decrement(ref _remaining) == threshold) _ready?.TrySetResult();
        }
    }

    private async Task<PipelinedStatResult?[]?> TryStatTailAsync(
        StatTail tail, BulkStatPlan plan, MultiConnectionNntpClient primary,
        PipelinedStatResult?[] original,
        IReadOnlyList<MultiConnectionNntpClient> peers, string[] batch, int depth,
        ContextualCancellationTokenSource primaryAttempt, CancellationToken ct)
    {
        try
        {
            // Nearly every primary finishes before the tail. Avoid throwing a
            // cancellation exception per successful batch in the common case.
            await tail.Ready.WaitAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ct.IsCancellationRequested) return null;
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
            var pending = new List<int>();
            for (var i = 0; i < original.Length; i++)
                if (Volatile.Read(ref original[i]) is not { Exists: true }) pending.Add(i);
            if (pending.Count == 0) return null;

            PipelinedStatProviderReservation reservation;
            lock (_selectLock)
            {
                ct.ThrowIfCancellationRequested();
                var peer = peers.FirstOrDefault(p =>
                    !string.Equals(p.Host, primary.Host, StringComparison.OrdinalIgnoreCase) &&
                    plan.IsPreferred(p) && !plan.IsQuarantined(p) &&
                    !p.IsTripped && !IsOverLimit(p) && !_statTrust.IsStatUntrusted(p.Host) &&
                    p.IdleConnections > 0 && plan.TryReserveLane(p));
                if (peer is null) return null;
                peer.ReservePending();
                reservation = new PipelinedStatProviderReservation(peer, plan);
            }

            // Reuse normal transport limits, response validation and lane accounting.
            // No verdict collector: a speculative miss must never decide absence or
            // interfere with the original provider walk.
            var hits = new PipelinedStatResult?[batch.Length];
            await RunPipelinedStatProviderPassAsync(
                batch, [reservation.Provider], reservation, depth, plan, null,
                hits, pending, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // A partial reply can help the normal fallback walk, but only
            // complete positive evidence may interrupt the original request.
            if (pending.All(i => hits[i] is { Exists: true } ||
                                 Volatile.Read(ref original[i]) is { Exists: true }))
            {
                await primaryAttempt.CancelAsync().ConfigureAwait(false);
                Log.Information("health-stat tail-retry primary={Primary} peer={Peer} articles={Articles}",
                    primary.Host, reservation.Provider.Host, pending.Count);
            }
            return hits;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception e)
        {
            Log.Debug(e, "Speculative tail STAT failed; keeping the original request.");
            return null;
        }
    }

    private readonly record struct PipelinedStatPassState(
        List<int> Pending,
        bool LastAttemptFailed,
        bool AnyCompletedAttempt,
        ExceptionDispatchInfo? LastException);

    private async Task<PipelinedStatPassState> RunPipelinedStatProviderPassAsync(
        IReadOnlyList<string> segmentIds,
        IReadOnlyList<MultiConnectionNntpClient> orderedProviders,
        PipelinedStatProviderReservation? initialReservation,
        int fallbackDepth,
        BulkStatPlan? plan,
        StatVerdictCollector? collector,
        PipelinedStatResult?[] resolved,
        List<int> pending,
        CancellationToken cancellationToken)
    {
        ExceptionDispatchInfo? lastException = null;
        var lastAttemptFailed = false;
        var anyCompletedAttempt = false;
        var operationStopwatch = Stopwatch.StartNew();
        var remainingProviders = orderedProviders.ToList();
        var initialProvider = true;
        HashSet<MultiConnectionNntpClient>? requeuedAfterPoolPressure = null;

        using var releaseInitialReservation = new ScopeReleaser(
            () => initialReservation?.Dispose());
        while (remainingProviders.Count > 0)
        {
            if (pending.Count == 0) break;
            cancellationToken.ThrowIfCancellationRequested();
            // Another account on the same server would give the same "missing"
            // answer; skip it unless an error left something unanswered.
            if (collector is not null && !initialProvider)
            {
                remainingProviders.RemoveAll(provider => pending.All(index =>
                    collector.HasAnsweredMissing(provider, segmentIds[index])));
                if (remainingProviders.Count == 0) break;
            }
            var remainingOperationTime = ProviderOperationTimeout - operationStopwatch.Elapsed;
            if (remainingOperationTime <= TimeSpan.Zero)
            {
                lastAttemptFailed = true;
                lastException = ExceptionDispatchInfo.Capture(new TimeoutException(
                    "No Usenet provider completed the pipelined STAT batch within " +
                    $"{ProviderOperationTimeout.TotalSeconds:0.#} seconds."));
                break;
            }

            // Only a batch's first try measures coverage; see StatCoverageTracker.
            var firstTry = initialProvider && initialReservation is not null;
            var providerReservation = initialProvider && initialReservation is not null
                ? initialReservation
                : await ReserveNextPipelinedStatFallbackAsync(
                        remainingProviders, plan, cancellationToken)
                    .ConfigureAwait(false);
            initialProvider = false;
            initialReservation = null;
            if (providerReservation is null) break;
            var provider = providerReservation.Provider;
            remainingProviders.Remove(provider);
            var backgroundWorker = firstTry && collector?.BackgroundWorkers?.Contains(provider) == true;
            var isLastProvider = remainingProviders.Count == 0;
            var commandTimeout = isLastProvider
                ? ProviderOperationTimeout
                : ProviderAttemptTimeout;
            // The attempt is split into two phases owned by the provider client:
            // waiting for a usable connection, and the command window that
            // starts only after a connection is acquired. A late handshake
            // therefore never leaves a freshly authenticated socket with a
            // near-zero command window. A non-final provider only gets a short
            // acquisition wait: when its pool is congested, the batch moves on
            // to a provider with free capacity instead of camping on the queue.
            var acquisitionTimeout = isLastProvider
                ? remainingOperationTime
                : ProviderAttemptTimeout < remainingOperationTime
                    ? ProviderAttemptTimeout
                    : remainingOperationTime;
            using var attemptCts =
                ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptCts.SetContext(new ProviderAttemptContext(
                acquisitionTimeout,
                commandTimeout,
                ResponseInactivityTimeout: PipelinedStatResponseInactivityTimeout,
                CommandTimeoutPerResponse: PipelinedStatCommandTimeoutPerResponse));
            var attempted = pending;
            var batch = attempted.Select(index => segmentIds[index]).ToArray();
            var stillPending = new List<int>(attempted.Count);
            var received = 0;
            var found = 0;
            var missing = 0;
            // A stalled socket is not evidence against the provider, so it is
            // reported as a failed batch but withheld from the quarantine count.
            var providerFaulted = false;
            lastAttemptFailed = false;
            var stopwatch = Stopwatch.StartNew();
            IDisposable? recoveryLease = null;
            var gateSkipped = false;
            using var hedgeCts = firstTry && !isLastProvider && collector is not null &&
                                 plan?.Tail is not null && plan.IsPreferred(provider)
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            var hedge = hedgeCts is null ? null : TryStatTailAsync(
                plan!.Tail!, plan, provider, resolved, remainingProviders, batch, fallbackDepth, attemptCts, hedgeCts.Token);
            try
            {
                if (backgroundWorker && provider.ProviderType == ProviderType.BackupOnly)
                    BackupRecoveryCoordinator.TrackWorker(provider);
                else if (provider.ProviderType == ProviderType.BackupOnly &&
                    plan?.IsPromotedBackup(provider) != true)
                {
                    // Health lanes use BackupOnly immediately only when an
                    // authenticated idle socket is actually available and has
                    // not already been claimed by another recovery lane. Cold
                    // backups go directly to the single coordinated recovery
                    // pass, which owns reserved creation capacity, instead of
                    // first burning the ordinary five-second acquisition wait.
                    // Calls outside a health-verdict scope retain the legacy
                    // gate behavior because they have no coordinated pass.
                    recoveryLease = collector is null
                        ? _backupRecovery.TryEnter(provider)
                        : _backupRecovery.TryEnterEstablished(provider);
                    if (recoveryLease is null)
                    {
                        gateSkipped = true;
                        Log.Debug(
                            "Backup provider {Provider} has no unclaimed authenticated idle " +
                            "connection or recovery slots are busy; deferring {Count} " +
                            "pipelined STAT segments to coordinated recovery.",
                            provider.Host, attempted.Count);
                        continue;
                    }
                }

                var providerDepth = ResolveHealthDepth(provider, fallbackDepth);
                List<string>? batchFoundIds = null;
                await foreach (var result in provider.StatsPipelinedAsync(
                                       batch, providerDepth, attemptCts.Token)
                                   .WithCancellation(attemptCts.Token).ConfigureAwait(false))
                {
                    if (received >= attempted.Count)
                        throw new InvalidDataException(
                            $"Provider {provider.Host} returned too many pipelined STAT responses.");

                    var resultIndex = attempted[received];
                    var expectedSegmentId = segmentIds[resultIndex];
                    if (!string.Equals(result.SegmentId, expectedSegmentId, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            $"Provider {provider.Host} returned an out-of-order pipelined STAT response.");

                    Volatile.Write(ref resolved[resultIndex], result);
                    if (result.Exists)
                    {
                        if (collector is not null) plan?.Tail?.RecordHit();
                        found++;
                        (batchFoundIds ??= new()).Add(expectedSegmentId);
                    }
                    else
                    {
                        missing++;
                        stillPending.Add(resultIndex);
                        collector?.RecordMissing(expectedSegmentId, provider);
                    }
                    received++;
                }
                if (batchFoundIds is not null)
                    _statTrust.RecordStatFoundBatch(provider.Host, batchFoundIds);

                if (received != attempted.Count)
                    throw new IOException(
                        $"Provider {provider.Host} ended a pipelined STAT batch after {received} of {attempted.Count} responses.");
                anyCompletedAttempt = true;
            }
            catch (PipelinedResponseStalledException e)
            {
                lastAttemptFailed = true;
                // Only a socket that never produced a response leaves the
                // provider itself under suspicion. One that answered and then
                // went silent gets its remaining segments re-issued elsewhere
                // while the provider keeps serving its other lanes.
                providerFaulted = e.ReceivedResponses == 0;
                lastException = ExceptionDispatchInfo.Capture(e);
                for (var i = received; i < attempted.Count; i++)
                    stillPending.Add(attempted[i]);
                Log.Debug(e,
                    "Pipelined STAT responses stalled on provider {Provider} after " +
                    "{Received} response(s); re-issuing {Count} unresolved segments.",
                    provider.Host, e.ReceivedResponses, stillPending.Count);
            }
            catch (MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException e)
            {
                lastAttemptFailed = true;
                // No NNTP command reached the provider. This is local pool
                // pressure, so retry elsewhere without counting it toward the
                // provider quarantine threshold.
                providerFaulted = false;
                lastException = ExceptionDispatchInfo.Capture(e);
                for (var i = received; i < attempted.Count; i++)
                    stillPending.Add(attempted[i]);
                // A busy pool is not a "missing" answer. Ask it once more at the
                // end of the walk, where the last provider gets the remaining
                // operation time to acquire, instead of leaving the batch
                // indeterminate when it is the only server carrying the file.
                if ((requeuedAfterPoolPressure ??= []).Add(provider))
                    remainingProviders.Add(provider);
                Log.Debug(e,
                    "Pipelined STAT pool admission timed out for provider {Provider}; " +
                    "retrying {Count} unresolved segments without quarantining the provider.",
                    provider.Host, stillPending.Count);
            }
            catch (OperationCanceledException) when (hedge is not null &&
                !cancellationToken.IsCancellationRequested && attemptCts.Token.IsCancellationRequested)
            {
                // Merge confirmed peer replies only after both attempts stop.
                for (var i = received; i < attempted.Count; i++)
                    stillPending.Add(attempted[i]);
            }
            catch (OperationCanceledException e) when (
                !cancellationToken.IsCancellationRequested && attemptCts.Token.IsCancellationRequested)
            {
                lastAttemptFailed = true;
                providerFaulted = true;
                var providerTimeout = new TimeoutException(
                    $"Provider {provider.Host} did not complete the pipelined STAT batch in time.", e);
                lastException = ExceptionDispatchInfo.Capture(providerTimeout);
                for (var i = received; i < attempted.Count; i++)
                    stillPending.Add(attempted[i]);
                Log.Debug(providerTimeout,
                    "Pipelined STAT batch timed out on provider {Provider}; " +
                    "retrying {Count} unresolved segments as a batch.",
                    provider.Host, stillPending.Count);
            }
            catch (Exception e) when (!e.IsCancellationException())
            {
                lastAttemptFailed = true;
                providerFaulted = true;
                lastException = ExceptionDispatchInfo.Capture(e);
                for (var i = received; i < attempted.Count; i++)
                    stillPending.Add(attempted[i]);
                Log.Debug(e,
                    "Pipelined STAT batch failed on provider {Provider}; retrying {Count} unresolved segments as a batch.",
                    provider.Host, stillPending.Count);
            }
            finally
            {
                if (hedge is not null)
                {
                    hedgeCts!.Cancel();
                    if (await hedge.ConfigureAwait(false) is { } hits)
                    {
                        foreach (var index in stillPending)
                            if (hits[index] is { Exists: true } hit) resolved[index] = hit;
                        stillPending.RemoveAll(i => resolved[i] is { Exists: true });
                        if (stillPending.Count == 0) anyCompletedAttempt = true;
                    }
                }
                recoveryLease?.Dispose();
                providerReservation.Dispose();
                if (!gateSkipped)
                {
                    if (firstTry && !backgroundWorker) _statCoverage.Record(provider.Host, found, missing);
                    if (collector is not null && BackgroundHealthBudget.Current is not null &&
                        !lastAttemptFailed && received == segmentIds.Count)
                        StatCoverageTracker.RecordFileBatch(provider.Host, found, missing);
                    plan?.RecordAttempt(provider, attempted.Count, received, found, missing,
                        stopwatch.ElapsedMilliseconds, lastAttemptFailed, providerFaulted);
                    BackgroundHealthDiagnosticsCapture.Record(provider.Id, provider.Host,
                        attempted.Count, received, found, missing, lastAttemptFailed ? 1 : 0,
                        stopwatch.ElapsedMilliseconds);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            pending = stillPending;
            // Collect gaps across pipeline chunks. The outer multi-verdict
            // pass confirms only these IDs against the full eligible snapshot.
            if (backgroundWorker && !lastAttemptFailed) break;
        }

        return new PipelinedStatPassState(pending, lastAttemptFailed, anyCompletedAttempt, lastException);
    }

    /// <summary>
    /// Keeps BackupOnly connections reusable across batches within one
    /// background file check, closing them once the scope ends instead of
    /// paying a fresh TCP/TLS/AUTH handshake on every 32-segment batch.
    /// </summary>
    internal static IDisposable BeginHealthCheckBackupScope() =>
        BackupRecoveryCoordinator.BeginReuseScope();

    private sealed class BackupRecoveryCoordinator(int maxConnections)
    {
        private static readonly AsyncLocal<ConcurrentDictionary<MultiConnectionNntpClient, byte>?> ReuseScope = new();
        private readonly SemaphoreSlim _slots = new(maxConnections, maxConnections);
        private readonly object _lock = new();
        private readonly Dictionary<MultiConnectionNntpClient, int> _active = [];

        public static bool IsScopeActive => ReuseScope.Value is not null;

        public static void TrackWorker(MultiConnectionNntpClient provider) =>
            ReuseScope.Value?.TryAdd(provider, 0);

        public static IDisposable BeginReuseScope()
        {
            var previous = ReuseScope.Value;
            var providers = new ConcurrentDictionary<MultiConnectionNntpClient, byte>();
            ReuseScope.Value = providers;
            return new ScopeReleaser(() =>
            {
                ReuseScope.Value = previous;
                foreach (var provider in providers.Keys)
                {
                    try { provider.CloseIdleConnections(); }
                    catch (ObjectDisposedException) { }
                }
            });
        }

        public async ValueTask<IDisposable> EnterAsync(
            MultiConnectionNntpClient provider,
            CancellationToken cancellationToken)
        {
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            lock (_lock)
                _active[provider] = _active.GetValueOrDefault(provider) + 1;
            return new Lease(this, provider);
        }

        /// <summary>
        /// Non-blocking entry for lane traffic: acquire a slot only if one is
        /// free right now, never queue. Returns null when all slots are busy.
        /// </summary>
        public IDisposable? TryEnter(MultiConnectionNntpClient provider)
        {
            if (!_slots.Wait(0)) return null;
            lock (_lock)
                _active[provider] = _active.GetValueOrDefault(provider) + 1;
            return new Lease(this, provider);
        }

        /// <summary>
        /// Non-blocking entry for health-lane fallback. Each admitted lane must
        /// have a distinct authenticated idle socket available now; cold
        /// providers and excess lanes are left for coordinated recovery.
        /// </summary>
        public IDisposable? TryEnterEstablished(MultiConnectionNntpClient provider)
        {
            lock (_lock)
            {
                var active = _active.GetValueOrDefault(provider);
                if (active >= provider.IdleConnections || !_slots.Wait(0)) return null;
                _active[provider] = active + 1;
                return new Lease(this, provider);
            }
        }

        private void Exit(MultiConnectionNntpClient provider)
        {
            var closeIdle = false;
            lock (_lock)
            {
                var remaining = _active.GetValueOrDefault(provider) - 1;
                if (remaining <= 0)
                {
                    _active.Remove(provider);
                    closeIdle = true;
                }
                else
                    _active[provider] = remaining;
            }

            try
            {
                if (closeIdle && SampledQueueHealth.Value == 0)
                {
                    if (ReuseScope.Value is { } scopedProviders)
                        scopedProviders.TryAdd(provider, 0);
                    else
                        provider.CloseIdleConnections();
                }
            }
            finally
            {
                _slots.Release();
            }
        }

        private sealed class Lease(
            BackupRecoveryCoordinator owner,
            MultiConnectionNntpClient provider) : IDisposable
        {
            private BackupRecoveryCoordinator? _owner = owner;

            public void Dispose()
            {
                Interlocked.Exchange(ref _owner, null)?.Exit(provider);
            }
        }
    }

    public override async IAsyncEnumerable<PipelinedBodyResult> DecodedBodiesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0) yield break;
        var orderedProviders = SelectOrderedProviders(cancellationToken, out var reserved);
        using var releasePending = new ScopeReleaser(() => reserved?.ReleasePending());
        var primary = orderedProviders.Count > 0 ? orderedProviders[0] : null;
        if (primary == null) yield break;
        var failedProviders = new HashSet<MultiConnectionNntpClient>();
        var consecutivePrimaryMisses = 0;

        for (var offset = 0; offset < segmentIds.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effectiveDepth = ResolveBodyDepth(primary, depth);
            var chunkSize = ResolvePipelinedChunkSize(effectiveDepth);
            var chunk = Slice(segmentIds, offset, chunkSize);
            var nextIndex = 0;
            var rescueFrom = chunk.Count;
            var missedOnPrimary = false;
            var rotatePrimary = false;
            var retryUnstartedChunk = false;
            var rotationReason = "none";
            var chunkTimer = Stopwatch.StartNew();
            var lastResponseAtMs = 0L;
            var playback = PlaybackDiagnosticContext.Current;
            var primaryIsPlaybackBackup =
                primary.ProviderType == ProviderType.BackupOnly && playback is not null;
            if (primaryIsPlaybackBackup)
                playback!.RecordBackupAttempt(
                    primary.Id,
                    primary.Host,
                    chunk[0],
                    $"pipeline-chunk:{chunk.Count}",
                    pipelined: true);

            using var pipelineCts =
                ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var isHighPriority =
                cancellationToken.GetContext<DownloadPriorityContext>()?.Priority == SemaphorePriority.High;
            if (cancellationToken.GetContext<BodyReadInactivityContext>() is { } callerBodyInactivity)
                pipelineCts.SetContext(callerBodyInactivity);
            else if (playback is not null || isHighPriority)
                pipelineCts.SetContext(
                    new BodyReadInactivityContext(BodyProgressInactivityTimeout));
            if (cancellationToken.GetContext<ProviderAttemptContext>() is { } callerAttempt)
                pipelineCts.SetContext(callerAttempt);
            else
                pipelineCts.SetContext(new ProviderAttemptContext(
                    ProviderAttemptTimeout,
                    Timeout.InfiniteTimeSpan,
                    ArmCommandTimeout: null));
            if (isHighPriority)
                SetPlaybackAcquisitionContext(pipelineCts, primary,
                    orderedProviders.Where(provider => !failedProviders.Contains(provider)));
            var pipelineToken = pipelineCts.Token;
            await using (var enumerator = primary
                             .DecodedBodiesPipelinedAsync(chunk, effectiveDepth, pipelineToken)
                             .GetAsyncEnumerator(pipelineToken))
            {
                while (nextIndex < chunk.Count)
                {
                    PipelinedBodyResult result;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            rotatePrimary = true;
                            rotationReason = "ended-early";
                            rescueFrom = nextIndex;
                            break;
                        }
                        result = enumerator.Current;
                    }
                    catch (MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException e)
                        when (e.IsPlaybackReroute && nextIndex == 0)
                    {
                        // Acquisition was cancelled before any command. Retry
                        // this same chunk on a ready peer without refetching data.
                        rotatePrimary = true;
                        retryUnstartedChunk = true;
                        rotationReason = "ready-peer";
                        rescueFrom = 0;
                        break;
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        Log.Debug(e, "Pipelined BODY chunk failed on primary provider {Provider}; rescuing remaining segments.",
                            primary.Host);
                        rotatePrimary = true;
                        rotationReason = e.GetType().Name;
                        var failureStatus = ClassifyException(e);
                        RecordFetch(
                            primary.Id,
                            failureStatus,
                            TakeResponseElapsedMs(chunkTimer, ref lastResponseAtMs),
                            retries: 0);
                        if (playback is not null &&
                            e.TryGetCausingException(out ReadInactivityTimeoutException? stalled) &&
                            stalled is not null)
                            playback.RecordBodyStallRecovery(
                                primary.Id,
                                primary.Host,
                                chunk[nextIndex],
                                stalled.TransferredBytes,
                                attempt: 1,
                                pipelined: true);
                        if (primaryIsPlaybackBackup)
                            playback!.RecordBackupOutcome(
                                primary.Id, primary.Host, chunk[nextIndex],
                                failureStatus == SegmentFetch.FetchStatus.Timeout
                                    ? "timeout"
                                    : "error",
                                chunkTimer.ElapsedMilliseconds);
                        rescueFrom = nextIndex;
                        break;
                    }

                    if (result.Found)
                    {
                        nextIndex++;
                        consecutivePrimaryMisses = 0;
                        if (playback is not null)
                            _playbackSessionMissing.RecordHit(playback.SessionId, primary.Id);
                        _statTrust.RecordBodyOutcome(primary.Host, result.SegmentId, found: true);
                        usageTracker.RecordSuccess(primary.Id);
                        // The pipeline answers many segments on one connection, so
                        // time each response from the previous one rather than from
                        // the start of the chunk.
                        RecordFetch(
                            primary.Id, SegmentFetch.FetchStatus.Ok,
                            TakeResponseElapsedMs(chunkTimer, ref lastResponseAtMs), retries: 0);
                        if (primaryIsPlaybackBackup)
                            playback!.RecordBackupOutcome(
                                primary.Id, primary.Host, result.SegmentId,
                                "rescued", chunkTimer.ElapsedMilliseconds);
                        yield return WrapPipelinedBody(result, primary.Id);
                        continue;
                    }

                    _statTrust.RecordBodyOutcome(primary.Host, result.SegmentId, found: false);
                    RecordFetch(
                        primary.Id, SegmentFetch.FetchStatus.Missing,
                        TakeResponseElapsedMs(chunkTimer, ref lastResponseAtMs), retries: 0);
                    if (primaryIsPlaybackBackup)
                        playback!.RecordBackupOutcome(
                            primary.Id, primary.Host, result.SegmentId,
                            "missing", chunkTimer.ElapsedMilliseconds);
                    missedOnPrimary = true;
                    rescueFrom = nextIndex;
                    // When the missing article was the final response of this
                    // pipelined chunk, drain the trailing EOF so the transport
                    // marks the batch complete and returns the socket to the pool
                    // instead of tearing it down as pipeline-incomplete.
                    if (nextIndex == chunk.Count - 1)
                    {
                        try
                        {
                            if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                                throw new IOException("Pipelined BODY chunk returned too many responses.");
                        }
                        catch (Exception e) when (!e.IsCancellationException())
                        {
                            Log.Debug(e, "Pipelined BODY chunk failed on primary provider {Provider} after its final response.",
                                primary.Host);
                            rotatePrimary = true;
                            rotationReason = e.GetType().Name;
                        }
                    }
                    break;
                }

                if (nextIndex == chunk.Count && rescueFrom == chunk.Count)
                {
                    try
                    {
                        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                            throw new IOException("Pipelined BODY chunk returned too many responses.");
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        Log.Debug(e, "Pipelined BODY chunk failed on primary provider {Provider} after its final response.",
                            primary.Host);
                        rotatePrimary = true;
                        rotationReason = e.GetType().Name;
                    }
                }

                if (nextIndex < chunk.Count && rescueFrom == chunk.Count)
                    rescueFrom = nextIndex;
            }

            if (missedOnPrimary)
            {
                var missedPrimary = primary;
                var segmentId = chunk[rescueFrom];
                var rescued = await RescuePipelinedBody(
                    segmentId,
                    new PipelinedBodyResult { SegmentId = segmentId, Found = false, Stream = null },
                    cancellationToken,
                    alreadyMissedProvider: missedPrimary).ConfigureAwait(false);
                if (rescued.Found)
                {
                    consecutivePrimaryMisses++;
                    if (consecutivePrimaryMisses >= PlaybackMissingRotationThreshold ||
                        (playback is not null && _playbackSessionMissing.IsDemoted(playback.SessionId, missedPrimary.Id)))
                    {
                        rotatePrimary = true;
                        rotationReason = "missing-articles";
                    }
                }
                if (rotatePrimary)
                {
                    var replacement = SelectReplacementPipelinedProvider(
                        missedPrimary, failedProviders, cancellationToken, ref reserved);
                    if (!ReferenceEquals(missedPrimary, replacement))
                        playback?.RecordProviderRotation(
                            missedPrimary.Host,
                            replacement.Host,
                            replacement.ProviderType == ProviderType.BackupOnly,
                            chunk.Count - (rescueFrom + 1),
                            rotationReason);
                    else
                        playback?.RecordPipelineReset(
                            missedPrimary.Host,
                            chunk.Count - (rescueFrom + 1),
                            rotationReason);
                    primary = replacement;
                    consecutivePrimaryMisses = 0;
                }
                yield return rescued;
                offset += rescueFrom + 1;
                continue;
            }

            if (rotatePrimary)
            {
                var failedProvider = primary;
                var replacement = SelectReplacementPipelinedProvider(
                    failedProvider, failedProviders, cancellationToken, ref reserved);
                if (!ReferenceEquals(failedProvider, replacement))
                    playback?.RecordProviderRotation(
                        failedProvider.Host,
                        replacement.Host,
                        replacement.ProviderType == ProviderType.BackupOnly,
                        chunk.Count - rescueFrom,
                        rotationReason);
                else
                    playback?.RecordPipelineReset(
                        failedProvider.Host,
                        chunk.Count - rescueFrom,
                        rotationReason);
                primary = replacement;
                consecutivePrimaryMisses = 0;
                if (retryUnstartedChunk && !ReferenceEquals(failedProvider, replacement)) continue;
            }

            for (var rescueIndex = rescueFrom; rescueIndex < chunk.Count; rescueIndex++)
            {
                var segmentId = chunk[rescueIndex];
                yield return await RescuePipelinedBody(
                    segmentId,
                    new PipelinedBodyResult { SegmentId = segmentId, Found = false, Stream = null },
                    cancellationToken).ConfigureAwait(false);
            }

            offset += chunk.Count;
        }
    }

    public override async IAsyncEnumerable<PipelinedArticleResult> DecodedArticlesPipelinedAsync(
        IReadOnlyList<string> segmentIds, int depth,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (segmentIds.Count == 0) yield break;
        var orderedProviders = SelectOrderedProviders(cancellationToken, out var reserved);
        using var releasePending = new ScopeReleaser(() => reserved?.ReleasePending());
        var primary = orderedProviders.Count > 0 ? orderedProviders[0] : null;
        if (primary == null) yield break;
        var failedProviders = new HashSet<MultiConnectionNntpClient>();
        var consecutivePrimaryMisses = 0;

        for (var offset = 0; offset < segmentIds.Count;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var effectiveDepth = ResolveBodyDepth(primary, depth);
            var chunkSize = ResolvePipelinedChunkSize(effectiveDepth);
            var chunk = Slice(segmentIds, offset, chunkSize);
            var nextIndex = 0;
            var rescueFrom = chunk.Count;
            var missedOnPrimary = false;
            var rotatePrimary = false;
            var retryUnstartedChunk = false;
            var rotationReason = "none";
            var chunkTimer = Stopwatch.StartNew();
            var playback = PlaybackDiagnosticContext.Current;
            var primaryIsPlaybackBackup =
                primary.ProviderType == ProviderType.BackupOnly && playback is not null;
            if (primaryIsPlaybackBackup)
                playback!.RecordBackupAttempt(
                    primary.Id,
                    primary.Host,
                    chunk[0],
                    $"pipeline-chunk:{chunk.Count}",
                    pipelined: true);

            using var pipelineCts =
                ContextualCancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // Linking copies priority, but callers can also provide explicit
            // command deadlines and BODY inactivity limits for this pipeline.
            if (cancellationToken.GetContext<ProviderAttemptContext>() is { } attemptContext)
                pipelineCts.SetContext(attemptContext);
            if (cancellationToken.GetContext<BodyReadInactivityContext>() is { } bodyContext)
                pipelineCts.SetContext(bodyContext);
            if (cancellationToken.GetContext<DownloadPriorityContext>()?.Priority == SemaphorePriority.High)
                SetPlaybackAcquisitionContext(pipelineCts, primary,
                    orderedProviders.Where(provider => !failedProviders.Contains(provider)));
            var pipelineToken = pipelineCts.Token;
            await using (var enumerator = primary
                             .DecodedArticlesPipelinedAsync(chunk, effectiveDepth, pipelineToken)
                             .GetAsyncEnumerator(pipelineToken))
            {
                while (nextIndex < chunk.Count)
                {
                    PipelinedArticleResult result;
                    try
                    {
                        if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                        {
                            rotatePrimary = true;
                            rotationReason = "ended-early";
                            rescueFrom = nextIndex;
                            break;
                        }
                        result = enumerator.Current;
                    }
                    catch (MultiConnectionNntpClient.ConnectionAcquisitionTimeoutException e)
                        when (e.IsPlaybackReroute && nextIndex == 0)
                    {
                        // Acquisition was cancelled before any command. Retry
                        // this same chunk on a ready peer without refetching data.
                        rotatePrimary = true;
                        retryUnstartedChunk = true;
                        rotationReason = "ready-peer";
                        rescueFrom = 0;
                        break;
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        Log.Debug(e, "Pipelined ARTICLE chunk failed on primary provider {Provider}; rescuing remaining segments.",
                            primary.Host);
                        rotatePrimary = true;
                        rotationReason = e.GetType().Name;
                        if (primaryIsPlaybackBackup)
                            playback!.RecordBackupOutcome(
                                primary.Id, primary.Host, chunk[nextIndex],
                                "error", chunkTimer.ElapsedMilliseconds);
                        rescueFrom = nextIndex;
                        break;
                    }

                    if (result.Found)
                    {
                        nextIndex++;
                        consecutivePrimaryMisses = 0;
                        if (playback is not null)
                            _playbackSessionMissing.RecordHit(playback.SessionId, primary.Id);
                        _statTrust.RecordBodyOutcome(primary.Host, result.SegmentId, found: true);
                        usageTracker.RecordSuccess(primary.Id);
                        if (primaryIsPlaybackBackup)
                            playback!.RecordBackupOutcome(
                                primary.Id, primary.Host, result.SegmentId,
                                "rescued", chunkTimer.ElapsedMilliseconds);
                        yield return WrapPipelinedArticle(result, primary.Id);
                        continue;
                    }

                    _statTrust.RecordBodyOutcome(primary.Host, result.SegmentId, found: false);
                    if (primaryIsPlaybackBackup)
                        playback!.RecordBackupOutcome(
                            primary.Id, primary.Host, result.SegmentId,
                            "missing", chunkTimer.ElapsedMilliseconds);
                    missedOnPrimary = true;
                    rescueFrom = nextIndex;
                    if (nextIndex == chunk.Count - 1)
                    {
                        try
                        {
                            if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                                throw new IOException("Pipelined ARTICLE chunk returned too many responses.");
                        }
                        catch (Exception e) when (!e.IsCancellationException())
                        {
                            Log.Debug(e, "Pipelined ARTICLE chunk failed on primary provider {Provider} after its final response.",
                                primary.Host);
                            rotatePrimary = true;
                            rotationReason = e.GetType().Name;
                        }
                    }
                    break;
                }

                if (nextIndex == chunk.Count && rescueFrom == chunk.Count)
                {
                    try
                    {
                        if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                            throw new IOException("Pipelined ARTICLE chunk returned too many responses.");
                    }
                    catch (Exception e) when (!e.IsCancellationException())
                    {
                        Log.Debug(e, "Pipelined ARTICLE chunk failed on primary provider {Provider} after its final response.",
                            primary.Host);
                        rotatePrimary = true;
                        rotationReason = e.GetType().Name;
                    }
                }

                if (nextIndex < chunk.Count && rescueFrom == chunk.Count)
                    rescueFrom = nextIndex;
            }

            if (missedOnPrimary)
            {
                var missedPrimary = primary;
                var segmentId = chunk[rescueFrom];
                var rescued = await RescuePipelinedArticle(
                    segmentId,
                    new PipelinedArticleResult { SegmentId = segmentId, Found = false },
                    cancellationToken,
                    alreadyMissedProvider: missedPrimary).ConfigureAwait(false);
                if (rescued.Found)
                {
                    consecutivePrimaryMisses++;
                    if (consecutivePrimaryMisses >= PlaybackMissingRotationThreshold ||
                        (playback is not null && _playbackSessionMissing.IsDemoted(playback.SessionId, missedPrimary.Id)))
                    {
                        rotatePrimary = true;
                        rotationReason = "missing-articles";
                    }
                }
                if (rotatePrimary)
                {
                    var replacement = SelectReplacementPipelinedProvider(
                        missedPrimary, failedProviders, cancellationToken, ref reserved);
                    if (!ReferenceEquals(missedPrimary, replacement))
                        playback?.RecordProviderRotation(
                            missedPrimary.Host,
                            replacement.Host,
                            replacement.ProviderType == ProviderType.BackupOnly,
                            chunk.Count - (rescueFrom + 1),
                            rotationReason);
                    else
                        playback?.RecordPipelineReset(
                            missedPrimary.Host,
                            chunk.Count - (rescueFrom + 1),
                            rotationReason);
                    primary = replacement;
                    consecutivePrimaryMisses = 0;
                }
                yield return rescued;
                offset += rescueFrom + 1;
                continue;
            }

            if (rotatePrimary)
            {
                var failedProvider = primary;
                var replacement = SelectReplacementPipelinedProvider(
                    failedProvider, failedProviders, cancellationToken, ref reserved);
                if (!ReferenceEquals(failedProvider, replacement))
                    playback?.RecordProviderRotation(
                        failedProvider.Host,
                        replacement.Host,
                        replacement.ProviderType == ProviderType.BackupOnly,
                        chunk.Count - rescueFrom,
                        rotationReason);
                else
                    playback?.RecordPipelineReset(
                        failedProvider.Host,
                        chunk.Count - rescueFrom,
                        rotationReason);
                primary = replacement;
                consecutivePrimaryMisses = 0;
                if (retryUnstartedChunk && !ReferenceEquals(failedProvider, replacement)) continue;
            }

            for (var rescueIndex = rescueFrom; rescueIndex < chunk.Count; rescueIndex++)
            {
                var segmentId = chunk[rescueIndex];
                yield return await RescuePipelinedArticle(
                    segmentId,
                    new PipelinedArticleResult { SegmentId = segmentId, Found = false },
                    cancellationToken).ConfigureAwait(false);
            }

            offset += chunk.Count;
        }
    }

    private async Task<PipelinedBodyResult> RescuePipelinedBody(
        string segmentId,
        PipelinedBodyResult fallback,
        CancellationToken cancellationToken,
        MultiConnectionNntpClient? alreadyMissedProvider = null)
    {
        try
        {
            var rescued = await RunFromPoolWithBackup(
                (x, attemptToken) => x.DecodedBodyAsync(segmentId, attemptToken),
                cancellationToken,
                playbackSegmentId: segmentId,
                bodyOrArticleOperation: true,
                alreadyMissedProvider: alreadyMissedProvider).ConfigureAwait(false);
            return new PipelinedBodyResult
            {
                SegmentId = segmentId,
                Found = true,
                Stream = rescued.Stream,
            };
        }
        catch (UsenetArticleNotFoundException)
        {
            return fallback;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested && !e.IsCancellationException())
        {
            return new PipelinedBodyResult
            {
                SegmentId = segmentId,
                Found = false,
                Failure = e,
            };
        }
    }

    private async Task<PipelinedArticleResult> RescuePipelinedArticle(
        string segmentId,
        PipelinedArticleResult fallback,
        CancellationToken cancellationToken,
        MultiConnectionNntpClient? alreadyMissedProvider = null)
    {
        try
        {
            var rescued = await RunFromPoolWithBackup(
                (x, attemptToken) => x.DecodedArticleAsync(segmentId, attemptToken),
                cancellationToken,
                prepFallbackProbe: (x, attemptToken) =>
                    VerifyArticleExistsAsync(x, segmentId, attemptToken),
                playbackSegmentId: segmentId,
                bodyOrArticleOperation: true,
                alreadyMissedProvider: alreadyMissedProvider).ConfigureAwait(false);
            return new PipelinedArticleResult
            {
                SegmentId = segmentId,
                Found = true,
                Stream = rescued.Stream,
                ArticleHeaders = rescued.ArticleHeaders,
            };
        }
        catch (UsenetArticleNotFoundException)
        {
            return fallback;
        }
    }

    private static int ResolvePipelinedChunkSize(int depth) =>
        Math.Clamp(depth, 1, UsenetProviderConfig.MaximumPipeliningDepth);

    private static List<string> Slice(IReadOnlyList<string> items, int offset, int maxCount)
    {
        var count = Math.Min(maxCount, items.Count - offset);
        var result = new List<string>(count);
        for (var i = 0; i < count; i++) result.Add(items[offset + i]);
        return result;
    }

    /// <summary>
    /// Elapsed time attributable to one pipelined response: the gap since the
    /// previous one, not the age of the whole chunk. Chunk-relative timings
    /// would climb with position in the chunk and make every deep pipeline look
    /// like a slow provider.
    /// </summary>
    private static long TakeResponseElapsedMs(Stopwatch chunkTimer, ref long lastResponseAtMs)
    {
        var now = chunkTimer.ElapsedMilliseconds;
        var elapsed = Math.Max(0, now - lastResponseAtMs);
        lastResponseAtMs = now;
        return elapsed;
    }

    private PipelinedBodyResult WrapPipelinedBody(
        PipelinedBodyResult result,
        string host)
    {
        if (result.Stream == null) return result;
        var stream = result.Stream;
        if (bytesTracker != null)
            stream = new CountingYencStream(
                stream, bytesTracker, host, bytes => usageTracker.RecordBytes(host, bytes));
        return ReferenceEquals(stream, result.Stream) ? result : result with { Stream = stream };
    }

    private PipelinedArticleResult WrapPipelinedArticle(PipelinedArticleResult result, string host)
    {
        if (bytesTracker == null || result.Stream == null) return result;
        return result with
        {
            Stream = new CountingYencStream(
                result.Stream, bytesTracker, host, bytes => usageTracker.RecordBytes(host, bytes))
        };
    }

    private sealed record HealthPrimeProbe(
        MultiConnectionNntpClient Provider,
        int Received,
        int Found,
        bool Success);

    private sealed record BulkStatQualification(
        BulkStatPlan? Plan,
        HashSet<int> VerifiedIndexes,
        bool CanaryOnly = false)
    {
        public static readonly BulkStatQualification None = new(null, []);
    }

    private sealed record BulkStatProbe(
        MultiConnectionNntpClient Provider,
        bool[] Exists,
        bool[] Answered,
        int Received,
        int Found,
        int Missing,
        long ElapsedMs,
        long FirstResponseMs,
        long MaxResponseGapMs,
        long LaneMs,
        int Lanes,
        bool Success,
        string Status)
    {
        public double Rate => Received == 0
            ? 0
            : Received * 1000d / Math.Max(1, LaneMs);
    }

    private sealed class BulkStatPlan
    {
        public StatTail? Tail { get; private set; }

        public void EnableTailRetries(int count)
        {
            lock (_preferred)
            {
                if (_preferred.Count < 2) return;
                // Keep the four-article stream allowance. Bound larger checks
                // to the final one percent and at most one probe's worth of IDs.
                Tail = new StatTail(count, SampledStreamHealth.Value
                    ? 4 : Math.Clamp(count / 100, 1, BulkStatProbeSize));
            }
        }

        public bool HasPromotedBackups { get; }
        public bool IsPromotedBackup(MultiConnectionNntpClient provider) =>
            HasPromotedBackups && provider.ProviderType == ProviderType.BackupOnly && IsPreferred(provider);
        private readonly ConcurrentDictionary<MultiConnectionNntpClient, BulkStatProbe> _probes;
        private Dictionary<MultiConnectionNntpClient, int> _probeRanks;
        private readonly HashSet<MultiConnectionNntpClient> _preferred;
        private readonly HashSet<MultiConnectionNntpClient> _quarantined;
        private readonly ConcurrentDictionary<MultiConnectionNntpClient, BulkStatAttemptStats> _attempts = new();
        private readonly ConcurrentDictionary<MultiConnectionNntpClient, BulkStatLaneBackoff> _laneBackoffs = new();
        private readonly object _laneAdmissionLock = new();
        private readonly Dictionary<MultiConnectionNntpClient, int> _laneReservations = [];
        private TaskCompletionSource _laneAvailabilityChanged = NewLaneAvailabilitySignal();
        private readonly bool _useQualificationMetrics;
        private HealthConnectionAllocation? _connectionAllocation;
        private BulkStatPlan? _forwardedPlan;

        public BulkStatPlan(
            MultiProviderNntpClient owner,
            IReadOnlyList<BulkStatProbe> probes,
            HashSet<MultiConnectionNntpClient> preferred,
            bool useQualificationMetrics = true)
        {
            Owner = owner;
            _useQualificationMetrics = useQualificationMetrics;
            _probes = new ConcurrentDictionary<MultiConnectionNntpClient, BulkStatProbe>(
                probes.ToDictionary(x => x.Provider));
            _preferred = new HashSet<MultiConnectionNntpClient>(preferred);
            HasPromotedBackups = preferred.Any(p => p.ProviderType == ProviderType.BackupOnly);
            // A provider whose qualification probe failed or timed out gets no
            // lane traffic. Its silence keeps segments indeterminate; the
            // coordinated recovery pass gives it one bounded chance to answer,
            // and a successful late probe or recovery re-admits it.
            _quarantined = probes
                .Where(x => !x.Success)
                .Select(x => x.Provider)
                .ToHashSet();
            _probeRanks = BuildProbeRanks(probes);
        }

        private static Dictionary<MultiConnectionNntpClient, int> BuildProbeRanks(
            IEnumerable<BulkStatProbe> probes) =>
            probes
                .OrderByDescending(x => x.Success)
                .ThenByDescending(x => x.Found)
                .ThenByDescending(x => x.Rate)
                .ThenBy(x => x.Provider.Priority)
                .Select((probe, index) => new { probe.Provider, Rank = index })
                .ToDictionary(x => x.Provider, x => x.Rank);

        public bool IsQuarantined(MultiConnectionNntpClient provider)
        {
            lock (_preferred) return _quarantined.Contains(provider);
        }

        public void Quarantine(MultiConnectionNntpClient provider)
        {
            bool added;
            lock (_preferred) added = _quarantined.Add(provider);
            if (added)
            {
                Log.Information(
                    "health-stat quarantine provider={Provider} reason=bulk-attempt-failures",
                    provider.Host);
                SignalLaneAvailabilityChanged();
                Volatile.Read(ref _connectionAllocation)?.Reconcile();
            }
        }

        public void Requalify(MultiConnectionNntpClient provider)
        {
            bool removed;
            lock (_preferred) removed = _quarantined.Remove(provider);
            if (removed)
            {
                Log.Information(
                    "health-stat requalify provider={Provider}", provider.Host);
                SignalLaneAvailabilityChanged();
                Volatile.Read(ref _connectionAllocation)?.Reconcile();
            }
        }

        public MultiProviderNntpClient Owner { get; }

        public BulkStatPlan CreateReusablePlan()
        {
            lock (_preferred)
            {
                var reused = new BulkStatPlan(
                    Owner,
                    _probes.Values.ToArray(),
                    new HashSet<MultiConnectionNntpClient>(_preferred),
                    _useQualificationMetrics);
                // Forward any late probes that finish after handoff so they
                // update the active full-health plan rather than this snapshot.
                _forwardedPlan = reused;
                return reused;
            }
        }

        public IDisposable BeginConnectionAllocation(int connectionDemand)
        {
            var allocation = new HealthConnectionAllocation(Owner, this, connectionDemand);
            var existing = Interlocked.CompareExchange(
                ref _connectionAllocation, allocation, null);
            if (existing is not null)
            {
                allocation.Dispose();
                return existing;
            }

            allocation.Reconcile();
            return allocation;
        }

        public void ObserveLateProbes(
            IReadOnlyList<Task<BulkStatProbe>> probeTasks,
            int sampleSize,
            CancellationToken cancellationToken)
        {
            foreach (var probeTask in probeTasks)
                _ = ObserveLateProbeAsync(probeTask, sampleSize, cancellationToken);
        }

        private async Task ObserveLateProbeAsync(
            Task<BulkStatProbe> probeTask,
            int sampleSize,
            CancellationToken cancellationToken)
        {
            try
            {
                var probe = await probeTask.ConfigureAwait(false);
                LogBulkStatProbe(probe, sampleSize);
                AddProbe(probe);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private void AddProbe(BulkStatProbe probe)
        {
            _probes[probe.Provider] = probe;
            BulkStatPlan? forwarded;
            lock (_preferred)
            {
                var allProbes = _probes.Values.ToArray();
                var preferred = Owner.SelectPreferredStatProviders(allProbes);
                _preferred.Clear();
                _preferred.UnionWith(preferred);
                Volatile.Write(ref _probeRanks, BuildProbeRanks(allProbes));
                if (probe.Success) _quarantined.Remove(probe.Provider);
                else _quarantined.Add(probe.Provider);
                forwarded = _forwardedPlan;
            }
            Volatile.Read(ref _connectionAllocation)?.Reconcile();
            SignalLaneAvailabilityChanged();
            forwarded?.AddProbe(probe);
        }

        public (MultiConnectionNntpClient[] Probed, HashSet<MultiConnectionNntpClient> Preferred)
            SnapshotAllocationState()
        {
            var probed = _probes.Keys.ToArray();
            lock (_preferred)
                return (
                    probed,
                    _preferred
                        .Where(provider => !_quarantined.Contains(provider))
                        .ToHashSet());
        }

        public bool IsPreferred(MultiConnectionNntpClient provider)
        {
            lock (_preferred) return _preferred.Contains(provider);
        }

        public bool HasConfirmedZeroCoverage(MultiConnectionNntpClient provider)
        {
            if (!_probes.TryGetValue(provider, out var probe)) return false;
            return ShouldQuiesceHealthPrewarm(
                probe.Success,
                probe.Received,
                probe.Found);
        }

        public int ProbeRank(MultiConnectionNntpClient provider) =>
            Volatile.Read(ref _probeRanks).GetValueOrDefault(provider, int.MaxValue);

        public double Coverage(MultiConnectionNntpClient provider)
        {
            var probe = _probes.GetValueOrDefault(provider);
            return probe is { Received: > 0 } ? probe.Found / (double)probe.Received : 0;
        }

        public (int Target, int PreferredLive) GetLaneAdmission(int requestedLanes)
        {
            MultiConnectionNntpClient[] preferred;
            lock (_preferred)
                preferred = _preferred
                    .Where(provider => !_quarantined.Contains(provider))
                    .ToArray();

            var preferredLive = preferred.Sum(provider => provider.LiveConnections);
            var hasBackoff = preferred.Any(HasLaneBackoff);
            var effectiveLive = preferred.Sum(EffectiveLaneCapacity);
            var target = Math.Clamp(
                effectiveLive + (hasBackoff ? 0 : HealthLaneGrowthHeadroom),
                1,
                Math.Max(1, requestedLanes));
            return (target, preferredLive);
        }

        public double SelectionScore(MultiConnectionNntpClient provider)
        {
            var capacity = EffectiveLaneCapacity(provider);
            var committed = StatCommittedDemand(provider);
            if (!_useQualificationMetrics)
                return (committed + 1d) / capacity;

            var rate = EffectiveRate(provider);
            MultiConnectionNntpClient[] preferred;
            lock (_preferred) preferred = _preferred.ToArray();
            var fastestRate = preferred.Select(EffectiveRate).DefaultIfEmpty(1).Max();
            var speedWeight = Math.Clamp(rate / Math.Max(1, fastestRate), 0.01, 1);
            // A handful of cold canary replies is a noisy throughput estimate.
            if (HasPromotedBackups && _probes.TryGetValue(provider, out var probe) &&
                probe.Received <= BulkStatCanarySize)
                speedWeight = Math.Max(speedWeight, 0.5);
            // Partial coverage still contributes useful parallel work, but its
            // misses create a second pass on a complete peer. Include that cost
            // so a fast partial sample supplements rather than overwhelms the
            // full-coverage providers.
            var coverageWeight = Math.Clamp(
                Coverage(provider), PartialStatMinimumCoverage, 1);
            return (committed + 1d) / (capacity * speedWeight * coverageWeight);
        }

        public bool TryReserveLane(MultiConnectionNntpClient provider)
        {
            lock (_laneAdmissionLock)
            {
                var reserved = _laneReservations.GetValueOrDefault(provider);
                var limit = GetProviderLaneAdmissionLimit(provider);
                if (reserved >= limit) return false;
                _laneReservations[provider] = reserved + 1;
                return true;
            }
        }

        public void ReleaseLane(MultiConnectionNntpClient provider)
        {
            TaskCompletionSource? signal = null;
            lock (_laneAdmissionLock)
            {
                var reserved = _laneReservations.GetValueOrDefault(provider);
                if (reserved <= 1)
                    _laneReservations.Remove(provider);
                else
                    _laneReservations[provider] = reserved - 1;

                signal = _laneAvailabilityChanged;
                _laneAvailabilityChanged = NewLaneAvailabilitySignal();
            }
            signal.TrySetResult();
        }

        public async Task WaitForLaneAvailabilityAsync(CancellationToken cancellationToken)
        {
            Task signal;
            lock (_laneAdmissionLock) signal = _laneAvailabilityChanged.Task;
            var poll = Task.Delay(
                HealthProviderLaneAdmissionPollInterval, cancellationToken);
            await Task.WhenAny(signal, poll).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void RecordAttempt(
            MultiConnectionNntpClient provider,
            int attempted,
            int received,
            int found,
            int missing,
            long elapsedMs,
            bool failed,
            bool providerFaulted = true)
        {
            var stats = _attempts.GetOrAdd(provider, static _ => new BulkStatAttemptStats());
            stats.Record(attempted, received, found, missing, elapsedMs, failed, providerFaulted);

            if (failed && providerFaulted && IsPromotedBackup(provider))
                Owner._lastBackupFault[provider] = Stopwatch.GetTimestamp();

            if (failed && !providerFaulted && received > 0)
            {
                var backoff = _laneBackoffs.GetOrAdd(
                    provider, static _ => new BulkStatLaneBackoff());
                var capacity = Math.Max(
                    1, Math.Max(provider.LiveConnections, provider.ActiveConnections));
                var change = backoff.Observe(capacity, stats.Snapshot());
                if (change is { } applied)
                {
                    var operationTarget = GetLaneAdmission(int.MaxValue).Target;
                    Log.Information(
                        "health-stat lane-backoff provider={Provider} stalls={Stalls} " +
                        "batches={Batches} previous={Previous} target={Target} " +
                        "operationTarget={OperationTarget}",
                        provider.Host, applied.Stalls, applied.Batches,
                        applied.PreviousLimit, applied.NewLimit, operationTarget);
                }
            }

            // Concurrent lanes complete out of order, so "consecutive" failures
            // are not a stable signal: one older success can otherwise erase a
            // timeout storm and immediately re-admit the provider. Two faulted
            // attempts quarantine it for the rest of this bulk plan. A successful
            // late probe or coordinated recovery may still re-admit it explicitly,
            // and the next health operation starts with a fresh plan. Batches
            // that only lost a stalled socket are excluded: they say nothing
            // about the provider's ability to serve its remaining lanes.
            if (failed && providerFaulted)
            {
                if (stats.ProviderFaultCount >= QuarantineFailureThreshold)
                    Quarantine(provider);
            }
        }

        private bool HasLaneBackoff(MultiConnectionNntpClient provider) =>
            _laneBackoffs.TryGetValue(provider, out var backoff) &&
            backoff.LaneLimit.HasValue;

        private int EffectiveLaneCapacity(MultiConnectionNntpClient provider)
        {
            var live = Math.Max(1, provider.LiveConnections);
            return _laneBackoffs.TryGetValue(provider, out var backoff) &&
                   backoff.LaneLimit is { } laneLimit
                ? Math.Min(live, laneLimit)
                : live;
        }

        private int GetProviderLaneAdmissionLimit(MultiConnectionNntpClient provider)
        {
            var backoffLimit = _laneBackoffs.TryGetValue(provider, out var backoff)
                ? backoff.LaneLimit
                : null;
            return ResolveHealthProviderLaneAdmissionLimit(
                provider.LiveConnections,
                provider.LowPriorityConnectionLimit,
                backoffLimit,
                IsPromotedBackup(provider) && Owner.ConnectionBudget is not { PlaybackCreationWaiters: > 0 }
                    ? HealthLaneGrowthHeadroom
                    : HealthProviderLaneGrowthHeadroom);
        }

        private void SignalLaneAvailabilityChanged()
        {
            TaskCompletionSource signal;
            lock (_laneAdmissionLock)
            {
                signal = _laneAvailabilityChanged;
                _laneAvailabilityChanged = NewLaneAvailabilitySignal();
            }
            signal.TrySetResult();
        }

        private static TaskCompletionSource NewLaneAvailabilitySignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private double EffectiveRate(MultiConnectionNntpClient provider)
        {
            var probe = _probes.GetValueOrDefault(provider);
            var probeRate = probe?.Rate ?? 0;
            if (!_attempts.TryGetValue(provider, out var attempts)) return probeRate;

            var snapshot = attempts.Snapshot();
            if (snapshot.Received == 0 || snapshot.ElapsedMs == 0) return probeRate;
            var liveRate = snapshot.Received * 1000d / snapshot.ElapsedMs;
            var liveWeight = Math.Clamp(snapshot.Received / 256d, 0, 1);
            var blendedRate = probeRate * (1 - liveWeight) + liveRate * liveWeight;
            return snapshot.Failures == 0 ? blendedRate : blendedRate / (snapshot.Failures + 1);
        }

        public void LogSummary()
        {
            var attemptedProviders = _probes.Keys
                .Concat(_attempts.Keys)
                .Distinct()
                .OrderBy(ProbeRank)
                .ThenBy(x => x.Priority)
                .ToArray();
            foreach (var provider in attemptedProviders)
            {
                _probes.TryGetValue(provider, out var probe);
                _attempts.TryGetValue(provider, out var attempts);
                var snapshot = attempts?.Snapshot() ?? default;
                var rate = snapshot.Received > 0 && snapshot.ElapsedMs > 0
                    ? (int)Math.Round(snapshot.Received * 1000d / snapshot.ElapsedMs)
                    : probe is { Received: > 0, LaneMs: > 0 }
                        ? (int)Math.Round(probe.Rate)
                        : 0;
                Log.Information(
                    "health-stat provider-summary provider={Provider} preferred={Preferred} " +
                    "probeFound={ProbeFound}/{ProbeReceived} batches={Batches} attempted={Attempted} received={Received} " +
                    "found={Found} missing={Missing} failures={Failures} stalls={Stalls} laneMs={LaneMs} " +
                    "laneRate={StatRate}stat/s",
                    provider.Host, IsPreferred(provider), probe?.Found ?? 0, probe?.Received ?? 0,
                    snapshot.Batches, snapshot.Attempted, snapshot.Received, snapshot.Found, snapshot.Missing,
                    snapshot.Failures, snapshot.Failures - snapshot.ProviderFaults,
                    snapshot.ElapsedMs, rate);
                Owner.RecordHealthProviderStat(provider, probe, snapshot, rate, IsPreferred(provider));
            }
        }
    }

    private sealed class HealthConnectionPeakTracker(MultiProviderNntpClient owner)
    {
        private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(50);
        private int _peakLiveConnections;
        private int _peakWarmConnections;
        private int _peakActiveConnections;
        private int _peakPendingAcquisitions;
        private int _peakPendingSelections;

        public async Task SampleAsync(CancellationToken cancellationToken)
        {
            Observe();
            using var timer = new PeriodicTimer(SampleInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                    Observe();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                Observe();
            }
        }

        public void LogSummary()
        {
            var visibleMax = owner.Providers
                .Where(IsVisible)
                .Sum(provider => provider.MaxConnections);
            Log.Information(
                "health-stat connection-peak live={Live} warm={Warm} active={Active} " +
                "pendingAcquisitions={PendingAcquisitions} pendingSelections={PendingSelections} " +
                "visibleMax={VisibleMax} sampleMs={SampleMs}",
                Volatile.Read(ref _peakLiveConnections),
                Volatile.Read(ref _peakWarmConnections),
                Volatile.Read(ref _peakActiveConnections),
                Volatile.Read(ref _peakPendingAcquisitions),
                Volatile.Read(ref _peakPendingSelections),
                visibleMax,
                SampleInterval.TotalMilliseconds);
        }

        private bool IsVisible(MultiConnectionNntpClient provider) =>
            owner.IsPrimaryStatProvider(provider) ||
            (!IsBackgroundHealthCheck && provider.ProviderType == ProviderType.BackupOnly);

        private void Observe()
        {
            var live = 0;
            var warm = 0;
            var active = 0;
            var pendingAcquisitions = 0;
            var pendingSelections = 0;
            foreach (var provider in owner.Providers.Where(IsVisible))
            {
                live += provider.LiveConnections;
                warm += provider.WarmConnections;
                active += provider.ActiveConnections;
                pendingAcquisitions += provider.PendingAcquisitions;
                pendingSelections += provider.PendingSelections;
            }

            RecordPeak(ref _peakLiveConnections, live);
            RecordPeak(ref _peakWarmConnections, warm);
            RecordPeak(ref _peakActiveConnections, active);
            RecordPeak(ref _peakPendingAcquisitions, pendingAcquisitions);
            RecordPeak(ref _peakPendingSelections, pendingSelections);
        }

        private static void RecordPeak(ref int peak, int value)
        {
            var observed = Volatile.Read(ref peak);
            while (value > observed)
            {
                var previous = Interlocked.CompareExchange(ref peak, value, observed);
                if (previous == observed) return;
                observed = previous;
            }
        }
    }

    internal sealed class BulkStatLaneBackoff
    {
        private readonly object _lock = new();
        private long _nextStallThreshold = PartialStallBackoffMinimumEvents;
        private int _laneLimit;

        public int? LaneLimit
        {
            get
            {
                lock (_lock) return _laneLimit == 0 ? null : _laneLimit;
            }
        }

        public BulkStatLaneBackoffChange? Observe(
            int currentCapacity,
            BulkStatAttemptSnapshot snapshot)
        {
            var stalls = Math.Max(0, snapshot.Failures - snapshot.ProviderFaults);
            lock (_lock)
            {
                if (stalls < _nextStallThreshold || snapshot.Batches == 0)
                    return null;

                // A few isolated socket losses across a large healthy run should
                // not cost throughput. Back off only while partial stalls are at
                // least one percent of completed provider attempts.
                if (stalls * 100 < snapshot.Batches * PartialStallBackoffPercent)
                    return null;

                var previousLimit = _laneLimit == 0
                    ? Math.Max(1, currentCapacity)
                    : Math.Min(_laneLimit, Math.Max(1, currentCapacity));
                var minimum = Math.Min(
                    PartialStallBackoffMinimumLanes, previousLimit);
                var newLimit = Math.Max(
                    minimum,
                    (previousLimit * PartialStallBackoffNumerator +
                     PartialStallBackoffDenominator - 1) /
                    PartialStallBackoffDenominator);

                _nextStallThreshold = Math.Max(
                    _nextStallThreshold * 2, stalls + 1);
                if (newLimit >= previousLimit)
                {
                    _laneLimit = previousLimit;
                    return null;
                }

                _laneLimit = newLimit;
                return new BulkStatLaneBackoffChange(
                    previousLimit, newLimit, stalls, snapshot.Batches);
            }
        }
    }

    internal readonly record struct BulkStatLaneBackoffChange(
        int PreviousLimit,
        int NewLimit,
        long Stalls,
        long Batches);

    private sealed class HealthConnectionAllocation(
        MultiProviderNntpClient owner,
        BulkStatPlan plan,
        int connectionDemand) : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<MultiConnectionNntpClient, IDisposable> _suspensions = [];
        private IDisposable? _recoveryReservation;
        private int _reservedRecoveryConnections;
        private int _reclaimed;
        private bool _disposed;

        public void Reconcile()
        {
            lock (_lock)
            {
                if (_disposed) return;

                var (probed, preferred) = plan.SnapshotAllocationState();
                // With no confirmed coverage, retain every provider for the
                // normal fallback search rather than guessing which pool to cut.
                if (preferred.Count == 0) return;

                EnsureRecoveryReserve(probed, preferred);

                foreach (var provider in probed.Where(preferred.Contains))
                {
                    if (_suspensions.Remove(provider, out var suspension))
                    {
                        suspension.Dispose();
                        _ = RestoreWarmProviderAsync(provider);
                    }
                }

                var usefulTarget = Math.Min(
                    Math.Max(1, connectionDemand),
                    Math.Min(
                        preferred.Sum(provider => provider.MaxConnections),
                        Math.Max(1,
                            owner.ApplicationConnectionLimit - _reservedRecoveryConnections)));
                var preferredLive = preferred.Sum(provider => provider.LiveConnections);
                var totalLive = owner.TotalLiveConnections;
                var globalHeadroom = Math.Max(
                    0,
                    owner.ApplicationConnectionLimit - totalLive - _reservedRecoveryConnections);
                var reclaimNeeded = Math.Max(0, usefulTarget - preferredLive - globalHeadroom);

                foreach (var provider in probed
                             .Where(provider => !preferred.Contains(provider))
                             .OrderByDescending(provider => provider.IdleConnections))
                {
                    if (_suspensions.ContainsKey(provider)) continue;
                    var quiesce = plan.HasConfirmedZeroCoverage(provider);
                    try
                    {
                        // A provider quarantined after a zero-response probe is
                        // intentionally kept out of primary lanes, but its final
                        // recovery pass must not be forced through one socket.
                        // Healthy zero-coverage providers retain the smaller
                        // reclamation floor so normal lane/backup capacity is
                        // unaffected.
                        var retainedFloor = plan.IsQuarantined(provider)
                            ? HealthQuarantinedRecoveryIdleFloor
                            : HealthReclamationIdleFloor;
                        var reclaimable = Math.Max(
                            0, provider.IdleConnections - retainedFloor);
                        var requested = Math.Min(reclaimNeeded, reclaimable);
                        // A successful 0/N probe proves this release cannot use the
                        // provider. Stop its speculative setup even when no sockets
                        // need reclaiming so the bounded handshake quota turns over
                        // to providers that actually carry the release. Failed or
                        // partial probes remain eligible for recovery and are only
                        // suspended when capacity must be reclaimed.
                        if (requested == 0 && !quiesce) continue;

                        var retained = provider.IdleConnections - requested;
                        var suspension = provider.SuspendPrewarming(retained, out var reclaimed);
                        _suspensions.Add(provider, suspension);
                        _reclaimed += reclaimed;
                        reclaimNeeded = Math.Max(0, reclaimNeeded - reclaimed);
                        Log.Information(
                            "health-stat allocation provider={Provider} action={Action} retained={Retained} " +
                            "reclaimed={Reclaimed} remainingDemand={RemainingDemand} live={Live} idle={Idle}",
                            provider.Host, quiesce ? "quiesce" : "reclaim",
                            retained, reclaimed, reclaimNeeded,
                            provider.LiveConnections, provider.IdleConnections);
                    }
                    catch (ObjectDisposedException)
                    {
                        // Provider reload can retire this graph while a late
                        // probe joins it. The replacement graph owns new pools.
                    }
                }
            }
        }

        private void EnsureRecoveryReserve(
            IReadOnlyCollection<MultiConnectionNntpClient> probed,
            IReadOnlySet<MultiConnectionNntpClient> preferred)
        {
            var budget = owner.ConnectionBudget;
            if (_recoveryReservation is not null || budget is null) return;

            var reserveTarget = Math.Min(
                HealthRecoveryConnectionReserve,
                Math.Min(
                    Math.Max(0, owner.ApplicationConnectionLimit - 1),
                    owner.Providers
                        .Where(provider => provider.ProviderType == ProviderType.BackupOnly && !preferred.Contains(provider))
                        .Where(provider => !provider.IsTripped)
                        .Where(provider => !owner.IsOverLimit(provider))
                        .Sum(provider => provider.MaxConnections)));
            if (reserveTarget == 0) return;

            var trimNeeded = Math.Max(
                0, reserveTarget - budget.AvailableStandardCapacity);
            var candidates = probed
                .Where(provider => provider.ProviderType != ProviderType.BackupOnly)
                .OrderBy(provider => preferred.Contains(provider) ? 1 : 0)
                .ThenBy(provider => preferred.Contains(provider)
                    ? plan.Coverage(provider)
                    : 0)
                .ThenByDescending(provider => provider.IdleConnections)
                .ToArray();

            TrimCandidates(HealthReclamationIdleFloor);

            if (!budget.TryReserveStandardCapacity(
                    reserveTarget, out var reservation))
            {
                Log.Warning(
                    "health-stat recovery-reserve action=failed requested={Requested} " +
                    "availableStandard={AvailableStandard}",
                    reserveTarget, budget.AvailableStandardCapacity);
                return;
            }

            _recoveryReservation = reservation;
            _reservedRecoveryConnections = reserveTarget;
            Log.Information(
                "health-stat recovery-reserve action=reserved connections={Connections}",
                reserveTarget);
            return;

            void TrimCandidates(int retainedFloor)
            {
                foreach (var provider in candidates)
                {
                    if (trimNeeded == 0) return;
                    var reclaimable = Math.Max(
                        0, provider.IdleConnections - retainedFloor);
                    var requested = Math.Min(trimNeeded, reclaimable);
                    if (requested == 0) continue;

                    var retained = provider.IdleConnections - requested;
                    var reclaimed = provider.TrimIdleConnections(retained);
                    trimNeeded = Math.Max(0, trimNeeded - reclaimed);
                    Log.Information(
                        "health-stat recovery-reserve provider={Provider} action=trim " +
                        "retained={Retained} reclaimed={Reclaimed} remaining={Remaining}",
                        provider.Host, retained, reclaimed, trimNeeded);
                }
            }
        }

        public void Dispose()
        {
            MultiConnectionNntpClient[] restore;
            IDisposable? recoveryReservation;
            int reclaimed;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                restore = _suspensions.Keys.ToArray();
                foreach (var suspension in _suspensions.Values)
                    suspension.Dispose();
                _suspensions.Clear();
                recoveryReservation = _recoveryReservation;
                _recoveryReservation = null;
                _reservedRecoveryConnections = 0;
                reclaimed = _reclaimed;
            }

            // Don't strand the primary pools below their configured capacity
            // when the application cap is shared across overcommitted accounts.
            var keepIdle = SampledQueueHealth.Value > 0
                ? Math.Max(0L, owner.ApplicationConnectionLimit -
                    owner.Providers.Where(owner.IsPrimaryStatProvider).Sum(p => (long)p.MaxConnections))
                : 0;
            foreach (var provider in owner.Providers
                         .Where(p => p.ProviderType == ProviderType.BackupOnly)
                         .OrderByDescending(plan.IsPromotedBackup))
            {
                var retain = (int)Math.Min(keepIdle, provider.IdleConnections);
                if (retain == 0) provider.CloseIdleConnections();
                else provider.TrimIdleConnections(retain);
                keepIdle -= retain;
            }
            recoveryReservation?.Dispose();

            foreach (var provider in restore)
                _ = RestoreWarmProviderAsync(provider);

            Log.Information(
                "health-stat allocation action=restore providers={Providers} reclaimed={Reclaimed} blocking=False",
                restore.Length, reclaimed);
        }

        private static async Task RestoreWarmProviderAsync(MultiConnectionNntpClient provider)
        {
            var target = provider.PersistentIdleConnectionTarget;
            if (target == 0) return;

            try
            {
                await provider.PrewarmAsync(target, SigtermUtil.GetCancellationToken())
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (
                SigtermUtil.GetCancellationToken().IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                Log.Debug(e,
                    "Could not restore warm NNTP connections for provider={Provider} target={Target}",
                    provider.Host, target);
            }
        }
    }

    private void RecordHealthProviderStat(
        MultiConnectionNntpClient provider,
        BulkStatProbe? probe,
        BulkStatAttemptSnapshot snapshot,
        long rate,
        bool preferred)
    {
        usageTracker.RecordHealthProviderStat(new HealthProviderStat(
            provider.Id,
            provider.Host,
            preferred,
            probe?.Found ?? 0,
            probe?.Received ?? 0,
            snapshot.Batches,
            snapshot.Attempted,
            snapshot.Received,
            snapshot.Found,
            snapshot.Missing,
            snapshot.Failures,
            snapshot.ElapsedMs,
            rate,
            probe?.Status));
    }

    internal sealed class BulkStatAttemptStats
    {
        private long _attempted;
        private long _batches;
        private long _elapsedMs;
        private long _failures;
        private long _providerFaults;
        private long _found;
        private long _missing;
        private long _received;

        public long FailureCount => Interlocked.Read(ref _failures);

        /// <summary>
        /// Failed batches that reflect on the provider itself, excluding the
        /// ones that only lost a stalled connection.
        /// </summary>
        public long ProviderFaultCount => Interlocked.Read(ref _providerFaults);

        public void Record(
            int attempted,
            int received,
            int found,
            int missing,
            long elapsedMs,
            bool failed,
            bool providerFaulted = true)
        {
            Interlocked.Increment(ref _batches);
            Interlocked.Add(ref _attempted, attempted);
            Interlocked.Add(ref _received, received);
            Interlocked.Add(ref _found, found);
            Interlocked.Add(ref _missing, missing);
            Interlocked.Add(ref _elapsedMs, elapsedMs);
            if (failed)
            {
                Interlocked.Increment(ref _failures);
                if (providerFaulted) Interlocked.Increment(ref _providerFaults);
            }
        }

        public BulkStatAttemptSnapshot Snapshot() => new(
            Interlocked.Read(ref _batches),
            Interlocked.Read(ref _attempted),
            Interlocked.Read(ref _received),
            Interlocked.Read(ref _found),
            Interlocked.Read(ref _missing),
            Interlocked.Read(ref _failures),
            Interlocked.Read(ref _elapsedMs),
            Interlocked.Read(ref _providerFaults));
    }

    internal readonly record struct BulkStatAttemptSnapshot(
        long Batches,
        long Attempted,
        long Received,
        long Found,
        long Missing,
        long Failures,
        long ElapsedMs,
        long ProviderFaults = 0);

    private sealed class OffsetProgress(IProgress<int> target, int offset) : IProgress<int>
    {
        public void Report(int value) => target.Report(offset + value);
    }

    private sealed class PlaybackSessionMissingTracker(
        int threshold,
        TimeSpan sessionLifetime,
        int maxSessions)
    {
        private readonly object _lock = new();
        private readonly Dictionary<Guid, SessionState> _sessions = new();

        public void RecordHit(Guid sessionId, string providerId)
        {
            lock (_lock)
            {
                if (!_sessions.TryGetValue(sessionId, out var session)) return;
                session.LastTouched = DateTimeOffset.UtcNow;
                session.ConsecutiveMisses.Remove(providerId);
            }
        }

        public bool RecordRescuedMiss(Guid sessionId, string providerId)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                PruneExpiredLocked(now);
                if (!_sessions.TryGetValue(sessionId, out var session))
                {
                    if (_sessions.Count >= maxSessions)
                        EvictOldestLocked();
                    session = new SessionState(now);
                    _sessions[sessionId] = session;
                }
                else
                {
                    session.LastTouched = now;
                }

                if (session.DemotionRanks.ContainsKey(providerId))
                    return true;

                var misses = session.ConsecutiveMisses.GetValueOrDefault(providerId) + 1;
                session.ConsecutiveMisses[providerId] = misses;
                if (misses < threshold)
                    return false;

                session.DemotionRanks[providerId] = ++session.NextDemotionRank;
                return true;
            }
        }

        public int GetDemotionRank(Guid sessionId, string providerId)
        {
            var now = DateTimeOffset.UtcNow;
            lock (_lock)
            {
                if (!_sessions.TryGetValue(sessionId, out var session))
                    return 0;
                if (now - session.LastTouched > sessionLifetime)
                {
                    _sessions.Remove(sessionId);
                    return 0;
                }
                session.LastTouched = now;
                return session.DemotionRanks.GetValueOrDefault(providerId);
            }
        }

        public bool IsDemoted(Guid sessionId, string providerId) =>
            GetDemotionRank(sessionId, providerId) > 0;

        private void PruneExpiredLocked(DateTimeOffset now)
        {
            List<Guid>? expired = null;
            foreach (var (id, state) in _sessions)
            {
                if (now - state.LastTouched > sessionLifetime)
                    (expired ??= []).Add(id);
            }
            if (expired is null) return;
            foreach (var id in expired)
                _sessions.Remove(id);
        }

        private void EvictOldestLocked()
        {
            Guid? oldestId = null;
            var oldestTime = DateTimeOffset.MaxValue;
            foreach (var (id, state) in _sessions)
            {
                if (state.LastTouched < oldestTime)
                {
                    oldestTime = state.LastTouched;
                    oldestId = id;
                }
            }
            if (oldestId is { } idToRemove)
                _sessions.Remove(idToRemove);
        }

        private sealed class SessionState(DateTimeOffset now)
        {
            public DateTimeOffset LastTouched { get; set; } = now;
            public int NextDemotionRank { get; set; }
            public Dictionary<string, int> ConsecutiveMisses { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, int> DemotionRanks { get; } = new(StringComparer.Ordinal);
        }
    }

    public override void Dispose()
    {
        foreach (var provider in providers)
            provider.Dispose();
        GC.SuppressFinalize(this);
    }
}
