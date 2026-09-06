using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class BackgroundHealthBudgetTests
{
    [Fact]
    public async Task ChangedLimitAndSuccessiveRunsShareOutstandingLeases()
    {
        var limit = 2;
        var budget = new BackgroundHealthBudget(() => limit);
        using var first = await budget.AcquireAsync(CancellationToken.None);
        var second = await budget.AcquireAsync(CancellationToken.None);
        limit = 1;
        using var cancelled = new CancellationTokenSource();
        var waiting = budget.AcquireAsync(cancelled.Token);
        second.Dispose();
        Assert.False(waiting.IsCompleted);
        limit = 2;
        using var resumed = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task BudgetIsSharedAcrossProvidersAndDoesNotLimitNormalWork()
    {
        await using var first = new ConnectionPool<object>(4, _ => ValueTask.FromResult(new object()));
        await using var backup = new ConnectionPool<object>(4, _ => ValueTask.FromResult(new object()));
        ConnectionLock<object> borrowed;
        Task<ConnectionLock<object>> waiting;
        using (new BackgroundHealthBudget(1).Enter())
        {
            borrowed = await first.GetConnectionLockAsync(SemaphorePriority.Low);
            waiting = backup.GetConnectionLockAsync(SemaphorePriority.Low);
            Assert.False(waiting.IsCompleted);
        }
        // A normal request has no health context and can borrow immediately.
        using var normal = await backup.GetConnectionLockAsync(SemaphorePriority.High)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(waiting.IsCompleted);
        borrowed.Dispose();
        using var fallback = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task CancellationAndConnectionReplacementReturnPermitsExactlyOnce()
    {
        await using var pool = new ConnectionPool<object>(4, _ => ValueTask.FromResult(new object()));
        using var scope = new BackgroundHealthBudget(1).Enter();
        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        using var cancel = new CancellationTokenSource();
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.Low, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        first.Replace(); first.Dispose(); first.Dispose();
        using var next = await pool.GetConnectionLockAsync(SemaphorePriority.Low).WaitAsync(TimeSpan.FromSeconds(2));
        using var lastCancel = new CancellationTokenSource();
        var last = pool.GetConnectionLockAsync(SemaphorePriority.Low, lastCancel.Token);
        Assert.False(last.IsCompleted);
        lastCancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => last);
    }
}
