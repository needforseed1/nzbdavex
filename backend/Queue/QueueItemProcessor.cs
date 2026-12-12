using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Api.SabControllers;
using NzbWebDAV.Api.SabControllers.GetHistory;
using NzbWebDAV.Clients.RadarrSonarr;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Config;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Par2Recovery.Packets;
using NzbWebDAV.Queue.DeobfuscationSteps._1.FetchFirstSegment;
using NzbWebDAV.Queue.DeobfuscationSteps._2.GetPar2FileDescriptors;
using NzbWebDAV.Queue.DeobfuscationSteps._3.GetFileInfos;
using NzbWebDAV.Queue.FileAggregators;
using NzbWebDAV.Queue.FileProcessors;
using NzbWebDAV.Queue.NestedRarExpansion;
using NzbWebDAV.Queue.PostProcessors;
using NzbWebDAV.Services;
using NzbWebDAV.Utils;
using NzbWebDAV.Websocket;
using Serilog;

namespace NzbWebDAV.Queue;

public class QueueItemProcessor(
    QueueItem queueItem,
    Stream? queueNzbStream,
    DavDatabaseClient dbClient,
    INntpClient usenetClient,
    ConfigManager configManager,
    WebsocketManager websocketManager,
    ProviderUsageTracker providerUsageTracker,
    WatchdogLog watchdogLog,
    QueueItemSourceTracker sourceTracker,
    IProgress<int> progress,
    IProgress<int?> healthProgress,
    ConcurrentDictionary<Guid, int> retryAttempts,
    ConcurrentDictionary<Guid, int> unverifiableAttempts,
    Action firstSegmentsCompleted,
    CancellationToken ct,
    Action? progressActivity = null,
    Action? onItemCommitted = null
)
{
    // Retry a transient provider failure observed after preparation once, then
    // fail into History/Watchdog. Preparation itself deliberately gets no
    // whole-job retry because each first-segment attempt walks all providers.
    private const int MaxProviderFailureAttempts = 2;
    // Unverifiable results (providers unavailable, article presence unknown)
    // get a much tighter bound than connection failures: one bounded retry,
    // then fail into history/watchdog with an explicit unverifiable message.
    // They must never cycle through the 20-attempt PauseUntil loop.
    private const int MaxUnverifiableAttempts = 2;
    private static readonly TimeSpan UnverifiableRetryBackoff = TimeSpan.FromSeconds(60);
    internal const int HealthQualificationProgress = -1;
    private const int HealthAdmissionSegmentCount = 128;
    private const int HealthPrimeSegmentCount = 16;
    private static readonly TimeSpan DefaultHealthWarmupHandoffGrace = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HealthWarmupCleanupGrace = TimeSpan.FromSeconds(1);
    private int? _prepDurationMs;
    private int? _healthQualificationDurationMs;
    private int? _healthDurationMs;
    private int? _healthWaitDurationMs;
    private bool _fullHealthVerified;
    private bool _preparationCompleted;

    private static TimeSpan GetProviderRetryBackoff(int attempt)
    {
        var seconds = Math.Min(60d, 10d * Math.Pow(2, attempt - 1));
        return TimeSpan.FromSeconds(seconds);
    }

    internal static bool ShouldRetryWholeQueueItem(Exception exception, bool preparationCompleted) =>
        preparationCompleted && exception.IsRetryableDownloadException();

    internal static bool HasExhaustedProviderFailureBudget(int failureCount) =>
        failureCount >= MaxProviderFailureAttempts;

    internal static bool ShouldDeferHealthCheck(int processorCount, int processorConcurrency)
    {
        // File processors may fetch article bodies while resolving archive
        // metadata. Even a single concurrency wave can therefore exhaust the
        // same provider pools used by the full STAT workload. Only overlap
        // health when there is no processor preparation left to run.
        return processorCount > 0;
    }

    public async Task ProcessAsync()
    {
        // initialize
        var startTime = DateTime.Now;
        _ = websocketManager.SendMessage(
            WebsocketTopic.QueueItemStatus,
            BuildQueueItemStatusMessage(queueItem.Id, "Downloading"));

        using var providerScope = providerUsageTracker.BeginScope(queueItem.Id);
        using var byteCapture = providerUsageTracker.BeginByteCapture();
        using var recoveryNoticeCapture = providerUsageTracker.BeginRecoveryNoticeCapture(notice =>
            _ = websocketManager.SendMessage(
                WebsocketTopic.QueueItemRecoveryNotice,
                $"{queueItem.Id}|{(notice is null ? string.Empty : notice.ToJson())}"));
        providerUsageTracker.ReportRecoveryNotice(null);

        // process the job
        try
        {
            await ProcessQueueItemAsync(startTime).ConfigureAwait(false);
        }

        // When a queue-item is removed while processing,
        // then we need to clear any db changes and finish early.
        catch (Exception e) when (IsCallerCancellation(e, ct))
        {
            Log.Information($"Processing of queue item `{queueItem.JobName}` was cancelled.");
            dbClient.Ctx.ClearChangeTracker();
        }

        catch (UsenetArticleUnverifiableException e)
        {
            try
            {
                var attempt = unverifiableAttempts.AddOrUpdate(queueItem.Id, 1, (_, prev) => prev + 1);
                if (attempt >= MaxUnverifiableAttempts)
                {
                    Log.Error(
                        $"Giving up on `{queueItem.JobName}` after {attempt} unverifiable " +
                        $"health checks -- {e.Message}");
                    await MarkQueueItemCompleted(startTime, error: e.Message).ConfigureAwait(false);
                    return;
                }

                Log.Warning(
                    $"Health check for `{queueItem.JobName}` was unverifiable " +
                    $"(attempt {attempt}/{MaxUnverifiableAttempts}); retrying in " +
                    $"{UnverifiableRetryBackoff.TotalSeconds:0}s -- {e.Message}");
                dbClient.Ctx.ClearChangeTracker();
                queueItem.PauseUntil = DateTime.Now + UnverifiableRetryBackoff;
                dbClient.Ctx.QueueItems.Attach(queueItem);
                dbClient.Ctx.Entry(queueItem).Property(x => x.PauseUntil).IsModified = true;
                await dbClient.Ctx.SaveChangesAsync().ConfigureAwait(false);
                providerUsageTracker.ReportRecoveryNotice(null);
                _ = websocketManager.SendMessage(
                    WebsocketTopic.QueueItemStatus,
                    BuildQueueItemStatusMessage(queueItem.Id, "Queued"));
            }
            catch (Exception ex)
            {
                Log.Error(ex, ex.Message);
            }
        }

        catch (Exception e) when (ShouldRetryWholeQueueItem(e, _preparationCompleted))
        {
            try
            {
                var attempt = retryAttempts.AddOrUpdate(queueItem.Id, 1, (_, prev) => prev + 1);
                if (HasExhaustedProviderFailureBudget(attempt))
                {
                    Log.Error($"Giving up on `{queueItem.JobName}` after {attempt} provider-connection " +
                              $"failures -- {e.Message}");
                    await MarkQueueItemCompleted(startTime, error: e.Message).ConfigureAwait(false);
                    return;
                }

                var backoff = GetProviderRetryBackoff(attempt);
                Log.Warning($"Provider connection issue for `{queueItem.JobName}` " +
                            $"(attempt {attempt}/{MaxProviderFailureAttempts}); retrying in {backoff.TotalSeconds:0}s -- {e.Message}");
                dbClient.Ctx.ClearChangeTracker();
                queueItem.PauseUntil = DateTime.Now + backoff;
                dbClient.Ctx.QueueItems.Attach(queueItem);
                dbClient.Ctx.Entry(queueItem).Property(x => x.PauseUntil).IsModified = true;
                await dbClient.Ctx.SaveChangesAsync().ConfigureAwait(false);
                providerUsageTracker.ReportRecoveryNotice(null);
                _ = websocketManager.SendMessage(
                    WebsocketTopic.QueueItemStatus,
                    BuildQueueItemStatusMessage(queueItem.Id, "Queued"));
            }
            catch (Exception ex)
            {
                Log.Error(ex, ex.Message);
            }
        }

        // when any other error is encountered,
        // we must still remove the queue-item and add
        // it to the history as a failed job.
        catch (Exception e)
        {
            try
            {
                await MarkQueueItemCompleted(startTime, error: e.Message).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error(e, ex.Message);
            }
        }
        finally
        {
            healthProgress.Report(null);
        }
    }

    private async Task ProcessQueueItemAsync(DateTime startTime)
    {
        // if the `/blobs` folder is tampered with outside the nzbdav process,
        // then it is possible that the nzb file goes missing.
        if (queueNzbStream is null)
            throw new Exception($"The NZB file could not be found.");

        // load config for handling duplicate nzbs
        var existingMountFolder = await GetMountFolder().ConfigureAwait(false);
        var duplicateNzbBehavior = configManager.GetDuplicateNzbBehavior();

        // if the mount folder already exists and setting is `marked-failed`
        // then immediately mark the job as failed.
        var isDuplicateNzb = existingMountFolder is not null;
        if (isDuplicateNzb && duplicateNzbBehavior == "mark-failed")
        {
            const string error = "Duplicate nzb: the download folder for this nzb already exists.";
            // Never point a failed duplicate at the original completed job's live
            // mount folder; deleting the failed duplicate with deleteFiles=true
            // would otherwise remove the original download's files.
            await MarkQueueItemCompleted(startTime, error, databaseOperations: null)
                .ConfigureAwait(false);
            return;
        }

        var healthCheckCategories = configManager.GetEnsureArticleExistenceCategories();
        var isRecoveryJob = HealthRecoveryService.TryGetRunId(queueItem.SubmissionSource, out _);
        var isDirectStream = !isRecoveryJob && IsDirectStreamQueueItem(queueItem.Category, queueItem.SubmissionSource);
        var shouldCheckHealth = healthCheckCategories.Contains(queueItem.Category.ToLower()) || isRecoveryJob;
        var useSampledHealthCheck = shouldCheckHealth && !isRecoveryJob &&
            configManager.IsSampledArticleExistenceEnabled(isDirectStream);
        if (shouldCheckHealth)
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=health-scheduling mode={Mode} source={Source} graceMs={GraceMs}",
                queueItem.Id, queueItem.JobName, useSampledHealthCheck ? "sampled" : "full",
                isRecoveryJob ? "recovery" : isDirectStream ? "stream" : "import",
                DefaultHealthWarmupHandoffGrace.TotalMilliseconds);
        var connectionWarmer = shouldCheckHealth ? usenetClient as IQueueConnectionWarmer : null;
        var healthConnectionDemand = configManager.IsHealthPipeliningEnabled()
            ? Math.Min(
                configManager.GetHealthCheckConnections(),
                configManager.GetHealthPipeliningLanes())
            : configManager.GetHealthCheckConnections();
        using var healthConnectionWarmupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task healthConnectionWarmupTask = Task.CompletedTask;
        var healthPrewarmStarted = 0;
        void StartHealthPrewarm()
        {
            if (useSampledHealthCheck || connectionWarmer is null || Interlocked.Exchange(ref healthPrewarmStarted, 1) != 0)
                return;
            healthConnectionWarmupTask = PrewarmHealthConnectionsDuringPrepAsync(
                connectionWarmer, healthConnectionDemand, queueItem,
                healthConnectionWarmupCts.Token);
        }
        await using var healthWarmupLifetime = new HealthWarmupLifetime(
            healthConnectionWarmupCts,
            () => healthConnectionWarmupTask,
            queueItem.JobName);

        // read the nzb document first (~ms) so we can decide whether to gate
        // health connection prewarm behind the 8-article canary wave
        var nzb = await NzbDocument.LoadAsync(queueNzbStream).ConfigureAwait(false);
        var nzbFiles = nzb.Files.Where(x => x.Segments.Count > 0).ToList();

        // Look for a password in filename and nzb document
        // The file name's password takes priority, as an easy override
        var archivePassword = FilenameUtil.GetNzbPassword(queueItem.FileName) ??
            nzb.Metadata.GetValueOrDefault("password");

        var blocklistedFiles = configManager.GetBlocklistedFiles();
        var sampledTargetCount = useSampledHealthCheck
            ? configManager.GetEnsureArticleExistenceSampleCount()
            : 0;
        IReadOnlyList<string> prePrepSampleSegmentIds = shouldCheckHealth &&
                                                        useSampledHealthCheck &&
                                                        configManager.IsHealthPipeliningEnabled() &&
                                                        configManager.IsHealthProviderQualificationEnabled()
            ? SelectHealthPrimeSegmentIds(nzbFiles, sampledTargetCount, blocklistedFiles)
            : [];
        IReadOnlyList<string> healthAdmissionSegmentIds = shouldCheckHealth &&
                                                          configManager.IsHealthPipeliningEnabled() &&
                                                          configManager.IsHealthProviderQualificationEnabled()
            ? (useSampledHealthCheck
                ? SelectAlignedHealthAdmissionSegmentIds(prePrepSampleSegmentIds, HealthAdmissionSegmentCount)
                : SelectHealthPrimeSegmentIds(nzbFiles, HealthAdmissionSegmentCount, blocklistedFiles))
            : [];
        QueueHealthQualification? healthQualification = null;
        HashSet<string>? verifiedPrePrepSegmentIds = null;
        HashSet<string>? overlappedPrePrepSampleIds = null;
        Task? pendingQualificationTask = null;
        using var qualificationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var firstSegmentsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var prepHints = new PrepProviderHints();
        using var qualificationHints = CancellationTokenContext.SetContext(qualificationCts.Token, prepHints);
        using var firstSegmentHints = CancellationTokenContext.SetContext(firstSegmentsCts.Token, prepHints);
        var firstSegmentsStarted = 0;
        var qualificationFailed = 0;
        var overlappedHealthFailed = 0;

        List<string> articlesToCheck = [];
        var checkedFullHealth = false;
        var completedHealthCheck = false;
        var healthArticleCount = 0;
        Task? healthCheckTask = null;
        Stopwatch? healthTimer = null;
        using var healthCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var healthCheckLifetime = new HealthCheckLifetime(
            healthCts,
            () => Volatile.Read(ref healthCheckTask));

        void StartHealthCheck(string overlap, Task? priorHealthTask = null)
        {
            var batchCount = articlesToCheck.Count;
            healthArticleCount += batchCount;
            if (overlap == "none")
            {
                Log.Information(
                    "queue-stage nzo={NzoId} job={JobName} stage=health start articles={Articles} " +
                    "overlap=none reason=processor-backlog",
                    queueItem.Id, queueItem.JobName, batchCount);
            }
            else
            {
                Log.Information(
                    "queue-stage nzo={NzoId} job={JobName} stage=health start articles={Articles} overlap={Overlap}",
                    queueItem.Id, queueItem.JobName, batchCount, overlap);
            }
            healthProgress.Report(0);
            var currentHealthProgress = new QueueHealthProgress(
                batchCount, healthProgress, progressActivity);
            var healthCheckConcurrency = configManager.GetHealthCheckConnections();
            var healthPipelineDepth = configManager.GetHealthPipeliningDepth();
            var healthPipelineLanes = Math.Min(
                healthCheckConcurrency, configManager.GetHealthPipeliningLanes());
            var statMode = configManager.IsHealthPipeliningEnabled() ? "pipelined-stat" : "parallel-stat";
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=health mode={Mode} depth={Depth} lanes={Lanes}",
                queueItem.Id, queueItem.JobName,
                useSampledHealthCheck ? $"sampled-{statMode}" : statMode,
                configManager.IsHealthPipeliningEnabled() ? healthPipelineDepth : 1,
                configManager.IsHealthPipeliningEnabled() ? healthPipelineLanes : healthCheckConcurrency);
            if (healthTimer is null)
                healthTimer = Stopwatch.StartNew();
            else
                healthTimer.Start();
            if (!useSampledHealthCheck && connectionWarmer is not null && healthQualification?.State is null)
            {
                // Pre-prep qualification did not run (for example, obfuscated
                // filenames). Establish primary sockets without issuing a
                // redundant STAT primer that would be aborted on handoff.
                healthConnectionWarmupTask = Task.WhenAll(
                    healthConnectionWarmupTask.IsCompleted
                        ? PrewarmHealthConnectionsDuringPrepAsync(
                            connectionWarmer, healthConnectionDemand, queueItem, healthConnectionWarmupCts.Token)
                        : healthConnectionWarmupTask,
                    PrewarmPrimaryHealthConnectionsAfterPrepAsync(
                        connectionWarmer, healthConnectionDemand,
                        queueItem, healthConnectionWarmupCts.Token));
            }
            var batchArticles = articlesToCheck.ToList();
            var cancelFirstSegmentsOnError = overlap == "prep";
            var healthWorkTask = RunHealthCheckAfterWarmupAsync(
                healthConnectionWarmupTask,
                healthConnectionWarmupCts,
                ct,
                async () =>
                {
                    try
                    {
                        if (priorHealthTask is not null)
                        {
                            await priorHealthTask.ConfigureAwait(false);
                            healthTimer.Start();
                        }
                        if (configManager.IsHealthPipeliningEnabled())
                        {
                            using var sampledQueueScope = useSampledHealthCheck
                                ? MultiProviderNntpClient.BeginSampledQueueHealthScope(healthPipelineLanes) : null;
                            using var sampledStreamScope = isDirectStream && useSampledHealthCheck
                                ? MultiProviderNntpClient.BeginSampledStreamHealthScope() : null;
                            if (healthQualification?.State is not null && connectionWarmer is not null)
                            {
                                await connectionWarmer.CheckAllSegmentsPipelinedAfterQualificationAsync(
                                        healthQualification,
                                        batchArticles,
                                        healthPipelineDepth,
                                        healthPipelineLanes,
                                        currentHealthProgress,
                                        healthCts.Token)
                                    .ConfigureAwait(false);
                            }
                            else
                            {
                                await usenetClient.CheckAllSegmentsPipelinedAsync(
                                        batchArticles, healthPipelineDepth,
                                        healthPipelineLanes, currentHealthProgress, healthCts.Token,
                                        configManager.IsHealthProviderQualificationEnabled())
                                    .ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            await usenetClient.CheckAllSegmentsAsync(
                                    batchArticles, healthCheckConcurrency,
                                    currentHealthProgress, healthCts.Token)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (cancelFirstSegmentsOnError && !ex.IsCancellationException())
                    {
                        Volatile.Write(ref overlappedHealthFailed, 1);
                        await firstSegmentsCts.CancelAsync().ConfigureAwait(false);
                        throw;
                    }
                },
                () => Log.Information(
                    "queue-stage nzo={NzoId} job={JobName} stage=health-warmup " +
                    "handoff=concurrent graceMs={GraceMs}",
                    queueItem.Id, queueItem.JobName,
                    DefaultHealthWarmupHandoffGrace.TotalMilliseconds),
                DefaultHealthWarmupHandoffGrace);
            Volatile.Write(ref healthCheckTask, StopTimerWhenCompleted(healthWorkTask, healthTimer));
        }

        // Only run pre-prep qualification when the NZB has at least one full
        // qualification sample (128 segments); smaller NZBs bypass BulkStatPlan
        // and would otherwise get fully STAT-checked twice (before and after prep).
        if (connectionWarmer is not null && healthAdmissionSegmentIds.Count >= HealthAdmissionSegmentCount)
        {
            var canaryPassedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task RunQualificationAsync()
            {
                // Qualification has no meaningful percentage: every provider probes
                // the same bounded sample and completion order is intentionally
                // dynamic. Publish a sentinel so the queue can show an indeterminate
                // "Probing" phase instead of sitting at an unexplained 0%.
                healthProgress.Report(HealthQualificationProgress);
                var qualificationTimer = Stopwatch.StartNew();
                var startedOverlappedSample = false;
                try
                {
                    Log.Information(
                        "queue-stage nzo={NzoId} job={JobName} stage=health-qualification start " +
                        "sample={Sample} order=before-prep",
                        queueItem.Id, queueItem.JobName, healthAdmissionSegmentIds.Count);

                    var healthPipelineDepth = configManager.GetHealthPipeliningDepth();
                    var healthPipelineLanes = Math.Min(
                        configManager.GetHealthCheckConnections(),
                        configManager.GetHealthPipeliningLanes());
                    using var admissionScope = useSampledHealthCheck
                        ? MultiProviderNntpClient.BeginSampledQueueHealthScope(healthPipelineLanes) : null;
                    healthQualification = await connectionWarmer.QualifyHealthCheckAsync(
                            healthAdmissionSegmentIds,
                            healthPipelineDepth,
                            healthPipelineLanes,
                            qualificationCts.Token,
                            onCanaryPassed: () =>
                            {
                                if (!useSampledHealthCheck) StartHealthPrewarm();
                                canaryPassedTcs.TrySetResult();
                            })
                        .ConfigureAwait(false);
                    // A client may bypass qualification entirely. Only subtract
                    // articles it actually verified from the sampled pass.
                    verifiedPrePrepSegmentIds = healthQualification.VerifiedSegmentIds.ToHashSet(StringComparer.Ordinal);
                    // For full checks, if qualification bypassed probing (e.g., single
                    // healthy provider), start prewarm now before prep begins.
                    if (!useSampledHealthCheck) StartHealthPrewarm();
                    Log.Information(
                        "queue-stage nzo={NzoId} job={JobName} stage=health-qualification done " +
                        "sample={Sample} verified={Verified} ms={ElapsedMs}",
                        queueItem.Id, queueItem.JobName, healthAdmissionSegmentIds.Count,
                        verifiedPrePrepSegmentIds.Count,
                        qualificationTimer.ElapsedMilliseconds);

                    // In sampled mode, launch the rest of the aligned sample grid in
                    // parallel with prep immediately after the canary/qualification pass
                    // instead of waiting until prep finishes.
                    if (useSampledHealthCheck && prePrepSampleSegmentIds.Count > 0)
                    {
                        var remainingPrePrepSample = prePrepSampleSegmentIds
                            .Where(id => !verifiedPrePrepSegmentIds.Contains(id))
                            .ToList();
                        if (remainingPrePrepSample.Count > 0)
                        {
                            overlappedPrePrepSampleIds = prePrepSampleSegmentIds.ToHashSet(StringComparer.Ordinal);
                            articlesToCheck = remainingPrePrepSample;
                            StartHealthCheck("prep");
                            startedOverlappedSample = true;
                        }
                    }
                }
                catch
                {
                    Volatile.Write(ref qualificationFailed, 1);
                    await firstSegmentsCts.CancelAsync().ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    _healthQualificationDurationMs = ToDurationMs(qualificationTimer.ElapsedMilliseconds);
                    // Establish a snapshot before prep begins so qualification
                    // failures still retain their exact probe time in Watchdog.
                    // Normal prep progress replaces this baseline moments later.
                    if (Volatile.Read(ref firstSegmentsStarted) == 0)
                    {
                        providerUsageTracker.RecordPrepStats(new PrepUsageSnapshot(
                            FileCount: 0,
                            Connections: 0,
                            QueueWaitMs: 0,
                            FirstSegmentsMs: 0,
                            Par2Ms: 0,
                            RarMs: 0,
                            ProcessorsMs: 0,
                            LazyRarMounted: false,
                            FirstSegmentFallbacks: 0,
                            Providers: [],
                            LastStage: "probing",
                            HealthQualificationMs: _healthQualificationDurationMs.Value));
                    }
                    if (!startedOverlappedSample) healthProgress.Report(null);
                }
            }

            pendingQualificationTask = RunQualificationAsync();
            // Wait for Wave 1 (8-article canary) before starting prep so dead NZBs
            // fail fast before touching first-segments. Once Wave 1 passes, overlap
            // Wave 2 (or the remaining sampled check) with FetchFirstSegmentsStep.
            await Task.WhenAny(canaryPassedTcs.Task, pendingQualificationTask).ConfigureAwait(false);
            if (pendingQualificationTask.IsCompleted)
            {
                await pendingQualificationTask.ConfigureAwait(false);
                pendingQualificationTask = null;
            }
        }
        else
        {
            if (!useSampledHealthCheck) StartHealthPrewarm();
        }

        // step 1 -- get name and size of each nzb file
        var stepTimer = Stopwatch.StartNew();
        var rarPrep = configManager.IsLazyRarParsingEnabled()
            ? LazyRarProcessor.PlanFirstSegmentFetches(nzbFiles, blocklistedFiles)
            : null;
        var deferredRarVolumes = rarPrep?.DeferredVolumes ?? [];
        HashSet<NzbFile> deferredMultipartVolumes = [];
        if (deferredRarVolumes.Count == 0 &&
            !SevenZipProcessor.TryIdentifySingleContiguous7zArchive(
                nzbFiles, blocklistedFiles, out deferredMultipartVolumes))
        {
            MultipartMkvProcessor.TryIdentifySingleContiguousMultipartMkv(
                nzbFiles, blocklistedFiles, out deferredMultipartVolumes);
        }
        var probeDirectVideoSizes = !nzbFiles.Any(f =>
            f.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase));
        var prepFiles = FetchFirstSegmentsStep.SelectFilesForPrep(
            nzbFiles, blocklistedFiles, deferredRarVolumes, deferredMultipartVolumes);
        var part1Progress = progress
            .Scale(50, 100)
            .ToPercentage(nzbFiles.Count);
        var prepConnections = FetchFirstSegmentsStep.ResolveConcurrency(
            prepFiles.Count, configManager.GetMaxQueueConnections());
        var queuedMs = Math.Max(0, (long)(DateTime.Now - queueItem.CreatedAt).TotalMilliseconds);
        var usageBeforeFirstSegments = providerUsageTracker.Snapshot(queueItem.Id);
        var bytesBeforeFirstSegments = providerUsageTracker.SnapshotBytes(queueItem.Id);
        var attemptsBeforeFirstSegments = providerUsageTracker.SnapshotPrepAttempts(queueItem.Id);
        var failoversBeforeFirstSegments = providerUsageTracker.GetFailoverSaves(queueItem.Id);
        Log.Information(
            "queue-stage nzo={NzoId} job={JobName} stage=first-segments start " +
            "files={Files} skipped={Skipped} deferredRar={DeferredRar} deferredMultipart={DeferredMultipart} connections={Connections} queuedMs={QueuedMs} rarPrep={RarPrep}",
            queueItem.Id, queueItem.JobName, prepFiles.Count,
            nzbFiles.Count - prepFiles.Count, deferredRarVolumes.Count, deferredMultipartVolumes.Count, prepConnections, queuedMs,
            rarPrep?.Reason ?? "disabled");
        Par2RarPrep? hashPrep = null;
        List<FileDesc>? retainedDescriptors = null;
        Volatile.Write(ref firstSegmentsStarted, 1);
        List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> segments;
        using (providerUsageTracker.BeginByteCapture())
        using (providerUsageTracker.BeginPrepAttemptCapture())
        {
            try
            {
                FetchFirstSegmentsStep.NzbFileWithFirstSegment? fetchedIndex = null;
                if (rarPrep is not null && deferredRarVolumes.Count == 0 && deferredMultipartVolumes.Count == 0 &&
                    Par2RarPrep.FindIndex(prepFiles) is { } index && index.GetTotalYencodedSize() <= 1024 * 1024)
                {
                    var hashTimer = Stopwatch.StartNew();
                    fetchedIndex = (await FetchFirstSegmentsStep.FetchFirstSegments(
                        [index], usenetClient, configManager, firstSegmentsCts.Token).ConfigureAwait(false)).Single();
                    if (fetchedIndex.IndexBytes is not null ||
                        fetchedIndex.Header is { PartOffset: 0, PartSize: > 0 } header &&
                        header.PartSize <= fetchedIndex.First16KB?.Length)
                    {
                        retainedDescriptors = await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(
                            [fetchedIndex], usenetClient, firstSegmentsCts.Token).ConfigureAwait(false);
                        hashPrep = Par2RarPrep.Match(prepFiles, index, retainedDescriptors);
                    }
                    if (hashPrep is not null)
                    {
                        rarPrep = hashPrep.Plan;
                        deferredRarVolumes = rarPrep.DeferredVolumes;
                        prepFiles = prepFiles.Where(f => !deferredRarVolumes.Contains(f)).ToList();
                    }
                    prepConnections = FetchFirstSegmentsStep.ResolveConcurrency(
                        prepFiles.Count - 1, configManager.GetMaxQueueConnections());
                    Log.Information("queue-stage nzo={NzoId} stage=par2-first done ms={ElapsedMs} " +
                        "match={Match} files={Files} deferredRar={DeferredRar} connections={Connections}",
                        queueItem.Id, hashTimer.ElapsedMilliseconds, hashPrep?.Plan.Reason ?? "none",
                        prepFiles.Count, deferredRarVolumes.Count, prepConnections);
                }
                segments = await FetchFirstSegmentsStep.FetchFirstSegments(
                    fetchedIndex is null ? nzbFiles : nzbFiles.Where(f => f != fetchedIndex.NzbFile).ToList(),
                    usenetClient,
                    configManager,
                    firstSegmentsCts.Token,
                    part1Progress,
                    deferredRarVolumes.Count > 0 ? deferredRarVolumes : null,
                    probeDirectVideoSizes,
                    deferredMultipartVolumes.Count > 0 ? deferredMultipartVolumes : null).ConfigureAwait(false);
                if (fetchedIndex is not null)
                {
                    segments.Insert(nzbFiles.IndexOf(fetchedIndex.NzbFile), fetchedIndex);
                    part1Progress.Report(nzbFiles.Count);
                }
            }
            catch
            {
                if (pendingQualificationTask is not null)
                {
                    if (Volatile.Read(ref qualificationFailed) != 0 || pendingQualificationTask.IsFaulted)
                    {
                        // Propagate the qualification failure that cancelled first-segments.
                        await pendingQualificationTask.ConfigureAwait(false);
                    }
                    await qualificationCts.CancelAsync().ConfigureAwait(false);
                    try { await pendingQualificationTask.ConfigureAwait(false); }
                    catch { /* preserve the first-segments failure */ }
                    pendingQualificationTask = null;
                }
                var activeHealthTask = Volatile.Read(ref healthCheckTask);
                if (activeHealthTask is not null &&
                    (Volatile.Read(ref overlappedHealthFailed) != 0 || activeHealthTask.IsFaulted))
                {
                    // Propagate the overlapped sampled health failure that cancelled first-segments.
                    await activeHealthTask.ConfigureAwait(false);
                }
                var elapsedMs = stepTimer.ElapsedMilliseconds;
                var partialProviders = BuildPrepProviderStats(
                    usageBeforeFirstSegments,
                    providerUsageTracker.Snapshot(queueItem.Id),
                    bytesBeforeFirstSegments,
                    providerUsageTracker.SnapshotBytes(queueItem.Id),
                    attemptsBeforeFirstSegments,
                    providerUsageTracker.SnapshotPrepAttempts(queueItem.Id));
                var partialFallbacks = Math.Max(0,
                    providerUsageTracker.GetFailoverSaves(queueItem.Id) - failoversBeforeFirstSegments);
                _prepDurationMs = ToDurationMs(elapsedMs);
                providerUsageTracker.RecordPrepStats(new PrepUsageSnapshot(
                    prepFiles.Count, prepConnections, queuedMs, elapsedMs, 0, 0, 0,
                    false, partialFallbacks, partialProviders, "first-segments",
                    _healthQualificationDurationMs ?? 0));
                throw;
            }
            finally
            {
                firstSegmentsCompleted();
            }
        }
        if (pendingQualificationTask is not null)
        {
            await pendingQualificationTask.ConfigureAwait(false);
            pendingQualificationTask = null;
        }
        var msFirstSeg = stepTimer.ElapsedMilliseconds;
        var firstSegmentFileCount = prepFiles.Count;
        var firstSegmentConnections = prepConnections;
        var usageAfterFirstSegments = providerUsageTracker.Snapshot(queueItem.Id);
        var bytesAfterFirstSegments = providerUsageTracker.SnapshotBytes(queueItem.Id);
        var firstSegmentProviders = BuildPrepProviderStats(
            usageBeforeFirstSegments, usageAfterFirstSegments,
            bytesBeforeFirstSegments, bytesAfterFirstSegments,
            attemptsBeforeFirstSegments, providerUsageTracker.SnapshotPrepAttempts(queueItem.Id));
        var firstSegmentFallbacks = Math.Max(0,
            providerUsageTracker.GetFailoverSaves(queueItem.Id) - failoversBeforeFirstSegments);
        // The queue-row notice is live state, not a short-lived result summary.
        // Provider recovery details remain available in the persisted Watchdog
        // statistics after this stage completes.
        providerUsageTracker.ReportRecoveryNotice(null);
        string? recordedPrepStage = null;
        void RecordPrepProgress(string lastStage, long par2Ms = 0, long rarMs = 0,
            long processorsMs = 0, bool lazyRarMounted = false)
        {
            if (recordedPrepStage != lastStage)
            {
                recordedPrepStage = lastStage;
                progressActivity?.Invoke();
            }
            _prepDurationMs = ToDurationMs(msFirstSeg + par2Ms + rarMs + processorsMs);
            providerUsageTracker.RecordPrepStats(new PrepUsageSnapshot(
                firstSegmentFileCount, firstSegmentConnections, queuedMs, msFirstSeg, par2Ms, rarMs, processorsMs,
                lazyRarMounted, firstSegmentFallbacks, firstSegmentProviders, lastStage,
                _healthQualificationDurationMs ?? 0));
        }
        RecordPrepProgress("first-segments");
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=first-segments done ms={ElapsedMs} " +
            "files={Files} firstArticleEncodedBytes={EncodedBytes} retainedBytes={RetainedBytes}",
            queueItem.Id, queueItem.JobName, msFirstSeg, firstSegmentFileCount,
            prepFiles.Sum(f => (long)f.Segments[0].Bytes),
            segments.Sum(s => s.IndexBytes?.LongLength ?? s.First16KB?.LongLength ?? 0));
        stepTimer.Restart();
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=par2 start",
            queueItem.Id, queueItem.JobName);
        List<FileDesc> par2FileDescriptors;
        long msPar2;
        try
        {
            // A second, obfuscated index still needs normal multi-set discovery.
            par2FileDescriptors = retainedDescriptors is not null && segments.All(s =>
                s.NzbFile.GetSubjectFileName().EndsWith(".par2", StringComparison.OrdinalIgnoreCase) ||
                !Par2Recovery.Par2.HasPar2MagicBytes(s.First16KB))
                ? retainedDescriptors
                : await GetPar2FileDescriptorsStep.GetPar2FileDescriptors(
                    segments, usenetClient, ct).ConfigureAwait(false);
        }
        finally
        {
            msPar2 = stepTimer.ElapsedMilliseconds;
            RecordPrepProgress("par2", msPar2);
        }
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=par2 done ms={ElapsedMs}",
            queueItem.Id, queueItem.JobName, msPar2);
        var fileInfos = GetFileInfosStep.GetFileInfos(
            segments, par2FileDescriptors);

        async Task FetchDeferredFirstSegmentsAsync(string stageName, IReadOnlyCollection<NzbFile> deferredVolumes,
            long par2Ms, long rarMs)
        {
            var deferredTimer = Stopwatch.StartNew();
            var deferredList = deferredVolumes.ToList();
            var deferredConnections = FetchFirstSegmentsStep.ResolveConcurrency(
                deferredList.Count, configManager.GetMaxQueueConnections());
            var usageBeforeDeferred = providerUsageTracker.Snapshot(queueItem.Id);
            var bytesBeforeDeferred = providerUsageTracker.SnapshotBytes(queueItem.Id);
            var attemptsBeforeDeferred = providerUsageTracker.SnapshotPrepAttempts(queueItem.Id);
            var failoversBeforeDeferred = providerUsageTracker.GetFailoverSaves(queueItem.Id);
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage={Stage} start files={Files}",
                queueItem.Id, queueItem.JobName, stageName, deferredList.Count);
            List<FetchFirstSegmentsStep.NzbFileWithFirstSegment> fetchedDeferred;
            using (providerUsageTracker.BeginByteCapture())
            using (providerUsageTracker.BeginPrepAttemptCapture())
            {
                try
                {
                    fetchedDeferred = await FetchFirstSegmentsStep.FetchFirstSegments(
                        deferredList, usenetClient, configManager, ct).ConfigureAwait(false);
                }
                finally
                {
                    var deferredMs = deferredTimer.ElapsedMilliseconds;
                    msFirstSeg += deferredMs;
                    firstSegmentFileCount += deferredList.Count;
                    firstSegmentConnections = Math.Max(firstSegmentConnections, deferredConnections);
                    var deferredProviders = BuildPrepProviderStats(
                        usageBeforeDeferred, providerUsageTracker.Snapshot(queueItem.Id),
                        bytesBeforeDeferred, providerUsageTracker.SnapshotBytes(queueItem.Id),
                        attemptsBeforeDeferred, providerUsageTracker.SnapshotPrepAttempts(queueItem.Id));
                    firstSegmentProviders = MergePrepProviderStats(firstSegmentProviders, deferredProviders);
                    firstSegmentFallbacks += Math.Max(0,
                        providerUsageTracker.GetFailoverSaves(queueItem.Id) - failoversBeforeDeferred);
                    RecordPrepProgress(stageName, par2Ms, rarMs, lazyRarMounted: false);
                }
            }
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage={Stage} done ms={ElapsedMs}",
                queueItem.Id, queueItem.JobName, stageName, deferredTimer.ElapsedMilliseconds);
            var byNzbFile = fetchedDeferred.ToDictionary(x => x.NzbFile);
            for (var i = 0; i < segments.Count; i++)
            {
                if (byNzbFile.TryGetValue(segments[i].NzbFile, out var fetched))
                    segments[i] = fetched;
            }
            fileInfos = GetFileInfosStep.GetFileInfos(segments, par2FileDescriptors);
        }

        if (hashPrep is not null && !hashPrep.ConfirmProbes(fileInfos))
        {
            Log.Information("queue-stage nzo={NzoId} stage=par2-first fallback reason=probe-mismatch", queueItem.Id);
            await FetchDeferredFirstSegmentsAsync(
                "deferred-rar-first-segments", deferredRarVolumes, msPar2, rarMs: 0).ConfigureAwait(false);
            deferredRarVolumes = [];
        }

        if (deferredMultipartVolumes.Count > 0)
        {
            var expectedArchiveCount = deferredMultipartVolumes.Count + 2;
            var hasUnexpectedRar = fileInfos.Any(x => !deferredMultipartVolumes.Contains(x.NzbFile) && x.IsRar);
            var hasIntactMultipartGroup = GroupMultipartFiles(
                fileInfos.Where(x => GetGroupName(x) is "7z" or "multipart-mkv"))
                .Any(g => g.Count >= expectedArchiveCount);
            if (hasUnexpectedRar || !hasIntactMultipartGroup)
            {
                await FetchDeferredFirstSegmentsAsync(
                    "deferred-multipart-first-segments", deferredMultipartVolumes, msPar2, rarMs: 0)
                    .ConfigureAwait(false);
            }
        }
        stepTimer.Restart();

        // Try lazy mounting only if the probed volumes still belong to one
        // RAR group after yEnc and PAR2 name resolution. Unexpected RARs or
        // non-RAR probes require the deferred articles before processing.
        LazyRarProcessor.Result? lazyRarResult = null;
        DeferredRarPrefixWarmup? earlyWarmup = null;
        var rarFiles = fileInfos.Where(x => GetGroupName(x) == "rar").ToList();
        var rarFormat = GetRarFormatLabel(rarFiles);
        long msRar;
        try
        {
            if (rarPrep is not null && rarFiles.Count > 0)
            {
                Log.Information(
                    "queue-stage nzo={NzoId} job={JobName} stage=lazy-rar start files={Files} format={RarFormat}",
                    queueItem.Id, queueItem.JobName, rarFiles.Count, rarFormat);
                var lazyProc = new LazyRarProcessor(rarFiles, usenetClient, configManager, archivePassword, ct,
                    deferredRarVolumes.Count > 0 ? rarPrep.OrderedVolumes : null)
                {
                    OnEncryptedContinuations = isDirectStream && shouldCheckHealth && deferredRarVolumes.Count > 0
                        ? ids => earlyWarmup = DeferredRarPrefixWarmup.TryStart(
                            ids, Volatile.Read(ref healthCheckTask), usenetClient,
                            configManager.GetMaxQueueConnections(), ct, queueItem.Id)
                        : null
                };
                lazyRarResult = await lazyProc.ProcessAsync().ConfigureAwait(false) as LazyRarProcessor.Result;
            }
        }
        finally
        {
            if (lazyRarResult?.AesParams is null)
            {
                earlyWarmup?.Dispose();
                earlyWarmup = null;
            }
            msRar = stepTimer.ElapsedMilliseconds;
            RecordPrepProgress("rar", msPar2, msRar, lazyRarMounted: lazyRarResult is not null);
        }
        using var prefixWarmup = earlyWarmup;
        if (rarFiles.Count > 0)
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=lazy-rar done ms={ElapsedMs} mounted={Mounted} format={RarFormat}",
                queueItem.Id, queueItem.JobName, msRar, lazyRarResult is not null, rarFormat);

        // If lazy RAR fell back to eager (e.g. compressed/solid/multi-file, or
        // volume 0 wasn't actually RAR), fetch the deferred trailing volumes now
        // so eager RarProcessor has their full first-segment metadata.
        if (lazyRarResult is null && deferredRarVolumes.Count > 0)
        {
            await FetchDeferredFirstSegmentsAsync(
                "deferred-rar-first-segments", deferredRarVolumes, msPar2, msRar)
                .ConfigureAwait(false);
        }
        stepTimer.Restart();

        // step 2b -- per-file processing for everything else (and for the
        // rar group when lazy mounting was skipped or unsupported).
        var skipRarGroup = lazyRarResult is not null;
        var fileProcessors = GetFileProcessors(fileInfos, archivePassword, skipRarGroup, out var networkProcessorCount).ToList();
        var part2Progress = progress
            .Offset(50)
            .Scale(50, 100)
            .ToMultiProgress(fileProcessors.Count);
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=processors start processors={Processors}",
            queueItem.Id, queueItem.JobName, fileProcessors.Count);
        var processorConcurrency = GetProcessorConcurrency(configManager.GetMaxQueueConnections());

        var sampleCoversAllRequired = false;
        var priorOverlappedHealthTask = Volatile.Read(ref healthCheckTask);
        var hasPostPrepHealthWork = false;
        if (shouldCheckHealth)
        {
            var allRequiredArticles = GetRequiredHealthSegmentIds(fileInfos, blocklistedFiles);
            if (useSampledHealthCheck)
            {
                var nonRarVideos = fileInfos
                    .Where(x => !x.IsRar && FilenameUtil.IsVideoFile(x.FileName))
                    .Where(x => !BlocklistedFilePostProcessor.MatchesAnyPattern(x.FileName, blocklistedFiles))
                    .ToList();
                IReadOnlyList<string>? extraTailSegments = nonRarVideos.Count >= 2
                    ? nonRarVideos
                        .Where(x => x.NzbFile.Segments.Count > 1)
                        .Select(x => x.NzbFile.Segments[^1].MessageId)
                        .ToList()
                    : null;
                var coveredPrePrepIds = overlappedPrePrepSampleIds ?? verifiedPrePrepSegmentIds;
                var samplePlan = SelectSampledHealthSegmentIds(
                    allRequiredArticles,
                    sampledTargetCount,
                    coveredPrePrepIds,
                    extraTailSegments);
                articlesToCheck = samplePlan.RemainingToCheck.ToList();
                sampleCoversAllRequired = samplePlan.CoversAllRequired;
                if (articlesToCheck.Count == 0 && priorOverlappedHealthTask is null)
                {
                    if (samplePlan.SampleCount > 0)
                        providerUsageTracker.CompleteHealthCheck(samplePlan.SampleCount, 0);
                    completedHealthCheck = true;
                    checkedFullHealth = sampleCoversAllRequired;
                    _fullHealthVerified = sampleCoversAllRequired;
                    _healthDurationMs = 0;
                    _healthWaitDurationMs = 0;
                    Log.Information(
                        "queue-stage nzo={NzoId} job={JobName} stage=health done mode=sampled " +
                        "articles={SampleCount} totalArticles={TotalArticles} verifiedPrePrep={VerifiedPrePrep} ms=0 waitMs=0",
                        queueItem.Id, queueItem.JobName, samplePlan.SampleCount,
                        allRequiredArticles.Count, samplePlan.SampleCount);
                }
                else if (articlesToCheck.Count > 0)
                {
                    hasPostPrepHealthWork = true;
                }
            }
            else if (priorOverlappedHealthTask is null)
            {
                articlesToCheck = allRequiredArticles;
                hasPostPrepHealthWork = allRequiredArticles.Count > 0;
                sampleCoversAllRequired = hasPostPrepHealthWork;
            }
        }

        // File processors and health checks share provider pools. Wait for
        // processors that actually require NNTP work before starting STAT;
        // metadata-only FileProcessors whose sizes are already known do no I/O.
        var needsPostPrepHealthCheck = shouldCheckHealth && hasPostPrepHealthWork && !completedHealthCheck;
        var deferHealthCheck = needsPostPrepHealthCheck &&
            ShouldDeferHealthCheck(networkProcessorCount, processorConcurrency);

        if (needsPostPrepHealthCheck && !deferHealthCheck)
            StartHealthCheck("processors", priorOverlappedHealthTask);

        async Task CancelAndDrainActiveHealthCheckAsync()
        {
            await healthCts.CancelAsync().ConfigureAwait(false);
            if (healthCheckTask is not null)
            {
                try
                {
                    await healthCheckTask.ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the processor exception that caused the cancellation.
                }
                finally
                {
                    _healthDurationMs = ToDurationMs(healthTimer?.ElapsedMilliseconds ?? 0);
                }
            }
        }

        List<BaseProcessor.Result?> fileProcessingResultsAll;
        try
        {
            fileProcessingResultsAll = await BoundedTaskGroup.RunAsync(
                fileProcessors,
                (createProcessor, processorToken) => createProcessor(processorToken)
                    .ProcessAsync(part2Progress.SubProgress),
                processorConcurrency,
                ct).ConfigureAwait(false);
        }
        catch
        {
            RecordPrepProgress("processors", msPar2, msRar, stepTimer.ElapsedMilliseconds,
                lazyRarResult is not null);
            await CancelAndDrainActiveHealthCheckAsync().ConfigureAwait(false);
            throw;
        }

        var fileProcessingResults = fileProcessingResultsAll
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();
        if (lazyRarResult is not null) fileProcessingResults.Add(lazyRarResult);

        // Expand one level of stored (m0), non-solid, unencrypted nested RAR sets
        // during preparation (before post-prep full health checks and _preparationCompleted)
        // so inner header reads do not contend with STAT health pools and retain prep failure semantics.
        NestedRarExpansionOutcome nestedRarOutcome;
        try
        {
            var nestedTimer = Stopwatch.StartNew();
            nestedRarOutcome = await NestedRarExpansionStep.ExpandAsync(
                fileProcessingResults, usenetClient, ct).ConfigureAwait(false);
            fileProcessingResults = nestedRarOutcome.Results;
            if (nestedRarOutcome.ExpandedFileCount > 0 || nestedRarOutcome.SkipReasons.Count > 0)
            {
                Log.Information(
                    "queue-stage nzo={NzoId} job={JobName} stage=nested-rar done ms={ElapsedMs} expanded={Expanded} consumed={Consumed} skipped={Skipped}",
                    queueItem.Id, queueItem.JobName, nestedTimer.ElapsedMilliseconds,
                    nestedRarOutcome.ExpandedFileCount, nestedRarOutcome.ConsumedSegmentCount,
                    nestedRarOutcome.SkipReasons.Count);
            }
        }
        catch
        {
            RecordPrepProgress("processors", msPar2, msRar, stepTimer.ElapsedMilliseconds,
                lazyRarResult is not null);
            await CancelAndDrainActiveHealthCheckAsync().ConfigureAwait(false);
            throw;
        }

        var msProcessors = stepTimer.ElapsedMilliseconds;
        RecordPrepProgress("processors", msPar2, msRar, msProcessors, lazyRarResult is not null);
        // Lazy archive mounting can leave no file processors to report the
        // second half of prep progress. Prep is nevertheless complete here,
        // so always publish its terminal state before waiting on health.
        progress.Report(100);
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=processors done ms={ElapsedMs} results={Results}",
            queueItem.Id, queueItem.JobName, msProcessors, fileProcessingResults.Count);
        stepTimer.Restart();

        if (deferHealthCheck) StartHealthCheck("none", priorOverlappedHealthTask);
        using var cachedRarWarmup = prefixWarmup is null ? CachedRarHeaderWarmup.TryStart(
            lazyRarResult, healthCheckTask, ct, queueItem.Id) : null;
        if (isDirectStream)
        {
            var directVideos = fileProcessingResults
                .OfType<FileProcessor.Result>()
                .Where(r => r.NzbFile.Segments.Count > 1 && FilenameUtil.IsVideoFile(r.FileName))
                .ToList();
            if (directVideos.Count is >= 1 and <= 2)
            {
                foreach (var video in directVideos)
                    FetchFirstSegmentsStep.TrySeedSegmentInBackground(
                        usenetClient, video.NzbFile.Segments[^1].MessageId);
            }
            if (lazyRarResult?.UniformCompleteFileParts is { Length: > 0 } uniformParts)
            {
                var lastPartSegments = uniformParts[^1].SegmentIds;
                if (lastPartSegments.Length > 0)
                    FetchFirstSegmentsStep.TrySeedSegmentInBackground(usenetClient, lastPartSegments[^1]);
            }
            var sevenZipVideos = fileProcessingResults
                .OfType<SevenZipProcessor.Result>()
                .SelectMany(r => r.SevenZipFiles)
                .Where(f => FilenameUtil.IsVideoFile(f.PathWithinArchive) &&
                            f.DavMultipartFileMeta.FileParts.Length > 0)
                .ToList();
            if (sevenZipVideos.Count is >= 1 and <= 2)
            {
                foreach (var video in sevenZipVideos)
                {
                    var lastPartSegments = video.DavMultipartFileMeta.FileParts[^1].SegmentIds;
                    if (lastPartSegments.Length > 0)
                        FetchFirstSegmentsStep.TrySeedSegmentInBackground(usenetClient, lastPartSegments[^1]);
                }
            }
            var multipartMkvVideos = fileProcessingResults
                .OfType<MultipartMkvProcessor.Result>()
                .Where(r => r.Parts.Count > 0)
                .ToList();
            if (multipartMkvVideos.Count is >= 1 and <= 2)
            {
                foreach (var video in multipartMkvVideos)
                {
                    var lastPartSegments = video.Parts[^1].SegmentIds;
                    if (lastPartSegments.Length > 0)
                        FetchFirstSegmentsStep.TrySeedSegmentInBackground(usenetClient, lastPartSegments[^1]);
                }
            }
            var nestedRarVideos = fileProcessingResults
                .OfType<NestedRarResult>()
                .SelectMany(r => r.Files)
                .Where(f => FilenameUtil.IsVideoFile(f.PathWithinArchive) && f.FileParts.Length > 0)
                .ToList();
            if (nestedRarVideos.Count is >= 1 and <= 2)
            {
                foreach (var video in nestedRarVideos)
                {
                    var lastPartSegments = video.FileParts[^1].SegmentIds;
                    if (lastPartSegments.Length > 0)
                        FetchFirstSegmentsStep.TrySeedSegmentInBackground(usenetClient, lastPartSegments[^1]);
                }
            }
        }
        // Preparation provider failures go straight to Watchdog. Only failures
        // observed from the subsequent health phase retain the bounded queue
        // retry policy.
        _preparationCompleted = true;
        var healthWaitTimer = Stopwatch.StartNew();
        if (healthCheckTask is not null)
        {
            try
            {
                var completeParts = await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
                    healthCheckTask,
                    cachedRarWarmup,
                    ct,
                    CachedRarHeaderWarmup.DefaultPostHealthEvidenceGrace).ConfigureAwait(false);
                if (lazyRarResult is not null && completeParts is not null)
                    lazyRarResult.CompleteFileParts = completeParts;
                completedHealthCheck = true;
                checkedFullHealth = sampleCoversAllRequired;
                _fullHealthVerified = sampleCoversAllRequired;
            }
            catch
            {
                RecordPrepProgress("health", msPar2, msRar, msProcessors, lazyRarResult is not null);
                throw;
            }
            finally
            {
                _healthDurationMs = ToDurationMs(healthTimer?.ElapsedMilliseconds ?? 0);
                _healthWaitDurationMs = ToDurationMs(healthWaitTimer.ElapsedMilliseconds);
            }
        }
        var msHealthWait = healthWaitTimer.ElapsedMilliseconds;
        var msHealth = healthTimer?.ElapsedMilliseconds ?? 0;
        _prepDurationMs = ToDurationMs(msFirstSeg + msPar2 + msRar + msProcessors);
        if (completedHealthCheck && lazyRarResult is not null && prefixWarmup is not null)
            lazyRarResult.PrefetchedPrefixes = prefixWarmup.TakeCompleted();
        _healthDurationMs = completedHealthCheck && healthCheckTask is not null ? ToDurationMs(msHealth) : _healthDurationMs;
        _healthWaitDurationMs = completedHealthCheck && healthCheckTask is not null ? ToDurationMs(msHealthWait) : _healthWaitDurationMs;
        if (completedHealthCheck && healthCheckTask is not null)
        {
            var statRate = msHealth > 0
                ? (int)Math.Round(healthArticleCount * 1000d / msHealth)
                : healthArticleCount;
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=health done mode={Mode} ms={ElapsedMs} waitMs={WaitMs} " +
                "rate={StatRate}stat/s",
                queueItem.Id, queueItem.JobName, useSampledHealthCheck ? "sampled" : "full",
                msHealth, msHealthWait, statRate);
        }
        stepTimer.Stop();

        Log.Information(
            "play-timing nzo={NzoId} files={Files} firstSeg={FirstSeg}ms par2={Par2}ms rar={Rar}ms " +
            "processors={Processors}ms health={Health}ms healthWait={HealthWait}ms",
            queueItem.Id, nzbFiles.Count, msFirstSeg, msPar2, msRar, msProcessors, msHealth, msHealthWait);

        // update the database
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=database start",
            queueItem.Id, queueItem.JobName);
        RecordPrepProgress("import", msPar2, msRar, msProcessors, lazyRarResult is not null);
        await MarkQueueItemCompleted(startTime, error: null, async () =>
        {
            var categoryFolder = await GetOrCreateCategoryFolder().ConfigureAwait(false);
            var mountFolder = await CreateMountFolder(categoryFolder, existingMountFolder, duplicateNzbBehavior)
                .ConfigureAwait(false);
            var recheckDays = HealthCheckOptions.Read(configManager).RecheckIntervalDays;
            new RarAggregator(dbClient, mountFolder, checkedFullHealth, recheckDays,
                allowCompleteLazyMap: completedHealthCheck).UpdateDatabase(fileProcessingResults);
            new FileAggregator(dbClient, mountFolder, checkedFullHealth, recheckDays).UpdateDatabase(fileProcessingResults);
            new SevenZipAggregator(dbClient, mountFolder, checkedFullHealth, recheckDays).UpdateDatabase(fileProcessingResults);
            new MultipartMkvAggregator(dbClient, mountFolder, checkedFullHealth, recheckDays).UpdateDatabase(fileProcessingResults);

            // Match the original names used by the health plan. Otherwise a
            // second excluded sample.mkv could reappear as sample (2).mkv.
            new BlocklistedFilePostProcessor(configManager, dbClient).RemoveBlocklistedFiles();
            new RenameDuplicatesPostProcessor(dbClient).RenameDuplicates();

            // validate video files found
            if (configManager.IsEnsureImportableVideoEnabled())
            {
                var nestedFailureReason = nestedRarOutcome.FormatNoImportableVideoFailureMessage();
                new EnsureImportableVideoValidator(dbClient, nestedFailureReason).ThrowIfValidationFails();
            }

            // create strm files, if necessary
            if (configManager.GetImportStrategy() == "strm")
                await new CreateStrmFilesPostProcessor(configManager, dbClient).CreateStrmFilesAsync()
                    .ConfigureAwait(false);

            return mountFolder;
        }).ConfigureAwait(false);
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=database done",
            queueItem.Id, queueItem.JobName);
    }

    internal static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        return cancellationToken.IsCancellationRequested &&
               exception.IsCancellationException();
    }

    internal static string BuildQueueItemStatusMessage(
        Guid queueItemId, string status, string? error = null) =>
        error is null
            ? $"{queueItemId}|{status}"
            : $"{queueItemId}|{status}|{error}";

    internal static async Task CancelAndObserveWarmupAsync(
        Task warmupTask,
        CancellationTokenSource warmupCancellation,
        string jobName,
        TimeSpan? cleanupGrace = null)
    {
        if (!warmupTask.IsCompleted)
        {
            await warmupCancellation.CancelAsync().ConfigureAwait(false);
            var grace = cleanupGrace ?? HealthWarmupCleanupGrace;
            if (await Task.WhenAny(warmupTask, Task.Delay(grace)).ConfigureAwait(false) != warmupTask)
            {
                Log.Debug(
                    "Health connection warmup cleanup exceeded {GraceMs}ms for {JobName}; " +
                    "observing late completion without blocking the queue.",
                    grace.TotalMilliseconds, jobName);
                _ = ObserveLateWarmupCompletionAsync(warmupTask);
                return;
            }
        }

        try
        {
            await warmupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (warmupCancellation.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            Log.Debug(e, "Health connection warmup cleanup failed for {JobName}.", jobName);
        }
    }

    private sealed class HealthWarmupLifetime(
        CancellationTokenSource cancellation,
        Func<Task> task,
        string jobName) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            return new ValueTask(CancelAndObserveWarmupAsync(
                task(), cancellation, jobName));
        }
    }

    private sealed class HealthCheckLifetime(
        CancellationTokenSource cancellation,
        Func<Task?> task) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            var current = task();
            if (current is null) return;

            if (!current.IsCompleted)
                await cancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await current.ConfigureAwait(false);
            }
            catch
            {
                // Cleanup only: the normal completion path observes and reports
                // health failures. Here a prep failure is already unwinding and
                // must remain the error shown to the user.
            }
        }
    }

    private static async Task PrewarmHealthConnectionsDuringPrepAsync(
        IQueueConnectionWarmer connectionWarmer,
        int connectionDemand,
        QueueItem queueItem,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=health-prewarm start",
            queueItem.Id, queueItem.JobName);
        try
        {
            await connectionWarmer.PrewarmHealthCheckAsync(
                    connectionDemand, cancellationToken)
                .ConfigureAwait(false);
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=health-prewarm done ms={ElapsedMs}",
                queueItem.Id, queueItem.JobName, timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Debug("Health connection prewarm cancelled for {JobName}.", queueItem.JobName);
        }
        catch (Exception e)
        {
            Log.Debug(e, "Health connection prewarm failed for {JobName}.", queueItem.JobName);
        }
    }

    internal static async Task RunHealthCheckAfterWarmupAsync(
        Task warmupTask,
        CancellationTokenSource warmupCancellation,
        CancellationToken operationCancellation,
        Func<Task> runHealthCheck,
        Action? onGraceExpired = null,
        TimeSpan? handoffGrace = null)
    {
        if (!warmupTask.IsCompleted)
        {
            var grace = handoffGrace ?? DefaultHealthWarmupHandoffGrace;
            var graceTask = Task.Delay(grace, operationCancellation);
            if (await Task.WhenAny(warmupTask, graceTask).ConfigureAwait(false) != warmupTask)
            {
                onGraceExpired?.Invoke();
                operationCancellation.ThrowIfCancellationRequested();
                // Foreground health owns connection scheduling after the handoff.
                // Cancellation prevents another speculative worker from starting;
                // a provider that is already finishing setup is observed separately
                // and may still publish a useful lane.
                await warmupCancellation.CancelAsync().ConfigureAwait(false);
                _ = ObserveLateWarmupCompletionAsync(warmupTask);
                await runHealthCheck().ConfigureAwait(false);
                return;
            }
        }

        try
        {
            await warmupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            warmupCancellation.IsCancellationRequested &&
            !operationCancellation.IsCancellationRequested)
        {
            // Cleanup may have stopped speculative setup after foreground health.
        }

        operationCancellation.ThrowIfCancellationRequested();
        await runHealthCheck().ConfigureAwait(false);
    }

    private static async Task ObserveLateWarmupCompletionAsync(Task warmupTask)
    {
        try
        {
            await warmupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected after the foreground handoff.
        }
        catch (Exception e)
        {
            Log.Debug(e, "Late health connection warmup cleanup failed.");
        }
    }

    private static async Task PrewarmPrimaryHealthConnectionsAfterPrepAsync(
        IQueueConnectionWarmer connectionWarmer,
        int connectionDemand,
        QueueItem queueItem,
        CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        Log.Information("queue-stage nzo={NzoId} job={JobName} stage=primary-health-prewarm start",
            queueItem.Id, queueItem.JobName);
        try
        {
            await connectionWarmer.PrewarmPrimaryHealthCheckAsync(
                    connectionDemand, cancellationToken)
                .ConfigureAwait(false);
            Log.Information(
                "queue-stage nzo={NzoId} job={JobName} stage=primary-health-prewarm done ms={ElapsedMs}",
                queueItem.Id, queueItem.JobName, timer.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Debug("Primary health connection prewarm cancelled for {JobName}.", queueItem.JobName);
        }
        catch (Exception e)
        {
            Log.Debug(e, "Primary health connection prewarm failed for {JobName}.", queueItem.JobName);
        }
    }

    internal static bool IsDirectStreamQueueItem(string? category, string? submissionSource) =>
        string.Equals(submissionSource, SabRequestSource.StreamingSubmissionSource, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(category, HistoryCategoryClassifier.StreamingMovieCategory, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(category, HistoryCategoryClassifier.StreamingSeriesCategory, StringComparison.OrdinalIgnoreCase);

    internal static List<string> GetRequiredHealthSegmentIds(
        IEnumerable<GetFileInfosStep.FileInfo> fileInfos,
        HashSet<string> blocklistedFiles) => fileInfos
        // An archive or split MKV is processed even when its source name is
        // blocklisted. The blocklist applies to the resulting member names.
        .Where(x => GetGroupName(x) != "other" ||
            (FilenameUtil.IsVideoFile(x.FileName) &&
             !BlocklistedFilePostProcessor.MatchesAnyPattern(Path.GetFileName(x.FileName), blocklistedFiles)))
        .SelectMany(x => x.NzbFile.GetSegmentIds())
        .ToList();

    internal readonly record struct SampledHealthPlan(
        IReadOnlyList<string> RemainingToCheck,
        int SampleCount,
        bool CoversAllRequired);

    internal static SampledHealthPlan SelectSampledHealthSegmentIds(
        IReadOnlyList<string> requiredSegmentIds,
        int targetCount,
        IReadOnlySet<string>? alreadyVerifiedIds = null,
        IReadOnlyList<string>? extraRequiredSegmentIds = null)
    {
        var total = requiredSegmentIds.Count;
        if (total == 0)
            return new SampledHealthPlan([], 0, false);

        var selectedCount = Math.Min(Math.Max(1, targetCount), total);
        var coversAllRequired = total <= selectedCount;
        var remaining = new List<string>(selectedCount + (extraRequiredSegmentIds?.Count ?? 0));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lastIndex = -1;
        var sampleCount = 0;

        for (var i = 0; i < selectedCount; i++)
        {
            var index = selectedCount == 1
                ? 0
                : (int)((long)i * (total - 1) / (selectedCount - 1));
            if (index == lastIndex) continue;
            lastIndex = index;
            sampleCount++;

            var segmentId = requiredSegmentIds[index];
            if (!seen.Add(segmentId)) continue;
            if (alreadyVerifiedIds is not null && alreadyVerifiedIds.Contains(segmentId)) continue;
            remaining.Add(segmentId);
        }

        if (extraRequiredSegmentIds is not null)
        {
            for (var i = 0; i < extraRequiredSegmentIds.Count; i++)
            {
                var segmentId = extraRequiredSegmentIds[i];
                if (string.IsNullOrEmpty(segmentId) || !seen.Add(segmentId)) continue;
                sampleCount++;
                if (alreadyVerifiedIds is not null && alreadyVerifiedIds.Contains(segmentId)) continue;
                remaining.Add(segmentId);
            }
        }

        return new SampledHealthPlan(remaining, sampleCount, coversAllRequired);
    }

    internal static IReadOnlyList<string> SelectAlignedHealthAdmissionSegmentIds(
        IReadOnlyList<string> sampledGridSegmentIds,
        int admissionCount)
    {
        if (sampledGridSegmentIds.Count == 0 || admissionCount <= 0) return [];
        return SelectSampledHealthSegmentIds(sampledGridSegmentIds, admissionCount).RemainingToCheck;
    }

    internal static IReadOnlyList<string> SelectHealthPrimeSegmentIds(
        IReadOnlyList<NzbFile> files,
        int targetCount,
        HashSet<string>? blocklistedFiles = null)
    {
        // Only identifiable retained media can safely reject a job before prep.
        // Unknown/obfuscated files are qualified by the full check after prep
        // resolves their names; known junk and recovery files never gate admission.
        files = files
            .Where(file => FilenameUtil.IsImportantFileType(file.GetSubjectFileName()))
            .Where(file => blocklistedFiles is null ||
                !BlocklistedFilePostProcessor.MatchesAnyPattern(file.GetSubjectFileName(), blocklistedFiles))
            .ToList();

        var total = files.Sum(file => (long)file.Segments.Count);
        var selectedCount = (int)Math.Min(Math.Max(0, targetCount), total);
        if (selectedCount == 0) return [];

        var selectedIndexes = selectedCount == 1
            ? [0L]
            : Enumerable.Range(0, selectedCount)
                .Select(index => (long)index * (total - 1) / (selectedCount - 1))
                .Distinct()
                .ToArray();
        var result = new List<string>(selectedIndexes.Length);
        var articleIndex = 0L;
        var selectedIndex = 0;
        foreach (var file in files)
        foreach (var segment in file.Segments)
        {
            if (articleIndex == selectedIndexes[selectedIndex])
            {
                result.Add(segment.MessageId);
                selectedIndex++;
                if (selectedIndex == selectedIndexes.Length) return result;
            }
            articleIndex++;
        }

        return result;
    }

    private List<Func<CancellationToken, BaseProcessor>> GetFileProcessors
    (
        List<GetFileInfosStep.FileInfo> fileInfos,
        string? archivePassword,
        bool skipRarGroup,
        out int networkProcessorCount
    )
    {
        var processors = new List<Func<CancellationToken, BaseProcessor>>();
        networkProcessorCount = 0;
        var blocklistedFiles = configManager.GetBlocklistedFiles();
        var groups = fileInfos
            .GroupBy(GetGroupName);

        foreach (var group in groups)
        {
            if (group.Key == "7z")
                foreach (var archive in GroupMultipartFiles(group))
                {
                    networkProcessorCount++;
                    processors.Add(processorToken => new SevenZipProcessor(archive, usenetClient, configManager, archivePassword, processorToken));
                }

            else if (group.Key == "rar")
            {
                if (skipRarGroup) continue;
                foreach (var fileInfo in group)
                {
                    networkProcessorCount++;
                    processors.Add(processorToken => new RarProcessor(fileInfo, usenetClient, archivePassword, processorToken));
                }
            }

            else if (group.Key == "multipart-mkv")
                foreach (var video in GroupMultipartFiles(group))
                {
                    if (video.Any(file => !file.FileSize.HasValue)) networkProcessorCount++;
                    processors.Add(processorToken => new MultipartMkvProcessor(video, usenetClient, processorToken, configManager.GetMaxQueueConnections()));
                }

            else if (group.Key == "other")
                foreach (var fileInfo in group)
                    if (ShouldProcessNonArchiveFile(fileInfo.FileName, blocklistedFiles))
                    {
                        if (!fileInfo.FileSize.HasValue) networkProcessorCount++;
                        processors.Add(processorToken => new FileProcessor(fileInfo, usenetClient, processorToken));
                    }
        }

        return processors;
    }

    internal static IEnumerable<List<GetFileInfosStep.FileInfo>> GroupMultipartFiles(
        IEnumerable<GetFileInfosStep.FileInfo> fileInfos) => fileInfos
        .GroupBy(file => Regex.Replace(file.FileName, @"\.\d+$", ""), StringComparer.OrdinalIgnoreCase)
        .Select(group => group.ToList());

    internal static bool ShouldProcessNonArchiveFile(
        string fileName,
        HashSet<string> blocklistedFiles)
    {
        // Important files retain their existing processing path. For everything
        // else, avoid fetching metadata for files that would be removed by the
        // blocklist immediately after aggregation. PAR2 inspection/deobfuscation
        // has already completed before this method is reached.
        return FilenameUtil.IsImportantFileType(fileName)
               || !BlocklistedFilePostProcessor.MatchesAnyPattern(fileName, blocklistedFiles);
    }

    private static string GetGroupName(GetFileInfosStep.FileInfo x) =>
        FilenameUtil.Is7zFile(x.FileName) ? "7z"
        : x.IsRar || FilenameUtil.IsRarFile(x.FileName) ? "rar"
        : FilenameUtil.IsMultipartMkv(x.FileName) ? "multipart-mkv"
        : "other";

    private static string GetRarFormatLabel(IEnumerable<GetFileInfosStep.FileInfo> rarFiles)
    {
        var formats = rarFiles
            .Select(x => x.RarFormat)
            .Where(x => x is not null)
            .Distinct()
            .Order()
            .ToArray();

        return formats.Length switch
        {
            0 => "unknown",
            1 => formats[0]!,
            _ => string.Join('+', formats),
        };
    }

    internal static int GetProcessorConcurrency(int maxQueueConnections) =>
        Math.Min(maxQueueConnections + 5, 128);

    private async Task<DavItem?> GetMountFolder()
    {
        var query = from mountFolder in dbClient.Ctx.Items
            join categoryFolder in dbClient.Ctx.Items on mountFolder.ParentId equals categoryFolder.Id
            where mountFolder.Name == queueItem.JobName
                  && mountFolder.ParentId != null
                  && categoryFolder.Name == queueItem.Category
                  && categoryFolder.ParentId == DavItem.ContentFolder.Id
            select mountFolder;

        return await query.FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private async Task<DavItem> GetOrCreateCategoryFolder()
    {
        // if the category item already exists, return it
        var categoryFolder = await dbClient.GetDirectoryChildAsync(
            DavItem.ContentFolder.Id, queueItem.Category, ct).ConfigureAwait(false);
        if (categoryFolder is not null)
            return categoryFolder;

        // otherwise, create it
        categoryFolder = DavItem.New(
            id: Guid.NewGuid(),
            parent: DavItem.ContentFolder,
            name: queueItem.Category,
            fileSize: null,
            type: DavItem.ItemType.Directory,
            subType: DavItem.ItemSubType.Directory,
            releaseDate: null,
            lastHealthCheck: null,
            historyItemId: null,
            fileBlobId: null
        );
        dbClient.Ctx.Items.Add(categoryFolder);
        return categoryFolder;
    }

    private Task<DavItem> CreateMountFolder
    (
        DavItem categoryFolder,
        DavItem? existingMountFolder,
        string duplicateNzbBehavior
    )
    {
        if (existingMountFolder is not null && duplicateNzbBehavior == "increment")
            return IncrementMountFolder(categoryFolder);

        var mountFolder = DavItem.New(
            id: Guid.NewGuid(),
            parent: categoryFolder,
            name: queueItem.JobName,
            fileSize: null,
            type: DavItem.ItemType.Directory,
            subType: DavItem.ItemSubType.Directory,
            releaseDate: null,
            lastHealthCheck: null,
            historyItemId: queueItem.Id,
            fileBlobId: null
        );
        dbClient.Ctx.Items.Add(mountFolder);
        return Task.FromResult(mountFolder);
    }

    private async Task<DavItem> IncrementMountFolder(DavItem categoryFolder)
    {
        for (var i = 2; i < 100; i++)
        {
            var name = $"{queueItem.JobName} ({i})";
            var existingMountFolder =
                await dbClient.GetDirectoryChildAsync(categoryFolder.Id, name, ct).ConfigureAwait(false);
            if (existingMountFolder is not null) continue;

            var mountFolder = DavItem.New(
                id: Guid.NewGuid(),
                parent: categoryFolder,
                name: name,
                fileSize: null,
                type: DavItem.ItemType.Directory,
                subType: DavItem.ItemSubType.Directory,
                releaseDate: null,
                lastHealthCheck: null,
                historyItemId: queueItem.Id,
                fileBlobId: null
            );
            dbClient.Ctx.Items.Add(mountFolder);
            return mountFolder;
        }

        throw new Exception("Duplicate nzb with more than 100 existing copies.");
    }

    private HistoryItem CreateHistoryItem(DavItem? mountFolder, DateTime jobStartTime, string? errorMessage = null)
    {
        return new HistoryItem()
        {
            Id = queueItem.Id,
            CreatedAt = DateTime.Now,
            FileName = queueItem.FileName,
            JobName = queueItem.JobName,
            Category = queueItem.Category,
            DownloadStatus = errorMessage == null
                ? HistoryItem.DownloadStatusOption.Completed
                : HistoryItem.DownloadStatusOption.Failed,
            TotalSegmentBytes = queueItem.TotalSegmentBytes,
            DownloadTimeSeconds = (int)(DateTime.Now - jobStartTime).TotalSeconds,
            PrepDurationMs = _prepDurationMs,
            HealthDurationMs = _healthDurationMs,
            HealthWaitDurationMs = _healthWaitDurationMs,
            FailMessage = errorMessage,
            DownloadDirId = mountFolder?.Id,
            NzbBlobId = queueItem.Id,
            IndexerName = queueItem.IndexerName,
            ContentGroupKey = queueItem.ContentGroupKey,
            SubmissionSource = queueItem.SubmissionSource,
        };
    }

    private async Task MarkQueueItemCompleted
    (
        DateTime startTime,
        string? error = null,
        Func<Task<DavItem?>>? databaseOperations = null
    )
    {
        if (error is not null)
        {
            // A terminal failure is distinct from a retry backoff. Publish the
            // failed state before moving the item into History so the queue does
            // not briefly imply that a definitively bad NZB is waiting to retry.
            await websocketManager.SendMessage(
                    WebsocketTopic.QueueItemStatus,
                    BuildQueueItemStatusMessage(queueItem.Id, "Failed", error))
                .ConfigureAwait(false);
        }

        dbClient.Ctx.ClearChangeTracker();
        var mountFolder = databaseOperations != null ? await databaseOperations.Invoke().ConfigureAwait(false) : null;
        var historyItem = CreateHistoryItem(mountFolder, startTime, error);
        var configuredProviders = configManager.GetUsenetProviderConfig().Providers;
        var providerUsage = ProviderUsageTracker.ToDisplayHosts(
            providerUsageTracker.Snapshot(queueItem.Id), configuredProviders);
        var nicknamesByHost = configuredProviders
            .Where(p => !string.IsNullOrWhiteSpace(p.Nickname))
            .GroupBy(p => p.Host, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Nickname, StringComparer.OrdinalIgnoreCase);
        var historySlot = GetHistoryResponse.HistorySlot.FromHistoryItem(
            historyItem, mountFolder, configManager, providerUsage, nicknamesByHost);
        if (error is null && _fullHealthVerified)
        {
            // Arr may pick a different title before recovery can correlate its new
            // download ID. Record every verified download atomically with SAB completion.
            dbClient.Ctx.HealthRecoveryDownloadVerifications.Add(new HealthRecoveryDownloadVerification
            {
                DownloadId = queueItem.Id.ToString(),
                VerifiedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
        }
        if (error is null && _fullHealthVerified
            && HealthRecoveryService.TryGetRunId(queueItem.SubmissionSource, out var recoveryRunId))
        {
            // Persist verification before SAB completion can trigger Arr import.
            await HealthRecoveryService.RecordVerificationAsync(dbClient.Ctx, recoveryRunId, queueItem.Id, ct)
                .ConfigureAwait(false);
        }
        dbClient.Ctx.QueueItems.Remove(queueItem);
        dbClient.Ctx.HistoryItems.Add(historyItem);
        await dbClient.Ctx.SaveChangesAsync(ct).ConfigureAwait(false);
        onItemCommitted?.Invoke();
        _ = websocketManager.SendMessage(WebsocketTopic.QueueItemRemoved, queueItem.Id.ToString());
        _ = websocketManager.SendMessage(WebsocketTopic.HistoryItemAdded, historySlot.ToJson());
        _ = DavDatabaseContext.RcloneVfsForget(["/nzbs"]);
        _ = RefreshMonitoredDownloads();
        RecordWatchdogAttemptIfExternal(startTime, error, providerUsage);
        retryAttempts.TryRemove(queueItem.Id, out _);
        unverifiableAttempts.TryRemove(queueItem.Id, out _);
    }

    // Emits a Watchdog attempt entry for queue items that didn't come through
    // ProfilePlayController (which writes its own attempts already). Lets users
    // see third-party SAB-compatible client / Sonarr enqueues with provider attribution
    // on the /watchdog page.
    private void RecordWatchdogAttemptIfExternal(
        DateTime startTime,
        string? error,
        IReadOnlyDictionary<string, long> providerUsage)
    {
        if (sourceTracker.ConsumeIsProfileFlow(queueItem.Id)) return;
        if (!configManager.IsPlaybackWatchdogEnabled()) return;

        var attemptedAt = new DateTimeOffset(startTime.ToUniversalTime(), TimeSpan.Zero);
        var durationMs = (int)Math.Max(0, (DateTime.Now - startTime).TotalMilliseconds);
        var outcome = error == null
            ? WatchdogEntry.Outcome.QueueCompleted
            : WatchdogEntry.Outcome.QueueFailed;
        var providerHost = FormatProviders(providerUsage);

        watchdogLog.Record(new WatchdogEntry
        {
            ClickId = queueItem.Id,
            AttemptedAt = attemptedAt,
            ContentType = string.IsNullOrEmpty(queueItem.Category) ? "unknown" : queueItem.Category,
            RequestedTitle = queueItem.JobName ?? queueItem.FileName,
            CandidateTitle = queueItem.JobName ?? queueItem.FileName,
            IndexerName = queueItem.IndexerName ?? "—",
            Size = queueItem.TotalSegmentBytes,
            RankIndex = 0,
            Result = outcome,
            FailReason = error,
            DurationMs = durationMs,
            PrepDurationMs = _prepDurationMs,
            HealthDurationMs = _healthDurationMs,
            HealthWaitDurationMs = _healthWaitDurationMs,
            PrepStatsJson = SerializePrepStats(providerUsageTracker.SnapshotPrep(queueItem.Id)),
            HealthStatsJson = SerializeHealthStats(providerUsageTracker.SnapshotHealthCheck(queueItem.Id)),
            IsWinner = error == null,
            ProviderHost = providerHost,
            QueueItemId = queueItem.Id,
            ContentGroupKey = queueItem.ContentGroupKey,
        });
    }

    private static int ToDurationMs(long durationMs) =>
        (int)Math.Clamp(durationMs, 0, int.MaxValue);

    private static IReadOnlyList<PrepProviderStat> BuildPrepProviderStats(
        IReadOnlyDictionary<string, long> usageBefore,
        IReadOnlyDictionary<string, long> usageAfter,
        IReadOnlyDictionary<string, long> bytesBefore,
        IReadOnlyDictionary<string, long> bytesAfter,
        IReadOnlyDictionary<string, PrepProviderAttemptStat> attemptsBefore,
        IReadOnlyDictionary<string, PrepProviderAttemptStat> attemptsAfter) =>
        usageAfter.Keys
            .Union(bytesAfter.Keys)
            .Union(attemptsAfter.Keys)
            .Select(providerId => new PrepProviderStat(
                providerId,
                Math.Max(0, usageAfter.GetValueOrDefault(providerId) - usageBefore.GetValueOrDefault(providerId)),
                Math.Max(0, bytesAfter.GetValueOrDefault(providerId) - bytesBefore.GetValueOrDefault(providerId)),
                Math.Max(0, attemptsAfter.GetValueOrDefault(providerId)?.Attempts -
                    (attemptsBefore.GetValueOrDefault(providerId)?.Attempts ?? 0) ?? 0),
                Math.Max(0, attemptsAfter.GetValueOrDefault(providerId)?.Missing -
                    (attemptsBefore.GetValueOrDefault(providerId)?.Missing ?? 0) ?? 0),
                Math.Max(0, attemptsAfter.GetValueOrDefault(providerId)?.Timeouts -
                    (attemptsBefore.GetValueOrDefault(providerId)?.Timeouts ?? 0) ?? 0),
                Math.Max(0, attemptsAfter.GetValueOrDefault(providerId)?.Errors -
                    (attemptsBefore.GetValueOrDefault(providerId)?.Errors ?? 0) ?? 0),
                Math.Max(0, attemptsAfter.GetValueOrDefault(providerId)?.WorkMs -
                    (attemptsBefore.GetValueOrDefault(providerId)?.WorkMs ?? 0) ?? 0)))
            .Where(stat => stat.Articles > 0 || stat.Bytes > 0 || stat.Attempts > 0)
            .OrderByDescending(stat => stat.Articles)
            .ThenBy(stat => stat.ProviderId)
            .ToArray();

    private static IReadOnlyList<PrepProviderStat> MergePrepProviderStats(
        IReadOnlyList<PrepProviderStat> first,
        IReadOnlyList<PrepProviderStat> second)
    {
        if (second.Count == 0) return first;
        if (first.Count == 0) return second;
        var merged = new Dictionary<string, PrepProviderStat>(StringComparer.Ordinal);
        foreach (var stat in first.Concat(second))
        {
            merged[stat.ProviderId] = merged.TryGetValue(stat.ProviderId, out var existing)
                ? new PrepProviderStat(
                    stat.ProviderId,
                    existing.Articles + stat.Articles,
                    existing.Bytes + stat.Bytes,
                    existing.Attempts + stat.Attempts,
                    existing.Missing + stat.Missing,
                    existing.Timeouts + stat.Timeouts,
                    existing.Errors + stat.Errors,
                    existing.WorkMs + stat.WorkMs)
                : stat;
        }
        return merged.Values
            .OrderByDescending(stat => stat.Articles)
            .ThenBy(stat => stat.ProviderId)
            .ToArray();
    }

    private static string? SerializeHealthStats(HealthCheckUsageSnapshot? stats) =>
        stats is null ? null : JsonSerializer.Serialize(stats);

    private static string? SerializePrepStats(PrepUsageSnapshot? stats) =>
        stats is null ? null : JsonSerializer.Serialize(stats);

    private static Task StopTimerWhenCompleted(Task task, Stopwatch timer)
    {
        return task.ContinueWith(
                static (completed, state) =>
                {
                    ((Stopwatch)state!).Stop();
                    return completed;
                },
                timer,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default)
            .Unwrap();
    }

    private static string? FormatProviders(IReadOnlyDictionary<string, long> usage)
    {
        if (usage.Count == 0) return null;
        var total = usage.Values.Sum();
        if (total == 0) return string.Join(", ", usage.Keys);
        return string.Join(", ", usage
            .OrderByDescending(kv => kv.Value)
            .Select(kv => $"{kv.Key} ({(int)Math.Round(100.0 * kv.Value / total)}%)"));
    }

    private async Task RefreshMonitoredDownloads()
    {
        var tasks = configManager
            .GetArrConfig()
            .GetArrClients()
            .Select(RefreshMonitoredDownloads);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task RefreshMonitoredDownloads(ArrClient arrClient)
    {
        try
        {
            var downloadClients = await arrClient.GetDownloadClientsAsync().ConfigureAwait(false);
            if (!downloadClients.Any(x => x.Enable
                    && string.Equals(x.Category, queueItem.Category, StringComparison.OrdinalIgnoreCase)))
                return;
            var queueCount = await arrClient.GetQueueCountAsync().ConfigureAwait(false);
            if (queueCount < 300) await arrClient.RefreshMonitoredDownloads().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Debug($"Could not refresh monitored downloads for Arr instance: `{arrClient.Host}`. {e.Message}");
        }
    }

}
