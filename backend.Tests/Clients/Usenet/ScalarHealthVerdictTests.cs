using System.Collections.Concurrent;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class ScalarHealthVerdictTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComplementaryProvidersVerifyTheUnionOfAvailableArticles(bool pipelined)
    {
        var first = new ScalarStatClient(id => id == "first-only" ? 223 : 430);
        var second = new ScalarStatClient(id => id == "second-only" ? 223 : 430);
        using var client = Client(Provider(first, "first"), Provider(second, "second"));

        if (pipelined)
            await client.CheckAllSegmentsPipelinedAsync(["first-only", "second-only"], 2, 1,
                null, CancellationToken.None, qualifyProviders: false).WaitAsync(TimeSpan.FromSeconds(10));
        else
            await Check(client, ["first-only", "second-only"]);

        Assert.Contains("first-only", first.Found);
        Assert.Contains("second-only", second.Found);
    }

    [Fact]
    public async Task EveryEligibleProviderAnsweringMissingConfirmsMissing()
    {
        var first = new ScalarStatClient(_ => 430);
        var second = new ScalarStatClient(_ => 430);
        using var client = Client(Provider(first, "first"), Provider(second, "second"));

        var error = await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => Check(client, ["article"]));

        Assert.Equal("article", error.SegmentId);
        Assert.Contains("article", first.Requested);
        Assert.Contains("article", second.Requested);
    }

    [Fact]
    public async Task SkippingATrippedProviderCannotConfirmMissing()
    {
        var unavailable = new ScalarStatClient(_ => 223);
        var missing = new ScalarStatClient(_ => 430);
        var breaker = new ProviderCircuitBreaker("unavailable");
        for (var i = 0; i < 3; i++) breaker.RecordFailure();
        using var client = Client(Provider(unavailable, "unavailable", breaker), Provider(missing, "missing"));

        await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(() => Check(client, ["article"]));

        Assert.Empty(unavailable.Requested);
        Assert.Contains("article", missing.Requested);
    }

    [Fact]
    public async Task ProviderTimeoutFollowedByMissingRemainsUnverified()
    {
        var unavailable = new ScalarStatClient(_ => null);
        var missing = new ScalarStatClient(_ => 430);
        using var client = Client(Provider(unavailable, "unavailable"), Provider(missing, "missing"));

        await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(() => Check(client, ["article"]));

        Assert.Contains("article", unavailable.Requested);
        Assert.Contains("article", missing.Requested);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(500)]
    [InlineData(502)]
    public async Task UnexpectedResponseFollowedByMissingRemainsUnverified(int responseCode)
    {
        var unavailable = new ScalarStatClient(_ => responseCode);
        var missing = new ScalarStatClient(_ => 430);
        using var client = Client(Provider(unavailable, "unavailable"), Provider(missing, "missing"));

        await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(() => Check(client, ["article"]));

        Assert.Contains("article", unavailable.Requested);
        Assert.Contains("article", missing.Requested);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(480)]
    [InlineData(500)]
    public async Task AvailableArticleOnAnotherProviderOverridesEarlierFailure(int? responseCode)
    {
        var unavailable = new ScalarStatClient(_ => responseCode);
        var available = new ScalarStatClient(_ => 223);
        using var client = Client(Provider(unavailable, "unavailable"), Provider(available, "available"));

        await Check(client, ["article"]);

        Assert.Contains("article", unavailable.Requested);
        Assert.Contains("article", available.Found);
    }

    private static Task Check(MultiProviderNntpClient client, string[] articles) =>
        client.CheckAllSegmentsAsync(articles, 1, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

    private static MultiProviderNntpClient Client(params MultiConnectionNntpClient[] providers) =>
        new(providers.ToList(), new ProviderUsageTracker(),
            providerAttemptTimeout: TimeSpan.FromMilliseconds(150),
            providerOperationTimeout: TimeSpan.FromSeconds(3));

    private static MultiConnectionNntpClient Provider(
        INntpClient transport, string host, ProviderCircuitBreaker? breaker = null) =>
        new(new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult(transport)),
            ProviderType.Pooled, breaker ?? new ProviderCircuitBreaker(host), host,
            byteLimit: null, bytesUsedOffset: 0, priority: 0, prepOnly: false, prepSpreadEnabled: true);

    private sealed class ScalarStatClient(Func<string, int?> response) : NntpClient
    {
        public ConcurrentQueue<string> Requested { get; } = new();
        public ConcurrentQueue<string> Found { get; } = new();

        public override async Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
        {
            Requested.Enqueue(segmentId);
            var code = response(segmentId);
            if (code is null) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (code == 223) Found.Enqueue(segmentId);
            return new UsenetStatResponse
            {
                ResponseCode = code!.Value,
                ResponseMessage = $"{code} scripted STAT response",
                ArticleExists = code == 223,
            };
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
