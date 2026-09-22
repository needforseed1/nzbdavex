using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using Serilog;

namespace NzbWebDAV.Services.Metrics;

/// <summary>
/// Buffered, asynchronous writer for the metrics database. Producers call the
/// Record* methods from any thread; short queue locks bound memory usage while
/// database writes run outside those locks in a background loop.
///
/// Flush triggers: every 5 s OR when any queue exceeds 1000 entries. All
/// inserts for one tick happen inside a single transaction so we pay one fsync
/// (relaxed by synchronous=NORMAL anyway) for the whole batch.
///
/// Drop policy: if a queue grows past MaxQueueLength (10 000) new entries are
/// dropped to protect the process. Drops are counted on the public Stats so
/// the dashboard can surface metric-system health.
/// </summary>
public class MetricsWriter : BackgroundService
{
    private readonly Func<MetricsDbContext> _createContext;

    public MetricsWriter() : this(() => new MetricsDbContext()) { }

    internal MetricsWriter(Func<MetricsDbContext> createContext) => _createContext = createContext;

    private const int FlushThreshold = 1000;
    private const int MaxQueueLength = 10_000;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(5);

    private readonly MetricQueue<SegmentFetch> _fetches = new();
    private readonly MetricQueue<MetricEvent> _events = new();
    private readonly MetricQueue<ReadSession> _sessions = new();
    private readonly MetricQueue<FailoverMiss> _failoverMisses = new();
    private Batch? _pending;
    private long _lastFlushLagMs;
    private readonly object _shutdownLock = new();
    private Task? _shutdownDrain;

    public MetricsStats Stats => new(
        QueuedFetches: _fetches.Count,
        QueuedEvents: _events.Count,
        QueuedSessions: _sessions.Count,
        QueuedFailoverMisses: _failoverMisses.Count,
        DroppedFetches: _fetches.Dropped,
        DroppedEvents: _events.Dropped,
        DroppedSessions: _sessions.Dropped,
        DroppedFailoverMisses: _failoverMisses.Dropped,
        LastFlushLagMs: Interlocked.Read(ref _lastFlushLagMs)
    );

