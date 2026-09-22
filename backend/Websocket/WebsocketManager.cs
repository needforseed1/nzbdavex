using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Http;
using NzbWebDAV.Extensions;
using NzbWebDAV.Utils;
using Serilog;

namespace NzbWebDAV.Websocket;

public class WebsocketManager
{
    private readonly TimeSpan _sendTimeout;
    private readonly HashSet<WebSocket> _authenticatedSockets = [];
    private readonly Dictionary<WebsocketTopic, string> _lastMessage = new();
    private static readonly ConditionalWeakTable<WebSocket, SemaphoreSlim> SendLocks = new();

    public WebsocketManager() : this(TimeSpan.FromSeconds(5)) { }

    internal WebsocketManager(TimeSpan sendTimeout) => _sendTimeout = sendTimeout;

    public async Task HandleRoute(HttpContext context)
    {
        if (context.WebSockets.IsWebSocketRequest)
        {
            using var webSocket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            if (!await Authenticate(webSocket).ConfigureAwait(false))
            {
                Log.Warning($"Closing unauthenticated websocket connection from {context.Connection.RemoteIpAddress}");
                await CloseUnauthorizedConnection(webSocket).ConfigureAwait(false);
                return;
            }

            await HandleAuthenticatedSocket(webSocket).ConfigureAwait(false);
        }
        else
        {
            context.Response.StatusCode = 400;
        }
    }

    internal async Task HandleAuthenticatedSocket(WebSocket webSocket)
    {
        Task replay;
        lock (_authenticatedSockets)
        {
            // Queue the complete snapshot before any live update can target
            // this socket, so an older replay never replaces a newer state.
            replay = Task.WhenAll(_lastMessage
                .Where(message => message.Key.Type == WebsocketTopic.TopicType.State)
                .Select(message => SendMessage(webSocket, message.Key, message.Value)));
            _authenticatedSockets.Add(webSocket);
        }
        try
        {
            await replay.ConfigureAwait(false);
            await WaitForDisconnected(webSocket).ConfigureAwait(false);
        }
        finally
        {
            lock (_authenticatedSockets)
                _authenticatedSockets.Remove(webSocket);
        }
    }

    /// <summary>
    /// Send a message to all authenticated websockets.
    /// </summary>
    /// <param name="topic">The topic of the message to send</param>
    /// <param name="message">The message to send</param>
    public Task SendMessage(WebsocketTopic topic, string message)
    {
        var topicMessage = new TopicMessage(topic, message);
        var bytes = new ArraySegment<byte>(Encoding.UTF8.GetBytes(topicMessage.ToJson()));
        lock (_authenticatedSockets)
        {
            _lastMessage[topic] = message;
            return Task.WhenAll(_authenticatedSockets.Select(x => SendMessage(x, bytes)));
        }
    }

    /// <summary>
    /// Ensure a websocket sends a valid api key.
    /// </summary>
    /// <param name="socket">The websocket to authenticate.</param>
    /// <returns>True if authenticated, False otherwise.</returns>
    private static async Task<bool> Authenticate(WebSocket socket)
    {
        var apiKey = await ReceiveAuthToken(socket).ConfigureAwait(false);
        return apiKey == EnvironmentUtil.GetRequiredVariable("FRONTEND_BACKEND_API_KEY");
    }

    /// <summary>
    /// Ignore all messages from the websocket and
    /// wait for it to disconnect.
    /// </summary>
    /// <param name="socket">The websocket to wait for disconnect.</param>
    private static async Task WaitForDisconnected(WebSocket socket)
    {
        try
        {
            var buffer = new byte[1024];
            WebSocketReceiveResult? result = null;
            while (result is not { MessageType: WebSocketMessageType.Close })
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), SigtermUtil.GetCancellationToken()).ConfigureAwait(false);
            await CloseConnection(socket, result.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                result.CloseStatusDescription).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Application is shutting down - send a proper close frame
            if (socket.State == WebSocketState.Open)
                await CloseConnection(socket, WebSocketCloseStatus.NormalClosure, "Server shutting down").ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Warning(e.Message);
        }
    }

    /// <summary>
    /// Send a message to a connected websocket.
    /// </summary>
    /// <param name="socket">The websocket to send the message to.</param>
    /// <param name="topic">The topic of the message to send</param>
    /// <param name="message">The message to send</param>
    private async Task SendMessage(WebSocket socket, WebsocketTopic topic, string message)
    {
        var topicMessage = new TopicMessage(topic, message);
        var bytes = new ArraySegment<byte>(Encoding.UTF8.GetBytes(topicMessage.ToJson()));
        await SendMessage(socket, bytes).ConfigureAwait(false);
    }

    /// <summary>
    /// Send a message to a connected websocket.
    /// </summary>
    /// <param name="socket">The websocket to send the message to.</param>
    /// <param name="message">The message to send.</param>
    private async Task SendMessage(WebSocket socket, ArraySegment<byte> message)
    {
        var sendLock = SendLocks.GetValue(socket, _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
        deadline.CancelAfter(_sendTimeout);
        try
        {
            await sendLock.WaitAsync(deadline.Token).ConfigureAwait(false);
            acquired = true;
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(message, WebSocketMessageType.Text, true, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // A peer that stops receiving cannot keep every broadcaster waiting.
            // Abort before releasing the send lock so queued sends see a closed peer.
            socket.Abort();
        }
        catch (Exception e)
        {
            Log.Debug($"Failed to send message to websocket. {e.Message}");
        }
        finally
        {
            if (acquired) sendLock.Release();
        }
    }

    /// <summary>
    /// Receive an authentication token from a connected websocket.
    /// With timeout after five seconds.
    /// </summary>
    /// <param name="socket">The websocket to receive from.</param>
    /// <returns>The authentication token. Or null if none provided.</returns>
    private static async Task<string?> ReceiveAuthToken(WebSocket socket)
    {
        try
        {
            var buffer = new byte[1024];
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(SigtermUtil.GetCancellationToken());
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
            return result.MessageType == WebSocketMessageType.Text
                ? Encoding.UTF8.GetString(buffer, 0, result.Count)
                : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Close a websocket connection as unauthorized.
    /// </summary>
    /// <param name="socket">The websocket whose connection to close.</param>
    private static async Task CloseUnauthorizedConnection(WebSocket socket)
    {
        await CloseConnection(socket, WebSocketCloseStatus.PolicyViolation, "Unauthorized").ConfigureAwait(false);
    }

    private static async Task CloseConnection(WebSocket socket, WebSocketCloseStatus status, string? description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sendLock = SendLocks.GetValue(socket, _ => new SemaphoreSlim(1, 1));
        try
        {
            await sendLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(status, description, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            socket.Abort();
        }
    }

    private sealed class TopicMessage(WebsocketTopic topic, string message)
    {
        public string Topic { get; } = topic.Name;
        public string Message { get; } = message;
    }
}
