using Microsoft.Extensions.Hosting;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Clients.RadarrSonarr.BaseModels;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using Serilog;

namespace NzbWebDAV.Services;

/// <summary>
/// - This class takes care of monitoring Radarr/Sonarr instances
///   for stuck queue items which usually require manual intervention.
/// - NzbDAV can be configured to automatically remove these stuck items,
///   optionally block these stuck items, and optionally trigger a new
///   search for these stuck items.
/// </summary>
public class ArrMonitoringService : BackgroundService
{
    private readonly ConfigManager _configManager;
    private readonly Func<Guid, CancellationToken, Task<bool>> _isRecoveryDownload;

    public ArrMonitoringService(ConfigManager configManager)
        : this(configManager, DefaultIsRecoveryDownloadAsync)
    {
    }

    internal ArrMonitoringService(
        ConfigManager configManager,
        Func<Guid, CancellationToken, Task<bool>> isRecoveryDownload)
    {
        _configManager = configManager;
        _isRecoveryDownload = isRecoveryDownload;
    }

    private static async Task<bool> DefaultIsRecoveryDownloadAsync(Guid downloadId, CancellationToken ct)
    {
        await using var db = new DavDatabaseContext();
        return await HealthRecoveryService.IsRecoveryDownloadAsync(db, downloadId, ct).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Ensure delay runs on each iteration
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);

            // if all queue-actions are disabled, then do nothing
            var arrConfig = _configManager.GetArrConfig();
            if (arrConfig.QueueRules.All(x => x.Action == ArrConfig.QueueAction.DoNothing))
                continue;

            // otherwise, handle stuck queue items according to the config
            await Task.WhenAll(arrConfig.GetArrClients()
                .Select(arrClient => HandleStuckQueueItems(arrConfig, arrClient, stoppingToken)))
                .ConfigureAwait(false);
        }
    }

    internal async Task HandleStuckQueueItems(
        ArrConfig arrConfig, ArrClient client, CancellationToken ct)
    {
        try
        {
            var queueStatus = await client.GetQueueStatusAsync(ct).ConfigureAwait(false);
            if (queueStatus is { Warnings: false, UnknownWarnings: false, Errors: false, UnknownErrors: false }) return;
            var queue = await client.GetQueueAsync(ct).ConfigureAwait(false);
            var activeRules = arrConfig.QueueRules
                .Where(x => x.Action != ArrConfig.QueueAction.DoNothing)
                .ToArray();
            if (activeRules.Length == 0) return;

            var stuckRecords = queue.Records
                .Where(IsActionableQueueRecord)
                .Select(record => (Record: record, Action: ResolveAction(record, activeRules)))
                .Where(x => x.Action != ArrConfig.QueueAction.DoNothing)
                .ToList();

            // Sonarr emits one queue row per episode for a season pack sharing the same downloadId.
            // Act at most once per downloadId using the strongest action across its rows.
            var handledDownloadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in stuckRecords)
            {
                var action = entry.Action;
                if (!string.IsNullOrWhiteSpace(entry.Record.DownloadId))
                {
                    if (!handledDownloadIds.Add(entry.Record.DownloadId)) continue;
                    action = stuckRecords
                        .Where(x => string.Equals(x.Record.DownloadId, entry.Record.DownloadId, StringComparison.OrdinalIgnoreCase))
                        .Max(x => x.Action);
                }

                await HandleStuckQueueItem(entry.Record, action, client, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException { InnerException: System.Net.Sockets.SocketException })
        {
            Log.Debug($"Could not reach Arr instance `{client.Host}` for queue monitoring: {e.Message}");
        }
        catch (Exception e)
        {
            Log.Error($"Error occured while monitoring queue for `{client.Host}`: {e.Message}");
        }
    }

    private static bool IsActionableQueueRecord(ArrQueueRecord record)
    {
        if (!string.Equals(record.TrackedDownloadStatus, "warning", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(record.TrackedDownloadStatus, "error", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(record.TrackedDownloadState, "downloading", StringComparison.OrdinalIgnoreCase)
            || string.Equals(record.TrackedDownloadState, "importing", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static ArrConfig.QueueAction ResolveAction(ArrQueueRecord item, ArrConfig.QueueRule[] rules) =>
        rules
            .Where(x => item.HasStatusMessage(x.Message))
            .Select(x => x.Action)
            .DefaultIfEmpty(ArrConfig.QueueAction.DoNothing)
            .Max();

    private async Task HandleStuckQueueItem(
        ArrQueueRecord item, ArrConfig.QueueAction action, ArrClient client, CancellationToken ct)
    {
        if (action is ArrConfig.QueueAction.DoNothing) return;

        // Active health recoveries already deleted the original library file and rely on Arr
        // to search for another release. Never delete a stuck recovery download with skipRedownload=true.
        if (action < ArrConfig.QueueAction.RemoveAndBlocklistAndSearch
            && Guid.TryParse(item.DownloadId, out var downloadId)
            && await _isRecoveryDownload(downloadId, ct).ConfigureAwait(false))
        {
            action = ArrConfig.QueueAction.RemoveAndBlocklistAndSearch;
        }

        var status = await client.DeleteQueueRecord(item.Id, action, ct).ConfigureAwait(false);
        if ((int)status is < 200 or >= 300)
        {
            Log.Warning("Arr queue action {Action} for {Title} on {Host} failed with HTTP {Status}",
                action, item.Title, client.Host, (int)status);
            return;
        }
        Log.Warning("Resolved stuck queue item {Title} from {Host} with action {Action}",
            item.Title, client.Host, action);
    }
}
