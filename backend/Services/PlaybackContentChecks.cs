using NzbWebDAV.Exceptions;

namespace NzbWebDAV.Services;

// STAT only establishes presence. Keep enough evidence from failed reads to
// require a matching BODY on the next check, including retries after Unverified.
internal sealed class PlaybackContentChecks
{
    private const int Capacity = 256;
    private readonly OrderedDictionary<(Guid Item, string Segment), (long Size, int Count)> _pending = new();
    internal event Action<Guid>? Reported;

    internal bool Report(Guid id, ArticleContentMismatchException error)
    {
        lock (_pending)
        {
            if (!_pending.TryAdd((id, error.SegmentId), (error.VolumeSize, error.SegmentCount))) return false;
            if (_pending.Count > Capacity) _pending.RemoveAt(0);
        }
        Reported?.Invoke(id);
        return true;
    }

    internal async Task VerifyAsync(Guid id, IReadOnlyList<string> segments,
        Func<string, long, int, CancellationToken, Task> verify, CancellationToken ct)
    {
        KeyValuePair<(Guid Item, string Segment), (long Size, int Count)>[] pending;
        lock (_pending)
        {
            if (_pending.Count == 0) return;
            pending = _pending.Where(x => x.Key.Item == id).ToArray();
        }
        foreach (var (key, expected) in pending)
        {
            if (!segments.Contains(key.Segment)) continue; // The file mapping changed.
            try
            {
                await verify(key.Segment, expected.Size, expected.Count, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                // A failed BODY probe cannot turn a content conflict into proof
                // of missing articles, even if one provider returned 430.
                throw new IOException("Playback found conflicting article content. The expected volume could not be verified.");
            }
        }
        ct.ThrowIfCancellationRequested();
        lock (_pending)
            foreach (var entry in pending) _pending.Remove(entry.Key);
    }
}