    public void RecordFetch(SegmentFetch f) => _fetches.Enqueue(f);
    public void RecordEvent(MetricEvent e) => _events.Enqueue(e);
    public void RecordSession(ReadSession s) => _sessions.Enqueue(s);
    public void RecordFailoverMiss(FailoverMiss m) => _failoverMisses.Enqueue(m);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WaitForFlushAsync(stoppingToken).ConfigureAwait(false);
                await FlushAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "MetricsWriter flush failed");
                // A retained batch over the threshold must not cause a tight
                // retry loop while SQLite is unavailable.
                try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }

        await DrainAsync().ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // Startup can be cancelled before the background worker ever runs its
        // drain. Once it has stopped, shutdown still owns the queued records.
        // If the stop deadline expired with a flush in flight, let that worker
        // finish its own drain instead of starting a concurrent database write.
        if (ExecuteTask is { IsCompleted: false }) return;
        Task drain;
        lock (_shutdownLock)
        {
            if (_shutdownDrain is null && !cancellationToken.IsCancellationRequested)
                _shutdownDrain = Task.Run(DrainAsync);
            drain = _shutdownDrain ?? Task.CompletedTask;
        }
        try
        {
            // SQLite may do synchronous work before yielding. Run the fallback
            // separately so the host's stop deadline still bounds this await.
            await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // As with the worker drain, finish the write in the background.
        }
    }

    private async Task DrainAsync()
    {
        // Best-effort drain on shutdown so we don't lose the trailing batch.
        try
        {
            while (_fetches.Count + _events.Count + _sessions.Count + _failoverMisses.Count > 0)
                await FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) { Log.Debug(ex, "MetricsWriter final flush failed"); }
    }

    private async Task WaitForFlushAsync(CancellationToken stoppingToken)
    {
        var deadline = DateTime.UtcNow + FlushInterval;
        while (DateTime.UtcNow < deadline)
        {
            if (_fetches.Count >= FlushThreshold ||
                _events.Count >= FlushThreshold ||
                _sessions.Count >= FlushThreshold ||
                _failoverMisses.Count >= FlushThreshold)
                return;
            await Task.Delay(100, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task FlushAsync()
    {
        var batch = _pending ??= new Batch(_fetches.Snapshot(), _events.Snapshot(),
            _sessions.Snapshot(), _failoverMisses.Snapshot());
        if (batch.Fetches.Count + batch.Events.Count + batch.Sessions.Count + batch.FailoverMisses.Count == 0)
        {
            _pending = null;
            return;
        }

        try
        {
            var started = DateTime.UtcNow;
            await using var db = _createContext();
            await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);

            if (batch.Retrying)
            {
                // Commit may have succeeded before an error was reported. The
                // retained entities keep their generated IDs, making retry
                // safe for both rolled-back and already-committed batches.
                await AddMissingAsync(db.SegmentFetches, batch.Fetches, row => row.Id).ConfigureAwait(false);
                await AddMissingAsync(db.MetricEvents, batch.Events, row => row.Id).ConfigureAwait(false);
                await AddMissingAsync(db.ReadSessions, batch.Sessions, row => row.Id).ConfigureAwait(false);
                await AddMissingAsync(db.FailoverMisses, batch.FailoverMisses, row => row.Id).ConfigureAwait(false);
            }
            else
            {
                db.SegmentFetches.AddRange(batch.Fetches);
                db.MetricEvents.AddRange(batch.Events);
                db.ReadSessions.AddRange(batch.Sessions);
                db.FailoverMisses.AddRange(batch.FailoverMisses);
            }

            await db.SaveChangesAsync().ConfigureAwait(false);
            await tx.CommitAsync().ConfigureAwait(false);

            _fetches.Acknowledge(batch.Fetches.Count);
            _events.Acknowledge(batch.Events.Count);
            _sessions.Acknowledge(batch.Sessions.Count);
            _failoverMisses.Acknowledge(batch.FailoverMisses.Count);
            _pending = null;
            Interlocked.Exchange(ref _lastFlushLagMs, (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch
        {
            batch.Retrying = true;
            throw;
        }
    }

    private static async Task AddMissingAsync<T, TKey>(DbSet<T> set, List<T> rows,
        Expression<Func<T, TKey>> keySelector) where T : class where TKey : notnull
    {
        if (rows.Count == 0) return;
        var getKey = keySelector.Compile();
        var keys = rows.Select(getKey).ToArray();
        var existing = (await set.Select(keySelector).Where(key => keys.Contains(key))
            .ToArrayAsync().ConfigureAwait(false)).ToHashSet();
        set.AddRange(rows.Where(row => !existing.Contains(getKey(row))));
    }

    private sealed record Batch(List<SegmentFetch> Fetches, List<MetricEvent> Events,
        List<ReadSession> Sessions, List<FailoverMiss> FailoverMisses)
    {
        public bool Retrying { get; set; }
    }

    private sealed class MetricQueue<T>
    {
        private readonly Queue<T> _items = new();
        private long _dropped;
        public int Count { get { lock (_items) return _items.Count; } }
        public long Dropped => Interlocked.Read(ref _dropped);

        public void Enqueue(T item)
        {
            lock (_items)
            {
                if (_items.Count >= MaxQueueLength) Interlocked.Increment(ref _dropped);
                else _items.Enqueue(item);
            }
        }

        public List<T> Snapshot()
        {
            // Rows remain in the bounded queue until the transaction commits.
            // New records can be appended while this snapshot is being saved.
            lock (_items) return _items.Take(FlushThreshold * 2).ToList();
        }

        public void Acknowledge(int count)
        {
            lock (_items)
                for (var i = 0; i < count; i++) _items.Dequeue();
        }
    }

    public record MetricsStats(
        int QueuedFetches,
        int QueuedEvents,
        int QueuedSessions,
        int QueuedFailoverMisses,
        long DroppedFetches,
        long DroppedEvents,
        long DroppedSessions,
        long DroppedFailoverMisses,
        long LastFlushLagMs
    );
}
