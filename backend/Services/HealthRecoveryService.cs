using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Utils;
using Serilog;
using static NzbWebDAV.Clients.RadarrSonarr.HealthRecoveryArrClient;

namespace NzbWebDAV.Services;

/// <summary>Starts scoped recovery and verifies completion across Arr-owned download retries and imports.</summary>
public sealed partial class HealthRecoveryService(ConfigManager config, HealthCheckLinkFilter? linkFilter = null) : BackgroundService
{
    internal const string SubmissionPrefix = "health-recovery:";
    private static readonly HttpClient Transport = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly Func<IEnumerable<HealthRecoveryArrClient>>? _clientFactory;
    private readonly Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? _scan;
    private readonly Func<DateTimeOffset> _utcNow = static () => DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<Guid, int> _unlinkedAutoRetries = new();
    private readonly ConcurrentDictionary<Guid, int> _transientArrAutoRetries = new();
    private readonly ConcurrentDictionary<Guid, PollBackoff> _attentionPollBackoff = new();
    private DateTimeOffset _transientArrCooldownUntil = DateTimeOffset.MinValue;

    private sealed record PollBackoff(Guid RunId, int Revision, int ConsecutivePolls, DateTimeOffset NextPollAt);

    internal HealthRecoveryService(ConfigManager config, Func<IEnumerable<HealthRecoveryArrClient>> clients,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>> scan, Func<DateTimeOffset>? utcNow = null) : this(config)
    { _clientFactory = clients; _scan = scan; if (utcNow is not null) _utcNow = utcNow; }

    public async Task<HealthRecovery> EnqueueAsync(DavDatabaseContext db, Guid resultId, Guid? previousRunId, CancellationToken ct)
    {
        if (linkFilter is not null) await linkFilter.GetSkippedAsync(ct);
        await _mutation.WaitAsync(ct);
        try { return await EnqueueCoreAsync(db, resultId, previousRunId, config.GetHealthRecoveryScope(), false, false, ct); }
        finally { _mutation.Release(); }
    }

    private async Task<HealthRecovery> EnqueueCoreAsync(DavDatabaseContext db, Guid resultId, Guid? previousRunId,
        string scope, bool automatic, bool allowSiblingEpisodes, CancellationToken ct)
    {
        if (resultId == Guid.Empty) throw new BadHttpRequestException("A failed health result is required.");
        var result = await db.HealthCheckResults.AsNoTracking().SingleOrDefaultAsync(x => x.Id == resultId, ct)
            ?? throw new BadHttpRequestException("The health result no longer exists. Refresh health checks.");
        var existing = await db.HealthRecoveries.SingleOrDefaultAsync(x => x.DavItemId == result.DavItemId, ct);
        var saved = existing?.TargetJson is { } json ? JsonSerializer.Deserialize<Target>(json) : null;
        var resuming = saved?.DeleteBeforeSearch == true;
        // Saved targets deliberately lost their links during the previous repair.
        if (!resuming && linkFilter?.CachedSkipped.Contains(result.DavItemId) == true)
            throw new BadHttpRequestException(NoLibraryLinkMessage);
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(x => x.Id == result.DavItemId
            && x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null, ct);
        if (result.Result != HealthCheckResult.HealthResult.Unhealthy || (!resuming && (item is null
            || !await HealthCheckQueries.LatestResults(db.HealthCheckResults).AnyAsync(x => x.Id == resultId, ct))))
            throw new BadHttpRequestException("This is no longer the latest missing-article failure for an existing file. Refresh health checks.");
        var sourceNzbId = existing?.SourceNzbId ?? item?.NzbBlobId
            ?? throw new BadHttpRequestException("The original NZB identity is unavailable. Recovery cannot determine its coverage.");
        var relatedJobs = await db.HealthRecoveries.Where(x => x.SourceNzbId == sourceNzbId).ToListAsync(ct);
        // Compatible episode jobs can queue together. A whole-season job conflicts with all siblings.
        var active = relatedJobs.FirstOrDefault(x => x.State != "Replaced" && !HealthRecovery.CanRetry(x.State)
            && (x.DavItemId == result.DavItemId || !allowSiblingEpisodes || scope != "episode" || x.Scope != "Episode"));
        if (active is not null)
        {
            if (allowSiblingEpisodes && active.DavItemId != result.DavItemId
                && (scope == "episode" || active.Scope == "Episode"))
                throw new BadHttpRequestException("A recovery with overlapping scope is already pending. Wait for it to finish.");
            return active;
        }
        var completed = relatedJobs.FirstOrDefault(x => x.State == "Replaced" && (x.Scope != "Episode" || x.DavItemId == result.DavItemId));
        if (completed is not null) return completed;
        var job = existing ?? relatedJobs.FirstOrDefault(x => x.Scope != "Episode" && HealthRecovery.CanRetry(x.State));
        if (job is not null && job.RunId != previousRunId) return job;
        // A retry belongs to its original durable target, even when requested from a sibling's grouped row.
        saved = job?.TargetJson is { } targetJson ? JsonSerializer.Deserialize<Target>(targetJson) : null;
        resuming = saved?.DeleteBeforeSearch == true;
        if (config.GetArrConfig().GetInstanceCount() == 0 || config.GetLibraryDir() is null)
            throw new BadHttpRequestException("Configure Arr and the library directory before searching for a replacement.");
        if (await db.HealthRecoveries.CountAsync(x => x.State == "Queued" || x.State == "Searching" || x.State == "Deleting", ct) >= 100)
            throw new BadHttpRequestException("The recovery queue is full. Wait for existing searches to finish.");
        if (job is null) { job = new HealthRecovery { DavItemId = result.DavItemId }; db.HealthRecoveries.Add(job); }
        job.SourceNzbId = sourceNzbId;
        if (!resuming)
        {
            job.Scope = scope == "episode" ? "Episode" : "Resolving";
            job.ResultId = resultId;
            job.ArrHost = job.ArrKind = job.TargetJson = null;
        }
        if (!automatic)
        {
            _unlinkedAutoRetries.TryRemove(job.DavItemId, out _);
            _transientArrAutoRetries.TryRemove(job.DavItemId, out _);
        }
        _attentionPollBackoff.TryRemove(job.DavItemId, out _);
        job.Automatic = automatic;
        job.RunId = Guid.NewGuid();
        job.Revision++;
        job.RequestedAt = _utcNow().ToUnixTimeMilliseconds();
        job.SubmittedAt = 0;
        job.State = "Queued";
        job.Message = "Waiting to remove the selected Arr library files, then search for a replacement.";
        job.ReleaseTitle = job.ReleaseGuid = job.DownloadId = job.VerifiedDownloadId = null;
        job.IndexerId = job.HistoryBaseline = 0;
        await db.SaveChangesAsync(ct);
        return job;
    }

