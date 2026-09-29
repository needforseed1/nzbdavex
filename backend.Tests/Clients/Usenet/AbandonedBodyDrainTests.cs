using System.Net;
using System.Net.Sockets;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Clients.Usenet.Concurrency;
using NzbWebDAV.Clients.Usenet.Connections;
using NzbWebDAV.Clients.Usenet.Contexts;
using NzbWebDAV.Models;
using NzbWebDAV.Services;
using NzbWebDAV.Clients.Usenet.Models;

namespace NzbWebDAV.Tests.Clients.Usenet;

/// <summary>
/// A player that seeks aborts its range request with bodies half-read. Those
/// sockets are warm and authenticated; finishing the article on the wire keeps
/// them, where cancelling mid-body leaves the stream out of sync and forces a
/// new connection for the next request.
/// </summary>
public class AbandonedBodyDrainTests
{
    private const int LineLength = 128;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AbortedPlaybackBodyFinishesOnTheWireAndKeepsItsSocket()
    {
        await using var server = await NntpServer.Start(completes: true);
        await using var fixture = Fixture.Create(server.Port, drainGrace: Deadline);
        using var token = Token(SemaphorePriority.High);

        var response = await fixture.Client.DecodedBodyAsync("a", token.Token).WaitAsync(Deadline);
        await response.Stream.ReadAsync(new byte[16]).AsTask().WaitAsync(Deadline);
        token.Cancel();
        await response.Stream.DisposeAsync();
        server.SendRest();

        await WaitUntil(() => fixture.Pool.IdleConnections == 1);
        Assert.Equal(1, fixture.Pool.LiveConnections);
    }

