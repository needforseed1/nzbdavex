using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Api.Controllers;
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
    HealthRecheckCoordinator coordinator,
    HealthCheckLinkFilter? linkFilter = null) : BackgroundService
{
    private int? _scheduledIntervalDays;
    private readonly object _configCacheLock = new();
    private long _configVersion;
    private long _cachedConfigVersion = -1;
    private HealthCheckOptions? _cachedOptions;
    private string? _cachedProviderFingerprint;
    internal static readonly TimeSpan IncompleteCheckRetryInterval = TimeSpan.FromHours(1);
    // Automatic checks only need enough evidence to flag damage. A manual
    // recheck requests the full count, including when resuming a saved scan.
    internal static int DamageThreshold(bool manual) => manual ? 0 : 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        EventHandler<ConfigManager.ConfigEventArgs> onConfigChanged = (_, _) =>
            Interlocked.Increment(ref _configVersion);
        config.OnConfigChanged += onConfigChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var options = ReadCachedOptions();
                    // Keep the shared health views current even outside the automatic check window.
                    var skipped = linkFilter is not null
                        ? await linkFilter.GetSkippedAsync(stoppingToken).ConfigureAwait(false)
                        : null;
                    var jobId = await SelectJob(options, skipped, stoppingToken).ConfigureAwait(false);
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
        finally
        {
            config.OnConfigChanged -= onConfigChanged;
        }
    }

    public static IQueryable<DavItem> GetHealthCheckQueueItemsQuery(DavDatabaseClient db) =>
        HealthCheckQueries.CheckableFiles(db.Ctx.Items, db.Ctx.HistoryItems)
            .Where(x => !db.Ctx.HealthRecoveries.Any(r => r.State == "Replaced"
                && (r.Scope == "Episode" ? r.DavItemId == x.Id : x.NzbBlobId != null && r.SourceNzbId == x.NzbBlobId)));

    public static IOrderedQueryable<DavItem> GetHealthCheckQueueItems(DavDatabaseClient db) =>
        GetHealthCheckQueueItemsQuery(db).OrderBy(x => x.NextHealthCheck)
            .ThenByDescending(x => x.ReleaseDate).ThenBy(x => x.Id);

    private async Task<Guid?> SelectJob(HealthCheckOptions options, IReadOnlySet<Guid>? skipped, CancellationToken ct)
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
            if (skipped is { Count: > 0 })
            {
                var ids = skipped.ToArray();
                pending = pending.Where(x => !ids.Contains(x.DavItemId));
            }
            if (!options.Enabled) pending = pending.Where(x => x.Manual);
            if (!options.Allows(DateTimeOffset.UtcNow)) pending = pending.Where(x => x.OverrideWindow);
            var job = await pending.OrderByDescending(x => x.Manual).ThenBy(x => x.RequestedAt)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (job is not null) return job.DavItemId;
            if (!options.Enabled || !options.Allows(DateTimeOffset.UtcNow)) return null;
            var now = DateTimeOffset.UtcNow;
            var due = GetHealthCheckQueueItems(new DavDatabaseClient(db))
                .Where(x => x.NextHealthCheck == null || x.NextHealthCheck <= now)
                .Where(x => !db.HealthCheckJobs.Any(j => j.DavItemId == x.Id && j.State == "Pending"));
            if (skipped is { Count: > 0 })
            {
                var skippedIds = skipped.ToArray();
                due = due.Where(x => !skippedIds.Contains(x.Id));
            }
            var item = await due.FirstOrDefaultAsync(ct).ConfigureAwait(false);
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

    private (HealthCheckOptions Options, string Providers) ReadCachedConfigSnapshot()
    {
        var version = Volatile.Read(ref _configVersion);
        lock (_configCacheLock)
        {
            if (_cachedConfigVersion == version && _cachedOptions is not null && _cachedProviderFingerprint is not null)
                return (_cachedOptions, _cachedProviderFingerprint);
            var options = HealthCheckOptions.Read(config);
            var providers = Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(config.GetUsenetProviderConfig())));
            _cachedOptions = options;
            _cachedProviderFingerprint = providers;
            _cachedConfigVersion = version;
            return (options, providers);
        }
    }

    private HealthCheckOptions ReadCachedOptions() => ReadCachedConfigSnapshot().Options;

    private string ProviderFingerprint() => ReadCachedConfigSnapshot().Providers;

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
        using var coverage = StatCoverageTracker.BeginFile();
        var timer = Stopwatch.StartNew();
        var resumedFrom = 0;
        var metadataReady = false;
        var scanComplete = false;
        var stoppedAtThreshold = false;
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
            StoppedAtDamageThreshold = stoppedAtThreshold,
            ErrorType = error?.GetType().Name,
            Providers = capture.Snapshot(),
        };
        var monitor = Monitor(job, options, providers, work);
        using var budget = coordinator.ConnectionBudget.Enter();
        using var backupScope = MultiProviderNntpClient.BeginHealthCheckBackupScope();
        try
        {
            var item = await GetHealthCheckQueueItemsQuery(client).SingleOrDefaultAsync(x => x.Id == id, work.Token).ConfigureAwait(false);
            if (item is null)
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
                var depth = config.GetHealthPipeliningDepth();
                var pipelined = config.IsHealthPipeliningEnabled();
                Func<int, CancellationToken, Task> checkpoint = async (checkedThrough, ct) =>
                {
                    EnsureAllowed(job, options, providers, work);
                    job.CheckedSegments = checkedThrough;
                    job.MissingArticleIdsJson = JsonSerializer.Serialize(damage.MissingArticles);
                    await Save(db, job, ct).ConfigureAwait(false);
                    await Notify(WebsocketTopic.HealthItemProgress,
                        $"{id}|{job.CheckedSegments * 100L / job.TotalSegments}").ConfigureAwait(false);
                };
                var threshold = DamageThreshold(job.Manual);
                if (pipelined)
                {
                    stoppedAtThreshold = await damage.ScanMissingAsync(
                        segments, job.CheckedSegments, options.Connections, depth, threshold,
                        async (remaining, token) =>
                        {
                            EnsureAllowed(job, options, providers, work);
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(TimeSpan.FromMinutes(2));
                            try
                            {
                                // Resolve all missing verdicts in the batch in a single pass
                                // instead of throwing on the first miss and binary-splitting.
                                return await usenetClient.CheckSegmentsCollectMissingPipelinedAsync(
                                    remaining, depth, timeout.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            { throw new TimeoutException("Article availability check timed out."); }
                        },
                        checkpoint, work.Token,
                        deferrable: e => e is UsenetArticleUnverifiableException or TimeoutException,
                        // Group up to four pipelines for gap confirmation without
                        // changing wire depth or advancing past an unverified ID.
                        nextBatchSize: () => StatCoverageTracker.UsingRescueProvider
                            ? Math.Min(128, depth * 4) : depth).ConfigureAwait(false);
                }
                else
                {
                    stoppedAtThreshold = await damage.ScanAsync(
                        segments, job.CheckedSegments, options.Connections, 8, threshold,
                        async (remaining, token) =>
                        {
                            EnsureAllowed(job, options, providers, work);
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                            timeout.CancelAfter(TimeSpan.FromMinutes(2));
                            try
                            {
                                await usenetClient.CheckAllSegmentsAsync(remaining, 1,
                                    null, timeout.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (!token.IsCancellationRequested)
                            { throw new TimeoutException("Article availability check timed out."); }
                        },
                        checkpoint, work.Token,
                        deferrable: e => e is UsenetArticleUnverifiableException or TimeoutException).ConfigureAwait(false);
                }
                EnsureAllowed(job, options, providers, work);
                if (damage.MissingCount == 0)
                {
                    await coordinator.ContentChecks.VerifyAsync(id, segments,
                        (segmentId, size, count, ct) => ArticleContentRecovery.VerifyAsync(
                            usenetClient, segmentId, size, count, ct), work.Token).ConfigureAwait(false);
                    EnsureAllowed(job, options, providers, work);
                }
                // A file may have been replaced or its lazy metadata resolved
                // while this attempt was running. Never publish the old verdict
                // for a changed article list.
                await using (var freshDb = new DavDatabaseContext())
                {
                    var freshItem = await GetHealthCheckQueueItemsQuery(new DavDatabaseClient(freshDb))
                        .SingleOrDefaultAsync(x => x.Id == id, work.Token);
                    if (freshItem is null
                        || Fingerprint(providers, await GetAllSegments(freshItem,
                            new DavDatabaseClient(freshDb), work.Token)) != fingerprint)
                    {
                        work.Cancel();
                        work.Token.ThrowIfCancellationRequested();
                    }
                }
                scanComplete = !stoppedAtThreshold;
                var missing = damage.MissingArticles;
                await Complete(db, job, item, missing.Length == 0
                        ? HealthCheckResult.HealthResult.Healthy : HealthCheckResult.HealthResult.Unhealthy,
                    missing.Length == 0 ? "All referenced articles were available. File retained."
                        : stoppedAtThreshold
                            ? $"Check stopped after confirming {missing.Length} missing articles. File retained; replacement needs attention."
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
                var unverifiedRetry = damage.MissingArticles.Length == 0
                    ? await HealthCheckSchedule.UnverifiedRetryDelayAsync(db, item.Id, e, work.Token).ConfigureAwait(false)
                    : (TimeSpan?)null;
                var (result, message) = IncompleteVerdict(damage.MissingArticles.Length, e, unverifiedRetry);
                await Complete(db, job, item, result, message, Details(e), work.Token, unverifiedRetry).ConfigureAwait(false);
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
        var (currentOptions, currentProviders) = ReadCachedConfigSnapshot();
        if (currentOptions != options || currentProviders != providers
            || coordinator.PauseReason(job.Manual, job.OverrideWindow, currentOptions) is not null)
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
                var (currentOptions, currentProviders) = ReadCachedConfigSnapshot();
                if (currentOptions != options || currentProviders != providers
                    || coordinator.PauseReason(job.Manual, job.OverrideWindow, currentOptions) is not null)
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
        HealthCheckResult.HealthResult result, string message, HealthCheckDetails details, CancellationToken ct,
        TimeSpan? unverifiedRetry = null)
    {
        ct.ThrowIfCancellationRequested();
        var intervalDays = HealthCheckOptions.Read(config).RecheckIntervalDays;
        var unhealthyRetry = result == HealthCheckResult.HealthResult.Unhealthy
            ? await UnhealthyRetryDelayAsync(db, item.Id, intervalDays, ct).ConfigureAwait(false)
            : TimeSpan.Zero;
        var now = DateTimeOffset.UtcNow;
        item.LastHealthCheck = now;
        item.NextHealthCheck = result switch
        {
            HealthCheckResult.HealthResult.Healthy =>
                HealthCheckSchedule.NextHealthyCheck(item.Id, item.ReleaseDate, now, intervalDays),
            HealthCheckResult.HealthResult.Unverified => now + (unverifiedRetry ?? IncompleteCheckRetryInterval),
            _ => now + unhealthyRetry,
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
        if (result == HealthCheckResult.HealthResult.Unhealthy && HealthCheckOptions.Read(config).Enabled)
            await QueueSiblings(db, item, ct).ConfigureAwait(false);
    }

    private async Task QueueSiblings(DavDatabaseContext db, DavItem item, CancellationToken ct)
    {
        try
        {
            var unlinked = linkFilter is null ? null : await linkFilter.GetSkippedAsync(ct).ConfigureAwait(false);
            int queued;
            await coordinator.Mutation.WaitAsync(ct).ConfigureAwait(false);
            try { queued = await HealthCheckQueue.QueueSiblingsAsync(db, item, unlinked, ct).ConfigureAwait(false); }
            finally { coordinator.Mutation.Release(); }
            if (queued > 0)
                Log.Information("Queued health checks for {Count} other files from the same NZB as {Path}",
                    queued, item.Path);
        }
        catch (Exception e) when (!e.IsCancellationException())
        {
            Log.Warning(e, "Could not queue health checks for files from the same NZB as {Path}", item.Path);
        }
    }

    internal static Task<TimeSpan> UnhealthyRetryDelayAsync(DavDatabaseContext db, Guid itemId,
        int intervalDays, CancellationToken ct) =>
        HealthCheckSchedule.UnhealthyRetryDelayAsync(db, itemId, intervalDays, ct);

    private async Task Notify(WebsocketTopic topic, string message)
    {
        try { await websocket.SendMessage(topic, message).ConfigureAwait(false); }
        catch (Exception e) { Log.Debug(e, "Health notification could not be delivered"); }
    }

    // Misses are only recorded after every provider said no, so a later
    // provider error cannot make the file healthy again.
    internal static (HealthCheckResult.HealthResult Result, string Message) IncompleteVerdict(
        int confirmedMissing, Exception error, TimeSpan? retryDelay = null) => confirmedMissing > 0
        ? (HealthCheckResult.HealthResult.Unhealthy,
            $"Check stopped early after confirming {confirmedMissing} missing articles: {error.Message} " +
            "File retained; replacement needs attention.")
        : (HealthCheckResult.HealthResult.Unverified,
            $"Availability could not be verified: {error.Message} File retained. " +
            $"Retry due in {HealthCheckSchedule.FormatRetryDelay(retryDelay ?? IncompleteCheckRetryInterval)}.");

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
}
