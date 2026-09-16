using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Models;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using UsenetSharp.Exceptions;
using UsenetSharp.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class PipelinedStatProtocolVerdictTests
{
    [Theory]
    [InlineData(480, false)]
    [InlineData(500, false)]
    [InlineData(502, false)]
    [InlineData(480, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    public async Task DefaultScalarHealthAndPipelineAdapterRejectOperationalErrors(
        int responseCode, bool pipeline)
    {
        using var client = new ScalarClient(responseCode);

        await Assert.ThrowsAsync<UsenetProtocolException>(async () =>
        {
            if (pipeline)
            {
                await foreach (var _ in client.StatsPipelinedAsync(["article"], 1, CancellationToken.None))
                    Assert.Fail("An operational error must not yield an article verdict.");
            }
            else
            {
                await client.CheckAllSegmentsAsync(["article"], 1, null, CancellationToken.None);
            }
        });
    }

    [Theory]
    [InlineData(480, false)]
    [InlineData(500, false)]
    [InlineData(502, false)]
    [InlineData(480, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    public async Task OperationalErrorCannotConfirmMissingButAnotherProviderCanConfirmFound(
        int responseCode, bool fallbackHasArticle)
    {
        await using var faultyServer = new StatServer(_ => responseCode);
        await using var fallbackServer = new StatServer(_ => fallbackHasArticle ? 223 : 430);
        using var faulty = Provider(faultyServer, "faulty", 0);
        using var fallback = Provider(fallbackServer, "fallback", 1);
        using var client = new MultiProviderNntpClient([faulty, fallback], new ProviderUsageTracker());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await faulty.PrewarmAsync(1, deadline.Token);
        await fallback.PrewarmAsync(1, deadline.Token);

        var check = client.CheckAllSegmentsPipelinedAsync(
            ["article"], 1, 1, null, deadline.Token, qualifyProviders: false);
        if (fallbackHasArticle)
        {
            await check;
        }
        else
        {
            var error = await Assert.ThrowsAsync<UsenetArticleUnverifiableException>(() => check);
            Assert.Equal(["article"], error.SegmentIds);
            Assert.Contains("faulty", error.UnavailableProviders);
        }

        Assert.Contains("article", faultyServer.Requests);
        Assert.Equal(["article"], fallbackServer.Requests);
        // The initial failure gets one operation-wide recovery attempt, not an
        // unbounded series of reconnects. A successful peer needs no recovery.
        Assert.Equal(fallbackHasArticle ? 1 : 2, faultyServer.ConnectionCount);
    }

    [Fact]
    public async Task ProtocolErrorRetriesOnlyTheUnresolvedTailOnAnotherProvider()
    {
        await using var partialServer = new StatServer(id => id == "a" ? 223 : 480);
        await using var fallbackServer = new StatServer(_ => 223);
        using var partial = Provider(partialServer, "partial", 0);
        using var fallback = Provider(fallbackServer, "fallback", 1);
        using var client = new MultiProviderNntpClient([partial, fallback], new ProviderUsageTracker());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await partial.PrewarmAsync(1, deadline.Token);
        await fallback.PrewarmAsync(1, deadline.Token);

        await client.CheckAllSegmentsPipelinedAsync(
            ["a", "b", "c"], 3, 1, null, deadline.Token, qualifyProviders: false);

        Assert.Equal(["b", "c"], fallbackServer.Requests);
        Assert.Equal(1, partialServer.ConnectionCount);
        Assert.Equal(0, partial.LiveConnections);
        Assert.Equal(0, partial.ActiveConnections);
        Assert.Equal(0, fallback.ActiveConnections);
    }

    private static MultiConnectionNntpClient Provider(StatServer server, string name, int priority) => new(
        new ConnectionPool<INntpClient>(1, async token =>
        {
            var client = new BaseNntpClient();
            try
            {
                await client.ConnectAsync("127.0.0.1", server.Port, false, token);
                await client.AuthenticateAsync("user", "pass", token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }), ProviderType.Pooled, new ProviderCircuitBreaker(name), name,
        byteLimit: null, bytesUsedOffset: 0, priority, prepOnly: false, prepSpreadEnabled: true);

    private sealed class ScalarClient(int responseCode) : NntpClient
    {
        public override Task<UsenetStatResponse> StatAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            Task.FromResult(new UsenetStatResponse
            {
                ResponseCode = responseCode,
                ResponseMessage = $"{responseCode} unavailable",
                ArticleExists = responseCode == 223,
            });

        public override Task ConnectAsync(string host, int port, bool useSsl, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetResponse> AuthenticateAsync(string user, string pass, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetHeadResponse> HeadAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedBodyResponse> DecodedBodyAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(SegmentId segmentId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDecodedArticleResponse> DecodedArticleAsync(
            SegmentId segmentId, Action<ArticleBodyResult>? callback, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task<UsenetDateResponse> DateAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override void Dispose() { }
    }

    private sealed class StatServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _lifetime = new(TimeSpan.FromSeconds(15));
        private readonly Task _server;
        private int _connectionCount;
        public int Port { get; }
        public ConcurrentQueue<string> Requests { get; } = new();
        public int ConnectionCount => Volatile.Read(ref _connectionCount);

        public StatServer(Func<string, int> responseCode)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _server = RunAsync(responseCode);
        }

        private async Task RunAsync(Func<string, int> responseCode)
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    using var socket = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                    Interlocked.Increment(ref _connectionCount);
                    try
                    {
                        await using var stream = socket.GetStream();
                        using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                        await using var writer = new StreamWriter(stream, Encoding.Latin1, leaveOpen: true)
                        {
                            AutoFlush = true,
                        };
                        await writer.WriteLineAsync("200 ready");
                        Assert.StartsWith("AUTHINFO USER", await reader.ReadLineAsync(_lifetime.Token));
                        await writer.WriteLineAsync("281 authenticated");
                        while (await reader.ReadLineAsync(_lifetime.Token) is { } command)
                        {
                            Assert.StartsWith("STAT <", command);
                            Assert.EndsWith(">", command);
                            var id = command[6..^1];
                            Requests.Enqueue(id);
                            var code = responseCode(id);
                            await writer.WriteLineAsync(code == 223 ? $"223 0 <{id}>" : $"{code} unavailable");
                        }
                    }
                    catch (IOException)
                    {
                        // A protocol error deliberately closes a socket before
                        // the remaining responses can be consumed.
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _lifetime.CancelAsync();
            _listener.Stop();
            await _server;
            _lifetime.Dispose();
        }
    }
}
