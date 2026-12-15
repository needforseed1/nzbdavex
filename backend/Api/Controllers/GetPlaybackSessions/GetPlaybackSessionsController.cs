using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Plex;

namespace NzbWebDAV.Api.Controllers.GetPlaybackSessions;

/// <summary>
/// Playback history: what NzbDAVex served, from which providers, and what went
/// wrong on the way. Optional Plex metadata only annotates these existing read
/// rows; Plex sessions are not a second history source.
/// </summary>
[ApiController]
[Route("api/get-playback-sessions")]
public class GetPlaybackSessionsController(
    DavDatabaseClient dbClient,
    ConfigManager configManager,
    PlexReadAttributionMonitor plexMonitor
) : BaseApiController
{
    private const int DefaultLimit = 500;
    private const int MaxLimit = 2000;
    private const int DefaultDeepPlaybackLimit = 200;
    private const int MaxDeepPlaybackLimit = 500;

    /// <summary>
    /// One raw session is not one play: a play is many sessions, and tiny probes
    /// outnumber real viewing several to one. Grouping runs after the sample is
    /// taken, so the sample must be deep enough for useful reads to survive.
    /// </summary>
    private const int MinSampleForGrouping = 200;

    protected override async Task<IActionResult> HandleRequest()
    {
        var ct = HttpContext.RequestAborted;
        var query = HttpContext.Request.Query;
        var filter = query["filter"].ToString();
        var deepPlayback = IsDeepPlaybackHistory(filter, query["deep"].ToString());
        var requestedLimit = int.TryParse(query["limit"].ToString(), out var parsedLimit)
            ? parsedLimit
            : deepPlayback ? DefaultDeepPlaybackLimit : DefaultLimit;
        var limit = deepPlayback
            ? Math.Clamp(requestedLimit, 1, MaxDeepPlaybackLimit)
            : Math.Clamp(requestedLimit, MinSampleForGrouping, MaxLimit);
        var cursorText = query["cursor"].ToString();
        if (!string.IsNullOrEmpty(cursorText) && (!deepPlayback || !TryParseCursor(cursorText, out _)))
            return BadRequest("Invalid playback history cursor.");
        var sinceMs = long.TryParse(query["sinceUnix"].ToString(), out var sinceUnix)
            ? sinceUnix * 1000
            : (long?)null;

        var providersById = configManager.GetUsenetProviderConfig().Providers
            .Where(provider => !string.IsNullOrWhiteSpace(provider.Id))
            .GroupBy(provider => provider.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(),
                StringComparer.OrdinalIgnoreCase);

        await using var metrics = new MetricsDbContext();
        var rowQuery = ApplyCursor(metrics.ReadSessions, cursorText).AsNoTracking();
        if (sinceMs is { } cutoff)
            rowQuery = rowQuery.Where(row => row.EndedAt >= cutoff);
        var orderedRows = rowQuery
            .OrderByDescending(row => row.StartedAt)
            .ThenByDescending(row => row.Id);
        var sampleLimit = RawSessionLimit(deepPlayback, limit);
        var rows = await ApplyRawSessionLimit(orderedRows, deepPlayback, limit, includeLookahead: true)
            .ToListAsync(ct).ConfigureAwait(false);
        var hasOlder = rows.Count > sampleLimit;
        if (hasOlder) rows.RemoveAt(rows.Count - 1);
        var nextCursor = deepPlayback && hasOlder ? CursorFor(rows[^1]) : null;

        var sessions = rows
            .Select(row => PlaybackHistory.BuildSession(row, providersById))
            .ToList();
        var content = await ResolveContentAsync(rows, ct).ConfigureAwait(false);
        var groupedPlays = PlaybackHistory
            .GroupIntoPlays(sessions, session => LookupContent(session, content));
        if (deepPlayback && (hasOlder || !string.IsNullOrEmpty(cursorText)))
            await PlaybackPageClassification.PromotePlaybackFragmentsAsync(
                metrics, groupedPlays, sinceMs, ct).ConfigureAwait(false);
        var plays = groupedPlays
            .Where(play => PlaybackHistory.MatchesFilter(play, filter))
            .ToList();
        await BackfillProviderOutcomesFromFetchesAsync(metrics, plays, providersById, ct)
            .ConfigureAwait(false);
        var plexStatus = plexMonitor.GetStatus();

        return Ok(new GetPlaybackSessionsResponse
        {
            Status = true,
            Plays = plays,
            PlexStatus = new GetPlaybackSessionsResponse.PlexStatusDto
            {
                Enabled = plexStatus.Enabled,
                Connected = plexStatus.Connected,
                LastSuccessfulPollAtUnix = plexStatus.LastSuccessfulPollAt is { } lastPoll
                    ? lastPoll / 1000
                    : null,
                LastError = plexStatus.LastError,
                ServerName = plexStatus.ServerName,
                ServerVersion = plexStatus.ServerVersion,
                ActivitiesConnected = plexStatus.ActivitiesConnected,
                ActivitiesError = plexStatus.ActivitiesError,
            },
            SampledSessions = rows.Count,
            Truncated = hasOlder,
            Limit = sampleLimit,
            NextCursor = nextCursor,
        });
    }

    internal static bool IsDeepPlaybackHistory(string? filter, string? deep) =>
        string.Equals(deep, "true", StringComparison.OrdinalIgnoreCase)
        && filter is not null
        && (filter.Equals("playback", StringComparison.OrdinalIgnoreCase)
            || filter.Equals("plays", StringComparison.OrdinalIgnoreCase));

    internal static IQueryable<T> ApplyRawSessionLimit<T>(
        IQueryable<T> orderedRows,
        bool deepPlayback,
        int limit,
        bool includeLookahead = false) =>
        orderedRows.Take(RawSessionLimit(deepPlayback, limit) + (includeLookahead ? 1 : 0));

    // Every request has bounded materialization and grouping, including pages
    // containing only probes. A cursor keeps older history reachable.
    internal static int RawSessionLimit(bool deepPlayback, int limit) =>
        deepPlayback ? Math.Clamp(limit, 1, MaxDeepPlaybackLimit) * 10 : limit;

    internal static string CursorFor(ReadSession row) => $"{row.StartedAt}:{row.Id:D}";

    internal static bool TryParseCursor(string text, out (long StartedAt, Guid Id) cursor)
    {
        cursor = default;
        var parts = text.Split(':');
        if (parts.Length != 2 || !long.TryParse(parts[0], out var startedAt)
            || startedAt < 0 || !Guid.TryParseExact(parts[1], "D", out var id)) return false;
        cursor = (startedAt, id);
        return true;
    }

    internal static IQueryable<ReadSession> ApplyCursor(DbSet<ReadSession> rows, string? cursorText)
    {
        if (string.IsNullOrEmpty(cursorText)) return rows;
        if (!TryParseCursor(cursorText, out var cursor)) throw new ArgumentException("Invalid cursor.");
        // SQLite stores Guid keys as TEXT. Use its database ordering for both
        // sides of the keyset boundary, including reads with identical timestamps.
        return rows.FromSqlInterpolated($"SELECT * FROM ReadSessions WHERE StartedAt < {cursor.StartedAt} OR (StartedAt = {cursor.StartedAt} AND Id < {cursor.Id})");
    }

    private static PlaybackContentInfo? LookupContent(
        GetPlaybackSessionsResponse.SessionDto session,
        ContentLookup content)
    {
        if (session.DavItemId is not null
            && Guid.TryParse(session.DavItemId, out var davItemId)
            && content.ByDavItem.TryGetValue(davItemId, out var byDavItem))
            return byDavItem;
        if (session.HistoryItemId is not null
            && Guid.TryParse(session.HistoryItemId, out var historyItemId)
            && content.ByHistoryItem.TryGetValue(historyItemId, out var byHistoryItem))
            return byHistoryItem;
        return null;
    }

    /// <summary>
    /// Looks up the human-readable names behind the ids stored on each session.
    /// Rows whose content has since been deleted keep their stored file name.
    /// </summary>
    private async Task<ContentLookup> ResolveContentAsync(
        IReadOnlyList<Database.Models.Metrics.ReadSession> rows,
        CancellationToken ct)
    {
        var davItemIds = rows
            .Where(row => row.DavItemId.HasValue)
            .Select(row => row.DavItemId!.Value)
            .Distinct()
            .ToList();
        var historyItemIds = rows
            .Where(row => row.HistoryItemId.HasValue)
            .Select(row => row.HistoryItemId!.Value)
            .Distinct()
            .ToList();

        var byHistoryItem = new Dictionary<Guid, PlaybackContentInfo>();
        if (historyItemIds.Count > 0)
        {
            var historyItems = await dbClient.Ctx.HistoryItems.AsNoTracking()
                .Where(item => historyItemIds.Contains(item.Id))
                .Select(item => new
                {
                    item.Id,
                    item.FileName,
                    item.JobName,
                    item.Category,
                    item.CreatedAt,
                    item.SubmissionSource,
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var item in historyItems)
                byHistoryItem[item.Id] = new PlaybackContentInfo(
                    item.FileName,
                    item.JobName,
                    item.Category,
                    ToUnixSeconds(item.CreatedAt),
                    item.SubmissionSource);
        }

        var byDavItem = new Dictionary<Guid, PlaybackContentInfo>();
        if (davItemIds.Count > 0)
        {
            var davItems = await dbClient.Ctx.Items.AsNoTracking()
                .Where(item => davItemIds.Contains(item.Id))
                .Select(item => new
                {
                    item.Id,
                    item.Name,
                    item.HistoryItemId,
                    item.CreatedAt,
                })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var item in davItems)
            {
                var history = item.HistoryItemId is { } historyId
                    ? byHistoryItem.GetValueOrDefault(historyId)
                    : null;
                byDavItem[item.Id] = new PlaybackContentInfo(
                    item.Name,
                    history?.NzbName,
                    history?.Category,
                    history?.CompletedAtUnix ?? ToUnixSeconds(item.CreatedAt),
                    history?.SubmissionSource);
            }
        }

        return new ContentLookup(byDavItem, byHistoryItem);
    }

    /// <summary>
    /// Backfills per-provider rescue/missing/timeout/error counts from retained
    /// SegmentFetches for plays on this page, so historical rows recorded before
    /// all-role ProviderOutcomes persistence still show complete provider stats.
    /// </summary>
    private static async Task BackfillProviderOutcomesFromFetchesAsync(
        MetricsDbContext metrics,
        IReadOnlyList<GetPlaybackSessionsResponse.PlayDto> plays,
        IReadOnlyDictionary<string, UsenetProviderConfig.ConnectionDetails> providersById,
        CancellationToken ct)
    {
        if (plays.Count == 0) return;

        var sessionIds = new List<Guid>();
        var minStartedAtMs = long.MaxValue;
        foreach (var play in plays)
        {
            foreach (var session in play.Sessions)
            {
                if (Guid.TryParse(session.Id, out var sessionId))
                    sessionIds.Add(sessionId);
                if (session.StartedAtMs < minStartedAtMs)
                    minStartedAtMs = session.StartedAtMs;
            }
        }
        if (sessionIds.Count == 0) return;

        var fetchWindowStart = Math.Max(0L, minStartedAtMs - 1_000);
        var rows = await metrics.SegmentFetches.AsNoTracking()
            .Where(x => x.At >= fetchWindowStart &&
                        x.ReadSessionId.HasValue &&
                        sessionIds.Contains(x.ReadSessionId.Value) &&
                        (x.Status != SegmentFetch.FetchStatus.Ok || x.Retries > 0))
            .GroupBy(x => new
            {
                SessionId = x.ReadSessionId!.Value,
                x.Provider,
                x.Status,
                Rescued = x.Status == SegmentFetch.FetchStatus.Ok && x.Retries > 0,
            })
            .Select(g => new
            {
                g.Key.SessionId,
                g.Key.Provider,
                g.Key.Status,
                g.Key.Rescued,
                Count = g.LongCount(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count == 0) return;

        var bySession = new Dictionary<Guid, Dictionary<string, (long Rescued, long Missing, long Timeouts, long Errors)>>();
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Provider)) continue;
            if (!bySession.TryGetValue(row.SessionId, out var perProvider))
            {
                perProvider = new Dictionary<string, (long, long, long, long)>(StringComparer.OrdinalIgnoreCase);
                bySession[row.SessionId] = perProvider;
            }
            var current = perProvider.GetValueOrDefault(row.Provider);
            if (row.Rescued)
                current.Rescued += row.Count;
            else if (row.Status == SegmentFetch.FetchStatus.Missing)
                current.Missing += row.Count;
            else if (row.Status == SegmentFetch.FetchStatus.Timeout)
                current.Timeouts += row.Count;
            else if (row.Status != SegmentFetch.FetchStatus.Ok)
                current.Errors += row.Count;
            perProvider[row.Provider] = current;
        }

        foreach (var play in plays)
        {
            var playUpdated = false;
            foreach (var session in play.Sessions)
            {
                if (!Guid.TryParse(session.Id, out var sessionId) ||
                    !bySession.TryGetValue(sessionId, out var perProvider))
                    continue;
                var outcomes = perProvider.ToDictionary(
                    kvp => kvp.Key,
                    kvp => new PlaybackProviderOutcomeStat(
                        kvp.Key, kvp.Value.Rescued, kvp.Value.Missing, kvp.Value.Timeouts, kvp.Value.Errors),
                    StringComparer.OrdinalIgnoreCase);
                var merged = PlaybackHistory.MergeProviderOutcomes(session.Providers, outcomes, providersById);
                session.Providers.Clear();
                session.Providers.AddRange(merged);
                playUpdated = true;
            }
            if (playUpdated)
            {
                var mergedPlayProviders = PlaybackHistory.MergeProviders(
                    play.Sessions.SelectMany(s => s.Providers));
                play.Providers.Clear();
                play.Providers.AddRange(mergedPlayProviders);
            }
        }
    }

    private static long ToUnixSeconds(DateTime value)
    {
        // History/DAV rows are intentionally written with DateTime.Now. SQLite
        // returns them as Unspecified, so restore local-time semantics before
        // comparing them with the UTC Unix timestamps in the metrics database.
        if (value.Kind == DateTimeKind.Unspecified)
            value = DateTime.SpecifyKind(value, DateTimeKind.Local);
        return new DateTimeOffset(value).ToUnixTimeSeconds();
    }

    private sealed record ContentLookup(
        IReadOnlyDictionary<Guid, PlaybackContentInfo> ByDavItem,
        IReadOnlyDictionary<Guid, PlaybackContentInfo> ByHistoryItem);
}