    [Fact]
    public async Task AbortedPlaybackBodyThatNeverFinishesIsReplacedAfterTheGrace()
    {
        await using var server = await NntpServer.Start(completes: false);
        await using var fixture = Fixture.Create(server.Port, drainGrace: TimeSpan.FromMilliseconds(200));
        using var token = Token(SemaphorePriority.High);

        var response = await fixture.Client.DecodedBodyAsync("a", token.Token).WaitAsync(Deadline);
        await response.Stream.ReadAsync(new byte[16]).AsTask().WaitAsync(Deadline);
        token.Cancel();
        await response.Stream.DisposeAsync();

        await WaitUntil(() => fixture.Pool.LiveConnections == 0, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PlaybackBodyAbortedBeforeItsResponseFinishesOnTheWireAndKeepsItsSocket()
    {
        // Read-ahead that is still waiting for the server's 222 when the player
        // ends its range request. The command is already on the wire, so
        // cancelling it now would leave the socket out of sync.
        await using var server = await NntpServer.Start(completes: true, holdStatus: true);
        await using var fixture = Fixture.Create(server.Port, drainGrace: Deadline);
        using var token = Token(SemaphorePriority.High);

        var request = fixture.Client.DecodedBodyAsync("a", token.Token);
        await server.CommandReceived.WaitAsync(Deadline);
        token.Cancel();
        server.SendRest();
        await DisposeIfReturned(request);

        await WaitUntil(() => fixture.Pool.IdleConnections == 1);
        Assert.Equal(1, fixture.Pool.LiveConnections);
    }

    [Fact]
    public async Task PlaybackBodyAbortedBeforeAResponseThatNeverComesIsReplacedAfterTheGrace()
    {
        await using var server = await NntpServer.Start(completes: false, holdStatus: true);
        await using var fixture = Fixture.Create(server.Port, drainGrace: TimeSpan.FromMilliseconds(200));
        using var token = Token(SemaphorePriority.High);

        var request = fixture.Client.DecodedBodyAsync("a", token.Token);
        await server.CommandReceived.WaitAsync(Deadline);
        token.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        await WaitUntil(() => fixture.Pool.LiveConnections == 0, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task NonPlaybackBodyAbortedBeforeItsResponseStillDropsItsSocket()
    {
        await using var server = await NntpServer.Start(completes: true, holdStatus: true);
        await using var fixture = Fixture.Create(server.Port, drainGrace: Deadline);
        using var token = Token(SemaphorePriority.Low);

        var request = fixture.Client.DecodedBodyAsync("a", token.Token);
        await server.CommandReceived.WaitAsync(Deadline);
        token.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.WaitAsync(Deadline));
        await WaitUntil(() => fixture.Pool.LiveConnections == 0);
    }

    [Fact]
    public async Task CancelledNonPlaybackBodyStillDropsItsSocket()
    {
        await using var server = await NntpServer.Start(completes: true);
        await using var fixture = Fixture.Create(server.Port, drainGrace: Deadline);
        using var token = Token(SemaphorePriority.Low);

        var response = await fixture.Client.DecodedBodyAsync("a", token.Token).WaitAsync(Deadline);
        await response.Stream.ReadAsync(new byte[16]).AsTask().WaitAsync(Deadline);
        token.Cancel();
        await response.Stream.DisposeAsync();

        await WaitUntil(() => fixture.Pool.LiveConnections == 0);
    }

    private static async Task DisposeIfReturned(Task<UsenetDecodedBodyResponse> request)
    {
        try
        {
            var response = await request.WaitAsync(Deadline);
            await response.Stream.DisposeAsync();
        }
        catch (OperationCanceledException)
        {
            // The caller is gone either way; only the socket matters here.
        }
    }

    private static ContextualCancellationTokenSource Token(SemaphorePriority priority)
    {
        var source = ContextualCancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        source.SetContext(new DownloadPriorityContext { Priority = priority });
        return source;
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan? within = null)
    {
        var deadline = DateTime.UtcNow + (within ?? Deadline);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Condition was not reached in time.");
            await Task.Delay(10);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required ConnectionPool<INntpClient> Pool { get; init; }
        public required MultiConnectionNntpClient Provider { get; init; }
        public required MultiProviderNntpClient Client { get; init; }

        public static Fixture Create(int port, TimeSpan drainGrace)
        {
            var pool = new ConnectionPool<INntpClient>(1, async ct =>
            {
                var connection = new BaseNntpClient();
                await connection.ConnectAsync("127.0.0.1", port, false, ct);
                await connection.AuthenticateAsync("user", "pass", ct);
                return connection;
            });
            var provider = new MultiConnectionNntpClient(pool, ProviderType.Pooled,
                new ProviderCircuitBreaker("provider"), "provider",
                byteLimit: null, bytesUsedOffset: 0, priority: 0, prepOnly: false, prepSpreadEnabled: false);
            return new Fixture
            {
                Pool = pool, Provider = provider,
                Client = new MultiProviderNntpClient([provider], new ProviderUsageTracker(),
                    abandonedBodyDrainGrace: drainGrace),
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Provider.Dispose();
            await Pool.DisposeAsync();
        }
    }

    private sealed class NntpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(10));
        private readonly TaskCompletionSource _rest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _commandReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _session = Task.CompletedTask;

        private NntpServer(TcpListener listener) => _listener = listener;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public Task CommandReceived => _commandReceived.Task;

        public static Task<NntpServer> Start(bool completes, bool holdStatus = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var server = new NntpServer(listener);
            server._session = server.RunAsync(completes, holdStatus);
            return Task.FromResult(server);
        }

        public void SendRest() => _rest.TrySetResult();

        private async Task RunAsync(bool completes, bool holdStatus)
        {
            var ct = _stop.Token;
            try
            {
                using var socket = await _listener.AcceptTcpClientAsync(ct);
                await using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
                await using var writer = new StreamWriter(stream, Encoding.Latin1, leaveOpen: true) { AutoFlush = true };

                await writer.WriteLineAsync("200 ready");
                await reader.ReadLineAsync(ct);
                await writer.WriteLineAsync("281 authenticated");
                await reader.ReadLineAsync(ct);
                _commandReceived.TrySetResult();
                const int lines = 64;
                if (holdStatus)
                {
                    await _rest.Task.WaitAsync(ct);
                    if (!completes)
                    {
                        // Never answer, but keep the socket open like a hung server.
                        await reader.ReadLineAsync(ct);
                        return;
                    }
                }
                await writer.WriteLineAsync("222 0 <a> body follows");
                await writer.WriteLineAsync($"=ybegin line={LineLength} size={lines * LineLength} name=test.bin");
                for (var i = 0; i < 2; i++) await writer.WriteLineAsync(new string('k', LineLength));

                if (!holdStatus) await _rest.Task.WaitAsync(ct);
                if (!completes) return;
                for (var i = 2; i < lines; i++) await writer.WriteLineAsync(new string('k', LineLength));
                await writer.WriteLineAsync($"=yend size={lines * LineLength}");
                await writer.WriteLineAsync(".");
                // Hold the socket open like a real server waiting for the next command.
                await reader.ReadLineAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try { await _session; } catch { /* the session is test scaffolding */ }
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
