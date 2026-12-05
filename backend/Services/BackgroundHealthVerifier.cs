namespace NzbWebDAV.Services;

/// <summary>
/// Continuously replenished lanes with a contiguous checkpoint. A slow lane
/// does not stop the other lanes, and out-of-order results never skip articles
/// when an interrupted check resumes.
/// </summary>
/// <remarks>
/// A batch failing with a <paramref name="deferrable"/> error (providers did
/// not answer) is set aside and its lane stops, easing provider pressure; the
/// last lane keeps going. Set-aside batches are retried one at a time once the
/// lanes finish, and only a second failure ends the check.
/// </remarks>
internal static class BackgroundHealthVerifier
{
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
        int maxConsecutiveLastLaneDeferrals = 3)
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
        var deferred = new List<(int Offset, string[] Batch)>();
        var consecutiveLastLaneDeferrals = 0;

        void Complete(int offset, int length)
        {
            lock (sync)
            {
                consecutiveLastLaneDeferrals = 0;
                completed[offset] = offset + length;
                while (completed.Remove(frontier, out var end)) frontier = end;
            }
        }

        var lanes = Math.Min(concurrency, (segments.Count - start + batchSize - 1) / batchSize);
        var activeLanes = lanes;

        async Task Lane()
        {
            try
            {
                while (true)
                {
                    work.Token.ThrowIfCancellationRequested();
                    int offset;
                    string[] batch;
                    lock (sync)
                    {
                        if (next == segments.Count) return;
                        offset = next;
                        var count = Math.Min(batchSize, segments.Count - next);
                        batch = new string[count];
                        for (var i = 0; i < count; i++) batch[i] = segments[next + i];
                        next += count;
                    }
                    try { await checkBatch(batch, work.Token).ConfigureAwait(false); }
                    catch (Exception e) when (deferrable?.Invoke(e) == true && !work.IsCancellationRequested)
                    {
                        var shouldFail = false;
                        lock (sync)
                        {
                            if (activeLanes > 1)
                            {
                                deferred.Add((offset, batch));
                                activeLanes--;
                                return;
                            }
                            consecutiveLastLaneDeferrals++;
                            if (consecutiveLastLaneDeferrals <= maxConsecutiveLastLaneDeferrals)
                                deferred.Add((offset, batch));
                            else
                                shouldFail = true;
                        }
                        if (shouldFail) throw;
                        continue;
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

        async Task Lanes()
        {
            await Task.WhenAll(Enumerable.Range(0, lanes).Select(_ => Lane())).ConfigureAwait(false);
            foreach (var (offset, batch) in deferred.OrderBy(x => x.Offset))
            {
                work.Token.ThrowIfCancellationRequested();
                await checkBatch(batch, work.Token).ConfigureAwait(false);
                Complete(offset, batch.Length);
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
