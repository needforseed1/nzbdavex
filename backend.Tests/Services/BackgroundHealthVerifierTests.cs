using System.Collections.Concurrent;
using NzbWebDAV.Services;

namespace NzbWebDAV.Tests.Services;

public class BackgroundHealthVerifierTests
{
    [Fact]
    public async Task SlowLaneDoesNotBlockOtherLanesOrAdvanceCheckpointPastUncheckedArticles()
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherLanesFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentBag<string>();
        var checkpoints = new ConcurrentBag<int>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var articles = Enumerable.Range(0, 100).Select(x => x.ToString()).ToArray();
        var check = BackgroundHealthVerifier.CheckAsync(articles, 0, 2, 1,
            async (batch, ct) =>
            {
                if (batch[0] == "0") await releaseFirst.Task.WaitAsync(ct);
                seen.Add(batch[0]);
                if (batch[0] == "99") otherLanesFinished.TrySetResult();
            },
            (position, _) => { checkpoints.Add(position); return Task.CompletedTask; },
            timeout.Token, TimeSpan.FromMilliseconds(5));
        try
        {
            await otherLanesFinished.Task.WaitAsync(timeout.Token);
            Assert.False(check.IsCompleted);
            Assert.Empty(checkpoints);
        }
        finally { releaseFirst.TrySetResult(); }
        await check;
        Assert.Equal(100, seen.Distinct().Count());
        Assert.Equal(100, checkpoints.Max());
    }

    [Fact]
    public async Task SavingCheckpointDoesNotDrainTheNetworkLanes()
    {
        var checkpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var count = 0;
        var check = BackgroundHealthVerifier.CheckAsync(
            Enumerable.Range(0, 100).Select(x => x.ToString()).ToArray(), 0, 2, 1,
            async (batch, ct) =>
            {
                if (int.Parse(batch[0]) >= 2) await checkpointEntered.Task.WaitAsync(ct);
                if (Interlocked.Increment(ref count) == 100) allChecked.TrySetResult();
            },
            async (_, ct) =>
            {
                checkpointEntered.TrySetResult();
                await releaseCheckpoint.Task.WaitAsync(ct);
            }, timeout.Token, TimeSpan.FromMilliseconds(5));
        try
        {
            await allChecked.Task.WaitAsync(timeout.Token);
            Assert.False(check.IsCompleted);
            Assert.Equal(100, count);
        }
        finally { releaseCheckpoint.TrySetResult(); }
        await check;
    }

    [Fact]
    public async Task CancellationWaitsForAllLanesAndResumeStartsAtSavedPrefix()
    {
        using var cancel = new CancellationTokenSource();
        var active = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new ConcurrentBag<string>();
        var check = BackgroundHealthVerifier.CheckAsync(
            Enumerable.Range(0, 100).Select(x => x.ToString()).ToArray(), 40, 3, 4,
            async (batch, ct) =>
            {
                seen.Add(batch[0]);
                if (Interlocked.Increment(ref active) == 3) started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Interlocked.Decrement(ref active); }
            }, (_, _) => Task.CompletedTask, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Equal(0, active);
        Assert.Equal(new[] { "40", "44", "48" }, seen.Order().ToArray());
    }

    [Fact]
    public async Task ConfirmedMissingVerdictSurvivesCancellationOfSiblingLanes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var check = BackgroundHealthVerifier.CheckAsync(["missing", "slow"], 0, 2, 1,
            async (batch, ct) =>
            {
                if (Interlocked.Increment(ref active) == 2) started.TrySetResult();
                try
                {
                    await started.Task.WaitAsync(ct);
                    if (batch[0] == "missing")
                        throw new NzbWebDAV.Exceptions.UsenetArticleNotFoundException("missing");
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally { Interlocked.Decrement(ref active); }
            }, (_, _) => Task.CompletedTask, CancellationToken.None);
        await Assert.ThrowsAsync<NzbWebDAV.Exceptions.UsenetArticleNotFoundException>(
            () => check.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task UnansweredBatchIsRetriedAfterTheOtherLanesInsteadOfEndingTheCheck()
    {
        var calls = new ConcurrentQueue<string>();
        var checkpoints = new ConcurrentBag<int>();
        var articles = Enumerable.Range(0, 20).Select(x => x.ToString()).ToArray();
        await BackgroundHealthVerifier.CheckAsync(articles, 0, 4, 1,
            (batch, _) =>
            {
                calls.Enqueue(batch[0]);
                if (batch[0] == "3" && calls.Count(x => x == "3") == 1) throw new TimeoutException();
                return Task.CompletedTask;
            },
            (position, _) => { checkpoints.Add(position); return Task.CompletedTask; },
            default, TimeSpan.FromMilliseconds(5), e => e is TimeoutException);
        Assert.Equal(21, calls.Count);
        Assert.Equal("3", calls.Last());
        Assert.Equal(20, checkpoints.Max());
    }

    [Fact]
    public async Task UnansweredBatchThatFailsAgainEndsTheCheckAtTheSavedPrefix()
    {
        var checkpoints = new ConcurrentBag<int>();
        var articles = Enumerable.Range(0, 20).Select(x => x.ToString()).ToArray();
        await Assert.ThrowsAsync<TimeoutException>(() => BackgroundHealthVerifier.CheckAsync(articles, 0, 4, 1,
            (batch, _) => batch[0] == "3" ? throw new TimeoutException() : Task.CompletedTask,
            (position, _) => { checkpoints.Add(position); return Task.CompletedTask; },
            default, TimeSpan.FromMilliseconds(5), e => e is TimeoutException));
        Assert.True(checkpoints.IsEmpty || checkpoints.Max() <= 3);
    }

    [Fact]
    public async Task ConsecutiveDeferrableFailuresOnLastLaneFailFastInsteadOfDrainingWholeFile()
    {
        var calls = 0;
        var articles = Enumerable.Range(0, 100).Select(x => x.ToString()).ToArray();
        await Assert.ThrowsAsync<TimeoutException>(() => BackgroundHealthVerifier.CheckAsync(articles, 0, 2, 1,
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromException(new TimeoutException("provider unreachable"));
            },
            (_, _) => Task.CompletedTask,
            default, TimeSpan.FromMilliseconds(5), e => e is TimeoutException));
        // 1 extra lane sheds + 3 allowed last-lane deferrals + 1 triggering failure = 5 attempts.
        Assert.InRange(calls, 4, 6);
    }
}
