using System.Collections.Concurrent;
using System.Numerics;
using Serilog;

namespace NzbWebDAV.Clients.Usenet;

public readonly record struct StatTrustSnapshot(
    string Host,
    bool Untrusted,
    double LieRate,
    int CorrelatedSamples,
    int WindowLies,
    long TotalLies,
    long? UntrustedSinceMs);

/// <summary>
/// Tracks per-host discrepancies between NNTP STAT (223 "article exists") and
/// subsequent BODY/ARTICLE fetches (430/423 "article not found"). Hosts whose
/// rolling STAT-vs-BODY lie rate exceeds the threshold are marked untrusted for
/// STAT-only verification until an exponential cooldown and half-open probe
/// confirm recovery.
/// </summary>
public sealed class StatTrustTracker
{
    public const int SlotCount = 8192;
    private const int SlotMask = SlotCount - 1;
    public const int WindowSize = 64;
    public const int MinSamplesToTrip = 12;
    public const double TripLieRate = 0.25;
    public const double RecoverLieRate = 0.10;
    public const int HalfOpenProbeSamples = 6;
    public static readonly TimeSpan CorrelationWindow = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan InitialCooldown = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxCooldown = TimeSpan.FromHours(6);

    private readonly Func<long> _clockMs;
    private readonly long _correlationWindowMs;
    private readonly long _initialCooldownMs;
    private readonly long _maxCooldownMs;
    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);

    public StatTrustTracker(
        Func<long>? clockMs = null,
        TimeSpan? correlationWindow = null,
        TimeSpan? initialCooldown = null,
        TimeSpan? maxCooldown = null)
    {
        _clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _correlationWindowMs = (long)(correlationWindow ?? CorrelationWindow).TotalMilliseconds;
        _initialCooldownMs = (long)(initialCooldown ?? InitialCooldown).TotalMilliseconds;
        _maxCooldownMs = (long)(maxCooldown ?? MaxCooldown).TotalMilliseconds;
    }

    public void RecordStatFound(string? host, string? segmentId)
    {
        var key = NormalizeHost(host);
        if (key is null || string.IsNullOrEmpty(segmentId)) return;

        var state = _hosts.GetOrAdd(key, static _ => new HostState());
        var hash = ComputeHash(segmentId);
        var now = _clockMs();
        lock (state.Sync)
        {
            state.Slots[(int)(hash & SlotMask)] = new StatSlot(hash, now);
        }
    }

    public void RecordStatFoundBatch(string? host, IReadOnlyList<string> segmentIds)
    {
        var key = NormalizeHost(host);
        if (key is null || segmentIds.Count == 0) return;

        var state = _hosts.GetOrAdd(key, static _ => new HostState());
        var now = _clockMs();
        lock (state.Sync)
        {
            for (var i = 0; i < segmentIds.Count; i++)
            {
                var segmentId = segmentIds[i];
                if (string.IsNullOrEmpty(segmentId)) continue;
                var hash = ComputeHash(segmentId);
                state.Slots[(int)(hash & SlotMask)] = new StatSlot(hash, now);
            }
        }
    }

    public void RecordBodyOutcome(string? host, string? segmentId, bool found)
    {
        var key = NormalizeHost(host);
        if (key is null || string.IsNullOrEmpty(segmentId)) return;
        if (!_hosts.TryGetValue(key, out var state)) return;

        var hash = ComputeHash(segmentId);
        var slotIndex = (int)(hash & SlotMask);
        var now = _clockMs();

        lock (state.Sync)
        {
            var slot = state.Slots[slotIndex];
            if (slot.Hash != hash) return;

            // Consume the slot on first BODY/ARTICLE observation so retries or
            // seek loops cannot count one missing segment multiple times.
            state.Slots[slotIndex] = default;

            if (now - slot.SeenAtMs > _correlationWindowMs || now < slot.SeenAtMs)
                return;

            var isLie = !found;
            var bitPos = state.Cursor & (WindowSize - 1);
            var mask = 1UL << bitPos;
            if (isLie)
            {
                state.LieBits |= mask;
                state.TotalLies++;
            }
            else
            {
                state.LieBits &= ~mask;
            }

            state.Cursor++;
            if (state.WindowCount < WindowSize) state.WindowCount++;

            if (state.Phase == TrustPhase.HalfOpen)
            {
                state.HalfOpenSamples++;
                if (isLie) state.HalfOpenLies++;

                if (state.HalfOpenSamples >= HalfOpenProbeSamples)
                {
                    var probeRate = (double)state.HalfOpenLies / state.HalfOpenSamples;
                    if (probeRate < RecoverLieRate)
                    {
                        var probeLies = state.HalfOpenLies;
                        var probeSamples = state.HalfOpenSamples;
                        state.Phase = TrustPhase.Trusted;
                        state.UntrustedSinceMs = null;
                        state.CooldownUntilMs = 0;
                        state.CurrentCooldownMs = _initialCooldownMs;
                        state.HalfOpenSamples = 0;
                        state.HalfOpenLies = 0;
                        Log.Information(
                            "Provider {Host} restored STAT trust after half-open probe ({Lies}/{Samples} lies).",
                            key, probeLies, probeSamples);
                    }
                    else
                    {
                        state.CurrentCooldownMs = Math.Min(_maxCooldownMs, Math.Max(_initialCooldownMs, state.CurrentCooldownMs * 2));
                        state.Phase = TrustPhase.Untrusted;
                        state.UntrustedSinceMs ??= now;
                        state.CooldownUntilMs = now + state.CurrentCooldownMs;
                        state.HalfOpenSamples = 0;
                        state.HalfOpenLies = 0;
                        Log.Warning(
                            "Provider {Host} failed STAT half-open recovery probe ({Rate:P0} lies); extending cooldown to {Minutes:0}m.",
                            key, probeRate, state.CurrentCooldownMs / 60_000d);
                    }
                }
                return;
            }

            var windowLies = BitOperations.PopCount(state.LieBits);
            var lieRate = (double)windowLies / state.WindowCount;
            if (state.Phase == TrustPhase.Trusted &&
                state.WindowCount >= MinSamplesToTrip &&
                lieRate >= TripLieRate)
            {
                state.Phase = TrustPhase.Untrusted;
                state.UntrustedSinceMs = now;
                state.CurrentCooldownMs = _initialCooldownMs;
                state.CooldownUntilMs = now + state.CurrentCooldownMs;
                Log.Warning(
                    "Provider {Host} marked STAT-untrusted: {Lies}/{Samples} ({Rate:P0}) recent STAT=223 articles returned 430 on BODY/ARTICLE.",
                    key, windowLies, state.WindowCount, lieRate);
            }
        }
    }

    public bool IsStatUntrusted(string? host)
    {
        var key = NormalizeHost(host);
        if (key is null || !_hosts.TryGetValue(key, out var state)) return false;

        var now = _clockMs();
        lock (state.Sync)
        {
            if (state.Phase != TrustPhase.Untrusted) return false;
            if (now >= state.CooldownUntilMs)
            {
                state.Phase = TrustPhase.HalfOpen;
                state.HalfOpenSamples = 0;
                state.HalfOpenLies = 0;
                Log.Information("Provider {Host} STAT cooldown expired; entering half-open verification.", key);
                return false;
            }
            return true;
        }
    }

    public bool TryGetHostStatus(string? host, out StatTrustSnapshot snapshot)
    {
        snapshot = default;
        var key = NormalizeHost(host);
        if (key is null || !_hosts.TryGetValue(key, out var state)) return false;

        var now = _clockMs();
        lock (state.Sync)
        {
            var untrusted = state.Phase == TrustPhase.Untrusted && now < state.CooldownUntilMs;
            var windowLies = BitOperations.PopCount(state.LieBits);
            var rate = state.WindowCount > 0 ? (double)windowLies / state.WindowCount : 0d;
            snapshot = new StatTrustSnapshot(
                Host: key,
                Untrusted: untrusted,
                LieRate: rate,
                CorrelatedSamples: state.WindowCount,
                WindowLies: windowLies,
                TotalLies: state.TotalLies,
                UntrustedSinceMs: untrusted ? state.UntrustedSinceMs : null);
            return true;
        }
    }

    public IReadOnlyDictionary<string, StatTrustSnapshot> GetSnapshot()
    {
        var result = new Dictionary<string, StatTrustSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _hosts.Keys)
        {
            if (TryGetHostStatus(key, out var snap))
                result[key] = snap;
        }
        return result;
    }

    public void ResetHost(string? host)
    {
        var key = NormalizeHost(host);
        if (key is not null)
            _hosts.TryRemove(key, out _);
    }

    public void ResetAll() => _hosts.Clear();

    internal static string? NormalizeHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        return host.Trim().ToLowerInvariant();
    }

    private static ulong ComputeHash(string segmentId)
    {
        // 64-bit FNV-1a over UTF-16 chars; non-zero sentinel so 0 means empty slot.
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        foreach (var ch in segmentId)
        {
            hash ^= ch;
            hash *= prime;
        }
        return hash == 0 ? 1UL : hash;
    }

    private enum TrustPhase
    {
        Trusted,
        Untrusted,
        HalfOpen,
    }

    private readonly record struct StatSlot(ulong Hash, long SeenAtMs);

    private sealed class HostState
    {
        public readonly object Sync = new();
        public readonly StatSlot[] Slots = new StatSlot[SlotCount];
        public ulong LieBits;
        public int Cursor;
        public int WindowCount;
        public long TotalLies;
        public TrustPhase Phase = TrustPhase.Trusted;
        public long? UntrustedSinceMs;
        public long CooldownUntilMs;
        public long CurrentCooldownMs;
        public int HalfOpenSamples;
        public int HalfOpenLies;
    }
}
