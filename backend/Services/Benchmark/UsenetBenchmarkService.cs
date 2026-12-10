using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Config;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Websocket;
using Serilog;
using UsenetSharp.Models;

namespace NzbWebDAV.Services.Benchmark;

/// <summary>
/// Measures real download speed, playback startup, health STAT pipelining, and
/// latency against a single provider and recommends connection counts or pipeline
/// depths.
///
/// Safety model — the test never disrupts normal operation or usage accounting:
///   • It opens its own ad-hoc connections via <see cref="UsenetStreamingClient.CreateNewConnection"/>,
///     bypassing the shared connection pool, byte tracker and metrics writer.
///   • It probes a few steps above the configured max but stops the instant the
///     provider refuses another connection (the classic 502 "too many connections"),
///     treating that as the real ceiling.
///   • Every level is byte- and time-bounded, and the whole run honours the
///     caller's cancellation token (closing the modal aborts it cleanly).
/// </summary>
public sealed class UsenetBenchmarkService
{
    // Rough average decoded article size; used to scale how much data each level
    // transfers so even high connection counts move enough bytes to measure.
    private const long ArticleBytesEstimate = 750_000;

    // Never open more than this many sockets at once, regardless of provider/config.
    private const int HardConnectionCeiling = 200;
    private const int LowConfigProbeCeiling = 24;
    private const int MaxConcurrentConnectBatch = 4;
    private const long UnlimitedSweepHardBytesFloor = 1_000_000_000;
    private const double PlateauImprovementThreshold = 1.05;
    private const int PlateauStopSteps = 2;
    private const double PlaybackPipeliningMinRelativeGain = 0.15;
    private const double PlaybackPipeliningMinAbsoluteSavingsMs = 100.0;
    private const double PlaybackPipeliningMaxFirstSegmentRegression = 1.05;
    private const double HealthRoundLatencyBudgetMultiplier = 5;
    private static readonly TimeSpan HealthRoundFixedBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxHealthRoundTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MinHealthInactivityTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxHealthInactivityTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartupTrialTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CandidateProbeTimeout = TimeSpan.FromSeconds(3);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly WebsocketManager _websocketManager;
    private readonly Func<BenchmarkMode, BenchmarkProfile, CancellationToken, Task<List<List<string>>>> _candidateCorpusFactory;
    private readonly Func<UsenetProviderConfig.ConnectionDetails, CancellationToken, ValueTask<INntpClient>> _connectionFactory;

    public UsenetBenchmarkService(WebsocketManager websocketManager, BenchmarkCorpusProvider corpus)
        : this(
            websocketManager,
            async (mode, profile, ct) => mode switch
            {
                BenchmarkMode.Health => await corpus.GetHealthCandidatePoolsAsync(profile.HealthStatSegments, ct).ConfigureAwait(false),
                BenchmarkMode.Startup => await corpus.GetStartupCandidatePoolsAsync(
                    profile.StartupSegments * Math.Max(1, profile.StartupRounds) * (1 + profile.PipelineDepths.Length), ct).ConfigureAwait(false),
                _ => WrapSinglePool(await corpus.GetSegmentPoolAsync(profile.MaxCorpusSegments, ct).ConfigureAwait(false)),
            },
            UsenetStreamingClient.CreateNewConnection)
    {
    }

    internal UsenetBenchmarkService(
        WebsocketManager websocketManager,
        Func<BenchmarkMode, BenchmarkProfile, CancellationToken, Task<List<string>>> corpusFactory,
        Func<UsenetProviderConfig.ConnectionDetails, CancellationToken, ValueTask<INntpClient>> connectionFactory)
        : this(
            websocketManager,
            async (mode, profile, ct) => WrapSinglePool(await corpusFactory(mode, profile, ct).ConfigureAwait(false)),
            connectionFactory)
    {
    }

    internal UsenetBenchmarkService(
        WebsocketManager websocketManager,
        Func<BenchmarkMode, BenchmarkProfile, CancellationToken, Task<List<List<string>>>> candidateCorpusFactory,
        Func<UsenetProviderConfig.ConnectionDetails, CancellationToken, ValueTask<INntpClient>> connectionFactory)
    {
        _websocketManager = websocketManager;
        _candidateCorpusFactory = candidateCorpusFactory;
        _connectionFactory = connectionFactory;
    }

    private static List<List<string>> WrapSinglePool(List<string> pool) =>
        pool.Count > 0 ? [pool] : [];

