using System.Collections.Concurrent;
using NzbWebDAV.Exceptions;

namespace NzbWebDAV.Services;

/// <summary>Collect confirmed misses without changing provider fallback or connection limits.</summary>
internal sealed class HealthDamageScan(IEnumerable<string>? missing = null, Action<int>? progress = null)
{
    private readonly ConcurrentDictionary<string, byte> missingArticles = new(
        (missing ?? []).Distinct(StringComparer.Ordinal).Select(x => new KeyValuePair<string, byte>(x, 0)),
        StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, byte> checkedArticles = new(StringComparer.Ordinal);
    private int checkedCount;

    internal int CheckedCount => Volatile.Read(ref checkedCount);

    internal int MissingCount => missingArticles.Count;

    private void ReportChecked(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (checkedArticles.TryAdd(id, 0)) Interlocked.Increment(ref checkedCount);
        progress?.Invoke(CheckedCount);
    }

    /// <summary>
    /// Runs the lanes until the file is checked or <paramref name="threshold"/>
    /// missing articles are confirmed. Returns true when it stopped at the threshold.
    /// </summary>
    internal async Task<bool> ScanAsync(IReadOnlyList<string> segments, int start, int concurrency, int batchSize,
        int threshold, Func<IReadOnlyList<string>, CancellationToken, Task> check,
        Func<int, CancellationToken, Task> checkpoint, CancellationToken ct,
        Func<Exception, bool>? deferrable = null)
    {
        if (threshold > 0 && MissingCount >= threshold) return true;
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await BackgroundHealthVerifier.CheckAsync(segments, start, concurrency, batchSize,
                async (batch, token) =>
                {
                    await CheckBatchAsync(batch, check, token, threshold).ConfigureAwait(false);
                    // Cancel synchronously so linked lane tokens trip before sibling lanes claim more batches.
                    if (threshold > 0 && MissingCount >= threshold) enough.Cancel();
                }, checkpoint, enough.Token, deferrable: deferrable).ConfigureAwait(false);
            return threshold > 0 && MissingCount >= threshold;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && threshold > 0 && MissingCount >= threshold)
        {
            return true;
        }
    }

    /// <summary>
    /// Runs the lanes using a multi-verdict batch checker that returns all
    /// confirmed missing IDs in one pass, avoiding per-miss binary-split rechecks.
    /// </summary>
    internal async Task<bool> ScanMissingAsync(IReadOnlyList<string> segments, int start, int concurrency, int batchSize,
        int threshold, Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>> checkMissing,
        Func<int, CancellationToken, Task> checkpoint, CancellationToken ct,
        Func<Exception, bool>? deferrable = null, Func<int>? nextBatchSize = null)
    {
        if (threshold > 0 && MissingCount >= threshold) return true;
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await BackgroundHealthVerifier.CheckAsync(segments, start, concurrency, batchSize,
                async (batch, token) =>
                {
                    await CheckBatchMissingAsync(batch, checkMissing, token, threshold).ConfigureAwait(false);
                    if (threshold > 0 && MissingCount >= threshold) enough.Cancel();
                }, checkpoint, enough.Token, deferrable: deferrable,
                nextBatchSize: nextBatchSize).ConfigureAwait(false);
            return threshold > 0 && MissingCount >= threshold;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && threshold > 0 && MissingCount >= threshold)
        {
            return true;
        }
    }

    internal async Task CheckBatchMissingAsync(IReadOnlyList<string> batch,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>> checkMissing,
        CancellationToken ct, int? threshold = null)
    {
        ct.ThrowIfCancellationRequested();
        if (batch.Count == 0 || (threshold is > 0 && MissingCount >= threshold.Value)) return;
        var missing = await checkMissing(batch, ct).ConfigureAwait(false);
        HashSet<string>? missingSet = null;
        if (missing.Count > 0)
        {
            var batchSet = batch.ToHashSet(StringComparer.Ordinal);
            missingSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in missing)
            {
                if (!batchSet.Contains(id))
                    throw new InvalidDataException("Article availability returned missing evidence for an unexpected article.");
                missingSet.Add(id);
            }
        }

        foreach (var id in batch)
        {
            if (missingSet?.Contains(id) == true)
                missingArticles.TryAdd(id, 0);
            else
                missingArticles.TryRemove(id, out _);
        }
        ReportChecked(batch);
    }

    internal string[] MissingArticles => missingArticles.Keys.Order(StringComparer.Ordinal).ToArray();

    internal Task CheckBatchAsync(IReadOnlyList<string> batch,
        Func<IReadOnlyList<string>, CancellationToken, Task> check, CancellationToken ct) =>
        CheckBatchAsync(batch, check, ct, threshold: null);

    private async Task CheckBatchAsync(IReadOnlyList<string> batch,
        Func<IReadOnlyList<string>, CancellationToken, Task> check, CancellationToken ct, int? threshold)
    {
        ct.ThrowIfCancellationRequested();
        if (batch.Count == 0 || (threshold is > 0 && MissingCount >= threshold.Value)) return;
        try
        {
            await check(batch, ct).ConfigureAwait(false);
            // A checkpoint can contain misses from lanes beyond its contiguous
            // resume position. Their new successful checks supersede that evidence.
            foreach (var id in batch) missingArticles.TryRemove(id, out _);
            ReportChecked(batch);
        }
        catch (UsenetArticleNotFoundException error)
        {
            // Only accept a miss belonging to this batch. Unknown IDs are not evidence
            // that the requested batch was checked.
            if (!batch.Contains(error.SegmentId, StringComparer.Ordinal))
                throw new InvalidDataException("Article availability returned missing evidence for an unexpected article.", error);
            missingArticles.TryAdd(error.SegmentId, 0);
            ReportChecked([error.SegmentId]);
            if (threshold is > 0 && MissingCount >= threshold.Value) return;
            var remaining = batch.Where(x => x != error.SegmentId).ToArray();
            if (remaining.Length == 0) return;
            // A failed bulk call may leave other articles unchecked. Check both halves
            // rather than assuming the prefix succeeded or retrying a shrinking batch
            // quadratically. Sequential recursion keeps the existing lane budget.
            var split = Math.Max(1, remaining.Length / 2);
            await CheckBatchAsync(remaining[..split], check, ct, threshold).ConfigureAwait(false);
            if (threshold is > 0 && MissingCount >= threshold.Value) return;
            await CheckBatchAsync(remaining[split..], check, ct, threshold).ConfigureAwait(false);
        }
    }
}
