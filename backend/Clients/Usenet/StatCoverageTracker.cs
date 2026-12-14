namespace NzbWebDAV.Clients.Usenet;

/// <summary>
/// How often each server answers "missing" when it is asked first. A STAT miss
/// costs a round trip plus a fallback walk, so first tries go to the servers
/// that usually have the article. Only first tries are counted: a fallback is
/// asked about articles another server lacked, which would make it look worse
/// than it is. Accounts on the same host share one record.
/// </summary>
/// <remarks>
/// Coverage is also learned per file inside <see cref="BeginFile"/>: a file
/// that only one server still carries is routed to that server within a few
/// batches. Each file adds at most <see cref="FileContributionCap"/> answers
/// per server to the shared rates, so one unusual file cannot reorder the
/// servers for every other file.
/// </remarks>
internal sealed class StatCoverageTracker
{
    internal const int MinimumSamples = 500;
    internal const int FileMinimumSamples = 64;
    internal const int FileContributionCap = 500;
    internal const double FileSkipRate = 0.95;
    internal const double TierMargin = 0.05;
    internal const int ExploreEvery = 20;
    private const double HalveAt = 200_000;
    private static readonly AsyncLocal<FileCoverage?> CurrentFile = new();
    private readonly Counts _shared = new();
    private long _selections;

    /// <summary>Scopes per-file coverage to the current health check.</summary>
    public static IDisposable BeginFile()
    {
        var file = new FileCoverage(CurrentFile.Value);
        CurrentFile.Value = file;
        return file;
    }

    // Full-batch rescues provide an unbiased sample of this file, but must
    // never change another file's first-try order. Ignore gap-only replies.
    internal static void RecordFileBatch(string host, int found, int missing) =>
        CurrentFile.Value?.FullBatches.Add(host, found, missing);

    internal static double? FileBatchMissRate(string host) =>
        CurrentFile.Value?.FullBatches.Rate(host, FileMinimumSamples);

    internal static bool UsingRescueProvider
    {
        get => CurrentFile.Value?.UsingRescueProvider == true;
        set
        {
            if (CurrentFile.Value is { } file) file.UsingRescueProvider = value;
        }
    }

    public void Record(string host, int found, int missing)
    {
        if (found + missing <= 0) return;
        var file = CurrentFile.Value;
        double share = 1;
        if (file is not null)
        {
            file.Counts.Add(host, found, missing);
            share = file.TakeContribution(host, found + missing) / (found + missing);
        }
        if (share > 0) _shared.Add(host, found * share, missing * share, HalveAt);
    }

    /// <summary>This file's rate once it has enough answers, otherwise the shared rate.</summary>
    public double? MissRate(string host) =>
        CurrentFile.Value?.Counts.Rate(host, FileMinimumSamples) ?? _shared.Rate(host, MinimumSamples);

    /// <summary>
    /// The servers that should take first tries: those within
    /// <see cref="TierMargin"/> of the best measured miss rate, plus servers not
    /// measured yet. Every <see cref="ExploreEvery"/>th selection returns all
    /// candidates so servers outside the tier keep being measured.
    /// </summary>
    public IReadOnlyList<T> FirstTryTier<T>(IReadOnlyList<T> candidates, Func<T, string> host)
    {
        if (Interlocked.Increment(ref _selections) % ExploreEvery == 0) return candidates;
        var rates = candidates.Select(candidate => (Candidate: candidate, Rate: MissRate(host(candidate)))).ToList();
        var measured = rates.Where(x => x.Rate is not null).Select(x => x.Rate!.Value).ToList();
        if (measured.Count == 0) return candidates;
        var limit = measured.Min() + TierMargin;
        return rates.Where(x => x.Rate is null || x.Rate <= limit).Select(x => x.Candidate).ToList();
    }

    /// <summary>
    /// The current file has shown this server lacks nearly all of it. Walks skip
    /// it and wait for a server that carries the file; the coordinated recovery
    /// pass still asks it before any article is reported missing.
    /// </summary>
    public bool LacksCurrentFile(string host) =>
        CurrentFile.Value?.Counts.Rate(host, FileMinimumSamples) >= FileSkipRate;

    /// <summary>Fallback order key: measured good servers, then unmeasured ones, then poor ones.</summary>
    public double FallbackRank(string host) => MissRate(host) ?? TierMargin;

    private sealed class Counts
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, (double Found, double Missing)> _hosts =
            new(StringComparer.OrdinalIgnoreCase);

        public void Add(string host, double found, double missing, double halveAt = double.MaxValue)
        {
            lock (_lock)
            {
                var (f, m) = _hosts.GetValueOrDefault(host);
                f += found;
                m += missing;
                // Halving keeps the rate recent: a server whose coverage
                // changes moves tiers within a few hundred thousand answers.
                if (f + m > halveAt) { f /= 2; m /= 2; }
                _hosts[host] = (f, m);
            }
        }

        public double? Rate(string host, int minimumSamples)
        {
            lock (_lock)
            {
                if (!_hosts.TryGetValue(host, out var counts)) return null;
                var total = counts.Found + counts.Missing;
                return total >= minimumSamples ? counts.Missing / total : null;
            }
        }
    }

    private sealed class FileCoverage(FileCoverage? previous) : IDisposable
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, double> _contributed = new(StringComparer.OrdinalIgnoreCase);
        public Counts Counts { get; } = new();
        public Counts FullBatches { get; } = new();
        public volatile bool UsingRescueProvider;

        public double TakeContribution(string host, double answers)
        {
            lock (_lock)
            {
                var used = _contributed.GetValueOrDefault(host);
                var taken = Math.Clamp(FileContributionCap - used, 0, answers);
                _contributed[host] = used + taken;
                return taken;
            }
        }

        public void Dispose() => CurrentFile.Value = previous;
    }
}
