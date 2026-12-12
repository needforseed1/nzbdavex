using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Services;

// Encrypted playback needs every continuation header before it can open.
// Overlap prefix reads with layout validation and any remaining health wait.
// Keep bytes out of the persistent map. The normal resolver checks hashes,
// split flags, encryption and bounds.
internal sealed class DeferredRarPrefixWarmup : IDisposable
{
    private const int MaxPrefixes = 512;
    private static readonly MemoryCache Cache = new(new MemoryCacheOptions { SizeLimit = 2 * MaxPrefixes });
    private readonly ConcurrentDictionary<string, byte[]> _ready = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop;
    private readonly Guid _jobId;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly int _requested;
    private int _sealed;
    internal Task Completion { get; }

    internal static DeferredRarPrefixWarmup? TryStart(
        IEnumerable<string> segments, Task? health, INntpClient client,
        int connections, CancellationToken ct, Guid jobId)
    {
        var probe = client is ArticleCachingNntpClient caching ? caching.FirstSegmentProbeClient : client;
        return TryStart(segments, health, (id, token) => LazyRarResolver.FetchHeaderPrefixAsync(probe, id, token),
            connections, ct, jobId);
    }

    internal static DeferredRarPrefixWarmup? TryStart(
        IEnumerable<string> segments, Task? health, Func<string, CancellationToken, Task<byte[]?>> fetch,
        int connections, CancellationToken ct, Guid jobId)
    {
        if (HealthFailed(health) || ct.IsCancellationRequested || connections < 2)
            return null;

        var ids = segments.Distinct(StringComparer.Ordinal).Take(MaxPrefixes).ToArray();
        if (ids.Length == 0) return null;
        return new DeferredRarPrefixWarmup(ids, health, fetch, Math.Min(8, connections / 2), ct, jobId);
    }

    // A successful check can finish before the layout is ready. The queue
    // closes this window once both are ready, or on any fallback or error.
    private static bool HealthFailed(Task? health) => health is { IsFaulted: true } or { IsCanceled: true };

    private DeferredRarPrefixWarmup(string[] ids, Task? health,
        Func<string, CancellationToken, Task<byte[]?>> fetch, int concurrency, CancellationToken ct, Guid jobId)
    {
        _jobId = jobId;
        _requested = ids.Length;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct, SigtermUtil.GetCancellationToken());
        Completion = Task.Run(async () =>
        {
            try
            {
                using var low = CancellationTokenContext.SetContext(_stop.Token,
                    new DownloadPriorityContext { Priority = SemaphorePriority.Low });
                var index = -1;
                async Task Worker()
                {
                    while (!HealthFailed(health) && !_stop.IsCancellationRequested)
                    {
                        var i = Interlocked.Increment(ref index);
                        if (i >= ids.Length) return;
                        try
                        {
                            var bytes = await fetch(ids[i], _stop.Token).ConfigureAwait(false);
                            if (bytes is { Length: > 0 and <= CachedRarHeaderParser.MaximumPrefixLength })
                                _ready.TryAdd(ids[i], bytes);
                        }
                        catch (Exception)
                        {
                            // Retire this slot on failure. Playback retains its normal retry path.
                            return;
                        }
                    }
                }
                await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Worker())).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Debug("rar-prefix-warmup nzo={JobId} error={ErrorType}", jobId, e.GetType().Name);
            }
        });
    }

    internal IReadOnlyDictionary<string, byte[]> TakeCompleted()
    {
        Dispose();
        var snapshot = new Dictionary<string, byte[]>(_ready, StringComparer.Ordinal);
        Log.Information("rar-prefix-warmup nzo={JobId} fetched={Fetched} requested={Requested} windowMs={WindowMs}",
            _jobId, snapshot.Count, _requested, (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
        return snapshot;
    }

    internal static void Publish(Guid archiveId, IReadOnlyDictionary<string, byte[]> prefixes)
    {
        if (prefixes.Count > 0)
            Cache.Set(archiveId, prefixes, new MemoryCacheEntryOptions
            {
                Size = prefixes.Count, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2)
            });
    }

    internal static byte[]? Find(Guid archiveId, string segment) =>
        Cache.TryGetValue(archiveId, out IReadOnlyDictionary<string, byte[]>? prefixes)
            ? prefixes?.GetValueOrDefault(segment) : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _sealed, 1) == 0) _ = StopAsync();
    }

    private async Task StopAsync()
    {
        try { await _stop.CancelAsync().ConfigureAwait(false); }
        catch (Exception e) { Log.Debug("rar-prefix-warmup cancellation failed type={ErrorType}", e.GetType().Name); }
        await Completion.ConfigureAwait(false);
        _stop.Dispose();
    }
}
