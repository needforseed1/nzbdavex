using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;
using NzbWebDAV.Models.Nzb;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Tests.Queue;

public class QueueItemProcessorTests
{
    [Theory]
    [InlineData(50, 55)]
    [InlineData(123, 128)]
    [InlineData(150, 128)]
    [InlineData(240, 128)]
    public void ProcessorConcurrencyCapsMemoryHeavyFallbacks(int queueConnections, int expected)
    {
        Assert.Equal(expected, QueueItemProcessor.GetProcessorConcurrency(queueConnections));
    }

    [Theory]
    [InlineData(0, 155, false)]
    [InlineData(1, 155, true)]
    [InlineData(99, 128, true)]
    [InlineData(155, 155, true)]
    [InlineData(156, 155, true)]
    [InlineData(703, 155, true)]
    public void DefersHealthUntilProcessorPreparationFinishes(
        int processorCount,
        int processorConcurrency,
        bool expected)
    {
        Assert.Equal(expected,
            QueueItemProcessor.ShouldDeferHealthCheck(processorCount, processorConcurrency));
    }

    [Theory]
    [InlineData("release.vol000-001.par2", false)]
    [InlineData("release.nfo", false)]
    [InlineData("release.sfv", false)]
    [InlineData("release.srt", true)]
    [InlineData("release.mkv", true)]
    [InlineData("release.sample.mkv", true)]
    public void SkipsOnlyBlocklistedNonMediaFilesDuringProcessing(string fileName, bool expected)
    {
        var blocklist = new HashSet<string>
        {
            "*.nfo",
            "*.par2",
            "*.sfv",
            "*sample.mkv",
        };

        Assert.Equal(expected,
            QueueItemProcessor.ShouldProcessNonArchiveFile(fileName, blocklist));
    }

    [Fact]
    public void ProcessesPar2WhenUserRemovesItFromBlocklist()
    {
        Assert.True(QueueItemProcessor.ShouldProcessNonArchiveFile(
            "release.vol000-001.par2",
            ["*.nfo", "*.sfv"]));
    }

    [Fact]
    public void HealthPrimerSamplesAcrossTheWholeNzbWithoutMaterializingEveryArticle()
    {
        var files = new[]
        {
            NzbFile("\"first.mkv\"", 0, 5),
            NzbFile("\"second.mkv\"", 5, 5),
        };

        var selected = QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 4);

