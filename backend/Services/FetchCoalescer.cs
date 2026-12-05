using System.Collections.Concurrent;
using NzbWebDAV.Config;

namespace NzbWebDAV.Services;

/// <summary>
/// Single-flight, short-lived cache for URL fetches. Concurrent callers for
/// the same URL share one fetch; that fetch runs on its own lifetime, so a
/// caller that gives up does not cancel it for the others.
/// </summary>
public class FetchCoalescer<T> where T : class
{
    private readonly ConfigManager _configManager;
    private readonly TimeProvider _timeProvider;

    public FetchCoalescer(ConfigManager configManager) : this(configManager, TimeProvider.System) { }

    internal FetchCoalescer(ConfigManager configManager, TimeProvider timeProvider)
    {
        _configManager = configManager;
        _timeProvider = timeProvider;
    }

    // Individual fetchers apply the configured per-indexer timeout (up to one
    // hour). Keep only a slightly wider last-resort cap here so coalescing does
    // not silently truncate an otherwise valid timeout setting.
    private static readonly TimeSpan HardFetchCap = TimeSpan.FromMinutes(65);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private const int MaxCacheEntries = 512;
    private const long MaxCacheBytes = 64L * 1024 * 1024;

    private readonly ConcurrentDictionary<string, Lazy<Task<T?>>> _inFlight = new();
    private readonly ConcurrentDictionary<string, Entry> _cache = new();
    private readonly CacheSweepGate _sweep = new(SweepInterval);

    public async Task<T?> GetOrFetchAsync(
        string url,
        Func<CancellationToken, Task<T?>> fetch,
        CancellationToken ct)
    {
        if (TryGetCached(url, out var cached)) return cached;

        var lazy = _inFlight.GetOrAdd(url, u => new Lazy<Task<T?>>(() => RunSharedAsync(u, fetch)));
        var sharedTask = lazy.Value;
        // Observe any fault on the shared task so cancelling this waiter never
        // produces an UnobservedTaskException.
        _ = sharedTask.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    // Path-specific admission must happen before this caller becomes the owner
    // of the URL-global shared fetch. A rejected short wait (for example,
    // Preflight's bounded RPM wait) therefore cannot publish a shared null that
    // makes an unrelated playback/proxy caller fail. Existing cached/in-flight
    // work is joined without consuming another admission slot.
    public async Task<T?> GetOrFetchAsync(
        string url,
        Func<CancellationToken, Task<bool>> admit,
        Func<CancellationToken, Task<T?>> fetch,
        CancellationToken ct)
    {
        if (TryGetCached(url, out var cached)) return cached;
        if (_inFlight.TryGetValue(url, out var existing))
            return await existing.Value.WaitAsync(ct).ConfigureAwait(false);
        if (!await admit(ct).ConfigureAwait(false)) return null;
        return await GetOrFetchAsync(url, fetch, ct).ConfigureAwait(false);
    }

    private async Task<T?> RunSharedAsync(string url, Func<CancellationToken, Task<T?>> fetch)
    {
        try
        {
            // Another fetch may have filled the cache between the caller's
            // initial lookup and acquisition of this in-flight entry.
            if (TryGetCached(url, out var cached)) return cached;
            using var cts = new CancellationTokenSource(HardFetchCap);
            var bytes = await fetch(cts.Token).ConfigureAwait(false);
            if (bytes is not null)
            {
                var now = _timeProvider.GetUtcNow();
                var ttl = TimeSpan.FromSeconds(_configManager.GetPreflightTtlSeconds());
                var size = EstimateSize(bytes);
                if (size <= MaxCacheBytes)
                {
                    _cache[url] = new Entry(bytes, now + ttl, now, size);
                    EnforceCapacity(now);
                }
                SweepIfDue();
            }
            return bytes;
        }
        finally
        {
            _inFlight.TryRemove(url, out _);
        }
    }

    private bool TryGetCached(string url, out T? bytes)
    {
        bytes = null;
        if (!_cache.TryGetValue(url, out var e)) return false;
        if (_timeProvider.GetUtcNow() >= e.ExpiresAt)
        {
            _cache.TryRemove(new KeyValuePair<string, Entry>(url, e));
            return false;
        }
        bytes = e.Value;
        return true;
    }

    private void SweepIfDue()
    {
        var now = _timeProvider.GetUtcNow();
        if (!_sweep.TryEnter(now)) return;
        foreach (var kv in _cache)
            if (now >= kv.Value.ExpiresAt) _cache.TryRemove(kv);
    }

    private void EnforceCapacity(DateTimeOffset now)
    {
        if (_cache.Count <= MaxCacheEntries && TotalCachedBytes() <= MaxCacheBytes)
            return;

        foreach (var kv in _cache)
            if (now >= kv.Value.ExpiresAt)
                _cache.TryRemove(kv);

        if (_cache.Count <= MaxCacheEntries && TotalCachedBytes() <= MaxCacheBytes)
            return;

        long totalBytes = TotalCachedBytes();
        foreach (var kv in _cache.OrderBy(x => x.Value.InsertedAt).ToList())
        {
            if (_cache.Count <= MaxCacheEntries && totalBytes <= MaxCacheBytes) break;
            if (_cache.TryRemove(kv))
                totalBytes -= kv.Value.SizeBytes;
        }
    }

    private long TotalCachedBytes()
    {
        long sum = 0;
        foreach (var entry in _cache.Values)
            sum += entry.SizeBytes;
        return sum;
    }

    private static long EstimateSize(T value) => value switch
    {
        byte[] arr => arr.LongLength,
        string str => str.Length * 2L,
        _ => 1024L,
    };

    private readonly record struct Entry(T Value, DateTimeOffset ExpiresAt, DateTimeOffset InsertedAt, long SizeBytes);
}
