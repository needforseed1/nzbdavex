namespace NzbWebDAV.Clients.Usenet.Concurrency;

/// <summary>
/// Marks reads a player is blocked on: a stream's first segment and the
/// lookups a seek makes. Playback permit and provider connection queues serve
/// these ahead of other requests' read-ahead, so a seek or a probe does not wait
/// behind segments nobody is waiting for yet.
/// </summary>
internal static class UrgentRead
{
    private static readonly AsyncLocal<bool> Active = new();

    public static bool IsActive => Active.Value;

    /// <summary>
    /// Sets urgency for the current async flow until disposed. Set it
    /// explicitly, false included, wherever work fans out, so a background
    /// producer started inside an urgent scope does not inherit it.
    /// </summary>
    public static IDisposable Scope(bool urgent)
    {
        var previous = Active.Value;
        Active.Value = urgent;
        return new Restore(previous);
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
