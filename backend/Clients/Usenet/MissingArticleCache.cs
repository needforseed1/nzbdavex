using System.Collections.Concurrent;

namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// Remembers, briefly, articles that every playback provider reported missing.
/// A player retrying a seek next to a hole asks for the same article again and
/// again; each ask would otherwise walk every provider. Entries expire so a
/// late-propagating article is picked up on a later request.
/// </summary>
internal sealed class MissingArticleCache(TimeSpan lifetime, int capacity, Func<long>? clock = null)
{
    private readonly ConcurrentDictionary<string, long> _expiresAtMs = new(StringComparer.Ordinal);
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly long _lifetimeMs = (long)lifetime.TotalMilliseconds;

    public bool Contains(string segmentId)
    {
        if (!_expiresAtMs.TryGetValue(segmentId, out var expiresAt)) return false;
        if (_clock() < expiresAt) return true;
        _expiresAtMs.TryRemove(new KeyValuePair<string, long>(segmentId, expiresAt));
        return false;
    }

    public void Add(string segmentId)
    {
        var now = _clock();
        if (_expiresAtMs.Count >= capacity)
        {
            foreach (var entry in _expiresAtMs)
                if (entry.Value <= now) _expiresAtMs.TryRemove(entry);
            // Still full of live entries: forget them rather than grow. Losing
            // a cached miss only costs one more provider round trip.
            if (_expiresAtMs.Count >= capacity) _expiresAtMs.Clear();
        }
        _expiresAtMs[segmentId] = now + _lifetimeMs;
    }
}
