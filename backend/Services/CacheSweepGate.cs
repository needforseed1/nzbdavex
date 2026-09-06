namespace NzbWebDAV.Services;

// A concurrent burst of cache writes should trigger at most one full sweep.
internal sealed class CacheSweepGate(TimeSpan interval)
{
    private long _nextSweepTicks;

    public bool TryEnter(DateTimeOffset now)
    {
        var next = Interlocked.Read(ref _nextSweepTicks);
        return now.UtcTicks >= next &&
               Interlocked.CompareExchange(ref _nextSweepTicks, (now + interval).UtcTicks, next) == next;
    }
}
