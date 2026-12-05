using Microsoft.Extensions.Hosting;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Tasks;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// Scans for orphaned files daily at the configured time when scheduling is enabled.
/// The scan only saves a report; removing files always needs a person to review it.
/// </summary>
public class RemoveOrphanedFilesSchedulerService : BackgroundService
{
    private readonly ConfigManager _configManager;
    private readonly WebsocketManager _websocketManager;
    private CancellationTokenSource _rescheduleCts = new();

    public RemoveOrphanedFilesSchedulerService(ConfigManager configManager, WebsocketManager websocketManager)
    {
        _configManager = configManager;
        _websocketManager = websocketManager;

        _configManager.OnConfigChanged += (_, args) =>
        {
            if (!args.ChangedConfig.ContainsKey("maintenance.remove-orphaned-schedule-enabled") &&
                !args.ChangedConfig.ContainsKey("maintenance.remove-orphaned-schedule-time"))
                return;

            var old = Interlocked.Exchange(ref _rescheduleCts, new CancellationTokenSource());
            old.Cancel();
            old.Dispose();
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var startupDb = new DavDatabaseContext();
            var recovered = await UnlinkedFileCleanup
                .FailInterruptedProcessingRunsAsync(startupDb, DateTimeOffset.UtcNow, stoppingToken)
                .ConfigureAwait(false);
            if (recovered > 0)
                Log.Warning("RemoveOrphanedFilesScheduler: marked {Count} interrupted cleanup runs as failed on startup", recovered);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warning(e, "RemoveOrphanedFilesScheduler: could not reconcile interrupted cleanup runs on startup");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_configManager.IsRemoveOrphanedFilesScheduleEnabled())
                {
                    using var disabledLinked = CancellationTokenSource
                        .CreateLinkedTokenSource(stoppingToken, _rescheduleCts.Token);
                    await Task.Delay(Timeout.Infinite, disabledLinked.Token).ConfigureAwait(false);
                    continue;
                }

                var scheduleTime = _configManager.RemoveOrphanedFilesSchedule();
                var now = DateTime.Now;
                var todayRun = now.Date + scheduleTime;
                var nextRun = todayRun > now ? todayRun : todayRun.AddDays(1);
                var delay = nextRun - now;

                Log.Information("RemoveOrphanedFilesScheduler: next run scheduled at {NextRun}", nextRun);

                using var delayLinked = CancellationTokenSource
                    .CreateLinkedTokenSource(stoppingToken, _rescheduleCts.Token);
                await Task.Delay(delay, delayLinked.Token).ConfigureAwait(false);

                Log.Information("RemoveOrphanedFilesScheduler: running scheduled orphaned-file scan");
                var task = new RemoveUnlinkedFilesTask(
                    _configManager, _websocketManager, RemoveUnlinkedFilesMode.ScheduledScan);
                await task.Execute().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (SigtermUtil.IsSigtermTriggered())
            {
                // OperationCanceledException is expected on sigterm
                return;
            }
            catch (OperationCanceledException)
            {
                // Config changed — loop and recompute the next run time
            }
            catch (Exception e)
            {
                Log.Error(e, "RemoveOrphanedFilesScheduler: error running scheduled task: {Message}", e.Message);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
        }
    }
}
