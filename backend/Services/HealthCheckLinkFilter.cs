using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// Released files that no library link uses are Arr leftovers: nothing plays them and they
/// cannot be repaired. Health checks skip them, but only while the latest link scan
/// can be trusted. A wrong mount makes the whole library look unlinked, so any doubt means
/// checking everything.
/// </summary>
public sealed class HealthCheckLinkFilter(ConfigManager config)
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FailureRetryInterval = TimeSpan.FromMinutes(10);
    private static readonly IReadOnlySet<Guid> None = new HashSet<Guid>();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>>? _scan;
    private long _refreshAfter;
    private IReadOnlySet<Guid> _skipped = None;

    internal HealthCheckLinkFilter(ConfigManager config,
        Func<CancellationToken, Task<LibraryLinkScanner.ScanResult>> scan) : this(config) => _scan = scan;

    internal HealthCheckLinkFilter(ConfigManager config, IReadOnlySet<Guid> skipped) : this(config)
    {
        _skipped = skipped;
        _refreshAfter = long.MaxValue;
    }

    public void Invalidate() => Volatile.Write(ref _refreshAfter, 0);

    /// <summary>Latest cached set of unlinked file IDs, without triggering a filesystem scan.</summary>
    public IReadOnlySet<Guid> CachedSkipped => Volatile.Read(ref _skipped);

    /// <summary>File IDs that scheduled checks skip. Files released after the scan are not included.</summary>
    public async Task<IReadOnlySet<Guid>> GetSkippedAsync(CancellationToken ct)
    {
        if (DateTime.UtcNow.Ticks < Volatile.Read(ref _refreshAfter)) return Volatile.Read(ref _skipped);
        await _refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow.Ticks < Volatile.Read(ref _refreshAfter)) return Volatile.Read(ref _skipped);
            try
            {
                Volatile.Write(ref _skipped, await RefreshAsync(ct).ConfigureAwait(false));
                Volatile.Write(ref _refreshAfter, DateTime.UtcNow.Add(RefreshInterval).Ticks);
            }
            catch (Exception e) when (!e.IsCancellationException())
            {
                Log.Warning(e, "Health checks include files with no library link: the link check failed");
                Volatile.Write(ref _skipped, None);
                Volatile.Write(ref _refreshAfter, DateTime.UtcNow.Add(FailureRetryInterval).Ticks);
            }
            return Volatile.Read(ref _skipped);
        }
        finally { _refresh.Release(); }
    }

    private async Task<IReadOnlySet<Guid>> RefreshAsync(CancellationToken ct)
    {
        if (config.GetLibraryDir() is null) return None;
        var scan = _scan is not null
            ? await _scan(ct).ConfigureAwait(false)
            : await LibraryLinkScanner.ScanAsync(config, cancellationToken: ct).ConfigureAwait(false);
        await using var db = new DavDatabaseContext();
        // Exclude files already retired by confirmed replacements so their expected
        // lack of library links does not trip the 50% unlinked distrust guard.
        var released = await HealthCheckService.GetHealthCheckQueueItemsQuery(new DavDatabaseClient(db))
            .Where(x => x.HistoryItemId == null)
            .Select(x => new { x.Id, x.Path }).ToListAsync(ct).ConfigureAwait(false);
        var releasedIds = released.Select(x => x.Id).ToList();
        var videoIds = released.Where(x => FilenameUtil.IsVideoFile(x.Path)).Select(x => x.Id).ToList();
        var (skipped, reason) = Evaluate(scan, releasedIds, videoIds.Count > 0 ? videoIds : null);
        if (reason is null)
            Log.Information("Health checks skip {Unlinked} of {Released} released files with no library link",
                skipped.Count, releasedIds.Count);
        else
            Log.Information("Health checks include files with no library link: {Reason}", reason);
        return skipped;
    }

    /// <summary>
    /// Why a scan cannot show that a file has no library link, or null when it can.
    /// A folder that was not mounted at scan time looks exactly like unlinked media.
    /// </summary>
    internal static string? Distrust(LibraryLinkScanner.ScanResult scan)
    {
        if (!scan.IsComplete)
            return $"the library link scan failed ({scan.ErrorMessage})";
        if (scan.Unrecognized is { Count: > 0 } unrecognized)
            return $"{unrecognized.Count} library links point into nzbdavex but match no file";
        if (scan.Folders?.FirstOrDefault(folder => folder.Links == 0) is { } empty)
            return $"library folder {empty.Folder} has no links";
        return null;
    }

    internal static (IReadOnlySet<Guid> Skipped, string? Reason) Evaluate(
        LibraryLinkScanner.ScanResult scan, IReadOnlyCollection<Guid> released,
        IReadOnlyCollection<Guid>? trustBasis = null)
    {
        if (Distrust(scan) is { } reason) return (None, reason);
        var linked = scan.UniqueDavItemIds.ToHashSet();
        var basis = trustBasis ?? released;
        var basisUnlinked = basis.Count(id => !linked.Contains(id));
        if (basisUnlinked * 2 > basis.Count)
            return (None, $"{basisUnlinked} of {basis.Count} released files have no library link");
        var unlinked = released.Where(id => !linked.Contains(id)).ToHashSet();
        return (unlinked, null);
    }
}
