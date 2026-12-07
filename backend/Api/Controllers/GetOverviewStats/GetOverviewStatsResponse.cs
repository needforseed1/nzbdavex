namespace NzbWebDAV.Api.Controllers.GetOverviewStats;

public class GetOverviewStatsResponse
{
    public string Window { get; init; } = "24h";
    public LiveTiles Tiles { get; init; } = new();
    public List<ThroughputPoint> Throughput { get; init; } = new();
    public long TotalArticles { get; init; }
    // Real fetch faults (timeouts, network, auth, corrupt, other), excluding 430 Not Found.
    public long TotalErrors { get; init; }
    // 430 Not Found responses across providers.
    public long TotalMissing { get; init; }
    public long TotalBytesFetched { get; init; }
    public List<ProviderRow> Providers { get; init; } = new();
    public CatalogueBlock Catalogue { get; init; } = new();
    public SessionsBlock Sessions { get; init; } = new();

    public HeatmapBlock Heatmap { get; init; } = new();
    public LatencyBlock Latency { get; init; } = new();
    public List<ErrorSlice> Errors { get; init; } = new();
    public List<IndexerRow> Indexers { get; init; } = new();
    public List<IndexerApiUsageRow> IndexerApiUsage { get; init; } = new();
    public LifetimeBlock Lifetime { get; init; } = new();
    public RecordsBlock Records { get; init; } = new();
    public FailoverBlock Failover { get; init; } = new();
    public HealthBlock Health { get; init; } = new();
    public QueueBlock Queue { get; init; } = new();
    public PipelineHealthBlock Pipeline { get; init; } = new();

    public class LiveTiles
    {
        public int ActiveReads { get; init; }
        public long ArticlesPerMinute { get; init; }
        public long ErrorsPerMinute { get; init; }
        public long MissingPerMinute { get; init; }
        public long BytesServedPerMinute { get; init; }
        public long BytesFetchedPerMinute { get; init; }
    }

    public class ThroughputPoint
    {
        public long Bucket { get; init; }
        public long Articles { get; init; }
        public long Errors { get; init; }
        public long Missing { get; init; }
        public long BytesFetched { get; init; }
        public long BytesServed { get; init; }
    }

    public class ProviderRow
    {
        public string Provider { get; init; } = "";
        public string? Host { get; init; }
        public string? Nickname { get; init; }
        public long Articles { get; init; }
        // "primary", "backup", "health" or "disabled"; null once removed from config.
        public string? Role { get; init; }
        public long BytesFetched { get; init; }
        // The provider answered that it does not have the article.
        public long Missing { get; init; }
        // Failed attempts other than Missing: timeouts, network, auth, corrupt data.
        public long Errors { get; init; }
        // Articles this provider delivered after an earlier provider missed or failed.
        public long Rescued { get; init; }
        public double AvgDurationMs { get; init; }
        public double MissingRate { get; init; }
        public double ErrorRate { get; init; }
        public List<long> Spark { get; init; } = new();
        // Optional data-cap & connection metadata for configured providers.
        public long? BytesUsed { get; init; }
        public long? ByteLimit { get; init; }
        public bool OverLimit { get; init; }
        public double? DaysRemaining { get; init; }
        public int? MaxConnections { get; init; }
        public bool StatUntrusted { get; init; }
        public double? StatLieRate { get; init; }
        public int? StatCorrelatedSamples { get; init; }
    }

    public class CatalogueBlock
    {
        public long FileCount { get; init; }
        public long TotalBytes { get; init; }
        public long LargestFileBytes { get; init; }
        public long AddedLast7Days { get; init; }
    }

    public class SessionsBlock
    {
        public long Count { get; init; }
        public long PlaybackCount { get; init; }
        public long ProbeCount { get; init; }
        public long TotalBytesServed { get; init; }
        public long TotalBytesFetched { get; init; }
        public long AvgDurationMs { get; init; }
        public long LongestDurationMs { get; init; }
        public long PlaybackAvgDurationMs { get; init; }
        public long PlaybackLongestDurationMs { get; init; }
        public long BiggestReadBytes { get; init; }
        public long StalledSessions { get; init; }
        public long ZeroFilledSessions { get; init; }
        public long CacheHits { get; init; }
        public long CacheMisses { get; init; }
    }

    public class HeatmapBlock
    {
        public long MaxCell { get; init; }
        public string Mode { get; init; } = "week";
        public long WindowStartMs { get; init; }
        public long WindowEndMs { get; init; }
        public long BucketSizeMs { get; init; }
        public List<HeatmapCell> Cells { get; init; } = new();
    }

    public class HeatmapCell
    {
        public long Bucket { get; init; }
        public long Count { get; init; }
    }

