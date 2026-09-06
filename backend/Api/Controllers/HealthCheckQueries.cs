using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.Controllers;

internal static class HealthCheckQueries
{
    internal static IQueryable<HealthCheckResult> LatestResults(DbSet<HealthCheckResult> results) =>
        // Timestamps have second precision. SQLite's insertion order resolves ties so
        // a fast successful recheck supersedes the preceding failure, regardless of GUID.
        results.FromSqlRaw("""
            SELECT current.* FROM "HealthCheckResults" AS current
            WHERE current.rowid = (
                SELECT latest.rowid FROM "HealthCheckResults" AS latest
                WHERE latest."DavItemId" = current."DavItemId"
                ORDER BY latest."CreatedAt" DESC, latest.rowid DESC
                LIMIT 1
            )
            """);

    internal static IQueryable<HealthCheckResult> VisibleResults(
        DbSet<HealthCheckResult> results, bool includeSuccessful)
    {
        var latest = LatestResults(results);
        return includeSuccessful ? latest : latest.Where(x => x.Result != HealthCheckResult.HealthResult.Healthy &&
            x.RepairStatus != HealthCheckResult.RepairAction.Replaced);
    }

    // Group before counting/paging. Prefer a confirmed failure as the action anchor,
    // then the newest check. Never merge unrelated NZBs by their display name.
    internal static IQueryable<HealthCheckResult> IssueResults(DbSet<HealthCheckResult> results) =>
        results.FromSqlRaw("""
            SELECT result.* FROM "HealthCheckResults" AS result
            WHERE result.rowid IN (
                SELECT rid FROM (
                    SELECT current.rowid AS rid, ROW_NUMBER() OVER (
                        PARTITION BY COALESCE(file."NzbBlobId", current."DavItemId")
                        ORDER BY current."Result", current."CreatedAt" DESC, current.rowid DESC
                    ) AS position
                    FROM "HealthCheckResults" AS current
                    LEFT JOIN "DavItems" AS file ON file."Id" = current."DavItemId"
                    WHERE current."Result" != 0 AND current."RepairStatus" != 4
                    AND current.rowid = (
                        SELECT latest.rowid FROM "HealthCheckResults" AS latest
                        WHERE latest."DavItemId" = current."DavItemId"
                        ORDER BY latest."CreatedAt" DESC, latest.rowid DESC LIMIT 1
                    )
                ) WHERE position = 1
            )
            """);

    // Recovery has a unique SourceNzbId and retains its initiating result even after
    // file cleanup. Use that durable anchor, not one latest result per episode.
    internal static IQueryable<HealthCheckResult> RepairedResults(
        IQueryable<HealthCheckResult> results, IQueryable<HealthRecovery> recoveries) =>
        results.Where(result => recoveries.Any(recovery => recovery.State == "Replaced" &&
            recovery.SourceNzbId != null && recovery.ResultId == result.Id));

    internal static IQueryable<DavItem> VisibleFiles(
        IQueryable<DavItem> items, DbSet<HealthCheckResult> results, bool includeSuccessful)
    {
        if (includeSuccessful) return items;
        var latest = LatestResults(results);
        return items.Where(item => !latest.Any(result => result.DavItemId == item.Id &&
            result.Result == HealthCheckResult.HealthResult.Healthy));
    }
}
