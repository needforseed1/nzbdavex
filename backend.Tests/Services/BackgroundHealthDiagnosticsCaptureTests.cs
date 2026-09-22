using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Database;
using NzbWebDAV.Database.Models.Metrics;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Services.Metrics;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Services;

public class BackgroundHealthDiagnosticsCaptureTests
{
    [Fact]
    public async Task ConcurrentLanesAccumulateWithoutLosingResponses()
    {
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();
        await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(() =>
            BackgroundHealthDiagnosticsCapture.Record("id", "host", 4, 3, 2, 1, 1, 7))));

        Assert.Equal(new BackgroundHealthProviderDiagnostics(
            "id", "host", 4000, 3000, 2000, 1000, 1000, 7000), Assert.Single(capture.Snapshot()));
    }

    [Fact]
    public async Task NestedAndSiblingScopesStayIsolatedAndRestoreTheirParent()
    {
        using var outer = BackgroundHealthDiagnosticsCapture.Begin();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            using var child = BackgroundHealthDiagnosticsCapture.Begin();
            await Task.Yield();
            BackgroundHealthDiagnosticsCapture.Record($"child-{index}", "host", 1, 1, 1, 0, 0, 0);
            Assert.Equal($"child-{index}", Assert.Single(child.Snapshot()).ProviderId);
        }));
        Assert.Empty(outer.Snapshot());
        using (BackgroundHealthDiagnosticsCapture.Begin())
            BackgroundHealthDiagnosticsCapture.Record("nested", "host", 1, 0, 0, 0, 1, 0);
        BackgroundHealthDiagnosticsCapture.Record("outer", "host", 1, 1, 1, 0, 0, 0);
        Assert.Equal("outer", Assert.Single(outer.Snapshot()).ProviderId);
        outer.Dispose();
        Assert.False(BackgroundHealthDiagnosticsCapture.IsActive);
        BackgroundHealthDiagnosticsCapture.Record("late", "host", 1, 0, 0, 0, 1, 0);
        Assert.Single(outer.Snapshot());
    }

    [Fact]
    public async Task SingleLaneHealthCapturesConfirmedMissingWithoutScalarRetry()
    {
        var transport = new StatClient(UsenetResponseType.ArticleExists, pipelineExists: false);
        using var client = CreateClient(transport);
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() =>
            client.CheckAllSegmentsPipelinedAsync(["a", "b"], 2, 1, null,
                CancellationToken.None, qualifyProviders: false));

        var provider = Assert.Single(capture.Snapshot());
        Assert.Equal(2, provider.Attempted);
        Assert.Equal(2, provider.Received);
        Assert.Equal(0, provider.Found);
        Assert.Equal(2, provider.Missing);
        Assert.Equal(0, provider.Failures);
        Assert.Equal(1, transport.PipelineCalls);
        Assert.Equal(0, transport.ScalarCalls);
    }

    [Theory]
    [InlineData(223, 1, 0, 0)]
    [InlineData(430, 0, 1, 0)]
    [InlineData(500, 0, 0, 1)]
    public async Task ScalarResponseCountsNeverTreatUnknownResponsesAsMissing(
        int code, long found, long missing, long failures)
    {
        using var client = CreateClient(new StatClient((UsenetResponseType)code));
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        if (failures > 0)
            await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(() => client.StatAsync("a", CancellationToken.None));
        else
            await client.StatAsync("a", CancellationToken.None);

        var provider = Assert.Single(capture.Snapshot());
        Assert.Equal(1, provider.Attempted);
        Assert.Equal(found + missing, provider.Received);
        Assert.Equal(found, provider.Found);
        Assert.Equal(missing, provider.Missing);
        Assert.Equal(failures, provider.Failures);
    }

    [Theory]
    [InlineData(223, SegmentFetch.FetchStatus.Ok)]
    [InlineData(430, SegmentFetch.FetchStatus.Missing)]
    public async Task ScalarHealthChecksPersistMetricsMatchingTheirVerdict(
        int code, SegmentFetch.FetchStatus expectedStatus)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MetricsDbContext>().UseSqlite(connection).Options;
        await using var db = new MetricsDbContext(options);
        await db.Database.EnsureCreatedAsync();
        using var writer = new MetricsWriter(() => new MetricsDbContext(options));
        using var client = CreateClient(new StatClient((UsenetResponseType)code), writer);
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        var check = client.CheckAllSegmentsAsync(["a"], 1, null, CancellationToken.None);
        if (expectedStatus == SegmentFetch.FetchStatus.Missing)
            await Assert.ThrowsAsync<UsenetArticleNotFoundException>(() => check);
        else
            await check;
        await writer.FlushAsync();

        Assert.Equal(expectedStatus, (await db.SegmentFetches.SingleAsync()).Status);
        Assert.Equal(code == 223 ? 1 : 0, Assert.Single(capture.Snapshot()).Found);
    }

    [Fact]
    public async Task ProviderExceptionIsAnUnansweredFailure()
    {
        using var client = CreateClient(new StatClient(UsenetResponseType.ArticleExists,
            scalarAction: _ => Task.FromException(new IOException("Unavailable"))));
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        await Assert.ThrowsAnyAsync<Exception>(() => client.StatAsync("a", CancellationToken.None));

        var provider = Assert.Single(capture.Snapshot());
        Assert.Equal(1, provider.Attempted);
        Assert.Equal(0, provider.Received);
        Assert.Equal(0, provider.Missing);
        Assert.Equal(1, provider.Failures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationDoesNotBecomeAProviderFailure(bool pipeline)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        async Task Wait(CancellationToken token)
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        using var client = CreateClient(new StatClient(UsenetResponseType.ArticleExists,
            scalarAction: pipeline ? null : Wait, pipelineAction: pipeline ? Wait : null));
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        var operation = pipeline
            ? client.CheckAllSegmentsPipelinedAsync(["a"], 1, 1, null, cancel.Token, qualifyProviders: false)
            : client.StatAsync("a", cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        var provider = Assert.Single(capture.Snapshot());
        Assert.Equal(1, provider.Attempted);
        Assert.Equal(0, provider.Received);
        Assert.Equal(0, provider.Missing);
        Assert.Equal(0, provider.Failures);
    }

    private static MultiProviderNntpClient CreateClient(INntpClient transport, MetricsWriter? writer = null)
    {
        var pool = new ConnectionPool<INntpClient>(1, _ => ValueTask.FromResult(transport));
        var provider = new MultiConnectionNntpClient(pool, ProviderType.Pooled,
            new ProviderCircuitBreaker("host"), "host", null, 0, 0, false, true,
            providerId: "provider-id");
        return new MultiProviderNntpClient([provider], new ProviderUsageTracker(), writer);
    }

    [Fact]
    public async Task CancellationKeepsPartialResponsesWithoutInventingFailuresOrMissingArticles()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        using var client = CreateClient(new StatClient(UsenetResponseType.ArticleExists,
            afterFirstResponse: async token =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }));
        using var capture = BackgroundHealthDiagnosticsCapture.Begin();

        var operation = client.CheckAllSegmentsPipelinedAsync(["a", "b"], 2, 1, null,
            cancel.Token, qualifyProviders: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        var provider = Assert.Single(capture.Snapshot());
        Assert.Equal(2, provider.Attempted);
        Assert.Equal(1, provider.Received);
        Assert.Equal(1, provider.Found);
        Assert.Equal(0, provider.Missing);
        Assert.Equal(0, provider.Failures);
    }

    private sealed class StatClient(
        UsenetResponseType response,
        bool pipelineExists = true,
        Func<CancellationToken, Task>? scalarAction = null,
        Func<CancellationToken, Task>? pipelineAction = null,
        Func<CancellationToken, Task>? afterFirstResponse = null) : NntpClient
    {
        public int ScalarCalls { get; private set; }
        public int PipelineCalls { get; private set; }

        public override async Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken)
        {
            ScalarCalls++;
            if (scalarAction is not null) await scalarAction(cancellationToken);
            return new UsenetStatResponse
            {
                ResponseCode = (int)response, ResponseMessage = "test",
                ArticleExists = response == UsenetResponseType.ArticleExists,
            };
        }

        public override async IAsyncEnumerable<PipelinedStatResult> StatsPipelinedAsync(
            IReadOnlyList<string> segmentIds, int depth,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            PipelineCalls++;
            if (pipelineAction is not null) await pipelineAction(cancellationToken);
            for (var index = 0; index < segmentIds.Count; index++)
            {
                yield return new PipelinedStatResult { SegmentId = segmentIds[index], Exists = pipelineExists };
                if (index == 0 && afterFirstResponse is not null)
                    await afterFirstResponse(cancellationToken);
            }
        }

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken ct) => Task.CompletedTask;
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId id, Action<ArticleBodyResult>? callback, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId id, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId id, Action<ArticleBodyResult>? callback, CancellationToken ct) => throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken ct) => throw new NotSupportedException();
        public override void Dispose() { }
    }
}
