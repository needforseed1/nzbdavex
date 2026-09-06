namespace NzbWebDAV.Clients.Usenet.Contexts;

// Applied only to playback acquisition. The callback checks other eligible
// providers without reserving another connection or changing a running BODY.
internal sealed record PlaybackAcquisitionContext(
    Func<bool> HasReadyAlternative,
    TimeSpan? GracePeriod = null,
    TimeSpan? PollInterval = null)
{
    internal TimeSpan Grace => GracePeriod ?? TimeSpan.FromMilliseconds(100);
    internal TimeSpan Poll => PollInterval ?? TimeSpan.FromMilliseconds(50);
}
