using System.Diagnostics;

namespace NzbWebDAV.Services;

/// <summary>
/// Continuously replenished lanes with a contiguous checkpoint. A slow lane
/// does not stop the other lanes, and out-of-order results never skip articles
/// when an interrupted check resumes.
/// </summary>
/// <remarks>
/// A batch failing with a <paramref name="deferrable"/> error (providers did
/// not answer) is set aside and concurrency steps down, easing provider
/// pressure; the last lane keeps going. Set-aside batches are retried after a
/// short backoff once healthy progress resumes (unblocking checkpoints on large
/// files) or one at a time once the lanes finish, and only a second failure
/// ends the check. Concurrency ramps back up after sustained clean batches.
/// </remarks>
internal static class BackgroundHealthVerifier
{
    private const int HealthyBatchesPerLaneRecovery = 16;
    private static readonly TimeSpan DefaultDeferredRetryDelay = TimeSpan.FromSeconds(10);

    internal static async Task CheckAsync(
        IReadOnlyList<string> segments,
        int start,
        int concurrency,
        int batchSize,
        Func<IReadOnlyList<string>, CancellationToken, Task> checkBatch,
        Func<int, CancellationToken, Task> checkpoint,
        CancellationToken ct,
        TimeSpan? checkpointInterval = null,
        Func<Exception, bool>? deferrable = null,
        int maxConsecutiveLastLaneDeferrals = 3,
        TimeSpan? deferredRetryDelay = null,
        Func<int>? nextBatchSize = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, segments.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sync = new object();
        var next = start;
        var frontier = start;
        var saved = start;
        var completed = new Dictionary<int, int>();
        var deferred = new List<(int Offset, string[] Batch, long DeferredAtTicks)>();
        var consecutiveLastLaneDeferrals = 0;
        var consecutiveHealthyBatches = 0;
        var retryDelay = deferredRetryDelay ?? DefaultDeferredRetryDelay;
        var lanes = Math.Min(concurrency, (segments.Count - start + batchSize - 1) / batchSize);
        var activeLaneTarget = lanes;
        var runningLanes = 0;
        var laneStateChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void SignalLaneStateChangedUnsafe()
        {
            var previous = laneStateChanged;
            laneStateChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }

        bool HasDueDeferredUnsafe() =>
            deferred.Count > 0 &&
            consecutiveHealthyBatches > 0 &&
            Stopwatch.GetElapsedTime(deferred[0].DeferredAtTicks) >= retryDelay;

        void Complete(int offset, int length)
        {
            lock (sync)
            {
                runningLanes--;
                consecutiveLastLaneDeferrals = 0;
                consecutiveHealthyBatches++;
                if (activeLaneTarget < lanes && consecutiveHealthyBatches >= HealthyBatchesPerLaneRecovery)
                {
                    activeLaneTarget++;
                    consecutiveHealthyBatches = 0;
                }
                completed[offset] = offset + length;
                while (completed.Remove(frontier, out var end)) frontier = end;
                SignalLaneStateChangedUnsafe();
            }
        }

        async Task Lane()
        {
            try
            {
                while (true)
                {
                    work.Token.ThrowIfCancellationRequested();
                    int offset;
                    string[] batch;
                    var isRetry = false;
                    while (true)
                    {
                        Task waitSignal;
                        lock (sync)
                        {
                            var hasDueDeferred = HasDueDeferredUnsafe();
                            var hasWork = hasDueDeferred || next < segments.Count;
                            if (!hasWork) return;
                            if (runningLanes < activeLaneTarget)
                            {
                                if (hasDueDeferred)
                                {
                                    (offset, batch, _) = deferred[0];
                                    deferred.RemoveAt(0);
                                    isRetry = true;
                                }
                                else
                                {
                                    offset = next;
                                    var size = nextBatchSize?.Invoke() ?? batchSize;
                                    var count = Math.Min(Math.Max(batchSize, size), segments.Count - next);
                                    batch = new string[count];
                                    for (var i = 0; i < count; i++) batch[i] = segments[next + i];
                                    next += count;
                                    isRetry = false;
                                    if (next == segments.Count) SignalLaneStateChangedUnsafe();
                                }
                                runningLanes++;
                                break;
                            }
                            waitSignal = laneStateChanged.Task;
                        }
                        await waitSignal.WaitAsync(work.Token).ConfigureAwait(false);
                    }

                    try { await checkBatch(batch, work.Token).ConfigureAwait(false); }
                    catch (Exception e) when (!isRetry && deferrable?.Invoke(e) == true && !work.IsCancellationRequested)
                    {
                        var shouldFail = false;
                        lock (sync)
                        {
                            runningLanes--;
                            consecutiveHealthyBatches = 0;
                            if (activeLaneTarget > 1)
                            {
                                InsertDeferredUnsafe(offset, batch);
                                activeLaneTarget--;
                                SignalLaneStateChangedUnsafe();
                            }
                            else
                            {
                                consecutiveLastLaneDeferrals++;
                                if (consecutiveLastLaneDeferrals <= maxConsecutiveLastLaneDeferrals)
                                    InsertDeferredUnsafe(offset, batch);
                                else
                                    shouldFail = true;
                                SignalLaneStateChangedUnsafe();
                            }
                        }
                        if (shouldFail) throw;
                        continue;
                    }
                    catch
                    {
                        lock (sync)
                        {
                            runningLanes--;
                            SignalLaneStateChangedUnsafe();
                        }
                        throw;
                    }
                    Complete(offset, batch.Length);
                }
            }
            catch
            {
                await work.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        void InsertDeferredUnsafe(int offset, string[] batch)
        {
            var entry = (offset, batch, Stopwatch.GetTimestamp());
            var index = deferred.FindIndex(existing => existing.Offset > offset);
            if (index < 0) deferred.Add(entry);
            else deferred.Insert(index, entry);
        }

        async Task Lanes()
        {
            await Task.WhenAll(Enumerable.Range(0, lanes).Select(_ => Lane())).ConfigureAwait(false);
            foreach (var (offset, batch, _) in deferred.OrderBy(x => x.Offset).ToArray())
            {
                work.Token.ThrowIfCancellationRequested();
                await checkBatch(batch, work.Token).ConfigureAwait(false);
                lock (sync)
                {
                    completed[offset] = offset + batch.Length;
                    while (completed.Remove(frontier, out var end)) frontier = end;
                }
            }
        }

        var all = Lanes();
        try
        {
            using var timer = new PeriodicTimer(checkpointInterval ?? TimeSpan.FromSeconds(1));
            while (!all.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync(ct).AsTask();
                if (await Task.WhenAny(all, tick).ConfigureAwait(false) == all) break;
                await tick.ConfigureAwait(false);
                int checkedThrough;
                lock (sync) checkedThrough = frontier;
                if (checkedThrough > saved)
                {
                    await checkpoint(checkedThrough, ct).ConfigureAwait(false);
                    saved = checkedThrough;
                }
            }
            await all.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (saved != frontier) await checkpoint(frontier, ct).ConfigureAwait(false);
        }
        finally
        {
            await work.CancelAsync().ConfigureAwait(false);
            // Never let a cancelled run leave provider work behind.
            try { await all.ConfigureAwait(false); } catch { }
        }
    }
}
