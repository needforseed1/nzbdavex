using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;

namespace NzbWebDAV.Services;

/// <summary>
/// Centralizes background health-check scheduling:
/// - Healthy files use three age tiers based on post age:
///   - Under 7 days old: min(interval, 2 days) + deterministic 0–25% spread.
///   - 7–29 days old (or unknown release date): configured interval + deterministic 0–50% spread.
///   - 30+ days old: min(interval * 2, 365 days) + deterministic 0–50% spread.
/// - Confirmed missing-article failures back off: 1 day, 3 days, then 30 days (or the configured interval if longer).
/// - Unverified checks back off: 1 hour, 6 hours, then 24 hours (unusable metadata skips straight to 24 hours).
/// </summary>
internal static class HealthCheckSchedule
{
    internal const int FreshReleaseWindowDays = 7;
    internal const int FreshReleaseRecheckDays = 2;
    internal const int MatureReleaseAgeDays = 30;
    internal const int MatureReleaseIntervalMultiplier = 2;
    internal const int MaxMatureRecheckDays = 365;
    internal const int FreshJitterPercent = 25;
    internal const int JitterPercent = 50;
    internal const int PersistentUnhealthyDays = 30;
    private const long SecondsPerDay = 86_400;

    internal static DateTimeOffset NextHealthyCheck(
        Guid itemId, DateTimeOffset? releaseDate, DateTimeOffset checkedAt, int intervalDays)
    {
        var delaySeconds = HealthyDelaySeconds(
            CanonicalId(itemId),
            releaseDate?.ToUnixTimeSeconds(),
            checkedAt.ToUnixTimeSeconds(),
            intervalDays);
        return checkedAt.AddSeconds(delaySeconds);
    }

    internal static long NextHealthyCheckUnixSeconds(
        string itemId, long? releaseUnixSeconds, long checkedAtUnixSeconds, int intervalDays) =>
        checkedAtUnixSeconds + HealthyDelaySeconds(
            CanonicalId(itemId), releaseUnixSeconds, checkedAtUnixSeconds, intervalDays);

    private static long HealthyDelaySeconds(
        string canonicalId, long? releaseUnixSeconds, long checkedAtUnixSeconds, int intervalDays)
    {
        var isFresh = IsFreshRelease(releaseUnixSeconds, checkedAtUnixSeconds);
        var baseDays = isFresh
            ? Math.Min(intervalDays, FreshReleaseRecheckDays)
            : IsMatureRelease(releaseUnixSeconds, checkedAtUnixSeconds)
                ? Math.Min(MaxMatureRecheckDays, checked(intervalDays * MatureReleaseIntervalMultiplier))
                : intervalDays;
        var baseSeconds = checked(baseDays * SecondsPerDay);
        var jitterPercent = isFresh ? FreshJitterPercent : JitterPercent;
        var maxJitterSeconds = baseSeconds * jitterPercent / 100;
        return baseSeconds + DeterministicJitterSeconds(canonicalId, maxJitterSeconds);
    }

    // Allow up to 1 day of future clock skew on release headers, but ignore bogus far-future dates.
    private static bool IsFreshRelease(long? releaseUnixSeconds, long checkedAtUnixSeconds) =>
        releaseUnixSeconds is { } release
        && checkedAtUnixSeconds - release < FreshReleaseWindowDays * SecondsPerDay
        && release <= checkedAtUnixSeconds + SecondsPerDay;

    private static bool IsMatureRelease(long? releaseUnixSeconds, long checkedAtUnixSeconds) =>
        releaseUnixSeconds is { } release
        && checkedAtUnixSeconds - release >= MatureReleaseAgeDays * SecondsPerDay;

