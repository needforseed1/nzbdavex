using NzbWebDAV.Queue;

namespace NzbWebDAV.Api.Controllers.Profiles;

internal sealed class PlaybackStallTracker(TimeSpan stallWindow)
{
    private QueueActivitySnapshot? _previous;
    private TimeSpan _lastProgressAt;

    // elapsed is monotonic request time. A null snapshot means this candidate
    // is waiting for admission; only the caller's total request budget applies.
    internal bool IsStalled(QueueActivitySnapshot? activity, TimeSpan elapsed)
    {
        if (activity is null || _previous is null || HasProgressed(activity, _previous))
        {
            _previous = activity is not null && _previous is not null
                ? activity with
                {
                    PrepPercentage = Math.Max(activity.PrepPercentage, _previous.PrepPercentage),
                    HealthPercentage = HealthPhase(activity.HealthPercentage) == 2 &&
                                       HealthPhase(_previous.HealthPercentage) == 2
                        ? Math.Max(activity.HealthPercentage!.Value, _previous.HealthPercentage!.Value)
                        : activity.HealthPercentage,
                    ActivityVersion = Math.Max(activity.ActivityVersion, _previous.ActivityVersion),
                    Articles = Math.Max(activity.Articles, _previous.Articles),
                    Bytes = Math.Max(activity.Bytes, _previous.Bytes)
                }
                : activity;
            _lastProgressAt = elapsed;
            return false;
        }

        return elapsed - _lastProgressAt >= stallWindow;
    }

    private static bool HasProgressed(QueueActivitySnapshot current, QueueActivitySnapshot previous) =>
        current.PrepPercentage > previous.PrepPercentage ||
        current.HealthPercentage > previous.HealthPercentage ||
        HealthPhase(current.HealthPercentage) != HealthPhase(previous.HealthPercentage) ||
        current.ActivityVersion > previous.ActivityVersion ||
        current.Articles > previous.Articles ||
        current.Bytes > previous.Bytes ||
        current.PrepStage != previous.PrepStage;

    private static int HealthPhase(int? percentage) => percentage switch
    {
        null => 0,
        < 0 => 1,
        _ => 2
    };
}
