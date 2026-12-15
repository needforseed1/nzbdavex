using System.Text.Json;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services.Metrics;
using NzbWebDAV.Services.Plex;

namespace NzbWebDAV.Services;

/// <summary>
/// Finalizes one registry session into durable playback history. Provider usage
/// and request diagnostics are consumed exactly once after the registry removes
/// the session from its active lifecycle.
/// </summary>
public sealed class PlaybackSessionRecorder(
    ProviderUsageTracker usageTracker,
    PlaybackSessionStats playbackSessionStats,
    MetricsWriter metricsWriter,
    PlexReadAttributionMonitor? plexAttributionMonitor = null)
{
    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Record(ActiveReadSessionSnapshot entry)
    {
        var failoverSaves = usageTracker.GetFailoverSaves(entry.Id);
        var segmentsByProvider = usageTracker.Snapshot(entry.Id);
        var bytesByProvider = usageTracker.SnapshotBytes(entry.Id);
        usageTracker.Clear(entry.Id);
        var totals = playbackSessionStats.Take(entry.Id);

        var session = BuildSession(
            entry,
            failoverSaves,
            segmentsByProvider,
            bytesByProvider,
            totals);
        var plex = plexAttributionMonitor?.Match(
            entry.StartedAt,
            entry.LastActivityAt,
            entry.DavItemId,
            entry.ClientUserAgent,
            totals?.UpstreamWaitWindows);
        if (plex is not null)
        {
            session.PlexPurpose = plex.Purpose;
            session.PlexConfidence = plex.Confidence;
            session.PlexProduct = plex.Product;
            session.PlexPlayer = plex.Player;
            session.PlexPlatform = plex.Platform;
            session.PlexRatingKey = plex.RatingKey;
            session.PlexDetail = plex.Detail;
            session.PlexIsTranscode = plex.IsTranscode;
            session.PlexPlaybackImpact = plex.PlaybackImpact;
        }
        plexAttributionMonitor?.ReleaseRead(entry.Id);
        metricsWriter.RecordSession(session);
    }

    internal static ReadSession BuildSession(
        ActiveReadSessionSnapshot entry,
        long failoverSaves,
        IReadOnlyDictionary<string, long> segmentsByProvider,
        IReadOnlyDictionary<string, long> bytesByProvider,
        PlaybackSessionTotals? totals)
    {
        var bytesFetched = bytesByProvider.Values.Sum();
        return new ReadSession
        {
            Id = entry.Id,
            StartedAt = entry.StartedAt.ToUnixTimeMilliseconds(),
            EndedAt = entry.LastActivityAt.ToUnixTimeMilliseconds(),
            DurationMs = (int)Math.Min(
                int.MaxValue,
                (entry.LastActivityAt - entry.StartedAt).TotalMilliseconds),
            Path = entry.Path,
            FileSize = entry.FileSize,
            BytesServed = entry.BytesRead,
            BytesFetched = bytesFetched,
            FailoverSaves = (int)Math.Min(int.MaxValue, failoverSaves),
            ClientUserAgent = entry.ClientUserAgent,
            ClientIp = entry.ClientIp,
            EndReason = entry.EndReason,
            FileName = string.IsNullOrWhiteSpace(entry.FileName) ? null : entry.FileName,
            DavItemId = entry.DavItemId,
            HistoryItemId = entry.HistoryItemId,
            RequestCount = totals?.RequestCount ?? 0,
            FirstByteMs = ToInt(totals?.FirstByteMs),
            MaxOffset = Math.Max(entry.MaxOffset, totals?.MaxOffset ?? 0),
            UpstreamStalls = totals?.UpstreamStalls ?? 0,
            MaxUpstreamStallMs = ToInt(totals?.MaxUpstreamStallMs) ?? 0,
            TotalUpstreamStallMs = totals?.TotalUpstreamStallMs ?? 0,
            UpstreamWaitWallMs = totals?.UpstreamWaitWallMs ?? 0,
            MaxUpstreamWaitWallMs =
                ToInt(totals?.MaxUpstreamWaitWallMs) ?? 0,
            HeadOfLineStalls = totals?.HeadOfLineStalls ?? 0,
            TotalHeadOfLineStallMs = totals?.TotalHeadOfLineStallMs ?? 0,
            DownstreamStalls = totals?.DownstreamStalls ?? 0,
            MaxDownstreamStallMs = ToInt(totals?.MaxDownstreamStallMs) ?? 0,
            TotalDownstreamStallMs = totals?.TotalDownstreamStallMs ?? 0,
            FallbackRescues = totals?.FallbackRescues ?? 0,
            ProviderRotations = totals?.ProviderRotations ?? 0,
            FallbackBudgetExhaustions = totals?.FallbackBudgetExhaustions ?? 0,
            CacheHits = totals?.CacheHits ?? 0,
            CacheMisses = totals?.CacheMisses ?? 0,
            ConnectionPermitWaits = totals?.ConnectionPermitWaits ?? 0,
            MaxConnectionPermitWaitMs = ToInt(totals?.MaxConnectionPermitWaitMs) ?? 0,
            ProviderPoolWaits = totals?.ProviderPoolWaits ?? 0,
            MaxProviderPoolWaitMs = ToInt(totals?.MaxProviderPoolWaitMs) ?? 0,
            ZeroFilledSegments = totals?.ZeroFilledSegments ?? 0,
            ZeroFilledBytes = totals?.ZeroFilledBytes ?? 0,
            BodyStallRecoveries = totals?.BodyStallRecoveries ?? 0,
            AverageReadAheadBytes = totals?.AverageReadAheadBytes,
            MinimumReadAheadBytes = totals?.MinimumReadAheadBytes,
            ProviderStatsJson = BuildProviderStatsJson(
                segmentsByProvider,
                bytesByProvider,
                totals),
            ErrorNote = totals?.ErrorNote,
        };
    }

    /// <summary>
    /// Merges provider usage with backup-attempt outcomes by stable provider id.
    /// </summary>
    internal static string? BuildProviderStatsJson(
        IReadOnlyDictionary<string, long> segmentsByProvider,
        IReadOnlyDictionary<string, long> bytesByProvider,
        PlaybackSessionTotals? totals)
    {
        var backups = totals?.BackupProviders ?? [];
        var outcomes = totals?.ProviderOutcomes ?? [];
        if (segmentsByProvider.Count == 0 && bytesByProvider.Count == 0 && backups.Count == 0 && outcomes.Count == 0)
            return null;

        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        providerIds.UnionWith(segmentsByProvider.Keys);
        providerIds.UnionWith(bytesByProvider.Keys);
        providerIds.UnionWith(backups.Select(backup => backup.ProviderId));
        providerIds.UnionWith(outcomes.Select(outcome => outcome.ProviderId));

        var stats = providerIds
            .Select(providerId =>
            {
                var backup = backups.FirstOrDefault(item =>
                    string.Equals(
                        item.ProviderId,
                        providerId,
                        StringComparison.OrdinalIgnoreCase));
                var outcome = outcomes.FirstOrDefault(item =>
                    string.Equals(
                        item.ProviderId,
                        providerId,
                        StringComparison.OrdinalIgnoreCase));
                return new PlaybackProviderStat(
                    providerId,
                    segmentsByProvider.GetValueOrDefault(providerId),
                    bytesByProvider.GetValueOrDefault(providerId),
                    backup?.Attempts ?? 0,
                    Math.Max(backup?.Rescued ?? 0, outcome?.Rescued ?? 0),
                    Math.Max(backup?.Missing ?? 0, outcome?.Missing ?? 0),
                    Math.Max(backup?.Timeouts ?? 0, outcome?.Timeouts ?? 0),
                    Math.Max(backup?.Errors ?? 0, outcome?.Errors ?? 0),
                    backup is not null);
            })
            .OrderByDescending(stat => stat.Segments)
            .ThenByDescending(stat => stat.Rescued)
            .ThenByDescending(stat => stat.Missing + stat.Timeouts + stat.Errors)
            .ThenBy(stat => stat.ProviderId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return JsonSerializer.Serialize(stats, JsonOptions);
    }

    private static int? ToInt(long? value) =>
        value is null ? null : (int)Math.Clamp(value.Value, 0, int.MaxValue);
}
