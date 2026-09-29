using System.Text.Json;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Config;
using NzbWebDAV.Database.Models;
using NzbWebDAV.Models;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

/// <summary>
/// An abandoned read-ahead body may keep its socket busy for a short grace so
/// the command can finish on the wire. Its playback permit must not stay busy
/// with it, or the player's next seek waits behind reads nobody needs.
/// </summary>
public class PlaybackPermitReleaseTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task AbandonedReadAheadHandsItsPermitToTheNextRead()
    {
        var inner = new FinishesLaterClient();
        using var client = new DownloadingNntpClient(inner, Config(maxDownloadConnections: 1));
        using var abandoned = Playback();
        var held = await client.AcquireExclusiveConnectionAsync("read-ahead", abandoned.Token);
        _ = client.DecodedBodyAsync("read-ahead", held, abandoned.Token);

        abandoned.Cancel();

        using var next = Playback();
        var granted = await client.AcquireExclusiveConnectionAsync("seek", next.Token).WaitAsync(Deadline);

        // The abandoned command finishing later must not hand out a second permit.
        inner.FinishAll();
        var extra = client.AcquireExclusiveConnectionAsync("extra", next.Token);
        await Task.Delay(50);
        Assert.False(extra.IsCompleted);

        granted.OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);
        (await extra.WaitAsync(Deadline)).OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);
    }

    [Fact]
    public async Task AbandonedDirectBodyHandsItsPermitToTheNextRead()
    {
        var inner = new FinishesLaterClient();
        using var client = new DownloadingNntpClient(inner, Config(maxDownloadConnections: 1));
        using var abandoned = Playback();
        _ = client.DecodedBodyAsync("seek-probe", abandoned.Token);
        await inner.Started.WaitAsync(Deadline);

        abandoned.Cancel();

        using var next = Playback();
        var granted = await client.AcquireExclusiveConnectionAsync("next", next.Token).WaitAsync(Deadline);
        inner.FinishAll();
        granted.OnConnectionReadyAgain!(ArticleBodyResult.Retrieved);
    }

    private static ContextualCancellationTokenSource Playback()
    {
        var source = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        source.SetContext(new DownloadPriorityContext { Priority = SemaphorePriority.High });
        return source;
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

    /// <summary>
    /// Stands in for a provider that finishes a command already on the wire
    /// after its caller has gone: it ignores cancellation and reports the
    /// connection ready only when the test lets it finish.
    /// </summary>
    private sealed class FinishesLaterClient : NntpClient
    {
        private readonly List<Action<ArticleBodyResult>> _pending = [];
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void FinishAll()
        {
            List<Action<ArticleBodyResult>> pending;
            lock (_pending)
            {
                pending = [.. _pending];
                _pending.Clear();
            }

            foreach (var callback in pending) callback(ArticleBodyResult.Retrieved);
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct)
        {
            lock (_pending)
                if (onConnectionReadyAgain is not null) _pending.Add(onConnectionReadyAgain);
            _started.TrySetResult();
            return new TaskCompletionSource<UsenetDecodedBodyResponse>().Task;
        }

        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken ct) =>
            DecodedBodyAsync(segmentId, onConnectionReadyAgain: null, ct);

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId,
            Action<ArticleBodyResult>? onConnectionReadyAgain, CancellationToken ct) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public override void CloseIdleConnections(string? host = null) { }
        public override void Dispose() { }
    }
}
