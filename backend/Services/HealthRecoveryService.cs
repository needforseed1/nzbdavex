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

/// <summary>One explicit search/grab per manual request. Arr owns the final library import.</summary>
public sealed class HealthRecoveryService(ConfigManager config) : BackgroundService
{
    internal const string SubmissionPrefix = "health-recovery:";
    private static readonly HttpClient Transport = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly Func<IEnumerable<HealthRecoveryArrClient>>? _clientFactory;
    private readonly Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? _scan;

    internal HealthRecoveryService(ConfigManager config, Func<IEnumerable<HealthRecoveryArrClient>> clients,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>> scan) : this(config)
    { _clientFactory = clients; _scan = scan; }

    public async Task<HealthRecovery> EnqueueAsync(DavDatabaseContext db, Guid resultId, Guid? previousRunId, CancellationToken ct)
    {
        if (resultId == Guid.Empty) throw new BadHttpRequestException("A failed health result is required.");
        await _mutation.WaitAsync(ct);
        try
        {
            var result = await HealthCheckQueries.LatestResults(db.HealthCheckResults).AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == resultId, ct);
            if (result is null || result.Result != HealthCheckResult.HealthResult.Unhealthy
                || !await db.Items.AnyAsync(x => x.Id == result.DavItemId
                    && x.Type == DavItem.ItemType.UsenetFile && x.HistoryItemId == null, ct))
                throw new BadHttpRequestException("This is no longer the latest missing-article failure for an existing file. Refresh health checks.");
            var sourceNzbId = await db.Items.Where(x => x.Id == result.DavItemId).Select(x => x.NzbBlobId).SingleAsync(ct)
                ?? throw new BadHttpRequestException("The original NZB identity is unavailable. Recovery cannot determine its coverage.");
            var relatedIds = db.Items.Where(x => x.NzbBlobId == sourceNzbId && x.HistoryItemId == null).Select(x => x.Id);
            var relatedJobs = await db.HealthRecoveries.Where(x => x.SourceNzbId == sourceNzbId || relatedIds.Contains(x.DavItemId)).ToListAsync(ct);
            var active = relatedJobs.FirstOrDefault(x => !HealthRecovery.CanRetry(x.State));
            if (active is not null) return active;
            var job = relatedJobs.FirstOrDefault(x => x.SourceNzbId == sourceNzbId)
                ?? relatedJobs.FirstOrDefault(x => x.DavItemId == result.DavItemId);
            if (job is not null && job.RunId != previousRunId) return job;
            if (config.GetArrConfig().GetInstanceCount() == 0 || config.GetLibraryDir() is null)
                throw new BadHttpRequestException("Configure Arr and the library directory before searching for a replacement.");
            if (await db.HealthRecoveries.CountAsync(x => x.State == "Queued" || x.State == "Searching", ct) >= 100)
                throw new BadHttpRequestException("The recovery queue is full. Wait for existing searches to finish.");
            if (job is null) { job = new HealthRecovery { DavItemId = result.DavItemId }; db.HealthRecoveries.Add(job); }
            job.SourceNzbId = sourceNzbId;
            job.Scope = "Resolving";
            job.ResultId = resultId;
            job.RunId = Guid.NewGuid();
            job.Revision++;
            job.RequestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            job.SubmittedAt = 0;
            job.State = "Queued";
            job.Message = "Waiting to search Arr. Existing file retained.";
            job.ArrHost = job.ArrKind = job.TargetJson = job.ReleaseTitle = job.ReleaseGuid = job.DownloadId = job.VerifiedDownloadId = null;
            job.IndexerId = job.HistoryBaseline = 0;
            await db.SaveChangesAsync(ct);
            return job;
        }
        finally { _mutation.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Searching has no side effects. Submitting may have succeeded remotely:
        // reconcile its history after restart, never replay its POST.
        await using (var db = new DavDatabaseContext())
            await db.HealthRecoveries.Where(x => x.State == "Searching")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "Queued"), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = new DavDatabaseContext();
                var ids = await db.HealthRecoveries.AsNoTracking()
                    .Where(x => x.State == "Queued" || x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention")
                    .OrderBy(x => x.RequestedAt).Select(x => x.DavItemId).ToListAsync(stoppingToken);
                foreach (var id in ids)
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    await ProcessAsync(id, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { Log.Warning("Health recovery worker paused ({ErrorType})", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ProcessAsync(Guid id, CancellationToken stoppingToken)
    {
        await using var db = new DavDatabaseContext();
        var job = (await db.HealthRecoveries.FindAsync([id], stoppingToken))!;
        if (job is null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        try
        {
            if (job.State == "Queued")
            {
                await _mutation.WaitAsync(ct);
                try { await SetState(db, job, "Searching", "Searching Arr. Existing file retained.", ct); }
                finally { _mutation.Release(); }
                await SearchAndGrabAsync(db, job, ct);
            }
            else if (HealthRecovery.MustMonitor(job.State)) await MonitorAsync(db, job, ct);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (DbUpdateConcurrencyException) { /* A newer request owns the row. */ }
        catch (Exception e)
        {
            // Never expose upstream URLs, response bodies or credentials.
            var uncertain = HealthRecovery.MustMonitor(job.State);
            var message = e is InvalidOperationException ? e.Message : $"Arr recovery could not proceed ({e.GetType().Name}).";
            await SetState(db, job, uncertain ? "Attention" : "Failed",
                message + (uncertain ? " Check Arr; no additional download will be sent." : " Existing file retained."), stoppingToken);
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

    internal async Task SearchAndGrabAsync(DavDatabaseContext db, HealthRecovery job, CancellationToken ct)
    {
        await EnsureCurrentAsync(db, job, ct);
        var scan = _scan is not null ? await _scan(ct) : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct);
        if (!scan.IsComplete) throw new InvalidOperationException("The library link scan was incomplete. Check library directory and mount settings.");
        if (job.SourceNzbId is not { } sourceNzbId)
            throw new InvalidOperationException("This request predates NZB-scoped recovery. Start a new recovery request.");
        var sourceIds = await db.Items.Where(x => x.NzbBlobId == sourceNzbId && x.HistoryItemId == null)
            .Select(x => x.Id).ToListAsync(ct);
        var paths = scan.Links.Where(x => sourceIds.Contains(x.DavItemId)).Select(x => x.LinkPath).ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0) throw new InvalidOperationException("No library link points to this file. Arr recovery needs a matching imported movie or episode.");
        var matches = new List<(HealthRecoveryArrClient Client, Target Target)>();
        foreach (var client in Clients())
            matches.AddRange((await client.ResolveAsync(paths, ct)).Select(t => (client, t)));
        if (matches.Count == 0)
            throw new InvalidOperationException("No Arr file matches the library path. Check that nzbdavex and Arr use the same library paths.");
        if (matches.Select(m => (m.Client.Kind, m.Client.Host)).Distinct().Count() != 1
            || matches.Select(m => m.Target.LinkPath).Distinct().Count() != matches.Count
            || !paths.SetEquals(matches.Select(m => m.Target.LinkPath)))
            throw new InvalidOperationException("Not all library files from this NZB map unambiguously to one Arr instance. No download was sent.");
        var original = await db.NzbNames.Where(n => n.Id == sourceNzbId).Select(n => n.FileName).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(original))
            throw new InvalidOperationException("The original NZB name is unavailable. Recovery cannot determine release scope.");
        var arr = matches[0].Client;
        var target = await arr.ScopeTargetAsync(original, matches.Select(m => m.Target).ToArray(), ct);
        job.Scope = arr.Kind == "Radarr" ? "Movie" : target.SeasonPack ? "SeasonPack" : "Episode";
        await db.SaveChangesAsync(ct);
        var otherTargets = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId != job.DavItemId
            && (x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention")
            && x.ArrHost == arr.Host && x.ArrKind == arr.Kind).Select(x => x.TargetJson).ToListAsync(ct);
        if (otherTargets.Any(json => json is not null && Overlaps(target, JsonSerializer.Deserialize<Target>(json)!)))
            throw new InvalidOperationException("A replacement for this Arr movie or episode is already pending.");

        var excluded = JsonSerializer.Deserialize<List<string>>(job.ExcludedTitlesJson) ?? [];
        if (!string.IsNullOrWhiteSpace(original)) excluded.Add(original);
        if (!string.IsNullOrWhiteSpace(target.SceneName)) excluded.Add(target.SceneName);
        if (excluded.Count == 0) throw new InvalidOperationException("The original release identity is unavailable; recover this file in Arr.");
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
        var releases = await arr.SearchAsync(target, ct);
        var priorGuids = history.Where(h => BelongsTo(h, arr.Kind, target) && Text(h, "eventType") == "grabbed")
            .Select(h => Text(Object(h, "data"), "guid")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var candidate = HealthRecoverySelection.Select(releases.Where(r => !priorGuids.Contains(Text(r, "guid") ?? "")), arr.Kind, target, excluded);
        if (candidate is not { } release)
        {
            await SetState(db, job, "NoMatch", target.SeasonPack
                ? "No eligible replacement season pack covers the full season. Episode-only releases were not considered; original NZB retained."
                : "No new release of the same scope meets the Arr profile and safe replacement requirements. Original NZB retained.", ct);
            return;
        }
        await EnsureCurrentAsync(db, job, ct);
        if (!await arr.StillOwnsFileAsync(target, ct, requireAll: true))
            throw new InvalidOperationException("The Arr library file changed during search. No download was sent.");
        var title = Text(release, "title")!;
        var activeTitles = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId != job.DavItemId
            && (x.State == "Submitting" || x.State == "Monitoring" || x.State == "Attention"))
            .Select(x => x.ReleaseTitle).ToListAsync(ct);
        if (activeTitles.Any(t => HealthRecoverySelection.NormalizeTitle(t) == HealthRecoverySelection.NormalizeTitle(title)))
            throw new InvalidOperationException("This replacement release is already pending.");
        // Re-read history immediately before the durable send boundary.
        history = await arr.HistoryAsync(target, null, ct);
        job.HistoryBaseline = history.Select(h => Number(h, "id")).DefaultIfEmpty().Max();
        job.ArrHost = arr.Host; job.ArrKind = arr.Kind;
        job.TargetJson = JsonSerializer.Serialize(target);
        job.ReleaseTitle = title; job.ReleaseGuid = Text(release, "guid"); job.IndexerId = Number(release, "indexerId");
        job.SubmittedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        excluded.Add(title);
        job.ExcludedTitlesJson = JsonSerializer.Serialize(excluded.Distinct().ToArray());
        await SetState(db, job, "Submitting", "Sending the selected release to Arr. Existing file retained.", ct);
        try { await arr.GrabAsync(release, target, clientId, ct); }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            await SetState(db, job, "Failed", "Arr could not grab the selected release. Existing file retained; search again for another release.", ct);
            return;
        }
        await SetState(db, job, "Monitoring", "Release sent to Arr. Waiting for verified download and library import.", ct);
    }

    internal static bool Overlaps(Target left, Target right) => left.MediaId == right.MediaId
        && (left.EpisodeIds.Length == 0 || left.EpisodeIds.Intersect(right.EpisodeIds).Any());

    internal static bool BelongsTo(JsonElement record, string kind, Target target) => kind == "Radarr"
        ? Number(record, "movieId") == target.MediaId
        : Number(record, "seriesId") == target.MediaId && target.EpisodeIds.Contains(Number(record, "episodeId"));

    internal async Task MonitorAsync(DavDatabaseContext db, HealthRecovery job, CancellationToken ct)
    {
        var arr = Clients().SingleOrDefault(c => c.Host == job.ArrHost && c.Kind == job.ArrKind)
            ?? throw new InvalidOperationException("The original Arr connection is unavailable. Restore it to track this replacement.");
        var target = JsonSerializer.Deserialize<Target>(job.TargetJson!)!;
        var history = await arr.HistoryAsync(target, job.DownloadId, ct);
        if (job.DownloadId is null)
        {
            var ids = history.Where(h => Number(h, "id") > job.HistoryBaseline && BelongsTo(h, arr.Kind, target)
                    && Text(h, "eventType") == "grabbed"
                    && HealthRecoverySelection.NormalizeTitle(Text(h, "sourceTitle")) == HealthRecoverySelection.NormalizeTitle(job.ReleaseTitle)
                    && (Text(Object(h, "data"), "guid") is not { } guid || guid == job.ReleaseGuid))
                .Select(h => Text(h, "downloadId")).OfType<string>().Where(x => x.Length > 0).Distinct().ToArray();
            if (ids.Length > 1) throw new InvalidOperationException("Multiple matching downloads were found. Check Arr manually.");
            if (ids.Length == 0)
            {
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - job.SubmittedAt > TimeSpan.FromMinutes(5).TotalMilliseconds)
                    await SetState(db, job, "Attention", "Arr has not confirmed the grab. Check Arr before taking further action; it will not be resent automatically.", ct);
                return;
            }
            job.DownloadId = ids[0];
            history = await arr.HistoryAsync(target, job.DownloadId, ct);
        }
        var matching = history.Where(h => Text(h, "downloadId") == job.DownloadId && BelongsTo(h, arr.Kind, target)).ToArray();
        if (matching.Any(h => Text(h, "eventType") == "downloadFailed"))
        {
            await SetState(db, job, "Failed", "The replacement download failed. Existing file retained. Search again to try another release.", ct);
            return;
        }
        var imported = matching.Where(h => Text(h, "eventType") == "downloadFolderImported").ToArray();
        var allImported = arr.Kind == "Radarr" ? imported.Length > 0
            : target.EpisodeIds.All(id => imported.Any(h => Number(h, "episodeId") == id));
        if (allImported)
        {
            // The queue writes verification before making SAB completion visible.
            // Do not depend on SAB history surviving Arr's normal history cleanup.
            var verified = await db.HealthRecoveries.AsNoTracking().Where(x => x.DavItemId == job.DavItemId)
                .Select(x => x.VerifiedDownloadId).SingleAsync(ct);
            if (!string.Equals(verified, job.DownloadId, StringComparison.OrdinalIgnoreCase)
                || await arr.StillOwnsFileAsync(target, ct))
            {
                await SetState(db, job, "Attention", "Arr reports an import, but a verified replacement of the original file is not confirmed. Check Arr.", ct);
                return;
            }
            if (job.SourceNzbId is null || job.Scope == "Legacy")
            {
                await SetState(db, job, "Partial", "The earlier file replacement imported, but replacement of the original NZB is not confirmed. Start a scope-matched recovery.", ct);
                return;
            }
            var scan = _scan is not null ? await _scan(ct) : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct);
            var sourceIds = await db.Items.Where(x => x.NzbBlobId == job.SourceNzbId && x.HistoryItemId == null)
                .Select(x => x.Id).ToListAsync(ct);
            if (!scan.IsComplete || scan.Links.Any(link => sourceIds.Contains(link.DavItemId)))
            {
                await SetState(db, job, "Attention", "Arr reports import, but library links still depend on the original NZB or could not be checked. The NZB is not marked replaced.", ct);
                return;
            }
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SetState(db, job, "Replaced", target.SeasonPack
                ? "Replacement season pack verified and all season episodes imported. No library links depend on the original NZB; it is retired from health checking, not marked healthy."
                : "Same-scope replacement verified and imported. No library links depend on the original NZB; it is retired from health checking, not marked healthy.", ct);
            await db.HealthCheckJobs.Where(x => sourceIds.Contains(x.DavItemId) && x.State == "Pending")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, "Cancelled")
                    .SetProperty(x => x.Message, "Original NZB replaced.").SetProperty(x => x.Revision, x => x.Revision + 1), ct);
            // Keep the replacement outcome attached to historical failures even
            // if normal cleanup later removes the old mounted files/NZB metadata.
            await db.HealthCheckResults.Where(x => sourceIds.Contains(x.DavItemId)
                    && x.Result == HealthCheckResult.HealthResult.Unhealthy)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RepairStatus, HealthCheckResult.RepairAction.Replaced), ct);
            await db.Items.Where(x => x.NzbBlobId == job.SourceNzbId && x.HistoryItemId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextHealthCheck, (DateTimeOffset?)null), ct);
            await transaction.CommitAsync(ct);
            return;
        }
        if (Guid.TryParse(job.DownloadId, out var queueId))
        {
            var local = await db.HistoryItems.AsNoTracking().SingleOrDefaultAsync(h => h.Id == queueId, ct);
            if (local?.DownloadStatus == HistoryItem.DownloadStatusOption.Failed)
            {
                await SetState(db, job, "Failed", "The replacement failed nzbdavex verification. Existing file retained; search again for another release.", ct);
                return;
            }
        }
        var queue = await arr.GetQueueAsync(ct);
        var records = queue.Records.Where(r => string.Equals(r.DownloadId, job.DownloadId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var blocked = records.Any(r => r.TrackedDownloadStatus is "warning" or "error");
        var overdue = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - job.SubmittedAt > TimeSpan.FromHours(1).TotalMilliseconds;
        await SetState(db, job, blocked || overdue ? "Attention" : "Monitoring", blocked
            ? "Arr needs attention before importing the replacement. Existing file retained; review its queue."
            : overdue ? "The replacement import is not confirmed yet. Check Arr; no additional download will be sent."
            : arr.Kind == "Sonarr"
                ? $"Waiting for verified replacement and full import coverage: {imported.Select(h => Number(h, "episodeId")).Distinct().Count()} of {target.EpisodeIds.Length} episodes imported. Original NZB retained."
                : "Waiting for verified download and Arr import. Original NZB retained.", ct);
    }

    private static async Task SetState(DavDatabaseContext db, HealthRecovery job, string state, string message, CancellationToken ct)
    {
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
