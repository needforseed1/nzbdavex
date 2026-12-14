using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Api.Controllers;

internal static class HealthCheckQueries
{
    // Released files, plus files of streaming jobs (AIOStreams), which stay in history
    // while they are served and so are never released by an Arr.
    internal static IQueryable<DavItem> CheckableFiles(IQueryable<DavItem> items, IQueryable<HistoryItem> history) =>
        items.Where(x => x.Type == DavItem.ItemType.UsenetFile && (x.HistoryItemId == null
            || history.Any(job => job.Id == x.HistoryItemId
                && job.SubmissionSource == SabRequestSource.StreamingSubmissionSource)));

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

    // Keep saved recovery attempts actionable after cleanup; otherwise only mounted files are active issues.
    // Group before counting/paging. Prefer a confirmed failure as the action anchor,
    // then the newest check. Never merge unrelated NZBs by their display name.
    internal static IQueryable<HealthCheckResult> IssueResults(DbSet<HealthCheckResult> results,
        IReadOnlySet<Guid>? skipped = null) =>
        results.FromSql($"""
            SELECT result.* FROM "HealthCheckResults" AS result
            WHERE result.rowid IN (
                SELECT rid FROM (
                    SELECT current.rowid AS rid, ROW_NUMBER() OVER (
                        PARTITION BY COALESCE(file."NzbBlobId", recovery."SourceNzbId", current."DavItemId")
                        ORDER BY CASE WHEN recovery."DavItemId" IS NOT NULL THEN 0 ELSE 1 END,
                            current."Result", current."CreatedAt" DESC, current.rowid DESC
                    ) AS position
                    FROM "HealthCheckResults" AS current
                    LEFT JOIN "DavItems" AS file ON file."Id" = current."DavItemId"
                    LEFT JOIN "HealthRecoveries" AS recovery ON recovery."ResultId" = current."Id"
                        AND recovery."State" != 'Replaced' AND recovery."TargetJson" IS NOT NULL
                    WHERE ((file."Type" = {(int)DavItem.ItemType.UsenetFile} AND (file."HistoryItemId" IS NULL
                            OR EXISTS (SELECT 1 FROM "HistoryItems" AS job WHERE job."Id" = file."HistoryItemId"
                                AND job."SubmissionSource" = {SabRequestSource.StreamingSubmissionSource})))
                        OR recovery."DavItemId" IS NOT NULL)
                    -- Filter before ranking so a linked sibling can still represent this NZB.
                    -- A saved recovery deliberately survives removal of its original library link.
                    AND (recovery."DavItemId" IS NOT NULL OR file."HistoryItemId" IS NOT NULL
                        OR current."DavItemId" NOT IN (
                            SELECT upper(value) FROM json_each({System.Text.Json.JsonSerializer.Serialize(skipped?.ToArray() ?? [])})
                        ))
                    AND current."Result" != 0 AND current."RepairStatus" != 4
                    AND NOT EXISTS (
                        SELECT 1 FROM "HealthRecoveries" AS retired WHERE retired."State" = 'Replaced'
                        AND ((retired."Scope" = 'Episode' AND retired."DavItemId" = current."DavItemId")
                            OR (retired."Scope" != 'Episode' AND retired."SourceNzbId" = file."NzbBlobId"))
                    )
                    AND (recovery."DavItemId" IS NOT NULL OR current.rowid = (
                        SELECT latest.rowid FROM "HealthCheckResults" AS latest
                        WHERE latest."DavItemId" = current."DavItemId"
                        ORDER BY latest."CreatedAt" DESC, latest.rowid DESC LIMIT 1
                    ))
                ) WHERE position = 1
            )
            """);

    // Each recovery retains its initiating result even after cleanup. Episode repairs
    // sharing one source remain separate records; full-season repairs have one anchor.
    internal static IQueryable<HealthCheckResult> RepairedResults(
        IQueryable<HealthCheckResult> results, IQueryable<HealthRecovery> recoveries) =>
        // Start from the small set of confirmed recovery IDs, rather than correlating
        // a recovery lookup with every historical check.
        results.Where(result => recoveries.Where(recovery => recovery.State == "Replaced" &&
            recovery.SourceNzbId != null).Select(recovery => recovery.ResultId).Contains(result.Id));

    internal static IQueryable<DavItem> VisibleFiles(
        IQueryable<DavItem> items, DbSet<HealthCheckResult> results, bool includeSuccessful)
    {
        if (includeSuccessful) return items;
        var latest = LatestResults(results);
        return items.Where(item => !latest.Any(result => result.DavItemId == item.Id &&
            result.Result == HealthCheckResult.HealthResult.Healthy));
    }
}
