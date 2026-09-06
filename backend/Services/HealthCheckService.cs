using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>Resumable availability checks. Never deletes files or invokes Arr.</summary>
public class HealthCheckService(
    ConfigManager config,
    UsenetStreamingClient usenetClient,
    WebsocketManager websocket,
    HealthRecheckCoordinator coordinator) : BackgroundService
{
    private static readonly MissingSegmentCache _missingSegmentIds = new(TimeProvider.System);
    private int? _scheduledIntervalDays;
    internal static readonly TimeSpan IncompleteCheckRetryInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var options = HealthCheckOptions.Read(config);
                var jobId = await SelectJob(options, stoppingToken).ConfigureAwait(false);
                if (jobId is { } id)
                    await Check(id, options, stoppingToken).ConfigureAwait(false);
                else
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (DbUpdateConcurrencyException) { /* A cancelled or replaced job wins. */ }
            catch (Exception e)
            {
                Log.Warning(e, "Background health check could not proceed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    public static IQueryable<DavItem> GetHealthCheckQueueItemsQuery(DavDatabaseClient db) =>
        db.Ctx.Items.Where(x => x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null)
            .Where(x => x.NzbBlobId == null || !db.Ctx.HealthRecoveries.Any(r => r.SourceNzbId == x.NzbBlobId && r.State == "Replaced"));

    public static IOrderedQueryable<DavItem> GetHealthCheckQueueItems(DavDatabaseClient db) =>
        GetHealthCheckQueueItemsQuery(db).OrderBy(x => x.NextHealthCheck)
            .ThenByDescending(x => x.ReleaseDate).ThenBy(x => x.Id);

    private async Task<Guid?> SelectJob(HealthCheckOptions options, CancellationToken ct)
    {
        await coordinator.Mutation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var db = new DavDatabaseContext();
            if (_scheduledIntervalDays != options.RecheckIntervalDays)
            {
                var updated = await HealthCheckSchedule.RecalculateAsync(db, options.RecheckIntervalDays, ct)
                    .ConfigureAwait(false);
                _scheduledIntervalDays = options.RecheckIntervalDays;
                Log.Information("Health check schedule uses {IntervalDays} days; recalculated {Files} file dates",
                    options.RecheckIntervalDays, updated);
            }
            if (coordinator.PauseReason(true, true, options) is not null) return null;
            var pending = db.HealthCheckJobs.Where(x => x.State == "Pending");
            if (!options.Enabled) pending = pending.Where(x => x.Manual);
            if (!options.Allows(DateTimeOffset.UtcNow)) pending = pending.Where(x => x.OverrideWindow);
            var job = await pending.OrderByDescending(x => x.Manual).ThenBy(x => x.RequestedAt)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (job is not null) return job.DavItemId;
            if (!options.Enabled || !options.Allows(DateTimeOffset.UtcNow)) return null;
            var now = DateTimeOffset.UtcNow;
            var item = await GetHealthCheckQueueItems(new DavDatabaseClient(db))
                .Where(x => x.NextHealthCheck == null || x.NextHealthCheck <= now)
                .Where(x => !db.HealthCheckJobs.Any(j => j.DavItemId == x.Id && j.State == "Pending"))
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (item is null) return null;
            job = await db.HealthCheckJobs.FindAsync([item.Id], ct).ConfigureAwait(false);
            if (job is null) { job = new HealthCheckJob { DavItemId = item.Id }; db.HealthCheckJobs.Add(job); }
            ResetJob(job, item.Path, false, false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return item.Id;
        }
        finally { coordinator.Mutation.Release(); }
    }

    internal static void ResetJob(HealthCheckJob job, string path, bool manual, bool overrideWindow)
    {
        job.RunId = Guid.NewGuid();
        job.Revision++;
        job.Path = path;
        job.RequestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        job.Manual = manual;
        job.OverrideWindow = overrideWindow;
        job.State = "Pending";
        job.CheckedSegments = 0;
        job.TotalSegments = 0;
        job.Fingerprint = "";
        job.MissingArticleIdsJson = "[]";
        job.Result = null;
        job.Message = null;
    }

    private string ProviderFingerprint() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(config.GetUsenetProviderConfig())));

    private async Task Check(Guid id, HealthCheckOptions options, CancellationToken stoppingToken)
    {
        await using var db = new DavDatabaseContext();
        var client = new DavDatabaseClient(db);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        HealthCheckJob job;
        await coordinator.Mutation.WaitAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            job = (await db.HealthCheckJobs.FindAsync([id], stoppingToken).ConfigureAwait(false))!;
            if (job is null || job.State != "Pending"
                || coordinator.PauseReason(job.Manual, job.OverrideWindow, options) is not null) return;
            coordinator.Start(job.RunId, work);
        }
        finally { coordinator.Mutation.Release(); }
        var providers = ProviderFingerprint();
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();
        var timer = Stopwatch.StartNew();
        var resumedFrom = 0;
        var metadataReady = false;
        var scanComplete = false;
        var damage = new HealthDamageScan(JsonSerializer.Deserialize<string[]>(job.MissingArticleIdsJson));
        HealthCheckDetails Details(Exception? error = null) => new()
        {
            DurationMs = timer.ElapsedMilliseconds,
            CheckedSegments = metadataReady ? job.CheckedSegments : 0,
            TotalSegments = metadataReady ? job.TotalSegments : 0,
            ConnectionLimit = options.Connections,
            Manual = job.Manual,
            ResumedFrom = resumedFrom,
            MissingArticleId = (error as UsenetArticleNotFoundException)?.SegmentId ?? damage.MissingArticles.FirstOrDefault(),
            MissingArticleIds = damage.MissingArticles,
            ScanComplete = scanComplete,
            ErrorType = error?.GetType().Name,
            Providers = capture.Snapshot(),
        };
        var monitor = Monitor(job, options, providers, work);
        using var budget = coordinator.ConnectionBudget.Enter();
        try
        {
            var item = await GetHealthCheckQueueItemsQuery(client).SingleOrDefaultAsync(x => x.Id == id, work.Token).ConfigureAwait(false);
            if (item is null || item.Type != DavItem.ItemType.UsenetFile || item.HistoryItemId != null)
            {
                job.State = "Cancelled";
                job.Message = "File is no longer eligible for health checking.";
                await Save(db, job, work.Token).ConfigureAwait(false);
                return;
            }
            try
            {
                var segments = await GetAllSegments(item, client, work.Token).ConfigureAwait(false);
                ValidateSegments(segments);
                var fingerprint = Fingerprint(providers, segments);
                if (job.Fingerprint != fingerprint || job.CheckedSegments < 0 || job.CheckedSegments > segments.Count)
                {
                    job.Fingerprint = fingerprint;
                    job.CheckedSegments = 0;
                    job.MissingArticleIdsJson = "[]";
                    damage = new HealthDamageScan();
                }
                job.TotalSegments = segments.Count;
                resumedFrom = job.CheckedSegments;
                damage = new HealthDamageScan(JsonSerializer.Deserialize<string[]>(job.MissingArticleIdsJson),
                    count => coordinator.ReportProgress(job.RunId, resumedFrom + count, job.TotalSegments));
                coordinator.ReportProgress(job.RunId, resumedFrom, job.TotalSegments);
                metadataReady = true;
                await Save(db, job, work.Token).ConfigureAwait(false);
                var depth = Math.Min(32, config.GetHealthPipeliningDepth());
                var pipelined = config.IsHealthPipeliningEnabled();
                await BackgroundHealthVerifier.CheckAsync(
                    segments, job.CheckedSegments, options.Connections, pipelined ? depth : 8,
                    (batch, ct) => damage.CheckBatchAsync(batch, async (remaining, token) =>
                    {
                        EnsureAllowed(job, options, providers, work);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        timeout.CancelAfter(TimeSpan.FromMinutes(2));
                        try
                        {
                            // Each continuously replenished lane owns one pipeline.
                            // Single-lane calls bypass large-job prewarming; the shared
                            // pool budget still governs every fallback and retry.
                            if (pipelined)
                                await usenetClient.CheckAllSegmentsPipelinedAsync(remaining, depth, 1,
                                    null, timeout.Token, qualifyProviders: false).ConfigureAwait(false);
                            else
                                await usenetClient.CheckAllSegmentsAsync(remaining, 1,
                                    null, timeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        { throw new TimeoutException("Article availability check timed out."); }
                    }, ct),
                    async (checkedThrough, ct) =>
                    {
                        EnsureAllowed(job, options, providers, work);
                        job.CheckedSegments = checkedThrough;
                        job.MissingArticleIdsJson = JsonSerializer.Serialize(damage.MissingArticles);
                        await Save(db, job, ct).ConfigureAwait(false);
                        await Notify(WebsocketTopic.HealthItemProgress,
                            $"{id}|{job.CheckedSegments * 100L / job.TotalSegments}").ConfigureAwait(false);
                    }, work.Token).ConfigureAwait(false);
                EnsureAllowed(job, options, providers, work);
                // A file may have been replaced or its lazy metadata resolved
                // while this attempt was running. Never publish the old verdict
                // for a changed article list.
                await using (var freshDb = new DavDatabaseContext())
                {
                    var freshItem = await GetHealthCheckQueueItemsQuery(new DavDatabaseClient(freshDb))
                        .SingleOrDefaultAsync(x => x.Id == id, work.Token);
                    if (freshItem is null || freshItem.HistoryItemId != null
                        || Fingerprint(providers, await GetAllSegments(freshItem,
                            new DavDatabaseClient(freshDb), work.Token)) != fingerprint)
                    {
                        work.Cancel();
                        work.Token.ThrowIfCancellationRequested();
                    }
                }
                scanComplete = true;
                var missing = damage.MissingArticles;
                await Complete(db, job, item, missing.Length == 0
                        ? HealthCheckResult.HealthResult.Healthy : HealthCheckResult.HealthResult.Unhealthy,
                    missing.Length == 0 ? "All referenced articles were available. File retained."
                        : $"Full file scan complete: {missing.Length} missing articles. File retained; replacement needs attention.",
                    Details(), work.Token).ConfigureAwait(false);
            }
            catch (UsenetArticleNotFoundException e)
            {
                EnsureAllowed(job, options, providers, work);
                await Complete(db, job, item, HealthCheckResult.HealthResult.Unhealthy,
                    $"Confirmed missing article: {e.SegmentId}. File retained; replacement needs attention.",
                    Details(e), work.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (!e.IsCancellationException() && e is not DbUpdateException)
            {
                EnsureAllowed(job, options, providers, work);
                Log.Warning(e, "Health check was incomplete for {Path}", item.Path);
                await Complete(db, job, item, HealthCheckResult.HealthResult.Unverified,
                    $"Availability could not be verified: {e.Message} File retained. Retry due in one hour.",
                    Details(e), work.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        { /* Pauses preserve the last complete batch and do not create a verdict. */ }
        finally
        {
            coordinator.Finish();
            await work.CancelAsync().ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
    }

    private void EnsureAllowed(HealthCheckJob job, HealthCheckOptions options, string providers,
        CancellationTokenSource work)
    {
        if (HealthCheckOptions.Read(config) != options || ProviderFingerprint() != providers
            || coordinator.PauseReason(job.Manual, job.OverrideWindow) is not null)
            work.Cancel();
        work.Token.ThrowIfCancellationRequested();
    }

    private async Task Monitor(HealthCheckJob job, HealthCheckOptions options, string providers,
        CancellationTokenSource work)
    {
        try
        {
            while (!work.IsCancellationRequested)
            {
                await Task.Delay(500, work.Token).ConfigureAwait(false);
                if (HealthCheckOptions.Read(config) != options || ProviderFingerprint() != providers
                    || coordinator.PauseReason(job.Manual, job.OverrideWindow) is not null)
                { await work.CancelAsync().ConfigureAwait(false); return; }
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception e)
        {
            Log.Warning(e, "Pausing health check because its settings could not be read");
            await work.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task Save(DavDatabaseContext db, HealthCheckJob job, CancellationToken ct)
    {
        await coordinator.Mutation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (coordinator.PauseReason(job.Manual, job.OverrideWindow) is not null)
                throw new OperationCanceledException("Health checking paused", ct);
            job.Revision++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally { coordinator.Mutation.Release(); }
    }

    private async Task Complete(DavDatabaseContext db, HealthCheckJob job, DavItem item,
        HealthCheckResult.HealthResult result, string message, HealthCheckDetails details, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        item.LastHealthCheck = now;
        item.NextHealthCheck = result switch
        {
            HealthCheckResult.HealthResult.Healthy => now.AddDays(HealthCheckOptions.Read(config).RecheckIntervalDays),
            HealthCheckResult.HealthResult.Unverified => now + IncompleteCheckRetryInterval,
            _ => now + TimeSpan.FromDays(1),
        };
        job.State = "Completed";
        job.Result = result;
        job.Message = message;
        var repair = result == HealthCheckResult.HealthResult.Unhealthy
            ? HealthCheckResult.RepairAction.ActionNeeded : HealthCheckResult.RepairAction.None;
        db.HealthCheckResults.Add(new HealthCheckResult
        {
            Id = Guid.NewGuid(), DavItemId = item.Id, Path = item.Path, CreatedAt = now,
            Result = result, RepairStatus = repair, Message = message, Details = details,
        });
        await Save(db, job, ct).ConfigureAwait(false);
        await Notify(WebsocketTopic.HealthItemStatus,
            $"{item.Id}|{(int)result}|{(int)repair}").ConfigureAwait(false);
    }

    private async Task Notify(WebsocketTopic topic, string message)
    {
        try { await websocket.SendMessage(topic, message).ConfigureAwait(false); }
        catch (Exception e) { Log.Debug(e, "Health notification could not be delivered"); }
    }

    internal static void ValidateSegments(IReadOnlyList<string> segments)
    {
        if (segments.Count == 0 || segments.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("File has no usable article metadata.");
    }

    private static string Fingerprint(string providers, IReadOnlyList<string> segments) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(providers + "\n" + string.Join("\n", segments))));

    internal static List<string> MultipartSegments(DavMultipartFile.Meta? metadata)
    {
        if (metadata is null) throw new InvalidDataException("Multipart metadata is missing.");
        return FlattenSegments((metadata.FileParts ?? []).Select(x => x.SegmentIds)
            .Concat((metadata.PendingParts ?? []).Select(x => x.SegmentIds)));
    }

    private static List<string> FlattenSegments(IEnumerable<string[]> parts)
    {
        var result = new List<string>();
        foreach (var part in parts)
        {
            if (part is null) throw new InvalidDataException("Archive part metadata is missing.");
            ValidateSegments(part);
            result.AddRange(part);
        }
        ValidateSegments(result);
        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    private static async Task<List<string>> GetAllSegments(DavItem item, DavDatabaseClient db, CancellationToken ct)
    {
        return item.SubType switch
        {
            DavItem.ItemSubType.NzbFile =>
                (await db.GetDavNzbFileAsync(item, ct).ConfigureAwait(false))?.SegmentIds?.ToList() ?? [],
            DavItem.ItemSubType.RarFile =>
                FlattenSegments((await db.GetDavRarFileAsync(item, ct).ConfigureAwait(false))?.RarParts?.Select(x => x.SegmentIds) ?? []),
            DavItem.ItemSubType.MultipartFile =>
                MultipartSegments((await db.GetDavMultipartFileAsync(item, ct).ConfigureAwait(false))?.Metadata),
            _ => [],
        };
    }

    public static void CheckCachedMissingSegmentIds(IEnumerable<string> segmentIds)
    {
        foreach (var segmentId in segmentIds)
            if (_missingSegmentIds.Contains(segmentId))
                throw new UsenetArticleNotFoundException(segmentId);
    }

    /// <summary>
    /// TTL + size bounded cache of segment ids confirmed missing by background
    /// health checks. Entries expire so a propagation-delayed or transiently
    /// unavailable article cannot poison future NZBs for the process lifetime.
    /// Only confirmed-missing articles belong here — never unverifiable ones.
    /// </summary>
    internal sealed class MissingSegmentCache(TimeProvider timeProvider)
    {
        internal static readonly TimeSpan Ttl = TimeSpan.FromHours(6);
        internal const int MaxEntries = 100_000;
        private readonly ConcurrentDictionary<string, long> _entries = new(StringComparer.Ordinal);

        internal int Count => _entries.Count;

        public void Add(string segmentId)
        {
            var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            _entries[segmentId] = now + (long)Ttl.TotalMilliseconds;
            if (_entries.Count > MaxEntries) Compact(now);
        }

        public bool Contains(string segmentId)
        {
            if (!_entries.TryGetValue(segmentId, out var expiry)) return false;
            if (timeProvider.GetUtcNow().ToUnixTimeMilliseconds() < expiry) return true;
            _entries.TryRemove(segmentId, out _);
            return false;
        }

        public void Clear() => _entries.Clear();

        private void Compact(long now)
        {
            // Drop expired entries first — a plain scan, no sorting.
            foreach (var entry in _entries)
                if (entry.Value <= now)
                    _entries.TryRemove(entry.Key, out _);

            // Only a pathological volume of live entries reaches this point;
            // evict the entries closest to expiry to get back under the cap.
            var overflow = _entries.Count - MaxEntries;
            if (overflow <= 0) return;
            foreach (var entry in _entries.OrderBy(x => x.Value).Take(overflow))
                _entries.TryRemove(entry.Key, out _);
        }
    }
}
