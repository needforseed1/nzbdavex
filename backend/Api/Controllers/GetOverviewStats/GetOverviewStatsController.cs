using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.Controllers.GetPlaybackSessions;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Models;
using NzbWebDAV.Queue;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Metrics;

namespace NzbWebDAV.Api.Controllers.GetOverviewStats;

[ApiController]
[Route("api/get-overview-stats")]
public class GetOverviewStatsController(
    DavDatabaseClient davDb,
    ActiveReadRegistry registry,
    LiveStatsBroadcaster liveStats,
    ConfigManager configManager,
    IndexerHitTracker hitTracker,
    ProviderBytesTracker bytesTracker,
    MetricsWriter metricsWriter,
    QueueManager queueManager,
    StatTrustTracker? statTrustTracker = null,
    HealthCheckLinkFilter? linkFilter = null
) : BaseApiController
{
    private const long OneMinute = 60_000;
    private const long FiveMinutes = 5 * OneMinute;
    private const long OneHour = 60 * OneMinute;
    private const long OneDay = 24 * OneHour;

    // Log-scale latency buckets in milliseconds. Last bucket is a catch-all up to int.MaxValue.
    private static readonly int[] LatencyBucketEdges =
    {
        0, 10, 25, 50, 100, 200, 400, 800, 1500, 3000, 6000, 12000, 30000, int.MaxValue
    };

    protected override async Task<IActionResult> HandleRequest()
    {
        var request = new GetOverviewStatsRequest(HttpContext);
        var response = await BuildAsync(request).ConfigureAwait(false);
        return Ok(response);
    }

    private async Task<GetOverviewStatsResponse> BuildAsync(GetOverviewStatsRequest request)
    {
        var ct = request.CancellationToken;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var window = request.Window;
        var (windowMs, bucketSize, label) = ResolveWindow(window, nowMs);
        var windowStart = window == GetOverviewStatsRequest.OverviewWindow.AllTime
            ? 0
            : nowMs - windowMs;

        var providerConfig = configManager.GetUsenetProviderConfig();
        var providerMap = BuildProviderMap(providerConfig.Providers);
        var recentUsageHours = await ProviderUsageHelper
            .ReadRecentHoursAsync(providerConfig.Providers)
            .ConfigureAwait(false);

        await using var metrics = new MetricsDbContext();
        var useRollups =
            window == GetOverviewStatsRequest.OverviewWindow.Last7Days ||
            window == GetOverviewStatsRequest.OverviewWindow.Last30Days ||
            window == GetOverviewStatsRequest.OverviewWindow.AllTime;

        // Session totals cover completed reads retained for up to 90 days.
        var sessions = await metrics.ReadSessions
            .Where(x => x.EndedAt >= windowStart)
            .Select(x => new SessionSample(
                x.StartedAt,
                x.EndedAt,
                x.DurationMs,
                x.BytesServed,
                x.BytesFetched,
                x.FailoverSaves,
                x.UpstreamStalls,
                x.ZeroFilledSegments,
                x.CacheHits,
                x.CacheMisses,
                x.EndReason,
                x.PlexPurpose))
            .ToListAsync(ct).ConfigureAwait(false);

        var fetchSessions = sessions.Where(s => s.BytesFetched > 0 || s.FailoverSaves > 0).ToList();
        var readsSaved = fetchSessions.LongCount(s => s.FailoverSaves > 0);
        var failoverBucket = ResolveFailoverBucket(window);

        long? previousSaves = null;
        if (window != GetOverviewStatsRequest.OverviewWindow.AllTime)
        {
            // Align bounds to whole hourly buckets so we compare full windows (e.g. 24h vs 24h),
            // instead of dropping a partial leading hour when nowMs is mid-hour.
            var alignedEnd = windowStart - (windowStart % OneHour);
            var alignedStart = alignedEnd - windowMs;
            previousSaves = await metrics.ProviderHourly
                .Where(h => h.Hour >= alignedStart && h.Hour < alignedEnd)
                .SumAsync(h => (long?)h.FailoverSaves, ct).ConfigureAwait(false) ?? 0L;
        }

        GetOverviewStatsResponse.LiveTiles liveTiles;
        List<GetOverviewStatsResponse.ThroughputPoint> throughput;
        List<GetOverviewStatsResponse.ProviderRow> providers;
        GetOverviewStatsResponse.HeatmapBlock heatmap;
        GetOverviewStatsResponse.LatencyBlock latency;
        List<GetOverviewStatsResponse.ErrorSlice> errors;
        long totalArticles, totalErrors, totalMissing, totalBytesFetched;
        GetOverviewStatsResponse.FailoverBlock failover;

        if (useRollups)
        {
            var hours = await metrics.ProviderHourly
                .Where(h => h.Hour >= windowStart)
                .Select(h => new HourlySample(
                    h.Hour, h.Provider, h.Articles, h.BytesFetched,
                    h.Errors, h.Missing, h.FailoverSaves, h.SumDurationMs))
                .ToListAsync(ct).ConfigureAwait(false);

            var sinceMinute = nowMs - OneMinute;
            var recent = await metrics.SegmentFetches
                .Where(f => f.At >= sinceMinute)
                .GroupBy(f => f.Status)
                .Select(g => new { Status = g.Key, Count = g.LongCount() })
                .ToListAsync(ct).ConfigureAwait(false);
            var recentArticles = recent.Sum(x => x.Count);
            var recentMissing = recent.Where(x => x.Status == SegmentFetch.FetchStatus.Missing).Sum(x => x.Count);
            var recentFaults = recent
                .Where(x => x.Status != SegmentFetch.FetchStatus.Ok && x.Status != SegmentFetch.FetchStatus.Missing)
                .Sum(x => x.Count);

            liveTiles = BuildLiveTiles(recentArticles, recentFaults, recentMissing);
            throughput = BuildThroughputFromHourly(hours, sessions, bucketSize);
            providers = BuildProvidersFromHourly(hours, windowStart, nowMs, providerMap, recentUsageHours);
            heatmap = await BuildHeatmapFromHourlyAsync(metrics, window, nowMs, ct).ConfigureAwait(false);
            latency = new GetOverviewStatsResponse.LatencyBlock();
            errors = new List<GetOverviewStatsResponse.ErrorSlice>();
            totalArticles = hours.Sum(h => h.Articles);
            totalMissing = hours.Sum(h => h.Missing);
            totalErrors = hours.Sum(h => Math.Max(0L, h.Errors - h.Missing));
            totalBytesFetched = hours.Sum(h => h.BytesFetched);

            var failoverEdges = await metrics.FailoverHourly
                .Where(f => f.Hour >= windowStart)
                .Select(f => new { f.FromProvider, f.Reason, f.Count })
                .ToListAsync(ct).ConfigureAwait(false);
            failover = BuildFailover(
                hours.Where(h => h.FailoverSaves > 0)
                    .Select(h => (h.Hour, providerMap.Canonicalize(h.Provider), h.FailoverSaves)),
                failoverEdges.Select(e => (providerMap.Canonicalize(e.FromProvider), e.Reason, e.Count)),
                totalArticles, fetchSessions.Count, readsSaved, previousSaves,
                failoverBucket, windowStart, nowMs, providerMap);
        }
        else
        {
            // Short window (24h): raw fetches provide per-event detail (latency, errors, consistent heatmap).
            var fetches = await metrics.SegmentFetches
                .Where(x => x.At >= windowStart)
                .Select(x => new FetchSample(x.At, x.Provider, x.Status, x.DurationMs, x.Retries))
                .ToListAsync(ct).ConfigureAwait(false);

            var minuteRows = await metrics.ProviderMinutes
                .Where(p => p.Minute >= windowStart)
                .Select(p => new { p.Minute, p.Provider, p.BytesFetched })
                .ToListAsync(ct).ConfigureAwait(false);

            var bytesByProvider = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in minuteRows)
            {
                var key = providerMap.Canonicalize(row.Provider);
                bytesByProvider[key] = bytesByProvider.GetValueOrDefault(key) + row.BytesFetched;
            }

            var sinceMinute = nowMs - OneMinute;
            var articlesLastMinute = fetches.LongCount(f => f.At >= sinceMinute);
            var missingLastMinute = fetches.LongCount(f => f.At >= sinceMinute && f.Status == SegmentFetch.FetchStatus.Missing);
            var faultsLastMinute = fetches.LongCount(f =>
                f.At >= sinceMinute &&
                f.Status != SegmentFetch.FetchStatus.Ok &&
                f.Status != SegmentFetch.FetchStatus.Missing);

            liveTiles = BuildLiveTiles(articlesLastMinute, faultsLastMinute, missingLastMinute);
            throughput = BuildThroughput(
                fetches,
                minuteRows.Select(m => (m.Minute, m.BytesFetched)),
                sessions,
                bucketSize);
            providers = BuildProviders(fetches, bytesByProvider, windowStart, nowMs, providerMap, recentUsageHours);
            heatmap = BuildHeatmapFromFetches(fetches, nowMs);
            latency = BuildLatency(fetches.Where(f => f.Status == SegmentFetch.FetchStatus.Ok).Select(f => f.DurationMs));
            errors = BuildErrors(fetches.Select(f => f.Status));
            totalArticles = fetches.Count;
            totalMissing = fetches.LongCount(f => f.Status == SegmentFetch.FetchStatus.Missing);
            totalErrors = fetches.LongCount(f =>
                f.Status != SegmentFetch.FetchStatus.Ok &&
                f.Status != SegmentFetch.FetchStatus.Missing);
            totalBytesFetched = bytesByProvider.Values.Sum();

            var failoverEdges = await metrics.FailoverMisses
                .Where(f => f.At >= windowStart)
                .Select(f => new { f.FromProvider, f.Reason })
                .ToListAsync(ct).ConfigureAwait(false);
            failover = BuildFailover(
                fetches.Where(f => f.Status == SegmentFetch.FetchStatus.Ok && f.Retries > 0)
                    .Select(f => (f.At, providerMap.Canonicalize(f.Provider), 1L)),
                failoverEdges.Select(e => (providerMap.Canonicalize(e.FromProvider), e.Reason, 1L)),
                totalArticles, fetchSessions.Count, readsSaved, previousSaves,
                failoverBucket, windowStart, nowMs, providerMap);
        }

        throughput = FillThroughputGaps(throughput, windowStart, nowMs, bucketSize);

        var catalogue = await BuildCatalogueAsync(ct).ConfigureAwait(false);
        var sessionsBlock = BuildSessionsBlock(sessions);
        var indexers = await BuildIndexersAsync(window, windowMs, ct).ConfigureAwait(false);
        var indexerApiUsage = await BuildIndexerApiUsageAsync(ct).ConfigureAwait(false);
        var lifetime = await BuildLifetimeAsync(metrics, ct).ConfigureAwait(false);
        var records = await BuildRecordsAsync(metrics, ct).ConfigureAwait(false);
        var health = await BuildHealthAsync(ct).ConfigureAwait(false);
        var queue = await BuildQueueAsync(window, windowMs, ct).ConfigureAwait(false);
        var pipeline = BuildPipelineHealth();

        return new GetOverviewStatsResponse
        {
            Window = label,
            Tiles = liveTiles,
            Throughput = throughput,
            TotalArticles = totalArticles,
            TotalErrors = totalErrors,
            TotalMissing = totalMissing,
            TotalBytesFetched = totalBytesFetched,
            Providers = providers,
            Catalogue = catalogue,
            Sessions = sessionsBlock,
            Heatmap = heatmap,
            Latency = latency,
            Errors = errors,
            Indexers = indexers,
            IndexerApiUsage = indexerApiUsage,
            Lifetime = lifetime,
            Records = records,
            Failover = failover,
            Health = health,
            Queue = queue,
            Pipeline = pipeline,
        };
    }

    private ProviderMap BuildProviderMap(IReadOnlyList<UsenetProviderConfig.ConnectionDetails> configured)
    {
        var legacyFallbackIds = ProviderUsageHelper.GetLegacyHostFallbackProviderIds(configured);
        var canonicalByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var hostByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nicknameByKey = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var roleByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var configById = new Dictionary<string, UsenetProviderConfig.ConnectionDetails>(StringComparer.OrdinalIgnoreCase);

        foreach (var p in configured)
        {
            if (!string.IsNullOrWhiteSpace(p.Id))
            {
                canonicalByKey[p.Id] = p.Id;
                configById[p.Id] = p;
                if (!string.IsNullOrWhiteSpace(p.Host)) hostByKey[p.Id] = p.Host;
                nicknameByKey[p.Id] = string.IsNullOrWhiteSpace(p.Nickname) ? p.Host : p.Nickname;
                roleByKey[p.Id] = DescribeRole(p.Type);

                if (legacyFallbackIds.Contains(p.Id) && !string.IsNullOrWhiteSpace(p.Host))
                    canonicalByKey.TryAdd(p.Host, p.Id);
            }

            if (!string.IsNullOrWhiteSpace(p.Host))
            {
                hostByKey.TryAdd(p.Host, p.Host);
                nicknameByKey.TryAdd(p.Host, string.IsNullOrWhiteSpace(p.Nickname) ? null : p.Nickname);
                roleByKey.TryAdd(p.Host, DescribeRole(p.Type));
            }
        }

        return new ProviderMap(canonicalByKey, hostByKey, nicknameByKey, roleByKey, configById);
    }

    private async Task<List<GetOverviewStatsResponse.IndexerApiUsageRow>> BuildIndexerApiUsageAsync(CancellationToken ct)
    {
        var configured = configManager.GetIndexerConfig().Indexers
            .Where(x => x.Enabled)
            .Select(x => (x.Id, x.Name, x.HitLimit, x.DownloadLimit, ResetHourUtc: x.HitLimitResetTime))
            .ToList();
        if (configured.Count == 0) return new List<GetOverviewStatsResponse.IndexerApiUsageRow>();

        var snapshots = await hitTracker.GetUsageAsync(configured, ct).ConfigureAwait(false);
        var resetHourById = configured.ToDictionary(x => x.Id, x => x.ResetHourUtc);

        return snapshots
            .Select(s => new GetOverviewStatsResponse.IndexerApiUsageRow
            {
                Id = s.IndexerId,
                Name = s.IndexerName,
                ApiHits = s.ApiHits,
                ApiHitLimit = s.ApiHitLimit,
                DownloadHits = s.DownloadHits,
                DownloadHitLimit = s.DownloadHitLimit,
                ResetAtMs = s.ResetAt?.ToUnixTimeMilliseconds(),
                ResetHourUtc = resetHourById.GetValueOrDefault(s.IndexerId),
                IsRolling = s.IsRolling,
            })
            .OrderByDescending(r => r.ApiHits + r.DownloadHits)
            .ThenBy(r => r.Name)
            .ToList();
    }

    internal static (long WindowMs, long BucketSize, string Label) ResolveWindow(
        GetOverviewStatsRequest.OverviewWindow window, long nowMs) => window switch
    {
        GetOverviewStatsRequest.OverviewWindow.Last24Hours => (OneDay, FiveMinutes, "24h"),
        GetOverviewStatsRequest.OverviewWindow.Last7Days => (7 * OneDay, OneHour, "7d"),
        GetOverviewStatsRequest.OverviewWindow.Last30Days => (30 * OneDay, OneHour, "30d"),
        GetOverviewStatsRequest.OverviewWindow.AllTime => (nowMs, OneDay, "all"),
        _ => (OneDay, FiveMinutes, "24h"),
    };

    private static long ResolveFailoverBucket(GetOverviewStatsRequest.OverviewWindow window) => window switch
    {
        GetOverviewStatsRequest.OverviewWindow.Last24Hours => OneHour,
        GetOverviewStatsRequest.OverviewWindow.Last7Days => OneDay,
        GetOverviewStatsRequest.OverviewWindow.Last30Days => OneDay,
        GetOverviewStatsRequest.OverviewWindow.AllTime => 7 * OneDay,
        _ => OneHour,
    };

    internal static GetOverviewStatsResponse.FailoverBlock BuildFailover(
        IEnumerable<(long At, string Provider, long Saves)> rescues,
        IEnumerable<(string From, SegmentFetch.FetchStatus Reason, long Count)> misses,
        long totalArticles,
        long readSessions,
        long readsSaved,
        long? previousSaves,
        long chartBucketSize,
        long windowStart,
        long nowMs,
        ProviderMap providerMap)
    {
        var totalsByProvider = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var byBucket = new SortedDictionary<long, Dictionary<string, long>>();
        foreach (var (at, provider, saves) in rescues)
        {
            if (saves <= 0) continue;
            totalsByProvider[provider] = totalsByProvider.GetValueOrDefault(provider) + saves;

            var bucket = at - (at % chartBucketSize);
            if (!byBucket.TryGetValue(bucket, out var perProvider))
                byBucket[bucket] = perProvider = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            perProvider[provider] = perProvider.GetValueOrDefault(provider) + saves;
        }

        var orderedProviders = totalsByProvider
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .ToList();
        var indexOf = orderedProviders
            .Select((p, i) => (p, i))
            .ToDictionary(x => x.p, x => x.i, StringComparer.OrdinalIgnoreCase);

        var missesByProvider = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var missesByReason = new Dictionary<SegmentFetch.FetchStatus, long>();
        long segmentsCovered = 0;
        foreach (var (from, reason, count) in misses)
        {
            if (count <= 0) continue;
            segmentsCovered += count;
            missesByProvider[from] = missesByProvider.GetValueOrDefault(from) + count;
            missesByReason[reason] = missesByReason.GetValueOrDefault(reason) + count;
        }

        // Gap-fill buckets across the window so the chart x-axis is linear in time.
        var filledBuckets = new List<GetOverviewStatsResponse.FailoverBucket>();
        if (byBucket.Count > 0)
        {
            var start = windowStart == 0 ? byBucket.Keys.Min() : windowStart;
            start -= start % chartBucketSize;
            var end = nowMs - (nowMs % chartBucketSize);
            for (var bucket = start; bucket <= end; bucket += chartBucketSize)
            {
                var counts = new long[orderedProviders.Count];
                if (byBucket.TryGetValue(bucket, out var perProvider))
                {
                    foreach (var (provider, c) in perProvider)
                        counts[indexOf[provider]] = c;
                }
                filledBuckets.Add(new GetOverviewStatsResponse.FailoverBucket
                {
                    Bucket = bucket,
                    Counts = counts.ToList(),
                });
            }
        }

        return new GetOverviewStatsResponse.FailoverBlock
        {
            ArticlesRecovered = totalsByProvider.Values.Sum(),
            PreviousArticlesRecovered = previousSaves,
            SegmentsCovered = segmentsCovered,
            ReadsSaved = readsSaved,
            ReadSessions = readSessions,
            TotalArticles = totalArticles,
            BucketSizeMs = chartBucketSize,
            RescuedBy = orderedProviders
                .Select(p => new GetOverviewStatsResponse.FailoverProvider
                {
                    Provider = p,
                    Host = providerMap.ResolveHost(p),
                    Nickname = providerMap.ResolveNickname(p),
                    Saves = totalsByProvider[p],
                })
                .ToList(),
            RescuedFrom = missesByProvider
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => new GetOverviewStatsResponse.FailoverFrom
                {
                    Provider = kv.Key,
                    Host = providerMap.ResolveHost(kv.Key),
                    Nickname = providerMap.ResolveNickname(kv.Key),
                    Misses = kv.Value,
                })
                .ToList(),
            Reasons = missesByReason
                .OrderByDescending(kv => kv.Value)
                .Select(kv => new GetOverviewStatsResponse.FailoverReason
                {
                    Status = kv.Key.ToString(),
                    Count = kv.Value,
                })
                .ToList(),
            Buckets = filledBuckets,
        };
    }

    private GetOverviewStatsResponse.LiveTiles BuildLiveTiles(
        long articlesLastMinute,
        long faultsLastMinute,
        long missingLastMinute)
    {
        return new GetOverviewStatsResponse.LiveTiles
        {
            ActiveReads = registry.Count,
            ArticlesPerMinute = articlesLastMinute,
            ErrorsPerMinute = faultsLastMinute,
            MissingPerMinute = missingLastMinute,
            BytesServedPerMinute = liveStats.BytesServedLastMinute,
            BytesFetchedPerMinute = liveStats.BytesFetchedLastMinute,
        };
    }

    private static List<GetOverviewStatsResponse.ThroughputPoint> BuildThroughput(
        IEnumerable<FetchSample> fetches,
        IEnumerable<(long Minute, long BytesFetched)> minuteBytes,
        IEnumerable<SessionSample> sessions,
        long bucketSize)
    {
        var byBucket = new Dictionary<long, ThroughputAccumulator>();
        foreach (var f in fetches)
        {
            var b = f.At - (f.At % bucketSize);
            if (!byBucket.TryGetValue(b, out var cur)) byBucket[b] = cur = new ThroughputAccumulator();
            cur.Articles++;
            if (f.Status == SegmentFetch.FetchStatus.Missing) cur.Missing++;
            else if (f.Status != SegmentFetch.FetchStatus.Ok) cur.Errors++;
        }
        foreach (var (minute, bytes) in minuteBytes)
        {
            if (bytes <= 0) continue;
            var b = minute - (minute % bucketSize);
            if (!byBucket.TryGetValue(b, out var cur)) byBucket[b] = cur = new ThroughputAccumulator();
            cur.BytesFetched += bytes;
        }
        foreach (var s in sessions)
        {
            if (s.BytesServed <= 0) continue;
            var b = s.EndedAt - (s.EndedAt % bucketSize);
            if (!byBucket.TryGetValue(b, out var cur)) byBucket[b] = cur = new ThroughputAccumulator();
            cur.BytesServed += s.BytesServed;
        }

        return byBucket
            .OrderBy(kv => kv.Key)
            .Select(kv => new GetOverviewStatsResponse.ThroughputPoint
            {
                Bucket = kv.Key,
                Articles = kv.Value.Articles,
                Errors = kv.Value.Errors,
                Missing = kv.Value.Missing,
                BytesFetched = kv.Value.BytesFetched,
                BytesServed = kv.Value.BytesServed,
            })
            .ToList();
    }

    private static List<GetOverviewStatsResponse.ThroughputPoint> BuildThroughputFromHourly(
        IEnumerable<HourlySample> hours,
        IEnumerable<SessionSample> sessions,
        long bucketSize)
    {
        var byBucket = new Dictionary<long, ThroughputAccumulator>();
        foreach (var h in hours)
        {
            var b = h.Hour - (h.Hour % bucketSize);
            if (!byBucket.TryGetValue(b, out var cur)) byBucket[b] = cur = new ThroughputAccumulator();
            cur.Articles += h.Articles;
            cur.Missing += h.Missing;
            cur.Errors += Math.Max(0L, h.Errors - h.Missing);
            cur.BytesFetched += h.BytesFetched;
        }
        foreach (var s in sessions)
        {
            if (s.BytesServed <= 0) continue;
            var b = s.EndedAt - (s.EndedAt % bucketSize);
            if (!byBucket.TryGetValue(b, out var cur)) byBucket[b] = cur = new ThroughputAccumulator();
            cur.BytesServed += s.BytesServed;
        }

        return byBucket
            .OrderBy(kv => kv.Key)
            .Select(kv => new GetOverviewStatsResponse.ThroughputPoint
            {
                Bucket = kv.Key,
                Articles = kv.Value.Articles,
                Errors = kv.Value.Errors,
                Missing = kv.Value.Missing,
                BytesFetched = kv.Value.BytesFetched,
                BytesServed = kv.Value.BytesServed,
            })
            .ToList();
    }

    private List<GetOverviewStatsResponse.ProviderRow> BuildProviders(
        List<FetchSample> fetches,
        IReadOnlyDictionary<string, long> bytesByProvider,
        long windowStart,
        long nowMs,
        ProviderMap providerMap,
        Dictionary<string, List<(long Hour, long Bytes)>> recentUsageHours)
    {
        var (sparkStart, sparkSize, sparkBuckets) = ResolveSparkWindow(windowStart, nowMs, OneHour);

        var byProvider = new Dictionary<string, ProviderAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in fetches)
        {
            var key = providerMap.Canonicalize(f.Provider);
            if (!byProvider.TryGetValue(key, out var acc))
                byProvider[key] = acc = new ProviderAccumulator(sparkBuckets);
            acc.Articles++;
            if (f.Status == SegmentFetch.FetchStatus.Ok)
            {
                acc.OkArticles++;
                acc.SumOkDurationMs += f.DurationMs;
                if (f.Retries > 0) acc.Rescued++;
            }
            else if (f.Status == SegmentFetch.FetchStatus.Missing)
            {
                acc.Missing++;
            }
            else
            {
                acc.Errors++;
            }
            acc.SumDurationMs += f.DurationMs;
            var idx = (int)((f.At - sparkStart) / sparkSize);
            if (idx >= 0 && idx < sparkBuckets) acc.Spark[idx]++;
        }
        foreach (var (key, bytes) in bytesByProvider)
        {
            if (byProvider.TryGetValue(key, out var acc)) acc.Bytes = bytes;
        }

        EnsureOverLimitProvidersPresent(byProvider, sparkBuckets, providerMap);
        return ToProviderRows(byProvider, providerMap, recentUsageHours, preferOkDuration: true);
    }

    private List<GetOverviewStatsResponse.ProviderRow> BuildProvidersFromHourly(
        IEnumerable<HourlySample> hours,
        long windowStart,
        long nowMs,
        ProviderMap providerMap,
        Dictionary<string, List<(long Hour, long Bytes)>> recentUsageHours)
    {
        var (sparkStart, sparkSize, sparkBuckets) = ResolveSparkWindow(windowStart, nowMs, OneDay);

        var byProvider = new Dictionary<string, ProviderAccumulator>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in hours)
        {
            var key = providerMap.Canonicalize(h.Provider);
            if (!byProvider.TryGetValue(key, out var acc))
                byProvider[key] = acc = new ProviderAccumulator(sparkBuckets);
            acc.Articles += h.Articles;
            acc.Missing += h.Missing;
            acc.Errors += Math.Max(0L, h.Errors - h.Missing);
            acc.Rescued += h.FailoverSaves;
            acc.SumDurationMs += h.SumDurationMs;
            acc.Bytes += h.BytesFetched;
            var idx = (int)((h.Hour - sparkStart) / sparkSize);
            if (idx >= 0 && idx < sparkBuckets) acc.Spark[idx] += h.Articles;
        }

        EnsureOverLimitProvidersPresent(byProvider, sparkBuckets, providerMap);
        return ToProviderRows(byProvider, providerMap, recentUsageHours, preferOkDuration: false);
    }

    private void EnsureOverLimitProvidersPresent(
        Dictionary<string, ProviderAccumulator> byProvider,
        int sparkBuckets,
        ProviderMap providerMap)
    {
        foreach (var (id, cfg) in providerMap.ConfigById)
        {
            if (cfg.Type == ProviderType.Disabled) continue;
            var overLimit = ProviderUsageHelper.IsOverLimit(bytesTracker, cfg);
            var statUntrusted = statTrustTracker is not null &&
                                statTrustTracker.TryGetHostStatus(cfg.Host, out var trust) &&
                                trust.Untrusted;
            if (!overLimit && !statUntrusted) continue;
            if (!byProvider.ContainsKey(id))
                byProvider[id] = new ProviderAccumulator(sparkBuckets);
        }
    }

    private List<GetOverviewStatsResponse.ProviderRow> ToProviderRows(
        Dictionary<string, ProviderAccumulator> byProvider,
        ProviderMap providerMap,
        Dictionary<string, List<(long Hour, long Bytes)>> recentUsageHours,
        bool preferOkDuration) =>
        byProvider
            .Select(kv =>
            {
                var key = kv.Key;
                var acc = kv.Value;
                providerMap.ConfigById.TryGetValue(key, out var cfg);

                long? bytesUsed = null;
                long? byteLimit = null;
                bool overLimit = false;
                double? daysRemaining = null;
                if (cfg is { ByteLimit: > 0 })
                {
                    var used = ProviderUsageHelper.ComputeUsage(bytesTracker, cfg);
                    recentUsageHours.TryGetValue(cfg.Id, out var recentHours);
                    var (_, remaining) = ProviderUsageHelper.ComputeBurnRate(cfg, used, recentHours);
                    bytesUsed = used;
                    byteLimit = cfg.ByteLimit;
                    overLimit = ProviderUsageHelper.IsOverLimit(bytesTracker, cfg);
                    daysRemaining = remaining;
                }

                var avgDurationMs = preferOkDuration
                    ? (acc.OkArticles > 0 ? (double)acc.SumOkDurationMs / acc.OkArticles : 0)
                    : (acc.Articles > 0 ? (double)acc.SumDurationMs / acc.Articles : 0);

                var resolvedHost = providerMap.ResolveHost(key);
                StatTrustSnapshot trustSnapshot = default;
                var hasTrust = statTrustTracker is not null &&
                               statTrustTracker.TryGetHostStatus(resolvedHost ?? key, out trustSnapshot);

                return new GetOverviewStatsResponse.ProviderRow
                {
                    Provider = key,
                    Host = resolvedHost,
                    Nickname = providerMap.ResolveNickname(key),
                    Role = providerMap.ResolveRole(key),
                    Articles = acc.Articles,
                    BytesFetched = acc.Bytes,
                    Missing = acc.Missing,
                    Errors = acc.Errors,
                    Rescued = acc.Rescued,
                    AvgDurationMs = avgDurationMs,
                    MissingRate = acc.Articles > 0 ? (double)acc.Missing / acc.Articles : 0,
                    ErrorRate = acc.Articles > 0 ? (double)acc.Errors / acc.Articles : 0,
                    Spark = acc.Spark.ToList(),
                    BytesUsed = bytesUsed,
                    ByteLimit = byteLimit,
                    OverLimit = overLimit,
                    DaysRemaining = daysRemaining,
                    MaxConnections = cfg?.MaxConnections,
                    StatUntrusted = hasTrust && trustSnapshot.Untrusted,
                    StatLieRate = hasTrust && trustSnapshot.CorrelatedSamples > 0 ? trustSnapshot.LieRate : null,
                    StatCorrelatedSamples = hasTrust && trustSnapshot.CorrelatedSamples > 0 ? trustSnapshot.CorrelatedSamples : null,
                };
            })
            .OrderByDescending(r => r.Articles)
            .ThenByDescending(r => r.OverLimit)
            .ToList();

    private static string DescribeRole(ProviderType type) => type switch
    {
        ProviderType.Pooled => "primary",
        ProviderType.BackupAndStats or ProviderType.BackupOnly => "backup",
        ProviderType.HealthChecksOnly => "health",
        _ => "disabled",
    };

    internal static (long Start, long Size, int Count) ResolveSparkWindow(long windowStart, long nowMs, long size)
    {
        // The All view uses the most recent retained year, never the Unix epoch.
        if (windowStart == 0) windowStart = nowMs - 365 * OneDay;
        var start = windowStart - windowStart % size;
        return (start, size, (int)((nowMs - start) / size) + 1);
    }

    internal static List<GetOverviewStatsResponse.ThroughputPoint> FillThroughputGaps(
        List<GetOverviewStatsResponse.ThroughputPoint> points, long windowStart, long nowMs, long bucketSize)
    {
        if (points.Count == 0) return points;
        var start = windowStart == 0 ? points.Min(p => p.Bucket) : windowStart;
        start -= start % bucketSize;
        var byBucket = points.ToDictionary(p => p.Bucket);
        var result = new List<GetOverviewStatsResponse.ThroughputPoint>();
        for (var bucket = start; bucket <= nowMs; bucket += bucketSize)
            result.Add(byBucket.GetValueOrDefault(bucket) ?? new GetOverviewStatsResponse.ThroughputPoint { Bucket = bucket });
        return result;
    }

    private static GetOverviewStatsResponse.HeatmapBlock BuildHeatmapFromFetches(
        List<FetchSample> fetches,
        long nowMs)
    {
        var hourEnd = nowMs - (nowMs % OneHour);
        var windowStart = hourEnd - 23 * OneHour;
        var byBucket = new Dictionary<long, long>();
        long max = 0;

        foreach (var f in fetches)
        {
            var bucket = f.At - (f.At % OneHour);
            if (bucket < windowStart) continue;
            var c = byBucket.GetValueOrDefault(bucket) + 1;
            byBucket[bucket] = c;
            if (c > max) max = c;
        }

        return new GetOverviewStatsResponse.HeatmapBlock
        {
            MaxCell = max,
            Mode = "day",
            WindowStartMs = windowStart,
            WindowEndMs = hourEnd,
            BucketSizeMs = OneHour,
            Cells = byBucket
                .Select(kv => new GetOverviewStatsResponse.HeatmapCell
                {
                    Bucket = kv.Key,
                    Count = kv.Value,
                })
                .OrderBy(c => c.Bucket)
                .ToList(),
        };
    }

    private static async Task<GetOverviewStatsResponse.HeatmapBlock> BuildHeatmapFromHourlyAsync(
        MetricsDbContext metrics,
        GetOverviewStatsRequest.OverviewWindow window,
        long nowMs,
        CancellationToken ct)
    {
        var (mode, bucketSize, windowStart, windowEnd, queryStart) = ResolveHeatmapWindow(window, nowMs);

        var hourly = await metrics.ProviderHourly
            .Where(h => h.Hour >= queryStart)
            .GroupBy(h => h.Hour)
            .Select(g => new { Hour = g.Key, Articles = g.Sum(x => x.Articles) })
            .ToListAsync(ct).ConfigureAwait(false);

        var byBucket = new Dictionary<long, long>();
        long max = 0;
        foreach (var h in hourly)
        {
            var bucket = h.Hour - (h.Hour % bucketSize);
            var c = byBucket.GetValueOrDefault(bucket) + h.Articles;
            byBucket[bucket] = c;
            if (bucket >= windowStart && c > max) max = c;
        }

        return new GetOverviewStatsResponse.HeatmapBlock
        {
            MaxCell = max,
            Mode = mode,
            WindowStartMs = windowStart,
            WindowEndMs = windowEnd,
            BucketSizeMs = bucketSize,
            Cells = byBucket
                .Select(kv => new GetOverviewStatsResponse.HeatmapCell
                {
                    Bucket = kv.Key,
                    Count = kv.Value,
                })
                .OrderBy(c => c.Bucket)
                .ToList(),
        };
    }

    private static (string Mode, long BucketSize, long WindowStart, long WindowEnd, long QueryStart) ResolveHeatmapWindow(
        GetOverviewStatsRequest.OverviewWindow window, long nowMs)
    {
        var hourEnd = nowMs - (nowMs % OneHour);
        var dayEnd = nowMs - (nowMs % OneDay);

        // Fetch an extra day of hourly buckets so non-UTC clients can align
        // week (7 local days) and month (30 local days) cleanly without missing edge hours.
        return window switch
        {
            GetOverviewStatsRequest.OverviewWindow.Last24Hours
                => ("day", OneHour, hourEnd - 23 * OneHour, hourEnd, hourEnd - 23 * OneHour),

            GetOverviewStatsRequest.OverviewWindow.Last7Days
                => ("week", OneHour, dayEnd - 6 * OneDay, hourEnd, dayEnd - 7 * OneDay),

            GetOverviewStatsRequest.OverviewWindow.Last30Days
                => ("month", OneHour, dayEnd - 29 * OneDay, hourEnd, dayEnd - 30 * OneDay),

            GetOverviewStatsRequest.OverviewWindow.AllTime
                => ("year", OneDay, AlignYearStart(dayEnd), dayEnd, AlignYearStart(dayEnd) - OneDay),

            _ => ("week", OneHour, dayEnd - 6 * OneDay, hourEnd, dayEnd - 7 * OneDay),
        };
    }

    private static long AlignYearStart(long todayDayStart)
    {
        var todayDow = ((int)DateTimeOffset.FromUnixTimeMilliseconds(todayDayStart).UtcDateTime.DayOfWeek + 6) % 7;
        var thisWeekMonday = todayDayStart - todayDow * OneDay;
        return thisWeekMonday - 52 * 7 * OneDay;
    }

    private static GetOverviewStatsResponse.LatencyBlock BuildLatency(IEnumerable<int> okDurationsMs)
    {
        var samples = okDurationsMs.ToList();
        if (samples.Count == 0) return new GetOverviewStatsResponse.LatencyBlock();

        samples.Sort();
        int Pct(double p)
        {
            var idx = (int)Math.Ceiling(p * samples.Count) - 1;
            return samples[Math.Clamp(idx, 0, samples.Count - 1)];
        }

        var buckets = new List<GetOverviewStatsResponse.LatencyBucket>();
        for (var i = 0; i < LatencyBucketEdges.Length - 1; i++)
        {
            var lo = LatencyBucketEdges[i];
            var hi = LatencyBucketEdges[i + 1];
            var count = samples.Count(d => d >= lo && d < hi);
            if (count == 0 && lo > 0) continue;
            buckets.Add(new GetOverviewStatsResponse.LatencyBucket { LoMs = lo, HiMs = hi, Count = count });
        }

        return new GetOverviewStatsResponse.LatencyBlock
        {
            P50Ms = Pct(0.50),
            P95Ms = Pct(0.95),
            P99Ms = Pct(0.99),
            Samples = samples.Count,
            Buckets = buckets,
        };
    }

    private static List<GetOverviewStatsResponse.ErrorSlice> BuildErrors(IEnumerable<SegmentFetch.FetchStatus> statuses)
    {
        var counts = new Dictionary<SegmentFetch.FetchStatus, long>();
        foreach (var s in statuses)
        {
            if (s == SegmentFetch.FetchStatus.Ok) continue;
            counts[s] = counts.GetValueOrDefault(s) + 1;
        }

        return counts
            .Select(kv => new GetOverviewStatsResponse.ErrorSlice
            {
                Status = kv.Key.ToString(),
                Count = kv.Value,
            })
            .OrderByDescending(s => s.Count)
            .ToList();
    }

    private async Task<GetOverviewStatsResponse.CatalogueBlock> BuildCatalogueAsync(CancellationToken ct)
    {
        // DavItem.CreatedAt is stored using DateTime.Now (server local time).
        var sevenDaysAgo = DateTime.Now.AddDays(-7);

        var files = davDb.Ctx.Items.Where(i => i.Type == DavItem.ItemType.UsenetFile);
        var fileCount = await files.CountAsync(ct).ConfigureAwait(false);
        var totalBytes = await files.SumAsync(i => (long?)i.FileSize, ct).ConfigureAwait(false) ?? 0L;
        var largest = await files.MaxAsync(i => (long?)i.FileSize, ct).ConfigureAwait(false) ?? 0L;
        var addedRecently = await files
            .Where(i => i.CreatedAt >= sevenDaysAgo)
            .CountAsync(ct).ConfigureAwait(false);

        return new GetOverviewStatsResponse.CatalogueBlock
        {
            FileCount = fileCount,
            TotalBytes = totalBytes,
            LargestFileBytes = largest,
            AddedLast7Days = addedRecently,
        };
    }

    internal static GetOverviewStatsResponse.SessionsBlock BuildSessionsBlock(IReadOnlyList<SessionSample> list)
    {
        if (list.Count == 0) return new GetOverviewStatsResponse.SessionsBlock();

        var playback = list
            .Where(s => s.BytesServed > PlaybackHistory.ProbeMaxBytesServed || !string.IsNullOrEmpty(s.PlexPurpose))
            .ToList();

        var stalled = list.LongCount(s =>
            s.UpstreamStalls > 0 ||
            s.ZeroFilledSegments > 0 ||
            s.EndReason is ReadSession.EndReasonCode.Timeout or ReadSession.EndReasonCode.Error);
        var zeroFilled = list.LongCount(s => s.ZeroFilledSegments > 0);

        return new GetOverviewStatsResponse.SessionsBlock
        {
            Count = list.Count,
            PlaybackCount = playback.Count,
            ProbeCount = list.Count - playback.Count,
            TotalBytesServed = list.Sum(x => x.BytesServed),
            TotalBytesFetched = list.Sum(x => x.BytesFetched),
            AvgDurationMs = (long)list.Average(x => (double)x.DurationMs),
            LongestDurationMs = list.Max(x => x.DurationMs),
            PlaybackAvgDurationMs = playback.Count > 0 ? (long)playback.Average(x => (double)x.DurationMs) : 0,
            PlaybackLongestDurationMs = playback.Count > 0 ? playback.Max(x => x.DurationMs) : 0,
            BiggestReadBytes = list.Max(x => x.BytesServed),
            StalledSessions = stalled,
            ZeroFilledSessions = zeroFilled,
            CacheHits = list.Sum(x => x.CacheHits),
            CacheMisses = list.Sum(x => x.CacheMisses),
        };
    }

    private async Task<List<GetOverviewStatsResponse.IndexerRow>> BuildIndexersAsync(
        GetOverviewStatsRequest.OverviewWindow window,
        long windowMs,
        CancellationToken ct)
    {
        // HistoryItem.CreatedAt is stored using DateTime.Now (server local time).
        var query = davDb.Ctx.HistoryItems.Where(h => h.IndexerName != null);
        if (window != GetOverviewStatsRequest.OverviewWindow.AllTime)
        {
            var cutoff = DateTime.Now.AddMilliseconds(-windowMs);
            query = query.Where(h => h.CreatedAt >= cutoff);
        }

        var rows = await query
            .GroupBy(h => h.IndexerName!)
            .Select(g => new
            {
                Name = g.Key,
                Completed = (long)g.Count(x => x.DownloadStatus == HistoryItem.DownloadStatusOption.Completed),
                Failed = (long)g.Count(x => x.DownloadStatus == HistoryItem.DownloadStatusOption.Failed),
                BytesCompleted = g
                    .Where(x => x.DownloadStatus == HistoryItem.DownloadStatusOption.Completed)
                    .Sum(x => (long?)x.TotalSegmentBytes) ?? 0L,
                AvgSecondsRaw = g
                    .Where(x => x.DownloadStatus == HistoryItem.DownloadStatusOption.Completed)
                    .Average(x => (double?)x.DownloadTimeSeconds),
            })
            .ToListAsync(ct).ConfigureAwait(false);

        return rows
            .Select(r => new GetOverviewStatsResponse.IndexerRow
            {
                Name = r.Name,
                Completed = r.Completed,
                Failed = r.Failed,
                BytesCompleted = r.BytesCompleted,
                AvgSeconds = (int)(r.AvgSecondsRaw ?? 0),
                SuccessRate = r.Completed + r.Failed > 0 ? (double)r.Completed / (r.Completed + r.Failed) : 0,
            })
            .OrderByDescending(r => r.Completed + r.Failed)
            .ToList();
    }

    private async Task<GetOverviewStatsResponse.HealthBlock> BuildHealthAsync(CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        var tomorrow = today.AddDays(1);
        var firstDay = today.AddDays(-29);

        var stats = await davDb.GetHealthCheckStatsAsync(firstDay, tomorrow, ct).ConfigureAwait(false);
        var attentionCount = await HealthCheckQueries.IssueResults(davDb.Ctx.HealthCheckResults, linkFilter?.CachedSkipped)
            .CountAsync(ct).ConfigureAwait(false);
        var resolvedCount = await HealthCheckQueries
            .RepairedResults(davDb.Ctx.HealthCheckResults, davDb.Ctx.HealthRecoveries)
            .CountAsync(ct).ConfigureAwait(false);

        return new GetOverviewStatsResponse.HealthBlock
        {
            AttentionCount = attentionCount,
            ResolvedCount = resolvedCount,
            CheckedLast30Days = stats.Sum(s => s.Count),
            HealthyLast30Days = stats.Where(s => s.Result == HealthCheckResult.HealthResult.Healthy).Sum(s => s.Count),
            UnhealthyLast30Days = stats.Where(s => s.Result == HealthCheckResult.HealthResult.Unhealthy).Sum(s => s.Count),
            UnverifiedLast30Days = stats.Where(s => s.Result == HealthCheckResult.HealthResult.Unverified).Sum(s => s.Count),
        };
    }

    private async Task<GetOverviewStatsResponse.QueueBlock> BuildQueueAsync(
        GetOverviewStatsRequest.OverviewWindow window,
        long windowMs,
        CancellationToken ct)
    {
        var queuedCount = await davDb.Ctx.QueueItems.CountAsync(ct).ConfigureAwait(false);
        var (inProgressItem, inProgressPct) = queueManager.GetInProgressQueueItem();

        var historyQuery = davDb.Ctx.HistoryItems.AsQueryable();
        if (window != GetOverviewStatsRequest.OverviewWindow.AllTime)
        {
            var cutoff = DateTime.Now.AddMilliseconds(-windowMs);
            historyQuery = historyQuery.Where(h => h.CreatedAt >= cutoff);
        }

        var statusCounts = await historyQuery
            .GroupBy(h => h.DownloadStatus)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToListAsync(ct).ConfigureAwait(false);

        return new GetOverviewStatsResponse.QueueBlock
        {
            QueuedCount = queuedCount,
            InProgressName = inProgressItem?.JobName,
            InProgressPercent = inProgressPct,
            CompletedInWindow = statusCounts
                .Where(x => x.Status == HistoryItem.DownloadStatusOption.Completed)
                .Sum(x => x.Count),
            FailedInWindow = statusCounts
                .Where(x => x.Status == HistoryItem.DownloadStatusOption.Failed)
                .Sum(x => x.Count),
        };
    }

    private GetOverviewStatsResponse.PipelineHealthBlock BuildPipelineHealth()
    {
        var s = metricsWriter.Stats;
        var dropped = s.DroppedFetches + s.DroppedEvents + s.DroppedSessions + s.DroppedFailoverMisses;
        return new GetOverviewStatsResponse.PipelineHealthBlock
        {
            DroppedTotal = dropped,
            DroppedFetches = s.DroppedFetches,
            DroppedSessions = s.DroppedSessions,
            DroppedFailoverMisses = s.DroppedFailoverMisses,
            LastFlushLagMs = s.LastFlushLagMs,
        };
    }

    private static async Task<GetOverviewStatsResponse.LifetimeBlock> BuildLifetimeAsync(
        MetricsDbContext metrics,
        CancellationToken ct)
    {
        var bytesFetched = await metrics.ProviderHourly
            .SumAsync(x => (long?)x.BytesFetched, ct).ConfigureAwait(false) ?? 0L;
        var articles = await metrics.ProviderHourly
            .SumAsync(x => (long?)x.Articles, ct).ConfigureAwait(false) ?? 0L;
        var firstHour = await metrics.ProviderHourly
            .OrderBy(x => x.Hour)
            .Select(x => (long?)x.Hour)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var sessionCount = await metrics.ReadSessions.CountAsync(ct).ConfigureAwait(false);
        var bytesRead = await metrics.ReadSessions
            .SumAsync(x => (long?)x.BytesServed, ct).ConfigureAwait(false) ?? 0L;
        var readMs = await metrics.ReadSessions
            .SumAsync(x => (long?)x.DurationMs, ct).ConfigureAwait(false) ?? 0L;

        return new GetOverviewStatsResponse.LifetimeBlock
        {
            BytesFetched = bytesFetched,
            BytesRead = bytesRead,
            Articles = articles,
            ReadSessions = sessionCount,
            ReadSeconds = readMs / 1000,
            FirstSeenAt = firstHour,
        };
    }

    private static async Task<GetOverviewStatsResponse.RecordsBlock> BuildRecordsAsync(
        MetricsDbContext metrics,
        CancellationToken ct)
    {
        var dayRow = await metrics.ProviderHourly
            .GroupBy(x => x.Hour / OneDay)
            .Select(g => new { DayBucket = g.Key, Bytes = g.Sum(x => x.BytesFetched) })
            .OrderByDescending(x => x.Bytes)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        var hourRow = await metrics.ProviderHourly
            .GroupBy(x => x.Hour)
            .Select(g => new { Hour = g.Key, Bytes = g.Sum(x => x.BytesFetched) })
            .OrderByDescending(x => x.Bytes)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return new GetOverviewStatsResponse.RecordsBlock
        {
            BestDayBytes = dayRow?.Bytes ?? 0,
            BestDayAt = dayRow != null ? dayRow.DayBucket * OneDay : null,
            BestHourBytes = hourRow?.Bytes ?? 0,
            BestHourAt = hourRow?.Hour,
        };
    }

    internal sealed record FetchSample(
        long At,
        string Provider,
        SegmentFetch.FetchStatus Status,
        int DurationMs,
        int Retries);

    internal sealed record HourlySample(
        long Hour,
        string Provider,
        long Articles,
        long BytesFetched,
        long Errors,
        long Missing,
        long FailoverSaves,
        long SumDurationMs);

    internal sealed record SessionSample(
        long StartedAt,
        long EndedAt,
        int DurationMs,
        long BytesServed,
        long BytesFetched,
        int FailoverSaves,
        int UpstreamStalls,
        int ZeroFilledSegments,
        int CacheHits,
        int CacheMisses,
        ReadSession.EndReasonCode EndReason,
        string? PlexPurpose);

    internal sealed class ProviderMap(
        Dictionary<string, string> canonicalByKey,
        Dictionary<string, string> hostByKey,
        Dictionary<string, string?> nicknameByKey,
        Dictionary<string, string> roleByKey,
        Dictionary<string, UsenetProviderConfig.ConnectionDetails> configById)
    {
        public IReadOnlyDictionary<string, UsenetProviderConfig.ConnectionDetails> ConfigById => configById;

        public string Canonicalize(string key) =>
            canonicalByKey.TryGetValue(key, out var canonical) ? canonical : key;

        public string? ResolveHost(string key) =>
            hostByKey.TryGetValue(key, out var host) ? host : null;

        public string? ResolveNickname(string key) =>
            nicknameByKey.TryGetValue(key, out var nickname) ? nickname : null;

        public string? ResolveRole(string key) =>
            roleByKey.TryGetValue(key, out var role) ? role : null;
    }

    private sealed class ThroughputAccumulator
    {
        public long Articles, Errors, Missing, BytesFetched, BytesServed;
    }

    private sealed class ProviderAccumulator
    {
        public long Articles, OkArticles, Missing, Errors, Rescued, SumDurationMs, SumOkDurationMs, Bytes;
        public readonly long[] Spark;
        public ProviderAccumulator(int n) { Spark = new long[n]; }
    }
}