    public async Task<bool> DismissAsync(DavDatabaseContext db, Guid resultId, Guid runId, CancellationToken ct)
    {
        await _mutation.WaitAsync(ct);
        try
        {
            var job = await db.HealthRecoveries.SingleOrDefaultAsync(x => x.ResultId == resultId, ct);
            if (job is null) return false;
            if (job.RunId != runId)
                throw new BadHttpRequestException("The replacement state changed. Refresh health checks before dismissing it.");
            if (!HealthRecovery.CanDismiss(job.State))
                throw new BadHttpRequestException("Only replacements that need attention or have stopped can be dismissed.");

            var dismissal = await db.HealthRecoveryDismissals.FindAsync([job.DavItemId], ct);
            if (dismissal is null)
            {
                dismissal = new HealthRecoveryDismissal
                    { DavItemId = job.DavItemId, SourceNzbId = job.SourceNzbId, Scope = job.Scope };
                db.HealthRecoveryDismissals.Add(dismissal);
            }
            // A later manual episode repair must not erase an earlier whole-source dismissal.
            dismissal.SourceNzbId ??= job.SourceNzbId;
            if (dismissal.Scope == "Episode") dismissal.Scope = job.Scope;
            dismissal.DismissedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Save the automatic-enrollment exclusion and remove the visible recovery atomically.
            // Explicit manual recovery does not consult this marker.
            var sourceNzbId = job.SourceNzbId;
            db.HealthRecoveries.Remove(job);
            await db.SaveChangesAsync(ct);
            linkFilter?.Invalidate();
            if (sourceNzbId is { } blobId)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT OR IGNORE INTO NzbBlobCleanupItems (Id) VALUES ({blobId})", ct);
            _unlinkedAutoRetries.TryRemove(job.DavItemId, out _);
            _transientArrAutoRetries.TryRemove(job.DavItemId, out _);
            _attentionPollBackoff.TryRemove(job.DavItemId, out _);
            return true;
        }
        finally { _mutation.Release(); }
    }

