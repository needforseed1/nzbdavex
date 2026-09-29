using System.Text.Json;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

/// <summary>
/// A seek or probe the player is blocked on must not queue behind another
/// request's read-ahead for a playback permit or a provider connection.
/// </summary>
public class UrgentReadTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task UrgentWaiterIsServedBeforeEarlierReadAhead()
    {
        using var gate = new PrioritizedSemaphore(1, 1);
        await gate.WaitAsync(SemaphorePriority.High);
        var readAhead = gate.WaitAsync(SemaphorePriority.High);
        var urgent = gate.WaitAsync(SemaphorePriority.High, urgent: true);

        gate.Release(SemaphorePriority.High);

        await urgent.WaitAsync(Deadline);
        Assert.False(readAhead.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await readAhead.WaitAsync(Deadline);
    }

    [Fact]
    public async Task UrgentWaitersKeepTheirArrivalOrder()
    {
        using var gate = new PrioritizedSemaphore(1, 1);
        await gate.WaitAsync(SemaphorePriority.High);
        var readAhead = gate.WaitAsync(SemaphorePriority.High);
        var first = gate.WaitAsync(SemaphorePriority.High, urgent: true);
        var second = gate.WaitAsync(SemaphorePriority.High, urgent: true);

        gate.Release(SemaphorePriority.High);
        await first.WaitAsync(Deadline);
        Assert.False(second.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await second.WaitAsync(Deadline);
        Assert.False(readAhead.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await readAhead.WaitAsync(Deadline);
    }

    [Fact]
    public async Task CancelledUrgentWaiterLeavesTheQueueConsistent()
    {
        using var gate = new PrioritizedSemaphore(1, 1);
        await gate.WaitAsync(SemaphorePriority.High);
        var readAhead = gate.WaitAsync(SemaphorePriority.High);
        using var cancel = new CancellationTokenSource();
        var urgent = gate.WaitAsync(SemaphorePriority.High, cancel.Token, urgent: true);
        var later = gate.WaitAsync(SemaphorePriority.High, urgent: true);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => urgent);
        gate.Release(SemaphorePriority.High);

        await later.WaitAsync(Deadline);
        Assert.False(readAhead.IsCompleted);
        gate.Release(SemaphorePriority.High);
        await readAhead.WaitAsync(Deadline);
    }

    [Fact]
    public async Task UrgentReadTakesTheNextPoolConnectionAheadOfReadAhead()
    {
        await using var pool = new ConnectionPool<object>(1, _ => ValueTask.FromResult(new object()));
        var held = await pool.GetConnectionLockAsync(SemaphorePriority.High);
        var readAhead = pool.GetConnectionLockAsync(SemaphorePriority.High);
        Task<ConnectionLock<object>> urgent;
        using (UrgentRead.Scope(true))
            urgent = pool.GetConnectionLockAsync(SemaphorePriority.High);

        held.Dispose();

        using var granted = await urgent.WaitAsync(Deadline);
        Assert.False(readAhead.IsCompleted);
        granted.Dispose();
        (await readAhead.WaitAsync(Deadline)).Dispose();
    }

    [Fact]
    public async Task UrgentReadTakesTheNextPlaybackPermitAheadOfReadAhead()
    {
        using var client = new DownloadingNntpClient(new NntpClientStub(), Config(maxDownloadConnections: 1));
        using var playback = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        playback.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        var held = await client.AcquireExclusiveConnectionAsync("held", playback.Token);
        var readAhead = client.AcquireExclusiveConnectionAsync("read-ahead", playback.Token);
        Task<UsenetExclusiveConnection> urgent;
        using (UrgentRead.Scope(true))
            urgent = client.AcquireExclusiveConnectionAsync("urgent", playback.Token);

        held.OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);

        var granted = await urgent.WaitAsync(Deadline);
        Assert.False(readAhead.IsCompleted);
        granted.OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);
        (await readAhead.WaitAsync(Deadline)).OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);
    }

    private static ConfigManager Config(int maxDownloadConnections)
    {
        var providers = new UsenetProviderConfig
        {
            Providers =
            [
                new UsenetProviderConfig.ConnectionDetails
                {
                    Type = ProviderType.Pooled, Host = "news.example", Port = 563, UseSsl = true,
                    User = "user", Pass = "pass", MaxConnections = 4,
                },
            ],
        };
        var config = new ConfigManager();
        config.UpdateValues([
            new ConfigItem { ConfigName = "usenet.providers", ConfigValue = JsonSerializer.Serialize(providers) },
            new ConfigItem
            {
                ConfigName = "usenet.max-download-connections", ConfigValue = maxDownloadConnections.ToString(),
            },
        ]);
        return config;
    }

    private sealed class NntpClientStub : NntpClient
    {
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
