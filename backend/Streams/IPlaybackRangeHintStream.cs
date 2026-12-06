namespace NzbWebDAV.Streams;

/// <summary>
/// Allows HTTP range handlers to tell playback streams the bounded number of
/// bytes the request will read, so short probes (header/tail seeks) do not
/// launch full 32 MiB read-ahead beyond the requested byte range.
/// </summary>
internal interface IPlaybackRangeHintStream
{
    void SetReadBudget(long? maxBytes);
}
