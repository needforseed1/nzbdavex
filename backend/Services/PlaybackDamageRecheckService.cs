using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Api.Controllers;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// A viewer reaching a missing article is the strongest evidence of damage, so
/// that file is queued for a health check instead of waiting for its schedule.
/// The check itself still decides; playback alone never marks a file damaged.
/// </summary>
public sealed class PlaybackDamageRecheckService(
    PlaybackSessionStats stats,
    ActiveReadRegistry reads,
    HealthRecheckCoordinator coordinator, HealthCheckLinkFilter? linkFilter = null) : BackgroundService
{
    internal static readonly TimeSpan RepeatGrace = TimeSpan.FromHours(1);
    private readonly Channel<Guid> _files = Channel.CreateBounded<Guid>(
        new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _recent = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        stats.ArticleMissing += OnArticleMissing;
        coordinator.ContentChecks.Reported += OnContentMismatch;
        try
        {
            await foreach (var id in _files.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await using var db = new DavDatabaseContext();
                    await QueueAsync(db, id, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception e) when (!e.IsCancellationException())
                {
                    Log.Warning(e, "Could not queue a health check after a playback failure");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            stats.ArticleMissing -= OnArticleMissing;
            coordinator.ContentChecks.Reported -= OnContentMismatch;
        }
    }

    private void OnContentMismatch(Guid id)
    {
        if (coordinator.IsAutomaticEnabled) _files.Writer.TryWrite(id);
    }

    // Runs on the playback path: look up and hand off, nothing more.
    internal void OnArticleMissing(Guid sessionId)
    {
        if (!coordinator.IsAutomaticEnabled) return;
        if (reads.GetDavItemId(sessionId) is not { } id) return;
        var now = DateTimeOffset.UtcNow;
        if (_recent.TryGetValue(id, out var last) && now - last < RepeatGrace) return;
        _recent[id] = now;
        if (_recent.Count > 256)
            foreach (var old in _recent.Where(x => now - x.Value >= RepeatGrace))
                _recent.TryRemove(old.Key, out _);
        _files.Writer.TryWrite(id);
    }

    internal bool TryReadQueued(out Guid id) => _files.Reader.TryRead(out id);

    internal async Task<bool> QueueAsync(DavDatabaseContext db, Guid id, CancellationToken ct)
    {
        if (!coordinator.IsAutomaticEnabled) return false;
        if (linkFilter is not null && (await linkFilter.GetSkippedAsync(ct).ConfigureAwait(false)).Contains(id))
            return false;
        // A known failure is already in Health and on its retry schedule.
        var latest = await HealthCheckQueries.LatestResults(db.HealthCheckResults).AsNoTracking()
            .Where(x => x.DavItemId == id).Select(x => (HealthCheckResult.HealthResult?)x.Result)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (latest == HealthCheckResult.HealthResult.Unhealthy) return false;
        int queued;
        await coordinator.Mutation.WaitAsync(ct).ConfigureAwait(false);
        try { queued = await HealthCheckQueue.QueueAsync(db, [id], ct).ConfigureAwait(false); }
        finally { coordinator.Mutation.Release(); }
        if (queued == 0) return false;
        var path = await db.Items.AsNoTracking().Where(x => x.Id == id).Select(x => x.Path)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        Log.Information("Playback detected an article problem in {Path}. Queued a health check", path);
        return true;
    }
}
