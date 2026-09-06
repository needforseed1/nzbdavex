using System.Collections.Concurrent;
using System.Diagnostics;

namespace NzbWebDAV.Services;

public class NewznabRateLimiter
{
    private readonly ConcurrentDictionary<string, Gate> _gates = new();

    public async Task WaitAsync(string indexerName, int requestsPerMinute, CancellationToken ct)
    {
        await WaitCoreAsync(indexerName, requestsPerMinute, null, ct).ConfigureAwait(false);
    }

    public Task<bool> TryWaitAsync(string indexerName, int requestsPerMinute, TimeSpan maxWait, CancellationToken ct) =>
        WaitCoreAsync(indexerName, requestsPerMinute, maxWait, ct);

    private async Task<bool> WaitCoreAsync(string indexerName, int requestsPerMinute, TimeSpan? maxWait, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (requestsPerMinute <= 0) return true;
        if (maxWait < TimeSpan.Zero) return false;
        var started = Stopwatch.GetTimestamp();
        var interval = TimeSpan.FromMinutes(1) / requestsPerMinute;
        var gate = _gates.GetOrAdd(indexerName, _ => new Gate());

        // Serialize admission, without reserving future slots for callers that
        // may cancel. The wait budget includes time behind other callers.
        if (maxWait is { } budget)
        {
            if (!await gate.Mutex.WaitAsync(budget, ct).ConfigureAwait(false)) return false;
        }
        else
        {
            await gate.Mutex.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            while (gate.LastAdmitted is { } last)
            {
                var wait = interval - Stopwatch.GetElapsedTime(last);
                if (wait <= TimeSpan.Zero) break;
                if (maxWait is { } limit && wait > limit - Stopwatch.GetElapsedTime(started)) return false;
                // Task.Delay rounds sub-millisecond waits down to zero.
                await Task.Delay(wait < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : wait, ct)
                    .ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            gate.LastAdmitted = Stopwatch.GetTimestamp();
            return true;
        }
        finally
        {
            gate.Mutex.Release();
        }
    }

    private sealed class Gate
    {
        public readonly SemaphoreSlim Mutex = new(1, 1);
        public long? LastAdmitted;
    }
}