    public async Task<BenchmarkResult> RunAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        int configuredMaxConnections,
        BenchmarkIntensity intensity,
        BenchmarkMode mode,
        CancellationToken ct,
        bool isMetered = false,
        Action<BenchmarkProgressUpdate>? onProgress = null)
    {
        var profile = BenchmarkProfile.For(intensity);
        var result = new BenchmarkResult
        {
            StartupOnly = mode == BenchmarkMode.Startup,
            HealthOnly = mode == BenchmarkMode.Health,
        };
        var completed = false;
        void ReportStep(string phase, string status, int percent, int? currentConnections) =>
            Report(phase, status, percent, result, currentConnections, onProgress);
        try
        {
            var cursor = new int[1]; // shared round-robin index into the segment pool

            // 1) Latency — also doubles as a connectivity/credentials check, and
            //    the same socket probes candidate releases for Health/Startup so
            //    secondary/backup providers don't get stuck on a release only on
            //    another backbone.
            List<string> pool;
            ReportStep("latency", "Measuring latency…", 5, null);
            var probeConn = await _connectionFactory(provider, ct).ConfigureAwait(false);
            try
            {
                result.Latency = await MeasureLatencyAsync(probeConn, profile.LatencySamples, ct).ConfigureAwait(false);

                // 2) Corpus — real message-ids to download or STAT.
                ReportStep("corpus", "Gathering test articles…", 12, null);
                var candidates = await _candidateCorpusFactory(mode, profile, ct).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    pool = [];
                }
                else if (candidates.Count == 1 || mode == BenchmarkMode.Speed)
                {
                    pool = candidates[0];
                }
                else
                {
                    pool = await SelectAvailableCandidateAsync(probeConn, candidates, mode, profile, ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                SafeDispose(probeConn);
            }

            if (pool.Count == 0)
            {
                result.ThroughputTested = false;
                result.Warnings.Add(mode == BenchmarkMode.Health
                    ? "No stored article ids were available for a mixed STAT benchmark. Import something first, then re-run."
                    : "No downloaded articles were available to measure speed, so only latency was tested. " +
                      "Download something first, then re-run to get a connection recommendation.");
                ReportStep("done", "Done — latency only.", 100, null);
                completed = true;
                return result;
            }

            result.ThroughputTested = true;
            if (mode == BenchmarkMode.Speed && pool.Count < 200)
                result.Warnings.Add("Only a small pool of test articles was available, so speed numbers may be a little noisy.");

            if (mode == BenchmarkMode.Health)
            {
                result.HealthPipelining = await MeasureHealthPipeliningAsync(
                    provider, pool, profile, result.Latency?.AvgMs ?? 0, result, onProgress, ct).ConfigureAwait(false);
                ReportStep("done", "Done.", 100, null);
                completed = true;
                return result;
            }

            if (mode == BenchmarkMode.Startup)
            {
                ReportStep("startup", "Measuring playback startup…", 30, null);
                result.Startup = await MeasureStartupAsync(
                    provider, configuredMaxConnections, pool, profile,
                    bytes => result.DataUsedBytes += bytes, result.Warnings, ct).ConfigureAwait(false);
                ReportStep("done", "Done.", 100, null);
                completed = true;
                return result;
            }

            // 3) Throughput sweep — climb connection counts until the knee, plateau, or cap.
            // Reuse healthy sockets across ascending levels so the test avoids
            // tearing down and reopening hundreds of TLS+AUTH handshakes.
            var levels = BuildLevels(configuredMaxConnections, profile, isMetered);
            var sweepByteBudget = isMetered
                ? profile.HardTotalBytes
                : Math.Max(profile.HardTotalBytes * 4, UnlimitedSweepHardBytesFloor);
            int? providerCap = null;
            var bestMbps = 0d;
            var flatSteps = 0;
            var openConnections = new List<INntpClient>();
            try
            {
                for (var i = 0; i < levels.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var level = levels[i];

                    if (result.DataUsedBytes >= sweepByteBudget)
                    {
                        result.Warnings.Add(isMetered
                            ? "Stopped at the metered-account benchmark data limit before testing every connection level."
                            : "Reached the benchmark data safety ceiling before testing every connection level.");
                        break;
                    }

                    ReportStep("sweep", $"Testing {level} connection{(level == 1 ? "" : "s")}…",
                        ProgressPercent(15, 92, i, levels.Count), level);

                    var needed = level - openConnections.Count;
                    if (needed > 0)
                    {
                        var added = await OpenAdditionalConnectionsAsync(provider, needed, ct).ConfigureAwait(false);
                        openConnections.AddRange(added);
                    }

                    if (openConnections.Count == 0)
                    {
                        if (result.Sweep.Count > 0)
                        {
                            providerCap ??= result.Sweep[^1].Connections;
                            result.Warnings.Add(
                                $"Could not open connections for the {level}-connection step, so the test stopped at {providerCap}.");
                        }
                        else
                        {
                            result.Warnings.Add("Could not open any benchmark connections for the throughput sweep.");
                        }

                        break;
                    }

                    var testedConnections = openConnections.Count;
                    var hitCap = testedConnections < level;
                    var alreadyMeasured = result.Sweep.Any(p => p.Connections == testedConnections);

                    if (!alreadyMeasured)
                    {
                        var minTargetBytes = TargetBytes(testedConnections, profile, isMetered);
                        var maxTargetBytes = isMetered
                            ? minTargetBytes
                            : Math.Max(minTargetBytes, profile.PerLevelMaxBytes);
                        var minDuration = isMetered ? TimeSpan.Zero : profile.PerLevelMinDuration;

                        var sample = await MeasureThroughputAsync(
                            openConnections, pool, cursor, minTargetBytes, maxTargetBytes,
                            minDuration, profile.PerLevelMaxDuration, ct).ConfigureAwait(false);
                        result.DataUsedBytes += sample.Bytes;

                        result.Sweep.Add(new BenchmarkSweepPoint
                        {
                            Connections = testedConnections,
                            MbPerSec = Math.Round(sample.MbPerSec, 2),
                        });
                        ReportStep("sweep", $"{testedConnections} conn → {sample.MbPerSec:0.0} MB/s",
                            ProgressPercent(15, 92, i + 1, levels.Count), testedConnections);

                        if (sample.MbPerSec > bestMbps * PlateauImprovementThreshold)
                        {
                            bestMbps = sample.MbPerSec;
                            flatSteps = 0;
                        }
                        else if (testedConnections >= 8 && bestMbps > 0)
                        {
                            flatSteps++;
                        }
                    }

                    if (hitCap)
                    {
                        // Provider refused the full count — that's the real limit.
                        providerCap = testedConnections;
                        result.Warnings.Add(testedConnections < configuredMaxConnections
                            ? $"Provider capped connections at {testedConnections} (configured {configuredMaxConnections})."
                            : $"Provider capped connections at {testedConnections}.");
                        break;
                    }

                    if (flatSteps >= PlateauStopSteps)
                        break;
                }
            }
            finally
            {
                foreach (var conn in openConnections) SafeDispose(conn);
                openConnections.Clear();
            }

            result.ProviderConnectionCap = providerCap;
            result.RecommendedConnections = DetectKnee(result.Sweep, providerCap);

            ReportStep("done", "Done.", 100, null);
            completed = true;
            return result;
        }
        finally
        {
            if (!completed)
                ReportStep("done", "Stopped.", 100, null);
        }
    }

    // ---- Phases ----------------------------------------------------------

    private static async Task<BenchmarkLatency> MeasureLatencyAsync(
        INntpClient conn, int samples, CancellationToken ct)
    {
        await conn.DateAsync(ct).ConfigureAwait(false); // warm-up; excludes TLS/first-command setup
        var measured = new List<double>(samples);
        for (var i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            await conn.DateAsync(ct).ConfigureAwait(false);
            sw.Stop();
            measured.Add(sw.Elapsed.TotalMilliseconds);
        }

        return new BenchmarkLatency
        {
            MinMs = Math.Round(measured.Min(), 1),
            AvgMs = Math.Round(measured.Average(), 1),
            Samples = measured.Count,
        };
    }

    private static async Task<List<string>> SelectAvailableCandidateAsync(
        INntpClient conn,
        IReadOnlyList<List<string>> candidates,
        BenchmarkMode mode,
        BenchmarkProfile profile,
        CancellationToken ct)
    {
        List<string>? partialMatch = null;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (candidate.Count == 0) continue;

            var firstExists = await TryProbeArticleExistsAsync(conn, candidate[0], ct).ConfigureAwait(false);
            if (firstExists is null)
                break; // connection faulted during probe; fall back to best match or first candidate
            if (!firstExists.Value)
                continue;

            if (mode == BenchmarkMode.Health)
                return candidate;

            // For startup, prefer a release where both the baseline leading
            // segment and the first pipelined slice's leading segment exist.
            var segmentCount = Math.Min(candidate.Count, profile.StartupSegments);
            if (candidate.Count < segmentCount * 2)
                return candidate;

            partialMatch ??= candidate;
            var secondSliceExists = await TryProbeArticleExistsAsync(conn, candidate[segmentCount], ct)
                .ConfigureAwait(false);
            if (secondSliceExists is null)
                break;
            if (secondSliceExists.Value)
                return candidate;
        }

        return partialMatch ?? candidates[0];
    }

    private static async Task<bool?> TryProbeArticleExistsAsync(
        INntpClient conn,
        string segmentId,
        CancellationToken ct)
    {
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(CandidateProbeTimeout);
        try
        {
            var response = await conn.StatAsync(segmentId, probeCts.Token).ConfigureAwait(false);
            return response.ResponseType == UsenetResponseType.ArticleExists;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Debug(e, "Candidate corpus STAT probe failed; falling back to default candidate.");
            return null;
        }
    }

    private async Task<BenchmarkHealthPipelining> MeasureHealthPipeliningAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        IReadOnlyList<string> pool,
        BenchmarkProfile profile,
        double latencyMs,
        BenchmarkResult benchmarkResult,
        Action<BenchmarkProgressUpdate>? onProgress,
        CancellationToken ct)
    {
        // One known miss is sufficient to verify negative STAT handling without
        // letting slow misses dominate the bulk path. Reserve space for it inside
        // HealthStatSegments so power-of-two depths (64/128) divide evenly instead
        // of leaving a 1-article tail batch.
        var knownMissingCount = pool.Count > 0 ? 1 : 0;
        var realCount = Math.Min(Math.Max(0, profile.HealthStatSegments - knownMissingCount), pool.Count);
        var knownMissing = Enumerable.Range(0, knownMissingCount)
            .Select(i => $"nzbdav-health-benchmark-{Guid.NewGuid():N}-{i}@invalid.local")
            .ToArray();
        var knownMissingSet = knownMissing.ToHashSet(StringComparer.Ordinal);
        var ids = pool.Take(realCount).Concat(knownMissing).ToList();
        Shuffle(ids);

        var result = new BenchmarkHealthPipelining
        {
            ArticlesPerRound = ids.Count,
            Rounds = profile.HealthStatRounds,
            KnownMissingArticles = knownMissingCount,
        };
        var samples = new List<HealthDepthSample>(profile.HealthPipelineDepths.Length);

        for (var i = 0; i < profile.HealthPipelineDepths.Length; i++)
        {
            var depth = profile.HealthPipelineDepths[i];
            Report("health-pipelining", $"Testing health STAT depth {depth}…",
                ProgressPercent(20, 92, i, profile.HealthPipelineDepths.Length), benchmarkResult, null, onProgress);
            var roundTimeout = ResolveHealthRoundTimeout(
                profile.HealthStatRoundTimeout, latencyMs, ids.Count, depth);
            var inactivityTimeout = ResolveHealthResponseInactivityTimeout(latencyMs, roundTimeout);
            var sample = await MeasureHealthDepthAsync(
                provider, ids, knownMissingSet, depth, profile.HealthStatRounds,
                roundTimeout, inactivityTimeout, ct).ConfigureAwait(false);
            samples.Add(sample);
            result.Tested.Add(sample.Point);
        }

        // The lowest depth that completed every repeated round is the correctness
        // reference. Faster depths must return exactly the same existence vector.
        var reference = samples
            .Where(x => x.Point.Reliable && x.Fingerprint is not null)
            .OrderBy(x => x.Point.Depth)
            .FirstOrDefault();
        if (reference is not null)
        {
            foreach (var sample in samples.Where(x => x.Point.Reliable && x.Fingerprint is not null))
            {
                if (sample.Fingerprint!.AsSpan().SequenceEqual(reference.Fingerprint!)) continue;
                sample.Point.Reliable = false;
                sample.Point.Failure = $"Results disagreed with reliable depth {reference.Point.Depth}.";
            }
        }

        if (reference is not null && reference.Point.Found == 0)
        {
            result.Reliable = false;
            result.RecommendedDepth = 0;
            benchmarkResult.Warnings.Add(
                "None of the test articles were found on this provider, so mixed STAT pipelining reliability " +
                "could not be verified. Download or check a release available on this provider, then re-run.");
            return result;
        }

        var recommendation = HealthPipelineRecommendation.Select(result.Tested);
        result.Reliable = recommendation.HasValue;
        result.RecommendedDepth = recommendation ?? 0;
        if (!recommendation.HasValue)
        {
            benchmarkResult.Warnings.Add(reference is { Point.Depth: 1 }
                ? "Only non-pipelined STAT (depth 1) completed reliably; no pipelined depth passed. Do not enable health pipelining for this provider."
                : "No STAT pipeline depth completed every round reliably. Do not enable health pipelining for this provider.");
        }

        return result;
    }

    internal static TimeSpan ResolveHealthRoundTimeout(
        TimeSpan minimumTimeout,
        double latencyMs,
        int requestCount,
        int depth)
    {
        if (latencyMs <= 0 || requestCount <= 0)
            return minimumTimeout;

        var batches = Math.Max(1, (requestCount + Math.Max(1, depth) - 1) / Math.Max(1, depth));
        var estimated = TimeSpan.FromMilliseconds(
            batches * latencyMs * HealthRoundLatencyBudgetMultiplier +
            HealthRoundFixedBudget.TotalMilliseconds);
        if (estimated < minimumTimeout) return minimumTimeout;
        return estimated > MaxHealthRoundTimeout ? MaxHealthRoundTimeout : estimated;
    }

    internal static TimeSpan ResolveHealthResponseInactivityTimeout(
        double latencyMs,
        TimeSpan roundTimeout)
    {
        var estimatedMs = latencyMs > 0
            ? latencyMs * 10 + 2_000
            : MinHealthInactivityTimeout.TotalMilliseconds;
        var clampedMs = Math.Clamp(
            estimatedMs,
            MinHealthInactivityTimeout.TotalMilliseconds,
            MaxHealthInactivityTimeout.TotalMilliseconds);
        var timeout = TimeSpan.FromMilliseconds(clampedMs);
        return timeout > roundTimeout ? roundTimeout : timeout;
    }

    private async Task<HealthDepthSample> MeasureHealthDepthAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        IReadOnlyList<string> ids,
        IReadOnlySet<string> knownMissing,
        int depth,
        int requiredRounds,
        TimeSpan roundTimeout,
        TimeSpan responseInactivityTimeout,
        CancellationToken ct)
    {
        var point = new BenchmarkHealthPipeliningPoint
        {
            Depth = depth,
            RequiredRounds = requiredRounds,
        };
        bool[]? fingerprint = null;
        var totalElapsedMs = 0d;
        INntpClient? connection = null;
        try
        {
            connection = await TryOpenConnectionAsync(provider, ct).ConfigureAwait(false);
            if (connection is null)
            {
                point.Errors = 1;
                point.Failure = "Could not open a benchmark connection.";
                return new HealthDepthSample(point, null);
            }

            for (var round = 0; round < requiredRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                var ordered = Rotate(ids, round * Math.Max(1, ids.Count / requiredRounds));
                var byId = new Dictionary<string, bool>(ids.Count, StringComparer.Ordinal);
                using var roundCts = ContextualCancellationTokenSource.CreateLinkedTokenSource(ct);
                roundCts.SetContext(new ProviderAttemptContext(
                    AcquisitionTimeout: roundTimeout,
                    CommandTimeout: roundTimeout,
                    ResponseInactivityTimeout: responseInactivityTimeout));
                roundCts.CancelAfter(roundTimeout);
                var stopwatch = Stopwatch.StartNew();
                point.Requests += ordered.Count;
                try
                {
                    var responseIndex = 0;
                    await foreach (var response in connection.StatsPipelinedAsync(ordered, depth, roundCts.Token)
                                       .WithCancellation(roundCts.Token).ConfigureAwait(false))
                    {
                        if (responseIndex >= ordered.Count ||
                            !string.Equals(response.SegmentId, ordered[responseIndex], StringComparison.Ordinal))
                            throw new InvalidDataException("Provider returned an out-of-order STAT response.");
                        if (!byId.TryAdd(response.SegmentId, response.Exists))
                            throw new InvalidDataException("Provider returned a duplicate STAT response.");

                        responseIndex++;
                        point.Responses++;
                        if (response.Exists) point.Found++;
                        else point.Missing++;
                    }

                    if (responseIndex != ordered.Count)
                        throw new InvalidDataException(
                            $"Provider returned {responseIndex} of {ordered.Count} STAT responses.");
                    if (knownMissing.Any(id => byId.GetValueOrDefault(id)))
                        throw new InvalidDataException("Provider reported a synthetic missing article as present.");

                    var roundFingerprint = ids.Select(id => byId[id]).ToArray();
                    if (fingerprint is null)
                        fingerprint = roundFingerprint;
                    else if (!roundFingerprint.AsSpan().SequenceEqual(fingerprint))
                        throw new InvalidDataException("Repeated STAT rounds returned inconsistent results.");

                    point.CompletedRounds++;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && roundCts.Token.IsCancellationRequested)
                {
                    point.Timeouts++;
                    point.Failure = $"Round exceeded {roundTimeout.TotalSeconds:0.#} seconds.";
                    break;
                }
                catch (Exception e) when (!e.IsCancellationException())
                {
                    point.Errors++;
                    point.Failure = e.Message;
                    Log.Debug(e, "Health STAT benchmark failed for {Provider} at depth {Depth}.",
                        provider.Host, depth);
                    break;
                }
                finally
                {
                    stopwatch.Stop();
                    totalElapsedMs += stopwatch.Elapsed.TotalMilliseconds;
                }
            }
        }
        finally
        {
            if (connection is not null) SafeDispose(connection);
        }

        point.AverageMs = point.CompletedRounds == 0
            ? Math.Round(totalElapsedMs, 1)
            : Math.Round(totalElapsedMs / point.CompletedRounds, 1);
        point.StatsPerSecond = totalElapsedMs <= 0
            ? 0
            : Math.Round(point.Responses * 1000d / totalElapsedMs, 1);
        point.Reliable = point.CompletedRounds == requiredRounds
                         && point.Timeouts == 0
                         && point.Errors == 0
                         && fingerprint is not null;
        return new HealthDepthSample(point, fingerprint);
    }

    private sealed record HealthDepthSample(BenchmarkHealthPipeliningPoint Point, bool[]? Fingerprint);

    private async Task<BenchmarkStartup> MeasureStartupAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        int configuredMaxConnections,
        IReadOnlyList<string> pool,
        BenchmarkProfile profile,
        Action<long> addData,
        List<string> warnings,
        CancellationToken ct)
    {
        var segmentCount = Math.Min(pool.Count, profile.StartupSegments);
        var rounds = Math.Max(1, profile.StartupRounds);
        var trialsPerRound = 1 + profile.PipelineDepths.Length;
        var distinctAcrossAllRounds = pool.Count >= segmentCount * rounds * trialsPerRound;
        var distinctWithinRound = pool.Count >= segmentCount * trialsPerRound;

        List<string> TakeSlice(int round, int trialSlot)
        {
            var start = distinctAcrossAllRounds
                ? (round * trialsPerRound + trialSlot) * segmentCount
                : distinctWithinRound
                    ? trialSlot * segmentCount
                    : 0;
            var slice = new List<string>(segmentCount);
            for (var i = 0; i < segmentCount; i++)
                slice.Add(pool[(start + i) % pool.Count]);
            return slice;
        }

        var connectionCount = Math.Clamp(configuredMaxConnections, 1, Math.Min(segmentCount, HardConnectionCeiling));

        // Interleave baseline and pipelined trials across rounds so short network
        // jitter affects both paths equally rather than biasing one mode.
        var baselineSamples = new List<StartupSample>(rounds);
        var baselineOpenedConnections = 0;
        var baselineFailed = false;
        var baselineHadZeroConnections = false;
        var baselineHadMissingFirst = false;

        var pipelinedSamplesByDepth = profile.PipelineDepths.ToDictionary(d => d, _ => new List<StartupSample>(rounds));
        var failedDepthSet = new HashSet<int>();

        for (var round = 0; round < rounds; round++)
        {
            ct.ThrowIfCancellationRequested();

            if (!baselineFailed)
            {
                var baselineIds = TakeSlice(round, 0);
                var sample = await MeasureNonPipelinedStartupAsync(provider, baselineIds, connectionCount, ct)
                    .ConfigureAwait(false);
                addData(sample.Bytes);
                baselineOpenedConnections = Math.Max(baselineOpenedConnections, sample.OpenedConnections);

                var roundComplete = sample.OpenedConnections > 0
                                    && sample.CompletedSegments == baselineIds.Count
                                    && sample.ReadyMs > 0;
                if (!roundComplete)
                {
                    baselineFailed = true;
                    if (sample.OpenedConnections == 0) baselineHadZeroConnections = true;
                }
                else
                {
                    if (sample.FirstMs <= 0) baselineHadMissingFirst = true;
                    baselineSamples.Add(sample);
                }
            }

            for (var depthIndex = 0; depthIndex < profile.PipelineDepths.Length; depthIndex++)
            {
                var depth = profile.PipelineDepths[depthIndex];
                if (failedDepthSet.Contains(depth)) continue;

                ct.ThrowIfCancellationRequested();
                var trialIds = TakeSlice(round, depthIndex + 1);
                var sample = await MeasurePipelinedStartupAsync(provider, trialIds, depth, ct).ConfigureAwait(false);
                addData(sample.Bytes);

                var sampleComplete = sample.OpenedConnections > 0
                                     && sample.CompletedSegments == trialIds.Count
                                     && sample.ReadyMs > 0;
                if (!sampleComplete)
                    failedDepthSet.Add(depth);
                else
                    pipelinedSamplesByDepth[depth].Add(sample);
            }
        }

        var baselineComplete = !baselineFailed && baselineSamples.Count == rounds;
        var baselineFirstMs = baselineComplete && !baselineHadMissingFirst
            ? baselineSamples.Average(s => s.FirstMs)
            : 0;
        var baselineReadyMs = baselineComplete
            ? baselineSamples.Average(s => s.ReadyMs)
            : 0;

        var result = new BenchmarkStartup
        {
            Segments = segmentCount,
            NonPipelinedConnections = baselineOpenedConnections,
            NonPipelinedFirstMs = baselineComplete && !baselineHadMissingFirst ? Math.Round(baselineFirstMs, 1) : 0,
            NonPipelinedReadyMs = baselineComplete ? Math.Round(baselineReadyMs, 1) : 0,
        };

        var bestObservedDepth = 0;
        var bestObservedReadyMs = baselineComplete && baselineReadyMs > 0 ? baselineReadyMs : double.MaxValue;
        var recommendedDepth = 0;
        var recommendedReadyMs = double.MaxValue;
        var failedDepths = new List<int>();

        foreach (var depth in profile.PipelineDepths)
        {
            var depthSamples = pipelinedSamplesByDepth[depth];
            var sampleComplete = !failedDepthSet.Contains(depth) && depthSamples.Count == rounds;
            if (!sampleComplete)
                failedDepths.Add(depth);

            var avgFirstMs = sampleComplete ? depthSamples.Average(s => s.FirstMs) : 0;
            var avgReadyMs = sampleComplete ? depthSamples.Average(s => s.ReadyMs) : 0;

            result.Pipelined.Add(new BenchmarkStartupPipeliningPoint
            {
                Depth = depth,
                FirstMs = sampleComplete ? Math.Round(avgFirstMs, 1) : 0,
                ReadyMs = sampleComplete ? Math.Round(avgReadyMs, 1) : 0,
            });

            if (!sampleComplete) continue;

            if (avgReadyMs < bestObservedReadyMs)
            {
                bestObservedReadyMs = avgReadyMs;
                bestObservedDepth = depth;
            }

            var allRoundsFaster = AllRoundsFaster(
                baselineSamples.Select(s => s.ReadyMs).ToList(),
                depthSamples.Select(s => s.ReadyMs).ToList());
            if (baselineComplete
                && allRoundsFaster
                && ShouldRecommendPlaybackPipelining(baselineFirstMs, baselineReadyMs, avgFirstMs, avgReadyMs)
                && avgReadyMs < recommendedReadyMs)
            {
                recommendedReadyMs = avgReadyMs;
                recommendedDepth = depth;
            }
        }

        if (baselineHadZeroConnections && baselineSamples.Count == 0)
            warnings.Add("Could not open benchmark connections for playback startup measurement.");
        else if (!baselineComplete)
            warnings.Add(
                "Some playback startup connections dropped before finishing, so no playback-pipelining recommendation was made.");
        else if (baselineFirstMs <= 0)
            warnings.Add(
                "The leading test article was unavailable, so no playback-pipelining recommendation was made.");

        if (failedDepths.Count > 0)
            warnings.Add(
                $"Pipelined playback test did not complete cleanly at depth{(failedDepths.Count == 1 ? "" : "s")} " +
                $"{string.Join(", ", failedDepths)}.");

        // Playback startup cares about the first segment most. Only recommend
        // playback pipelining when a tested depth saves meaningful wall-clock
        // buffer time (>= 100 ms and >= 15%) across repeated rounds without
        // materially delaying first-segment readiness.
        result.RecommendPlaybackPipelining = recommendedDepth > 0;
        result.RecommendedDepth = recommendedDepth > 0 ? recommendedDepth : bestObservedDepth > 0 ? bestObservedDepth : 8;
        return result;
    }

    internal static bool AllRoundsFaster(
        IReadOnlyList<double> baselineReadyMs,
        IReadOnlyList<double> pipelinedReadyMs)
    {
        if (baselineReadyMs.Count == 0 || baselineReadyMs.Count != pipelinedReadyMs.Count)
            return false;

        for (var i = 0; i < baselineReadyMs.Count; i++)
        {
            if (baselineReadyMs[i] <= 0 || pipelinedReadyMs[i] <= 0)
                return false;
            if (pipelinedReadyMs[i] >= baselineReadyMs[i])
                return false;
        }

        return true;
    }

    internal static bool ShouldRecommendPlaybackPipelining(
        double baselineFirstMs,
        double baselineReadyMs,
        double pipelinedFirstMs,
        double pipelinedReadyMs)
    {
        if (baselineFirstMs <= 0 || baselineReadyMs <= 0 || pipelinedFirstMs <= 0 || pipelinedReadyMs <= 0)
            return false;

        var savesEnoughAbsolute = baselineReadyMs - pipelinedReadyMs >= PlaybackPipeliningMinAbsoluteSavingsMs;
        var improvesEnoughRelative = pipelinedReadyMs <= baselineReadyMs * (1.0 - PlaybackPipeliningMinRelativeGain);
        var preservesFirstSegment = pipelinedFirstMs <= baselineFirstMs * PlaybackPipeliningMaxFirstSegmentRegression;
        return savesEnoughAbsolute && improvesEnoughRelative && preservesFirstSegment;
    }

    private readonly record struct StartupSample(
        double FirstMs,
        double ReadyMs,
        long Bytes,
        int OpenedConnections,
        int CompletedSegments);

    private async Task<StartupSample> MeasureNonPipelinedStartupAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        IReadOnlyList<string> ids,
        int requestedConnections,
        CancellationToken ct)
    {
        if (ids.Count == 0) return new StartupSample(0, 0, 0, 0, 0);

        var workerCount = Math.Min(requestedConnections, ids.Count);
        // Pre-open connections before starting the timer so normal playback is
        // compared on warm sockets rather than 8-12x cold TLS+AUTH handshakes.
        var connections = await OpenAdditionalConnectionsAsync(provider, workerCount, ct).ConfigureAwait(false);
        if (connections.Count == 0) return new StartupSample(0, 0, 0, 0, 0);

        try
        {
            var activeWorkers = connections.Count;
            var completedSegments = new StrongBox<int>(0);
            var firstReady = new TaskCompletionSource<(bool Found, double Ms)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using var trialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            trialCts.CancelAfter(StartupTrialTimeout);
            var sw = Stopwatch.StartNew();

            var workers = Enumerable.Range(0, activeWorkers)
                .Select(workerIndex => RunNonPipelinedStartupWorkerAsync(
                    connections[workerIndex], ids, workerIndex, activeWorkers,
                    completedSegments, firstReady, sw, trialCts.Token))
                .ToArray();

            var bytes = (await Task.WhenAll(workers).ConfigureAwait(false)).Sum();
            sw.Stop();
            ct.ThrowIfCancellationRequested();

            firstReady.TrySetResult((false, 0));
            var first = await firstReady.Task.ConfigureAwait(false);
            return new StartupSample(
                first.Found ? first.Ms : 0,
                sw.Elapsed.TotalMilliseconds,
                bytes,
                activeWorkers,
                Volatile.Read(ref completedSegments.Value));
        }
        finally
        {
            foreach (var conn in connections) SafeDispose(conn);
        }
    }

    private static async Task<long> RunNonPipelinedStartupWorkerAsync(
        INntpClient connection,
        IReadOnlyList<string> ids,
        int workerIndex,
        int workerCount,
        StrongBox<int> completedSegments,
        TaskCompletionSource<(bool Found, double Ms)> firstReady,
        Stopwatch stopwatch,
        CancellationToken ct)
    {
        var bytes = 0L;
        try
        {
            for (var index = workerIndex; index < ids.Count; index += workerCount)
            {
                var fetched = await FetchStartupBodyAsync(connection, ids[index], ct).ConfigureAwait(false);
                bytes += fetched.Bytes;
                Interlocked.Increment(ref completedSegments.Value);
                if (index == 0)
                    firstReady.TrySetResult((fetched.Found, fetched.Found ? stopwatch.Elapsed.TotalMilliseconds : 0));
            }
        }
        catch (OperationCanceledException)
        {
            if (workerIndex == 0) firstReady.TrySetResult((false, 0));
        }
        catch (Exception e)
        {
            if (workerIndex == 0) firstReady.TrySetResult((false, 0));
            Log.Debug(e, "Non-pipelined startup benchmark worker stopped early.");
        }

        return bytes;
    }

    private async Task<StartupSample> MeasurePipelinedStartupAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        IReadOnlyList<string> ids,
        int depth,
        CancellationToken ct)
    {
        var conn = await TryOpenConnectionAsync(provider, ct).ConfigureAwait(false);
        if (conn == null) return new StartupSample(0, 0, 0, 0, 0);

        try
        {
            using var trialCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            trialCts.CancelAfter(StartupTrialTimeout);
            var sw = Stopwatch.StartNew();
            var bytes = 0L;
            double? firstMs = null;
            var index = 0;
            try
            {
                await foreach (var result in conn.DecodedBodiesPipelinedAsync(ids, depth, trialCts.Token)
                                   .WithCancellation(trialCts.Token).ConfigureAwait(false))
                {
                    if (result is { Found: true, Stream: not null })
                    {
                        bytes += await DrainCountAsync(result.Stream, trialCts.Token).ConfigureAwait(false);
                        if (index == 0) firstMs = sw.Elapsed.TotalMilliseconds;
                    }
                    else if (index == 0)
                    {
                        firstMs = 0;
                    }

                    index++;
                }

                sw.Stop();
                return new StartupSample(firstMs ?? 0, sw.Elapsed.TotalMilliseconds, bytes, 1, index);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && trialCts.IsCancellationRequested)
            {
                sw.Stop();
                Log.Debug("Pipelined startup benchmark timed out for {Provider} at depth {Depth}.",
                    provider.Host, depth);
                return new StartupSample(0, 0, bytes, 1, index);
            }
            catch (Exception e) when (!e.IsCancellationException())
            {
                sw.Stop();
                Log.Debug(e, "Pipelined startup benchmark failed for {Provider} at depth {Depth}.",
                    provider.Host, depth);
                return new StartupSample(0, 0, bytes, 1, index);
            }
        }
        finally
        {
            SafeDispose(conn);
        }
    }

    private readonly record struct StartupBodyResult(bool Found, long Bytes);

    private static async Task<StartupBodyResult> FetchStartupBodyAsync(
        INntpClient conn, string id, CancellationToken ct)
    {
        try
        {
            var response = await conn.DecodedBodyAsync(id, ct).ConfigureAwait(false);
            var bytes = await DrainCountAsync(response.Stream, ct).ConfigureAwait(false);
            return new StartupBodyResult(true, bytes);
        }
        catch (UsenetArticleNotFoundException)
        {
            return new StartupBodyResult(false, 0);
        }
    }

    private static async Task<long> DrainCountAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var total = 0L;
        await using (stream)
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                total += n;
        }

        return total;
    }

    // ---- Throughput core -------------------------------------------------

    private readonly record struct ThroughputSample(double MbPerSec, long Bytes);

    /// <summary>
    /// Tracks steady-state throughput for one sweep level. Starts the clock when
    /// the first bytes arrive (removing initial cold-start RTT bias) and snapshots
    /// (bytes, elapsed) at the exact moment the stop target is hit — while every
    /// worker is still actively transferring — so straggler drain time after the
    /// stop flag does not penalize lower connection counts.
    /// </summary>
    internal sealed class ThroughputWindow(long minTargetBytes, long maxTargetBytes, TimeSpan minDuration)
    {
        private readonly long _minDurationTicks =
            minDuration > TimeSpan.Zero ? (long)(minDuration.TotalSeconds * Stopwatch.Frequency) : 0;

        private long _totalBytes;
        private long _firstByteTimestamp;
        private long _firstByteOffsetBytes;
        private int _snapshotTaken;
        private long _snapshotBytes;
        private long _snapshotTimestamp;
        private volatile bool _stopping;

        public bool IsStopping => _stopping;
        public long TotalBytes => Interlocked.Read(ref _totalBytes);

        public void RecordBytes(int n)
        {
            if (n <= 0) return;

            var total = Interlocked.Add(ref _totalBytes, n);
            var now = Stopwatch.GetTimestamp();
            var first = Volatile.Read(ref _firstByteTimestamp);
            if (first == 0)
            {
                if (Interlocked.CompareExchange(ref _firstByteTimestamp, now, 0) == 0)
                {
                    Volatile.Write(ref _firstByteOffsetBytes, total);
                    first = now;
                }
                else
                {
                    first = Volatile.Read(ref _firstByteTimestamp);
                }
            }

            if (_stopping) return;

            var reachedTarget = total >= maxTargetBytes
                || (total >= minTargetBytes && (now - first) >= _minDurationTicks);
            if (!reachedTarget) return;

            if (Interlocked.CompareExchange(ref _snapshotTaken, 1, 0) == 0)
            {
                _snapshotBytes = total;
                _snapshotTimestamp = now;
                _stopping = true;
            }
        }

        public void MarkStopped()
        {
            var now = Stopwatch.GetTimestamp();
            if (Interlocked.CompareExchange(ref _snapshotTaken, 1, 0) == 0)
            {
                _snapshotBytes = Interlocked.Read(ref _totalBytes);
                _snapshotTimestamp = now;
                _stopping = true;
            }
        }

        public double ComputeMbPerSec(double fallbackElapsedSeconds)
        {
            var bytes = Volatile.Read(ref _snapshotTaken) == 1
                ? _snapshotBytes
                : Interlocked.Read(ref _totalBytes);
            if (bytes <= 0) return 0;

            var first = Volatile.Read(ref _firstByteTimestamp);
            var end = Volatile.Read(ref _snapshotTaken) == 1
                ? _snapshotTimestamp
                : Stopwatch.GetTimestamp();
            var firstOffset = Volatile.Read(ref _firstByteOffsetBytes);

            if (first > 0 && end > first && bytes > firstOffset)
            {
                var steadySeconds = Math.Max((double)(end - first) / Stopwatch.Frequency, 0.001);
                return (bytes - firstOffset) / 1_000_000.0 / steadySeconds;
            }

            return bytes / 1_000_000.0 / Math.Max(fallbackElapsedSeconds, 0.001);
        }
    }

    private static async Task<ThroughputSample> MeasureThroughputAsync(
        List<INntpClient> openConnections,
        IReadOnlyList<string> pool,
        int[] cursor,
        long minTargetBytes,
        long maxTargetBytes,
        TimeSpan minDuration,
        TimeSpan maxDuration,
        CancellationToken ct)
    {
        if (openConnections.Count == 0)
            return new ThroughputSample(0, 0);

        var window = new ThroughputWindow(minTargetBytes, maxTargetBytes, minDuration);
        using var levelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        levelCts.CancelAfter(maxDuration);
        var token = levelCts.Token;
        using var cancelRegistration = token.Register(window.MarkStopped);

        var sw = Stopwatch.StartNew();
        var workers = openConnections
            .Select(conn => Task.Run(() =>
                DownloadWorkerAsync(conn, pool, cursor, window, token), CancellationToken.None))
            .ToArray();
        var outcomes = await Task.WhenAll(workers).ConfigureAwait(false);
        sw.Stop();
        window.MarkStopped();

        // Remove and dispose any socket that was interrupted mid-body or faulted;
        // healthy sockets that finished cleanly at an article boundary stay open
        // for the next sweep level.
        for (var i = outcomes.Length - 1; i >= 0; i--)
        {
            if (outcomes[i].Healthy) continue;
            SafeDispose(outcomes[i].Connection);
            openConnections.RemoveAt(i);
        }

        ct.ThrowIfCancellationRequested();

        return new ThroughputSample(window.ComputeMbPerSec(sw.Elapsed.TotalSeconds), window.TotalBytes);
    }

    private readonly record struct WorkerOutcome(INntpClient Connection, bool Healthy);

    private static async Task<WorkerOutcome> DownloadWorkerAsync(
        INntpClient conn,
        IReadOnlyList<string> pool,
        int[] cursor,
        ThroughputWindow window,
        CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && !window.IsStopping)
            {
                var id = NextId(pool, cursor);
                try
                {
                    var response = await conn.DecodedBodyAsync(id, ct).ConfigureAwait(false);
                    await DrainAsync(response.Stream, buffer, window, ct).ConfigureAwait(false);
                }
                catch (UsenetArticleNotFoundException)
                {
                    // Expired/removed article — just move on to the next id.
                }
            }

            return new WorkerOutcome(conn, Healthy: !ct.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
            // Window elapsed or run cancelled mid-fetch — socket is mid-body and cannot be reused.
            return new WorkerOutcome(conn, Healthy: false);
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            // A dead/poisoned connection drops out for the rest of this window;
            // remaining workers carry the measurement.
            Log.Debug(e, "Benchmark download worker stopped early.");
            return new WorkerOutcome(conn, Healthy: false);
        }
    }

    private static async Task DrainAsync(Stream stream, byte[] buffer, ThroughputWindow window, CancellationToken ct)
    {
        await using (stream)
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                window.RecordBytes(n);
        }
    }

    // ---- Helpers ---------------------------------------------------------

    private async Task<List<INntpClient>> OpenAdditionalConnectionsAsync(
        UsenetProviderConfig.ConnectionDetails provider,
        int count,
        CancellationToken ct)
    {
        var opened = new List<INntpClient>(count);
        try
        {
            while (opened.Count < count)
            {
                ct.ThrowIfCancellationRequested();
                var batchSize = Math.Min(MaxConcurrentConnectBatch, count - opened.Count);
                var batchTasks = Enumerable.Range(0, batchSize)
                    .Select(_ => TryOpenConnectionAsync(provider, ct))
                    .ToArray();
                var batchResults = await Task.WhenAll(batchTasks).ConfigureAwait(false);
                var batchOpened = 0;
                foreach (var conn in batchResults)
                {
                    if (conn is null) continue;
                    opened.Add(conn);
                    batchOpened++;
                }

                if (batchOpened < batchSize) break; // hit the provider's ceiling
            }

            return opened;
        }
        catch
        {
            foreach (var conn in opened) SafeDispose(conn);
            throw;
        }
    }

    private async Task<INntpClient?> TryOpenConnectionAsync(
        UsenetProviderConfig.ConnectionDetails provider, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await _connectionFactory(provider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // CouldNotConnect / CouldNotLogin here almost always means we've
                // hit the provider's simultaneous-connection limit (502). Retry
                // once to rule out a transient blip, then give up gracefully.
                if (attempt == 1) Log.Debug(e, "Benchmark could not open an additional connection.");
            }
        }

        return null;
    }

    private static readonly int[] MeteredSweepLevels = [2, 6, 12, 24, 48];

    internal static List<int> BuildLevels(
        int configuredMaxConnections,
        BenchmarkProfile profile,
        bool isMetered = false)
    {
        if (isMetered)
        {
            // Metered accounts use a coarser ladder capped at configuredMaxConnections
            // so the full sweep finishes comfortably inside the metered data guard.
            var meteredCeiling = Math.Clamp(configuredMaxConnections, 1, HardConnectionCeiling);
            var minGapFromCeiling = Math.Max(1, (int)Math.Round(meteredCeiling * 0.15));
            var meteredLevels = new SortedSet<int> { meteredCeiling };
            foreach (var step in MeteredSweepLevels)
            {
                if (step < meteredCeiling && meteredCeiling - step > minGapFromCeiling)
                    meteredLevels.Add(step);
            }

            if (meteredLevels.Count == 1 && meteredCeiling > 1)
                meteredLevels.Add(1);

            return meteredLevels.ToList();
        }

        // Respect configuredMaxConnections as the upper bound once it's above a
        // low default so we don't intentionally slam providers with 502s above
        // their plan limit. When configured low (<= 16, e.g. the 10-conn default),
        // probe up to 24 so a faster line can still discover a higher sweet spot.
        var ceiling = configuredMaxConnections <= 16
            ? Math.Clamp(Math.Max(configuredMaxConnections, LowConfigProbeCeiling), 8, HardConnectionCeiling)
            : Math.Clamp(configuredMaxConnections, 8, HardConnectionCeiling);

        var levels = new SortedSet<int>(
            profile.SweepLevels.Where(l => l > 0 && l <= ceiling));

        AddAnchor(configuredMaxConnections);
        if (configuredMaxConnections <= 16)
            AddAnchor(ceiling);

        AddIfDistinct(configuredMaxConnections / 4);
        AddIfDistinct(configuredMaxConnections / 2);
        AddIfDistinct((int)Math.Round(configuredMaxConnections * 0.75));

        return levels.ToList();

        void AddAnchor(int value)
        {
            if (value > 0) levels.Add(Math.Clamp(value, 1, ceiling));
        }

        void AddIfDistinct(int value)
        {
            if (value <= 0) return;
            var clamped = Math.Clamp(value, 1, ceiling);
            var minDelta = Math.Max(1, (int)Math.Round(clamped * 0.20));
            if (levels.Any(existing => Math.Abs(existing - clamped) <= minDelta)) return;
            levels.Add(clamped);
        }
    }

    internal static int? DetectKnee(List<BenchmarkSweepPoint> sweep, int? providerCap)
    {
        if (sweep.Count == 0) return null;

        var ordered = sweep.OrderBy(p => p.Connections).ToList();
        var best = ordered.Max(p => p.MbPerSec);
        if (best <= 0) return ordered[0].Connections;

        // Smallest connection count that reaches ~92% of peak throughput.
        var knee = ordered.First(p => p.MbPerSec >= 0.92 * best).Connections;
        if (providerCap.HasValue) knee = Math.Min(knee, providerCap.Value);

        return Math.Max(1, knee);
    }

    // Scale how much data a level transfers with its connection count so even
    // high counts move enough bytes per connection to measure meaningfully,
    // clamped between the profile's base and 3× that base. Metered accounts
    // stay at the base per-level target to conserve block quota.
    internal static long TargetBytes(int connections, BenchmarkProfile profile, bool isMetered = false) =>
        isMetered
            ? profile.PerLevelBytes
            : Math.Clamp((long)connections * ArticleBytesEstimate * 2, profile.PerLevelBytes, profile.PerLevelBytes * 3);

    private static string NextId(IReadOnlyList<string> pool, int[] cursor)
    {
        var i = Interlocked.Increment(ref cursor[0]) - 1;
        return pool[((i % pool.Count) + pool.Count) % pool.Count];
    }

    private static List<string> Rotate(IReadOnlyList<string> items, int offset)
    {
        if (items.Count == 0) return [];
        offset = ((offset % items.Count) + items.Count) % items.Count;
        var rotated = new List<string>(items.Count);
        for (var i = 0; i < items.Count; i++) rotated.Add(items[(i + offset) % items.Count]);
        return rotated;
    }

    private static void Shuffle<T>(IList<T> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static int ProgressPercent(int start, int end, int step, int totalSteps) =>
        start + (int)((end - start) * (double)step / Math.Max(1, totalSteps));

    private void Report(
        string phase,
        string status,
        int percent,
        BenchmarkResult result,
        int? currentConnections,
        Action<BenchmarkProgressUpdate>? onProgress = null)
    {
        var update = new BenchmarkProgressUpdate
        {
            Phase = phase,
            Status = status,
            Percent = percent,
            CurrentConnections = currentConnections,
            DataUsedBytes = result.DataUsedBytes,
            Sweep = result.Sweep.Select(p => new BenchmarkSweepPoint { Connections = p.Connections, MbPerSec = p.MbPerSec }).ToList(),
        };
        onProgress?.Invoke(update);
        // Fire-and-forget: progress is best-effort and must not block the run.
        _ = _websocketManager.SendMessage(WebsocketTopic.BenchmarkProgress, JsonSerializer.Serialize(update, JsonOptions));
    }

    private static void SafeDispose(INntpClient conn)
    {
        try { conn.Dispose(); }
        catch (Exception e) { Log.Debug(e, "Failed to dispose benchmark connection."); }
    }
}
