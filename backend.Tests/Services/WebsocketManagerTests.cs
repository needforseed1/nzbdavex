using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using NzbWebDAV.Websocket;

namespace NzbWebDAV.Tests.Services;

public class WebsocketManagerTests
{
    [Fact]
    public async Task CloseFrameWithoutAStatusCodeIsAcknowledged()
    {
        var manager = new WebsocketManager();
        using var socket = new ControlledSocket();
        socket.Disconnect(status: null);

        await manager.HandleAuthenticatedSocket(socket).WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.Equal(1, socket.ReceiveCalls);
    }

    [Fact]
    public async Task InitialStateReplayCannotOverwriteANewerLiveUpdate()
    {
        var manager = new WebsocketManager();
        await manager.SendMessage(WebsocketTopic.ActiveReads, "old-active");
        await manager.SendMessage(WebsocketTopic.LiveStats, "old-stats");
        using var socket = new ControlledSocket();
        var connection = manager.HandleAuthenticatedSocket(socket);
        var update = manager.SendMessage(WebsocketTopic.LiveStats, "new-stats");
        socket.ReleaseSend.TrySetResult();
        try
        {
            await update.WaitAsync(TimeSpan.FromSeconds(2));
            socket.Disconnect();
            await connection.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(["old-active", "old-stats", "new-stats"], socket.Messages.Select(ReadMessage));
        }
        finally
        {
            socket.Disconnect();
            await connection.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task ConcurrentBroadcastsAreSerializedWithoutDroppingUpdates()
    {
        var manager = new WebsocketManager();
        using var socket = new ControlledSocket();
        var connection = manager.HandleAuthenticatedSocket(socket);
        try
        {
            var first = manager.SendMessage(WebsocketTopic.ActiveReads, "first");
            var second = manager.SendMessage(WebsocketTopic.LiveStats, "second");
            socket.ReleaseSend.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(["first", "second"], socket.Messages.Select(ReadMessage));
            Assert.Equal(0, socket.OverlappingSends);
        }
        finally
        {
            socket.ReleaseSend.TrySetResult();
            socket.Disconnect();
            await connection.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await manager.SendMessage(WebsocketTopic.ActiveReads, "after-close");
        Assert.Equal(2, socket.Messages.Count);
    }

    private static string? ReadMessage(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("Message").GetString();
    }

    private sealed class ControlledSocket : WebSocket
    {
        private readonly TaskCompletionSource<WebSocketReceiveResult> _disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeSends;
        private WebSocketState _state = WebSocketState.Open;
        public TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Messages { get; } = new();
        public int OverlappingSends { get; private set; }
        public int ReceiveCalls { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _activeSends) > 1)
            {
                Interlocked.Decrement(ref _activeSends);
                OverlappingSends++;
                throw new InvalidOperationException("Concurrent websocket sends are unsupported");
            }
            try
            {
                Messages.Enqueue(Encoding.UTF8.GetString(buffer));
                await ReleaseSend.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _activeSends);
            }
        }

        public void Disconnect(WebSocketCloseStatus? status = WebSocketCloseStatus.NormalClosure) =>
            _disconnected.TrySetResult(new(0, WebSocketMessageType.Close, true, status, "closed"));
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (++ReceiveCalls > 1) throw new InvalidOperationException("Read after close frame");
            return _disconnected.Task.WaitAsync(cancellationToken);
        }
        public override void Abort() => _state = WebSocketState.Aborted;
        public override void Dispose() => _state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);
    }
}
