using NzbWebDAV.Database.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class CachedRarHeaderWarmupTests
{
    private static TaskCompletionSource Barrier() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CachedRarHeaderParser.Outcome Map() => new(
        [new DavMultipartFile.FilePart
        {
            SegmentIds = ["verified-article"],
            SegmentIdByteRange = new LongRange(0, 100),
            FilePartByteRange = new LongRange(20, 100),
        }], CachedRarHeaderParser.SkipReason.None, 1);

    [Fact]
    public async Task CompleteMapRemainsPrivateUntilHealthSucceeds()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task,
            _ => Task.FromResult(Map()), CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await warmup.WorkerCompletion;

        var boundary = CachedRarHeaderWarmup.CompleteAfterHealthAsync(
            health.Task, warmup, CancellationToken.None);
        Assert.False(boundary.IsCompleted);
        health.SetResult();
        Assert.Single((await boundary)!);
        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
            health.Task, warmup, CancellationToken.None));
        await warmup.CleanupCompletion;
    }

    [Fact]
    public async Task HealthFinishingFirstNeverWaitsOrAcceptsLateMapAndPermitStaysHeld()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        var started = Barrier();
        var release = Barrier();
        CancellationToken workerToken = default;
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task, async token =>
        {
            workerToken = token;
            started.SetResult();
            await release.Task; // Simulate code temporarily unable to cancel.
            return Map();
        }, CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await started.Task;
        health.SetResult();

        var boundary = CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, CancellationToken.None);
        Assert.True(boundary.IsCompletedSuccessfully);
        Assert.Null(await boundary);
        Assert.True(workerToken.IsCancellationRequested);
        Assert.False(warmup.WorkerCompletion.IsCompleted);
        Assert.Equal(0, gate.CurrentCount);
        Assert.Null(CachedRarHeaderWarmup.TryStart(Barrier().Task,
            _ => Task.FromResult(Map()), CancellationToken.None, Guid.NewGuid(), true, gate));

        release.SetResult();
        await warmup.CleanupCompletion;
        Assert.Equal(1, gate.CurrentCount);
        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, CancellationToken.None));
    }

    [Fact]
    public async Task MissingMiddleArticleDiscardsReadyMapAndPreservesOriginalHealthFailure()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task,
            _ => Task.FromResult(Map()), CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await warmup.WorkerCompletion;
        var missing = new UsenetArticleNotFoundException("middle-volume-article");
        health.SetException(missing);

        var actual = await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, CancellationToken.None));
        Assert.Same(missing, actual);
        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(Task.CompletedTask, warmup, CancellationToken.None));
        await warmup.CleanupCompletion;
    }

    [Fact]
    public async Task CallerCancellationAtSuccessfulHealthBoundaryDiscardsReadyMap()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        var health = Barrier();
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task,
            _ => Task.FromResult(Map()), cts.Token, Guid.NewGuid(), true, gate)!;
        await warmup.WorkerCompletion;
        cts.Cancel();
        health.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, cts.Token));
        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(Task.CompletedTask, warmup, CancellationToken.None));
        await warmup.CleanupCompletion;
    }

    [Fact]
    public async Task FailedHealthDoesNotWaitForStalledWorkerOrItsLateFault()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        var started = Barrier();
        var release = Barrier();
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task, async _ =>
        {
            started.SetResult();
            await release.Task;
            throw new InvalidDataException("late speculative error");
        }, CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await started.Task;
        var failure = new IOException("verification failed");
        health.SetException(failure);
        var boundary = CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, CancellationToken.None);
        Assert.True(boundary.IsCompleted);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => boundary));
        Assert.False(warmup.WorkerCompletion.IsCompleted);
        release.SetResult();
        await warmup.CleanupCompletion;
        Assert.True(warmup.WorkerCompletion.IsCompletedSuccessfully);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task WorkerFaultDoesNotReplaceSuccessfulHealth()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task,
            _ => throw new InvalidDataException("speculative error"), CancellationToken.None,
            Guid.NewGuid(), true, gate)!;
        await warmup.WorkerCompletion;
        health.SetResult();
        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(health.Task, warmup, CancellationToken.None));
        await warmup.CleanupCompletion;
    }

    [Fact]
    public void AdmissionSkipsDisabledAbsentFinishedCancelledAndBusyHealthWithoutCallingParser()
    {
        using var gate = new SemaphoreSlim(1, 1);
        Task<CachedRarHeaderParser.Outcome> Unexpected(CancellationToken _) => throw new Xunit.Sdk.XunitException("Unexpected parse");
        Assert.Null(CachedRarHeaderWarmup.TryStart(null, Unexpected, CancellationToken.None, Guid.Empty, true, gate));
        Assert.Null(CachedRarHeaderWarmup.TryStart(Task.CompletedTask, Unexpected, CancellationToken.None, Guid.Empty, true, gate));
        Assert.Null(CachedRarHeaderWarmup.TryStart(Barrier().Task, Unexpected, CancellationToken.None, Guid.Empty, false, gate));
        Assert.Null(CachedRarHeaderWarmup.TryStart(Barrier().Task, Unexpected, new CancellationToken(true), Guid.Empty, true, gate));
        Assert.Equal(1, gate.CurrentCount);
        gate.Wait();
        Assert.Null(CachedRarHeaderWarmup.TryStart(Barrier().Task, Unexpected, CancellationToken.None, Guid.Empty, true, gate));
        Assert.Equal(0, gate.CurrentCount);
    }

    [Fact]
    public async Task PostHealthEvidenceGraceContinuesRunningUntilDoneOrPreemptedByNextJob()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        var started = Barrier();
        var release = Barrier();
        CancellationToken workerToken = default;

        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task, async token =>
        {
            workerToken = token;
            started.SetResult();
            await release.Task;
            return Map();
        }, CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await started.Task;
        health.SetResult();

        var result = await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
            health.Task, warmup, CancellationToken.None, TimeSpan.FromSeconds(5));
        Assert.Null(result);
        // Worker keeps running into its post-health evidence grace instead of cancelling immediately.
        Assert.False(workerToken.IsCancellationRequested);
        Assert.False(warmup.WorkerCompletion.IsCompleted);

        // A new queue job preempts the detached post-health tail and acquires the worker.
        var nextHealth = Barrier();
        var nextRan = false;
        var preemptTask = Task.Run(() =>
        {
            // Release the first worker as soon as preemption cancels its token.
            using var reg = workerToken.Register(() => release.TrySetResult());
            return CachedRarHeaderWarmup.TryStart(nextHealth.Task, _ =>
            {
                nextRan = true;
                return Task.FromResult(Map());
            }, CancellationToken.None, Guid.NewGuid(), true, gate);
        });

        using var nextWarmup = await preemptTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(workerToken.IsCancellationRequested);
        Assert.NotNull(nextWarmup);
        await nextWarmup!.WorkerCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(nextRan);
        nextHealth.SetResult();
        Assert.Single((await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
            nextHealth.Task, nextWarmup, CancellationToken.None))!);
        await Task.WhenAll(warmup.CleanupCompletion, nextWarmup.CleanupCompletion);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task PlaybackHandoffCancelsActivePostHealthTail()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var health = Barrier();
        var started = Barrier();
        var cancelled = Barrier();
        CancellationToken workerToken = default;

        using var warmup = CachedRarHeaderWarmup.TryStart(health.Task, async token =>
        {
            workerToken = token;
            started.SetResult();
            using var reg = token.Register(() => cancelled.TrySetResult());
            await cancelled.Task;
            token.ThrowIfCancellationRequested();
            return Map();
        }, CancellationToken.None, Guid.NewGuid(), true, gate)!;
        await started.Task;
        health.SetResult();

        Assert.Null(await CachedRarHeaderWarmup.CompleteAfterHealthAsync(
            health.Task, warmup, CancellationToken.None, TimeSpan.FromSeconds(5)));
        Assert.False(workerToken.IsCancellationRequested);

        CachedRarHeaderWarmup.CancelActivePostHealthTail(gate);

        await warmup.CleanupCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(workerToken.IsCancellationRequested);
        Assert.Equal(1, gate.CurrentCount);
    }
}
