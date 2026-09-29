using NzbWebDAV.Database.Models;
using NzbWebDAV.Logging;
using NzbWebDAV.Services;
using Serilog;

namespace NzbWebDAV.Tests.Services;

/// <summary>
/// Watchdog rows link to Logs by release title. Most attempts never reach the
/// queue, so the watchdog must log each one by title for that link to find it.
/// </summary>
public class WatchdogLogTests
{
    [Fact]
    public void RecordedAttemptCanBeFoundInLogsByItsTitle()
    {
        var title = $"Some.Show.S01E02.1080p.WEB.h264-{Guid.NewGuid():N}";
        var sink = new LogBufferSink(100);
        var previous = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Sink(sink).CreateLogger();
        try
        {
            WatchdogLog.LogAttempt(new WatchdogEntry
            {
                RequestedTitle = "Some Show S01E02",
                CandidateTitle = title,
                IndexerName = "indexer",
                ContentType = "tv",
                Result = WatchdogEntry.Outcome.PreVerifyDead,
                FailReason = "Missing articles on every provider",
            });
        }
        finally
        {
            Log.Logger = previous;
        }

        var entry = Assert.Single(sink.Snapshot(10, ["Information", "Warning"], null, title, null).Entries);
        Assert.Contains("PreVerifyDead", entry.Message);
        Assert.Contains("Missing articles on every provider", entry.Message);
    }
}
