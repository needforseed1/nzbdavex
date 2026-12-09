using System.Collections.Concurrent;
using System.Diagnostics;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Extensions;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Queue;

public class QueueManager : IDisposable
{
    private InProgressQueueItem? _inProgressQueueItem;

    private readonly ConcurrentDictionary<Guid, int> _retryAttempts = new();
    private readonly ConcurrentDictionary<Guid, int> _unverifiableAttempts = new();
    private readonly ItemSettlementSignal _itemSettlement = new();

    private readonly UsenetStreamingClient _usenetClient;
    private readonly CancellationTokenSource? _cancellationTokenSource;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly ConfigManager _configManager;
    private readonly WebsocketManager _websocketManager;
    private readonly ProviderUsageTracker _providerUsageTracker;
    private readonly WatchdogLog _watchdogLog;
    private readonly QueueItemSourceTracker _sourceTracker;
    private readonly BenchmarkGate _benchmarkGate;

    private readonly SleepingQueueSignal _sleepingQueueSignal = new();
    private readonly object _queuePrewarmLock = new();
    private Task _queuePrewarmTask = Task.CompletedTask;
    private CancellationTokenSource? _queuePrewarmCts;

    public QueueManager(
        UsenetStreamingClient usenetClient,
        ConfigManager configManager,
        WebsocketManager websocketManager,
        ProviderUsageTracker providerUsageTracker,
        WatchdogLog watchdogLog,
        QueueItemSourceTracker sourceTracker,
        BenchmarkGate benchmarkGate
    )
    {
        _usenetClient = usenetClient;
        _configManager = configManager;
        _websocketManager = websocketManager;
        _providerUsageTracker = providerUsageTracker;
        _watchdogLog = watchdogLog;
        _sourceTracker = sourceTracker;
        _benchmarkGate = benchmarkGate;
        _cancellationTokenSource = CancellationTokenSource
            .CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
        _ = ProcessQueueAsync(_cancellationTokenSource.Token);
    }

    public (QueueItem? queueItem, int? progress) GetInProgressQueueItem()
    {
        return (_inProgressQueueItem?.QueueItem, _inProgressQueueItem?.ProgressPercentage);
    }

    public int? GetInProgressQueueHealthProgress() =>
        _inProgressQueueItem?.HealthProgressPercentage;

    internal QueueActivitySnapshot? GetActivitySnapshot(Guid queueItemId)
    {
        var current = _inProgressQueueItem;
        if (current?.QueueItem.Id != queueItemId) return null;

        return new QueueActivitySnapshot(
            current.ProgressPercentage,
            current.HealthProgressPercentage,
            Interlocked.Read(ref current.ActivityVersion),
            _providerUsageTracker.Snapshot(queueItemId).Values.Sum(),
            _providerUsageTracker.SnapshotBytes(queueItemId).Values.Sum(),
            _providerUsageTracker.SnapshotPrep(queueItemId)?.LastStage);
    }

    public void AwakenQueue(DateTime? dateTime = null)
    {
        _sleepingQueueSignal.Awaken(dateTime);
    }

    public void BeginQueuePrewarm()
    {
        lock (_queuePrewarmLock)
        {
            if (!_queuePrewarmTask.IsCompleted) return;
            var target = _configManager.GetMaxQueueConnections();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            _queuePrewarmCts = cts;
            _queuePrewarmTask = PrewarmQueueAsync(target, cts);
        }
    }

