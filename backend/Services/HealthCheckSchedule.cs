using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;

namespace NzbWebDAV.Services;

internal static class HealthCheckSchedule
{
    // Run on startup and interval changes. Preserve pending/cancelled jobs and
    // failure retry dates; only successful/import checks use the chosen interval.
    // Matches HealthCheckQueries.CheckableFiles: released files and streamed downloads.
    internal static Task<int> RecalculateAsync(DbContext db, int intervalDays, CancellationToken ct)
    {
        var seconds = checked(intervalDays * 86400);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE DavItems SET NextHealthCheck = LastHealthCheck + {seconds}
            WHERE Type = 2 AND LastHealthCheck IS NOT NULL
              AND (HistoryItemId IS NULL OR EXISTS (
                  SELECT 1 FROM HistoryItems job WHERE job.Id = DavItems.HistoryItemId
                    AND job.SubmissionSource = {SabRequestSource.StreamingSubmissionSource}))
              AND NextHealthCheck IS NOT LastHealthCheck + {seconds}
              AND NOT EXISTS (
                  SELECT 1 FROM HealthRecoveries recovery
                  WHERE recovery.State = 'Replaced' AND
                    ((recovery.Scope = 'Episode' AND recovery.DavItemId = DavItems.Id) OR
                     (recovery.Scope != 'Episode' AND recovery.SourceNzbId = DavItems.NzbBlobId)))
              AND NOT EXISTS (
                  SELECT 1 FROM HealthCheckJobs j WHERE j.DavItemId = DavItems.Id
                    AND j.State IN ('Pending', 'Cancelled'))
              AND COALESCE((
                  SELECT r.Result FROM HealthCheckResults r WHERE r.DavItemId = DavItems.Id
                  ORDER BY r.CreatedAt DESC, r.rowid DESC LIMIT 1), 0) = 0
            """, ct);
    }
}
