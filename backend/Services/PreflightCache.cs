using System.Collections.Concurrent;
using NzbWebDAV.Config;

namespace NzbWebDAV.Services;

public class PreflightCache
{
    private readonly ConfigManager _configManager;
    private readonly TimeProvider _timeProvider;

    public PreflightCache(ConfigManager configManager) : this(configManager, TimeProvider.System) { }

    internal PreflightCache(ConfigManager configManager, TimeProvider timeProvider)
    {
        _configManager = configManager;
        _timeProvider = timeProvider;
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private readonly CacheSweepGate _sweep = new(SweepInterval);

    public Entry? Get(string nzbUrl)
    {
        if (!_entries.TryGetValue(nzbUrl, out var entry)) return null;
        if (_timeProvider.GetUtcNow() >= entry.ExpiresAt)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(nzbUrl, entry));
            return null;
        }
        return entry;
    }

    public void SetVerified(string nzbUrl, byte[]? nzbBytes, PlaybackFastVerifier.Verdict verdict, string? responderHost)
    {
        var ttl = TimeSpan.FromSeconds(_configManager.GetPreflightTtlSeconds());
        var now = _timeProvider.GetUtcNow();
        _entries[nzbUrl] = new Entry
        {
            NzbBytes = nzbBytes,
            Verdict = verdict,
            ResponderHost = responderHost,
            PreparedAt = now,
            ExpiresAt = now + ttl,
        };
        SweepIfDue();
    }

    public void Invalidate(string nzbUrl) => _entries.TryRemove(nzbUrl, out _);

    private void SweepIfDue()
    {
        var now = _timeProvider.GetUtcNow();
        if (!_sweep.TryEnter(now)) return;
        foreach (var kv in _entries)
        {
            if (now >= kv.Value.ExpiresAt) _entries.TryRemove(kv);
        }
    }

    public class Entry
    {
        public required byte[]? NzbBytes { get; init; }
        public required PlaybackFastVerifier.Verdict Verdict { get; init; }
        public required string? ResponderHost { get; init; }
        public required DateTimeOffset PreparedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }
}
