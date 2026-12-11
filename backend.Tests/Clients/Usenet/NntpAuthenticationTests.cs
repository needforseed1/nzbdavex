using System.Net;
using System.Net.Sockets;
using System.Text;
using NzbWebDAV.Clients.Usenet;
using NzbWebDAV.Exceptions;
using NzbWebDAV.Extensions;

namespace NzbWebDAV.Tests.Clients.Usenet;

public class NntpAuthenticationTests
{
    [Theory]
    [InlineData("502 Too many connections.")]
    [InlineData("482 Connection limit reached")]
    [InlineData("481 Maximum connections exceeded")]
    public async Task ConnectionLimitAuthResponseIsClassifiedAsConnectionLimit(string authResponse)
    {
        await using var server = ScriptedNntpServer.Start("200 ready", authResponse);
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        var failure = await Assert.ThrowsAsync<CouldNotLoginToUsenetException>(
            () => client.AuthenticateAsync("user", "pass", server.Timeout));

        Assert.IsType<UsenetConnectionLimitException>(failure.InnerException);
        Assert.Contains(authResponse[..3], failure.Message);
        Assert.Contains("connection limit", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("481 Authentication failed")]
    [InlineData("502 Authentication rejected")]
    [InlineData("482 Invalid username or password")]
    [InlineData("502 Access denied to your node")]
    [InlineData("482 Temporarily unavailable")]
    [InlineData("502 Too many connection attempts")]
    [InlineData("502")]
    [InlineData("482")]
    public async Task OtherLoginRefusalsPreserveCodeWithoutReducingCapacity(string authResponse)
    {
        await using var server = ScriptedNntpServer.Start("200 ready", authResponse);
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        var failure = await Assert.ThrowsAsync<CouldNotLoginToUsenetException>(
            () => client.AuthenticateAsync("user", "pass", server.Timeout));

        Assert.False(failure.TryGetCausingException(out UsenetConnectionLimitException _));
        Assert.Contains(authResponse[..3], failure.Message);
    }

    [Theory]
    [InlineData("502 Access denied to your node", "502", "access denied")]
    [InlineData("Malformed response", "no code", "invalid NNTP reply")]
    public async Task LoginRefusalRecordsSafeReasonWhenProviderEchoesCredentials(
        string reply, string expectedCode, string expectedReason)
    {
        const string username = "subscriber@example.test";
        const string password = "secret-test-value";
        await using var server = ScriptedNntpServer.Start("200 ready",
            $"{reply} for {username} with password {password}");
        using var client = new BaseNntpClient();
        await client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout);

        var failure = await Assert.ThrowsAsync<CouldNotLoginToUsenetException>(
            () => client.AuthenticateAsync(username, password, server.Timeout));

        Assert.Contains(expectedCode, failure.Message);
        Assert.Contains(expectedReason, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(username, failure.ToString());
        Assert.DoesNotContain(password, failure.ToString());
    }

    [Theory]
    [InlineData("502 Too many connections")]
    [InlineData("400 Connection limit exceeded, try again later")]
    public async Task ConnectionLimitGreetingIsClassifiedAsConnectionLimit(string greeting)
    {
        await using var server = ScriptedNntpServer.Start(greeting);
        using var client = new BaseNntpClient();

        var failure = await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(
            () => client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout));

        Assert.True(failure.TryGetCausingException(out UsenetConnectionLimitException _));
        Assert.Contains(greeting[..3], failure.Message);
        Assert.Contains("connection limit", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("400 Service discontinued")]
    [InlineData("502 Access denied to your node")]
    [InlineData("482 Temporarily unavailable")]
    public async Task UnrelatedGreetingRejectionIsNotClassifiedAsConnectionLimit(string greeting)
    {
        await using var server = ScriptedNntpServer.Start(greeting);
        using var client = new BaseNntpClient();

        var failure = await Assert.ThrowsAsync<CouldNotConnectToUsenetException>(
            () => client.ConnectAsync("127.0.0.1", server.Port, false, server.Timeout));

        Assert.False(failure.TryGetCausingException(out UsenetConnectionLimitException _));
        Assert.Contains(greeting[..3], failure.Message);
    }

    private sealed class ScriptedNntpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(5));
        private readonly Task _session;

        private ScriptedNntpServer(string greeting, string? authResponse)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _session = RunAsync(greeting, authResponse, _timeout.Token);
        }

        public int Port { get; }
        public CancellationToken Timeout => _timeout.Token;

        public static ScriptedNntpServer Start(string greeting, string? authResponse = null) =>
            new(greeting, authResponse);

        private async Task RunAsync(string greeting, string? authResponse, CancellationToken cancellationToken)
        {
            using var socket = await _listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.Latin1, leaveOpen: true);
            await using var writer = new StreamWriter(stream, Encoding.Latin1, leaveOpen: true)
            {
                AutoFlush = true,
            };

            await writer.WriteLineAsync(greeting);
            if (authResponse is null) return;
            Assert.StartsWith("AUTHINFO USER", await reader.ReadLineAsync(cancellationToken));
            await writer.WriteLineAsync(authResponse);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _session;
            }
            finally
            {
                _listener.Stop();
                _timeout.Dispose();
            }
        }
    }
}
