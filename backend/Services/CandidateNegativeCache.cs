using System.Collections.Concurrent;
using NzbWebDAV.Config;

namespace NzbWebDAV.Services;

public class CandidateNegativeCache
{
    private readonly ConfigManager _configManager;
    private readonly TimeProvider _timeProvider;
    private readonly CacheSweepGate _sweep = new(TimeSpan.FromMinutes(1));
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedAt = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _brokenHistoryAt = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _brokenFileNameAt =
        new(StringComparer.OrdinalIgnoreCase);

    public CandidateNegativeCache(ConfigManager configManager) : this(configManager, TimeProvider.System) { }

    internal CandidateNegativeCache(ConfigManager configManager, TimeProvider timeProvider)
    {
        _configManager = configManager;
        _timeProvider = timeProvider;
    }

    public bool IsFailed(string nzbUrl)
    {
        if (!_failedAt.TryGetValue(nzbUrl, out var failedAt)) return false;
        var ttl = _configManager.GetPlayCandidateNegativeCacheTtl();
        if (_timeProvider.GetUtcNow() - failedAt < ttl) return true;
        _failedAt.TryRemove(new KeyValuePair<string, DateTimeOffset>(nzbUrl, failedAt));
        return false;
    }

    public void MarkFailed(string nzbUrl)
    {
        _failedAt[nzbUrl] = _timeProvider.GetUtcNow();
        SweepIfDue();
    }

    public bool IsHistoryItemBroken(Guid historyItemId)
    {
        if (!_brokenHistoryAt.TryGetValue(historyItemId, out var brokenAt)) return false;
        var ttl = _configManager.GetPlayCandidateNegativeCacheTtl();
        if (_timeProvider.GetUtcNow() - brokenAt < ttl) return true;
        _brokenHistoryAt.TryRemove(new KeyValuePair<Guid, DateTimeOffset>(historyItemId, brokenAt));
        return false;
    }

    public void MarkHistoryItemBroken(Guid historyItemId)
    {
        _brokenHistoryAt[historyItemId] = _timeProvider.GetUtcNow();
        SweepIfDue();
    }

    public bool IsFileNameBroken(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (!_brokenFileNameAt.TryGetValue(fileName, out var brokenAt)) return false;
        var ttl = _configManager.GetPlayCandidateNegativeCacheTtl();
        if (_timeProvider.GetUtcNow() - brokenAt < ttl) return true;
        _brokenFileNameAt.TryRemove(new KeyValuePair<string, DateTimeOffset>(fileName, brokenAt));
        return false;
    }

    public void MarkFileNameBroken(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return;
        _brokenFileNameAt[fileName] = _timeProvider.GetUtcNow();
        SweepIfDue();
    }

    public IReadOnlyCollection<Guid> SnapshotBrokenHistoryItems()
    {
        var ttl = _configManager.GetPlayCandidateNegativeCacheTtl();
        var cutoff = _timeProvider.GetUtcNow() - ttl;
        return _brokenHistoryAt
            .Where(kv => kv.Value > cutoff)
            .Select(kv => kv.Key)
            .ToList();
    }

    private void SweepIfDue()
    {
        var now = _timeProvider.GetUtcNow();
        if (!_sweep.TryEnter(now)) return;
        var ttl = _configManager.GetPlayCandidateNegativeCacheTtl();
        var cutoff = now - ttl;
        foreach (var kv in _failedAt)
            if (kv.Value <= cutoff) _failedAt.TryRemove(kv);
        foreach (var kv in _brokenHistoryAt)
            if (kv.Value <= cutoff) _brokenHistoryAt.TryRemove(kv);
        foreach (var kv in _brokenFileNameAt)
            if (kv.Value <= cutoff) _brokenFileNameAt.TryRemove(kv);
    }
}