    /// <summary>
    /// A recovery without a saved target never deleted anything in Arr. Once its file is gone
    /// (unlinked cleanup, history removal), it can neither run nor be retried, yet it would still
    /// block sibling repairs. Drop it; the historical health results remain.
    /// </summary>
    internal async Task<int> PruneOrphanedAsync(DavDatabaseContext db, CancellationToken ct)
    {
        await _mutation.WaitAsync(ct);
        try
        {
            var orphaned = db.HealthRecoveries.Where(x => x.TargetJson == null && !db.Items.Any(item => item.Id == x.DavItemId
                    && item.Type == DavItem.ItemType.UsenetFile && item.HistoryItemId == null));
            var sourceIds = await orphaned.Where(x => x.SourceNzbId != null)
                .Select(x => x.SourceNzbId!.Value).Distinct().ToListAsync(ct);
            var deleted = await orphaned.ExecuteDeleteAsync(ct);
            foreach (var blobId in sourceIds)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT OR IGNORE INTO NzbBlobCleanupItems (Id) VALUES ({blobId})", ct);
            return deleted;
        }
        finally { _mutation.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Saved deletion targets make preparing/searching restartable without deleting new files.
        // Submitting may have succeeded remotely: reconcile history, never replay its POST.
        await using (var db = new DavDatabaseContext())
            await db.HealthRecoveries.Where(x => x.State == "Searching" || x.State == "Deleting")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "Queued"), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = new DavDatabaseContext();
                await PruneOrphanedAsync(db, stoppingToken);
                await EnqueueAutomaticAsync(db, stoppingToken);
                var pending = await db.HealthRecoveries.AsNoTracking()
                    .Where(x => x.State == "Queued" || x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention")
                    .OrderBy(x => x.RequestedAt)
                    .Select(x => new { x.DavItemId, x.State, x.RunId, x.Revision, HasTarget = x.TargetJson != null })
                    .ToListAsync(stoppingToken);
                var activeAttention = pending.Where(x => x.State == "Attention").Select(x => x.DavItemId).ToHashSet();
                foreach (var key in _attentionPollBackoff.Keys)
                    if (!activeAttention.Contains(key)) _attentionPollBackoff.TryRemove(key, out _);
                var preDeleteScan = CreateSweepScan();
                var monitorScan = CreateSweepScan();
                foreach (var item in pending)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    var now = _utcNow();
                    if (item.State == "Attention" && ShouldSkipAttentionPoll(item.DavItemId, item.RunId, item.Revision, now))
                        continue;
                    if (item.State == "Queued" && !item.HasTarget && now < _transientArrCooldownUntil)
                        continue;
                    await ProcessAsync(item.DavItemId, stoppingToken,
                        item.State == "Queued" ? preDeleteScan : monitorScan);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { Log.Warning("Health recovery worker paused ({ErrorType})", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>> CreateSweepScan()
    {
        LibraryLinkScanner.ScanResult? cached = null;
        return async ct =>
        {
            if (cached is not null) return cached;
            cached = _scan is not null
                ? await _scan(ct)
                : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct);
            return cached;
        };
    }

    internal bool ShouldSkipAttentionPoll(Guid davItemId, Guid runId, int revision, DateTimeOffset now)
    {
        if (!_attentionPollBackoff.TryGetValue(davItemId, out var backoff)) return false;
        if (backoff.RunId != runId || backoff.Revision != revision)
        {
            _attentionPollBackoff.TryRemove(davItemId, out _);
            return false;
        }
        return now < backoff.NextPollAt;
    }

    internal void RecordMonitorOutcome(HealthRecovery job, DateTimeOffset now)
    {
        if (job.State != "Attention")
        {
            _attentionPollBackoff.TryRemove(job.DavItemId, out _);
            return;
        }
        var polls = _attentionPollBackoff.TryGetValue(job.DavItemId, out var prev) && prev.RunId == job.RunId
            ? prev.ConsecutivePolls + 1
            : 1;
        _attentionPollBackoff[job.DavItemId] = new(job.RunId, job.Revision, polls, now + AttentionPollDelay(polls));
    }

    internal static TimeSpan AttentionPollDelay(int consecutivePolls) => consecutivePolls switch
    {
        <= 1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(15),
    };

    internal static bool IsTransientArrError(Exception e, CancellationToken stoppingToken) => e switch
    {
        HttpRequestException hre => hre.StatusCode is null
            or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError,
        TimeoutException => true,
        OperationCanceledException when !stoppingToken.IsCancellationRequested => true,
        _ => false,
    };

    internal TimeSpan RetryDelayFor(Guid davItemId, string message)
    {
        if (message.StartsWith(TransientArrErrorMessage, StringComparison.Ordinal))
            return _transientArrAutoRetries.GetValueOrDefault(davItemId, 0) switch
            {
                <= 1 => TransientArrRetryDelay,
                2 => TimeSpan.FromMinutes(15),
                _ => TimeSpan.FromHours(1),
            };
        if (message.StartsWith(NoLibraryLinkMessage, StringComparison.Ordinal))
            return _unlinkedAutoRetries.GetValueOrDefault(davItemId, 0) switch
            {
                <= 1 => LibraryLinkRetryDelay,
                2 => TimeSpan.FromHours(24),
                _ => TimeSpan.FromHours(72),
            };
        return LibraryLinkRetryDelay;
    }

    internal async Task ProcessAsync(Guid id, CancellationToken stoppingToken,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? scanOverride = null)
    {
        await using var db = new DavDatabaseContext();
        await ProcessWithContextAsync(db, id, stoppingToken, scanOverride);
    }

    internal async Task ProcessWithContextAsync(DavDatabaseContext db, Guid id, CancellationToken stoppingToken,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? scanOverride = null)
    {
        var job = (await db.HealthRecoveries.FindAsync([id], stoppingToken))!;
        if (job is null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        try
        {
            if (job.State == "Queued")
            {
                if (job.Automatic && !config.IsAutomaticHealthRecoveryEnabled() && job.TargetJson is null)
                {
                    if (job.Message != "Automatic repairs are paused. Enable automatic repairs to continue.")
                        await SetState(db, job, "Queued", "Automatic repairs are paused. Enable automatic repairs to continue.", ct);
                    return;
                }
                await _mutation.WaitAsync(ct);
                try { await SetState(db, job, "Searching", "Preparing the saved recovery scope.", ct); }
                finally { _mutation.Release(); }
                await SearchAndGrabAsync(db, job, ct, scanOverride);
            }
            else if (HealthRecovery.MustMonitor(job.State))
            {
                await MonitorAsync(db, job, ct, scanOverride);
                RecordMonitorOutcome(job, _utcNow());
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (DbUpdateConcurrencyException) { /* A newer request owns the row. */ }
        catch (Exception e)
        {
            // Never expose upstream URLs, response bodies or credentials.
            var uncertain = HealthRecovery.MustMonitor(job.State);
            if (!uncertain && job.Automatic && job.TargetJson is null && IsTransientArrError(e, stoppingToken))
            {
                _transientArrCooldownUntil = _utcNow() + TimeSpan.FromSeconds(60);
                var attempts = _transientArrAutoRetries.AddOrUpdate(job.DavItemId, 1, (_, count) => count + 1);
                if (attempts < MaxTransientArrAutoRetries)
                {
                    await SetState(db, job, "Failed",
                        $"{TransientArrErrorMessage} ({e.GetType().Name}). No library files were removed. Automatic repairs try again shortly.",
                        stoppingToken);
                    return;
                }
                _transientArrAutoRetries.TryRemove(job.DavItemId, out _);
                await SetState(db, job, "Failed",
                    $"Arr recovery could not proceed after repeated attempts ({e.GetType().Name}). No library files were removed.",
                    stoppingToken);
                return;
            }
            var message = e is InvalidOperationException ? e.Message : $"Arr recovery could not proceed ({e.GetType().Name}).";
            await SetState(db, job, uncertain ? "Attention" : "Failed",
                message + (uncertain ? " Check Arr; recovery will continue monitoring its downloads without resubmitting the initial grab." : job.TargetJson is not null ? " Selected library files may already be removed. Retry uses the saved target." : " No library files were removed."), stoppingToken);
            if (uncertain) RecordMonitorOutcome(job, _utcNow());
        }
    }

    private IEnumerable<HealthRecoveryArrClient> Clients()
    {
        if (_clientFactory is not null) return _clientFactory();
        var connections = config.GetArrConfig();
        return connections.RadarrInstances.Select(x => new HealthRecoveryArrClient(x.Host, x.ApiKey, "Radarr", Transport))
            .Concat(connections.SonarrInstances.Select(x => new HealthRecoveryArrClient(x.Host, x.ApiKey, "Sonarr", Transport)));
    }

    private async Task EnsureCurrentAsync(DavDatabaseContext db, HealthRecovery job, CancellationToken ct)
    {
        if (!await HealthCheckQueries.LatestResults(db.HealthCheckResults).AnyAsync(x => x.Id == job.ResultId
                && x.Result == HealthCheckResult.HealthResult.Unhealthy, ct)
            || !await db.Items.AnyAsync(x => x.Id == job.DavItemId && x.HistoryItemId == null, ct))
            throw new InvalidOperationException("The file or health verdict changed. Refresh health checks before trying again.");
    }

    // A library folder that is briefly unmounted hides every link in it, so these
    // failures happen before anything is deleted and automatic repairs retry them.
    internal const string NoLibraryLinkMessage = "No library link points to this file.";
    internal const string NoLibraryLinkExhaustedMessage = "No library link points to this file after repeated checks.";
    internal const string LibraryScanDoubtMessage = "The library link scan looks incomplete";
    internal const string LibraryScanIncompleteMessage = "The library link scan was incomplete";
    internal const string TransientArrErrorMessage = "Arr was temporarily unavailable";
    internal static readonly TimeSpan LibraryLinkRetryDelay = TimeSpan.FromHours(6);
    internal static readonly TimeSpan TransientArrRetryDelay = TimeSpan.FromMinutes(5);
    internal const int MaxUnlinkedAutoRetries = 3;
    internal const int MaxTransientArrAutoRetries = 5;

    private static string RetryNote(HealthRecovery job) =>
        job.Automatic ? $" Automatic repairs try again in {LibraryLinkRetryDelay.TotalHours:0} hours." : "";

    internal async Task SearchAndGrabAsync(DavDatabaseContext db, HealthRecovery job, CancellationToken ct,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? scanOverride = null)
    {
        Target target;
        HealthRecoveryArrClient arr;
        var prepared = false;
        var excluded = JsonSerializer.Deserialize<List<string>>(job.ExcludedTitlesJson) ?? [];
        if (job.TargetJson is { } savedJson && JsonSerializer.Deserialize<Target>(savedJson) is { DeleteBeforeSearch: true } saved)
        {
            prepared = true;
            target = saved;
            arr = Clients().SingleOrDefault(c => c.Host == job.ArrHost && c.Kind == job.ArrKind)
                ?? throw new InvalidOperationException("The saved Arr connection is unavailable. Restore it to retry recovery.");
        }
        else
        {
            await EnsureCurrentAsync(db, job, ct);
            var scan = scanOverride is not null ? await scanOverride(ct)
                : _scan is not null ? await _scan(ct) : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct);
            if (!scan.IsComplete)
            {
                // The scanner reports local paths and find(1) stderr; keep the first line so the cause stays visible.
                var reason = scan.ErrorMessage?.Split('\n', 2)[0].Trim();
                throw new InvalidOperationException(LibraryScanIncompleteMessage
                    + (string.IsNullOrEmpty(reason) ? "." : $": {reason}") + $" Check library directory and mount settings.{RetryNote(job)}");
            }
            if (job.SourceNzbId is not { } sourceNzbId)
                throw new InvalidOperationException("The original NZB identity is unavailable.");
            var sourceItems = await db.Items.Where(x => x.NzbBlobId == sourceNzbId && x.HistoryItemId == null
                    && (job.Scope != "Episode" || x.Id == job.DavItemId))
                .Select(x => new { x.Id, x.Path }).ToListAsync(ct);
            var sourceIds = sourceItems
                .Where(x => x.Id == job.DavItemId || FilenameUtil.IsVideoFile(x.Path))
                .Select(x => x.Id).ToList();
            var paths = scan.Links.Where(x => sourceIds.Contains(x.DavItemId)).Select(x => x.LinkPath).ToHashSet(StringComparer.Ordinal);
            // A linked sibling cannot justify a season deletion if the failed file lost its link.
            if (!scan.Links.Any(x => x.DavItemId == job.DavItemId))
            {
                if (HealthCheckLinkFilter.Distrust(scan) is { } doubt)
                    // An unmounted library folder hides its links; do not call the file unlinked.
                    throw new InvalidOperationException($"{LibraryScanDoubtMessage}: {doubt}.{RetryNote(job)}");
                if (job.Automatic)
                {
                    var attempts = _unlinkedAutoRetries.AddOrUpdate(job.DavItemId, 1, (_, count) => count + 1);
                    if (attempts >= MaxUnlinkedAutoRetries)
                    {
                        _unlinkedAutoRetries.TryRemove(job.DavItemId, out _);
                        throw new InvalidOperationException(
                            $"{NoLibraryLinkExhaustedMessage} Arr recovery needs a matching imported movie or episode.");
                    }
                }
                throw new InvalidOperationException($"{NoLibraryLinkMessage} Arr recovery needs a matching imported movie or episode.{RetryNote(job)}");
            }
            var matches = new List<(HealthRecoveryArrClient Client, Target Target)>();
            foreach (var client in Clients())
                matches.AddRange((await client.ResolveAsync(paths, ct)).Select(t => (client, t)));
            if (matches.Count == 0)
            {
                var orderedPaths = paths.Order(StringComparer.Ordinal).ToArray();
                var sample = orderedPaths.Length == 1
                    ? orderedPaths[0]
                    : $"{orderedPaths[0]} (+{orderedPaths.Length - 1} more)";
                throw new InvalidOperationException(
                    $"No Arr file matches the library path `{sample}`. It may be a leftover link, or nzbdavex and Arr may use different library paths.");
            }
            if (matches.Select(m => (m.Client.Kind, m.Client.Host)).Distinct().Count() != 1
                || matches.Select(m => m.Target.LinkPath).Distinct().Count() != matches.Count
                || !paths.SetEquals(matches.Select(m => m.Target.LinkPath)))
                throw new InvalidOperationException("Not all selected library files map unambiguously to one Arr instance. No files were deleted.");
            var original = await db.NzbNames.Where(n => n.Id == sourceNzbId).Select(n => n.FileName).SingleOrDefaultAsync(ct);
            if (string.IsNullOrWhiteSpace(original))
                throw new InvalidOperationException("The original NZB name is unavailable. Recovery cannot determine release scope.");
            arr = matches[0].Client;
            target = (await arr.ScopeTargetAsync(original, matches.Select(m => m.Target).ToArray(), ct, job.Scope == "Episode"))
                with { DeleteBeforeSearch = true, SourceItemIds = sourceIds.ToArray() };
            job.Scope = arr.Kind == "Radarr" ? "Movie" : target.SeasonPack ? "SeasonPack" : "Episode";
            excluded.Add(original);
            // A standalone episode can use different articles from a season pack despite
            // sharing the embedded file's scene name. Exclude the source NZB, not that encode.
            var episodeFromPack = arr.Kind == "Sonarr" && !target.SeasonPack
                && FilenameMatcher.ParseEpisode(original) is { Episode: null };
            if (!episodeFromPack)
                excluded.AddRange((target.DeletionFiles ?? target.SourceFiles ?? [target])
                    .Select(f => f.SceneName).OfType<string>().Where(t => !string.IsNullOrWhiteSpace(t)));
        }
        var otherTargets = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId != job.DavItemId
            && (x.State == "Deleting" || x.State == "Searching" || x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention")
            && x.ArrHost == arr.Host && x.ArrKind == arr.Kind).Select(x => x.TargetJson).ToListAsync(ct);
        if (otherTargets.Any(json => json is not null && Overlaps(target, JsonSerializer.Deserialize<Target>(json)!)))
            throw new InvalidOperationException("A replacement for this Arr movie or episode is already pending.");

        if (excluded.Count == 0) throw new InvalidOperationException("The original release identity is unavailable; recover this file in Arr.");
        if (prepared && !await arr.IsQueueClearAsync(target, ct))
            throw new InvalidOperationException("Cannot rule out a pending replacement in Arr. Check its queue before retrying.");
        target = await arr.RefreshProfileAsync(target, ct);
        HealthRecoverySelection.ValidateDownloadSettings(await arr.DownloadSettingsAsync(ct));
        var downloadClients = await arr.DownloadClientsAsync(ct);
        var clientId = await HealthRecoverySelection.SelectDownloadClientAsync(downloadClients,
            (client, token) => arr.IsDownloadTargetAsync(client, config.GetApiKey(), job.RunId, token), ct);
        var downloadClient = downloadClients.Single(c => Number(c, "id") == clientId);
        var category = Array(downloadClient, "fields").Where(f => Text(f, "name") is "movieCategory" or "tvCategory")
            .Select(f => Text(f, "value")).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(category) || !config.GetEnsureArticleExistenceCategories().Contains(category.ToLowerInvariant()))
            throw new InvalidOperationException("Enable download-time article verification for the selected Arr client's category before recovery. No download was sent.");
        var history = await arr.HistoryAsync(target, null, ct);
        // Also exclude every previously grabbed title for this target. This avoids
        // retrying a known broken candidate even if Arr queue rules removed it.
        excluded.AddRange(history.Where(h => BelongsTo(h, arr.Kind, target) && Text(h, "eventType") == "grabbed")
            .Select(h => Text(h, "sourceTitle")).OfType<string>());
        // Persist identity and exclusions before the first destructive request. Neither retries nor
        // cleanup may turn a saved episode repair into a whole-season deletion.
        if (!prepared)
        {
            await EnsureCurrentAsync(db, job, ct);
            if (job.Automatic && !config.IsAutomaticHealthRecoveryEnabled())
            {
                await SetState(db, job, "Queued", "Automatic repairs are paused. Enable automatic repairs to continue.", ct);
                return;
            }
        }
        _unlinkedAutoRetries.TryRemove(job.DavItemId, out _);
        _transientArrAutoRetries.TryRemove(job.DavItemId, out _);
        job.ArrHost = arr.Host; job.ArrKind = arr.Kind;
        job.TargetJson = JsonSerializer.Serialize(target);
        job.ExcludedTitlesJson = JsonSerializer.Serialize(excluded.Distinct().ToArray());
        await SetState(db, job, "Deleting", "Removing selected library files in Arr before searching for a replacement.", ct);
        await arr.DeleteFilesAsync(target, ct);
        await SetState(db, job, "Searching", "Selected library files removed. Searching Arr for a replacement.", ct);
        var releases = await arr.SearchAsync(target, ct);
        var priorGuids = history.Where(h => BelongsTo(h, arr.Kind, target) && Text(h, "eventType") == "grabbed")
            .Select(h => Text(Object(h, "data"), "guid")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var candidate = HealthRecoverySelection.Select(releases.Where(r => !priorGuids.Contains(Text(r, "guid") ?? "")), arr.Kind, target, excluded);
        if (candidate is not { } release)
        {
            await SetState(db, job, "NoMatch", target.SeasonPack
                ? "No eligible replacement season pack covers the full season. Episode-only releases were not considered. Selected library files were removed; retry uses the saved season target."
                : "No new release of the selected scope meets the Arr profile. Selected library files were removed; retry uses the saved target.", ct);
            return;
        }
        if (!await arr.IsMissingAsync(target, ct))
            throw new InvalidOperationException("Arr imported a file during the search. It was not deleted and no download was sent.");
        var title = Text(release, "title")!;
        var activeTitles = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId != job.DavItemId
            && (x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention"))
            .Select(x => x.ReleaseTitle).ToListAsync(ct);
        if (activeTitles.Any(t => HealthRecoverySelection.NormalizeTitle(t) == HealthRecoverySelection.NormalizeTitle(title)))
            throw new InvalidOperationException("This replacement release is already pending.");
        // Re-read history immediately before the durable send boundary.
        history = await arr.HistoryAsync(target, null, ct);
        if (prepared && !await arr.IsQueueClearAsync(target, ct))
            throw new InvalidOperationException("The Arr queue could not be confirmed clear during the search. No download was sent.");
        job.HistoryBaseline = history.Select(h => Number(h, "id")).DefaultIfEmpty().Max();
        job.ArrHost = arr.Host; job.ArrKind = arr.Kind;
        job.TargetJson = JsonSerializer.Serialize(target);
        job.ReleaseTitle = title; job.ReleaseGuid = Text(release, "guid"); job.IndexerId = Number(release, "indexerId");
        job.SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        excluded.Add(title);
        job.ExcludedTitlesJson = JsonSerializer.Serialize(excluded.Distinct().ToArray());
        await SetState(db, job, "Submitting", "Sending the selected replacement to Arr. Selected library files have been removed.", ct);
        try { await arr.GrabAsync(release, target, clientId, ct); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            await SetState(db, job, "Failed", "Arr could not grab the selected release. Selected library files are missing; retry searches the saved target.", ct);
            return;
        }
        await SetState(db, job, "Monitoring", "Release sent to Arr. Waiting for verified download and library import.", ct);
    }

    internal static bool Overlaps(Target left, Target right) => left.MediaId == right.MediaId
        && (left.EpisodeIds.Length == 0 || left.EpisodeIds.Intersect(right.EpisodeIds).Any());

    internal static bool BelongsTo(JsonElement record, string kind, Target target) => kind == "Radarr"
        ? Number(record, "movieId") == target.MediaId
        : Number(record, "seriesId") == target.MediaId && target.EpisodeIds.Contains(Number(record, "episodeId"));

    internal async Task MonitorAsync(DavDatabaseContext db, HealthRecovery job, CancellationToken ct,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? scanOverride = null)
    {
        var arr = Clients().SingleOrDefault(c => c.Host == job.ArrHost && c.Kind == job.ArrKind)
            ?? throw new InvalidOperationException("The original Arr connection is unavailable. Restore it to track this replacement.");
        var target = JsonSerializer.Deserialize<Target>(job.TargetJson!)!;
        // Arr owns failed-download retries. Its next grab has a different ID (and a
        // season retry can produce several episode downloads), so always read the
        // whole saved target instead of querying only the first download.
        var history = (await arr.HistoryAsync(target, null, ct, afterId: job.HistoryBaseline))
            .Where(h => Number(h, "id") > job.HistoryBaseline && BelongsTo(h, arr.Kind, target)).ToArray();
        if (job.DownloadId is null)
        {
            var ids = history.Where(h => Text(h, "eventType") == "grabbed"
                    && HealthRecoverySelection.NormalizeTitle(Text(h, "sourceTitle")) == HealthRecoverySelection.NormalizeTitle(job.ReleaseTitle)
                    && (Text(Object(h, "data"), "guid") is not { } guid || guid == job.ReleaseGuid))
                .Select(h => Text(h, "downloadId")).OfType<string>().Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (ids.Length > 1) throw new InvalidOperationException("Multiple matching downloads were found. Check Arr manually.");
            if (ids.Length == 0)
            {
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - job.SubmittedAt > TimeSpan.FromMinutes(5).TotalMilliseconds)
                    await SetState(db, job, "Attention", "Arr has not confirmed the grab. Check Arr before taking further action; it will not be resent automatically.", ct);
                return;
            }
            job.DownloadId = ids[0];
        }
        var downloadIds = history.Where(h => Text(h, "eventType") == "grabbed")
            .Select(h => Text(h, "downloadId")).OfType<string>().Where(id => id.Length > 0)
            .Append(job.DownloadId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var failedIds = history.Where(h => Text(h, "eventType") == "downloadFailed")
            .Select(h => Text(h, "downloadId")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignoredIds = history.Where(h => Text(h, "eventType") == "downloadIgnored")
            .Select(h => Text(h, "downloadId")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var localIds = downloadIds.Select(id => Guid.TryParse(id, out var parsed) ? (Guid?)parsed : null)
            .OfType<Guid>().ToArray();
        foreach (var id in await db.HistoryItems.AsNoTracking()
                     .Where(h => localIds.Contains(h.Id) && h.DownloadStatus == HistoryItem.DownloadStatusOption.Failed)
                     .Select(h => h.Id).ToListAsync(ct))
            failedIds.Add(id.ToString());

        // Use the newest import for each episode: an older verified import must
        // not mask a newer unverified download that now owns the library file.
        var imported = history.Where(h => Text(h, "eventType") == "downloadFolderImported")
            .GroupBy(h => arr.Kind == "Radarr" ? target.MediaId : Number(h, "episodeId"))
            .Select(group => group.OrderByDescending(h => Number(h, "id")).First()).ToArray();
        var allImported = arr.Kind == "Radarr" ? imported.Length > 0
            : target.EpisodeIds.All(id => imported.Any(h => Number(h, "episodeId") == id));
        if (allImported)
        {
            // Import history survives deletion. Only release the saved target for
            // manual retry when every latest import was deleted and no grab is unresolved.
            var deleted = arr.Kind == "Radarr" ? "movieFileDeleted" : "episodeFileDeleted";
            if (target.DeleteBeforeSearch && imported.All(i => history.Any(h =>
                    Text(h, "eventType") == deleted && Number(h, "id") > Number(i, "id")
                    && (arr.Kind == "Radarr" || Number(h, "episodeId") == Number(i, "episodeId"))))
                && await arr.IsMissingAsync(target, ct))
            {
                var settled = history.Any(h => string.Equals(Text(h, "downloadId"), job.DownloadId, StringComparison.OrdinalIgnoreCase)
                        && Text(h, "eventType") is "downloadFolderImported" or "downloadFailed" or "downloadIgnored")
                    && history.Where(h => Text(h, "eventType") is "grabbed" or "downloadFolderImported"
                        or "downloadFailed" or "downloadIgnored")
                    .GroupBy(h => Text(h, "downloadId"), StringComparer.OrdinalIgnoreCase)
                    .All(events => !string.IsNullOrWhiteSpace(events.Key)
                        && Text(events.MaxBy(h => Number(h, "id")), "eventType") != "grabbed");
                var retry = settled && await arr.IsQueueClearAsync(target, ct);
                await SetState(db, job, retry ? "Failed" : "Attention", retry
                    ? "Arr deleted the imported files. Retry repair to search again using the saved selection."
                    : "Arr deleted the imported files. Another download may be pending. Check the Arr queue.", ct);
                return;
            }
            // Verification survives SAB history cleanup and covers every download
            // contributing to a season, including Arr's individual-episode retries.
            var importedIds = imported.Select(h => Text(h, "downloadId") ?? "")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var normalizedIds = importedIds.Select(id => id.ToLowerInvariant()).ToArray();
            var verifiedIds = (await db.HealthRecoveryDownloadVerifications.AsNoTracking()
                    .Where(x => normalizedIds.Contains(x.DownloadId))
                    .Select(x => x.DownloadId).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var legacyVerified = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId == job.DavItemId)
                .Select(x => x.VerifiedDownloadId).SingleAsync(ct);
            if (!string.IsNullOrWhiteSpace(legacyVerified)) verifiedIds.Add(legacyVerified);
            if (importedIds.Contains("") || importedIds.Any(id => !downloadIds.Contains(id)
                    || failedIds.Contains(id) || !verifiedIds.Contains(id))
                || await arr.StillOwnsFileAsync(target, ct)
                || (target.DeleteBeforeSearch && !await arr.HasReplacementFilesAsync(target, ct)))
            {
                await SetState(db, job, "Attention", "Arr reports an import, but verified replacements of all selected files are not confirmed. Recovery continues to follow Arr; check its queue if imports are blocked.", ct);
                return;
            }
            if (job.SourceNzbId is null || job.Scope == "Legacy")
            {
                await SetState(db, job, "Partial", "The earlier file replacement imported, but replacement of the original NZB is not confirmed. Start a scope-matched recovery.", ct);
                return;
            }
            var scan = scanOverride is not null ? await scanOverride(ct)
                : _scan is not null ? await _scan(ct) : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct);
            List<Guid> retiredIds;
            List<Guid> checkedLinkIds;
            if (target.DeleteBeforeSearch && job.Scope == "Episode")
            {
                retiredIds = (target.SourceItemIds ?? [job.DavItemId]).ToList();
                checkedLinkIds = retiredIds;
            }
            else
            {
                var allSourceItems = await db.Items.Where(x => x.NzbBlobId == job.SourceNzbId && x.HistoryItemId == null)
                    .Select(x => new { x.Id, x.Path }).ToListAsync(ct);
                retiredIds = allSourceItems.Select(x => x.Id)
                    .Concat(target.SourceItemIds ?? []).Append(job.DavItemId).Distinct().ToList();
                checkedLinkIds = allSourceItems.Where(x => FilenameUtil.IsVideoFile(x.Path)).Select(x => x.Id)
                    .Concat(target.SourceItemIds ?? []).Append(job.DavItemId).Distinct().ToList();
            }
            if (!scan.IsComplete || scan.Links.Any(link => checkedLinkIds.Contains(link.DavItemId)))
            {
                await SetState(db, job, "Attention", "Arr reports import, but library links still depend on the original selected files or could not be checked. Recovery is not confirmed.", ct);
                return;
            }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SetState(db, job, "Replaced", target.DeleteBeforeSearch && job.Scope == "Episode"
                ? "Selected episode replacement verified and imported. The original episode file is retired from health checks; other files in the season pack continue to be checked."
                : target.SeasonPack
                ? "All replacement season episodes verified and imported. No library links depend on the original NZB; it is retired from health checking, not marked healthy."
                : "Same-scope replacement verified and imported. No library links depend on the original NZB; it is retired from health checking, not marked healthy.", ct);
            await db.HealthCheckJobs.Where(x => retiredIds.Contains(x.DavItemId) && x.State == "Pending")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "Cancelled")
                    .SetProperty(x => x.Message, "Selected original files replaced.").SetProperty(x => x.Revision, x => x.Revision + 1), ct);
            // Keep the replacement outcome attached to historical failures even
            // if normal cleanup later removes the old mounted files/NZB metadata.
            await db.HealthCheckResults.Where(x => retiredIds.Contains(x.DavItemId)
                    && x.Result == HealthCheckResult.HealthResult.Unhealthy)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RepairStatus, HealthCheckResult.RepairAction.Replaced), ct);
            await db.Items.Where(x => retiredIds.Contains(x.Id) && x.HistoryItemId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextHealthCheck, (DateTimeOffset?)null), ct);
            if (job.SourceNzbId is { } replacedBlobId)
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT OR IGNORE INTO NzbBlobCleanupItems (Id) VALUES ({replacedBlobId})", ct);
            await transaction.CommitAsync(ct);
            return;
        }
        var queue = await arr.GetQueueAsync(ct);
        var records = queue.Records.Where(r => r.DownloadId is not null && downloadIds.Contains(r.DownloadId)
            && !failedIds.Contains(r.DownloadId)).ToArray();
        var blocked = records.Any(r => r.TrackedDownloadStatus is "warning" or "error");
        var allRemovedOrIgnored = records.Length == 0 && ignoredIds.Count > 0
            && downloadIds.All(id => failedIds.Contains(id) || ignoredIds.Contains(id));
        var overdue = _utcNow().ToUnixTimeMilliseconds() - job.SubmittedAt > TimeSpan.FromHours(1).TotalMilliseconds;
        await SetState(db, job, blocked || allRemovedOrIgnored || overdue ? "Attention" : "Monitoring", blocked
            ? "Arr needs attention before importing a replacement. Review its queue; recovery continues to follow Arr's retries."
            : allRemovedOrIgnored
                ? "The replacement download was removed or ignored in Arr without completing the repair. Review Arr and trigger a new search if needed."
            : overdue ? "Verified replacement import is not confirmed yet. Recovery continues to follow Arr; check its queue and failed-download settings."
            : failedIds.Count > 0 && records.Length == 0
                ? "A replacement failed. Waiting for Arr's failed-download handling to choose another release; recovery remains active."
            : arr.Kind == "Sonarr"
                ? $"Waiting for verified replacements and full import coverage: {imported.Length} of {target.EpisodeIds.Length} episodes imported."
                : "Waiting for verified download and Arr import.", ct);
    }

    private static async Task SetState(DavDatabaseContext db, HealthRecovery job, string state, string message, CancellationToken ct)
    {
        if (job.State == state && job.Message == message && !db.ChangeTracker.HasChanges()) return;
        job.State = state; job.Message = message; job.Revision++;
        await db.SaveChangesAsync(ct);
    }

    internal static async Task<string?> MatchSubmissionAsync(DavDatabaseContext db, string title, string? source, CancellationToken ct)
    {
        var jobs = await db.HealthRecoveries.AsNoTracking()
            .Where(x => x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention")
            .Select(x => new { x.RunId, x.ReleaseTitle }).ToListAsync(ct);
        var normalized = HealthRecoverySelection.NormalizeTitle(title);
        var matches = jobs.Where(j => normalized.Length > 0 && HealthRecoverySelection.NormalizeTitle(j.ReleaseTitle) == normalized).ToArray();
        return matches.Length == 1 ? SubmissionPrefix + matches[0].RunId : source;
    }

    internal static Task<int> RecordVerificationAsync(DavDatabaseContext db, Guid runId, Guid queueId, CancellationToken ct)
    {
        var id = queueId.ToString();
        return db.HealthRecoveries.Where(x => x.RunId == runId
                && ((x.DownloadId == null && x.VerifiedDownloadId == null)
                    || (x.DownloadId != null && x.DownloadId.ToLower() == id)))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.VerifiedDownloadId, id), ct);
    }

    internal static async Task<bool> IsRecoveryDownloadAsync(DavDatabaseContext db, Guid downloadId, CancellationToken ct)
    {
        var text = downloadId.ToString();
        return await db.HealthRecoveries.AnyAsync(x => x.DownloadId != null && x.DownloadId.ToLower() == text, ct)
            || await db.QueueItems.AnyAsync(x => x.Id == downloadId && x.SubmissionSource != null && x.SubmissionSource.StartsWith(SubmissionPrefix), ct)
            || await db.HistoryItems.AnyAsync(x => x.Id == downloadId && x.SubmissionSource != null && x.SubmissionSource.StartsWith(SubmissionPrefix), ct);
    }

    internal static bool TryGetRunId(string? source, out Guid runId)
    {
        runId = Guid.Empty;
        return source is not null && source.StartsWith(SubmissionPrefix, StringComparison.Ordinal)
            && Guid.TryParse(source[SubmissionPrefix.Length..], out runId);
    }
}
