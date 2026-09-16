using NzbWebDAV.Database.Models;
using NzbWebDAV.Queue;

namespace NzbWebDAV.Tests.Queue;

public class QueueManagerTests
{
    [Fact]
    public async Task RemovalThatWinsTheLockPreventsTheItemFromStarting()
    {
        using var gate = new SemaphoreSlim(1, 1);
        QueueItem? queued = new() { Id = Guid.NewGuid() };
        var starts = 0;

        // Removal owns the same gate used by selection/publication.
        await gate.WaitAsync();
        var processing = QueueManager.GetAndStartQueueItemAsync(gate,
            () => Task.FromResult<(QueueItem?, Stream?)>((queued, null)),
            (_, _) => starts++, CancellationToken.None);
        Assert.False(processing.IsCompleted);
        queued = null;
        gate.Release();

        var selected = await processing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(selected.queueItem);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task RemovalDuringSelectionSeesThePublishedJobBeforeItDeletes()
    {
        using var gate = new SemaphoreSlim(1, 1);
        var selectionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSelection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new QueueItem { Id = Guid.NewGuid() };
        QueueItem? active = null;
        var removed = false;
        var events = new List<string>();

        var processing = QueueManager.GetAndStartQueueItemAsync(gate,
            async () =>
            {
                events.Add("selected");
                selectionStarted.SetResult();
                await finishSelection.Task;
                return (item, null);
            },
            (selected, _) =>
            {
                Assert.False(removed);
                active = selected;
                events.Add("started");
            }, CancellationToken.None);
        await selectionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var removal = RemoveAsync();
        Assert.False(removal.IsCompleted);
        finishSelection.SetResult();
        await Task.WhenAll(processing, removal).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["selected", "started", "cancelled", "removed"], events);
        Assert.Null(active);

        async Task RemoveAsync()
        {
            await gate.WaitAsync();
            try
            {
                // Mirrors the public removal contract: cancel published work
                // before deleting the queued row, while retaining the gate.
                Assert.Same(item, active);
                events.Add("cancelled");
                active = null;
                removed = true;
                events.Add("removed");
            }
            finally
            {
                gate.Release();
            }
        }
    }

    [Fact]
    public async Task CancellationWhileWaitingForRemovalDoesNotSelectOrStartWork()
    {
        using var gate = new SemaphoreSlim(0, 1);
        using var cancellation = new CancellationTokenSource();
        var selected = false;
        var started = false;
        var processing = QueueManager.GetAndStartQueueItemAsync(gate,
            () =>
            {
                selected = true;
                return Task.FromResult<(QueueItem?, Stream?)>((new QueueItem(), null));
            }, (_, _) => started = true, cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        Assert.False(selected);
        Assert.False(started);
    }
}
