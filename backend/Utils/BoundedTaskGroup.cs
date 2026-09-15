using System.Runtime.ExceptionServices;

namespace NzbWebDAV.Utils;

/// <summary>
/// Runs a bounded group whose tasks share one lifetime. Failure or cancellation
/// stops new work, cancels siblings, and drains every worker before returning.
/// </summary>
internal static class BoundedTaskGroup
{
    public static async Task<List<TResult>> RunAsync<TItem, TResult>(
        IReadOnlyList<TItem> items,
        Func<TItem, CancellationToken, Task<TResult>> operation,
        int concurrency,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(concurrency, 1);
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var results = new TResult[items.Count];
        var nextIndex = -1;
        ExceptionDispatchInfo? firstFailure = null;
        var workers = Enumerable.Range(0, Math.Min(concurrency, items.Count))
            .Select(_ => RunWorkerAsync()).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
        firstFailure?.Throw();
        cancellationToken.ThrowIfCancellationRequested();
        return results.ToList();

        async Task RunWorkerAsync()
        {
            try
            {
                while (true)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    var index = Interlocked.Increment(ref nextIndex);
                    if (index >= items.Count) return;
                    results[index] = await operation(items[index], lifetime.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref firstFailure, ExceptionDispatchInfo.Capture(error), null);
                try
                {
                    await lifetime.CancelAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the original operation failure if a cancellation callback fails.
                }
            }
        }
    }
}
