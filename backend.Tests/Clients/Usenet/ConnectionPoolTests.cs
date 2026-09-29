using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ConnectionPoolTests
{
    [Fact]
    public async Task PlaybackReserveDoesNotReduceIdleBackgroundCapacity()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var firstBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var secondBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var thirdBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var fourthBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);

        Assert.Equal(4, pool.ActiveConnections);
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.Low));
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.High));
    }

    [Fact]
    public async Task PlaybackStartingDoesNotDoubleCountAgainstBackgroundShare()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var firstBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var secondBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var firstPlayback = await pool.GetConnectionLockAsync(
            SemaphorePriority.High, timeout.Token);
        using var secondPlayback = await pool.GetConnectionLockAsync(
            SemaphorePriority.High, timeout.Token);

        firstBackground.Dispose();
        using var replacementBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);

        Assert.Equal(4, pool.ActiveConnections);
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.Low));
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.High));
    }

    [Fact]
    public async Task ActivePlaybackStillLeavesNonReservedCapacityForBackgroundWork()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            6,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var playback = await pool.GetConnectionLockAsync(
            SemaphorePriority.High, timeout.Token);
        using var firstBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var secondBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var thirdBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var fourthBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);

        Assert.Equal(5, pool.ActiveConnections);
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.Low));
        Assert.Equal(1, pool.GetAvailableConnections(SemaphorePriority.High));
    }

    [Fact]
    public async Task EndingPlaybackRestoresFullBackgroundCapacity()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            highPriorityReserve: 2);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        using var firstBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var secondBackground = await pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        using var firstPlayback = await pool.GetConnectionLockAsync(
            SemaphorePriority.High, timeout.Token);
        using var secondPlayback = await pool.GetConnectionLockAsync(
            SemaphorePriority.High, timeout.Token);

        var thirdBackgroundTask = pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        var fourthBackgroundTask = pool.GetConnectionLockAsync(
            SemaphorePriority.Low, timeout.Token);
        await Task.Yield();
        Assert.False(thirdBackgroundTask.IsCompleted);
        Assert.False(fourthBackgroundTask.IsCompleted);

        firstPlayback.Dispose();
        await Task.Yield();
        Assert.False(thirdBackgroundTask.IsCompleted);
        Assert.False(fourthBackgroundTask.IsCompleted);

        secondPlayback.Dispose();
        using var thirdBackground = await thirdBackgroundTask;
        using var fourthBackground = await fourthBackgroundTask;

        Assert.Equal(4, pool.ActiveConnections);
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.Low));
        Assert.Equal(0, pool.GetAvailableConnections(SemaphorePriority.High));
    }

    [Fact]
    public async Task PlaybackPriorityWinsTheNextReturnedConnectionOverHealthWork()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })));
        var activeHealth = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var waitingHealth = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var waitingPlayback = pool.GetConnectionLockAsync(SemaphorePriority.High);

        activeHealth.Dispose();

        var playback = await waitingPlayback.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(waitingHealth.IsCompleted);
        playback.Dispose();
        using var health = await waitingHealth.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task UpdatedPriorityOddsControlTheNextReturnedConnection()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })));
        pool.UpdatePriorityOdds(new SemaphorePriorityOdds { HighPriorityOdds = 0 });
        var activeHealth = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var waitingPlayback = pool.GetConnectionLockAsync(SemaphorePriority.High);
        var waitingHealth = pool.GetConnectionLockAsync(SemaphorePriority.Low);

        activeHealth.Dispose();

        var health = await waitingHealth.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(waitingPlayback.IsCompleted);
        health.Dispose();
        using var playback = await waitingPlayback.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task DisposalLetsBorrowedConnectionFinishBeforeDestroyingIt()
    {
        var disposed = 0;
        var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(
                1, () => Interlocked.Increment(ref disposed))));
        var borrowed = await pool.GetConnectionLockAsync(SemaphorePriority.Low);

        await pool.DisposeAsync();
        Assert.Equal(0, disposed);

        borrowed.Dispose();
        Assert.Equal(1, disposed);
    }

    [Fact]
    public async Task ValidationReplacesOneUnhealthyIdleConnectionWithoutExceedingCapacity()
    {
        var created = 0;
        var disposed = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => Interlocked.Increment(ref disposed))),
            idleTimeout: TimeSpan.FromMinutes(1),
            connectionValidator: (connection, _) => ValueTask.FromResult(connection.Healthy),
            validateAfterIdle: TimeSpan.Zero);

        using (var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        using (var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        {
            first.Connection.Healthy = false;
            second.Connection.Healthy = false;
        }

        using var replacement = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        Assert.True(replacement.Connection.Healthy);
        Assert.Equal(3, created);
        Assert.Equal(1, disposed);
        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(1, pool.IdleConnections);
    }

    [Fact]
    public async Task ValidationFailureStartsReplacementBeforeDrainingOtherIdleConnections()
    {
        var created = 0;
        var disposed = 0;
        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            async ct =>
            {
                var id = Interlocked.Increment(ref created);
                if (id > 2)
                {
                    replacementStarted.TrySetResult();
                    await releaseReplacement.Task.WaitAsync(ct);
                }

                return new TrackedConnection(id, () => Interlocked.Increment(ref disposed));
            },
            connectionValidator: (connection, _) => ValueTask.FromResult(connection.Healthy),
            validateAfterIdle: TimeSpan.Zero);

        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        first.Connection.Healthy = false;
        second.Connection.Healthy = false;
        first.Dispose();
        second.Dispose();

        var replacement = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await replacementStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, Volatile.Read(ref disposed));
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(1, pool.IdleConnections);

        releaseReplacement.TrySetResult();
        using var lease = await replacement;
        Assert.Equal(3, lease.Connection.Id);
    }

    [Fact]
    public async Task RefreshWarmConnectionsValidatesAndReplacesTheWarmFloor()
    {
        var created = 0;
        var disposed = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => Interlocked.Increment(ref disposed))),
            connectionValidator: (connection, _) => ValueTask.FromResult(connection.Healthy),
            minimumIdleConnections: 2);

        await pool.PrewarmAsync(2);
        var stale = new List<TrackedConnection>();
        using (var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        using (var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        {
            stale.Add(first.Connection);
            stale.Add(second.Connection);
        }
        foreach (var connection in stale) connection.Healthy = false;

        await pool.RefreshWarmConnectionsAsync();

        Assert.Equal(4, created);
        Assert.Equal(2, disposed);
        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(2, pool.IdleConnections);
    }

    [Fact]
    public async Task RapidRefreshValidatesEveryRequestedWarmConnection()
    {
        var validated = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validated);
                return ValueTask.FromResult(true);
            },
            minimumIdleConnections: 8);

        await pool.PrewarmAsync(8);
        await pool.RefreshWarmConnectionsAsync(8);

        Assert.Equal(8, validated);
        Assert.Equal(8, pool.LiveConnections);
        Assert.Equal(8, pool.IdleConnections);
    }

    [Fact]
    public async Task WarmCountIncludesFreshIdleConnections()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })));

        await pool.PrewarmAsync(2);

        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(2, pool.WarmConnections);
    }

    [Fact]
    public async Task WarmCountExcludesIdleConnectionsThatRequireValidation()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) => ValueTask.FromResult(true),
            validateAfterIdle: TimeSpan.Zero);

        await pool.PrewarmAsync(1);
        Assert.Equal(0, pool.WarmConnections);

        using var connection = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        Assert.Equal(1, pool.WarmConnections);
    }

    [Fact]
    public async Task RapidRefreshHonorsConfiguredConcurrency()
    {
        var sync = new object();
        var active = 0;
        var peak = 0;
        var validated = 0;
        var concurrencyReached = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            6,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: async (_, ct) =>
            {
                lock (sync)
                {
                    active++;
                    peak = Math.Max(peak, active);
                    if (active == 3) concurrencyReached.TrySetResult();
                }
                try
                {
                    await release.Task.WaitAsync(ct);
                    Interlocked.Increment(ref validated);
                    return true;
                }
                finally
                {
                    lock (sync) active--;
                }
            },
            minimumIdleConnections: 6);

        await pool.PrewarmAsync(6);
        var refreshing = pool.RefreshWarmConnectionsAsync(6, 3, CancellationToken.None);
        await concurrencyReached.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, peak);
        release.TrySetResult();
        await refreshing.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(6, validated);
    }

    [Fact]
    public async Task HealthPrimerExercisesEveryRequestedIdleConnectionOnceAcrossWaves()
    {
        var created = 0;
        var primed = new ConcurrentDictionary<int, int>();
        await using var pool = new ConnectionPool<TrackedConnection>(
            6,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => { })),
            connectionValidator: (_, _) => ValueTask.FromResult(true),
            minimumIdleConnections: 6);

        await pool.PrewarmAsync(6);
        await pool.PrimeWarmConnectionsAsync(
            6,
            3,
            (connection, _) =>
            {
                primed.AddOrUpdate(connection.Id, 1, static (_, count) => count + 1);
                return ValueTask.CompletedTask;
            });

        Assert.Equal(6, primed.Count);
        Assert.All(primed.Values, count => Assert.Equal(1, count));
        Assert.Equal(6, pool.LiveConnections);
        Assert.Equal(6, pool.IdleConnections);
    }

    [Fact]
    public async Task HealthPrimerDiscardsConnectionAfterPipelineFailure()
    {
        var disposed = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(
                1, () => Interlocked.Increment(ref disposed))),
            minimumIdleConnections: 1);
        await pool.PrewarmAsync(1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            pool.PrimeWarmConnectionsAsync(
                1,
                1,
                (_, _) => ValueTask.FromException(
                    new InvalidOperationException("pipeline failed"))));

        Assert.Equal(1, disposed);
        Assert.Equal(0, pool.LiveConnections);
        Assert.Equal(0, pool.IdleConnections);
    }

    [Fact]
    public async Task PrewarmTargetsTotalLiveConnectionsWithoutWaitingForActiveLeases()
    {
        var created = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => { })));

        using var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        using var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await pool.PrewarmAsync(4).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(4, pool.LiveConnections);
        Assert.Equal(2, pool.ActiveConnections);
        Assert.Equal(2, pool.IdleConnections);
    }

    [Fact]
    public async Task PrewarmSuspensionTrimsOnlyIdleConnectionsAndRestoresEligibility()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })));

        await pool.PrewarmAsync(4);
        using var active = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        using var suspension = pool.SuspendPrewarming(1, out var closed);

        Assert.Equal(2, closed);
        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(1, pool.ActiveConnections);
        Assert.Equal(1, pool.IdleConnections);

        await pool.PrewarmAsync(4);
        Assert.Equal(2, pool.LiveConnections);

        suspension.Dispose();
        await pool.PrewarmAsync(4);
        Assert.Equal(4, pool.LiveConnections);
        Assert.Equal(1, pool.ActiveConnections);
        Assert.Equal(3, pool.IdleConnections);
    }

    [Fact]
    public async Task OverlappingSuspensionsKeepPrewarmingSuspendedUntilAllAreReleased()
    {
        // Two concurrent health plans can suspend the same pool. Releasing one
        // plan's suspension must not resume speculative prewarming while the
        // other still holds it.
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })));

        await pool.PrewarmAsync(4);
        var first = pool.SuspendPrewarming(1, out _);
        var second = pool.SuspendPrewarming(0, out _);

        first.Dispose();
        await pool.PrewarmAsync(4);
        Assert.Equal(0, pool.LiveConnections);

        second.Dispose();
        await pool.PrewarmAsync(4);
        Assert.Equal(4, pool.LiveConnections);
    }

    [Fact]
    public async Task PrewarmSuspensionCancelsInFlightSpeculativeConnections()
    {
        var attempt = 0;
        var speculativeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            async cancellationToken =>
            {
                var id = Interlocked.Increment(ref attempt);
                if (id == 1) return new TrackedConnection(id, () => { });
                speculativeStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Speculative prewarm should have been cancelled.");
            });

        await pool.PrewarmAsync(1);
        var warming = pool.PrewarmAsync(4);
        await speculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        using var suspension = pool.SuspendPrewarming(1, out var closed);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming)
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(0, closed);
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(1, pool.IdleConnections);
    }

    [Fact]
    public async Task InFlightPrewarmKeepsItsReservedSocketWhenAnotherPoolStartsWaiting()
    {
        var budget = new ConnectionLifetimeBudget(1, 1);
        var prewarmStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrewarm = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var warmingPool = new ConnectionPool<TrackedConnection>(
            1,
            async cancellationToken =>
            {
                prewarmStarted.TrySetResult();
                await releasePrewarm.Task.WaitAsync(cancellationToken);
                return new TrackedConnection(1, () => { });
            },
            connectionBudget: budget);
        await using var foregroundPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            connectionBudget: budget);

        var warming = warmingPool.PrewarmAsync(1);
        await prewarmStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var foreground = foregroundPool.GetConnectionLockAsync(SemaphorePriority.Low);
        await Task.Delay(20);
        Assert.False(foreground.IsCompleted);

        releasePrewarm.TrySetResult();
        await warming.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, warmingPool.LiveConnections);
        Assert.False(foreground.IsCompleted);

        warmingPool.CloseIdleConnections();
        using var acquired = await foreground.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, foregroundPool.LiveConnections);
    }

    [Fact]
    public async Task PrewarmPublishesConnectionsBeforeTheFullTargetIsReady()
    {
        var attempts = 0;
        var firstPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRemaining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            async ct =>
            {
                var id = Interlocked.Increment(ref attempts);
                if (id == 1)
                {
                    firstPublished.TrySetResult();
                    return new TrackedConnection(id, () => { });
                }

                await releaseRemaining.Task.WaitAsync(ct);
                return new TrackedConnection(id, () => { });
            });

        var warming = pool.PrewarmAsync(4);
        await firstPublished.Task.WaitAsync(TimeSpan.FromSeconds(1));
        using var available = await pool.GetConnectionLockAsync(SemaphorePriority.Low)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.False(warming.IsCompleted);
        Assert.Equal(1, available.Connection.Id);

        releaseRemaining.TrySetResult();
        await warming.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task WarmRefreshTimerReplacesDeadIdleConnections()
    {
        var created = 0;
        var disposed = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => Interlocked.Increment(ref disposed))),
            connectionValidator: (connection, _) => ValueTask.FromResult(connection.Healthy),
            minimumIdleConnections: 2,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20));

        await pool.PrewarmAsync(2);
        var stale = new List<TrackedConnection>();
        using (var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        using (var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        {
            stale.Add(first.Connection);
            stale.Add(second.Connection);
        }
        foreach (var connection in stale) connection.Healthy = false;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (Volatile.Read(ref created) < 4)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(2, disposed);
        Assert.Equal(2, pool.LiveConnections);
        Assert.Equal(2, pool.IdleConnections);
    }

    [Fact]
    public async Task WarmRefreshTimerRetriesPrewarmWithoutQueuingMaintenanceAcquisitions()
    {
        var budget = new ConnectionLifetimeBudget(2, 2);
        await using var holder = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionBudget: budget);
        await using var warming = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            minimumIdleConnections: 2,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20),
            connectionBudget: budget);
        var maximumPending = 0;
        warming.OnConnectionPoolChanged += (_, args) =>
            UpdateMaximum(ref maximumPending, args.Pending);

        await holder.PrewarmAsync(2);
        await warming.PrewarmAsync(2);
        await Task.Delay(60);

        Assert.Equal(0, warming.LiveConnections);
        Assert.Equal(0, Volatile.Read(ref maximumPending));

        holder.CloseIdleConnections();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (warming.LiveConnections < 2)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(2, warming.IdleConnections);
        Assert.Equal(0, Volatile.Read(ref maximumPending));
    }

    [Fact]
    public async Task WarmRefreshValidatesOnlyABoundedMaintenanceBatch()
    {
        var validated = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            20,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validated);
                return ValueTask.FromResult(true);
            },
            minimumIdleConnections: 20);

        await pool.PrewarmAsync(20);
        await pool.RefreshWarmConnectionsAsync();

        Assert.Equal(4, Volatile.Read(ref validated));
        Assert.Equal(20, pool.LiveConnections);
    }

    [Fact]
    public async Task RollingMaintenanceRefreshesTheEntireIdleTargetInBoundedBatches()
    {
        var validated = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validated);
                return ValueTask.FromResult(true);
            },
            validateAfterIdle: TimeSpan.FromMilliseconds(100),
            minimumIdleConnections: 8,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(40),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(10));

        await pool.PrewarmAsync(8);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (Volatile.Read(ref validated) < 8)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(8, pool.IdleConnections);
        Assert.InRange(Volatile.Read(ref validated), 8, 12);
    }

    [Fact]
    public async Task StalledRollingValidationLeavesIdleCapacityForForegroundWork()
    {
        var validationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidation = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var activeValidations = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: async (_, ct) =>
            {
                if (Interlocked.Increment(ref activeValidations) == 4)
                    validationStarted.TrySetResult();
                try
                {
                    await releaseValidation.Task.WaitAsync(ct);
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref activeValidations);
                }
            },
            validateAfterIdle: TimeSpan.FromMinutes(1),
            minimumIdleConnections: 8,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(10));

        await pool.PrewarmAsync(8);
        await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        using var foreground = await pool.GetConnectionLockAsync(SemaphorePriority.High)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(4, Volatile.Read(ref activeValidations));
        Assert.Equal(5, pool.ActiveConnections);
        releaseValidation.TrySetResult();
    }

    [Fact]
    public async Task WarmFloorRefreshDoesNotPreventExcessIdleConnectionsFromExpiring()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            12,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            idleTimeout: TimeSpan.FromMilliseconds(100),
            connectionValidator: (_, _) => ValueTask.FromResult(true),
            validateAfterIdle: TimeSpan.FromMilliseconds(30),
            minimumIdleConnections: 4,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(10));

        await pool.PrewarmAsync(12);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (pool.LiveConnections > 4)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(4, pool.LiveConnections);
        Assert.Equal(4, pool.IdleConnections);
        Assert.Equal(4, pool.WarmConnections);
    }

    [Fact]
    public async Task SeparateWarmFloorKeepsAtLeastEightValidatedWhileRetainingTenIdle()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            12,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            idleTimeout: TimeSpan.FromMilliseconds(100),
            connectionValidator: (_, _) => ValueTask.FromResult(true),
            validateAfterIdle: TimeSpan.FromMilliseconds(30),
            minimumIdleConnections: 10,
            minimumWarmConnections: 8,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(10));

        await pool.PrewarmAsync(12);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (pool.LiveConnections != 10 ||
               pool.IdleConnections != 10 ||
               pool.WarmConnections < 8)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(10, pool.LiveConnections);
        Assert.Equal(10, pool.IdleConnections);
        Assert.InRange(pool.WarmConnections, 8, 10);
    }

    [Fact]
    public async Task IdleMaintenanceRepairsAnExpiredWarmFloorBeforeTheNormalRefresh()
    {
        var validated = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validated);
                return ValueTask.FromResult(true);
            },
            validateAfterIdle: TimeSpan.FromMilliseconds(40),
            minimumIdleConnections: 4,
            warmConnectionRefreshInterval: TimeSpan.FromSeconds(5),
            warmMaintenanceRetryInterval: TimeSpan.FromMilliseconds(20));

        await pool.PrewarmAsync(4);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (Volatile.Read(ref validated) < 4)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(4, pool.WarmConnections);
        Assert.True(Volatile.Read(ref validated) >= 4);
    }

    [Fact]
    public async Task WarmMaintenanceDoesNotQueueBehindAnActiveConnection()
    {
        var validated = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionValidator: (_, _) =>
            {
                Interlocked.Increment(ref validated);
                return ValueTask.FromResult(true);
            },
            minimumIdleConnections: 1);

        await pool.PrewarmAsync(1);
        using var active = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await pool.RefreshWarmConnectionsAsync(1).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, Volatile.Read(ref validated));
        Assert.Equal(1, pool.ActiveConnections);
    }

    [Fact]
    public async Task IdleMaintenanceWaitsForFirstExplicitPrewarm()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            minimumIdleConnections: 2,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20));

        await Task.Delay(80);
        Assert.Equal(0, pool.LiveConnections);

        await pool.PrewarmAsync(2);
        Assert.Equal(2, pool.LiveConnections);
    }

    [Fact]
    public async Task IdleMaintenanceCanBeActivatedWithoutAnImmediatePrewarmCall()
    {
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            minimumIdleConnections: 2,
            warmConnectionRefreshInterval: TimeSpan.FromMilliseconds(20));

        pool.ActivateIdlePrewarming();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (pool.LiveConnections < 2)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(2, pool.IdleConnections);
    }

    [Fact]
    public async Task SharedBudgetPrewarmUsesOnlyImmediatelyAvailableSlots()
    {
        var budget = new ConnectionLifetimeBudget(2, 2);
        await using var firstPool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionBudget: budget);
        await using var secondPool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            connectionBudget: budget);

        await firstPool.PrewarmAsync(2);
        await secondPool.PrewarmAsync(1).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(2, firstPool.LiveConnections);
        Assert.Equal(0, secondPool.LiveConnections);

        firstPool.CloseIdleConnections();
        await secondPool.PrewarmAsync(1).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(0, firstPool.LiveConnections);
        Assert.Equal(1, secondPool.LiveConnections);
    }

    [Fact]
    public async Task StandardCapacityReservationLeavesSlotsForRecoveryConnections()
    {
        var budget = new ConnectionLifetimeBudget(4, 4);
        await using var standard = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionBudget: budget);
        await using var recovery = new ConnectionPool<TrackedConnection>(
            4,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            connectionBudget: budget,
            useRecoveryCapacity: true);

        await standard.PrewarmAsync(4);
        standard.TrimIdleConnections(2);
        Assert.True(budget.TryReserveStandardCapacity(2, out var reservation));
        using (reservation)
        {
            await standard.PrewarmAsync(4);
            await recovery.PrewarmAsync(2);

            Assert.Equal(2, standard.LiveConnections);
            Assert.Equal(2, recovery.LiveConnections);
            Assert.Equal(4, budget.ReservedConnections);
        }
    }

    [Fact]
    public async Task SharedBudgetCapsConcurrentHandshakesAcrossPools()
    {
        var budget = new ConnectionLifetimeBudget(4, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var active = 0;
        var maxActive = 0;
        ValueTask<TrackedConnection> Factory(CancellationToken cancellationToken) => Create(cancellationToken);

        async ValueTask<TrackedConnection> Create(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref started);
            var current = Interlocked.Increment(ref active);
            UpdateMaximum(ref maxActive, current);
            try
            {
                await release.Task.WaitAsync(cancellationToken);
                return new TrackedConnection(1, () => { });
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        await using var firstPool = new ConnectionPool<TrackedConnection>(
            2, Factory, connectionBudget: budget);
        await using var secondPool = new ConnectionPool<TrackedConnection>(
            2, Factory, connectionBudget: budget);

        var acquisitions = new[]
        {
            firstPool.GetConnectionLockAsync(SemaphorePriority.Low),
            firstPool.GetConnectionLockAsync(SemaphorePriority.Low),
            secondPool.GetConnectionLockAsync(SemaphorePriority.Low),
            secondPool.GetConnectionLockAsync(SemaphorePriority.Low)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (Volatile.Read(ref started) == 0)
            await Task.Delay(5, timeout.Token);
        await Task.Delay(30, timeout.Token);

        Assert.Equal(1, Volatile.Read(ref started));
        release.TrySetResult();
        var leases = await Task.WhenAll(acquisitions).WaitAsync(timeout.Token);
        Assert.Equal(1, Volatile.Read(ref maxActive));
        foreach (var lease in leases) lease.Dispose();
    }

    [Fact]
    public async Task HandshakeWaiterDoesNotReserveSocketCapacityBeforeItCanCreate()
    {
        var budget = new ConnectionLifetimeBudget(2, 1);
        using var activeCreation = await budget.ReserveCreationAsync(CancellationToken.None);
        using var waiterCts = new CancellationTokenSource();
        var waiting = budget.ReserveCreationAsync(waiterCts.Token).AsTask();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (budget.ForegroundWaiters == 0)
            await Task.Delay(5, timeout.Token);

        Assert.Equal(1, budget.ActiveCreations);
        Assert.Equal(1, budget.ReservedConnections);

        await waiterCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, budget.ActiveCreations);
        Assert.Equal(1, budget.ReservedConnections);
    }

    [Fact]
    public async Task PrewarmDoesNotTakeCapacityAheadOfWaitingForegroundAcquisition()
    {
        var budget = new ConnectionLifetimeBudget(1, 1);
        await using var holderPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionBudget: budget);
        await using var foregroundPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            connectionBudget: budget);
        await using var backgroundPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(3, () => { })),
            connectionBudget: budget);

        await holderPool.PrewarmAsync(1);
        var foreground = foregroundPool.GetConnectionLockAsync(SemaphorePriority.Low);
        await backgroundPool.PrewarmAsync(1).WaitAsync(TimeSpan.FromSeconds(1));

        Assert.False(foreground.IsCompleted);
        Assert.Equal(0, backgroundPool.LiveConnections);

        holderPool.CloseIdleConnections();
        using var lease = await foreground.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(2, lease.Connection.Id);
        Assert.Equal(0, backgroundPool.LiveConnections);
    }

    [Fact]
    public async Task DemandPrewarmUsesReservedHandshakeSlotDuringForegroundBurst()
    {
        var budget = new ConnectionLifetimeBudget(16, 4);
        var foregroundStarted = 0;
        var threeForegroundStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForeground = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var foregroundPool = new ConnectionPool<TrackedConnection>(
            4,
            async ct =>
            {
                if (Interlocked.Increment(ref foregroundStarted) == 3)
                    threeForegroundStarted.TrySetResult();
                await releaseForeground.Task.WaitAsync(ct);
                return new TrackedConnection(1, () => { });
            },
            connectionBudget: budget);
        await using var demandWarmPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(2, () => { })),
            connectionBudget: budget);
        await using var idleWarmPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(3, () => { })),
            connectionBudget: budget);

        var foreground = Enumerable.Range(0, 4)
            .Select(_ => foregroundPool.GetConnectionLockAsync(SemaphorePriority.Low))
            .ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await threeForegroundStarted.Task.WaitAsync(timeout.Token);
        while (budget.ForegroundWaiters == 0)
            await Task.Delay(5, timeout.Token);

        // Ordinary idle maintenance still yields, while the imminent-work
        // prewarm can use the one speculative slot reserved from this four-slot
        // foreground handshake burst.
        await idleWarmPool.PrewarmAsync(1, timeout.Token);
        await demandWarmPool.PrewarmForDemandAsync(1, timeout.Token);

        Assert.Equal(0, idleWarmPool.LiveConnections);
        Assert.Equal(1, demandWarmPool.LiveConnections);
        Assert.Equal(3, Volatile.Read(ref foregroundStarted));

        releaseForeground.TrySetResult();
        var leases = await Task.WhenAll(foreground).WaitAsync(timeout.Token);
        foreach (var lease in leases) lease.Dispose();
    }

    [Fact]
    public async Task IdleValidationReplacementDoesNotCountAsForegroundPendingDemand()
    {
        var created = 0;
        var replacementStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacement = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            async ct =>
            {
                var id = Interlocked.Increment(ref created);
                if (id > 1)
                {
                    replacementStarted.TrySetResult();
                    await releaseReplacement.Task.WaitAsync(ct);
                }
                return new TrackedConnection(id, () => { });
            },
            connectionValidator: (_, _) => ValueTask.FromResult(false),
            validateAfterIdle: TimeSpan.Zero,
            minimumIdleConnections: 1,
            minimumWarmConnections: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await pool.PrewarmAsync(1, timeout.Token);
        var refresh = pool.RefreshWarmConnectionsAsync(1, 1, timeout.Token);
        await replacementStarted.Task.WaitAsync(timeout.Token);

        Assert.Equal(0, pool.PendingAcquisitions);

        releaseReplacement.TrySetResult();
        await refresh;
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(1, pool.IdleConnections);
    }

    [Fact]
    public async Task SharedBudgetWaitersReuseReturnedIdleConnection()
    {
        var budget = new ConnectionLifetimeBudget(1, 1);
        var twoPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            3,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => { })),
            connectionBudget: budget);
        pool.OnConnectionPoolChanged += (_, args) =>
        {
            if (args.Pending >= 2) twoPending.TrySetResult();
        };

        var borrowed = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var firstWaiter = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var secondWaiter = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await twoPending.Task.WaitAsync(TimeSpan.FromSeconds(1));

        borrowed.Dispose();
        var firstReused = await Task.WhenAny(firstWaiter, secondWaiter)
            .WaitAsync(TimeSpan.FromSeconds(1));
        using (var lease = await firstReused)
            Assert.Equal(1, lease.Connection.Id);

        var remainingWaiter = firstReused == firstWaiter ? secondWaiter : firstWaiter;
        using var secondReused = await remainingWaiter.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, secondReused.Connection.Id);
        Assert.Equal(1, pool.LiveConnections);
    }

    [Fact]
    public async Task ReturnedIdleConnectionKeepsManyCreationWaitersMoving()
    {
        var releaseCreations = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var created = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            32,
            async cancellationToken =>
            {
                var id = Interlocked.Increment(ref created);
                if (id > 1) await releaseCreations.Task.WaitAsync(cancellationToken);
                return new TrackedConnection(id, () => { });
            });

        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var completed = 0;
        var waiters = Enumerable.Range(0, 24)
            .Select(async _ =>
            {
                using var lease = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
                Interlocked.Increment(ref completed);
            })
            .ToArray();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        while (Volatile.Read(ref created) < 2)
            await Task.Delay(5, timeout.Token);

        first.Dispose();
        while (Volatile.Read(ref completed) < waiters.Length)
            await Task.Delay(5, timeout.Token);

        Assert.Equal(waiters.Length, Volatile.Read(ref completed));
        Assert.Equal(1, pool.LiveConnections);
        releaseCreations.TrySetResult();
        await Task.WhenAll(waiters);
    }

    [Fact]
    public async Task ReplacementWaitingOnSharedBudgetYieldsToReturnedIdleConnection()
    {
        var budget = new ConnectionLifetimeBudget(2, 2);
        var created = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => { })),
            connectionValidator: (connection, _) => ValueTask.FromResult(connection.Healthy),
            validateAfterIdle: TimeSpan.Zero,
            connectionBudget: budget);
        var held = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var unhealthy = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        unhealthy.Connection.Healthy = false;
        unhealthy.Dispose();

        var competingReservationTask = budget.ReserveCreationAsync(CancellationToken.None).AsTask();
        await Task.Yield();
        var replacement = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        using var competing = await competingReservationTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(replacement.IsCompleted);

        var heldId = held.Connection.Id;
        held.Dispose();
        using var reused = await replacement.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(heldId, reused.Connection.Id);
        Assert.Equal(1, pool.LiveConnections);
        Assert.Equal(2, Volatile.Read(ref created));
    }

    [Fact]
    public async Task SynchronousDisposeCancelsAndDrainsActivePrewarm()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pool = new ConnectionPool<TrackedConnection>(
            1,
            async cancellationToken =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("Factory should have been cancelled.");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }
            });

        var warming = pool.PrewarmAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));

        pool.Dispose();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => warming);
    }

    [Fact]
    public async Task CloseIdleConnectionsReleasesCachedProviderSlots()
    {
        var disposed = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(1, () => Interlocked.Increment(ref disposed))));

        using (await pool.GetConnectionLockAsync(SemaphorePriority.Low))
        {
        }

        pool.CloseIdleConnections();
        Assert.Equal(1, disposed);
        Assert.Equal(0, pool.LiveConnections);
        Assert.Equal(0, pool.IdleConnections);
    }

    [Fact]
    public async Task ColdPoolLimitsConcurrentConnectionCreationWithoutReducingCapacity()
    {
        var releaseFactories = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedFactories = 0;
        var activeFactories = 0;
        var maxActiveFactories = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var pool = new ConnectionPool<TrackedConnection>(
            64,
            async ct =>
            {
                var active = Interlocked.Increment(ref activeFactories);
                var started = Interlocked.Increment(ref startedFactories);
                UpdateMaximum(ref maxActiveFactories, active);
                try
                {
                    await releaseFactories.Task.WaitAsync(ct);
                    return new TrackedConnection(started, () => { });
                }
                finally
                {
                    Interlocked.Decrement(ref activeFactories);
                }
            });

        var leases = Enumerable.Range(0, 64)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token))
            .ToArray();

        while (Volatile.Read(ref startedFactories) < 16 && !timeout.IsCancellationRequested)
            await Task.Delay(10, timeout.Token);

        Assert.Equal(16, Volatile.Read(ref maxActiveFactories));
        releaseFactories.TrySetResult();
        var acquired = await Task.WhenAll(leases);
        Assert.Equal(64, pool.LiveConnections);
        foreach (var lease in acquired) lease.Dispose();
    }

    [Fact]
    public async Task CancelledIdleWinnerReturnsConcurrentlyAcquiredCreationSlot()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var creationCts = new CancellationTokenSource();
        using var idleCts = new CancellationTokenSource();
        // The idle wait wins with cancellation, then creation acquires a slot
        // before the race continuation runs. Neither task can be ignored.
        idleCts.Cancel();
        var idleTask = Task.FromCanceled(idleCts.Token);
        var creationTask = gate.WaitAsync(creationCts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectionPool<TrackedConnection>.CompleteCreationSlotRaceAsync(
                gate, creationCts, idleCts, creationTask, idleTask, idleTask));

        Assert.Equal(1, gate.CurrentCount);
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(1)));
        gate.Release();
    }

    [Fact]
    public async Task CancelledCreationWinnerCancelsAndObservesIdleWait()
    {
        using var gate = new SemaphoreSlim(1, 1);
        using var creationCts = new CancellationTokenSource();
        using var idleCts = new CancellationTokenSource();
        creationCts.Cancel();
        var creationTask = Task.FromCanceled(creationCts.Token);
        var idleTask = Task.Delay(Timeout.InfiniteTimeSpan, idleCts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ConnectionPool<TrackedConnection>.CompleteCreationSlotRaceAsync(
                gate, creationCts, idleCts, creationTask, idleTask, creationTask));

        Assert.True(idleTask.IsCanceled);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task CancelledHandshakeWaiterDoesNotLeakProviderCapacity()
    {
        var releaseFactories = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedFactories = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            17,
            async ct =>
            {
                var id = Interlocked.Increment(ref startedFactories);
                if (id <= 16) await releaseFactories.Task.WaitAsync(ct);
                return new TrackedConnection(id, () => { });
            });

        var firstWave = Enumerable.Range(0, 16)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low))
            .ToArray();
        using var setupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (Volatile.Read(ref startedFactories) < 16)
            await Task.Delay(5, setupTimeout.Token);

        using var cancelledCts = new CancellationTokenSource();
        var cancelledWaiter = pool.GetConnectionLockAsync(SemaphorePriority.Low, cancelledCts.Token);
        await Task.Delay(20, setupTimeout.Token);
        await cancelledCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWaiter);

        releaseFactories.TrySetResult();
        var firstLeases = await Task.WhenAll(firstWave);
        foreach (var lease in firstLeases) lease.Dispose();

        using var capacityTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var fullCapacity = Enumerable.Range(0, 17)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low, capacityTimeout.Token))
            .ToArray();
        var acquired = await Task.WhenAll(fullCapacity);
        Assert.Equal(17, pool.LiveConnections);
        foreach (var lease in acquired) lease.Dispose();
    }

    [Fact]
    public async Task ConcurrentLimitRejectionsDoNotDisableColdPoolWithAcceptedHandshake()
    {
        var allFactoriesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAcceptedFactory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            async _ =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 8) allFactoriesStarted.TrySetResult();
                await allFactoriesStarted.Task;
                if (attempt != 1) throw new TestConnectionLimitException();
                await releaseAcceptedFactory.Task;
                return new TrackedConnection(attempt, () => { });
            },
            connectionCapacityRejected: e => e is TestConnectionLimitException);

        var acquisitions = Enumerable.Range(0, 8)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low))
            .ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await allFactoriesStarted.Task.WaitAsync(timeout.Token);
        while (acquisitions.Count(x => x.IsCompleted) < 7)
            await Task.Delay(5, timeout.Token);

        var rejected = acquisitions.Where(x => x.IsCompleted).ToArray();
        Assert.Equal(7, rejected.Length);
        await Task.WhenAll(rejected.Select(async acquisition =>
            await Assert.ThrowsAsync<TestConnectionLimitException>(() => acquisition)));

        Assert.Equal(1, pool.EffectiveMaxConnections);

        var acceptedAcquisition = acquisitions.Single(x => !x.IsCompleted);
        releaseAcceptedFactory.TrySetResult();
        using var accepted = await acceptedAcquisition.WaitAsync(timeout.Token);
        Assert.Equal(1, pool.LiveConnections);
    }

    [Fact]
    public async Task PrewarmCreatesRequestedIdleConnections()
    {
        var created = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            _ => ValueTask.FromResult(new TrackedConnection(
                Interlocked.Increment(ref created), () => { })),
            minimumIdleConnections: 3);

        await pool.PrewarmAsync(3);

        Assert.Equal(3, created);
        Assert.Equal(3, pool.LiveConnections);
        Assert.Equal(3, pool.IdleConnections);
    }

    [Fact]
    public async Task ProviderLimitReducesCapacityAndReusesAcceptedConnections()
    {
        var attempts = 0;
        var reducedTo = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt > 2) throw new TestConnectionLimitException();
                return ValueTask.FromResult(new TrackedConnection(attempt, () => { }));
            },
            connectionCapacityRejected: e => e is TestConnectionLimitException,
            onConnectionCapacityReduced: (capacity, _) => reducedTo = capacity);

        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var firstId = first.Connection.Id;
        using var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await Assert.ThrowsAsync<TestConnectionLimitException>(
            () => pool.GetConnectionLockAsync(SemaphorePriority.Low));
        Assert.Equal(2, reducedTo);

        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await Task.Delay(20);
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        using var reused = await waiting.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, attempts);
        Assert.Equal(firstId, reused.Connection.Id);
    }

    [Fact]
    public async Task ProviderLimitCapacityClimbsBackAfterRecoveryInterval()
    {
        var attempts = 0;
        await using var pool = new ConnectionPool<TrackedConnection>(
            4,
            _ =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 3) throw new TestConnectionLimitException();
                return ValueTask.FromResult(new TrackedConnection(attempt, () => { }));
            },
            connectionCapacityRejected: e => e is TestConnectionLimitException,
            connectionCapacityRecoveryInterval: TimeSpan.FromMilliseconds(50));

        using var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        using var second = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await Assert.ThrowsAsync<TestConnectionLimitException>(
            () => pool.GetConnectionLockAsync(SemaphorePriority.Low));
        Assert.Equal(2, pool.EffectiveMaxConnections);

        // The provider's account limit is shared with other clients and frees
        // up again. One extra slot per interval lets the pool find the new
        // ceiling instead of staying capped until settings are reloaded.
        await Task.Delay(100);
        using var third = await pool.GetConnectionLockAsync(SemaphorePriority.Low)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(3, pool.EffectiveMaxConnections);
        Assert.Equal(3, pool.LiveConnections);
    }

    [Fact]
    public async Task ProviderLimitWithNoAcceptedConnectionsSurfacesRejectionButStaysRecoverable()
    {
        var accept = false;
        await using var pool = new ConnectionPool<TrackedConnection>(
            8,
            _ => accept
                ? ValueTask.FromResult(new TrackedConnection(1, () => { }))
                : throw new TestConnectionLimitException(),
            connectionCapacityRejected: e => e is TestConnectionLimitException);

        var acquisitions = Enumerable.Range(0, 8)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low))
            .ToArray();

        // Every waiter still surfaces the provider's rejection...
        await Task.WhenAll(acquisitions.Select(async acquisition =>
            await Assert.ThrowsAnyAsync<Exception>(() => acquisition)))
            .WaitAsync(TimeSpan.FromSeconds(1));

        // ...but the pool must never latch into a terminal, self-disabling
        // state: a transient connection-limit rejection is not a permanent
        // outage. Capacity is floored at 1 so the pool stays alive and can
        // recover on its own once the provider accepts connections again.
        Assert.True(pool.AvailableConnections >= 1);

        accept = true;
        using var recovered = await pool.GetConnectionLockAsync(SemaphorePriority.Low)
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, pool.LiveConnections);
    }

    [Fact]
    public async Task ColdActivatedPoolUsesSpeculativeRecoveryWhileForegroundWaits()
    {
        var budget = new ConnectionLifetimeBudget(3, 2);
        var foregroundFactoryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseForegroundFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var speculativeFactoryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeculativeFactory = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var coldFactoryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var foregroundPool = new ConnectionPool<TrackedConnection>(
            1,
            async ct =>
            {
                foregroundFactoryStarted.TrySetResult();
                await releaseForegroundFactory.Task.WaitAsync(ct);
                return new TrackedConnection(1, () => { });
            },
            connectionBudget: budget);
        var queuedForegroundPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(3, () => { })),
            connectionBudget: budget);
        var speculativePool = new ConnectionPool<TrackedConnection>(
            1,
            async ct =>
            {
                speculativeFactoryStarted.TrySetResult();
                await releaseSpeculativeFactory.Task.WaitAsync(ct);
                throw new InvalidOperationException("Release the speculative reservation.");
            },
            connectionBudget: budget);
        var coldPool = new ConnectionPool<TrackedConnection>(
            1,
            _ =>
            {
                coldFactoryStarted.TrySetResult();
                return ValueTask.FromResult(new TrackedConnection(2, () => { }));
            },
            idleTimeout: TimeSpan.FromSeconds(1),
            minimumIdleConnections: 1,
            minimumWarmConnections: 1,
            warmConnectionRefreshInterval: TimeSpan.FromSeconds(1),
            connectionBudget: budget);

        Task<ConnectionLock<TrackedConnection>>? foregroundAcquisition = null;
        Task<ConnectionLock<TrackedConnection>>? queuedForegroundAcquisition = null;
        try
        {
            // Occupy the sole foreground handshake lane, then queue a second
            // foreground caller behind it. The separate demand prewarm holds
            // the sole speculative lane until we release it below.
            foregroundAcquisition = foregroundPool.GetConnectionLockAsync(SemaphorePriority.Low);
            await foregroundFactoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            queuedForegroundAcquisition = queuedForegroundPool.GetConnectionLockAsync(
                SemaphorePriority.Low);
            await WaitUntilAsync(
                () => budget.ForegroundWaiters == 1,
                TimeSpan.FromSeconds(1));

            var speculativePrewarm = speculativePool.PrewarmForDemandAsync(1);
            await speculativeFactoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, budget.ActiveSpeculativeCreations);

            coldPool.ActivateIdlePrewarming();
            // The first maintenance pass begins after 500ms. Before this fix it
            // returned immediately because the queued foreground caller existed;
            // the next retry could not occur for another 500ms.
            await Task.Delay(TimeSpan.FromMilliseconds(600));
            Assert.False(coldFactoryStarted.Task.IsCompleted);

            releaseSpeculativeFactory.TrySetResult();
            await Assert.ThrowsAsync<InvalidOperationException>(() => speculativePrewarm);

            await coldFactoryStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(250));
            await WaitUntilAsync(
                () => coldPool.WarmConnections == 1,
                TimeSpan.FromSeconds(1));

            Assert.False(foregroundAcquisition.IsCompleted);
            Assert.False(queuedForegroundAcquisition.IsCompleted);
            Assert.Equal(1, budget.ForegroundWaiters);
            Assert.Equal(1, coldPool.LiveConnections);
        }
        finally
        {
            // Cancel the queued foreground waiter before releasing the lane it
            // is waiting for; otherwise teardown can legitimately let it win.
            await queuedForegroundPool.DisposeAsync();
            await foregroundPool.DisposeAsync();
            await speculativePool.DisposeAsync();
            await coldPool.DisposeAsync();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => foregroundAcquisition!);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queuedForegroundAcquisition!);
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ReservedConnections);
    }

    [Fact]
    public async Task CreationWaitersReuseConnectionsReturnedDuringLaterHandshakes()
    {
        var attempts = 0;
        var releaseLaterHandshakes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var pool = new ConnectionPool<TrackedConnection>(
            33,
            async ct =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt > 16) await releaseLaterHandshakes.Task.WaitAsync(ct);
                return new TrackedConnection(attempt, () => { });
            });

        var acquisitions = Enumerable.Range(0, 33)
            .Select(_ => pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token))
            .ToArray();

        while (Volatile.Read(ref attempts) < 32)
            await Task.Delay(5, timeout.Token);
        var completedBefore = acquisitions.Where(x => x.IsCompletedSuccessfully).ToHashSet();
        Assert.Equal(16, completedBefore.Count);
        var returnedTask = completedBefore.First();
        var returned = await returnedTask;
        var returnedId = returned.Connection.Id;
        returned.Dispose();

        while (acquisitions.Count(x => x.IsCompletedSuccessfully) == completedBefore.Count)
            await Task.Delay(5, timeout.Token);
        var reusedTask = acquisitions.First(x => x.IsCompletedSuccessfully && !completedBefore.Contains(x));
        var reused = await reusedTask;
        Assert.Equal(returnedId, reused.Connection.Id);
        Assert.Equal(32, Volatile.Read(ref attempts));

        reused.Dispose();
        releaseLaterHandshakes.TrySetResult();
        var all = await Task.WhenAll(acquisitions);
        for (var i = 0; i < acquisitions.Length; i++)
            if (acquisitions[i] != returnedTask && acquisitions[i] != reusedTask)
                all[i].Dispose();
    }

    [Fact]
    public async Task InFlightSpeculativeHandshakeYieldsToReturnedIdleConnection()
    {
        var attempts = 0;
        var speculativeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSpeculative = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            async ct =>
            {
                var attempt = Interlocked.Increment(ref attempts);
                if (attempt == 1) return new TrackedConnection(attempt, () => { });

                speculativeStarted.TrySetResult();
                await releaseSpeculative.Task.WaitAsync(ct);
                return new TrackedConnection(attempt, () => { });
            });

        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        var firstId = first.Connection.Id;
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        await speculativeStarted.Task.WaitAsync(timeout.Token);

        // The waiting acquisition must reuse the returned socket immediately
        // instead of waiting behind the unfinished handshake.
        first.Dispose();
        using var reused = await waiting.WaitAsync(timeout.Token);
        Assert.Equal(firstId, reused.Connection.Id);
        Assert.Equal(2, attempts);

        // The detached handshake is not discarded: with demand still queued, its
        // socket is published when it completes so the pool grows under load.
        var third = pool.GetConnectionLockAsync(SemaphorePriority.Low, timeout.Token);
        releaseSpeculative.TrySetResult();
        using var grown = await third.WaitAsync(timeout.Token);
        Assert.Equal(2, grown.Connection.Id);
        Assert.Equal(2, pool.LiveConnections);
    }

    [Fact]
    public async Task SlowHandshakeCancellationDoesNotDelayReturnedIdleConnection()
    {
        var budget = new ConnectionLifetimeBudget(2, 2);
        var attempt = 0;
        var speculativeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCancellationCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var pool = new ConnectionPool<TrackedConnection>(
            2,
            async ct =>
            {
                var id = Interlocked.Increment(ref attempt);
                if (id == 1) return new TrackedConnection(id, () => { });

                speculativeStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException("The speculative handshake should be cancelled.");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancellationObserved.TrySetResult();
                    await releaseCancellationCleanup.Task;
                    throw;
                }
            },
            connectionBudget: budget);
        await using var competingPool = new ConnectionPool<TrackedConnection>(
            1,
            _ => ValueTask.FromResult(new TrackedConnection(100, () => { })),
            connectionBudget: budget);

        var first = await pool.GetConnectionLockAsync(SemaphorePriority.Low);
        var firstId = first.Connection.Id;
        var waiting = pool.GetConnectionLockAsync(SemaphorePriority.Low);
        await speculativeStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        first.Dispose();
        using var reused = await waiting.WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.Equal(firstId, reused.Connection.Id);

        // The detached handshake still owns its lifetime reservation until its
        // cleanup finishes, preventing an unbounded replacement burst. Pool
        // disposal cancels the detached work and tracks its cleanup instead of
        // leaving an orphaned task.
        var disposing = pool.DisposeAsync().AsTask();
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await competingPool.PrewarmAsync(1).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(disposing.IsCompleted);
        Assert.Equal(0, competingPool.LiveConnections);

        releaseCancellationCleanup.TrySetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(1));
        await competingPool.PrewarmAsync(1).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, competingPool.LiveConnections);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The expected test condition was not reached in time.");
            await Task.Delay(10);
        }
    }

    private static void UpdateMaximum(ref int maximum, int value)
    {
        var observed = Volatile.Read(ref maximum);
        while (value > observed)
        {
            var previous = Interlocked.CompareExchange(ref maximum, value, observed);
            if (previous == observed) return;
            observed = previous;
        }
    }

    private sealed class TrackedConnection(int id, Action onDispose) : IDisposable
    {
        public int Id { get; } = id;
        public bool Healthy { get; set; } = true;
        public void Dispose() => onDispose();
    }

    private sealed class TestConnectionLimitException : Exception
    {
    }
}