    internal static long DeterministicJitterSeconds(string canonicalId, long maxJitterSeconds)
    {
        if (maxJitterSeconds <= 0) return 0;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalId));
        var sample = BinaryPrimitives.ReadUInt64LittleEndian(hash);
        return (long)(sample % (ulong)(maxJitterSeconds + 1));
    }

    private static string CanonicalId(Guid id) => id.ToString("D");

    private static string CanonicalId(string id) =>
        Guid.TryParse(id, out var parsed) ? parsed.ToString("D") : id.ToLowerInvariant();

    // Missing articles rarely come back, so repeated failures back off to 1d -> 3d -> max(intervalDays, 30d).
    internal static async Task<TimeSpan> UnhealthyRetryDelayAsync(
        DavDatabaseContext db, Guid itemId, int intervalDays, CancellationToken ct)
    {
        var recent = await db.HealthCheckResults.AsNoTracking()
            .Where(x => x.DavItemId == itemId && x.Result != HealthCheckResult.HealthResult.Unverified)
            .OrderByDescending(x => x.CreatedAt).Take(2).Select(x => x.Result)
            .ToListAsync(ct).ConfigureAwait(false);
        var days = recent.TakeWhile(x => x == HealthCheckResult.HealthResult.Unhealthy).Count() switch
        {
            0 => 1,
            1 => 3,
            _ => Math.Max(intervalDays, PersistentUnhealthyDays),
        };
        return TimeSpan.FromDays(days);
    }

    // Incomplete checks back off across consecutive unverified runs: 1h -> 6h -> 24h.
    // Permanently unusable metadata skips straight to 24h instead of looping hourly.
    internal static async Task<TimeSpan> UnverifiedRetryDelayAsync(
        DavDatabaseContext db, Guid itemId, Exception? error, CancellationToken ct)
    {
        if (error is InvalidDataException) return TimeSpan.FromHours(24);
        var recent = await db.HealthCheckResults.AsNoTracking()
            .Where(x => x.DavItemId == itemId)
            .OrderByDescending(x => x.CreatedAt).Take(2).Select(x => x.Result)
            .ToListAsync(ct).ConfigureAwait(false);
        var hours = recent.TakeWhile(x => x == HealthCheckResult.HealthResult.Unverified).Count() switch
        {
            0 => 1,
            1 => 6,
            _ => 24,
        };
        return TimeSpan.FromHours(hours);
    }

    internal static string FormatRetryDelay(TimeSpan delay)
    {
        if (delay == TimeSpan.FromHours(1)) return "one hour";
        var totalHours = (int)Math.Round(delay.TotalHours);
        return totalHours == 1 ? "one hour" : $"{totalHours} hours";
    }

    // Run on startup and interval changes. Preserve pending/cancelled jobs and
    // failure retry dates; only successful/import checks use the healthy schedule.
    // Matches HealthCheckQueries.CheckableFiles: released files and streamed downloads.
    internal static async Task<int> RecalculateAsync(DbContext db, int intervalDays, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose) await connection.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            var ambientTransaction = db.Database.CurrentTransaction?.GetDbTransaction();
            var updates = new List<(string Id, long Next)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = ambientTransaction;
                select.CommandText = """
                    SELECT Id, ReleaseDate, LastHealthCheck, NextHealthCheck
                    FROM DavItems
                    WHERE Type = 2 AND LastHealthCheck IS NOT NULL
                      AND (HistoryItemId IS NULL OR EXISTS (
                          SELECT 1 FROM HistoryItems job WHERE job.Id = DavItems.HistoryItemId
                            AND job.SubmissionSource = $streaming))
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
                    """;
                AddParameter(select, "$streaming", SabRequestSource.StreamingSubmissionSource);
                await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetString(0);
                    long? releaseSeconds = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                    var lastSeconds = reader.GetInt64(2);
                    long? currentNext = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                    var expectedNext = NextHealthyCheckUnixSeconds(id, releaseSeconds, lastSeconds, intervalDays);
                    if (currentNext != expectedNext)
                        updates.Add((id, expectedNext));
                }
            }

            if (updates.Count == 0) return 0;

            DbTransaction? ownedTransaction = ambientTransaction is null
                ? await connection.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;
            try
            {
                await using var update = connection.CreateCommand();
                update.Transaction = ambientTransaction ?? ownedTransaction;
                update.CommandText = "UPDATE DavItems SET NextHealthCheck = $next WHERE Id = $id";
                var nextParam = AddParameter(update, "$next", 0L);
                var idParam = AddParameter(update, "$id", "");
                foreach (var (id, next) in updates)
                {
                    nextParam.Value = next;
                    idParam.Value = id;
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (ownedTransaction is not null)
                    await ownedTransaction.CommitAsync(ct).ConfigureAwait(false);
                return updates.Count;
            }
            finally
            {
                if (ownedTransaction is not null)
                    await ownedTransaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (shouldClose) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static DbParameter AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return parameter;
    }
}