        Assert.Equal(["segment-0", "segment-3", "segment-6", "segment-9"], selected);
    }

    [Fact]
    public void HealthPrimerSamplesOnlyTheArticlePopulationTheFullCheckCovers()
    {
        // Par2/junk articles are excluded from the full health check, so the
        // coverage sample must not judge providers on them.
        var files = new[]
        {
            NzbFile("\"release.vol000-001.par2\"", 0, 5),
            NzbFile("\"release.mkv\"", 5, 5),
        };

        var selected = QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 3);

        Assert.All(selected, segmentId => Assert.Contains(
            int.Parse(segmentId["segment-".Length..]), Enumerable.Range(5, 5)));
    }

    [Fact]
    public void HealthAdmissionDefersUnknownFilesUntilPreparation()
    {
        var files = new[]
        {
            NzbFile("adf8a7e2b9c1", 0, 5),
            NzbFile("bd91c3a0e7f2", 5, 5),
        };

        var selected = QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 4);

        Assert.Empty(selected);
    }

    [Fact]
    public void HealthAdmissionExcludesBlocklistedMediaAndKnownJunk()
    {
        var files = new[]
        {
            NzbFile("\"sample.mkv\"", 0, 5),
            NzbFile("\"release.vol000-001.par2\"", 5, 5),
            NzbFile("obfuscated", 10, 5),
        };
        Assert.Empty(QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 4, ["sample.*"]));
    }

    [Fact]
    public void SampledHealthPlanReusesNamedPrePrepProbeWithZeroRemainingWork()
    {
        var files = new[]
        {
            NzbFile("\"movie.part01.rar\"", 0, 500),
            NzbFile("\"movie.part02.rar\"", 500, 500),
        };
        var prePrepVerified = QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 128)
            .ToHashSet(StringComparer.Ordinal);
        var required = files.SelectMany(f => f.Segments.Select(s => s.MessageId)).ToList();

        var plan = QueueItemProcessor.SelectSampledHealthSegmentIds(required, 128, prePrepVerified);

        Assert.Equal(128, plan.SampleCount);
        Assert.Empty(plan.RemainingToCheck);
        Assert.False(plan.CoversAllRequired);
    }

    [Fact]
    public void AlignedAdmissionProbeDrawsAll128SegmentsFromLargerSampleGrid()
    {
        var files = new[]
        {
            NzbFile("\"movie.part01.rar\"", 0, 5000),
            NzbFile("\"movie.part02.rar\"", 5000, 5000),
        };
        var prePrepGrid = QueueItemProcessor.SelectHealthPrimeSegmentIds(files, 1024);
        var alignedAdmission = QueueItemProcessor.SelectAlignedHealthAdmissionSegmentIds(prePrepGrid, 128);
        var required = files.SelectMany(f => f.Segments.Select(s => s.MessageId)).ToList();

        Assert.Equal(1024, prePrepGrid.Count);
        Assert.Equal(128, alignedAdmission.Count);
        Assert.Equal(prePrepGrid[0], alignedAdmission[0]);
        Assert.Equal(prePrepGrid[^1], alignedAdmission[^1]);

        // All 128 admission segments belong to the 1,024 grid, leaving exactly 896 remaining.
        var afterAdmission = QueueItemProcessor.SelectSampledHealthSegmentIds(
            required, 1024, alignedAdmission.ToHashSet(StringComparer.Ordinal));
        Assert.Equal(1024, afterAdmission.SampleCount);
        Assert.Equal(896, afterAdmission.RemainingToCheck.Count);

        // Once the overlapped pass covers the full pre-prep grid, zero post-prep segments remain.
        var afterOverlap = QueueItemProcessor.SelectSampledHealthSegmentIds(
            required, 1024, prePrepGrid.ToHashSet(StringComparer.Ordinal));
        Assert.Equal(1024, afterOverlap.SampleCount);
        Assert.Empty(afterOverlap.RemainingToCheck);
    }

    [Fact]
    public void SampledHealthPlanSamplesPostPrepForObfuscatedReleases()
    {
        var required = Enumerable.Range(0, 1000).Select(i => $"segment-{i}").ToList();

        var plan = QueueItemProcessor.SelectSampledHealthSegmentIds(required, 128, alreadyVerifiedIds: null);

        Assert.Equal(128, plan.SampleCount);
        Assert.Equal(128, plan.RemainingToCheck.Count);
        Assert.Equal("segment-0", plan.RemainingToCheck[0]);
        Assert.Equal("segment-999", plan.RemainingToCheck[^1]);
        Assert.False(plan.CoversAllRequired);
    }

    [Fact]
    public void SampledHealthPlanMarksSmallReleasesFullyCovered()
    {
        var required = Enumerable.Range(0, 40).Select(i => $"segment-{i}").ToList();

        var plan = QueueItemProcessor.SelectSampledHealthSegmentIds(required, 128, alreadyVerifiedIds: null);

        Assert.Equal(40, plan.SampleCount);
        Assert.Equal(required, plan.RemainingToCheck);
        Assert.True(plan.CoversAllRequired);
    }

    [Fact]
    public void SampledHealthPlanChecksOnlyUnverifiedSegmentsWhenPrepRevealsMoreFiles()
    {
        var namedFile = NzbFile("\"known.mkv\"", 0, 200);
        var obfuscatedFile = NzbFile("obfuscated", 200, 200);
        var prePrepVerified = QueueItemProcessor.SelectHealthPrimeSegmentIds([namedFile, obfuscatedFile], 128)
            .ToHashSet(StringComparer.Ordinal);
        var required = Enumerable.Range(0, 400).Select(i => $"segment-{i}").ToList();

        var plan = QueueItemProcessor.SelectSampledHealthSegmentIds(required, 128, prePrepVerified);

        Assert.Equal(128, plan.SampleCount);
        Assert.NotEmpty(plan.RemainingToCheck);
        Assert.DoesNotContain(plan.RemainingToCheck, id => prePrepVerified.Contains(id));
        Assert.Contains("segment-399", plan.RemainingToCheck);
        Assert.False(plan.CoversAllRequired);
    }

    [Theory]
    [InlineData("Movies", "streaming", true)]
    [InlineData("uncategorized", "streaming", true)]
    [InlineData("streaming-movie", null, true)]
    [InlineData("streaming-series", "manual", true)]
    [InlineData("Movies", "radarr", false)]
    [InlineData("TV", "sonarr", false)]
    [InlineData("uncategorized", null, false)]
    public void ClassifiesDirectStreamsSeparatelyFromLibraryImports(
        string? category,
        string? submissionSource,
        bool expectedDirectStream)
    {
        Assert.Equal(expectedDirectStream, QueueItemProcessor.IsDirectStreamQueueItem(category, submissionSource));
    }

    [Fact]
    public async Task HealthStartsImmediatelyWhenWarmupAlreadyCompleted()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var healthStarted = false;

        await QueueItemProcessor.RunHealthCheckAfterWarmupAsync(
            Task.CompletedTask,
            warmupCancellation,
            CancellationToken.None,
            () =>
            {
                healthStarted = true;
                return Task.CompletedTask;
            });

        Assert.True(healthStarted);
        Assert.False(warmupCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task StalledWarmupIsCancelledBeforeForegroundHealthStarts()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var warmup = Task.Delay(Timeout.InfiniteTimeSpan, warmupCancellation.Token);
        var healthStarted = false;
        var warmupWasStoppedBeforeHealth = false;
        var graceExpired = false;

        await QueueItemProcessor.RunHealthCheckAfterWarmupAsync(
            warmup,
            warmupCancellation,
            CancellationToken.None,
            () =>
            {
                healthStarted = true;
                warmupWasStoppedBeforeHealth =
                    warmupCancellation.IsCancellationRequested;
                return Task.CompletedTask;
            },
            () => graceExpired = true,
            TimeSpan.Zero);

        Assert.True(graceExpired);
        Assert.True(healthStarted);
        Assert.True(warmupWasStoppedBeforeHealth);
        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.True(warmup.IsCanceled);
    }

    [Fact]
    public async Task WarmupThatIgnoresCancellationCannotBlockForegroundHealth()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var warmupCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var healthStarted = false;

        await QueueItemProcessor.RunHealthCheckAfterWarmupAsync(
            warmupCompletion.Task,
            warmupCancellation,
            CancellationToken.None,
            () =>
            {
                healthStarted = true;
                return Task.CompletedTask;
            },
            handoffGrace: TimeSpan.Zero);

        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.True(healthStarted);
        Assert.False(warmupCompletion.Task.IsCompleted);

        warmupCompletion.SetResult();
    }

    [Fact]
    public async Task HandoffCancellationDoesNotWaitForWarmupThatIgnoresCancellation()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var warmupCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var healthStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHealth = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var run = QueueItemProcessor.RunHealthCheckAfterWarmupAsync(
            warmupCompletion.Task,
            warmupCancellation,
            CancellationToken.None,
            async () =>
            {
                healthStarted.SetResult();
                await finishHealth.Task;
            },
            handoffGrace: TimeSpan.Zero);

        await healthStarted.Task;
        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.False(warmupCompletion.Task.IsCompleted);
        warmupCompletion.SetResult();
        finishHealth.SetResult();
        await run;

        Assert.True(warmupCompletion.Task.IsCompletedSuccessfully);
        Assert.True(warmupCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task ForegroundHealthFailureStillCancelsConcurrentWarmup()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var warmup = Task.Delay(Timeout.InfiniteTimeSpan, warmupCancellation.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            QueueItemProcessor.RunHealthCheckAfterWarmupAsync(
                warmup,
                warmupCancellation,
                CancellationToken.None,
                () => throw new InvalidOperationException("health failed"),
                handoffGrace: TimeSpan.Zero));

        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.True(warmup.IsCanceled);
    }

    [Fact]
    public void ProviderTimeoutWrappingCancellationIsNotCallerCancellation()
    {
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();
        var providerTimeout = new CouldNotConnectToUsenetException(
            "Provider timed out.",
            new TimeoutException(
                "Attempt timed out.",
                new OperationCanceledException()));

        Assert.False(QueueItemProcessor.IsCallerCancellation(
            providerTimeout, callerCancellation.Token));
        Assert.True(providerTimeout.IsRetryableDownloadException());
    }

    [Fact]
    public void RequestedQueueCancellationIsCallerCancellation()
    {
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();

        Assert.True(QueueItemProcessor.IsCallerCancellation(
            new OperationCanceledException(callerCancellation.Token),
            callerCancellation.Token));
    }

    [Fact]
    public void PipelinedProviderTimeoutIsRetryable()
    {
        Assert.True(new TimeoutException(
            "Pipelined STAT deadline expired.").IsRetryableDownloadException());
    }

    [Fact]
    public void PreparationProviderFailureDoesNotGetWholeQueueRetry()
    {
        var failure = new RetryableDownloadException(
            "Preparation could not verify a first segment after one provider pass.",
            new CouldNotConnectToUsenetException(
                "One or more providers were unavailable.",
                new TimeoutException("Provider did not become usable.")));

        Assert.False(QueueItemProcessor.ShouldRetryWholeQueueItem(
            failure, preparationCompleted: false));
    }

    [Fact]
    public void HealthPhaseProviderFailureKeepsBoundedWholeQueueRetry()
    {
        var failure = new CouldNotConnectToUsenetException(
            "No Usenet provider could complete the operation.",
            new TimeoutException("Provider did not become usable."));

        Assert.True(QueueItemProcessor.ShouldRetryWholeQueueItem(
            failure, preparationCompleted: true));
        Assert.False(QueueItemProcessor.HasExhaustedProviderFailureBudget(1));
        Assert.True(QueueItemProcessor.HasExhaustedProviderFailureBudget(2));
    }

    [Fact]
    public void TerminalQueueStatusCarriesTheFailureReason()
    {
        var queueItemId = Guid.Parse("4c076f1c-9f35-4e7c-8702-774e850c0f8d");

        Assert.Equal(
            $"{queueItemId}|Failed|Article with message-id missing-1 not found.",
            QueueItemProcessor.BuildQueueItemStatusMessage(
                queueItemId,
                "Failed",
                "Article with message-id missing-1 not found."));
        Assert.Equal(
            $"{queueItemId}|Queued",
            QueueItemProcessor.BuildQueueItemStatusMessage(queueItemId, "Queued"));
    }

    [Fact]
    public async Task FailedAttemptCancelsAndObservesItsWarmup()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var cleanupObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var warmup = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, warmupCancellation.Token);
            }
            finally
            {
                cleanupObserved.TrySetResult();
            }
        });

        await QueueItemProcessor.CancelAndObserveWarmupAsync(
            warmup, warmupCancellation, "test");

        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.True(cleanupObserved.Task.IsCompletedSuccessfully);
        Assert.True(warmup.IsCanceled);
    }

    [Fact]
    public async Task WarmupThatIgnoresCancellationCannotBlockAttemptCleanup()
    {
        using var warmupCancellation = new CancellationTokenSource();
        var warmupCompletion = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await QueueItemProcessor.CancelAndObserveWarmupAsync(
            warmupCompletion.Task,
            warmupCancellation,
            "test",
            TimeSpan.Zero);

        Assert.True(warmupCancellation.IsCancellationRequested);
        Assert.False(warmupCompletion.Task.IsCompleted);
        warmupCompletion.SetResult();
    }

    private static NzbFile NzbFile(string subject, int start, int count)
    {
        var file = new NzbFile { Subject = subject };
        file.Segments.AddRange(Enumerable.Range(start, count).Select(index =>
            new NzbSegment { Bytes = 1, MessageId = $"segment-{index}" }));
        return file;
    }
}
