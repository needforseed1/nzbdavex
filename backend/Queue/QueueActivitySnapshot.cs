namespace NzbWebDAV.Queue;

// Separate from rounded UI percentages: even a single completed article or
// another chunk of prep data is useful forward progress for the watchdog.
internal sealed record QueueActivitySnapshot(
    int PrepPercentage,
    int? HealthPercentage,
    long ActivityVersion,
    long Articles,
    long Bytes,
    string? PrepStage);
