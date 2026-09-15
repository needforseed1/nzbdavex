using System.Diagnostics;
using Serilog;
using SharpCompress.Common.Rar;

namespace NzbWebDAV.Services;

// One initiating archive walk owns these counters. Coalesced readers do not
// count the same work again. Shared work may outlive its initiating caller;
// delay the summary until it drains so KDF counts include that work too.
internal sealed class LazyRarResolutionMetrics
{
    private readonly object _gate = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly Guid _archiveId;
    private readonly Guid? _originSessionId = PlaybackDiagnosticContext.Current?.SessionId;
    private readonly Guid? _originRequestId = PlaybackDiagnosticContext.Current?.RequestId;
    private readonly Rar3DerivedKeyCache? _rar3;
    private readonly Rar5DerivedKeyCache? _rar5;
    private readonly Action<Summary> _report;
    private readonly int[] _counts = new int[3];
    private readonly double[] _milliseconds = new double[3];
    private int _activeWork;
    private int _startedParts;
    private int _warmupReuse;
    private string? _outcome;
    private double _callerElapsedMs;
    private bool _reported;

    internal LazyRarResolutionMetrics(Guid archiveId, Rar3DerivedKeyCache? rar3,
        Rar5DerivedKeyCache? rar5, Action<Summary>? report = null)
    {
        _archiveId = archiveId;
        _rar3 = rar3;
        _rar5 = rar5;
        _report = report ?? LogSummary;
    }

    // Acquire inside the coalesced resolution factory, not at each waiter.
    internal IDisposable StartWork()
    {
        lock (_gate)
        {
            if (_outcome is not null) throw new InvalidOperationException("Archive walk already finished.");
            _activeWork++;
            _startedParts++;
        }
        return new Scope(() =>
        {
            lock (_gate)
            {
                _activeWork--;
                ReportIfDrained();
            }
        });
    }

    internal void RecordWarmupReuse()
    {
        lock (_gate) _warmupReuse++;
    }

    // Timings are accumulated operation elapsed times, not CPU measurements.
    // Network timing should begin after acquiring its concurrency gate.
    internal IDisposable CachedPrefix() => BeginStage(0);
    internal IDisposable NetworkHeader() => BeginStage(1);
    // Only call when stored bounds fail containment and need an article probe.
    internal IDisposable BoundsRepair() => BeginStage(2);

    internal void Finish(string outcome)
    {
        lock (_gate)
        {
            if (_outcome is not null) return;
            _outcome = outcome;
            _callerElapsedMs = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            ReportIfDrained();
        }
    }

    private IDisposable BeginStage(int stage)
    {
        var started = Stopwatch.GetTimestamp();
        lock (_gate) _counts[stage]++;
        return new Scope(() =>
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            lock (_gate) _milliseconds[stage] += elapsed;
        });
    }

    private void ReportIfDrained()
    {
        if (_reported || _outcome is null || _activeWork != 0) return;
        _reported = true;
        try
        {
            _report(new Summary(_archiveId, _originSessionId, _originRequestId, _outcome,
                _callerElapsedMs, Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
                _startedParts, _warmupReuse, _counts[0], _milliseconds[0],
                _counts[1], _milliseconds[1], _counts[2], _milliseconds[2],
                _rar3?.DerivationCount ?? 0, _rar5?.DerivationCount ?? 0));
        }
        catch
        {
            // Diagnostics must never fault otherwise valid playback. Do not
            // attempt another log call when the reporting sink itself failed.
        }
        finally
        {
            _rar3?.Dispose();
            _rar5?.Dispose();
        }
    }

    private static void LogSummary(Summary summary) => Log.Information(
        "Lazy RAR resolution walk {@RarResolution}", summary);

    internal sealed record Summary(Guid ArchiveId, Guid? OriginSessionId, Guid? OriginRequestId,
        string CallerOutcome, double CallerElapsedMs, double WorkLifetimeMs,
        int StartedParts, int WarmupReusedParts, int CachedPrefixAttempts, double CachedPrefixMs,
        int NetworkHeaderAttempts, double NetworkHeaderMs, int BoundsRepairAttempts, double BoundsRepairMs,
        int Rar3Derivations, int Rar5Derivations);

    private sealed class Scope(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
