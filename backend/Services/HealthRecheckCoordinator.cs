using NzbWebDAV.Config;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Services;

public sealed class HealthRecheckCoordinator(
    ConfigManager config, ActiveReadRegistry reads, QueueManager queue, BenchmarkGate benchmark)
{
    // Serialize only database decisions, never network work. API cancellation
    // and completion cannot overwrite one another within this application.
    public SemaphoreSlim Mutation { get; } = new(1, 1);
    internal PlaybackContentChecks ContentChecks { get; } = new();
    internal BackgroundHealthBudget ConnectionBudget { get; } = new(() => HealthCheckOptions.Read(config).Connections);
    private readonly object _sync = new();
    private Guid? _activeRun;
    private CancellationTokenSource? _activeCancellation;
    private (int Checked, int Total)? _progress;

    public void ReportProgress(Guid runId, int checkedArticles, int total)
    {
        lock (_sync)
            if (_activeRun == runId)
                _progress = (Math.Min(total, Math.Max(_progress?.Checked ?? 0, checkedArticles)), total);
    }

    public (int Checked, int Total)? Progress(Guid runId)
    {
        lock (_sync) return _activeRun == runId ? _progress : null;
    }

    public Guid? ActiveRun { get { lock (_sync) return _activeRun; } }

    public void Start(Guid runId, CancellationTokenSource cancellation)
    {
        lock (_sync) { _activeRun = runId; _activeCancellation = cancellation; _progress = null; }
    }

    public void Finish()
    {
        lock (_sync) { _activeRun = null; _activeCancellation = null; _progress = null; }
    }

    public void Cancel(Guid runId)
    {
        lock (_sync)
            if (_activeRun == runId) _activeCancellation?.Cancel();
    }

    public void RequestPause()
    {
        lock (_sync)
        {
            try { _activeCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public bool IsAutomaticEnabled => HealthCheckOptions.Read(config).Enabled;

    public string? PauseReason(bool manual, bool overrideWindow, HealthCheckOptions? options = null)
    {
        options ??= HealthCheckOptions.Read(config);
        if (!manual && !options.Enabled) return "Automatic checks disabled";
        if (!overrideWindow && !options.Allows(DateTimeOffset.UtcNow)) return "Waiting for schedule";
        if (benchmark.IsPaused) return "Paused for connection benchmark";
        if (reads.Snapshot().Count > 0 || queue.GetInProgressQueueItem().queueItem is not null)
            return "Paused for activity";
        return null;
    }
}
