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

    private void ReportChecked(IEnumerable<string> ids)
    {
        foreach (var id in ids)
            if (checkedArticles.TryAdd(id, 0)) Interlocked.Increment(ref checkedCount);
        progress?.Invoke(CheckedCount);
    }

    internal string[] MissingArticles => missingArticles.Keys.Order(StringComparer.Ordinal).ToArray();

    internal async Task CheckBatchAsync(IReadOnlyList<string> batch,
        Func<IReadOnlyList<string>, CancellationToken, Task> check, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (batch.Count == 0) return;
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
            var remaining = batch.Where(x => x != error.SegmentId).ToArray();
            if (remaining.Length == 0) return;
            // A failed bulk call may leave other articles unchecked. Check both halves
            // rather than assuming the prefix succeeded or retrying a shrinking batch
            // quadratically. Sequential recursion keeps the existing lane budget.
            var split = Math.Max(1, remaining.Length / 2);
            await CheckBatchAsync(remaining[..split], check, ct).ConfigureAwait(false);
            await CheckBatchAsync(remaining[split..], check, ct).ConfigureAwait(false);
        }
    }
}
