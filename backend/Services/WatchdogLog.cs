using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// Persists watchdog entries to SQLite. Surfaced via the Watchdog settings
/// tab so users can see what was tried, what failed, and what won — across
/// restarts. Writes are fire-and-forget so playback never blocks on a DB
/// hiccup. Cleanup happens both on cascade (queue/history deletion) and via
/// a time-based background purge.
/// </summary>
public class WatchdogLog
{
    public void Record(WatchdogEntry entry)
    {
        LogAttempt(entry);
        _ = Task.Run(async () =>
        {
            try
            {
                await using var ctx = new DavDatabaseContext();
                ctx.WatchdogEntries.Add(entry);
                await ctx.SaveChangesAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warning(e, "Failed to persist watchdog entry: {Message}", e.Message);
            }
        });
    }

    /// <summary>
    /// Most attempts never reach the queue, whose logs name the release. Log
    /// each one by title so a watchdog row's link to Logs finds it.
    /// </summary>
    internal static void LogAttempt(WatchdogEntry entry)
    {
        var failed = entry.Result is not (WatchdogEntry.Outcome.PreVerifyAvailable
            or WatchdogEntry.Outcome.QueueCompleted or WatchdogEntry.Outcome.Cancelled
            or WatchdogEntry.Outcome.ExcludedByPattern);
        var level = failed ? Serilog.Events.LogEventLevel.Warning : Serilog.Events.LogEventLevel.Information;
        if (string.IsNullOrWhiteSpace(entry.FailReason))
            Log.Write(level, "watchdog-attempt title={Title} indexer={Indexer} outcome={Outcome}",
                entry.CandidateTitle, entry.IndexerName, entry.Result);
        else
            Log.Write(level, "watchdog-attempt title={Title} indexer={Indexer} outcome={Outcome} reason={Reason}",
                entry.CandidateTitle, entry.IndexerName, entry.Result, entry.FailReason);
    }

    public async Task<IReadOnlyList<WatchdogEntry>> GetRecentAsync(int limit, CancellationToken ct = default)
    {
        await using var ctx = new DavDatabaseContext();
        return await ctx.WatchdogEntries
            .AsNoTracking()
            .OrderByDescending(x => x.AttemptedAt)
            .ThenByDescending(x => x.Id)
            .Take(Math.Max(1, limit))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
