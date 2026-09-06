namespace NzbWebDAV.Services;

/// <summary>
/// Continuously replenished lanes with a contiguous checkpoint. A slow lane
/// does not stop the other lanes, and out-of-order results never skip articles
/// when an interrupted check resumes.
/// </summary>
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
        TimeSpan? checkpointInterval = null)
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
                    await checkBatch(batch, work.Token).ConfigureAwait(false);
                    lock (sync)
                    {
                        completed[offset] = offset + batch.Length;
                        while (completed.Remove(frontier, out var end)) frontier = end;
                    }
                }
            }
            catch
            {
                await work.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        var lanes = Math.Min(concurrency, (segments.Count - start + batchSize - 1) / batchSize);
        var all = Task.WhenAll(Enumerable.Range(0, lanes).Select(_ => Lane()));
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
