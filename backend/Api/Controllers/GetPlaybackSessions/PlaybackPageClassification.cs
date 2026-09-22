using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static NzbWebDAV.Api.Controllers.GetPlaybackSessions.GetPlaybackSessionsResponse;

namespace NzbWebDAV.Api.Controllers.GetPlaybackSessions;

/// <summary>
/// Keeps a small page fragment of a substantial direct play visible in Playback.
/// The database aggregates related reads; only matching page keys are returned,
/// so displayed sessions and totals remain limited to the requested raw page.
/// </summary>
internal static class PlaybackPageClassification
{
    internal static async Task PromotePlaybackFragmentsAsync(
        DbContext metrics,
        IReadOnlyList<PlayDto> plays,
        long? sinceMs,
        CancellationToken cancellationToken = default)
    {
        var candidates = plays.Where(play => play.IsProbe && !play.IsRcloneActivity).ToList();
        if (candidates.Count == 0) return;

        var candidateIds = JsonSerializer.Serialize(candidates.Select(play => play.Key));
        var gapMs = (long)PlaybackHistory.DefaultPlayGap.TotalMilliseconds;

        // SQLite stores EF Guid values in uppercase. Keys returned to the API
        // use lowercase, so normalize the JSON IDs before the indexed lookup.
        // Identity and gap rules mirror PlaybackHistory.GroupIntoPlays: Android
        // HTTP/media stacks share an identity; other user agents remain exact.
        var playbackKeys = await metrics.Database.SqlQuery<string>($"""
            WITH CandidateRows AS (
                SELECT Id, DavItemId, Path
                FROM ReadSessions
                WHERE Id IN (SELECT UPPER(value) FROM json_each({candidateIds}))
            ), RelatedReads AS (
                SELECT r.Id, r.StartedAt, r.EndedAt, r.BytesServed,
                    COALESCE(LOWER(r.DavItemId), r.Path) AS ContentKey,
                    COALESCE(r.ClientIp, '') AS ClientAddress,
                    CASE
                        WHEN INSTR(LOWER(COALESCE(r.ClientUserAgent, '')), 'dalvik') > 0
                          OR INSTR(LOWER(COALESCE(r.ClientUserAgent, '')), 'stagefright') > 0
                            THEN 'direct:android-framework'
                        WHEN INSTR(LOWER(COALESCE(r.ClientUserAgent, '')), 'rclone') > 0
                            THEN 'rclone:' || r.ClientUserAgent
                        ELSE 'direct:' || COALESCE(r.ClientUserAgent, '')
                    END AS ClientIdentity
                FROM ReadSessions r
                WHERE ({sinceMs} IS NULL OR r.EndedAt >= {sinceMs})
                  AND (r.DavItemId IN (SELECT DavItemId FROM CandidateRows WHERE DavItemId IS NOT NULL)
                    OR r.Path IN (SELECT Path FROM CandidateRows WHERE DavItemId IS NULL))
            ), CandidateClients AS (
                SELECT DISTINCT ContentKey, ClientAddress, ClientIdentity
                FROM RelatedReads
                WHERE Id IN (SELECT Id FROM CandidateRows)
            ), PreviousEnds AS (
                SELECT r.*,
                    MAX(EndedAt) OVER (
                        PARTITION BY ContentKey, ClientAddress, ClientIdentity
                        ORDER BY StartedAt, Id
                        ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING
                    ) AS PreviousEnd
                FROM RelatedReads r
                INNER JOIN CandidateClients USING (ContentKey, ClientAddress, ClientIdentity)
            ), PlayGroups AS (
                SELECT *,
                    SUM(CASE WHEN PreviousEnd IS NULL OR StartedAt - PreviousEnd > {gapMs}
                        THEN 1 ELSE 0 END) OVER (
                        PARTITION BY ContentKey, ClientAddress, ClientIdentity
                        ORDER BY StartedAt, Id ROWS UNBOUNDED PRECEDING
                    ) AS PlayNumber
                FROM PreviousEnds
            ), PlayTotals AS (
                SELECT Id, SUM(BytesServed) OVER (
                    PARTITION BY ContentKey, ClientAddress, ClientIdentity, PlayNumber
                ) AS PlayBytes
                FROM PlayGroups
            )
            SELECT LOWER(Id) AS Value FROM PlayTotals
            WHERE PlayBytes >= {PlaybackHistory.ProbeMaxBytesServed}
              AND Id IN (SELECT Id FROM CandidateRows)
            """).ToListAsync(cancellationToken).ConfigureAwait(false);

        var keys = playbackKeys.ToHashSet(StringComparer.Ordinal);
        foreach (var play in candidates.Where(play => keys.Contains(play.Key)))
        {
            play.IsProbe = false;
            play.IsReliablePlayback = true;
        }
    }
}