    public void EndQueuePrewarm()
    {
        CancellationTokenSource? cts;
        lock (_queuePrewarmLock)
            cts = _queuePrewarmCts;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task PrewarmQueueAsync(int target, CancellationTokenSource cts)
    {
        await Task.Yield();
        var timer = Stopwatch.StartNew();
        Log.Information("queue-prewarm stage=start target={Target}", target);
        try
        {
            await _usenetClient.PrewarmQueueAsync(target, cts.Token).ConfigureAwait(false);
            Log.Information("queue-prewarm stage=done target={Target} ms={ElapsedMs}",
                target, timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Log.Information("queue-prewarm stage=stopped target={Target} ms={ElapsedMs}",
                target, timer.ElapsedMilliseconds);
        }
        catch (Exception e)
        {
            Log.Debug(e, "queue-prewarm stage=failed target={Target} ms={ElapsedMs}",
                target, timer.ElapsedMilliseconds);
        }
        finally
        {
            lock (_queuePrewarmLock)
                if (ReferenceEquals(_queuePrewarmCts, cts))
                    _queuePrewarmCts = null;
            cts.Dispose();
        }
    }

    public async Task RemoveQueueItemsAsync
    (
        List<Guid> queueItemIds,
        DavDatabaseClient dbClient,
        CancellationToken ct = default
    )
    {
        await LockAsync(async () =>
        {
            var inProgressId = _inProgressQueueItem?.QueueItem?.Id;
            if (inProgressId is not null && queueItemIds.Contains(inProgressId.Value))
            {
                await _inProgressQueueItem!.CancellationTokenSource.CancelAsync().ConfigureAwait(false);
                await _inProgressQueueItem.ProcessingTask.ConfigureAwait(false);
                _inProgressQueueItem = null;
            }

            await dbClient.RemoveQueueItemsAsync(queueItemIds, ct).ConfigureAwait(false);
            await dbClient.Ctx.SaveChangesAsync(ct).ConfigureAwait(false);
            foreach (var id in queueItemIds)
            {
                _retryAttempts.TryRemove(id, out _);
                _unverifiableAttempts.TryRemove(id, out _);
                _providerUsageTracker.Clear(id);
                _sourceTracker.ConsumeIsProfileFlow(id);
                NotifyItemSettled(id);
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Wakes immediately when the given queue item finishes processing or is
    /// removed, falling back after <paramref name="maxWait"/> so callers can
    /// still check stall progress or handle items settled before registration.
    /// </summary>
    public Task WaitForItemSettledAsync(Guid queueItemId, TimeSpan maxWait, CancellationToken ct) =>
        _itemSettlement.WaitAsync(queueItemId, maxWait, ct);

    internal ItemSettlementSignal SettlementSignal => _itemSettlement;

    internal void NotifyItemSettled(Guid queueItemId) =>
        _itemSettlement.Notify(queueItemId);

    internal sealed class ItemSettlementSignal
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<Guid, List<TaskCompletionSource>> _waiters = new();

        public Subscription Subscribe(Guid queueItemId)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                if (!_waiters.TryGetValue(queueItemId, out var list))
                {
                    list = [];
                    _waiters[queueItemId] = list;
                }
                list.Add(tcs);
            }
            return new Subscription(this, queueItemId, tcs);
        }

        public async Task WaitAsync(Guid queueItemId, TimeSpan maxWait, CancellationToken ct)
        {
            using var subscription = Subscribe(queueItemId);
            await subscription.WaitAsync(maxWait, ct).ConfigureAwait(false);
        }

        public void Notify(Guid queueItemId)
        {
            List<TaskCompletionSource>? toNotify;
            lock (_lock)
            {
                if (!_waiters.Remove(queueItemId, out toNotify))
                    return;
            }
            foreach (var tcs in toNotify)
                tcs.TrySetResult();
        }

        public void ReleaseAll()
        {
            List<TaskCompletionSource> toNotify = [];
            lock (_lock)
            {
                foreach (var list in _waiters.Values)
                    toNotify.AddRange(list);
                _waiters.Clear();
            }
            foreach (var tcs in toNotify)
                tcs.TrySetResult();
        }

        private void Unsubscribe(Guid queueItemId, TaskCompletionSource tcs)
        {
            lock (_lock)
            {
                if (_waiters.TryGetValue(queueItemId, out var list))
                {
                    list.Remove(tcs);
                    if (list.Count == 0)
                        _waiters.Remove(queueItemId);
                }
            }
        }

        internal readonly struct Subscription(
            ItemSettlementSignal owner,
            Guid queueItemId,
            TaskCompletionSource tcs) : IDisposable
        {
            public async Task WaitAsync(TimeSpan maxWait, CancellationToken ct)
            {
                if (tcs.Task.IsCompleted) return;
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = Task.Delay(maxWait, delayCts.Token);
                var winner = await Task.WhenAny(tcs.Task, delay).ConfigureAwait(false);
                if (ReferenceEquals(winner, tcs.Task))
                {
                    delayCts.Cancel();
                    return;
                }

                await delay.ConfigureAwait(false);
            }

            public void Dispose()
            {
                owner.Unsubscribe(queueItemId, tcs);
            }
        }
    }

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // While a speed-test is running, hold off starting new downloads so
            // it gets the provider's full connection budget. Any item already in
            // progress finishes naturally; this only gates new work. Resumes
            // within ~1s of the test ending.
            if (_benchmarkGate.IsPaused)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                continue;
            }

            try
            {
                // get the next queue-item from the database
                await using var dbContext = new DavDatabaseContext();
                var dbClient = new DavDatabaseClient(dbContext);
                ArticleCachingNntpClient? cachingUsenetClient = null;
                CancellationTokenSource? queueItemCancellationTokenSource = null;
                Stream? queueNzbStream = null;
                Guid? processedItemId = null;
                try
                {
                    var queueCheckTime = DateTime.Now;
                    var topItem = await GetAndStartQueueItemAsync(_semaphore,
                        () => dbClient.GetTopQueueItem(ct, queueCheckTime),
                        (item, stream) =>
                        {
                            processedItemId = item.Id;
                            queueNzbStream = stream;
                            // Cache and cancellation remain scoped to this job.
                            cachingUsenetClient = new ArticleCachingNntpClient(_usenetClient);
                            queueItemCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            _inProgressQueueItem = BeginProcessingQueueItem(dbClient, cachingUsenetClient,
                                item, stream, queueItemCancellationTokenSource);
                        }, ct).ConfigureAwait(false);
                    if (topItem.queueItem is null)
                    {
                        // Use the same timestamp snapshot as GetTopQueueItem so a
                        // PauseUntil boundary cannot slip between the two queries
                        // and drop into a full 1-minute idle sleep.
                        var nextPauseUntil = await dbClient
                            .GetNextQueueItemPauseUntilAsync(ct, queueCheckTime).ConfigureAwait(false);
                        if (nextPauseUntil.HasValue) AwakenQueue(nextPauseUntil);
                        await _sleepingQueueSignal
                            .WaitAsync(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                        continue;
                    }

                    await (_inProgressQueueItem?.ProcessingTask ?? Task.CompletedTask).ConfigureAwait(false);
                }
                finally
                {
                    // Unpublish under the removal lock before disposing the CTS;
                    // a concurrent removal must never cancel a disposed job.
                    await LockAsync(() => { _inProgressQueueItem = null; }).ConfigureAwait(false);
                    if (processedItemId is { } settledId) NotifyItemSettled(settledId);
                    queueItemCancellationTokenSource?.Dispose();
                    cachingUsenetClient?.Dispose();
                    if (queueNzbStream is not null)
                        await queueNzbStream.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                Log.Error($"An unexpected error occured while processing the queue: {e.Message}");
            }
        }
    }

    internal static async Task<(QueueItem? queueItem, Stream? queueNzbStream)> GetAndStartQueueItemAsync(
        SemaphoreSlim semaphore,
        Func<Task<(QueueItem? queueItem, Stream? queueNzbStream)>> getNextItem,
        Action<QueueItem, Stream?> startItem,
        CancellationToken ct)
    {
        // Removal uses this same semaphore. It must either remove a queued item
        // before selection, or see and cancel its published processing task.
        // Releasing between those operations lets a deleted job begin afterward.
        await semaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = await getNextItem().ConfigureAwait(false);
            if (next.queueItem is not null)
                startItem(next.queueItem, next.queueNzbStream);
            return next;
        }
        finally
        {
            semaphore.Release();
        }
    }

    private InProgressQueueItem BeginProcessingQueueItem
    (
        DavDatabaseClient dbClient,
        INntpClient usenetClient,
        QueueItem queueItem,
        Stream? queueNzbStream,
        CancellationTokenSource cts
    )
    {
        var inProgressQueueItem = new InProgressQueueItem()
        {
            QueueItem = queueItem,
            ProcessingTask = Task.CompletedTask,
            ProgressPercentage = 0,
            CancellationTokenSource = cts
        };
        var debounce = DebounceUtil.CreateDebounce(TimeSpan.FromMilliseconds(200));
        var healthProgressDebounce = DebounceUtil.CreateDebounce(TimeSpan.FromMilliseconds(200));
        var providersDebounce = DebounceUtil.CreateDebounce(TimeSpan.FromMilliseconds(500));
        var progressLock = new object();
        var latestProgress = 0;
        var lastSentProgress = -1;
        var healthProgressLock = new object();
        int? latestHealthProgress = null;
        int? lastSentHealthProgress = null;
        var hasSentHealthProgress = false;

        void SendLatestProgress()
        {
            int value;
            lock (progressLock)
            {
                if (latestProgress <= lastSentProgress) return;
                value = latestProgress;
                lastSentProgress = value;
            }

            _websocketManager.SendMessage(WebsocketTopic.QueueItemProgress, $"{queueItem.Id}|{value}");
        }

        var progressHook = new InlineProgress<int>(progress =>
        {
            lock (progressLock)
            {
                if (progress > latestProgress) latestProgress = progress;
                inProgressQueueItem.ProgressPercentage = latestProgress;
            }

            if (progress is 100 or 200) SendLatestProgress();
            else debounce(SendLatestProgress);
            providersDebounce(() => _websocketManager.SendMessage(
                WebsocketTopic.QueueItemProviders, BuildProvidersMessage(queueItem.Id)));
        });
        void SendLatestHealthProgress()
        {
            int? value;
            lock (healthProgressLock)
            {
                if (!hasSentHealthProgress && latestHealthProgress is null) return;
                if (hasSentHealthProgress && latestHealthProgress == lastSentHealthProgress) return;
                value = latestHealthProgress;
                lastSentHealthProgress = value;
                hasSentHealthProgress = true;
            }

            _websocketManager.SendMessage(
                WebsocketTopic.QueueItemHealthProgress,
                $"{queueItem.Id}|{value?.ToString() ?? string.Empty}");
        }

        var healthProgressHook = new InlineProgress<int?>(progress =>
        {
            lock (healthProgressLock)
            {
                latestHealthProgress = progress is null
                    ? null
                    : progress.Value == QueueItemProcessor.HealthQualificationProgress
                        ? QueueItemProcessor.HealthQualificationProgress
                        : Math.Max(Math.Max(0, latestHealthProgress ?? 0), Math.Clamp(progress.Value, 0, 100));
                inProgressQueueItem.HealthProgressPercentage = latestHealthProgress;
            }

            if (progress is null or 0 or 100) SendLatestHealthProgress();
            else healthProgressDebounce(SendLatestHealthProgress);
        });
        inProgressQueueItem.ProcessingTask = new QueueItemProcessor(
            queueItem, queueNzbStream, dbClient, usenetClient,
            _configManager, _websocketManager, _providerUsageTracker,
            _watchdogLog, _sourceTracker, progressHook, healthProgressHook,
            _retryAttempts, _unverifiableAttempts,
            EndQueuePrewarm, cts.Token,
            progressActivity: () => Interlocked.Increment(ref inProgressQueueItem.ActivityVersion),
            onItemCommitted: () => NotifyItemSettled(queueItem.Id)
        ).ProcessAsync();
        return inProgressQueueItem;
    }

    private string BuildProvidersMessage(Guid queueItemId)
    {
        var providers = _configManager.GetUsenetProviderConfig().Providers;
        var snapshot = ProviderUsageTracker.ToDisplayHosts(
            _providerUsageTracker.Snapshot(queueItemId), providers);
        var payload = string.Join(",", snapshot.Select(kv => $"{kv.Key}={kv.Value}"));
        return $"{queueItemId}|{payload}";
    }

    private async Task LockAsync(Func<Task> actionAsync)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await actionAsync().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task LockAsync(Action action)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            action();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Dispose()
    {
        EndQueuePrewarm();
        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
        _sleepingQueueSignal.Dispose();
        _itemSettlement.ReleaseAll();
    }

    private class InProgressQueueItem
    {
        public QueueItem QueueItem { get; init; }
        public int ProgressPercentage { get; set; }
        public int? HealthProgressPercentage { get; set; }
        public long ActivityVersion;
        public Task ProcessingTask { get; set; }
        public CancellationTokenSource CancellationTokenSource { get; init; }
    }
}