    /// <summary>Fetch-duration percentiles + log-scale histogram for the window.</summary>
    public class LatencyBlock
    {
        public int P50Ms { get; init; }
        public int P95Ms { get; init; }
        public int P99Ms { get; init; }
        public int Samples { get; init; }
        public List<LatencyBucket> Buckets { get; init; } = new();
    }

    public class LatencyBucket
    {
        public int LoMs { get; init; }
        public int HiMs { get; init; }
        public long Count { get; init; }
    }

    /// <summary>Share of each non-OK fetch status, for the breakdown bar.</summary>
    public class ErrorSlice
    {
        public string Status { get; init; } = "";
        public long Count { get; init; }
    }

    /// <summary>Per-indexer aggregate over the selected window from HistoryItems.</summary>
    public class IndexerRow
    {
        public string Name { get; init; } = "";
        public long Completed { get; init; }
        public long Failed { get; init; }
        public long BytesCompleted { get; init; }
        public int AvgSeconds { get; init; }
        public double SuccessRate { get; init; }
    }

    /// <summary>
    /// Per-indexer hit-limit usage in the current reset window. ApiHitLimit and
    /// DownloadHitLimit are null when no limit is configured. ResetAtMs is the unix-ms
    /// timestamp of the next reset boundary (or oldest-hit expiry for rolling 24h windows).
    /// </summary>
    public class IndexerApiUsageRow
    {
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public int ApiHits { get; init; }
        public int? ApiHitLimit { get; init; }
        public int DownloadHits { get; init; }
        public int? DownloadHitLimit { get; init; }
        public long? ResetAtMs { get; init; }
        public int? ResetHourUtc { get; init; }
        public bool IsRolling { get; init; }
    }

    /// <summary>
    /// Retained totals: provider metrics up to 365 days, completed sessions up to 90 days.
    /// </summary>
    public class LifetimeBlock
    {
        public long BytesFetched { get; init; }
        public long BytesRead { get; init; }
        public long Articles { get; init; }
        public long ReadSessions { get; init; }
        public long ReadSeconds { get; init; }
        public long? FirstSeenAt { get; init; }
    }

    /// <summary>
    /// Personal-best records — "your busiest day", "your busiest hour". Bytes-fetched
    /// here is what the providers actually delivered (downstream of the byte tracker).
    /// </summary>
    public class RecordsBlock
    {
        public long BestDayBytes { get; init; }
        public long? BestDayAt { get; init; }
        public long BestHourBytes { get; init; }
        public long? BestHourAt { get; init; }
    }

    public class FailoverBlock
    {
        public long ArticlesRecovered { get; init; }
        public long? PreviousArticlesRecovered { get; init; }
        public long SegmentsCovered { get; init; }
        public long ReadsSaved { get; init; }
        public long ReadSessions { get; init; }
        public long TotalArticles { get; init; }
        public long BucketSizeMs { get; init; }
        public List<FailoverProvider> RescuedBy { get; init; } = new();
        public List<FailoverFrom> RescuedFrom { get; init; } = new();
        public List<FailoverReason> Reasons { get; init; } = new();
        public List<FailoverBucket> Buckets { get; init; } = new();
    }

    public class FailoverProvider
    {
        public string Provider { get; init; } = "";
        public string? Host { get; init; }
        public string? Nickname { get; init; }
        public long Saves { get; init; }
    }

    public class FailoverFrom
    {
        public string Provider { get; init; } = "";
        public string? Host { get; init; }
        public string? Nickname { get; init; }
        public long Misses { get; init; }
    }

    public class FailoverReason
    {
        public string Status { get; init; } = "";
        public long Count { get; init; }
    }

    public class FailoverBucket
    {
        public long Bucket { get; init; }
        public List<long> Counts { get; init; } = new();
    }

    public class HealthBlock
    {
        public int AttentionCount { get; init; }
        public int ResolvedCount { get; init; }
        public int CheckedLast30Days { get; init; }
        public int HealthyLast30Days { get; init; }
        public int UnhealthyLast30Days { get; init; }
        public int UnverifiedLast30Days { get; init; }
    }

    public class QueueBlock
    {
        public int QueuedCount { get; init; }
        public string? InProgressName { get; init; }
        public int? InProgressPercent { get; init; }
        public long CompletedInWindow { get; init; }
        public long FailedInWindow { get; init; }
    }

    public class PipelineHealthBlock
    {
        public long DroppedTotal { get; init; }
        public long DroppedFetches { get; init; }
        public long DroppedSessions { get; init; }
        public long DroppedFailoverMisses { get; init; }
        public long LastFlushLagMs { get; init; }
    }
}
