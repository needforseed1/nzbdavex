using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ConnectionLifetimeBudgetPriorityTests
{
    [Fact]
    public async Task PlaybackGetsNextForegroundSlotBeforeEarlierBackgroundWaiter()
    {
        var budget = new ConnectionLifetimeBudget(64, 32);
        var held = new List<ConnectionLifetimeBudget.CreationReservation>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            for (var i = 0; i < 24; i++)
                held.Add(await budget.ReserveCreationAsync(timeout.Token));

            var background = budget.ReserveCreationAsync(timeout.Token).AsTask();
            var playback = budget.ReserveCreationAsync(false, SemaphorePriority.High, timeout.Token).AsTask();
            Assert.Equal(2, budget.ForegroundWaiters);

            // Imminent-work warming retains its eight separate handshake slots.
            for (var i = 0; i < 8; i++)
            {
                Assert.True(budget.TryReserveCreation(false, true, out var speculative));
                held.Add(speculative);
            }
            Assert.False(budget.TryReserveCreation(false, true, out _));
            Assert.Equal(32, budget.ActiveCreations);
            Assert.Equal(8, budget.ActiveSpeculativeCreations);

            held[0].Dispose();
            using (var admittedPlayback = await playback.WaitAsync(timeout.Token))
            {
                Assert.False(background.IsCompleted);
                Assert.Equal(32, budget.ActiveCreations);
                Assert.Equal(8, budget.ActiveSpeculativeCreations);
            }
            using var admittedBackground = await background.WaitAsync(timeout.Token);
        }
        finally
        {
            foreach (var reservation in held) reservation.Dispose();
        }
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ActiveSpeculativeCreations);
        Assert.Equal(0, budget.ForegroundWaiters);
        Assert.Equal(0, budget.ReservedConnections);
    }

    [Fact]
    public async Task PlaybackAlsoWinsWhenSpeculativeWorkHoldsTheEntireGlobalQuota()
    {
        var budget = new ConnectionLifetimeBudget(4, 1);
        Assert.True(budget.TryReserveCreation(out var speculative));
        using (speculative)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var background = budget.ReserveCreationAsync(timeout.Token).AsTask();
            var playback = budget.ReserveCreationAsync(false, SemaphorePriority.High, timeout.Token).AsTask();
            Assert.False(background.IsCompleted);
            Assert.False(playback.IsCompleted);

            speculative.Dispose();
            using (var admittedPlayback = await playback.WaitAsync(timeout.Token))
            {
                Assert.False(background.IsCompleted);
                Assert.False(budget.TryReserveCreation(false, true, out _));
            }
            using var admittedBackground = await background.WaitAsync(timeout.Token);
        }
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ReservedConnections);
    }

    [Theory]
    [InlineData(SemaphorePriority.Low)]
    [InlineData(SemaphorePriority.High)]
    public async Task CancelledQueuedHandshakeDoesNotConsumeTheNextSlot(SemaphorePriority priority)
    {
        var budget = new ConnectionLifetimeBudget(4, 1);
        using var held = await budget.ReserveCreationAsync(CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        var waiting = budget.ReserveCreationAsync(false, priority, cancelled.Token).AsTask();
        Assert.Equal(1, budget.ForegroundWaiters);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, budget.ForegroundWaiters);
        Assert.Equal(1, budget.ActiveCreations);
        Assert.Equal(1, budget.ReservedConnections);

        held.Dispose();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var next = await budget.ReserveCreationAsync(false, SemaphorePriority.High, timeout.Token);
        Assert.Equal(1, budget.ActiveCreations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationWhileWaitingForSocketCapacityReleasesHandshakeAdmission(bool recovery)
    {
        var budget = new ConnectionLifetimeBudget(1, 1);
        using (var connection = await budget.ReserveCreationAsync(CancellationToken.None))
            connection.Commit();

        using var cancelled = new CancellationTokenSource();
        var waiting = budget.ReserveCreationAsync(recovery, SemaphorePriority.High, cancelled.Token).AsTask();
        Assert.Equal(1, budget.ActiveCreations);
        Assert.Equal(1, budget.ForegroundWaiters);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ForegroundWaiters);
        Assert.Equal(1, budget.ReservedConnections);
        Assert.Equal(0, budget.AvailableStandardCapacity);

        budget.ReleaseConnection();
        Assert.Equal(0, budget.ReservedConnections);
        Assert.Equal(1, budget.AvailableStandardCapacity);
    }

    [Fact]
    public async Task AlreadyCancelledCallerCannotAcquireAnAvailableHandshake()
    {
        var budget = new ConnectionLifetimeBudget(1, 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            budget.ReserveCreationAsync(false, SemaphorePriority.High, cancelled.Token).AsTask());
        Assert.Equal(0, budget.ForegroundWaiters);
        Assert.Equal(0, budget.ActiveCreations);
        Assert.Equal(0, budget.ReservedConnections);
    }

    [Fact]
    public async Task CancellationRacingAdmissionCannotLeakHandshakeOrSocketCapacity()
    {
        var budget = new ConnectionLifetimeBudget(2, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        for (var attempt = 0; attempt < 16; attempt++)
        {
            using var held = await budget.ReserveCreationAsync(timeout.Token);
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var waiting = budget.ReserveCreationAsync(false, SemaphorePriority.High, cancelled.Token).AsTask();
            await Task.WhenAll(Task.Run(held.Dispose), Task.Run(cancelled.Cancel));
            try
            {
                using var admitted = await waiting.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
            {
            }
            Assert.Equal(0, budget.PlaybackCreationWaiters);
            Assert.Equal(0, budget.ForegroundWaiters);
            Assert.Equal(0, budget.ActiveCreations);
            Assert.Equal(0, budget.ReservedConnections);
            Assert.Equal(2, budget.AvailableStandardCapacity);
        }
    }
}
